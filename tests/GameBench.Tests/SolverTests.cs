using GameBench.Core;
using GameBench.Core.Profiles;
using GameBench.Core.Solver;
using GameBench.Platform;
using GameBench.Platform.Config;

namespace GameBench.Tests;

/// <summary>Synthetic game whose TRUE per-setting costs differ (±30% log-normal) from the profile's priors.</summary>
internal sealed class FakeGame
{
    private readonly GameProfile _p; private readonly Random _rng; private readonly double _g0, _c0;
    private readonly Dictionary<string, double> _tg = new(), _tc = new();

    public FakeGame(GameProfile p, double gpuMsTop, double cpuMsTop, int seed)
    {
        _p = p; _g0 = gpuMsTop; _c0 = cpuMsTop; _rng = new Random(seed);
        foreach (var s in p.Settings) { _tg[s.Id] = s.Impact.Gpu * Math.Exp(Gauss() * 0.3); _tc[s.Id] = s.Impact.Cpu * Math.Exp(Gauss() * 0.3); }
    }

    private double Gauss() => Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());

    private double Shape(SettingsState cfg, Dictionary<string, double> w)
    {
        double saved = 0;
        foreach (var s in _p.Settings)
        {
            if (!cfg.TryGetValue(s.Id, out int l) || w[s.Id] <= 0 || s.Levels[0].CostFactor >= 1) continue;
            saved += w[s.Id] * (1 - s.Levels[l].CostFactor) / (1 - s.Levels[0].CostFactor);
        }
        return Math.Max(0.08, 1 - saved);
    }

    public List<FrameRow> Run(SettingsState cfg, double? capFps = null, double seconds = 30)
    {
        double g = _g0 * Shape(cfg, _tg), c = _c0 * Shape(cfg, _tc), capMs = capFps is double f ? 1000 / f : 0;
        var rows = new List<FrameRow>(); double t = 0;
        while (t < seconds + FrameStats.WarmupSec)
        {
            double gi = g * Math.Exp(Gauss() * 0.05) * (_rng.NextDouble() < 0.004 ? 2.6 : 1);
            double ci = c * Math.Exp(Gauss() * 0.05) * (_rng.NextDouble() < 0.003 ? 2.2 : 1);
            double ft = Math.Max(gi, ci) * 1.02;
            if (capMs > 0 && ft < capMs) { ft = capMs; ci = ft * 0.97; }       // limiter sleep pollutes CPUBusy (worst case)
            rows.Add(new FrameRow(t, ft, Math.Min(gi, ft), Math.Min(ci, ft), 0));
            t += ft / 1000;
        }
        return rows;
    }
}

public class FrameStatsTests
{
    private static List<FrameRow> Frames(double ft, double gpu, double cpu, int n = 600, int sync = 0, double jitter = 0.5, int seed = 1)
    {
        var r = new Random(seed); var list = new List<FrameRow>(); double t = 0;
        for (int i = 0; i < n; i++) { double f = ft + (r.NextDouble() - 0.5) * 2 * jitter; list.Add(new FrameRow(t, f, gpu * f / ft, cpu * f / ft, sync)); t += f / 1000; }
        return list;
    }

    [Fact] public void GpuBoundWhenGpuBusyFillsTheFrame() =>
        Assert.Equal(Diagnosis.GpuBound, FrameStats.Summarize(Frames(16.0, 15.7, 7.0, jitter: 1.5), 165).Diagnosis);

    [Fact] public void CpuBoundWhenCpuBusyFillsTheFrameAndGpuIdles() =>
        Assert.Equal(Diagnosis.CpuBound, FrameStats.Summarize(Frames(8.0, 4.0, 7.8, jitter: 0.8), 165).Diagnosis);

    [Fact]
    public void CappedWhenVsyncAndPotentialIsDerivedFromGpuBusy()
    {
        var s = FrameStats.Summarize(Frames(16.6667, 6.0, 16.0, sync: 1, jitter: 0.05), 165);
        Assert.Equal(Diagnosis.Capped, s.Diagnosis);
        Assert.InRange(s.PotentialAvgFps, 150, 180);        // 1000 / 6 ms GPU busy: what the GPU could do uncapped
        Assert.InRange(s.AvgFps, 59, 61);
    }

    [Fact]
    public void CappedByLimiterWithoutSyncInterval() =>
        Assert.Equal(Diagnosis.Capped, FrameStats.Summarize(Frames(1000.0 / 165, 3.0, 5.0, jitter: 0.01), 165).Diagnosis);

