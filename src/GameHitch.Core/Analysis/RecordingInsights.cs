using System.Globalization;

namespace GameHitch.Core.Analysis;

/// <summary>Turns the numbers into plain-language findings: what is wrong, why, and what would actually help.</summary>
public static class RecordingInsights
{
    private static string F(double v, string fmt = "0") => v.ToString(fmt, CultureInfo.InvariantCulture);

    public static RecordingAnalysis WithInsights(RecordingAnalysis a, OptimizeMode goal)
    {
        var list = new List<string>();
        var s = a.Summary; var t = Targets.For(goal, a.RefreshHz);

        // 1. verdict against the chosen goal, on the frame rate actually delivered
        bool avgOk = s.AvgFps >= t.AvgMin, lowOk = s.P1Fps >= t.P1Min;
        if (avgOk && lowOk) list.Add($"✔ Meets the {Targets.Name(goal)} goal: average {F(s.AvgFps)} FPS (goal ≥ {F(t.AvgMin)}), 1% low {F(s.P1Fps)} (goal ≥ {F(t.P1Min)}).");
        else if (avgOk) list.Add($"✘ Average is fine ({F(s.AvgFps)} FPS) but the 1% low is {F(s.P1Fps)} — the goal is ≥ {F(t.P1Min)}. The slowest frames, not the average, are the problem (see hitches and the CPU/GPU chart).");
        else list.Add($"✘ Below the {Targets.Name(goal)} goal: average {F(s.AvgFps)} FPS (goal ≥ {F(t.AvgMin)}), 1% low {F(s.P1Fps)} (goal ≥ {F(t.P1Min)}).");

        // 2. what limited the average, and what that implies
        list.Add(LimiterText(a.Limiter));
        if (a.Limiter.Verdict == LimiterKind.Cap)
            list.Add($"Actual: {F(s.AvgFps)} FPS (capped). Potential on the GPU side: about {F(s.PotentialAvgFps)} FPS, estimated from GPU Busy time; this is not a measurement, and the CPU may not reach it.");
        list.Add(AdviceFor(a.Limiter));

        // 3. hitches
        var h = a.Hitches;
        if (h.Count > 0)
        {
            var worst = h.All.OrderByDescending(x => x.Ms).First();
            var common = h.All.GroupBy(x => x.Cause).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
            list.Add($"{h.Count} hitch(es), {F(h.PerMin, "0.0")} per minute, {F(h.MsLost)} ms lost; the worst was {F(worst.Ms)} ms at {Clock(worst.T)}. Most often measured: {common.Key} ({common.Count()} of {h.Count}). The frame data does not show why; things to check are background programs, game updates or downloads, free VRAM and the drive. The limiter advice above is about average FPS, not these.");
        }
        else list.Add("No significant frame-time spikes — frame pacing is smooth.");

        // 4. consistency
        if (s.AvgFps > 0 && s.P1Fps > 0 && s.AvgFps / s.P1Fps >= 1.6)
            list.Add($"Large gap between average ({F(s.AvgFps)}) and 1% low ({F(s.P1Fps)}): frame times are uneven even if the average looks fine.");

        // 5. presentation path
        var mode = a.PresentModes.FirstOrDefault();
        if (mode.Mode is { } m && (m.StartsWith("Composed", StringComparison.OrdinalIgnoreCase) || m.Contains("Copy", StringComparison.OrdinalIgnoreCase)) && mode.Share > 0.6)
            list.Add($"Frames are presented as “{m}” ({F(mode.Share * 100)}%): the desktop compositor is in the path, which adds latency and can limit FPS. Fullscreen/borderless with independent flip (“Hardware: Independent Flip”) is better.");
        if (a.SyncShare > 0.9) list.Add("V-Sync is on: it limits the frame rate to the refresh rate or a fraction of it when the game could run faster, and adds latency.");
        if (a.DisplayLatencyMs > 0) list.Add($"Average display latency (CPU start → on screen): {F(a.DisplayLatencyMs, "0.0")} ms.");

        // 6. what was left out
        foreach (var x in a.Excluded.Ranges) list.Add($"Excluded from the analysis: {Clock(x.From)}–{Clock(x.To)}, {x.Reason}. Trim the range to override.");
        if (a.Excluded.Note is { } note) list.Add(note);

        return a with { Insights = list };
    }

    public static string LimiterText(LimiterResult l)
    {
        string c = l.Confidence.ToString().ToLowerInvariant();
        string evidence = l.GpuBusy is double b
            ? $"GPU busy {F(b * 100)}% of frame time" + (l.GpuWait is double w ? $", GPU wait {F(w * 100)}%" : "")
            : "no GPU Busy data";
        return l.Verdict switch
        {
            LimiterKind.Gpu => $"GPU-bound (confidence: {c}): {evidence}.",
            LimiterKind.Cpu => $"Mostly CPU-bound (confidence: {c}): {evidence}, so the GPU was waiting for work.",
            LimiterKind.Cap => $"Frame cap / V-Sync limited (confidence: {c}): the frame rate is held near {F(l.CapFps ?? 0)} FPS; {evidence}.",
            LimiterKind.Mixed => $"Mixed limiter (confidence: {c}): the limit moved between CPU and GPU during the session; {evidence}.",
            _ => $"Limiter unknown: {evidence}, so CPU and GPU limits can't be told apart. Frame-rate and frame-time figures are still valid.",
        };
    }

    /// <summary>Advice about average FPS only; hitches are reported separately.</summary>
    public static string AdviceFor(LimiterResult l) => l.Verdict switch
    {
        LimiterKind.Gpu => "To raise average FPS, lower GPU-heavy settings: resolution scale / upscaling, shadows, global illumination, reflections, volumetrics, ray tracing. CPU-side settings are unlikely to change it.",
        LimiterKind.Cpu when l.Confidence == Confidence.High => "Lowering resolution or upscaling is unlikely to raise average FPS. Try view distance, object/crowd density, physics and background apps. The GPU has spare time, so GPU-only settings (resolution scale, texture quality, anti-aliasing) are close to free to raise.",
        LimiterKind.Cpu => "Try CPU-side settings first (view distance, object/crowd density, background apps). The margin is not large, so GPU settings may still matter in heavy scenes: to check, lower only the resolution scale and record again; if average FPS barely moves, the CPU side is the limit.",
        LimiterKind.Cap when l.CapAtRefresh => "The game is already at about what your screen can show, so lowering settings will not raise the frame rate. Nothing needs changing for speed.",
        LimiterKind.Cap => "To go faster, raise or remove the frame cap / V-Sync. If the current rate is what you want, nothing needs changing; lowering settings will not raise it.",
        LimiterKind.Mixed => "Neither side dominates. Change one thing at a time (first the resolution scale, then view distance or density) and record again to see which moves average FPS.",
        _ => "No advice on settings from this recording. Record again and check that GPU Busy data is captured.",
    };

    public static string Name(Diagnosis d) => d switch
    {
        Diagnosis.GpuBound => "GPU", Diagnosis.CpuBound => "CPU", Diagnosis.Capped => "frame cap / V-Sync", Diagnosis.Stutter => "stutter",
        Diagnosis.Balanced => "mixed CPU/GPU", _ => "unclear",
    };

    public static string Clock(double sec) => TimeSpan.FromSeconds(sec).ToString(sec >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}
