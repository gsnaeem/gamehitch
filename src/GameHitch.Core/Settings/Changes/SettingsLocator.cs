using System.Text;
using System.Text.Json;

namespace GameHitch.Core.Settings
{
    using Changes;

    // Part of the parser class so that finding a value to change uses the very same line and token rules as reading it.
    public static partial class SettingsParsers
    {
        /// <summary>
        /// Every place the key is set in the section, with where its value sits in the text. Null means the file has
        /// something in it that is not understood well enough to write to.
        /// </summary>
        internal static List<ValueHit>? Locate(string text, SettingsFormat format, string section, string key)
        {
            try
            {
                return format switch
                {
                    SettingsFormat.Ini => LocateIni(text, section, key),
                    SettingsFormat.KeyValues => LocateKeyValues(text, section, key),
                    SettingsFormat.Cvar => LocateCvar(text, section, key),
                    SettingsFormat.Json => LocateJson(text, section, key),
                    _ => null,
                };
            }
            catch (Exception ex) when (ex is System.Text.RegularExpressions.RegexMatchTimeoutException or JsonException or InvalidOperationException)
            {
                return null;
            }
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>Lines as <see cref="StringReader"/> splits them, trimmed, with where the trimmed text starts.</summary>
        private static IEnumerable<(string Line, int Start)> LinesAt(string text)
        {
            for (int i = 0; i < text.Length;)
            {
                int end = text.AsSpan(i).IndexOfAny('\r', '\n');
                end = end < 0 ? text.Length : i + end;
                var raw = text[i..end];
                yield return (raw.Trim(), i + raw.Length - raw.TrimStart().Length);
                i = end + (end + 1 < text.Length && text[end] == '\r' && text[end + 1] == '\n' ? 2 : 1);
            }
        }

        private static List<ValueHit>? LocateIni(string text, string section, string key)
        {
            var hits = new List<ValueHit>();
            string current = "", previous = "";
            foreach (var (l, start) in LinesAt(text))
            {
                bool continued = previous.EndsWith('\\');
                previous = l;
                if (l.Length == 0 || l[0] is ';' or '#' || l.StartsWith("//")) continue;
                if (l[0] == '[')
                {
                    // "[Name] ; note" would leave the keys below counted under the section above it.
                    if (l[^1] != ']') return null;
                    current = l[1..^1];
                    continue;
                }
                int eq = l.IndexOf('=');
                if (l[0] is '+' or '-' or '.' or '!')
                {
                    // An Unreal array edit of the same key makes the plain line ambiguous.
                    var name = (eq < 0 ? l[1..] : l[1..Math.Max(1, eq)]).Trim();
                    if (Same(current, section) && Same(name, key)) hits.Add(new ValueHit(current, name, 0, 0, ValueKind.Text, false, Usable: false));
                    continue;
                }
                if (eq <= 0) continue;
                var k = l[..eq].Trim();
                if (!Same(current, section) || !Same(k, key)) continue;
                int from = eq + 1;
                while (from < l.Length && char.IsWhiteSpace(l[from])) from++;
                int length = l.Length - from;
                bool quoted = length >= 2 && l[from] == '"' && l[^1] == '"';
                if (quoted) { from++; length -= 2; }
                hits.Add(new ValueHit(current, k, start + from, length, ValueKind.Text, quoted, !continued));
            }
            return hits;
        }

        private static List<ValueHit>? LocateKeyValues(string text, string section, string key)
        {
            // Escaped quotes are not understood by the reader, so such a file is not written.
            if (text.Contains("\\\"", StringComparison.Ordinal)) return null;
            var hits = new List<ValueHit>();
            var path = new List<string>(); string? pending = null; int end = 0;
            foreach (System.Text.RegularExpressions.Match m in KvToken().Matches(text))
            {
                if (!text.AsSpan(end, m.Index - end).IsWhiteSpace()) return null;      // e.g. an unclosed quote
                end = m.Index + m.Length;
                if (m.Groups["b"].Success)
                {
                    if (m.Value == "{") { if (pending is null || path.Count >= 16) return null; path.Add(pending); }
                    else { if (path.Count == 0 || pending is not null) return null; path.RemoveAt(path.Count - 1); }
                    pending = null;
                    continue;
                }
                bool quoted = m.Groups["q"].Success;
                if (!quoted && !m.Groups["w"].Success) continue;                      // comment
                var token = quoted ? m.Groups["q"].Value : m.Value;
                if (token.StartsWith('[') && token.EndsWith(']')) continue;           // platform conditional
                if (pending is null) { pending = token; continue; }
                var at = string.Join('.', path);
                if (Same(at, section) && Same(pending, key))
                {
                    var group = quoted ? m.Groups["q"] : m.Groups["w"];
                    hits.Add(new ValueHit(at, pending, group.Index, group.Length, ValueKind.Text, quoted, true));
                }
                pending = null;
            }
            return path.Count == 0 && pending is null && text.AsSpan(end).IsWhiteSpace() ? hits : null;
        }

        private static List<ValueHit>? LocateCvar(string text, string section, string key)
        {
            if (section.Length != 0) return new List<ValueHit>();
            var hits = new List<ValueHit>();
            foreach (var (l, start) in LinesAt(text))
            {
                if (l.Length == 0 || l[0] is '#' or ';' || l.StartsWith("//") || l is "{" or "}") continue;
                bool command = Commands.Contains(l.Split(' ', '\t')[0], StringComparer.OrdinalIgnoreCase);
                var m = command ? null : CvarLine().Match(l);
                bool ours = m is { Success: true } && Same(m.Groups["k"].Value, key);

                // The key named anywhere else in live text ("a 1; key 2", "key=2") could override the line changed.
                // Inside a bind or alias string it is only a key press away, so quoted text is left out there.
                var rest = ours ? l[(m!.Groups["k"].Index + m.Groups["k"].Length)..] : l;
                if (command) rest = string.Concat(rest.Split('"').Where((_, i) => i % 2 == 0).Select(s => s + " "));
                int comment = rest.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0) rest = rest[..comment];
                if (rest.Split(new[] { ' ', '\t', '"', ';', '=' }, StringSplitOptions.RemoveEmptyEntries).Any(t => Same(t, key)))
                    hits.Add(new ValueHit("", key, 0, 0, ValueKind.Text, false, Usable: false));
                if (!ours) continue;

                var group = m!.Groups["v"];
                var v = group.Value;
                int from = group.Index + v.Length - v.TrimStart().Length;
                v = v.Trim();
                bool quoted = v.Length > 0 && v[0] == '"', usable = v.Length > 0;
                int length = v.Length;
                if (quoted)
                {
                    int close = v.IndexOf('"', 1);
                    if (close < 0) usable = false;
                    else { from++; length = close - 1; }
                }
                else if (v.IndexOf("//", StringComparison.Ordinal) is var c and >= 0) length = v[..c].TrimEnd().Length;
                hits.Add(new ValueHit("", m.Groups["k"].Value, start + from, usable ? length : 0, ValueKind.Text, quoted, usable));
            }
            return hits;
        }

