using System.Collections.Concurrent;
using System.IO.Pipes;
using GameBench.Core;
using GameBench.Platform;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

/// <summary>A capture host whose every step can be delayed, broken or killed.</summary>
internal sealed class ScriptHost : ICaptureHost
{
    private readonly TaskCompletionSource<CaptureExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Standby;                                  // does the always-on capture start?
    public TaskCompletionSource? StartGate;               // holds a one-off start
    public bool WaitThrows;
    public Action<string> Write = csv => Synth.WriteCsv(csv, new[] { new Synth.Segment(10, 6.0, 4.0) }, app: "bf6.exe", pid: 4242);
    public int StandbyStarts;

    public string Description => "script";
    public bool StandbyAlive { get; private set; }
    public bool Connected { get; private set; } = true;
    public event Action<CaptureExit>? StandbyExited;

    public async Task StartAsync(CaptureRequest request, CancellationToken ct)
    {
        if (StartGate is not null) await StartGate.Task;
        Write(request.CsvPath);
    }
    public Task<CaptureExit> WaitExitAsync(CancellationToken ct) => WaitThrows ? Task.FromException<CaptureExit>(new IOException("the pipe broke")) : _exit.Task;
    public void Stop() => _exit.TrySetResult(new CaptureExit(-1, ""));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref StandbyStarts);
        StandbyAlive = Standby;
        return Task.FromResult(Standby ? null : "refused");
    }
    public Task BeginSegmentAsync(string csvPath, CancellationToken ct) { Write(csvPath); return Task.CompletedTask; }
    public Task<long> EndSegmentAsync(CancellationToken ct) => Task.FromResult(1000L);

    public void KillStandby(int code, string log) { StandbyAlive = false; StandbyExited?.Invoke(new CaptureExit(code, log)); }
    public void KillHelper() { Connected = false; KillStandby(-2, "Helper connection closed."); }
}

internal static class Wait
{
    public static async Task Until(Func<bool> done, int seconds = 10)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(sw.Elapsed.TotalSeconds < seconds, "timed out");
            await Task.Delay(20);
        }
    }
}

public class RecordingSafetyTests : IDisposable
{
    // under AppPaths.Recordings so the request validator accepts the path; one folder per test so ids never meet
    private readonly RecordingStore _store = new(Path.Combine(AppPaths.Recordings, "safety-" + Guid.NewGuid().ToString("N")));
    private readonly ConcurrentQueue<string> _log = new();
    public void Dispose() { try { Directory.Delete(_store.Root, true); } catch { } }

    private static HardwareInfo Hw() => new(new GpuInfo("Test GPU", "NVIDIA", 12L << 30, ""), "Test CPU", 32, new DisplayInfo(2560, 1440, 165, 165, "x"));

    private async Task<Recorder> Armed(ScriptHost host, Func<IReadOnlyList<GameRecord>>? games = null, Func<HardwareInfo>? hw = null,
                                       SettingsRecorder? settings = null)
    {
        var rec = new Recorder(_ => Task.FromResult<ICaptureHost>(host), games ?? (() => Array.Empty<GameRecord>()), hw ?? Hw, _store, settings);
        rec.Log += _log.Enqueue;
        await rec.ArmAsync();
        return rec;
    }

    private string[] Folders() => Directory.GetDirectories(_store.Root);

    [Fact]
    public async Task OptionalPartsThatFailDoNotFailTheSave()
    {
        var rec = await Armed(new ScriptHost(), () => throw new InvalidOperationException("library"), () => throw new InvalidOperationException("hardware"),
                              new SettingsRecorder(_store, () => throw new InvalidOperationException("library"),
                                  _ => new(), _ => null, () => false, () => throw new InvalidOperationException("processes")));
        await rec.StartAsync(new AppSettings());
        var meta = await rec.StopAsync();
        Assert.NotNull(meta);
        Assert.Single(_store.List());
        foreach (var what in new[] { "library", "hardware" }) Assert.Contains(_log, l => l.Contains(what));
        await Wait.Until(() => _log.Any(l => l.Contains("running games")));
        Assert.False(File.Exists(_store.MarkerPath(meta!.Id)));
    }

