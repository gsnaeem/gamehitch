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

/// <summary>One aligned chart row on the Hardware tab sharing a single time axis.</summary>
public sealed record HardwareRow(string Title, string Average, string Detail, ChartData Chart, bool IsFirst, bool IsLast, string Tip)
{
    public string Description => $"{Title}. Average {Average}" + (Detail.Length > 0 ? $", {Detail}" : "") + ".";
}

/// <summary>Turns the hardware readings of a recording into what the screens show. A reading that wasn't taken is left out or
/// called "Not read", never shown as 0.</summary>
public static class PcReadings
{
    public const string GraphicsUse = "Graphics card use", ProcessorUse = "Processor use", BusiestCoreName = "Busiest core";
    public const string Temperature = "Temperature", Power = "Power", ClockSpeed = "Clock speed", VideoMemory = "Video memory", Ram = "Memory";
    public const string NotRead = "Not read";

    /// <summary>Over the same part of the recording as the FPS, worked out the same way as for summary.json.</summary>
    public static TelemetrySummary? Summarize(Analysed d) => TelemetrySummary.From(d.Telemetry, d.Analysis.Covers, d.Capture.Name);

    /// <summary>Four core meters, with Busiest core directly under Processor use when it was read.</summary>
    public static IReadOnlyList<PcMeter> Meters(TelemetrySummary? t)
    {
        PcMeter Use(string name, Stat? s, string tip) => s is null ? new(name, NotRead, null, tip) : new(name, Percent(s.Avg), s.Avg / 100, $"Peak {Percent(s.Max)}. {tip}");
        PcMeter Held(string name, Stat? s, double scale, double? total)
        {
            const string tip = "Used by everything on the PC.";
            if (s is null) return new(name, NotRead, null, tip);
            double used = s.Avg / scale, all = (total ?? 0) / scale;
            return new(name, Memory(used, total / scale), all > 0 ? used / all : null, $"Peak {Gb(s.Max / scale)} GB. {tip}");
        }
        var list = new List<PcMeter>
        {
            Use(GraphicsUse, t?.GpuUtilPct, "Driver reported."),
            Use(ProcessorUse, t?.CpuPct, "All cores together."),
        };
        if (t?.BusiestCorePct is { } core)
            list.Add(Use(BusiestCoreName, core, "Single busiest core. Can limit FPS even when total use looks low."));
        list.Add(Held(VideoMemory, t?.VramUsedMb, 1024, t?.VramTotalMb));
        list.Add(Held(Ram, t?.RamUsedGb, 1, t?.RamTotalGb));
        return list;
    }

