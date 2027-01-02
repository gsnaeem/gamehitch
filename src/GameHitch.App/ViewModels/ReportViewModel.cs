using System.Windows;
using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;
using GameHitch.Core.Summary;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

/// <param name="Time">Seconds from the start of the recording.</param>
/// <param name="Gpu">Graphics card use around that moment, or "Not read".</param>
/// <param name="Detail">What was measured, in a sentence or two. Never a cause.</param>
public sealed record StutterRow(double Time, double Ms, string When, string Took, string Gpu, string Cpu, double? GpuPct, double? CpuPct, string Cause, string Detail)
{
    public string Name => $"Stutter at {When}, frame took {Took}, graphics card use {Gpu}, processor use {Cpu}";
    public override string ToString() => Name;
}

/// <summary>One bar in the "During stutters" insight panel.</summary>
public sealed record StutterCauseBar(string Label, int Count, double Share, string BrushKey);

public sealed record SettingRow(string Name, string A, string B);
/// <summary>A setting that would ease the limit: what to lower it to, and what it usually affects.</summary>
public sealed record EasingRow(string Name, string Change, string Tags, string Source)
{
    public override string ToString() => $"{Name}, {Change.Replace("→", "to")}. {Tags}";
}
public sealed record TargetChoice(double? Fps, string Label) { public override string ToString() => Label; }
/// <summary>A <see cref="TargetPlan"/> as the Limit tab says it. Every figure in it is an estimate.</summary>
public sealed record PlanView(string Headline, string Estimate, IReadOnlyList<EasingRow> Changes, IReadOnlyList<string> Notes)
{
    public bool HasEstimate => Estimate.Length > 0;

    public static PlanView From(TargetPlan plan)
    {
        var estimate = "";
        if (plan.Estimate is { } e && plan.Changes.Count > 0)
        {
            var unless = plan.ProcessorHeadroomUnknown ? ", if the processor keeps up" : "";
            estimate = $"Estimated average: about {Words.Num(e.Fps)} FPS (range {Words.Num(e.FpsLow)} to {Words.Num(e.FpsHigh)}){unless}. " +
                       $"This recording: {Words.Num(plan.CurrentFps)} FPS.";
        }
        return new PlanView(plan.Headline, estimate, plan.Changes.Select(Row).ToList(), plan.Notes);

        static EasingRow Row(PlannedChange c)
        {
            static string Less(double share, string part) => $"{Words.Num(share * 100)}% less {part} time";
            var saves = new List<string>();
            if (c.GraphicsSaving >= 0.005) saves.Add(Less(c.GraphicsSaving, "graphics card"));
            if (c.ProcessorSaving >= 0.005) saves.Add(Less(c.ProcessorSaving, "processor"));
            var visual = c.VisualCost switch { Rating.Low => "small", Rating.Medium => "some", _ => "big" };
            var from = c.MeasuredPairs == 0 ? "General estimate"
                : c.MeasuredPairs >= TargetPlanner.PairsToTrust ? $"From {c.MeasuredPairs} pairs of your timed tests"
                : $"Half from your timed tests ({c.MeasuredPairs} {(c.MeasuredPairs == 1 ? "pair" : "pairs")})";
            var saving = saves.Count > 0 ? $"About {string.Join(" and ", saves)} · " : "";
            return new EasingRow(c.Name, $"{c.FromLabel} → {c.ToLabel}", $"{saving}{visual} change to the picture · {from}", "Source: " + c.Source);
        }
    }
}
public sealed record ChangedSetting(string Name, string Before, string After);
public sealed record AppChoice(ProcessInfo Info, string Label) { public override string ToString() => Label; }

/// <summary>Groups stutter frames by what was measured in them. Pure helper for tests and view model.</summary>
public static class StutterInsights
{
    public static IReadOnlyList<StutterCauseBar> Group(IEnumerable<Spike> spikes)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in spikes)
        {
            var g = Words.StutterGroup(s.Cause);
            counts[g] = counts.GetValueOrDefault(g) + 1;
        }
        if (counts.Count == 0) return Array.Empty<StutterCauseBar>();
        int max = counts.Values.Max();
        return counts
            .OrderBy(kv => kv.Key == Words.GroupUnclear ? 1 : 0)
            .ThenByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new StutterCauseBar(kv.Key, kv.Value, kv.Value / (double)max, Brush(kv.Key)))
            .ToList();
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return 0;
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static string Brush(string group) => group switch
    {
        Words.GroupProcessor => "Cpu",
        Words.GroupGraphics => "Gpu",
        Words.GroupBothBusy => "Warn",
        Words.GroupNeither => "Text2",
        _ => "Other",
    };
}

/// <summary>One recording's report: a header with the answers, and five tabs with the evidence.</summary>
public sealed class ReportViewModel : Observable
{
    public const int OverviewTab = 0, LimitTab = 1, StuttersTab = 2, HardwareTab = 3, SettingsTab = 4;

    private readonly AppServices _s;
    private readonly Analyser _analyser;
    private readonly LibraryViewModel _library;
    private int _version;
    private CancellationTokenSource? _debounce;
    private bool _loadingFields;
    private double? _loadedStripTime;
    private int _loadedStripVersion = -1;

