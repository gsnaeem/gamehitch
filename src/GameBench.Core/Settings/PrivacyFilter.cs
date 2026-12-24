using System.Text.RegularExpressions;

namespace GameBench.Core.Settings;

/// <summary>
/// The only door between a game's file and anything GameBench keeps. A setting is stored only if all of these hold:
/// its section is made of known structural words, its key matches a graphics/display/performance term (or the section or
/// file is known to be graphics-only), nothing in section or key matches the deny list, and its value is a number, a
/// boolean or built entirely from known option words. Free text is never stored.
/// </summary>
public sealed partial class PrivacyFilter
{
    private readonly string[] _forbidden;

    /// <param name="forbidden">Strings that identify this person or PC (user name, machine name...). Anything containing one is dropped.</param>
    public PrivacyFilter(IEnumerable<string>? forbidden = null) =>
        _forbidden = (forbidden ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s) && s.Trim().Length >= 3)
            .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Matched anywhere in the lower-cased, separator-free name.
    private static readonly string[] DenyParts =
    {
        "token", "secret", "passw", "session", "account", "email", "username", "playername", "nickname", "name", "guid", "uuid",
        "steamid", "userid", "accountid", "epicid", "eaid", "xuid", "hwid", "keybind", "binding", "device", "server", "address",
        "directory", "folder", "credential", "cookie", "login", "serial", "licens", "voip", "voice", "microphone", "audio", "sound",
        "chat", "clan", "gamertag", "auth", "bearer", "input", "mouse", "gamepad", "controller", "joystick", "button", "history",
        "recent", "friend", "party", "lobby", "social", "player", "message", "purchase",
    };

    // Matched only as a whole word, because they occur inside harmless words ("width", "video", "pathtracing").
    private static readonly HashSet<string> DenyWords = new(StringComparer.Ordinal)
    {
        "id", "ids", "uid", "ip", "pid", "user", "users", "host", "path", "paths", "dir", "file", "url", "uri", "mac", "key", "keys",
        "bind", "binds", "pwd", "mic", "volume", "owner", "group", "profile", "computer", "machine", "steam", "epic", "psn", "xbox",
        "xbl", "tag", "search", "msg", "mail", "location", "country", "locale", "language", "phone", "birth", "age", "region",
    };

    private static readonly HashSet<string> WordsEndingInId = new(StringComparer.Ordinal)
        { "grid", "fluid", "liquid", "hybrid", "void", "solid", "rapid", "vivid", "android", "mid" };

    // Graphics terms that are fine to find inside a longer name.
    private static readonly string[] AllowParts =
    {
        "resolution", "fullscreen", "borderless", "windowmode", "windowedmode", "displaymode", "refresh", "vsync", "swapinterval",
        "framerate", "framelimit", "maxfps", "fpslimit", "fpscap", "maximumfps", "dlss", "fsr", "xess", "upscal", "dynamicres",
        "screenpercentage", "renderscale", "renderingscale", "antialias", "fxaa", "msaa", "smaa", "taa", "aniso", "shadow", "ssao",
        "ssdo", "hbao", "gtao", "ambientocclusion", "globalillum", "lumen", "nanite", "raytrac", "pathtrac", "rtx", "reflection",
        "texture", "picmip", "mesh", "foliage", "grass", "terrain", "water", "particle", "volumetric", "fog", "lighting", "light",
        "effect", "postprocess", "bloom", "blur", "depthoffield", "chromatic", "filmgrain", "grain", "sharp", "gamma", "hdr",
        "nits", "lowlatency", "latency", "reflex", "antilag", "framegen", "framegeneration", "d3d", "dx11", "dx12", "vulkan",
        "quality", "streammemory", "preset", "graphics", "render", "detail", "viewdistance", "drawdistance", "drawdist", "streaming", "vram",
        "cloth", "hair", "crowd", "decal", "tessellat", "subsurface", "vegetation", "shading", "occlusion", "culling", "smoothing",
        "screenmanager",
    };

    private static readonly HashSet<string> AllowWords = new(StringComparer.Ordinal)
    {
        "res", "resx", "resy", "width", "height", "hz", "hertz", "tsr", "nis", "aa", "ao", "gi", "rt", "ssr", "dof", "fg", "csm",
        "dvs", "sg", "vrs", "lod", "fps", "fov", "monitor", "display", "window",
    };

    private static readonly string[] AllowPrefixes = { "sg.", "gstrender.", "r.", "r_", "vt_", "mat_", "gfx_" };

    private static readonly HashSet<string> GraphicsSections = new(StringComparer.Ordinal)
        { "scalabilitygroups", "rendering", "display", "systemsettings", "raytracing", "d3drhipreference", "performancemode" };

    private static readonly HashSet<string> SectionWords = new(StringComparer.Ordinal)
    {
        "script", "engine", "game", "settings", "graphics", "video", "display", "render", "rendering", "renderer", "options",
        "config", "configuration", "system", "ray", "tracing", "raytracing", "performance", "mode", "scalability", "groups", "rhi",
        "preference", "d3d", "videoconfig", "setup", "visual", "visuals", "quality", "advanced", "general", "window", "screen",
        "startup", "hardware", "imagespace", "water", "terrain", "blueprints", "c",
    };

    private static readonly HashSet<string> ValueWords = new(StringComparer.Ordinal)
    {
        "true", "false", "on", "off", "yes", "no", "none", "null", "default", "custom", "auto", "automatic", "native", "very",
        "low", "medium", "med", "high", "ultra", "epic", "cinematic", "extreme", "insane", "max", "maximum", "min", "minimum",
        "normal", "performance", "balanced", "quality", "best", "enabled", "disabled", "fullscreen", "full", "screen", "borderless",
        "windowed", "window", "exclusive", "mode", "ewindowmode", "dx", "dx9", "dx10", "dx11", "dx12", "d3d", "d3d11", "d3d12",
        "vulkan", "sm5", "sm6", "taa", "tsr", "fxaa", "msaa", "smaa", "tsaa", "ssaa", "mlaa", "dlss", "dlaa", "fsr", "fsr2", "fsr3",
        "fsr4", "xess", "nis", "reflex", "recommended", "temporal", "super", "resolution", "level", "boost", "x", "y", "z", "w", "hz", "fps", "static", "dynamic", "simple", "fast",
    };

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+", RegexOptions.None, 250)]
    private static partial Regex Word();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_. \\-\\[\\]]{0,79}$", RegexOptions.None, 250)]
    private static partial Regex KeyShape();

    [GeneratedRegex("^/Script/[A-Za-z]{1,40}\\.[A-Za-z]{0,60}(?:Settings|SettingsLocal)$", RegexOptions.None, 250)]
    private static partial Regex ScriptSection();

    [GeneratedRegex("[0-9]{5}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}|(?=[A-Fa-f]*[0-9])(?=[0-9]*[A-Fa-f])[0-9A-Fa-f]{12}", RegexOptions.None, 250)]
    private static partial Regex Identifier();

    [GeneratedRegex("^-?[0-9]{1,6}(?:\\.[0-9]{1,12})?(?:[eE]-?[0-9]{1,2})?f?$", RegexOptions.None, 250)]
    private static partial Regex Number();

    [GeneratedRegex("^[0-9]{3,5} ?[xX] ?[0-9]{3,5}(?:@[0-9]{2,3}(?:\\.[0-9]+)?)?$", RegexOptions.None, 250)]
    private static partial Regex Resolution();

    // An Unreal enum value ("EAntiAliasingMethod::Name"): a code identifier, not something a person types.
    [GeneratedRegex("^E[A-Z][A-Za-z0-9]{2,60}::[A-Za-z0-9_]{1,30}$", RegexOptions.None, 250)]
    private static partial Regex UnrealEnum();

    [GeneratedRegex("^[0-9]{7,8}$", RegexOptions.None, 250)]
    private static partial Regex MemorySize();

    [GeneratedRegex("[0-9]+\\.[0-9]+\\.[0-9]+", RegexOptions.None, 250)]
    private static partial Regex Dotted();

    private static string Compact(string s) => new(s.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static IEnumerable<string> Words(string s) => Word().Matches(s).Select(m => m.Value.ToLowerInvariant());

    private bool Personal(string s) => _forbidden.Any(f => s.Contains(f, StringComparison.OrdinalIgnoreCase));

    private static bool Denied(string name)
    {
        // Two graphics terms that contain a denied word.
        var compact = Compact(name).Replace("pathtrac", "").Replace("lowinputlatency", "").Replace("inputlatency", "");
        if (DenyParts.Any(p => compact.Contains(p, StringComparison.Ordinal))) return true;
        var words = Words(name).ToList();
        if (words.Contains("path") && words.Any(w => w.StartsWith("trac", StringComparison.Ordinal))) words.Remove("path");
        return words.Any(w => DenyWords.Contains(w) || (w.Length > 3 && w.EndsWith("id", StringComparison.Ordinal) && !WordsEndingInId.Contains(w)));
    }

    /// <summary>A section name is stored with its keys, so it has to be safe by itself ("[CharacterSettings_Bob]" is not).</summary>
    public bool IsSafeSection(string section)
    {
        if (section.Length == 0) return true;
        if (section.Length > 100 || Personal(section) || Identifier().IsMatch(section)) return false;
        if (ScriptSection().IsMatch(section))
        {
            // Engine class names: "UserSettings" is normal here, so only the part-matches apply.
            var c = Compact(section).Replace("usersettings", "");
            return !DenyParts.Any(p => c.Contains(p, StringComparison.Ordinal));
        }
        return Words(section).All(w => SectionWords.Contains(w) || w.All(char.IsAsciiDigit) && w.Length <= 2)
               && section.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ' ' or '/');
    }

    private bool IsAllowedKey(string section, string key, bool graphicsOnlyFile)
    {
        if (!KeyShape().IsMatch(key) || Identifier().IsMatch(key) || Personal(key) || Denied(key)) return false;
        if (graphicsOnlyFile || GraphicsSections.Contains(Compact(section))) return true;
        var lower = key.ToLowerInvariant();
        if (AllowPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal))) return true;
        var compact = Compact(key);
        return AllowParts.Any(p => compact.Contains(p, StringComparison.Ordinal)) || Words(key).Any(AllowWords.Contains);
    }

    public bool IsSafeValue(string value)
    {
        var v = value.Trim();
        if (v.Length == 0 || v.Length > 48 || Personal(v)) return false;
        if (Number().IsMatch(v) || Resolution().IsMatch(v) || UnrealEnum().IsMatch(v)) return true;
        if (Dotted().IsMatch(v) || !v.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or ' ' or ':' or '.' or '-' or '(' or ')' or ',' or '=')) return false;
        if (Identifier().IsMatch(v)) return false;
        // Every word must be a known option word; "Epic" alone is fine, anything unknown is free text.
        var tokens = v.Split(new[] { '_', ' ', ':', '.', '-', '(', ')', ',', '=' }, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => t.Any(char.IsAsciiLetter)) && tokens.All(t =>
            ValueWords.Contains(t.ToLowerInvariant()) || (t.Length <= 4 && t.All(char.IsAsciiDigit))
            || Words(t).All(w => ValueWords.Contains(w) || (w.Length <= 4 && w.All(char.IsAsciiDigit))));
    }

    public bool Allows(SettingEntry e, bool graphicsOnlyFile = false) =>
        IsSafeSection(e.Section) && IsAllowedKey(e.Section, e.Key, graphicsOnlyFile)
        && (IsSafeValue(e.Value) || IsMemorySize(e.Key, e.Value));

    /// <summary>Streaming budgets are the one place a long number is a setting rather than an identifier.</summary>
    private bool IsMemorySize(string key, string value) =>
        (key.Contains("memory", StringComparison.OrdinalIgnoreCase) || key.Contains("poolsize", StringComparison.OrdinalIgnoreCase))
        && MemorySize().IsMatch(value.Trim()) && !Personal(value);
}