    [Fact]
    public void OnePercentLowUsesNinetyNinthPercentileFrameTime()
    {
        var f = Frames(10.0, 9.0, 3.0, n: 1000, jitter: 0.0);
        for (int i = 0; i < 20; i++) f[100 + i * 40] = f[100 + i * 40] with { FrameMs = 40 };     // 2% slow frames
        var s = FrameStats.Summarize(f, 165);
        Assert.Equal(25.0, s.P1Fps, 1);                      // p99 = 40 ms → 25 FPS
        Assert.True(s.Hitchy);
    }

    [Fact]
    public void TooFewFramesIsAnErrorNotANumber() =>
        Assert.Throws<InvalidOperationException>(() => FrameStats.Summarize(Frames(10, 9, 3, n: 10), 165));
}

public class OptimizerTests
{
    private static SettingsState Top(GameProfile p) { var c = new SettingsState(); foreach (var s in p.Settings) c[s.Id] = s.Levels.Count - 1; return c; }
    private static SettingsState Bottom(GameProfile p) { var c = new SettingsState(); foreach (var s in p.Settings) c[s.Id] = 0; return c; }

    /// <summary>Same loop AssistedSession runs, against the fake game, from the user's current settings.</summary>
    private static (Optimizer opt, int runs) Loop(GameProfile p, FakeGame game, OptimizeMode mode, double hz, SettingsState start, int maxRuns = 5)
    {
        var opt = new Optimizer(p, mode, hz); var cfg = start; int runs = 0;
        while (runs < maxRuns)
        {
            opt.Observe(cfg, FrameStats.Summarize(game.Run(cfg), hz)); runs++;
            var next = opt.Next();
            if (next is null) break;
            cfg = next;
        }
        return (opt, runs);
    }

    [Fact]
    public void VisualsModeConvergesWithinBudgetFromAllEpic()
    {
        var p = TestEnv.Profile("ue-generic");
        int solved = 0;
        for (int seed = 0; seed < 10; seed++)
        {
            var (opt, runs) = Loop(p, new FakeGame(p, 22, 9, seed), OptimizeMode.Visuals, 144, Top(p));
            Assert.InRange(runs, 1, 5);
            if (opt.Best is { } b) { solved++; Assert.True(b.s.EffP1 >= 55, $"seed {seed}: p1 {b.s.EffP1}"); }
        }
        Assert.True(solved >= 9, $"only {solved}/10 seeds produced a measured-passing config");
    }

    [Fact]
    public void PerformanceModeReachesNinetyPercentOfRefresh()
    {
        var p = TestEnv.Profile("ue-generic");
        int solved = 0;
        for (int seed = 0; seed < 10; seed++)
        {
            var (opt, _) = Loop(p, new FakeGame(p, 14, 7, seed), OptimizeMode.Performance, 144, Top(p));
            if (opt.Best is { } b) { solved++; Assert.True(b.s.EffAvg >= 0.9 * 144 * 1.03); }
        }
        Assert.True(solved >= 8, $"{solved}/10");
    }

    [Fact]
    public void DoesNotLowerAnythingWhenCurrentSettingsAlreadyPass()
    {
        var p = TestEnv.Profile("ue-generic");
        var game = new FakeGame(p, 4, 4, 1);                  // very fast machine: everything maxed passes 60 FPS easily
        var (opt, runs) = Loop(p, game, OptimizeMode.Visuals, 144, Top(p));
        Assert.Equal(1, runs);
        Assert.Equal(Top(p).Key(), opt.Best!.Value.cfg.Key());
        Assert.Null(opt.Next());
    }

    [Fact]
    public void WhenCpuBoundGpuOnlySettingsAreRaisedForFree()
    {
        var p = TestEnv.Profile("ue-generic");
        var game = new FakeGame(p, 6, 14, 3);                 // CPU 14 ms, GPU 6 ms at max → CPU-bound ~70 FPS at lowest CPU settings
        var start = Bottom(p);
        var opt = new Optimizer(p, OptimizeMode.Visuals, 144);
        var s = FrameStats.Summarize(game.Run(start), 144);
        Assert.Equal(Diagnosis.CpuBound, s.Diagnosis);
        opt.Observe(start, s);
        var next = opt.Plan();
        Assert.Equal(3, next["res_quality"]);                 // GPU-only: free while CPU is the limit
        Assert.Equal(3, next["texture_quality"]);
        Assert.Equal(3, next["aa_quality"]);
    }

    [Fact]
    public void NeverTouchesSettingsItCouldNotRead()
    {
        var p = TestEnv.Profile("ue-generic");
        var game = new FakeGame(p, 22, 9, 5);
        var start = Top(p); start.Remove("shadow_quality"); start.Remove("gi_quality");
        var (opt, _) = Loop(p, game, OptimizeMode.Visuals, 144, start);
        foreach (var (cfg, _, _) in opt.History) { Assert.False(cfg.ContainsKey("shadow_quality")); Assert.False(cfg.ContainsKey("gi_quality")); }
        Assert.False(opt.Plan().ContainsKey("shadow_quality"));
    }

