using System.Windows;
using System.Windows.Input;
using GameBench.Core.Analysis;
using GameBench.Core.Settings;
using GameBench.Platform.Recording;

namespace GameBench.App;

public sealed record CompareChoice(RecordingRow Row)
{
    public string Label => $"{Row.GameName} · {Row.Label} ({Row.Avg} FPS)";
    public override string ToString() => Label;
}

public sealed record DeltaCell(string Value, string Detail, string Tone);

/// <param name="Group">The heading above this line; null when it belongs to the heading before.</param>
public sealed record ChangeRow(string? Group, string Name, string Before, string After, bool AsWritten)
{
    public bool HasGroup => Group is not null;
}

/// <summary>Two recordings side by side: what changed, without claiming why.</summary>
public sealed class CompareViewModel : Observable
{
    private readonly AppServices _s;
    private readonly Analyser _analyser;
    private readonly LibraryViewModel _library;
    private int _version;
    private Analysed? _a, _b;

    public CompareViewModel(AppServices s, Analyser analyser, LibraryViewModel library)
    {
        _s = s; _analyser = analyser; _library = library;
        SwapCommand = new RelayCommand(() => { (_first, _second) = (_second, _first); Refresh(); });
        ShowAllCommand = new RelayCommand(() => { _showAll = true; RaiseAll(); });
    }

    public ICommand SwapCommand { get; }
    public Task Pending { get; private set; } = Task.CompletedTask;
    public IReadOnlyList<CompareChoice> Choices { get; private set; } = Array.Empty<CompareChoice>();

    private CompareChoice? _first, _second;
    public CompareChoice? First { get => _first; set { if (value is not null && value != _first) { _first = value; Refresh(); } } }
    public CompareChoice? Second { get => _second; set { if (value is not null && value != _second) { _second = value; Refresh(); } } }

    public bool CanCompare => Choices.Count >= 2;
    public bool Ready => _a is not null && _b is not null;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;
    public string Subtitle { get; private set; } = "";
    public string Headline { get; private set; } = "";
    public IReadOnlyList<DeltaCell> Deltas { get; private set; } = Array.Empty<DeltaCell>();
    public ChartData? Chart { get; private set; }
    /// <summary>How busy the PC was in each; only what both recordings have.</summary>
    public IReadOnlyList<SettingRow> PcUse { get; private set; } = Array.Empty<SettingRow>();
    public bool HasPcUse => PcUse.Count > 0;
    // ---- what the player changed ------------------------------------------------------------------------------------
    private IReadOnlyList<ChangeRow> _changes = Array.Empty<ChangeRow>();
    private bool _showAll;
    public ICommand ShowAllCommand { get; }
    public string OutcomeText { get; private set; } = "";
    public IReadOnlyList<ChangeRow> Changes => _showAll ? _changes : _changes.Take(SettingLines.Shown).ToList();
    public bool HasChanges => _changes.Count > 0;
    public bool HasMore => !_showAll && _changes.Count > SettingLines.Shown;
    public string ShowAllText => $"Show all {_changes.Count}";
    public bool HasAsWritten => _changes.Any(c => c.AsWritten);
    public IReadOnlyList<SettingRow> SystemChanges { get; private set; } = Array.Empty<SettingRow>();
    public bool HasSystemChanges => SystemChanges.Count > 0;
    public IReadOnlyList<string> Notices { get; private set; } = Array.Empty<string>();
    public string HowFound { get; private set; } = "";
    public bool HasHowFound => HowFound.Length > 0;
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

    private bool _matchLength = true;
    public bool MatchLength { get => _matchLength; set { if (value && !_matchLength) { _matchLength = true; BuildChart(); } } }
    public bool ActualMinutes { get => !_matchLength; set { if (value && _matchLength) { _matchLength = false; BuildChart(); } } }

    /// <summary>Picks two recordings: the given one, and the closest earlier one of the same game.</summary>
    public void Open(string? id = null)
    {
        var rows = _library.Rows;
        Choices = rows.Select(r => new CompareChoice(r)).ToList();
        CompareChoice? Find(string? wanted) => Choices.FirstOrDefault(c => c.Row.Meta.Id == wanted);
        var second = Find(id) ?? Find(_second?.Row.Meta.Id) ?? Choices.FirstOrDefault();
        var keep = id is null ? Find(_first?.Row.Meta.Id) : null;
        var first = keep is not null && keep.Row.Meta.Id != second?.Row.Meta.Id ? keep
            : Choices.Where(c => c != second).OrderByDescending(c => c.Row.GameName == second?.Row.GameName)
                     .ThenByDescending(c => c.Row.Meta.CreatedUtc < second?.Row.Meta.CreatedUtc).ThenByDescending(c => c.Row.Meta.CreatedUtc).FirstOrDefault();
        _first = first; _second = second;
        Refresh();
    }

