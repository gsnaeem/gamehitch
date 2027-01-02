using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Platform;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

public sealed class AgentRowViewModel : Observable
{
    private readonly Func<AgentRowViewModel, string, Task> _run;

    public AgentRowViewModel(AgentInfo info, Func<AgentRowViewModel, string, Task> run)
    {
        Id = info.Id;
        Name = info.Name;
        _run = run;
        ConnectCommand = new RelayCommand(() => _run(this, "connect"), () => !Busy);
        UpdateCommand = new RelayCommand(() => _run(this, "update"), () => !Busy);
        DisconnectCommand = new RelayCommand(() => _run(this, "disconnect"), () => !Busy);
        Apply(info, info.Message, info.State is AgentState.Conflict or AgentState.ConfigError);
    }

    public AgentId Id { get; }
    public string Name { get; }

    private AgentState _state;
    public AgentState State
    {
        get => _state;
        private set
        {
            Set(ref _state, value);
            Raise(nameof(StatusText));
            Raise(nameof(IsNotConnected));
            Raise(nameof(IsConnected));
            Raise(nameof(IsOtherCopy));
            Raise(nameof(IsConflict));
            Raise(nameof(IsConfigError));
            Raise(nameof(IsWarn));
            Raise(nameof(CanConnect));
            Raise(nameof(CanUpdate));
            Raise(nameof(CanDisconnect));
        }
    }

    private bool _busy;
    public bool Busy
    {
        get => _busy;
        set { Set(ref _busy, value); Raise(nameof(NotBusy)); CommandManager.InvalidateRequerySuggested(); }
    }
    public bool NotBusy => !Busy;

    private string _note = "";
    public string Note { get => _note; private set { Set(ref _note, value); Raise(nameof(HasNote)); } }
    public bool HasNote => Note.Length > 0;

    private bool _noteIsError;
    public bool NoteIsError { get => _noteIsError; private set => Set(ref _noteIsError, value); }

    public string StatusText => State switch
    {
        AgentState.Connected => "Connected",
        AgentState.ConnectedOtherCopy => "Connected to another copy",
        AgentState.Conflict => "Another server uses this name",
        AgentState.ConfigError => "Settings file couldn't be read",
        _ => "Not connected",
    };

    public bool IsNotConnected => State == AgentState.NotConnected;
    public bool IsConnected => State == AgentState.Connected;
    public bool IsOtherCopy => State == AgentState.ConnectedOtherCopy;
    public bool IsConflict => State == AgentState.Conflict;
    public bool IsConfigError => State == AgentState.ConfigError;
    public bool IsWarn => State is AgentState.ConnectedOtherCopy or AgentState.Conflict;

    public bool CanConnect => State == AgentState.NotConnected;
    public bool CanUpdate => State == AgentState.ConnectedOtherCopy;
    public bool CanDisconnect => State is AgentState.Connected or AgentState.ConnectedOtherCopy;

    public string ConnectName => $"Connect {Name}";
    public string UpdateName => $"Update {Name}";
    public string DisconnectName => $"Disconnect {Name}";

    public ICommand ConnectCommand { get; }
    public ICommand UpdateCommand { get; }
    public ICommand DisconnectCommand { get; }

    public void Apply(AgentInfo info, string? note, bool noteIsError)
    {
        State = info.State;
        Note = note ?? "";
        NoteIsError = noteIsError;
    }
}

public sealed class SettingsViewModel : Observable
{
    private readonly AppServices _s;
    private readonly HomeViewModel _home;
    private readonly IAgentConnector _agents;
    private bool _agentsPreviewed;

    public SettingsViewModel(AppServices s, HomeViewModel home)
    {
        _s = s; _home = home;
        _agents = s.Outside.Agents?.Invoke() ?? new AgentConnector(AgentRoots.Real(), new RealProcessRunner(), AgentConnector.CurrentExecutable());
        _startWithWindows = s.Startup.Enabled;
        OpenDataCommand = new RelayCommand(() => Open(AppPaths.Recordings));
        CheckCommand = new RelayCommand(CheckAsync, () => !Checking);
        CopyReportCommand = new RelayCommand(CopyReport);
        home.StateChanged += () => { Raise(nameof(PermissionText)); Raise(nameof(NeedsPermission)); Raise(nameof(CanPrepare)); Raise(nameof(CanStopAsking)); };
        CopyAgentSetupCommand = new RelayCommand(CopyAgentSetup);
    }

