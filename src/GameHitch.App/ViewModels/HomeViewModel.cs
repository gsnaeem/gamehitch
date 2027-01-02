using System.Windows;
using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Telemetry;

namespace GameHitch.App;

public enum HomeMode { Ready, Empty, Starting, Recording, Saving, Problem }

public sealed record Problem(string Status, string Title, string Text, string Action, IReadOnlyList<string> Steps, bool Secondary = false);

public sealed record HomeGameRow(GameGroup Group, string Name, string When, double Avg, double Low, double Refresh, double RulerMax,
                                 string AvgText, string LowText, LimiterKind Limit, string LimitText, string BrushKey, string AccessibleName);

/// <summary>Home, and the recording flow behind it: permission, the one hotkey, the notice and the sounds.</summary>
public sealed class HomeViewModel : Observable
{
    private readonly AppServices _s;
    private readonly INotice _notice;
    private readonly LibraryViewModel _library;
    private readonly IClock _clock;
    private readonly ITickSource _ticks;
    private readonly TimedTestMachine _timedTest = new();
    private readonly ElapsedTimerTracker _elapsedTimer = new();
    private const int LiveSeconds = 30;
    private bool _starting, _declined, _helperStopped, _antiCheat, _pendingSignOut, _persistentNotice;
    private OverlayLevel _overlay;                                 // what stays over the game right now
    private string _caption = "";
    private Task<IReadOnlyList<PreviousRun>>? _previousRuns;      // read during a timed test's countdown
    private readonly bool _direct;
    private RecorderState _previous;

    public HomeViewModel(AppServices s, LibraryViewModel library, INotice notice)
    {
        _s = s; _library = library; _notice = notice;
        _clock = s.Clock;
        _ticks = s.Outside.TickSource();
        _ticks.Tick += OnTimerTick;
        _direct = s.Outside.Direct();
        _pendingSignOut = !_direct && s.Outside.PendingSignOut();
        _previous = s.Recorder.State;

        ToggleCommand = new RelayCommand(ToggleAsync);
        TimedTestCommand = new RelayCommand(OnTimedTestHotkeyAsync);
        PrepareCommand = new RelayCommand(PrepareAsync);
        ProblemCommand = new RelayCommand(FixAsync);
        StopAskingCommand = new RelayCommand(StopAsking);
        DismissErrorCommand = new RelayCommand(() => Error = "");
        DismissAntiCheatCommand = new RelayCommand(DismissAntiCheat);

        s.Recorder.StateChanged += st => Ui.Post(() => OnState(st));
        s.Recorder.Live += (live, elapsed) => Ui.Post(() => OnLive(live, elapsed));
        s.Recorder.Saved += m => Ui.Post(() => OnSaved(m));
        s.Recorder.Failed += ex => Ui.Post(() => OnFailed(ex.Message));        // the recorder has logged it already
        s.Recorder.NoFrames += () => Ui.Post(OnNoFrames);
        s.Recorder.EndedEarly += why => Ui.Post(() => Error = why);
        s.Recorder.Log += line => { if (line.Contains("could not start", StringComparison.OrdinalIgnoreCase) && line.Contains("access denied", StringComparison.OrdinalIgnoreCase)) Ui.Post(() => { _antiCheat = true; Refresh(); }); };
        s.Hotkey.Pressed += () => Ui.Post(() => _ = OnHotkeyAsync());
        s.TimedTestHotkey.Pressed += () => Ui.Post(() => _ = OnTimedTestHotkeyAsync());
        library.Changed += () => Ui.Post(Refresh);
        ApplyHotkey();
        ApplyTimedTestHotkey();
    }

    public event Action<RecordingMeta>? Saved;
    public event Action? StateChanged;
    /// <summary>The user asked for a restart (to get ready before the game starts).</summary>
    public event Action? RestartRequested;

    public ICommand ToggleCommand { get; }
    public ICommand TimedTestCommand { get; }
    public ICommand PrepareCommand { get; }
    public ICommand ProblemCommand { get; }
    public ICommand StopAskingCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand DismissAntiCheatCommand { get; }
    public bool BlockedByAntiCheat => Permission == PermissionState.AntiCheatFirst;
    public bool IsCountingDown => _timedTest.Phase == TimedTestPhase.LeadIn;
    public bool IsTimedTestActive => _timedTest.IsActive;
    public TimedTestPhase TimedTestPhase => _timedTest.Phase;
    public int TimedTestSecondsLeft => _timedTest.SecondsLeft;
    public string TimedTestStatusText => _timedTest.Phase == TimedTestPhase.LeadIn
        ? TimedTestRules.FormatCountdown(_timedTest.SecondsLeft, _timedTest.TestSeconds)
        : _timedTest.Phase == TimedTestPhase.Running
            ? TimedTestRules.FormatTimeLeft(_timedTest.SecondsLeft)
            : "";
    /// <summary>Optional hook to read exact report stats for a saved timed test notice.</summary>
    public Func<RecordingMeta, Task<TimedTestStats?>>? MeasureStats { get; set; }
    /// <summary>Optional hook to find the previous completed test's stats for the timed test notice.</summary>
    public Func<RecordingMeta, Task<TimedTestStats?>>? FindPreviousStats { get; set; }

