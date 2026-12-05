using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ApexHighlights;

/// <summary>
/// CapturePolicy 的自检：默认档、老配置迁移、写盘只动自己的字段。
///
/// 这三条都是「用户看不出错、但录出来全是错」的地方：
/// 默认档写错 = 新装的用户第一段录出来就没声音；迁移写错 = 老用户升级后音轨忽然变了；
/// 写盘写全份 = 从托盘改个音轨把阈值和配额一起抹掉。
/// </summary>
internal static class PolicyTest
{
    public static int Run()
    {
        int fail = 0;
        var dir = Path.Combine(Path.GetTempPath(), "apex-policy-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // ① 全新配置：只录游戏 + 滑出提示
            var fresh = CapturePolicy.Load(Path.Combine(dir, "none.json"));
            fail += Check("新配置默认「只录游戏」", fresh.Audio == AudioMode.GameOnly);
            fail += Check("新配置默认「滑出提示」", fresh.Notice == NoticeMode.Toast);
            fail += Check("新配置有音轨", fresh.AnyAudio);
            // 0.8.2 起这四项是滑杆的默认值，写错就是「新用户录出来的片段长度不对」——
            // 而且 4–60 / 0–30 这两个范围以前在别处是 5–200 / 0–60，必须钉住
            fail += Check($"新配置默认码率 30（实际 {fresh.BitrateMbps}）", fresh.BitrateMbps == 30);
            fail += Check($"新配置默认击杀前 15s（实际 {fresh.PreRollSec}）", fresh.PreRollSec == 15);
            fail += Check($"新配置默认击杀后 15s（实际 {fresh.PostRollSec}）", fresh.PostRollSec == 15);

            // ⑨ 超范围：夹到 4–60 / 0–30，并且要在 LoadNote 里说出来（不能静默改数）
            var wide = Path.Combine(dir, "wide.json");
            File.WriteAllText(wide, """{ "BitrateMbps": 80, "PreRollSec": 45, "PostRollSec": -5 }""");
            var clamped = CapturePolicy.Load(wide);
            fail += Check($"码率 80 夹到 60（实际 {clamped.BitrateMbps}）", clamped.BitrateMbps == 60);
            fail += Check($"击杀前 45 夹到 30（实际 {clamped.PreRollSec}）", clamped.PreRollSec == 30);
            fail += Check($"击杀后 -5 夹到 0（实际 {clamped.PostRollSec}）", clamped.PostRollSec == 0);
            fail += Check($"夹取说明里有码率（{clamped.LoadNote}）", clamped.LoadNote.Contains("码率"));
            fail += Check($"夹取说明里有击杀前（{clamped.LoadNote}）", clamped.LoadNote.Contains("击杀前"));

            File.WriteAllText(wide, """{ "BitrateMbps": 1 }""");
            fail += Check($"码率 1 抬到 4（实际 {CapturePolicy.Load(wide).BitrateMbps}）", CapturePolicy.Load(wide).BitrateMbps == 4);


            // ② 老配置（Audio/Mic 两个布尔）折算成语义相同的档
            var legacyPath = Path.Combine(dir, "legacy.json");
            File.WriteAllText(legacyPath, """{ "Audio": true, "Mic": false, "BitrateMbps": 30 }""");
            var legacy = CapturePolicy.Load(legacyPath);
            fail += Check("老配置 (true,false) → 系统声音（不含麦克风）", legacy.Audio == AudioMode.SystemOnly);
            fail += Check("老配置其它字段还在（码率 30）", legacy.BitrateMbps == 30);

            File.WriteAllText(legacyPath, """{ "Audio": false, "Mic": true }""");
            fail += Check("老配置 (false,true) → 系统声音 + 麦克风", CapturePolicy.Load(legacyPath).Audio == AudioMode.SystemAndMic);

            File.WriteAllText(legacyPath, """{ "Audio": false, "Mic": false }""");
            fail += Check("老配置 (false,false) → 不录声音", CapturePolicy.Load(legacyPath).Audio == AudioMode.None);

            // ③ 写回：只动自己的字段，别人的不动；老的 Audio/Mic 顺手清掉
            var cfg = Path.Combine(dir, "config.json");
            File.WriteAllText(cfg, """{ "Threshold": 0.66, "QuotaGb": 55, "MergeSec": 5, "Audio": true, "Mic": false }""");
            var p = CapturePolicy.Load(cfg);
            p.Audio = AudioMode.SystemAndMic;
            p.Notice = NoticeMode.Beep;
            p.BitrateMbps = 40;
            p.Save(cfg);

            var root = JsonNode.Parse(File.ReadAllText(cfg))!.AsObject();
            fail += Check("写盘后阈值还在", root["Threshold"]!.GetValue<double>() == 0.66);
            fail += Check("写盘后配额还在", root["QuotaGb"]!.GetValue<int>() == 55);
            fail += Check("写盘后合并窗口还在", root["MergeSec"]!.GetValue<int>() == 5);
            fail += Check("写盘写入 AudioMode", root["AudioMode"]?.GetValue<string>() == "SystemAndMic");
            fail += Check("写盘写入 Notice", root["Notice"]?.GetValue<string>() == "Beep");
            fail += Check("写盘删掉老字段 Audio", root["Audio"] is null);
            fail += Check("写盘删掉老字段 Mic", root["Mic"] is null);

            var reread = CapturePolicy.Load(cfg);
            fail += Check("读回来还是系统声音 + 麦克风", reread.Audio == AudioMode.SystemAndMic);
            fail += Check("读回来提示是「只响一声」", reread.Notice == NoticeMode.Beep);

            // ④ 写坏的枚举值不能把程序带崩
            File.WriteAllText(cfg, """{ "AudioMode": "NoSuchMode", "Notice": 99 }""");
            var bad = CapturePolicy.Load(cfg);
            fail += Check("不认识的 AudioMode 退回默认", bad.Audio == AudioMode.GameOnly);
            fail += Check("不认识的 Notice 退回默认", bad.Notice == NoticeMode.Toast);

            // ⑤ HUD 缩放：默认「自动」，写进 config.json，读回还是它，乱填退回自动
            File.WriteAllText(cfg, """{ "Threshold": 0.66 }""");
            var hudDef = DetectPolicy.Load(cfg);
            fail += Check("HUD 缩放默认「自动」", hudDef.HudScalePct == 0);
            hudDef.HudScalePct = 110;
            hudDef.Save(cfg);
            var hudRoot = JsonNode.Parse(File.ReadAllText(cfg))!.AsObject();
            fail += Check("写盘写入 HudScalePct", hudRoot["HudScalePct"]?.GetValue<int>() == 110);
            fail += Check("写 HUD 缩放不会冲掉阈值", Math.Abs(hudRoot["Threshold"]!.GetValue<double>() - 0.66) < 1e-6);
            fail += Check("读回来还是 110%", DetectPolicy.Load(cfg).HudScalePct == 110);
            File.WriteAllText(cfg, """{ "HudScalePct": 37 }""");
            fail += Check("乱填的缩放值退回「自动」", DetectPolicy.Load(cfg).HudScalePct == 0);
            fail += Check("档位表含 0/70/80/90/100/110/120/130", DetectPolicy.HudScales.Length == 8 && DetectPolicy.HudScales[0] == 0 && Array.IndexOf(DetectPolicy.HudScales, 70) > 0 && Array.IndexOf(DetectPolicy.HudScales, 130) > 0);

            var settings = DetectPolicy.Load(cfg);
            fail += Check("老配置自动读取 Apex 分辨率，近失图默认关",
                settings.Picture.Source == PictureSource.ApexConfig && !settings.Picture.SaveNearFrames);
            reread.Save(cfg);
            settings.Picture = new PictureSettings { Source = PictureSource.Manual, Width = 1920, Height = 1200, SaveNearFrames = true };
            fail += Check("手动画面配置可以保存并回读", settings.Save(cfg) &&
                DetectPolicy.Load(cfg).Picture == settings.Picture && CapturePolicy.Load(cfg).Audio == reread.Audio);
            File.WriteAllText(cfg, "{\"Threshold\":0.63,\"Picture\":{\"Source\":\"invalid\"}}");
            var badPicture = DetectPolicy.Load(cfg);
            fail += Check("坏画面配置独立回退，检测阈值保留", badPicture.Picture.Source == PictureSource.ApexConfig &&
                Math.Abs(badPicture.Threshold - 0.63f) < 1e-6f);

            var apexSize = ApexVideoConfig.Parse(new[]
            {
                "\"setting.last_display_width\" \"2560\" // 尺寸",
                "\"SETTING.LAST_DISPLAY_HEIGHT\" \"1600\"",
                "\"setting.defaultres\" \"1920\"", "\"setting.defaultresheight\" \"1080\"",
            });
            fail += Check("Apex 使用完整有效的 last_display 宽高对", apexSize?.Size == new PictureSize(2560, 1600));
            var fallbackSize = ApexVideoConfig.Parse(new[]
            {
                "\"setting.last_display_width\" \"2560\"", "\"setting.last_display_height\" \"0\"",
                "\"setting.defaultres\" \"1920\"", "\"setting.defaultresheight\" \"1080\"",
            });
            fail += Check("无效 last_display 回退到 defaultres 宽高对", fallbackSize?.Size == new PictureSize(1920, 1080));

            var profile = new GameProfile { Id = "apex" };
            var captured = new PictureSize(2560, 1440);
            var automatic = PictureLayout.Resolve(profile, captured, new PictureSettings(), apexSize);
            fail += Check("16:10 提示保留 16:9 采集宽高，检测区包含旧区域和 y=984 的横幅",
                automatic.Capture == captured && automatic.Game == apexSize?.Size &&
                automatic.Band.Y <= 984 && automatic.Band.Y + automatic.Band.H >= 1120);
            var missing = PictureLayout.Resolve(profile, captured, new PictureSettings(), null);
            fail += Check("找不到游戏配置时使用窗口尺寸，扩展默认上沿", missing.Game == captured &&
                missing.Band.Y == 960 && missing.Band.H == 160);
            var manual = PictureLayout.Resolve(profile, captured, settings.Picture, fallbackSize);
            fail += Check("手动尺寸优先", manual.Game == new PictureSize(1920, 1200));

            var fourThree = new PictureSettings { Source = PictureSource.Manual, Width = 1440, Height = 1080 };
            var nativeNarrow = PictureLayout.Resolve(profile, new PictureSize(1440, 1080), fourThree, null);
            fail += Check("原生 4:3 横纵等比归一化，覆盖上偏横幅",
                nativeNarrow.BandRefWidth == 1920 && nativeNarrow.Band.X <= 320 &&
                nativeNarrow.Band.X + nativeNarrow.Band.W >= 1600 && nativeNarrow.Band.Y <= 930);
            var wideWindow = PictureLayout.Resolve(profile, captured, fourThree, null);
            fail += Check("4:3 游戏参考和 16:9 采集窗口并存时扩展搜索范围",
                wideWindow.Capture == captured && wideWindow.BandRefWidth == profile.RefWidth &&
                wideWindow.Band.X < automatic.Band.X && wideWindow.Band.Y < automatic.Band.Y &&
                wideWindow.Band.Y + wideWindow.Band.H >= automatic.Band.Y + automatic.Band.H);

            var diagnosticDir = CaptureDiagnostics.SessionDir(dir, CaptureDiagnostics.NewSessionId());
            Directory.CreateDirectory(diagnosticDir);
            var expired = Path.Combine(diagnosticDir, CaptureDiagnostics.ImageName("near", 1000, 0.59f));
            var recent = Path.Combine(diagnosticDir, CaptureDiagnostics.ImageName("hit", 1310, 0.84f));
            var existing = Path.Combine(dir, "near_00001_0.59.bmp");
            var unrelated = Path.Combine(diagnosticDir, "screenshot.bmp");
            var now = DateTime.UtcNow;
            foreach (var file in new[] { expired, recent, existing, unrelated })
            {
                File.WriteAllText(file, "test");
                if (file != recent) File.SetLastWriteTimeUtc(file, now.AddDays(-8));
            }
            CaptureDiagnostics.Prune(dir, now);
            fail += Check("只清理新版目录中已过期的匹配诊断图",
                !File.Exists(expired) && File.Exists(recent) && File.Exists(existing) && File.Exists(unrelated));
            fail += Check("条带复查同时找到新旧诊断图", CaptureDiagnostics.Files(dir, "*.bmp").Count() == 2);
            fail += CheckRingCleanup(dir);

            // ⑥ 菜单上四档/三档齐全，且默认档排第一
            fail += Check("音轨四档", CapturePolicy.AudioModes.Length == 4);
            fail += Check("音轨默认档排第一", CapturePolicy.AudioModes[0] == AudioMode.GameOnly);
            fail += Check("提示三档", CapturePolicy.NoticeModes.Length == 3);
            fail += Check("提示默认档排第一", CapturePolicy.NoticeModes[0] == NoticeMode.Toast);

            // ⑦ 编码格式：默认 H.264、选了 HEVC 要能存能读、乱填退回 H.264、写编码不冲掉别的字段
            var codecCfg = Path.Combine(dir, "codec.json");
            var cp0 = CapturePolicy.Load(Path.Combine(dir, "none2.json"));
            fail += Check("编码默认 HEVC", cp0.Codec == VideoCodec.Hevc);
            File.WriteAllText(Path.Combine(dir, "oldCodec.json"), """{ "Codec": "H264" }""");
            fail += Check("老配置里程序写的 H264 跟着默认走（变 HEVC）",
                CapturePolicy.Load(Path.Combine(dir, "oldCodec.json")).Codec == VideoCodec.Hevc);
            File.WriteAllText(Path.Combine(dir, "myCodec.json"), """{ "Codec": "H264", "CodecSet": true }""");
            fail += Check("用户亲手选的 H264 不许动",
                CapturePolicy.Load(Path.Combine(dir, "myCodec.json")).Codec == VideoCodec.H264);
            File.WriteAllText(codecCfg, """{ "Threshold": 0.72, "QuotaGb": 55, "PreRollSec": 9 }""");
            var cp1 = CapturePolicy.Load(codecCfg);
            cp1.Codec = VideoCodec.Hevc;
            cp1.Save(codecCfg);
            var codecRoot = JsonNode.Parse(File.ReadAllText(codecCfg))!.AsObject();
            fail += Check("写盘写入 Codec=Hevc", (string?)codecRoot["Codec"] == "Hevc");
            fail += Check("写 Codec 没冲掉阈值/配额", codecRoot["Threshold"]?.GetValue<double>() == 0.72
                                                        && codecRoot["QuotaGb"]?.GetValue<long>() == 55);
            fail += Check("读回来还是 HEVC", CapturePolicy.Load(codecCfg).Codec == VideoCodec.Hevc);
            // 一个不认识的枚举字符串不能把整份配置带进沟里（以前会被外层 catch 吞成默认值）
            File.WriteAllText(codecCfg, """{ "Codec": "AV1", "BitrateMbps": 45, "PreRollSec": 7, "PostRollSec": 9 }""");
            var survived = CapturePolicy.Load(codecCfg);
            fail += Check("乱填编码时其它字段不丢（码率 45）", survived.BitrateMbps == 45);
            fail += Check("乱填编码时其它字段不丢（前摇 7 / 后摇 9）", survived.PreRollSec == 7 && survived.PostRollSec == 9);

            File.WriteAllText(codecCfg, """{ "Codec": "AV1" }""");
            fail += Check("乱填的编码退回默认（HEVC）", CapturePolicy.Load(codecCfg).Codec == VideoCodec.Hevc);
            // 旧版默认码率（20/28）自动跟到 30；用户自己拖过的值不许动
            var migCfg = Path.Combine(dir, "mig28.json");
            File.WriteAllText(migCfg, """{ "BitrateMbps": 28 }""");
            var mig = CapturePolicy.Load(migCfg);
            fail += Check("旧版默认 28 → 30", mig.BitrateMbps == 30);
            fail += Check("迁移后 MigratedBitrate=true", mig.MigratedBitrate);
            File.WriteAllText(migCfg, """{ "BitrateMbps": 38 }""");
            fail += Check("用户自选的 38 不动", CapturePolicy.Load(migCfg).BitrateMbps == 38);
            fail += Check("没迁移时不置标", !CapturePolicy.Load(migCfg).MigratedBitrate);

            File.WriteAllText(codecCfg, """{ "Codec": 7 }""");
            fail += Check("编码写数字也不炸", CapturePolicy.Load(codecCfg).Codec == VideoCodec.Hevc);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(fail == 0 ? "[ok] 录制参数自检全过" : $"[X] 录制参数自检挂了 {fail} 条");
        return fail == 0 ? 0 : 1;
    }

    private static int CheckRingCleanup(string tempDir)
    {
        int fail = 0;
        string root = Path.Combine(tempDir, "ring");
        string crashed = Path.Combine(root, "session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(crashed);
        File.WriteAllText(Path.Combine(crashed, "owner.lock"), "");
        File.WriteAllText(Path.Combine(crashed, "seg_000000.mp4"), "crashed");
        string legacy = Path.Combine(root, "seg_000000.mp4");
        string other = Path.Combine(root, "seg_notes.mp4");
        File.WriteAllText(legacy, "legacy");
        File.WriteAllText(other, "unrelated");

        string active;
        using (var ring = new SegmentRing(root, 1440, 1080))
        {
            fail += Check("启动时清理旧缓存和异常退出的分片", !File.Exists(legacy) && !Directory.Exists(crashed));
            active = Directory.EnumerateDirectories(root, "session-*").First(path => path != crashed);
            string live = Path.Combine(active, "seg_000000.mp4");
            File.WriteAllText(live, "active");
            using var next = new SegmentRing(root, 1440, 1080);
            fail += Check("并行采集保留仍在使用的缓存", File.Exists(live));
        }
        fail += Check("退出清理本次缓存并保留其他文件", !Directory.Exists(active) && File.Exists(other));
        return fail;
    }

    private static int Check(string what, bool ok)
    {
        Console.WriteLine($"    {(ok ? "ok" : "NG")}  {what}");
        return ok ? 0 : 1;
    }
}
