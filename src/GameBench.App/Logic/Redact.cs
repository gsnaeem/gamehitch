using System.IO;
using System.Text.RegularExpressions;

namespace GameBench.App;

/// <summary>Takes the person out of a report that is meant to be pasted somewhere public.</summary>
public static partial class Redact
{
    /// <summary>With this PC's own folders and names.</summary>
    public static string Personal(string text)
    {
        static string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var folders = new[]
        {
            (Path.GetTempPath(), "%TEMP%"), (Folder(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
            (Folder(Environment.SpecialFolder.ApplicationData), "%APPDATA%"), (Folder(Environment.SpecialFolder.UserProfile), "%USERPROFILE%"),
        };
        var names = new[] { Environment.UserName, Environment.MachineName, Environment.UserDomainName, Path.GetFileName(Folder(Environment.SpecialFolder.UserProfile)) };
        return Personal(text, folders, names);
    }

    /// <param name="folders">Personal folders, each with the variable that stands for it.</param>
    /// <param name="names">The account and PC names.</param>
    public static string Personal(string text, IEnumerable<(string Path, string Label)> folders, IEnumerable<string> names)
    {
        foreach (var (path, label) in folders.Select(f => (f.Path.TrimEnd('\\', '/'), f.Label)).Where(f => f.Item1.Length > 3).OrderByDescending(f => f.Item1.Length))
        {
            var pattern = Regex.Escape(path).Replace(@"\\", @"[\\/]") + @"(?![\p{L}\p{N}_~-])";
            text = Regex.Replace(text, pattern, label, RegexOptions.IgnoreCase);
        }
        // any other full path keeps only its last part, except where Windows and installed programs live
        text = FullPath().Replace(text, m => SharedFolder().IsMatch(m.Value) ? m.Value : @"...\" + m.Value[(m.Value.LastIndexOfAny(['\\', '/']) + 1)..]);
        text = AccountId().Replace(text, "<account>");
        text = Email().Replace(text, "<email>");
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n) && n.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length))
            text = Regex.Replace(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(name) + @"(?![\p{L}\p{N}])", "<you>", RegexOptions.IgnoreCase);
        return text;
    }

    // A drive or network path. Folder names may hold spaces; the last part ends at the first one.
    [GeneratedRegex("""(?:(?<![A-Za-z])[A-Za-z]:|(?<![\\\w.])\\\\[^\\\s"?.]+)[\\/](?:[^\\/\r\n"<>|:*?]+[\\/])*[^\\/\r\n"<>|:*?\s,;()]*""")]
    private static partial Regex FullPath();

    [GeneratedRegex("""^[A-Za-z]:[\\/](?:Windows|Program Files(?: \(x86\))?)(?:[\\/]|$)""", RegexOptions.IgnoreCase)]
    private static partial Regex SharedFolder();

    [GeneratedRegex("""S-1-(?:5-21|12-1)(?:-\d+)+""")]
    private static partial Regex AccountId();

    [GeneratedRegex("""[\w.+-]+@[\w-]+(?:\.[\w-]+)+""")]
    private static partial Regex Email();
}
