using GameHitch.Core.Solver;

namespace GameHitch.Core.Analysis;

public enum LimiterKind { Gpu, Cpu, Cap, Mixed, Unknown }

public enum Confidence { Low, Medium, High }

/// <summary>Fraction of analysed time per per-second classification (sums to 1 when there is data).</summary>
public sealed record LimiterShares(double Gpu, double Cpu, double Capped, double Unclear);

/// <summary>What limited the average frame rate, how sure we are, and the numbers behind it. Shares of frame time are 0..1.</summary>
public sealed record LimiterResult(LimiterKind Verdict, Confidence Confidence, double? GpuBusy, double? GpuWait, double CpuBusy,
                                   LimiterShares Shares, bool VSync, double? CapFps)
{
    /// <summary>The screen's refresh rate; 0 when not known.</summary>
    public double RefreshHz { get; init; }

    /// <summary>A limit at (or just under) the refresh rate: the screen could not show more anyway.</summary>
    public bool CapAtRefresh => Verdict == LimiterKind.Cap && Limiter.NearRefresh(CapFps, RefreshHz);

    public Diagnosis Diagnosis => Verdict switch
    {
        LimiterKind.Gpu => Diagnosis.GpuBound, LimiterKind.Cpu => Diagnosis.CpuBound, LimiterKind.Cap => Diagnosis.Capped,
        LimiterKind.Mixed => Diagnosis.Balanced, _ => Diagnosis.Undetermined,
    };
}

/// <summary>
/// Decides the limiter from how much of each frame the GPU worked (GPUBusy / FrameTime). CPUBusy is reported but never
/// used: it is the time the game's CPU side spent on the frame including waits inside the game, and sits near 95 % even
/// in GPU-bound play, so it is not CPU load. GPUWait is reported as supporting evidence only, because it counts idle gaps
/// inside a frame's GPU work, not the time before that work starts.
/// </summary>
public static class Limiter
{
    // A GPU that is the bottleneck is busy nearly all of every frame; a few percent of gaps between submissions is normal,
    // so >= 95 % (at most ~5 % idle) is high confidence. Below 90 % the GPU is idle for a tenth of each frame or more, which
    // means work is reaching it late: the CPU side is the likely limit. The band either side of 90 % is narrow and the
    // measurement is not exact, so confidence falls towards it: >= 25 % idle is high, 15-25 % medium, 10-15 % low.
    public const double GpuHigh = 0.95, GpuMedium = 0.92, GpuBound = 0.90, CpuMedium = 0.85, CpuHigh = 0.75;

    private static readonly double[] CommonCaps = { 30, 40, 45, 48, 50, 60, 72, 75, 90, 100, 120, 141, 144, 160, 165, 180, 200, 240 };

    // A limiter that some frames miss leaves a one-sided shape: a hard floor of frame time with many frames piled on it,
    // hardly any faster, and a slower tail. The pile alone proves nothing, so the game's CPU side must also have spent
    // time waiting (CPUWait) on most of those frames while the graphics card had time to spare. Processor-limited play
    // hardly waits at all. A GPU-limited game waits too, which is why GPU busy decides first.
    private const double PileBelow = 0.97, PileAbove = 1.06, PileShare = 0.5, FasterShare = 0.05, WaitedMs = 0.5, WaitShare = 0.5;

    /// <summary>A limit this close under the refresh rate (158 on 165 Hz) counts as being at it.</summary>
    public static bool NearRefresh(double? fps, double refreshHz) => fps is double f && refreshHz > 0 && f >= 0.95 * refreshHz && f <= 1.03 * refreshHz;

