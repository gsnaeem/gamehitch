using System.Runtime.InteropServices;
using GameHitch.Core;
using GameHitch.Core.Profiles;

namespace GameHitch.Platform.Config;

public sealed record ResolvedFile(ProfileFile File, string Path);

public sealed record ProfileBinding(GameProfile Profile, IReadOnlyList<ResolvedFile> Files);

public sealed class ProfileRepository
{
    public List<GameProfile> Profiles { get; } = new();
    public List<string> LoadErrors { get; } = new();

    /// <summary>The profiles this installation uses: the bundled ones and the user's own.</summary>
    public static ProfileRepository Installed() => new(AppPaths.BundledProfiles, AppPaths.UserProfiles);

    public ProfileRepository(params string[] dirs)
    {
        // Later directories override earlier ones with the same profile id (user profiles override bundled ones).
        var byId = new Dictionary<string, GameProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs.Where(Directory.Exists))
            foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
            {
                try { var p = GameProfile.Load(f); byId[p.Id] = p; }
                catch (Exception ex) { LoadErrors.Add($"{System.IO.Path.GetFileName(f)}: {ex.Message}"); }
            }
        Profiles.AddRange(byId.Values);
        // Specific profiles must be tried before the engine-generic fallback.
        Profiles.Sort((a, b) => Specificity(b).CompareTo(Specificity(a)));
    }

    private static int Specificity(GameProfile p) =>
        (p.Match.SteamAppId is not null ? 4 : 0) + (p.Match.EpicAppName is not null ? 4 : 0) + (p.Match.NameContains.Count > 0 ? 3 : 0) + (p.Match.ExeNames.Count > 0 ? 2 : 0);

    /// <summary>First profile that matches AND whose config files can be found on disk.</summary>
    public ProfileBinding? Bind(GameRecord g)
    {
        foreach (var p in Profiles.Where(p => Matches(p, g)))
        {
            var files = ConfigPaths.Resolve(p, g);
            if (files is not null) return new ProfileBinding(p, files);
        }
        return null;
    }

    public static bool Matches(GameProfile p, GameRecord g)
    {
        var m = p.Match;
        if (m.SteamAppId is not null) return g.Store == Store.Steam && g.StoreAppId == m.SteamAppId;
        if (m.EpicAppName is not null) return g.Store == Store.Epic && string.Equals(g.StoreAppId, m.EpicAppName, StringComparison.OrdinalIgnoreCase);
        if (m.NameContains.Count > 0) return m.NameContains.Any(n => g.Name.Contains(n, StringComparison.OrdinalIgnoreCase));
        if (m.ExeNames.Count > 0 && g.ExeNames.Any(e => m.ExeNames.Contains(e, StringComparer.OrdinalIgnoreCase))) return true;
        return m.ExeGlobs.Count > 0 && g.ExeNames.Any(e => m.ExeGlobs.Any(gl => Glob(e, gl)));
    }

    private static bool Glob(string name, string pattern)
    {
        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}

public static class ConfigPaths
{
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
    private static readonly Guid SavedGames = new("4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4");

    public static string SavedGamesDir()
    {
        try
        {
            if (SHGetKnownFolderPath(SavedGames, 0, IntPtr.Zero, out var p) == 0)
            {
                var s = Marshal.PtrToStringUni(p)!; Marshal.FreeCoTaskMem(p); return s;
            }
        }
        catch { }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
    }

    /// <summary>All files of the profile must exist, otherwise the profile is not usable for this game (null).</summary>
    public static List<ResolvedFile>? Resolve(GameProfile p, GameRecord g)
    {
        var result = new List<ResolvedFile>();
        foreach (var f in p.Config.Files)
        {
            var path = ResolveOne(f.PathTemplate, g);
            if (path is null) return null;
            result.Add(new ResolvedFile(f, path));
        }
        return result;
    }

    private static string? ResolveOne(string template, GameRecord g)
    {
        string t = template
            .Replace("{InstallDir}", g.InstallDir)
            .Replace("{Documents}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
            .Replace("{SavedGames}", SavedGamesDir());
        t = Environment.ExpandEnvironmentVariables(t);

        var candidates = t.Contains("{Project}") ? UnrealProjectNames(g).Select(n => t.Replace("{Project}", n)) : new[] { t };
        foreach (var c in candidates)
        {
            if (!c.Contains('*') && !c.Contains('?')) { if (File.Exists(c)) return c; continue; }
            var dirPattern = System.IO.Path.GetDirectoryName(c)!;
            // wildcard may be in a directory segment (…\Config\*\GameUserSettings.ini) – expand segment by segment
            var hit = Expand(c).Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (hit is not null) return hit;
        }
        return null;
    }

    private static IEnumerable<string> Expand(string pattern)
    {
        var parts = pattern.Split('\\');
        IEnumerable<string> cur = new[] { parts[0] + "\\" };
        foreach (var part in parts.Skip(1))
        {
            var next = new List<string>();
            foreach (var c in cur)
            {
                if (!Directory.Exists(c)) continue;
                try
                {
                    if (part.Contains('*') || part.Contains('?'))
                        next.AddRange(Directory.EnumerateFileSystemEntries(c, part));
                    else next.Add(System.IO.Path.Combine(c, part));
                }
                catch { }
            }
            cur = next;
        }
        return cur;
    }

    /// <summary>Unreal's ProjectName: sub-folders of the install dir that contain Binaries\Win64, plus the shipping exe prefix.</summary>
    public static IEnumerable<string> UnrealProjectNames(GameRecord g)
    {
        var names = new List<string>();
        try
        {
            foreach (var d in Directory.EnumerateDirectories(g.InstallDir))
                if (Directory.Exists(System.IO.Path.Combine(d, "Binaries", "Win64")) && !System.IO.Path.GetFileName(d).Equals("Engine", StringComparison.OrdinalIgnoreCase))
                    names.Add(System.IO.Path.GetFileName(d));
            var shallow = Directory.Exists(System.IO.Path.Combine(g.InstallDir, "Binaries", "Win64"));
            if (shallow) names.Add(System.IO.Path.GetFileName(g.InstallDir.TrimEnd('\\')));
        }
        catch { }
        foreach (var e in g.ExeNames)
        {
            int i = e.IndexOf("-Win64-Shipping", StringComparison.OrdinalIgnoreCase);
            if (i < 0) i = e.IndexOf("-WinGDK-Shipping", StringComparison.OrdinalIgnoreCase);
            if (i > 0) names.Add(e[..i]);
        }
        names.Add(g.Name.Replace(" ", ""));
        return names.Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
