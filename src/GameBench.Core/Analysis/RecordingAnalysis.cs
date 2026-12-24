using GameBench.Core.Solver;

namespace GameBench.Core.Analysis;

/// <summary>One time bucket of a recording: what the frame rate, frame time and CPU/GPU load were, and what limited it.</summary>
public sealed record TimelinePoint(double T, double AvgFps, double LowFps, double AvgMs, double MaxMs, double GpuMs, double CpuMs, Diagnosis Limit, int Frames);

/// <summary>A hitch: one frame (or a burst) much slower than its neighbours, with a guess at why.</summary>
public sealed record Spike(double T, double Ms, double GpuMs, double CpuMs, string Cause);

public sealed record HistogramData(double BinWidthMs, int[] Counts)
{
    public double Left(int i) => i * BinWidthMs;
    public double Center(int i) => (i + 0.5) * BinWidthMs;
}

/// <summary>Everything the UI shows for one recording (or one selected time range of it). Pure data; no I/O.</summary>
public sealed class RecordingAnalysis
{
    public required RunSummary Summary { get; init; }
    public double FromSec { get; init; }
    public double ToSec { get; init; }
    public double TotalSec { get; init; }
    public required IReadOnlyList<FrameRow> Frames { get; init; }                           // the analysed window (used by the raw "inspect" chart)
    public required TimelinePoint[] Timeline { get; init; }
    public required IReadOnlyDictionary<Diagnosis, double> TimeShare { get; init; }           // fraction of the window per limiting factor (sums to 1)
    public required Spike[] Spikes { get; init; }
    public required HistogramData Histogram { get; init; }
    public required (double WorstPercent, double Fps)[] Percentiles { get; init; }
    public required (string Mode, double Share)[] PresentModes { get; init; }
    public double MedianMs { get; init; }
    public double StdDevMs { get; init; }
    public double JitterMs { get; init; }                                                    // mean |frame time - previous frame time|
    public double SyncShare { get; init; }                                                   // fraction of presents with V-Sync (SyncInterval > 0)
    public double Over60Share { get; init; }
    public double Over90Share { get; init; }
    public double OverRefreshShare { get; init; }
    public double DisplayLatencyMs { get; init; }                                            // 0 when PresentMon had no value
    public double RefreshHz { get; init; }
    public required IReadOnlyList<string> Insights { get; init; }
}

public static class RecordingAnalyzer
{
    public static RecordingAnalysis Analyze(IReadOnlyList<FrameRow> all, IReadOnlyList<string> presentModes, double refreshHz,
                                            OptimizeMode goal, double fromSec = 0, double toSec = double.PositiveInfinity)
    {
        if (all.Count == 0) throw new InvalidOperationException("The recording has no frames.");
        double total = all[^1].TimeSec;
        fromSec = Math.Max(0, fromSec); toSec = Math.Min(total, toSec);
        if (toSec - fromSec < 2) { fromSec = 0; toSec = total; }                             // a degenerate range falls back to everything

        int lo = LowerBound(all, fromSec), hi = LowerBound(all, toSec);
        var win = new List<FrameRow>(Math.Max(0, hi - lo));
        for (int i = lo; i < hi; i++) if (all[i].FrameMs > 0) win.Add(all[i]);
        if (win.Count < 30) throw new InvalidOperationException($"Only {win.Count} frames in the selected range — pick a longer range.");

        var summary = FrameStats.Summarize(win, refreshHz, warmupSec: win[0].TimeSec);
        var ft = win.Select(f => f.FrameMs).ToArray();
        double median = FrameStats.Percentile(ft, 50);
        double mean = ft.Average();
        double sd = Math.Sqrt(ft.Select(x => (x - mean) * (x - mean)).Average());
        double jitter = 0; for (int i = 1; i < ft.Length; i++) jitter += Math.Abs(ft[i] - ft[i - 1]); jitter /= Math.Max(1, ft.Length - 1);

        var timeline = BuildTimeline(win, refreshHz);
        var share = new Dictionary<Diagnosis, double>();
        double dur = Math.Max(1e-9, timeline.Sum(p => p.Frames > 0 ? 1.0 : 0.0));
        foreach (var p in timeline.Where(p => p.Frames > 0)) share[p.Limit] = share.GetValueOrDefault(p.Limit) + 1.0 / dur;

        var spikes = FindSpikes(win, median);
        var modes = win.GroupBy(f => f.PresentMode).Select(g => (Name: g.Key < presentModes.Count ? presentModes[g.Key] : "unknown", Share: g.Count() / (double)win.Count))
                       .OrderByDescending(x => x.Share).ToArray();
        double dl = win.Where(f => f.DisplayLatencyMs > 0).Select(f => (double)f.DisplayLatencyMs).DefaultIfEmpty(0).Average();

        double Over(double fps) => ft.Count(x => x > 1000.0 / fps) / (double)ft.Length;
        var a = new RecordingAnalysis
        {
            Summary = summary, FromSec = win[0].TimeSec, ToSec = win[^1].TimeSec, TotalSec = total, Frames = win,
            Timeline = timeline, TimeShare = share, Spikes = spikes, Histogram = BuildHistogram(ft, median),
            Percentiles = BuildPercentiles(ft), PresentModes = modes,
            MedianMs = median, StdDevMs = sd, JitterMs = jitter,
            SyncShare = win.Count(f => f.SyncInterval > 0) / (double)win.Count,
            Over60Share = Over(60), Over90Share = Over(90), OverRefreshShare = Over(refreshHz), DisplayLatencyMs = dl, RefreshHz = refreshHz,
            Insights = Array.Empty<string>(),
        };
        return RecordingInsights.WithInsights(a, goal);
    }

