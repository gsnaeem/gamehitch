using System.Globalization;
using GameBench.Core;

namespace GameBench.Platform.Config;

/// <summary>
/// READ-ONLY reader for Battlefield 6's settings: plain "GstRender.Name value" lines. Only the graphics keys listed here are
/// looked at; key bindings, account data and HUD values are never read into anything. No published source maps the quality
/// numbers to the menu's words, so they stay the file's numbers, marked "(raw)".
/// </summary>
public static class Battlefield6Settings
{
    private enum Kind { Raw, OnOff, Fps, Hz }

    private static readonly (string Key, string Label, Kind Kind)[] Keys =
    {
        ("ResolutionScale", "Resolution scale", Kind.Raw), ("FixedResolutionScale", "Fixed resolution scale", Kind.Raw),
        ("DRSEnabled", "Dynamic resolution", Kind.OnOff), ("DRSMinimumResolutionScale", "Dynamic resolution minimum", Kind.Raw), ("DRSFrameRateTarget", "Dynamic resolution target", Kind.Fps),
        ("NvidiaUpscalingTechnique", "Upscaling (NVIDIA)", Kind.Raw), ("AMDIntelUpscalingTechnique", "Upscaling (AMD/Intel)", Kind.Raw),
        ("AMDNvidiaUpscalingQuality", "Upscaling quality (AMD/NVIDIA)", Kind.Raw), ("IntelUpscalingQuality", "Upscaling quality (Intel)", Kind.Raw),
        ("NvidiaAntiAliasing", "Anti-aliasing (NVIDIA)", Kind.Raw), ("AMDIntelAntiAliasing", "Anti-aliasing (AMD/Intel)", Kind.Raw), ("NvidiaDLSSModel", "DLSS model", Kind.Raw),
        ("FrameGeneration", "Frame generation", Kind.Raw), ("NVIDIAFrameGenerationEnabled", "Frame generation (NVIDIA)", Kind.OnOff),
        ("NVIDIADynamicFrameGenerationEnabled", "Dynamic frame generation (NVIDIA)", Kind.OnOff), ("NvidiaMultiFrameGeneration", "Multi frame generation (NVIDIA)", Kind.Raw),
        ("AMDFrameGenerationEnabled", "Frame generation (AMD)", Kind.OnOff), ("IntelFrameGenerationEnabled", "Frame generation (Intel)", Kind.OnOff),
        ("IntelMultiFrameGeneration", "Multi frame generation (Intel)", Kind.Raw),
        ("FrameRateLimiterEnable", "Frame rate limiter", Kind.OnOff), ("FrameRateLimit", "Frame rate limit value", Kind.Fps), ("FutureFrameRendering", "Future frame rendering", Kind.Raw),
        ("VSyncMode", "V-Sync", Kind.Raw), ("NvidiaLowLatency", "Low latency (NVIDIA)", Kind.Raw), ("AMDLowLatency", "Low latency (AMD)", Kind.Raw), ("IntelLowLatency", "Low latency (Intel)", Kind.Raw),
        ("OverallGraphicsQuality", "Overall graphics preset", Kind.Raw), ("PerformanceMode", "Performance mode", Kind.Raw),
        ("TextureQuality", "Texture quality", Kind.Raw), ("TextureFiltering", "Texture filtering", Kind.Raw), ("MeshQuality", "Mesh quality", Kind.Raw),
        ("LightingQuality", "Lighting quality", Kind.Raw), ("ShadowQuality", "Shadow quality", Kind.Raw), ("SunShadowQuality", "Sun shadow quality", Kind.Raw),
        ("LocalLightShadowQuality", "Local light shadow quality", Kind.Raw), ("ShadowFiltering", "Shadow filtering", Kind.Raw), ("EffectsQuality", "Effects quality", Kind.Raw),
        ("PostProcessQuality", "Post process quality", Kind.Raw), ("ReflectionQuality", "Reflection quality", Kind.Raw), ("ScreenSpaceReflections", "Screen space reflections", Kind.Raw),
        ("AmbientOcclusion", "Ambient occlusion", Kind.Raw), ("RaytracingAmbientOcclusion", "Ray traced ambient occlusion", Kind.Raw),
        ("TerrainQuality", "Terrain quality", Kind.Raw), ("UndergrowthQuality", "Undergrowth quality", Kind.Raw), ("VolumetricQuality", "Volumetric quality", Kind.Raw),
        ("ShaderQuality", "Shader quality", Kind.Raw), ("FullscreenEnabled", "Fullscreen", Kind.OnOff), ("FullscreenMode", "Fullscreen mode", Kind.Raw),
        ("ResolutionHertz", "Refresh rate", Kind.Hz), ("Dx12Enabled", "DirectX 12", Kind.OnOff),
    };

