using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using GameBench.Core;
using GameBench.Core.Analysis;
using GameBench.Core.Settings;
using GameBench.Core.Summary;
using GameBench.Platform.SettingsCapture;
using GameBench.Platform.Recording;

namespace GameBench.App;

/// <param name="Time">Seconds from the start of the recording.</param>
/// <param name="Gpu">Graphics card use around that moment, or "Not read".</param>
/// <param name="Detail">What was measured, in a sentence or two. Never a cause.</param>
public sealed record StutterRow(double Time, double Ms, string When, string Took, string Gpu, string Cpu, string Detail)
{
    public string Name => $"Stutter at {When}, frame took {Took}, graphics card use {Gpu}, processor use {Cpu}";
    public override string ToString() => Name;
}
public sealed record SettingRow(string Name, string A, string B);
public sealed record ChangedSetting(string Name, string Before, string After);
public sealed record LeftOutRow(string What, string Length);
public sealed record AppChoice(ProcessInfo Info, string Label) { public override string ToString() => Label; }

/// <summary>One recording's report: a header with the answers, and five tabs with the evidence.</summary>
public sealed class ReportViewModel : Observable
{
    public const int OverviewTab = 0, SmoothnessTab = 1, HardwareTab = 2, SettingsTab = 3, NotesTab = 4;
    /// <summary>How much is shown each side of a chosen moment.</summary>
    public const double Around = 5;

    private readonly AppServices _s;
    private readonly Analyser _analyser;
    private readonly LibraryViewModel _library;
    private int _version;
    private CancellationTokenSource? _debounce;
    private bool _loadingFields;

    public ReportViewModel(AppServices s, Analyser analyser, LibraryViewModel library)
    {
        _s = s; _analyser = analyser; _library = library;
        ResetTrimCommand = new RelayCommand(() => { _trim.Reset(); TrimChanged(); });
        ZoomCommand = new RelayCommand(p => { if (p is ValueTuple<double, double> range) Zoom(range.Item1, range.Item2); });
        ShowAllCommand = new RelayCommand(ShowAll);
        ChooseStutterCommand = new RelayCommand(p => { if (p is double time) ChooseStutter(time); });
        LookAtCommand = new RelayCommand(p => { if (p is double time) LookAt(time); });
        ShowTrimCommand = new RelayCommand(() => SelectedTab = NotesTab);
    }

    /// <summary>How long after the last slider movement the numbers are worked out again.</summary>
    public TimeSpan TrimDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    public Task Pending { get; private set; } = Task.CompletedTask;

    public ICommand ResetTrimCommand { get; }
    public ICommand ZoomCommand { get; }
    public ICommand ShowAllCommand { get; }
    public ICommand ChooseStutterCommand { get; }
    public ICommand LookAtCommand { get; }
    public ICommand ShowTrimCommand { get; }

    private int _tab;
    public int SelectedTab { get => _tab; set { if (value >= 0) Set(ref _tab, value); } }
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
            Data = null; SelectedTab = OverviewTab; _range.All(); ForgetMoment();
            Changed = Array.Empty<ChangedSetting>(); ChangedWhen = ChangedNote = "";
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
    public double AvgValue { get; private set; }
    public double LowValue { get; private set; }
    public double RefreshValue { get; private set; }
    public LimiterKind Limit { get; private set; } = LimiterKind.Unknown;
    public string LimitName { get; private set; } = "";
    public string LimitDetail { get; private set; } = "";
    public string RulerBrush => Limit switch { LimiterKind.Gpu => "Gpu", LimiterKind.Cpu => "Cpu", LimiterKind.Cap => "Other", _ => "Accent" };

    public bool IsTrimmed => Meta is { } m && (m.RangeFrom > 0 || m.RangeTo > 0);
    public string TrimMarker => IsTrimmed ? $"Trimmed: numbers use {Words.Clock(Meta!.RangeFrom)} to {Words.Clock(TrimEnd)} only" : "";
    public string TrimMarkerShort => IsTrimmed ? $"Trimmed to {Words.Clock(Meta!.RangeFrom)} to {Words.Clock(TrimEnd)}" : "";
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

    private TelemetrySummary? _pc;
    public IReadOnlyList<PcMeter> Meters { get; private set; } = Array.Empty<PcMeter>();
    public string MetersNote { get; private set; } = "";
    public string BusiestCore { get; private set; } = "";
    public bool HasBusiestCore => BusiestCore.Length > 0;

