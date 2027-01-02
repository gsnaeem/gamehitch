using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Summary;

namespace GameHitch.App;

public sealed record CompareStatRow(string Name, string Before, string After, string Change = "", bool? Better = null,
                                    double BeforeShare = 0, double AfterShare = 0, string? Tip = null)
{
    public string AccessibleName => $"{Name}: before {Before}, after {After}" + (Change.Length > 0 ? $", change {Change}" : "");
    public bool HasBars => BeforeShare > 0 || AfterShare > 0;
}

public sealed record HardwarePair(string Name, HardwareRow? Before, HardwareRow? After, string Change);

internal static class CompareRows
{
    // Subtract the displayed values so a small change never contradicts two identical readouts.
    public static CompareStatRow Measure(string name, double? before, double? after, string unit = "", int decimals = 0,
                                         bool? higherIsBetter = null, double? scale = null, string missing = PcReadings.NotRead)
    {
        string format = decimals == 0 ? "0" : "0.0";
        string Value(double? v) => v is double x ? Words.Num(x, format) + unit : missing;
        string change = "";
        bool? better = null;
        double left = 0, right = 0;
        if (before is double a && after is double b)
        {
            double Round(double x) => Math.Round(x, decimals, MidpointRounding.AwayFromZero);
            a = Round(a); b = Round(b);
            double diff = Round(b - a);
            change = diff == 0 ? "Same" : (diff > 0 ? "+" : "−") + Words.Num(Math.Abs(diff), format) + (unit == "%" ? " pts" : unit);
            if (diff != 0 && higherIsBetter is bool higher) better = (diff > 0) == higher;
            double max = scale ?? Math.Max(a, b);
            if (max > 0) { left = Math.Clamp(a / max, 0, 1); right = Math.Clamp(b / max, 0, 1); }
        }
        return new(name, Value(before), Value(after), change, better, left, right);
    }

    public static IReadOnlyList<CompareStatRow> FrameRates(RecordingAnalysis a, RecordingAnalysis b)
    {
        double max = Math.Max(a.Summary.AvgFps, b.Summary.AvgFps);
        return
        [
            Measure("Average FPS", a.Summary.AvgFps, b.Summary.AvgFps, decimals: 1, higherIsBetter: true, scale: max),
            Measure("1% low", a.Summary.P1Fps, b.Summary.P1Fps, decimals: 1, higherIsBetter: true, scale: max)
                with { Tip = "Frame rate over the slowest 1% of each run." },
        ];
    }

    public static IReadOnlyList<CompareStatRow> Details(Analysed a, Analysed b)
    {
        static string Range(Analysed run) => run.Meta.RangeFrom > 0 || run.Meta.RangeTo > 0
            ? $"{Words.Clock(run.Meta.RangeFrom)} to {Words.Clock(run.Meta.RangeTo > 0 ? run.Meta.RangeTo : run.Analysis.TotalSec)}"
            : "Whole recording";
        static string LeftOut(Analysed run)
        {
            var ranges = run.Analysis.Excluded.Ranges;
            if (ranges.Count == 0) return "None";
            var reasons = ranges.Select(r => Words.ExcludedReason(r.Reason)).Distinct();
            return $"{Words.Duration(ranges.Sum(r => r.To - r.From))} ({string.Join(", ", reasons)})";
        }
        var rows = new List<CompareStatRow>
        {
            new("Measured app", Words.AppName(a.Capture.Name), Words.AppName(b.Capture.Name)),
            new("Recording type",
                GameHitch.Core.TimedTestRules.DetailLabel(a.Meta.TestSeconds, a.Meta.TestCompleted),
                GameHitch.Core.TimedTestRules.DetailLabel(b.Meta.TestSeconds, b.Meta.TestCompleted)),
            new("Recorded", Words.Duration(a.Meta.DurationSec), Words.Duration(b.Meta.DurationSec)),
            new("Time measured", Words.Duration(a.Analysis.AnalysedSec), Words.Duration(b.Analysis.AnalysedSec)),
        };
        var overlayA = a.Meta.ToTimedTestRecord().Overlay;
        var overlayB = b.Meta.ToTimedTestRecord().Overlay;
        if (overlayA is not null || overlayB is not null)
        {
            static string Overlay(GameHitch.Core.OverlayLevel? level) => level?.ToString() ?? "Not recorded";
            rows.Add(new("Live overlay", Overlay(overlayA), Overlay(overlayB)));
        }
        if (a.Meta.RangeFrom > 0 || a.Meta.RangeTo > 0 || b.Meta.RangeFrom > 0 || b.Meta.RangeTo > 0)
            rows.Add(new("Trimmed to", Range(a), Range(b)));
        if (a.Analysis.Excluded.Ranges.Count > 0 || b.Analysis.Excluded.Ranges.Count > 0)
            rows.Add(new("Left out", LeftOut(a), LeftOut(b)));
        return rows;
    }

