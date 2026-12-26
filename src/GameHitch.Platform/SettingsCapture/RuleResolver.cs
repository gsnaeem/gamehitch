using GameHitch.Core;
using GameHitch.Platform.Config;

namespace GameHitch.Platform.SettingsCapture;

/// <summary>A file a rule matched. <paramref name="Label"/> is safe to store; <paramref name="Path"/> is not.</summary>
public sealed record LocatedFile(FileRule Rule, string Path, string Label, bool IsFolder = false);

/// <summary>Expands rule paths without ever leaving the user's folders or the game's install folder.</summary>
public sealed class RuleResolver(UserFolders folders, IReadOnlyList<string> forbidden)
{
    private const int MaxFilesPerRule = 4, MaxEntriesPerFolder = 200;

    private static readonly HashSet<string> SafeFolderNames = new(StringComparer.OrdinalIgnoreCase)
        { "Windows", "WindowsNoEditor", "WindowsClient", "WinGDK", "steam", "base", "settings", "local", "profile", "cfg" };

    private Dictionary<string, string?> Roots(GameRecord g) => new(StringComparer.Ordinal)
    {
        ["{UserProfile}"] = folders.UserProfile, ["{Documents}"] = folders.Documents, ["{SavedGames}"] = folders.SavedGames,
        ["{LocalAppData}"] = folders.LocalAppData, ["{AppData}"] = folders.AppData, ["{LocalLow}"] = folders.LocalLow,
        ["{InstallDir}"] = g.InstallDir,
    };

