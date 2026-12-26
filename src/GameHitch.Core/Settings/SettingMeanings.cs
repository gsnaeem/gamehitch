using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameHitch.Core.Settings;

public enum SettingGroup
{
    Display, Upscaling, FrameRate, RayTracing, Preset, Shadows, Lighting, TexturesAndDetail, Effects, Latency, OtherGraphics,
}

public sealed record DescribedSetting(string Name, string Value, SettingGroup Group, bool IsRaw);

/// <summary>
/// Friendly names for keys whose meaning is documented, and tidied raw names for everything else. The data below is plain
/// JSON so a meaning can be added without touching the code; add one only with a source for it.
/// </summary>
public static partial class SettingMeanings
{
    private sealed record Meaning(string Engine, string? Section, string Key, string Name, SettingGroup Group,
        Dictionary<string, string>? Values, string? Suffix, string Source);

    // Sources:
    //  ue-scalability: dev.epicgames.com/documentation/en-us/unreal-engine/scalability-reference-for-unreal-engine
    //    (the sg.* groups, levels 0 = Low to 3 = Epic; other levels are shown raw)
    //  ue-gus: dev.epicgames.com/documentation/unreal-engine/API/Runtime/Engine/UGameUserSettings and the EWindowMode enum
    //  udk: docs.unrealengine.com/udk/Three/SystemSettings.html
    private const string Data = """
    [
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.ResolutionQuality","name":"Resolution scale","group":"Upscaling","suffix":"%","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.ViewDistanceQuality","name":"View distance","group":"TexturesAndDetail","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.AntiAliasingQuality","name":"Anti-aliasing","group":"Effects","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.ShadowQuality","name":"Shadows","group":"Shadows","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.GlobalIlluminationQuality","name":"Global illumination","group":"Lighting","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.ReflectionQuality","name":"Reflections","group":"Lighting","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.PostProcessQuality","name":"Post-processing","group":"Effects","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.TextureQuality","name":"Textures","group":"TexturesAndDetail","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.EffectsQuality","name":"Effects","group":"Effects","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.FoliageQuality","name":"Foliage","group":"TexturesAndDetail","values":"sg","source":"ue-scalability"},
      {"engine":"unreal","section":"ScalabilityGroups","key":"sg.ShadingQuality","name":"Shading","group":"Lighting","values":"sg","source":"ue-scalability"},

      {"engine":"unreal","key":"ResolutionSizeX","name":"Resolution width","group":"Display","source":"ue-gus"},
      {"engine":"unreal","key":"ResolutionSizeY","name":"Resolution height","group":"Display","source":"ue-gus"},
      {"engine":"unreal","key":"FullscreenMode","name":"Window mode","group":"Display","values":"window","source":"ue-gus"},
      {"engine":"unreal","key":"PreferredFullscreenMode","name":"Preferred window mode","group":"Display","values":"window","source":"ue-gus"},
      {"engine":"unreal","key":"bUseVSync","name":"V-Sync","group":"FrameRate","source":"ue-gus"},
      {"engine":"unreal","key":"FrameRateLimit","name":"Frame rate limit","group":"FrameRate","source":"ue-gus"},
      {"engine":"unreal","key":"bUseDynamicResolution","name":"Dynamic resolution","group":"Upscaling","source":"ue-gus"},
      {"engine":"unreal","key":"bUseHDRDisplayOutput","name":"HDR output","group":"Display","source":"ue-gus"},
      {"engine":"unreal","key":"HDRDisplayOutputNits","name":"HDR peak brightness (nits)","group":"Display","source":"ue-gus"},

      {"engine":"unreal3","section":"SystemSettings","key":"ResX","name":"Resolution width","group":"Display","source":"udk"},
      {"engine":"unreal3","section":"SystemSettings","key":"ResY","name":"Resolution height","group":"Display","source":"udk"},
      {"engine":"unreal3","section":"SystemSettings","key":"Fullscreen","name":"Fullscreen","group":"Display","source":"udk"},
      {"engine":"unreal3","section":"SystemSettings","key":"UseVsync","name":"V-Sync","group":"FrameRate","source":"udk"},
      {"engine":"unreal3","section":"SystemSettings","key":"MaxAnisotropy","name":"Anisotropic filtering","group":"TexturesAndDetail","source":"udk"}
    ]
    """;

    private static readonly Dictionary<string, Dictionary<string, string>> ValueSets = new()
    {
        ["sg"] = new() { ["0"] = "Low", ["1"] = "Medium", ["2"] = "High", ["3"] = "Epic" },
        ["window"] = new() { ["0"] = "Fullscreen", ["1"] = "Windowed fullscreen", ["2"] = "Windowed" },
    };

    private static readonly List<Meaning> All = Load();

    private static List<Meaning> Load()
    {
        using var doc = JsonDocument.Parse(Data);
        string? Opt(JsonElement e, string p) => e.TryGetProperty(p, out var v) ? v.GetString() : null;
        return doc.RootElement.EnumerateArray().Select(e => new Meaning(
            Opt(e, "engine")!, Opt(e, "section"), Opt(e, "key")!, Opt(e, "name")!, Enum.Parse<SettingGroup>(Opt(e, "group")!),
            Opt(e, "values") is { } set ? ValueSets[set] : null, Opt(e, "suffix"), Opt(e, "source")!)).ToList();
    }

