using System.Windows;
using System.Windows.Input;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

public sealed record CompareChoice(RecordingRow Row)
{
    public string Label => $"{Row.GameName}, {Row.Label} ({Row.Avg} FPS)";
    public override string ToString() => Label;
}

/// <param name="Group">The heading above this line; null when it belongs to the heading before.</param>
public sealed record ChangeRow(string? Group, string Name, string Before, string After, bool AsWritten)
{
    public bool HasGroup => Group is not null;
}

public sealed record CompareStatRow(string Name, string Before, string After, double BeforeShare, double AfterShare, string AccessibleName);

/// <summary>One recording's chosen stretch of real frames for a fair side-by-side strip pair.</summary>
public sealed record MomentPick(double From, double To, double StutterMs, string Label);

/// <summary>Pure helper that picks a fair, matched-duration pair of real frame windows for Compare.</summary>
public static class CompareFrameWindow
{
    public const double DefaultSec = 0.5;
    public const double MaxSec = 2.0;

    /// <summary>Same length of time for both strips: half a second normally, expanded cleanly if a stutter is long.</summary>
    public static double ChooseWindowSec(Spike? stutterA, Spike? stutterB)
    {
        double maxSec = Math.Max(stutterA?.Ms ?? 0, stutterB?.Ms ?? 0) / 1000.0;
        if (maxSec <= 0.3) return DefaultSec;
        return Math.Clamp(Math.Ceiling((maxSec + 0.2) * 10) / 10, DefaultSec, MaxSec);
    }

    public static Spike? LongestStutter(RecordingAnalysis analysis) =>
        analysis.Hitches.All.Count > 0 ? analysis.Hitches.All.MaxBy(s => s.Ms) : null;

    /// <summary>Picks a recording's longest stutter, or a typical gameplay moment when it had no stutters.</summary>
    public static MomentPick Pick(RecordingAnalysis analysis, double windowSec)
    {
        double total = Math.Max(windowSec, analysis.TotalSec);
        if (LongestStutter(analysis) is { } s)
        {
            double start = Math.Max(0, s.T - s.Ms / 1000.0);
            double mid = start + s.Ms / 2000.0;
            double from = s.Ms / 1000.0 >= windowSec
                ? Math.Max(0, start - 0.05)
                : Math.Clamp(mid - windowSec / 2.0, 0, Math.Max(0, total - windowSec));
            return new(from, from + windowSec, s.Ms, $"Longest stutter ({Words.Num(s.Ms)} ms), at {Words.Clock(s.T)}");
        }

        double target = TypicalTime(analysis);
        double winFrom = Math.Clamp(target - windowSec / 2.0, 0, Math.Max(0, total - windowSec));
        return new(winFrom, winFrom + windowSec, 0, $"Typical moment, at {Words.Clock(target)} (no stutters)");
    }

    private static double TypicalTime(RecordingAnalysis analysis)
    {
        double avg = analysis.Summary.AvgFps;
        double middle = (analysis.FromSec + analysis.ToSec) / 2.0;
        double span = Math.Max(1, analysis.ToSec - analysis.FromSec);
        var candidates = analysis.Timeline
            .Where(p => p.Frames > 0)
            .Select(p => (Time: analysis.FromSec + p.T, p.AvgFps))
            .Where(p => !analysis.Excluded.Ranges.Any(r => p.Time >= r.From && p.Time <= r.To))
            .ToList();
        if (candidates.Count == 0) return middle;
        return candidates
            .MinBy(p => Math.Abs(p.AvgFps - avg) + Math.Abs(p.Time - middle) / span * 2.0)
            .Time;
    }

    public static string Caption(double windowSec)
    {
        string length = Math.Abs(windowSec - 0.5) < 0.01 ? "0.5 s" : $"{Words.Num(windowSec, "0.#")} s";
        return $"{length} window · same scale · 1 block = 1 frame";
    }
}

/// <summary>Two recordings side by side: what changed, without claiming why.</summary>
public sealed class CompareViewModel : Observable
{
    public const int CollapsedCount = 3;

    private readonly AppServices _s;
    private readonly Analyser _analyser;
    private readonly LibraryViewModel _library;
    private int _version;
    private Analysed? _a, _b;

