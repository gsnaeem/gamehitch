using System.Globalization;
using System.Text.RegularExpressions;

namespace GameBench.Core.Settings;

public enum ChangeKind { Changed, Added, Removed }

public enum ComparisonOutcome
{
    /// <summary>A graphics setting differs between the two start snapshots.</summary>
    Changed,
    /// <summary>The start snapshots match, but the game saved a change during or after the second recording.</summary>
    SavedLater,
    /// <summary>Files were read and match. This does NOT show the player changed nothing.</summary>
    NoSavedChange,
    NothingReadable,
    FormatsDiffer,
    DifferentGames,
}

/// <param name="IsRaw">The value (or meaning) is shown exactly as the game wrote it, without a documented interpretation.</param>
public sealed record SettingChange(ChangeKind Kind, SettingGroup Group, string Name, string? Before, string? After, bool IsRaw,
    string File, string Section, string Key);

public sealed record SystemChange(SettingGroup Group, string Name, string Before, string After);

public sealed record SettingsComparison
{
    public required ComparisonOutcome Outcome { get; init; }
    public required string Headline { get; init; }
    /// <summary>Sorted by likely effect on performance.</summary>
    public IReadOnlyList<SettingChange> Changes { get; init; } = Array.Empty<SettingChange>();
    public IReadOnlyList<SystemChange> SystemChanges { get; init; } = Array.Empty<SystemChange>();
    public IReadOnlyList<string> Notices { get; init; } = Array.Empty<string>();
    /// <summary>Show the "What did you change?" box.</summary>
    public bool AskPlayer { get; init; }
    public string? PlayerNoteBefore { get; init; }
    public string? PlayerNoteAfter { get; init; }
}

public static partial class SettingsComparer
{
    public const string NoSavedChangeText =
        "No saved change found. Some games only save settings when they close, so this doesn't prove nothing changed.";
    public const string NothingReadableText = "No settings could be read for this game, so GameBench can't tell what changed.";
    public const string FormatsDifferText = "The settings files of these two recordings can't be compared (different files or formats).";
    public const string DifferentGamesText = "These recordings are of different games.";
    public const string SavedLaterText = "The game saved a settings change during or after the second recording. It may apply to that run or to the next one.";

    public static SettingsComparison Compare(RecordingSettings before, RecordingSettings after)
    {
        var system = CompareSystem(before.System, after.System);
        var notices = new List<string>();

        SettingsComparison Result(ComparisonOutcome outcome, string headline, IReadOnlyList<SettingChange>? changes = null) => new()
        {
            Outcome = outcome, Headline = headline, Changes = changes ?? Array.Empty<SettingChange>(), SystemChanges = system,
            Notices = notices, AskPlayer = outcome != ComparisonOutcome.Changed,
            PlayerNoteBefore = before.PlayerNote, PlayerNoteAfter = after.PlayerNote,
        };

        var a = before.Start; var b = after.Start;
        if (a is not null && b is not null && a.GameId != b.GameId) return Result(ComparisonOutcome.DifferentGames, DifferentGamesText);

        Timing(before, "first", notices);
        Timing(after, "second", notices);

        var readA = Readable(a); var readB = Readable(b);
        if (readA.Count == 0 || readB.Count == 0) return Result(ComparisonOutcome.NothingReadable, NothingReadableText);

        var pairs = readA.Join(readB, f => (f.Label, f.Format), f => (f.Label, f.Format), (x, y) => (x, y)).ToList();
        if (pairs.Count == 0) return Result(ComparisonOutcome.FormatsDiffer, FormatsDifferText);
        if (pairs.Count < Math.Max(readA.Count, readB.Count))
            notices.Add("Some settings files were readable in only one of the two recordings and were not compared.");
        if (pairs.Any(p => p.x.Truncated || p.y.Truncated))
            notices.Add("A settings file was too long to store completely; added or removed settings are not reported for it.");

        var savedInFirst = Readable(before.Later);
        if (Diff(readA.Join(savedInFirst, f => (f.Label, f.Format), f => (f.Label, f.Format), (x, y) => (x, y)).ToList()).Count > 0)
            notices.Add("The game saved different settings during or after the first recording, so the values compared for it may be out of date.");

        var changes = OncePerSetting(Diff(pairs), readB, notices);
        if (changes.Count > 0)
            return Result(ComparisonOutcome.Changed, changes.Count == 1 ? "1 graphics setting changed." : $"{changes.Count} graphics settings changed.", changes);

        // Same at both starts. A game that saves on exit shows the player's change only in the later snapshot.
        var later = Readable(after.Later);
        var late = OncePerSetting(Diff(readB.Join(later, f => (f.Label, f.Format), f => (f.Label, f.Format), (x, y) => (x, y)).ToList()), readB, notices);
        return late.Count > 0 ? Result(ComparisonOutcome.SavedLater, SavedLaterText, late) : Result(ComparisonOutcome.NoSavedChange, NoSavedChangeText);
    }

