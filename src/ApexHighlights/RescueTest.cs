using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ApexHighlights;

/// <summary>
/// 「横幅尺度对不上时能不能救回来」的离线自检。
///
/// 起因：4K 分辨率下识别不出来。4K 的条带是 1920x240，要缩回 1280x120 才能和模板对齐，
/// 而 1.5 倍这种比例用双线性会成片丢行；更关键的是，如果游戏没把 HUD 按分辨率线性放大，
/// 横幅实际只有模板的 80%，分数会掉到 0.31 —— 低于旧的下限 0.40，补扫永远不触发。
///
/// 这里把三种情况都造出来，断言：原图能中、1.5 倍缩放后还能中、0.8 倍要靠补扫救回来，
/// 救回来之后记住尺度，下一次直接按 80% 主扫也能中。
/// </summary>
internal static class RescueTest
{
    public static int Run(string? samplePath = null)
    {
        var path = samplePath ?? FindSample();
        if (path is null)
        {
            Console.WriteLine("[X] 找不到样例条带（captures/hit_*.bmp），先录一段或手动传路径");
            return 5;
        }

        var prof = GameProfile.Load(GameProfile.ResolvePath("apex"));
        int bad = 0;

        using var src = new Bitmap(path);
        // 条带尺寸跟着样例走：0.8.24 之后顶部多留了 40px，样例是 1280x160 而不是 1280x120
        int BandW = src.Width, BandH = src.Height;
        var engine = new BannerEngine(prof, BandW, BandH);
        // 用生产口径的阈值（Capture 里是 eng.Apply(detect) 把 ThresholdOverride 设成 0.70），
        // 不是模板自带的 0.60 —— 否则自检比线上宽松，测过的等于没测。
        engine.Apply(new DetectPolicy());
        float th = engine.EffectiveThreshold;
        Console.WriteLine($"[1] 样例 {Path.GetFileName(path)}，条带 {BandW}x{BandH}，阈值 {th:F2}");

        // ① 原图
        var gray = Extract(src, BandW, BandH);
        var det = engine.Score(gray);
        bad += Check("原图直接扫", det.Score >= th, $"score={det.Score:F3}");

        // ② 4K：1.5 倍大的条带，按采集路径缩回 1280x120（面积平均）
        using (var big = Resize(src, (int)(BandW * 1.5), (int)(BandH * 1.5)))
        {
            var g4k = Extract(big, BandW, BandH);
            var d4k = engine.Score(g4k);
            bad += Check("4K 等比缩放后", d4k.Score >= th - 0.10f, $"score={d4k.Score:F3}");
        }

        // ③ 4K 但 HUD 没线性放大：等效 0.8 倍模板大小
        using (var small = Letterbox(src, 0.8f, BandW, BandH))
        {
            var graySmall = Extract(small, BandW, BandH);
            var baseDet = engine.Score(graySmall);
            // 用生产代码里的同一个下限，别在这里另抄一个 0.20 —— 下限一改，这条断言就该跟着动
            bool inGray = baseDet.Score >= Capture.GrayFloor && baseDet.Score < th;
            bad += Check("0.8 倍时落在灰区（≥0.20 且 < 阈值）", inGray, $"score={baseDet.Score:F3}");

            var resc = engine.ScoreScaled(graySmall, baseDet);
            bad += Check("灰区补扫救回来", resc.Score >= th, $"score={resc.Score:F3} 尺度={resc.ScalePct}%");
            bad += Check("补扫认出的尺度是 80%", resc.ScalePct == 80, $"实际 {resc.ScalePct}%");

            var learned = engine.ScoreAt(graySmall, 80);
            bad += Check("学到 80% 后主扫也能中", learned.Score >= th, $"score={learned.Score:F3}");
        }

        Console.WriteLine(bad == 0 ? "[ok] 横幅尺度自检全过" : $"[X] {bad} 条没过");
        return bad == 0 ? 0 : 6;
    }

    private static int Check(string name, bool ok, string detail)
    {
        Console.WriteLine((ok ? "    ok  " : "    NG  ") + name + "  " + detail);
        return ok ? 0 : 1;
    }

    private static string? FindSample()
    {
        var dir = Paths.Captures;
        if (!Directory.Exists(dir)) return null;
        return Directory.GetFiles(dir, "hit_*.bmp").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    private static Bitmap Resize(Bitmap src, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        g.DrawImage(src, 0, 0, w, h);
        return bmp;
    }

    private static Bitmap Letterbox(Bitmap src, float k, int BandW, int BandH)
    {
        int w = (int)(BandW * k), h = (int)(BandH * k);
        var bmp = new Bitmap(BandW, BandH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Black);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        g.DrawImage(src, (BandW - w) / 2, (BandH - h) / 2, w, h);
        return bmp;
    }

    /// <summary>把位图按采集时的路径（BGRA → ExtractGray）转成灰度条带。</summary>
    private static unsafe byte[] Extract(Bitmap bmp, int outW, int outH)
    {
        var gray = new byte[outW * outH];
        using var buf = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(buf)) g.DrawImage(bmp, 0, 0, bmp.Width, bmp.Height);
        var data = buf.LockBits(new Rectangle(0, 0, buf.Width, buf.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            Capture.ExtractGray((byte*)data.Scan0, data.Stride, buf.Width, buf.Height, gray, outW, outH);
        }
        finally { buf.UnlockBits(data); }
        return gray;
    }
}
