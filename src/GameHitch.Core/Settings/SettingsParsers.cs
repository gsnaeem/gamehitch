using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace GameHitch.Core.Settings;

public sealed record ParseLimits(int MaxBytes = 2 * 1024 * 1024, int MaxKeys = 20_000, int MaxMilliseconds = 500, int MaxDepth = 16);

/// <summary>Unfiltered parse result. It may hold private data: it must only ever be handed to <see cref="PrivacyFilter"/>,
/// never logged or stored. Failures are a status only, with no text from the file.</summary>
public sealed record ParsedSettings(SettingsFileStatus Status, IReadOnlyList<SettingEntry> Entries)
{
    public static ParsedSettings Fail(SettingsFileStatus s) => new(s, Array.Empty<SettingEntry>());
}

public static partial class SettingsParsers
{
    public static ParsedSettings Parse(ReadOnlySpan<byte> bytes, SettingsFormat format, ParseLimits? limits = null)
    {
        limits ??= new ParseLimits();
        if (bytes.Length > limits.MaxBytes) return ParsedSettings.Fail(SettingsFileStatus.TooLarge);
        var text = Decode(bytes)?.TrimEnd('\0');          // some games write a C string terminator
        if (text is null || text.Contains('\0')) return ParsedSettings.Fail(SettingsFileStatus.Binary);
        var sink = new Sink(limits);
        try
        {
            bool recognised = format switch
            {
                SettingsFormat.Ini => Ini(text, sink),
                SettingsFormat.KeyValues => KeyValues(text, sink),
                SettingsFormat.Cvar => Cvar(text, sink),
                SettingsFormat.Json => Json(text, sink),
                SettingsFormat.Xml => Xml(text, sink),
                SettingsFormat.Lua => Lua(text, sink),
                _ => false,
            };
            if (sink.OverBudget) return ParsedSettings.Fail(SettingsFileStatus.TooSlow);
            return recognised && sink.Entries.Count > 0
                ? new ParsedSettings(SettingsFileStatus.Read, sink.Entries)
                : ParsedSettings.Fail(SettingsFileStatus.UnknownFormat);
        }
        catch
        {
            // Deliberately swallowed without the message: parser exceptions quote file content.
            return ParsedSettings.Fail(SettingsFileStatus.UnknownFormat);
        }
    }

