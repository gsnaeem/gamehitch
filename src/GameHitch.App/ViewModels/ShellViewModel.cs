using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

public enum Page { FirstRun, Home, Recordings, Report, Compare, Changes, Settings }

public sealed record DialogButton(string Text, string Style, int Result);

/// <summary>A question asked inside the window.</summary>
public sealed class Dialog : Observable
{
    public required string Title { get; init; }
    public string Message { get; init; } = "";
    public bool HasInput { get; init; }
    private string _input = "";
    public string Input { get => _input; set => Set(ref _input, value); }
    public required IReadOnlyList<DialogButton> Buttons { get; init; }
    public TaskCompletionSource<int> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class ShellViewModel : Observable
{
    public AppServices Services { get; }
    public Analyser Analyser { get; }
    public LibraryViewModel Library { get; }
    public HomeViewModel Home { get; }
    public ReportViewModel Report { get; }
    public CompareViewModel Compare { get; }
    public SettingsViewModel Settings { get; }
    public FindViewModel Find { get; }
    public ChangesViewModel Changes { get; }

    public ShellViewModel(AppServices s, INotice notice, FactsCache? cache = null)
    {
        Services = s;
        Analyser = new Analyser(s);
        Library = new LibraryViewModel(s, Analyser, cache);
        Home = new HomeViewModel(s, Library, notice);
        Home.MeasureStats = MeasureTimedTestAsync;
        Home.FindPreviousStats = FindPreviousTimedTestStatsAsync;
        Library.Busy = () => s.Recorder.State is RecorderState.Starting or RecorderState.Recording or RecorderState.Saving or RecorderState.Testing;
        Report = new ReportViewModel(s, Analyser, Library);
        Compare = new CompareViewModel(s, Analyser, Library);
        Settings = new SettingsViewModel(s, Home);
        Find = new FindViewModel(s);
        Changes = new ChangesViewModel(s);
        Changes.Arrived += () => { if (Page != Page.Changes) ShowToast("A setting change is waiting for you in Changes."); };
        Settings.SettingChangesToggled += () => { Changes.RaiseState(); _ = Changes.RefreshAsync(); };
        s.GamesChanged += () => { Changes.Forget(); _ = Changes.RefreshAsync(); };
        Settings.Toast += ShowToast;
        FindSettingsCommand = new RelayCommand(() => { if (Report.FindGame is { } game) Find.Open(game); });
        Home.StateChanged += Find.OnRecorderChanged;
        s.SettingsRecorder.Changed += id => Ui.Post(() => OnSettingsSaved(id));
        Settings.ThemeChosen += ThemeManager.Apply;
        Home.Saved += m => Ui.Post(() => _ = OnSavedAsync(m));
        Home.StateChanged += () => Raise(string.Empty);
        Library.Changed += () => Raise(string.Empty);
        GoCommand = new RelayCommand(p => Go(Enum.Parse<Page>((string)p!)));
        OpenCommand = new RelayCommand(p => { if (p is RecordingRow r) OpenReport(r.Meta); else if (p is GameGroup g) OpenReport(g.Latest.Meta); });
        AnswerCommand = new RelayCommand(p => Answer(p is int i ? i : 0));
        DeleteCommand = new RelayCommand(p => DeleteAsync(Row(p)));
        CompareCommand = new RelayCommand(p => { Go(Page.Compare); Compare.Open(Row(p)?.Meta.Id); });
    }

    public ICommand GoCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand AnswerCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand CompareCommand { get; }
    public ICommand FindSettingsCommand { get; }

    private RecordingRow? Row(object? p) => p as RecordingRow ?? (Report.Meta is { } m ? Library.Rows.FirstOrDefault(r => r.Meta.Id == m.Id) : null);

    // ---- pages ------------------------------------------------------------------------------------------------------
    private Page _page = Page.Home;
    public Page Page
    {
        get => _page;
        private set
        {
            if (!Set(ref _page, value)) return;
            foreach (var n in new[] { nameof(IsFirstRun), nameof(IsHome), nameof(IsRecordings), nameof(IsReport), nameof(IsCompare), nameof(IsChanges), nameof(IsSettings), nameof(ShowRail), nameof(NavHome), nameof(NavRecordings), nameof(NavCompare), nameof(NavChanges), nameof(NavSettings) }) Raise(n);
        }
    }
    public bool IsFirstRun => Page == Page.FirstRun;
    public bool IsHome => Page == Page.Home;
    public bool IsRecordings => Page == Page.Recordings;
    public bool IsReport => Page == Page.Report;
    public bool IsCompare => Page == Page.Compare;
    public bool IsSettings => Page == Page.Settings;
    public bool IsChanges => Page == Page.Changes;
    public bool ShowRail => !IsFirstRun;
    public bool NavHome { get => IsHome; set { if (value) Go(Page.Home); } }
    public bool NavRecordings { get => IsRecordings || IsReport; set { if (value) Go(Page.Recordings); } }
    public bool NavCompare { get => IsCompare; set { if (value) { Go(Page.Compare); Compare.Open(); } } }
    public bool NavChanges { get => IsChanges; set { if (value) Go(Page.Changes); } }
    public bool NavSettings { get => IsSettings; set { if (value) Go(Page.Settings); } }

    public void Go(Page p)
    {
        if (Page == Page.Settings && p != Page.Settings)
        {
            Settings.CancelCapture();
            Settings.CancelTimedTestCapture();
        }
        Page = p;
        if (p == Page.Settings) _ = Settings.RefreshAgentsAsync();
        if (p == Page.Changes) _ = Changes.RefreshAsync();
    }

    /// <summary>A suggestion is saved by another program (the MCP server), so the window looks for one now and then.</summary>
    public Task LookForChangesAsync() => IsChanges ? Changes.RefreshAsync() : Changes.PollAsync();

    public void OpenReport(RecordingMeta m) { _ = Report.Open(m); Go(Page.Report); }

    /// <summary>True when the user is looking at GameHitch.</summary>
    public Func<bool> WindowActive { get; set; } = () => true;

    private async Task OnSavedAsync(RecordingMeta m)
    {
        await Library.ReloadAsync();
        // never takes focus: the report is simply waiting when the user comes back
        if (!WindowActive() || Page is Page.Home or Page.Recordings) OpenReport(m);
        else ShowToast($"Saved your {Words.GameName(m)} recording. It's in Recordings.");
    }

    private async Task<TimedTestStats?> MeasureTimedTestAsync(RecordingMeta m)
    {
        var analysed = await Analyser.Run(m);
        return new TimedTestStats(analysed.Analysis.Summary.AvgFps, analysed.Analysis.Summary.P1Fps, analysed.Analysis.Hitches.Count);
    }

    private async Task<TimedTestStats?> FindPreviousTimedTestStatsAsync(RecordingMeta m)
    {
        var all = await Task.Run(() => Services.Store.List());
        var prev = TimedTestRules.FindPreviousCompletedSameLength(m.ToTimedTestRecord(), all.Select(x => x.ToTimedTestRecord()));
        if (prev is null) return null;
        if (Library.Rows.FirstOrDefault(r => r.Meta.Id == prev.Id)?.Facts is { } cached)
            return new TimedTestStats(cached.Avg, cached.P1, cached.Stutters);
        var prevMeta = all.First(x => x.Id == prev.Id);
        var analysed = await Analyser.Run(prevMeta, keep: false);
        return new TimedTestStats(analysed.Analysis.Summary.AvgFps, analysed.Analysis.Summary.P1Fps, analysed.Analysis.Hitches.Count);
    }

    /// <summary>The game's settings arrive a moment after a recording is saved, and again after the game closes.</summary>
    private void OnSettingsSaved(string id)
    {
        if (Report.Meta?.Id == id) Report.RefreshSettings();
        if (IsCompare) Compare.RefreshSettings(id);
        _ = Changes.CheckKeptAsync(id);                 // did the game keep an applied change?
    }

    // ---- first run --------------------------------------------------------------------------------------------------
    public bool FirstRunDone => Home.Permission == PermissionState.CanRecord || _firstRunPreview;
    public bool FirstRunAsking => !FirstRunDone;
    private bool _firstRunPreview;
    internal bool FirstRunPreviewDone { set { _firstRunPreview = value; RaiseAll(); } }
    public ICommand FinishFirstRunCommand => _finish ??= new RelayCommand(() =>
    {
        Services.Settings.FirstRunDone = true; Services.Settings.Save();
        Go(Page.Home);
    });
    private ICommand? _finish;

    // ---- rail -------------------------------------------------------------------------------------------------------
    public bool IsRecording => Home.State == RecorderState.Recording;
    public bool NeedsAttention => Home.HasProblem;
    public string RailStatus => IsRecording ? "Recording" : Home.IsCountingDown ? "Starting test" : Home.State == RecorderState.Saving ? "Saving" : Home.HasProblem ? "Needs attention" : Home.IsStarting ? "Starting" : "Ready";
    public string RailTone => IsRecording ? "Bad" : NeedsAttention ? "Warn" : "Good";
    public string Gpu => Services.Hardware is { } h ? h.Gpu.Name.Replace("NVIDIA ", "").Replace("AMD ", "").Replace("(R)", "").Replace("(TM)", "") : "Reading your PC…";
    public string Cpu => Services.Hardware?.Cpu.Replace("AMD ", "").Replace("Intel(R) ", "").Replace("Intel ", "").Replace("(R)", "").Replace("(TM)", "").Split(" @")[0].Replace(" 8-Core Processor", "").Trim() ?? "";
    public string Display => Services.Hardware is { } h ? $"{h.Display.Width} × {h.Display.Height} at {h.Display.CurrentHz} Hz" : "";
    public string RecordingCount => Library.Count > 0 ? Library.Count.ToString() : "";
    public void HardwareArrived() => RaiseAll();

    // ---- dialogs and toasts ------------------------------------------------------------------------------------------
    private Dialog? _dialog;
    public Dialog? Dialog { get => _dialog; private set { Set(ref _dialog, value); Raise(nameof(HasDialog)); Raise(nameof(NoDialog)); } }
    public bool HasDialog => Dialog is not null;
    public bool NoDialog => Dialog is null;

    public Task<int> Ask(Dialog dialog)
    {
        Dialog?.Done.TrySetResult(0);
        Dialog = dialog;
        return dialog.Done.Task;
    }

    public void Answer(int result)
    {
        var d = Dialog; Dialog = null;
        d?.Done.TrySetResult(result);
    }

    public async Task DeleteAsync(RecordingRow? row)
    {
        if (row is null) return;
        var d = new Dialog
        {
            Title = "Delete this recording?", Message = $"{row.GameName} · {row.Label} ({Words.Duration(row.Meta.DurationSec)}) and its frame data will be removed. This can't be undone.",
            Buttons = new DialogButton[] { new("Keep it", "Ghost", 0), new("Delete", "Danger", 1) },
        };
        if (await Ask(d) != 1) return;
        bool open = Report.Meta?.Id == row.Meta.Id;
        if (open) { Report.Close(); Go(Page.Recordings); }
        try { await Library.DeleteAsync(row); ShowToast("Recording deleted"); }
        catch (Exception ex) { Services.Log("Delete failed: " + ex.Message); await Library.ReloadAsync(); ShowToast("Windows couldn't delete it. Close any window showing its folder and try again."); }
    }

    private int _toastVersion;
    private string _toast = "";
    public string Toast { get => _toast; private set { Set(ref _toast, value); Raise(nameof(HasToast)); } }
    public bool HasToast => Toast.Length > 0;
    public async void ShowToast(string message)
    {
        int v = ++_toastVersion;
        Toast = message;
        await Task.Delay(2600);
        if (v == _toastVersion) Toast = "";
    }
}