    /// <summary>A usable root is a local folder below a drive: never a whole drive or a network share.</summary>
    private static string? Root(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || dir.StartsWith(@"\\") || !Path.IsPathFullyQualified(dir)) return null;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        return full.Length > 3 && !full.StartsWith(@"\\") ? full : null;
    }

    private static bool Under(string path, string root) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || path.Equals(root, StringComparison.OrdinalIgnoreCase);

    /// <param name="allowFolders">Catalogue entries may name a folder, including the install folder itself.</param>
    public IReadOnlyList<LocatedFile> Locate(FileRule rule, GameRecord game, bool allowFolders = false)
    {
        var parts = rule.Path.Split('/', '\\');
        var roots = Roots(game);
        if (parts.Length < (allowFolders ? 1 : 2) || !roots.TryGetValue(parts[0], out var dir) || Root(dir) is not { } root) return Array.Empty<LocatedFile>();
        var allowed = roots.Values.Select(Root).OfType<string>().ToList();

        var found = new List<(string path, string label)> { (root, parts[0]) };
        for (int i = 1; i < parts.Length; i++)
        {
            bool leaf = i == parts.Length - 1;
            var next = new List<(string, string)>();
            foreach (var (at, label) in found)
                foreach (var segment in Substitute(parts[i], game))
                {
                    if (segment is "" or "." or ".." || segment.Contains('?') || segment.Contains(':')
                        || segment.IndexOfAny(new[] { '/', '\\' }) >= 0) continue;
                    try
                    {
                        if (!segment.Contains('*'))
                        {
                            var p = Path.Combine(at, segment);
                            if (leaf ? File.Exists(p) || allowFolders && Directory.Exists(p) : Directory.Exists(p)) next.Add((p, $"{label}/{segment}"));
                            continue;
                        }
                        if (!Directory.Exists(at)) continue;
                        var options = new EnumerationOptions { MatchType = MatchType.Simple, IgnoreInaccessible = true };
                        var hits = !leaf ? Directory.EnumerateDirectories(at, segment, options)
                            : allowFolders ? Directory.EnumerateFileSystemEntries(at, segment, options) : Directory.EnumerateFiles(at, segment, options);
                        foreach (var hit in hits.Take(MaxEntriesPerFolder))
                            next.Add((hit, $"{label}/{LabelFor(Path.GetFileName(hit), segment, leaf, game)}"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
            found = next.DistinctBy(x => x.Item1, StringComparer.OrdinalIgnoreCase).Take(MaxEntriesPerFolder).ToList();
        }

        return found.Where(f => Under(Path.GetFullPath(f.path), root) && LinksStayInside(f.path, root, allowed))
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f.path)).Take(MaxFilesPerRule)
            .OrderBy(f => f.path, StringComparer.OrdinalIgnoreCase)
            .Select(f => new LocatedFile(rule, f.path, f.label, Directory.Exists(f.path))).ToList();
    }

    /// <summary>A full path written from a folder token, or null if it is outside every allowed folder or reached through a
    /// link that leaves them. The most specific folder wins.</summary>
    public string? Tokenise(string path, GameRecord game)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\") || !Path.IsPathFullyQualified(path)) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
        if (full.IndexOf(':', 2) >= 0) return null;                  // alternate data streams and devices

        var roots = Roots(game).Select(r => (token: r.Key, dir: Root(r.Value))).Where(r => r.dir is not null).ToList();
        var best = roots.Where(r => Under(full, r.dir!) && full.Length > r.dir!.Length).OrderByDescending(r => r.dir!.Length).FirstOrDefault();
        if (best.dir is null || !LinksStayInside(full, best.dir, roots.Select(r => r.dir!).ToList())) return null;
        return best.token + "/" + full[(best.dir.Length + 1)..].Replace('\\', '/');
    }

    private static readonly HashSet<string> AccountContainers = new(StringComparer.OrdinalIgnoreCase)
        { "users", "user", "profiles", "accounts", "userdata", "savegames", "players" };

    /// <summary>Replaces folder and file names that look like they identify a person with "*".</summary>
    public string Generalise(string tokenPath)
    {
        var parts = tokenPath.Split('/');
        for (int i = 1; i < parts.Length; i++)
        {
            bool leaf = i == parts.Length - 1;
            bool personal = forbidden.Any(f => parts[i].Contains(f, StringComparison.OrdinalIgnoreCase)) || LooksLikeId(parts[i])
                            || (!leaf && AccountContainers.Contains(parts[i - 1]) && !SafeFolderNames.Contains(parts[i]));
            if (personal) parts[i] = leaf && Path.GetExtension(parts[i]) is { Length: > 1 and <= 8 } ext ? "*" + ext : "*";
        }
        return string.Join('/', parts);
    }

    private static bool LooksLikeId(string s)
    {
        int digits = 0, hex = 0; bool hexDigit = false;
        foreach (var c in s)
        {
            digits = char.IsAsciiDigit(c) ? digits + 1 : 0;
            if (char.IsAsciiHexDigit(c)) { hex++; hexDigit |= char.IsAsciiDigit(c); }
            else if (c != '-') { hex = 0; hexDigit = false; }
            if (digits >= 5 || c == '@' || (hex >= 12 && hexDigit)) return true;
        }
        return false;
    }

    /// <summary>A symlink or junction below the root must not lead out of the allowed folders.</summary>
    private static bool LinksStayInside(string path, string root, List<string> allowed)
    {
        try
        {
            FileSystemInfo info = new FileInfo(path);
            while (info.FullName.Length > root.Length)
            {
                if (info.LinkTarget is not null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is null || !allowed.Any(a => Under(target.FullName, a))) return false;
                }
                var parent = Path.GetDirectoryName(info.FullName);
                if (parent is null) return false;
                info = new DirectoryInfo(parent);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static IEnumerable<string> Substitute(string part, GameRecord g)
    {
        if (part.Contains("{Project}"))
            return ConfigPaths.UnrealProjectNames(g).SelectMany(n => Names(n)).Select(n => part.Replace("{Project}", n)).Distinct(StringComparer.OrdinalIgnoreCase);
        if (part.Contains("{GameName}"))
            return Names(g.Name).Select(n => part.Replace("{GameName}", n)).Distinct(StringComparer.OrdinalIgnoreCase);
        return new[] { part };
    }

    /// <summary>A game name as folders usually spell it: without trademark signs or characters Windows rejects.</summary>
    private static IEnumerable<string> Names(string name)
    {
        var clean = new string(name.Where(c => c is not ('™' or '®' or '©') && !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim().TrimEnd('.');
        if (clean.Length == 0 || clean.Contains('*')) yield break;
        yield return clean;
        if (clean.Contains(' ')) yield return clean.Replace(" ", "");
    }

    /// <summary>The label of a file found by looking inside a catalogued folder. Folder names below it can be anything the
    /// user or the game chose, so only known ones are kept.</summary>
    public string LabelBelow(string folderLabel, string folder, string file, GameRecord game)
    {
        var parts = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar);
        for (int i = 0; i < parts.Length; i++) parts[i] = LabelFor(parts[i], "*", leaf: i == parts.Length - 1, game);
        return folderLabel + "/" + string.Join('/', parts);
    }

    /// <summary>Folder names found by wildcard can be account ids or player names, so only known ones appear in labels.</summary>
    private string LabelFor(string actual, string pattern, bool leaf, GameRecord game)
    {
        if (forbidden.Any(f => actual.Contains(f, StringComparison.OrdinalIgnoreCase))) return pattern;
        if (!leaf) return SafeFolderNames.Contains(actual) || Names(game.Name).Contains(actual, StringComparer.OrdinalIgnoreCase) ? actual : pattern;
        return LooksLikeId(actual) ? pattern : actual;
    }
}
