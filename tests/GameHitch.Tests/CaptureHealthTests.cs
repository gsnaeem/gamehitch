using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using GameHitch.Core;
using GameHitch.Platform;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

/// <summary>An always-on host whose trace session can go quiet. Every new capture starts healthy.</summary>
internal sealed class HealthHost : ICaptureHost
{
    public volatile CaptureHealth Health = CaptureHealth.Healthy;
    public int Starts, Stops, Checks, Segments;
    public bool RefuseRestart;
    public Func<int, bool> HasFrames = _ => true;              // by the number of the capture
    public TaskCompletionSource<CaptureHealth>? Hold;          // a look that does not come back
    private string _csv = "";

    public string Description => "health";
    public bool StandbyAlive { get; private set; }
    public Task StartAsync(CaptureRequest request, CancellationToken ct) => throw new InvalidOperationException("no one-off capture expected");
    public Task<CaptureExit> WaitExitAsync(CancellationToken ct) => new TaskCompletionSource<CaptureExit>().Task;
    public void Stop() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct)
    {
        if (RefuseRestart && Starts > 0) return Task.FromResult<string?>("access denied");
        Health = CaptureHealth.Healthy;
        StandbyAlive = true;
        Interlocked.Increment(ref Starts);
        return Task.FromResult<string?>(null);
    }
    public Task StopStandbyAsync(CancellationToken ct) { StandbyAlive = false; Interlocked.Increment(ref Stops); return Task.CompletedTask; }
    public Task<CaptureHealth> CheckStandbyAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Checks);
        return Hold?.Task ?? Task.FromResult(Health);
    }
    public Task BeginSegmentAsync(string csvPath, CancellationToken ct)
    {
        _csv = csvPath;
        if (HasFrames(Starts)) WriteFrames();
        else File.WriteAllText(csvPath, Synth.Header + "\n");
        Interlocked.Increment(ref Segments);
        return Task.CompletedTask;
    }
    public void WriteFrames() => Synth.WriteCsv(_csv, new[] { new Synth.Segment(10, 6.0, 4.0) }, app: "bf6.exe", pid: 4242);
    public Task<long> EndSegmentAsync(CancellationToken ct) => Task.FromResult(0L);
}

