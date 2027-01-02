using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GameHitch.Core.Settings.Changes;

/// <summary>
/// One suggested change to one setting, waiting for the player. It holds no path: the file is found again among the ones
/// GameHitch locates for the game, and must match both <paramref name="File"/> and <paramref name="FileKey"/>.
/// </summary>
/// <param name="File">The file's label as the settings list shows it ("{Documents}/Game/x.ini").</param>
/// <param name="FileKey">A hash of the file's full path, so a label cannot come to mean another file.</param>
/// <param name="OldValue">The text the file held when the change was suggested.</param>
/// <param name="NewValue">The text that would be written.</param>
public sealed record ChangeProposal(
    string Id, DateTime CreatedUtc, string GameId, string File, string FileKey, string Section, string Key, string OldValue, string NewValue);

public enum ChangeState
{
    Pending,
    /// <summary>The player approved it and the write has started. It stays so only if GameHitch was stopped midway.</summary>
    Applying,
    Applied,
    Dismissed,
    Undone,
    Failed,
    /// <summary>The file was replaced, but could not be read back to check it. It can still be undone.</summary>
    Unverified,
}

/// <summary>What the game did with an applied change, looked at after the next recording.</summary>
public enum KeptState
{
    NotChecked,
    Kept,
    /// <summary>The file holds the old value or another one again.</summary>
    NotKept,
    /// <summary>A later change to the same setting replaced this one before it could be checked.</summary>
    Superseded,
}

/// <param name="Name">For the history list only. What the player approves is described from the table, never from this.</param>
/// <param name="FoundValue">The value found when <paramref name="Kept"/> was decided.</param>
public sealed record ChangeRecord(
    ChangeProposal Proposal, ChangeState State, string GameName, string Name,
    DateTime? AppliedUtc = null, DateTime? UndoneUtc = null, KeptState Kept = KeptState.NotChecked, string? FoundValue = null);

public enum ChangeProblem
{
    None,
    Off, AlreadyWaiting, NotWaiting, Expired, NotWhatWasShown, WrongGame, Busy,
    UnknownSetting, ValueNotAllowed, UnknownCurrentValue, AlreadySet,
    NoFile, MoreThanOneFile, SettingMissing, SettingNotOnce, UnsupportedFile,
    ProtectedFile, ReadOnlyFile, UnsafePath,
    GameRunning, CannotTellIfRunning, ChangedSince, NotApplied, NoBackup,
    WriteFailed, Restored, RestoreFailed, NotReadBack,
}

/// <summary>What happened. <paramref name="Message"/> is plain text without any path, so it may be shown to an AI app.</summary>
public sealed record ChangeResult(ChangeProblem Problem, string Message, ChangeRecord? Record = null)
{
    public bool Ok => Problem == ChangeProblem.None;

    public static ChangeResult Fail(ChangeProblem problem, string? detail = null, ChangeRecord? record = null) =>
        new(problem, detail is null ? Text(problem) : $"{Text(problem)} {detail}", record);

    public static string Text(ChangeProblem p) => p switch
    {
        ChangeProblem.None => "Done.",
        ChangeProblem.Off => "Changing settings is turned off in GameHitch.",
        ChangeProblem.AlreadyWaiting => "Another change is already waiting for the player.",
        ChangeProblem.NotWaiting => "That change is no longer waiting.",
        ChangeProblem.Expired => "That suggestion is too old. Ask for it again.",
        ChangeProblem.NotWhatWasShown => "The suggestion changed after it was shown, so nothing was written.",
        ChangeProblem.WrongGame => "That change belongs to another game.",
        ChangeProblem.Busy => "Another change is being saved. Try again.",
        ChangeProblem.UnknownSetting => "GameHitch doesn't know that setting well enough to change it.",
        ChangeProblem.ValueNotAllowed => "That value isn't allowed for this setting.",
        ChangeProblem.UnknownCurrentValue => "The setting holds a value GameHitch doesn't know, so it won't change it.",
        ChangeProblem.AlreadySet => "The setting already has that value.",
        ChangeProblem.NoFile => "GameHitch can't find that settings file for this game.",
        ChangeProblem.MoreThanOneFile => "More than one settings file holds that setting. Say which file.",
        ChangeProblem.SettingMissing => "The settings file doesn't hold that setting. GameHitch only changes what is already there.",
        ChangeProblem.SettingNotOnce => "That setting appears more than once, or in a form GameHitch can't change safely.",
        ChangeProblem.UnsupportedFile => "GameHitch can't change this kind of settings file.",
        ChangeProblem.ProtectedFile => "GameHitch never changes that file.",
        ChangeProblem.ReadOnlyFile => "The settings file is read-only, so GameHitch leaves it alone.",
        ChangeProblem.UnsafePath => "The settings file is reached through a link or is only in the cloud, so GameHitch won't write it.",
        ChangeProblem.GameRunning => "Close the game first. It would overwrite the change.",
        ChangeProblem.CannotTellIfRunning => "GameHitch can't tell whether the game is closed, so it won't write.",
        ChangeProblem.ChangedSince => "The setting has changed since then, so nothing was written.",
        ChangeProblem.NotApplied => "That change isn't applied.",
        ChangeProblem.NoBackup => "The backup for that change is missing or doesn't match, so nothing was written.",
        ChangeProblem.WriteFailed => "GameHitch couldn't save the settings file. It is unchanged.",
        ChangeProblem.Restored => "The file didn't come out as expected, so the backup was put back.",
        ChangeProblem.RestoreFailed => "The file didn't come out as expected and the backup couldn't be put back. Restore it from GameHitch's backup.",
        ChangeProblem.NotReadBack => "GameHitch saved the file but couldn't read it back to check it. Undo is still available.",
        _ => "That didn't work.",
    };
}

/// <summary>The stored form of a change. Anything that is not exactly right reads as "no change": a damaged or edited file
/// can never cause a write or an error.</summary>
public static partial class ChangeJson
{
    public const int MaxBytes = 16 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, MaxDepth = 8, Converters = { new JsonStringEnumConverter() },
    };

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Hex32();

    public static bool IsId(string? id) => id is { Length: 32 } && Hex32().IsMatch(id);

    public static string Write(ChangeRecord record) => JsonSerializer.Serialize(record, Options);

    public static ChangeRecord? Read(string json)
    {
        try
        {
            var r = JsonSerializer.Deserialize<ChangeRecord>(json, Options);
            if (r?.Proposal is not { } p || !IsId(p.Id) || !IsId(p.FileKey)) return null;
            if (!Text(p.GameId, 400, required: true) || !Text(p.File, 600, required: true) || !Text(p.Section, 200) || !Text(p.Key, 200, required: true)) return null;
            if (!SettingEdit.IsSimple(p.OldValue, quoted: true) || !SettingEdit.IsSimple(p.NewValue, quoted: true)) return null;
            if (!Text(r.GameName, 400) || !Text(r.Name, 200) || (r.FoundValue is not null && !SettingEdit.IsSimple(r.FoundValue, quoted: true))) return null;
            return Enum.IsDefined(r.State) && Enum.IsDefined(r.Kept) ? r : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException) { return null; }
    }

    private static bool Text(string? s, int max, bool required = false) =>
        s is not null && s.Length <= max && (!required || s.Length > 0) && !s.Any(char.IsControl);
}
