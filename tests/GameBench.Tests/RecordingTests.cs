using System.Globalization;
using GameBench.Core;
using GameBench.Core.Analysis;
using GameBench.Core.Solver;
using GameBench.Platform;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

/// <summary>Builds PresentMon-format CSVs / frame lists from a description of what the "game" did.</summary>
internal static class Synth
{
    public const string Header = "Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,FrameType,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait,DisplayLatency";

    /// <summary>A stretch of play: what the GPU/CPU cost per frame was.</summary>
    public sealed record Segment(double Seconds, double GpuMs, double CpuMs, int Sync = 0, string Mode = "Hardware: Independent Flip", double SpikeEverySec = 0, double SpikeMs = 0, double GapSecAtEnd = 0);

    public static List<FrameRow> Frames(IEnumerable<Segment> segs, int seed = 1)
    {
        var rng = new Random(seed); var list = new List<FrameRow>(); double t = 0;
        foreach (var s in segs)
        {
            double end = t + s.Seconds, nextSpike = s.SpikeEverySec > 0 ? t + s.SpikeEverySec : double.MaxValue;
            while (t < end)
            {
                double g = s.GpuMs * (1 + (rng.NextDouble() - 0.5) * 0.06), c = s.CpuMs * (1 + (rng.NextDouble() - 0.5) * 0.06);
                double ft = Math.Max(g, c) * 1.02;
                if (t >= nextSpike) { ft = s.SpikeMs; g = 1.5; c = 2.0; nextSpike += s.SpikeEverySec; }          // a stall: nothing busy
                list.Add(new FrameRow(t, ft, Math.Min(g, ft), Math.Min(c, ft), s.Sync, 1));
                t += ft / 1000;
            }
            if (s.GapSecAtEnd > 0) t += s.GapSecAtEnd;
        }
        return list;
    }

    public static IReadOnlyList<string> Modes => new[] { "unknown", "Hardware: Independent Flip" };

    public static void WriteCsv(string path, IEnumerable<Segment> segs, string app = "game.exe", int pid = 100, int seed = 1, List<FrameRow>? also = null)
    {
        using var w = new StreamWriter(path);
        w.WriteLine(Header);
        foreach (var f in Frames(segs, seed))
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{app},{pid},0x1,DXGI,{f.SyncInterval},0,1,Hardware: Independent Flip,Application,0,{f.FrameMs:0.###},{f.CpuBusyMs:0.###},0,1,{f.GpuBusyMs:0.###},{f.GpuBusyMs:0.###},0,{f.FrameMs + 6:0.##}"));
    }
}

public class AnalysisTests
{
    private static RecordingAnalysis Analyze(IEnumerable<Synth.Segment> segs, OptimizeMode goal = OptimizeMode.Balanced, double from = 0, double to = double.PositiveInfinity) =>
        RecordingAnalyzer.Analyze(Synth.Frames(segs), Synth.Modes, 165, goal, from, to);

    [Fact]
    public void ShowsWhatLimitedYouOverTime_GpuThenCpu()
    {
        var a = Analyze(new[] { new Synth.Segment(60, 10.0, 4.0), new Synth.Segment(60, 3.0, 8.0) });
        Assert.InRange(a.TimeShare.GetValueOrDefault(Diagnosis.GpuBound), 0.40, 0.60);
        Assert.InRange(a.TimeShare.GetValueOrDefault(Diagnosis.CpuBound), 0.40, 0.60);
        Assert.Equal(1.0, a.TimeShare.Values.Sum(), 3);
        Assert.Equal(Diagnosis.GpuBound, a.Timeline[5].Limit);
        Assert.Equal(Diagnosis.CpuBound, a.Timeline[^5].Limit);
    }

