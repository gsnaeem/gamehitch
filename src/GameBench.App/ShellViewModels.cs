using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using GameBench.Core;
using GameBench.Platform;
using GameBench.Platform.Config;
using GameBench.Platform.Discovery;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;

namespace GameBench.App;

public enum Page { Record, Recordings, Games, Settings }

public sealed class ShellViewModel : Observable
{
    public AppServices Services { get; }
    public RecorderViewModel Recorder { get; }
    public RecordingsViewModel Recordings { get; }
    public GamesViewModel Games { get; }
    public SettingsViewModel Settings { get; }

    public ShellViewModel(AppServices s)
    {
        Services = s;
        Recorder = new RecorderViewModel(s);
        Recordings = new RecordingsViewModel(s);
        Games = new GamesViewModel(s);
        Settings = new SettingsViewModel(s, Recorder);
        GoCommand = new RelayCommand(p => Go(Enum.Parse<Page>((string)p!)));
        Recorder.RecordingSaved += m => { Recordings.Reload(m.Id); Go(Page.Recordings); };
        Recorder.OpenRecording += m => { Recordings.Reload(m.Id); Go(Page.Recordings); };
        s.Recorder.StateChanged += _ => Ui.Post(() => Raise(nameof(RecorderBadge)));
    }

    public ICommand GoCommand { get; }

    private Page _page = Page.Record;
    public Page Page { get => _page; private set { Set(ref _page, value); foreach (var n in new[] { nameof(IsRecord), nameof(IsRecordings), nameof(IsGames), nameof(IsSettings) }) Raise(n); } }
    public bool IsRecord { get => Page == Page.Record; set { if (value) Go(Page.Record); } }
    public bool IsRecordings { get => Page == Page.Recordings; set { if (value) Go(Page.Recordings); } }
    public bool IsGames { get => Page == Page.Games; set { if (value) Go(Page.Games); } }
    public bool IsSettings { get => Page == Page.Settings; set { if (value) Go(Page.Settings); } }
    public void Go(Page p) => Page = p;

    public string RecorderBadge => Services.Recorder.State switch
    {
        RecorderState.Recording => "● Recording", RecorderState.Ready => "Ready", RecorderState.NotArmed => "Not armed", RecorderState.Saving => "Saving…", RecorderState.Starting => "Starting…", _ => "…",
    };

    public string SystemText =>
        $"{Services.Hardware.Gpu.Name}{(Services.Hardware.Gpu.VramGb > 0 ? $" · {Services.Hardware.Gpu.VramGb:0.#} GB" : "")}\n{Services.Hardware.Cpu}\n{Services.Hardware.RamGb:0} GB RAM\n{Services.Hardware.Display}";
}

public sealed class GameItemVm
{
    public GameRecord Game { get; }
    public ProfileBinding? Binding { get; }
    public GameItemVm(GameRecord g, ProfileBinding? b) { Game = g; Binding = b; }
    public string Name => Game.Name;
    public string Sub => $"{StoreName(Game.Store)} · {Game.Engine}";
    public string AcChip => Game.AntiCheat == AntiCheatKind.None ? "" : AntiCheatDetector.Describe(Game.AntiCheat);
    public bool HasAc => Game.AntiCheat != AntiCheatKind.None;
    public string SettingsChip => Binding is null ? "no settings snapshot" : "settings snapshot";
    public static string StoreName(Store s) => s switch { Store.Steam => "Steam", Store.Epic => "Epic", Store.Ea => "EA app", Store.Gog => "GOG", Store.Xbox => "Xbox", _ => "Folder" };
}

/// <summary>The Games page: what GameBench found, and how it will recognise each game's process in a recording.</summary>
public sealed class GamesViewModel : Observable
{
    private readonly AppServices _s;
    public ObservableCollection<GameItemVm> Items { get; } = new();
    public ICommand RescanCommand { get; }

    public GamesViewModel(AppServices s)
    {
        _s = s;
        RescanCommand = new RelayCommand(async () => { Busy = true; try { await _s.RescanAsync(); } finally { Busy = false; } }, () => !Busy);
        s.GamesChanged += () => Ui.Post(Reload);
        Reload();
    }

    private bool _busy; public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    private GameItemVm? _selected;
    public GameItemVm? Selected { get => _selected; set { if (Set(ref _selected, value)) { Raise(nameof(HasSelection)); Raise(nameof(Details)); Raise(nameof(SettingsText)); } } }
    public bool HasSelection => Selected is not null;

    public string Header => $"GAMES · {Items.Count}";

    public string Details => Selected is null ? "" :
        $"{Selected.Game.InstallDir}\n" +
        $"Recognised in recordings by: {(Selected.Game.ExeNames.Count == 0 ? "(no executables found)" : string.Join(", ", Selected.Game.ExeNames))}\n" +
        (Selected.Game.AntiCheat == AntiCheatKind.None ? "No anti-cheat evidence found."
            : $"{AntiCheatDetector.Describe(Selected.Game.AntiCheat)} detected. GameBench is safe to use with it: it only reads Windows frame-timing events (ETW) and never touches the game.");

