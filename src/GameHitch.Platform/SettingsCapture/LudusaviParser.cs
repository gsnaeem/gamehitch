using System.Text;

namespace GameHitch.Platform.SettingsCapture;

/// <summary>The part of one catalogue entry GameHitch keeps: how to recognise the game and where its Windows config is.</summary>
public sealed class CatalogueGame
{
    public string Title { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
    public List<string> SteamIds { get; set; } = new();
    public List<string> GogIds { get; set; } = new();
    public List<string> InstallDirs { get; set; } = new();
    public List<string> Paths { get; set; } = new();
    public List<string> RegistryKeys { get; set; } = new();
}

public sealed class CatalogueIndex
{
    public int Version { get; set; } = 1;
    public List<CatalogueGame> Games { get; set; } = new();
    /// <summary>Normalised install folder names and titles that more than one game uses (including games not in the index).</summary>
    public List<string> AmbiguousDirs { get; set; } = new();
    public List<string> AmbiguousTitles { get; set; } = new();
}

/// <summary>
/// Line parser for the one shape of YAML the Ludusavi manifest uses (block maps and lists, two-space indent, plain or
/// quoted scalars). It is not a YAML parser: anything else counts as a bad line, and too many bad lines reject the file.
/// The input is untrusted: every list and string is capped.
/// </summary>
public static class LudusaviParser
{
    private const int MaxLine = 4096, MaxGames = 300_000, MaxPerGame = 32, MaxText = 400;

    private sealed class Entry
    {
        public readonly CatalogueGame Game = new();
        public string? Alias;
    }

    /// <summary>Returns null if the text is not a usable manifest.</summary>
    public static CatalogueIndex? Parse(TextReader reader)
    {
        var entries = new List<Entry>();
        Entry? cur = null;
        string section = "", list = "", path = "";
        bool config = false, anyWhen = false, windowsWhen = false, itemHasOtherOs = false, inItem = false;
        int bad = 0, lines = 0;

        void FinishItem()
        {
            if (inItem && !itemHasOtherOs) windowsWhen = true;
            inItem = false;
        }

        void FinishPath()
        {
            FinishItem();
            if (cur is not null && path.Length > 0 && config && (!anyWhen || windowsWhen))
            {
                var target = section == "registry" ? cur.Game.RegistryKeys : cur.Game.Paths;
                if (target.Count < MaxPerGame) target.Add(path);
            }
            path = ""; config = anyWhen = windowsWhen = false; list = "";
        }

        foreach (var line in ReadLines(reader))
        {
            lines++;
            if (line is null) { bad++; continue; }
            if (line.Length == 0 || line == "---") continue;
            int indent = 0;
            while (indent < line.Length && line[indent] == ' ') indent++;
            if (indent == line.Length || line[indent] == '#') continue;
            var body = line[indent..];
            if (indent % 2 != 0 || body[0] == '\t') { bad++; continue; }

            bool item = body == "-" || body.StartsWith("- ");
            string key = "", value = "";
            if (item) body = body.Length > 2 ? body[2..] : "";
            bool isPair = TrySplit(body, out key, out value);
            if (!isPair && !item) { bad++; if (indent == 0) cur = null; continue; }

            if (indent == 0)
            {
                FinishPath();
                section = "";
                cur = null;
                if (!isPair || key.Length is 0 or > MaxText || entries.Count >= MaxGames) { bad++; continue; }
                cur = new Entry();
                cur.Game.Title = key;
                entries.Add(cur);
            }
            else if (cur is null) continue;
            else if (indent == 2)
            {
                FinishPath();
                section = key;
                if (key == "alias" && value.Length is > 0 and <= MaxText) cur.Alias = value;
            }
            else if (section is "files" or "registry")
            {
                if (indent == 4) { FinishPath(); if (key.Length <= MaxText) path = key; }
                else if (indent == 6) { FinishItem(); list = key; if (key == "when") anyWhen = true; }
                else if (list == "tags" && item) config |= body == "config";
                else if (list == "when" && indent == 8 && item)
                {
                    FinishItem();
                    inItem = true;
                    itemHasOtherOs = key == "os" && value != "windows";
                }
                else if (list == "when" && indent == 10 && key == "os") itemHasOtherOs = value != "windows";
            }
            else if (section == "installDir" && indent == 4)
            {
                if (key.Length is > 0 and <= MaxText && cur.Game.InstallDirs.Count < MaxPerGame) cur.Game.InstallDirs.Add(key);
            }
            else if (section is "steam" or "gog" && indent == 4 && key == "id") AddId(section == "steam" ? cur.Game.SteamIds : cur.Game.GogIds, value);
            else if (section == "id")
            {
                if (indent == 4) list = key;
                else if (item && list is "steamExtra" or "gogExtra") AddId(list == "steamExtra" ? cur.Game.SteamIds : cur.Game.GogIds, body);
            }
        }
        FinishPath();

        if (entries.Count == 0 || bad > Math.Max(5, lines / 1000)) return null;
        return Build(entries);
    }

