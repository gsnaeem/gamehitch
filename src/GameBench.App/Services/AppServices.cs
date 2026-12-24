using System.IO;
using System.Text;
using GameBench.Core;
using GameBench.Platform;
using GameBench.Platform.Config;
using GameBench.Platform.Discovery;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

/// <summary>The outside world, so tests and the screenshot tool can replace it.</summary>
public sealed record Outside
{
    public Func<IHotkey> Hotkey { get; init; } = () => new GlobalHotkey();
    public Func<ISounds> Sounds { get; init; } = () => new WavSounds();
    public Func<IStartup> Startup { get; init; } = () => new RunKeyStartup();
    public Func<HardwareInfo> Hardware { get; init; } = SystemInfo.GetHardware;
    public Func<bool> Direct { get; init; } = Elevation.CanRunPresentMonDirectly;
    public Func<bool> PendingSignOut { get; init; } = () => !Elevation.InPerformanceLogUsers() && GroupMembership.ListedAsPerformanceLogUser();
    /// <summary>Null: the real capture through the bundled frame reader.</summary>
    public Func<Action<string>, Func<CancellationToken, Task<ICaptureHost>>>? Capture { get; init; }
}

/// <summary>Everything the view models share: settings, hardware, the game library, the recorder, the logs.</summary>
public sealed class AppServices
{
    private const int LogLines = 500;
    private readonly GameScanner _scanner = new();
    private readonly Queue<string> _log = new();
    private readonly LogWriter _file;
    private readonly Task<HardwareInfo> _hardware;
    private LibraryWatcher? _watcher;

    public Outside Outside { get; }
    public AppSettings Settings { get; } = AppSettings.Load();
    public ProfileRepository Profiles { get; } = new(AppPaths.BundledProfiles, AppPaths.UserProfiles);
    public RecordingStore Store { get; } = new();
    public IHotkey Hotkey { get; }
    public ISounds Sounds { get; }
    public IStartup Startup { get; }
    public Recorder Recorder { get; }
    public IReadOnlyList<GameRecord> Games { get; set; } = Array.Empty<GameRecord>();
    public List<(GameRecord game, ProfileBinding bind)> Bound { get; private set; } = new();

    /// <summary>Null until the graphics card and processor have been looked up (off the UI thread).</summary>
    public HardwareInfo? Hardware => _hardware.IsCompletedSuccessfully ? _hardware.Result : null;
    public Task<HardwareInfo> HardwareAsync => _hardware;

    public event Action? GamesChanged;

    public static string SessionLogPath => Path.Combine(AppPaths.Logs, "session.log");
    public string LogText { get { lock (_log) return string.Join(Environment.NewLine, _log); } }

    public AppServices(Outside? outside = null)
    {
        Outside = outside ?? new Outside();
        _file = new LogWriter(SessionLogPath);
        Hotkey = Outside.Hotkey();
        Sounds = Outside.Sounds();
        Startup = Outside.Startup();
        _hardware = Task.Run(Outside.Hardware);
        foreach (var e in Profiles.LoadErrors) Log("Profile error: " + e);
        Recorder = new Recorder((Outside.Capture ?? Recorder.DefaultConnector)(Log), () => Games, () => _hardware.GetAwaiter().GetResult(), Store,
                                () => SettingsSnapshotter.Capture(Bound));
        Recorder.Log += Log;
    }

    public void Log(string message)
    {
        var now = DateTime.Now;
        var line = $"{now:HH:mm:ss}  {message}";
        lock (_log) { _log.Enqueue(line); while (_log.Count > LogLines) _log.Dequeue(); }
        _file.Write($"{now:yyyy-MM-dd} {line}");
    }

    public void Play(Cue cue) { if (Settings.SoundsEnabled) Sounds.Play(cue, Settings.SoundVolume); }

    public async Task RescanAsync()
    {
        var (games, bound) = await Task.Run(() =>
        {
            var found = _scanner.Scan(m => Log(m));
            var bind = new List<(GameRecord, ProfileBinding)>();
            foreach (var g in found)
            {
                var b = Profiles.Bind(g);
                g.ProfileId = b?.Profile.Id; g.ProfileVerified = b?.Profile.Verified ?? false;
                if (b is not null) bind.Add((g, b));
            }
            return (found, bind);
        });
        Games = games; Bound = bound;
        Log($"Found {games.Count} game(s): {string.Join(", ", games.Select(g => g.Name))}");
        _watcher ??= StartWatcher();
        GamesChanged?.Invoke();
    }

    /// <summary>Saves recordings left unfinished by a crash (once the library is scanned, to name the game). Returns how many.</summary>
    public async Task<int> RecoverRecordingsAsync(Task scan)
    {
        try { await scan; } catch { /* recover without game names */ }
        try { return await Task.Run(() => RecordingRecovery.Run(Store, Games, () => _hardware.GetAwaiter().GetResult(), Log)); }
        catch (Exception ex) { Log("Recovering unfinished recordings failed: " + ex.Message); return 0; }
    }

    private LibraryWatcher StartWatcher()
    {
        var w = new LibraryWatcher(_scanner.Providers);
        w.Changed += () => Ui.Post(async () => await RescanAsync());
        return w;
    }

    public async Task ShutdownAsync()
    {
        // one failing part must not stop the recording from being saved
        try { _watcher?.Dispose(); Hotkey.Dispose(); }
        catch (Exception ex) { Log("Shutdown: " + ex.Message); }
        await Recorder.DisposeAsync();
        _file.Dispose();
    }
}