    public CompareViewModel(AppServices s, Analyser analyser, LibraryViewModel library)
    {
        _s = s; _analyser = analyser; _library = library;
        ShowAllCommand = new RelayCommand(() => { _showAll = true; Raise(nameof(Changes)); Raise(nameof(HasMore)); });
    }

    public Task Pending { get; private set; } = Task.CompletedTask;
    public IReadOnlyList<CompareChoice> Choices { get; private set; } = Array.Empty<CompareChoice>();

    private CompareChoice? _first, _second;
    public CompareChoice? First { get => _first; set { if (value is not null && value != _first) { _first = value; Refresh(); } } }
    public CompareChoice? Second { get => _second; set { if (value is not null && value != _second) { _second = value; Refresh(); } } }

    public bool CanCompare => Choices.Count >= 2;
    public bool Ready => _a is not null && _b is not null;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;
    public string Heading { get; private set; } = "Compare recordings";
    public string Headline { get; private set; } = "";
    public IReadOnlyList<string> Cautions { get; private set; } = Array.Empty<string>();
    public bool HasCautions => Cautions.Count > 0;

    // ---- Before / After run summaries and fair frame strips ---------------------------------------------------------
    public string BeforeWhen { get; private set; } = "";
    public string BeforeAvg { get; private set; } = "";
    public string BeforeLow { get; private set; } = "";
    public LimiterKind BeforeLimit { get; private set; } = LimiterKind.Unknown;
    public string BeforeLimitText { get; private set; } = "";
    public string BeforeStripLabel { get; private set; } = "";
    public IReadOnlyList<double> BeforeStripFrames { get; private set; } = Array.Empty<double>();
    public double BeforeSlowFromMs { get; private set; } = double.PositiveInfinity;
    public string BeforeStripProblem { get; private set; } = "";
    public bool HasBeforeStrip => BeforeStripFrames.Count > 0;

    public string AfterWhen { get; private set; } = "";
    public string AfterAvg { get; private set; } = "";
    public string AfterLow { get; private set; } = "";
    public LimiterKind AfterLimit { get; private set; } = LimiterKind.Unknown;
    public string AfterLimitText { get; private set; } = "";
    public string AfterStripLabel { get; private set; } = "";
    public IReadOnlyList<double> AfterStripFrames { get; private set; } = Array.Empty<double>();
    public double AfterSlowFromMs { get; private set; } = double.PositiveInfinity;
    public string AfterStripProblem { get; private set; } = "";
    public bool HasAfterStrip => AfterStripFrames.Count > 0;

    public double StripDurationMs { get; private set; } = CompareFrameWindow.DefaultSec * 1000;
    public string StripCaption { get; private set; } = CompareFrameWindow.Caption(CompareFrameWindow.DefaultSec);
    public bool ShowStripCaption => HasBeforeStrip || HasAfterStrip;

    public ChartData? Chart { get; private set; }
    /// <summary>How busy the PC was in each; only what both recordings have.</summary>
    public IReadOnlyList<SettingRow> PcUse { get; private set; } = Array.Empty<SettingRow>();
    public bool HasPcUse => PcUse.Count > 0;
    /// <summary>PC averages present in both recordings, plus stutter counts.</summary>
    public IReadOnlyList<CompareStatRow> PcAndStutters { get; private set; } = Array.Empty<CompareStatRow>();

    // ---- what the player changed ------------------------------------------------------------------------------------
    private IReadOnlyList<ChangeRow> _changes = Array.Empty<ChangeRow>();
    private bool _showAll;
    public ICommand ShowAllCommand { get; }
    public string OutcomeText { get; private set; } = "";
    public IReadOnlyList<ChangeRow> Changes => _showAll
        ? _changes
        : _changes.Take(CollapsedCount).Select(c => c with { Group = null }).ToList();
    public bool HasChanges => _changes.Count > 0;
    public bool ShowOutcome => !HasChanges || OutcomeText.Length > 0 && !_changes.Any() || AskPlayer;
    public bool HasMore => !_showAll && _changes.Count > CollapsedCount;
    public string ShowAllText => $"Show all {_changes.Count}";
    public bool HasAsWritten => _changes.Any(c => c.AsWritten);
    public string? AsWrittenNote => HasAsWritten ? Words.AsWrittenNote : null;
    public IReadOnlyList<SettingRow> SystemChanges { get; private set; } = Array.Empty<SettingRow>();
    public bool HasSystemChanges => SystemChanges.Count > 0;
    public IReadOnlyList<string> Notices { get; private set; } = Array.Empty<string>();
    public string HowFound { get; private set; } = "";
    public string? WhatChangedTip
    {
        get
        {
            var parts = new[] { HowFound, AsWrittenNote }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            return parts.Length > 0 ? string.Join("\n", parts) : null;
        }
    }
    public IReadOnlyList<SettingRow> Notes { get; private set; } = Array.Empty<SettingRow>();
    public bool HasNotes => Notes.Count > 0;
    public bool AskPlayer { get; private set; }