    private static string? Decode(ReadOnlySpan<byte> b)
    {
        string text;
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) text = Encoding.Unicode.GetString(b[2..]);
        else if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) text = Encoding.BigEndianUnicode.GetString(b[2..]);
        else
        {
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) b = b[3..];
            text = Encoding.UTF8.GetString(b);
        }
        int bad = 0;
        foreach (var c in text)
        {
            if (c == '\uFFFD' || (char.IsControl(c) && c is not ('\r' or '\n' or '\t' or '\0'))) bad++;
        }
        return bad > text.Length / 20 ? null : text;
    }

    private sealed class Sink(ParseLimits limits)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        public List<SettingEntry> Entries { get; } = new();
        public int MaxDepth => limits.MaxDepth;
        public bool OverBudget { get; private set; }

        public bool Tick()
        {
            if (_clock.ElapsedMilliseconds > limits.MaxMilliseconds || Entries.Count >= limits.MaxKeys) OverBudget = true;
            return !OverBudget;
        }

        public void Add(string section, string key, string value)
        {
            if (Tick() && key.Length > 0) Entries.Add(new SettingEntry(section, key, value));
        }
    }

    private static IEnumerable<string> Lines(string text)
    {
        using var r = new StringReader(text);
        while (r.ReadLine() is { } l) yield return l.Trim();
    }

    /// <summary>A file is accepted only if most of its meaningful lines have the expected shape.</summary>
    private static bool Mostly(int good, int bad) => good > 0 && good >= bad;

    private static bool Ini(string text, Sink sink)
    {
        string section = ""; int good = 0, bad = 0;
        foreach (var l in Lines(text))
        {
            if (!sink.Tick()) break;
            if (l.Length == 0 || l[0] is ';' or '#' || l.StartsWith("//")) continue;
            if (l[0] == '[' && l[^1] == ']') { section = l[1..^1]; good++; continue; }
            if (l[0] is '+' or '-' or '.' or '!') { good++; continue; }          // Unreal array edits: not single values
            int eq = l.IndexOf('=');
            if (eq <= 0) { bad++; continue; }
            good++;
            sink.Add(section, l[..eq].Trim(), Unquote(l[(eq + 1)..].Trim()));
        }
        return Mostly(good, bad);
    }

    private static string Unquote(string v) => v.Length >= 2 && v[0] == '"' && v[^1] == '"' ? v[1..^1] : v;

    [GeneratedRegex("\"(?<q>[^\"\\r\\n]*)\"|(?<b>[{}])|//[^\\n]*|(?<w>[^\\s{}\"]+)", RegexOptions.None, 250)]
    private static partial Regex KvToken();

    private static bool KeyValues(string text, Sink sink)
    {
        var path = new List<string>(); string? key = null; int pairs = 0, stray = 0;
        foreach (Match m in KvToken().Matches(text))
        {
            if (!sink.Tick()) break;
            if (m.Groups["b"].Success)
            {
                if (m.Value == "{") { if (key is null || path.Count >= sink.MaxDepth) return false; path.Add(key); }
                else { if (path.Count == 0) return false; path.RemoveAt(path.Count - 1); if (key is not null) stray++; }
                key = null;
                continue;
            }
            if (!m.Groups["q"].Success && !m.Groups["w"].Success) continue;   // comment
            var token = m.Groups["q"].Success ? m.Groups["q"].Value : m.Value;
            if (token.StartsWith('[') && token.EndsWith(']')) continue;       // platform conditional
            if (key is null) key = token;
            else { sink.Add(string.Join('.', path), key, token); key = null; pairs++; }
        }
        return path.Count == 0 && Mostly(pairs, stray);
    }

    [GeneratedRegex("^(?:(?:set|seta|sets|setu)\\s+)?(?:\"(?<k>[^\"]+)\"|(?<k>[A-Za-z_][A-Za-z0-9_.\\[\\]]*))\\s+(?<v>.+)$", RegexOptions.None, 250)]
    private static partial Regex CvarLine();

    private static readonly string[] Commands = { "bind", "unbind", "unbindall", "exec", "alias", "bindtoggle", "vstr" };

    /// <summary>"name value" lines: Source and id Tech configs, and Frostbite's "GstRender.Key value".</summary>
    private static bool Cvar(string text, Sink sink)
    {
        int good = 0, bad = 0;
        foreach (var l in Lines(text))
        {
            if (!sink.Tick()) break;
            if (l.Length == 0 || l[0] is '#' or ';' || l.StartsWith("//") || l is "{" or "}") continue;
            var first = l.Split(' ', '\t')[0];
            if (Commands.Contains(first, StringComparer.OrdinalIgnoreCase)) { good++; continue; }
            var m = CvarLine().Match(l);
            if (!m.Success) { bad++; continue; }
            good++;
            var v = m.Groups["v"].Value.Trim();
            if (v.Length > 0 && v[0] == '"')
            {
                int close = v.IndexOf('"', 1);
                v = close < 0 ? v[1..] : v[1..close];
            }
            else if (v.IndexOf("//", StringComparison.Ordinal) is var c and >= 0) v = v[..c].TrimEnd();
            sink.Add("", m.Groups["k"].Value, v);
        }
        return Mostly(good, bad);
    }

    private static bool Json(string text, Sink sink)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = sink.MaxDepth,
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
        Walk(doc.RootElement, "");
        return true;

        void Walk(JsonElement obj, string section)
        {
            foreach (var p in obj.EnumerateObject())
            {
                if (!sink.Tick()) return;
                switch (p.Value.ValueKind)
                {
                    case JsonValueKind.Object: Walk(p.Value, section.Length == 0 ? p.Name : section + "." + p.Name); break;
                    case JsonValueKind.String: sink.Add(section, p.Name, p.Value.GetString() ?? ""); break;
                    case JsonValueKind.Number: sink.Add(section, p.Name, p.Value.GetRawText()); break;
                    case JsonValueKind.True: sink.Add(section, p.Name, "true"); break;
                    case JsonValueKind.False: sink.Add(section, p.Name, "false"); break;
                    // Arrays and nulls in settings files are lists of things (recent servers, binds), not settings.
                }
            }
        }
    }

    private static bool Xml(string text, Sink sink)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = text.Length + 1 };
        using var reader = XmlReader.Create(new StringReader(text), settings);
        var path = new List<string>();
        var content = new StringBuilder();
        bool leaf = false;
        while (reader.Read() && sink.Tick())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (path.Count >= sink.MaxDepth) return false;
                    string name = reader.Name; bool empty = reader.IsEmptyElement;
                    string section = string.Join('.', path);
                    if (reader.HasAttributes)
                    {
                        if (reader.AttributeCount == 1 && reader.GetAttribute("value") is { } only) sink.Add(section, name, only);
                        else
                        {
                            var sub = section.Length == 0 ? name : section + "." + name;
                            while (reader.MoveToNextAttribute()) sink.Add(sub, reader.Name, reader.Value);
                            reader.MoveToElement();
                        }
                    }
                    content.Clear();
                    leaf = !empty;
                    if (!empty) path.Add(name);
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA:
                    content.Append(reader.Value);
                    break;
                case XmlNodeType.EndElement:
                    if (leaf && content.Length > 0) sink.Add(string.Join('.', path.Take(path.Count - 1)), path[^1], content.ToString().Trim());
                    path.RemoveAt(path.Count - 1);
                    leaf = false;
                    break;
            }
        }
        return true;
    }

    [GeneratedRegex("^(?:return\\s+|local\\s+)?(?:(?:\\[\\s*\"(?<k>[^\"]+)\"\\s*\\]|(?<k>[A-Za-z_][A-Za-z0-9_.]*))\\s*=\\s*)?(?<v>\\{|\"[^\"]*\"|[^{},\\s]+)?\\s*[,;]?\\s*(?:--.*)?$", RegexOptions.None, 250)]
    private static partial Regex LuaLine();

    /// <summary>Flat Lua tables of assignments. Nothing is executed.</summary>
    private static bool Lua(string text, Sink sink)
    {
        var path = new List<string>(); int good = 0, bad = 0;
        foreach (var l in Lines(text))
        {
            if (!sink.Tick()) break;
            if (l.Length == 0 || l.StartsWith("--") || l == "return") continue;
            if (l is "}" or "}," or "};") { if (path.Count > 0) path.RemoveAt(path.Count - 1); good++; continue; }
            var m = LuaLine().Match(l);
            if (!m.Success) { bad++; continue; }
            var v = m.Groups["v"].Value;
            if (v == "{") { if (path.Count >= sink.MaxDepth) return false; path.Add(m.Groups["k"].Value); good++; }
            else if (m.Groups["k"].Success && v.Length > 0) { sink.Add(string.Join('.', path.Where(p => p.Length > 0)), m.Groups["k"].Value, Unquote(v)); good++; }
            else bad++;
        }
        return Mostly(good, bad);
    }
}