    private static void AddId(List<string> ids, string value)
    {
        if (value.Length is > 0 and <= 12 && value.All(char.IsAsciiDigit) && value != "0" && ids.Count < MaxPerGame) ids.Add(value);
    }

    private static CatalogueIndex Build(List<Entry> entries)
    {
        var byTitle = new Dictionary<string, CatalogueGame>(StringComparer.Ordinal);
        foreach (var e in entries) byTitle[e.Game.Title] = e.Game;
        foreach (var e in entries)
            if (e.Alias is not null && byTitle.TryGetValue(e.Alias, out var target) && target.Aliases.Count < MaxPerGame)
                target.Aliases.Add(e.Game.Title);

        var real = entries.Where(e => e.Alias is null).Select(e => e.Game).ToList();
        var indexed = real.Where(g => g.Paths.Count > 0 || g.RegistryKeys.Count > 0).ToList();

        List<string> Shared(Func<CatalogueGame, IEnumerable<string>> names)
        {
            var count = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var g in real)
                foreach (var n in names(g).Select(Normalise).Where(n => n.Length > 0).Distinct())
                    count[n] = count.GetValueOrDefault(n) + 1;
            return indexed.SelectMany(names).Select(Normalise).Where(n => count.GetValueOrDefault(n) > 1).Distinct().Order(StringComparer.Ordinal).ToList();
        }

        return new CatalogueIndex
        {
            Games = indexed,
            AmbiguousDirs = Shared(g => g.InstallDirs),
            AmbiguousTitles = Shared(g => g.Aliases.Prepend(g.Title)),
        };
    }

    /// <summary>Lower-case letters and digits only, so "Game™: The Sequel" and "game the sequel" compare equal.</summary>
    public static string Normalise(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Lines without ever buffering an unbounded one; an over-long line comes back as null.</summary>
    private static IEnumerable<string?> ReadLines(TextReader reader)
    {
        var buffer = new char[16 * 1024];
        var line = new StringBuilder();
        bool tooLong = false;
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (int i = 0; i < n; i++)
            {
                char c = buffer[i];
                if (c == '\n')
                {
                    yield return tooLong ? null : line.ToString();
                    line.Clear(); tooLong = false;
                }
                else if (c != '\r')
                {
                    if (line.Length >= MaxLine) tooLong = true; else line.Append(c);
                }
            }
        // Every line of the real file is terminated, so a leftover means the download was cut off.
        if (line.Length > 0 || tooLong) throw new InvalidDataException("Catalogue ends in the middle of a line");
    }

    /// <summary>Splits "key: value" or "key:". Both may be quoted.</summary>
    private static bool TrySplit(string body, out string key, out string value)
    {
        key = value = "";
        if (body.Length == 0) return false;
        int colon;
        if (body[0] is '"' or '\'')
        {
            if (Quoted(body, out var end) is not { } k || end >= body.Length || body[end] != ':') return false;
            key = k; colon = end;
        }
        else
        {
            colon = body.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0) { if (body[^1] != ':') return false; colon = body.Length - 1; }
            key = body[..colon];
        }
        var rest = body[(colon + 1)..].Trim();
        if (rest.Length > 0 && rest[0] is '"' or '\'')
        {
            if (Quoted(rest, out var end) is not { } v || end != rest.Length) return false;
            rest = v;
        }
        value = rest;
        return true;
    }

    private static string? Quoted(string s, out int end)
    {
        var quote = s[0];
        var result = new StringBuilder();
        for (int i = 1; i < s.Length; i++)
        {
            var c = s[i];
            if (c == quote)
            {
                if (quote == '\'' && i + 1 < s.Length && s[i + 1] == '\'') { result.Append('\''); i++; continue; }
                end = i + 1;
                return result.ToString();
            }
            if (c == '\\' && quote == '"')
            {
                if (++i >= s.Length) break;
                int digits = s[i] switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
                if (digits > 0)
                {
                    if (i + digits >= s.Length || !int.TryParse(s.AsSpan(i + 1, digits), System.Globalization.NumberStyles.HexNumber, null, out int cp)
                        || cp > 0x10FFFF || cp is >= 0xD800 and <= 0xDFFF) break;
                    result.Append(char.ConvertFromUtf32(cp));
                    i += digits;
                }
                else result.Append(s[i] switch { 't' => '\t', 'n' => '\n', 'r' => '\r', '0' => '\0', '_' => '\u00A0', var o => o });
                continue;
            }
            result.Append(c);
        }
        end = s.Length;
        return null;
    }
}
