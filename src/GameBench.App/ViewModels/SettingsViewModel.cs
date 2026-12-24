using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using GameBench.Core;
using GameBench.Platform;
using GameBench.Platform.Recording;

namespace GameBench.App;

public sealed class SettingsViewModel : Observable
{
    private readonly AppServices _s;
    private readonly HomeViewModel _home;

    public SettingsViewModel(AppServices s, HomeViewModel home)
    {
        _s = s; _home = home;
        _startWithWindows = s.Startup.Enabled;
        PreviewSoundCommand = new RelayCommand(PreviewSoundAsync);
        OpenDataCommand = new RelayCommand(() => Open(AppPaths.Recordings));
        OpenLogCommand = new RelayCommand(() => Process.Start("explorer.exe", $"/select,\"{AppServices.SessionLogPath}\""));
        CopyLogCommand = new RelayCommand(() => { Clipboard.SetText(_s.LogText); Toast?.Invoke("Log copied"); });
        CopyAgentSetupCommand = new RelayCommand(CopyAgentSetup);
        TestCommand = new RelayCommand(TestAsync, () => _s.Recorder.State == RecorderState.Ready);
        DiagnoseCommand = new RelayCommand(DiagnoseAsync, () => _s.Recorder.State == RecorderState.Ready);
        FindCommand = new RelayCommand(() => { if (Game is { } g) FindRequested?.Invoke(g); });
        s.GamesChanged += () => { Raise(nameof(Games)); Raise(nameof(Game)); Raise(nameof(HasGames)); };
        home.StateChanged += () => { Raise(nameof(PermissionText)); Raise(nameof(CanPrepare)); Raise(nameof(CanStopAsking)); Raise(nameof(LogText)); };
    }

    public event Action<string>? Toast;
    public event Action<string>? ThemeChosen;
    public event Action<GameRecord>? FindRequested;

    // ---- game settings files ----------------------------------------------------------------------------------------
    public bool LookUpSettings
    {
        get => _s.Settings.LookUpSettingsLocations;
        set
        {
            if (value == _s.Settings.LookUpSettingsLocations) return;
            Pending = _s.SetCatalogueAsync(value);
            Raise();
        }
    }
    /// <summary>The last download or deletion started by the switch.</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;
    public string Attribution => GameBench.Platform.SettingsCapture.LudusaviCatalogue.Attribution;
    public IReadOnlyList<GameRecord> Games => _s.Games.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    public bool HasGames => _s.Games.Count > 0;
    private GameRecord? _game;
    public GameRecord? Game { get => _s.Games.FirstOrDefault(g => g.Id == _game?.Id) ?? Games.FirstOrDefault(); set { if (value is not null) Set(ref _game, value); } }
    public ICommand FindCommand { get; }

    public ICommand PreviewSoundCommand { get; }
    public ICommand OpenDataCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand CopyLogCommand { get; }
    public ICommand CopyAgentSetupCommand { get; }

    // ---- AI agents ------------------------------------------------------------------------------------------------------
    /// <summary>What an MCP client needs to start the server, with this copy's real path.</summary>
    public static string AgentSetup(string exe) => System.Text.Json.JsonSerializer.Serialize(
        new { mcpServers = new { gamebench = new { command = exe, args = new[] { McpHost.Argument } } } },
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private void CopyAgentSetup()
    {
        try
        {
            Clipboard.SetText(AgentSetup(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "GameBench.exe")));
            Toast?.Invoke("Setup copied. Paste it into your AI app's MCP settings.");
        }
        catch (Exception ex) { _s.Log("Copying the setup failed: " + ex.Message); Toast?.Invoke("Windows didn't allow copying. Try again."); }
    }
    public ICommand TestCommand { get; }
    public ICommand DiagnoseCommand { get; }
    public ICommand PrepareCommand => _home.PrepareCommand;
    public ICommand StopAskingCommand => _home.StopAskingCommand;

