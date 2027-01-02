using System.Globalization;
using System.Windows;
using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Settings;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

public sealed record CompareChoice(RecordingRow Row)
{
    public string Title => Words.CustomTitle(Row.Meta) is { } title ? $"{title} ({Row.GameName})" : Row.GameName;
    public string When => Row.IsTimedTest
        ? $"{Row.TestBadge} · {Row.Local.ToString(Row.Local.Date == DateTime.Today ? "HH:mm:ss" : "d MMM, HH:mm", CultureInfo.InvariantCulture)}"
        : Row.Local.ToString(Row.Local.Date == DateTime.Today ? "HH:mm:ss" : "d MMM, HH:mm", CultureInfo.InvariantCulture);
    public string Label => $"{Title}{(Row.IsTimedTest ? $", {Row.TestBadge}" : "")}, {Row.Local:d MMM yyyy, HH:mm:ss} ({Row.Avg} FPS)";
    public override string ToString() => Label;
}

/// <param name="Group">The heading above this line; null when it belongs to the heading before.</param>
public sealed record ChangeRow(string? Group, string Name, string Before, string After, bool AsWritten, string Change = "Changed")
{
    public bool HasGroup => Group is not null;
}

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

    /// <summary>Start on the longest stutter, or a typical gameplay moment if there are none.</summary>
    public static MomentPick Pick(RecordingAnalysis analysis, double windowSec, Spike? selected = null)
    {
        double earliest = analysis.FromSec;
        double latest = Math.Max(earliest, analysis.ToSec - windowSec);
        var longest = LongestStutter(analysis);
        if ((selected ?? longest) is { } s)
        {
            double start = Math.Max(0, s.T - s.Ms / 1000.0);
            double mid = start + s.Ms / 2000.0;
            double from = Math.Clamp(s.Ms / 1000.0 >= windowSec ? start - 0.05 : mid - windowSec / 2.0, earliest, latest);
            string label = s == longest ? "Longest stutter" : "Stutter";
            return new(from, from + windowSec, s.Ms, $"{label} ({Words.Num(s.Ms)} ms), at {Words.Clock(s.T)}");
        }

        double target = TypicalTime(analysis);
        double winFrom = Math.Clamp(target - windowSec / 2.0, earliest, latest);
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
    private readonly TimeRange _range = new();

    /// <summary>The same report the Limit tab shows, so that "Next" agrees with it.</summary>
    private LimitReport LimitFor(Analysed d) => LimitReport.Assess(d.Analysis.Limiter, PcReadings.Summarize(d),
        SettingLines.Read(_s, d.Meta).Captured?.Primary, _s.Tuning);

    public CompareViewModel(AppServices s, Analyser analyser, LibraryViewModel library)
    {
        _s = s; _analyser = analyser; _library = library;
        ShowAllCommand = new RelayCommand(() => { _showAll = true; Raise(nameof(Changes)); Raise(nameof(HasMore)); });
        ZoomCommand = new RelayCommand(p => { if (p is (double from, double to)) Zoom(from, to); });
        ResetZoomCommand = new RelayCommand(() => Zoom(0, _range.Total));
    }

    public Task Pending { get; private set; } = Task.CompletedTask;
    public IReadOnlyList<CompareChoice> Choices { get; private set; } = Array.Empty<CompareChoice>();

    private CompareChoice? _first, _second;
    public CompareChoice? First { get => _first; set { if (value is not null && value != _first) { _first = value; Refresh(); } } }
    public CompareChoice? Second { get => _second; set { if (value is not null && value != _second) { _second = value; Refresh(); } } }

    public bool CanCompare => Choices.Count >= 2;
    public CompareRun? Before { get; private set; }
    public CompareRun? After { get; private set; }
    public bool Ready => Before is not null && After is not null;
    public bool Loading => CanCompare && !Ready && !HasError;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;
    public string Heading { get; private set; } = "Compare recordings";
    public string Headline { get; private set; } = "";
    public IReadOnlyList<string> Cautions { get; private set; } = Array.Empty<string>();
    public bool HasCautions => Cautions.Count > 0;

    public IReadOnlyList<CompareStatRow> FrameRates { get; private set; } = [];
    public IReadOnlyList<CompareStatRow> RunDetails { get; private set; } = [];
    public IReadOnlyList<CompareStatRow> StutterStats { get; private set; } = [];
    public IReadOnlyList<CompareStatRow> DuringStutters { get; private set; } = [];
    public IReadOnlyList<HardwarePair> Hardware { get; private set; } = [];
    private double? _hardwareHover;
    public double? HardwareHoverTime { get => _hardwareHover; set => Set(ref _hardwareHover, value); }
    public ICommand ZoomCommand { get; }
    public ICommand ResetZoomCommand { get; }
    public bool IsZoomed => Ready && !_range.IsAll;
    public string RangeText => $"{Words.Clock(_range.From)} to {Words.Clock(_range.To)}";
    public string BeforeStripLabel => Before?.StripLabel ?? "";
    public string AfterStripLabel => After?.StripLabel ?? "";
    public bool HasBeforeStrip => Before?.HasStrip == true;
    public bool HasAfterStrip => After?.HasStrip == true;
    public double StripDurationMs { get; private set; } = CompareFrameWindow.DefaultSec * 1000;
    public string StripCaption => HasBeforeStrip && HasAfterStrip ? CompareFrameWindow.Caption(StripDurationMs / 1000) : "1 block = 1 frame";
    public bool ShowStripCaption => HasBeforeStrip || HasAfterStrip;

    public ChartData? Chart { get; private set; }
    public string RefreshLegend => Chart?.Reference is double hz ? $"{Words.Num(hz)} Hz" : "";
    /// <summary>How busy the PC was in each; only what both recordings have.</summary>
    public IReadOnlyList<SettingRow> PcUse { get; private set; } = Array.Empty<SettingRow>();
    public bool HasPcUse => PcUse.Count > 0;
    /// <summary>Overview readings, including metrics recorded on only one side.</summary>
    public IReadOnlyList<CompareStatRow> PcAndStutters { get; private set; } = Array.Empty<CompareStatRow>();

    // ---- what the player changed ------------------------------------------------------------------------------------
    private IReadOnlyList<ChangeRow> _changes = Array.Empty<ChangeRow>();
    private bool _showAll, _differentGames;
    public ICommand ShowAllCommand { get; }
    public string OutcomeText { get; private set; } = "";
    public IReadOnlyList<ChangeRow> RecordedSettings { get; private set; } = [];
    public IReadOnlyList<ChangeRow> Changes => _showAll
        ? _changes
        : _changes.Take(CollapsedCount).Select(c => c with { Group = null }).ToList();
    public bool HasChanges => _changes.Count > 0;
    public bool HasMore => !_showAll && _changes.Count > CollapsedCount;
    public string ShowAllText => $"Show all {_changes.Count}";
    public bool HasAsWritten => _changes.Any(c => c.AsWritten) || RecordedSettings.Any(c => c.AsWritten);
    public string? AsWrittenNote => HasAsWritten ? Words.AsWrittenNote : null;
    public IReadOnlyList<ChangeRow> SystemChanges { get; private set; } = [];
    public bool HasSystemChanges => SystemChanges.Count > 0;
    public IReadOnlyList<string> Notices { get; private set; } = Array.Empty<string>();
    public string HowFound { get; private set; } = "";
    public string BeforeSettingsNote { get; private set; } = "";
    public string AfterSettingsNote { get; private set; } = "";
    public string? WhatChangedTip
    {
        get
        {
            var parts = new[] { HowFound, AsWrittenNote }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            return parts.Length > 0 ? string.Join("\n", parts) : null;
        }
    }
    public string BeforeNote => Before?.Data.Meta.Notes.Trim() is { Length: > 0 } note ? note : "No notes";
    public string AfterNote => PlayerNote.Trim() is { Length: > 0 } note ? note : "No notes";
    public bool AskPlayer { get; private set; }

    /// <summary>The player's answer, kept in the notes of the "after" recording.</summary>
    public string PlayerNote
    {
        get => After?.Data.Meta.Notes ?? "";
        set
        {
            if (After?.Data.Meta is not { } meta || meta.Notes == value) return;
            meta.Notes = value;
            _library.Save(meta);
            Raise(nameof(AfterNote));
        }
    }

    /// <summary>A recording's settings were saved: work the comparison out again if it is on screen.</summary>
    public void RefreshSettings(string id)
    {
        if (!Ready || Before!.Data.Meta.Id != id && After!.Data.Meta.Id != id) return;
        BuildSettings();
        BuildCautions();
        RaiseAll();
    }

    internal void PreviewMissingBeforeStrip()
    {
        Before!.PreviewMissingStrip();
        RaiseAll();
    }

    private void BuildSettings()
    {
        static SystemSettings System(Analysed x) => SettingsHistory.SystemFor(x.Meta, x.Analysis.PresentModes.FirstOrDefault().Mode,
            x.Analysis.Limiter.Verdict == LimiterKind.Cap ? x.Analysis.Limiter.CapFps : null);
        var a = Before!.Data; var b = After!.Data;
        var first = SettingLines.Read(_s, a.Meta); var second = SettingLines.Read(_s, b.Meta);
        BeforeSettingsNote = first.Lines.Count > 0 ? first.Note : first.EmptyTitle;
        AfterSettingsNote = second.Lines.Count > 0 ? second.Note : second.EmptyTitle;
        var report = SettingsHistory.Compare(a.Meta, System(a), first.Captured, b.Meta, System(b), second.Captured);
        var c = report.Comparison;
        _differentGames = c.Outcome == ComparisonOutcome.DifferentGames;
        OutcomeText = c.Headline;
        SettingGroup? last = null;
        _changes = c.Changes.Select(x =>
        {
            var heading = x.Group == last ? null : SettingLines.Title(x.Group);
            last = x.Group;
            return new ChangeRow(heading, x.Name, x.Before ?? "Not there", x.After ?? "Not there", x.IsRaw, x.Kind.ToString());
        }).ToList();
        RecordedSettings = CompareRows.Settings(first.Lines, second.Lines, c);
        SystemChanges = c.SystemChanges.Select(x => new ChangeRow(null, x.Name, x.Before, x.After, false)).ToList();
        Notices = c.Notices;
        HowFound = report.HowFound is { } how ? $"Settings found using {how}." : "";
        AskPlayer = c.AskPlayer;
    }

    private void BuildCautions()
    {
        if (!Ready) { Cautions = Array.Empty<string>(); return; }
        var a = Before!.Data.Analysis; var b = After!.Data.Analysis;
        var list = new List<string>();
        if (_differentGames)
            list.Add("Different games");
        if (Before.Data.Meta.CreatedUtc > After.Data.Meta.CreatedUtc)
            list.Add("Before is newer");

        double durA = a.AnalysedSec, durB = b.AnalysedSec;
        double minDur = Math.Min(durA, durB), maxDur = Math.Max(durA, durB);
        var recA = Before.Data.Meta.ToTimedTestRecord();
        var recB = After.Data.Meta.ToTimedTestRecord();
        list.AddRange(TimedTestRules.CompareCautions(recA, recB));
        if (!TimedTestRules.HasDifferentTestLengths(recA, recB) && minDur > 0 && maxDur >= 2.0 * minDur && maxDur - minDur >= 30)
            list.Add($"Different lengths ({Words.Duration(durA)} vs {Words.Duration(durB)})");

        bool capA = a.Limiter.Verdict == LimiterKind.Cap, capB = b.Limiter.Verdict == LimiterKind.Cap;
        static string Cap(LimiterResult l) => l.CapFps is double fps and > 0 ? $" ({Words.Num(fps)} FPS)" : "";
        if (capA && capB && Cap(a.Limiter) == Cap(b.Limiter))
            list.Add($"Both capped{Cap(a.Limiter)}");
        else
        {
            if (capA) list.Add($"Before capped{Cap(a.Limiter)}");
            if (capB) list.Add($"After capped{Cap(b.Limiter)}");
        }

        if (!_differentGames && _changes.Count > 1)
            list.Add($"{_changes.Count} settings changed at once");
        if (a.Excluded.Note is not null) list.Add("Before includes possible loading screens");
        if (b.Excluded.Note is not null) list.Add("After includes possible loading screens");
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
        var suggested = anchor is null ? null
            : TimedTestRules.FindCompareSuggestion(anchor.Row.Meta.ToTimedTestRecord(), Choices.Select(c => c.Row.Meta.ToTimedTestRecord()));
        var other = keep is not null && keep.Row.Meta.Id != anchor?.Row.Meta.Id ? keep : Find(suggested?.Id);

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
        Before = After = null;
        Heading = _first is not null && _first.Row.GameName == _second?.Row.GameName ? _first.Row.GameName : "Compare recordings";
        Error = _first is not null && _first.Row.Meta.Id == _second?.Row.Meta.Id ? "Choose two different recordings to compare." : "";
        _showAll = false;
        _hardwareHover = null;
        Cautions = [];
        RaiseAll();
        if (_first is null || _second is null || !CanCompare || HasError) return;
        try
        {
            var metaA = _first.Row.Meta;
            var metaB = _second.Row.Meta;
            var a = await _analyser.Run(metaA);
            if (version != _version) return;
            var b = await _analyser.Run(metaB);
            if (version != _version) return;

            _range.Load(Math.Max(a.Analysis.TotalSec, b.Analysis.TotalSec));
            _range.All();
            Before = new CompareRun(a, true, _range.Total, UpdateStrips, LimitFor(a));
            After = new CompareRun(b, false, _range.Total, UpdateStrips, LimitFor(b));
            Build();
            UpdateStrips();
            RaiseAll();
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            _s.Log("Comparing failed: " + ex.Message);
            Before = After = null;
            Error = Plain.Error(ex.Message);
            RaiseAll();
        }
    }

    private void UpdateStrips()
    {
        if (Before is not { } before || After is not { } after) return;
        double seconds = CompareFrameWindow.ChooseWindowSec(before.Selected, after.Selected);
        StripDurationMs = seconds * 1000;
        before.ShowMoment(seconds);
        after.ShowMoment(seconds);
        Raise(nameof(StripDurationMs));
        Raise(nameof(StripCaption));
        Raise(nameof(ShowStripCaption));
    }

    private void Build()
    {
        var a = Before!.Data.Analysis; var b = After!.Data.Analysis;
        FrameRates = CompareRows.FrameRates(a, b);
        RunDetails = CompareRows.Details(Before.Data, After.Data);
        var meters = CompareRows.Pc(Before.Readings, After.Readings);
        PcUse = meters.Where(m => m.Before != PcReadings.NotRead && m.After != PcReadings.NotRead)
            .Select(m => new SettingRow(m.Name, m.Before, m.After)).ToList();

        double durA = a.AnalysedSec, durB = b.AnalysedSec;
        bool similarLength = Math.Max(durA, durB) <= Math.Max(1, Math.Min(durA, durB)) * 1.15;
        var rows = new List<CompareStatRow>();
        if (!similarLength) rows.Add(CompareRows.StutterRate(a.Hitches, b.Hitches));
        rows.Add(CompareRows.Measure("Stutters total", a.Hitches.Count, b.Hitches.Count, higherIsBetter: similarLength ? false : null));
        PcAndStutters = [.. rows, .. meters];
        StutterStats = CompareRows.Stutters(a, b, showRate: similarLength);
        DuringStutters = CompareRows.DuringStutters(a.Hitches, b.Hitches);
        if (similarLength)
        {
            int dc = b.Hitches.Count - a.Hitches.Count;
            string fpsPart = Words.CompareHeadline(a.Summary.AvgFps, b.Summary.AvgFps, 0, 0);
            Headline = dc == 0 ? fpsPart : $"{fpsPart}  ·  {(dc > 0 ? "+" : "−")}{Words.Num(Math.Abs(dc))} {(Math.Abs(dc) == 1 ? "stutter" : "stutters")}";
        }
        else
            Headline = Words.CompareHeadline(a.Summary.AvgFps, b.Summary.AvgFps, a.Hitches.PerMin, b.Hitches.PerMin);

        BuildSettings();
        BuildCautions();
        BuildCharts();
    }

    private void Zoom(double from, double to)
    {
        if (!Ready) return;
        _range.Set(from, to);
        HardwareHoverTime = null;
        BuildCharts();
        Raise(nameof(IsZoomed));
        Raise(nameof(RangeText));
        Raise(nameof(Chart));
        Raise(nameof(Hardware));
    }

    private void BuildCharts()
    {
        var first = Before!; var second = After!;
        var a = first.Fps; var b = second.Fps;
        var series = new List<ChartSeries>();
        foreach (var run in new[] { first, second })
        {
            // The chart reads the nearest point on hover. Stop at this run's edges, not the longer run's.
            var analysis = run.Data.Analysis;
            List<Point> Bound(IReadOnlyList<Point> points)
            {
                var line = points.ToList();
                if (analysis.FromSec > 0) line.Insert(0, new Point(analysis.FromSec, double.NaN));
                if (analysis.ToSec < _range.Total) line.Add(new Point(Math.Max(analysis.ToSec, line[^1].X), double.NaN));
                return line;
            }
            var avg = Bound(run.Fps.Series[1].Points);
            series.Add(new ChartSeries(run.Name, avg, run.BrushKey, run == first ? 1.8 : 2.2, run == first));
            series.Add(new ChartSeries($"{run.Name} slowest", Bound(run.Fps.Series[0].Points), run.BrushKey, 0, Floor: avg));
        }
        Chart = new ChartData
        {
            XFrom = _range.From, XTo = _range.To, YMax = Math.Max(a.YMax, b.YMax), Series = series,
            Reference = first.Data.RefreshHz == second.Data.RefreshHz ? a.Reference ?? b.Reference : null,
            XLabel = Words.Clock, ValueSuffix = " FPS",
        };
        var frameA = first.FrameTimes(_range); var frameB = second.FrameTimes(_range);
        double top = Math.Max(frameA.YMax, frameB.YMax);
        first.SetFrameChart(frameA, top);
        second.SetFrameChart(frameB, top);
        Hardware = CompareRows.Hardware(first, second, _range);
    }
}