    [Fact]
    public async Task ASaveThatFailsKeepsTheCaptureAndTheNextStartRecoversIt()
    {
        var rec = await Armed(new ScriptHost());
        Exception? failed = null; rec.Failed += e => failed = e;
        await rec.StartAsync(new AppSettings());
        var dir = Folders().Single();
        Directory.CreateDirectory(Path.Combine(dir, "recording.json"));          // makes writing recording.json fail
        Assert.Null(await rec.StopAsync());
        Assert.NotNull(failed);
        Assert.True(File.Exists(Path.Combine(dir, "capture.csv")));
        Assert.Equal(RecorderState.Ready, rec.State);

        Directory.Delete(Path.Combine(dir, "recording.json"));
        Assert.Equal(1, RecordingRecovery.Run(_store, Array.Empty<GameRecord>(), Hw, _log.Enqueue));
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task AnUnreadableCaptureWithRowsIsKept()
    {
        var rec = await Armed(new ScriptHost { Write = csv => File.WriteAllText(csv, "what,is,this\n1,2,3\n") });
        await rec.StartAsync(new AppSettings());
        Assert.Null(await rec.StopAsync());
        Assert.True(File.Exists(Path.Combine(Folders().Single(), "capture.csv")));
        Assert.Equal(0, RecordingRecovery.Run(_store, Array.Empty<GameRecord>(), Hw, _log.Enqueue));
        Assert.True(File.Exists(Path.Combine(Folders().Single(), "capture.csv")));
        Assert.Contains(_log, l => l.StartsWith("Could not recover"));
    }

    [Fact]
    public async Task ACaptureWithOnlyAHeaderIsRemoved()
    {
        var rec = await Armed(new ScriptHost { Write = csv => File.WriteAllText(csv, Synth.Header + "\n") });
        await rec.StartAsync(new AppSettings());
        Assert.Null(await rec.StopAsync());
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task ARecordingInProgressIsNeverRecovered()
    {
        var rec = await Armed(new ScriptHost());
        await rec.StartAsync(new AppSettings());                                  // the CSV is complete and closed: only the marker protects it
        Assert.Equal(0, RecordingRecovery.Run(_store, Array.Empty<GameRecord>(), Hw, _log.Enqueue));
        Assert.Empty(_store.List());
        Assert.NotNull(await rec.StopAsync());
    }

    [Fact]
    public async Task APressWhileStartingOrSavingIsIgnoredAndTheRecordingCanStillBeStopped()
    {
        var gate = new TaskCompletionSource();
        var snap = new ManualResetEventSlim();
        var rec = await Armed(new ScriptHost { StartGate = gate }, hw: () => { snap.Wait(10000); return Hw(); });
        var start = rec.ToggleAsync(new AppSettings());
        Assert.Equal(RecorderState.Starting, rec.State);
        await rec.ToggleAsync(new AppSettings());                                 // second press: ignored
        Assert.Null(await rec.StopAsync());
        Assert.Contains(_log, l => l.Contains("ignored") && l.Contains("starting"));
        gate.SetResult();
        await start;
        Assert.Equal(RecorderState.Recording, rec.State);

        var stop = rec.ToggleAsync(new AppSettings());
        Assert.Equal(RecorderState.Saving, rec.State);
        await rec.ToggleAsync(new AppSettings());
        Assert.Contains(_log, l => l.Contains("ignored") && l.Contains("saving"));
        snap.Set();
        await stop;
        Assert.Equal(RecorderState.Ready, rec.State);
        Assert.Single(_store.List());
    }

    [Fact]
    public async Task LosingTrackOfPresentMonSavesInsteadOfStayingInRecording()
    {
        var rec = await Armed(new ScriptHost { WaitThrows = true });
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => rec.State == RecorderState.Ready);
        Assert.Single(_store.List());
        Assert.Contains(_log, l => l.Contains("the pipe broke"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingWaitsForTheSaveOrTheStartInProgress(bool duringStart)
    {
        var gate = new TaskCompletionSource();
        var snap = new ManualResetEventSlim(duringStart);
        var rec = await Armed(new ScriptHost { StartGate = duringStart ? gate : null }, hw: () => { snap.Wait(10000); return Hw(); });
        var start = rec.StartAsync(new AppSettings());
        Task? stop = null;
        if (!duringStart) { await start; stop = rec.StopAsync(); }

        var closing = rec.DisposeAsync().AsTask();
        await Task.Delay(300);
        Assert.False(closing.IsCompleted);
        gate.TrySetResult(); snap.Set();
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(_store.List());
        if (stop is not null) await stop;
    }

    [Fact]
    public async Task ClosingGivesUpAfterItsBoundAndLeavesTheCaptureToRecover()
    {
        var snap = new ManualResetEventSlim();
        var rec = await Armed(new ScriptHost(), hw: () => { snap.Wait(10000); return Hw(); });
        rec.ShutdownTimeout = TimeSpan.FromMilliseconds(200);
        await rec.StartAsync(new AppSettings());
        await rec.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(_log, l => l.Contains("recovered at the next start"));
        Assert.True(File.Exists(Path.Combine(Folders().Single(), "capture.csv")));
        snap.Set();
        await Wait.Until(() => _store.List().Count == 1);                        // let the save finish before cleanup
    }

    [Fact]
    public async Task ADeadAlwaysOnCaptureIsLoggedShownAndRestartedAFewTimesOnly()
    {
        var host = new ScriptHost { Standby = true };
        var rec = await Armed(host);
        rec.RestartDelays = Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 3).ToArray();
        int notified = 0; rec.StateChanged += _ => Interlocked.Increment(ref notified);
        host.Standby = false;                                                     // every restart is refused
        host.KillStandby(7, "trace lost");
        Assert.True(notified > 0);
        Assert.False(rec.AlwaysOn);
        Assert.Contains(_log, l => l.Contains("exit code 7") && l.Contains("trace lost"));
        await Wait.Until(() => _log.Any(l => l.StartsWith("Gave up")));
        await Task.Delay(200);
        Assert.Equal(1 + 3, host.StandbyStarts);
        Assert.Equal(RecorderState.Ready, rec.State);
        await rec.DisposeAsync();
    }

    [Fact]
    public async Task ARestartedCaptureIsShownAsRunningAgain_AndRepeatedDeathsStayBounded()
    {
        var host = new ScriptHost { Standby = true };
        var rec = await Armed(host);
        rec.RestartDelays = Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 2).ToArray();
        for (int i = 0; i < 2; i++)
        {
            host.KillStandby(1, "");
            await Wait.Until(() => rec.AlwaysOn);
            await Task.Delay(100);
        }
        host.KillStandby(1, "");                                                  // never stayed up: no attempts left
        await Task.Delay(300);
        Assert.False(rec.AlwaysOn);
        Assert.Equal(1 + 2, host.StandbyStarts);
        await rec.DisposeAsync();
    }

    [Fact]
    public async Task ADeadHelperDisarmsAndNeverAsksForAdminAgainByItself()
    {
        var host = new ScriptHost { Standby = true };
        int connects = 0;
        var rec = new Recorder(_ => { connects++; return Task.FromResult<ICaptureHost>(host); }, () => Array.Empty<GameRecord>(), Hw, _store);
        rec.RestartDelays = new[] { TimeSpan.FromMilliseconds(10) };
        await rec.ArmAsync();
        host.KillHelper();
        Assert.Equal(RecorderState.NotArmed, rec.State);
        await Task.Delay(200);
        Assert.Equal(1, connects);
        Assert.Equal(1, host.StandbyStarts);
    }
}

public class RecoveryTests : IDisposable
{
    private readonly RecordingStore _store = new(Path.Combine(Path.GetTempPath(), "gb-recover-" + Guid.NewGuid().ToString("N")));
    private readonly List<string> _log = new();
    public void Dispose() { try { Directory.Delete(_store.Root, true); } catch { } }

    private int Recover(params GameRecord[] games) =>
        RecordingRecovery.Run(_store, games, () => throw new InvalidOperationException("no hardware here"), _log.Add);

    private string Unfinished(string id, string tail = "")
    {
        var csv = _store.CsvPath(id);
        Synth.WriteCsv(csv, new[] { new Synth.Segment(10, 6.0, 4.0) }, app: "bf6.exe", pid: 7);
        File.AppendAllText(csv, tail);
        return csv;
    }

    [Fact]
    public void RecoversACutOffCaptureAndNamesTheGame()
    {
        const string id = "20260301-120000-000";
        var csv = Unfinished(id, "bf6.exe,7,0x1,DX");
        int rows = File.ReadAllLines(csv).Length - 2;
        _store.WriteMarker(id, new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc)).Dispose();     // the app died: handle released

        Assert.Equal(1, Recover(new GameRecord { Id = "ea:bf6", Name = "Battlefield 6", Store = Store.Ea, InstallDir = "x", ExeNames = new() { "bf6.exe" } }));
        var meta = Assert.Single(_store.List());
        Assert.Equal((id, "Battlefield 6", "bf6.exe", rows), (meta.Id, meta.GameName, meta.Process, meta.Frames));
        Assert.Equal(new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc), meta.CreatedUtc);
        Assert.False(File.Exists(_store.MarkerPath(id)));
        Assert.Equal(new[] { "capture.csv", "recording.json", "report.md", "summary.json", "timeline.csv" }, Directory.GetFiles(_store.Dir(id)).Select(Path.GetFileName).Order());
        Assert.Contains(_log, l => l.StartsWith("Recovered"));
        Assert.Equal(0, Recover());
    }

