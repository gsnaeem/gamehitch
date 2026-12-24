using System.Windows.Input;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;

namespace GameBench.App;

/// <summary>The Record page: arm, then one hotkey toggles recording. Shows live proof that frames are being captured.</summary>
public sealed class RecorderViewModel : Observable
{
    private readonly AppServices _s;
    private const int HistorySeconds = 300;

    public RecorderViewModel(AppServices s)
    {
        _s = s;
        ToggleCommand = new RelayCommand(ToggleAsync, () => State is RecorderState.Ready or RecorderState.Recording or RecorderState.NotArmed);
        ArmCommand = new RelayCommand(ArmAsync, () => State == RecorderState.NotArmed);
        OpenLastCommand = new RelayCommand(() => { if (Last is not null) OpenRecording?.Invoke(Last); }, () => Last is not null);

        s.Recorder.StateChanged += st => Ui.Post(() => OnState(st));
        s.Recorder.Live += (live, elapsed) => Ui.Post(() => OnLive(live, elapsed));
        s.Recorder.Saved += m => Ui.Post(() => OnSaved(m));
        s.Recorder.Failed += ex => Ui.Post(() => OnFailed(ex));
        s.Hotkey.Pressed += () => Ui.Post(() => _ = OnHotkeyAsync());
        ApplyHotkey();
        OnState(s.Recorder.State);
    }

    public event Action<RecordingMeta>? RecordingSaved;
    public event Action<RecordingMeta>? OpenRecording;
    public event Action? LiveUpdated;

    public RecorderState State => _s.Recorder.State;
    public List<double> LiveHistory { get; } = new();                    // FPS per second while recording

    private string _hotkeyError = "";
    public string HotkeyError { get => _hotkeyError; private set { Set(ref _hotkeyError, value); Raise(nameof(HasHotkeyError)); } }
    public bool HasHotkeyError => HotkeyError.Length > 0;
    public string HotkeyText => _s.Hotkey.Current ?? _s.Settings.Hotkey.ToUpperInvariant();

