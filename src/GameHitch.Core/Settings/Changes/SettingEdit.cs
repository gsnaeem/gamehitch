using System.Text;
using System.Text.RegularExpressions;

namespace GameHitch.Core.Settings.Changes;

public enum EditProblem { None, UnsupportedFile, Missing, NotOnce, NotSimple, Differs }

/// <summary>A setting as the file holds it now. <paramref name="Section"/> and <paramref name="Key"/> are spelled as in the file.</summary>
public sealed record FileValue(string Section, string Key, string Raw, ValueKind Kind, bool Quoted);

/// <summary>
/// Reads and replaces exactly one value in a settings file's bytes. Every byte outside the value stays as it was: the new
/// bytes are spliced in, never re-written from parsed settings. Pure: it touches no files.
/// </summary>
public static partial class SettingEdit
{
    public const int MaxBytes = 2 * 1024 * 1024;

    // Nothing here can end a line, close a quote or start a comment in any supported format.
    [GeneratedRegex("^[A-Za-z0-9_.:+\\-]{1,64}\\z")]
    private static partial Regex Bare();

    [GeneratedRegex("^(?! )[A-Za-z0-9_.:+\\- ]{1,64}(?<! )\\z")]
    private static partial Regex InQuotes();

    [GeneratedRegex("^-?(?:0|[1-9][0-9]{0,8})(?:\\.[0-9]{1,8})?\\z")]
    private static partial Regex JsonNumber();

    /// <summary>Whether a value can be written without changing the shape of the file. Spaces only inside quotes.</summary>
    public static bool IsSimple(string? value, bool quoted) => value is not null && (quoted ? InQuotes() : Bare()).IsMatch(value);

    public static (EditProblem Problem, FileValue? Value) Read(byte[] bytes, SettingsFormat format, string section, string key)
    {
        var (problem, _, _, hit) = Find(bytes, format, section, key);
        return (problem, hit);
    }

    /// <param name="expected">The text the value must hold now.</param>
    public static (EditProblem Problem, byte[]? Bytes) Replace(byte[] bytes, SettingsFormat format, string section, string key,
        string expected, string replacement)
    {
        var (problem, codec, hit, value) = Find(bytes, format, section, key);
        if (problem != EditProblem.None) return (problem, null);
        if (value!.Raw != expected) return (EditProblem.Differs, null);
        bool fits = value.Kind switch
        {
            ValueKind.Number => JsonNumber().IsMatch(replacement),
            ValueKind.Boolean => replacement is "true" or "false",
            _ => IsSimple(replacement, value.Quoted),
        };
        if (!fits) return (EditProblem.NotSimple, null);

        var text = codec!.Value.Text;
        var encoding = codec.Value.Encoding;
        int from = codec.Value.Preamble + encoding.GetByteCount(text.AsSpan(0, hit!.Start));
        int length = encoding.GetByteCount(text.AsSpan(hit.Start, hit.Length));
        var result = new byte[bytes.Length - length + encoding.GetByteCount(replacement)];
        bytes.AsSpan(0, from).CopyTo(result);
        int written = encoding.GetBytes(replacement, result.AsSpan(from));
        bytes.AsSpan(from + length).CopyTo(result.AsSpan(from + written));

        // Read it again as a game would be read: one value differs, the one asked for, and nothing else.
        return OnlyChange(bytes, result, format, section, key, expected, replacement) ? (EditProblem.None, result) : (EditProblem.UnsupportedFile, null);
    }

    /// <summary>The two files read as the same settings except that one value went from old to new.</summary>
    public static bool OnlyChange(byte[] before, byte[] after, SettingsFormat format, string section, string key, string oldValue, string newValue)
    {
        // The unfiltered entries are only compared here, never kept or shown.
        var limits = new ParseLimits(MaxBytes + 1024, MaxKeys: 100_000, MaxMilliseconds: 3000);
        var a = SettingsParsers.Parse(before, format, limits);
        var b = SettingsParsers.Parse(after, format, limits);
        if (a.Status != SettingsFileStatus.Read || b.Status != SettingsFileStatus.Read || a.Entries.Count != b.Entries.Count) return false;
        var differing = a.Entries.Zip(b.Entries).Where(p => p.First != p.Second).ToList();
        if (differing.Count != 1) return false;
        var (x, y) = differing[0];
        return x.Section == y.Section && x.Key == y.Key && x.Value == oldValue && y.Value == newValue
               && x.Section.Equals(section, StringComparison.OrdinalIgnoreCase) && x.Key.Equals(key, StringComparison.OrdinalIgnoreCase);
    }

    private static (EditProblem, (Encoding Encoding, int Preamble, string Text)?, ValueHit?, FileValue?) Find(
        byte[] bytes, SettingsFormat format, string section, string key)
    {
        if (bytes.Length > MaxBytes || Decode(bytes) is not { } codec) return (EditProblem.UnsupportedFile, null, null, null);
        var text = codec.Text.TrimEnd('\0');                      // some games write a C string terminator
        if (text.Contains('\0') || SettingsParsers.Locate(text, format, section, key) is not { } hits)
            return (EditProblem.UnsupportedFile, null, null, null);
        if (hits.Count == 0) return (EditProblem.Missing, null, null, null);
        if (hits.Count > 1 || !hits[0].Usable) return (EditProblem.NotOnce, null, null, null);
        var hit = hits[0];
        var raw = text.Substring(hit.Start, hit.Length);
        if (hit.Kind == ValueKind.Text && !IsSimple(raw, hit.Quoted)) return (EditProblem.NotSimple, null, null, null);
        return (EditProblem.None, codec, hit, new FileValue(hit.Section, hit.Key, raw, hit.Kind, hit.Quoted));
    }

    /// <summary>UTF-8 with or without a mark, or UTF-16 with one. Null unless encoding the text again gives the same bytes.</summary>
    private static (Encoding Encoding, int Preamble, string Text)? Decode(byte[] b)
    {
        Encoding encoding = new UTF8Encoding(false, true);
        int skip = 0;
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) skip = 3;
        else if (b.Length >= 2 && (b[0] == 0xFF && b[1] == 0xFE || b[0] == 0xFE && b[1] == 0xFF))
        {
            encoding = new UnicodeEncoding(bigEndian: b[0] == 0xFE, byteOrderMark: true, throwOnInvalidBytes: true);
            skip = 2;
        }
        try
        {
            var text = encoding.GetString(b, skip, b.Length - skip);
            return encoding.GetBytes(text).AsSpan().SequenceEqual(b.AsSpan(skip)) ? (encoding, skip, text) : null;
        }
        catch (ArgumentException) { return null; }                // invalid bytes for the encoding
    }
}