    public event Action<string>? Toast;
    public event Action<string>? ThemeChosen;

    // ---- changing game settings ----------------------------------------------------------------------------------------------------
    public event Action? SettingChangesToggled;
    /// <summary>Off until the player turns it on. The MCP server reads it from the settings file.</summary>
    public bool AllowSettingChanges
    {
        get => _s.Settings.AllowSettingChanges;
        set
        {
            if (value == _s.Settings.AllowSettingChanges) return;
            Save(() => _s.Settings.AllowSettingChanges = value, nameof(AllowSettingChanges));
            SettingChangesToggled?.Invoke();
        }
    }

    // ---- the public list of settings locations ----------------------------------------------------------------------------------------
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
    public string Attribution => GameHitch.Platform.SettingsCapture.LudusaviCatalogue.Attribution;

    public ICommand OpenDataCommand { get; }
    public ICommand CheckCommand { get; }
    public ICommand CopyReportCommand { get; }
    public ICommand CopyAgentSetupCommand { get; }

    // ---- AI agents ------------------------------------------------------------------------------------------------------
    public ObservableCollection<AgentRowViewModel> Agents { get; } = new();
    private bool _agentsChecked;
    public bool AgentsChecked { get => _agentsChecked; private set { Set(ref _agentsChecked, value); Raise(nameof(NoAgentsFound)); } }
    public bool HasAgents => Agents.Count > 0;
    public bool NoAgentsFound => AgentsChecked && Agents.Count == 0;
    private bool _agentsLoading;
    public bool AgentsLoading { get => _agentsLoading; private set => Set(ref _agentsLoading, value); }

    /// <summary>Replaces the list with sample rows for off-screen screenshots.</summary>
    internal void PreviewAgents(IEnumerable<AgentInfo> items)
    {
        _agentsPreviewed = true;
        Agents.Clear();
        foreach (var item in items)
            Agents.Add(new AgentRowViewModel(item, RunAgentAsync));
        AgentsChecked = true;
        Raise(nameof(HasAgents));
        Raise(nameof(NoAgentsFound));
    }

    public async Task RefreshAgentsAsync()
    {
        if (_agentsPreviewed || AgentsLoading) return;
        AgentsLoading = true;
        try
        {
            var found = await Task.Run(_agents.Detect);
            if (_agentsPreviewed) return;
            var previousNotes = Agents.ToDictionary(a => a.Id, a => (a.Note, a.NoteIsError, a.State));
            Agents.Clear();
            foreach (var info in found)
            {
                var row = new AgentRowViewModel(info, RunAgentAsync);
                if (previousNotes.TryGetValue(info.Id, out var prev) && prev.State == info.State && prev.Note.Length > 0 && !prev.NoteIsError)
                    row.Apply(info, prev.Note, false);
                Agents.Add(row);
            }
            AgentsChecked = true;
            Raise(nameof(HasAgents));
            Raise(nameof(NoAgentsFound));
        }
        catch (Exception ex)
        {
            _s.Log("Detecting AI agents failed: " + ex.GetType().Name);
            AgentsChecked = true;
            Raise(nameof(HasAgents));
            Raise(nameof(NoAgentsFound));
        }
        finally { AgentsLoading = false; }
    }

    private async Task RunAgentAsync(AgentRowViewModel row, string action)
    {
        if (row.Busy) return;
        row.Busy = true;
        try
        {
            var result = await Task.Run(() => action switch
            {
                "connect" => _agents.ConnectAsync(row.Id),
                "update" => _agents.UpdateAsync(row.Id),
                _ => _agents.DisconnectAsync(row.Id),
            });
            row.Apply(result.Agent, result.Agent.Message ?? result.Message, !result.Ok);
            if (result.Ok) Toast?.Invoke(result.Message);
        }
        catch (Exception ex)
        {
            _s.Log($"AI agent action ({action}) failed: {ex.GetType().Name}");
            row.Apply(new AgentInfo(row.Id, row.Name, "", row.State, null, "", false), "Something went wrong. Try again, or use Copy setup.", true);
        }
        finally { row.Busy = false; }
    }

