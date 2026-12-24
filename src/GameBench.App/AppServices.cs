using System.IO;
using System.Text;
using GameBench.Core;
using GameBench.Platform;
using GameBench.Platform.Config;
using GameBench.Platform.Discovery;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;

namespace GameBench.App;

/// <summary>Everything the view models share: settings, hardware, the game library, the recorder, the logs.</summary>
public sealed class AppServices
{
    private readonly GameScanner _scanner = new();
    private readonly StringBuilder _log = new();
    private LibraryWatcher? _watcher;

    public AppSettings Settings { get; } = AppSettings.Load();
    public HardwareInfo Hardware { get; } = SystemInfo.GetHardware();
    public ProfileRepository Profiles { get; } = new(AppPaths.BundledProfiles, AppPaths.UserProfiles);
    public RecordingStore Store { get; } = new();
    public GlobalHotkey Hotkey { get; } = new();
    public Recorder Recorder { get; }
    public IReadOnlyList<GameRecord> Games { get; private set; } = Array.Empty<GameRecord>();
    public List<(GameRecord game, ProfileBinding bind)> Bound { get; private set; } = new();

    public event Action? GamesChanged;
    public event Action<string>? LogLine;

    public static string SessionLogPath => Path.Combine(AppPaths.Logs, "session.log");
    public string LogText { get { lock (_log) return _log.ToString(); } }

    public AppServices()
    {
        foreach (var e in Profiles.LoadErrors) Log("Profile error: " + e);
        Recorder = new Recorder(Recorder.DefaultConnector(Log), () => Games, () => Hardware, Store,
                                () => SettingsSnapshotter.Capture(Bound));
        Recorder.Log += Log;
    }

    public void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        lock (_log) _log.AppendLine(line);
        try
        {
            var f = new FileInfo(SessionLogPath);
            if (f.Exists && f.Length > 2_000_000) f.MoveTo(Path.Combine(AppPaths.Logs, $"session-{DateTime.Now:yyyyMMdd-HHmmss}.log"));
            File.AppendAllText(SessionLogPath, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}");
        }
        catch { /* logging must never break the app */ }
        Ui.Post(() => LogLine?.Invoke(line));
    }

    public async Task RescanAsync()
    {
        var games = await Task.Run(() => _scanner.Scan(m => Log(m)));
        var bound = new List<(GameRecord, ProfileBinding)>();
        foreach (var g in games)
        {
            var b = Profiles.Bind(g);
            g.ProfileId = b?.Profile.Id; g.ProfileVerified = b?.Profile.Verified ?? false;
            if (b is not null) bound.Add((g, b));
        }
        Games = games; Bound = bound;
        Log($"Found {games.Count} game(s): {string.Join(", ", games.Select(g => g.Name))}");
        _watcher ??= StartWatcher();
        GamesChanged?.Invoke();
    }

    /// <summary>Saves recordings left unfinished by a crash (once the library is scanned, to name the game). Returns how many.</summary>
    public async Task<int> RecoverRecordingsAsync(Task scan)
    {
        try { await scan; } catch { /* recover without game names */ }
        try { return await Task.Run(() => RecordingRecovery.Run(Store, Games, () => Hardware, Log)); }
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
    }
}
