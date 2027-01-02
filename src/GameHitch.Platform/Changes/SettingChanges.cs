using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using GameHitch.Core;
using GameHitch.Core.Profiles;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Changes;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.Platform.Changes;

/// <summary>A proposal described for the player. Everything but the proposal comes from the table and the file as they are now.</summary>
/// <param name="FilePath">The real file, to show to the player only. Never store or send it.</param>
/// <param name="Blocker">Why it cannot be applied right now; None when it can.</param>
public sealed record ChangePreview(ChangeProposal Proposal, string Name, string OldLabel, string NewLabel, string? FilePath,
    TuningEntry? Entry, ChangeProblem Blocker, string Message)
{
    public bool CanApply => Blocker == ChangeProblem.None;
}

/// <summary>A past change described from the table and the files as they are now, for the history list.</summary>
/// <param name="FilePath">The real file, to show to the player only; null when it is no longer found.</param>
public sealed record ChangeDescription(string Name, string OldLabel, string NewLabel, string? FoundLabel, string? FilePath);

/// <summary>
/// Changes to games' settings: one suggested change at a time, written only when the player approves it, only while the
/// game is closed, with a backup, a read-back and an undo. Nothing here throws, and no message holds a path.
/// </summary>
public sealed class SettingChanges
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private readonly ChangeStore _store;
    private readonly ITuningTable _table;
    private readonly Func<GameRecord, SettingsCapturer> _capturer;
    private readonly Func<bool> _enabled;
    private readonly Func<IReadOnlyCollection<string>> _running;
    private readonly Func<GameRecord, GameProfile?> _profile;
    private readonly Func<DateTime> _now;

    /// <summary>For tests: run just before the last checks, and just after the file was replaced.</summary>
    internal Action<string>? BeforeReplace { get; set; }
    internal Action<string>? AfterReplace { get; set; }

    /// <param name="capturer">The same reader that takes the settings snapshots, so only files it finds can be written.</param>
    /// <param name="enabled">Whether the player has turned changes on (<c>AppSettings.AllowSettingChanges</c>).</param>
    /// <param name="running">Names of the running programs, without ".exe".</param>
    public SettingChanges(ChangeStore store, ITuningTable table, Func<GameRecord, SettingsCapturer> capturer, Func<bool> enabled,
        Func<GameRecord, GameProfile?>? profile = null, Func<IReadOnlyCollection<string>>? running = null, Func<DateTime>? now = null)
    {
        _store = store; _table = table; _capturer = capturer; _enabled = enabled;
        _profile = profile ?? (_ => null);
        _running = running ?? SettingsRecorder.RunningPrograms;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public bool Enabled
    {
        get { try { return _enabled(); } catch { return false; } }
    }

    /// <summary>The change waiting for the player, or null.</summary>
    public ChangeProposal? Pending() =>
        Enabled ? _store.All().FirstOrDefault(r => r.State == ChangeState.Pending && !Expired(r.Proposal))?.Proposal : null;

    /// <summary>One game's changes in the words of the table, in the order given. Reads only.</summary>
    public IReadOnlyList<ChangeDescription> Describe(IReadOnlyList<ChangeRecord> records, GameRecord game)
    {
        var sources = Locate(game);
        return records.Select(record =>
        {
            var p = record.Proposal;
            try
            {
                var source = sources.FirstOrDefault(s => Fingerprint(s.Path) == p.FileKey);
                var entry = source is null ? null : _table.Find(source.Engine, p.Section, p.Key);
                return new ChangeDescription(entry?.Name ?? record.Name, Label(entry, p.OldValue), Label(entry, p.NewValue),
                    record.FoundValue is { } found ? Label(entry, found) : null, source?.Path);
            }
            catch (Exception) { return new ChangeDescription(record.Name, p.OldValue, p.NewValue, record.FoundValue, null); }
        }).ToList();
    }

    private static string Label(TuningEntry? entry, string raw) =>
        entry?.Values.FirstOrDefault(v => v.Raw.Equals(raw, StringComparison.OrdinalIgnoreCase))?.Label ?? raw;

    /// <summary>Applied, dismissed, undone and failed changes, newest first.</summary>
    public IReadOnlyList<ChangeRecord> History() => _store.All().Where(r => r.State != ChangeState.Pending).ToList();

    public string BackupPath(string id) => _store.BackupPath(id);

    private bool Expired(ChangeProposal p) => _now() - p.CreatedUtc > Lifetime || p.CreatedUtc - _now() > TimeSpan.FromMinutes(5);

    /// <summary>
    /// Saves a suggestion for the player. Writes no game file. <paramref name="file"/> is a file label from the settings
    /// list, needed only when several files hold the setting.
    /// </summary>
    public ChangeResult Propose(GameRecord game, string section, string key, string value, string? file = null) => !Enabled
        ? ChangeResult.Fail(ChangeProblem.Off)                          // before anything is created or read
        : Locked(() =>
    {
        if (Pending() is not null) return ChangeResult.Fail(ChangeProblem.AlreadyWaiting);
        if (section is null || string.IsNullOrEmpty(key) || !SettingEdit.IsSimple(value, quoted: true)) return ChangeResult.Fail(ChangeProblem.ValueNotAllowed);

        var sources = Locate(game);
        if (file is not null) sources = sources.Where(s => s.Label.Equals(file, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sources.Count == 0) return ChangeResult.Fail(ChangeProblem.NoFile);

        var found = new List<(SourceFile Source, byte[] Bytes, EditProblem Problem, FileValue? Value)>();
        var unreadable = ChangeProblem.None;
        foreach (var source in sources)
        {
            var path = GuardedFile.Check(source, forWriting: false);
            if (path != ChangeProblem.None || GuardedFile.Read(source.Path) is not { } bytes)
            {
                unreadable = path == ChangeProblem.None ? ChangeProblem.UnsupportedFile : path;
                continue;
            }
            var (problem, current) = SettingEdit.Read(bytes, source.Format, section, key);
            if (problem == EditProblem.UnsupportedFile) unreadable = ChangeProblem.UnsupportedFile;
            else if (problem != EditProblem.Missing) found.Add((source, bytes, problem, current));
        }
        if (found.Count == 0) return ChangeResult.Fail(unreadable == ChangeProblem.None ? ChangeProblem.SettingMissing : unreadable);
        if (found.Count > 1)
            return ChangeResult.Fail(ChangeProblem.MoreThanOneFile, "Files: " + string.Join(", ", found.Select(f => f.Source.Label)) + ".");

        var target = found[0];
        if (target.Value is not { } old) return ChangeResult.Fail(Map(target.Problem));
        if (_table.Find(target.Source.Engine, old.Section, old.Key) is not { } entry) return ChangeResult.Fail(ChangeProblem.UnknownSetting);
        var check = ChangeRules.Check(entry, old.Raw, value);
        if (check.Problem != ChangeProblem.None) return ChangeResult.Fail(check.Problem, check.Detail);
        var blocked = Protected(game, target.Source);
        if (blocked == ChangeProblem.None) blocked = GuardedFile.Check(target.Source, forWriting: true);
        if (blocked != ChangeProblem.None) return ChangeResult.Fail(blocked);
        var (edit, _) = SettingEdit.Replace(target.Bytes, target.Source.Format, old.Section, old.Key, old.Raw, check.NewRaw);
        if (edit != EditProblem.None) return ChangeResult.Fail(Map(edit));

        var proposal = new ChangeProposal(Guid.NewGuid().ToString("N"), _now(), game.Id, target.Source.Label, Fingerprint(target.Source.Path),
            old.Section, old.Key, old.Raw, check.NewRaw);
        var record = new ChangeRecord(proposal, ChangeState.Pending, Clean(game.Name, 400), Clean(entry.Name, 200));
        if (ChangeJson.Read(ChangeJson.Write(record)) is null) return ChangeResult.Fail(ChangeProblem.UnsupportedFile);
        _store.Save(record);
        _store.Prune();
        return new ChangeResult(ChangeProblem.None, "Saved. The player has to approve it in GameHitch.", record);
    });

    /// <summary>What to show the player, and whether Apply would work right now.</summary>
    public ChangePreview Preview(ChangeProposal proposal, GameRecord game)
    {
        try
        {
            var target = Resolve(proposal, game);
            var blocker = !Enabled ? ChangeProblem.Off : target.Problem;
            return new ChangePreview(proposal, target.Entry?.Name ?? proposal.Key, Label(target.Entry, proposal.OldValue),
                Label(target.Entry, proposal.NewValue), target.Source?.Path, target.Entry,
                blocker, blocker == ChangeProblem.None ? "" : ChangeResult.Text(blocker));
        }
        catch (Exception)
        {
            return new ChangePreview(proposal, proposal.Key, proposal.OldValue, proposal.NewValue, null, null,
                ChangeProblem.NoFile, ChangeResult.Text(ChangeProblem.NoFile));
        }
    }

    /// <summary>
    /// Writes an approved change. Call this only for the player's own click, with the proposal exactly as it was shown:
    /// if the stored one differs by then, nothing is written.
    /// </summary>
    public ChangeResult Apply(ChangeProposal shown, GameRecord game) => Locked(() =>
    {
        if (!Enabled) return ChangeResult.Fail(ChangeProblem.Off);
        if (_store.Get(shown.Id) is not { State: ChangeState.Pending } record) return ChangeResult.Fail(ChangeProblem.NotWaiting);
        if (record.Proposal != shown) return ChangeResult.Fail(ChangeProblem.NotWhatWasShown);
        if (Expired(shown)) return ChangeResult.Fail(ChangeProblem.Expired);

        var target = Resolve(shown, game);
        if (target.Problem != ChangeProblem.None) return ChangeResult.Fail(target.Problem, target.Check?.Detail, record);
        var (edit, next) = SettingEdit.Replace(target.Bytes!, target.Source!.Format, shown.Section, shown.Key, shown.OldValue, shown.NewValue);
        if (edit != EditProblem.None) return ChangeResult.Fail(Map(edit), record: record);

        _store.SaveBackup(shown.Id, target.Bytes!);
        _store.Save(record with { State = ChangeState.Applying });     // so that a crash from here on can still be undone
        var problem = Write(target.Source!, target.Bytes!, next!, game);
        record = record with
        {
            State = problem switch
            {
                ChangeProblem.None => ChangeState.Applied,
                ChangeProblem.Restored or ChangeProblem.RestoreFailed => ChangeState.Failed,
                _ => ChangeState.Pending,                               // nothing was written: it can be tried again
            },
            AppliedUtc = problem == ChangeProblem.None ? _now() : null,
        };
        Note(record);
        return problem == ChangeProblem.None ? new ChangeResult(problem, "Changed.", record) : ChangeResult.Fail(problem, record: record);
    });

    /// <summary>Takes a waiting change off the list without writing anything.</summary>
    public ChangeResult Dismiss(string id) => Locked(() =>
    {
        if (_store.Get(id) is not { State: ChangeState.Pending } record) return ChangeResult.Fail(ChangeProblem.NotWaiting);
        _store.Save(record = record with { State = ChangeState.Dismissed });
        return new ChangeResult(ChangeProblem.None, "Dismissed.", record);
    });

    /// <summary>
    /// Puts the old value back, on the player's click. Only that value: whatever else the game or the player saved since
    /// stays. Allowed even when changes have been turned off.
    /// </summary>
    public ChangeResult Undo(string id, GameRecord game) => Locked(() =>
    {
        if (_store.Get(id) is not { State: ChangeState.Applied or ChangeState.Applying } record) return ChangeResult.Fail(ChangeProblem.NotApplied);
        var p = record.Proposal;
        if (p.GameId != game.Id) return ChangeResult.Fail(ChangeProblem.WrongGame);
        var sources = Locate(game).Where(s => Fingerprint(s.Path) == p.FileKey).ToList();
        if (sources.Count != 1) return ChangeResult.Fail(ChangeProblem.NoFile, record: record);
        var source = sources[0];
        var blocked = Protected(game, source);
        if (blocked == ChangeProblem.None) blocked = GuardedFile.Check(source, forWriting: true);
        if (blocked != ChangeProblem.None) return ChangeResult.Fail(blocked, record: record);
        if (_table.Find(source.Engine, p.Section, p.Key) is null) return ChangeResult.Fail(ChangeProblem.UnknownSetting, record: record);
        if (GuardedFile.Read(source.Path) is not { } bytes) return ChangeResult.Fail(ChangeProblem.UnsupportedFile, record: record);

        var (read, current) = SettingEdit.Read(bytes, source.Format, p.Section, p.Key);
        if (current is null) return ChangeResult.Fail(Map(read), record: record);
        if (SettingsComparer.SameValue(current.Raw, p.OldValue))
        {
            _store.Save(record = record with { State = ChangeState.Undone, UndoneUtc = _now() });
            return new ChangeResult(ChangeProblem.None, "The setting already has its old value.", record);
        }
        if (!SettingsComparer.SameValue(current.Raw, p.NewValue)) return ChangeResult.Fail(ChangeProblem.ChangedSince, record: record);

        // The old value is only taken on trust if the backup really held it.
        if (_store.ReadBackup(id) is not { } backup || SettingEdit.Read(backup, source.Format, p.Section, p.Key).Value?.Raw != p.OldValue)
            return ChangeResult.Fail(ChangeProblem.NoBackup, record: record);
        var (edit, next) = SettingEdit.Replace(bytes, source.Format, p.Section, p.Key, current.Raw, p.OldValue);
        if (edit != EditProblem.None) return ChangeResult.Fail(Map(edit), record: record);
        if (Closed(game) is var closed and not ChangeProblem.None) return ChangeResult.Fail(closed, record: record);

        _store.SaveBackup(id, bytes, beforeUndo: true);
        var problem = Write(source, bytes, next!, game);
        if (problem != ChangeProblem.None) return ChangeResult.Fail(problem, record: record);
        Note(record = record with { State = ChangeState.Undone, UndoneUtc = _now() });
        return new ChangeResult(problem, "Undone.", record);
    });

    /// <summary>
    /// Whether the game kept the applied changes, decided once, after a recording made since. Call it when a recording's
    /// settings are saved; while the game runs it decides nothing, because games often save when they close. Reads only.
    /// Returns the changes decided now.
    /// </summary>
    public IReadOnlyList<ChangeRecord> CheckKept(GameRecord game, DateTime recordingStartedUtc)
    {
        var decided = new List<ChangeRecord>();
        try
        {
            if (Closed(game) != ChangeProblem.None) return decided;
            using var held = _store.Lock();
            if (held is null) return decided;
            var waiting = _store.All()
                .Where(r => r.State == ChangeState.Applied && r.Kept == KeptState.NotChecked && r.Proposal.GameId == game.Id)
                .OrderByDescending(r => r.AppliedUtc).ToList();
            if (waiting.Count == 0) return decided;

            var sources = Locate(game);
            var seen = new HashSet<(string, string, string)>();
            foreach (var record in waiting)
            {
                var p = record.Proposal;
                KeptState kept; string? now = null;
                if (!seen.Add((p.FileKey, p.Section.ToLowerInvariant(), p.Key.ToLowerInvariant()))) kept = KeptState.Superseded;
                else
                {
                    if (record.AppliedUtc is not { } applied || recordingStartedUtc <= applied) continue;
                    var source = sources.FirstOrDefault(s => Fingerprint(s.Path) == p.FileKey);
                    if (source is null || GuardedFile.Check(source, forWriting: false) != ChangeProblem.None
                        || GuardedFile.Read(source.Path) is not { } bytes) continue;          // unknown: look again next time
                    now = SettingEdit.Read(bytes, source.Format, p.Section, p.Key).Value?.Raw;
                    if (now is null) continue;
                    kept = SettingsComparer.SameValue(now, p.NewValue) ? KeptState.Kept : KeptState.NotKept;
                }
                var next = record with { Kept = kept, FoundValue = now };
                _store.Save(next);
                decided.Add(next);
            }
        }
        catch (Exception) { }
        return decided;
    }

    /// <summary>The game's file has been dealt with; failing to note it must not report otherwise. The record then stays
    /// as it was before the write, which Undo and the read of the file still handle.</summary>
    private void Note(ChangeRecord record)
    {
        try { _store.Save(record); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Target(ChangeProblem Problem, SourceFile? Source = null, byte[]? Bytes = null, TuningEntry? Entry = null, ValueCheck? Check = null);

    /// <summary>Every condition for writing a proposal, looked at from scratch. Writes nothing.</summary>
    private Target Resolve(ChangeProposal p, GameRecord game)
    {
        if (p.GameId != game.Id) return new(ChangeProblem.WrongGame);
        var sources = Locate(game).Where(s => s.Label == p.File && Fingerprint(s.Path) == p.FileKey).ToList();
        if (sources.Count != 1) return new(ChangeProblem.NoFile);
        var source = sources[0];
        var entry = _table.Find(source.Engine, p.Section, p.Key);
        if (entry is null) return new(ChangeProblem.UnknownSetting, source);
        var blocked = Protected(game, source);
        if (blocked == ChangeProblem.None) blocked = GuardedFile.Check(source, forWriting: true);
        if (blocked != ChangeProblem.None) return new(blocked, source, Entry: entry);
        if (GuardedFile.Read(source.Path) is not { } bytes) return new(ChangeProblem.UnsupportedFile, source, Entry: entry);

        var (read, current) = SettingEdit.Read(bytes, source.Format, p.Section, p.Key);
        if (current is null) return new(Map(read), source, bytes, entry);
        if (current.Raw != p.OldValue) return new(ChangeProblem.ChangedSince, source, bytes, entry);
        var check = ChangeRules.Check(entry, p.OldValue, p.NewValue);
        var problem = check.Problem != ChangeProblem.None ? check.Problem
            : check.NewRaw != p.NewValue ? ChangeProblem.ValueNotAllowed
            : Closed(game);
        return new(problem, source, bytes, entry, check);
    }

    /// <summary>
    /// Replaces the file in one step, reads it back, and puts the original back if it holds anything but the intended bytes.
    /// </summary>
    private ChangeProblem Write(SourceFile source, byte[] original, byte[] next, GameRecord game)
    {
        var path = source.Path;
        string? temp = null;
        try
        {
            temp = GuardedFile.WriteBeside(path, next);
            BeforeReplace?.Invoke(path);
            // Looked at again as late as possible: the game may have started, or saved, in the meantime.
            var problem = Closed(game);
            if (problem == ChangeProblem.None) problem = GuardedFile.Check(source, forWriting: true);
            if (problem != ChangeProblem.None) return problem;
            if (GuardedFile.Read(path) is not { } now || !now.AsSpan().SequenceEqual(original)) return ChangeProblem.ChangedSince;
            File.Replace(temp, path, null, ignoreMetadataErrors: true);     // keeps the file's permissions and attributes
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // the read-back decides
        finally { if (temp is not null) GuardedFile.Delete(temp); }

        AfterReplace?.Invoke(path);
        var result = GuardedFile.Read(path);
        if (result is not null && result.AsSpan().SequenceEqual(next)) return ChangeProblem.None;
        if (result is not null && result.AsSpan().SequenceEqual(original)) return ChangeProblem.WriteFailed;
        return PutBack(path, original) ? ChangeProblem.Restored : ChangeProblem.RestoreFailed;
    }

    private static bool PutBack(string path, byte[] original)
    {
        string? temp = null;
        try
        {
            temp = GuardedFile.WriteBeside(path, original);
            if (File.Exists(path)) File.Replace(temp, path, null, ignoreMetadataErrors: true);
            else File.Move(temp, path);
            return GuardedFile.Read(path) is { } back && back.AsSpan().SequenceEqual(original);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally { if (temp is not null) GuardedFile.Delete(temp); }
    }

    /// <summary>None only when the game is known not to be running.</summary>
    private ChangeProblem Closed(GameRecord game)
    {
        try
        {
            var names = game.ExeNames.Concat(_profile(game)?.Match.ExeNames ?? new())
                .Select(x => Path.GetFileNameWithoutExtension(x)).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0) return ChangeProblem.CannotTellIfRunning;
            return _running().Any(names.Contains) ? ChangeProblem.GameRunning : ChangeProblem.None;
        }
        catch (Exception) { return ChangeProblem.CannotTellIfRunning; }
    }

    private ChangeProblem Protected(GameRecord game, SourceFile source)
    {
        var profile = _profile(game);
        var name = Path.GetFileName(source.Path);
        if (name.Equals("Engine.ini", StringComparison.OrdinalIgnoreCase)) return ChangeProblem.ProtectedFile;
        // A file the game's profile marks as only to be read.
        if (profile?.Config.Files.Any(f => f.ReadOnly && FileSystemName.MatchesSimpleExpression(
                Path.GetFileName(f.PathTemplate), name)) == true) return ChangeProblem.ProtectedFile;
        // A changed file in the folder of a game with anti-cheat can look like tampering.
        bool antiCheat = game.AntiCheat != AntiCheatKind.None || profile is not null && profile.AntiCheat.Kind != "none";
        return source.InInstallDir && antiCheat ? ChangeProblem.ProtectedFile : ChangeProblem.None;
    }

    private IReadOnlyList<SourceFile> Locate(GameRecord game)
    {
        try { return _capturer(game).LocateFiles(game); }
        catch (Exception) { return Array.Empty<SourceFile>(); }
    }

    private static string Fingerprint(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..32];

    private static string Clean(string s, int max) => new(s.Where(c => !char.IsControl(c)).Take(max).ToArray());

    private static ChangeProblem Map(EditProblem p) => p switch
    {
        EditProblem.None => ChangeProblem.None,
        EditProblem.Missing => ChangeProblem.SettingMissing,
        EditProblem.NotOnce => ChangeProblem.SettingNotOnce,
        EditProblem.NotSimple => ChangeProblem.UnknownCurrentValue,
        EditProblem.Differs => ChangeProblem.ChangedSince,
        _ => ChangeProblem.UnsupportedFile,
    };

    private ChangeResult Locked(Func<ChangeResult> work)
    {
        try
        {
            using var held = _store.Lock();
            return held is null ? ChangeResult.Fail(ChangeProblem.Busy) : work();
        }
        // No exception text: it could quote a path or a line of the file.
        catch (Exception) { return ChangeResult.Fail(ChangeProblem.WriteFailed); }
    }
}