    private string _headline = "", _detail = "", _button = "";
    public string Headline { get => _headline; private set => Set(ref _headline, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string ButtonText { get => _button; private set => Set(ref _button, value); }

    private string _error = "";
    public string Error { get => _error; private set { Set(ref _error, value); Raise(nameof(HasError)); } }
    public bool HasError => Error.Length > 0;

    private RecordingMeta? _last;
    public RecordingMeta? Last { get => _last; private set { Set(ref _last, value); Raise(nameof(HasLast)); Raise(nameof(LastText)); } }
    public bool HasLast => Last is not null;
    public string LastText => Last is null ? "" : $"{Last.DisplayName} — {Last.Process}, {TimeSpan.FromSeconds(Last.DurationSec):m\\:ss}, avg {Last.AvgFps:0} FPS, 1% low {Last.P1Fps:0}";

    public bool IsRecording => State == RecorderState.Recording;
    public bool NeedsArming => State == RecorderState.NotArmed;
    public bool IsBusy => State is RecorderState.Arming or RecorderState.Starting or RecorderState.Saving or RecorderState.Testing;
    public string Elapsed { get; private set; } = "0:00";
    public string LiveLine { get; private set; } = "";

    public ICommand ToggleCommand { get; }
    public ICommand ArmCommand { get; }
    public ICommand OpenLastCommand { get; }

    public void ApplyHotkey()
    {
        HotkeyError = _s.Hotkey.Register(_s.Settings.Hotkey) ?? "";
        if (HotkeyError.Length > 0) _s.Log("Hotkey: " + HotkeyError);
        Raise(nameof(HotkeyText)); Refresh();
    }

    public async Task ArmAsync()
    {
        Error = "";
        try { await _s.Recorder.ArmAsync(); }
        catch (OperationCanceledException ex) { Error = ex.Message; _s.Log(ex.Message); }
        catch (Exception ex) { Error = "Could not start the recorder: " + ex.Message; _s.Log(Error); }
    }

    private async Task OnHotkeyAsync()
    {
        if (State == RecorderState.NotArmed) { GlobalHotkey.Play(Cue.Error); _s.Log("Hotkey pressed but the recorder isn't armed (no admin approval yet). Open GameBench and click Arm recorder."); return; }
        if (State is RecorderState.Ready or RecorderState.Recording) await ToggleAsync();
        else { GlobalHotkey.Play(Cue.Error); _s.Log($"Hotkey ignored: the recorder is still {State.ToString().ToLowerInvariant()}."); }
    }

    public async Task ToggleAsync()
    {
        Error = "";
        try
        {
            if (State == RecorderState.NotArmed) { await ArmAsync(); return; }
            if (State == RecorderState.Ready)
            {
                LiveHistory.Clear();
                await _s.Recorder.StartAsync(_s.Settings);
                GlobalHotkey.Play(Cue.Started);
                _s.Log($"Recording started ({HotkeyText} to stop).");
            }
            else if (State == RecorderState.Recording)
            {
                GlobalHotkey.Play(Cue.Stopped);
                _s.Log("Recording stopped; saving…");
                await _s.Recorder.StopAsync();
            }
        }
        catch (Exception ex) { GlobalHotkey.Play(Cue.Error); Error = ex.Message; _s.Log("ERROR: " + ex.Message); }
    }

    private void OnState(RecorderState st)
    {
        if (st != RecorderState.Recording) { Elapsed = "0:00"; LiveLine = ""; }
        Refresh();
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnLive(GameBench.Platform.Telemetry.LiveStats live, double elapsed)
    {
        Elapsed = TimeSpan.FromSeconds(elapsed).ToString(elapsed >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
        LiveLine = $"{live.Process}  ·  {live.Fps:0} FPS  ·  {live.Frames:N0} frames" + (live.Processes > 1 ? $"  ·  {live.Processes} apps presenting" : "");
        LiveHistory.Add(live.Fps);
        if (LiveHistory.Count > HistorySeconds) LiveHistory.RemoveAt(0);
        Raise(nameof(Elapsed)); Raise(nameof(LiveLine)); Refresh();
        LiveUpdated?.Invoke();
    }

    private void OnSaved(RecordingMeta m)
    {
        Last = m; GlobalHotkey.Play(Cue.Saved);
        _s.Log($"Saved “{m.DisplayName}” — open the Recordings page.");
        RecordingSaved?.Invoke(m);
    }

    private void OnFailed(Exception ex) { GlobalHotkey.Play(Cue.Error); Error = ex.Message.Split('\n')[0]; Raise(nameof(HasError)); }

    private void Refresh()
    {
        string hk = HotkeyText;
        switch (State)
        {
            case RecorderState.NotArmed:
                Headline = "Recorder not armed";
                Detail = "GameBench needs a one-time administrator approval (a single Windows prompt) so Windows lets it read frame timing. Approve it now, before you start a game — never mid-game.";
                ButtonText = "Arm recorder"; break;
            case RecorderState.Arming: Headline = "Arming…"; Detail = "Approve the Windows administrator prompt."; ButtonText = "Arming…"; break;
            case RecorderState.Ready:
                Headline = _s.Recorder.AlwaysOn ? "Ready · always-on capture running" : "Ready";
                Detail = $"Start your game (from Steam, EA, Epic — however you like), get to the scene you want to measure, then press {hk}. Press {hk} again when you're done. You'll hear a sound each time." +
                         (_s.Recorder.AlwaysOn
                             ? " Frame capture is already running, so games with strict anti-cheat (e.g. Battlefield 6) can be recorded — keep GameBench open before you start them."
                             : " Always-on capture is off (see the log). For games with strict anti-cheat (e.g. Battlefield 6), start GameBench before the game.");
                ButtonText = $"Start recording ({hk})"; break;
            case RecorderState.Recording:
                Headline = $"● Recording  {Elapsed}";
                Detail = $"Press {hk} in the game to stop. Everything that presents frames is captured; the game is picked automatically afterwards.";
                ButtonText = $"Stop recording ({hk})"; break;
            case RecorderState.Starting: Headline = "Starting…"; Detail = "Getting the capture ready."; ButtonText = "Starting…"; break;
            case RecorderState.Saving: Headline = "Saving…"; Detail = "Reading the capture and picking the game's process."; ButtonText = "Saving…"; break;
            default: Headline = "Testing…"; Detail = "Recording every app for 6 seconds."; ButtonText = "Testing…"; break;
        }
        foreach (var n in new[] { nameof(State), nameof(IsRecording), nameof(NeedsArming), nameof(IsBusy) }) Raise(n);
    }
}
