using System.Globalization;
using System.Windows;
using GameBench.Core.Summary;

namespace GameBench.App;

/// <summary>One of the four figures of "Your PC during the recording".</summary>
/// <param name="Note">A second line under the highest value; empty when there is nothing to add.</param>
/// <param name="Tip">Explains the figure on hover; null for no tooltip.</param>
public sealed record PcReading(string Name, string Value, string Highest, string Note, string? Tip);

/// <summary>A meter on the Overview tab. A reading that wasn't taken says so and has no bar.</summary>
/// <param name="Share">How full the bar is, 0 to 1; null when there is nothing to draw.</param>
public sealed record PcMeter(string Name, string Value, double? Share, string Tip);

/// <summary>One small chart of the Hardware tab.</summary>
/// <param name="Summary">Averages over the measured part, written beside the title.</param>
public sealed record HardwareCard(string Title, string Summary, ChartData Chart)
{
    /// <summary>The words beside each line's key, on the chart that has two lines; empty elsewhere.</summary>
    public string GraphicsKey { get; init; } = "";
    public string ProcessorKey { get; init; } = "";
    public string Description => $"{Title} over time. {string.Join(", ", new[] { GraphicsKey, ProcessorKey, Summary }.Where(x => x.Length > 0))}.";
}

/// <summary>Turns the hardware readings of a recording into what the screens show. A reading that wasn't taken is left out or
/// called "Not read", never shown as 0.</summary>
public static class PcReadings
{
    public const string GraphicsUse = "Graphics card use", ProcessorUse = "Processor use", VideoMemory = "Video memory", Ram = "Memory";
    public const string NotRead = "Not read";

    /// <summary>Over the same part of the recording as the FPS, worked out the same way as for summary.json.</summary>
    public static TelemetrySummary? Summarize(Analysed d) => TelemetrySummary.From(d.Telemetry, d.Analysis.Covers, d.Capture.Name);

    /// <summary>All four, always, in the same order.</summary>
    public static IReadOnlyList<PcMeter> Meters(TelemetrySummary? t)
    {
        PcMeter Use(string name, Stat? s, string tip) => s is null ? new(name, NotRead, null, tip) : new(name, Percent(s.Avg), s.Avg / 100, $"Highest {Percent(s.Max)}. {tip}");
        PcMeter Held(string name, Stat? s, double scale, double? total)
        {
            const string tip = "Used by everything on the PC, not only the game.";
            if (s is null) return new(name, NotRead, null, tip);
            double used = s.Avg / scale, all = (total ?? 0) / scale;
            return new(name, Memory(used, total / scale), all > 0 ? used / all : null, $"Highest {Gb(s.Max / scale)} GB. {tip}");
        }
        return new[]
        {
            Use(GraphicsUse, t?.GpuUtilPct, "As Windows or the graphics driver reports it."),
            Use(ProcessorUse, t?.CpuPct, "All cores together."),
            Held(VideoMemory, t?.VramUsedMb, 1024, t?.VramTotalMb),
            Held(Ram, t?.RamUsedGb, 1, t?.RamTotalGb),
        };
    }

    public static string Footnote(TelemetrySummary? t) =>
        "Averages (system-wide memory). Processor use is across all cores; one busy core can still limit FPS." +
        (t?.BusiestCorePct is { } core ? $" Busiest core: {Percent(core.Avg)}." : "");

    public static string BusiestCore(TelemetrySummary? t) =>
        t?.BusiestCorePct is { } core ? Percent(core.Avg) : "";

    public static IReadOnlyList<PcReading> Readings(TelemetrySummary? t)
    {
        var list = new List<PcReading>();
        if (t is null) return list;
        if (t.GpuUtilPct is { } gpu)
            list.Add(new(GraphicsUse, Percent(gpu.Avg), $"Highest {Percent(gpu.Max)}", "",
                         "As Windows or the graphics driver reports it. \"What's holding it back\" measures something else: how much of each frame the graphics card worked."));
        if (t.CpuPct is { } cpu)
            list.Add(new(ProcessorUse, Percent(cpu.Avg), $"Highest {Percent(cpu.Max)}",
                         t.BusiestCorePct is { } core ? $"Busiest core {Percent(core.Avg)}. One busy core can hold a game back." : "", null));
        if (t.VramUsedMb is { } vram)
            list.Add(new(VideoMemory, Memory(vram.Avg / 1024, t.VramTotalMb / 1024), $"Highest {Gb(vram.Max / 1024)} GB", "",
                         "Used by everything on the PC, not only the game."));
        if (t.RamUsedGb is { } ram)
            list.Add(new(Ram, Memory(ram.Avg, t.RamTotalGb), $"Highest {Gb(ram.Max)} GB", "", "Used by everything on the PC, not only the game."));
        return list;
    }

