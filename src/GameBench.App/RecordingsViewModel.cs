using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using GameBench.Core;
using GameBench.Core.Analysis;
using GameBench.Core.Solver;
using GameBench.Platform.Recording;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

public sealed class RecordingItemVm : Observable
{
    public static readonly RecordingItemVm None = new(new RecordingMeta { Id = "", Title = "— no comparison —" });
    public RecordingMeta Meta { get; }
    public RecordingItemVm(RecordingMeta m) => Meta = m;
    public bool IsNone => Meta.Id.Length == 0;
    public string Name => Meta.DisplayName;
    public string Game => Meta.GameName.Length > 0 ? Meta.GameName : Meta.Process;
    public string Sub => IsNone ? "" : $"{Meta.CreatedUtc.ToLocalTime():MMM d, HH:mm} · {Clock(Meta.DurationSec)} · {Meta.AvgFps:0} avg / {Meta.P1Fps:0} low";
    public string Note => string.IsNullOrWhiteSpace(Meta.Notes) ? "" : Meta.Notes.Split('\n')[0];
    public bool HasNote => Note.Length > 0;
    public void Refresh() { Raise(nameof(Name)); Raise(nameof(Sub)); Raise(nameof(Note)); Raise(nameof(HasNote)); }
    public static string Clock(double s) => TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
    public override string ToString() => Name;
}

public sealed record StatCard(string Label, string Value, string Sub, string Delta, Brush DeltaBrush);
public sealed record SpikeRow(string Time, string Ms, string Gpu, string Cpu, string Cause);
public sealed record SettingRow(string Name, string A, string B, bool Different, Brush Brush);
public sealed record GoalChoice(OptimizeMode Mode, string Label);

public sealed class RecordingsViewModel : Observable
{
    private readonly AppServices _s;
    private readonly Dictionary<string, CaptureSet> _cache = new();
    private readonly List<string> _cacheOrder = new();
    private CancellationTokenSource? _cts;
    private bool _suppress;

