using System.Text;

namespace GameBench.Core.Solver;

/// <summary>Plain-language reading of a run: what it means and what would actually help.</summary>
public static class Advice
{
    public static string Describe(Diagnosis d) => d switch
    {
        Diagnosis.GpuBound => "GPU-bound: the graphics card is the limit.",
        Diagnosis.CpuBound => "CPU-bound: the processor (usually one main thread) is the limit; the GPU is waiting.",
        Diagnosis.Capped => "Frame-capped: V-Sync or an FPS limiter is holding the frame rate steady, so the true limit is higher than what you see.",
        Diagnosis.Stutter => "Stutter-limited: average load is low but there are hitches (shader compile, texture/asset streaming, VRAM or disk).",
        Diagnosis.Balanced => "Balanced: CPU and GPU are both close to their limit.",
        _ => "Undetermined: not enough data to say what the limit is.",
    };

    public static string Recommend(RunSummary s, Targets t, OptimizeMode mode)
    {
        var sb = new StringBuilder();
        double avg = s.EffAvg, p1 = s.EffP1;
        bool meets = avg >= t.AvgMin && p1 >= t.P1Min;
        sb.AppendLine(meets
            ? $"Meets the {Targets.Name(mode)} target (avg ≥ {t.AvgMin:0}, 1% low ≥ {t.P1Min:0})."
            : $"Below the {Targets.Name(mode)} target (avg ≥ {t.AvgMin:0}, 1% low ≥ {t.P1Min:0}).");

        switch (s.Diagnosis)
        {
            case Diagnosis.GpuBound:
                sb.AppendLine("What helps: lower resolution scale / enable upscaling (DLSS, FSR, XeSS), shadows, global illumination, reflections, volumetrics, ray tracing.");
                sb.AppendLine("What will not help: view distance, crowd/object density, CPU-heavy settings.");
                break;
            case Diagnosis.CpuBound:
                sb.AppendLine("What helps: view distance, object/crowd/foliage density, shadow distance, physics/particle CPU levels, background apps.");
                sb.AppendLine("What will not help: lowering resolution or upscaling (the GPU is already waiting). GPU-only settings (textures, resolution, AA) are effectively free to raise.");
                break;
            case Diagnosis.Capped:
                sb.AppendLine($"Potential uncapped speed ≈ {s.PotentialAvgFps:0} FPS avg / {s.PotentialP1Fps:0} FPS 1% low (from GPU Busy time). Raise or remove the cap to use it.");
                break;
            case Diagnosis.Stutter:
                sb.AppendLine("What helps: lower texture quality / streaming pool if VRAM is nearly full, play a few minutes so shaders are compiled, install the game on an SSD, close background apps.");
                break;
            case Diagnosis.Balanced:
                sb.AppendLine("Both CPU and GPU are near their limit: reduce a mix of CPU settings (view distance, density) and GPU settings (shadows, resolution scale).");
                break;
            default:
                if (!s.HasGpuBusy) sb.AppendLine("No GPU Busy data in this capture, so the bottleneck can't be classified (frame-rate numbers above are still valid).");
                break;
        }
        if (s.Hitchy && s.Diagnosis != Diagnosis.Stutter)
            sb.AppendLine($"Note: frame-time spikes present (99.9th percentile ≈ {s.P999Ms:0.0} ms vs median) — the 1% low is hurt more than the average.");
        return sb.ToString().TrimEnd();
    }
}
