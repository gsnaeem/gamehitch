namespace GameHitch.Core.Settings;

/// <summary>How the text of a settings file is laid out. The location rules name the format; it is never guessed.</summary>
public enum SettingsFormat { Ini, KeyValues, Cvar, Json, Xml, Lua, UnityPrefs }

public enum SettingsFileStatus { Read, Binary, TooLarge, UnknownFormat, TooSlow, Inaccessible }

/// <summary>One setting that passed the privacy filter. <paramref name="Value"/> is the text as the game wrote it.</summary>
public sealed record SettingEntry(string Section, string Key, string Value);

/// <param name="Settings">How many settings it held another value for than the file that is shown.</param>
public sealed record DifferingFile(string File, int Settings);

public sealed class SettingsFile
{
    /// <summary>Where the file is, written with a folder token ("{Documents}/Game/x.ini"). Never a personal path.</summary>
    public string Label { get; set; } = "";
    public string Engine { get; set; } = "";
    public SettingsFormat Format { get; set; }
    public SettingsFileStatus Status { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    /// <summary>Place in the list of files looked for (0 is the game's main one); null when there is no such order.</summary>
    public int? Rank { get; set; }
    /// <summary>First 16 hex characters of the SHA-256 of the whole file.</summary>
    public string? Hash { get; set; }
    public List<SettingEntry> Entries { get; set; } = new();
    /// <summary>How many keys were read and deliberately not stored. Only the count is kept.</summary>
    public int Dropped { get; set; }
    /// <summary>Some allowed keys did not fit, so a missing key does not mean the game removed it.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Which layer located the settings files.</summary>
public enum DiscoveryMethod { None, UserChoice, KnownGameRule, EngineRule, Catalogue }

public sealed class GameSettingsSnapshot
{
    public DiscoveryMethod Method { get; set; }
    public int Version { get; set; } = 1;
    public string GameId { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public List<SettingsFile> Files { get; set; } = new();
}

/// <summary>Display, driver and Windows state around a recording. Every value is optional; null means "not known".</summary>
public sealed record SystemSettings
{
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? RefreshHz { get; init; }
    public string? DriverVersion { get; init; }
    public string? PresentMode { get; init; }
    /// <summary>Frame limit in FPS; 0 means "no limit".</summary>
    public double? FrameCap { get; init; }
    public bool? Hags { get; init; }
    public bool? GameMode { get; init; }
}

/// <summary>Everything the comparison needs about one recording.</summary>
public sealed record RecordingSettings
{
    public required DateTime StartedUtc { get; init; }
    public required DateTime EndedUtc { get; init; }
    /// <summary>Snapshot taken when the recording started.</summary>
    public GameSettingsSnapshot? Start { get; init; }
    /// <summary>Optional later snapshot: at recording end, or after the game closed.</summary>
    public GameSettingsSnapshot? Later { get; init; }
    public SystemSettings? System { get; init; }
    /// <summary>The player's own answer to "What did you change?".</summary>
    public string? PlayerNote { get; init; }
}