    [Fact]
    public void RangeSelectionAnalysesOnlyThatWindow()
    {
        var segs = new[] { new Synth.Segment(60, 10.0, 4.0), new Synth.Segment(60, 3.0, 8.0) };
        var gpuPart = Analyze(segs, from: 0, to: 55);
        var cpuPart = Analyze(segs, from: 65, to: 120);
        Assert.Equal(Diagnosis.GpuBound, gpuPart.Summary.Diagnosis);
        Assert.Equal(Diagnosis.CpuBound, cpuPart.Summary.Diagnosis);
        Assert.InRange(gpuPart.Summary.AvgFps, 85, 100);          // ~10 ms frames
        Assert.InRange(cpuPart.Summary.AvgFps, 110, 130);         // ~8 ms frames
        Assert.True(cpuPart.FromSec >= 64.9);
    }

    [Fact]
    public void FindsStallsAndSaysNeitherCpuNorGpuWasBusy()
    {
        var a = Analyze(new[] { new Synth.Segment(60, 6.0, 4.0, SpikeEverySec: 15, SpikeMs: 90) });
        Assert.InRange(a.Spikes.Length, 3, 5);
        Assert.All(a.Spikes, s => { Assert.True(s.Ms >= 90); Assert.Equal("CPU and GPU both mostly idle", s.Cause); });
        Assert.Contains(a.Insights, i => i.Contains("hitch") && i.Contains("both mostly idle"));
        Assert.True(a.Spikes.Max(s => s.Ms) >= 90);
    }

    [Fact]
    public void SmoothPlayHasNoSpikes()
    {
        var a = Analyze(new[] { new Synth.Segment(60, 6.0, 4.0) });
        Assert.Empty(a.Spikes);
        Assert.Contains(a.Insights, i => i.Contains("No significant frame-time spikes"));
    }

    [Fact]
    public void HistogramAndPercentilesAreConsistent()
    {
        var a = Analyze(new[] { new Synth.Segment(60, 7.0, 5.0, SpikeEverySec: 10, SpikeMs: 60) });
        Assert.Equal(a.Frames.Count, a.Histogram.Counts.Sum());
        for (int i = 1; i < a.Percentiles.Length; i++) Assert.True(a.Percentiles[i].Fps >= a.Percentiles[i - 1].Fps, "worse tail must not be faster");
        Assert.True(a.Percentiles[0].Fps < a.Percentiles[^1].Fps);
    }

    [Fact]
    public void InsightsSayCpuBoundMeansGpuSettingsAreFree()
    {
        var a = Analyze(new[] { new Synth.Segment(60, 3.0, 8.0) }, OptimizeMode.Balanced);
        Assert.Contains(a.Insights, i => i.Contains("CPU-bound"));
        Assert.Contains(a.Insights, i => i.Contains("close to free"));
        Assert.Contains(a.Insights, i => i.StartsWith("✔"));       // 125 FPS beats the Balanced (90) goal
    }

    [Fact]
    public void VerdictFollowsTheChosenGoal()
    {
        var segs = new[] { new Synth.Segment(60, 9.0, 4.0) };       // ~108 FPS
        Assert.StartsWith("✔", Analyze(segs, OptimizeMode.Balanced).Insights[0]);
        Assert.StartsWith("✘", Analyze(segs, OptimizeMode.Performance).Insights[0]);   // goal ≥ 148 at 165 Hz
    }

    [Fact]
    public void LoadingScreenGapsDoNotBreakTheTimeline()
    {
        var a = Analyze(new[] { new Synth.Segment(40, 6.0, 4.0, GapSecAtEnd: 20), new Synth.Segment(40, 6.0, 4.0) });
        Assert.Contains(a.Timeline, p => p.Frames == 0);
        Assert.True(a.TimeShare.Values.Sum() > 0.99);
    }

    [Fact]
    public void ReportsPresentModeAndWarnsAboutComposedPresentation()
    {
        var frames = Synth.Frames(new[] { new Synth.Segment(30, 6.0, 4.0) });
        var a = RecordingAnalyzer.Analyze(frames, new[] { "unknown", "Composed: Flip" }, 165, OptimizeMode.Balanced);
        Assert.Equal("Composed: Flip", a.PresentModes[0].Mode);
        Assert.Contains(a.Insights, i => i.Contains("compositor"));
    }