    [Fact]
    public void LeavesAloneWhatIsBeingWritten_AndWhatIsAlreadySaved()
    {
        var csv = Unfinished("writing");
        _store.Save(new RecordingMeta { Id = Path.GetFileName(Path.GetDirectoryName(Unfinished("saved")))!, Notes = "keep me" });
        Unfinished("corrupt");
        File.WriteAllText(Path.Combine(_store.Dir("corrupt"), "recording.json"), "{ not json");

        using (new FileStream(csv, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))   // as the capture holds it
            Assert.Equal(0, Recover());
        Assert.Equal("keep me", _store.List().Single().Notes);
        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(_store.Dir("corrupt"), "recording.json")));
        Assert.Equal(1, Recover());                                               // once the writer is gone
    }

    [Fact]
    public void KeepsAnEmptyCapture()
    {
        File.WriteAllText(_store.CsvPath("empty"), Synth.Header + "\n");
        Assert.Equal(0, Recover());
        Assert.True(File.Exists(_store.CsvPath("empty")));
    }
}

public class LifecycleTests
{
    [Fact]
    public async Task ASecondLaunchSignalsTheFirstAndGetsNothing()
    {
        var name = "gb-test-" + Guid.NewGuid().ToString("N");
        using var first = SingleInstance.TryAcquire(name);
        Assert.NotNull(first);
        Assert.Null(SingleInstance.TryAcquire(name));                             // signalled before the first one listens
        var signals = new SemaphoreSlim(0);
        first!.Listen(() => signals.Release());
        Assert.True(await signals.WaitAsync(5000));
        Assert.Null(SingleInstance.TryAcquire(name));
        Assert.True(await signals.WaitAsync(5000));
    }

