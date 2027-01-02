using System.Globalization;
using System.IO;
using GameHitch.Core;
using GameHitch.Core.Settings;
using GameHitch.Core.Summary;
using GameHitch.Platform.Config;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;

namespace GameHitch.App;

/// <summary>Synthetic recordings for screenshots: graphics-bound and processor-bound stretches, a capped game,
/// a loading screen gap and stalls.</summary>
internal static class DemoData
{
    private sealed record Seg(double Sec, double Gpu, double Cpu, double SpikeEvery = 0, double SpikeMs = 0, double Gap = 0, double Cap = 0);

    public static IReadOnlyList<GameRecord> Games { get; } = new[]
    {
        Game("Battlefield 6", "bf6.exe", AntiCheatKind.EaAntiCheat), Game("Rocket League", "RocketLeague.exe", AntiCheatKind.Eac),
        Game("PlanetSide 2", "PlanetSide2_x64.exe", AntiCheatKind.BattlEye), Game("Cyberpunk 2077", "Cyberpunk2077.exe", AntiCheatKind.None),
    };

    private static GameRecord Game(string name, string exe, AntiCheatKind anti) => new()
    {
        Id = "demo:" + name, Name = name, Store = default, InstallDir = @"C:\Games\" + name, AntiCheat = anti, ExeNames = new() { exe },
    };

    public static void Seed(RecordingStore store)
    {
        var today = DateTime.Today;
        Make(store, today.AddHours(21).AddMinutes(10), "Battlefield 6", "bf6.exe", 5150, "High preset, DLSS Balanced, ray tracing off",
             new[] { new Seg(8, 5.0, 2.4, Gap: 12), new Seg(190, 7.0, 7.9, 14, 58), new Seg(220, 8.3, 6.0, 17, 52), new Seg(170, 6.2, 7.8, 12, 66) },
             settings: Battlefield(today.AddHours(21).AddMinutes(10), "1", "2", "2", "1", "2", "0", "0", "1", "240", "67", "2", "1", "2", "1"), driver: "566.36",
             testSeconds: 60, testCompleted: true, timerShown: true);
        Make(store, today.AddHours(20).AddMinutes(15), "Battlefield 6", "bf6.exe", 4242, "Ultra preset, DLSS Quality, ray tracing on",
             new[] { new Seg(25, 5.5, 2.5, Gap: 10), new Seg(200, 10.8, 6.0, 45, 85), new Seg(180, 9.1, 7.2, 60, 70), new Seg(160, 11.2, 7.0, 40, 90) },
             settings: Battlefield(today.AddHours(20).AddMinutes(15), "3", "4", "4", "3", "3", "1", "1", "0", "0", "100", "3", "0", "4", "0"), driver: "565.90",
             testSeconds: 60, testCompleted: true, timerShown: true);
        Make(store, today.AddDays(-1).AddHours(19), "Rocket League", "RocketLeague.exe", 3100, "",
             new[] { new Seg(300, 3.2, 2.9, 120, 30, Cap: 1000.0 / 144) }, old: Labels(("Resolution", "2560x1440"), ("Frame rate limit", "144 FPS"), ("Render quality", "High")),
             testSeconds: 30, testCompleted: false, timerShown: true);
        Make(store, today.AddDays(-6).AddHours(19), "Rocket League", "RocketLeague.exe", 3050, "",
             new[] { new Seg(280, 3.6, 3.0, 90, 34) }, old: Labels(("Resolution", "2560x1440"), ("Frame rate limit", "250 FPS"), ("Render quality", "High Quality")),
             readings: false);
        Make(store, today.AddDays(-2).AddHours(22), "PlanetSide 2", "PlanetSide2_x64.exe", 8800, "Big fight at the biolab",
             new[] { new Seg(360, 6.0, 12.5, 9, 75) }, readings: false);
        Make(store, today.AddDays(-4).AddHours(18), "Cyberpunk 2077", "Cyberpunk2077.exe", 6400, "",
             new[] { new Seg(280, 13.6, 7.4, 90, 40) }, settings: Cyberpunk(today.AddDays(-4)));
        Make(store, today.AddDays(-9).AddHours(17), "Cyberpunk 2077", "Cyberpunk2077.exe", 6100, "Before the driver update",
             new[] { new Seg(250, 15.8, 7.6, 50, 55) }, settings: Cyberpunk(today.AddDays(-9)));
    }