    public ReportViewModel(AppServices s, Analyser analyser, LibraryViewModel library)
    {
        _s = s; _analyser = analyser; _library = library;
        ResetTrimCommand = new RelayCommand(() => { _trim.Reset(); TrimChanged(); });
        TrimToZoomCommand = new RelayCommand(TrimToZoom);
        ZoomCommand = new RelayCommand(p => { if (p is ValueTuple<double, double> range) Zoom(range.Item1, range.Item2); });
        ShowAllCommand = new RelayCommand(ShowAll);
        ShowLimitCommand = new RelayCommand(() => SelectedTab = LimitTab);
        ShowSettingsCommand = new RelayCommand(() => SelectedTab = SettingsTab);
        ChooseStutterCommand = new RelayCommand(p => { if (p is double time) ChooseStutter(time); });
        PreviousStutterCommand = new RelayCommand(PreviousStutter, () => CanPreviousStutter);
        NextStutterCommand = new RelayCommand(NextStutter, () => CanNextStutter);
    }

    /// <summary>How long after a trim change the numbers are worked out again.</summary>
    public TimeSpan TrimDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    public Task Pending { get; private set; } = Task.CompletedTask;

    public ICommand ResetTrimCommand { get; }
    public ICommand TrimToZoomCommand { get; }
    public ICommand ZoomCommand { get; }
    public ICommand ShowAllCommand { get; }
    public ICommand ShowLimitCommand { get; }
    public ICommand ShowSettingsCommand { get; }
    public ICommand ChooseStutterCommand { get; }
    public ICommand PreviousStutterCommand { get; }
    public ICommand NextStutterCommand { get; }

    private int _tab;
    public int SelectedTab
    {
        get => _tab;
        set
        {
            if (value < 0 || !Set(ref _tab, value)) return;
            if (_tab == StuttersTab) EnsureStripLoaded();
        }
    }
    /// <summary>A different recording was opened: every tab starts at its top.</summary>
    public event Action? Opened;

    public RecordingMeta? Meta { get; private set; }
    public Analysed? Data { get; private set; }
    public bool Has => Data is not null;
    public bool Loading { get; private set; }
    public string LoadError { get; private set; } = "";
    public bool HasError => LoadError.Length > 0;

    /// <summary>Shows a recording. Anything still pending for the previous one is dropped first.</summary>
    public Task Open(RecordingMeta meta)
    {
        _debounce?.Cancel();
        bool other = Meta?.Id != meta.Id;
        Meta = meta;
        _loadingFields = true;
        if (other)
        {
            Data = null; SelectedTab = OverviewTab; _range.All(); _hardwareHover = null; ForgetMoment();
            Changed = Array.Empty<ChangedSetting>(); ChangedWhen = ChangedNote = "";
            UnchangedSections = Array.Empty<SettingSection>();
            Opened?.Invoke();
        }
        _trim.Load(meta.Processes.FirstOrDefault(p => p.Name == meta.Process && p.Pid == meta.Pid && p.Swap == meta.Swap)?.DurationSec ?? meta.DurationSec, meta.RangeFrom, meta.RangeTo);
        Apps = meta.Processes.OrderByDescending(p => p.Frames).Select(p => new AppChoice(p, $"{Words.AppName(p.Name)}  ({Words.Duration(p.DurationSec)}, {p.Frames:N0} frames)")).ToList();
        _app = Apps.FirstOrDefault(a => a.Info.Name == meta.Process && a.Info.Pid == meta.Pid && a.Info.Swap == meta.Swap) ?? Apps.FirstOrDefault(a => a.Info.Name == meta.Process);
        _loadingFields = false;
        return Pending = Recompute();
    }

    public void Close() { _debounce?.Cancel(); _version++; _stripVersion++; _changesVersion++; Meta = null; Data = null; RaiseAll(); }

    private async Task Recompute()
    {
        int version = ++_version;
        var meta = Meta;
        if (meta is null) return;
        Loading = true; LoadError = ""; RaiseAll();
        try
        {
            var data = await _analyser.Run(meta);
            if (version != _version) return;
            Apply(data);
            _library.Update(data);
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            _s.Log($"Could not analyse “{meta.DisplayName}”: {ex.Message}");
            Data = null; LoadError = Plain.Error(ex.Message);
        }
        Loading = false;
        RaiseAll();
    }

    // ---- the header, on every tab --------------------------------------------------------------------------------------
    public string GameName => Meta is null ? "" : Words.GameName(Meta);
    public string WhenLine { get; private set; } = "";
    public string Headline { get; private set; } = "";
    public string Avg { get; private set; } = "";
    public string Low { get; private set; } = "";
    public string StutterCount { get; private set; } = "";
    public string StutterUnit { get; private set; } = "";
    public LimiterKind Limit { get; private set; } = LimiterKind.Unknown;
    public string LimitName { get; private set; } = "";
    public string LimitDetail { get; private set; } = "";

    public bool IsTrimmed => Meta is { } m && (m.RangeFrom > 0 || m.RangeTo > 0);
    public string TrimMarker => IsTrimmed ? $"Trimmed {Words.Clock(Meta!.RangeFrom)}–{Words.Clock(TrimEnd)}" : "";
    private double TrimEnd => Meta is { RangeTo: > 0 } m ? m.RangeTo : _trim.Total;