    public static IReadOnlyList<CompareStatRow> Stutters(RecordingAnalysis a, RecordingAnalysis b, bool showRate)
    {
        var rows = new List<CompareStatRow>
        {
            Measure("Average frame time", a.Summary.MeanMs, b.Summary.MeanMs, " ms", 1, higherIsBetter: false),
        };
        var x = a.Hitches; var y = b.Hitches;
        if (showRate) rows.Add(StutterRate(x, y));
        if (x.Count + y.Count > 0)
        {
            static double? Typical(HitchReport h) => h.Count > 0 ? StutterInsights.Median(h.All.Select(s => s.Ms)) : null;
            rows.Add(Measure("Longest stutter", CompareFrameWindow.LongestStutter(a)?.Ms, CompareFrameWindow.LongestStutter(b)?.Ms,
                             " ms", higherIsBetter: false, missing: "No stutters"));
            rows.Add(Measure("Typical stutter", Typical(x), Typical(y), " ms", higherIsBetter: false, missing: "No stutters")
                     with { Tip = "Median stutter length." });
        }
        return rows;
    }

    public static CompareStatRow StutterRate(HitchReport a, HitchReport b) =>
        Measure("Stutters per minute", a.PerMin, b.PerMin, decimals: 1, higherIsBetter: false);

    public static IReadOnlyList<CompareStatRow> DuringStutters(HitchReport a, HitchReport b)
    {
        var x = StutterInsights.Group(a.All).ToDictionary(g => g.Label, g => g.Count);
        var y = StutterInsights.Group(b.All).ToDictionary(g => g.Label, g => g.Count);
        int max = Math.Max(a.Count, b.Count);
        return x.Keys.Union(y.Keys).OrderBy(label => label == Words.GroupUnclear)
            .ThenByDescending(label => x.GetValueOrDefault(label) + y.GetValueOrDefault(label))
            .Select(label => Measure(label, x.GetValueOrDefault(label), y.GetValueOrDefault(label), scale: max)).ToList();
    }

    private static double? Average(TelemetrySummary? s, string name) => name switch
    {
        PcReadings.GraphicsUse => s?.GpuUtilPct?.Avg,
        PcReadings.ProcessorUse => s?.CpuPct?.Avg,
        PcReadings.BusiestCoreName => s?.BusiestCorePct?.Avg,
        PcReadings.VideoMemory => s?.VramUsedMb?.Avg / 1024,
        PcReadings.Ram => s?.RamUsedGb?.Avg,
        PcReadings.Temperature => s?.GpuTempC?.Avg,
        PcReadings.Power => s?.GpuPowerW?.Avg,
        PcReadings.ClockSpeed => s?.GpuCoreMhz?.Avg,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown hardware reading."),
    };

    public static IReadOnlyList<CompareStatRow> Pc(TelemetrySummary? a, TelemetrySummary? b)
    {
        var first = PcReadings.Meters(a);
        var second = PcReadings.Meters(b);
        var rows = new List<CompareStatRow>();
        // Busiest core is optional; the longer list has it in the right place.
        foreach (var meter in first.Count >= second.Count ? first : second)
        {
            string name = meter.Name;
            var x = Average(a, name); var y = Average(b, name);
            if (x is null && y is null) continue;
            bool memory = name is PcReadings.VideoMemory or PcReadings.Ram;
            double scale = name switch
            {
                PcReadings.VideoMemory => Math.Max(a?.VramTotalMb ?? 0, b?.VramTotalMb ?? 0) / 1024,
                PcReadings.Ram => Math.Max(a?.RamTotalGb ?? 0, b?.RamTotalGb ?? 0),
                _ => 100,
            };
            var row = Measure(name, x, y, memory ? " GB" : "%", memory ? 1 : 0, scale: scale > 0 ? scale : null);
            rows.Add(row with
            {
                Before = first.FirstOrDefault(r => r.Name == name)?.Value ?? PcReadings.NotRead,
                After = second.FirstOrDefault(r => r.Name == name)?.Value ?? PcReadings.NotRead,
                Tip = memory ? "Used by everything on the PC." : "Average use. Change is in percentage points.",
            });
        }
        return rows;
    }