    private static string Percent(double v) => Words.Num(v) + "%";
    private static string Gb(double v) => Words.Num(v, "0.0");
    private static string Memory(double used, double? total) => total is double t and > 0 ? $"{Gb(used)} of {Words.Num(t, "0.#")} GB" : $"{Gb(used)} GB";

    /// <summary>Graphics card and processor use over the whole recording, on the time axis of the FPS chart, with the same
    /// stretches shaded. Null when neither was read.</summary>
    public static ChartData? UseChart(IReadOnlyList<TelemetrySample> samples, ChartData fps)
    {
        var series = new List<ChartSeries>();
        Add(series, samples, fps, GraphicsUse, s => s.GpuUtilPct, "Gpu", false);
        Add(series, samples, fps, ProcessorUse, s => s.CpuPct, "Cpu", true);
        return series.Count == 0 ? null : Axis(fps, series, 0, 100, "%", "%");
    }

    /// <summary>The Hardware tab: a chart for each thing that was read, and no others.</summary>
    public static IReadOnlyList<HardwareCard> Cards(IReadOnlyList<TelemetrySample> samples, TelemetrySummary? t, ChartData axis)
    {
        var cards = new List<HardwareCard>();
        const string outside = "Not read in the measured part";
        if (UseChart(samples, axis) is { } use)
        {
            string Key(string series, string name, Stat? stat) =>
                use.Series.All(s => s.Name != series) ? "" : stat is null ? $"{name}, not read in the measured part" : $"{name} {Percent(stat.Avg)}";
            cards.Add(new("Use", "", use) { GraphicsKey = Key(GraphicsUse, "Graphics card", t?.GpuUtilPct), ProcessorKey = Key(ProcessorUse, "Processor", t?.CpuPct) });
        }
        void Card(string title, Func<TelemetrySample, double?> get, string brush, string? summary, double min, double max, string axisSuffix, string suffix, string format = "0")
        {
            var series = new List<ChartSeries>();
            Add(series, samples, axis, title, get, brush, false);
            if (series.Count > 0) cards.Add(new(title, summary ?? outside, Axis(axis, series, min, max, axisSuffix, suffix, format)));
        }
        double Top(Func<TelemetrySample, double?> get, double step) => Math.Max(step, Math.Ceiling((samples.Max(get) ?? 0) * 1.1 / step) * step);

        var temps = samples.Select(s => s.GpuTempC).OfType<double>().ToList();
        if (temps.Count > 0)
            Card("Graphics card temperature", s => s.GpuTempC, "Gpu",
                 t?.GpuTempC is { } temp ? $"Average {Words.Num(temp.Avg)} °C, highest {Words.Num(temp.Max)} °C" : null,
                 Math.Max(0, Math.Floor((temps.Min() - 10) / 10) * 10), Math.Ceiling((temps.Max() + 10) / 10) * 10, "°", " °C");
        Card("Graphics card clock speed", s => s.GpuCoreMhz, "Gpu",
             t?.GpuCoreMhz is { } mhz ? $"Average {mhz.Avg.ToString("N0", CultureInfo.InvariantCulture)} MHz" : null,
             0, Top(s => s.GpuCoreMhz, 600), "", " MHz");
        double? limit = samples.Max(s => s.GpuPowerLimitW);
        Card("Graphics card power", s => s.GpuPowerW, "Gpu",
             t?.GpuPowerW is { } watts ? $"Average {Words.Num(watts.Avg)} W" + (t.GpuPowerLimitW is double l ? $" of {Words.Num(l)} W limit" : "") : null,
             0, limit is double cap and > 0 ? Math.Max(cap, samples.Max(s => s.GpuPowerW) ?? 0) : Top(s => s.GpuPowerW, 50), " W", " W");
        void MemoryCard(string title, Func<TelemetrySample, double?> get, Stat? stat, double scale, double? total, double? installed)
        {
            string? summary = stat is null ? null : $"{Memory(stat.Avg / scale, total / scale)}, highest {Gb(stat.Max / scale)} GB";
            double max = installed is double i and > 0 ? i : Top(get, 4);
            Card(title, get, "Text2", summary, 0, max, " GB", " GB", "0.0");
        }
        MemoryCard(VideoMemory, s => s.VramUsedMb / 1024, t?.VramUsedMb, 1024, t?.VramTotalMb, samples.Max(s => s.VramTotalMb) / 1024);
        MemoryCard(Ram, s => s.RamUsedMb / 1024, t?.RamUsedGb, 1, t?.RamTotalGb, samples.Max(s => s.RamTotalMb) / 1024);
        return cards;
    }

