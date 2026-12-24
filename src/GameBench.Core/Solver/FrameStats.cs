using GameBench.Core.Analysis;

namespace GameBench.Core.Solver;

/// <summary>PresentMon frames -> RunSummary + bottleneck diagnosis. Pure: no I/O.</summary>
public static class FrameStats
{
    public const double WarmupSec = 3.0;           // Tier 2 captures are user-triggered, already in-scene: short warm-up

    public static RunSummary Summarize(IReadOnlyList<FrameRow> rows, double refreshHz, double warmupSec = WarmupSec)
    {
        var f = rows.Where(r => r.TimeSec >= warmupSec && r.FrameMs > 0).ToList();
        if (f.Count < 30) throw new InvalidOperationException($"Only {f.Count} usable frames — capture too short.");

        var ft = f.Select(r => r.FrameMs).ToArray();
        var gpu = f.Select(r => r.GpuBusyMs).ToArray();
        var cpu = f.Select(r => r.CpuBusyMs).ToArray();
        bool hasGpu = gpu.Any(g => g > 0.0001);

        double mean = ft.Average();
        double gpuMean = gpu.Average(), cpuMean = cpu.Average();
        double sd = Math.Sqrt(ft.Select(x => (x - mean) * (x - mean)).Average());
        double p99 = Percentile(ft, 99), p999 = Percentile(ft, 99.9), median = Percentile(ft, 50);
        double gpuRatio = hasGpu ? gpuMean / mean : 0, cpuRatio = cpuMean / mean;
        var limiter = Limiter.Assess(f, refreshHz);
        bool capped = limiter.Verdict == LimiterKind.Cap;

        // Headroom: CPUBusy is not trusted when capped (limiter sleeps look like CPU work); without GPUBusy there is no headroom estimate.
        double[] work = f.Select(r => Math.Max(hasGpu ? r.GpuBusyMs : 0, capped ? 0 : r.CpuBusyMs)).ToArray();
        double workMean = work.Average();
        double potAvg = workMean > 0.0001 ? 1000.0 / workMean : 1000.0 / mean;
        double potP1 = Percentile(work, 99) > 0.0001 ? 1000.0 / Percentile(work, 99) : 1000.0 / p99;

        var s = new RunSummary
        {
            Frames = f.Count,
            DurationSec = f[^1].TimeSec - f[0].TimeSec,
            MeanMs = mean, GpuMs = gpuMean, CpuMs = cpuMean,
            P99Ms = p99, P999Ms = p999,
            AvgFps = 1000.0 / mean, P1Fps = 1000.0 / p99, P01Fps = 1000.0 / p999,
            GpuRatio = gpuRatio, CpuRatio = cpuRatio,
            FrameTimeCv = sd / mean,
            Hitchy = p99 > 2.0 * median,
            Capped = capped, HasGpuBusy = hasGpu,
            PotentialAvgFps = potAvg, PotentialP1Fps = potP1,
        };
        return s with { Diagnosis = limiter.Diagnosis };
    }

    /// <summary>Nearest-rank percentile (same definition as the reference simulation).</summary>
    public static double Percentile(IReadOnlyList<double> xs, double p)
    {
        var a = xs.OrderBy(x => x).ToArray();
        int i = Math.Min(a.Length - 1, (int)Math.Ceiling(p / 100.0 * a.Length) - 1);
        return a[Math.Max(0, i)];
    }
}