    // ---- hardware ------------------------------------------------------------------------------------------------------
    public IReadOnlyList<HardwareCard> Hardware { get; private set; } = Array.Empty<HardwareCard>();
    public bool HasHardware => Hardware.Count > 0;
    public bool NoHardware => Has && !HasHardware;
    public string UnreadNote { get; private set; } = "";

    private void Apply(Analysed d)
    {
        Data = d;
        var a = d.Analysis; var s = a.Summary; var l = a.Limiter; var h = a.Hitches; var m = d.Meta;
        double leftOut = a.Excluded.Ranges.Sum(r => r.To - r.From);
        var when = Words.When(m.CreatedUtc.ToLocalTime(), DateTime.Now);
        WhenLine = (Words.CustomTitle(m) is { } title ? $"{title}, {when.Replace("Today", "today").Replace("Yesterday", "yesterday")}" : when) +
                   $", {Words.Duration(m.DurationSec)} recorded" + (leftOut >= 1 ? $", {Words.Duration(leftOut)} left out" : "");
        Headline = Words.Headline(l, h, s.AvgFps, s.P1Fps);
        Avg = Words.Num(s.AvgFps); AvgValue = s.AvgFps;
        Low = Words.Num(s.P1Fps); LowValue = s.P1Fps;
        RefreshValue = d.RefreshHz;
        StutterCount = Words.Num(h.Count);
        StutterUnit = h.Count == 1 ? "stutter" : "stutters";

        Limit = l.Verdict;
        (LimitName, LimitDetail) = LimitWords(l);
        (TryTitle, TryWhy) = Words.TryNext(l, h, s.AvgFps);

        _range.Load(a.TotalSec);
        _pc = PcReadings.Summarize(d);
        Meters = PcReadings.Meters(_pc);
        MetersNote = PcReadings.Footnote(_pc);
        BusiestCore = PcReadings.BusiestCore(_pc);
        UnreadNote = PcReadings.Unread(d.Telemetry);
        BuildCharts();
        RefreshLegend = FpsChart!.Reference is double r ? $"{Words.Num(r)} Hz" : "";

        Distribution = new HistogramBars(a.Histogram.BinWidthMs, a.Histogram.Counts, Hitches.Threshold(a.MedianMs));
        Stutters = h.All.Select(x => Row(x, d.Telemetry)).ToList();
        _stutter = _stutter is null ? null : Stutters.FirstOrDefault(x => x.Time == _stutter.Time);
        BuildLeftOut(d);
        BuildSettings(m);
        CompareWithPrevious(d);

        // the trim may have removed the moment that was chosen
        if (MomentTime is double moment && a.Covers(moment)) _ = LoadStrip(moment);
        else ForgetMoment();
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
        Hardware = PcReadings.Cards(d.Telemetry, _pc, FpsChart);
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
            Stutters = a.Hitches.All.Select(s => (s.T, s.Ms)).ToList(), ValueSuffix = " FPS",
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
        ForgetMoment();
        RangeChanged();
    }

    private void RangeChanged()
    {
        BuildCharts();
        foreach (var n in new[] { nameof(ViewFrom), nameof(ViewTo), nameof(IsZoomed), nameof(RangeText), nameof(FpsChart), nameof(FrameChart), nameof(Hardware) }) Raise(n);
    }

    // ---- smoothness ----------------------------------------------------------------------------------------------------
    public ChartData? FrameChart { get; private set; }
    public HistogramBars? Distribution { get; private set; }
    public IReadOnlyList<StutterRow> Stutters { get; private set; } = Array.Empty<StutterRow>();
    public bool NoStutters => Has && !HasStutters;
    public string StutterTitle => Words.Stutters(Data?.Analysis.Hitches.Count ?? 0);

    private StutterRow? _stutter;
    public StutterRow? SelectedStutter
    {
        get => _stutter;
        set { if (value is not null && value != _stutter) ChooseStutter(value.Time); }
    }