    /// <summary>Made-up hardware readings that follow the invented frames: one a second.</summary>
    private static void Readings(string path, int seed, Seg[] segs)
    {
        var rng = new Random(seed + 1);
        using var w = new StreamWriter(path);
        w.WriteLine(TelemetryCsv.Header);
        double start = 0, t = 1;
        foreach (var s in segs)
        {
            double frame = Math.Max(Math.Max(s.Gpu, s.Cpu), s.Cap);
            for (double end = start + s.Sec + s.Gap; t < end; t++)
            {
                bool loading = t > start + s.Sec;
                double wave = 3 * Math.Sin(t / 11.0) + 4 * (rng.NextDouble() - 0.5);
                double gpu = loading ? 12 : Math.Clamp(99 * s.Gpu / frame + wave, 0, 100), cpu = Math.Clamp(12 + 38 * s.Cpu / frame + wave, 0, 100);
                w.WriteLine(TelemetryCsv.Row(new TelemetrySample
                {
                    T = t, GpuUtilPct = gpu, GpuTempC = 52 + gpu * 0.2 + wave / 3, GpuCoreMhz = 1900 - gpu + 8 * wave, GpuPowerW = 90 + gpu * 2.4, GpuPowerLimitW = 350,
                    VramUsedMb = 6200 + seed % 7 * 400 + 40 * wave, VramTotalMb = 12288, CpuPct = cpu, BusiestCorePct = Math.Clamp(45 + 50 * s.Cpu / frame + wave, 0, 100),
                    RamUsedMb = 13800 + seed % 5 * 600 + 30 * wave, RamTotalMb = 32698,
                }));
            }
            start += s.Sec + s.Gap;
        }
    }

    private static SettingsSnapshot Labels(params (string Label, string Value)[] values)
    {
        var snap = new SettingsSnapshot { ProfileId = "demo", ProfileName = "Demo" };
        foreach (var (label, value) in values) snap.Labels[label] = value;
        return snap;
    }

    private static readonly string[] BattlefieldKeys =
    {
        "OverallGraphicsQuality", "TextureQuality", "ShadowQuality", "EffectsQuality", "MeshQuality", "ScreenSpaceReflections", "RaytracingAmbientOcclusion",
        "FrameRateLimiterEnable", "FrameRateLimit", "ResolutionScale", "LightingQuality", "NVIDIAFrameGenerationEnabled", "VolumetricQuality", "NvidiaLowLatency",
    };

    private static GameSettingsSnapshot Battlefield(DateTime when, params string[] values)
    {
        var entries = BattlefieldKeys.Zip(values, (k, v) => new SettingEntry("", "GstRender." + k, v)).ToList();
        foreach (var (k, v) in new[] { ("ResolutionWidth", "2560"), ("ResolutionHeight", "1440"), ("ResolutionHertz", "165"), ("Dx12Enabled", "1"), ("VSyncMode", "0"), ("TerrainQuality", "2") })
            entries.Add(new SettingEntry("", "GstRender." + k, v));
        return Snapshot("bf6", when, "{Documents}/Battlefield 6/settings/PROFSAVE_profile", SettingsFormat.KeyValues, "", entries);
    }

    private static GameSettingsSnapshot Cyberpunk(DateTime when) => Snapshot("cyberpunk", when, "{LocalAppData}/CD Projekt Red/Cyberpunk 2077/UserSettings.json",
        SettingsFormat.Json, "", new() { new("graphics", "TextureQuality", "High"), new("graphics", "ShadowQuality", "Medium"), new("graphics", "DLSS", "Quality"), new("video", "VSync", "false") });

    private static GameSettingsSnapshot Snapshot(string id, DateTime when, string label, SettingsFormat format, string engine, List<SettingEntry> entries) => new()
    {
        GameId = id, Method = DiscoveryMethod.KnownGameRule, CapturedUtc = when.ToUniversalTime(),
        Files = new() { new SettingsFile { Label = label, Format = format, Engine = engine, Status = SettingsFileStatus.Read, ModifiedUtc = when.ToUniversalTime().AddHours(-1),
                                           Hash = string.Join(",", entries.Select(e => e.Value)).GetHashCode().ToString("x8"), Entries = entries } },
    };

