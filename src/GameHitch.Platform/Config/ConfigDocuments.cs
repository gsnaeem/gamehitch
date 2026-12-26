using System.Text;
using System.Text.RegularExpressions;
using GameHitch.Core.Profiles;

namespace GameHitch.Platform.Config;

public interface IConfigDocument
{
    string? Get(ProfileSetting s);
    void Set(ProfileSetting s, string value);
    void Save();
}

/// <summary>Line-preserving text file: edits touch only the lines they change, keeping encoding, BOM and line endings.</summary>
public abstract class TextConfigBase
{
    protected readonly List<string> Lines;
    protected readonly string Path;
    protected readonly Encoding Enc;
    protected readonly string Eol;
    private readonly bool _trailingEol;

    protected TextConfigBase(string path)
    {
        Path = path;
        var bytes = File.ReadAllBytes(path);
        (Enc, int skip) = DetectEncoding(bytes);
        var text = Enc.GetString(bytes, skip, bytes.Length - skip);
        Eol = text.Contains("\r\n") ? "\r\n" : "\n";
        _trailingEol = text.EndsWith('\n');
        Lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (_trailingEol && Lines.Count > 0 && Lines[^1] == "") Lines.RemoveAt(Lines.Count - 1);
    }

    private static (Encoding, int) DetectEncoding(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return (new UTF8Encoding(true), 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return (new UnicodeEncoding(false, true), 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return (new UnicodeEncoding(true, true), 2);
        try { new UTF8Encoding(false, true).GetString(b); return (new UTF8Encoding(false), 0); }
        catch { return (Encoding.Latin1, 0); }
    }

    public void Save()
    {
        var text = string.Join(Eol, Lines) + (_trailingEol ? Eol : "");
        var preamble = Enc.GetPreamble();
        var body = Enc.GetBytes(text);
        var tmp = Path + ".gb-tmp";
        using (var fs = File.Create(tmp)) { fs.Write(preamble); fs.Write(body); }
        File.Move(tmp, Path, overwrite: true);          // atomic replace; never leaves a half-written config
    }
}

/// <summary>INI files (Unreal GameUserSettings.ini / Engine.ini, Rocket League TASystemSettings.ini, ...).</summary>
public sealed class IniDocument : TextConfigBase, IConfigDocument
{
    public IniDocument(string path) : base(path) { }

    public string? Get(ProfileSetting s) => Get(s.Locator.Section ?? "", s.Locator.Key ?? "");
    public void Set(ProfileSetting s, string value) => Set(s.Locator.Section ?? "", s.Locator.Key ?? "", value);

    private (int start, int end)? FindSection(string section)
    {
        for (int i = 0; i < Lines.Count; i++)
        {
            var t = Lines[i].Trim();
            if (t.Length > 2 && t[0] == '[' && t[^1] == ']' && string.Equals(t[1..^1], section, StringComparison.OrdinalIgnoreCase))
            {
                int end = i + 1;
                while (end < Lines.Count && !(Lines[end].TrimStart().StartsWith('['))) end++;
                return (i, end);
            }
        }
        return null;
    }

    private int FindKey(string section, string key)
    {
        var sec = FindSection(section);
        if (sec is null) return -1;
        for (int i = sec.Value.start + 1; i < sec.Value.end; i++)
        {
            var l = Lines[i];
            int eq = l.IndexOf('=');
            if (eq > 0 && string.Equals(l[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    public string? Get(string section, string key)
    {
        int i = FindKey(section, key);
        return i < 0 ? null : Lines[i][(Lines[i].IndexOf('=') + 1)..].Trim();
    }

    public void Set(string section, string key, string value)
    {
        int i = FindKey(section, key);
        if (i >= 0)
        {
            var l = Lines[i];
            Lines[i] = l[..(l.IndexOf('=') + 1)] + value;
            return;
        }
        var sec = FindSection(section);
        if (sec is null) { Lines.Add($"[{section}]"); Lines.Add($"{key}={value}"); return; }
        int at = sec.Value.end;
        while (at > sec.Value.start + 1 && string.IsNullOrWhiteSpace(Lines[at - 1])) at--;   // keep trailing blank lines after the block
        Lines.Insert(at, $"{key}={value}");
    }
}

/// <summary>Valve-style key/value files as written by Apex Legends: <c>"setting.shadow_enable"    "1"</c>.</summary>
public sealed partial class KvCfgDocument : TextConfigBase, IConfigDocument
{
    [GeneratedRegex("^(\\s*)\"(?<k>[^\"]+)\"(?<sp>\\s+)\"(?<v>[^\"]*)\"(?<rest>.*)$")]
    private static partial Regex Line();

    public KvCfgDocument(string path) : base(path) { }

    public string? Get(ProfileSetting s) => Find(s.Locator.CfgKey ?? "") is { } i ? Line().Match(Lines[i]).Groups["v"].Value : null;

    public void Set(ProfileSetting s, string value)
    {
        string key = s.Locator.CfgKey ?? throw new InvalidOperationException($"{s.Id}: kv-cfg setting needs locator.cfgKey");
        if (Find(key) is { } i)
        {
            var m = Line().Match(Lines[i]);
            Lines[i] = $"{m.Groups[1].Value}\"{key}\"{m.Groups["sp"].Value}\"{value}\"{m.Groups["rest"].Value}";
            return;
        }
        int close = Lines.FindLastIndex(l => l.Trim() == "}");
        Lines.Insert(close < 0 ? Lines.Count : close, $"\t\"{key}\"\t\t\"{value}\"");
    }

    private int? Find(string key)
    {
        for (int i = 0; i < Lines.Count; i++)
        {
            var m = Line().Match(Lines[i]);
            if (m.Success && string.Equals(m.Groups["k"].Value, key, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return null;
    }
}