    [Fact]
    public void VsyncIsDetected()
    {
        var a = Analyze(new[] { new Synth.Segment(30, 5.0, 3.0, Sync: 1) });
        Assert.True(a.SyncShare > 0.99);
        Assert.Contains(a.Insights, i => i.Contains("V-Sync is on"));
    }

    [Fact]
    public void TooShortARangeFallsBackToTheWholeRecording()
    {
        var a = Analyze(new[] { new Synth.Segment(30, 6.0, 4.0) }, from: 10, to: 10.5);
        Assert.True(a.ToSec - a.FromSec > 25);
    }

    [Fact]
    public void HourLongRecordingStaysFastAndSmall()
    {
        var frames = Synth.Frames(new[] { new Synth.Segment(3600, 6.0, 4.0) });          // ~600k frames
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var a = RecordingAnalyzer.Analyze(frames, Synth.Modes, 165, OptimizeMode.Balanced);
        Assert.InRange(a.Timeline.Length, 300, 1300);
        Assert.True(sw.Elapsed.TotalSeconds < 15, $"analysis took {sw.Elapsed.TotalSeconds:0.0}s");
    }
}

public class CsvReadingTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-csv-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void ReadAllKeepsEveryProcessBusiestFirstAndTheGameTimeAxis()
    {
        var path = Path.Combine(_dir, "a.csv");
        var rows = new List<string> { Synth.Header };
        foreach (var f in Synth.Frames(new[] { new Synth.Segment(10, 6, 4) }))
            rows.Add($"bf6.exe,10,0x1,DXGI,0,0,1,Hardware: Independent Flip,Application,0,{f.FrameMs.ToString("0.###", CultureInfo.InvariantCulture)},4,0,1,5,5,0,10");
        for (int i = 0; i < 300; i++) rows.Add("discord.exe,20,0x2,DXGI,1,0,0,Composed: Flip,Application,0,16.667,1,0,1,1,1,0,20");
        for (int i = 0; i < 40; i++) rows.Add("tiny.exe,30,0x3,DXGI,1,0,0,Composed: Flip,Application,0,16.667,1,0,1,1,1,0,20");
        File.WriteAllLines(path, rows);

        var set = PresentMonCsv.ReadAll(path);
        Assert.Equal("bf6.exe", set.Processes[0].Name);
        Assert.Equal(2, set.Processes.Count);                                             // 40-frame noise process dropped
        Assert.Equal(10, set.Processes[0].DurationSec, 0.5);
        Assert.Contains("Composed: Flip", set.PresentModes);
        Assert.True(set.Processes[0].Frames[0].DisplayLatencyMs > 0);
    }

    [Fact]
    public void ReadAllHandlesAHalfWrittenLastLineAndNoTrailingNewline()
    {
        var path = Path.Combine(_dir, "b.csv");
        File.WriteAllText(path, Synth.Header + "\n" + string.Join("\n", Enumerable.Repeat("g.exe,1,0x1,DXGI,0,0,1,Hardware: Independent Flip,Application,0,8.0,4,0,1,6,6,0,12", 200)) + "\ng.exe,1,0x1,DXG");
        var set = PresentMonCsv.ReadAll(path);
        Assert.Equal(200, set.Processes[0].Frames.Count);
    }

    [Fact]
    public void ReadAllIsFastOnBigFiles()
    {
        var path = Path.Combine(_dir, "big.csv");
        Synth.WriteCsv(path, new[] { new Synth.Segment(600, 6.0, 4.0) });               // ~100k rows
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var set = PresentMonCsv.ReadAll(path);
        Assert.True(set.Processes[0].Frames.Count > 80_000);
        Assert.True(sw.Elapsed.TotalSeconds < 5, $"took {sw.Elapsed.TotalSeconds:0.0}s");
    }