    /// <summary>What an MCP client needs to start the server, with this copy's real path.</summary>
    public static string AgentSetup(string exe) => System.Text.Json.JsonSerializer.Serialize(
        new { mcpServers = new { gamehitch = new { command = exe, args = new[] { McpHost.Argument } } } },
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private void CopyAgentSetup()
    {
        try
        {
            CopyText(AgentSetup(AgentConnector.CurrentExecutable()));
            Toast?.Invoke("Setup copied. Paste it into your AI app's MCP settings.");
        }
        catch (Exception ex) { _s.Log("Copying the setup failed: " + ex.Message); Toast?.Invoke("Windows didn't allow copying. Try again."); }
    }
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
        CancelTimedTestCapture();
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
        if (HomeViewModel.SameShortcut(read.Text, _s.Settings.TimedTestHotkey))
        {
            HotkeyMessage = $"{Words.Hotkey(read.Text)} is already used for timed tests. Pick a different one.";
            return;
        }

        var error = HotkeyCapture.TryApply(read.Text, _s.Settings.Hotkey, _s.Hotkey.Register);
        if (error is not null) { _s.Hotkey.Unregister(); HotkeyMessage = error; return; }      // keep listening
        _s.Settings.Hotkey = read.Text; _s.Settings.Save();
        Capturing = false; HotkeyMessage = "";
        _home.ApplyHotkey();
        _home.ApplyTimedTestHotkey();
        Raise(nameof(HotkeyKeys));
        Toast?.Invoke($"Hotkey changed to {Words.Hotkey(read.Text)}");
    }

    // ---- timed test shortcut & length -------------------------------------------------------------------------------
    public IReadOnlyList<string> TimedTestHotkeyKeys => Words.HotkeyKeys(_s.Settings.TimedTestHotkey);
    private bool _capturingTimedTest;
    public bool CapturingTimedTest { get => _capturingTimedTest; private set { Set(ref _capturingTimedTest, value); Raise(nameof(NotCapturingTimedTest)); } }
    public bool NotCapturingTimedTest => !CapturingTimedTest;
    private string _timedTestHotkeyMessage = "";
    public string TimedTestHotkeyMessage { get => _timedTestHotkeyMessage; private set { Set(ref _timedTestHotkeyMessage, value); Raise(nameof(HasTimedTestHotkeyMessage)); } }
    public bool HasTimedTestHotkeyMessage => TimedTestHotkeyMessage.Length > 0;

    public void StartTimedTestCapture()
    {
        if (CapturingTimedTest) return;
        CancelCapture();
        TimedTestHotkeyMessage = "";
        _s.TimedTestHotkey.Unregister();
        CapturingTimedTest = true;
    }

    public void CancelTimedTestCapture()
    {
        if (!CapturingTimedTest) return;
        CapturingTimedTest = false;
        TimedTestHotkeyMessage = "";
        _home.ApplyTimedTestHotkey();
    }

    public void PressTimedTest(Key key, ModifierKeys mods)
    {
        if (!CapturingTimedTest) return;
        var read = HotkeyCapture.Read(key, mods);
        if (read.Kind == CaptureKind.Wait) return;
        if (read.Kind == CaptureKind.Cancel) { CancelTimedTestCapture(); return; }
        if (read.Kind == CaptureKind.Unsupported) { TimedTestHotkeyMessage = read.Text; return; }
        if (HomeViewModel.SameShortcut(read.Text, _s.Settings.Hotkey))
        {
            TimedTestHotkeyMessage = $"{Words.Hotkey(read.Text)} is already used for manual recording. Pick a different one.";
            return;
        }

        var error = HotkeyCapture.TryApply(read.Text, _s.Settings.TimedTestHotkey, _s.TimedTestHotkey.Register);
        if (error is not null) { _s.TimedTestHotkey.Unregister(); TimedTestHotkeyMessage = error; return; }
        _s.Settings.TimedTestHotkey = read.Text; _s.Settings.Save();
        CapturingTimedTest = false; TimedTestHotkeyMessage = "";
        _home.ApplyTimedTestHotkey();
        Raise(nameof(TimedTestHotkeyKeys));
        Toast?.Invoke($"Timed test shortcut changed to {Words.Hotkey(read.Text)}");
    }

