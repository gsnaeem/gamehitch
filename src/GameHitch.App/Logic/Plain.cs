using System.Text.RegularExpressions;

namespace GameHitch.App;

/// <summary>Turns engine messages into words a player understands. The raw text stays in the log file.</summary>
public static class Plain
{
    private static readonly (string Pattern, string Replacement)[] Words =
    {
        (@"PresentMon(\.exe)?", "the frame reader"), (@"\bETW\b", "Windows frame timing"), (@"swap ?chains?", "screen output"),
        (@"\bprocesses\b", "apps"), (@"\bprocess\b", "app"), (@"\bhitches\b|\bhitch\(es\)", "stutters"), (@"\bhitch\b", "stutter"),
        (@"\barmed\b", "ready"), (@"\barming\b", "getting ready"), (@"\bArm recorder\b", "Give permission"), (@"\barm\b", "set up"),
    };

    public static string Sanitize(string text)
    {
        foreach (var (pattern, replacement) in Words) text = Regex.Replace(text, pattern, replacement, RegexOptions.IgnoreCase);
        return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;
    }

    /// <summary>A failed recording, permission request or analysis, explained.</summary>
    public static string Error(string message)
    {
        bool Has(string s) => message.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("access denied") || Has("access is denied"))
            return "Windows blocked the frame reader. This usually means a game with strict anti-cheat was already running. Close the game, restart GameHitch, then start the game.";
        if (Has("was declined")) return "You chose No on the Windows prompt, so GameHitch can't record yet.";
        if (Has("No frames were captured") || Has("recorded no frames"))
            return "GameHitch didn't see any frames. Make sure the game was running and on screen while you recorded.";
        if (Has("PresentMon.exe not found")) return "A file GameHitch needs is missing. Install GameHitch again.";
        if (Has("capture helper")) return "The background helper stopped. Give permission again.";
        if (Has("frames in the selected range")) return "That part of the recording is too short to analyse. Pick a longer range.";
        return Sanitize(message.Trim());
    }
}
