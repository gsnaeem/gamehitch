using System.Globalization;
using System.Text;

namespace GameBench.Core.Summary;

/// <summary>One reading, about once a second while recording. Anything not read is null (or empty), never 0.</summary>
public sealed record TelemetrySample
{
    /// <summary>Seconds since the recording started.</summary>
    public double T { get; init; }
    public double? GpuTempC { get; init; }
    public double? GpuCoreMhz { get; init; }
    public double? GpuMemMhz { get; init; }
    public double? GpuUtilPct { get; init; }
    public double? GpuPowerW { get; init; }
    public double? GpuPowerLimitW { get; init; }
    /// <summary>Why the GPU said its clocks were held back (names from <see cref="TelemetryCsv.Reasons"/>); null if it can't say.</summary>
    public IReadOnlyList<string>? Throttle { get; init; }
    public double? VramUsedMb { get; init; }
    public double? VramTotalMb { get; init; }
    public double? CpuPct { get; init; }
    public double? BusiestCorePct { get; init; }
    public IReadOnlyList<double>? CorePct { get; init; }
    public double? RamUsedMb { get; init; }
    public double? RamTotalMb { get; init; }
    /// <summary>Busiest programs by name, percent of the whole CPU.</summary>
    public IReadOnlyList<(string Name, double Pct)> Processes { get; init; } = Array.Empty<(string, double)>();
}

/// <summary>telemetry.csv: written row by row while recording, so a crash keeps what was measured.</summary>
public static class TelemetryCsv
{
    public const string Header = "t,gpu_temp_c,gpu_core_mhz,gpu_mem_mhz,gpu_util_pct,gpu_power_w,gpu_power_limit_w,gpu_throttle,vram_used_mb,vram_total_mb,cpu_pct,busiest_core_pct,core_pct,ram_used_mb,ram_total_mb,top_processes";

    /// <summary>NVML clocks throttle reason bits (nvml.h).</summary>
    public static readonly (ulong Bit, string Name)[] Reasons =
    {
        (0x1, "idle"), (0x2, "app_clocks"), (0x4, "power_limit"), (0x8, "hw_slowdown"), (0x10, "sync_boost"),
        (0x20, "sw_thermal"), (0x40, "hw_thermal"), (0x80, "hw_power_brake"), (0x100, "display_clock"),
    };

    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Row(TelemetrySample s)
    {
        static string N(double? v, string format = "0.#") => v is double d && double.IsFinite(d) ? d.ToString(format, C) : "";
        return string.Join(',',
            N(s.T), N(s.GpuTempC), N(s.GpuCoreMhz), N(s.GpuMemMhz), N(s.GpuUtilPct), N(s.GpuPowerW), N(s.GpuPowerLimitW),
            s.Throttle is null ? "" : s.Throttle.Count == 0 ? "none" : string.Join('|', s.Throttle),
            N(s.VramUsedMb, "0"), N(s.VramTotalMb, "0"), N(s.CpuPct), N(s.BusiestCorePct),
            s.CorePct is null ? "" : string.Join(';', s.CorePct.Select(v => N(v, "0"))),
            N(s.RamUsedMb, "0"), N(s.RamTotalMb, "0"),
            string.Join(';', s.Processes.Select(p => $"{Clean(p.Name)}:{N(p.Pct)}")));
    }

    /// <summary>A process name can contain anything a file name can: keep the separators ours.</summary>
    public static string Clean(string name) => new(name.Select(ch => ch is ',' or ';' or ':' or '|' or '"' || char.IsControl(ch) ? '_' : ch).Take(60).ToArray());