    // ---- overview ------------------------------------------------------------------------------------------------------
    public ChartData? FpsChart { get; private set; }
    public string FpsLineName { get; private set; } = "Each second";
    public bool HasShades => FpsChart?.Shades.Count > 0;
    public bool HasStutters => Data?.Analysis.Hitches.Count > 0;
    public string RefreshLegend { get; private set; } = "";
    public string TryTitle { get; private set; } = "";
    public string TryWhy { get; private set; } = "";
    public string ChartSummary => Has ? $"Frame rate over time. Average {Avg}, 1% low {Low}, {StutterCount} {StutterUnit}." : "Frame rate over time";
    public string LoadingWarning { get; private set; } = "";
    public bool HasLoadingWarning => LoadingWarning.Length > 0;

    private TelemetrySummary? _pc;
    public IReadOnlyList<PcMeter> Meters { get; private set; } = Array.Empty<PcMeter>();
    public string MetersNote { get; private set; } = "";

    // ---- hardware ------------------------------------------------------------------------------------------------------
    public IReadOnlyList<HardwareRow> Hardware { get; private set; } = Array.Empty<HardwareRow>();
    public bool HasHardware => Hardware.Count > 0;
    public bool NoHardware => Has && !HasHardware;
    public string UnreadNote { get; private set; } = "";

    private double? _hardwareHover;
    public double? HardwareHoverTime { get => _hardwareHover; set => Set(ref _hardwareHover, value); }

    private void Apply(Analysed d)
    {
        Data = d;
        OfferTargets(d.RefreshHz);
        var a = d.Analysis; var s = a.Summary; var l = a.Limiter; var h = a.Hitches; var m = d.Meta;
        double leftOut = a.Excluded.Ranges.Sum(r => r.To - r.From);
        var when = Words.When(m.CreatedUtc.ToLocalTime(), DateTime.Now);
        var testLabel = TimedTestRules.ReportLabel(m.TestSeconds, m.TestCompleted);
        WhenLine = (Words.CustomTitle(m) is { } title ? $"{title}, {when.Replace("Today", "today").Replace("Yesterday", "yesterday")}" : when) +
                   $", {Words.Duration(m.DurationSec)} recorded" +
                   (testLabel.Length > 0 ? $", {testLabel}" : "") +
                   (leftOut >= 1 ? $", {Words.Duration(leftOut)} left out" : "");
        Headline = Words.Headline(l, h, s.AvgFps, s.P1Fps);
        Avg = Words.Num(s.AvgFps);
        Low = Words.Num(s.P1Fps);
        StutterCount = Words.Num(h.Count);
        StutterUnit = h.Count == 1 ? "stutter" : "stutters";

        Limit = l.Verdict;
        (LimitName, LimitDetail) = LimitWords(l);
        LoadingWarning = a.Excluded.Note is not null ? "Long loading-like stretches kept. Trim if needed." : "";

        _range.Load(a.TotalSec);
        _pc = PcReadings.Summarize(d);
        Meters = PcReadings.Meters(_pc);
        MetersNote = PcReadings.Footnote(_pc);
        UnreadNote = PcReadings.Unread(d.Telemetry);

        Stutters = h.All.Select(x => Row(x, d.Telemetry)).ToList();
        StutterCauses = StutterInsights.Group(h.All);
        if (h.All.Count > 0)
        {
            LongestStutterText = $"{Words.Num(h.All.Max(x => x.Ms))} ms";
            TypicalStutterText = $"{Words.Num(StutterInsights.Median(h.All.Select(x => x.Ms)))} ms";
            StuttersPerMinText = Words.Num(h.PerMin, "0.0");
        }
        else
        {
            LongestStutterText = TypicalStutterText = StuttersPerMinText = "";
        }

        // keep previous selection if it survived a trim, otherwise auto-select the longest stutter
        _stutter = (_stutter is null ? null : Stutters.FirstOrDefault(x => x.Time == _stutter.Time))
                   ?? Stutters.OrderByDescending(x => x.Ms).ThenBy(x => x.Time).FirstOrDefault();

        _loadedStripTime = null;
        _loadedStripVersion = -1;
        StripFrames = Array.Empty<double>();
        StripProblem = "";

        BuildCharts();
        RefreshLegend = FpsChart!.Reference is double r ? $"{Words.Num(r)} Hz" : "";

        BuildSettings(m);
        CompareWithPrevious(d);

        // lazy strip loading: only hit capture.csv while Stutters tab is active
        if (_tab == StuttersTab) EnsureStripLoaded();
    }

    /// <summary>What held it back, in two short lines.</summary>
    public static (string Name, string Detail) LimitWords(LimiterResult l) => l.Verdict switch
    {
        LimiterKind.Mixed => ("Mixed", "CPU & GPU"),
        LimiterKind.Unknown => ("Unknown", "unclear"),
        _ => (Words.LimitName(l.Verdict), $"{l.Confidence.ToString().ToLowerInvariant()} confidence"),
    };

    /// <summary>Everything drawn over time, for the stretch now shown.</summary>
    private void BuildCharts()
    {
        if (Data is not { } d) return;
        var full = BuildFpsChart(d);
        double bin = Math.Clamp((d.Analysis.ToSec - d.Analysis.FromSec) / 1200.0, 1.0, 10.0);
        FpsLineName = bin < 1.5 ? "Each second" : $"Every {Words.Num(bin)} seconds";
        FpsChart = full with { XFrom = _range.From, XTo = _range.To };
        FrameChart = BuildFrameChart(d);
        Hardware = PcReadings.Rows(d.Telemetry, _pc, FpsChart);
    }

