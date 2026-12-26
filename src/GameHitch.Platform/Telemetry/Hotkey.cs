namespace GameHitch.Platform.Telemetry;

public readonly record struct HotkeySpec(uint Modifiers, uint VirtualKey, string Display);

/// <summary>Parses "CTRL+SHIFT+F9" into RegisterHotKey arguments.</summary>
public static class HotkeyParser
{
    public const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModNoRepeat = 0x4000;

    private static readonly Dictionary<string, uint> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PAUSE"] = 0x13, ["INSERT"] = 0x2D, ["DELETE"] = 0x2E, ["HOME"] = 0x24, ["END"] = 0x23, ["PAGEUP"] = 0x21, ["PAGEDOWN"] = 0x22,
        ["SCROLL"] = 0x91, ["PRINTSCREEN"] = 0x2C, ["SPACE"] = 0x20,
    };

    public static bool TryParse(string? text, out HotkeySpec spec, out string error)
    {
        spec = default; error = "";
        if (string.IsNullOrWhiteSpace(text)) { error = "No hotkey set."; return false; }
        uint mods = 0, vk = 0; bool haveKey = false;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL" or "CONTROL": mods |= ModControl; continue;
                case "ALT": mods |= ModAlt; continue;
                case "SHIFT": mods |= ModShift; continue;
            }
            if (haveKey) { error = $"'{text}': only one non-modifier key is allowed."; return false; }
            haveKey = true;
            if (raw.Length is 2 or 3 && (raw[0] is 'F' or 'f') && int.TryParse(raw[1..], out int f) && f is >= 1 and <= 24) vk = (uint)(0x70 + f - 1);
            else if (raw.Length == 1 && char.IsAsciiLetter(raw[0])) vk = char.ToUpperInvariant(raw[0]);
            else if (raw.Length == 1 && char.IsAsciiDigit(raw[0])) vk = raw[0];
            else if (Named.TryGetValue(raw, out var n)) vk = n;
            else { error = $"'{raw}' is not a supported key (use F1–F24, A–Z, 0–9, Pause, Insert, Home, End, …)."; return false; }
        }
        if (!haveKey) { error = $"'{text}' has no key."; return false; }
        bool isFunctionKey = vk is >= 0x70 and <= 0x87;
        if (mods == 0 && !isFunctionKey) { error = "A letter/number hotkey needs Ctrl, Alt or Shift so it doesn't fire while you type."; return false; }
        spec = new HotkeySpec(mods | ModNoRepeat, vk, string.Join("+", text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => s.ToUpperInvariant())));
        return true;
    }
}