    /// <summary>The player's answer, kept in the notes of the "after" recording.</summary>
    public string PlayerNote
    {
        get => _b?.Meta.Notes ?? "";
        set
        {
            if (_b is null || _b.Meta.Notes == value) return;
            _b.Meta.Notes = value;
            _library.Save(_b.Meta);
        }
    }

    /// <summary>A recording's settings were saved: work the comparison out again if it is on screen.</summary>
    public void RefreshSettings(string id)
    {
        if (!Ready || _a!.Meta.Id != id && _b!.Meta.Id != id) return;
        BuildSettings();
        BuildCautions();
        RaiseAll();
    }

    internal void PreviewMissingBeforeStrip()
    {
        BeforeStripFrames = Array.Empty<double>();
        BeforeStripLabel = "";
        BeforeStripProblem = FrameSlice.Damaged;
        StripCaption = HasBeforeStrip && HasAfterStrip
            ? CompareFrameWindow.Caption(StripDurationMs / 1000.0)
            : "1 block = 1 frame";
        RaiseAll();
    }

    private void BuildSettings()
    {
        static SystemSettings System(Analysed x) => SettingsHistory.SystemFor(x.Meta, x.Analysis.PresentModes.FirstOrDefault().Mode,
            x.Analysis.Limiter.Verdict == LimiterKind.Cap ? x.Analysis.Limiter.CapFps : null);
        var report = SettingsHistory.Compare(_s.Store, _a!.Meta, System(_a), _b!.Meta, System(_b));
        var c = report.Comparison;
        OutcomeText = c.Headline;
        SettingGroup? last = null;
        _changes = c.Changes.Select(x =>
        {
            var heading = x.Group == last ? null : SettingLines.Title(x.Group);
            last = x.Group;
            return new ChangeRow(heading, x.Name, x.Before ?? "Not there", x.After ?? "Not there", x.IsRaw);
        }).ToList();
        SystemChanges = c.SystemChanges.Select(x => new SettingRow(x.Name, x.Before, x.After)).ToList();
        Notices = c.Notices;
        HowFound = report.HowFound is { } how ? $"Settings found using {how}." : "";
        AskPlayer = c.AskPlayer;
        string before = _a.Meta.Notes.Trim(), after = _b.Meta.Notes.Trim();
        Notes = before != after && !(AskPlayer && before.Length == 0)
            ? new[] { new SettingRow("Your notes", before.Length > 0 ? before : "None", after.Length > 0 ? after : "None") }
            : Array.Empty<SettingRow>();
    }

    private void BuildCautions()
    {
        if (!Ready) { Cautions = Array.Empty<string>(); return; }
        var a = _a!.Analysis; var b = _b!.Analysis;
        var list = new List<string>();
        string gameA = Words.GameName(_a.Meta), gameB = Words.GameName(_b.Meta);
        bool sameGame = gameA == gameB;
        if (!sameGame)
            list.Add("Different games");
        if (_a.Meta.CreatedUtc > _b.Meta.CreatedUtc)
            list.Add("Before is newer");

        double durA = a.ToSec - a.FromSec, durB = b.ToSec - b.FromSec;
        double minDur = Math.Min(durA, durB), maxDur = Math.Max(durA, durB);
        if (minDur > 0 && maxDur >= 2.0 * minDur && maxDur - minDur >= 30)
            list.Add($"Different lengths ({Words.Duration(durA)} vs {Words.Duration(durB)})");

        bool capA = a.Limiter.Verdict == LimiterKind.Cap, capB = b.Limiter.Verdict == LimiterKind.Cap;
        static string Cap(LimiterResult l) => l.CapFps is double fps and > 0 ? $" ({Words.Num(fps)} FPS)" : "";
        if (capA && capB)
            list.Add($"Both capped{Cap(a.Limiter)}{(Cap(a.Limiter) == Cap(b.Limiter) ? "" : Cap(b.Limiter))}");
        else if (capA)
            list.Add($"Before capped{Cap(a.Limiter)}");
        else if (capB)
            list.Add($"After capped{Cap(b.Limiter)}");

        if (sameGame && _changes.Count > 1)
            list.Add($"{_changes.Count} settings changed at once");
        Cautions = list;
    }