    public static DescribedSetting Describe(string engine, string section, string key, string value)
    {
        var m = All.FirstOrDefault(x => x.Engine == engine && x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                                        && (x.Section is null || x.Section.Equals(section, StringComparison.OrdinalIgnoreCase)));
        if (m is null) return new DescribedSetting(Tidy(key), value, Classify(key), IsRaw: true);
        if (m.Values is null) return new DescribedSetting(m.Name, value + (m.Suffix ?? ""), m.Group, false);
        // A documented key with a value the documentation does not list is still shown raw.
        var number = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n.ToString(CultureInfo.InvariantCulture) : value;
        return m.Values.TryGetValue(number, out var label)
            ? new DescribedSetting(m.Name, label, m.Group, false)
            : new DescribedSetting(m.Name, value, m.Group, true);
    }

    private static readonly (SettingGroup group, string[] terms)[] Groups =
    {
        (SettingGroup.RayTracing, new[] { "raytrac", "pathtrac", "rtx", "dxr" }),
        (SettingGroup.Upscaling, new[] { "dlss", "fsr", "xess", "tsr", "upscal", "framegen", "framegeneration", "dynamicres", "screenpercentage", "renderscale", "renderingscale", "resolutionscale", "resolutionquality", "dvs" }),
        (SettingGroup.Display, new[] { "resolution", "resx", "resy", "width", "height", "fullscreen", "borderless", "windowmode", "displaymode", "refresh", "hertz", "monitor", "hdr", "nits" }),
        (SettingGroup.FrameRate, new[] { "vsync", "swapinterval", "framerate", "framelimit", "maxfps", "fpslimit", "fpscap", "maximumfps" }),
        (SettingGroup.Latency, new[] { "latency", "reflex", "antilag", "dx11", "dx12", "d3d", "vulkan" }),
        (SettingGroup.Preset, new[] { "overall", "preset", "graphicsquality" }),
        (SettingGroup.Shadows, new[] { "shadow", "csm" }),
        (SettingGroup.Lighting, new[] { "light", "reflection", "illum", "lumen", "ssr", "occlusion", "ssao", "ssdo", "hbao", "gtao" }),
        (SettingGroup.TexturesAndDetail, new[] { "texture", "picmip", "mesh", "lod", "aniso", "terrain", "foliage", "grass", "vegetation", "distance", "detail", "nanite", "stream", "crowd", "cloth", "hair" }),
        (SettingGroup.Effects, new[] { "effect", "particle", "volumetric", "fog", "bloom", "blur", "depthoffield", "dof", "chromatic", "grain", "sharp", "postprocess", "water", "aa", "antialias", "msaa", "fxaa", "taa" }),
    };

    [GeneratedRegex("[0-9]+D(?![a-z])|[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+", RegexOptions.None, 250)]
    private static partial Regex Word();

    public static SettingGroup Classify(string key)
    {
        var compact = new string(key.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var words = Word().Matches(key).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
        foreach (var (group, terms) in Groups)
            if (terms.Any(t => t.Length <= 3 ? words.Contains(t) : compact.Contains(t, StringComparison.Ordinal))) return group;
        return SettingGroup.OtherGraphics;
    }

    private static readonly string[] Prefixes = { "sg.", "setting.", "gstrender.", "r_", "r.", "mat_", "gfx_", "vt_" };

    /// <summary>"GstRender.ShadowQuality" becomes "Shadow Quality". A tidied name, not a claim about what the setting does.</summary>
    public static string Tidy(string key)
    {
        var k = key;
        foreach (var p in Prefixes)
            if (k.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { k = k[p.Length..]; break; }
        if (k.Length > 1 && k[0] == 'b' && char.IsUpper(k[1])) k = k[1..];
        var words = Word().Matches(k).Select(m => m.Value).ToList();
        if (words.Count == 0) return key;
        // All-caps files (RESOLUTION_WIDTH) read better in normal case.
        if (k == k.ToUpperInvariant()) words = words.Select(w => char.IsAsciiDigit(w[0]) ? w.ToUpperInvariant() : w.ToLowerInvariant()).ToList();
        var text = string.Join(' ', words.Select(w => Joined.TryGetValue(w, out var apart) ? apart : w));
        text = SplitVSync().Replace(text, "V-Sync");
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>Words that files often write as one ("WAITFORVSYNC"), where no capital letter says where to split.</summary>
    private static readonly Dictionary<string, string> Joined = new(StringComparer.OrdinalIgnoreCase)
    {
        ["waitforvsync"] = "wait for V-Sync", ["vsync"] = "V-Sync", ["resolutionwidth"] = "resolution width",
        ["resolutionheight"] = "resolution height", ["refreshrate"] = "refresh rate", ["framerate"] = "frame rate",
        ["frameratelimit"] = "frame rate limit", ["windowmode"] = "window mode", ["windowedmode"] = "windowed mode",
        ["motionblur"] = "motion blur", ["depthoffield"] = "depth of field", ["ambientocclusion"] = "ambient occlusion",
        ["antialiasing"] = "anti-aliasing", ["dynamicresolution"] = "dynamic resolution", ["renderscale"] = "render scale",
    };

    [GeneratedRegex(@"\bv[ -]sync\b", RegexOptions.IgnoreCase, 250)]
    private static partial Regex SplitVSync();

    /// <summary>The same setting as two files may spell it: case, separators and a trailing "Quality" do not count.</summary>
    public static string MatchName(string name)
    {
        var compact = new string(name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return compact.Length > 7 && compact.EndsWith("quality", StringComparison.Ordinal) ? compact[..^7] : compact;
    }
}