    [Fact]
    public void TailReadsOnlyCompleteLinesAndGrowsLive()
    {
        var path = Path.Combine(_dir, "live.csv");
        var tail = new CsvTail(path);
        Assert.Null(tail.Poll());                                                          // file doesn't exist yet
        File.WriteAllText(path, Synth.Header + "\n");
        Assert.Null(tail.Poll());
        string row = "g.exe,1,0x1,DXGI,0,0,1,Hardware: Independent Flip,Application,0,8.0,4,0,1,6,6,0,12\n";
        using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        using (var w = new StreamWriter(fs) { AutoFlush = true })
        {
            for (int i = 0; i < 300; i++) w.Write(row);
            w.Write(row[..40]);                                                            // half a row: must not be counted
            var live = tail.Poll();
            Assert.NotNull(live);
            Assert.Equal(300, live!.Frames);
            Assert.Equal("g.exe", live.Process);
            Assert.InRange(live.Fps, 124, 126);                                            // 8 ms → 125 FPS
            w.Write(row[40..]);                                                            // the rest of that row arrives
            Assert.Equal(301, tail.Poll()!.Frames);
        }
    }
}

public class RecordingStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-rs-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void SavesListsAndDeletes()
    {
        var store = new RecordingStore(_dir);
        File.WriteAllText(store.CsvPath("20260101-100000"), "x");
        store.Save(new RecordingMeta { Id = "20260101-100000", CreatedUtc = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), GameName = "Game A", Process = "a.exe", Notes = "Ultra, DLSS Quality" });
        File.WriteAllText(store.CsvPath("20260102-100000"), "x");
        store.Save(new RecordingMeta { Id = "20260102-100000", CreatedUtc = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc), Process = "b.exe" });
        var list = store.List();
        Assert.Equal(new[] { "20260102-100000", "20260101-100000" }, list.Select(m => m.Id));    // newest first
        Assert.Equal("Ultra, DLSS Quality", list[1].Notes);
        store.Delete("20260101-100000");
        Assert.Single(store.List());
    }

    [Fact]
    public void ACorruptEntryDoesNotBreakTheList()
    {
        var store = new RecordingStore(_dir);
        File.WriteAllText(store.CsvPath("bad"), "x"); File.WriteAllText(Path.Combine(store.Dir("bad"), "recording.json"), "{ not json");
        File.WriteAllText(store.CsvPath("ok"), "x"); store.Save(new RecordingMeta { Id = "ok", CreatedUtc = DateTime.UtcNow });
        Assert.Equal(new[] { "ok" }, store.List().Select(m => m.Id));
    }

    [Fact]
    public void PicksTheGameOverDwmAndOverlays_PreferringKnownLibraryGames()
    {
        var game = new ProcessCapture { Name = "bf6.exe", Pid = 1, Frames = Enumerable.Range(0, 1000).Select(i => new FrameRow(i * 0.008, 8, 5, 4, 0)).ToList() };
        var launcher = new ProcessCapture { Name = "EADesktop.exe", Pid = 2, Frames = Enumerable.Range(0, 1200).Select(i => new FrameRow(i * 0.0166, 16.6, 1, 1, 1)).ToList() };
        var set = new CaptureSet { Processes = { launcher, game } };       // launcher presented MORE frames than the game
        var lib = new[] { new GameRecord { Id = "ea:bf6", Name = "Battlefield 6", Store = Store.Ea, InstallDir = "x", ExeNames = new() { "bf6.exe" } } };

        var pick = ProcessPicker.Pick(set, lib, out var g);
        Assert.Equal("bf6.exe", pick.Name);
        Assert.Equal("Battlefield 6", g!.Name);

        var unknown = ProcessPicker.Pick(set, Array.Empty<GameRecord>(), out var none);
        Assert.Equal("EADesktop.exe", unknown.Name);                      // nothing known: busiest wins (user can switch in the UI)
        Assert.Null(none);
    }
}

