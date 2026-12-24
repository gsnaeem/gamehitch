using System.Globalization;

namespace GameBench.Core.Analysis;

/// <summary>Turns the numbers into plain-language findings: what is wrong, why, and what would actually help.</summary>
public static class RecordingInsights
{
    private static string F(double v, string fmt = "0") => v.ToString(fmt, CultureInfo.InvariantCulture);

    public static RecordingAnalysis WithInsights(RecordingAnalysis a, OptimizeMode goal)
    {
        var list = new List<string>();
        var s = a.Summary; var t = Targets.For(goal, a.RefreshHz);
        double avg = s.EffAvg, p1 = s.EffP1;
        double Share(Diagnosis d) => a.TimeShare.GetValueOrDefault(d);

        // 1. verdict against the chosen goal
        bool avgOk = avg >= t.AvgMin, lowOk = p1 >= t.P1Min;
        if (avgOk && lowOk) list.Add($"✔ Meets the {Targets.Name(goal)} goal: average {F(avg)} FPS (goal ≥ {F(t.AvgMin)}), 1% low {F(p1)} (goal ≥ {F(t.P1Min)}).");
        else if (avgOk) list.Add($"✘ Average is fine ({F(avg)} FPS) but the 1% low is {F(p1)} — the goal is ≥ {F(t.P1Min)}. The stutter, not the average, is the problem (see spikes and the CPU/GPU chart).");
        else list.Add($"✘ Below the {Targets.Name(goal)} goal: average {F(avg)} FPS (goal ≥ {F(t.AvgMin)}), 1% low {F(p1)} (goal ≥ {F(t.P1Min)}).");

        // 2. what limits you, and what that implies
        var top = a.TimeShare.OrderByDescending(k => k.Value).FirstOrDefault();
        if (a.TimeShare.Count > 0 && s.HasGpuBusy)
        {
            string mix = string.Join(", ", a.TimeShare.Where(k => k.Value >= 0.05 && k.Key != Diagnosis.Undetermined).OrderByDescending(k => k.Value)
                .Select(k => $"{Name(k.Key)} {F(k.Value * 100)}%"));
            if (mix.Length > 0) list.Add($"Limited by: {mix} of the time.");
            switch (top.Key)
            {
                case Diagnosis.GpuBound when top.Value >= 0.4:
                    list.Add("GPU-bound most of the time → lowering GPU-heavy settings raises FPS: resolution scale / upscaling (DLSS, FSR, XeSS), shadows, global illumination, reflections, volumetrics, ray tracing. View distance and crowd density will not help.");
                    break;
                case Diagnosis.CpuBound when top.Value >= 0.4:
                    list.Add($"CPU-bound most of the time → lowering resolution or upscaling will not raise FPS. What helps: view distance, object/crowd/foliage density, shadow distance, physics, background apps. The GPU is only ~{F(s.GpuRatio * 100)}% busy, so GPU-only settings (resolution scale, texture quality, anti-aliasing, DLAA) are close to free to raise.");
                    break;
                case Diagnosis.Capped when top.Value >= 0.4:
                    list.Add($"A frame cap / V-Sync holds the frame rate most of the time. The GPU could do roughly {F(s.PotentialAvgFps)} FPS uncapped (from GPU Busy time) — raise or remove the cap to use it.");
                    break;
            }
        }
        else if (!s.HasGpuBusy) list.Add("No GPU Busy data in this recording, so CPU/GPU bottlenecks can't be classified (frame-rate and frame-time charts are still valid).");

        // 3. stutter
        if (a.Spikes.Length > 0)
        {
            var worst = a.Spikes.OrderByDescending(x => x.Ms).First();
            int stalls = a.Spikes.Count(x => x.Cause.StartsWith("stall")), cpu = a.Spikes.Count(x => x.Cause.StartsWith("CPU")), gpu = a.Spikes.Count(x => x.Cause.StartsWith("GPU"));
            string kind = stalls >= Math.Max(cpu, gpu) && stalls > 0 ? "mostly stalls where neither CPU nor GPU was busy — typical of shader compilation, asset streaming, a full VRAM, or a slow drive. Play the same area twice (shaders cache), close background apps, lower texture quality if VRAM is near full."
                        : cpu >= gpu && cpu > 0 ? "mostly CPU-side hitches — check background apps, CPU-heavy settings and (for some engines) garbage-collection spikes."
                        : gpu > 0 ? "mostly GPU-side hitches — a heavy effect or scene; lower the setting that costs most there." : "causes unclear.";
            list.Add($"{a.Spikes.Length} hitch(es) found; the worst was {F(worst.Ms)} ms at {Clock(worst.T)}. They are {kind}");
        }
        else list.Add("No significant frame-time spikes — frame pacing is smooth.");

        // 4. consistency
        if (s.AvgFps > 0 && s.P1Fps > 0 && s.AvgFps / s.P1Fps >= 1.6)
            list.Add($"Large gap between average ({F(s.AvgFps)}) and 1% low ({F(s.P1Fps)}): frame times are uneven even if the average looks fine.");
        if (a.OverRefreshShare >= 0.25 && a.RefreshHz >= 100)
            list.Add($"{F(a.OverRefreshShare * 100)}% of frames take longer than one refresh at {F(a.RefreshHz)} Hz — with a fixed refresh that shows as judder; G-Sync/FreeSync smooths it.");

        // 5. presentation path
        var mode = a.PresentModes.FirstOrDefault();
        if (mode.Mode is { } m && (m.Contains("Composed", StringComparison.OrdinalIgnoreCase) || m.Contains("Copy", StringComparison.OrdinalIgnoreCase)) && mode.Share > 0.6)
            list.Add($"Frames are presented as “{m}” ({F(mode.Share * 100)}%): the desktop compositor is in the path, which adds latency and can limit FPS. Fullscreen/borderless with independent flip (“Hardware: Independent Flip”) is better.");
        if (a.SyncShare > 0.9) list.Add("V-Sync is on (frame rate is locked to the refresh rate or a divisor of it): smooth but adds latency; with G-Sync/FreeSync use that instead.");
        if (a.DisplayLatencyMs > 0) list.Add($"Average display latency (CPU start → on screen): {F(a.DisplayLatencyMs, "0.0")} ms.");

        return new RecordingAnalysis
        {
            Summary = a.Summary, FromSec = a.FromSec, ToSec = a.ToSec, TotalSec = a.TotalSec, Frames = a.Frames, Timeline = a.Timeline, TimeShare = a.TimeShare,
            Spikes = a.Spikes, Histogram = a.Histogram, Percentiles = a.Percentiles, PresentModes = a.PresentModes, MedianMs = a.MedianMs, StdDevMs = a.StdDevMs,
            JitterMs = a.JitterMs, SyncShare = a.SyncShare, Over60Share = a.Over60Share, Over90Share = a.Over90Share, OverRefreshShare = a.OverRefreshShare,
            DisplayLatencyMs = a.DisplayLatencyMs, RefreshHz = a.RefreshHz, Insights = list,
        };
    }

    public static string Name(Diagnosis d) => d switch
    {
        Diagnosis.GpuBound => "GPU", Diagnosis.CpuBound => "CPU", Diagnosis.Capped => "frame cap / V-Sync", Diagnosis.Stutter => "stutter",
        Diagnosis.Balanced => "CPU+GPU balanced", _ => "unclear",
    };

    public static string Clock(double sec) => TimeSpan.FromSeconds(sec).ToString(sec >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}