    /// <summary>The frame rate over the whole recording: a line, and a band down to the slowest moments.</summary>
    public static ChartData BuildFpsChart(Analysed d)
    {
        var a = d.Analysis;
        var avg = a.Timeline.Select(p => new Point(a.FromSec + p.T, p.Frames > 0 ? p.AvgFps : double.NaN)).ToList();
        var low = a.Timeline.Select(p => new Point(a.FromSec + p.T, p.Frames > 0 ? p.LowFps : double.NaN)).ToList();
        var values = a.Timeline.Where(p => p.Frames > 0).Select(p => p.AvgFps).OrderBy(v => v).ToList();
        double typicalMax = values.Count > 0 ? values[(int)(0.99 * (values.Count - 1))] : 60;
        double hz = d.RefreshHz;
        // the refresh line is drawn when the game got reasonably close to it; otherwise it would squash the trace
        bool line = hz > 0 && typicalMax >= hz * 0.45;
        double yMax = Math.Ceiling(Math.Max(typicalMax * 1.12, line ? hz * 1.08 : 0) / 10) * 10;

        var shades = Shades(d);
        // a left out stretch is a gap in the lines, not a straight line across it
        List<Point> Cut(List<Point> points) => points.Select(p => shades.Any(s => p.X > s.From && p.X < s.To) ? new Point(p.X, double.NaN) : p).ToList();
        var average = Cut(avg);

        return new ChartData
        {
            XFrom = 0, XTo = Math.Max(1, a.TotalSec), YMax = yMax, Reference = line ? hz : null, Shades = shades,
            Series = new[] { new ChartSeries("Slowest moments", Cut(low), "Accent", 0, Floor: average), new ChartSeries("Frame rate", average, "Accent", 2) },
            Stutters = a.Hitches.All.Select(s => (s.T, s.Ms)).ToList(), ShowDiamonds = true, ValueSuffix = " FPS",
        };
    }

    private static List<ChartShade> Shades(Analysed d)
    {
        var a = d.Analysis; var m = d.Meta;
        var shades = new List<ChartShade>();
        if (m.RangeFrom > 0) shades.Add(new ChartShade(0, m.RangeFrom, "Trimmed"));
        if (m.RangeTo > 0 && m.RangeTo < a.TotalSec - 1) shades.Add(new ChartShade(m.RangeTo, a.TotalSec, "Trimmed"));
        shades.AddRange(a.Excluded.Ranges.Select(r => new ChartShade(r.From, r.To, Words.ExcludedReason(r.Reason))));
        return shades;
    }

    // ---- zoom: what the charts show, never what the numbers say ---------------------------------------------------------
    private readonly TimeRange _range = new();
    public double ViewFrom => _range.From;
    public double ViewTo => _range.To;
    public bool IsZoomed => !_range.IsAll;
    public string RangeText => IsZoomed ? $"{Words.Clock(_range.From)}–{Words.Clock(_range.To)}" : "";

    public void Zoom(double from, double to)
    {
        if (Data is null) return;
        _range.Set(from, to);
        RangeChanged();
    }

    public void ShowAll()
    {
        _range.All();
        RangeChanged();
    }

    private void RangeChanged()
    {
        BuildCharts();
        foreach (var n in new[] { nameof(ViewFrom), nameof(ViewTo), nameof(IsZoomed), nameof(RangeText), nameof(FpsChart), nameof(FrameChart), nameof(Hardware) }) Raise(n);
    }

    // ---- the limit: why this verdict, and what would ease it -------------------------------------------------------------
    public string LimitWhy { get; private set; } = "";
    public IReadOnlyList<EvidenceLine> Evidence { get; private set; } = Array.Empty<EvidenceLine>();
    /// <summary>A cap, a mixed verdict and an unknown one have something to say, not a list of settings.</summary>
    public string EasingHeading { get; private set; } = "";
    public string LimitAdvice { get; private set; } = "";
    public IReadOnlyList<EasingRow> Easing { get; private set; } = Array.Empty<EasingRow>();
    public bool HasEasing => Easing.Count > 0;

    private void BuildLimit(GameSettingsSnapshot? settings)
    {
        if (Data is not { } d) return;
        var report = LimitReport.Assess(d.Analysis.Limiter, _pc, settings, _s.Tuning);
        (TryTitle, TryWhy) = Words.TryNext(d.Analysis.Limiter, d.Analysis.Hitches, d.Analysis.Summary.AvgFps, report);
        LimitWhy = report.Why;
        Evidence = report.Evidence;
        LimitAdvice = report.Advice;
        EasingHeading = d.Analysis.Limiter.Verdict is LimiterKind.Gpu or LimiterKind.Cpu ? "Settings that would ease it" : "What to do";
        Easing = report.Easing.Select(Row).ToList();

        static EasingRow Row(KnownSetting k)
        {
            var e = k.Entry;
            var visual = e.VisualCost switch { Rating.Low => "small", Rating.Medium => "some", _ => "big" };
            var tags = $"Affects {LimitReport.Loads(e.Affects)} · {e.Cost.ToString().ToLowerInvariant()} speed cost · {visual} change to the picture";
            return new EasingRow(e.Name, $"{k.Current} → {k.Next}", tags, "Source: " + e.Source);
        }
        PlanTarget();
    }

