using System.Globalization;
using GameBench.Core;
using GameBench.Core.Profiles;
using GameBench.Core.Solver;

namespace GameBench.Platform.Config;

/// <summary>
/// READ-ONLY view of a game's settings file. GameBench never writes to a game's files: it only records how the game ran
/// and (for games with a profile) which settings were active, so recordings can be compared.
/// </summary>
public sealed class ConfigReader
{
    private readonly ProfileBinding _bind;

    public ConfigReader(ProfileBinding bind) => _bind = bind;

    internal static IConfigDocument Open(ResolvedFile f) => f.File.Format.Equals("kv-cfg", StringComparison.OrdinalIgnoreCase)
        ? new KvCfgDocument(f.Path) : new IniDocument(f.Path);

    /// <summary>Current settings as level indexes. Settings whose key is missing or whose value matches no level are returned in
    /// <c>unmapped</c>.</summary>
    public (SettingsState cfg, List<string> unmapped) Read()
    {
        var cfg = new SettingsState(); var unmapped = new List<string>();
        var docs = _bind.Files.ToDictionary(f => f.File.Id, Open);
        foreach (var s in _bind.Profile.Settings)
        {
            var raw = docs[s.File].Get(s);
            int? level = raw is null ? null : MapLevel(s, raw);
            if (level is null) unmapped.Add($"{s.Label} ({raw ?? "not present"})"); else cfg[s.Id] = level.Value;
        }
        return (cfg, unmapped);
    }

    public static int? MapLevel(ProfileSetting s, string raw)
    {
        for (int i = 0; i < s.Levels.Count; i++)
            if (ValueEquals(s.Levels[i].Value, raw)) return i;
        // numeric settings: nearest level (e.g. sg.ResolutionQuality=80 between 77 and 100)
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) &&
            s.Levels.All(l => double.TryParse(l.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
            return Enumerable.Range(0, s.Levels.Count).MinBy(i => Math.Abs(double.Parse(s.Levels[i].Value, CultureInfo.InvariantCulture) - v));
        return null;
    }

    public static bool ValueEquals(string a, string b)
    {
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
               double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) < 1e-6;
    }
}

/// <summary>The settings that were active when a recording started, in both machine form (levels) and human form (labels).</summary>
public sealed class SettingsSnapshot
{
    public string ProfileId { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public Dictionary<string, int> Levels { get; set; } = new();
    public Dictionary<string, string> Labels { get; set; } = new();     // "Shadows" -> "High"
    /// <summary>The file read, without the user's folder names.</summary>
    public string? SourceFile { get; set; }
    public DateTime? SourceModifiedUtc { get; set; }
    /// <summary>False when the names of keys or levels have not been checked against the game.</summary>
    public bool Verified { get; set; }
    /// <summary>The frame limit switched on in the file; null when off or unknown.</summary>
    public double? FrameLimitFps { get; set; }
    public bool? FrameGen { get; set; }
}

public static class SettingsSnapshotter
{
    /// <summary>Adds the games GameBench reads without a JSON profile. A snapshot already there is kept.</summary>
    public static Dictionary<string, SettingsSnapshot> AddBuiltIn(Dictionary<string, SettingsSnapshot>? snapshots, IEnumerable<GameRecord> games, string? documents = null)
    {
        var result = snapshots ?? new();
        foreach (var game in games.Where(g => Battlefield6Settings.Is(g) && !result.ContainsKey(g.Id)))
        {
            try { if (Battlefield6Settings.Read(documents) is { } snap) result[game.Id] = snap; }
            catch { /* unreadable settings: just no snapshot */ }
        }
        return result;
    }

    /// <summary>Snapshot every game that has a usable profile (cheap: a few small files). Keyed by game id.</summary>
    public static Dictionary<string, SettingsSnapshot> Capture(IEnumerable<(GameRecord game, ProfileBinding bind)> games)
    {
        var result = new Dictionary<string, SettingsSnapshot>();
        foreach (var (game, bind) in games)
        {
            try
            {
                if (Capture(bind) is { } snap) result[game.Id] = snap;
            }
            catch { /* unreadable or locked config: just no snapshot */ }
        }
        return result;
    }

    /// <summary>A value that matches a level exactly gets the level's name; anything else is kept as the file's own value,
    /// marked "(raw)". No nearest-level guessing: this records what was set.</summary>
    private static SettingsSnapshot? Capture(ProfileBinding bind)
    {
        var docs = bind.Files.ToDictionary(f => f.File.Id, ConfigReader.Open);
        var snap = new SettingsSnapshot { ProfileId = bind.Profile.Id, ProfileName = bind.Profile.DisplayName, Verified = bind.Profile.Verified };
        foreach (var s in bind.Profile.Settings)
        {
            var raw = docs[s.File].Get(s);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            int level = s.Levels.FindIndex(l => ConfigReader.ValueEquals(l.Value, raw));
            if (level >= 0) snap.Levels[s.Id] = level;
            snap.Labels[s.Label] = level >= 0 ? s.Levels[level].Label ?? s.Levels[level].Value : $"{raw} (raw)";
        }

        string? Raw(string file, SettingLocator at) => docs.TryGetValue(file, out var d) ? d.Get(new ProfileSetting { Locator = at }) : null;
        double? Positive(string? text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 && double.IsFinite(v) ? v : null;
        if (bind.Profile.FrameCap is { } cap && Positive(Raw(cap.File, cap.Locator)) is double fps)
        {
            snap.FrameLimitFps = fps;                                  // 0 means no limit
            snap.Labels["Frame rate limit"] = fps.ToString("0.##", CultureInfo.InvariantCulture) + " FPS";
        }
        // Unreal keeps the window and V-Sync keys in the same section as the frame limit
        if (bind.Profile.Config.Adapter == "ue-gameusersettings" && bind.Profile.FrameCap is { Locator.Section: { } section } ue)
        {
            string? Key(string key) => Raw(ue.File, new SettingLocator { Section = section, Key = key });
            if (Positive(Key("ResolutionSizeX")) is double w && Positive(Key("ResolutionSizeY")) is double h) snap.Labels["Resolution"] = $"{w:0}x{h:0}";
            if (Key("bUseVSync") is { } vsync) snap.Labels["V-Sync"] = vsync.Equals("True", StringComparison.OrdinalIgnoreCase) ? "On" : vsync.Equals("False", StringComparison.OrdinalIgnoreCase) ? "Off" : $"{vsync} (raw)";
            if (Key("FullscreenMode") is { } mode) snap.Labels["Fullscreen mode"] = $"{mode} (raw)";
        }
        if (snap.Labels.Count == 0) return null;

        var used = bind.Files[0];
        snap.SourceFile = used.File.PathTemplate;                       // the pattern, so no user folder names
        snap.SourceModifiedUtc = File.GetLastWriteTimeUtc(used.Path);
        return snap;
    }
}
