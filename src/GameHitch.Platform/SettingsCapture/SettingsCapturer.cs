using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GameHitch.Core;
using GameHitch.Core.Settings;

namespace GameHitch.Platform.SettingsCapture;

/// <summary>
/// Takes a filtered, read-only snapshot of one game's settings. Nothing is written, nothing is logged, the network is not
/// used and <see cref="Capture"/> does not throw.
/// </summary>
public sealed partial class SettingsCapturer
{
    private const int MaxFiles = 8;
    // Offline, recall-on-open and recall-on-data-access: a cloud placeholder that reading would download.
    private const FileAttributes CloudOnly = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private readonly LocationRules _rules;
    private readonly ICurrentUserRegistry _registry;
    private readonly PrivacyFilter _filter;
    private readonly RuleResolver _resolver;
    private readonly IReadOnlyList<string> _forbidden;
    private readonly ParseLimits _limits = new();
    private readonly UserFolders _folders;
    private readonly ConfigFileExaminer _examiner;
    private readonly UserChoiceStore? _choices;
    private readonly LudusaviCatalogue? _catalogue;

    public SettingsCapturer(LocationRules? rules = null, UserFolders? folders = null, ICurrentUserRegistry? registry = null,
        IEnumerable<string>? forbidden = null, UserChoiceStore? choices = null, LudusaviCatalogue? catalogue = null)
    {
        _choices = choices;
        _catalogue = catalogue;
        _rules = rules ?? LocationRules.BuiltIn();
        folders ??= UserFolders.FromSystem();
        _folders = folders;
        _registry = registry ?? new CurrentUserRegistry();
        _forbidden = (forbidden ?? new[]
        {
            Environment.UserName, Environment.MachineName, Path.GetFileName(folders.UserProfile ?? ""),
        }).Where(s => s.Length >= 3).ToList();
        _filter = new PrivacyFilter(_forbidden);
        _resolver = new RuleResolver(folders, _forbidden);
        _examiner = new ConfigFileExaminer(_filter);
    }

    /// <summary>
    /// Layers, first success wins: the user's choice, the built-in game rules, the engine rules, then the downloaded
    /// catalogue (only if one was passed in). Success means at least one file that could be read; if no layer manages that,
    /// the first files found are returned so the reason can be shown.
    /// </summary>
    public GameSettingsSnapshot Capture(GameRecord game)
    {
        var snapshot = new GameSettingsSnapshot { GameId = SafeId(game.Id), CapturedUtc = DateTime.UtcNow };
        foreach (var (method, layer) in new (DiscoveryMethod, Action<GameSettingsSnapshot, GameRecord>)[]
                 {
                     (DiscoveryMethod.UserChoice, FromChoice), (DiscoveryMethod.KnownGameRule, FromGameRules),
                     (DiscoveryMethod.EngineRule, FromEngineRules), (DiscoveryMethod.Catalogue, FromCatalogue),
                 })
        {
            var attempt = new GameSettingsSnapshot { GameId = snapshot.GameId, CapturedUtc = snapshot.CapturedUtc, Method = method };
            // A settings snapshot must never break a recording, and an exception message could quote private text.
            try { layer(attempt, game); }
            catch { }
            if (attempt.Files.Count == 0) continue;
            bool readable = attempt.Files.Any(f => f.Status == SettingsFileStatus.Read && f.Entries.Count > 0);
            if (readable || snapshot.Files.Count == 0) snapshot = attempt;
            if (readable) break;
        }
        snapshot.Files.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
        return snapshot;
    }

    private void FromChoice(GameSettingsSnapshot snapshot, GameRecord game)
    {
        int rank = 0;
        foreach (var chosen in _choices?.Get(snapshot.GameId) ?? Array.Empty<ChosenFile>())
        {
            foreach (var file in _resolver.Locate(new FileRule { Path = chosen.Path, Format = chosen.Format }, game))
            {
                var examined = _examiner.Examine(file.Path, _resolver.Generalise(chosen.Path), ConfigFileExaminer.EngineHint(chosen.Path), chosen.Format).file;
                examined.Rank = rank;
                _located.AddOrUpdate(examined, file.Path);
                Add(snapshot, examined);
            }
            rank++;
        }
    }