    // ---- target frame rate: which changes would reach it, as an estimate -------------------------------------------------
    private static readonly double[] CommonTargets = { 30, 60, 90, 120, 144, 165, 240 };
    private static readonly TargetChoice NoTarget = new(null, "No target");
    private TargetChoice _target = NoTarget;
    private int _planVersion;

    public IReadOnlyList<TargetChoice> Targets { get; private set; } = new[] { NoTarget };
    public TargetChoice? Target
    {
        get => _target;
        set
        {
            if (value is null || value == _target) return;
            _target = value;
            PlanTarget();
            Raise();
        }
    }
    public bool HasTarget => _target.Fps is not null;
    public bool NoTargetChosen => !HasTarget;
    /// <summary>Null while it is being worked out.</summary>
    public PlanView? Plan { get; private set; }
    public Task PlanPending { get; private set; } = Task.CompletedTask;

    private void OfferTargets(double refreshHz)
    {
        var rates = CommonTargets.AsEnumerable();
        if (refreshHz > 0) rates = rates.Append(Math.Round(refreshHz));
        if (_target.Fps is double chosen) rates = rates.Append(chosen);
        var choices = rates.Distinct().Order().Select(f => new TargetChoice(f, $"{f:0} FPS")).Prepend(NoTarget).ToList();
        if (choices.SequenceEqual(Targets)) return;
        Targets = choices;
        Raise(nameof(Targets));
        Raise(nameof(Target));
    }

    /// <summary>Works the plan out off the UI thread: it reads the game's timed tests again.</summary>
    private void PlanTarget()
    {
        int version = ++_planVersion;
        Plan = null;
        RaisePlan();
        if (_target.Fps is not double target || Data is not { } d) { PlanPending = Task.CompletedTask; return; }
        var (store, calibration, table, refresh) = (_s.Store, _s.Calibration, _s.Tuning, !_s.Measuring);
        PlanPending = Run();

        async Task Run()
        {
            PlanView view;
            try
            {
                view = PlanView.From(await Task.Run(() =>
                    TargetPlanning.Plan(store, calibration, table, d.Meta, d.Analysis.Frames, d.Analysis.Limiter, target, refresh, _s.Log)));
            }
            catch (Exception ex)
            {
                _s.Log("Could not work out the target plan: " + ex.Message);
                view = new PlanView("GameHitch couldn't work out a plan for this recording.", "", Array.Empty<EasingRow>(), Array.Empty<string>());
            }
            if (version != _planVersion) return;
            Plan = view;
            RaisePlan();
        }
    }

    private void RaisePlan()
    {
        foreach (var n in new[] { nameof(Plan), nameof(HasTarget), nameof(NoTargetChosen) }) Raise(n);
    }

    // ---- stutters ------------------------------------------------------------------------------------------------------
    public ChartData? FrameChart { get; private set; }
    public IReadOnlyList<StutterRow> Stutters { get; private set; } = Array.Empty<StutterRow>();
    public IReadOnlyList<StutterCauseBar> StutterCauses { get; private set; } = Array.Empty<StutterCauseBar>();
    public bool NoStutters => Has && !HasStutters;
    public string LongestStutterText { get; private set; } = "";
    public string TypicalStutterText { get; private set; } = "";
    public string StuttersPerMinText { get; private set; } = "";
    public string FrameChartSummary => Has
        ? (HasStutters ? $"Frame times over time. {StutterCount} {StutterUnit}, longest {LongestStutterText}, typical {TypicalStutterText}." : "Frame times over time. No stutters.")
        : "Frame times over time";

    private StutterRow? _stutter;
    public StutterRow? SelectedStutter
    {
        get => _stutter;
        set { if (value is not null && value != _stutter) ChooseStutter(value.Time); }
    }

    private int SelectedStutterIndex => _stutter is null ? -1 : Stutters.ToList().IndexOf(_stutter);
    public bool CanPreviousStutter => SelectedStutterIndex > 0;
    public bool CanNextStutter => SelectedStutterIndex >= 0 && SelectedStutterIndex < Stutters.Count - 1;

    public IReadOnlyList<double> StripFrames { get; private set; } = Array.Empty<double>();
    public bool HasStrip => StripFrames.Count > 0;
    public double StripSlowFromMs { get; private set; } = double.PositiveInfinity;
    public string StripProblem { get; private set; } = "";
    public bool HasStripProblem => StripProblem.Length > 0;
    public string StripHeadline => _stutter is { } s ? $"{s.When} · {s.Took}" : "";
    public string StripGpu => _stutter?.GpuPct is double g ? $"{Words.Num(g)}%" : "";
    public bool HasStripGpu => StripGpu.Length > 0;
    public string StripCpu => _stutter?.CpuPct is double c ? $"{Words.Num(c)}%" : "";
    public bool HasStripCpu => StripCpu.Length > 0;
    public string StripPosition => SelectedStutterIndex >= 0 ? $"{SelectedStutterIndex + 1} of {Stutters.Count}" : "";

    public Task StripPending { get; private set; } = Task.CompletedTask;
    private int _stripVersion;

    private void ForgetMoment()
    {
        _stripVersion++;
        _stutter = null;
        _loadedStripTime = null;
        _loadedStripVersion = -1;
        StripFrames = Array.Empty<double>();
        StripProblem = "";
        RaiseStrip();
    }