    public string SettingsText
    {
        get
        {
            if (Selected is null) return "";
            if (Selected.Binding is not { } b) return "GameBench has no settings profile for this game, so recordings won't include a settings snapshot — describe your settings in the recording's Notes instead.";
            var (cfg, _) = new ConfigReader(b).Read();
            if (cfg.Count == 0) return "A profile exists, but none of its settings could be read from the game's config file yet.";
            return $"Settings read from the game's config ({b.Profile.DisplayName}, {(b.Profile.Verified ? "verified" : "starter profile")}) — saved with every recording:\n" +
                   string.Join("\n", b.Profile.Settings.Where(s => cfg.ContainsKey(s.Id)).Select(s => $"  {s.Label}: {s.Levels[cfg[s.Id]].Label ?? s.Levels[cfg[s.Id]].Value}"));
        }
    }

    private void Reload()
    {
        var prev = Selected?.Game.Id;
        Items.Clear();
        foreach (var g in _s.Games) Items.Add(new GameItemVm(g, _s.Bound.FirstOrDefault(x => x.game.Id == g.Id).bind));
        Selected = Items.FirstOrDefault(i => i.Game.Id == prev) ?? Items.FirstOrDefault();
        Raise(nameof(Header));
    }
}

public sealed class SettingsViewModel : Observable
{
    private readonly AppServices _s;
    private readonly RecorderViewModel _rec;

    public SettingsViewModel(AppServices s, RecorderViewModel rec)
    {
        _s = s; _rec = rec;
        TestCommand = new RelayCommand(TestAsync, () => _s.Recorder.State == RecorderState.Ready);
        DiagnoseCommand = new RelayCommand(DiagnoseAsync, () => _s.Recorder.State == RecorderState.Ready);
        EnableOneClickCommand = new RelayCommand(() =>
        {
            var ok = Elevation.AddCurrentUserToPerformanceLogUsers();
            MessageBox.Show(ok ? "Done. Sign out of Windows and back in, and GameBench will record without any admin prompt."
                               : "Could not add you to the “Performance Log Users” group (the admin prompt was declined).", "GameBench");
        });
        OpenLogCommand = new RelayCommand(() => Process.Start("explorer.exe", $"/select,\"{AppServices.SessionLogPath}\""));
        OpenDataCommand = new RelayCommand(() => Process.Start("explorer.exe", AppPaths.Root));
        CopyLogCommand = new RelayCommand(() => Clipboard.SetText(_s.LogText));
        s.LogLine += _ => Raise(nameof(LogText));
        s.Recorder.StateChanged += _ => Ui.Post(CommandManager.InvalidateRequerySuggested);
    }

    public ICommand TestCommand { get; }
    public ICommand DiagnoseCommand { get; }
    public ICommand EnableOneClickCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand OpenDataCommand { get; }
    public ICommand CopyLogCommand { get; }

    public string Hotkey
    {
        get => _s.Settings.Hotkey;
        set { _s.Settings.Hotkey = (value ?? "").Trim().ToUpperInvariant(); _s.Settings.Save(); _rec.ApplyHotkey(); Raise(); Raise(nameof(HotkeyStatus)); }
    }
    public string HotkeyStatus => _rec.HotkeyError.Length > 0 ? "⚠ " + _rec.HotkeyError : $"✔ {_rec.HotkeyText} is registered. One press starts a recording, the next stops it.";
    public int MaxRecordMinutes { get => _s.Settings.MaxRecordMinutes; set { _s.Settings.MaxRecordMinutes = Math.Clamp(value, 1, 360); _s.Settings.Save(); Raise(); } }
    public bool ArmOnStartup { get => _s.Settings.ArmOnStartup; set { _s.Settings.ArmOnStartup = value; _s.Settings.Save(); Raise(); } }

    public string ElevationText => Elevation.CanRunPresentMonDirectly()
        ? "GameBench can read frame timing directly (administrator / Performance Log Users)."
        : "GameBench shows one Windows administrator prompt when it starts, to read frame timing. “Enable one-click recording” removes that prompt (needs a sign-out/in).";

    private string _testResult = ""; public string TestResult { get => _testResult; private set { Set(ref _testResult, value); Raise(nameof(HasTestResult)); } }
    public bool HasTestResult => TestResult.Length > 0;
    public string LogText => _s.LogText;

    private async Task DiagnoseAsync()
    {
        TestResult = "Running diagnostics (about 15 seconds)…";
        try { var r = await _s.Recorder.DiagnoseAsync(); TestResult = r; Clipboard.SetText(r); TestResult = "(copied to clipboard and written to the log)\n\n" + r; }
        catch (Exception ex) { TestResult = "Diagnostics failed: " + ex.Message; _s.Log(TestResult); }
    }

    private async Task TestAsync()
    {
        TestResult = "Testing for 6 seconds…";
        try { TestResult = await _s.Recorder.SelfTestAsync(); _s.Log(TestResult); }
        catch (Exception ex) { TestResult = "Test failed: " + ex.Message; _s.Log(TestResult); }
    }
}
