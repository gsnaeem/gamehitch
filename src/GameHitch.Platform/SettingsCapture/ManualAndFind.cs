using System.Text.Json;
using GameHitch.Core;
using GameHitch.Core.Settings;

namespace GameHitch.Platform.SettingsCapture;

/// <summary>The answer to "can GameHitch use this file?", with a preview of exactly what it would keep.</summary>
public sealed record ManualCheck(FileProblem Problem, string Message, ChosenFile? Choice, IReadOnlyList<SettingEntry> Preview)
{
    public bool Usable => Problem == FileProblem.None;
}

/// <summary>Names, sizes and times of the files that could hold settings. It contains personal paths: keep it in memory only.</summary>
public sealed class SettingsListing
{
    internal Dictionary<string, (long Size, DateTime ModifiedUtc)> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Filtered content of the likeliest files, so changed keys can be counted afterwards.</summary>
    internal Dictionary<string, SettingsFile> Before { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Count => Files.Count;
    internal DateTime StartedUtc { get; } = DateTime.UtcNow;
    /// <summary>The file or time limit was reached, so some folders were not looked at.</summary>
    public bool Incomplete { get; internal set; }
}

/// <param name="Path">The real path, for showing to the user. Do not store or send it.</param>
/// <param name="ChangedKeys">Null when the file's earlier content was not read.</param>
public sealed record FindCandidate(string Path, ChosenFile Choice, int? ChangedKeys, int GraphicsKeys, IReadOnlyList<SettingEntry> Preview);

public sealed partial class SettingsCapturer
{
    private const int MaxListed = 200_000, MaxBaselines = 300, MaxCandidates = 5;

    public static string Explain(FileProblem p) => p switch
    {
        FileProblem.None => "GameHitch can use this file.",
        FileProblem.NotFound => "That file doesn't exist.",
        FileProblem.OutsideAllowedFolders => "That file is outside your user folders and the game's folder, so GameHitch won't read it.",
        FileProblem.CloudOnly => "That file is only in the cloud. Download it first; GameHitch won't do that for you.",
        FileProblem.Inaccessible => "That file couldn't be opened.",
        FileProblem.TooLarge => "That file is too large to be a settings file.",
        FileProblem.Binary => "That file is binary, so GameHitch can't read settings from it.",
        FileProblem.Encrypted => "That file looks encrypted or compressed, so GameHitch can't read it.",
        FileProblem.UnknownFormat => "That file isn't in a format GameHitch understands.",
        FileProblem.NoGraphicsSettings => "No graphics settings were found in that file.",
        _ => "That file can't be used.",
    };

    /// <summary>Checks a file the user picked. Call <see cref="Remember"/> to use it from now on.</summary>
    public ManualCheck CheckFile(GameRecord game, string path)
    {
        ManualCheck Refuse(FileProblem p) => new(p, Explain(p), null, Array.Empty<SettingEntry>());
        if (_resolver.Tokenise(path, game) is not { } token) return Refuse(FileProblem.OutsideAllowedFolders);
        var (file, problem) = _examiner.Examine(path, _resolver.Generalise(token), ConfigFileExaminer.EngineHint(token));
        return problem == FileProblem.None
            ? new ManualCheck(problem, Explain(problem), new ChosenFile(token, file.Format), file.Entries)
            : Refuse(problem);
    }

    public void Remember(GameRecord game, IEnumerable<ChosenFile> files) => _choices?.Set(SafeId(game.Id), files);

    public bool HasChoice(GameRecord game) => _choices?.Get(SafeId(game.Id)) is { Count: > 0 };

    /// <summary>Forgets the user's choice, so rules and the catalogue apply again.</summary>
    public void Forget(GameRecord game) => _choices?.Clear(SafeId(game.Id));

    // Large folders that never hold a game's graphics settings.
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temp", "Cache", "Caches", "Code Cache", "GPUCache", "DXCache", "GLCache", "D3DSCache", "INetCache", "CrashDumps", "Crashes", "Logs",
        "Microsoft", "Google", "Mozilla", "Packages", "Programs", "NVIDIA", "NVIDIA Corporation", "AMD", "Discord", "Spotify", "npm-cache",
        "node_modules", ".git", "GameHitch",
    };

    /// <summary>
    /// Step one of "Find it for me". After this the user changes one graphics setting and closes the game. Only lists and
    /// reads files; it never touches the game's process.
    /// </summary>
    public SettingsListing StartFind(GameRecord game, CancellationToken cancel = default)
    {
        var listing = List(game, cancel);
        var names = FolderNames(game);
        bool Related(string path) => path.Split('\\').Any(s => names.Contains(LudusaviParser.Normalise(s)));

        foreach (var path in listing.Files.Keys.Where(Related).OrderByDescending(p => listing.Files[p].ModifiedUtc).Take(MaxBaselines))
        {
            cancel.ThrowIfCancellationRequested();
            var (file, _) = _examiner.Examine(path, "", "");
            if (file.Status == SettingsFileStatus.Read) listing.Before[path] = file;
        }
        return listing;
    }

    private static List<string> FolderNames(GameRecord game) =>
        new[] { game.Name, Path.GetFileName(Path.TrimEndingDirectorySeparator(game.InstallDir)) }
            .Concat(Config.ConfigPaths.UnrealProjectNames(game))
            .Select(LudusaviParser.Normalise).Where(n => n.Length >= 3).Distinct().ToList();

