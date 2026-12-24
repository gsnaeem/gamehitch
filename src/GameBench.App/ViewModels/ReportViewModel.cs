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

public sealed record LegendItem(LimiterKind Kind, string Name, string Percent);
public sealed record StutterRow(string Time, string Length, string Gpu, string Cpu, string What);
public sealed record SettingRow(string Name, string A, string B);
public sealed record AppChoice(ProcessInfo Info, string Label) { public override string ToString() => Label; }
public sealed record ZoomChoice(string Label, double Seconds) { public override string ToString() => Label; }
public sealed record RawRow(string Time, string Frame, string Gpu, string Cpu);

/// <summary>One recording's report. Three answers first (how was it, what held it back, what next); the rest behind Details.</summary>
public sealed class ReportViewModel : Observable
{
    private readonly AppServices _s;
    private readonly Analyser _analyser;
    private readonly LibraryViewModel _library;
    private int _version;
    private CancellationTokenSource? _debounce;
    private bool _loadingFields;

    public ReportViewModel(AppServices s, Analyser analyser, LibraryViewModel library)
    {
        _s = s; _analyser = analyser; _library = library;
        SkipStartCommand = new RelayCommand(() => { From = Math.Min(30, _trim.Total); });
        WholeCommand = new RelayCommand(() => { _trim.Reset(); TrimChanged(); });
        ShowAllSettingsCommand = new RelayCommand(() => { _showAllSettings = true; RefreshSettings(); });
    }

    /// <summary>How long after the last slider movement the numbers are worked out again.</summary>
    public TimeSpan TrimDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    public Task Pending { get; private set; } = Task.CompletedTask;