    [Fact]
    public async Task ShutdownRunsOnceAndExitsEvenWhenItThrowsOrHangs()
    {
        var gate = new ShutdownGate();
        int runs = 0, exits = 0; var errors = new List<Exception>();
        var release = new TaskCompletionSource();
        Task Close() => gate.RunAsync(async () => { runs++; await release.Task; throw new IOException("boom"); }, () => exits++, errors.Add, TimeSpan.FromSeconds(10));
        var a = Close(); var b = Close();
        Assert.False(gate.Done);
        release.SetResult();
        await Task.WhenAll(a, b);
        Assert.Equal((1, 1, true), (runs, exits, gate.Done));
        Assert.IsType<IOException>(Assert.Single(errors));

        var hung = new ShutdownGate();
        await hung.RunAsync(() => new TaskCompletionSource().Task, () => exits++, errors.Add, TimeSpan.FromMilliseconds(100));
        Assert.Equal((2, true), (exits, hung.Done));
    }
}

public class EtwOwnershipTests
{
    [Theory]
    [InlineData("gb_p100_abc", true)]        // ours
    [InlineData("gb_p200_abc", false)]       // another live GameBench
    [InlineData("gb_p300_abc", true)]        // its owner is gone
    [InlineData("gb_0123456789ab", true)]    // old format
    [InlineData("gb_diag_01234567", true)]
    [InlineData("gb_p100_keep", false)]
    [InlineData("NT Kernel Logger", false)]
    public void OnlyLeakedSessionsAreStopped(string name, bool stop) =>
        Assert.Equal(stop, EtwSessions.IsLeaked(name, keep: "gb_p100_keep", selfPid: 100, ownerAlive: pid => pid == 200));

