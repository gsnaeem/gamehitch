namespace GameBench.Core.Analysis;

/// <summary>A hitch: one frame (or a burst) much slower than its neighbours. <see cref="Cause"/> says what was measured
/// during the worst frame, not why it happened.</summary>
public sealed record Spike(double T, double Ms, double GpuMs, double CpuMs, string Cause);

/// <summary>Every hitch in the analysed frames. <see cref="MsLost"/> is the time slow frames took beyond the median frame.</summary>
public sealed record HitchReport(int Count, double PerMin, double MsLost, IReadOnlyList<Spike> All)
{
    /// <summary>The longest <paramref name="n"/> hitches, in time order.</summary>
    public Spike[] Worst(int n) => All.OrderByDescending(s => s.Ms).ThenBy(s => s.T).Take(n).OrderBy(s => s.T).ToArray();
}

public static class Hitches
{
    public static double Threshold(double medianMs) => Math.Max(2.5 * medianMs, medianMs + 8);

    public static HitchReport Find(IReadOnlyList<FrameRow> frames, double medianMs)
    {
        double thr = Threshold(medianMs), lost = 0, total = 0, last = -1;
        var found = new List<Spike>();
        Spike? cur = null;
        foreach (var f in frames)
        {
            total += f.FrameMs;
            if (f.FrameMs < thr) continue;
            lost += f.FrameMs - medianMs;
            var s = new Spike(f.TimeSec, f.FrameMs, f.GpuBusyMs, f.CpuBusyMs, Label(f));
            if (cur is not null && f.TimeSec - last < 0.25) { if (s.Ms > cur.Ms) cur = s; }
            else { if (cur is not null) found.Add(cur); cur = s; }
            last = f.TimeSec;
        }
        if (cur is not null) found.Add(cur);
        return new HitchReport(found.Count, total > 0 ? found.Count / (total / 60000.0) : 0, lost, found);
    }

    public static string Label(FrameRow f)
    {
        double g = f.GpuBusyMs / f.FrameMs, c = f.CpuBusyMs / f.FrameMs;
        if (f.GpuBusyMs <= 0.0001) return c >= 0.8 ? "long CPU frame (no GPU data)" : "long frame (no GPU data)";
        if (c >= 0.8) return g < 0.35 ? "GPU idle, long CPU frame" : g < 0.8 ? "GPU partly idle, long CPU frame" : "long CPU frame, GPU busy";
        if (g >= 0.8) return "GPU busy for most of the frame";
        return g < 0.35 && c < 0.5 ? "CPU and GPU both mostly idle" : "no single side busy";
    }
}