public class CaptureHealthTests : IDisposable
{
    private readonly RecordingStore _store = new(Path.Combine(AppPaths.Recordings, "health-" + Guid.NewGuid().ToString("N")));
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ConcurrentQueue<Exception> _failed = new();
    private int _warnings, _lives;
    public void Dispose() { try { Directory.Delete(_store.Root, true); } catch { } }

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    private async Task<Recorder> Armed(HealthHost host, Action<Recorder>? set = null)
    {
        var rec = new Recorder(_ => Task.FromResult<ICaptureHost>(host), () => Array.Empty<GameRecord>(),
                               () => new(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")), _store)
        {
            CollectTelemetry = false, BaselineAfter = Ms(1), HealthEvery = Never, PollEvery = Ms(10), NoFramesAfter = Never, StallAfter = Never,
            RestartDelays = new[] { Ms(10) },
        };
        set?.Invoke(rec);
        rec.Log += _log.Enqueue;
        rec.Failed += _failed.Enqueue;
        rec.NoFrames += () => Interlocked.Increment(ref _warnings);
        rec.Live += (_, _) => Interlocked.Increment(ref _lives);
        await rec.ArmAsync();
        return rec;
    }

    [Fact]
    public async Task ABrokenCaptureIsRepairedWhileIdle()
    {
        var host = new HealthHost();
        var rec = await Armed(host, r => r.HealthEvery = Ms(10));
        await Wait.Until(() => rec.CaptureSeenHealthy);
        host.Health = CaptureHealth.Broken;
        await Wait.Until(() => host.Starts == 2 && rec.CaptureSeenHealthy);
        Assert.Equal(1, host.Stops);
        Assert.Equal(RecorderState.Ready, rec.State);
        Assert.Contains(_log, l => l.Contains("no longer receiving frames"));
        await rec.DisposeAsync();
    }

    [Theory]
    [InlineData(CaptureHealth.Unknown)]
    [InlineData(CaptureHealth.Broken)]          // never seen healthy: it proves nothing
    public async Task AnUnclearAnswerNeverRestartsAnything(CaptureHealth answer)
    {
        var host = new HealthHost { Hold = new TaskCompletionSource<CaptureHealth>() };
        host.Hold.SetResult(answer);
        var rec = await Armed(host, r => r.HealthEvery = Ms(5));
        await Wait.Until(() => host.Checks >= 5);
        Assert.Equal((1, 0), (host.Starts, host.Stops));
        await rec.DisposeAsync();
    }

    [Fact]
    public async Task ACaptureFoundBrokenWhenRecordingStartsIsReplacedAndTheRecordingSaved()
    {
        var host = new HealthHost { HasFrames = capture => capture > 1 };
        var rec = await Armed(host);
        await Wait.Until(() => rec.CaptureSeenHealthy);
        host.Health = CaptureHealth.Broken;
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => _lives > 0);
        Assert.Equal((2, 1, 2), (host.Starts, host.Stops, host.Segments));
        var meta = await rec.StopAsync();
        Assert.NotNull(meta);
        Assert.Equal("bf6.exe", meta!.Process);
        Assert.Empty(_failed);
    }

    [Fact]
    public async Task WhenTheReplacementIsRefusedTheRecordingEndsAndSaysWhatToDo()
    {
        var host = new HealthHost { HasFrames = _ => false, RefuseRestart = true };
        var rec = await Armed(host);
        await Wait.Until(() => rec.CaptureSeenHealthy);
        host.Health = CaptureHealth.Broken;
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => _failed.Count == 1 && rec.State == RecorderState.Ready);
        Assert.Equal("GameHitch stopped receiving frames. Close the game, restart GameHitch, then start the game.", _failed.Single().Message);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task NoFramesFromAHealthyCaptureWarnsOnceAndKeepsRecording()
    {
        var host = new HealthHost { HasFrames = _ => false };
        var rec = await Armed(host, r => r.NoFramesAfter = Ms(30));
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => _warnings == 1 && host.Checks >= 2);
        await Task.Delay(150);                                        // many times the limit: still one warning
        Assert.Equal((RecorderState.Recording, 1, 0), (rec.State, _warnings, host.Stops));
        host.WriteFrames();                                           // the game finished loading
        await Wait.Until(() => _lives > 0);
        Assert.NotNull(await rec.StopAsync());
    }

    [Fact]
    public async Task APauseInFramesWithAHealthyCaptureDoesNothing()
    {
        var host = new HealthHost();
        var rec = await Armed(host, r => { r.StallAfter = Ms(30); r.NoFramesAfter = Ms(30); });
        await Wait.Until(() => rec.CaptureSeenHealthy);
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => _log.Any(l => l.StartsWith("No new frames")) && host.Checks >= 3);
        await Task.Delay(150);
        Assert.Equal((RecorderState.Recording, 0, 0), (rec.State, _warnings, host.Stops));
        Assert.Single(_log, l => l.StartsWith("No new frames"));      // once for this pause
        Assert.NotNull(await rec.StopAsync());
    }

    [Fact]
    public async Task FramesThatStopOnABrokenCaptureEndTheRecordingAndKeepIt()
    {
        var host = new HealthHost();
        string? told = null;
        var rec = await Armed(host, r => r.StallAfter = Ms(200));
        rec.EndedEarly += why => told = why;
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => _lives > 0 && host.Checks >= 2);       // the baseline and the look at the start
        host.Health = CaptureHealth.Broken;
        await Wait.Until(() => told is not null && host.Starts == 2);  // saved, then the capture replaced
        Assert.Single(_store.List());
        Assert.Contains("What was captured is saved", told);
        await rec.DisposeAsync();
    }

    [Fact]
    public async Task ClosingDuringACheckDoesNotWaitForIt()
    {
        var host = new HealthHost { Hold = new TaskCompletionSource<CaptureHealth>() };
        var rec = await Armed(host, r => r.HealthTimeout = Never);
        await rec.StartAsync(new AppSettings());
        await Wait.Until(() => host.Checks >= 1);
        await rec.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(_store.List());
        host.Hold.SetResult(CaptureHealth.Broken);
        Assert.Equal((1, 0), (host.Starts, host.Stops));
    }
}