    private void FromGameRules(GameSettingsSnapshot snapshot, GameRecord game)
    {
        var name = Compact(game.Name);
        AddFiles(snapshot, _rules.Games.Where(r =>
            (game.Store == Store.Steam && r.SteamAppIds.Contains(game.StoreAppId)) || r.Names.Any(n => name.Contains(n, StringComparison.Ordinal))
            || r.Exes.Any(x => game.ExeNames.Contains(x, StringComparer.OrdinalIgnoreCase)))
            .SelectMany(r => r.Files).ToList(), game);
    }

    private void FromEngineRules(GameSettingsSnapshot snapshot, GameRecord game)
    {
        bool unknown = game.Engine is "" or "Unknown";
        var engines = _rules.Engines.Where(e => unknown || e.Detect.Contains(game.Engine, StringComparer.OrdinalIgnoreCase)).ToList();
        AddFiles(snapshot, engines.SelectMany(e => e.Files).ToList(), game);
        if (engines.Any(e => e.UnityRegistry)) AddUnity(snapshot, game);
    }

    private void FromCatalogue(GameSettingsSnapshot snapshot, GameRecord game)
    {
        if (_catalogue?.Match(game) is not { } entry) return;

        var candidates = new List<(SettingsFile file, FileProblem problem, int needed)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var catalogued in entry.Paths)
        {
            if (LudusaviCatalogue.ToRulePath(catalogued) is not { } path) continue;
            foreach (var hit in _resolver.Locate(new FileRule { Path = path }, game, allowFolders: true))
            {
                // A named file needs fewer graphics keys to be believed than one picked out of a folder.
                var files = hit.IsFolder ? ConfigFileExaminer.Files(hit.Path).Select(f => f.FullName) : new[] { hit.Path };
                foreach (var full in files)
                {
                    if (seen.Count >= 120 || bytes > 8 * 1024 * 1024 || !seen.Add(full) || _resolver.Tokenise(full, game) is not { } token) continue;
                    var label = hit.IsFolder ? _resolver.LabelBelow(hit.Label, hit.Path, full, game) : hit.Label;
                    var (file, problem) = _examiner.Examine(full, label, ConfigFileExaminer.EngineHint(token));
                    bytes += new FileInfo(full).Length;
                    _located.AddOrUpdate(file, full);
                    candidates.Add((file, problem, hit.IsFolder ? 3 : 2));
                }
            }
        }

        var good = candidates.Where(c => c.problem == FileProblem.None && ConfigFileExaminer.GraphicsKeys(c.file) >= c.needed)
            .OrderByDescending(c => ConfigFileExaminer.GraphicsKeys(c.file)).ThenByDescending(c => c.file.ModifiedUtc).Take(3);
        foreach (var c in good) Add(snapshot, c.file);

        foreach (var key in entry.RegistryKeys.Take(4))
            if (LudusaviCatalogue.ToUserSubKey(key) is { } subKey)
                AddRegistry(snapshot, subKey, "{Registry}/" + subKey["Software\\".Length..].Replace('\\', '/'), "", minimum: 3);

