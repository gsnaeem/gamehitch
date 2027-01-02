using System.IO;
using System.Net.Http;
using System.Text;
using GameHitch.Core;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;
using GameHitch.Platform;
using GameHitch.Platform.Changes;
using GameHitch.Platform.Config;
using GameHitch.Platform.Discovery;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.App;

/// <summary>The outside world, so tests and the screenshot tool can replace it.</summary>
public sealed record Outside
{
    public static readonly Func<IHotkey> DefaultHotkey = () => new GlobalHotkey();
    public Func<IHotkey> Hotkey { get; init; } = DefaultHotkey;
    /// <summary>Second global shortcut for timed tests. When null, uses a real global hotkey only when <see cref="Hotkey"/> is default.</summary>
    public Func<IHotkey>? TimedTestHotkey { get; init; }
    public Func<IClock> Clock { get; init; } = () => SystemClock.Instance;
    public Func<ITickSource> TickSource { get; init; } = () => new DispatcherTickSource();
    public Func<ISounds> Sounds { get; init; } = () => new WavSounds();
    public Func<IStartup> Startup { get; init; } = () => new RunKeyStartup();
    public Func<HardwareInfo> Hardware { get; init; } = SystemInfo.GetHardware;
    public Func<bool> Direct { get; init; } = Elevation.CanRunPresentMonDirectly;
    public Func<bool> PendingSignOut { get; init; } = () => !Elevation.InPerformanceLogUsers() && GroupMembership.ListedAsPerformanceLogUser();
    /// <summary>Null: the real capture through the bundled frame reader.</summary>
    public Func<Action<string>, Func<CancellationToken, Task<ICaptureHost>>>? Capture { get; init; }
    /// <summary>Where the downloaded list and the user's chosen files are kept; null: GameHitch's data folder.</summary>
    public string? SettingsData { get; init; }
    /// <summary>Null: the real user folders, registry and network.</summary>
    public UserFolders? Folders { get; init; }
    public ICurrentUserRegistry? Registry { get; init; }
    public HttpMessageHandler? CatalogueHandler { get; init; }
    public CatalogueLimits? CatalogueLimits { get; init; }
    public Func<IReadOnlyCollection<string>> RunningPrograms { get; init; } = SettingsRecorder.RunningPrograms;
    public SettingsTiming SettingsTiming { get; init; } = new();
    /// <summary>The open-file dialog; null when the player cancels.</summary>
    public Func<string?> PickFile { get; init; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Pick the game's settings file", CheckFileExists = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };
    /// <summary>AI agent detection and MCP setup; null uses this PC's real agent folders and commands.</summary>
    public Func<IAgentConnector>? Agents { get; init; }
    /// <summary>What is known about game settings: what they affect and cost.</summary>
    public ITuningTable Tuning { get; init; } = DefaultTuning.Table;
    /// <summary>The installed games; null looks through this PC's stores.</summary>
    public Func<List<GameRecord>>? Games { get; init; }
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
    public ITuningTable Tuning => Outside.Tuning;
    /// <summary>What timed tests have measured for each game, for the target frame rate plan.</summary>
    public CalibrationStore Calibration { get; }
    public AppSettings Settings { get; } = AppSettings.Load();
    public ProfileRepository Profiles { get; } = ProfileRepository.Installed();
    public RecordingStore Store { get; } = new();
    public IHotkey Hotkey { get; }
    public IHotkey TimedTestHotkey { get; }
    public IClock Clock { get; }
    public ISounds Sounds { get; }
    public IStartup Startup { get; }
    public Recorder Recorder { get; }
    public IReadOnlyList<GameRecord> Games { get; set; } = Array.Empty<GameRecord>();
    public List<(GameRecord game, ProfileBinding bind)> Bound { get; private set; } = new();

    /// <summary>Null until the graphics card and processor have been looked up (off the UI thread).</summary>
    public HardwareInfo? Hardware => _hardware.IsCompletedSuccessfully ? _hardware.Result : null;
    public Task<HardwareInfo> HardwareAsync => _hardware;

    public event Action? GamesChanged;

    public LudusaviCatalogue Catalogue { get; }
    public UserChoiceStore Choices { get; }
    public SettingsRecorder SettingsRecorder { get; }
    /// <summary>Suggested setting changes, and the only way one is written.</summary>
    public SettingChanges Changes { get; }
    /// <summary>True while a recording is being made or saved: no scanning and no downloading then.</summary>
    public bool Measuring => Recorder.State is RecorderState.Starting or RecorderState.Recording or RecorderState.Saving or RecorderState.Testing;

    public static string SessionLogPath => Path.Combine(AppPaths.Logs, "session.log");
    public string LogText { get { lock (_log) return string.Join(Environment.NewLine, _log); } }

    public AppServices(Outside? outside = null)
    {
        Outside = outside ?? new Outside();
        _file = new LogWriter(SessionLogPath);
        Hotkey = Outside.Hotkey();
        TimedTestHotkey = Outside.TimedTestHotkey?.Invoke()
            ?? (ReferenceEquals(Outside.Hotkey, Outside.DefaultHotkey) ? new GlobalHotkey() : new NoHotkey());
        Clock = Outside.Clock();
        Sounds = Outside.Sounds();
        Startup = Outside.Startup();
        _hardware = Task.Run(Outside.Hardware);
        Store.Log = Log;
        foreach (var e in Profiles.LoadErrors) Log("Profile error: " + e);
        var data = Outside.SettingsData ?? AppPaths.Root;
        Catalogue = new LudusaviCatalogue(data, Outside.CatalogueHandler, Outside.CatalogueLimits);
        Choices = new UserChoiceStore(data);
        Calibration = new CalibrationStore(Path.Combine(data, "calibration"));
        SettingsRecorder = new SettingsRecorder(Store, () => Games, g => Capturer(g).Capture(g), ProfileFor, () => Measuring,
                                                Outside.RunningPrograms, Outside.SettingsTiming);
        Recorder = new Recorder((Outside.Capture ?? Recorder.DefaultConnector)(Log), () => Games, () => _hardware.GetAwaiter().GetResult(), Store,
                                SettingsRecorder);
        Recorder.Log += Log;
        Changes = new SettingChanges(new ChangeStore(data), Tuning, Capturer, () => Settings.AllowSettingChanges, ProfileFor, Outside.RunningPrograms);
    }

    public void Log(string message)
    {
        var now = DateTime.Now;
        var line = $"{now:HH:mm:ss}  {message}";
        lock (_log) { _log.Enqueue(line); while (_log.Count > LogLines) _log.Dequeue(); }
        _file.Write($"{now:yyyy-MM-dd} {line}");
    }

    public void Play(Cue cue) { if (Settings.SoundsEnabled) Sounds.Play(cue, Settings.SoundVolume); }

    public GameHitch.Core.Profiles.GameProfile? ProfileFor(GameRecord game) => SettingsDigest.ProfileFor(game, Profiles.Profiles);

    /// <summary>A reader for one game's settings: the built-in places, those its profile names, and the list if allowed.</summary>
    public SettingsCapturer Capturer(GameRecord game) =>
        GameCapturer.For(game, Profiles.Profiles, Choices, Settings.LookUpSettingsLocations ? Catalogue : null, Outside.Folders, Outside.Registry);

    // ---- the public list of settings locations ---------------------------------------------------------------------
    private CancellationTokenSource _listCancel = new();
    private Task _listWork = Task.CompletedTask;

    /// <summary>Downloads the list if one is due and allowed. Does nothing while recording.</summary>
    public Task RefreshCatalogueAsync() => _listWork = Refresh(_listWork, _listCancel.Token);

    private async Task Refresh(Task before, CancellationToken cancel)
    {
        await before;
        try
        {
            if (!Settings.LookUpSettingsLocations || cancel.IsCancellationRequested) return;
            var result = await Catalogue.RefreshAsync(true, () => Measuring, cancel);
            if (result is CatalogueRefresh.Updated or CatalogueRefresh.Failed) Log("List of settings locations: " + result.ToString().ToLowerInvariant());
            // read it now, while idle, rather than in the middle of a recording
            if (!Measuring && !cancel.IsCancellationRequested) await Task.Run(Catalogue.Load);
        }
        catch (Exception ex) { Log("Updating the list of settings locations failed: " + ex.GetType().Name); }
    }

    /// <summary>The user's switch. Off stops any download and deletes the copy.</summary>
    public async Task SetCatalogueAsync(bool on)
    {
        Settings.LookUpSettingsLocations = on;
        Settings.Save();
        if (on)
        {
            if (_listCancel.IsCancellationRequested) _listCancel = new();
            await RefreshCatalogueAsync();
            return;
        }
        _listCancel.Cancel();
        await _listWork;
        if (Settings.LookUpSettingsLocations) return;             // switched back on meanwhile
        try { Catalogue.Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Couldn't delete the downloaded list."); }
    }

    public async Task RescanAsync()
    {
        var (games, bound) = await Task.Run(() =>
        {
            var found = Outside.Games?.Invoke() ?? _scanner.Scan(m => Log(m));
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
        if (Outside.Games is null) _watcher ??= StartWatcher();
        GamesChanged?.Invoke();
    }

    /// <summary>Saves recordings left unfinished by a crash (once the library is scanned, to name the game). Returns how many.</summary>
    public async Task<int> RecoverRecordingsAsync(Task scan)
    {
        try { await scan; } catch { /* recover without game names */ }
        try { return await Task.Run(() => RecordingRecovery.Run(Store, Games, () => _hardware.GetAwaiter().GetResult(), Log, () => Measuring)); }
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
        try { _watcher?.Dispose(); Hotkey.Dispose(); TimedTestHotkey.Dispose(); _listCancel.Cancel(); }
        catch (Exception ex) { Log("Shutdown: " + ex.Message); }
        await Recorder.DisposeAsync();
        _file.Dispose();
    }
}