    private static void Open(string folder) => Process.Start("explorer.exe", $"\"{folder}\"");
    /// <summary>Written with the variable, so a screenshot of this page doesn't show the account name.</summary>
    public string DataFolder => AppPaths.Recordings.Replace(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%", StringComparison.OrdinalIgnoreCase);

    // ---- hotkey -----------------------------------------------------------------------------------------------------
    public IReadOnlyList<string> HotkeyKeys => Words.HotkeyKeys(_s.Settings.Hotkey);
    private bool _capturing;
    public bool Capturing { get => _capturing; private set { Set(ref _capturing, value); Raise(nameof(NotCapturing)); } }
    public bool NotCapturing => !Capturing;
    private string _hotkeyMessage = "";
    public string HotkeyMessage { get => _hotkeyMessage; private set { Set(ref _hotkeyMessage, value); Raise(nameof(HasHotkeyMessage)); } }
    public bool HasHotkeyMessage => HotkeyMessage.Length > 0;

    public void StartCapture()
    {
        if (Capturing) return;
        HotkeyMessage = "";
        _s.Hotkey.Unregister();              // so that pressing the current shortcut is captured, not acted on
        Capturing = true;
    }

    public void CancelCapture()
    {
        if (!Capturing) return;
        Capturing = false;
        HotkeyMessage = "";
        _home.ApplyHotkey();
    }

    /// <summary>A key went down while listening.</summary>
    public void Press(Key key, ModifierKeys mods)
    {
        if (!Capturing) return;
        var read = HotkeyCapture.Read(key, mods);
        if (read.Kind == CaptureKind.Wait) return;
        if (read.Kind == CaptureKind.Cancel) { CancelCapture(); return; }
        if (read.Kind == CaptureKind.Unsupported) { HotkeyMessage = read.Text; return; }

        var error = HotkeyCapture.TryApply(read.Text, _s.Settings.Hotkey, _s.Hotkey.Register);
        if (error is not null) { _s.Hotkey.Unregister(); HotkeyMessage = error; return; }      // keep listening
        _s.Settings.Hotkey = read.Text; _s.Settings.Save();
        Capturing = false; HotkeyMessage = "";
        _home.ApplyHotkey();
        Raise(nameof(HotkeyKeys));
        Toast?.Invoke($"Hotkey changed to {Words.Hotkey(read.Text)}");
    }

    // ---- start with Windows, notice, sounds, theme ---------------------------------------------------------------------
    private bool _startWithWindows;
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            try { _s.Startup.Set(value); }
            catch (Exception ex) { _s.Log("Start with Windows: " + ex.Message); Toast?.Invoke("Windows didn't allow that change."); }
            _startWithWindows = _s.Startup.Enabled;
            Raise();
        }
    }

    private void Save(Action change, params string[] names)
    {
        change(); _s.Settings.Save();
        foreach (var n in names) Raise(n);
    }

    public bool NoticeEnabled { get => _s.Settings.NoticeEnabled; set => Save(() => _s.Settings.NoticeEnabled = value, nameof(NoticeEnabled)); }
    private NoticeCorner Corner => Placement.Corner(_s.Settings.NoticeCorner);
    private void SetCorner(NoticeCorner c, bool on) { if (on) Save(() => _s.Settings.NoticeCorner = c.ToString(), nameof(TopLeft), nameof(TopRight), nameof(BottomLeft), nameof(BottomRight)); }
    public bool TopLeft { get => Corner == NoticeCorner.TopLeft; set => SetCorner(NoticeCorner.TopLeft, value); }
    public bool TopRight { get => Corner == NoticeCorner.TopRight; set => SetCorner(NoticeCorner.TopRight, value); }
    public bool BottomLeft { get => Corner == NoticeCorner.BottomLeft; set => SetCorner(NoticeCorner.BottomLeft, value); }
    public bool BottomRight { get => Corner == NoticeCorner.BottomRight; set => SetCorner(NoticeCorner.BottomRight, value); }

    public bool SoundsEnabled { get => _s.Settings.SoundsEnabled; set => Save(() => _s.Settings.SoundsEnabled = value, nameof(SoundsEnabled)); }
    public int Volume { get => _s.Settings.SoundVolume; set => Save(() => _s.Settings.SoundVolume = Math.Clamp(value, 0, 100), nameof(Volume)); }

    private async Task PreviewSoundAsync()
    {
        foreach (var cue in new[] { Cue.Started, Cue.Stopped, Cue.Saved, Cue.Error })
        {
            _s.Sounds.Play(cue, Volume);
            await Task.Delay(850);
        }
    }

    private void SetTheme(string theme, bool on)
    {
        if (!on || _s.Settings.Theme == theme) return;
        Save(() => _s.Settings.Theme = theme, nameof(ThemeSystem), nameof(ThemeDark), nameof(ThemeLight));
        ThemeChosen?.Invoke(theme);
    }
    public bool ThemeSystem { get => _s.Settings.Theme is not ("dark" or "light"); set => SetTheme("system", value); }
    public bool ThemeDark { get => _s.Settings.Theme == "dark"; set => SetTheme("dark", value); }
    public bool ThemeLight { get => _s.Settings.Theme == "light"; set => SetTheme("light", value); }

    // ---- permission ----------------------------------------------------------------------------------------------------
    public string PermissionText => _home.Permission switch
    {
        PermissionState.CanRecord => "GameBench can record.",
        PermissionState.PendingSignOut => "Sign out of Windows and back in to finish setting up.",
        PermissionState.Declined => "You chose No on the Windows prompt, so GameBench can't record.",
        PermissionState.AntiCheatFirst => "A game with anti-cheat opened first. Close it and restart GameBench.",
        _ => "Windows asks for permission once each time GameBench starts.",
    };
    public bool CanPrepare => _home.Permission is PermissionState.NeedsPrompt or PermissionState.Declined or PermissionState.HelperStopped or PermissionState.PendingSignOut;
    public bool CanStopAsking => _home.Permission is PermissionState.NeedsPrompt or PermissionState.Declined && !_s.Outside.Direct();
    public bool AskOnStartup { get => _s.Settings.ArmOnStartup; set => Save(() => _s.Settings.ArmOnStartup = value, nameof(AskOnStartup)); }

    // ---- troubleshooting -----------------------------------------------------------------------------------------------
    public IReadOnlyList<int> Lengths { get; } = new[] { 15, 30, 60, 120, 240, 360 };
    public int MaxMinutes { get => _s.Settings.MaxRecordMinutes; set => Save(() => _s.Settings.MaxRecordMinutes = Math.Clamp(value, 1, 360), nameof(MaxMinutes)); }
    private bool _troubleOpen;
    public bool TroubleOpen { get => _troubleOpen; set { Set(ref _troubleOpen, value); Raise(nameof(LogText)); } }
    public string LogText => TroubleOpen ? string.Join(Environment.NewLine, _s.LogText.Split(Environment.NewLine).TakeLast(14).Select(Plain.Sanitize)) : "";

    private string _result = "";
    public string Result { get => _result; internal set { Set(ref _result, value); Raise(nameof(HasResult)); } }
    public bool HasResult => Result.Length > 0;

    private async Task TestAsync()
    {
        Result = "Testing for 6 seconds…";
        try
        {
            var r = await _s.Recorder.SelfTestAsync();
            _s.Log(r);
            Result = r.StartsWith("OK", StringComparison.Ordinal) ? "Recording works. GameBench saw frames from apps on your screen."
                : "The test saw no frames. Move a window or play a video while you test, or use Check what's wrong.";
        }
        catch (Exception ex) { _s.Log("Test failed: " + ex.Message); Result = "The test failed. " + Plain.Error(ex.Message); }
    }

    private async Task DiagnoseAsync()
    {
        Result = "Checking. This takes about 15 seconds…";
        try
        {
            var report = await _s.Recorder.DiagnoseAsync();
            Clipboard.SetText(report);
            Result = "A technical report was copied and added to the log. Paste it when you ask for help.";
        }
        catch (Exception ex) { _s.Log("Check failed: " + ex.Message); Result = "The check failed. " + Plain.Error(ex.Message); }
    }
}