    /// <summary>Damaged or cut-off rows are skipped.</summary>
    public static List<TelemetrySample> Parse(IEnumerable<string> lines)
    {
        var list = new List<TelemetrySample>();
        foreach (var line in lines)
        {
            var f = line.Split(',');
            if (f.Length != 16 || !double.TryParse(f[0], NumberStyles.Float, C, out var t)) continue;
            double? N(int i) => double.TryParse(f[i], NumberStyles.Float, C, out var v) && double.IsFinite(v) ? v : null;
            var procs = new List<(string, double)>();
            foreach (var part in f[15].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int at = part.LastIndexOf(':');
                if (at > 0 && double.TryParse(part[(at + 1)..], NumberStyles.Float, C, out var pct)) procs.Add((part[..at], pct));
            }
            var cores = f[12].Split(';', StringSplitOptions.RemoveEmptyEntries)
                             .Select(x => double.TryParse(x, NumberStyles.Float, C, out var v) ? v : (double?)null).OfType<double>().ToList();
            list.Add(new TelemetrySample
            {
                CorePct = cores.Count > 0 ? cores : null,
                T = t, GpuTempC = N(1), GpuCoreMhz = N(2), GpuMemMhz = N(3), GpuUtilPct = N(4), GpuPowerW = N(5), GpuPowerLimitW = N(6),
                Throttle = f[7].Length == 0 ? null : f[7] == "none" ? Array.Empty<string>() : f[7].Split('|'),
                VramUsedMb = N(8), VramTotalMb = N(9), CpuPct = N(10), BusiestCorePct = N(11),
                RamUsedMb = N(13), RamTotalMb = N(14), Processes = procs,
            });
        }
        return list;
    }
}

public sealed record Stat(double Min, double Avg, double Max);
public sealed record BackgroundSummary(string Name, double AvgPct, double MaxPct);

/// <summary>summary.json "telemetry": min/avg/max over the analysed part of the recording.</summary>
public sealed record TelemetrySummary
{
    public int Samples { get; init; }
    public Stat? GpuTempC { get; init; }
    public Stat? GpuCoreMhz { get; init; }
    public Stat? GpuMemMhz { get; init; }
    public Stat? GpuUtilPct { get; init; }
    public Stat? GpuPowerW { get; init; }
    public double? GpuPowerLimitW { get; init; }
    /// <summary>Percent of samples in which the GPU gave each reason.</summary>
    public IReadOnlyDictionary<string, double>? GpuThrottlePct { get; init; }
    public Stat? VramUsedMb { get; init; }
    public double? VramTotalMb { get; init; }
    public Stat? CpuPct { get; init; }
    public Stat? BusiestCorePct { get; init; }
    public Stat? RamUsedGb { get; init; }
    public double? RamTotalGb { get; init; }
    public IReadOnlyList<BackgroundSummary> Background { get; init; } = Array.Empty<BackgroundSummary>();