    public static IReadOnlyList<HardwarePair> Hardware(CompareRun a, CompareRun b, TimeRange range)
    {
        var first = a.HardwareAt(range).ToDictionary(r => r.Title);
        var second = b.HardwareAt(range).ToDictionary(r => r.Title);
        var pairs = new List<HardwarePair>();
        var names = first.Count >= second.Count ? first.Keys.Union(second.Keys) : second.Keys.Union(first.Keys);
        foreach (var name in names)
        {
            var x = first.GetValueOrDefault(name); var y = second.GetValueOrDefault(name);
            var axis = (x ?? y!).Chart;
            double min = Math.Min(x?.Chart.YMin ?? axis.YMin, y?.Chart.YMin ?? axis.YMin);
            double max = Math.Max(x?.Chart.YMax ?? axis.YMax, y?.Chart.YMax ?? axis.YMax);
            HardwareRow? Align(HardwareRow? r) => r is null ? null : r with
            {
                Chart = r.Chart with { XFrom = range.From, XTo = range.To, YMin = min, YMax = max },
            };
            var metric = Measure(name, Average(a.Readings, name), Average(b.Readings, name), axis.ValueSuffix, axis.ValueFormat == "0.0" ? 1 : 0);
            pairs.Add(new(name, Align(x), Align(y), metric.Change));
        }
        return pairs;
    }

    public static IReadOnlyList<ChangeRow> Settings(IReadOnlyList<SettingLine> a, IReadOnlyList<SettingLine> b, SettingsComparison comparison)
    {
        var rows = new List<ChangeRow>();
        if (comparison.Outcome is ComparisonOutcome.DifferentGames or ComparisonOutcome.FormatsDiffer)
        {
            // Show both snapshots without suggesting similarly named settings are comparable.
            foreach (var section in SettingLines.Sections(a))
                rows.AddRange(section.Lines.Select((x, i) => new ChangeRow(i == 0 ? $"Before: {section.Title}" : null, x.Name, x.Value, "", x.AsWritten, "")));
            foreach (var section in SettingLines.Sections(b))
                rows.AddRange(section.Lines.Select((x, i) => new ChangeRow(i == 0 ? $"After: {section.Title}" : null, x.Name, "", x.Value, x.AsWritten, "")));
            return rows;
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        var first = a.ToLookup(x => x.Name, comparer);
        var second = b.ToLookup(x => x.Name, comparer);
        var changes = comparison.Changes.ToLookup(x => x.Name, comparer);
        var names = a.Concat(b).DistinctBy(x => x.Name, comparer).OrderBy(x => x.Name, comparer);
        foreach (var section in SettingLines.Sections(names))
        {
            string? heading = section.Title;
            foreach (var line in section.Lines)
            {
                var x = first[line.Name]; var y = second[line.Name];
                // Only the settings comparer knows if a missing key means added/removed, or if a file was incomplete.
                static bool Matches(IEnumerable<SettingLine> lines, string? value) =>
                    value is null ? !lines.Any() : lines.Any(l => SettingsComparer.SameValue(l.Value, value));
                var change = comparison.Outcome == ComparisonOutcome.Changed
                    ? changes[line.Name].FirstOrDefault(c => Matches(x, c.Before) && Matches(y, c.After)) : null;
                string Values(IEnumerable<SettingLine> lines) => lines.Any() ? string.Join(", ", lines.Select(l => l.Value))
                    : change is null ? PcReadings.NotRead : "Not there";
                rows.Add(new(heading, line.Name, Values(x), Values(y), x.Any(l => l.AsWritten) || y.Any(l => l.AsWritten),
                             change?.Kind.ToString() ?? ""));
                heading = null;
            }
        }
        return rows;
    }
}
