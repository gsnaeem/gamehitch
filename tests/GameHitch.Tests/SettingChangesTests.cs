using System.Diagnostics;
using System.Text;
using GameHitch.Core;
using GameHitch.App;
using GameHitch.Core.Profiles;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Changes;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Platform.Changes;
using GameHitch.Platform.Engine;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.Tests;

/// <summary>
/// Writing an approved change, on made-up files in a temp folder with a made-up table. No real game, folder or registry is
/// touched.
/// </summary>
public class SettingChangesTests : TempDirTest
{
    private sealed class Table : ITuningTable
    {
        public bool Broken;

        public TuningEntry? Find(string engine, string section, string key)
        {
            if (Broken) throw new InvalidOperationException("table");
            TuningEntry Choice(string name) => new(engine, section, key, name,
                new[] { new TuningValue("0", "Low"), new TuningValue("1", "Medium"), new TuningValue("2", "High") },
                Affects.Graphics, Rating.High, Rating.Medium, 0.1, "test");
            return key.ToLowerInvariant() switch
            {
                "shadowquality" => Choice("Shadows"),
                "texturequality" => Choice("Textures"),
                "renderscale" => new TuningEntry(engine, section, key, "Render scale", Array.Empty<TuningValue>(),
                    Affects.Graphics, Rating.High, Rating.High, 0.15, "test", 50, 100),
                _ => null,
            };
        }
    }

    private sealed class NoRegistry : ICurrentUserRegistry
    {
        public IReadOnlyList<(string Name, object? Value)>? Read(string subKey) => new (string, object?)[] { ("ShadowQuality_h1", 2) };
    }

    private const string Original = "; my notes: Zoë 中\r\n[Video]\r\nShadowQuality=2\r\nRenderScale=100.000000\r\nName=\"Zoë\"\r\n";

