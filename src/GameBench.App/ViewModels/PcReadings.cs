using System.Windows;
using GameBench.Core.Summary;

namespace GameBench.App;

/// <summary>One of the four figures of "Your PC during the recording".</summary>
/// <param name="Note">A second line under the highest value; empty when there is nothing to add.</param>
/// <param name="Tip">Explains the figure on hover; null for no tooltip.</param>
public sealed record PcReading(string Name, string Value, string Highest, string Note, string? Tip);

/// <summary>A line of the graphics card table in Details.</summary>
public sealed record PcFigure(string Name, string Average, string Highest);

/// <summary>Turns the hardware readings of a recording into what the screens show. A reading that wasn't taken is left out,
/// never shown as 0.</summary>
public static class PcReadings
{
    public const string GraphicsUse = "Graphics card use", ProcessorUse = "Processor use", VideoMemory = "Video memory", Ram = "Memory";

    /// <summary>Over the same part of the recording as the FPS, worked out the same way as for summary.json.</summary>
    public static TelemetrySummary? Summarize(Analysed d) => TelemetrySummary.From(d.Telemetry, d.Analysis.Covers, d.Capture.Name);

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

    public static IReadOnlyList<PcFigure> GraphicsFigures(TelemetrySummary? t)
    {
        var list = new List<PcFigure>();
        void Add(string name, Stat? s, string unit) { if (s is not null) list.Add(new(name, $"{Words.Num(s.Avg)} {unit}", $"{Words.Num(s.Max)} {unit}")); }
        Add("Temperature", t?.GpuTempC, "°C");
        Add("Clock speed", t?.GpuCoreMhz, "MHz");
        Add("Power", t?.GpuPowerW, "W");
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
        void Add(string name, Func<TelemetrySample, double?> get, string brush, bool dashed)
        {
            var points = Line(samples, get, fps);
            if (points.Any(p => !double.IsNaN(p.Y))) series.Add(new ChartSeries(name, points, brush, 1.8, dashed));
        }
        Add(GraphicsUse, s => s.GpuUtilPct, "Gpu", false);
        Add(ProcessorUse, s => s.CpuPct, "Cpu", true);
        return series.Count == 0 ? null : new ChartData { XFrom = fps.XFrom, XTo = fps.XTo, YMax = 100, Shades = fps.Shades, Series = series, ValueSuffix = "%" };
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
            points.Add(new Point(x, values.Count > 0 ? Math.Clamp(values.Average(), 0, 100) : double.NaN));
        }
        return points;
    }
}
