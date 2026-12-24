using System.Diagnostics;
using GameBench.Core;
using GameBench.Core.Profiles;
using GameBench.Core.Settings;
using GameBench.Platform.SettingsCapture;

namespace GameBench.Platform.Recording;

public sealed record SettingsTiming
{
    /// <summary>No further candidate games are read once this has passed.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>How often to look whether the recorded game has closed.</summary>
    public TimeSpan ExitCheck { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Time for a closing game to finish writing its files.</summary>
    public TimeSpan ExitSettle { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ExitGiveUp { get; init; } = TimeSpan.FromHours(6);
}

/// <summary>
/// Looks at games' settings files around recordings. Everything runs in the background: nothing here can delay, break or
/// lose a recording. Games are only ever looked for by name in the list of running programs; none is opened.
/// </summary>
public sealed class SettingsRecorder : IDisposable
{
    private const int MaxCandidates = 4;

    private readonly RecordingStore _store;
    private readonly Func<IReadOnlyList<GameRecord>> _games;
    private readonly Func<GameRecord, GameSettingsSnapshot> _capture;
    private readonly Func<GameRecord, GameProfile?> _profile;
    private readonly Func<IReadOnlyCollection<string>> _running;
    private readonly Func<bool> _recording;
    private readonly SettingsTiming _timing;
    private readonly object _captureGate = new(), _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _watches = new();
    private Task _pending = Task.CompletedTask;
    private bool _disposed;

    public Action<string>? Log { get; set; }
    /// <summary>A recording's settings were saved or updated (its id).</summary>
    public event Action<string>? Changed;

    /// <param name="capture">Reads one game's settings (<see cref="SettingsCapturer.Capture"/>).</param>
    /// <param name="running">Names of the running programs, without ".exe".</param>
    /// <param name="recording">True while a recording is being made or saved: the later look waits.</param>
    public SettingsRecorder(RecordingStore store, Func<IReadOnlyList<GameRecord>> games, Func<GameRecord, GameSettingsSnapshot> capture,
        Func<GameRecord, GameProfile?> profile, Func<bool> recording, Func<IReadOnlyCollection<string>>? running = null, SettingsTiming? timing = null)
    {
        _store = store; _games = games; _capture = capture; _profile = profile; _recording = recording;
        _running = running ?? RunningPrograms;
        _timing = timing ?? new SettingsTiming();
    }

    public static IReadOnlyCollection<string> RunningPrograms()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
            using (p) names.Add(p.ProcessName);
        return names;
    }

    private static bool IsRunning(GameRecord game, IReadOnlyCollection<string> running) =>
        game.ExeNames.Any(x => running.Contains(Path.GetFileNameWithoutExtension(x), StringComparer.OrdinalIgnoreCase));

    /// <summary>Completes when the settings of every finished recording have been saved (not the later looks).</summary>
    public Task Idle { get { lock (_gate) return _pending; } }

    /// <summary>Games still waiting to be seen closing.</summary>
    public int Waiting { get { lock (_gate) return _watches.Count; } }

    private GameSettingsSnapshot? Capture(GameRecord game)
    {
        try { lock (_captureGate) return _capture(game); }
        catch (Exception) { Say("Couldn't read the game's settings."); return null; }      // the message could quote a path
    }

    private void Say(string message) { try { Log?.Invoke(message); } catch { } }

    /// <summary>A recording is starting: look at the settings of the known games that are running.</summary>
    public Session Begin() => new(this);

    public sealed class Session
    {
        private readonly SettingsRecorder _owner;
        private readonly Dictionary<string, (GameRecord Game, GameSettingsSnapshot? Start)> _start = new();
        private readonly Dictionary<string, GameSettingsSnapshot?> _end = new();
        private readonly object _gate = new();
        private bool _stopped;
        private Task _chain;

        internal Session(SettingsRecorder owner)
        {
            _owner = owner;
            _chain = Task.Run(() =>
            {
                try
                {
                    var running = owner._running();
                    var clock = Stopwatch.StartNew();
                    foreach (var game in owner._games().Where(g => IsRunning(g, running)).Take(MaxCandidates))
                    {
                        if (clock.Elapsed > owner._timing.Budget) break;
                        Add(game);
                    }
                }
                catch (Exception) { owner.Say("Couldn't look for running games."); }
            });
        }

        // never captures under the lock: stopping a recording must not wait for a slow file
        private void Add(GameRecord game)
        {
            lock (_gate)
                if (_stopped || _start.ContainsKey(game.Id) || _start.Count >= MaxCandidates) return;
            _owner.CancelWatch(game.Id);                      // it is running again: this recording takes over
            var captured = _owner.Capture(game);
            lock (_gate) _start[game.Id] = (game, captured);
        }

        /// <summary>The app the live numbers come from; a game started after recording began is picked up here.</summary>
        public void Observe(string process)
        {
            lock (_gate)
            {
                if (_stopped || !_chain.IsCompleted) return;
                _chain = Task.Run(() =>
                {
                    try
                    {
                        if (_owner._games().FirstOrDefault(g => g.ExeNames.Contains(process, StringComparer.OrdinalIgnoreCase)) is { } game) Add(game);
                    }
                    catch (Exception) { }
                });
            }
        }

        /// <summary>Recording stopped: take the second look now, while the saving happens. Safe to call twice.</summary>
        public void Stopping()
        {
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                _chain = _chain.ContinueWith(_ =>
                {
                    GameRecord[] games;
                    lock (_gate) games = _start.Values.Select(v => v.Game).ToArray();
                    foreach (var game in games)
                    {
                        var captured = _owner.Capture(game);
                        lock (_gate) _end[game.Id] = captured;
                    }
                }, TaskScheduler.Default);
            }
        }

        /// <summary>The recording is saved: keep the settings of its game and watch for the game closing.</summary>
        public Task Complete(RecordingMeta meta)
        {
            Stopping();
            Task chain;
            lock (_gate) chain = _chain;
            var work = chain.ContinueWith(_ => _owner.Save(meta, id =>
            {
                lock (_gate) return (_start.TryGetValue(id, out var s) ? s.Start : null, _end.GetValueOrDefault(id));
            }), TaskScheduler.Default);
            lock (_owner._gate) _owner._pending = Task.WhenAll(_owner._pending, work);
            return work;
        }
    }