    private readonly Table _table = new();
    private readonly List<string> _running = new();
    private readonly LocationRules _rules;
    private readonly UserFolders _folders;
    private GameRecord _game;
    private GameProfile? _profile;
    private bool _enabled = true, _cannotList;
    private DateTime _clock = new(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    public SettingChangesTests()
    {
        var user = Path.Combine(Dir, "user");
        _folders = new UserFolders(user, Path.Combine(user, "Documents"), null, null, null, null);
        Directory.CreateDirectory(Path.Combine(user, "Documents", "Invented"));
        Directory.CreateDirectory(Path.Combine(Dir, "install"));
        _game = new GameRecord
        {
            Id = "manual:invented", Name = "Invented Racer", Store = Store.Manual, InstallDir = Path.Combine(Dir, "install"),
            ExeNames = new() { "racer.exe" },
        };
        _rules = new LocationRules { Games = { new GameRule { Id = "invented", Names = new() { "inventedracer" } } } };
        Rule("{Documents}/Invented/video.ini");
        File.WriteAllBytes(Video, Bytes(Original));
    }

    private string Documents => _folders.Documents!;
    private string Video => Path.Combine(Documents, "Invented", "video.ini");
    private string Data => Path.Combine(Dir, "data");
    private string Changes => Path.Combine(Data, "changes");

    private static byte[] Bytes(string text) => Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();
    private static string With(string shadow) => Original.Replace("ShadowQuality=2", "ShadowQuality=" + shadow);

    private void Rule(string path, SettingsFormat format = SettingsFormat.Ini) =>
        _rules.Games[0].Files.Add(new FileRule { Path = path, Format = format, Engine = "unreal" });

    private SettingChanges Service() => new(new ChangeStore(Data), _table,
        _ => new SettingsCapturer(_rules, _folders, new NoRegistry(), forbidden: Array.Empty<string>()), () => _enabled,
        _ => _profile, () => _cannotList ? throw new InvalidOperationException() : _running, () => _clock);

    private static ChangeProposal Propose(SettingChanges s, GameRecord game, string value = "0", string key = "ShadowQuality", string? file = null)
    {
        var result = s.Propose(game, "Video", key, value, file);
        Assert.True(result.Ok, $"{result.Problem}: {result.Message}");
        return result.Record!.Proposal;
    }

    private void Untouched(string? content = null)
    {
        Assert.Equal(Bytes(content ?? Original), File.ReadAllBytes(Video));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Video)!, "*.tmp"));
    }

    [Fact]
    public void ProposeWritesNothingApplyChangesOneValueAndUndoPutsTheSameBytesBack()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Untouched();
        Assert.Equal((proposal.OldValue, proposal.NewValue, proposal.File), ("2", "0", "{Documents}/Invented/video.ini"));
        Assert.Equal(proposal, s.Pending());
        var preview = s.Preview(proposal, _game);
        Assert.True(preview.CanApply, preview.Message);
        Assert.Equal(("Shadows", "High", "Low", Video), (preview.Name, preview.OldLabel, preview.NewLabel, preview.FilePath));

        var applied = s.Apply(proposal, _game);

        Assert.True(applied.Ok, applied.Message);
        Untouched(With("0"));
        Assert.Equal(ChangeState.Applied, applied.Record!.State);
        Assert.Equal(Bytes(Original), File.ReadAllBytes(s.BackupPath(proposal.Id)));
        Assert.Null(s.Pending());
        Assert.Equal(ChangeProblem.NotWaiting, s.Apply(proposal, _game).Problem);          // once only

        var undone = s.Undo(proposal.Id, _game);

        Assert.True(undone.Ok, undone.Message);
        Untouched();
        Assert.Equal(ChangeState.Undone, Assert.Single(s.History()).State);
        Assert.Equal(ChangeProblem.NotApplied, s.Undo(proposal.Id, _game).Problem);
    }

    [Fact]
    public void ANumberIsWrittenTheWayTheGameWritesIt()
    {
        var s = Service();
        Assert.True(s.Apply(Propose(s, _game, "75", "RenderScale"), _game).Ok);
        Untouched(Original.Replace("RenderScale=100.000000", "RenderScale=75.000000"));
    }

    [Fact]
    public void ChangesAreOffUntilThePlayerTurnsThemOn()
    {
        Assert.False(new AppSettings().AllowSettingChanges);
        var s = Service();
        var proposal = Propose(s, _game);

        _enabled = false;

        Assert.Null(s.Pending());
        Assert.Equal(ChangeProblem.Off, s.Apply(proposal, _game).Problem);
        Assert.Equal(ChangeProblem.Off, s.Preview(proposal, _game).Blocker);
        Assert.Equal(ChangeProblem.Off, s.Propose(_game, "Video", "ShadowQuality", "0").Problem);
        Untouched();
    }

    [Fact]
    public void OneChangeWaitsAtATimeAndAnOldOneExpires()
    {
        var s = Service();
        var first = Propose(s, _game);
        Assert.Equal(ChangeProblem.AlreadyWaiting, s.Propose(_game, "Video", "RenderScale", "75").Problem);
        Assert.True(s.Dismiss(first.Id).Ok);
        Assert.Equal(ChangeProblem.NotWaiting, s.Apply(first, _game).Problem);

        var second = Propose(s, _game);
        _clock += SettingChanges.Lifetime + TimeSpan.FromMinutes(1);

        Assert.Null(s.Pending());
        Assert.Equal(ChangeProblem.Expired, s.Apply(second, _game).Problem);
        Propose(s, _game);                                          // an expired one is no longer in the way
        Untouched();
    }

    [Theory]
    [InlineData("Video", "Unknown", "0", ChangeProblem.SettingMissing)]
    [InlineData("Video", "Name", "0", ChangeProblem.UnknownCurrentValue)]
    [InlineData("Audio", "ShadowQuality", "0", ChangeProblem.SettingMissing)]
    [InlineData("Video", "ShadowQuality", "9", ChangeProblem.ValueNotAllowed)]
    [InlineData("Video", "ShadowQuality", "0\r\nX=1", ChangeProblem.ValueNotAllowed)]
    [InlineData("Video", "ShadowQuality", "2", ChangeProblem.AlreadySet)]
    public void OnlyWhatTheTableAllowsIsSuggested(string section, string key, string value, ChangeProblem expected)
    {
        Assert.Equal(expected, Service().Propose(_game, section, key, value).Problem);
        Untouched();
        Assert.Null(Service().Pending());
    }

    [Fact]
    public void ASettingTheTableDoesNotKnowIsRefused()
    {
        File.WriteAllBytes(Video, Bytes("[Video]\r\nFogQuality=2\r\nShadowQuality=1\r\n"));
        Assert.Equal(ChangeProblem.UnknownSetting, Service().Propose(_game, "Video", "FogQuality", "0").Problem);
    }

    [Fact]
    public void ASettingInTwoFilesNeedsTheFileNamed()
    {
        Rule("{Documents}/Invented/other.ini");
        var other = Path.Combine(Documents, "Invented", "other.ini");
        File.WriteAllBytes(other, Bytes(Original));
        var s = Service();

        var unnamed = s.Propose(_game, "Video", "ShadowQuality", "0");
        Assert.Equal(ChangeProblem.MoreThanOneFile, unnamed.Problem);
        Assert.Contains("{Documents}/Invented/other.ini", unnamed.Message);
        Assert.DoesNotContain(Dir, unnamed.Message);

        Assert.True(s.Apply(Propose(s, _game, file: "{Documents}/Invented/other.ini"), _game).Ok);
        Assert.Equal(Bytes(With("0")), File.ReadAllBytes(other));
        Untouched();
    }

    [Fact]
    public void OnlyFilesFoundForTheGameAreEverWritten()
    {
        var stray = Path.Combine(Documents, "stray.ini");
        File.WriteAllBytes(stray, Bytes(Original));
        var s = Service();
        Assert.Equal(ChangeProblem.NoFile, s.Propose(_game, "Video", "ShadowQuality", "0", "{Documents}/stray.ini").Problem);

        // An edited proposal cannot point anywhere else: the label and the hash of the path must both match a found file.
        var proposal = Propose(s, _game);
        var record = new ChangeStore(Data).Get(proposal.Id)!;
        foreach (var forged in new[]
                 {
                     proposal with { File = "{Documents}/stray.ini" }, proposal with { File = stray },
                     proposal with { File = "{Documents}/Invented/../stray.ini" }, proposal with { FileKey = new string('0', 32) },
                 })
        {
            File.WriteAllText(Path.Combine(Changes, proposal.Id + ".json"), ChangeJson.Write(record with { Proposal = forged }));
            Assert.Equal(ChangeProblem.NotWhatWasShown, s.Apply(proposal, _game).Problem);
            Assert.Equal(ChangeProblem.NoFile, s.Apply(forged, _game).Problem);
        }
        Untouched();
        Assert.Equal(Bytes(Original), File.ReadAllBytes(stray));
    }

    [Fact]
    public void WhatWasShownIsWhatIsWritten()
    {
        var s = Service();
        var shown = Propose(s, _game);
        var record = new ChangeStore(Data).Get(shown.Id)!;
        File.WriteAllText(Path.Combine(Changes, shown.Id + ".json"), ChangeJson.Write(record with { Proposal = shown with { NewValue = "1" } }));

        Assert.Equal(ChangeProblem.NotWhatWasShown, s.Apply(shown, _game).Problem);
        Assert.Equal(ChangeProblem.ValueNotAllowed, Forge(s, record with { Proposal = shown with { NewValue = "9" } }));
        Assert.Equal(ChangeProblem.SettingMissing, Forge(s, record with { Proposal = shown with { Key = "TextureQuality" } }));
        File.WriteAllText(Path.Combine(Changes, shown.Id + ".json"), ChangeJson.Write(record));
        Assert.Equal(ChangeProblem.WrongGame, s.Apply(shown, _game with { Id = "manual:other" }).Problem);
        Untouched();
    }

    private ChangeProblem Forge(SettingChanges s, ChangeRecord record)
    {
        File.WriteAllText(Path.Combine(Changes, record.Proposal.Id + ".json"), ChangeJson.Write(record));
        return s.Apply(record.Proposal, _game).Problem;
    }

    [Fact]
    public void DamagedProposalFilesAreHarmless()
    {
        Directory.CreateDirectory(Changes);
        var id = new string('c', 32);
        File.WriteAllText(Path.Combine(Changes, id + ".json"), "{ not json");
        File.WriteAllText(Path.Combine(Changes, new string('d', 32) + ".json"), new string('x', 200_000));
        File.WriteAllBytes(Path.Combine(Changes, new string('e', 32) + ".json"), new byte[] { 0, 1, 2, 255 });
        File.WriteAllText(Path.Combine(Changes, "notes.json"), "null");
        Directory.CreateDirectory(Path.Combine(Changes, new string('f', 32) + ".json"));
        var s = Service();

        Assert.Null(s.Pending());
        Assert.Empty(s.History());
        Assert.Equal(ChangeProblem.NotWaiting, s.Dismiss(id).Problem);
        Assert.Equal(ChangeProblem.NotApplied, s.Undo("..\\..\\x", _game).Problem);
        Assert.Empty(s.CheckKept(_game, _clock));
        var proposal = Propose(s, _game);
        // A copy under another name would borrow another backup: it does not count.
        File.Copy(Path.Combine(Changes, proposal.Id + ".json"), Path.Combine(Changes, id + ".json"), overwrite: true);
        Assert.Null(new ChangeStore(Data).Get(id));
        Assert.True(s.Apply(proposal, _game).Ok);
        Untouched(With("0"));
    }

    [Fact]
    public void NothingIsWrittenWhileTheGameRunsOrMightBe()
    {
        var s = Service();
        _running.Add("RACER");
        var proposal = Propose(s, _game);                            // suggesting is fine: nothing is written
        Assert.Equal(ChangeProblem.GameRunning, s.Preview(proposal, _game).Blocker);
        Assert.Equal(ChangeProblem.GameRunning, s.Apply(proposal, _game).Problem);

        _running.Clear(); _cannotList = true;
        Assert.Equal(ChangeProblem.CannotTellIfRunning, s.Apply(proposal, _game).Problem);
        _cannotList = false;
        Assert.Equal(ChangeProblem.CannotTellIfRunning, s.Apply(proposal, _game with { ExeNames = new() }).Problem);

        s.BeforeReplace = _ => _running.Add("racer");                // started between the check and the write
        Assert.Equal(ChangeProblem.GameRunning, s.Apply(proposal, _game).Problem);
        Untouched();
        Assert.Equal(proposal, s.Pending());                         // and can be tried again

        s.BeforeReplace = null; _running.Clear();
        Assert.True(s.Apply(proposal, _game).Ok);
        _running.Add("racer");
        Assert.Equal(ChangeProblem.GameRunning, s.Undo(proposal.Id, _game).Problem);
        Untouched(With("0"));
    }

    [Fact]
    public void AProfilesProgramNamesCountToo()
    {
        _profile = new GameProfile { Match = new ProfileMatch { ExeNames = new() { "racer-shipping.exe" } } };
        _running.Add("racer-shipping");
        var s = Service();
        Assert.Equal(ChangeProblem.GameRunning, s.Apply(Propose(s, _game), _game).Problem);
        Untouched();
    }

    [Fact]
    public void ASavedChangeSinceTheSuggestionIsNotOverwritten()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        File.WriteAllBytes(Video, Bytes(With("1")));
        Assert.Equal(ChangeProblem.ChangedSince, s.Apply(proposal, _game).Problem);
        Untouched(With("1"));

        // ...and one made while writing is kept too.
        File.WriteAllBytes(Video, Bytes(Original));
        s.BeforeReplace = path => File.WriteAllBytes(path, Bytes(Original + "New=1\r\n"));
        Assert.Equal(ChangeProblem.ChangedSince, s.Apply(proposal, _game).Problem);
        Untouched(Original + "New=1\r\n");
    }

    [Fact]
    public void ASaveThatLandsJustBeforeTheReplaceIsPutBack()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        s.Replacing = path => File.WriteAllBytes(path, Bytes(Original + "New=1\r\n"));

        Assert.Equal(ChangeProblem.ChangedSince, s.Apply(proposal, _game).Problem);

        Untouched(Original + "New=1\r\n");
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Video)!, "*.old"));
        Assert.Equal(proposal, s.Pending());
    }

    [Fact]
    public void AWriteThatCouldNotBeCheckedIsShownAsSuchAndSettledByTheNextLook()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        FileStream? held = null;
        s.AfterReplace = path => held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        ChangeResult applied;
        try { applied = s.Apply(proposal, _game); }
        finally { held?.Dispose(); }

        Assert.Equal((ChangeProblem.NotReadBack, ChangeState.Unverified), (applied.Problem, applied.Record!.State));
        var row = ChangesViewModel.Row(Assert.Single(s.History()), null, _game);
        Assert.True(row.CanUndo);
        Assert.EndsWith("not checked", row.State);

        var kept = Assert.Single(s.CheckKept(_game, _clock + TimeSpan.FromMinutes(1)));
        Assert.Equal((ChangeState.Applied, KeptState.Kept), (kept.State, kept.Kept));
    }

    [Fact]
    public void AMissingFileIsOnlyMadeAgainWhereItWasAndWhileTheGameIsClosed()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Assert.True(s.Apply(proposal, _game).Ok);
        File.Delete(Video);

        _running.Add("racer");
        Assert.Equal(ChangeProblem.GameRunning, s.Undo(proposal.Id, _game).Problem);
        _running.Clear();

        var target = Path.Combine(Changes, proposal.Id + ".target");
        var real = File.ReadAllText(target);
        var elsewhere = Path.Combine(Documents, "elsewhere.ini");
        File.WriteAllText(target, real.Replace(Video, elsewhere));
        Assert.Equal(ChangeProblem.NoFile, s.Undo(proposal.Id, _game).Problem);
        Assert.False(File.Exists(elsewhere));
        Assert.False(File.Exists(Video));

        File.WriteAllText(target, real);
        Assert.True(s.Undo(proposal.Id, _game).Ok);
        Untouched();
    }

    [Fact]
    public void AReadOnlyFileStaysAsItIs()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        File.SetAttributes(Video, FileAttributes.ReadOnly);
        try
        {
            Assert.Equal(ChangeProblem.ReadOnlyFile, s.Apply(proposal, _game).Problem);
            Assert.True(s.Dismiss(proposal.Id).Ok);
            Assert.Equal(ChangeProblem.ReadOnlyFile, s.Propose(_game, "Video", "ShadowQuality", "0").Problem);
            Assert.True(File.GetAttributes(Video).HasFlag(FileAttributes.ReadOnly));
            Untouched();
        }
        finally { File.SetAttributes(Video, FileAttributes.Normal); }
    }

    [Fact]
    public void ACloudOnlyFileIsNotWritten()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        File.SetAttributes(Video, FileAttributes.Offline);
        try { Assert.Equal(ChangeProblem.UnsafePath, s.Apply(proposal, _game).Problem); }
        finally { File.SetAttributes(Video, FileAttributes.Normal); }
        Untouched();
    }

    [Fact]
    public void EngineIniIsNeverWritten()
    {
        _rules.Games[0].Files.Clear();
        Rule("{Documents}/Invented/Engine.ini");
        var engine = Path.Combine(Documents, "Invented", "Engine.ini");
        File.WriteAllBytes(engine, Bytes(Original));

        Assert.Equal(ChangeProblem.ProtectedFile, Service().Propose(_game, "Video", "ShadowQuality", "0").Problem);
        Assert.Equal(Bytes(Original), File.ReadAllBytes(engine));
    }

    [Fact]
    public void RegistrySettingsAreNeverWritten()
    {
        _rules.Games.Clear();
        _rules.Engines.Add(new EngineRule { Engine = "unity", Detect = new() { "Unity" }, UnityRegistry = true });
        var data = Directory.CreateDirectory(Path.Combine(_game.InstallDir, "Racer_Data")).FullName;
        File.WriteAllLines(Path.Combine(data, "app.info"), new[] { "Studio", "Racer" });
        var game = _game with { Engine = "Unity" };
        var capturer = new SettingsCapturer(_rules, _folders, new NoRegistry(), forbidden: Array.Empty<string>());

        Assert.NotEmpty(capturer.Capture(game).Files);
        Assert.Empty(capturer.LocateFiles(game));
        Assert.Equal(ChangeProblem.NoFile, Service().Propose(game, "", "ShadowQuality", "0").Problem);
    }

    [Fact]
    public void FilesTheProfileOnlyReadsAndAntiCheatInstallFoldersAreLeftAlone()
    {
        _rules.Games[0].Files.Clear();
        Rule("{InstallDir}/options.ini");
        var options = Path.Combine(_game.InstallDir, "options.ini");
        File.WriteAllBytes(options, Bytes(Original));
        var s = Service();
        ChangeProblem Try(GameRecord game) => s.Propose(game, "Video", "ShadowQuality", "0").Problem;

        Assert.Equal(ChangeProblem.ProtectedFile, Try(_game with { AntiCheat = AntiCheatKind.BattlEye }));
        Assert.Equal(ChangeProblem.ProtectedFile, Try(_game with { AntiCheat = AntiCheatKind.Unknown }));
        _profile = new GameProfile { AntiCheat = new ProfileAntiCheat { Kind = "eac" } };
        Assert.Equal(ChangeProblem.ProtectedFile, Try(_game));
        _profile = new GameProfile { Config = new ProfileConfig { Files = new() { new ProfileFile { PathTemplate = "{InstallDir}\\options.ini", ReadOnly = true } } } };
        Assert.Equal(ChangeProblem.ProtectedFile, Try(_game));
        Assert.Equal(Bytes(Original), File.ReadAllBytes(options));

        _profile = null;
        Assert.True(s.Apply(Propose(s, _game), _game).Ok);            // without anti-cheat it is an ordinary file
        Assert.Equal(Bytes(With("0")), File.ReadAllBytes(options));
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public void AFileBehindALinkIsNotWritten()
    {
        var real = Directory.CreateDirectory(Path.Combine(Documents, "Elsewhere")).FullName;
        File.WriteAllBytes(Path.Combine(real, "video.ini"), Bytes(Original));
        var link = Path.Combine(Documents, "Linked");
        Junction(link, real);
        try
        {
            _rules.Games[0].Files.Clear();
            Rule("{Documents}/Linked/video.ini");
            Assert.Equal(ChangeProblem.UnsafePath, Service().Propose(_game, "Video", "ShadowQuality", "0").Problem);
            Assert.Equal(Bytes(Original), File.ReadAllBytes(Path.Combine(real, "video.ini")));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ALinkPutInAfterTheSuggestionIsNotFollowed()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        var folder = Path.GetDirectoryName(Video)!;
        var moved = Path.Combine(Documents, "Moved");
        Directory.Move(folder, moved);
        Junction(folder, moved);
        try
        {
            Assert.Equal(ChangeProblem.UnsafePath, s.Apply(proposal, _game).Problem);
            Assert.Equal(Bytes(Original), File.ReadAllBytes(Path.Combine(moved, "video.ini")));
        }
        finally { Directory.Delete(folder); }
    }

    [Fact]
    public void ARedirectedDocumentsFolderStillWorks()
    {
        var elsewhere = Path.Combine(Dir, "other-drive");
        Directory.Move(Documents, elsewhere);
        Junction(Documents, elsewhere);
        try
        {
            var s = Service();
            var applied = s.Apply(Propose(s, _game), _game);
            Assert.True(applied.Ok, applied.Message);
            Untouched(With("0"));
        }
        finally { Directory.Delete(Documents); }
    }

    [Theory]
    [InlineData(@"..\stray.ini")]
    [InlineData(@"Invented\..\..\stray.ini")]
    [InlineData(@"Invented\video.ini:stream")]
    [InlineData(@"Invented\Engine.ini")]
    public void ThePathCheckRefusesEscapes(string relative)
    {
        var source = new SourceFile("x", "unreal", SettingsFormat.Ini, Documents + @"\" + relative, Documents, false);
        Assert.NotEqual(ChangeProblem.None, GuardedFile.Check(source, forWriting: true));
        Assert.Equal(ChangeProblem.UnsafePath, GuardedFile.Check(source with { Path = @"\\server\share\video.ini", Root = @"\\server\share" }, true));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("second value changed")]
    [InlineData("empty")]
    [InlineData("gone")]
    public void AWrongResultIsPutBackFromTheOriginal(string damage)
    {
        var s = Service();
        var proposal = Propose(s, _game);
        s.AfterReplace = path =>
        {
            if (damage == "gone") File.Delete(path);
            else File.WriteAllBytes(path, Bytes(damage == "empty" ? "" : damage == "garbage" ? "garbage" : With("0").Replace("100.000000", "1")));
        };

        var result = s.Apply(proposal, _game);

        Assert.Equal(ChangeProblem.Restored, result.Problem);
        Assert.Equal(ChangeState.Failed, result.Record!.State);
        Untouched();
    }

    [Fact]
    public void WhenEvenPuttingBackFailsTheBackupIsThere()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        s.AfterReplace = path => { File.WriteAllText(path, "garbage"); File.SetAttributes(path, FileAttributes.ReadOnly); };
        try
        {
            Assert.Equal(ChangeProblem.RestoreFailed, s.Apply(proposal, _game).Problem);
            Assert.Equal(Bytes(Original), File.ReadAllBytes(s.BackupPath(proposal.Id)));
        }
        finally { File.SetAttributes(Video, FileAttributes.Normal); }
    }

    [Fact]
    public void AFileAnotherProgramHoldsIsLeftAsItWas()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        FileStream? held = null;
        s.BeforeReplace = path => held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { Assert.Equal(ChangeProblem.WriteFailed, s.Apply(proposal, _game).Problem); }
        finally { held?.Dispose(); }
        Untouched();
        Assert.Equal(proposal, s.Pending());
    }

    [Fact]
    public void AFailingBackupMeansNoWrite()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Directory.CreateDirectory(s.BackupPath(proposal.Id));         // the backup cannot be written over a folder
        Assert.Equal(ChangeProblem.WriteFailed, s.Apply(proposal, _game).Problem);
        Untouched();
    }

    [Fact]
    public void AFailingTableMeansNoWrite()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        _table.Broken = true;
        Assert.False(s.Apply(proposal, _game).Ok);
        Assert.False(s.Preview(proposal, _game).CanApply);
        Untouched();
    }

    [Fact]
    public void AnotherProcessHoldingTheLockMeansNoWrite()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        using (new FileStream(Path.Combine(Changes, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(ChangeProblem.Busy, s.Apply(proposal, _game).Problem);
        Untouched();
    }

    [Fact]
    public void UndoKeepsWhateverElseWasSavedSince()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Assert.True(s.Apply(proposal, _game).Ok);
        var later = With("0").Replace("100.000000", "80.000000") + "Added=1\r\n";
        File.WriteAllBytes(Video, Bytes(later));
        _enabled = false;                                            // turning changes off does not take Undo away

        Assert.True(s.Undo(proposal.Id, _game).Ok);

        Untouched(later.Replace("ShadowQuality=0", "ShadowQuality=2"));
        Assert.Equal(Bytes(later), File.ReadAllBytes(new ChangeStore(Data).BackupPath(proposal.Id, beforeUndo: true)));
    }

    [Fact]
    public void UndoLeavesANewerValueAloneAndNeedsTheRealBackup()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Assert.True(s.Apply(proposal, _game).Ok);

        File.WriteAllBytes(Video, Bytes(With("1")));
        Assert.Equal(ChangeProblem.ChangedSince, s.Undo(proposal.Id, _game).Problem);
        Untouched(With("1"));

        File.WriteAllBytes(Video, Bytes(With("0")));
        File.WriteAllBytes(s.BackupPath(proposal.Id), Bytes(With("1")));
        Assert.Equal(ChangeProblem.NoBackup, s.Undo(proposal.Id, _game).Problem);
        File.Delete(s.BackupPath(proposal.Id));
        Assert.Equal(ChangeProblem.NoBackup, s.Undo(proposal.Id, _game).Problem);
        Untouched(With("0"));

        File.WriteAllBytes(Video, Bytes(Original));                  // put back by hand: nothing left to write
        Assert.True(s.Undo(proposal.Id, _game).Ok);
        Untouched();
    }

    [Fact]
    public void AWriteCutShortCanStillBeUndone()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Assert.True(s.Apply(proposal, _game).Ok);
        var store = new ChangeStore(Data);
        store.Save(store.Get(proposal.Id)! with { State = ChangeState.Applying, AppliedUtc = null });

        Assert.True(Service().Undo(proposal.Id, _game).Ok);
        Untouched();
    }

    [Fact]
    public void AfterTheNextRecordingItSaysWhetherTheGameKeptTheValue()
    {
        var s = Service();
        var proposal = Propose(s, _game);
        Assert.True(s.Apply(proposal, _game).Ok);
        var after = _clock + TimeSpan.FromMinutes(1);

        Assert.Empty(s.CheckKept(_game, _clock - TimeSpan.FromMinutes(1)));   // recorded before the change
        _running.Add("racer");
        Assert.Empty(s.CheckKept(_game, after));                              // it may still save on the way out
        _running.Clear();
        Assert.Empty(s.CheckKept(_game with { Id = "manual:other" }, after));

        var kept = Assert.Single(s.CheckKept(_game, after));
        Assert.Equal((KeptState.Kept, "0"), (kept.Kept, kept.FoundValue));

        File.WriteAllBytes(Video, Bytes(With("2")));
        Assert.Empty(s.CheckKept(_game, after));                              // decided once
    }

    [Fact]
    public void AValueTheGamePutBackIsReported()
    {
        var s = Service();
        var first = Propose(s, _game);
        Assert.True(s.Apply(first, _game).Ok);
        _clock += TimeSpan.FromMinutes(1);
        var second = Propose(s, _game, "1");
        Assert.True(s.Apply(second, _game).Ok);
        File.WriteAllBytes(Video, Bytes(With("2")));                          // the game wrote its own value again

        var decided = s.CheckKept(_game, _clock + TimeSpan.FromMinutes(1)).ToDictionary(r => r.Proposal.Id);

        Assert.Equal((KeptState.NotKept, "2"), (decided[second.Id].Kept, decided[second.Id].FoundValue));
        Assert.Equal(KeptState.Superseded, decided[first.Id].Kept);
        Untouched();
    }
}