    private static int LowerBound(IReadOnlyList<FrameRow> a, double t)
    {
        int lo = 0, hi = a.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (a[mid].TimeSec < t) lo = mid + 1; else hi = mid; }
        return lo;
    }

    /// <summary>Buckets of ≥ 1 s (≈ 1200 buckets max) so an hour-long recording draws instantly; each bucket is classified like a normal run.</summary>
    public static TimelinePoint[] BuildTimeline(IReadOnlyList<FrameRow> win, double hz)
    {
        double start = win[0].TimeSec, span = win[^1].TimeSec - start;
        double bin = Math.Clamp(span / 1200.0, 1.0, 10.0);
        var points = new List<TimelinePoint>();
        int i = 0;
        for (double b0 = start; i < win.Count; b0 += bin)
        {
            int s = i;
            while (i < win.Count && win[i].TimeSec < b0 + bin) i++;
            int n = i - s;
            if (n == 0) { points.Add(new TimelinePoint(b0 - start + bin / 2, 0, 0, 0, 0, 0, 0, Diagnosis.Undetermined, 0)); continue; }   // gap (loading screen / alt-tab)
            var slice = win.Skip(s).Take(n).ToList();
            double avgMs = slice.Average(f => f.FrameMs), max = slice.Max(f => f.FrameMs);
            double p99 = n >= 20 ? FrameStats.Percentile(slice.Select(f => f.FrameMs).ToArray(), 99) : avgMs;
            Diagnosis kind = Diagnosis.Undetermined;
            if (n >= 30) { try { kind = FrameStats.Summarize(slice, hz, warmupSec: slice[0].TimeSec).Diagnosis; } catch { } }
            points.Add(new TimelinePoint(b0 - start + bin / 2, 1000.0 / avgMs, 1000.0 / p99, avgMs, max, slice.Average(f => f.GpuBusyMs), slice.Average(f => f.CpuBusyMs), kind, n));
        }
        return points.ToArray();
    }

    public static HistogramData BuildHistogram(double[] ft, double median)
    {
        double upper = Math.Clamp(FrameStats.Percentile(ft, 99.9) * 1.25, Math.Max(2 * median, 4), 150);
        const int bins = 64;
        double w = upper / bins; var counts = new int[bins];
        foreach (var x in ft) counts[Math.Min(bins - 1, (int)(x / w))]++;
        return new HistogramData(w, counts);
    }

    private static readonly double[] WorstPercents = { 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100 };

    /// <summary>"The worst X % of frames run at ≤ Y FPS" — the tail is what stutter is made of.</summary>
    public static (double WorstPercent, double Fps)[] BuildPercentiles(double[] ft)
    {
        var s = ft.OrderBy(x => x).ToArray();
        return WorstPercents.Select(x =>
        {
            int idx = Math.Clamp((int)Math.Ceiling((100 - x) / 100.0 * s.Length) - 1, 0, s.Length - 1);
            return (x, 1000.0 / s[idx]);
        }).ToArray();
    }

    /// <summary>Frames far slower than the typical frame, merged when they cluster, with a guess at the cause from CPU/GPU busy time.</summary>
    public static Spike[] FindSpikes(IReadOnlyList<FrameRow> win, double median, int max = 12)
    {
        double thr = Math.Max(2.5 * median, median + 8);
        var found = new List<Spike>(); Spike? cur = null; double last = -1;
        foreach (var f in win)
        {
            if (f.FrameMs < thr) continue;
            var s = new Spike(f.TimeSec, f.FrameMs, f.GpuBusyMs, f.CpuBusyMs, Cause(f));
            if (cur is not null && f.TimeSec - last < 0.25) { if (s.Ms > cur.Ms) cur = s; }
            else { if (cur is not null) found.Add(cur); cur = s; }
            last = f.TimeSec;
        }
        if (cur is not null) found.Add(cur);
        return found.OrderByDescending(s => s.Ms).Take(max).OrderBy(s => s.T).ToArray();
    }

    private static string Cause(FrameRow f)
    {
        double g = f.GpuBusyMs / f.FrameMs, c = f.CpuBusyMs / f.FrameMs;
        if (f.GpuBusyMs <= 0.0001) return "unknown (no GPU Busy data)";
        if (g < 0.35 && c < 0.5) return "stall — neither CPU nor GPU was busy (streaming, shader compile, disk, loading)";
        if (c >= 0.8 && g < 0.6) return "CPU-side hitch (game logic, draw-call burst, garbage collection)";
        if (g >= 0.8) return "GPU-side hitch (a heavy effect or scene change)";
        return "mixed";
    }
}