    private static void Make(RecordingStore store, DateTime when, string game, string exe, int pid, string notes, Seg[] segs,
                             GameSettingsSnapshot? settings = null, SettingsSnapshot? old = null, string driver = "566.36",
                             bool readings = true, int? testSeconds = null, bool? testCompleted = null, bool? timerShown = null)
    {
        var id = when.ToString("yyyyMMdd-HHmmss-000", CultureInfo.InvariantCulture);
        var rng = new Random(pid);
        var csv = store.CsvPath(id);
        double t = 0; int frames = 0; double total = 0;
        var times = new List<double>();
        using (var w = new StreamWriter(csv))
        {
            w.WriteLine("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,FrameType,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait,DisplayLatency");
            foreach (var s in segs)
            {
                double end = t + s.Sec, next = s.SpikeEvery > 0 ? t + s.SpikeEvery : double.MaxValue;
                while (t < end)
                {
                    // a slow wave so the traces look like play, not like noise
                    double wave = 1 + 0.10 * Math.Sin(t / 9.0) + 0.06 * Math.Sin(t / 3.7);
                    double g = s.Gpu * wave * (1 + (rng.NextDouble() - 0.5) * 0.12), c = s.Cpu * wave * (1 + (rng.NextDouble() - 0.5) * 0.14);
                    double ft = s.Cap > 0 ? Math.Max(s.Cap * (1 + (rng.NextDouble() - 0.5) * 0.02), Math.Max(g, c)) : Math.Max(g, c) * 1.02;
                    if (t >= next) { ft = s.SpikeMs * (0.8 + rng.NextDouble() * 0.5); (g, c) = ((int)(ft * 10) % 10) switch { < 6 => (ft * 0.15, ft * 0.95), < 8 => (ft * 0.9, ft * 0.3), 8 => (1.5, 2.0), _ => (ft * 0.85, ft * 0.9) }; next += s.SpikeEvery * (0.6 + rng.NextDouble() * 0.8); }
                    w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{exe},{pid},0x1,DXGI,0,0,1,Hardware: Independent Flip,Application,0,{ft:0.###},{Math.Min(c, ft):0.###},0,1,{Math.Min(g, ft):0.###},{Math.Min(g, ft):0.###},0,{ft + 7:0.##}"));
                    t += ft / 1000; frames++; times.Add(ft);
                }
                // standing still while something loads: a few very long frames, as a real capture would show
                for (double left = s.Gap; left > 0.1; left -= 1.5)
                {
                    double ft = Math.Min(1500, left * 1000);
                    w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{exe},{pid},0x1,DXGI,0,0,1,Hardware: Independent Flip,Application,0,{ft:0.###},2,0,1,1.5,1.5,0,{ft + 7:0.##}"));
                    t += ft / 1000; frames++; times.Add(ft);
                }
            }
            for (int i = 0; i < 3000; i++) w.WriteLine("discord.exe,777,0x9,DXGI,1,0,0,Composed: Flip,Application,0,16.667,1,0,1,1,1,0,25");
        }
        total = t;
        if (readings) Readings(Path.Combine(store.Root, id, "telemetry.csv"), pid, segs);
        times.Sort();
        store.Save(new RecordingMeta
        {
            Id = id, CreatedUtc = when.ToUniversalTime(), GameId = "demo:" + game, GameName = game, Process = exe, Pid = pid, Swap = "0x1", DurationSec = total, Frames = frames,
            RefreshHz = 165, Gpu = "NVIDIA GeForce RTX 3080 Ti", Cpu = "AMD Ryzen 7 5800X", Notes = notes, Settings = old,
            TestSeconds = testSeconds, TestCompleted = testCompleted, TimerShown = timerShown,
            Machine = new MachineInfo { Width = 2560, Height = 1440, CurrentHz = 165, Driver = driver, GameMode = true, GpuScheduling = true },
            Title = $"{game} · {when:MMM d, HH:mm}",
            AvgFps = 1000 * times.Count / times.Sum(), P1Fps = 1000 / times[(int)(times.Count * 0.99)],
            Processes = new() { new ProcessInfo { Name = exe, Pid = pid, Swap = "0x1", Frames = frames, DurationSec = total }, new ProcessInfo { Name = "discord.exe", Pid = 777, Swap = "0x9", Frames = 3000, DurationSec = 50 } },
        });
        if (settings is not null) new CapturedSettings(exe, settings, settings, null, SettingsDigest.Digest(settings, null)).Write(Path.Combine(store.Root, id));
    }
}