    private void RaiseStrip()
    {
        foreach (var n in new[]
        {
            nameof(SelectedStutter), nameof(CanPreviousStutter), nameof(CanNextStutter),
            nameof(StripFrames), nameof(HasStrip), nameof(StripSlowFromMs),
            nameof(StripProblem), nameof(HasStripProblem),
            nameof(StripHeadline), nameof(StripGpu), nameof(HasStripGpu), nameof(StripCpu), nameof(HasStripCpu), nameof(StripPosition),
        }) Raise(n);
    }

    /// <summary>Selects a stutter, opens the Stutters tab and loads its frame strip without zooming the chart.</summary>
    public void ChooseStutter(double time)
    {
        if (Data is null || Stutters.Count == 0) return;
        if (Stutters.MinBy(r => Math.Abs(r.Time - time)) is not { } row) return;
        _stutter = row;
        _tab = StuttersTab;
        Raise(nameof(SelectedTab));
        FrameChart = BuildFrameChart(Data);
        Raise(nameof(FrameChart));
        _ = LoadStrip(row);
    }

    public void PreviousStutter()
    {
        int i = SelectedStutterIndex;
        if (i > 0) ChooseStutter(Stutters[i - 1].Time);
    }

    public void NextStutter()
    {
        int i = SelectedStutterIndex;
        if (i >= 0 && i < Stutters.Count - 1) ChooseStutter(Stutters[i + 1].Time);
    }

    private void EnsureStripLoaded()
    {
        if (Data is null || _stutter is not { } row) return;
        if (_loadedStripVersion == _version && _loadedStripTime == row.Time) return;
        _ = LoadStrip(row);
    }

    /// <summary>Reads the few frames around the selected stutter from capture.csv, off the UI thread.</summary>
    private Task LoadStrip(StutterRow row)
    {
        return StripPending = Load();

        async Task Load()
        {
            if (Data is not { } d || Meta is not { } meta) return;
            int version = ++_stripVersion;
            int dataVersion = _version;
            _loadedStripTime = row.Time;
            _loadedStripVersion = dataVersion;
            StripProblem = "";
            StripFrames = Array.Empty<double>();
            RaiseStrip();
            // half a second around it; a longer stall gets room on both sides to be seen against
            double ms = row.Ms, half = Math.Max(0.25, ms / 2000);
            double from = row.Time - ms / 1000 - half, to = row.Time + half;
            var path = _s.Store.CsvPath(meta.Id); var c = d.Capture;
            var slice = await Task.Run(() => FrameSlice.Read(path, c.Name, c.Pid, c.Swap, from, to));
            if (version != _stripVersion) return;
            StripSlowFromMs = Hitches.Threshold(d.Analysis.MedianMs);
            StripFrames = slice.Frames.Select(f => f.Ms).ToList();
            StripProblem = slice.Problem;
            RaiseStrip();
        }
    }

    /// <summary>What was measured around one slow frame.</summary>
    public static StutterRow Row(Spike s, IReadOnlyList<TelemetrySample> telemetry)
    {
        TelemetrySample? Near(Func<TelemetrySample, double?> get) =>
            telemetry.Where(x => Math.Abs(x.T - s.T) <= 2 && get(x) is not null).MinBy(x => Math.Abs(x.T - s.T));
        double? gpu = Near(x => x.GpuUtilPct)?.GpuUtilPct, cpu = Near(x => x.CpuPct)?.CpuPct;
        string at = Words.Clock(s.T), frame = Words.StutterDetail(s.Cause);
        string use = (gpu, cpu) switch
        {
            (double g, double c) => $"At {at} the graphics card was {Words.Num(g)}% busy and the processor {Words.Num(c)}%.",
            (double g, null) => $"At {at} the graphics card was {Words.Num(g)}% busy. Processor use was not read.",
            (null, double c) => $"At {at} the processor was {Words.Num(c)}% busy. Graphics card use was not read.",
            _ => $"Graphics card and processor use were not read at {at}.",
        };
        string Percent(double? v) => v is double p ? Words.Num(p) + "%" : PcReadings.NotRead;
        return new StutterRow(s.T, s.Ms, at, $"{Words.Num(s.Ms)} ms", Percent(gpu), Percent(cpu), gpu, cpu, s.Cause,
                              $"{use} Frame timing: {char.ToLowerInvariant(frame[0])}{frame[1..]}.");
    }

    private ChartData BuildFrameChart(Analysed d) => BuildFrameChart(d, _range.From, _range.To, _stutter?.Time);

    internal static ChartData BuildFrameChart(Analysed d, double from, double to, double? selectedTime)
    {
        var a = d.Analysis;
        var (average, max) = Buckets(a.Frames, from, to, 600);
        double p999 = a.Percentiles.FirstOrDefault(p => p.WorstPercent == 0.1).Fps is double fps and > 0 ? 1000 / fps : max;
        return new ChartData
        {
            XFrom = from, XTo = to, YMax = Math.Ceiling(Math.Max(20, Math.Min(Math.Max(max, 1), Math.Max(p999 * 2.5, 120))) / 10) * 10,
            Series = new[] { new ChartSeries("Average", average, "Accent", 2) },
            Shades = Shades(d), Stutters = a.Hitches.All.Select(s => (s.T, s.Ms)).ToList(),
            ShowDiamonds = false, SelectedStutterTime = selectedTime,
            ValueFormat = "0.0", ValueSuffix = " ms", AxisSuffix = " ms",
        };
    }