    /// <summary>Folders named after the game, up to two levels down ("Studio/Game"), so a time limit cannot cut them off.</summary>
    private IEnumerable<string> RelatedFolders(GameRecord game)
    {
        var names = FolderNames(game);
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 1,
            AttributesToSkip = FileAttributes.ReparsePoint };
        return FindRoots(game).SelectMany(root => Directory.EnumerateDirectories(root, "*", options).Take(5000))
            .Where(d => names.Contains(LudusaviParser.Normalise(Path.GetFileName(d)))).Take(20).ToList();
    }

    private SettingsListing List(GameRecord game, CancellationToken cancel)
    {
        var listing = new SettingsListing();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var root in RelatedFolders(game).Concat(FindRoots(game)))
        {
            var queue = new Queue<(DirectoryInfo, int)>();
            queue.Enqueue((new DirectoryInfo(root), 0));
            while (queue.Count > 0 && listing.Files.Count < MaxListed && clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                cancel.ThrowIfCancellationRequested();
                var (dir, depth) = queue.Dequeue();
                try
                {
                    foreach (var entry in dir.EnumerateFileSystemInfos())
                    {
                        if (entry.LinkTarget is not null) continue;
                        if (entry is DirectoryInfo sub) { if (depth < 6 && !SkippedFolders.Contains(sub.Name)) queue.Enqueue((sub, depth + 1)); }
                        else if (entry is FileInfo f && ConfigFileExaminer.IsCandidateName(f.Name) && f.Length <= ConfigFileExaminer.MaxBytes
                                 && listing.Files.Count < MaxListed)
                            listing.Files[f.FullName] = (f.Length, f.LastWriteTimeUtc);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            listing.Incomplete |= queue.Count > 0;
        }
        return listing;
    }

    private IEnumerable<string> FindRoots(GameRecord game) =>
        new[] { _folders.SavedGames, _folders.Documents, _folders.LocalLow, _folders.LocalAppData, _folders.AppData, game.InstallDir }
            .Where(d => !string.IsNullOrEmpty(d) && !d.StartsWith(@"\\") && Path.IsPathFullyQualified(d)
                        && Path.TrimEndingDirectorySeparator(d).Length > 3 && Directory.Exists(d))
            .Select(d => d!).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Step two: the few files that changed and hold graphics settings, best first, for the user to confirm.</summary>
    public IReadOnlyList<FindCandidate> FinishFind(GameRecord game, SettingsListing before, CancellationToken cancel = default)
    {
        var after = List(game, cancel);
        // "Not listed before" only counts for files written since: a cut-off listing must not invent new files.
        var since = before.StartedUtc.AddSeconds(-2);
        var changed = after.Files.Where(f => before.Files.TryGetValue(f.Key, out var old) ? old != f.Value : f.Value.ModifiedUtc >= since)
            .OrderByDescending(f => f.Value.ModifiedUtc).Take(200);

        var found = new List<FindCandidate>();
        foreach (var (path, _) in changed)
        {
            cancel.ThrowIfCancellationRequested();
            if (_resolver.Tokenise(path, game) is not { } token) continue;
            var (file, problem) = _examiner.Examine(path, _resolver.Generalise(token), ConfigFileExaminer.EngineHint(token));
            if (problem != FileProblem.None) continue;

            int? keys = null;
            if (before.Before.TryGetValue(path, out var old))
            {
                var was = old.Entries.ToDictionary(e => (e.Section, e.Key), e => e.Value);
                keys = file.Entries.Count(e => !SettingsComparer.IsNoise(e.Key)
                                               && (!was.TryGetValue((e.Section, e.Key), out var v) || !SettingsComparer.SameValue(v, e.Value)));
            }
            else if (!before.Files.ContainsKey(path)) keys = ConfigFileExaminer.GraphicsKeys(file);
            // Without its earlier content, a single graphics-sounding key is not evidence of a settings file.
            else if (ConfigFileExaminer.GraphicsKeys(file) < 3) continue;
            found.Add(new FindCandidate(path, new ChosenFile(token, file.Format), keys, ConfigFileExaminer.GraphicsKeys(file), file.Entries));
        }

        // Files known to have changed graphics keys, then unread ones, then ones saved without a graphics change.
        return found.OrderByDescending(c => c.ChangedKeys switch { null => 1, 0 => 0, _ => 2 })
            .ThenByDescending(c => c.ChangedKeys ?? 0).ThenByDescending(c => c.GraphicsKeys).Take(MaxCandidates).ToList();
    }

    /// <summary>
    /// A rule for this game to paste into a GitHub issue: title, store id, generalised path and format. No values and no
    /// user names; show it to the user before it goes anywhere.
    /// </summary>
    public string? ShareRule(GameRecord game)
    {
        var chosen = _choices?.Get(SafeId(game.Id));
        if (chosen is null || chosen.Count == 0) return null;
        var title = _forbidden.Any(f => game.Name.Contains(f, StringComparison.OrdinalIgnoreCase)) || game.Name.IndexOfAny(new[] { '\\', '/', '@' }) >= 0
            ? "(title removed)" : game.Name;
        bool publicId = game.Store is Store.Steam or Store.Gog or Store.Epic && game.StoreAppId.All(char.IsAsciiLetterOrDigit);
        var rule = new Dictionary<string, object>
        {
            ["title"] = title,
            ["store"] = game.Store.ToString(),
            ["storeId"] = publicId ? game.StoreAppId : "",
            ["files"] = chosen.Select(c => new Dictionary<string, string>
            {
                ["path"] = _resolver.Generalise(c.Path), ["format"] = c.Format.ToString(),
            }).ToList(),
        };
        return JsonSerializer.Serialize(rule, new JsonSerializerOptions { WriteIndented = true });
    }
}
