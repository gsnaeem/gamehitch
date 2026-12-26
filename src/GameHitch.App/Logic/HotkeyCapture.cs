using System.Windows.Input;
using GameHitch.Platform.Telemetry;

namespace GameHitch.App;

public enum CaptureKind { Wait, Cancel, Candidate, Unsupported }

public readonly record struct CaptureResult(CaptureKind Kind, string Text = "");

/// <summary>Press-to-set hotkey: turns a key press into "CTRL+SHIFT+F9" and only accepts one that can really be registered.</summary>
public static class HotkeyCapture
{
    public static CaptureResult Read(Key key, ModifierKeys mods)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System or Key.None)
            return new(CaptureKind.Wait);
        if (key == Key.Escape && mods == ModifierKeys.None) return new(CaptureKind.Cancel);
        if (mods.HasFlag(ModifierKeys.Windows)) return new(CaptureKind.Unsupported, "Windows key shortcuts are reserved by Windows. Try Ctrl, Shift or Alt.");
        var name = KeyName(key);
        if (name is null) return new(CaptureKind.Unsupported, "That key can't be used. Try F1 to F12, a letter or a number with Ctrl, Shift or Alt.");
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("CTRL");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("SHIFT");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("ALT");
        parts.Add(name);
        return new(CaptureKind.Candidate, string.Join("+", parts));
    }

    private static string? KeyName(Key k) => k switch
    {
        >= Key.F1 and <= Key.F24 => "F" + (k - Key.F1 + 1),
        >= Key.A and <= Key.Z => k.ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (k - Key.D0))).ToString(),
        Key.Pause => "PAUSE", Key.Insert => "INSERT", Key.Delete => "DELETE", Key.Home => "HOME", Key.End => "END",
        Key.PageUp => "PAGEUP", Key.PageDown => "PAGEDOWN", Key.Scroll => "SCROLL", Key.Snapshot => "PRINTSCREEN", Key.Space => "SPACE",
        _ => null,
    };

    /// <summary>
    /// Registers the candidate. On any failure the previous hotkey is registered again and an explanation is returned;
    /// the caller saves the setting only when this returns null.
    /// </summary>
    public static string? TryApply(string candidate, string previous, Func<string, string?> register)
    {
        var error = Validate(candidate) ?? Explain(register(candidate), candidate);
        if (error is not null) register(previous);
        return error;
    }

    public static string? Validate(string candidate)
    {
        if (HotkeyParser.TryParse(candidate, out _, out var error)) return null;
        return error.Contains("needs Ctrl", StringComparison.Ordinal)
            ? "Add Ctrl, Shift or Alt, so it doesn't start recording while you type."
            : "That key combination can't be used. Try another one.";
    }

    private static string? Explain(string? registerError, string candidate) =>
        registerError is null ? null
        : registerError.Contains("already used", StringComparison.OrdinalIgnoreCase)
            ? $"{Words.Hotkey(candidate)} is already used by another program. Pick a different one."
            : $"Windows wouldn't accept {Words.Hotkey(candidate)}. Pick a different one.";
}
