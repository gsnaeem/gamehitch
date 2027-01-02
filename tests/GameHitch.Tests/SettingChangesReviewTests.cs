using System.Text;
using GameHitch.Core;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Changes;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Platform.Changes;
using GameHitch.Platform.Discovery;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.Tests;

/// <summary>
/// Review proofs for the settings writer. Each test states the behaviour that should hold; the ones that fail show a defect.
/// Made-up files in a temp folder only; no real game, folder or registry is touched.
/// </summary>
public class SettingChangesReviewTests : TempDirTest
{
    private sealed class NoRegistry : ICurrentUserRegistry
    {
        public IReadOnlyList<(string Name, object? Value)>? Read(string subKey) => null;
    }

    private const string Original = "[ScalabilityGroups]\r\nsg.ShadowQuality=3\r\nsg.ResolutionQuality=0\r\n";

    private readonly UserFolders _folders;
    private readonly LocationRules _rules;
    private readonly GameRecord _game;
    private DateTime _clock = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    public SettingChangesReviewTests()
    {
        var user = Path.Combine(Dir, "user");
        _folders = new UserFolders(user, Path.Combine(user, "Documents"), null, null, null, null);
        Directory.CreateDirectory(Path.Combine(user, "Documents", "Invented"));
        _game = new GameRecord
        {
            Id = "manual:invented", Name = "Invented Racer", Store = Store.Manual, InstallDir = Path.Combine(Dir, "install"),
            ExeNames = new() { "racer.exe" },
        };
        _rules = new LocationRules { Games = { new GameRule { Id = "invented", Names = new() { "inventedracer" } } } };
        _rules.Games[0].Files.Add(new FileRule { Path = "{Documents}/Invented/video.ini", Format = SettingsFormat.Ini, Engine = "unreal" });
        File.WriteAllBytes(Video, Bytes(Original));
    }

    private string Video => Path.Combine(_folders.Documents!, "Invented", "video.ini");
    private string Data => Path.Combine(Dir, "data");
    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private SettingChanges Service() => new(new ChangeStore(Data), DefaultTuning.Table,
        _ => new SettingsCapturer(_rules, _folders, new NoRegistry(), forbidden: Array.Empty<string>()), () => true,
        _ => null, () => Array.Empty<string>(), () => _clock);

    private ChangeProposal Propose(SettingChanges s, string value = "0", string key = "sg.ShadowQuality")
    {
        var result = s.Propose(_game, "ScalabilityGroups", key, value);
        Assert.True(result.Ok, $"{result.Problem}: {result.Message}");
        return result.Record!.Proposal;
    }

    /// <summary>An antivirus, sync client or the game opens the file for a moment right after it was replaced.</summary>
    [Fact]
    public void AGoodWriteThatCannotBeReadBackForAMomentCanStillBeUndone()
    {
        var s = Service();
        var proposal = Propose(s);
        FileStream? held = null;
        s.AfterReplace = path => held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        ChangeResult applied;
        try { applied = s.Apply(proposal, _game); }
        finally { held?.Dispose(); }
        s.AfterReplace = null;

        // The file holds the new value: the write was fine.
        Assert.Equal(Bytes(Original.Replace("sg.ShadowQuality=3", "sg.ShadowQuality=0")), File.ReadAllBytes(Video));
        var undone = s.Undo(proposal.Id, _game);
        Assert.True(undone.Ok, $"Apply said {applied.Problem}; Undo then said {undone.Problem}: {undone.Message}");
    }

    /// <summary>The replace itself fails (file held open), then the program holding it saves. We never wrote anything.</summary>
    [Fact]
    public void WhenTheReplaceFailedAnotherProgramsSaveIsNotOverwritten()
    {
        var s = Service();
        var proposal = Propose(s);
        var theirs = Bytes(Original + "NewFromTheGame=1\r\n");
        FileStream? held = null;
        s.BeforeReplace = path => held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        s.AfterReplace = path => { held!.Dispose(); File.WriteAllBytes(path, theirs); };

        var result = s.Apply(proposal, _game);

        Assert.True(theirs.AsSpan().SequenceEqual(File.ReadAllBytes(Video)), $"{result.Problem}: the other program's save was replaced with the old file.");
    }

