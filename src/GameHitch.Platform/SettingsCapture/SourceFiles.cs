using System.Runtime.CompilerServices;
using GameHitch.Core;
using GameHitch.Core.Settings;

namespace GameHitch.Platform.SettingsCapture;

/// <summary>A file a snapshot was read from. <paramref name="Path"/> and <paramref name="Root"/> are personal: never store or send them.</summary>
/// <param name="Root">The user folder or install folder it lies under. Links below it are not followed when writing.</param>
public sealed record SourceFile(string Label, string Engine, SettingsFormat Format, string Path, string Root, bool InInstallDir);

public sealed partial class SettingsCapturer
{
    // Which file each snapshot entry was read from. Registry entries have none, so they can never be written.
    private readonly ConditionalWeakTable<SettingsFile, string> _located = new();

    /// <summary>The files behind <see cref="Capture"/>, found the same way, with their real places.</summary>
    public IReadOnlyList<SourceFile> LocateFiles(GameRecord game)
    {
        static string? Folder(string? d)
        {
            if (string.IsNullOrWhiteSpace(d) || d.StartsWith(@"\\") || !System.IO.Path.IsPathFullyQualified(d)) return null;
            var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(d));
            return full.Length > 3 ? full : null;
        }
        static bool Under(string path, string? root) => root is not null && path.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase);

        var install = Folder(game.InstallDir);
        var roots = new[] { _folders.UserProfile, _folders.Documents, _folders.SavedGames, _folders.LocalAppData, _folders.AppData, _folders.LocalLow }
            .Select(Folder).Append(install).OfType<string>().ToList();

        var result = new List<SourceFile>();
        foreach (var file in Capture(game).Files)
        {
            if (!_located.TryGetValue(file, out var path)) continue;
            var root = roots.Where(r => Under(path, r)).MaxBy(r => r.Length);
            if (root is not null) result.Add(new SourceFile(file.Label, file.Engine, file.Format, path, root, Under(path, install)));
        }
        return result;
    }
}