    [Fact]
    public void PerformanceModeKeepsNativeResolutionAndNeverRaisesShadows()
    {
        var p = TestEnv.Profile("ue-generic");
        var game = new FakeGame(p, 14, 7, 2);
        var start = Top(p); start["res_quality"] = 3;
        var opt = new Optimizer(p, OptimizeMode.Performance, 144);
        opt.Observe(start, FrameStats.Summarize(game.Run(start), 144));
        var plan = opt.Plan();
        Assert.Equal(3, plan["res_quality"]);                 // lowerEligible=false in Performance mode: keeps the user's native res
        Assert.Equal(0, plan["shadow_quality"]);              // raiseEligible=false: competitive clarity, shadows stay at minimum
    }

    [Fact]
    public void FailedRunWidensSafetyMargin_SoSamePlanIsNotRepeated()
    {
        var p = TestEnv.Profile("ue-generic");
        var game = new FakeGame(p, 22, 9, 4);
        var (opt, _) = Loop(p, game, OptimizeMode.Visuals, 144, Top(p), maxRuns: 5);
        var keys = opt.History.Select(h => h.cfg.Key()).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());     // never measures the same config twice
    }
}

public class ConfigReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-cs-" + Guid.NewGuid().ToString("N"))).FullName;

    private const string Ini =
        "[SystemSettings]\r\nDetailMode=1\r\nDynamicShadows=True\r\nAmbientOcclusion=False\r\nBloom=False\r\nDepthOfField=False\r\nbAllowLightShafts=False\r\nLensFlares=False\r\nMotionBlur=False\r\nMaxAnisotropy=4\r\nScreenPercentage=100.000000\r\nCustomFPS=0\r\n[Other]\r\nDetailMode=0\r\n";

    private (ProfileBinding b, string path) Make()
    {
        var path = Path.Combine(_dir, "TASystemSettings.ini"); File.WriteAllText(path, Ini);
        var p = TestEnv.Profile("rocket-league");
        return (new ProfileBinding(p, new[] { new ResolvedFile(p.Config.Files[0], path) }), path);
    }

    [Fact]
    public void ReadsLevelsIncludingNumericFormattingDifferences()
    {
        var (b, _) = Make();
        var (cfg, unmapped) = new ConfigReader(b).Read();
        Assert.Empty(unmapped);
        Assert.Equal(1, cfg["detail_mode"]);                  // "Quality"
        Assert.Equal(2, cfg["render_scale"]);                 // "100.000000" == level "100.000000"
        Assert.Equal(1, cfg["anisotropy"]);                   // 4x
        Assert.Equal(1, cfg["dynamic_shadows"]);
    }

    [Fact]
    public void ReadingNeverModifiesTheFile()
    {
        var (b, path) = Make();
        var before = File.ReadAllBytes(path); var stamp = File.GetLastWriteTimeUtc(path);
        new ConfigReader(b).Read();
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void SnapshotHasHumanReadableLabels()
    {
        var (b, _) = Make();
        var g = new GameRecord { Id = "epic:rl", Name = "Rocket League", Store = Store.Epic, InstallDir = _dir };
        var snap = SettingsSnapshotter.Capture(new[] { (g, b) })["epic:rl"];
        Assert.Equal("rocket-league", snap.ProfileId);
        Assert.Equal("Quality", snap.Labels["Render detail"]);
        Assert.Equal("4x", snap.Labels["Anisotropic filtering"]);
        Assert.Equal(1, snap.Levels["detail_mode"]);
    }

    [Fact]
    public void UnknownValuesAreReportedNotGuessed()
    {
        var (b, path) = Make();
        File.WriteAllText(path, Ini.Replace("DetailMode=1", "DetailMode=banana"));
        var (cfg, unmapped) = new ConfigReader(b).Read();
        Assert.False(cfg.ContainsKey("detail_mode"));
        Assert.Contains(unmapped, u => u.Contains("banana"));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
}

internal static class Ext { public static T Also<T>(this T x, Action<T> a) { a(x); return x; } }

public class CaptureHelperProtocolTests
{
    private static string PresentMon => Path.Combine(TestEnv.RepoRoot(), "tools", "PresentMon", "PresentMon.exe");

    private static GameBench.Platform.Telemetry.CaptureRequest Req(string csv, int seconds = 30) =>
        new("gb_test" + Guid.NewGuid().ToString("N")[..8], csv, new[] { "game.exe" }, seconds);

    [Fact]
    public async Task HelperRunsPresentMonAndReportsItsExitAndLog()
    {
        // Runs the helper in-process (no UAC in tests). Two outcomes, both proving the request round-trips through the pipe,
        // PresentMon is started with our arguments, and its exit code + log come back:
        //  - this user may run PresentMon (admin, or "Performance Log Users"): it records for the requested time and exits 0;
        //  - otherwise PresentMon fails at once with "access denied".
        // The recording is deliberately short (Validate() allows 5 s minimum). It used to be 30 s, the same as the deadline
        // below, so the test raced PresentMon's own 30 s recording and failed about two runs in three.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await GameBench.Platform.Telemetry.HelperCaptureHost.ConnectAsync(cts.Token,
            (pipe, pid) => _ = Task.Run(() => GameBench.Platform.Telemetry.CaptureHelper.RunAsync(pipe, pid, PresentMon)));
        await host.StartAsync(Req(Path.Combine(AppPaths.Captures, "protocol-test.csv"), seconds: 5), cts.Token);
        var exit = await host.WaitExitAsync(cts.Token);
        if (GameBench.Platform.Engine.Elevation.CanRunPresentMonDirectly()) { Assert.True(exit.ExitCode >= 0); return; }
        Assert.NotEqual(0, exit.ExitCode);
        Assert.Contains("Performance Log Users", exit.Log);
    }

    [Fact]
    public async Task HelperRejectsCaptureRequestsThatWriteOutsideTheCapturesFolder()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await GameBench.Platform.Telemetry.HelperCaptureHost.ConnectAsync(cts.Token,
            (pipe, pid) => _ = Task.Run(() => GameBench.Platform.Telemetry.CaptureHelper.RunAsync(pipe, pid, PresentMon)));
        await host.StartAsync(Req(@"C:\Windows\System32\evil.csv"), cts.Token);       // an elevated process must never write here
        var exit = await host.WaitExitAsync(cts.Token);
        Assert.Equal(-1, exit.ExitCode);
        Assert.Contains("captures folder", exit.Log);
        Assert.False(File.Exists(@"C:\Windows\System32\evil.csv"));
    }

    [Fact]
    public void ProcessNamesWithPathSeparatorsAreRejected()
    {
        var bad = new GameBench.Platform.Telemetry.CaptureRequest("gb_x", Path.Combine(AppPaths.Captures, "a.csv"), new[] { @"..\..\evil.exe" }, 30);
        Assert.Throws<ArgumentException>(() => GameBench.Platform.Telemetry.PresentMonArgs.Validate(bad));
    }

    [Fact]
    public void SessionNameAndDurationAreValidated()
    {
        var csv = Path.Combine(AppPaths.Captures, "a.csv");
        Assert.Throws<ArgumentException>(() => GameBench.Platform.Telemetry.PresentMonArgs.Validate(new("bad name; calc", csv, new[] { "g.exe" }, 30)));
        Assert.Throws<ArgumentException>(() => GameBench.Platform.Telemetry.PresentMonArgs.Validate(new("gb_x", csv, new[] { "g.exe" }, 99999)));
        Assert.Throws<ArgumentException>(() => GameBench.Platform.Telemetry.PresentMonArgs.Validate(new("gb_x", csv, Array.Empty<string>(), 30)));       // empty list only allowed for the self-test
        GameBench.Platform.Telemetry.PresentMonArgs.Validate(new("gb_ok", csv, new[] { "g.exe" }, 30));
        GameBench.Platform.Telemetry.PresentMonArgs.Validate(new("gb_ok", csv, Array.Empty<string>(), 6, AllProcesses: true));
    }

    [Fact]
    public void ArgumentsRecordNowAndExit_NoPresentMonHotkey()
    {
        var csv = Path.Combine(AppPaths.Captures, "a.csv");
        var a = GameBench.Platform.Telemetry.PresentMonArgs.Build(new("gb_ok", csv, new[] { "bf6.exe", "x.exe" }, 30));
        Assert.DoesNotContain("--hotkey", a);
        Assert.Equal(new[] { "--process_name", "bf6.exe", "--process_name", "x.exe" }, a.Take(4));
        Assert.Contains("--timed", a); Assert.Equal("30", a[a.IndexOf("--timed") + 1]);
        Assert.Contains("--terminate_after_timed", a);
        var self = GameBench.Platform.Telemetry.PresentMonArgs.Build(new("gb_ok", csv, Array.Empty<string>(), 6, AllProcesses: true));
        Assert.DoesNotContain("--process_name", self);
    }
}
