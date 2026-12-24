using GameBench.Core;
using GameBench.Platform.Config;
using GameBench.Platform.Engine;
using GameBench.Platform.Sys;
using GameBench.Platform.Telemetry;

namespace GameBench.Platform.Recording;

public enum RecorderState { NotArmed, Arming, Ready, Recording, Saving, Testing }

/// <summary>
/// Records PresentMon frame data for ALL processes from one hotkey press until the next (or a safety timeout), then picks the game's
/// process, saves the recording and raises <see cref="Saved"/>. It never launches, hooks, or opens a handle to any game:
/// it only reads Windows ETW frame events through the bundled PresentMon.
/// </summary>
public sealed class Recorder : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<ICaptureHost>> _connect;
    private readonly Func<IReadOnlyList<GameRecord>> _games;
    private readonly Func<Dictionary<string, SettingsSnapshot>>? _snapshots;
    private readonly Func<HardwareInfo> _hardware;
    private readonly RecordingStore _store;
    private readonly object _gate = new();

    private ICaptureHost? _host;
    private string _id = "", _csv = "";
    private DateTime _startedUtc;
    private CsvTail? _tail;
    private CancellationTokenSource? _pollCts;
    private TaskCompletionSource<RecordingMeta?>? _done;
    private Task<Dictionary<string, SettingsSnapshot>?>? _snapTask;
    private bool _diagnosed;
    private bool _segment;                          // this recording is a slice of the always-on capture
    private int _stopping;
    private CancellationTokenSource? _safetyCts;

    /// <summary>True while the always-on PresentMon is running (started when the recorder was armed).</summary>
    public bool AlwaysOn => _host?.StandbyAlive == true;

    public RecorderState State { get; private set; } = RecorderState.NotArmed;
    public event Action<RecorderState>? StateChanged;
    public event Action<LiveStats, double>? Live;                    // stats, elapsed seconds
    public event Action<RecordingMeta>? Saved;
    public event Action<string>? Log;
    public event Action<Exception>? Failed;

    public Recorder(Func<CancellationToken, Task<ICaptureHost>> connect, Func<IReadOnlyList<GameRecord>> games, Func<HardwareInfo> hardware,
                    RecordingStore store, Func<Dictionary<string, SettingsSnapshot>>? snapshots = null)
    { _connect = connect; _games = games; _hardware = hardware; _store = store; _snapshots = snapshots; }

    public static Func<CancellationToken, Task<ICaptureHost>> DefaultConnector(Action<string> log) => async ct =>
    {
        if (!File.Exists(AppPaths.PresentMonExe)) throw new FileNotFoundException($"PresentMon.exe not found at {AppPaths.PresentMonExe}");
        if (Elevation.CanRunPresentMonDirectly()) { log("Running PresentMon directly (already elevated / in Performance Log Users)."); return new DirectCaptureHost(); }
        log("PresentMon needs administrator rights to read ETW events. Windows will ask once (UAC).");
        var host = await HelperCaptureHost.ConnectAsync(ct);
        log("Elevated capture helper connected.");
        return host;
    };

    private void Set(RecorderState s) { State = s; StateChanged?.Invoke(s); }

    /// <summary>Do the admin prompt up front (at app start), never in the middle of a game.</summary>
    public async Task ArmAsync(CancellationToken ct = default)
    {
        if (State is not (RecorderState.NotArmed or RecorderState.Arming)) return;
        Set(RecorderState.Arming);
        try { _host = await _connect(ct); }
        catch { _host = null; Set(RecorderState.NotArmed); throw; }
        await TryStandbyAsync();
        Set(RecorderState.Ready);
    }

    /// <summary>
    /// Starts the always-on PresentMon if it isn't running. Its trace session then exists BEFORE any game starts, which is what lets
    /// games whose anti-cheat blocks new trace sessions (Battlefield 6 / EA Javelin) be recorded, as many times as you like.
    /// </summary>
    private async Task<bool> TryStandbyAsync()
    {
        if (_host is null) return false;
        if (_host.StandbyAlive) return true;
        try
        {
            var req = new CaptureRequest("gb_" + Guid.NewGuid().ToString("N")[..12], Path.Combine(AppPaths.Captures, "standby.csv"),
                                         Array.Empty<string>(), 0, AllProcesses: true, ExcludeSystem: true, Standby: true);
            var err = await _host.StartStandbyAsync(req, CancellationToken.None);
            if (err is null)
            {
                Log?.Invoke("Always-on capture running: recordings start instantly, and games with strict anti-cheat (e.g. Battlefield 6) can be recorded because the trace started before the game.");
                return true;
            }
            Log?.Invoke("Always-on capture could not start: " + err +
                        (err.Contains("access denied", StringComparison.OrdinalIgnoreCase)
                            ? " — if a game with strict anti-cheat (e.g. Battlefield 6) is running, close it, restart GameBench, then start the game." : ""));
        }
        catch (Exception ex) { Log?.Invoke("Always-on capture could not start: " + ex.Message); }
        return false;
    }

    public async Task StartAsync(AppSettings settings)
    {
        lock (_gate)
        {
            if (State != RecorderState.Ready) throw new InvalidOperationException(State == RecorderState.NotArmed
                ? "The recorder isn't armed yet (admin approval needed). Open GameBench and click “Arm recorder”."
                : $"Can't start a recording while {State}.");
            Set(RecorderState.Recording);
        }
        try
        {
            _id = RecordingStore.NewId(); _csv = _store.CsvPath(_id); _startedUtc = DateTime.UtcNow;
            _done = new TaskCompletionSource<RecordingMeta?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _snapTask = _snapshots is null ? null : Task.Run(() => (Dictionary<string, SettingsSnapshot>?)_snapshots());   // read configs right now, off the hot path
            _stopping = 0;
            int maxMinutes = Math.Clamp(settings.MaxRecordMinutes, 1, 360);

            _segment = await TryStandbyAsync();
            if (_segment)
            {
                // the normal path: no new trace session, just start keeping the always-on stream
                await _host!.BeginSegmentAsync(_csv, CancellationToken.None);
                Log?.Invoke("Recording from the always-on capture.");
                _safetyCts = new CancellationTokenSource();
                _ = SafetyStopAsync(maxMinutes, _safetyCts.Token);
            }
            else
            {
                // fallback: a trace session just for this recording (fails while e.g. Battlefield 6 runs)
                var req = new CaptureRequest("gb_" + Guid.NewGuid().ToString("N")[..12], _csv, Array.Empty<string>(),
                                             maxMinutes * 60, AllProcesses: true, ExcludeSystem: true);
                PresentMonArgs.Validate(req);
                Log?.Invoke("PresentMon " + string.Join(" ", PresentMonArgs.Build(req).Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
                await _host!.StartAsync(req, CancellationToken.None);
            }
        }
        catch { Set(RecorderState.Ready); throw; }

        _tail = new CsvTail(_csv);
        _pollCts = new CancellationTokenSource();
        _ = PollAsync(_pollCts.Token);
        if (!_segment)
        {
            var host = _host!;
            _ = Task.Run(async () => { var exit = await host.WaitExitAsync(CancellationToken.None); await FinalizeAsync(exit); });
        }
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

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_tail?.Poll() is { } live) Live?.Invoke(live, (DateTime.UtcNow - _startedUtc).TotalSeconds);
                if (_segment && _host is { StandbyAlive: false })
                {
                    Log?.Invoke("The always-on capture stopped unexpectedly; saving what was recorded.");
                    _ = StopAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Stops the recording and returns it once saved (or null if nothing was recorded).</summary>
    public async Task<RecordingMeta?> StopAsync()
    {
        if (State != RecorderState.Recording || _done is null) return null;
        var done = _done;
        if (Interlocked.Exchange(ref _stopping, 1) == 1) return await done.Task.WaitAsync(TimeSpan.FromMinutes(5));   // hotkey + safety stop
        if (_segment)
        {
            // the always-on PresentMon keeps running; only this recording's slice is closed
            _safetyCts?.Cancel();
            try { await _host!.EndSegmentAsync(CancellationToken.None); }
            catch (Exception ex) { Log?.Invoke("Closing the recording file failed: " + ex.Message); }
            _ = Task.Run(() => FinalizeAsync(new CaptureExit(0, "")));
        }
        else _host?.Stop();                                         // PresentMon flushes in small chunks: losing the last few frames is harmless
        return await done.Task.WaitAsync(TimeSpan.FromMinutes(5));
    }

    public Task ToggleAsync(AppSettings settings) => State == RecorderState.Recording ? StopAsync() : StartAsync(settings);

    private async Task FinalizeAsync(CaptureExit exit)
    {
        _pollCts?.Cancel();
        Set(RecorderState.Saving);
        RecordingMeta? meta = null;
        try
        {
            if (!_segment)
                Log?.Invoke($"PresentMon exited with code {exit.ExitCode}." + (string.IsNullOrWhiteSpace(exit.Log) ? "" : " Output: " + exit.Log.Trim().Replace("\r", "").Replace("\n", " | ")));
            if (!File.Exists(_csv) || new FileInfo(_csv).Length < 600)
            {
                if (_segment)
                    throw new InvalidOperationException("No frames were captured between the two hotkey presses. Make sure the game was running and showing frames.");
                if (exit.ExitCode == 6 && !_diagnosed && _host is not null)
                {
                    // "failed to start trace session: access denied": find out WHY, once, and put it in the log
                    _diagnosed = true;
                    Log?.Invoke("PresentMon was refused (access denied). Running diagnostics to find out why — this takes ~15 s…");
                    try { Log?.Invoke("DIAGNOSTICS\n" + await _host.DiagnoseAsync(CancellationToken.None)); } catch (Exception dex) { Log?.Invoke("Diagnostics failed: " + dex.Message); }
                }
                throw new InvalidOperationException(exit.ExitCode == 6
                    ? "Windows refused to let PresentMon start its trace (error: access denied) even though it is running with administrator rights. " +
                      "Some anti-cheats (e.g. Battlefield 6's EA Javelin) block new traces while the game runs: close the game, restart GameBench, then start the game. " +
                      "A diagnostic report was written to the log (Settings → Log file)."
                    : $"PresentMon recorded no frames (exit code {exit.ExitCode}). Make sure a game was running and presenting frames.\n{exit.Log}");
            }

            var set = await Task.Run(() => PresentMonCsv.ReadAll(_csv));
            var library = _games();
            var pick = ProcessPicker.Pick(set, library, out var game);
            var hw = _hardware();
            var snaps = _snapTask is null ? null : await _snapTask;
            meta = new RecordingMeta
            {
                Id = _id, CreatedUtc = _startedUtc, GameId = game?.Id ?? "", GameName = game?.Name ?? "", Process = pick.Name, Pid = pick.Pid, Swap = pick.Swap,
                DurationSec = pick.DurationSec, Frames = pick.Frames.Count, RefreshHz = hw.Display.MaxHzAtResolution, Gpu = hw.Gpu.Name, Cpu = hw.Cpu,
                Processes = set.Processes.Select(p => new ProcessInfo { Name = p.Name, Pid = p.Pid, Swap = p.Swap, Frames = p.Frames.Count, DurationSec = p.DurationSec }).ToList(),
                Settings = game is not null && snaps is not null && snaps.TryGetValue(game.Id, out var snap) ? snap : null,
            };
            meta.Title = $"{(meta.GameName.Length > 0 ? meta.GameName : meta.Process)} · {meta.CreatedUtc.ToLocalTime():MMM d, HH:mm}";
            try
            {
                var s = Core.Solver.FrameStats.Summarize(pick.Frames, meta.RefreshHz, Math.Min(3.0, pick.DurationSec / 4));
                meta.AvgFps = s.AvgFps; meta.P1Fps = s.P1Fps;
            }
            catch { /* too short to summarise: the list just shows no numbers */ }
            _store.Save(meta);
            Log?.Invoke($"Saved recording {meta.Id}: {meta.Process}, {meta.Frames:N0} frames, {meta.DurationSec:0} s.");
            Saved?.Invoke(meta);
        }
        catch (Exception ex)
        {
            Log?.Invoke("Recording failed: " + ex.Message);
            Failed?.Invoke(ex);
            try { _store.Delete(_id); } catch { }
        }
        finally
        {
            _tail = null;
            if (exit.ExitCode <= -2) { _host = null; Set(RecorderState.NotArmed); }   // helper connection died
            else Set(RecorderState.Ready);
            _done?.TrySetResult(meta);
        }
    }

    /// <summary>Environment report from where PresentMon runs (token, trace sessions, anti-cheat, PresentMon variants). Runs only when idle.</summary>
    public async Task<string> DiagnoseAsync(CancellationToken ct = default)
    {
        if (State != RecorderState.Ready) throw new InvalidOperationException("Arm the recorder first (State: " + State + ").");
        Set(RecorderState.Testing);
        try { var r = await _host!.DiagnoseAsync(ct); Log?.Invoke("DIAGNOSTICS\n" + r); return r; }
        finally { Set(RecorderState.Ready); }
    }

    /// <summary>Records every process for 6 s and reports what it saw, with no game involved: proves ETW access and the PresentMon flags work.</summary>
    public async Task<string> SelfTestAsync(CancellationToken ct = default)
    {
        if (State != RecorderState.Ready) throw new InvalidOperationException("Arm the recorder first (State: " + State + ").");
        Set(RecorderState.Testing);
        try
        {
            var csv = Path.Combine(AppPaths.Captures, $"selftest-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            var req = new CaptureRequest("gb_" + Guid.NewGuid().ToString("N")[..12], csv, Array.Empty<string>(), 6, AllProcesses: true);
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
        finally { Set(RecorderState.Ready); }
    }

    public async ValueTask DisposeAsync()
    {
        _pollCts?.Cancel();
        if (State == RecorderState.Recording) { try { await StopAsync(); } catch { } }
        if (_host is not null) await _host.DisposeAsync();
        _host = null;
    }
}