    public RecordingsViewModel(AppServices s)
    {
        _s = s;
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is RecordingItemVm r && (Filter.Length == 0 ||
            r.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase) || r.Game.Contains(Filter, StringComparison.OrdinalIgnoreCase) || r.Meta.Notes.Contains(Filter, StringComparison.OrdinalIgnoreCase));
        _goal = s.Settings.Goal;
        DeleteCommand = new RelayCommand(Delete, () => Selected is not null);
        OpenFolderCommand = new RelayCommand(() => { if (Selected is not null) Process.Start("explorer.exe", _s.Store.Dir(Selected.Meta.Id)); }, () => Selected is not null);
        TrimStartCommand = new RelayCommand(() => { RangeFrom = Math.Min(30, Math.Max(0, TotalSec - 10)); }, () => HasAnalysis);
        ResetRangeCommand = new RelayCommand(() => { _suppress = true; RangeFrom = 0; RangeTo = TotalSec; _suppress = false; ScheduleRecompute(); }, () => HasAnalysis);
        ClearCompareCommand = new RelayCommand(() => CompareTo = RecordingItemVm.None, () => IsComparing);
        Reload();
    }

    public ObservableCollection<RecordingItemVm> Items { get; } = new();
    public ICollectionView View { get; }
    public ObservableCollection<RecordingItemVm> CompareChoices { get; } = new();
    public ObservableCollection<ProcessInfo> ProcessChoices { get; } = new();
    public ObservableCollection<StatCard> Cards { get; } = new();
    public ObservableCollection<string> Insights { get; } = new();
    public ObservableCollection<SpikeRow> Spikes { get; } = new();
    public ObservableCollection<SettingRow> SettingRows { get; } = new();
    public ObservableCollection<string> Suggestions { get; } = new();
    public IReadOnlyList<GoalChoice> GoalChoices { get; } = new[]
    {
        new GoalChoice(OptimizeMode.Visuals, "Visuals — 60 FPS"), new GoalChoice(OptimizeMode.Balanced, "Balanced — 90 FPS"), new GoalChoice(OptimizeMode.Performance, "Performance — monitor Hz"),
    };

    public ICommand DeleteCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand TrimStartCommand { get; }
    public ICommand ResetRangeCommand { get; }
    public ICommand ClearCompareCommand { get; }

    public RecordingAnalysis? A { get; private set; }
    public RecordingAnalysis? B { get; private set; }
    public string NameA => Selected?.Name ?? "";
    public string NameB => CompareTo.IsNone ? "" : CompareTo.Name;
    public Targets GoalTargets => Targets.For(Goal, Selected?.Meta.RefreshHz is > 0 ? Selected.Meta.RefreshHz : _s.Hardware.Display.MaxHzAtResolution);
    public event Action? AnalysisChanged;
    public event Action? InspectChanged;

    // ---- list / selection --------------------------------------------------------------------------------------------
    private string _filter = "";
    public string Filter { get => _filter; set { if (Set(ref _filter, value ?? "")) View.Refresh(); } }

    private RecordingItemVm? _selected;
    public RecordingItemVm? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Raise(nameof(HasSelection)); Raise(nameof(Title)); Raise(nameof(Notes)); Raise(nameof(Subtitle)); Raise(nameof(NameA)); Raise(nameof(SettingsNote));
            ProcessChoices.Clear();
            if (value is not null) foreach (var p in value.Meta.Processes) ProcessChoices.Add(p);
            _suppress = true;
            SelectedProcess = value?.Meta.Processes.FirstOrDefault(p => p.Name == value.Meta.Process && p.Pid == value.Meta.Pid && p.Swap == value.Meta.Swap)
                              ?? value?.Meta.Processes.FirstOrDefault(p => p.Name == value.Meta.Process);
            TotalSec = SelectedProcess?.DurationSec ?? value?.Meta.DurationSec ?? 0;
            RangeFrom = value?.Meta.RangeFrom ?? 0;
            RangeTo = value is { Meta.RangeTo: > 0 } ? value.Meta.RangeTo : TotalSec;
            _suppress = false;
            RebuildCompareChoices();
            _ = RecomputeAsync();
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool HasSelection => Selected is not null;

    private RecordingItemVm _compareTo = RecordingItemVm.None;
    public RecordingItemVm CompareTo
    {
        get => _compareTo;
        set { if (Set(ref _compareTo, value ?? RecordingItemVm.None)) { Raise(nameof(IsComparing)); Raise(nameof(NameB)); CommandManager.InvalidateRequerySuggested(); _ = RecomputeAsync(); } }
    }
    public bool IsComparing => !CompareTo.IsNone;

    private OptimizeMode _goal;
    public OptimizeMode Goal
    {
        get => _goal;
        set { if (Set(ref _goal, value)) { _s.Settings.Goal = value; _s.Settings.Save(); Raise(nameof(GoalTargets)); _ = RecomputeAsync(); } }
    }

    public string Title
    {
        get => Selected?.Meta.Title ?? "";
        set { if (Selected is null || Selected.Meta.Title == value) return; Selected.Meta.Title = value; Save(Selected); Selected.Refresh(); Raise(nameof(NameA)); }
    }
    public string Notes
    {
        get => Selected?.Meta.Notes ?? "";
        set { if (Selected is null || Selected.Meta.Notes == value) return; Selected.Meta.Notes = value; Save(Selected); Selected.Refresh(); }
    }
    public string NotesB => CompareTo.Meta.Notes;
    public string Subtitle => Selected is null ? "" :
        $"{Selected.Meta.CreatedUtc.ToLocalTime():dddd d MMM yyyy, HH:mm} · {RecordingItemVm.Clock(Selected.Meta.DurationSec)} · {Selected.Meta.Process} · {Selected.Meta.Gpu} · {Selected.Meta.RefreshHz:0} Hz display";

    private ProcessInfo? _process;
    public ProcessInfo? SelectedProcess
    {
        get => _process;
        set
        {
            if (!Set(ref _process, value) || value is null || _suppress || Selected is null) return;
            Selected.Meta.Process = value.Name; Selected.Meta.Pid = value.Pid; Selected.Meta.Swap = value.Swap; Selected.Meta.RangeFrom = 0; Selected.Meta.RangeTo = 0;
            Save(Selected);
            _suppress = true; TotalSec = value.DurationSec; RangeFrom = 0; RangeTo = TotalSec; _suppress = false;
            _ = RecomputeAsync();
        }
    }

    // ---- range -----------------------------------------------------------------------------------------------------
    private double _total, _from, _to;
    public double TotalSec { get => _total; private set { Set(ref _total, value); Raise(nameof(RangeText)); } }
    public double RangeFrom { get => _from; set { if (Set(ref _from, Math.Round(value))) { Raise(nameof(RangeText)); if (!_suppress) ScheduleRecompute(); } } }
    public double RangeTo { get => _to; set { if (Set(ref _to, Math.Round(value))) { Raise(nameof(RangeText)); if (!_suppress) ScheduleRecompute(); } } }
    public string RangeText => $"{RecordingItemVm.Clock(RangeFrom)} – {RecordingItemVm.Clock(RangeTo)}  of  {RecordingItemVm.Clock(TotalSec)}";

    // ---- inspect (raw frames) --------------------------------------------------------------------------------------
    private double _inspectStart, _inspectWindow = 10;
    public double InspectStart { get => _inspectStart; set { if (Set(ref _inspectStart, value)) { Raise(nameof(InspectText)); InspectChanged?.Invoke(); } } }
    public double InspectWindow { get => _inspectWindow; set { if (Set(ref _inspectWindow, value)) { Raise(nameof(InspectText)); InspectChanged?.Invoke(); } } }
    public double InspectMax => Math.Max(1, (A?.ToSec - A?.FromSec ?? 10) - InspectWindow);
    public IReadOnlyList<double> InspectWindows { get; } = new double[] { 2, 5, 10, 30, 60 };
    public string InspectText => $"{RecordingItemVm.Clock(InspectStart)} – {RecordingItemVm.Clock(InspectStart + InspectWindow)}";

    // ---- status ----------------------------------------------------------------------------------------------------
    private bool _loading; public bool IsLoading { get => _loading; private set { Set(ref _loading, value); Raise(nameof(NotLoading)); } }
    public bool NotLoading => !IsLoading;
    private string _loadError = ""; public string LoadError { get => _loadError; private set { Set(ref _loadError, value); Raise(nameof(HasLoadError)); } }
    public bool HasLoadError => LoadError.Length > 0;
    public bool HasAnalysis => A is not null;
    public bool HasSettings => SettingRows.Count > 0;
    /// <summary>Shown instead of the settings table when the recording has no snapshot, so the gap is explained rather than silent.</summary>
    public string SettingsNote => Selected is null || HasSettings
        ? ""
        : "No settings were saved with this recording. GameBench reads a game's settings only when it has a settings profile and the settings file is found, and this game had neither when recording started.";
    public bool HasSuggestions => Suggestions.Count > 0;
    public bool HasSpikes => Spikes.Count > 0;
    public bool HasItems => Items.Count > 0;
    public bool Empty => Items.Count == 0;

    // ---- library ---------------------------------------------------------------------------------------------------
    public void Reload(string? select = null)
    {
        var keep = select ?? Selected?.Meta.Id;
        Items.Clear();
        foreach (var m in _s.Store.List()) Items.Add(new RecordingItemVm(m));
        Raise(nameof(HasItems)); Raise(nameof(Empty));
        Selected = Items.FirstOrDefault(i => i.Meta.Id == keep) ?? Items.FirstOrDefault();
    }

    private void RebuildCompareChoices()
    {
        var current = CompareTo;
        CompareChoices.Clear(); CompareChoices.Add(RecordingItemVm.None);
        if (Selected is null) return;
        // same game first, then the rest
        foreach (var i in Items.Where(i => i != Selected).OrderByDescending(i => i.Meta.GameId == Selected.Meta.GameId && i.Meta.GameId.Length > 0).ThenByDescending(i => i.Meta.CreatedUtc)) CompareChoices.Add(i);
        if (!CompareChoices.Contains(current)) _compareTo = RecordingItemVm.None; Raise(nameof(CompareTo)); Raise(nameof(IsComparing));
    }

    private void Save(RecordingItemVm i) { try { _s.Store.Save(i.Meta); } catch (Exception ex) { _s.Log("Could not save recording info: " + ex.Message); } }

    private void Delete()
    {
        if (Selected is null) return;
        if (MessageBox.Show($"Delete “{Selected.Name}” and its capture file? This can't be undone.", "Delete recording", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        var id = Selected.Meta.Id; _cache.Remove(id);
        try { _s.Store.Delete(id); } catch (Exception ex) { MessageBox.Show(ex.Message, "GameBench"); return; }
        Reload();
    }

    // ---- analysis --------------------------------------------------------------------------------------------------
    private CancellationTokenSource? _debounce;
    private void ScheduleRecompute()
    {
        _debounce?.Cancel(); var d = _debounce = new CancellationTokenSource();
        _ = Task.Delay(250, d.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => { PersistRange(); _ = RecomputeAsync(); }); });
    }

    private void PersistRange()
    {
        if (Selected is null) return;
        bool full = RangeFrom <= 0 && RangeTo >= TotalSec - 1;
        Selected.Meta.RangeFrom = full ? 0 : RangeFrom; Selected.Meta.RangeTo = full ? 0 : RangeTo; Save(Selected);
    }

    private async Task<CaptureSet> LoadCaptureAsync(RecordingMeta m)
    {
        if (_cache.TryGetValue(m.Id, out var hit)) return hit;
        var set = await Task.Run(() => PresentMonCsv.ReadAll(_s.Store.CsvPath(m.Id)));
        _cache[m.Id] = set; _cacheOrder.Remove(m.Id); _cacheOrder.Add(m.Id);
        while (_cacheOrder.Count > 3) { _cache.Remove(_cacheOrder[0]); _cacheOrder.RemoveAt(0); }       // each hour of play is ~100 MB in memory
        return set;
    }

    private static ProcessCapture PickProcess(CaptureSet set, RecordingMeta m) =>
        set.Processes.FirstOrDefault(p => p.Name == m.Process && p.Pid == m.Pid && p.Swap == m.Swap)
        ?? set.Processes.FirstOrDefault(p => p.Name == m.Process) ?? set.Processes[0];

    private async Task RecomputeAsync()
    {
        _cts?.Cancel(); var cts = _cts = new CancellationTokenSource();
        var sel = Selected; var cmp = CompareTo; var goal = Goal;
        if (sel is null) { Clear(); return; }
        IsLoading = true; LoadError = "";
        try
        {
            var capA = await LoadCaptureAsync(sel.Meta);
            var pa = PickProcess(capA, sel.Meta);
            double hzA = sel.Meta.RefreshHz > 0 ? sel.Meta.RefreshHz : _s.Hardware.Display.MaxHzAtResolution;
            double from = RangeFrom, to = RangeTo > 0 ? RangeTo : double.PositiveInfinity;
            var a = await Task.Run(() => RecordingAnalyzer.Analyze(pa.Frames, capA.PresentModes, hzA, goal, from, to));

            RecordingAnalysis? b = null;
            if (!cmp.IsNone)
            {
                var capB = await LoadCaptureAsync(cmp.Meta);
                var pb = PickProcess(capB, cmp.Meta);
                double hzB = cmp.Meta.RefreshHz > 0 ? cmp.Meta.RefreshHz : hzA;
                double bf = cmp.Meta.RangeFrom, bt = cmp.Meta.RangeTo > 0 ? cmp.Meta.RangeTo : double.PositiveInfinity;
                b = await Task.Run(() => RecordingAnalyzer.Analyze(pb.Frames, capB.PresentModes, hzB, goal, bf, bt));
            }
            if (cts.IsCancellationRequested) return;

            A = a; B = b;
            BuildCards(a, b); BuildLists(sel, cmp, a, b);
            _inspectStart = 0; Raise(nameof(InspectStart)); Raise(nameof(InspectMax)); Raise(nameof(InspectText));
            foreach (var n in new[] { nameof(HasAnalysis), nameof(NameA), nameof(NameB), nameof(NotesB), nameof(GoalTargets) }) Raise(n);
            CommandManager.InvalidateRequerySuggested();
            AnalysisChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            LoadError = ex.Message; A = null; B = null; Clear(); Raise(nameof(HasAnalysis)); AnalysisChanged?.Invoke();
            _s.Log($"Could not analyse “{sel.Name}”: {ex.Message}");
        }
        finally { if (_cts == cts) IsLoading = false; }
    }

    private void Clear()
    {
        Cards.Clear(); Insights.Clear(); Spikes.Clear(); SettingRows.Clear(); Suggestions.Clear();
        A = null; B = null; Raise(nameof(HasAnalysis)); Raise(nameof(HasSettings)); Raise(nameof(HasSuggestions)); Raise(nameof(HasSpikes)); AnalysisChanged?.Invoke();
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private void BuildCards(RecordingAnalysis a, RecordingAnalysis? b)
    {
        Cards.Clear();
        void Add(string label, double va, double? vb, string fmt, string unit, bool? higherBetter, string sub = "")
        {
            string val = va.ToString(fmt, CultureInfo.InvariantCulture) + unit, delta = ""; Brush brush = Res("Muted");
            if (vb is double bv && bv > 0)
            {
                double d = (va - bv) / bv;
                delta = $"{(d >= 0 ? "+" : "")}{d * 100:0}% vs B";
                if (higherBetter is bool hb && Math.Abs(d) >= 0.01) brush = Res((d > 0) == hb ? "Good" : "Bad");
            }
            Cards.Add(new StatCard(label, val, sub, delta, brush));
        }
        var sa = a.Summary; var sb = b?.Summary;
        var t = GoalTargets;
        Add("Average FPS", sa.AvgFps, sb?.AvgFps, "0", "", true, $"goal ≥ {t.AvgMin:0}");
        Add("1% low FPS", sa.P1Fps, sb?.P1Fps, "0", "", true, $"goal ≥ {t.P1Min:0}");
        Add("0.1% low FPS", sa.P01Fps, sb?.P01Fps, "0", "", true, "the worst stutters");
        Add("Median frame time", a.MedianMs, b?.MedianMs, "0.0", " ms", false, "typical frame");
        Add("Frame-time jitter", a.JitterMs, b?.JitterMs, "0.0", " ms", false, "unevenness frame to frame");
        double maxA = a.Frames.Max(f => f.FrameMs); double? maxB = b?.Frames.Max(f => f.FrameMs);
        Add("Worst frame", maxA, maxB, "0", " ms", false, "longest single hitch");
        if (sa.HasGpuBusy)
        {
            Add("GPU busy", sa.GpuRatio * 100, sb is null ? null : sb.GpuRatio * 100, "0", "%", null, "of each frame");
            Add("CPU busy", sa.CpuRatio * 100, sb is null ? null : sb.CpuRatio * 100, "0", "%", null, "of each frame");
        }
        var top = a.TimeShare.Where(k => k.Key != Diagnosis.Undetermined).OrderByDescending(k => k.Value).FirstOrDefault();
        Cards.Add(new StatCard("Mostly limited by", top.Value > 0 ? RecordingInsights.Name(top.Key) : "unclear", top.Value > 0 ? $"{top.Value * 100:0}% of the time" : "no GPU Busy data", "", Res("Muted")));
        Add("Frames slower than 60 FPS", a.Over60Share * 100, b is null ? null : b.Over60Share * 100, "0.0", "%", false);
    }

    private void BuildLists(RecordingItemVm sel, RecordingItemVm cmp, RecordingAnalysis a, RecordingAnalysis? b)
    {
        Insights.Clear(); foreach (var i in a.Insights) Insights.Add(i);

        Spikes.Clear();
        foreach (var sp in a.Spikes) Spikes.Add(new SpikeRow(RecordingInsights.Clock(sp.T - a.FromSec), $"{sp.Ms:0} ms", $"{sp.GpuMs:0.0} ms", $"{sp.CpuMs:0.0} ms", sp.Cause));

        SettingRows.Clear();
        var sa = sel.Meta.Settings; var sb = cmp.IsNone ? null : cmp.Meta.Settings;
        if (sa is not null)
        {
            var keys = sa.Labels.Keys.Concat(sb?.Labels.Keys ?? Enumerable.Empty<string>()).Distinct();
            foreach (var k in keys)
            {
                string va = sa.Labels.GetValueOrDefault(k, "—"), vb = sb is null ? "" : sb.Labels.GetValueOrDefault(k, "—");
                bool diff = sb is not null && va != vb;
                SettingRows.Add(new SettingRow(k, va, vb, diff, Res(diff ? "Warn" : "Text")));
            }
        }

        Suggestions.Clear();
        try
        {
            var profile = sa is null ? null : _s.Profiles.Profiles.FirstOrDefault(p => p.Id == sa.ProfileId);
            // snapshot-only profiles (no impact data, e.g. PlanetSide 2) get no suggestions rather than made-up ones
            bool tuned = profile?.Settings.Any(s => s.Impact.Gpu > 0 || s.Impact.Cpu > 0 || s.Impact.Visual > 0) ?? false;
            if (profile is not null && tuned && sa!.Levels.Count > 0 && a.Summary.HasGpuBusy)
            {
                double hz = sel.Meta.RefreshHz > 0 ? sel.Meta.RefreshHz : _s.Hardware.Display.MaxHzAtResolution;
                var opt = new Optimizer(profile, Goal, hz);
                var cfg = new SettingsState(sa.Levels);
                bool meets = opt.Passes(a.Summary);
                opt.Observe(cfg, a.Summary);
                var plan = opt.Plan(); var diff = opt.Diff(cfg, plan);
                if (diff.Count == 0) Suggestions.Add(meets ? "These settings already meet the goal and the model sees nothing worth raising." : "The model sees no settings it controls that would get you to the goal — the limit is elsewhere (see the CPU/GPU chart).");
                else
                {
                    Suggestions.Add(meets ? "You have headroom. The model suggests spending it like this:" : "To get closer to the goal, the model suggests:");
                    foreach (var d in diff) Suggestions.Add($"{d.Label}: {d.FromLabel} → {d.ToLabel}");
                    var (m, p99) = opt.Model.Predict(plan);
                    Suggestions.Add($"Model estimate afterwards: ~{1000 / m:0} FPS average, ~{1000 / p99:0} 1% low. This is a starting point, not a promise — change it, record again, and compare.");
                }
            }
        }
        catch (Exception ex) { _s.Log("Suggestion model failed: " + ex.Message); }

        Raise(nameof(HasSettings)); Raise(nameof(SettingsNote)); Raise(nameof(HasSuggestions)); Raise(nameof(HasSpikes));
    }
}
