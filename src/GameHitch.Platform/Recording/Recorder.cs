using GameHitch.Core;
using GameHitch.Platform.Config;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Platform.Recording;

public enum RecorderState { NotArmed, Arming, Ready, Starting, Recording, Saving, Testing }

/// <summary>Optional metadata recorded with a capture run.</summary>
public sealed record RecordingOptions(int? TestSeconds = null, bool? TimerShown = null)
{
    /// <summary>The live overlay shown over the game during this recording.</summary>
    public OverlayLevel? Overlay { get; init; }
    /// <summary>Works out the numbers for the full overlay; null when it is not shown.</summary>
    public LiveFeed? Live { get; init; }
}

/// <summary>
/// Records PresentMon frame data for ALL processes from one hotkey press until the next (or a safety timeout), then picks the game's
/// process, saves the recording and raises <see cref="Saved"/>. It never launches, hooks, or opens a handle to any game:
/// it only reads Windows ETW frame events through the bundled PresentMon.
/// </summary>
public sealed class Recorder : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<ICaptureHost>> _connect;
    private readonly Func<IReadOnlyList<GameRecord>> _games;
    private readonly SettingsRecorder? _settings;
    private readonly Func<HardwareInfo> _hardware;
    private readonly RecordingStore _store;
    private readonly object _gate = new();

    private ICaptureHost? _host;
    private string _id = "", _csv = "";
    private DateTime _startedUtc;
    private CsvTail? _tail;
    private CancellationTokenSource? _pollCts;
    private TaskCompletionSource<RecordingMeta?>? _done;
    private SettingsRecorder.Session? _session;     // the game's settings around this recording
    private bool _diagnosed;
    private bool _segment;                          // this recording is a slice of the always-on capture
    private int _stopping;
    private CancellationTokenSource? _safetyCts;
    private FileStream? _marker;                    // held while a recording is unfinished (see RecordingStore.WriteMarker)
    private string? _writeError;                    // the recording's file could not be written completely
    private int? _testSeconds;                      // planned timed test length; null for a manual recording
    private bool? _timerShown;                      // whether the on-screen timer was shown during this recording
    private string? _overlayLevel;                  // the live overlay shown during this recording
    private LiveFeed? _feed;                        // the full overlay's numbers
    private bool _testCompletedRequested;           // true only when the timed test stopped at full length
    private bool _standbyLost;                      // true when the always-on capture died during the recording
    private TaskCompletionSource? _starting;
    private volatile bool _disposed;

    // the always-on capture: one user of the host's standby commands at a time, and a bounded restart after it dies
    private readonly SemaphoreSlim _standbyGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private long _standbySince;
    private int _restarts, _restarting;

    // is the always-on trace session still delivering? Each started capture has a number; only one seen healthy can be called broken
    private int _capture, _healthyCapture;
    private string? _captureLost;                   // why this recording can get no frames
    private string? _endedEarly;                    // why this recording was stopped for the player
    private const string LostMessage = "GameHitch stopped receiving frames. Close the game, restart GameHitch, then start the game.";
    private const string EndedMessage = "GameHitch stopped receiving frames, so the recording ended early. What was captured is saved.";

    /// <summary>A recording without a single frame row for this long raises <see cref="NoFrames"/>.</summary>
    public TimeSpan NoFramesAfter { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Frames that stop for this long during a recording get the capture looked at.</summary>
    public TimeSpan StallAfter { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>How soon after the always-on capture starts it is first looked at, and how often while idle after that.</summary>
    public TimeSpan BaselineAfter { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan HealthEvery { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan HealthTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan PollEvery { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Waits before each attempt to restart an always-on capture that died. When used up, the next recording tries again.</summary>
    public IReadOnlyList<TimeSpan> RestartDelays { get; set; } = new[] { 2, 10, 30, 120 }.Select(s => TimeSpan.FromSeconds(s)).ToArray();
    /// <summary>A capture that ran at least this long before dying gets the full set of restart attempts again.</summary>
    public TimeSpan StableAfter { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>How long closing the app waits for a recording to be saved. A longer one is recovered at the next start.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>True while the always-on PresentMon is running (started when the recorder was armed).</summary>
    public bool AlwaysOn => _host?.StandbyAlive == true;
    /// <summary>True once the running capture's trace session has been looked at and found delivering.</summary>
    public bool CaptureSeenHealthy => AlwaysOn && Volatile.Read(ref _healthyCapture) == Volatile.Read(ref _capture);

    public RecorderState State { get; private set; } = RecorderState.NotArmed;
    public event Action<RecorderState>? StateChanged;
    public event Action<LiveStats, double>? Live;                    // stats, elapsed seconds
    public event Action<RecordingMeta>? Saved;
    public event Action<string>? Log;
    public event Action<Exception>? Failed;
    /// <summary>The recording has had no frames for <see cref="NoFramesAfter"/> (raised at most once per recording).</summary>
    public event Action? NoFrames;
    /// <summary>The recording was stopped and saved because frames stopped coming; says so in the player's words.</summary>
    public event Action<string>? EndedEarly;

    /// <summary>Hardware readings while recording (telemetry.csv).</summary>
    public bool CollectTelemetry { get; set; } = true;
    private HardwareSampler? _sampler;

    public Recorder(Func<CancellationToken, Task<ICaptureHost>> connect, Func<IReadOnlyList<GameRecord>> games, Func<HardwareInfo> hardware,
                    RecordingStore store, SettingsRecorder? settings = null)
    {
        _connect = connect; _games = games; _hardware = hardware; _store = store; _settings = settings;
        if (_settings is not null) _settings.Log ??= m => Log?.Invoke(m);
        _store.Log ??= m => Log?.Invoke(m);
    }

    public static Func<CancellationToken, Task<ICaptureHost>> DefaultConnector(Action<string> log) => async ct =>
    {
        if (!File.Exists(AppPaths.PresentMonExe)) throw new FileNotFoundException($"PresentMon.exe not found at {AppPaths.PresentMonExe}");
        if (Elevation.CanRunPresentMonDirectly()) { log("Running PresentMon directly (already elevated / in Performance Log Users)."); return new DirectCaptureHost(); }
        log("PresentMon needs administrator rights to read ETW events. Windows will ask once (UAC).");
        var host = await HelperCaptureHost.ConnectAsync(ct);
        log("Elevated capture helper connected.");
        return host;
    };

    private void Set(RecorderState s) { State = s; Notify(); }

    private void Notify()
    {
        try { StateChanged?.Invoke(State); }
        catch (Exception ex) { Log?.Invoke("State update failed: " + ex.Message); }    // a listener must not leave a recording half-done
    }

    private bool TryMove(RecorderState from, RecorderState to)
    {
        lock (_gate) { if (State != from || _disposed) return false; State = to; }
        Notify();
        return true;
    }

    /// <summary>Do the admin prompt up front (at app start), never in the middle of a game.</summary>
    public async Task ArmAsync(CancellationToken ct = default)
    {
        if (!TryMove(RecorderState.NotArmed, RecorderState.Arming)) return;
        try { _host = await _connect(ct); }
        catch { _host = null; Set(RecorderState.NotArmed); throw; }
        var host = _host;
        host.StandbyExited += exit => OnStandbyExited(host, exit);
        _restarts = 0;
        await TryStandbyAsync();
        if (host.Connected) Set(RecorderState.Ready);
        else Disarm();
    }

    /// <summary>The helper is gone. Arming again shows a UAC prompt, so only the user may ask for it.</summary>
    private void Disarm() { DropHost(); Set(RecorderState.NotArmed); }

    private void DropHost()
    {
        var host = _host; _host = null;
        if (host is not null) _ = Task.Run(async () => { try { await host.DisposeAsync(); } catch { } });
    }

    /// <summary>
    /// Starts the always-on PresentMon if it isn't running. Its trace session then exists BEFORE any game starts, which is what lets
    /// games whose anti-cheat blocks new trace sessions (Battlefield 6 / EA Javelin) be recorded, as many times as you like.
    /// </summary>
    private async Task<bool> TryStandbyAsync()
    {
        await _standbyGate.WaitAsync();
        try { return await StartStandbyLockedAsync(); }
        finally { _standbyGate.Release(); }
    }

    private async Task<bool> StartStandbyLockedAsync()
    {
        if (_host is null || _disposed) return false;
        if (_host.StandbyAlive) return true;
        try
        {
            var req = new CaptureRequest(EtwSessions.NewSessionName(), Path.Combine(AppPaths.Captures, "standby.csv"),
                                         Array.Empty<string>(), 0, AllProcesses: true, ExcludeSystem: true, Standby: true);
            var err = await _host.StartStandbyAsync(req, CancellationToken.None);
            if (err is null)
            {
                _standbySince = Environment.TickCount64;
                var host = _host; int capture = Interlocked.Increment(ref _capture);
                _ = Task.Run(() => MonitorAsync(host, capture));
                Log?.Invoke("Always-on capture running: recordings start instantly, and games with strict anti-cheat (e.g. Battlefield 6) can be recorded because the trace started before the game.");
                return true;
            }
            Log?.Invoke("Always-on capture could not start: " + err +
                        (err.Contains("access denied", StringComparison.OrdinalIgnoreCase)
                            ? " — if a game with strict anti-cheat (e.g. Battlefield 6) is running, close it, restart GameHitch, then start the game." : ""));
        }
        catch (Exception ex) { Log?.Invoke("Always-on capture could not start: " + ex.Message); }
        return false;
    }

    private void OnStandbyExited(ICaptureHost host, CaptureExit exit)
    {
        if (_disposed || !ReferenceEquals(host, _host)) return;
        var output = string.IsNullOrWhiteSpace(exit.Log) ? "" : " Output: " + exit.Log.Trim().Replace("\r", "").Replace("\n", " | ");
        Log?.Invoke((host.Connected ? "The always-on capture stopped" : "The elevated capture helper stopped") + $" (exit code {exit.ExitCode}).{output}");
        // while recording, PollAsync saves what there is and FinalizeAsync sorts out the state
        if (!host.Connected)
        {
            bool idle;
            lock (_gate) { idle = State == RecorderState.Ready; if (idle) State = RecorderState.NotArmed; }   // no start can slip in
            if (idle) { Log?.Invoke("Click Arm recorder to start it again."); DropHost(); Notify(); }
            return;
        }
        if (State == RecorderState.Ready) Notify();                 // same state, but AlwaysOn changed: let the UI redraw
        BeginRestart(host);
    }

    private void BeginRestart(ICaptureHost host)
    {
        if (Environment.TickCount64 - _standbySince >= StableAfter.TotalMilliseconds) _restarts = 0;
        if (Interlocked.Exchange(ref _restarting, 1) == 0) _ = Task.Run(() => RestartStandbyAsync(host));
    }

    // ---- health of the always-on capture -----------------------------------------------------------------------------
    /// <summary>Looks at one capture soon after it starts, then now and then while idle, until it is replaced.</summary>
    private async Task MonitorAsync(ICaptureHost host, int capture)
    {
        bool Current() => !_disposed && ReferenceEquals(host, _host) && capture == Volatile.Read(ref _capture) && host.StandbyAlive;
        try
        {
            await Task.Delay(BaselineAfter, _lifetime.Token);
            if (!Current()) return;
            var health = await ProbeAsync(host);                                  // the baseline: whatever the recorder is doing
            while (Current())
            {
                if (health == CaptureHealth.Broken && State == RecorderState.Ready) { await RepairIdleAsync(host, capture); return; }
                await Task.Delay(HealthEvery, _lifetime.Token);
                health = Current() && State == RecorderState.Ready ? await ProbeAsync(host) : CaptureHealth.Unknown;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log?.Invoke("Checking the always-on capture failed: " + ex.Message); }
    }

    /// <summary>Broken only for a capture that was seen healthy before; anything unclear is Unknown.</summary>
    private async Task<CaptureHealth> ProbeAsync(ICaptureHost host)
    {
        int capture = Volatile.Read(ref _capture);
        CaptureHealth seen;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            limit.CancelAfter(HealthTimeout);
            var ct = limit.Token;
            seen = await Task.Run(() => host.CheckStandbyAsync(ct), CancellationToken.None).WaitAsync(ct);
        }
        catch (Exception) { return CaptureHealth.Unknown; }
        if (_disposed || capture != Volatile.Read(ref _capture) || !host.StandbyAlive) return CaptureHealth.Unknown;
        if (seen == CaptureHealth.Healthy) Volatile.Write(ref _healthyCapture, capture);
        return seen == CaptureHealth.Broken && Volatile.Read(ref _healthyCapture) != capture ? CaptureHealth.Unknown : seen;
    }

    private async Task RepairIdleAsync(ICaptureHost host, int capture)
    {
        await _standbyGate.WaitAsync(_lifetime.Token);
        try
        {
            if (_disposed || State != RecorderState.Ready || !ReferenceEquals(host, _host) || capture != Volatile.Read(ref _capture)) return;
            Log?.Invoke("The always-on capture is no longer receiving frames. Restarting it.");
            await host.StopStandbyAsync(_lifetime.Token);
        }
        finally { _standbyGate.Release(); }
        Notify();
        BeginRestart(host);
    }

    /// <summary>Replaces a broken capture under a recording that has no frames yet. False: it could not be, so the recording must end.</summary>
    private async Task<bool> RepairRecordingAsync(ICaptureHost host)
    {
        await _standbyGate.WaitAsync();
        try
        {
            if (_disposed || State != RecorderState.Recording || PresentMonCsv.HasFrameRows(_csv)) return true;
            Log?.Invoke("The capture is receiving no frames. Restarting it and carrying on with this recording.");
            await host.StopStandbyAsync(CancellationToken.None);
            if (await StartStandbyLockedAsync())
            {
                await host.BeginSegmentAsync(_csv, CancellationToken.None);
                _tail = new CsvTail(_csv);
                return true;
            }
            if (_disposed) return true;
        }
        catch (Exception ex) { Log?.Invoke("Restarting the capture failed: " + ex.Message); }
        finally { _standbyGate.Release(); }
        _captureLost = LostMessage;
        return false;
    }

    private async Task RestartStandbyAsync(ICaptureHost host)
    {
        bool Wanted() => !_disposed && ReferenceEquals(host, _host) && host.Connected && !host.StandbyAlive;
        try
        {
            while (Wanted() && _restarts < RestartDelays.Count)
            {
                await Task.Delay(RestartDelays[_restarts], _lifetime.Token);
                while (Wanted() && State != RecorderState.Ready) await Task.Delay(500, _lifetime.Token);   // busy: not an attempt
                await _standbyGate.WaitAsync(_lifetime.Token);
                try
                {
                    if (!Wanted()) return;
                    if (State != RecorderState.Ready) continue;
                    _restarts++;
                    if (await StartStandbyLockedAsync() && State == RecorderState.Ready) Notify();
                }
                finally { _standbyGate.Release(); }
            }
            if (Wanted()) Log?.Invoke("Gave up restarting the always-on capture; the next recording will try again.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log?.Invoke("Restarting the always-on capture failed: " + ex.Message); }
        finally { Interlocked.Exchange(ref _restarting, 0); }
    }

    public async Task StartAsync(AppSettings settings, RecordingOptions? options = null)
    {
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (State != RecorderState.Ready || _disposed) throw new InvalidOperationException(State == RecorderState.NotArmed
                ? "The recorder isn't armed yet (admin approval needed). Open GameHitch and click “Arm recorder”."
                : $"Can't start a recording while {State}.");
            State = RecorderState.Starting;
            _starting = starting;
            _done = new TaskCompletionSource<RecordingMeta?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopping = 0;
            _captureLost = _endedEarly = null;
            _testSeconds = options?.TestSeconds;
            _timerShown = options?.TimerShown;
            _overlayLevel = options?.Overlay is { } level ? OverlayLevels.Key(level) : null;
            _feed = options?.Live;
            _testCompletedRequested = false;
            _standbyLost = false;
        }
        Notify();
        try
        {
            int maxMinutes;
            try
            {
                _id = RecordingStore.NewId(); _csv = _store.CsvPath(_id); _startedUtc = DateTime.UtcNow;
                _session = null;
                Settings(() => _session = _settings?.Begin());                             // reads in the background
                _writeError = null;
                try { _marker = _store.WriteMarker(_id, _startedUtc, _testSeconds, _timerShown, _overlayLevel); }
                catch (Exception ex) { Log?.Invoke("Could not write the recording marker: " + ex.Message); }
                maxMinutes = Math.Clamp(settings.MaxRecordMinutes, 1, 360);
                if (_testSeconds is int testSec)
                    maxMinutes = Math.Clamp(Math.Max(maxMinutes, (int)Math.Ceiling(testSec / 60.0) + 1), 1, 360);

                _segment = await TryStandbyAsync();
                if (_segment)
                {
                    // the normal path: no new trace session, just start keeping the always-on stream
                    await _host!.BeginSegmentAsync(_csv, CancellationToken.None);
                    Log?.Invoke("Recording from the always-on capture.");
                }
                else
                {
                    // fallback: a trace session just for this recording (fails while e.g. Battlefield 6 runs)
                    var req = new CaptureRequest(EtwSessions.NewSessionName(), _csv, Array.Empty<string>(),
                                                 maxMinutes * 60, AllProcesses: true, ExcludeSystem: true);
                    PresentMonArgs.Validate(req);
                    Log?.Invoke("PresentMon " + string.Join(" ", PresentMonArgs.Build(req).Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
                    await _host!.StartAsync(req, CancellationToken.None);
                }
            }
            catch
            {
                ReleaseMarker();
                DiscardIfEmpty();
                _done!.TrySetResult(null);
                if (_host is { Connected: false }) Disarm(); else Set(RecorderState.Ready);
                throw;
            }

            // Recording before anything can finalise it, so an instant PresentMon exit can't be overwritten by this state
            Set(RecorderState.Recording);
            StartTelemetry();
            _tail = new CsvTail(_csv);
            _pollCts = new CancellationTokenSource();
            _ = PollAsync(_pollCts.Token);
            if (_segment)
            {
                _safetyCts = new CancellationTokenSource();
                _ = SafetyStopAsync(maxMinutes, _safetyCts.Token);
            }
            else
            {
                var host = _host!;
                _ = Task.Run(async () =>
                {
                    CaptureExit exit;
                    try { exit = await host.WaitExitAsync(CancellationToken.None); }
                    catch (Exception ex)
                    {
                        Log?.Invoke("Lost track of PresentMon: " + ex.Message);
                        try { host.Stop(); } catch { }
                        exit = new CaptureExit(-1, ex.Message);
                    }
                    await FinalizeAsync(exit);
                });
            }
        }
        finally { starting.TrySetResult(); }
    }

    /// <summary>Settings are extra: whatever goes wrong with them, the recording carries on.</summary>
    private void Settings(Action act)
    {
        try { act(); }
        catch (Exception) { Log?.Invoke("Carrying on without the game's settings."); }
    }

    private void StartTelemetry()
    {
        if (!CollectTelemetry) return;
        try
        {
            IReadOnlyCollection<string> games = Array.Empty<string>();
            try { games = _games().SelectMany(g => g.ExeNames).ToList(); } catch { /* the summary still leaves out the recorded one */ }
            _sampler = new HardwareSampler(Path.Combine(_store.Root, _id, "telemetry.csv"), m => Log?.Invoke(m), new HardwareSampler.Options { Exclude = games });
        }
        catch (Exception ex) { Log?.Invoke("Recording without hardware readings: " + ex.Message); }
    }

    private void StopTelemetry() => Interlocked.Exchange(ref _sampler, null)?.Dispose();

    private void ReleaseMarker() { _marker?.Dispose(); _marker = null; }

    /// <summary>Removes the current recording's folder, but only if it holds no frames.</summary>
    private bool DiscardIfEmpty()
    {
        if (_id.Length == 0 || PresentMonCsv.HasFrameRows(_csv)) return false;
        try { _store.Delete(_id); } catch (Exception ex) { Log?.Invoke("Could not remove the empty recording folder: " + ex.Message); }
        return true;
    }

    private async Task SafetyStopAsync(int minutes, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(minutes), ct);
            Log?.Invoke($"Safety stop: the recording reached {minutes} min.");
            await StopAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log?.Invoke("Safety stop failed: " + ex.Message); }
    }

    /// <summary>Feeds the live numbers and watches that frames keep arriving.</summary>
    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PollEvery);
        long rows = 0, rowsAtCheck = 0, since = Environment.TickCount64;           // since: the last new row, or the start
        bool warned = false, stallChecked = false;
        var host = _host!;
        var check = _segment ? ProbeAsync(host) : null;                            // on its own: the start is not held up
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_tail?.Poll() is { } live)
                {
                    Settings(() => _session?.Observe(live.Process));
                    Live?.Invoke(WithOverlay(live), (DateTime.UtcNow - _startedUtc).TotalSeconds);
                }
                if (_segment && _host is { StandbyAlive: false })
                {
                    Log?.Invoke("The always-on capture stopped unexpectedly; saving what was recorded.");
                    _standbyLost = true;
                    _ = StopAsync();
                    return;
                }

                long now = _tail?.Accumulator?.Rows ?? 0;
                var quiet = TimeSpan.FromMilliseconds(Environment.TickCount64 - since);
                if (now > rows) { rows = now; since = Environment.TickCount64; stallChecked = false; }
                else if (rows == 0 && !warned && quiet >= NoFramesAfter)
                {
                    warned = true;
                    Log?.Invoke($"No frames after {NoFramesAfter.TotalSeconds:0.#} s of recording.");
                    try { NoFrames?.Invoke(); }
                    catch (Exception ex) { Log?.Invoke("Showing the warning failed: " + ex.Message); }
                    if (_segment) check ??= ProbeAsync(host);
                }
                else if (rows > 0 && !stallChecked && _segment && check is null && quiet >= StallAfter)
                {
                    stallChecked = true; rowsAtCheck = rows;
                    Log?.Invoke($"No new frames for {StallAfter.TotalSeconds:0.#} s.");
                    check = ProbeAsync(host);
                }

                if (check is not { IsCompleted: true }) continue;
                var health = await check; check = null;
                if (health != CaptureHealth.Broken || rows != rowsAtCheck || ct.IsCancellationRequested) continue;
                if (rows == 0)
                {
                    if (await RepairRecordingAsync(host)) { since = Environment.TickCount64; continue; }
                }
                else
                {
                    Log?.Invoke("The capture is receiving no frames; saving what was recorded.");
                    _endedEarly = EndedMessage;
                }
                _ = StopAsync();
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The overlay is extra: whatever goes wrong with its numbers, the recording carries on without them.</summary>
    private LiveStats WithOverlay(LiveStats live)
    {
        if (_feed is not { } feed || _tail?.Accumulator is not { } frames) return live;
        try { return live with { Overlay = feed.Read(frames, _games()) }; }
        catch (Exception ex)
        {
            _feed = null;
            Log?.Invoke("Carrying on without the live numbers: " + ex.Message);
            return live;
        }
    }

    /// <summary>Stops the recording and returns it once saved (or null if nothing was recorded).</summary>
    public async Task<RecordingMeta?> StopAsync(bool? testCompleted = null)
    {
        TaskCompletionSource<RecordingMeta?> done; bool first;
        lock (_gate)
        {
            if (_done is null || State is not (RecorderState.Recording or RecorderState.Saving)) return null;
            done = _done;
            first = State == RecorderState.Recording && _stopping == 0;                  // else: hotkey + safety stop, or already saving
            if (first)
            {
                _stopping = 1;
                State = RecorderState.Saving;
                if (_testSeconds is not null) _testCompletedRequested = testCompleted == true;
            }
        }
        if (!first) return await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
        Notify();
        Settings(() => _session?.Stopping());
        if (_segment)
        {
            // the always-on PresentMon keeps running; only this recording's slice is closed
            _safetyCts?.Cancel();
            await _standbyGate.WaitAsync();                         // not in the middle of the capture being replaced
            try { await _host!.EndSegmentAsync(CancellationToken.None); }
            catch (Exception ex) { _writeError = ex.Message; Log?.Invoke("Closing the recording file failed: " + ex.Message); }
            finally { _standbyGate.Release(); }
            _ = Task.Run(() => FinalizeAsync(new CaptureExit(0, "")));
        }
        else
        {
            try { _host?.Stop(); }                                  // PresentMon flushes in small chunks: losing the last few frames is harmless
            catch (Exception ex) { Log?.Invoke("Stopping PresentMon failed: " + ex.Message); }
        }
        return await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
    }

    /// <summary>The hotkey: stops a recording or starts one. A press while starting or saving is ignored.</summary>
    public Task ToggleAsync(AppSettings settings)
    {
        var state = State;
        if (state == RecorderState.Recording) return StopAsync();
        if (state is RecorderState.Ready or RecorderState.NotArmed) return StartAsync(settings);
        Log?.Invoke($"Hotkey ignored: the recorder is still {state.ToString().ToLowerInvariant()}.");
        return Task.CompletedTask;
    }

    private async Task FinalizeAsync(CaptureExit exit)
    {
        _pollCts?.Cancel();
        _safetyCts?.Cancel();
        bool announce;
        lock (_gate) { announce = State != RecorderState.Saving; State = RecorderState.Saving; }
        if (announce) Notify();
        RecordingMeta? meta = null;
        var session = _session;
        Settings(() => session?.Stopping());                                        // if the capture ended on its own
        try
        {
            await Task.Run(StopTelemetry);
            if (!_segment)
                Log?.Invoke($"PresentMon exited with code {exit.ExitCode}." + (string.IsNullOrWhiteSpace(exit.Log) ? "" : " Output: " + exit.Log.Trim().Replace("\r", "").Replace("\n", " | ")));
            if (!PresentMonCsv.HasFrameRows(_csv))
            {
                if (_segment)
                    throw new InvalidOperationException(_captureLost ?? _writeError ?? "No frames were captured between the two hotkey presses. Make sure the game was running and showing frames.");
                if (exit.ExitCode == 6 && !_diagnosed && _host is not null)
                {
                    // "failed to start trace session: access denied": find out WHY, once, and put it in the log
                    _diagnosed = true;
                    Log?.Invoke("PresentMon was refused (access denied). Running diagnostics to find out why — this takes ~15 s…");
                    try { Log?.Invoke("DIAGNOSTICS\n" + await _host.DiagnoseAsync(CancellationToken.None)); } catch (Exception dex) { Log?.Invoke("Diagnostics failed: " + dex.Message); }
                }
                throw new InvalidOperationException(exit.ExitCode == 6
                    ? "Windows refused to let PresentMon start its trace (error: access denied) even though it is running with administrator rights. " +
                      "Some anti-cheats (e.g. Battlefield 6's EA Javelin) block new traces while the game runs: close the game, restart GameHitch, then start the game. " +
                      "A diagnostic report was written to the log (Settings → Log file)."
                    : $"PresentMon recorded no frames (exit code {exit.ExitCode}). Make sure a game was running and presenting frames.\n{exit.Log}");
            }

            var set = await Task.Run(() => PresentMonCsv.ReadAll(_csv));
            bool? testCompleted = _testSeconds is null ? null
                : (_testCompletedRequested && _endedEarly is null && _writeError is null && _captureLost is null && !_standbyLost);
            var built = RecordingBuilder.Build(_id, _startedUtc, set, _games, _hardware, m => Log?.Invoke(m), captureMachine: true,
                                               testSeconds: _testSeconds, testCompleted: testCompleted, timerShown: _timerShown,
                                               overlayLevel: _overlayLevel);
            _store.Save(built);
            meta = built;
            ReleaseMarker();
            _store.DeleteMarker(_id);
            Log?.Invoke($"Saved recording {meta.Id}: {meta.Process}, {meta.Frames:N0} frames, {meta.DurationSec:0} s.");
            if (_writeError is not null) Log?.Invoke("That recording is incomplete. " + _writeError);
            try { Saved?.Invoke(meta); }
            catch (Exception ex) { Log?.Invoke("Showing the saved recording failed: " + ex.Message); }
            if (_endedEarly is { } why)
                try { EndedEarly?.Invoke(why); }
                catch (Exception ex) { Log?.Invoke("Showing the warning failed: " + ex.Message); }
            _ = RecordingFiles.Queue(_store, meta.Id, m => Log?.Invoke(m));       // in the background: Saved is not held up
            Settings(() => session?.Complete(built));                            // likewise; writes the files again when done
        }
        catch (Exception ex)
        {
            Log?.Invoke("Recording failed: " + ex.Message);
            ReleaseMarker();
            if (!DiscardIfEmpty())
                Log?.Invoke($"The captured frames were kept in {Path.GetDirectoryName(_csv)}; GameHitch will try to recover them the next time it starts.");
            Failed?.Invoke(ex);
        }
        finally
        {
            ReleaseMarker();
            _tail = null;
            _feed = null;                                               // lets go of the earlier tests' frames
            if (_host is { Connected: false }) Disarm();                // helper connection died
            else Set(RecorderState.Ready);
            _done?.TrySetResult(meta);
            if (_endedEarly is not null && _host is { } broken)         // repair it now, before the next recording
                _ = Task.Run(async () =>
                {
                    try { await RepairIdleAsync(broken, Volatile.Read(ref _capture)); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Log?.Invoke("Restarting the capture failed: " + ex.Message); }
                });
        }
    }

    /// <summary>Environment report from where PresentMon runs (token, trace sessions, anti-cheat, PresentMon variants). Runs only when idle.</summary>
    public async Task<string> DiagnoseAsync(CancellationToken ct = default)
    {
        if (!TryMove(RecorderState.Ready, RecorderState.Testing)) throw new InvalidOperationException("Arm the recorder first (State: " + State + ").");
        try
        {
            await _standbyGate.WaitAsync(ct);
            try { var r = await _host!.DiagnoseAsync(ct); Log?.Invoke("DIAGNOSTICS\n" + r); return r; }
            finally { _standbyGate.Release(); }
        }
        finally { EndTest(); }
    }

    private void EndTest()
    {
        if (_host is { Connected: false }) Disarm(); else Set(RecorderState.Ready);
    }

    /// <summary>Records every process for 6 s and reports what it saw, with no game involved: proves ETW access and the PresentMon flags work.</summary>
    public async Task<string> SelfTestAsync(CancellationToken ct = default)
    {
        if (!TryMove(RecorderState.Ready, RecorderState.Testing)) throw new InvalidOperationException("Arm the recorder first (State: " + State + ").");
        bool locked = false;
        try
        {
            await _standbyGate.WaitAsync(ct); locked = true;
            var csv = Path.Combine(AppPaths.Captures, $"selftest-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            var req = new CaptureRequest(EtwSessions.NewSessionName(), csv, Array.Empty<string>(), 6, AllProcesses: true);
            PresentMonArgs.Validate(req);
            Log?.Invoke("PresentMon " + string.Join(" ", PresentMonArgs.Build(req)));
            await _host!.StartAsync(req, ct);
            var exitTask = _host.WaitExitAsync(ct);
            if (await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(40), ct)) != exitTask) { _host.Stop(); throw new TimeoutException("PresentMon did not finish within 40 s."); }
            var exit = await exitTask;
            if (!string.IsNullOrWhiteSpace(exit.Log)) Log?.Invoke("PresentMon output: " + exit.Log.Trim().Replace("\r", "").Replace("\n", " | "));
            if (!File.Exists(csv)) return $"FAILED: PresentMon exited with code {exit.ExitCode} and wrote no file.\n{exit.Log}";
            var counts = PresentMonCsv.ProcessCounts(File.ReadAllLines(csv));
            if (counts.Count == 0) return $"PresentMon ran (exit {exit.ExitCode}) but saw no frames. Header: {File.ReadLines(csv).FirstOrDefault()}";
            return "OK — PresentMon is working. Frames seen in 6 s: " + string.Join(", ", counts.Take(6).Select(c => $"{c.app} {c.frames}"));
        }
        finally { if (locked) _standbyGate.Release(); EndTest(); }
    }

    private async Task FinishRecordingAsync(Task? starting)
    {
        if (starting is not null) await starting;
        if (State is RecorderState.Recording or RecorderState.Saving) await StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Task? starting;
        lock (_gate) { _disposed = true; starting = State == RecorderState.Starting ? _starting?.Task : null; }
        _lifetime.Cancel();
        try { await FinishRecordingAsync(starting).WaitAsync(ShutdownTimeout); }
        catch (Exception ex) { Log?.Invoke("Closing before the recording was saved; it will be recovered at the next start. " + ex.Message); }
        _pollCts?.Cancel();
        StopTelemetry();
        try { if (_settings is not null) await _settings.Idle.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception) { Log?.Invoke("Closing before the game's settings were saved."); }
        _settings?.Dispose();
        try { await RecordingFiles.Idle.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (Exception ex) { Log?.Invoke("Closing before the summary files were written; they will be added at the next start. " + ex.Message); }
        var host = _host; _host = null;
        if (host is null) return;
        try { await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception ex) { Log?.Invoke("Closing the capture failed: " + ex.Message); }
    }
}
