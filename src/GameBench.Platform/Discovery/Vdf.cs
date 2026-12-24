using System.Text;

namespace GameBench.Platform.Discovery;

/// <summary>Minimal Valve KeyValues (text VDF/ACF) parser: nested objects of string -> string | object.</summary>
public static class Vdf
{
    public static Dictionary<string, object> Parse(string text)
    {
        int i = 0;
        var root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        ParseObject(text, ref i, root, topLevel: true);
        return root;
    }

    public static Dictionary<string, object> ParseFile(string path) => Parse(File.ReadAllText(path));

    private static void ParseObject(string t, ref int i, Dictionary<string, object> into, bool topLevel)
    {
        while (true)
        {
            SkipWs(t, ref i);
            if (i >= t.Length) return;
            if (t[i] == '}') { i++; return; }
            string key = ReadToken(t, ref i);
            SkipWs(t, ref i);
            if (i < t.Length && t[i] == '{')
            {
                i++;
                var child = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                ParseObject(t, ref i, child, false);
                into[key] = child;
            }
            else into[key] = ReadToken(t, ref i);
        }
    }

    private static void SkipWs(string t, ref int i)
    {
        while (i < t.Length)
        {
            if (char.IsWhiteSpace(t[i])) i++;
            else if (t[i] == '/' && i + 1 < t.Length && t[i + 1] == '/') { while (i < t.Length && t[i] != '\n') i++; }
            else break;
        }
    }

    private static string ReadToken(string t, ref int i)
    {
        if (i >= t.Length) return "";
        if (t[i] != '"')
        {
            int s = i;
            while (i < t.Length && !char.IsWhiteSpace(t[i]) && t[i] != '{' && t[i] != '}') i++;
            return t[s..i];
        }
        i++;
        var sb = new StringBuilder();
        while (i < t.Length && t[i] != '"')
        {
            if (t[i] == '\\' && i + 1 < t.Length)
            {
                i++;
                sb.Append(t[i] switch { 'n' => '\n', 't' => '\t', _ => t[i] });
            }
            else sb.Append(t[i]);
            i++;
        }
        i++;
        return sb.ToString();
    }

    public static string? Str(this Dictionary<string, object> d, string key) => d.TryGetValue(key, out var v) ? v as string : null;
    public static Dictionary<string, object>? Obj(this Dictionary<string, object> d, string key) => d.TryGetValue(key, out var v) ? v as Dictionary<string, object> : null;
}