/// <summary>A PresentMon stand-in: writes frames for the game and a launcher, until stopped.</summary>
internal sealed class FakeHost : ICaptureHost
{
    private readonly TaskCompletionSource<CaptureExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _csv = "";
    public CaptureRequest? Request { get; private set; }
    public bool Stopped { get; private set; }
    public string Description => "fake";
    public Func<string, int>? Writer { get; set; }

    public Task StartAsync(CaptureRequest request, CancellationToken ct)
    {
        Request = request; _csv = request.CsvPath;
        Synth.WriteCsv(_csv, new[] { new Synth.Segment(20, 6.0, 4.0, SpikeEverySec: 8, SpikeMs: 70) }, app: "bf6.exe", pid: 4242);
        return Task.CompletedTask;
    }
    public Task<CaptureExit> WaitExitAsync(CancellationToken ct) => _exit.Task;
    public void Stop() { Stopped = true; _exit.TrySetResult(new CaptureExit(-1, "")); }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void ExitOnItsOwn(int code, string log) => _exit.TrySetResult(new CaptureExit(code, log));
}

public class RecorderTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-rec-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly List<string> _saved = new();
    public void Dispose()
    {
        foreach (var id in _saved) { try { new RecordingStore().Delete(id); } catch { } }
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static GameBench.Platform.Sys.HardwareInfo Hw() =>
        new(new GameBench.Platform.Sys.GpuInfo("Test GPU", "NVIDIA", 12L << 30, ""), "Test CPU", 32, new GameBench.Platform.Sys.DisplayInfo(2560, 1440, 165, 165, "x"));

    private Recorder Make(FakeHost host, IReadOnlyList<GameRecord>? lib = null, Dictionary<string, GameBench.Platform.Config.SettingsSnapshot>? snaps = null)
    {
        // recordings live under AppPaths.Recordings so the request validator accepts the path; the store itself is rooted there too
        var store = new RecordingStore();
        return new Recorder(_ => Task.FromResult<ICaptureHost>(host), () => lib ?? Array.Empty<GameRecord>(), Hw, store, snaps is null ? null : () => snaps);
    }

    [Fact]
    public async Task OneHotkeyStartsAndTheNextStopsAndSavesTheRecording()
    {
        var host = new FakeHost();
        var lib = new[] { new GameRecord { Id = "ea:bf6", Name = "Battlefield 6", Store = Store.Ea, InstallDir = "x", ExeNames = new() { "bf6.exe" } } };
        var snap = new GameBench.Platform.Config.SettingsSnapshot { ProfileId = "p", Labels = { ["Shadows"] = "High" } };
        var rec = Make(host, lib, new() { ["ea:bf6"] = snap });
        RecordingMeta? saved = null; rec.Saved += m => saved = m;
        Assert.Equal(RecorderState.NotArmed, rec.State);
        await rec.ArmAsync();
        Assert.Equal(RecorderState.Ready, rec.State);
        var states = new List<RecorderState>(); rec.StateChanged += states.Add;

        var settings = new AppSettings { MaxRecordMinutes = 90 };
        await rec.ToggleAsync(settings);                                    // hotkey press #1
        Assert.Equal(RecorderState.Recording, rec.State);
        Assert.True(host.Request!.AllProcesses && host.Request.ExcludeSystem);
        Assert.Equal(90 * 60, host.Request.TimedSeconds);
        Assert.DoesNotContain("--process_name", PresentMonArgs.Build(host.Request));        // no guessing which game: record everything
        Assert.Contains("dwm.exe", PresentMonArgs.Build(host.Request));                       // ...except the compositor (excluded)

        var meta = await rec.StopAsync();                                  // hotkey press #2
        Assert.True(host.Stopped);
        Assert.NotNull(meta); _saved.Add(meta!.Id);
        Assert.Same(meta, saved);
        Assert.Equal(RecorderState.Ready, rec.State);
        Assert.Equal("Battlefield 6", meta.GameName);
        Assert.Equal("bf6.exe", meta.Process);
        Assert.Equal(4242, meta.Pid);
        Assert.InRange(meta.DurationSec, 19, 21);
        Assert.Equal("Test GPU", meta.Gpu);
        Assert.Equal("High", meta.Settings!.Labels["Shadows"]);             // settings read when recording STARTED
        Assert.Equal(new[] { RecorderState.Starting, RecorderState.Recording, RecorderState.Saving, RecorderState.Ready }, states);
        Assert.Single(new RecordingStore().List(), m => m.Id == meta.Id);
    }

    [Fact]
    public async Task CannotStartWhenNotArmed_WithAReadableMessage()
    {
        var rec = Make(new FakeHost());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rec.StartAsync(new AppSettings()));
        Assert.Contains("armed", ex.Message);
    }

    [Fact]
    public async Task LiveStatsFlowWhileRecording()
    {
        var host = new FakeHost(); var rec = Make(host);
        await rec.ArmAsync();
        var seen = new TaskCompletionSource<LiveStats>(); rec.Live += (s, _) => seen.TrySetResult(s);
        await rec.StartAsync(new AppSettings());
        var live = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("bf6.exe", live.Process);
        Assert.True(live.Frames > 1000);
        var meta = await rec.StopAsync(); if (meta is not null) _saved.Add(meta.Id);
    }

    [Fact]
    public async Task APresentMonThatDiesWithoutDataReportsAFailureAndStaysUsable()
    {
        var host = new FakeHost { }; var rec = Make(host);
        await rec.ArmAsync();
        Exception? failure = null; rec.Failed += e => failure = e;
        // a host whose start writes nothing and exits with an error (e.g. access denied)
        var dead = new DeadHost(); var rec2 = new Recorder(_ => Task.FromResult<ICaptureHost>(dead), () => Array.Empty<GameRecord>(), Hw, new RecordingStore());
        rec2.Failed += e => failure = e;
        await rec2.ArmAsync();
        await rec2.StartAsync(new AppSettings());
        for (int i = 0; i < 300 && (failure is null || rec2.State != RecorderState.Ready); i++) await Task.Delay(100);
        Assert.NotNull(failure);
        Assert.Contains("access denied", failure!.Message);                 // exit code 6 gets its own, specific explanation
        Assert.Equal(RecorderState.Ready, rec2.State);
    }

    private sealed class DeadHost : ICaptureHost
    {
        public string Description => "dead";
        public Task StartAsync(CaptureRequest request, CancellationToken ct) => Task.CompletedTask;
        public Task<CaptureExit> WaitExitAsync(CancellationToken ct) => Task.FromResult(new CaptureExit(6, "error: access denied"));
        public void Stop() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>An always-on host: PresentMon "runs" from arming; each segment gets a synthetic recording.</summary>
    private sealed class StandbyHost : ICaptureHost
    {
        public CaptureRequest? StandbyRequest; public int Segments; public bool OneOffStarted; public bool Alive = true; public string? Refuse;
        public string Description => "standby";
        public Task StartAsync(CaptureRequest request, CancellationToken ct) { OneOffStarted = true; return Task.CompletedTask; }
        public Task<CaptureExit> WaitExitAsync(CancellationToken ct) => new TaskCompletionSource<CaptureExit>().Task;
        public void Stop() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct) { StandbyRequest = request; return Task.FromResult(Refuse); }
        public bool StandbyAlive => Refuse is null && Alive && StandbyRequest is not null;
        public Task BeginSegmentAsync(string csvPath, CancellationToken ct)
        {
            Segments++;
            Synth.WriteCsv(csvPath, new[] { new Synth.Segment(15, 5.0, 8.0) }, app: "bf6.exe", pid: 4242);
            return Task.CompletedTask;
        }
        public Task<long> EndSegmentAsync(CancellationToken ct) => Task.FromResult(1000L);
    }

    [Fact]
    public async Task AlwaysOnCaptureStartsWhenArmedAndEveryHotkeyPairIsASlice()
    {
        var host = new StandbyHost();
        var rec = new Recorder(_ => Task.FromResult<ICaptureHost>(host), () => Array.Empty<GameRecord>(), Hw, new RecordingStore());
        await rec.ArmAsync();
        Assert.True(rec.AlwaysOn);                                           // trace session exists before any game starts
        Assert.True(host.StandbyRequest!.Standby && host.StandbyRequest.AllProcesses);
        Assert.Contains("--output_stdout", PresentMonArgs.Build(host.StandbyRequest));
        Assert.DoesNotContain("--timed", PresentMonArgs.Build(host.StandbyRequest));   // no time limit: it runs as long as the app

        for (int i = 1; i <= 2; i++)                                         // the 2nd recording must work too (BF6 still running)
        {
            await rec.StartAsync(new AppSettings());
            Assert.Equal(RecorderState.Recording, rec.State);
            var meta = await rec.StopAsync();
            Assert.NotNull(meta); _saved.Add(meta!.Id);
            Assert.Equal("bf6.exe", meta.Process);
            Assert.InRange(meta.DurationSec, 14, 16);
            Assert.Equal(RecorderState.Ready, rec.State);
            Assert.Equal(i, host.Segments);
        }
        Assert.False(host.OneOffStarted);                                    // never needed a new trace session
        Assert.True(rec.AlwaysOn);
    }

    [Fact]
    public async Task WhenTheAlwaysOnCaptureIsRefusedRecordingFallsBackToAOneOffTrace()
    {
        var host = new StandbyHost { Refuse = "access denied — error: failed to start trace session" };
        var rec = new Recorder(_ => Task.FromResult<ICaptureHost>(host), () => Array.Empty<GameRecord>(), Hw, new RecordingStore());
        var log = new List<string>(); rec.Log += log.Add;
        await rec.ArmAsync();
        Assert.False(rec.AlwaysOn);
        Assert.Contains(log, l => l.Contains("close it, restart GameBench"));    // tells the user what to do
        await rec.StartAsync(new AppSettings());
        Assert.True(host.OneOffStarted);
        Assert.Equal(0, host.Segments);
    }
}

