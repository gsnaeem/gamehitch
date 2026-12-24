using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameBench.Core.Settings;

/// <summary>Turns file bytes into the filtered, storable form, and reads and writes snapshots as compact JSON.</summary>
public static class SnapshotBuilder
{
    public const int MaxEntriesPerFile = 600;
    public const int MaxJsonBytes = 96 * 1024;

    public static SettingsFile Build(string label, string engine, SettingsFormat format, ReadOnlySpan<byte> bytes, DateTime modifiedUtc,
        PrivacyFilter filter, bool graphicsOnly = false, IReadOnlyCollection<string>? onlySections = null, ParseLimits? limits = null)
    {
        var parsed = SettingsParsers.Parse(bytes, format, limits);
        var file = new SettingsFile
        {
            Label = label, Engine = engine, Format = format, Status = parsed.Status, ModifiedUtc = modifiedUtc,
            Hash = bytes.Length <= (limits ?? new ParseLimits()).MaxBytes ? Convert.ToHexStringLower(SHA256.HashData(bytes))[..16] : null,
        };
        Fill(file, parsed.Entries, filter, graphicsOnly, onlySections);
        return file;
    }

    /// <summary>Filters entries into <paramref name="file"/>: the last value of a repeated key wins, output is sorted.</summary>
    public static void Fill(SettingsFile file, IEnumerable<SettingEntry> entries, PrivacyFilter filter, bool graphicsOnly = false,
        IReadOnlyCollection<string>? onlySections = null)
    {
        var all = new Dictionary<(string, string), SettingEntry>();
        foreach (var e in entries) all[(e.Section.ToLowerInvariant(), e.Key.ToLowerInvariant())] = e;

        var kept = new List<SettingEntry>();
        foreach (var e in all.Values)
        {
            if (onlySections is { Count: > 0 } && !onlySections.Contains(e.Section, StringComparer.OrdinalIgnoreCase)) continue;
            bool allowed;
            try { allowed = filter.Allows(e, graphicsOnly); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { allowed = false; }
            if (allowed) kept.Add(e with { Value = e.Value.Trim() });
        }
        file.Dropped = all.Count - kept.Count;
        file.Truncated = kept.Count > MaxEntriesPerFile;
        file.Entries = kept.OrderBy(e => e.Section, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal)
            .Take(MaxEntriesPerFile).ToList();
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Compact and deterministic. If the result would exceed <see cref="MaxJsonBytes"/>, the largest files are trimmed.</summary>
    public static string ToJson(GameSettingsSnapshot snapshot)
    {
        snapshot.Files.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
        while (true)
        {
            var json = JsonSerializer.Serialize(snapshot, Json);
            if (System.Text.Encoding.UTF8.GetByteCount(json) <= MaxJsonBytes) return json;
            var biggest = snapshot.Files.MaxBy(f => f.Entries.Count);
            if (biggest is null || biggest.Entries.Count == 0) return json;
            int keep = biggest.Entries.Count * 3 / 4;
            biggest.Entries.RemoveRange(keep, biggest.Entries.Count - keep);
            biggest.Truncated = true;
        }
    }

    public static GameSettingsSnapshot? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<GameSettingsSnapshot>(json, Json); }
        catch (JsonException) { return null; }
    }
}
