using System.Text.Encodings.Web;
using System.Text.Json;

namespace GameHitch.App;

internal enum EntryStatus { Missing, Connected, ConnectedOtherCopy, Conflict, Error }

internal sealed record EntryReadResult(EntryStatus Status, string? Command = null, string? ErrorMessage = null);

/// <summary>
/// Surgical, span-based JSON/JSONC editor for <c>mcpServers.gamehitch</c>. Preserves all other keys, key order,
/// single-line (<c>//</c>) and block (<c>/* */</c>) comments, whitespace, trailing commas, and line endings.
/// Never echoes raw file contents in error messages.
/// </summary>
internal static class JsonConfigEditor
{
    public const string ServerName = "gamehitch";
    private const string SectionName = "mcpServers";

    private static readonly JsonSerializerOptions StringJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private enum TokenKind { None, Object, Array, String, Literal }

    private sealed record Prop(
        string Key,
        int KeyStart,
        int ValueStart,
        int ValueEnd,
        TokenKind ValueKind,
        int? CommaAfter,
        Obj? ChildObject,
        List<string>? StringArray);

    private sealed record Obj(int OpenBrace, int CloseBrace, List<Prop> Props);

    public static EntryReadResult Inspect(string text, string currentExe)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new EntryReadResult(EntryStatus.Missing);

        if (!TryParseRoot(text, out var root))
            return new EntryReadResult(EntryStatus.Error, ErrorMessage: "The settings file isn't valid JSON. Fix it or use Copy setup.");

        var serversProps = root!.Props.Where(p => p.Key == SectionName).ToList();
        if (serversProps.Count == 0)
            return new EntryReadResult(EntryStatus.Missing);
        if (serversProps.Count > 1)
            return new EntryReadResult(EntryStatus.Error, ErrorMessage: "The settings file has duplicate mcpServers sections. Fix it or use Copy setup.");

        var serversProp = serversProps[0];
        if (serversProp.ValueKind != TokenKind.Object || serversProp.ChildObject is null)
            return new EntryReadResult(EntryStatus.Error, ErrorMessage: "The mcpServers section isn't a JSON object. Fix it or use Copy setup.");

        var gbProps = serversProp.ChildObject.Props.Where(p => p.Key == ServerName).ToList();
        if (gbProps.Count == 0)
            return new EntryReadResult(EntryStatus.Missing);
        if (gbProps.Count > 1)
            return new EntryReadResult(EntryStatus.Error, ErrorMessage: "The settings file has duplicate gamehitch entries. Fix it or use Copy setup.");

