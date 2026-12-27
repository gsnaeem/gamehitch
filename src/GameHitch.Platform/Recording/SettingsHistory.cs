using System.Text.Json;
using GameHitch.Core.Profiles;
using GameHitch.Core.Settings;
using GameHitch.Core.Summary;
using GameHitch.Platform.Config;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;

namespace GameHitch.Platform.Recording;

/// <param name="HowFound">In plain words, how the settings files of the newer recording were located; null if none were.</param>
public sealed record ChangeReport(RecordingMeta Previous, SettingsComparison Comparison, string? HowFound)
{
    public ChangesSummary ToSummary() => new(
        Previous.CreatedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        Comparison.Headline, HowFound,
        Comparison.Changes.Select(c => new SettingChangeSummary(c.Name, c.Before, c.After, c.IsRaw)).ToList(),
        Comparison.SystemChanges.Select(c => new SystemChangeSummary(c.Name, c.Before, c.After)).ToList(),
        Comparison.Notices);
}

/// <summary>"What did the player change?" between two saved recordings.</summary>
public static class SettingsHistory
{
    public const string EarlierVersionHow = "the settings saved by an earlier version of GameHitch";

    public static string? How(DiscoveryMethod? method) => method switch
    {
        DiscoveryMethod.UserChoice => "the file you picked",
        DiscoveryMethod.KnownGameRule => "GameHitch's list for this game",
        DiscoveryMethod.EngineRule => "the usual place for this game's engine",
        DiscoveryMethod.Catalogue => "the downloaded public list",
        _ => null,
    };

    /// <summary>The newest recording of the same game made before this one.</summary>
    public static RecordingMeta? Previous(RecordingStore store, RecordingMeta meta) =>
        store.List().Where(m => m.Id != meta.Id && m.CreatedUtc < meta.CreatedUtc && SameGame(m, meta)).MaxBy(m => m.CreatedUtc);

    private static bool SameGame(RecordingMeta a, RecordingMeta b) =>
        a.GameId.Length > 0 || b.GameId.Length > 0 ? a.GameId == b.GameId : a.Process.Equals(b.Process, StringComparison.OrdinalIgnoreCase);

    /// <param name="presentMode">The most common way frames reached the screen, from the analysis.</param>
    /// <param name="capFps">A frame rate cap the analysis detected; null when none was.</param>
    public static SystemSettings SystemFor(RecordingMeta m, string? presentMode, double? capFps)
    {
        var pc = m.Machine;
        return new SystemSettings
        {
            Width = pc?.Width, Height = pc?.Height, RefreshHz = pc?.CurrentHz, DriverVersion = pc?.Driver,
            Hags = pc?.GpuScheduling, GameMode = pc?.GameMode, PresentMode = presentMode, FrameCap = capFps,
        };
    }

    /// <summary>The system values of a recording whose analysis is in its summary.json.</summary>
    public static SystemSettings SystemFromDisk(RecordingStore store, RecordingMeta m)
    {
        string? mode = null; double? cap = null;
        try
        {
            var path = Path.Combine(store.Root, m.Id, "summary.json");
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                var p = doc.RootElement.GetProperty("presentation");
                if (p.GetProperty("modes").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first) mode = first.GetProperty("mode").GetString();
                if (p.GetProperty("cap").TryGetProperty("fps", out var f) && f.ValueKind == JsonValueKind.Number) cap = f.GetDouble();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        return SystemFor(m, mode, cap);
    }

    public static ChangeReport Compare(RecordingStore store, RecordingMeta before, SystemSettings beforeSystem,
                                       RecordingMeta after, SystemSettings afterSystem)
    {
        var a = CapturedSettings.Read(Path.Combine(store.Root, before.Id), before.Process);
        var b = CapturedSettings.Read(Path.Combine(store.Root, after.Id), after.Process);
        return Compare(before, beforeSystem, a, after, afterSystem, b);
    }

    /// <summary>Compare the same snapshots that are displayed alongside the changes.</summary>
    public static ChangeReport Compare(RecordingMeta before, SystemSettings beforeSystem, CapturedSettings? a,
                                       RecordingMeta after, SystemSettings afterSystem, CapturedSettings? b)
    {
        static RecordingSettings Side(RecordingMeta m, CapturedSettings? c, SystemSettings system) => new()
        {
            StartedUtc = m.CreatedUtc, EndedUtc = m.CreatedUtc.AddSeconds(m.DurationSec), Start = c?.Primary, Later = c?.Later,
            System = system, PlayerNote = m.Notes.Trim() is { Length: > 0 } n ? n : null,
        };
        var comparison = SettingsComparer.Compare(Side(before, a, beforeSystem), Side(after, b, afterSystem));
        if (!SameGame(before, after))
            return new ChangeReport(before, comparison with
            {
                Outcome = ComparisonOutcome.DifferentGames, Headline = SettingsComparer.DifferentGamesText,
                Changes = Array.Empty<SettingChange>(), SystemChanges = comparison.SystemChanges, Notices = Array.Empty<string>(), AskPlayer = false,
            }, null);

        // a recording from an earlier version only has names and values: compare those instead
        var oldLabels = a?.Digest?.Labels ?? before.Settings?.Labels;
        var newLabels = b?.Digest?.Labels ?? after.Settings?.Labels;
        if ((a?.Primary is null || b?.Primary is null) && oldLabels is { Count: > 0 } && newLabels is { Count: > 0 })
        {
            var changes = Differences(oldLabels, newLabels);
            comparison = comparison with
            {
                Outcome = changes.Count > 0 ? ComparisonOutcome.Changed : ComparisonOutcome.NoSavedChange,
                Headline = changes.Count == 0 ? SettingsComparer.NoSavedChangeText
                    : changes.Count == 1 ? "1 graphics setting changed." : $"{changes.Count} graphics settings changed.",
                Changes = changes, AskPlayer = changes.Count == 0,
            };
            return new ChangeReport(before, comparison, EarlierVersionHow);
        }
        var profile = Profile(b?.Digest?.ProfileId ?? a?.Digest?.ProfileId);
        comparison = comparison with { Changes = comparison.Changes.Select(c => SettingsDigest.Rename(c, profile)).ToList() };
        return new ChangeReport(before, comparison, How(b?.Primary is { Files.Count: > 0 } p ? p.Method : null));
    }

    internal static GameProfile? Profile(string? id) => string.IsNullOrEmpty(id) ? null
        : new ProfileRepository(AppPaths.BundledProfiles, Path.Combine(AppPaths.Root, "profiles")).Profiles.FirstOrDefault(p => p.Id == id);   // not UserProfiles: that creates the folder

    private static List<SettingChange> Differences(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        const string rawMark = " (raw)";
        static string? Clean(string? v) => v is null ? null : v.EndsWith(rawMark, StringComparison.Ordinal) ? v[..^rawMark.Length] : v;
        var changes = new List<SettingChange>();
        foreach (var key in before.Keys.Union(after.Keys))
        {
            string? x = before.GetValueOrDefault(key), y = after.GetValueOrDefault(key);
            if (x == y) continue;
            bool raw = (x?.EndsWith(rawMark, StringComparison.Ordinal) ?? false) || (y?.EndsWith(rawMark, StringComparison.Ordinal) ?? false);
            var kind = x is null ? ChangeKind.Added : y is null ? ChangeKind.Removed : ChangeKind.Changed;
            changes.Add(new SettingChange(kind, SettingMeanings.Classify(key), key, Clean(x), Clean(y), raw, "", "", key));
        }
        return changes.OrderBy(c => c.Group).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