    public RecorderState State => PreviewState ?? _s.Recorder.State;
    internal RecorderState? PreviewState { get; set; }
    internal PermissionState? PreviewPermission { get; set; }

    public PermissionState Permission => PreviewPermission ?? PermissionRules.Resolve(new PermissionFacts
    {
        Recorder = _s.Recorder.State, Direct = _direct, PendingSignOut = _pendingSignOut, Declined = _declined,
        HelperStopped = _helperStopped, AntiCheatBlocked = _antiCheat,
    });

    public static HomeMode ModeFor(RecorderState state, PermissionState permission, bool noRecordings, bool starting) => state switch
    {
        RecorderState.Recording => HomeMode.Recording,
        RecorderState.Saving => HomeMode.Saving,
        RecorderState.Starting or RecorderState.Arming => HomeMode.Starting,
        _ when starting => HomeMode.Starting,
        _ when permission != PermissionState.CanRecord => HomeMode.Problem,
        _ => noRecordings ? HomeMode.Empty : HomeMode.Ready,
    };

    public HomeMode Mode => ModeFor(State, Permission, _library.IsEmpty, _starting);
    public bool IsReady => Mode == HomeMode.Ready;
    public bool IsEmpty => Mode == HomeMode.Empty;
    public bool IsStarting => Mode == HomeMode.Starting;
    public bool IsRecording => Mode == HomeMode.Recording;
    public bool IsSaving => Mode == HomeMode.Saving;
    public bool HasProblem => Mode == HomeMode.Problem;
    public bool ShowHero => Mode is HomeMode.Ready or HomeMode.Empty;
    public bool ShowResults => Mode is HomeMode.Ready or HomeMode.Problem && Latest is not null;
    public string StartingText => State == RecorderState.Arming ? "Getting ready" : "Starting to record";
    public string StartingDetail => State == RecorderState.Arming ? "Say Yes to the Windows prompt." : "This takes a second or two.";

    // ---- what to press -----------------------------------------------------------------------------------------------
    public string HotkeyText => Words.Hotkey(_s.Settings.Hotkey);
    public IReadOnlyList<string> HotkeyKeys => Words.HotkeyKeys(_s.Settings.Hotkey);
    public string TimedTestHotkeyText => Words.Hotkey(_s.Settings.TimedTestHotkey);
    public IReadOnlyList<string> TimedTestHotkeyKeys => Words.HotkeyKeys(_s.Settings.TimedTestHotkey);
    public int TimedTestLength => TimedTestRules.NormalizeSeconds(_s.Settings.TimedTestSeconds);
    public string Instruction => HasHotkeyError ? "Choose a new hotkey in Settings" : "Start your game, then press";
    public string HeroDetail => HasHotkeyError
        ? "Hotkey unavailable. Use Start now or change it in Settings."
        : $"Press again to stop · {TimedTestHotkeyText} for a {TimedTestLength} s test";
    private string _hotkeyError = "";
    public string HotkeyError { get => _hotkeyError; private set { Set(ref _hotkeyError, value); Raise(nameof(HasHotkeyError)); } }
    public bool HasHotkeyError => HotkeyError.Length > 0;
    private string _timedTestHotkeyError = "";
    public string TimedTestHotkeyError { get => _timedTestHotkeyError; private set { Set(ref _timedTestHotkeyError, value); Raise(nameof(HasTimedTestHotkeyError)); } }
    public bool HasTimedTestHotkeyError => TimedTestHotkeyError.Length > 0;

    public void ApplyHotkey()
    {
        var error = _s.Hotkey.Register(_s.Settings.Hotkey);
        if (error is not null) _s.Log("Hotkey: " + error);
        HotkeyError = error is null ? "" : $"{HotkeyText} is already taken or can't be used, so the hotkey won't work. Pick another one in Settings.";
        foreach (var n in new[] { nameof(HotkeyText), nameof(HotkeyKeys), nameof(Instruction), nameof(HeroDetail) }) Raise(n);
    }