public class StandbyStreamTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(AppPaths.Captures, "test-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public async Task RowsAreKeptOnlyWhileASegmentIsOpen_AndTheHeaderIsWrittenEvenIfItArrivesLate()
    {
        // stand-in for PresentMon: silent until the test says so (a file appears), prints a CSV, then stays alive until told to end
        var src = Path.Combine(_dir, "source.txt");
        Synth.WriteCsv(src, new[] { new Synth.Segment(5, 5.0, 8.0) }, app: "bf6.exe", pid: 7);
        int expected = File.ReadAllLines(src).Length - 1;
        var bat = Path.Combine(_dir, "source.cmd");
        File.WriteAllText(bat, string.Join("\r\n", "@echo off", "cd /d \"%~dp0\"",
            ":a", "if not exist go1 (ping -n 2 127.0.0.1 >nul & goto a)", "type source.txt",
            ":b", "if not exist go2 (ping -n 2 127.0.0.1 >nul & goto b)", ""));
        void Go(int n) => File.WriteAllText(Path.Combine(_dir, "go" + n), "");
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c \"\"{bat}\"\"") { CreateNoWindow = true };

        var (s, err) = await StandbyStream.StartProcessAsync(psi, "gb_test_standby", CancellationToken.None);
        Assert.Null(err);
        using var stream = s!;
        Assert.True(stream.Alive);
        var csv = Path.Combine(_dir, "seg.csv");
        stream.BeginSegment(csv);                                            // before the header has arrived
        Go(1);
        int Written()
        {
            using var r = new StreamReader(new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            int n = 0; while (r.ReadLine() is not null) n++;
            return n;
        }
        for (int i = 0; i < 300 && Written() < expected + 1; i++) await Task.Delay(100);
        long rows = await stream.EndSegmentAsync();
        Assert.Equal(expected, rows);
        Go(2);
        var lines = File.ReadAllLines(csv);
        Assert.StartsWith("Application,", lines[0]);
        Assert.Equal(expected + 1, lines.Length);
        var set = PresentMonCsv.ReadAll(csv);
        Assert.Equal("bf6.exe", set.Processes.Single().Name);
    }

    [Fact]
    public async Task ANonStandbyRequestOrAPathOutsideGameBenchIsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => StandbyStream.StartAsync("PresentMon.exe",
            new CaptureRequest("gb_x", Path.Combine(_dir, "a.csv"), Array.Empty<string>(), 60, AllProcesses: true), CancellationToken.None));
        Assert.Throws<ArgumentException>(() => PresentMonArgs.ValidateCsvPath(@"C:\Windows\evil.csv"));
    }
}