    /// <summary>One sentence naming what this recording has no readings of; empty when it has everything.</summary>
    public static string Unread(IReadOnlyList<TelemetrySample> samples)
    {
        var missing = new List<string>();
        void Check(string name, Func<TelemetrySample, double?> get) { if (!samples.Any(s => get(s) is not null)) missing.Add(name); }
        Check("graphics card use", s => s.GpuUtilPct);
        Check("processor use", s => s.CpuPct);
        Check("graphics card temperature", s => s.GpuTempC);
        Check("graphics card clock speed", s => s.GpuCoreMhz);
        Check("graphics card power", s => s.GpuPowerW);
        Check("video memory", s => s.VramUsedMb);
        Check("memory", s => s.RamUsedMb);
        if (missing.Count == 0) return "";
        var list = missing.Count == 1 ? missing[0] : string.Join(", ", missing.Take(missing.Count - 1)) + " and " + missing[^1];
        return $"Not read in this recording: {list}.";
    }

    private static ChartData Axis(ChartData like, IReadOnlyList<ChartSeries> series, double min, double max, string axisSuffix, string suffix, string format = "0") =>
        new() { XFrom = like.XFrom, XTo = like.XTo, YMin = min, YMax = max, Shades = like.Shades, Series = series, AxisSuffix = axisSuffix, ValueSuffix = suffix, ValueFormat = format };

    private static void Add(List<ChartSeries> series, IReadOnlyList<TelemetrySample> samples, ChartData axis, string name, Func<TelemetrySample, double?> get, string brush, bool dashed)
    {
        var points = Line(samples, get, axis);
        if (points.Any(p => !double.IsNaN(p.Y))) series.Add(new ChartSeries(name, points, brush, 1.8, dashed));
    }

    /// <summary>At most 600 points, each the average of its slice of time, so two hours draw as fast as two minutes.
    /// The line breaks where nothing was read and across left out stretches.</summary>
    private static List<Point> Line(IReadOnlyList<TelemetrySample> samples, Func<TelemetrySample, double?> get, ChartData axis)
    {
        const int slices = 600;
        double width = Math.Max(1, (axis.XTo - axis.XFrom) / slices);
        var points = new List<Point>();
        var shades = axis.Shades;
        foreach (var slice in samples.Where(s => s.T >= axis.XFrom && s.T <= axis.XTo).GroupBy(s => (int)((s.T - axis.XFrom) / width)).OrderBy(g => g.Key))
        {
            var kept = slice.Where(s => !shades.Any(h => s.T > h.From && s.T < h.To)).ToList();
            var values = kept.Select(get).OfType<double>().ToList();
            double x = values.Count > 0 ? kept.Average(s => s.T) : slice.Average(s => s.T);
            // readings come about once a second: a longer hole is a gap, not a straight line
            if (points.Count > 0 && x - points[^1].X > Math.Max(5, 2.5 * width)) points.Add(new Point((x + points[^1].X) / 2, double.NaN));
            points.Add(new Point(x, values.Count > 0 ? Math.Max(0, values.Average()) : double.NaN));
        }
        return points;
    }
}