    public void ApplyTimedTestHotkey()
    {
        string? error;
        if (SameShortcut(_s.Settings.Hotkey, _s.Settings.TimedTestHotkey))
        {
            _s.TimedTestHotkey.Unregister();
            error = "same as recording hotkey";
        }
        else error = _s.TimedTestHotkey.Register(_s.Settings.TimedTestHotkey);
        if (error is not null) _s.Log("Timed test hotkey: " + error);
        TimedTestHotkeyError = error is null ? ""
            : error == "same as recording hotkey"
                ? $"{TimedTestHotkeyText} is already used for manual recording. Pick a different shortcut in Settings."
                : $"{TimedTestHotkeyText} is already taken or can't be used, so the timed test shortcut won't work. Pick another one in Settings.";
        foreach (var n in new[] { nameof(TimedTestHotkeyText), nameof(TimedTestHotkeyKeys), nameof(TimedTestLength), nameof(HeroDetail) }) Raise(n);
    }

    internal static bool SameShortcut(string a, string b) =>
        HotkeyParser.TryParse(a, out var sa, out _) && HotkeyParser.TryParse(b, out var sb, out _)
            ? sa.Modifiers == sb.Modifiers && sa.VirtualKey == sb.VirtualKey
            : string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    internal void RaiseTimedTestSettings()
    {
        Raise(nameof(TimedTestLength));
        Raise(nameof(HeroDetail));
    }

    // ---- errors ------------------------------------------------------------------------------------------------------
    private string _error = "";
    public string Error { get => _error; internal set { Set(ref _error, value); Raise(nameof(HasError)); } }
    public bool HasError => Error.Length > 0;

    // ---- latest result and games -------------------------------------------------------------------------------------
    public RecordingRow? Latest => _library.Latest;
    public string LatestGameName => Latest?.GameName ?? "";
    public string LatestWhen => Latest is not { } r ? ""
        : string.Join(", ", new[] { Words.CustomTitle(r.Meta), r.When, Words.Duration(r.Meta.DurationSec), r.TestBadge }.Where(x => !string.IsNullOrEmpty(x)));
    public double LatestAvgValue => Latest?.Facts?.Avg ?? Latest?.Meta.AvgFps ?? 0;
    public double LatestLowValue => Latest?.Facts?.P1 ?? Latest?.Meta.P1Fps ?? 0;
    public string LatestAvgText => Words.Num(LatestAvgValue);
    public string LatestLowText => Words.Num(LatestLowValue);
    public string LatestStuttersCount => Latest?.Facts is { } f ? Words.Num(f.Stutters) : "";
    public string LatestStuttersUnit => Latest?.Facts is not { } f ? "Reading…" : f.Stutters == 1 ? "stutter" : "stutters";
    public IReadOnlyList<double?>? LatestTrace => Latest?.Facts?.Trace;
    public double LatestRefreshValue => Latest?.Meta.RefreshHz > 0 ? Latest.Meta.RefreshHz : _s.Hardware?.Display.CurrentHz ?? 0;
    public LimiterKind LatestLimitKind => Latest?.Facts?.Limit ?? LimiterKind.Unknown;
    public string LatestLimitText => Latest?.Facts is not { } f ? "Reading…" : Words.LimitShort(f.Limit, f.Confidence);
    public string LatestLimitTone => LatestLimitKind switch { LimiterKind.Gpu => "Gpu", LimiterKind.Cpu => "Cpu", _ => "Other" };
    public string LatestAccessibleName => Latest is not { } r ? ""
        : $"Open latest report: {r.GameName}, {LatestWhen}, {LatestAvgText} FPS avg, {LatestLowText} 1% low, {(r.Facts is { } f ? Words.Stutters(f.Stutters) : "Reading…")}, {LatestLimitText}";

    public double HomeRulerMax
    {
        get
        {
            if (Latest is null) return 200;
            var rows = OtherGameRows();
            double maxAvg = Math.Max(LatestAvgValue, rows.Select(r => r.Facts?.Avg ?? r.Meta.AvgFps).DefaultIfEmpty(0).Max());
            double maxHz = Math.Max(LatestRefreshValue, rows.Select(RefreshFor).DefaultIfEmpty(0).Max());
            return PaceRuler.Scale(0, maxAvg, maxHz);
        }
    }

    private double RefreshFor(RecordingRow r) => r.Meta.RefreshHz > 0 ? r.Meta.RefreshHz : _s.Hardware?.Display.CurrentHz ?? 0;
    private static string RulerBrushFor(LimiterKind k) => k switch { LimiterKind.Gpu => "Gpu", LimiterKind.Cpu => "Cpu", LimiterKind.Cap => "Other", _ => "Accent" };