    private void Save(RecordingMeta meta, Func<string, (GameSettingsSnapshot? Start, GameSettingsSnapshot? End)> taken)
    {
        try
        {
            if (meta.GameId.Length == 0 || _games().FirstOrDefault(g => g.Id == meta.GameId) is not { } game) return;
            var (start, end) = taken(game.Id);
            end ??= Capture(game);                                     // a game first noticed when saving
            if (!Write(meta.Id, _ => new CapturedSettings(meta.Process, start, end, null, Digest(game, start, end)))) return;
            Watch(meta.Id, game);
        }
        catch (Exception) { Say("Couldn't save the game's settings with the recording."); }
    }

    private Config.SettingsSnapshot? Digest(GameRecord game, GameSettingsSnapshot? start, GameSettingsSnapshot? end)
    {
        var profile = _profile(game);
        return SettingsDigest.Digest(start, profile) ?? SettingsDigest.Digest(end, profile);
    }

    private bool Write(string id, Func<CapturedSettings?, CapturedSettings?> change)
    {
        var dir = Path.Combine(_store.Root, id);
        lock (RecordingFiles.Gate)                                     // never recreates a deleted recording
        {
            if (!File.Exists(Path.Combine(dir, "recording.json"))) return false;
            if (change(CapturedSettings.Read(dir)) is not { } next) return false;
            next.Write(dir);
        }
        _ = RecordingFiles.Queue(_store, id, Say);
        try { Changed?.Invoke(id); } catch { }
        return true;
    }

    private void Watch(string id, GameRecord game)
    {
        var cancel = new CancellationTokenSource();
        lock (_gate)
        {
            if (_disposed) return;
            if (_watches.Remove(game.Id, out var old)) old.Cancel();
            _watches[game.Id] = cancel;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var clock = Stopwatch.StartNew();
                bool Closed() => !_recording() && !IsRunning(game, _running());
                while (clock.Elapsed < _timing.ExitGiveUp)
                {
                    await Task.Delay(_timing.ExitCheck, cancel.Token);
                    if (!File.Exists(Path.Combine(_store.Root, id, "recording.json"))) return;
                    if (!Closed()) continue;
                    await Task.Delay(_timing.ExitSettle, cancel.Token);
                    if (!Closed()) continue;
                    var later = Capture(game);
                    cancel.Token.ThrowIfCancellationRequested();
                    if (later is not null)
                        Write(id, now => now is null ? null : now with { AfterExit = later, Digest = now.Digest ?? Digest(game, later, null) });
                    return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { Say("Couldn't check whether the game has closed."); }
            finally
            {
                lock (_gate) if (_watches.TryGetValue(game.Id, out var mine) && mine == cancel) _watches.Remove(game.Id);
            }
        });
    }

    private void CancelWatch(string gameId)
    {
        lock (_gate) if (_watches.Remove(gameId, out var watch)) watch.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var w in _watches.Values) w.Cancel();
            _watches.Clear();
        }
    }
}