    /// <summary>The moment being looked at closely: a stutter, or any point of the frame time chart.</summary>
    public double? MomentTime { get; private set; }
    public IReadOnlyList<double> StripFrames { get; private set; } = Array.Empty<double>();
    public bool HasStrip => StripFrames.Count > 0;
    public double StripSlowFromMs { get; private set; } = double.PositiveInfinity;
    public string StripTitle { get; private set; } = "Frame by frame";
    /// <summary>What to do, or why there are no frames; empty while the strip is drawn.</summary>
    public string StripMessage { get; private set; } = "";
    public string MomentText => _stutter?.Detail ?? "";
    public Task StripPending { get; private set; } = Task.CompletedTask;
    private int _stripVersion;

    private string Prompt => Data is null ? ""
        : HasStutters ? "Select a stutter."
        : "No stutters. Select a point on the chart.";

    private void ForgetMoment()
    {
        _stripVersion++;
        MomentTime = null; _stutter = null;
        StripFrames = Array.Empty<double>(); StripTitle = "Frame by frame"; StripMessage = Prompt;
        RaiseStrip();
    }

    private void RaiseStrip()
    {
        foreach (var n in new[] { nameof(SelectedStutter), nameof(MomentTime), nameof(StripFrames), nameof(HasStrip), nameof(StripSlowFromMs), nameof(StripTitle), nameof(StripMessage), nameof(MomentText) }) Raise(n);
    }

    /// <summary>Shows 5 seconds each side of a stutter, marks its row and draws its frames.</summary>
    public void ChooseStutter(double time)
    {
        if (Stutters.MinBy(r => Math.Abs(r.Time - time)) is not { } row) return;
        _stutter = row;
        Show(row.Time);
    }

    /// <summary>The same for a moment that isn't a stutter.</summary>
    public void LookAt(double time)
    {
        _stutter = null;
        Show(time);
    }

    private void Show(double time)
    {
        if (Data is null) return;
        SelectedTab = SmoothnessTab;
        _range.Set(time - Around, time + Around);
        RangeChanged();
        _ = LoadStrip(time);
    }

    /// <summary>Reads the few frames around the moment from capture.csv, off the UI thread.</summary>
    private Task LoadStrip(double time)
    {
        return StripPending = Load();

        async Task Load()
        {
            if (Data is not { } d || Meta is not { } meta) return;
            int version = ++_stripVersion;
            MomentTime = time;
            StripTitle = _stutter is null ? $"At {Words.Clock(time)}, frame by frame" : "The stutter, frame by frame";
            StripMessage = "Reading the frames…";
            StripFrames = Array.Empty<double>();
            RaiseStrip();
            // half a second around it; a longer stall gets room on both sides to be seen against
            double ms = _stutter?.Ms ?? 0, half = Math.Max(0.25, ms / 2000);
            double from = time - ms / 1000 - half, to = time + half;
            var path = _s.Store.CsvPath(meta.Id); var c = d.Capture;
            var slice = await Task.Run(() => FrameSlice.Read(path, c.Name, c.Pid, c.Swap, from, to));
            if (version != _stripVersion) return;
            StripSlowFromMs = Hitches.Threshold(d.Analysis.MedianMs);
            StripFrames = slice.Frames.Select(f => f.Ms).ToList();
            StripMessage = slice.Problem;
            RaiseStrip();
        }
    }

    /// <summary>What was measured around one slow frame.</summary>
    public static StutterRow Row(Spike s, IReadOnlyList<TelemetrySample> telemetry)
    {
        // readings come about once a second, so the nearest one within two seconds speaks for the moment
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
        return new StutterRow(s.T, s.Ms, at, $"{Words.Num(s.Ms)} ms", Percent(gpu), Percent(cpu),
                              $"{use} Frame timing: {char.ToLowerInvariant(frame[0])}{frame[1..]}.");
    }

    private ChartData BuildFrameChart(Analysed d)
    {
        var a = d.Analysis;
        double from = _range.From, to = _range.To;
        var (typical, worst, max) = Buckets(a.Frames, from, to, 600);
        double p999 = a.Percentiles.FirstOrDefault(p => p.WorstPercent == 0.1).Fps is double fps and > 0 ? 1000 / fps : max;
        return new ChartData
        {
            XFrom = from, XTo = to, YMax = Math.Ceiling(Math.Max(20, Math.Min(Math.Max(max, 1), Math.Max(p999 * 2.5, 120))) / 10) * 10,
            Series = new[] { new ChartSeries("Slowest", worst, "Warn", 1.2), new ChartSeries("Typical", typical, "Accent", 2) },
            Shades = Shades(d), Stutters = a.Hitches.All.Select(s => (s.T, s.Ms)).ToList(),
            ValueFormat = "0.0", ValueSuffix = " ms", AxisSuffix = " ms",
        };
    }