    private List<RecordingRow> OtherGameRows() => Latest is null ? new List<RecordingRow>()
        : _library.Rows.GroupBy(r => r.GameName).Where(g => g.Key != Latest.GameName).Take(5).Select(g => g.First()).ToList();

    /// <summary>The latest game is already shown above, so it is not listed again.</summary>
    public IReadOnlyList<HomeGameRow> OtherGames
    {
        get
        {
            if (Latest is null) return Array.Empty<HomeGameRow>();
            double max = HomeRulerMax;
            return _library.Rows.GroupBy(r => r.GameName).Where(g => g.Key != Latest.GameName).Take(5).Select(g =>
            {
                var r = g.First();
                var group = new GameGroup(g.Key, g.ToList(), 0);
                double avg = r.Facts?.Avg ?? r.Meta.AvgFps, low = r.Facts?.P1 ?? r.Meta.P1Fps, hz = RefreshFor(r);
                var limit = r.Facts?.Limit ?? LimiterKind.Unknown;
                string limitText = r.Facts is null ? "Reading…" : Words.LimitShort(r.Facts.Limit, r.Facts.Confidence);
                string whenText = r.IsTimedTest ? $"{r.When} · {r.TestBadge}" : r.When;
                return new HomeGameRow(group, g.Key, whenText, avg, low, hz, max,
                    $"{Words.Num(avg)} FPS", $"1% low {Words.Num(low)}", limit, limitText, RulerBrushFor(limit), r.AccessibleName);
            }).ToList();
        }
    }
    public bool HasOtherGames => OtherGames.Count > 0;
    public string OtherGamesRefreshLegend
    {
        get
        {
            var rates = OtherGameRows().Select(RefreshFor).Where(h => h > 0).Select(h => Math.Round(h)).Distinct().ToList();
            return rates.Count == 1 ? $"{Words.Num(rates[0])} Hz" : rates.Count > 1 ? "Screen Hz" : "";
        }
    }
    public bool HasOtherGamesRefreshLegend => OtherGamesRefreshLegend.Length > 0;
    public string OtherGamesCaption
    {
        get
        {
            var rates = OtherGameRows().Select(RefreshFor).Where(h => h > 0).Select(h => Math.Round(h)).Distinct().ToList();
            if (rates.Count == 1) return $"Bar runs from 1% low to average. Dashed line is your {Words.Num(rates[0])} Hz screen.";
            if (rates.Count > 1) return "Bar runs from 1% low to average. Dashed line is each screen's refresh rate.";
            return "Bar runs from 1% low to average.";
        }
    }

    // ---- problems ----------------------------------------------------------------------------------------------------
    /// <summary>The game with anti-cheat that is running now, if any. Looks only at the list of running names.</summary>
    internal Func<string?> RunningAntiCheatGame { get; set; } = () => null;

    public Problem? CurrentProblem => Permission switch
    {
        PermissionState.NeedsPrompt => new("Permission needed", "Give GameHitch permission to read frame times",
            "Windows asks you to allow it once each time GameHitch starts. Do this before you open a game, not during a match.", "Give permission", Array.Empty<string>(), Secondary: true),
        PermissionState.PendingSignOut => new("One step left", "Sign out of Windows to finish setting up",
            "Your account can now read frame times, but Windows only applies that after you sign out and back in. Until then you can allow it just for now.", "Allow for now", Array.Empty<string>()),
        PermissionState.Declined => new("No permission", "GameHitch can't record without permission",
            "You chose No on the Windows prompt, so nothing was changed. Ask again whenever you're ready.", "Ask again", Array.Empty<string>(), Secondary: true),
        PermissionState.HelperStopped => new("Recording unavailable", "The background helper closed",
            "Give permission again to carry on recording. Your saved recordings are fine.", "Give permission again", Array.Empty<string>()),
        PermissionState.AntiCheatFirst => AntiCheat(RunningAntiCheatGame() ?? "Your game"),
        _ => null,
    };

    private Problem AntiCheat(string game) => new("Couldn't get ready", $"{game} opened before GameHitch was ready",
        "Some anti-cheat systems block new frame time readers while the game runs. GameHitch adds nothing to the game and changes no game files.",
        "Restart GameHitch", new[]
        {
            $"Close {(game == "Your game" ? "the game" : game)} and wait a few seconds.",
            "Press Restart GameHitch below, and say Yes if Windows asks.",
            $"Start the game again, then press {HotkeyText} once you're in a match.",
        });

    private async Task FixAsync()
    {
        if (Permission == PermissionState.AntiCheatFirst) { RestartRequested?.Invoke(); return; }
        await PrepareAsync();
    }