    /// <summary>Frame times averaged per time slice (empty slices break the line), and the longest of them.</summary>
    public static (List<Point> Average, double Max) Buckets(IReadOnlyList<FrameRow> frames, double from, double to, int count)
    {
        var sum = new double[count]; var n = new int[count];
        double width = Math.Max(1e-6, (to - from) / count), top = 0;
        foreach (var f in frames)
        {
            if (f.TimeSec < from || f.TimeSec > to) continue;
            int i = Math.Min(count - 1, (int)((f.TimeSec - from) / width));
            sum[i] += f.FrameMs; n[i]++; top = Math.Max(top, f.FrameMs);
        }
        var average = new List<Point>(count);
        int emptyRun = 0;
        for (int i = 0; i < count; i++)
        {
            double t = from + (i + 0.5) * width;
            if (n[i] == 0)
            {
                if (++emptyRun * width > 1) average.Add(new Point(t, double.NaN));
                continue;
            }
            emptyRun = 0;
            average.Add(new Point(t, sum[i] / n[i]));
        }
        return (average, top);
    }

    // ---- game settings at the time ------------------------------------------------------------------------------
    public IReadOnlyList<SettingSection> SettingSections { get; private set; } = Array.Empty<SettingSection>();
    public IReadOnlyList<SettingSection> UnchangedSections { get; private set; } = Array.Empty<SettingSection>();
    public bool HasSettings => SettingSections.Count > 0;
    public bool NoSettings => Has && !HasSettings;
    public bool HasAsWritten => SettingSections.Any(s => s.Lines.Any(l => l.AsWritten));
    public string? AsWrittenNote => HasAsWritten ? Words.AsWrittenNote : null;
    /// <summary>Where they came from, or the one sentence saying none were found.</summary>
    public string SettingsNote { get; private set; } = "";
    public string SettingsTooltip => string.Join(" ", new[] { SettingsNote, AsWrittenNote }.Where(x => !string.IsNullOrEmpty(x)));
    /// <summary>The game "Find my settings" would look for; null when GameHitch doesn't know the game.</summary>
    public GameRecord? FindGame => Meta is { GameId.Length: > 0 } m ? _s.Games.FirstOrDefault(g => g.Id == m.GameId) : null;
    public bool CanFind => FindGame is not null;
    /// <summary>Why "Find my settings" isn't offered; empty when it is.</summary>
    public string FindUnavailable => CanFind || Meta is null ? ""
        : Meta.GameId.Length == 0 ? "GameHitch can't look for the settings file, because it doesn't know which game this is."
        : "GameHitch can't look for the settings file, because this game isn't in its list of installed games.";
    public string FindButtonTooltip => CanFind ? "Change one setting in the game while GameHitch looks." : FindUnavailable;
    /// <summary>The heading when there are none to show.</summary>
    public string NoSettingsTitle { get; private set; } = "";

    public IReadOnlyList<ChangedSetting> Changed { get; private set; } = Array.Empty<ChangedSetting>();
    public bool HasChanged => Changed.Count > 0;
    /// <summary>When the recording compared with was made.</summary>
    public string ChangedWhen { get; private set; } = "";
    public string ChangedHeading => ChangedWhen.Length > 0 ? $"Changed since {ChangedWhen.Replace("Today", "today").Replace("Yesterday", "yesterday")}" : "Changed";
    /// <summary>Said instead of a list: there is nothing before this one, or nothing looks different.</summary>
    public string ChangedNote { get; private set; } = "";
    public Task ChangesPending { get; private set; } = Task.CompletedTask;
    private int _changesVersion;

    /// <summary>Reads the recording's settings again.</summary>
    public void RefreshSettings()
    {
        if (Meta is null) return;
        BuildSettings(Meta);
        if (Data is { } d) CompareWithPrevious(d);
        RaiseAll();
    }

    private void RebuildUnchanged()
    {
        if (Changed.Count == 0) { UnchangedSections = SettingSections; return; }
        var changedNames = Changed.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        UnchangedSections = SettingSections
            .Select(sec => new SettingSection(sec.Title, sec.Lines.Where(l => !changedNames.Contains(l.Name)).ToList()))
            .Where(sec => sec.Lines.Count > 0)
            .ToList();
    }

    private void BuildSettings(RecordingMeta m)
    {
        var settings = SettingLines.Read(_s, m);
        NoSettingsTitle = settings.EmptyTitle;
        SettingsNote = settings.Note;
        SettingSections = SettingLines.Sections(settings.Lines);
        RebuildUnchanged();
        BuildLimit(settings.Captured?.Primary);
    }

