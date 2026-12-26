using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameHitch.Core.Profiles;

/// <summary>C# view of schemas/game-profile.v1.schema.json (the subset the MVP uses).</summary>
public sealed class GameProfile
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Engine { get; set; } = "";
    public bool Verified { get; set; }
    public string? Notes { get; set; }
    public ProfileMatch Match { get; set; } = new();
    public ProfileAntiCheat AntiCheat { get; set; } = new();
    public List<int> AllowedTiers { get; set; } = new() { 2 };
    public ProfileConfig Config { get; set; } = new();
    public List<ProfileSetting> Settings { get; set; } = new();
    public ProfileFrameCap? FrameCap { get; set; }

    [JsonIgnore] public Dictionary<string, ProfileSetting> ById => _byId ??= Settings.ToDictionary(s => s.Id);
    private Dictionary<string, ProfileSetting>? _byId;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static GameProfile Load(string path)
    {
        var p = JsonSerializer.Deserialize<GameProfile>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException($"Empty profile: {path}");
        p.Validate(path);
        return p;
    }

    public void Validate(string source)
    {
        if (string.IsNullOrWhiteSpace(Id)) throw new InvalidDataException($"{source}: profile has no id");
        foreach (var s in Settings)
        {
            if (s.Levels.Count < 2) throw new InvalidDataException($"{source}: setting '{s.Id}' needs >= 2 levels");
            if (!Config.Files.Any(f => f.Id == s.File)) throw new InvalidDataException($"{source}: setting '{s.Id}' references unknown file '{s.File}'");
        }
        // Same safety rules as the JSON schema, enforced again at load time.
        if (AntiCheat.Kind != "none" && AllowedTiers.Any(t => t != 2))
            throw new InvalidDataException($"{source}: anti-cheat profile may only allow tier 2");
        if (AntiCheat.Kind != "none" && Config.Files.Any(f => f.WriteLocation != "user-data" && !f.ReadOnly))
            throw new InvalidDataException($"{source}: anti-cheat profile may only write to user-data");
    }
}

public sealed class ProfileMatch
{
    [JsonConverter(typeof(NullableScalarTextConverter))] public string? SteamAppId { get; set; }
    public string? EpicAppName { get; set; }
    public List<string> ExeNames { get; set; } = new();
    public List<string> ExeGlobs { get; set; } = new();
    public List<string> InstallDirContains { get; set; } = new();
    public List<string> NameContains { get; set; } = new();
}

public sealed class ProfileAntiCheat
{
    public string Kind { get; set; } = "none";
    public bool SettingsSyncedFromCloud { get; set; }
}

public sealed class ProfileConfig
{
    public string Adapter { get; set; } = "generic-ini";
    public List<ProfileFile> Files { get; set; } = new();
}

public sealed class ProfileFile
{
    public string Id { get; set; } = "";
    /// <summary>Tokens: %LOCALAPPDATA% %APPDATA% %USERPROFILE% {InstallDir} {Project}. May contain * wildcards in the file name only.</summary>
    public string PathTemplate { get; set; } = "";
    public string Format { get; set; } = "ini";     // ini | kv-cfg
    public string WriteLocation { get; set; } = "user-data";
    public bool RewritesOnExit { get; set; }
    /// <summary>GameHitch only reads this file (snapshots settings). Read-only files may live outside user-data, even for anti-cheat games.</summary>
    public bool ReadOnly { get; set; }
}

public sealed class ProfileSetting
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string File { get; set; } = "";
    public SettingLocator Locator { get; set; } = new();
    public string Domain { get; set; } = "gpu";       // gpu | cpu | vram | gpu+cpu
    public int AdjustTier { get; set; } = 2;
    public List<SettingLevel> Levels { get; set; } = new();
    public SettingImpact Impact { get; set; } = new();
    public Dictionary<string, ModeRule> Modes { get; set; } = new();

    /// <summary>Per-mode rule. Balanced uses its own "balanced" entry if the profile has one, otherwise the "visuals" one (fidelity-first within a target).</summary>
    public ModeRule Rule(OptimizeMode mode)
    {
        if (mode == OptimizeMode.Performance) return Modes.GetValueOrDefault("performance") ?? ModeRule.Default;
        if (mode == OptimizeMode.Balanced && Modes.TryGetValue("balanced", out var b)) return b;
        return Modes.GetValueOrDefault("visuals") ?? ModeRule.Default;
    }
}

public sealed class SettingLocator
{
    public string? Section { get; set; }
    public string? Key { get; set; }
    public string? CfgKey { get; set; }
}

public sealed class SettingLevel
{
    /// <summary>Raw text written to the file (profiles store values as strings or numbers; both are normalised to text).</summary>
    [JsonConverter(typeof(ScalarTextConverter))] public string Value { get; set; } = "";
    public string? Label { get; set; }
    public double CostFactor { get; set; } = 1;
    public double VisualFactor { get; set; } = 1;
}

public sealed class SettingImpact
{
    public double Gpu { get; set; }
    public double Cpu { get; set; }
    public double VramMb { get; set; }
    public double Visual { get; set; }
}

public sealed class ModeRule
{
    public static readonly ModeRule Default = new();
    public bool RaiseEligible { get; set; } = true;
    public bool LowerEligible { get; set; } = true;
    [JsonConverter(typeof(NullableScalarTextConverter))] public string? Pin { get; set; }
    public double VisualWeightScale { get; set; } = 1.0;
}

public sealed class ProfileFrameCap
{
    /// <summary>Where the game stores its FPS limit; written (with "{fps}" substituted) when Visuals mode needs a locked 60.</summary>
    public string File { get; set; } = "";
    public SettingLocator Locator { get; set; } = new();
    [JsonConverter(typeof(ScalarTextConverter))] public string Value { get; set; } = "{fps}";
}

/// <summary>Reads JSON string/number/bool as text ("True" for true, "0.5" for 0.5).</summary>
public sealed class ScalarTextConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType switch
    {
        JsonTokenType.String => r.GetString() ?? "",
        JsonTokenType.Number => r.TryGetInt64(out var l) ? l.ToString() : r.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonTokenType.True => "True",
        JsonTokenType.False => "False",
        _ => throw new JsonException($"Unsupported scalar token {r.TokenType}"),
    };
    public override void Write(Utf8JsonWriter w, string v, JsonSerializerOptions o) => w.WriteStringValue(v);
}

public sealed class NullableScalarTextConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) =>
        r.TokenType == JsonTokenType.Null ? null : new ScalarTextConverter().Read(ref r, t, o);
    public override void Write(Utf8JsonWriter w, string? v, JsonSerializerOptions o) => w.WriteStringValue(v);
}