    /// <summary>Gets ready to record. May show the Windows prompt, so it runs only at launch or from a button.</summary>
    public async Task PrepareAsync()
    {
        Error = ""; _declined = false; _helperStopped = false;
        try { await _s.Recorder.ArmAsync(); }
        catch (OperationCanceledException ex) { _declined = true; _s.Log(ex.Message); }
        catch (Exception ex) { Error = Plain.Error(ex.Message); _s.Log("Could not get ready to record: " + ex.Message); }
        Refresh();
    }

    private void StopAsking()
    {
        if (Elevation.AddCurrentUserToPerformanceLogUsers()) { _pendingSignOut = true; _declined = false; }
        else Error = "Windows didn't add your account, so GameHitch will keep asking when it starts.";
        Refresh();
    }

    // ---- recording ---------------------------------------------------------------------------------------------------
    private async Task OnHotkeyAsync()
    {
        if (_timedTest.IsActive) { await HandleTimedTestShortcutAsync(); return; }
        if (State is RecorderState.Ready or RecorderState.Recording && !_starting) { await ToggleAsync(); return; }
        if (_starting || State is RecorderState.Starting) return;                // a second press while starting is a double tap
        _s.Play(Cue.Error);
        _s.Log($"Hotkey ignored: GameHitch is not ready (state {State}).");
        await ShowNotice(NoticeKind.Failed, "Open GameHitch");
    }

    private async Task OnTimedTestHotkeyAsync()
    {
        if (_timedTest.IsActive) { await HandleTimedTestShortcutAsync(); return; }
        if (State == RecorderState.Recording && !_starting)
        {
            await ToggleAsync();
            return;
        }
        if (State == RecorderState.Ready && !_starting)
        {
            Error = "";
            int length = TimedTestRules.NormalizeSeconds(_s.Settings.TimedTestSeconds);
            var transition = _timedTest.Start(length, _clock.UtcNow);
            if (transition.Action == TimedTestActionKind.ShowCountdown)
            {
                if (_s.Settings.NoticeEnabled)
                {
                    _persistentNotice = true;
                    _notice.ShowPersistent(NoticeKind.Countdown, TimedTestRules.FormatCountdown(transition.Seconds, transition.TestSeconds),
                                           Placement.Corner(_s.Settings.NoticeCorner));
                }
                _ticks.Start(TimeSpan.FromMilliseconds(200));
                // read the tests to compare with now, while nothing is being measured yet
                var store = _s.Store;
                _previousRuns = ChosenOverlay == OverlayLevel.Full ? Task.Run(() => PreviousRuns.Load(store, length, _s.Log)) : null;
                _s.Log($"Timed test starting in {TimedTestMachine.LeadInSeconds} s ({transition.TestSeconds} s test).");
                Refresh();
            }
            return;
        }
        if (_starting || State is RecorderState.Starting) return;
        _s.Play(Cue.Error);
        _s.Log($"Timed test hotkey ignored: GameHitch is not ready (state {State}).");
        await ShowNotice(NoticeKind.Failed, "Open GameHitch");
    }

    private async Task HandleTimedTestShortcutAsync()
    {
        var transition = _timedTest.OnShortcutPressed(_clock.UtcNow);
        if (transition.Action == TimedTestActionKind.CancelLeadIn)
        {
            _ticks.Stop();
            _persistentNotice = false;
            _overlay = OverlayLevel.Off;
            _previousRuns = null;
            _notice.Close();
            _s.Play(Cue.Stopped);
            _s.Log("Timed test cancelled during countdown.");
            Refresh();
        }
        else if (transition.Action == TimedTestActionKind.StopIncomplete)
        {
            await StopTimedTestAsync(completed: false);
        }
    }

    private void OnTimerTick()
    {
        if (_timedTest.IsActive)
        {
            var transition = _timedTest.Tick(_clock.UtcNow);
            switch (transition.Action)
            {
                case TimedTestActionKind.ShowCountdown:
                    if (_persistentNotice && _s.Settings.NoticeEnabled)
                        _notice.Update(NoticeKind.Countdown, TimedTestRules.FormatCountdown(transition.Seconds, transition.TestSeconds));
                    Raise(nameof(TimedTestSecondsLeft));
                    Raise(nameof(TimedTestStatusText));
                    break;
                case TimedTestActionKind.StartCapture:
                    _ = StartTimedCaptureAsync(transition.TestSeconds);
                    break;
                case TimedTestActionKind.UpdateRunTimer:
                    RefreshOverlay();
                    Raise(nameof(TimedTestSecondsLeft));
                    Raise(nameof(TimedTestStatusText));
                    break;
                case TimedTestActionKind.StopComplete:
                    _ = StopTimedTestAsync(completed: true);
                    break;
            }
            return;
        }

        if (_elapsedTimer.Running && _elapsedTimer.Tick(_clock.UtcNow) is not null) RefreshOverlay();
    }