    public static LimiterResult Assess(IReadOnlyList<FrameRow> frames, double refreshHz)
    {
        double total = 0, gpu = 0, cpu = 0, wait = 0, waitTotal = 0;
        int sync = 0;
        bool hasGpu = false;
        foreach (var f in frames)
        {
            total += f.FrameMs; gpu += f.GpuBusyMs; cpu += f.CpuBusyMs;
            if (f.GpuWaitMs >= 0) { wait += f.GpuWaitMs; waitTotal += f.FrameMs; }
            if (f.GpuBusyMs > 0.0001) hasGpu = true;
            if (f.SyncInterval > 0) sync++;
        }
        if (total <= 0) return new LimiterResult(LimiterKind.Unknown, Confidence.Low, null, null, 0, new(0, 0, 0, 1), false, null);
        bool vsync = sync >= 0.9 * frames.Count;

        // one-second windows: a session that changes its limiter must not be judged by its average alone
        double wGpu = 0, wCpu = 0, wCap = 0, wUnclear = 0, freeGpu = 0, freeTotal = 0;
        var capMedians = new List<double>();
        int capFrames = 0, capMissed = 0, freeKnownWait = 0, freeWaited = 0;
        var window = new List<FrameRow>();
        double windowMs = 0;
        void Flush()
        {
            if (window.Count < 10) wUnclear += windowMs;
            else
            {
                double busy = 0; foreach (var f in window) busy += f.GpuBusyMs;
                double share = busy / windowMs;
                if (IsCapped(window, share, hasGpu, refreshHz, out double median))
                {
                    wCap += windowMs; capMedians.Add(median);
                    capFrames += window.Count;
                    foreach (var f in window) if (f.FrameMs > PileAbove * median) capMissed++;
                }
                else
                {
                    if (!hasGpu) wUnclear += windowMs;
                    else if (share >= GpuBound) wGpu += windowMs;
                    else wCpu += windowMs;
                    freeGpu += busy; freeTotal += windowMs;
                    foreach (var f in window)
                        if (f.CpuWaitMs >= 0) { freeKnownWait++; if (f.CpuWaitMs > WaitedMs) freeWaited++; }
                }
            }
            window.Clear(); windowMs = 0;
        }
        foreach (var f in frames)
        {
            window.Add(f); windowMs += f.FrameMs;
            if (windowMs >= 1000) Flush();
        }
        if (window.Count > 0) Flush();

        double classified = wGpu + wCpu + wCap;
        var shares = new LimiterShares(wGpu / total, wCpu / total, wCap / total, wUnclear / total);
        double? busyShare = hasGpu ? Math.Min(1, gpu / total) : null;
        double? waitShare = hasGpu && waitTotal > 0 ? Math.Min(1, wait / waitTotal) : null;
        double cpuShare = Math.Min(1, cpu / total);
        LimiterResult Result(LimiterKind k, Confidence c, double? capFps = null) => new(k, c, busyShare, waitShare, cpuShare, shares, vsync, capFps) { RefreshHz = refreshHz };

        if (classified <= 0) return Result(LimiterKind.Unknown, Confidence.Low);
        double capShare = wCap / classified;
        if (capShare >= 0.5)
        {
            capMedians.Sort();
            double fps = 1000.0 / capMedians[capMedians.Count / 2];
            // a limit that a fifth of the frames missed held the pace, but not on its own
            bool mostlyHeld = capMissed <= 0.2 * capFrames;
            var sure = !hasGpu ? Confidence.Low : capShare >= 0.8 && mostlyHeld ? Confidence.High : Confidence.Medium;
            return Result(LimiterKind.Cap, sure, fps);
        }
        if (!hasGpu || freeTotal <= 0) return Result(LimiterKind.Unknown, Confidence.Low);

        double b = freeGpu / freeTotal;                  // capped stretches say nothing about the CPU/GPU limit
        var kind = b >= GpuBound ? LimiterKind.Gpu : LimiterKind.Cpu;
        var conf = kind == LimiterKind.Gpu
            ? b >= GpuHigh ? Confidence.High : b >= GpuMedium ? Confidence.Medium : Confidence.Low
            : b < CpuHigh ? Confidence.High : b < CpuMedium ? Confidence.Medium : Confidence.Low;
        double agree = (kind == LimiterKind.Gpu ? wGpu : wCpu) / Math.Max(1e-9, wGpu + wCpu);
        if (agree < 0.6) return Result(LimiterKind.Mixed, Confidence.Low);
        if ((agree < 0.75 || capShare >= 0.2) && conf > Confidence.Low) conf--;
        // partly held at a limit, or a CPU side that mostly waited, is not the clear processor limit that "high" means
        if (capShare >= 0.35) conf = Confidence.Low;
        if (kind == LimiterKind.Cpu && conf == Confidence.High && freeKnownWait > 0 && freeWaited >= WaitShare * freeKnownWait) conf = Confidence.Medium;
        return Result(kind, conf);
    }

    /// <summary>A stretch is capped when the GPU is not flat out and the frame rate is pinned: to a refresh divisor with
    /// V-Sync, to a common limiter value, so tightly that only a limiter does it, or against a floor the CPU side waits at
    /// (see <see cref="PiledAgainstFloor"/>).</summary>
    private static bool IsCapped(List<FrameRow> w, double busyShare, bool hasGpu, double hz, out double median)
    {
        var ft = new double[w.Count];
        int sync = 0;
        for (int i = 0; i < w.Count; i++) { ft[i] = w[i].FrameMs; if (w[i].SyncInterval > 0) sync++; }
        Array.Sort(ft);
        double m = median = ft[ft.Length / 2];
        double spread = (ft[(int)(0.9 * (ft.Length - 1))] - ft[(int)(0.1 * (ft.Length - 1))]) / m;
        bool vsync = sync >= 0.9 * w.Count;
        bool Near(double fps, double tolerance) => fps > 0 && Math.Abs(m - 1000.0 / fps) / m < tolerance;

        if (hasGpu && busyShare >= 0.97) return false;
        if (vsync && spread <= 0.10 && (Near(hz, 0.03) || Near(hz / 2, 0.03) || Near(hz / 3, 0.03) || Near(hz / 4, 0.03))) return true;
        if (hasGpu && busyShare >= GpuBound) return false;
        if (hasGpu && busyShare < CpuMedium && PiledAgainstFloor(w, ft)) return true;
        if (spread <= 0.02) return true;
        if (spread > 0.06) return false;
        return vsync || CommonCaps.Any(c => Near(c, 0.015)) || Near(hz, 0.015) || Near(hz - 3, 0.015);
    }

    /// <param name="sorted">The stretch's frame times, ascending.</param>
    private static bool PiledAgainstFloor(List<FrameRow> w, double[] sorted)
    {
        double floor = sorted[(int)(0.1 * (sorted.Length - 1))];
        int faster = 0, piled = 0, waited = 0, known = 0;
        foreach (var f in w)
        {
            if (f.CpuWaitMs >= 0) known++;
            if (f.FrameMs < PileBelow * floor) faster++;
            else if (f.FrameMs <= PileAbove * floor) { piled++; if (f.CpuWaitMs > WaitedMs) waited++; }
        }
        return known >= 0.9 * w.Count && faster <= FasterShare * w.Count && piled >= PileShare * w.Count && waited >= WaitShare * piled;
    }
}