    /// <summary>Frame times reduced to one typical and one slowest value per time slice; empty slices break the line.</summary>
    public static (List<Point> Typical, List<Point> Worst, double Max) Buckets(IReadOnlyList<FrameRow> frames, double from, double to, int count)
    {
        var sum = new double[count]; var max = new double[count]; var n = new int[count];
        double width = Math.Max(1e-6, (to - from) / count), top = 0;
        foreach (var f in frames)
        {
            if (f.TimeSec < from || f.TimeSec > to) continue;
            int i = Math.Min(count - 1, (int)((f.TimeSec - from) / width));
            sum[i] += f.FrameMs; n[i]++; max[i] = Math.Max(max[i], f.FrameMs); top = Math.Max(top, f.FrameMs);
        }
        var typical = new List<Point>(count); var worst = new List<Point>(count);
        int emptyRun = 0;
        for (int i = 0; i < count; i++)
        {
            double t = from + (i + 0.5) * width;
            if (n[i] == 0)
            {
                // short holes (a slice narrower than a frame) are bridged; a real gap breaks the line
                if (++emptyRun * width > 1) { typical.Add(new Point(t, double.NaN)); worst.Add(new Point(t, double.NaN)); }
                continue;
            }
            emptyRun = 0;
            typical.Add(new Point(t, sum[i] / n[i])); worst.Add(new Point(t, max[i]));
        }
        return (typical, worst, top);
    }

    // ---- game settings at the time ------------------------------------------------------------------------------
    public IReadOnlyList<SettingSection> SettingSections { get; private set; } = Array.Empty<SettingSection>();
    public bool HasSettings => SettingSections.Count > 0;
    public bool NoSettings => Has && !HasSettings;
    public bool HasAsWritten => SettingSections.Any(s => s.Lines.Any(l => l.AsWritten));
    public string? AsWrittenNote => HasAsWritten ? Words.AsWrittenNote : null;
    /// <summary>Where they came from, or the one sentence saying none were found.</summary>
    public string SettingsNote { get; private set; } = "";
    /// <summary>The game "Find my settings" would look for; null when GameBench doesn't know the game.</summary>
    public GameRecord? FindGame => Meta is { GameId.Length: > 0 } m ? _s.Games.FirstOrDefault(g => g.Id == m.GameId) : null;
    public bool CanFind => FindGame is not null;
    /// <summary>Why "Find my settings" isn't offered; empty when it is.</summary>
    public string FindUnavailable => CanFind || Meta is null ? ""
        : Meta.GameId.Length == 0 ? "GameBench can't look for the settings file, because it doesn't know which game this is."
        : "GameBench can't look for the settings file, because this game isn't in its list of installed games.";
    /// <summary>The heading when there are none to show.</summary>
    public string NoSettingsTitle { get; private set; } = "";

    public IReadOnlyList<ChangedSetting> Changed { get; private set; } = Array.Empty<ChangedSetting>();
    public bool HasChanged => Changed.Count > 0;
    /// <summary>When the recording compared with was made.</summary>
    public string ChangedWhen { get; private set; } = "";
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