        // Nothing usable: report one unreadable file, so the player can be told why.
        if (snapshot.Files.Count == 0 && candidates.FirstOrDefault(c => c.file.Status != SettingsFileStatus.Read).file is { } unreadable)
            Add(snapshot, unreadable);
    }

    private static void Add(GameSettingsSnapshot snapshot, SettingsFile file)
    {
        if (snapshot.Files.Count >= MaxFiles) return;
        var label = file.Label;
        for (int n = 2; snapshot.Files.Any(f => f.Label == file.Label); n++) file.Label = $"{label} #{n}";
        snapshot.Files.Add(file);
    }

    private void AddFiles(GameSettingsSnapshot snapshot, List<FileRule> rules, GameRecord game)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int rank = 0; rank < rules.Count; rank++)
        {
            var rule = rules[rank];
            IReadOnlyList<LocatedFile> located;
            try { located = _resolver.Locate(rule, game); }
            catch { continue; }
            foreach (var file in located)
            {
                if (snapshot.Files.Count >= MaxFiles) return;
                if (!seen.Add(file.Path)) continue;
                var label = file.Label;
                for (int n = 2; snapshot.Files.Any(f => f.Label == label); n++) label = $"{file.Label} #{n}";
                var read = Read(file, label);
                read.Rank = rank;
                _located.AddOrUpdate(read, file.Path);
                snapshot.Files.Add(read);
            }
        }
    }

    private SettingsFile Read(LocatedFile file, string label)
    {
        var rule = file.Rule;
        var result = new SettingsFile { Label = label, Engine = rule.Engine, Format = rule.Format, Status = SettingsFileStatus.Inaccessible };
        try
        {
            var info = new FileInfo(file.Path);
            result.ModifiedUtc = info.LastWriteTimeUtc;
            if ((info.Attributes & CloudOnly) != 0) return result;
            using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > _limits.MaxBytes) { result.Status = SettingsFileStatus.TooLarge; return result; }
            var bytes = new byte[stream.Length];
            int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return SnapshotBuilder.Build(label, rule.Engine, rule.Format, bytes.AsSpan(0, read), info.LastWriteTimeUtc, _filter,
                rule.GraphicsOnly, rule.Sections, _limits);
        }
        catch { return result; }
    }

    [GeneratedRegex("_h[0-9]+$")]
    private static partial Regex UnityHash();

    /// <summary>Unity keeps PlayerPrefs in HKCU\Software\Company\Product; both names are in the game's app.info.</summary>
    private void AddUnity(GameSettingsSnapshot snapshot, GameRecord game)
    {
        try
        {
            if (string.IsNullOrEmpty(game.InstallDir) || game.InstallDir.StartsWith(@"\\")) return;
            var info = Directory.EnumerateDirectories(game.InstallDir, "*_Data").Select(d => Path.Combine(d, "app.info")).FirstOrDefault(File.Exists);
            if (info is null || new FileInfo(info).Length > 4096) return;
            var lines = File.ReadAllLines(info);
            if (lines.Length < 2 || lines.Take(2).Any(l => l.Trim().Length == 0 || l.Contains('\\') || l.Contains('/'))) return;
            var company = lines[0].Trim(); var product = lines[1].Trim();
            bool personal = _forbidden.Any(f => (company + "/" + product).Contains(f, StringComparison.OrdinalIgnoreCase));
            AddRegistry(snapshot, $@"Software\{company}\{product}",
                personal ? "{Registry}/UnityPrefs" : $"{{Registry}}/{company}/{product}", "unity", minimum: 0);
        }
        catch { }
    }

    private void AddRegistry(GameSettingsSnapshot snapshot, string subKey, string label, string engine, int minimum)
    {
        var values = _registry.Read(subKey);
        if (values is null) return;

        var entries = new List<SettingEntry>();
        var all = new StringBuilder();
        foreach (var (rawName, value) in values.OrderBy(v => v.Name, StringComparer.Ordinal))
        {
            var text = value switch
            {
                int i => i.ToString(), long l => l.ToString(), string s => s,
                byte[] b => Printable(b), _ => null,
            };
            all.Append(rawName).Append('=').Append(text).Append('\n');
            entries.Add(new SettingEntry("", UnityHash().Replace(rawName, ""), text ?? ""));
        }

        var file = new SettingsFile
        {
            Label = _forbidden.Any(f => label.Contains(f, StringComparison.OrdinalIgnoreCase)) ? "{Registry}/settings" : label,
            Engine = engine, Format = SettingsFormat.UnityPrefs, Status = SettingsFileStatus.Read,
            Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())))[..16],
        };
        SnapshotBuilder.Fill(file, entries, _filter);
        if (file.Entries.Count >= minimum) Add(snapshot, file);
    }

    /// <summary>Unity stores strings as null-terminated bytes. Anything else is binary and left alone.</summary>
    private static string? Printable(byte[] b)
    {
        var end = b.Length > 0 && b[^1] == 0 ? b.Length - 1 : b.Length;
        return end <= 256 && b.Take(end).All(c => c is >= 0x20 and < 0x7F) ? Encoding.ASCII.GetString(b, 0, end) : null;
    }

    private static string Compact(string s) => new(s.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Manually added games may have a path in their id; store a hash of it instead.</summary>
    private string SafeId(string id) =>
        id.IndexOfAny(new[] { '\\', '/' }) < 0 && !_forbidden.Any(f => id.Contains(f, StringComparison.OrdinalIgnoreCase))
            ? id
            : "hashed:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToLowerInvariant())))[..16];
}