    public int TimedTestSeconds
    {
        get => TimedTestRules.NormalizeSeconds(_s.Settings.TimedTestSeconds);
        set
        {
            int next = TimedTestRules.NormalizeSeconds(value);
            if (next == _s.Settings.TimedTestSeconds) return;
            Save(() => _s.Settings.TimedTestSeconds = next,
                 nameof(TimedTestSeconds), nameof(TimedTest30), nameof(TimedTest60), nameof(TimedTest120));
            _home.RaiseTimedTestSettings();
        }
    }
    public bool TimedTest30 { get => TimedTestSeconds == 30; set { if (value) TimedTestSeconds = 30; } }
    public bool TimedTest60 { get => TimedTestSeconds == 60; set { if (value) TimedTestSeconds = 60; } }
    public bool TimedTest120 { get => TimedTestSeconds == 120; set { if (value) TimedTestSeconds = 120; } }

    public OverlayLevel Overlay
    {
        get => OverlayLevels.Parse(_s.Settings.Overlay);
        set
        {
            if (value == Overlay) return;
            Save(() => _s.Settings.Overlay = value.ToString(),
                 nameof(Overlay), nameof(OverlayOff), nameof(OverlaySimple), nameof(OverlayFull), nameof(OverlayHint));
        }
    }
    public bool OverlayOff { get => Overlay == OverlayLevel.Off; set { if (value) Overlay = OverlayLevel.Off; } }
    public bool OverlaySimple { get => Overlay == OverlayLevel.Simple; set { if (value) Overlay = OverlayLevel.Simple; } }
    public bool OverlayFull { get => Overlay == OverlayLevel.Full; set { if (value) Overlay = OverlayLevel.Full; } }
    public string OverlayHint => Overlay switch
    {
        OverlayLevel.Off => "No timer or numbers over the game.",
        OverlayLevel.Full => "Time, FPS, 1% low, frame time and current limit. Shows in timed tests, and in manual ones with While recording.",
        _ => "A dot and the time. Shows in timed tests, and in manual ones with While recording.",
    };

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

    private void SetNoticeMode(bool enabled, bool persistent, bool on)
    {
        if (!on || _s.Settings.NoticeEnabled == enabled && _s.Settings.KeepNoticeWhileRecording == persistent) return;
        Save(() => { _s.Settings.NoticeEnabled = enabled; _s.Settings.KeepNoticeWhileRecording = persistent; },
             nameof(NoticeEnabled), nameof(KeepNoticeWhileRecording), nameof(NoticeOff), nameof(NoticeBrief), nameof(NoticeWhileRecording), nameof(NoticeHint));
    }
    public bool NoticeEnabled
    {
        get => _s.Settings.NoticeEnabled;
        set => Save(() => _s.Settings.NoticeEnabled = value,
                    nameof(NoticeEnabled), nameof(NoticeOff), nameof(NoticeBrief), nameof(NoticeWhileRecording), nameof(NoticeHint));
    }
    public bool KeepNoticeWhileRecording
    {
        get => _s.Settings.KeepNoticeWhileRecording;
        set => Save(() => _s.Settings.KeepNoticeWhileRecording = value,
                    nameof(KeepNoticeWhileRecording), nameof(NoticeOff), nameof(NoticeBrief), nameof(NoticeWhileRecording), nameof(NoticeHint));
    }
    public bool NoticeOff { get => !_s.Settings.NoticeEnabled; set => SetNoticeMode(false, _s.Settings.KeepNoticeWhileRecording, value); }
    public bool NoticeBrief { get => _s.Settings.NoticeEnabled && !_s.Settings.KeepNoticeWhileRecording; set => SetNoticeMode(true, false, value); }
    public bool NoticeWhileRecording { get => _s.Settings.NoticeEnabled && _s.Settings.KeepNoticeWhileRecording; set => SetNoticeMode(true, true, value); }
    public string NoticeHint => NoticeWhileRecording
        ? "Stays until you stop. May slightly affect frame pacing."
        : "At start, stop and save";
    private NoticeCorner Corner => Placement.Corner(_s.Settings.NoticeCorner);
    /// <summary>The notice corner as the drop-down's position, in the order of <see cref="NoticeCorner"/>.</summary>
    public int CornerIndex
    {
        get => (int)Corner;
        set { if (value != CornerIndex && Enum.IsDefined((NoticeCorner)value)) Save(() => _s.Settings.NoticeCorner = ((NoticeCorner)value).ToString(), nameof(CornerIndex)); }
    }

