using System.Text;

namespace GameHitch.App;

/// <summary>
/// Surgical TOML editor for Codex CLI's <c>config.toml</c> (<c>[mcp_servers.gamehitch]</c>).
/// Preserves every other table, setting, comment, blank line, and line ending. Never echoes raw file contents in errors.
/// </summary>
internal static class TomlConfigEditor
{
    private const string SectionHeader = "[mcp_servers.gamehitch]";
    private const string RootSection = "mcp_servers";
    private const string ServerKey = "gamehitch";

    private sealed record TomlLine(int Start, int ContentEnd, int End, string Trimmed);

    private sealed record ParsedEntry(
        bool Found,
        bool AmbiguousOrUnsupported,
        string? ErrorMessage,
        string? Command,
        List<string>? Args,
        bool HasUrl,
        int HeaderLineIndex,
        int SectionEndLineIndex, // exclusive
        int CommandLineIndex);

    public static EntryReadResult Inspect(string text, string currentExe)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new EntryReadResult(EntryStatus.Missing);

        if (!TryValidate(text, out var lines))
            return new EntryReadResult(EntryStatus.Error, ErrorMessage: "The config.toml file isn't valid TOML. Fix it or use Copy setup.");

        var entry = FindEntry(lines);
        if (entry.ErrorMessage is not null)
            return new EntryReadResult(EntryStatus.Error, ErrorMessage: entry.ErrorMessage);
        if (!entry.Found)
            return new EntryReadResult(EntryStatus.Missing);
        if (entry.AmbiguousOrUnsupported)
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another gamehitch entry already exists in config.toml. GameHitch won't change it.");