    public ICommand SkipStartCommand { get; }
    public ICommand WholeCommand { get; }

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
        if (other) { Data = null; DetailsOpen = false; _showAllSettings = false; _zoom.Window = double.PositiveInfinity; _zoom.Start = 0; }
        _trim.Load(meta.Processes.FirstOrDefault(p => p.Name == meta.Process && p.Pid == meta.Pid && p.Swap == meta.Swap)?.DurationSec ?? meta.DurationSec, meta.RangeFrom, meta.RangeTo);
        Apps = meta.Processes.OrderByDescending(p => p.Frames).Select(p => new AppChoice(p, $"{Words.AppName(p.Name)}  ({Words.Duration(p.DurationSec)}, {p.Frames:N0} frames)")).ToList();
        _app = Apps.FirstOrDefault(a => a.Info.Name == meta.Process && a.Info.Pid == meta.Pid && a.Info.Swap == meta.Swap) ?? Apps.FirstOrDefault(a => a.Info.Name == meta.Process);
        _loadingFields = false;
        return Pending = Recompute();
    }

    public void Close() { _debounce?.Cancel(); _version++; Meta = null; Data = null; RaiseAll(); }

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

    // ---- header and the three answers ----------------------------------------------------------------------------------
    public string GameName => Meta is null ? "" : Words.GameName(Meta);
    public string Initial => Words.Initial(GameName);
    public string Label => Meta is null ? "" : Words.CustomTitle(Meta) ?? Words.When(Meta.CreatedUtc.ToLocalTime(), DateTime.Now);
    public string Title => $"{GameName} · {Label}";
    public string MetaLine { get; private set; } = "";
    public string Headline { get; private set; } = "";
    public Smoothness Smoothness { get; private set; }
    public string SmoothText => Words.SmoothBadge(Smoothness);
    public bool IsSmooth => Smoothness == Smoothness.Smooth;
    public string Avg { get; private set; } = "";
    public string AvgHint { get; private set; } = "";
    public string Low { get; private set; } = "";
    public string StutterCount { get; private set; } = "";
    public string StutterUnit { get; private set; } = "";
    public string StutterRate { get; private set; } = "";
    public string StutterHint { get; private set; } = "";
    public LimiterKind Limit { get; private set; } = LimiterKind.Unknown;
    public string LimitBadge { get; private set; } = "";
    public IReadOnlyList<BarSegment> Segments { get; private set; } = Array.Empty<BarSegment>();
    public IReadOnlyList<LegendItem> Legend { get; private set; } = Array.Empty<LegendItem>();
    public string BarDescription => "Share of the time each part held the frame rate back: " + string.Join(", ", Legend.Select(l => $"{l.Name} {l.Percent}"));
    public ChartData? FpsChart { get; private set; }
    public bool HasShades => FpsChart?.Shades.Count > 0;
    public bool HasStutters => Data?.Analysis.Hitches.Count > 0;
    public string RefreshLegend { get; private set; } = "";
    public string TryTitle { get; private set; } = "";
    public string TryWhy { get; private set; } = "";
    public string ChartSummary => Has ? $"Frame rate over time. Average {Avg}, 1% low {Low}, {StutterCount} {StutterUnit}." : "Frame rate over time";

    // ---- the PC during the recording ----------------------------------------------------------------------------------
    private TelemetrySummary? _pc;
    public IReadOnlyList<PcReading> PcUse { get; private set; } = Array.Empty<PcReading>();
    public bool HasPcUse => PcUse.Count > 0;
    public ChartData? UseChart { get; private set; }
    public bool HasUseChart => UseChart is not null;
    public bool HasGraphicsLine => UseChart?.Series.Any(s => s.Name == PcReadings.GraphicsUse) == true;
    public bool HasProcessorLine => UseChart?.Series.Any(s => s.Name == PcReadings.ProcessorUse) == true;
    public string UseChartSummary => "Graphics card and processor use over time. " + string.Join(" ", PcUse
        .Where(r => r.Name is PcReadings.GraphicsUse or PcReadings.ProcessorUse).Select(r => $"{r.Name} averaged {r.Value}, {r.Highest.ToLowerInvariant()}."));
    public IReadOnlyList<PcFigure> GraphicsFigures { get; private set; } = Array.Empty<PcFigure>();
    public bool HasGraphicsFigures => GraphicsFigures.Count > 0;

    private void Apply(Analysed d)
    {
        Data = d;
        var a = d.Analysis; var s = a.Summary; var l = a.Limiter; var h = a.Hitches; var m = d.Meta;
        double leftOut = a.Excluded.Ranges.Sum(r => r.To - r.From);
        bool trimmed = m.RangeFrom > 0 || m.RangeTo > 0;
        MetaLine = string.Join(" · ", new[]
        {
            Words.When(m.CreatedUtc.ToLocalTime(), DateTime.Now), Words.Duration(m.DurationSec),
            trimmed ? "trimmed by you" : leftOut >= 1 ? $"{Words.Duration(leftOut)} left out" : "",
            d.RefreshHz > 0 ? $"{Words.Num(d.RefreshHz)} Hz screen" : "",
        }.Where(x => x.Length > 0));
        Headline = Words.Headline(l, h, s.AvgFps, s.P1Fps);
        Smoothness = Words.Smooth(h, s.AvgFps, s.P1Fps);
        Avg = Words.Num(s.AvgFps);
        AvgHint = d.RefreshHz > 0 ? $"On your {Words.Num(d.RefreshHz)} Hz screen" : "Frames per second";
        Low = Words.Num(s.P1Fps);
        StutterCount = Words.Num(h.Count);
        StutterUnit = h.Count == 1 ? "stutter" : "stutters";
        StutterRate = h.Count == 0 ? "No stutters" : $"{Words.Num(h.PerMin, "0.0")} per minute";
        StutterHint = h.Count == 0 ? "No brief freezes found" : h.PerMin >= Words.ManyPerMin ? "Frequent brief freezes" : "Occasional brief freezes";

        Limit = l.Verdict;
        LimitBadge = Words.LimitBadge(l.Verdict, l.Confidence);
        var shares = new[] { l.Shares.Gpu, l.Shares.Cpu, l.Shares.Capped, l.Shares.Unclear };
        var pct = Words.Percent(shares);
        var parts = new (LimiterKind Kind, string Name, string Brush, double Share, int Pct)[]
        {
            (LimiterKind.Gpu, "Graphics card", "Gpu", shares[0], pct[0]), (LimiterKind.Cpu, "Processor", "Cpu", shares[1], pct[1]),
            (LimiterKind.Cap, "Frame rate limit", "Other", shares[2], pct[2]), (LimiterKind.Unknown, "Unclear", "BorderStrong", shares[3], pct[3]),
        };
        var used = parts.Where(p => p.Pct > 0).OrderByDescending(p => p.Share).ToList();
        Segments = used.Select(p => new BarSegment(p.Share, p.Brush)).ToList();
        Legend = used.Select(p => new LegendItem(p.Kind, p.Name, p.Pct + "%")).ToList();

        FpsChart = BuildFpsChart(d);
        _pc = PcReadings.Summarize(d);
        PcUse = PcReadings.Readings(_pc);
        GraphicsFigures = PcReadings.GraphicsFigures(_pc);
        RefreshLegend = FpsChart.Reference is double r ? $"{Words.Num(r)} Hz" : "";
        (TryTitle, TryWhy) = Words.TryNext(l, h, s.AvgFps);

        _zoom.Span = a.ToSec - a.FromSec;
        BuildDetails(d);
    }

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

        var shades = new List<ChartShade>();
        var m = d.Meta;
        if (m.RangeFrom > 0) shades.Add(new ChartShade(0, m.RangeFrom, "Trimmed"));
        if (m.RangeTo > 0 && m.RangeTo < a.TotalSec - 1) shades.Add(new ChartShade(m.RangeTo, a.TotalSec, "Trimmed"));
        shades.AddRange(a.Excluded.Ranges.Select(r => new ChartShade(r.From, r.To, Words.ExcludedReason(r.Reason))));
        // a left out stretch is a gap in the lines, not a straight line across it
        List<Point> Cut(List<Point> points) => points.Select(p => shades.Any(s => p.X > s.From && p.X < s.To) ? new Point(p.X, double.NaN) : p).ToList();

        return new ChartData
        {
            XFrom = 0, XTo = Math.Max(1, a.TotalSec), YMax = yMax, Reference = line ? hz : null, Shades = shades,
            Series = new[] { new ChartSeries("1% low", Cut(low), "ChartLow", 1.4), new ChartSeries("Average", Cut(avg), "Accent", 2.2) },
            Stutters = a.Hitches.All.Select(s => (s.T, s.Ms)).ToList(), ValueSuffix = " FPS",
        };
    }

    // ---- details ----------------------------------------------------------------------------------------------------
    private bool _detailsOpen;
    public bool DetailsOpen { get => _detailsOpen; set { if (Set(ref _detailsOpen, value) && value && Data is not null) { BuildDetails(Data); RaiseAll(); } } }

    private readonly ZoomWindow _zoom = new();
    public IReadOnlyList<ZoomChoice> ZoomChoices { get; } = new ZoomChoice[] { new("Everything", double.PositiveInfinity), new("5 minutes", 300), new("1 minute", 60), new("10 seconds", 10) };
    public ZoomChoice Zoom
    {
        get => ZoomChoices.First(z => z.Seconds == _zoom.Window);
        set { if (value is null) return; _zoom.Window = value.Seconds; FrameChart = BuildFrameChart(); foreach (var n in new[] { nameof(Zoom), nameof(ZoomStart), nameof(ZoomMax), nameof(CanScroll), nameof(FrameChart) }) Raise(n); }
    }
    public double ZoomStart { get => _zoom.Start; set { _zoom.Start = value; FrameChart = BuildFrameChart(); Raise(); Raise(nameof(FrameChart)); } }
    public double ZoomMax => _zoom.Max;
    public bool CanScroll => _zoom.Max > 0;

    public ChartData? FrameChart { get; private set; }
    public HistogramBars? Distribution { get; private set; }
    public IReadOnlyList<StutterRow> Stutters { get; private set; } = Array.Empty<StutterRow>();
    public string StutterCaption { get; private set; } = "";
    // ---- game settings at the time ------------------------------------------------------------------------------
    private IReadOnlyList<SettingLine> _allSettings = Array.Empty<SettingLine>();
    private bool _showAllSettings;
    public IReadOnlyList<SettingSection> SettingSections { get; private set; } = Array.Empty<SettingSection>();
    public bool HasSettings => _allSettings.Count > 0;
    public bool NoSettings => !HasSettings;
    public bool HasAsWritten => _allSettings.Any(l => l.AsWritten);
    /// <summary>Where they came from, or the one sentence saying none were found.</summary>
    public string SettingsNote { get; private set; } = "";
    public bool HasMoreSettings => !_showAllSettings && _allSettings.Count > SettingLines.Shown;
    public string ShowAllSettingsText => $"Show all {_allSettings.Count}";
    /// <summary>The game "Find my settings" would look for; null when GameBench doesn't know the game.</summary>
    public GameRecord? FindGame => Meta is { GameId.Length: > 0 } m ? _s.Games.FirstOrDefault(g => g.Id == m.GameId) : null;
    public bool CanFind => NoSettings && FindGame is not null;
    public ICommand ShowAllSettingsCommand { get; }

    /// <summary>Reads the recording's settings again.</summary>
    public void RefreshSettings()
    {
        if (Meta is null) return;
        BuildSettings(Meta);
        RaiseAll();
    }

    private void BuildSettings(RecordingMeta m)
    {
        var captured = CapturedSettings.Read(Path.Combine(_s.Store.Root, m.Id), m.Process);
        var snapshot = captured?.Primary;
        var game = _s.Games.FirstOrDefault(g => g.Id == m.GameId);
        var (items, differing) = SettingsDigest.Merge(snapshot, game is null ? null : _s.ProfileFor(game));
        if (items.Count > 0)
        {
            _allSettings = items.Select(i => new SettingLine(i.Group, i.Name, i.Value, i.AsWritten)).ToList();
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
            _allSettings = old.Labels.Select(kv => kv.Value.EndsWith(raw, StringComparison.Ordinal)
                    ? new SettingLine(SettingMeanings.Classify(kv.Key), kv.Key, kv.Value[..^raw.Length], true)
                    : new SettingLine(SettingMeanings.Classify(kv.Key), kv.Key, kv.Value, false))
                .OrderBy(x => x.Group).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            SettingsNote = old.SourceFile is { } file ? $"Saved with this recording from {file}." : "Saved with this recording.";
        }
        else
        {
            _allSettings = Array.Empty<SettingLine>();
            SettingsNote = snapshot is { Files.Count: > 0 } ? "GameBench found this game's settings file but couldn't read it."
                : "GameBench didn't find this game's settings.";
        }
        SettingSections = SettingLines.Sections(_showAllSettings ? _allSettings : _allSettings.Take(SettingLines.Shown));
    }
    public IReadOnlyList<RawRow> Raw { get; private set; } = Array.Empty<RawRow>();
    public IReadOnlyList<string> LeftOut { get; private set; } = Array.Empty<string>();

    private void BuildDetails(Analysed d)
    {
        var a = d.Analysis; var m = d.Meta;
        var left = a.Excluded.Ranges.Select(r => $"{Words.Clock(r.From)} to {Words.Clock(r.To)}: {Words.ExcludedReason(r.Reason).ToLowerInvariant()}").ToList();
        if (a.Excluded.Note is not null) left.Add("Some stretches look like loading, but they cover too much to leave out automatically. Trim the recording by hand.");
        LeftOut = left;
        BuildSettings(m);
        var worst = a.Hitches.All.OrderByDescending(s => s.Ms).Take(10).ToList();
        Stutters = worst.Select(s => new StutterRow(Words.Clock(s.T), $"{Words.Num(s.Ms)} ms", $"{Words.Num(s.GpuMs, "0.0")} ms", $"{Words.Num(s.CpuMs, "0.0")} ms", Words.StutterDetail(s.Cause))).ToList();
        StutterCaption = a.Hitches.Count == 0 ? "No stutters found in this part of the recording."
            : a.Hitches.Count > worst.Count ? $"The {worst.Count} longest of {a.Hitches.Count}" : "Longest first";
        UseChart = FpsChart is null || !DetailsOpen ? null : PcReadings.UseChart(d.Telemetry, FpsChart);
        if (!DetailsOpen) return;
        FrameChart = BuildFrameChart();
        double slow = Hitches.Threshold(a.MedianMs);
        Distribution = new HistogramBars(a.Histogram.BinWidthMs, a.Histogram.Counts, slow);
        Raw = a.Frames.Take(6).Select(f => new RawRow(f.TimeSec.ToString("0.00", CultureInfo.InvariantCulture), Words.Num(f.FrameMs, "0.0"), Words.Num(f.GpuBusyMs, "0.0"), Words.Num(f.CpuBusyMs, "0.0"))).ToList();
    }

    private ChartData? BuildFrameChart()
    {
        if (Data is not { } d) return null;
        var a = d.Analysis;
        double from = a.FromSec + _zoom.Start, to = from + Math.Max(1, _zoom.Shown);
        var (typical, worst, max) = Buckets(a.Frames, from, to, 600);
        double p999 = a.Percentiles.FirstOrDefault(p => p.WorstPercent == 0.1).Fps is double fps and > 0 ? 1000 / fps : max;
        return new ChartData
        {
            XFrom = from, XTo = to, YMax = Math.Ceiling(Math.Max(20, Math.Min(Math.Max(max, 1), Math.Max(p999 * 2.5, 120))) / 10) * 10,
            Series = new[] { new ChartSeries("Slowest", worst, "Warn", 1.2), new ChartSeries("Typical", typical, "Accent", 2) },
            Shades = a.Excluded.Ranges.Where(r => r.To > from && r.From < to).Select(r => new ChartShade(r.From, r.To, Words.ExcludedReason(r.Reason))).ToList(),
            ValueFormat = "0.0", ValueSuffix = " ms",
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

    // ---- trim -------------------------------------------------------------------------------------------------------
    private readonly TrimRange _trim = new();
    public double Total => _trim.Total;
    public double From { get => _trim.From; set { if (_loadingFields) return; var old = _trim.From; _trim.SetFrom(value); if (_trim.From != old) TrimChanged(); else Raise(); } }
    public double To { get => _trim.To; set { if (_loadingFields) return; var old = _trim.To; _trim.SetTo(value); if (_trim.To != old) TrimChanged(); else Raise(); } }
    public string FromText => Words.Clock(From);
    public string ToText => Words.Clock(To);
    public string TrimText => _trim.IsWhole ? "Whole recording" : $"{FromText} to {ToText} of {Words.Clock(Total)}";

    private void TrimChanged()
    {
        foreach (var n in new[] { nameof(From), nameof(To), nameof(FromText), nameof(ToText), nameof(TrimText) }) Raise(n);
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