public class DiagnosticsTests
{
    private static string PresentMon => Path.Combine(TestEnv.RepoRoot(), "tools", "PresentMon", "PresentMon.exe");

    [Fact]
    public void ReportCoversTokenSessionsAndAllPresentMonVariants()
    {
        var r = CaptureDiagnostics.Run(PresentMon);
        Assert.Contains("who is running PresentMon", r);
        Assert.Contains("token elevated:", r);
        Assert.Contains("integrity level:", r);
        Assert.Contains("SeSystemProfilePrivilege", r);
        Assert.Contains("existing ETW trace sessions", r);
        foreach (var v in new[] { "A  our recording flags", "B  PresentMon's default", "C  without display", "D  legacy v1" }) Assert.Contains(v, r);
        if (!GameBench.Platform.Engine.Elevation.CanRunPresentMonDirectly())
        {
            Assert.Contains("NO", r.Split('\n').First(l => l.StartsWith("token elevated:")));
            Assert.Contains("access denied", r);                      // each variant reports PresentMon's own message
        }
    }

    [Fact]
    public async Task HelperAnswersADiagnoseRequestOverThePipe()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var host = await HelperCaptureHost.ConnectAsync(cts.Token,
            (pipe, pid) => _ = Task.Run(() => CaptureHelper.RunAsync(pipe, pid, PresentMon)));
        var report = await host.DiagnoseAsync(cts.Token);
        Assert.Contains("token elevated:", report);
        Assert.Contains("PresentMon variants", report);
    }

    [Fact]
    public async Task HelperReportsWhyTheAlwaysOnCaptureCannotStart()
    {
        if (GameBench.Platform.Engine.Elevation.CanRunPresentMonDirectly()) return;    // an elevated test run would really start it
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await HelperCaptureHost.ConnectAsync(cts.Token,
            (pipe, pid) => _ = Task.Run(() => CaptureHelper.RunAsync(pipe, pid, PresentMon)));
        var err = await host.StartStandbyAsync(new CaptureRequest("gb_test_standby", "unused.csv", Array.Empty<string>(), 0,
                                                                   AllProcesses: true, ExcludeSystem: true, Standby: true), cts.Token);
        Assert.NotNull(err);
        Assert.Contains("access denied", err);
        Assert.False(host.StandbyAlive);
        var report = await host.DiagnoseAsync(cts.Token);                    // the connection still works afterwards
        Assert.Contains("token elevated:", report);
    }

    [Fact]
    public async Task DirectHostDiagnosesInProcess()
    {
        await using var host = new DirectCaptureHost();
        Assert.Contains("who is running PresentMon", await host.DiagnoseAsync(CancellationToken.None));
    }
}
