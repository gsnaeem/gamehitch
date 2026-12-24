using System.Windows;
using System.Windows.Input;
using GameBench.Core.Analysis;
using GameBench.Platform.Engine;
using GameBench.Platform.Recording;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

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
    private const int LiveSeconds = 30;
    private bool _starting, _declined, _helperStopped, _antiCheat, _pendingSignOut, _persistentNotice;
    private readonly bool _direct;
    private RecorderState _previous;

    public HomeViewModel(AppServices s, LibraryViewModel library, INotice notice)
    {
        _s = s; _library = library; _notice = notice;
        _direct = s.Outside.Direct();
        _pendingSignOut = !_direct && s.Outside.PendingSignOut();
        _previous = s.Recorder.State;

        ToggleCommand = new RelayCommand(ToggleAsync);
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
        library.Changed += () => Ui.Post(Refresh);
        ApplyHotkey();
    }

    public event Action<RecordingMeta>? Saved;
    public event Action? StateChanged;
    /// <summary>The user asked for a restart (to get ready before the game starts).</summary>
    public event Action? RestartRequested;

    public ICommand ToggleCommand { get; }
    public ICommand PrepareCommand { get; }
    public ICommand ProblemCommand { get; }
    public ICommand StopAskingCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand DismissAntiCheatCommand { get; }
    public bool BlockedByAntiCheat => Permission == PermissionState.AntiCheatFirst;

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
    public string Instruction => HasHotkeyError ? "Choose a new hotkey in Settings" : "Start your game, then press";
    public string HeroDetail => HasHotkeyError
        ? "Hotkey unavailable. Use Start now or change it in Settings."
        : "Press again to stop";
    private string _hotkeyError = "";
    public string HotkeyError { get => _hotkeyError; private set { Set(ref _hotkeyError, value); Raise(nameof(HasHotkeyError)); } }
    public bool HasHotkeyError => HotkeyError.Length > 0;

    public void ApplyHotkey()
    {
        var error = _s.Hotkey.Register(_s.Settings.Hotkey);
        if (error is not null) _s.Log("Hotkey: " + error);
        HotkeyError = error is null ? "" : $"{HotkeyText} is already taken or can't be used, so the hotkey won't work. Pick another one in Settings.";
        foreach (var n in new[] { nameof(HotkeyText), nameof(HotkeyKeys), nameof(Instruction), nameof(HeroDetail) }) Raise(n);
    }

    // ---- errors ------------------------------------------------------------------------------------------------------
    private string _error = "";
    public string Error { get => _error; internal set { Set(ref _error, value); Raise(nameof(HasError)); } }
    public bool HasError => Error.Length > 0;

    // ---- latest result and games -------------------------------------------------------------------------------------
    public RecordingRow? Latest => _library.Latest;
    public string LatestGameName => Latest?.GameName ?? "";
    public string LatestWhen => Latest is not { } r ? ""
        : string.Join(", ", new[] { Words.CustomTitle(r.Meta), r.When, Words.Duration(r.Meta.DurationSec) }.Where(x => !string.IsNullOrEmpty(x)));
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
                return new HomeGameRow(group, g.Key, r.When, avg, low, hz, max,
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
        PermissionState.NeedsPrompt => new("Permission needed", "Give GameBench permission to read frame times",
            "Windows asks you to allow it once each time GameBench starts. Do this before you open a game, not during a match.", "Give permission", Array.Empty<string>(), Secondary: true),
        PermissionState.PendingSignOut => new("One step left", "Sign out of Windows to finish setting up",
            "Your account can now read frame times, but Windows only applies that after you sign out and back in. Until then you can allow it just for now.", "Allow for now", Array.Empty<string>()),
        PermissionState.Declined => new("No permission", "GameBench can't record without permission",
            "You chose No on the Windows prompt, so nothing was changed. Ask again whenever you're ready.", "Ask again", Array.Empty<string>(), Secondary: true),
        PermissionState.HelperStopped => new("Recording unavailable", "The background helper closed",
            "Give permission again to carry on recording. Your saved recordings are fine.", "Give permission again", Array.Empty<string>()),
        PermissionState.AntiCheatFirst => AntiCheat(RunningAntiCheatGame() ?? "Your game"),
        _ => null,
    };

    private Problem AntiCheat(string game) => new("Couldn't get ready", $"{game} opened before GameBench was ready",
        "Some anti-cheat systems block new frame time readers while the game runs. GameBench adds nothing to the game and changes no game files.",
        "Restart GameBench", new[]
        {
            $"Close {(game == "Your game" ? "the game" : game)} and wait a few seconds.",
            "Press Restart GameBench below, and say Yes if Windows asks.",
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
        else Error = "Windows didn't add your account, so GameBench will keep asking when it starts.";
        Refresh();
    }

    // ---- recording ---------------------------------------------------------------------------------------------------
    private async Task OnHotkeyAsync()
    {
        if (State is RecorderState.Ready or RecorderState.Recording && !_starting) { await ToggleAsync(); return; }
        if (_starting || State is RecorderState.Starting) return;                // a second press while starting is a double tap
        _s.Play(Cue.Error);
        _s.Log($"Hotkey ignored: GameBench is not ready (state {State}).");
        await ShowNotice(NoticeKind.Failed, "Open GameBench");
    }

    private string StopDetail => $"{Words.Hotkey(_s.Settings.Hotkey).Replace(" ", "")} to stop";

    private Task ShowNotice(NoticeKind kind, string detail)
    {
        bool wasPersistent = _persistentNotice;
        _persistentNotice = false;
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
            if (_s.Recorder.State == RecorderState.Ready && !_starting)
            {
                _starting = true; Refresh();
                try
                {
                    LiveFpsHistory.Clear(); Live = null; _noFrames = false;
                    _s.Play(Cue.Started);
                    if (_s.Settings.NoticeEnabled && _s.Settings.KeepNoticeWhileRecording)
                    {
                        _persistentNotice = true;
                        _notice.ShowPersistent(NoticeKind.Recording, StopDetail, Placement.Corner(_s.Settings.NoticeCorner));
                    }
                    else
                        // the notice is gone before the first frame is kept, so it can't change what is measured
                        await ShowNotice(NoticeKind.Recording, StopDetail);
                    await _s.Recorder.StartAsync(_s.Settings);
                    _s.Log($"Recording started ({HotkeyText} to stop).");
                }
                finally { _starting = false; Refresh(); }
            }
            else if (_s.Recorder.State == RecorderState.Recording)
            {
                _persistentNotice = false;
                _notice.Close();
                _s.Play(Cue.Stopped);
                _s.Log("Recording stopped, saving.");
                await _s.Recorder.StopAsync();
            }
        }
        catch (Exception ex) { _s.Log("Recording failed: " + ex.Message); OnFailed(ex.Message); }
    }

    private void OnNoFrames()
    {
        if (State != RecorderState.Recording || Live is not null) return;
        _noFrames = true;
        _s.Play(Cue.Error);
        if (_persistentNotice && _s.Settings.NoticeEnabled) _notice.Update(NoticeKind.NoFrames, "GameBench isn't receiving frames");
        else _ = ShowNotice(NoticeKind.NoFrames, "GameBench isn't receiving frames");
        Refresh();
    }

    internal void OnState(RecorderState state)
    {
        // back to "not ready" without us asking: the helper died
        if (state == RecorderState.NotArmed && _previous is RecorderState.Ready or RecorderState.Recording or RecorderState.Saving or RecorderState.Testing) _helperStopped = true;
        if (state is RecorderState.Ready) { _helperStopped = false; if (_s.Recorder.AlwaysOn) _antiCheat = false; }
        if (_persistentNotice && !_starting && state is not (RecorderState.Starting or RecorderState.Recording))
        {
            _persistentNotice = false;
            _notice.Close();
        }
        _previous = state;
        Refresh();
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnSaved(RecordingMeta m)
    {
        _s.Play(Cue.Saved);
        _ = ShowNotice(NoticeKind.Saved, Words.GameName(m));
        Saved?.Invoke(m);
    }

    private void OnFailed(string message)
    {
        _s.Play(Cue.Error);
        Error = Plain.Error(message);
        if (message.Contains("access denied", StringComparison.OrdinalIgnoreCase)) _antiCheat = true;
        _ = ShowNotice(NoticeKind.Failed, "Open GameBench");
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
            if (_persistentNotice && _s.Settings.NoticeEnabled) _notice.Update(NoticeKind.Recording, StopDetail);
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