    // ---- the overlay -------------------------------------------------------------------------------------------------
    private OverlayLevel ChosenOverlay => _s.Settings.NoticeEnabled ? OverlayLevels.Parse(_s.Settings.Overlay) : OverlayLevel.Off;
    private NoticeCorner NoticeCorner => Placement.Corner(_s.Settings.NoticeCorner);

    private string TimerText => _timedTest.IsActive
        ? TimedTestRules.FormatTimeLeft(_timedTest.SecondsLeft)
        : TimedTestRules.FormatElapsed(_elapsedTimer.ElapsedSeconds);

    private OverlayFrame Frame => new(TimerText, _caption, OverlayText.From(Live?.Overlay));

    /// <summary>
    /// Redraws the overlay. Called when the timer's second changes, so it updates once a second, with whatever live
    /// numbers have arrived by then.
    /// </summary>
    private void RefreshOverlay()
    {
        if (!_persistentNotice || !_s.Settings.NoticeEnabled || _noFrames) return;
        if (_overlay == OverlayLevel.Full) _notice.ShowOverlay(Frame, NoticeCorner);
        else if (_overlay == OverlayLevel.Simple) _notice.Update(NoticeKind.Timer, TimerText);
    }

    /// <summary>Puts up the pill that stays for the whole recording, reusing the countdown's when there is one.</summary>
    private void ShowRecordingPill(string plainDetail)
    {
        bool open = _persistentNotice;
        _persistentNotice = true;
        if (_overlay == OverlayLevel.Full) { _notice.ShowOverlay(Frame, NoticeCorner); return; }
        var kind = _overlay == OverlayLevel.Simple ? NoticeKind.Timer : NoticeKind.Recording;
        var detail = _overlay == OverlayLevel.Simple ? TimerText : plainDetail;
        if (open) _notice.Update(kind, detail);
        else _notice.ShowPersistent(kind, detail, NoticeCorner);
    }

    private RecordingOptions Options(int? testSeconds)
    {
        var previous = testSeconds is null ? null : _previousRuns;
        _previousRuns = null;
        return new RecordingOptions(testSeconds, TimerShown: _overlay != OverlayLevel.Off)
        {
            Overlay = _overlay,
            Live = _overlay == OverlayLevel.Full ? new LiveFeed(_clock, _s.Hardware?.Display.MaxHzAtResolution ?? 0, previous) : null,
        };
    }

    private async Task StartTimedCaptureAsync(int testSeconds)
    {
        if (_s.Recorder.State != RecorderState.Ready || _starting)
        {
            _timedTest.CaptureFailed();
            StopTimers();
            _s.Play(Cue.Error);
            _s.Log($"Timed test not started: GameHitch stopped being ready during the countdown (state {State}).");
            await ShowNotice(NoticeKind.Failed, "Open GameHitch");
            Refresh();
            return;
        }

        _starting = true; Refresh();
        try
        {
            LiveFpsHistory.Clear(); Live = null; _noFrames = false;
            _overlay = ChosenOverlay;
            _caption = $"{testSeconds} s test";
            _s.Play(Cue.Started);
            if (_s.Settings.NoticeEnabled && (_overlay != OverlayLevel.Off || _s.Settings.KeepNoticeWhileRecording))
                ShowRecordingPill(_caption);
            else
                // nothing to count down, so the notice is gone before the first frame is kept, as for a manual recording
                await ShowNotice(NoticeKind.Recording, _caption);
            await _s.Recorder.StartAsync(_s.Settings, Options(testSeconds));
            var started = _timedTest.CaptureStarted(_clock.UtcNow);
            if (started.Action == TimedTestActionKind.StopIncomplete)
            {
                _s.Log("Timed test cancelled while starting; stopping as incomplete.");
                await StopTimedTestAsync(completed: false);
                return;
            }
            _ticks.Start(TimeSpan.FromMilliseconds(200));
            _s.Log($"Timed test started ({testSeconds} s, either shortcut to stop).");
        }
        catch (Exception ex)
        {
            _timedTest.CaptureFailed();
            StopTimers();
            _s.Log("Timed test failed to start: " + ex.Message);
            OnFailed(ex.Message);
        }
        finally { _starting = false; Refresh(); }
    }