    /// <summary>What changed since the last recording of this game. Reads other recordings, so it runs off the UI thread.</summary>
    private void CompareWithPrevious(Analysed d)
    {
        int version = ++_changesVersion;
        var store = _s.Store;
        ChangesPending = Run();

        async Task Run()
        {
            ChangeReport? report = null;
            try
            {
                report = await Task.Run(() =>
                {
                    if (SettingsHistory.Previous(store, d.Meta) is not { } previous) return null;
                    var cap = d.Analysis.Limiter.Verdict == LimiterKind.Cap ? d.Analysis.Limiter.CapFps : null;
                    return SettingsHistory.Compare(store, previous, SettingsHistory.SystemFromDisk(store, previous),
                        d.Meta, SettingsHistory.SystemFor(d.Meta, d.Analysis.PresentModes.FirstOrDefault().Mode, cap));
                });
            }
            catch (Exception ex) { _s.Log("Could not compare with the previous recording: " + ex.Message); }
            if (version != _changesVersion) return;
            if (report is null) { Changed = Array.Empty<ChangedSetting>(); ChangedWhen = ""; ChangedNote = ""; }
            else
            {
                var c = report.Comparison;
                Changed = c.Changes.Select(x => new ChangedSetting(x.Name, x.Before ?? "not there", x.After ?? "not there"))
                    .Concat(c.SystemChanges.Select(x => new ChangedSetting(x.Name, x.Before, x.After))).ToList();
                ChangedWhen = Words.When(report.Previous.CreatedUtc.ToLocalTime(), DateTime.Now);
                ChangedNote = Changed.Count == 0 ? c.Headline : "";
            }
            RebuildUnchanged();
            foreach (var n in new[] { nameof(Changed), nameof(HasChanged), nameof(ChangedWhen), nameof(ChangedHeading), nameof(ChangedNote), nameof(UnchangedSections) }) Raise(n);
        }
    }

    // ---- trim -------------------------------------------------------------------------------------------------------
    private readonly TrimRange _trim = new();
    public double Total => _trim.Total;
    public double From { get => _trim.From; set { if (_loadingFields) return; var old = _trim.From; _trim.SetFrom(value); if (_trim.From != old) TrimChanged(); else Raise(); } }
    public double To { get => _trim.To; set { if (_loadingFields) return; var old = _trim.To; _trim.SetTo(value); if (_trim.To != old) TrimChanged(); else Raise(); } }

    /// <summary>Sets the trim to the currently zoomed chart range, resets the zoom to show all, and saves.</summary>
    public void TrimToZoom()
    {
        if (Data is null || _range.IsAll) return;
        double from = Math.Clamp(_range.From, 0, _trim.Total);
        double to = Math.Clamp(_range.To, 0, _trim.Total);
        if (to - from < TrimRange.MinSpan)
        {
            double mid = (from + to) / 2;
            from = Math.Clamp(mid - TrimRange.MinSpan / 2, 0, Math.Max(0, _trim.Total - TrimRange.MinSpan));
            to = Math.Min(_trim.Total, from + TrimRange.MinSpan);
        }
        _trim.Load(_trim.Total, from, to);
        _range.All();
        TrimChanged();
        RangeChanged();
    }

    private void TrimChanged()
    {
        foreach (var n in new[] { nameof(From), nameof(To), nameof(IsTrimmed), nameof(TrimMarker) }) Raise(n);
        _debounce?.Cancel();
        var debounce = _debounce = new CancellationTokenSource();
        var meta = Meta;
        if (meta is not null) Pending = Apply(meta, _trim.IsWhole ? (0, 0) : (_trim.From, _trim.To), debounce.Token);

        async Task Apply(RecordingMeta target, (double From, double To) range, CancellationToken cancel)
        {
            try { await Task.Delay(TrimDelay, cancel); }
            catch (OperationCanceledException) { return; }
            // the range belongs to the recording the sliders were showing, never to whatever is open now
            if (cancel.IsCancellationRequested || !ReferenceEquals(target, Meta)) return;
            target.RangeFrom = range.From; target.RangeTo = range.To;
            _library.Save(target);
            await Recompute();
        }
    }

    // ---- which app, notes -------------------------------------------------------------------------------------------
    public IReadOnlyList<AppChoice> Apps { get; private set; } = Array.Empty<AppChoice>();
    public bool HasOtherApps
    {
        get
        {
            if (Apps.Count <= 1 || _app is null) return false;
            long chosen = _app.Info.Frames;
            return Apps.Any(a => a != _app && a.Info.Frames >= chosen * 0.2);
        }
    }

    private AppChoice? _app;
    public AppChoice? App
    {
        get => _app;
        set
        {
            if (_loadingFields || value is null || Meta is not { } m || value == _app) return;
            _debounce?.Cancel();
            _app = value;
            m.Process = value.Info.Name; m.Pid = value.Info.Pid; m.Swap = value.Info.Swap; m.RangeFrom = 0; m.RangeTo = 0;
            // the name followed the wrong app, so take it from the library if it knows this one
            var game = _s.Games.FirstOrDefault(g => g.ExeNames.Contains(value.Info.Name, StringComparer.OrdinalIgnoreCase));
            var automatic = Words.CustomTitle(m) is null;
            m.GameName = game?.Name ?? ""; m.GameId = game?.Id ?? "";
            if (automatic) m.Title = $"{(m.GameName.Length > 0 ? m.GameName : m.Process)} · {m.CreatedUtc.ToLocalTime():MMM d, HH:mm}";
            try
            {
                _library.Save(m);
                ForgetMoment();
                _ = Open(m);
                _ = _library.ReloadAsync();
            }
            catch (Exception ex) { _s.Log("Could not change the recorded app: " + ex.Message); }
        }
    }

    public string Notes
    {
        get => Meta?.Notes ?? "";
        set { if (Meta is null || Meta.Notes == value) return; Meta.Notes = value; _library.Save(Meta); }
    }
}