        return InspectEntry(text, gbProps[0], currentExe);
    }

    public static string Connect(string text, string exe, string nl)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            var e = EscapeString(exe);
            var created = $"{{{nl}  \"{SectionName}\": {{{nl}    \"{ServerName}\": {{{nl}      \"command\": {e},{nl}      \"args\": [\"{McpHost.Argument}\"]{nl}    }}{nl}  }}{nl}}}{nl}";
            return EnsureValid(created);
        }

        if (!TryParseRoot(text, out var root))
            throw new ConfigFileIO.ConfigFileException("The settings file isn't valid JSON. Fix it or use Copy setup.");

        var serversProps = root!.Props.Where(p => p.Key == SectionName).ToList();
        if (serversProps.Count > 1)
            throw new ConfigFileIO.ConfigFileException("The settings file has duplicate mcpServers sections. Fix it or use Copy setup.");

        string indent = DetectIndent(text, root);

        if (serversProps.Count == 0)
        {
            var sectionIndent = indent;
            var entryIndent = indent + indent;
            var fieldIndent = entryIndent + indent;
            var entryBlock = $"\"{SectionName}\": {{{nl}{entryIndent}\"{ServerName}\": {{{nl}{fieldIndent}\"command\": {EscapeString(exe)},{nl}{fieldIndent}\"args\": [\"{McpHost.Argument}\"]{nl}{entryIndent}}}{nl}{sectionIndent}}}";
            var updated = InsertProperty(text, root, sectionIndent, entryBlock, nl);
            return EnsureValid(updated);
        }

        var serversProp = serversProps[0];
        if (serversProp.ValueKind != TokenKind.Object || serversProp.ChildObject is null)
            throw new ConfigFileIO.ConfigFileException("The mcpServers section isn't a JSON object. Fix it or use Copy setup.");

        var serversObj = serversProp.ChildObject;
        var gbProps = serversObj.Props.Where(p => p.Key == ServerName).ToList();
        if (gbProps.Count > 1)
            throw new ConfigFileIO.ConfigFileException("The settings file has duplicate gamehitch entries. Fix it or use Copy setup.");

        if (gbProps.Count == 0)
        {
            var serverIndent = DetectIndent(text, serversObj, indent + indent);
            var fieldIndent = serverIndent + indent;
            var propBlock = $"\"{ServerName}\": {{{nl}{fieldIndent}\"command\": {EscapeString(exe)},{nl}{fieldIndent}\"args\": [\"{McpHost.Argument}\"]{nl}{serverIndent}}}";
            var updated = InsertProperty(text, serversObj, serverIndent, propBlock, nl);
            return EnsureValid(updated);
        }

        var existing = gbProps[0];
        var status = InspectEntry(text, existing, exe);
        if (status.Status == EntryStatus.Conflict)
            throw new ConfigFileIO.ConfigFileException(status.ErrorMessage!);
        if (status.Status == EntryStatus.Error)
            throw new ConfigFileIO.ConfigFileException(status.ErrorMessage!);
        if (status.Status == EntryStatus.Connected)
            return text;

        // Update only command (and args if needed), keeping any other keys inside the gamehitch entry intact.
        var entryObj = existing.ChildObject!;
        var cmdProp = entryObj.Props.First(p => p.Key == "command");
        var updatedEntry = text[..cmdProp.ValueStart] + EscapeString(exe) + text[cmdProp.ValueEnd..];
        return EnsureValid(updatedEntry);
    }

    public static string Disconnect(string text, string currentExe)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;

        if (!TryParseRoot(text, out var root))
            throw new ConfigFileIO.ConfigFileException("The settings file isn't valid JSON. Fix it or use Copy setup.");

        var serversProps = root!.Props.Where(p => p.Key == SectionName).ToList();
        if (serversProps.Count == 0) return text;
        if (serversProps.Count > 1)
            throw new ConfigFileIO.ConfigFileException("The settings file has duplicate mcpServers sections. Fix it or use Copy setup.");

        var serversProp = serversProps[0];
        if (serversProp.ValueKind != TokenKind.Object || serversProp.ChildObject is null)
            throw new ConfigFileIO.ConfigFileException("The mcpServers section isn't a JSON object. Fix it or use Copy setup.");

        var serversObj = serversProp.ChildObject;
        var gbProps = serversObj.Props.Where(p => p.Key == ServerName).ToList();
        if (gbProps.Count == 0) return text;
        if (gbProps.Count > 1)
            throw new ConfigFileIO.ConfigFileException("The settings file has duplicate gamehitch entries. Fix it or use Copy setup.");

        var entry = gbProps[0];
        var status = InspectEntry(text, entry, currentExe);
        if (status.Status is EntryStatus.Conflict or EntryStatus.Error)
            throw new ConfigFileIO.ConfigFileException(status.ErrorMessage!);

        var updated = RemoveProperty(text, serversObj, entry);
        return EnsureValid(updated);
    }

    internal static bool IsGameHitchCommand(string command, string currentExe)
    {
        var normalized = NormalizePath(command);
        var current = NormalizePath(currentExe);
        if (string.Equals(normalized, current, StringComparison.OrdinalIgnoreCase))
            return true;
        try { return string.Equals(System.IO.Path.GetFileName(command), "GameHitch.exe", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    internal static bool SameExecutable(string command, string currentExe) =>
        string.Equals(NormalizePath(command), NormalizePath(currentExe), StringComparison.OrdinalIgnoreCase);

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        try { return System.IO.Path.GetFullPath(trimmed).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar); }
        catch { return trimmed.Replace('/', '\\'); }
    }

    private static EntryReadResult InspectEntry(string text, Prop prop, string currentExe)
    {
        if (prop.ValueKind != TokenKind.Object || prop.ChildObject is null)
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        var obj = prop.ChildObject;
        if (obj.Props.Any(p => p.Key == "url"))
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        var typeProp = obj.Props.FirstOrDefault(p => p.Key == "type");
        if (typeProp is not null)
        {
            if (typeProp.ValueKind != TokenKind.String)
                return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");
            var typeVal = ReadString(text, typeProp);
            if (!string.Equals(typeVal, "stdio", StringComparison.OrdinalIgnoreCase))
                return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");
        }

        var cmdProp = obj.Props.FirstOrDefault(p => p.Key == "command");
        var argsProp = obj.Props.FirstOrDefault(p => p.Key == "args");
        if (cmdProp is not { ValueKind: TokenKind.String } || argsProp is not { ValueKind: TokenKind.Array, StringArray: not null })
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        var command = ReadString(text, cmdProp);
        var args = argsProp.StringArray;
        if (command is null || args.Count != 1 || !string.Equals(args[0], McpHost.Argument, StringComparison.Ordinal))
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        if (!IsGameHitchCommand(command, currentExe))
            return new EntryReadResult(EntryStatus.Conflict, ErrorMessage: "Another server already uses the name gamehitch. GameHitch won't change it.");

        return SameExecutable(command, currentExe)
            ? new EntryReadResult(EntryStatus.Connected, command)
            : new EntryReadResult(EntryStatus.ConnectedOtherCopy, command);
    }

    private static string EnsureValid(string text)
    {
        if (!TryParseRoot(text, out _))
            throw new ConfigFileIO.ConfigFileException("GameHitch stopped because the updated JSON didn't validate.");
        return text;
    }

    private static string EscapeString(string value) => JsonSerializer.Serialize(value, StringJsonOptions);

    private static string DetectIndent(string text, Obj obj, string fallback = "  ")
    {
        if (obj.Props.Count == 0) return fallback;
        int start = obj.Props[0].KeyStart;
        int lineStart = start;
        while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t') lineStart--;
        if (lineStart == 0 || text[lineStart - 1] is '\n' or '\r')
        {
            var indent = text[lineStart..start];
            if (indent.Length > 0) return indent;
        }
        return fallback;
    }

    private static string ClosingIndent(string text, int bracePos)
    {
        int lineStart = bracePos;
        while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t') lineStart--;
        return (lineStart == 0 || text[lineStart - 1] is '\n' or '\r') ? text[lineStart..bracePos] : "";
    }

    private static string InsertProperty(string text, Obj obj, string propIndent, string propText, string nl)
    {
        int closePos = obj.CloseBrace;
        int lineStartOfClose = closePos;
        while (lineStartOfClose > obj.OpenBrace + 1 && text[lineStartOfClose - 1] is ' ' or '\t') lineStartOfClose--;
        bool closeOnOwnLine = lineStartOfClose > obj.OpenBrace && text[lineStartOfClose - 1] is '\n' or '\r';

        if (obj.Props.Count == 0)
        {
            // Keep any comments inside the empty braces.
            string closeIndent = closeOnOwnLine ? text[lineStartOfClose..closePos] : (propIndent.Length >= 2 ? propIndent[..^2] : "");
            if (closeOnOwnLine)
                return text[..lineStartOfClose] + propIndent + propText + nl + closeIndent + text[closePos..];
            return text[..closePos] + nl + propIndent + propText + nl + closeIndent + text[closePos..];
        }

        var last = obj.Props[^1];
        if (last.CommaAfter is null)
        {
            // Insert comma immediately after the last property's value (before any trailing inline comment!).
            text = text[..last.ValueEnd] + "," + text[last.ValueEnd..];
            closePos += 1;
            if (closeOnOwnLine) lineStartOfClose += 1;
        }

        if (closeOnOwnLine)
        {
            string closeIndent = text[lineStartOfClose..closePos];
            return text[..lineStartOfClose] + propIndent + propText + nl + closeIndent + text[closePos..];
        }

        // Single-line object: insert cleanly on a new line before the closing brace.
        return text[..closePos] + nl + propIndent + propText + nl + ClosingIndent(text, obj.OpenBrace) + text[closePos..];
    }

    private static string RemoveProperty(string text, Obj parent, Prop prop)
    {
        int index = parent.Props.IndexOf(prop);
        int removeStart = prop.KeyStart;
        int removeEnd = prop.CommaAfter.HasValue ? prop.CommaAfter.Value + 1 : prop.ValueEnd;

        // Expand left to beginning of line if only whitespace precedes the key.
        int lineStart = removeStart;
        while (lineStart > parent.OpenBrace + 1 && text[lineStart - 1] is ' ' or '\t') lineStart--;
        bool startsOnOwnLine = lineStart > parent.OpenBrace && text[lineStart - 1] is '\n' or '\r';

        // Expand right across spaces/tabs on the same line, and consume one newline if whole line is removed.
        int lineEnd = removeEnd;
        while (lineEnd < text.Length && text[lineEnd] is ' ' or '\t') lineEnd++;
        bool endsAtLineEnd = lineEnd < text.Length && text[lineEnd] is '\r' or '\n';
        if (endsAtLineEnd && startsOnOwnLine)
        {
            removeStart = lineStart;
            if (text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n') removeEnd = lineEnd + 2;
            else removeEnd = lineEnd + 1;
        }

        // If this was the last property and had a predecessor, remove the comma after the predecessor's value.
        bool isLast = index == parent.Props.Count - 1;
        var sb = new System.Text.StringBuilder(text);
        sb.Remove(removeStart, removeEnd - removeStart);
        if (isLast && index > 0 && parent.Props[index - 1].CommaAfter is int prevComma)
        {
            // Keep clean valid JSON (no stray trailing comma left behind unless caller had one after removed prop).
            sb.Remove(prevComma, 1);
        }

        return sb.ToString();
    }

    private static string? ReadString(string text, Prop prop)
    {
        try { return JsonSerializer.Deserialize<string>(text.AsSpan(prop.ValueStart, prop.ValueEnd - prop.ValueStart)); }
        catch { return null; }
    }

    // ---- minimal strict JSON/JSONC parser recording exact character spans ----------------------------------------
    private static bool TryParseRoot(string text, out Obj? root)
    {
        var p = new Parser(text);
        root = null;
        p.SkipTrivia();
        if (p.Pos >= text.Length || text[p.Pos] != '{') return false;
        if (!p.TryParseObject(depth: 0, maxDepth: 2, out root)) return false;
        p.SkipTrivia();
        return p.Pos == text.Length;
    }

    private struct Parser(string text)
    {
        public int Pos = 0;

        public void SkipTrivia()
        {
            while (Pos < text.Length)
            {
                char c = text[Pos];
                if (c is ' ' or '\t' or '\r' or '\n') { Pos++; continue; }
                if (c == '/' && Pos + 1 < text.Length)
                {
                    if (text[Pos + 1] == '/')
                    {
                        Pos += 2;
                        while (Pos < text.Length && text[Pos] is not ('\n' or '\r')) Pos++;
                        continue;
                    }
                    if (text[Pos + 1] == '*')
                    {
                        Pos += 2;
                        while (Pos + 1 < text.Length && !(text[Pos] == '*' && text[Pos + 1] == '/')) Pos++;
                        Pos = Pos + 1 < text.Length ? Pos + 2 : text.Length;
                        continue;
                    }
                }
                break;
            }
        }

        public bool TryParseObject(int depth, int maxDepth, out Obj? obj)
        {
            obj = null;
            if (Pos >= text.Length || text[Pos] != '{') return false;
            int open = Pos++;
            var props = new List<Prop>();
            SkipTrivia();
            if (Pos < text.Length && text[Pos] == '}')
            {
                obj = new Obj(open, Pos++, props);
                return true;
            }

            while (Pos < text.Length)
            {
                SkipTrivia();
                if (Pos < text.Length && text[Pos] == '}') // trailing comma allowed
                {
                    obj = new Obj(open, Pos++, props);
                    return true;
                }

                int keyStart = Pos;
                if (!TryParseString(out var key)) return false;
                SkipTrivia();
                if (Pos >= text.Length || text[Pos] != ':') return false;
                Pos++;
                SkipTrivia();
                if (Pos >= text.Length) return false;

                int valStart = Pos;
                TokenKind kind;
                Obj? child = null;
                List<string>? strArray = null;
                if (text[Pos] == '{')
                {
                    kind = TokenKind.Object;
                    if (depth < maxDepth)
                    {
                        if (!TryParseObject(depth + 1, maxDepth, out child)) return false;
                    }
                    else
                    {
                        if (!SkipObject()) return false;
                    }
                }
                else if (text[Pos] == '[')
                {
                    kind = TokenKind.Array;
                    if (depth <= maxDepth)
                    {
                        if (!TryParseArray(out strArray)) return false;
                    }
                    else
                    {
                        if (!SkipArray()) return false;
                    }
                }
                else if (text[Pos] == '"')
                {
                    kind = TokenKind.String;
                    if (!TryParseString(out _)) return false;
                }
                else
                {
                    kind = TokenKind.Literal;
                    if (!TryParseLiteral()) return false;
                }
                int valEnd = Pos;

                SkipTrivia();
                int? comma = null;
                if (Pos < text.Length && text[Pos] == ',')
                {
                    comma = Pos++;
                    props.Add(new Prop(key!, keyStart, valStart, valEnd, kind, comma, child, strArray));
                    SkipTrivia();
                    if (Pos < text.Length && text[Pos] == '}')
                    {
                        obj = new Obj(open, Pos++, props);
                        return true;
                    }
                    continue;
                }

                props.Add(new Prop(key!, keyStart, valStart, valEnd, kind, comma, child, strArray));
                if (Pos < text.Length && text[Pos] == '}')
                {
                    obj = new Obj(open, Pos++, props);
                    return true;
                }
                return false;
            }
            return false;
        }

        private bool TryParseArray(out List<string>? strings)
        {
            strings = null;
            if (Pos >= text.Length || text[Pos] != '[') return false;
            Pos++;
            var list = new List<string>();
            bool allStrings = true;
            SkipTrivia();
            if (Pos < text.Length && text[Pos] == ']') { Pos++; strings = list; return true; }

            while (Pos < text.Length)
            {
                SkipTrivia();
                if (Pos < text.Length && text[Pos] == ']') { Pos++; strings = allStrings ? list : null; return true; }
                if (Pos >= text.Length) return false;

                if (text[Pos] == '"')
                {
                    if (!TryParseString(out var s)) return false;
                    list.Add(s!);
                }
                else
                {
                    allStrings = false;
                    if (!SkipValue()) return false;
                }

                SkipTrivia();
                if (Pos < text.Length && text[Pos] == ',') { Pos++; continue; }
                if (Pos < text.Length && text[Pos] == ']') { Pos++; strings = allStrings ? list : null; return true; }
                return false;
            }
            return false;
        }

        private bool SkipObject()
        {
            if (Pos >= text.Length || text[Pos] != '{') return false;
            Pos++;
            SkipTrivia();
            if (Pos < text.Length && text[Pos] == '}') { Pos++; return true; }
            while (Pos < text.Length)
            {
                SkipTrivia();
                if (Pos < text.Length && text[Pos] == '}') { Pos++; return true; }
                if (!TryParseString(out _)) return false;
                SkipTrivia();
                if (Pos >= text.Length || text[Pos] != ':') return false;
                Pos++;
                SkipTrivia();
                if (!SkipValue()) return false;
                SkipTrivia();
                if (Pos < text.Length && text[Pos] == ',') { Pos++; continue; }
                if (Pos < text.Length && text[Pos] == '}') { Pos++; return true; }
                return false;
            }
            return false;
        }

        private bool SkipArray()
        {
            if (Pos >= text.Length || text[Pos] != '[') return false;
            Pos++;
            SkipTrivia();
            if (Pos < text.Length && text[Pos] == ']') { Pos++; return true; }
            while (Pos < text.Length)
            {
                SkipTrivia();
                if (Pos < text.Length && text[Pos] == ']') { Pos++; return true; }
                if (!SkipValue()) return false;
                SkipTrivia();
                if (Pos < text.Length && text[Pos] == ',') { Pos++; continue; }
                if (Pos < text.Length && text[Pos] == ']') { Pos++; return true; }
                return false;
            }
            return false;
        }

        private bool SkipValue()
        {
            if (Pos >= text.Length) return false;
            return text[Pos] switch
            {
                '{' => SkipObject(),
                '[' => SkipArray(),
                '"' => TryParseString(out _),
                _ => TryParseLiteral(),
            };
        }

        private bool TryParseString(out string? value)
        {
            value = null;
            if (Pos >= text.Length || text[Pos] != '"') return false;
            int start = Pos++;
            while (Pos < text.Length)
            {
                char c = text[Pos++];
                if (c == '\\')
                {
                    if (Pos >= text.Length) return false;
                    char esc = text[Pos++];
                    if (esc == 'u')
                    {
                        if (Pos + 4 > text.Length) return false;
                        Pos += 4;
                    }
                    continue;
                }
                if (c == '"')
                {
                    try
                    {
                        value = JsonSerializer.Deserialize<string>(text.AsSpan(start, Pos - start));
                        return value is not null;
                    }
                    catch { return false; }
                }
                if (c < 0x20) return false;
            }
            return false;
        }

        private bool TryParseLiteral()
        {
            int start = Pos;
            while (Pos < text.Length && text[Pos] is not (',' or '}' or ']' or ' ' or '\t' or '\r' or '\n' or '/'))
                Pos++;
            if (Pos == start) return false;
            var raw = text[start..Pos];
            if (raw is "true" or "false" or "null") return true;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                return doc.RootElement.ValueKind == JsonValueKind.Number;
            }
            catch { return false; }
        }
    }
}