        if (entry.HasUrl || entry.Command is null || entry.Args is null || entry.Args.Count != 1 || !string.Equals(entry.Args[0], McpHost.Argument, StringComparison.Ordinal))
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        if (!JsonConfigEditor.IsGameHitchCommand(entry.Command, currentExe))
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        return JsonConfigEditor.SameExecutable(entry.Command, currentExe)
            ? new EntryReadResult(EntryStatus.Connected, entry.Command)
            : new EntryReadResult(EntryStatus.ConnectedOtherCopy, entry.Command);
    }

    public static string Connect(string text, string exe, string nl)
    {
        var block = $"{SectionHeader}{nl}command = {EscapeTomlBasicString(exe)}{nl}args = [\"{McpHost.Argument}\"]{nl}";

        if (string.IsNullOrWhiteSpace(text))
            return EnsureValid(block);

        if (!TryValidate(text, out var lines))
            throw new ConfigFileIO.ConfigFileException("The config.toml file isn't valid TOML. Fix it or use Copy setup.");

        var entry = FindEntry(lines);
        if (entry.ErrorMessage is not null)
            throw new ConfigFileIO.ConfigFileException(entry.ErrorMessage);

        if (!entry.Found)
        {
            var sb = new StringBuilder(text);
            if (!text.EndsWith('\n') && !text.EndsWith('\r')) sb.Append(nl);
            if (!string.IsNullOrWhiteSpace(lines[^1].Trimmed)) sb.Append(nl);
            sb.Append(block);
            return EnsureValid(sb.ToString());
        }

        var status = Inspect(text, exe);
        if (status.Status == EntryStatus.Connected) return text;
        if (status.Status is EntryStatus.Conflict or EntryStatus.Error)
            throw new ConfigFileIO.ConfigFileException(status.ErrorMessage!);

        if (entry.CommandLineIndex < 0)
            throw new ConfigFileIO.ConfigFileException("Another gamehitch entry already exists in config.toml. GameHitch won't change it.");

        var cmdLine = lines[entry.CommandLineIndex];
        var rawLine = text[cmdLine.Start..cmdLine.ContentEnd];
        int eq = rawLine.IndexOf('=');
        var comment = ExtractTrailingComment(rawLine[(eq + 1)..]);
        var newLine = $"{rawLine[..(eq + 1)]} {EscapeTomlBasicString(exe)}{comment}";
        var updated = text[..cmdLine.Start] + newLine + text[cmdLine.ContentEnd..];
        return EnsureValid(updated);
    }

    public static string Disconnect(string text, string currentExe)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;

        if (!TryValidate(text, out var lines))
            throw new ConfigFileIO.ConfigFileException("The config.toml file isn't valid TOML. Fix it or use Copy setup.");

        var entry = FindEntry(lines);
        if (entry.ErrorMessage is not null)
            throw new ConfigFileIO.ConfigFileException(entry.ErrorMessage);
        if (!entry.Found) return text;

        var status = Inspect(text, currentExe);
        if (status.Status is EntryStatus.Conflict or EntryStatus.Error)
            throw new ConfigFileIO.ConfigFileException(status.ErrorMessage!);

        // Trim trailing blank lines inside our section only, keeping any comment right before the next table header intact.
        int startLine = entry.HeaderLineIndex;
        int endLine = entry.SectionEndLineIndex;
        while (endLine > startLine && string.IsNullOrWhiteSpace(lines[endLine - 1].Trimmed)) endLine--;
        while (endLine > startLine && lines[endLine - 1].Trimmed.StartsWith('#')) endLine--;
        // Also remove one blank separator line directly before the removed section if the section is at the end.
        if (endLine == lines.Count && startLine > 0 && string.IsNullOrWhiteSpace(lines[startLine - 1].Trimmed))
            startLine--;
        // Or remove one blank separator line right after the removed section when another section follows.
        if (endLine < lines.Count && string.IsNullOrWhiteSpace(lines[endLine].Trimmed))
            endLine++;

        int cutStart = lines[startLine].Start;
        int cutEnd = endLine < lines.Count ? lines[endLine].Start : text.Length;
        var updated = text[..cutStart] + text[cutEnd..];
        return EnsureValid(updated);
    }

    private static string EnsureValid(string text)
    {
        if (!string.IsNullOrWhiteSpace(text) && !TryValidate(text, out _))
            throw new ConfigFileIO.ConfigFileException("GameHitch stopped because the updated config.toml didn't validate.");
        return text;
    }

    internal static string EscapeTomlBasicString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (ch < 0x20 || ch == 0x7F) sb.Append($"\\u{(int)ch:X4}");
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static List<TomlLine> SplitLines(string text)
    {
        var lines = new List<TomlLine>();
        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && text[i] is not ('\r' or '\n')) i++;
            int contentEnd = i;
            if (i < text.Length && text[i] == '\r') i++;
            if (i < text.Length && text[i] == '\n') i++;
            lines.Add(new TomlLine(start, contentEnd, i, text[start..contentEnd].Trim()));
        }
        return lines;
    }

    private static bool TryValidate(string text, out List<TomlLine> lines)
    {
        lines = SplitLines(text);
        bool inMultiBasic = false, inMultiLiteral = false;
        int arrayDepth = 0;
        var seenTables = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            var t = line.Trimmed;
            if (inMultiBasic || inMultiLiteral)
            {
                UpdateMultilineState(t, ref inMultiBasic, ref inMultiLiteral, ref arrayDepth);
                continue;
            }
            if (arrayDepth > 0)
            {
                if (!UpdateMultilineState(t, ref inMultiBasic, ref inMultiLiteral, ref arrayDepth)) return false;
                continue;
            }
            if (t.Length == 0 || t.StartsWith('#')) continue;

            if (t.StartsWith('['))
            {
                bool isArrayTable = t.StartsWith("[[", StringComparison.Ordinal);
                if (!TryParseTableHeader(t, out var path, out _)) return false;
                var canonical = string.Join(".", path!);
                if (!isArrayTable && !seenTables.Add(canonical))
                {
                    // Duplicate standard table headers are invalid TOML.
                    return false;
                }
                continue;
            }

            if (!TrySplitKeyValue(t, out var keys, out var rhs) || keys!.Count == 0) return false;
            if (!UpdateMultilineState(rhs!, ref inMultiBasic, ref inMultiLiteral, ref arrayDepth)) return false;
        }

        return !inMultiBasic && !inMultiLiteral && arrayDepth == 0;
    }

    private static ParsedEntry FindEntry(List<TomlLine> lines)
    {
        int headerIdx = -1;
        int sectionEndIdx = lines.Count;
        string[]? currentTable = null;
        bool inMultiBasic = false, inMultiLiteral = false;
        int arrayDepth = 0;
        bool sawDottedOrSubtable = false;
        bool hasSubtable = false;

        string? command = null;
        List<string>? args = null;
        bool hasUrl = false;
        int cmdLineIdx = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            var t = lines[i].Trimmed;
            if (inMultiBasic || inMultiLiteral || arrayDepth > 0)
            {
                UpdateMultilineState(t, ref inMultiBasic, ref inMultiLiteral, ref arrayDepth);
                continue;
            }
            if (t.Length == 0 || t.StartsWith('#')) continue;

            if (t.StartsWith('['))
            {
                if (headerIdx >= 0 && sectionEndIdx == lines.Count) sectionEndIdx = i;
                TryParseTableHeader(t, out var path, out _);
                currentTable = path?.ToArray();
                if (currentTable is { Length: 2 } && currentTable[0] == RootSection && currentTable[1] == ServerKey)
                {
                    if (headerIdx >= 0) return new ParsedEntry(true, false, "The config.toml file has duplicate gamehitch sections. Fix it or use Copy setup.", null, null, false, -1, -1, -1);
                    headerIdx = i;
                }
                else if (currentTable is { Length: > 2 } && currentTable[0] == RootSection && currentTable[1] == ServerKey)
                {
                    hasSubtable = true;
                }
                continue;
            }

            if (!TrySplitKeyValue(t, out var keys, out var rhs)) continue;
            var fullKeys = currentTable is null ? keys! : currentTable.Concat(keys!).ToList();

            if (headerIdx >= 0 && sectionEndIdx == lines.Count && keys!.Count == 1)
            {
                var k = keys[0];
                var cleanRhs = StripComment(rhs!).Trim();
                if (k == "command")
                {
                    if (!TryParseTomlString(cleanRhs, out command)) return Unsupported();
                    cmdLineIdx = i;
                }
                else if (k == "args")
                {
                    // Support multiline args arrays inside [mcp_servers.gamehitch]
                    if (cleanRhs.StartsWith('[') && !cleanRhs.Contains(']'))
                    {
                        var combined = new StringBuilder(cleanRhs);
                        int j = i;
                        while (++j < lines.Count && !combined.ToString().Contains(']'))
                            combined.Append(' ').Append(StripComment(lines[j].Trimmed));
                        if (j < lines.Count) combined.Append(' ').Append(StripComment(lines[j].Trimmed));
                        if (!TryParseStringArray(combined.ToString(), out args)) return Unsupported();
                    }
                    else if (!TryParseStringArray(cleanRhs, out args)) return Unsupported();
                }
                else if (k == "url")
                {
                    hasUrl = true;
                }
            }
            else if (fullKeys.Count >= 2 && fullKeys[0] == RootSection && fullKeys[1] == ServerKey)
            {
                sawDottedOrSubtable = true;
            }

            UpdateMultilineState(rhs!, ref inMultiBasic, ref inMultiLiteral, ref arrayDepth);
        }

        if (sawDottedOrSubtable || (hasSubtable && headerIdx < 0))
            return Unsupported();
        if (headerIdx < 0)
            return new ParsedEntry(false, false, null, null, null, false, -1, -1, -1);
        if (hasSubtable)
            return Unsupported();

        return new ParsedEntry(true, false, null, command, args, hasUrl, headerIdx, sectionEndIdx, cmdLineIdx);

        static ParsedEntry Unsupported() => new(true, true, null, null, null, false, -1, -1, -1);
    }

    private static bool TryParseTableHeader(string trimmed, out List<string>? path, out bool isArray)
    {
        path = null;
        isArray = trimmed.StartsWith("[[", StringComparison.Ordinal);
        int openLen = isArray ? 2 : 1;
        string close = isArray ? "]]" : "]";
        int closeIdx = -1;
        bool inBasic = false, inLit = false, esc = false;
        for (int i = openLen; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (inBasic) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') inBasic = false; continue; }
            if (inLit) { if (c == '\'') inLit = false; continue; }
            if (c == '"') { inBasic = true; continue; }
            if (c == '\'') { inLit = true; continue; }
            if (c == ']')
            {
                if (isArray) { if (i + 1 < trimmed.Length && trimmed[i + 1] == ']') { closeIdx = i; break; } }
                else { closeIdx = i; break; }
            }
        }
        if (closeIdx < 0) return false;
        var tail = trimmed[(closeIdx + close.Length)..].Trim();
        if (tail.Length > 0 && !tail.StartsWith('#')) return false;
        return TryParseDottedKey(trimmed[openLen..closeIdx].Trim(), out path);
    }

    private static bool TrySplitKeyValue(string trimmed, out List<string>? keys, out string? rhs)
    {
        keys = null; rhs = null;
        bool inBasic = false, inLit = false, esc = false;
        int eq = -1;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (inBasic) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') inBasic = false; continue; }
            if (inLit) { if (c == '\'') inLit = false; continue; }
            if (c == '"') { inBasic = true; continue; }
            if (c == '\'') { inLit = true; continue; }
            if (c == '#') return false;
            if (c == '=') { eq = i; break; }
        }
        if (eq <= 0) return false;
        rhs = trimmed[(eq + 1)..].Trim();
        if (rhs.Length == 0) return false;
        return TryParseDottedKey(trimmed[..eq].Trim(), out keys);
    }

    private static bool TryParseDottedKey(string input, out List<string>? keys)
    {
        keys = new List<string>();
        int i = 0;
        while (i < input.Length)
        {
            while (i < input.Length && input[i] is ' ' or '\t') i++;
            if (i >= input.Length) return false;

            if (input[i] == '"')
            {
                int start = i++;
                bool esc = false;
                while (i < input.Length)
                {
                    char c = input[i++];
                    if (esc) { esc = false; continue; }
                    if (c == '\\') { esc = true; continue; }
                    if (c == '"') break;
                }
                if (i == start + 1 || input[i - 1] != '"') return false;
                if (!TryParseTomlString(input[start..i], out var s) || s is null) return false;
                keys.Add(s);
            }
            else if (input[i] == '\'')
            {
                int start = i++;
                while (i < input.Length && input[i] != '\'') i++;
                if (i >= input.Length) return false;
                keys.Add(input[(start + 1)..i]);
                i++;
            }
            else
            {
                int start = i;
                while (i < input.Length && (char.IsAsciiLetterOrDigit(input[i]) || input[i] is '_' or '-')) i++;
                if (i == start) return false;
                keys.Add(input[start..i]);
            }

            while (i < input.Length && input[i] is ' ' or '\t') i++;
            if (i == input.Length) return keys.Count > 0;
            if (input[i] != '.') return false;
            i++;
        }
        return false;
    }

    private static bool UpdateMultilineState(string text, ref bool inMultiBasic, ref bool inMultiLiteral, ref int arrayDepth)
    {
        bool inBasic = false, inLit = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (inMultiBasic)
            {
                if (text[i] == '\\') { i++; continue; }
                if (i + 2 < text.Length && text[i] == '"' && text[i + 1] == '"' && text[i + 2] == '"') { inMultiBasic = false; i += 2; }
                continue;
            }
            if (inMultiLiteral)
            {
                if (i + 2 < text.Length && text[i] == '\'' && text[i + 1] == '\'' && text[i + 2] == '\'') { inMultiLiteral = false; i += 2; }
                continue;
            }
            if (inBasic)
            {
                if (text[i] == '\\') { i++; continue; }
                if (text[i] == '"') inBasic = false;
                continue;
            }
            if (inLit)
            {
                if (text[i] == '\'') inLit = false;
                continue;
            }

            char c = text[i];
            if (c == '#') return true;
            if (i + 2 < text.Length && c == '"' && text[i + 1] == '"' && text[i + 2] == '"') { inMultiBasic = true; i += 2; continue; }
            if (i + 2 < text.Length && c == '\'' && text[i + 1] == '\'' && text[i + 2] == '\'') { inMultiLiteral = true; i += 2; continue; }
            if (c == '"') { inBasic = true; continue; }
            if (c == '\'') { inLit = true; continue; }
            if (c == '[') arrayDepth++;
            else if (c == ']') { if (--arrayDepth < 0) return false; }
        }
        return !inBasic && !inLit;
    }

    private static string StripComment(string s)
    {
        bool inBasic = false, inLit = false, esc = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inBasic) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') inBasic = false; continue; }
            if (inLit) { if (c == '\'') inLit = false; continue; }
            if (c == '"') { inBasic = true; continue; }
            if (c == '\'') { inLit = true; continue; }
            if (c == '#') return s[..i];
        }
        return s;
    }

    private static string ExtractTrailingComment(string afterEquals)
    {
        var noComment = StripComment(afterEquals);
        return noComment.Length < afterEquals.Length ? " " + afterEquals[noComment.Length..].TrimStart() : "";
    }

    private static bool TryParseTomlString(string raw, out string? value)
    {
        value = null;
        if (raw.Length < 2) return false;
        if (raw[0] == '\'' && raw[^1] == '\'' && !raw.StartsWith("'''", StringComparison.Ordinal))
        {
            var inner = raw[1..^1];
            if (inner.Contains('\'')) return false;
            value = inner;
            return true;
        }
        if (raw[0] == '"' && raw[^1] == '"' && !raw.StartsWith("\"\"\"", StringComparison.Ordinal))
        {
            var sb = new StringBuilder();
            for (int i = 1; i < raw.Length - 1; i++)
            {
                char c = raw[i];
                if (c == '"') return false;
                if (c == '\\')
                {
                    if (++i >= raw.Length - 1) return false;
                    char e = raw[i];
                    switch (e)
                    {
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case 'b': sb.Append('\b'); break;
                        case 't': sb.Append('\t'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'r': sb.Append('\r'); break;
                        case 'u':
                            if (i + 4 >= raw.Length || !int.TryParse(raw.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out int u)) return false;
                            sb.Append((char)u); i += 4; break;
                        case 'U':
                            if (i + 8 >= raw.Length || !int.TryParse(raw.AsSpan(i + 1, 8), System.Globalization.NumberStyles.HexNumber, null, out int cp)) return false;
                            sb.Append(char.ConvertFromUtf32(cp)); i += 8; break;
                        default: return false;
                    }
                }
                else sb.Append(c);
            }
            value = sb.ToString();
            return true;
        }
        return false;
    }

    private static bool TryParseStringArray(string raw, out List<string>? values)
    {
        values = null;
        if (!raw.StartsWith('[') || !raw.EndsWith(']')) return false;
        var inner = raw[1..^1].Trim();
        var result = new List<string>();
        if (inner.Length == 0) { values = result; return true; }

        int i = 0;
        while (i < inner.Length)
        {
            while (i < inner.Length && char.IsWhiteSpace(inner[i])) i++;
            if (i >= inner.Length) break;
            if (inner[i] is not ('"' or '\'')) return false;
            char q = inner[i];
            int start = i++;
            bool esc = false;
            while (i < inner.Length)
            {
                char c = inner[i++];
                if (q == '"' && esc) { esc = false; continue; }
                if (q == '"' && c == '\\') { esc = true; continue; }
                if (c == q) break;
            }
            if (inner[i - 1] != q) return false;
            if (!TryParseTomlString(inner[start..i], out var item) || item is null) return false;
            result.Add(item);
            while (i < inner.Length && char.IsWhiteSpace(inner[i])) i++;
            if (i < inner.Length)
            {
                if (inner[i] != ',') return false;
                i++;
            }
        }
        values = result;
        return true;
    }
}
