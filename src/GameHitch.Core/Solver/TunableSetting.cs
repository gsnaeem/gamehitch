using System.Globalization;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;

namespace GameHitch.Core.Solver;

/// <summary>A setting of this game that the table knows, with its current value placed on the entry's scale.</summary>
internal sealed record TunableSetting(string File, string Engine, string Section, string Key, string Raw, TuningEntry Entry)
{
    /// <summary>Index into the entry's values, or the number itself for a numeric setting; NaN when not understood.</summary>
    public double Position { get; private init; } = double.NaN;

    public bool Understood => !double.IsNaN(Position);
    private bool IsChoice => Entry.Values.Count > 0;

    // "10 points of a percentage": a scale written as a fraction (0.5 to 1) moves 0.1 at a time
    private double StepSize => Entry.Max is <= 2 ? 0.1 : 10;

    /// <summary>
    /// The known settings of a snapshot, each once: when several files hold a setting, the game's main file counts (lowest
    /// rank, then newest), so that its saving is not counted twice.
    /// </summary>
    public static List<TunableSetting> Read(GameSettingsSnapshot? snapshot, ITuningTable table)
    {
        var found = new Dictionary<string, TunableSetting>(StringComparer.Ordinal);
        if (snapshot is null) return new();
        var files = snapshot.Files.Where(f => f.Status == SettingsFileStatus.Read)
            .OrderBy(f => f.Rank ?? int.MaxValue).ThenByDescending(f => f.ModifiedUtc).ThenBy(f => f.Label, StringComparer.Ordinal);
        foreach (var file in files)
            foreach (var e in file.Entries)
            {
                if (table.Find(file.Engine, e.Section, e.Key) is not { } entry) continue;
                var name = SettingMeanings.MatchName(entry.Name);
                if (!found.ContainsKey(name)) found[name] = Place(new TunableSetting(file.Label, file.Engine, e.Section, e.Key, e.Value, entry));
            }
        return found.Values.OrderBy(s => s.Entry.Name, StringComparer.Ordinal).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
    }

    private static TunableSetting Place(TunableSetting s)
    {
        if (s.IsChoice)
        {
            for (int i = 0; i < s.Entry.Values.Count; i++)
                if (SettingsComparer.SameValue(s.Raw, s.Entry.Values[i].Raw)) return s with { Position = i };
            return s;
        }
        if (s.Entry.Min is not double min) return s;
        double slack = 1e-6 * Math.Max(1, Math.Abs(min));
        return Number(s.Raw) is double v && v >= min - slack && v <= (s.Entry.Max ?? double.MaxValue) + slack ? s with { Position = v } : s;
    }

    private static double? Number(string raw) =>
        double.TryParse(raw.Trim().TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    /// <summary>How many steps lie between two positions of this setting.</summary>
    public double StepsBetween(double from, double to) => IsChoice ? from - to : (from - to) / StepSize;

    /// <summary>The positions below the current one, nearest first, each with its distance in steps.</summary>
    public IEnumerable<(double Position, double Steps)> LowerPositions()
    {
        if (!Understood) yield break;
        double min = IsChoice ? 0 : Entry.Min!.Value, size = IsChoice ? 1 : StepSize;
        for (double at = Position; at > min + 1e-6;)
        {
            at = Math.Max(min, at - size);
            if (!IsChoice) at = Math.Round(at, 4);
            yield return (at, StepsBetween(Position, at));
        }
    }

    public (string Raw, string Label) Describe(double position)
    {
        if (IsChoice)
        {
            var v = Entry.Values[(int)position];
            return (position == Position ? Raw : v.Raw, v.Label);
        }
        double percent = Entry.Max is <= 2 ? position * 100 : position;
        var label = percent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        if (position == Position) return (Raw, label);
        // written the way the file writes it: "100.000000" goes to "90.000000"
        var text = Raw.Trim();
        bool suffix = text.EndsWith('f');
        if (suffix) text = text[..^1];
        int dot = text.IndexOf('.');
        int decimals = dot < 0 ? 0 : text.Length - dot - 1;
        double rounded = Math.Round(position, 4);
        if (Math.Abs(rounded - Math.Round(rounded, Math.Min(decimals, 15))) > 1e-9) decimals = 4;
        var raw = rounded.ToString("F" + Math.Min(decimals, 15), CultureInfo.InvariantCulture);
        return (suffix ? raw + "f" : raw, label);
    }
}