    private async Task StopTimedTestAsync(bool completed)
    {
        StopTimers();
        _persistentNotice = false;
        _overlay = OverlayLevel.Off;
        _notice.Close();
        _s.Play(Cue.Stopped);
        _s.Log(completed ? "Timed test finished, saving." : "Timed test stopped early, saving as incomplete.");
        Refresh();
        await _s.Recorder.StopAsync(testCompleted: completed);
    }

    private void StopTimers()
    {
        _elapsedTimer.Stop();
        if (!_timedTest.IsActive) _ticks.Stop();
    }

    private string StopDetail => $"{Words.Hotkey(_s.Settings.Hotkey).Replace(" ", "")} to stop";

    private Task ShowNotice(NoticeKind kind, string detail)
    {
        bool wasPersistent = _persistentNotice;
        _persistentNotice = false;
        _overlay = OverlayLevel.Off;
        if (_s.Settings.NoticeEnabled)
            return _notice.ShowAsync(kind, detail, Placement.Corner(_s.Settings.NoticeCorner));
        if (wasPersistent) _notice.Close();
        return Task.CompletedTask;
    }

    public async Task ToggleAsync()
    {
        Error = "";
        try
        {
            if (_timedTest.IsActive)
            {
                await HandleTimedTestShortcutAsync();
                return;
            }
            if (_s.Recorder.State == RecorderState.Ready && !_starting)
            {
                _starting = true; Refresh();
                try
                {
                    LiveFpsHistory.Clear(); Live = null; _noFrames = false;
                    bool persistent = _s.Settings.NoticeEnabled && _s.Settings.KeepNoticeWhileRecording;
                    var level = persistent ? ChosenOverlay : OverlayLevel.Off;
                    _s.Play(Cue.Started);
                    if (persistent)
                    {
                        _elapsedTimer.Stop();
                        _overlay = level;
                        _caption = "Recording";
                        ShowRecordingPill(StopDetail);
                    }
                    else
                        // the notice is gone before the first frame is kept, so it can't change what is measured
                        await ShowNotice(NoticeKind.Recording, StopDetail);
                    await _s.Recorder.StartAsync(_s.Settings, Options(testSeconds: null));
                    if (level != OverlayLevel.Off)
                    {
                        _elapsedTimer.Start(_clock.UtcNow);
                        _ticks.Start(TimeSpan.FromMilliseconds(200));
                    }
                    _s.Log($"Recording started ({HotkeyText} to stop).");
                }
                finally { _starting = false; Refresh(); }
            }
            else if (_s.Recorder.State == RecorderState.Recording)
            {
                StopTimers();
                _persistentNotice = false;
                _overlay = OverlayLevel.Off;
                _notice.Close();
                _s.Play(Cue.Stopped);
                _s.Log("Recording stopped, saving.");
                await _s.Recorder.StopAsync();
            }
        }
        catch (Exception ex) { StopTimers(); _s.Log("Recording failed: " + ex.Message); OnFailed(ex.Message); }
    }

    private void OnNoFrames()
    {
        if (State != RecorderState.Recording || Live is not null) return;
        _noFrames = true;
        _s.Play(Cue.Error);
        if (_persistentNotice && _s.Settings.NoticeEnabled) _notice.Update(NoticeKind.NoFrames, "GameHitch isn't receiving frames");
        else _ = ShowNotice(NoticeKind.NoFrames, "GameHitch isn't receiving frames");
        Refresh();
    }