    private static List<SettingsFile> Readable(GameSettingsSnapshot? s) =>
        s?.Files.Where(f => f.Status == SettingsFileStatus.Read).GroupBy(f => (f.Label, f.Format)).Select(g => g.First()).ToList() ?? new();

    private static void Timing(RecordingSettings r, string which, List<string> notices)
    {
        bool during = false, afterwards = false;
        foreach (var f in (r.Start?.Files ?? new()).Concat(r.Later?.Files ?? new()))
        {
            if (f.ModifiedUtc is not { } t) continue;
            if (t > r.EndedUtc) afterwards = true;
            else if (t >= r.StartedUtc) during = true;
        }
        if (during) notices.Add($"A settings file was saved during the {which} recording.");
        if (afterwards) notices.Add($"A settings file was saved after the {which} recording ended.");
    }

    private static List<SettingChange> Diff(List<(SettingsFile x, SettingsFile y)> pairs)
    {
        var changes = new List<SettingChange>();
        foreach (var (x, y) in pairs)
        {
            if (x.Hash is not null && x.Hash == y.Hash) continue;
            var old = Index(x); var now = Index(y);
            bool complete = !x.Truncated && !y.Truncated;
            foreach (var key in old.Keys.Union(now.Keys))
            {
                old.TryGetValue(key, out var o); now.TryGetValue(key, out var n);
                var any = n ?? o!;
                if (IsNoise(any.Key)) continue;
                if (o is not null && n is not null && SameValue(o.Value, n.Value)) continue;
                if ((o is null || n is null) && !complete) continue;
                var dOld = o is null ? null : SettingMeanings.Describe(x.Engine, o.Section, o.Key, o.Value);
                var dNew = n is null ? null : SettingMeanings.Describe(y.Engine, n.Section, n.Key, n.Value);
                var d = dNew ?? dOld!;
                changes.Add(new SettingChange(o is null ? ChangeKind.Added : n is null ? ChangeKind.Removed : ChangeKind.Changed,
                    d.Group, d.Name, dOld?.Value, dNew?.Value, (dOld?.IsRaw ?? false) || (dNew?.IsRaw ?? false), y.Label, any.Section, any.Key));
            }
        }
        return changes.OrderBy(c => c.Group).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.File, StringComparer.Ordinal).ThenBy(c => c.Section, StringComparer.Ordinal).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>Two files that hold the same setting give one line, from the one that counts for more.</summary>
    private static List<SettingChange> OncePerSetting(List<SettingChange> changes, List<SettingsFile> files, List<string> notices)
    {
        var order = files.OrderBy(f => f.Rank ?? int.MaxValue).ThenByDescending(f => f.ModifiedUtc).Select(f => f.Label).ToList();
        var chosen = changes.GroupBy(c => SettingMeanings.MatchName(c.Name))
            .ToDictionary(g => g.Key, g => g.MinBy(c => order.IndexOf(c.File))!.File);
        var kept = changes.Where(c => chosen[SettingMeanings.MatchName(c.Name)] == c.File).ToList();

        // a change in a second file only, while the main file holds the setting too, may not be in force
        var doubtful = kept.Where(c => files.OrderBy(f => order.IndexOf(f.Label)).TakeWhile(f => f.Label != c.File)
                .Any(f => f.Entries.Any(e => SettingMeanings.MatchName(SettingMeanings.Describe(f.Engine, e.Section, e.Key, e.Value).Name) == SettingMeanings.MatchName(c.Name))))
            .Select(c => c.File).Distinct().ToList();
        foreach (var file in doubtful) notices.Add($"Some changes are only in {file}. The main settings file did not change for them.");
        return kept;
    }

