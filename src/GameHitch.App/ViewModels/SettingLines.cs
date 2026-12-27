using System.Globalization;
using System.IO;
using GameHitch.Core.Settings;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.App;

public sealed record SettingLine(SettingGroup Group, string Name, string Value, bool AsWritten);
public sealed record SettingSection(string Title, IReadOnlyList<SettingLine> Lines);
internal sealed record SavedSettingLines(CapturedSettings? Captured, IReadOnlyList<SettingLine> Lines, string Note, string EmptyTitle);

/// <summary>Settings shown in groups, in the order of their likely effect on performance.</summary>
public static class SettingLines
{
    /// <summary>A longer list shows this many and "Show all".</summary>
    public const int Shown = 12;

    public static string Title(SettingGroup group) => group switch
    {
        SettingGroup.Display => "Display", SettingGroup.Upscaling => "Upscaling", SettingGroup.FrameRate => "Frame rate",
        SettingGroup.RayTracing => "Ray tracing", SettingGroup.Preset => "Preset", SettingGroup.Shadows => "Shadows",
        SettingGroup.Lighting => "Lighting", SettingGroup.TexturesAndDetail => "Textures and detail", SettingGroup.Effects => "Effects",
        SettingGroup.Latency => "Delay and latency", _ => "Other graphics",
    };

    public static IReadOnlyList<SettingSection> Sections(IEnumerable<SettingLine> lines) =>
        lines.GroupBy(l => l.Group).OrderBy(g => g.Key).Select(g => new SettingSection(Title(g.Key), g.ToList())).ToList();

    internal static SavedSettingLines Read(AppServices services, RecordingMeta m)
    {
        var captured = CapturedSettings.Read(Path.Combine(services.Store.Root, m.Id), m.Process);
        var snapshot = captured?.Primary;
        var game = services.Games.FirstOrDefault(g => g.Id == m.GameId);
        var (items, differing) = SettingsDigest.Merge(snapshot, game is null ? null : services.ProfileFor(game));
        IReadOnlyList<SettingLine> lines = Array.Empty<SettingLine>();
        string note;
        string emptyTitle = snapshot is { Files.Count: > 0 } ? "GameHitch couldn't read this game's settings" : "GameHitch did not find this game's settings";
        if (items.Count > 0)
        {
            lines = items.Select(i => new SettingLine(i.Group, i.Name, i.Value, i.AsWritten)).ToList();
            var files = snapshot!.Files.Where(f => f.Status == SettingsFileStatus.Read && f.Entries.Count > 0).ToList();
            var names = string.Join(", ", files.Take(3).Select(f => f.Label)) + (files.Count > 3 ? $" and {files.Count - 3} more" : "");
            var saved = files.Max(f => f.ModifiedUtc) is { } t ? $", saved by the game {t.ToLocalTime().ToString("d MMM yyyy 'at' HH:mm", CultureInfo.InvariantCulture)}" : "";
            var how = SettingsHistory.How(snapshot.Method) is { } h ? $" Found using {h}." : "";
            var other = differing.Count == 0 ? "" : $" {string.Join(" and ", differing.Select(d => d.File))} held different values; the main file's are shown.";
            note = $"Read from {names}{saved}.{how}{other}";
        }
        else if ((captured?.Digest ?? m.Settings) is { Labels.Count: > 0 } old)
        {
            const string raw = " (raw)";
            lines = old.Labels.Select(kv => kv.Value.EndsWith(raw, StringComparison.Ordinal)
                    ? new SettingLine(SettingMeanings.Classify(kv.Key), kv.Key, kv.Value[..^raw.Length], true)
                    : new SettingLine(SettingMeanings.Classify(kv.Key), kv.Key, kv.Value, false))
                .OrderBy(x => x.Group).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            note = old.SourceFile is { } file ? $"Saved with this recording from {file}." : "Saved with this recording.";
        }
        else
        {
            note = snapshot is { Files.Count: > 0 } ? "File found, but unreadable. Record what you used in Notes."
                : game is null ? "Record what you used in Notes."
                : "Change one setting in the game while GameHitch looks.";
        }
        return new(captured, lines, note, emptyTitle);
    }
}