    /// <summary>Picks two recordings with the older one as Before. When <paramref name="id"/> is given, that recording is
    /// preselected alongside the closest earlier recording of the same game (or the closest other one).</summary>
    public void Open(string? id = null)
    {
        var rows = _library.Rows;
        Choices = rows.Select(r => new CompareChoice(r)).ToList();
        CompareChoice? Find(string? wanted) => Choices.FirstOrDefault(c => c.Row.Meta.Id == wanted);
        var anchor = Find(id) ?? (id is null ? Find(_second?.Row.Meta.Id) : null) ?? Choices.FirstOrDefault();
        var keep = id is null ? Find(_first?.Row.Meta.Id) : null;
        var other = keep is not null && keep.Row.Meta.Id != anchor?.Row.Meta.Id ? keep
            : Choices.Where(c => c != anchor)
                     .OrderByDescending(c => c.Row.GameName == anchor?.Row.GameName)
                     .ThenByDescending(c => c.Row.Meta.CreatedUtc < anchor?.Row.Meta.CreatedUtc)
                     .ThenBy(c => Math.Abs((c.Row.Meta.CreatedUtc - (anchor?.Row.Meta.CreatedUtc ?? DateTime.MinValue)).TotalSeconds))
                     .FirstOrDefault();

        if (anchor is not null && other is not null && other.Row.Meta.CreatedUtc > anchor.Row.Meta.CreatedUtc)
        {
            _first = anchor;
            _second = other;
        }
        else
        {
            _first = other;
            _second = anchor;
        }
        Refresh();
    }

    private void Refresh() => Pending = Load();

    private async Task Load()
    {
        int version = ++_version;
        _a = _b = null; Error = ""; _showAll = false;
        BeforeStripFrames = AfterStripFrames = Array.Empty<double>();
        BeforeStripProblem = AfterStripProblem = "";
        BeforeStripLabel = AfterStripLabel = "";
        Cautions = Array.Empty<string>();
        RaiseAll();
        if (_first is null || _second is null || !CanCompare) return;
        try
        {
            var metaA = _first.Row.Meta;
            var metaB = _second.Row.Meta;
            var a = await _analyser.Run(metaA);
            var b = await _analyser.Run(metaB);
            if (version != _version) return;

            var windowSec = CompareFrameWindow.ChooseWindowSec(
                CompareFrameWindow.LongestStutter(a.Analysis),
                CompareFrameWindow.LongestStutter(b.Analysis));
            var pickA = CompareFrameWindow.Pick(a.Analysis, windowSec);
            var pickB = CompareFrameWindow.Pick(b.Analysis, windowSec);

            var pathA = _s.Store.CsvPath(metaA.Id);
            var pathB = _s.Store.CsvPath(metaB.Id);
            var capA = a.Capture; var capB = b.Capture;
            var sliceTaskA = Task.Run(() => FrameSlice.Read(pathA, capA.Name, capA.Pid, capA.Swap, pickA.From, pickA.To));
            var sliceTaskB = Task.Run(() => FrameSlice.Read(pathB, capB.Name, capB.Pid, capB.Swap, pickB.From, pickB.To));
            await Task.WhenAll(sliceTaskA, sliceTaskB);
            if (version != _version) return;

            _a = a; _b = b;
            Build(windowSec, pickA, sliceTaskA.Result, pickB, sliceTaskB.Result);
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            _s.Log("Comparing failed: " + ex.Message);
            Error = Plain.Error(ex.Message);
        }
        RaiseAll();
    }