    private static readonly string[] FrameGenFlags =
        { "NVIDIAFrameGenerationEnabled", "NVIDIADynamicFrameGenerationEnabled", "AMDFrameGenerationEnabled", "IntelFrameGenerationEnabled" };

    private static readonly string[] Names = { "PROFSAVE_profile", "PROFSAVEbf6mp_profile" };

    public static bool Is(GameRecord g) =>
        g.Name.Contains("Battlefield 6", StringComparison.OrdinalIgnoreCase) || g.ExeNames.Contains("bf6.exe", StringComparer.OrdinalIgnoreCase);

    /// <summary>The Documents folder as Windows knows it (it may be redirected, e.g. to OneDrive).</summary>
    public static string DocumentsDir() => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    /// <summary>The settings files that exist, most recently written first: the game rewrites the one it is using.</summary>
    public static IReadOnlyList<string> Candidates(string documents)
    {
        var root = Path.Combine(documents, "Battlefield 6", "settings");
        return new[] { root, Path.Combine(root, "steam") }.SelectMany(d => Names.Select(n => Path.Combine(d, n)))
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).ToList();
    }

    /// <summary>The live settings, or null when no candidate holds any graphics key.</summary>
    public static SettingsSnapshot? Read(string? documents = null)
    {
        documents ??= DocumentsDir();
        foreach (var path in Candidates(documents))
        {
            Dictionary<string, string> v;
            DateTime modified;
            try { v = Values(path); modified = File.GetLastWriteTimeUtc(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (v.Count == 0) continue;

            var snap = new SettingsSnapshot
            {
                ProfileId = "battlefield-6", ProfileName = "Battlefield 6", Verified = false,
                SourceFile = "Documents\\" + Path.GetRelativePath(documents, path), SourceModifiedUtc = modified,
            };
            if (v.TryGetValue("ResolutionWidth", out var w) && v.TryGetValue("ResolutionHeight", out var h) && Number(w) is > 0 && Number(h) is > 0)
                snap.Labels["Resolution"] = $"{Format(Number(w)!.Value)}x{Format(Number(h)!.Value)}";
            foreach (var (key, label, kind) in Keys)
            {
                if (!v.TryGetValue(key, out var raw)) continue;
                var n = Number(raw);
                snap.Labels[label] = (kind, n) switch
                {
                    (Kind.OnOff, 0) => "Off",
                    (Kind.OnOff, 1) => "On",
                    (Kind.Fps, double f) => $"{Format(f)} FPS",
                    (Kind.Hz, double f) => $"{Format(f)} Hz",
                    (_, double f) => $"{Format(f)} (raw)",
                    _ => $"{raw} (raw)",
                };
            }
            if (v.TryGetValue("FrameRateLimiterEnable", out var on) && Number(on) == 1 && v.TryGetValue("FrameRateLimit", out var lim) && Number(lim) is > 0)
                snap.FrameLimitFps = Number(lim);
            var flags = FrameGenFlags.Where(v.ContainsKey).Select(k => Number(v[k])).ToList();
            if (flags.Any(f => f == 1)) snap.FrameGen = true;
            else if (flags.Count > 0 && flags.All(f => f == 0) && (!v.TryGetValue("FrameGeneration", out var fg) || Number(fg) == 0)) snap.FrameGen = false;
            return snap;
        }
        return null;
    }

    private static Dictionary<string, string> Values(string path)
    {
        var wanted = Keys.Select(k => k.Key).Append("ResolutionWidth").Append("ResolutionHeight").ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > 1 << 20) return found;                       // the real file is about 45 KB
        using var reader = new StreamReader(fs);
        const string prefix = "GstRender.";
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int space = line.IndexOf(' ');
            if (space < 0) continue;
            var key = line[prefix.Length..space];
            var value = line[(space + 1)..].Trim();
            if (wanted.Contains(key) && value.Length is > 0 and <= 32) found[key] = value;
        }
        return found;
    }

    private static double? Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    private static string Format(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}