    private void BuildSettings(RecordingMeta m)
    {
        var captured = CapturedSettings.Read(Path.Combine(_s.Store.Root, m.Id), m.Process);
        var snapshot = captured?.Primary;
        var game = _s.Games.FirstOrDefault(g => g.Id == m.GameId);
        var (items, differing) = SettingsDigest.Merge(snapshot, game is null ? null : _s.ProfileFor(game));
        IReadOnlyList<SettingLine> lines = Array.Empty<SettingLine>();
        NoSettingsTitle = snapshot is { Files.Count: > 0 } ? "GameBench couldn't read this game's settings" : "GameBench did not find this game's settings";
        if (items.Count > 0)
        {
            lines = items.Select(i => new SettingLine(i.Group, i.Name, i.Value, i.AsWritten)).ToList();
            var files = snapshot!.Files.Where(f => f.Status == SettingsFileStatus.Read && f.Entries.Count > 0).ToList();
            var names = string.Join(", ", files.Take(3).Select(f => f.Label)) + (files.Count > 3 ? $" and {files.Count - 3} more" : "");
            var saved = files.Max(f => f.ModifiedUtc) is { } t ? $", saved by the game {t.ToLocalTime().ToString("d MMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture)}" : "";
            var how = SettingsHistory.How(snapshot.Method) is { } h ? $" Found using {h}." : "";
            var other = differing.Count == 0 ? "" : $" {string.Join(" and ", differing.Select(d => d.File))} held different values; the main file's are shown.";
            SettingsNote = $"Read from {names}{saved}.{how}{other}";
        }
        else if ((captured?.Digest ?? m.Settings) is { Labels.Count: > 0 } old)
        {
            const string raw = " (raw)";
            lines = old.Labels.Select(kv => kv.Value.EndsWith(raw, StringComparison.Ordinal)
                    ? new SettingLine(SettingMeanings.Classify(kv.Key), kv.Key, kv.Value[..^raw.Length], true)
                    : new SettingLine(SettingMeanings.Classify(kv.Key), kv.Key, kv.Value, false))
                .OrderBy(x => x.Group).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            SettingsNote = old.SourceFile is { } file ? $"Saved with this recording from {file}." : "Saved with this recording.";
        }
        else
        {
            SettingsNote = snapshot is { Files.Count: > 0 } ? "It found the file, but not in a form it can read. You can write what you used in Notes and trim."
                : game is null ? "You can write what you used in Notes and trim."
                : "Change one setting in the game while GameBench looks for the file. Or write what you used in Notes and trim.";
        }
        SettingSections = SettingLines.Sections(lines);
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
            if (report is null) { Changed = Array.Empty<ChangedSetting>(); ChangedWhen = ""; ChangedNote = "There is no earlier recording of this game to compare with."; }
            else
            {
                var c = report.Comparison;
                Changed = c.Changes.Select(x => new ChangedSetting(x.Name, x.Before ?? "not there", x.After ?? "not there"))
                    .Concat(c.SystemChanges.Select(x => new ChangedSetting(x.Name, x.Before, x.After))).ToList();
                ChangedWhen = Words.When(report.Previous.CreatedUtc.ToLocalTime(), DateTime.Now);
                ChangedNote = Changed.Count == 0 ? c.Headline : "";
            }
            foreach (var n in new[] { nameof(Changed), nameof(HasChanged), nameof(ChangedWhen), nameof(ChangedNote) }) Raise(n);
        }
    }

    // ---- what was left out -------------------------------------------------------------------------------------------
    public IReadOnlyList<LeftOutRow> LeftOut { get; private set; } = Array.Empty<LeftOutRow>();
    public string LeftOutNote { get; private set; } = "";

    private void BuildLeftOut(Analysed d)
    {
        var a = d.Analysis; var m = d.Meta;
        var rows = new List<LeftOutRow>();
        if (m.RangeFrom > 0) rows.Add(new("Start, trimmed by you", Words.Duration(m.RangeFrom)));
        if (m.RangeTo > 0 && m.RangeTo < a.TotalSec - 1) rows.Add(new("End, trimmed by you", Words.Duration(a.TotalSec - m.RangeTo)));
        rows.AddRange(a.Excluded.Ranges.Select(r => new LeftOutRow($"{Words.ExcludedReason(r.Reason)}, {Words.Clock(r.From)} to {Words.Clock(r.To)}", Words.Duration(r.To - r.From))));
        LeftOut = rows;
        LeftOutNote = a.Excluded.Note is not null ? "Some stretches look like loading, but they cover too much to leave out automatically. Trim the recording by hand."
            : rows.Count == 0 ? "Nothing was left out." : "";
    }

    // ---- trim -------------------------------------------------------------------------------------------------------
    private readonly TrimRange _trim = new();
    public double Total => _trim.Total;
    public double From { get => _trim.From; set { if (_loadingFields) return; var old = _trim.From; _trim.SetFrom(value); if (_trim.From != old) TrimChanged(); else Raise(); } }
    public double To { get => _trim.To; set { if (_loadingFields) return; var old = _trim.To; _trim.SetTo(value); if (_trim.To != old) TrimChanged(); else Raise(); } }
    public string FromText => Words.Clock(From);
    public string ToText => Words.Clock(To);

    private void TrimChanged()
    {
        foreach (var n in new[] { nameof(From), nameof(To), nameof(FromText), nameof(ToText) }) Raise(n);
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
    public bool HasOtherApps => Apps.Count > 1;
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