    private void Build(double windowSec, MomentPick pickA, FrameSliceResult sliceA, MomentPick pickB, FrameSliceResult sliceB)
    {
        var a = _a!.Analysis; var b = _b!.Analysis;
        string gameA = Words.GameName(_a.Meta), gameB = Words.GameName(_b.Meta);
        Heading = gameA == gameB ? gameA : "Compare recordings";
        Headline = Words.CompareHeadline(a.Summary.AvgFps, b.Summary.AvgFps, a.Hitches.PerMin, b.Hitches.PerMin);

        bool sameDay = _a.Meta.CreatedUtc.ToLocalTime().Date == _b.Meta.CreatedUtc.ToLocalTime().Date;
        string ShortWhen(RecordingMeta m)
        {
            var local = m.CreatedUtc.ToLocalTime();
            return sameDay ? local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) : Words.When(local, DateTime.Now);
        }
        BeforeWhen = ShortWhen(_a.Meta);
        BeforeAvg = Words.Num(a.Summary.AvgFps);
        BeforeLow = Words.Num(a.Summary.P1Fps);
        BeforeLimit = a.Limiter.Verdict;
        BeforeLimitText = Words.LimitShort(a.Limiter.Verdict, a.Limiter.Confidence);
        BeforeSlowFromMs = Hitches.Threshold(a.MedianMs);
        BeforeStripLabel = pickA.Label;
        BeforeStripFrames = sliceA.Frames.Select(f => f.Ms).ToList();
        BeforeStripProblem = sliceA.Problem;

        AfterWhen = ShortWhen(_b.Meta);
        AfterAvg = Words.Num(b.Summary.AvgFps);
        AfterLow = Words.Num(b.Summary.P1Fps);
        AfterLimit = b.Limiter.Verdict;
        AfterLimitText = Words.LimitShort(b.Limiter.Verdict, b.Limiter.Confidence);
        AfterSlowFromMs = Hitches.Threshold(b.MedianMs);
        AfterStripLabel = pickB.Label;
        AfterStripFrames = sliceB.Frames.Select(f => f.Ms).ToList();
        AfterStripProblem = sliceB.Problem;

        StripDurationMs = windowSec * 1000.0;
        StripCaption = HasBeforeStrip && HasAfterStrip
            ? CompareFrameWindow.Caption(windowSec)
            : "1 block = 1 frame";

        // PC readings present in both recordings, plus stutters.
        var sumA = PcReadings.Summarize(_a);
        var sumB = PcReadings.Summarize(_b);
        var beforeReadings = PcReadings.Readings(sumA);
        var afterReadings = PcReadings.Readings(sumB);
        PcUse = beforeReadings
            .SelectMany(x => afterReadings.Where(y => y.Name == x.Name).Select(y => new SettingRow(x.Name, x.Value, y.Value)))
            .ToList();

        var rows = new List<CompareStatRow>();
        static CompareStatRow Pair(string name, string before, string after, double shareA, double shareB) =>
            new(name, before, after, Math.Clamp(shareA, 0, 1), Math.Clamp(shareB, 0, 1), $"{name}: before {before}, after {after}");
        static (double A, double B) Ratio(double a, double b)
        {
            double max = Math.Max(a, b);
            return max > 0 ? (a / max, b / max) : (0, 0);
        }
        static (double A, double B) AgainstCap(double a, double b, double cap) =>
            cap > 0 ? (a / cap, b / cap) : Ratio(a, b);

        foreach (var r in PcUse)
        {
            var (sa, sb) = r.Name switch
            {
                PcReadings.GraphicsUse => ((sumA?.GpuUtilPct?.Avg ?? 0) / 100.0, (sumB?.GpuUtilPct?.Avg ?? 0) / 100.0),
                PcReadings.ProcessorUse => ((sumA?.CpuPct?.Avg ?? 0) / 100.0, (sumB?.CpuPct?.Avg ?? 0) / 100.0),
                PcReadings.VideoMemory => AgainstCap(sumA?.VramUsedMb?.Avg ?? 0, sumB?.VramUsedMb?.Avg ?? 0, Math.Max(sumA?.VramTotalMb ?? 0, sumB?.VramTotalMb ?? 0)),
                PcReadings.Ram => AgainstCap(sumA?.RamUsedGb?.Avg ?? 0, sumB?.RamUsedGb?.Avg ?? 0, Math.Max(sumA?.RamTotalGb ?? 0, sumB?.RamTotalGb ?? 0)),
                _ => (0, 0),
            };
            rows.Add(Pair(r.Name, r.A, r.B, sa, sb));
        }