    /// <param name="include">Which seconds count (the analysed, not excluded, part).</param>
    /// <param name="game">The recorded program: it is not "background".</param>
    public static TelemetrySummary? From(IReadOnlyList<TelemetrySample> all, Func<double, bool> include, string game)
    {
        var s = all.Where(x => include(x.T)).ToList();
        if (s.Count == 0) return null;
        static double R(double v) => Math.Round(v, 1);
        Stat? Of(Func<TelemetrySample, double?> get, double scale = 1)
        {
            var v = s.Select(get).Where(x => x is not null).Select(x => x!.Value * scale).ToList();
            return v.Count == 0 ? null : new Stat(R(v.Min()), R(v.Average()), R(v.Max()));
        }
        var limited = s.Where(x => x.Throttle is not null).ToList();
        var throttle = limited.Count == 0 ? null : limited.SelectMany(x => x.Throttle!.Distinct()).GroupBy(r => r)
            .ToDictionary(g => g.Key, g => R(100.0 * g.Count() / limited.Count));
        var background = s.SelectMany(x => x.Processes)
            .Where(p => !string.Equals(p.Name, TelemetryCsv.Clean(game), StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new BackgroundSummary(g.Key, R(g.Sum(p => p.Pct) / s.Count), R(g.Max(p => p.Pct))))
            .Where(b => b.AvgPct >= 0.5 || b.MaxPct >= 5)
            .OrderByDescending(b => b.AvgPct).ThenBy(b => b.Name, StringComparer.Ordinal).Take(5).ToList();
        return new TelemetrySummary
        {
            Samples = s.Count,
            GpuTempC = Of(x => x.GpuTempC), GpuCoreMhz = Of(x => x.GpuCoreMhz), GpuMemMhz = Of(x => x.GpuMemMhz),
            GpuUtilPct = Of(x => x.GpuUtilPct), GpuPowerW = Of(x => x.GpuPowerW), GpuPowerLimitW = Of(x => x.GpuPowerLimitW)?.Max,
            GpuThrottlePct = throttle,
            VramUsedMb = Of(x => x.VramUsedMb), VramTotalMb = Of(x => x.VramTotalMb)?.Max,
            CpuPct = Of(x => x.CpuPct), BusiestCorePct = Of(x => x.BusiestCorePct),
            RamUsedGb = Of(x => x.RamUsedMb, 1.0 / 1024), RamTotalGb = Of(x => x.RamTotalMb, 1.0 / 1024)?.Max,
            Background = background,
        };
    }

    /// <summary>What the readings show on their own. None of these says what caused anything.</summary>
    public IReadOnlyList<string> Conclusions()
    {
        var list = new List<string>();
        static string N(double v) => v.ToString("0", CultureInfo.InvariantCulture);
        double Share(string reason) => GpuThrottlePct?.GetValueOrDefault(reason) ?? 0;
        if (VramUsedMb is not null && VramTotalMb is > 0 && VramUsedMb.Max / VramTotalMb.Value >= 0.9)
            list.Add($"Graphics memory was up to {N(100 * VramUsedMb.Max / VramTotalMb.Value)}% full (all programs together).");
        if (Share("power_limit") >= 20) list.Add($"The GPU reported it was held at its power limit {N(Share("power_limit"))}% of the time.");
        double thermal = Math.Max(Share("sw_thermal"), Share("hw_thermal"));
        if (thermal >= 5) list.Add($"The GPU reported thermal throttling {N(thermal)}% of the time.");
        double slow = Math.Max(Share("hw_slowdown"), Share("hw_power_brake"));
        if (slow >= 5 && thermal < 5) list.Add($"The GPU reported a hardware slowdown {N(slow)}% of the time.");
        if (BusiestCorePct is { Avg: >= 90 }) list.Add($"The busiest CPU core averaged {N(BusiestCorePct.Avg)}% (all cores together {N(CpuPct?.Avg ?? 0)}%).");
        if (RamUsedGb is not null && RamTotalGb is > 0 && RamUsedGb.Max / RamTotalGb.Value >= 0.9)
            list.Add($"RAM was up to {N(100 * RamUsedGb.Max / RamTotalGb.Value)}% in use.");
        foreach (var b in Background.Where(b => b.AvgPct >= 5).Take(3))
            list.Add($"Background program {b.Name} averaged {N(b.AvgPct)}% of the whole CPU (peak {N(b.MaxPct)}%).");
        return list;
    }

    /// <summary>The headline readings on two short lines.</summary>
    public IReadOnlyList<string> Figures()
    {
        static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        var gpu = new List<string>(); var rest = new List<string>();
        if (GpuTempC is not null) gpu.Add($"{N(GpuTempC.Avg)} °C (max {N(GpuTempC.Max)})");
        if (GpuCoreMhz is not null) gpu.Add($"core {N(GpuCoreMhz.Avg)} MHz");
        if (GpuUtilPct is not null) gpu.Add($"usage {N(GpuUtilPct.Avg)}%");
        if (GpuPowerW is not null) gpu.Add($"{N(GpuPowerW.Avg)} W" + (GpuPowerLimitW is double p ? $" of {N(p)} W limit" : ""));
        if (VramUsedMb is not null) gpu.Add($"memory peak {N(VramUsedMb.Max)}" + (VramTotalMb is double v ? $" of {N(v)}" : "") + " MB");
        if (CpuPct is not null) rest.Add($"CPU {N(CpuPct.Avg)}% (max {N(CpuPct.Max)})");
        if (BusiestCorePct is not null) rest.Add($"busiest core {N(BusiestCorePct.Avg)}%");
        if (RamUsedGb is not null) rest.Add($"RAM peak {N(RamUsedGb.Max)}" + (RamTotalGb is double r ? $" of {N(r)}" : "") + " GB");
        if (Background.Count > 0) rest.Add("busiest background: " + string.Join(", ", Background.Take(3).Select(b => $"{b.Name} {N(b.AvgPct)}%")));
        var lines = new List<string>();
        if (gpu.Count > 0) lines.Add("GPU: " + string.Join(", ", gpu));
        if (rest.Count > 0) lines.Add(string.Join(", ", rest));
        return lines;
    }
}