        private static List<ValueHit>? LocateJson(string text, string section, string key)
        {
            var utf8 = Encoding.UTF8.GetBytes(text);
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 16 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;

            var hits = new List<ValueHit>();
            var path = new List<string>(); string? name = null;
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        name = reader.GetString();
                        break;
                    case JsonTokenType.StartObject:
                        path.Add(name ?? "");
                        break;
                    case JsonTokenType.EndObject:
                        if (path.Count > 0) path.RemoveAt(path.Count - 1);
                        break;
                    case JsonTokenType.StartArray:
                        reader.Skip();                                   // lists of things, not settings
                        break;
                    case JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null:
                        var at = string.Join('.', path);
                        if (name is null || !Same(at, section) || !Same(name, key)) break;
                        bool quoted = reader.TokenType == JsonTokenType.String;
                        int from = (int)reader.TokenStartIndex + (quoted ? 1 : 0), bytes = reader.ValueSpan.Length;
                        var kind = reader.TokenType switch
                        {
                            JsonTokenType.String => ValueKind.Text,
                            JsonTokenType.Number => ValueKind.Number,
                            _ => ValueKind.Boolean,
                        };
                        hits.Add(new ValueHit(at, name, Encoding.UTF8.GetCharCount(utf8, 0, from), Encoding.UTF8.GetCharCount(utf8, from, bytes),
                            kind, quoted, reader.TokenType != JsonTokenType.Null && !(quoted && reader.ValueIsEscaped)));
                        break;
                }
            }
            return hits;
        }
    }
}

namespace GameHitch.Core.Settings.Changes
{
    /// <summary>How a value is written: plain or quoted text, or a bare JSON number or true/false.</summary>
    public enum ValueKind { Text, Number, Boolean }

    /// <param name="Start">Where the value (without its quotes) begins in the decoded text.</param>
    /// <param name="Usable">False for a place that sets or may set the key in a way that cannot be rewritten.</param>
    internal sealed record ValueHit(string Section, string Key, int Start, int Length, ValueKind Kind, bool Quoted, bool Usable);
}