        double durA = a.ToSec - a.FromSec, durB = b.ToSec - b.FromSec;
        bool similarLength = Math.Max(durA, durB) <= Math.Max(1, Math.Min(durA, durB)) * 1.15;
        if (similarLength)
        {
            string label = Math.Round((durA + durB) / 2) >= 60
                ? $"Stutters in {Math.Max(1, (int)Math.Round((durA + durB) / 120))} min"
                : "Stutters";
            var (sa, sb) = Ratio(a.Hitches.Count, b.Hitches.Count);
            rows.Add(Pair(label, Words.Num(a.Hitches.Count), Words.Num(b.Hitches.Count), sa, sb));
            int dc = b.Hitches.Count - a.Hitches.Count;
            double df = Math.Round(b.Summary.AvgFps - a.Summary.AvgFps);
            string fpsPart = Math.Abs(Words.PercentChange(a.Summary.AvgFps, b.Summary.AvgFps)) < 3 || df == 0
                ? "Same FPS"
                : $"{(df > 0 ? "+" : "−")}{Words.Num(Math.Abs(df))} FPS";
            Headline = dc == 0 ? fpsPart : $"{fpsPart}  ·  {(dc > 0 ? "+" : "−")}{Words.Num(Math.Abs(dc))} {(Math.Abs(dc) == 1 ? "stutter" : "stutters")}";
        }
        else
        {
            var (ra, rb) = Ratio(a.Hitches.PerMin, b.Hitches.PerMin);
            rows.Add(Pair("Stutters per minute", Words.Num(a.Hitches.PerMin, "0.0"), Words.Num(b.Hitches.PerMin, "0.0"), ra, rb));
            var (ca, cb) = Ratio(a.Hitches.Count, b.Hitches.Count);
            rows.Add(Pair("Stutters total", Words.Num(a.Hitches.Count), Words.Num(b.Hitches.Count), ca, cb));
        }
        PcAndStutters = rows;

        BuildSettings();
        BuildCautions();
        BuildChart();
    }

    private void BuildChart()
    {
        if (!Ready) return;
        var a = _a!.Analysis; var b = _b!.Analysis;
        double longest = Math.Max(a.TotalSec, b.TotalSec);
        ChartSeries Line(string name, RecordingAnalysis r, string brush, double thickness, bool dashed)
        {
            var points = r.Timeline.Select(p => new Point(r.FromSec + p.T, p.Frames > 0 ? p.AvgFps : double.NaN)).ToList();
            return new ChartSeries(name, Smooth(points, 160), brush, thickness, dashed);
        }
        var series = new[] { Line("Before", a, "ChartCompareA", 1.8, true), Line("After", b, "Accent", 2.2, false) };
        double top = series.SelectMany(s => s.Points).Where(p => !double.IsNaN(p.Y)).Select(p => p.Y).DefaultIfEmpty(60).Max();
        double hz = _b.RefreshHz;
        bool line = hz > 0 && top >= hz * 0.45;
        Chart = new ChartData
        {
            XFrom = 0, XTo = Math.Max(1, longest), YMax = Math.Ceiling(Math.Max(top * 1.12, line ? hz * 1.08 : 0) / 10) * 10, Reference = line ? hz : null,
            Series = series, XLabel = Words.Clock, ValueSuffix = " FPS",
        };
    }

    private static List<Point> Smooth(List<Point> points, int max)
    {
        if (points.Count <= max) return points;
        var result = new List<Point>(max);
        double step = points.Count / (double)max;
        for (int i = 0; i < max; i++)
        {
            var slice = points.Skip((int)(i * step)).Take(Math.Max(1, (int)step)).ToList();
            var real = slice.Where(p => !double.IsNaN(p.Y)).ToList();
            result.Add(new Point(slice[slice.Count / 2].X, real.Count > 0 ? real.Average(p => p.Y) : double.NaN));
        }
        return result;
    }
}
