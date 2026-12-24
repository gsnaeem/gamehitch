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

    private IConfigDocument Open(ResolvedFile f) => f.File.Format.Equals("kv-cfg", StringComparison.OrdinalIgnoreCase)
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
}

public static class SettingsSnapshotter
{
    /// <summary>Snapshot every game that has a usable profile (cheap: a few small files). Keyed by game id.</summary>
    public static Dictionary<string, SettingsSnapshot> Capture(IEnumerable<(GameRecord game, ProfileBinding bind)> games)
    {
        var result = new Dictionary<string, SettingsSnapshot>();
        foreach (var (game, bind) in games)
        {
            try
            {
                var (cfg, _) = new ConfigReader(bind).Read();
                if (cfg.Count == 0) continue;
                var snap = new SettingsSnapshot { ProfileId = bind.Profile.Id, ProfileName = bind.Profile.DisplayName, Levels = new(cfg) };
                foreach (var s in bind.Profile.Settings)
                    if (cfg.TryGetValue(s.Id, out int l)) snap.Labels[s.Label] = s.Levels[l].Label ?? s.Levels[l].Value;
                result[game.Id] = snap;
            }
            catch { /* unreadable or locked config: just no snapshot */ }
        }
        return result;
    }
}