    public bool SoundsEnabled { get => _s.Settings.SoundsEnabled; set => Save(() => _s.Settings.SoundsEnabled = value, nameof(SoundsEnabled)); }
    public int Volume { get => _s.Settings.SoundVolume; set => Save(() => _s.Settings.SoundVolume = Math.Clamp(value, 0, 100), nameof(Volume)); }

    /// <summary>Lets the player hear the volume they have just chosen.</summary>
    public void PlayVolumeTone() { if (SoundsEnabled) _s.Sounds.Play(Cue.Started, Volume); }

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
        PermissionState.CanRecord => "GameHitch can record.",
        PermissionState.PendingSignOut => "Sign out of Windows and back in to finish setting up.",
        PermissionState.Declined => "You chose No on the Windows prompt, so GameHitch can't record.",
        PermissionState.AntiCheatFirst => "A game with anti-cheat opened first. Close it and restart GameHitch.",
        _ => "Windows asks for permission once each time GameHitch starts.",
    };
    public bool NeedsPermission => _home.Permission != PermissionState.CanRecord;
    public bool CanPrepare => _home.Permission is PermissionState.NeedsPrompt or PermissionState.Declined or PermissionState.HelperStopped or PermissionState.PendingSignOut;
    public bool CanStopAsking => _home.Permission is PermissionState.NeedsPrompt or PermissionState.Declined && !_s.Outside.Direct();
    public bool AskOnStartup { get => _s.Settings.ArmOnStartup; set => Save(() => _s.Settings.ArmOnStartup = value, nameof(AskOnStartup)); }

    // ---- advanced ------------------------------------------------------------------------------------------------------
    public IReadOnlyList<int> Lengths { get; } = new[] { 15, 30, 60, 120, 240, 360 };
    public int MaxMinutes { get => _s.Settings.MaxRecordMinutes; set => Save(() => _s.Settings.MaxRecordMinutes = Math.Clamp(value, 1, 360), nameof(MaxMinutes)); }
    private bool _advancedOpen;
    public bool AdvancedOpen { get => _advancedOpen; set => Set(ref _advancedOpen, value); }

    // ---- check what's wrong --------------------------------------------------------------------------------------------
    /// <summary>Puts the report on the clipboard; replaced by tests.</summary>
    internal Action<string> CopyText { get; set; } = Clipboard.SetText;

    private bool _checking;
    public bool Checking { get => _checking; private set { Set(ref _checking, value); CommandManager.InvalidateRequerySuggested(); } }
    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    /// <summary>The result asks the player to do something (shown with a warning sign rather than a tick).</summary>
    public bool ResultNeedsAttention { get; private set; }
    /// <summary>What Copy puts on the clipboard. No account name and no personal paths.</summary>
    public string Report { get; private set; } = "";
    public bool HasReport => Report.Length > 0;

    internal void Show(string result, bool attention, string report = "")
    {
        Result = result; ResultNeedsAttention = attention; Report = report;
        foreach (var n in new[] { nameof(Result), nameof(HasResult), nameof(ResultNeedsAttention), nameof(Report), nameof(HasReport) }) Raise(n);
    }

    /// <summary>A recording is being started, made or saved: nothing may run beside it.</summary>
    private bool Busy => _s.Recorder.State is RecorderState.Starting or RecorderState.Recording or RecorderState.Saving
                         || _home.IsStarting && _s.Recorder.State != RecorderState.Arming;

    /// <summary>One button: a short test recording, then everything worth knowing in one report.</summary>
    private async Task CheckAsync()
    {
        if (Checking) return;
        if (Busy)
        {
            Show("Finish your recording first, then check. The check makes a short test recording of its own, so it can't run during yours.", attention: true);
            return;
        }
        Checking = true;
        Show("Checking. This can take up to a minute. Start your next recording after it finishes.", attention: false);
        try
        {
            // allowed to record without asking, so getting ready shows no Windows prompt
            if (_s.Recorder.State == RecorderState.NotArmed && _s.Outside.Direct()) await _home.PrepareAsync();

            string test, outcome, extra = "";
            bool works = false;
            if (_s.Recorder.State != RecorderState.Ready)
            {
                test = $"Not run: the recorder was not ready (state {_s.Recorder.State}).";
                outcome = WhyNotReady();
            }
            else
            {
                try
                {
                    test = await _s.Recorder.SelfTestAsync();
                    works = test.StartsWith("OK", StringComparison.Ordinal);
                    outcome = works ? "Recording works. GameHitch saw frames from apps on your screen."
                        : "The test saw no frames. Move a window or play a video, then check again.";
                }
                catch (Exception ex)
                {
                    test = "The test failed: " + ex.Message;
                    outcome = "The test recording failed. " + Plain.Error(ex.Message);
                }
                _s.Log(test);
            }
            var log = string.Join(Environment.NewLine, _s.LogText.Split(Environment.NewLine).TakeLast(120));

            // the slower look at why, only after a failed test and never beside a recording
            if (!works && _s.Recorder.State == RecorderState.Ready && !Busy)
            {
                try { extra = await _s.Recorder.DiagnoseAsync(); }
                catch (Exception ex) { extra = "Not run: " + ex.Message; }
            }

            if (_home.HasHotkeyError) outcome += " Your hotkey is taken or can't be used, so pick another one above.";
            outcome += works && !_home.HasHotkeyError ? " If something else is wrong, copy the report and paste it where you ask for help."
                                                      : " To get help, copy the report and paste it where you ask.";
            Show(outcome, attention: !works || _home.HasHotkeyError, Redact.Personal(BuildReport(test, extra, log)));
        }
        catch (Exception ex)
        {
            _s.Log("Check failed: " + ex.Message);
            Show("The check failed. " + Plain.Error(ex.Message), attention: true, Redact.Personal(_s.LogText));
        }
        finally { Checking = false; }
    }

    private string WhyNotReady() => _home.Permission switch
    {
        PermissionState.PendingSignOut => "No test recording yet. Sign out of Windows and back in to finish setting up, then check again.",
        PermissionState.AntiCheatFirst => "No test recording: a game with anti-cheat opened before GameHitch was ready. Close the game, restart GameHitch, then check again.",
        _ when _s.Recorder.State == RecorderState.Arming => "No test recording yet. Say Yes to the Windows prompt, then check again.",
        _ => "No test recording: GameHitch doesn't have permission to record. Use Allow now on this page, then check again.",
    };

    private string BuildReport(string test, string extra, string log)
    {
        var sb = new StringBuilder();
        sb.AppendLine("GameHitch report");
        sb.AppendLine($"GameHitch {typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)}, {Environment.OSVersion.VersionString}");
        if (_s.Hardware is { } h)
            sb.AppendLine($"{h.Gpu.Name} (driver {h.Gpu.Driver}), {h.Cpu}, {h.RamGb:0.#} GB memory, {h.Display.Width}x{h.Display.Height} at {h.Display.CurrentHz} Hz");
        sb.AppendLine($"Permission: {_home.Permission}. Recorder: {_s.Recorder.State}. Reads frames directly: {_s.Outside.Direct()}.");
        sb.AppendLine($"Hotkey: {_home.HotkeyText}{(_home.HasHotkeyError ? " (taken or not usable)" : "")}");
        sb.AppendLine($"Timed test hotkey: {_home.TimedTestHotkeyText} ({TimedTestSeconds} s){(_home.HasTimedTestHotkeyError ? " (taken or not usable)" : "")}");
        var noticeState = !NoticeEnabled ? "off" : KeepNoticeWhileRecording ? "while recording" : "briefly";
        sb.AppendLine($"Notice {noticeState}, overlay {OverlayLevels.Key(Overlay)}, sounds {(SoundsEnabled ? $"{Volume}%" : "off")}, longest recording {MaxMinutes} min.");
        sb.AppendLine().AppendLine("== Test recording").AppendLine(test);
        if (extra.Length > 0) sb.AppendLine().AppendLine("== Extra checks").AppendLine(extra.Trim());
        sb.AppendLine().AppendLine("== Recent log").AppendLine(log);
        return sb.ToString();
    }

    private void CopyReport()
    {
        try { CopyText(Report); Toast?.Invoke("Report copied"); }
        catch (Exception ex) { _s.Log("Copying the report failed: " + ex.Message); Toast?.Invoke("Windows didn't let GameHitch copy it. Try again."); }
    }
}