public class TraceSessionTests
{
    private const string Name = "gb_p1234_0123456789ab";
    private const string Listing = "Data Collector Set        Type      Status\n---\n" + Name + "     Trace     Running\n";

    [Theory]
    [InlineData(Listing, "Name: " + Name + "\nProvider Guid: {802ec45a-1e99-4b83-9920-87c98277ba9d}", CaptureHealth.Healthy)]
    [InlineData(Listing, "Name: " + Name + "\nStatus: Running", CaptureHealth.Broken)]
    [InlineData("NT Kernel Logger  Trace  Running\n", null, CaptureHealth.Broken)]
    [InlineData(Listing, null, CaptureHealth.Unknown)]
    [InlineData(Listing, "something else", CaptureHealth.Unknown)]
    [InlineData(null, null, CaptureHealth.Unknown)]
    [InlineData("", null, CaptureHealth.Unknown)]
    public void ASessionIsJudgedOnItsNameAndTheDisplayProvider(string? listing, string? detail, CaptureHealth expected) =>
        Assert.Equal(expected, EtwSessions.Classify(listing, detail, Name));

    [Theory]
    [InlineData("GameHitch", "testhost", true)]     // a running GameHitch, asked by another program
    [InlineData("gamehitch", "GameHitch", true)]
    [InlineData("testhost", "testhost", true)]
    [InlineData("notepad", "GameHitch", false)]     // a reused process id
    public void ALiveGameHitchAlwaysOwnsItsSession(string owner, string self, bool alive) =>
        Assert.Equal(alive, EtwSessions.IsOwnerName(owner, self));
}

/// <summary>The helper's side of the pipe, without PresentMon.</summary>
public class HelperHealthProtocolTests
{
    [Fact]
    public async Task AnUnknownCommandIsIgnoredAndWithNoCaptureTheAnswerIsUnknown()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var name = "gb-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var helper = Task.Run(() => CaptureHelper.RunAsync(name, Environment.ProcessId, "no-such-presentmon.exe"));
        await pipe.WaitForConnectionAsync(cts.Token);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false));
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        Assert.Contains("ready", await reader.ReadLineAsync(cts.Token));

        await writer.WriteLineAsync("""{"cmd":"something-new"}""");
        await writer.WriteLineAsync("""{"cmd":"health","id":7}""");
        Assert.Equal("""{"event":"health","id":7,"state":"Unknown"}""", await reader.ReadLineAsync(cts.Token));
        await writer.WriteLineAsync("""{"cmd":"standby-stop"}""");
        Assert.Equal("""{"event":"standby-stopped"}""", await reader.ReadLineAsync(cts.Token));
        await writer.WriteLineAsync("""{"cmd":"quit"}""");
        Assert.Equal(0, await helper.WaitAsync(cts.Token));
    }

    [Fact]
    public async Task TheHostAsksAndStopsThroughTheHelper()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await HelperCaptureHost.ConnectAsync(cts.Token,
            (pipe, pid) => _ = Task.Run(() => CaptureHelper.RunAsync(pipe, pid, "no-such-presentmon.exe")));
        Assert.Equal(CaptureHealth.Unknown, await host.CheckStandbyAsync(cts.Token));
        await host.StopStandbyAsync(cts.Token);
        Assert.False(host.StandbyAlive);
        Assert.Equal(0, await host.EndSegmentAsync(cts.Token));
    }
}