    public static string Footnote(TelemetrySummary? t) =>
        "Averages (system-wide memory). Processor use is across all cores; one busy core can still limit FPS.";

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
        Add(series, samples, fps, GraphicsUse, s => s.GpuUtilPct, "Gpu", false, 1.8);
        Add(series, samples, fps, ProcessorUse, s => s.CpuPct, "Cpu", true, 1.8);
        return series.Count == 0 ? null : Axis(fps, series, 0, 100, "%", "%");
    }

    /// <summary>The Hardware tab: up to seven aligned rows sharing one time axis, only including what was read.</summary>
    public static IReadOnlyList<HardwareRow> Rows(IReadOnlyList<TelemetrySample> samples, TelemetrySummary? t, ChartData axis)
    {
        var list = new List<(string Title, string Average, string Detail, ChartData Chart, string Tip)>();
        const string noMeasured = "Not read";

        void AddRow(string title, Func<TelemetrySample, double?> get, string brush, string avg, string detail, string tip,
                    double min, double max, string axisSuffix, string suffix, string format = "0")
        {
            var series = new List<ChartSeries>();
            Add(series, samples, axis, title, get, brush, false, 1.5);
            if (series.Count == 0) return;
            list.Add((title, avg, detail, Axis(axis, series, min, max, axisSuffix, suffix, format), tip));
        }

        double Top(Func<TelemetrySample, double?> get, double step) =>
            Math.Max(step, Math.Ceiling((samples.Max(get) ?? 0) * 1.1 / step) * step);

        // 1. Graphics card use
        AddRow(GraphicsUse, s => s.GpuUtilPct, "Gpu",
               t?.GpuUtilPct is { } gpu ? Percent(gpu.Avg) : noMeasured,
               t?.GpuUtilPct is { } gpu2 ? $"peak {Percent(gpu2.Max)}" : "",
               "Graphics card busy percentage.", 0, 100, "%", "%");

        // 2. Processor use
        AddRow(ProcessorUse, s => s.CpuPct, "Cpu",
               t?.CpuPct is { } cpu ? Percent(cpu.Avg) : noMeasured,
               t?.CpuPct is { } cpu2 ? $"peak {Percent(cpu2.Max)}" : "",
               "Processor use across all cores.", 0, 100, "%", "%");

        // 3. Temperature
        var temps = samples.Select(s => s.GpuTempC).OfType<double>().ToList();
        if (temps.Count > 0)
        {
            double tMin = Math.Max(0, Math.Floor((temps.Min() - 10) / 10) * 10);
            double tMax = Math.Max(tMin + 20, Math.Ceiling((temps.Max() + 10) / 10) * 10);
            AddRow(Temperature, s => s.GpuTempC, "Gpu",
                   t?.GpuTempC is { } temp ? $"{Words.Num(temp.Avg)} °C" : noMeasured,
                   t?.GpuTempC is { } temp2 ? $"peak {Words.Num(temp2.Max)} °C" : "",
                   "Graphics card temperature.", tMin, tMax, "°", " °C");
        }

        // 4. Power
        double? limit = samples.Max(s => s.GpuPowerLimitW);
        double powerMax = limit is double cap and > 0 ? Math.Max(cap, samples.Max(s => s.GpuPowerW) ?? 0) : Top(s => s.GpuPowerW, 50);
        string powerDetail = t?.GpuPowerW is { } pw
            ? (t.GpuPowerLimitW is double pl ? $"of {Words.Num(pl)} W" : $"peak {Words.Num(pw.Max)} W")
            : "";
        string powerTip = t?.GpuPowerW is { } pwTip ? $"Graphics card power. Peak {Words.Num(pwTip.Max)} W." : "Graphics card power.";
        AddRow(Power, s => s.GpuPowerW, "Gpu",
               t?.GpuPowerW is { } p ? $"{Words.Num(p.Avg)} W" : noMeasured,
               powerDetail, powerTip, 0, powerMax, " W", " W");

        // 5. Clock speed
        AddRow(ClockSpeed, s => s.GpuCoreMhz, "Gpu",
               t?.GpuCoreMhz is { } mhz ? $"{mhz.Avg.ToString("N0", CultureInfo.InvariantCulture)} MHz" : noMeasured,
               t?.GpuCoreMhz is { } mhz2 ? $"peak {mhz2.Max.ToString("N0", CultureInfo.InvariantCulture)} MHz" : "",
               "Graphics card clock speed.", 0, Top(s => s.GpuCoreMhz, 600), "", " MHz");

        // 6. Video memory
        double? vramInstalled = samples.Max(s => s.VramTotalMb) / 1024;
        string vramAvg = t?.VramUsedMb is { } vr ? $"{Gb(vr.Avg / 1024)} GB" : noMeasured;
        string vramDetail = t?.VramUsedMb is { } vr2
            ? (t.VramTotalMb is double vt and > 0 ? $"of {Words.Num(vt / 1024, "0.#")} GB" : $"peak {Gb(vr2.Max / 1024)} GB")
            : "";
        string vramTip = t?.VramUsedMb is { } vrTip ? $"System-wide video memory. Peak {Gb(vrTip.Max / 1024)} GB." : "System-wide video memory.";
        AddRow(VideoMemory, s => s.VramUsedMb / 1024, "Text2",
               vramAvg, vramDetail, vramTip, 0, vramInstalled is double vi and > 0 ? vi : Top(s => s.VramUsedMb / 1024, 4), " GB", " GB", "0.0");

        // 7. Memory
        double? ramInstalled = samples.Max(s => s.RamTotalMb) / 1024;
        string ramAvg = t?.RamUsedGb is { } rm ? $"{Gb(rm.Avg)} GB" : noMeasured;
        string ramDetail = t?.RamUsedGb is { } rm2
            ? (t.RamTotalGb is double rt and > 0 ? $"of {Words.Num(rt, "0.#")} GB" : $"peak {Gb(rm2.Max)} GB")
            : "";
        string ramTip = t?.RamUsedGb is { } rmTip ? $"System-wide memory. Peak {Gb(rmTip.Max)} GB." : "System-wide memory.";
        AddRow(Ram, s => s.RamUsedMb / 1024, "Text2",
               ramAvg, ramDetail, ramTip, 0, ramInstalled is double ri and > 0 ? ri : Top(s => s.RamUsedMb / 1024, 4), " GB", " GB", "0.0");

        return list.Select((r, i) => new HardwareRow(r.Title, r.Average, r.Detail, r.Chart, i == 0, i == list.Count - 1, r.Tip)).ToList();
    }

    /// <summary>Short note naming what wasn't read when a recording has telemetry samples; empty when all read or none at all.</summary>
    public static string Unread(IReadOnlyList<TelemetrySample> samples)
    {
        if (samples.Count == 0) return "";
        var missing = new List<string>();
        void Check(string name, Func<TelemetrySample, double?> get) { if (!samples.Any(s => get(s) is not null)) missing.Add(name); }
        Check("graphics card use", s => s.GpuUtilPct);
        Check("processor use", s => s.CpuPct);
        Check("temperature", s => s.GpuTempC);
        Check("power", s => s.GpuPowerW);
        Check("clock speed", s => s.GpuCoreMhz);
        Check("video memory", s => s.VramUsedMb);
        Check("memory", s => s.RamUsedMb);
        if (missing.Count == 0) return "";
        return $"Not read: {string.Join(", ", missing)}";
    }

    private static ChartData Axis(ChartData like, IReadOnlyList<ChartSeries> series, double min, double max, string axisSuffix, string suffix, string format = "0") =>
        new() { XFrom = like.XFrom, XTo = like.XTo, YMin = min, YMax = max, Shades = like.Shades, Series = series, AxisSuffix = axisSuffix, ValueSuffix = suffix, ValueFormat = format, ShowDiamonds = false };

    private static void Add(List<ChartSeries> series, IReadOnlyList<TelemetrySample> samples, ChartData axis, string name, Func<TelemetrySample, double?> get, string brush, bool dashed, double thickness)
    {
        var points = Line(samples, get, axis);
        if (points.Any(p => !double.IsNaN(p.Y))) series.Add(new ChartSeries(name, points, brush, thickness, dashed));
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