    internal void OnState(RecorderState state)
    {
        // back to "not ready" without us asking: the helper died
        if (state == RecorderState.NotArmed && _previous is RecorderState.Ready or RecorderState.Recording or RecorderState.Saving or RecorderState.Testing) _helperStopped = true;
        if (state is RecorderState.Ready) { _helperStopped = false; if (_s.Recorder.AlwaysOn) _antiCheat = false; }
        if (!_starting && state is not (RecorderState.Starting or RecorderState.Recording))
        {
            if (_timedTest.Phase is TimedTestPhase.Starting or TimedTestPhase.Running) _timedTest.StopExternally();
            StopTimers();
            if (_persistentNotice && _timedTest.Phase != TimedTestPhase.LeadIn)
            {
                _persistentNotice = false;
                _overlay = OverlayLevel.Off;
                _notice.Close();
            }
        }
        _previous = state;
        Refresh();
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnSaved(RecordingMeta m)
    {
        _s.Play(Cue.Saved);
        if (m.TestSeconds is int len) _ = ShowTimedTestResultAsync(m, len);
        else _ = ShowNotice(NoticeKind.Saved, Words.GameName(m));
        Saved?.Invoke(m);
    }

    private async Task ShowTimedTestResultAsync(RecordingMeta m, int testSeconds)
    {
        bool wasPersistent = _persistentNotice;
        _persistentNotice = false;
        _overlay = OverlayLevel.Off;
        if (!_s.Settings.NoticeEnabled)
        {
            if (wasPersistent) _notice.Close();
            return;
        }

        bool completed = m.TestCompleted == true;
        TimedTestStats current;
        try
        {
            current = (MeasureStats is not null ? await MeasureStats(m) : null)
                ?? new TimedTestStats(m.AvgFps, m.P1Fps, 0);
        }
        catch (Exception ex)
        {
            _s.Log("Reading timed test summary for notice failed: " + ex.Message);
            current = new TimedTestStats(m.AvgFps, m.P1Fps, 0);
        }

        TimedTestStats? previous = null;
        if (completed)
        {
            try
            {
                previous = FindPreviousStats is not null ? await FindPreviousStats(m) : null;
            }
            catch (Exception ex)
            {
                _s.Log("Reading previous timed test for notice failed: " + ex.Message);
            }
        }

        var text = TimedTestRules.FormatResultNotice(testSeconds, completed, current, previous);
        var kind = text.Incomplete ? NoticeKind.Incomplete : NoticeKind.Saved;
        await _notice.ShowAsync(kind, text.Detail, text.SubDetail, Notice.ResultDwell, Placement.Corner(_s.Settings.NoticeCorner));
    }

    private void OnFailed(string message)
    {
        _s.Play(Cue.Error);
        Error = Plain.Error(message);
        if (message.Contains("access denied", StringComparison.OrdinalIgnoreCase)) _antiCheat = true;
        _ = ShowNotice(NoticeKind.Failed, "Open GameHitch");
        Refresh();
    }

    public void DismissAntiCheat() { _antiCheat = false; Refresh(); }

    // ---- live ---------------------------------------------------------------------------------------------------------
    internal List<double> LiveFpsHistory { get; } = new();
    public LiveStats? Live { get; private set; }
    private double _elapsed;
    public string Elapsed => _elapsed >= 3600 ? Words.Clock(_elapsed) : $"{(int)_elapsed / 60:00}:{(int)_elapsed % 60:00}";
    public string LiveFps => Live is null ? "–" : Words.Num(Live.Fps);
    public string LiveLowest => LiveFpsHistory.Count == 0 ? "–" : Words.Num(LiveFpsHistory.Min());
    public string RecordingTitle => Live is { } l && _s.Games.FirstOrDefault(g => g.ExeNames.Contains(l.Process, StringComparer.OrdinalIgnoreCase)) is { } game
        ? $"Recording {game.Name}" : Live is null ? "Waiting for frames" : "Recording";
    private bool _noFrames;
    /// <summary>Shown once a recording has gone a while without a frame.</summary>
    public bool HasFrameWarning => _noFrames && Live is null;
    internal void PreviewNoFrames() { Live = null; _noFrames = true; Raise(nameof(RecordingTitle)); Raise(nameof(HasFrameWarning)); }
    public ChartData? LiveChart { get; private set; }
    /// <summary>False while the window is hidden or minimised: nothing is redrawn then.</summary>
    public bool Visible { get; set; } = true;

    internal void OnLive(LiveStats live, double elapsed)
    {
        Live = live; _elapsed = elapsed;
        if (_noFrames)
        {
            _noFrames = false;
            // take the warning down again
            if (_overlay != OverlayLevel.Off) RefreshOverlay();
            else if (_persistentNotice && _s.Settings.NoticeEnabled)
                _notice.Update(NoticeKind.Recording, _timedTest.Phase == TimedTestPhase.Running ? _caption : StopDetail);
        }
        LiveFpsHistory.Add(live.Fps);
        if (LiveFpsHistory.Count > LiveSeconds) LiveFpsHistory.RemoveAt(0);
        if (!Visible) return;
        LiveChart = new ChartData
        {
            XFrom = 0, XTo = LiveSeconds - 1, YMax = Math.Max(60, Math.Ceiling(LiveFpsHistory.Max() / 30) * 30 + 10),
            Series = new[] { new ChartSeries("FPS", LiveFpsHistory.Select((v, i) => new Point(LiveSeconds - LiveFpsHistory.Count + i, v)).ToList(), "Accent", 2.2) },
        };
        foreach (var n in new[] { nameof(Elapsed), nameof(LiveFps), nameof(LiveLowest), nameof(LiveChart), nameof(RecordingTitle), nameof(HasFrameWarning) }) Raise(n);
    }

    public void Refresh()
    {
        if (State is not RecorderState.Recording) _elapsed = 0;
        RaiseAll();
        StateChanged?.Invoke();
    }
}