    [Fact]
    public void NewNamesCarryTheOwnerAndPassTheHelpersValidation()
    {
        var name = EtwSessions.NewSessionName(int.MaxValue);
        Assert.StartsWith($"gb_p{int.MaxValue}_", name);
        PresentMonArgs.Validate(new CaptureRequest(name, "", Array.Empty<string>(), 0, AllProcesses: true, Standby: true));
    }
}

public class StandbyRobustnessTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(AppPaths.Captures, "test-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class FullDisk(TaskCompletionSource tried) : StringWriter
    {
        public override void WriteLine(string? value) { tried.TrySetResult(); throw new IOException("There is not enough space on the disk."); }
    }

    [Fact]
    public async Task AWriteErrorEndsOnlyThatSegment()
    {
        var src = Path.Combine(_dir, "source.txt");
        Synth.WriteCsv(src, new[] { new Synth.Segment(2, 5.0, 8.0) }, app: "bf6.exe", pid: 7);
        int lines = File.ReadAllLines(src).Length;
        // a stand-in PresentMon that prints when the test says so (a file appears), so nothing depends on how fast the machine is
        var bat = Path.Combine(_dir, "source.cmd");
        File.WriteAllText(bat, string.Join("\r\n", "@echo off", "cd /d \"%~dp0\"",
            ":a", "if not exist go1 (ping -n 2 127.0.0.1 >nul & goto a)", "echo header",
            ":b", "if not exist go2 (ping -n 2 127.0.0.1 >nul & goto b)", "type source.txt",
            ":c", "if not exist go3 (ping -n 2 127.0.0.1 >nul & goto c)", ""));
        void Go(int n) => File.WriteAllText(Path.Combine(_dir, "go" + n), "");
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c \"\"{bat}\"\"") { CreateNoWindow = true };

        var (s, err) = await StandbyStream.StartProcessAsync(psi, "gb_test_disk", CancellationToken.None);
        Assert.Null(err);
        using var stream = s!;
        var tried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stream.OpenSegment = _ => new FullDisk(tried);
        stream.BeginSegment(Path.Combine(_dir, "full.csv"));
        Go(1);
        await tried.Task.WaitAsync(TimeSpan.FromSeconds(30));                      // the first line arrived and could not be written
        var ex = await Assert.ThrowsAsync<IOException>(() => stream.EndSegmentAsync());
        Assert.Contains("not enough space", ex.Message);
        Assert.True(stream.Alive);

        stream.OpenSegment = null;
        var csv = Path.Combine(_dir, "next.csv");
        stream.BeginSegment(csv);
        Go(2);
        int Written()
        {
            using var r = new StreamReader(new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            int n = 0; while (r.ReadLine() is not null) n++;
            return n;
        }
        for (int i = 0; i < 300 && Written() < lines + 1; i++) await Task.Delay(100);
        Assert.Equal(lines, await stream.EndSegmentAsync());                      // everything after the remembered header
        Assert.Equal(lines + 1, File.ReadAllLines(csv).Length);
        Go(3);
    }

    [Fact]
    public async Task TheHelperHostReportsADeadCaptureAndADeadHelper()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var die = new TaskCompletionSource();
        // a stand-in helper: accepts the standby request, reports the capture dead, then disappears
        async Task FakeHelper(string pipeName)
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(10000);
            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteLineAsync("""{"event":"ready"}""");
            await reader.ReadLineAsync();
            await writer.WriteLineAsync("""{"event":"standby","ok":true,"msg":""}""");
            await writer.WriteLineAsync("""{"event":"standby-exited","code":9,"log":"gone"}""");
            await die.Task;
        }
        await using var host = await HelperCaptureHost.ConnectAsync(cts.Token, (pipe, _) => Task.Run(() => FakeHelper(pipe)));
        var exits = new ConcurrentQueue<CaptureExit>();
        host.StandbyExited += exits.Enqueue;
        Assert.Null(await host.StartStandbyAsync(new CaptureRequest("gb_test_fake", "", Array.Empty<string>(), 0, AllProcesses: true, Standby: true), cts.Token));
        await Wait.Until(() => exits.Count == 1);
        Assert.False(host.StandbyAlive);
        Assert.True(host.Connected);
        die.SetResult();
        await Wait.Until(() => exits.Count == 2);
        Assert.False(host.Connected);
        Assert.Equal(new[] { 9, -2 }, exits.Select(e => e.ExitCode));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.EndSegmentAsync(cts.Token));
    }
}