    private static Dictionary<(string, string), SettingEntry> Index(SettingsFile f)
    {
        var d = new Dictionary<(string, string), SettingEntry>();
        foreach (var e in f.Entries) d[(e.Section.ToLowerInvariant(), e.Key.ToLowerInvariant())] = e;
        return d;
    }

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+", RegexOptions.None, 250)]
    private static partial Regex Word();

    private static readonly string[] NoiseParts =
    {
        "benchmark", "timestamp", "firsttime", "firstrun", "lastopened", "lastrecommended", "lastuserconfirmed", "lastconfirmed",
        "lastlaunch", "lastseen", "lastshown", "reminder", "dismissed", "windowpos", "positionx", "positiony", "winposx", "winposy",
        "lastdisplay", "lastwindow", "maximized", "nagged", "notification", "warning", "hasseen", "neverdisplay",
    };

    private static readonly HashSet<string> NoiseWords = new(StringComparer.Ordinal)
        { "count", "counter", "date", "time", "version", "seen", "shown", "accepted", "position", "pos", "launches" };

    /// <summary>Counters, timestamps, window placement and benchmark results change on their own.</summary>
    public static bool IsNoise(string key)
    {
        var compact = new string(key.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return NoiseParts.Any(p => compact.Contains(p, StringComparison.Ordinal))
               || Word().Matches(key).Any(m => NoiseWords.Contains(m.Value.ToLowerInvariant()));
    }

    /// <summary>"60", "60.000000" and "60.0" are the same setting, as are "True" and "true".</summary>
    public static bool SameValue(string a, string b)
    {
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return double.TryParse(a.Trim().TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
               && double.TryParse(b.Trim().TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
               && Math.Abs(x - y) <= 1e-5 * Math.Max(1, Math.Max(Math.Abs(x), Math.Abs(y)));
    }

    private static List<SystemChange> CompareSystem(SystemSettings? a, SystemSettings? b)
    {
        var list = new List<SystemChange>();
        if (a is null || b is null) return list;
        var inv = CultureInfo.InvariantCulture;
        void Add(SettingGroup group, string name, string? x, string? y)
        {
            if (!string.IsNullOrEmpty(x) && !string.IsNullOrEmpty(y) && !x.Equals(y, StringComparison.OrdinalIgnoreCase))
                list.Add(new SystemChange(group, name, x, y));
        }
        static string? Size(SystemSettings s) => s is { Width: > 0, Height: > 0 } ? $"{s.Width}×{s.Height}" : null;
        string? Hz(double? v) => v is > 0 ? Math.Round(v.Value).ToString(inv) + " Hz" : null;
        string? Cap(double? v) => v is null ? null : v <= 0 ? "No limit" : Math.Round(v.Value).ToString(inv) + " FPS";
        static string? OnOff(bool? v) => v is null ? null : v.Value ? "On" : "Off";

        Add(SettingGroup.Display, "Display resolution", Size(a), Size(b));
        Add(SettingGroup.Display, "Refresh rate", Hz(a.RefreshHz), Hz(b.RefreshHz));
        Add(SettingGroup.FrameRate, "Frame cap", Cap(a.FrameCap), Cap(b.FrameCap));
        Add(SettingGroup.Latency, "Present mode", a.PresentMode, b.PresentMode);
        Add(SettingGroup.OtherGraphics, "Graphics driver", a.DriverVersion, b.DriverVersion);
        Add(SettingGroup.OtherGraphics, "Hardware-accelerated GPU scheduling", OnOff(a.Hags), OnOff(b.Hags));
        Add(SettingGroup.OtherGraphics, "Windows Game Mode", OnOff(a.GameMode), OnOff(b.GameMode));
        return list.OrderBy(c => c.Group).ToList();
    }
}