    private void Refresh()
    {
        Pending = Load();
    }

    private async Task Load()
    {
        int version = ++_version;
        _a = _b = null; Error = ""; _showAll = false; RaiseAll();
        if (_first is null || _second is null || !CanCompare) return;
        try
        {
            var a = await _analyser.Run(_first.Row.Meta);
            var b = await _analyser.Run(_second.Row.Meta);
            if (version != _version) return;
            _a = a; _b = b;
            Build();
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            _s.Log("Comparing failed: " + ex.Message);
            Error = Plain.Error(ex.Message);
        }
        RaiseAll();
    }

    private void Build()
    {
        var a = _a!.Analysis; var b = _b!.Analysis;
        string gameA = Words.GameName(_a.Meta), gameB = Words.GameName(_b.Meta);
        Subtitle = gameA == gameB ? $"{gameA} · before and after" : "These are two different games, so the numbers aren't a fair test of a settings change.";
        Headline = Words.CompareHeadline(a.Summary.AvgFps, b.Summary.AvgFps, a.Hitches.PerMin, b.Hitches.PerMin);

        DeltaCell Fps(string name, double before, double after)
        {
            double d = after - before;
            int pct = Words.PercentChange(before, after);
            return new($"{(Math.Round(d) > 0 ? "+" : "")}{Words.Num(d)} FPS", $"{name} · {Words.Num(before)} to {Words.Num(after)} ({(pct > 0 ? "+" : "")}{pct}%)",
                       Math.Abs(pct) < 3 ? "Text" : d > 0 ? "Good" : "Bad");
        }
        int ds = b.Hitches.Count - a.Hitches.Count;
        double dr = b.Hitches.PerMin - a.Hitches.PerMin;
        Deltas = new[]
        {
            Fps("Average", a.Summary.AvgFps, b.Summary.AvgFps),
            Fps("1% low", a.Summary.P1Fps, b.Summary.P1Fps),
            new DeltaCell($"{(ds > 0 ? "+" : "")}{ds} {(Math.Abs(ds) == 1 ? "stutter" : "stutters")}", $"{Words.Num(a.Hitches.PerMin, "0.0")} to {Words.Num(b.Hitches.PerMin, "0.0")} per minute",
                          Math.Abs(dr) < 0.5 ? "Text" : dr > 0 ? "Warn" : "Good"),
            new DeltaCell(Words.LimitName(b.Limiter.Verdict),
                          a.Limiter.Verdict == b.Limiter.Verdict ? "Held back by the same thing in both" : $"Held back before by: {Words.LimitName(a.Limiter.Verdict).ToLowerInvariant()}", "Text"),
        };

        var after = PcReadings.Readings(PcReadings.Summarize(_b));
        PcUse = PcReadings.Readings(PcReadings.Summarize(_a))
            .SelectMany(x => after.Where(y => y.Name == x.Name).Select(y => new SettingRow(x.Name, x.Value, y.Value))).ToList();

        BuildSettings();
        BuildChart();
    }

    private void BuildChart()
    {
        if (!Ready) return;
        var a = _a!.Analysis; var b = _b!.Analysis;
        bool match = MatchLength;
        double longest = Math.Max(a.TotalSec, b.TotalSec);
        ChartSeries Line(string name, RecordingAnalysis r, string brush, double thickness, bool dashed)
        {
            // matched: both stretched to the same width, so x is percent of each recording
            double scale = match ? 100 / Math.Max(1, r.ToSec - r.FromSec) : 1, offset = match ? 0 : r.FromSec;
            var points = r.Timeline.Select(p => new Point(offset + p.T * scale, p.Frames > 0 ? p.AvgFps : double.NaN)).ToList();
            return new ChartSeries(name, Smooth(points, 160), brush, thickness, dashed);
        }
        var series = new[] { Line("Before", a, "ChartCompareA", 1.6, true), Line("After", b, "Accent", 2.2, false) };
        double top = series.SelectMany(s => s.Points).Where(p => !double.IsNaN(p.Y)).Select(p => p.Y).DefaultIfEmpty(60).Max();
        double hz = _b.RefreshHz;
        bool line = hz > 0 && top >= hz * 0.45;
        Chart = new ChartData
        {
            XFrom = 0, XTo = match ? 100 : longest, YMax = Math.Ceiling(Math.Max(top * 1.12, line ? hz * 1.08 : 0) / 10) * 10, Reference = line ? hz : null,
            Series = series, XLabel = match ? t => $"{Words.Num(t)}%" : Words.Clock, ValueSuffix = " FPS",
        };
        foreach (var n in new[] { nameof(Chart), nameof(MatchLength), nameof(ActualMinutes) }) Raise(n);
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