    /// <summary>Whatever the put-back overwrites must survive somewhere, or a game's own save is gone for good.</summary>
    [Fact]
    public void WhatThePutBackOverwritesIsKeptSomewhere()
    {
        var s = Service();
        var proposal = Propose(s);
        var theirs = Bytes(Original + "NewFromTheGame=1\r\n");
        s.AfterReplace = path => File.WriteAllBytes(path, theirs);

        s.Apply(proposal, _game);

        var everything = Directory.EnumerateFiles(Dir, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".lock"));
        Assert.Contains(everything, f => theirs.AsSpan().SequenceEqual(File.ReadAllBytes(f)));
    }

    [Fact]
    public void TheBackupOfAFailedRestoreIsNeverPruned()
    {
        var s = Service();
        var proposal = Propose(s);
        s.AfterReplace = path => { File.WriteAllText(path, "garbage"); File.SetAttributes(path, FileAttributes.ReadOnly); };
        try { Assert.Equal(ChangeProblem.RestoreFailed, s.Apply(proposal, _game).Problem); }
        finally { File.SetAttributes(Video, FileAttributes.Normal); }
        s.AfterReplace = null;
        Assert.True(File.Exists(s.BackupPath(proposal.Id)));

        // The player mends the file by hand later; meanwhile twenty ordinary suggestions are made and dismissed.
        File.WriteAllBytes(Video, Bytes(Original));
        for (int i = 0; i < 21; i++)
        {
            _clock += TimeSpan.FromMinutes(1);
            Assert.True(s.Dismiss(Propose(s).Id).Ok);
        }

        Assert.True(File.Exists(s.BackupPath(proposal.Id)), "The only copy of the original file was deleted.");
    }

    /// <summary>The file is gone after a write cut short (ReplaceFile is not a single step); the backup is on disk.</summary>
    [Fact]
    public void AnInterruptedWriteThatLostTheFileCanBeRestored()
    {
        var s = Service();
        var proposal = Propose(s);
        Assert.True(s.Apply(proposal, _game).Ok);
        var store = new ChangeStore(Data);
        store.Save(store.Get(proposal.Id)! with { State = ChangeState.Applying, AppliedUtc = null });
        File.Delete(Video);

        var undone = Service().Undo(proposal.Id, _game);

        Assert.True(undone.Ok, $"{undone.Problem}: {undone.Message}");
    }

    /// <summary>The table's own note: "A 0 (the game's default) gets no suggestion."</summary>
    [Fact]
    public void AResolutionScaleOfZeroIsLeftAlone()
    {
        var result = Service().Propose(_game, "ScalabilityGroups", "sg.ResolutionQuality", "50");
        Assert.False(result.Ok, "0 means the game's default, yet a change from it was accepted.");
    }

    /// <summary>"The setting holds a value GameHitch doesn't know, so it won't change it."</summary>
    [Fact]
    public void AQualityLevelOutsideTheListIsLeftAlone()
    {
        File.WriteAllBytes(Video, Bytes(Original.Replace("sg.ShadowQuality=3", "sg.ShadowQuality=7")));
        Assert.Equal(ChangeProblem.UnknownCurrentValue, Service().Propose(_game, "ScalabilityGroups", "sg.ShadowQuality", "0").Problem);
    }

    /// <summary>The "is the game closed" check only knows the programs the library found, and the finder drops names
    /// containing "crash", "helper", "cef", "setup", "cleanup" and others.</summary>
    [Fact]
    public void ARunningGameWhoseNameLooksLikeAToolStillBlocksTheWrite()
    {
        Directory.CreateDirectory(_game.InstallDir);
        File.WriteAllText(Path.Combine(_game.InstallDir, "CrashRacing.exe"), "");      // the game
        File.WriteAllText(Path.Combine(_game.InstallDir, "Launcher.exe"), "");
        var game = _game with { ExeNames = ExeFinder.Find(_game.InstallDir) };
        var s = new SettingChanges(new ChangeStore(Data), DefaultTuning.Table,
            _ => new SettingsCapturer(_rules, _folders, new NoRegistry(), forbidden: Array.Empty<string>()), () => true,
            _ => null, () => new[] { "CrashRacing" }, () => _clock);
        var proposed = s.Propose(game, "ScalabilityGroups", "sg.ShadowQuality", "0");
        Assert.True(proposed.Ok, proposed.Message);

        Assert.Equal(ChangeProblem.GameRunning, s.Apply(proposed.Record!.Proposal, game).Problem);
    }

    /// <summary>A manually added game's id is its folder. The proposal says it holds no path, and it goes back to the caller.</summary>
    [Fact]
    public void AProposalHoldsNoPath()
    {
        var game = _game with { Id = "manual:" + _game.InstallDir.ToLowerInvariant() };
        var result = Service().Propose(game, "ScalabilityGroups", "sg.ShadowQuality", "0");
        Assert.True(result.Ok, result.Message);
        Assert.DoesNotContain("\\", result.Record!.Proposal.GameId);
    }

    /// <summary>Undo trusts the stored record and backup: it never asks the table whether the old value is allowed.</summary>
    [Fact]
    public void AnEditedRecordCannotMakeUndoWriteAValueTheTableForbids()
    {
        var s = Service();
        var proposal = Propose(s);
        Assert.True(s.Apply(proposal, _game).Ok);
        var store = new ChangeStore(Data);
        var record = store.Get(proposal.Id)!;
        store.Save(record with { Proposal = record.Proposal with { OldValue = "999999" } });
        File.WriteAllBytes(store.BackupPath(proposal.Id), Bytes(Original.Replace("sg.ShadowQuality=3", "sg.ShadowQuality=999999")));

        s.Undo(proposal.Id, _game);

        Assert.DoesNotContain("999999", File.ReadAllText(Video));
    }
}
