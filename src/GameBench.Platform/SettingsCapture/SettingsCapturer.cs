using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GameBench.Core;
using GameBench.Core.Settings;

namespace GameBench.Platform.SettingsCapture;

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

    public SettingsCapturer(LocationRules? rules = null, UserFolders? folders = null, ICurrentUserRegistry? registry = null,
        IEnumerable<string>? forbidden = null)
    {
        _rules = rules ?? LocationRules.BuiltIn();
        folders ??= UserFolders.FromSystem();
        _registry = registry ?? new CurrentUserRegistry();
        _forbidden = (forbidden ?? new[]
        {
            Environment.UserName, Environment.MachineName, Path.GetFileName(folders.UserProfile ?? ""),
        }).Where(s => s.Length >= 3).ToList();
        _filter = new PrivacyFilter(_forbidden);
        _resolver = new RuleResolver(folders, _forbidden);
    }

    public GameSettingsSnapshot Capture(GameRecord game)
    {
        var snapshot = new GameSettingsSnapshot { GameId = SafeId(game.Id), CapturedUtc = DateTime.UtcNow };
        try
        {
            var name = Compact(game.Name);
            var specific = _rules.Games.Where(r =>
                (game.Store == Store.Steam && r.SteamAppIds.Contains(game.StoreAppId)) || r.Names.Any(n => name.Contains(n, StringComparison.Ordinal)))
                .SelectMany(r => r.Files).ToList();
            AddFiles(snapshot, specific, game);

            // Engine rules only when no game rule found anything.
            if (snapshot.Files.Count == 0)
            {
                bool unknown = game.Engine is "" or "Unknown";
                var engines = _rules.Engines.Where(e => unknown || e.Detect.Contains(game.Engine, StringComparer.OrdinalIgnoreCase)).ToList();
                AddFiles(snapshot, engines.SelectMany(e => e.Files).ToList(), game);
                if (engines.Any(e => e.UnityRegistry)) AddUnity(snapshot, game);
            }
        }
        catch { /* A settings snapshot must never break a recording, and the message could quote private text. */ }
        snapshot.Files.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));
        return snapshot;
    }

    private void AddFiles(GameSettingsSnapshot snapshot, List<FileRule> rules, GameRecord game)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            IReadOnlyList<LocatedFile> located;
            try { located = _resolver.Locate(rule, game); }
            catch { continue; }
            foreach (var file in located)
            {
                if (snapshot.Files.Count >= MaxFiles) return;
                if (!seen.Add(file.Path)) continue;
                var label = file.Label;
                for (int n = 2; snapshot.Files.Any(f => f.Label == label); n++) label = $"{file.Label} #{n}";
                snapshot.Files.Add(Read(file, label));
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
            var values = _registry.Read($@"Software\{company}\{product}");
            if (values is null) return;

            var entries = new List<SettingEntry>();
            var all = new StringBuilder();
            foreach (var (rawName, value) in values.OrderBy(v => v.Name, StringComparer.Ordinal))
            {
                var key = UnityHash().Replace(rawName, "");
                var text = value switch
                {
                    int i => i.ToString(), long l => l.ToString(), string s => s,
                    byte[] b => Printable(b), _ => null,
                };
                all.Append(rawName).Append('=').Append(text).Append('\n');
                entries.Add(new SettingEntry("", key, text ?? ""));
            }

            bool personal = _forbidden.Any(f => (company + "/" + product).Contains(f, StringComparison.OrdinalIgnoreCase));
            var file = new SettingsFile
            {
                Label = personal ? "{Registry}/UnityPrefs" : $"{{Registry}}/{company}/{product}", Engine = "unity",
                Format = SettingsFormat.UnityPrefs, Status = SettingsFileStatus.Read,
                Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())))[..16],
            };
            SnapshotBuilder.Fill(file, entries, _filter);
            snapshot.Files.Add(file);
        }
        catch { }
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
