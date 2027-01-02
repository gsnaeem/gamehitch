using System.Net;
using System.Security.Principal;
using GameHitch.Core.Settings.Tuning;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Core.Settings;
using GameHitch.Core.Summary;
using GameHitch.Platform;
using GameHitch.Platform.Config;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

internal static class Settled
{
    /// <summary>Every game here is invented.</summary>
    public static GameRecord Game(string? id = null) => new()
    {
        Id = id ?? "settings:" + Guid.NewGuid().ToString("N"), Name = "Invented Racer", Store = Store.Manual, InstallDir = "x", ExeNames = new() { "racer.exe" },
    };

    public static GameSettingsSnapshot Snapshot(params (string Key, string Value)[] values) => new()
    {
        GameId = "g", Method = DiscoveryMethod.KnownGameRule, CapturedUtc = DateTime.UtcNow,
        Files = new()
        {
            new SettingsFile
            {
                Label = "{Documents}/Invented/video.cfg", Format = SettingsFormat.KeyValues, Status = SettingsFileStatus.Read,
                Hash = string.Join(",", values.Select(v => v.Value)), Entries = values.Select(v => new SettingEntry("", v.Key, v.Value)).ToList(),
            },
        },
    };

    public static GameSettingsSnapshot Battlefield(string shadow, string limiter = "0") =>
        Snapshot(("GstRender.ShadowQuality", shadow), ("GstRender.FrameRateLimiterEnable", limiter), ("GstRender.FrameRateLimit", "144"));

    public static RecordingMeta Add(RecordingStore store, GameRecord game, int minute, GameSettingsSnapshot? settings = null, string driver = "1.0",
                                    SettingsSnapshot? legacy = null)
    {
        var id = "set-" + Guid.NewGuid().ToString("N")[..12];
        Synth.WriteCsv(store.CsvPath(id), new[] { new Synth.Segment(30, 9.0, 4.0) }, app: "racer.exe", pid: 7);
        var meta = new RecordingMeta
        {
            Id = id, CreatedUtc = new DateTime(2026, 3, 1, 12, minute, 0, DateTimeKind.Utc), Process = "racer.exe", Pid = 7, Swap = "0x1", RefreshHz = 165,
            DurationSec = 30, GameId = game.Id, GameName = game.Name, Settings = legacy, Machine = new MachineInfo { Driver = driver, Width = 2560, Height = 1440 },
        };
        store.Save(meta);
        if (settings is not null)
            new CapturedSettings("racer.exe", settings, settings, null, SettingsDigest.Digest(settings, null)).Write(Path.Combine(store.Root, id));
        return meta;
    }
}

public class SettingsCaptureTests : TempDirTest
{
    private static readonly SettingsTiming Quick = new()
    {
        ExitCheck = TimeSpan.FromMilliseconds(20), ExitSettle = TimeSpan.FromMilliseconds(10), Budget = TimeSpan.FromMinutes(1),
    };

    private readonly GameRecord _game = Settled.Game();
    private volatile string _shadow = "1";
    private volatile bool _running = true, _recording;
    private int _captures;

    private RecordingStore Store() => new(Path.Combine(Dir, "recordings"));

    private SettingsRecorder Recorder(RecordingStore store, SettingsTiming? timing = null, Func<GameRecord, GameSettingsSnapshot>? capture = null) =>
        new(store, () => new[] { _game }, capture ?? (_ => { Interlocked.Increment(ref _captures); return Settled.Battlefield(_shadow); }),
            _ => null, () => _recording, () => _running ? new[] { "racer" } : Array.Empty<string>(), timing ?? Quick);

    private static string Shadow(GameSettingsSnapshot? s) => s!.Files[0].Entries.First(e => e.Key.EndsWith("ShadowQuality")).Value;

    private CapturedSettings? Read(RecordingStore store, RecordingMeta m) => CapturedSettings.Read(Path.Combine(store.Root, m.Id));

    [Fact]
    public async Task LooksAtStartAtStopAndAfterTheGameCloses()
    {
        var store = Store();
        using var recorder = Recorder(store);
        var session = recorder.Begin();
        await Wait.Until(() => Volatile.Read(ref _captures) == 1, 60);
        _shadow = "2";
        session.Stopping();
        var meta = Settled.Add(store, _game, 1);
        await session.Complete(meta);

        var saved = Read(store, meta)!;
        Assert.Equal(("1", "2"), (Shadow(saved.Start), Shadow(saved.End)));
        Assert.Null(saved.AfterExit);                                   // still running
        Assert.Equal(1, recorder.Waiting);

        _shadow = "3"; _running = false;                                // saved on the way out
        await Wait.Until(() => Read(store, meta)?.AfterExit is not null && recorder.Waiting == 0, 60);
        Assert.Equal("3", Shadow(Read(store, meta)!.AfterExit));
        Assert.Equal("1", Shadow(Read(store, meta)!.Start));
    }

    [Fact]
    public async Task DoesNotLookAgainWhileAnotherRecordingIsMade()
    {
        var store = Store();
        using var recorder = Recorder(store);
        _recording = true; _running = false;
        var meta = Settled.Add(store, _game, 1);
        await recorder.Begin().Complete(meta);                           // a game first noticed when saving is read then
        Assert.NotNull(Read(store, meta)!.End);
        int taken = _captures;
        await Task.Delay(200);
        Assert.Equal((taken, 1), (_captures, recorder.Waiting));
        _recording = false;
        await Wait.Until(() => Read(store, meta)?.AfterExit is not null, 60);
    }

    [Fact]
    public async Task GivesUpAndIsCancelledByTheNextRecordingOrQuitting()
    {
        var store = Store();
        using (var recorder = Recorder(store, Quick with { ExitGiveUp = TimeSpan.FromMilliseconds(100) }))
        {
            var meta = Settled.Add(store, _game, 1);
            await recorder.Begin().Complete(meta);
            await Wait.Until(() => recorder.Waiting == 0, 60);
            Assert.Null(Read(store, meta)!.AfterExit);
        }
        var again = Recorder(store);
        await again.Begin().Complete(Settled.Add(store, _game, 2));
        again.Begin();                                                   // the same game is still running
        await Wait.Until(() => again.Waiting == 0, 60);
        await again.Begin().Complete(Settled.Add(store, _game, 3));
        again.Dispose();
        Assert.Equal(0, again.Waiting);
    }

    [Fact]
    public async Task ADeletedRecordingIsNotBroughtBack()
    {
        var store = Store();
        using var recorder = Recorder(store);
        var meta = Settled.Add(store, _game, 1);
        await recorder.Begin().Complete(meta);
        store.Delete(meta.Id);
        _running = false;
        await Wait.Until(() => recorder.Waiting == 0, 60);
        Assert.False(Directory.Exists(Path.Combine(store.Root, meta.Id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASettingsReadThatHangsOrThrowsNeitherDelaysNorLosesTheRecording(bool throws)
    {
        var store = new RecordingStore(Path.Combine(AppPaths.Recordings, "settings-" + Guid.NewGuid().ToString("N")));
        var release = new ManualResetEventSlim();
        try
        {
            var settings = Recorder(store, capture: _ => { if (throws) throw new InvalidOperationException("private path"); release.Wait(); return new(); });
            var game = Settled.Game(); game.ExeNames[0] = "bf6.exe";
            var rec = new Recorder(_ => Task.FromResult<ICaptureHost>(new ScriptHost()), () => new[] { _game },
                () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")), store, settings);
            var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
            rec.Log += log.Enqueue;
            await rec.ArmAsync();
            await rec.StartAsync(new AppSettings());
            var meta = await rec.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));       // returns while the read still hangs
            Assert.NotNull(meta);
            Assert.Single(store.List());
            release.Set();
            await settings.Idle.WaitAsync(TimeSpan.FromSeconds(60));
            await rec.DisposeAsync();
            Assert.DoesNotContain(log, l => l.Contains("private path"));
        }
        finally
        {
            release.Set();
            await RecordingFiles.Idle.WaitAsync(TimeSpan.FromSeconds(30));
            try { Directory.Delete(store.Root, true); } catch { }
        }
    }
}

public class SettingsSummaryTests : TempDirTest
{
    private readonly GameRecord _game = Settled.Game();
    private RecordingStore Store() => new(Path.Combine(Dir, "recordings"));

    [Fact]
    public void SummaryAndReportSayWhatChanged()
    {
        var store = Store();
        Settled.Add(store, _game, 1, Settled.Battlefield("3"), driver: "1.0");
        var after = Settled.Add(store, _game, 2, Settled.Battlefield("1", limiter: "1"), driver: "2.0");

        var s = RecordingFiles.Summarize(store, after.Id, _ => { });
        var changed = s.ChangedSincePrevious!;
        Assert.Equal("2 graphics settings changed.", changed.Outcome);
        Assert.Equal("GameHitch's list for this game", changed.Found);
        Assert.Contains(changed.Settings, c => (c.Name, c.Before, c.After) == ("Shadow quality", "3", "1") && c.AsWritten);
        Assert.Contains(changed.Settings, c => (c.Name, c.Before, c.After) == ("Frame rate limiter", "Off", "On") && !c.AsWritten);
        Assert.Contains(changed.System, c => c.Name == "Graphics driver" && c.After == "2.0");

        var report = ReportBuilder.Markdown(s);
        Assert.Contains("## Changed since the previous recording of this game", report);
        Assert.Contains("Shadow quality", report);
        Assert.Contains("2 graphics settings changed.", report);
        Assert.Equal(144, after.Settings?.FrameLimitFps ?? CapturedSettings.Read(Path.Combine(store.Root, after.Id))!.Digest!.FrameLimitFps);
        Assert.Equal(Sharing.AiInstruction + "\n\n" + report, Sharing.ForAi(store, after.Id, DefaultTuning.Table, _ => { }));
    }

    [Fact]
    public void ManyChangesStayInsideTheSizeLimits()
    {
        var store = Store();
        GameSettingsSnapshot Many(string value) => Settled.Snapshot(Enumerable.Range(0, 80).Select(i => ($"Invented{i}Quality", value)).ToArray());
        Settled.Add(store, _game, 1, Many("1"));
        var after = Settled.Add(store, _game, 2, Many("2"));
        var s = RecordingFiles.Summarize(store, after.Id, _ => { });
        Assert.InRange(s.ChangedSincePrevious!.Settings.Count, 1, 30);
        Assert.True(s.ChangedSincePrevious.More > 0);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(ReportBuilder.Markdown(s)), 1, ReportBuilder.MaxBytes);
    }

    [Fact]
    public void RecordingsFromAnEarlierVersionStillShowAndCompareTheirSettings()
    {
        var store = Store();
        SettingsSnapshot Old(string shadows, double cap) => new() { ProfileId = "p", Labels = { ["Shadows"] = shadows }, FrameLimitFps = cap, FrameGen = true };
        var first = Settled.Add(store, _game, 1, legacy: Old("High", 120));
        var second = Settled.Add(store, _game, 2, legacy: Old("Low", 120));
        var s = RecordingFiles.Summarize(store, second.Id, _ => { });
        Assert.Equal("Low", s.Settings!["Shadows"]);
        Assert.Equal(SettingsHistory.EarlierVersionHow, s.ChangedSincePrevious!.Found);
        Assert.Equal(("High", "Low"), (s.ChangedSincePrevious.Settings.Single().Before, s.ChangedSincePrevious.Settings.Single().After));
        Assert.Null(RecordingFiles.Summarize(store, first.Id, _ => { }).ChangedSincePrevious);
    }

    [Fact]
    public void SettingsOfAnotherAppAreNotShown()
    {
        var store = Store();
        var meta = Settled.Add(store, _game, 1, Settled.Battlefield("3"));
        Assert.NotNull(CapturedSettings.Read(Path.Combine(store.Root, meta.Id), "RACER.exe"));
        Assert.Null(CapturedSettings.Read(Path.Combine(store.Root, meta.Id), "other.exe"));
        File.WriteAllText(Path.Combine(store.Root, meta.Id, CapturedSettings.FileName), "{ not json");
        Assert.Null(CapturedSettings.Read(Path.Combine(store.Root, meta.Id)));
        Assert.Null(RecordingFiles.Summarize(store, meta.Id, _ => { }).Settings);
    }

    [Fact]
    public void TheLogGroupIsFoundByItsIdInAnyLanguage()
    {
        var name = Elevation.PerformanceLogUsersName();
        var sid = (SecurityIdentifier)new NTAccount("BUILTIN", name).Translate(typeof(SecurityIdentifier));
        Assert.Equal("S-1-5-32-559", sid.Value);
    }
}

/// <summary>Compare, "Find my settings" and the switch, through the view models. Folders are temporary and nothing uses the network.</summary>
[Collection("Shared settings file")]   // one at a time: they load and save the same file
public class SettingsViewModelTests : TempDirTest
{
    private sealed class Keys : IHotkey
    {
        public event Action? Pressed { add { } remove { } }
        public string? Current { get; private set; }
        public string? Register(string hotkey) { Current = hotkey; return null; }
        public void Unregister() => Current = null;
        public void Dispose() { }
    }
    private sealed class Silent : ISounds { public void Play(Cue cue, int volume) { } }
    private sealed class NoStartup : IStartup { public bool Enabled => false; public void Set(bool on) { } }
    private sealed class Server : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("Invented Racer:\n  files:\n    \"<winDocuments>/Invented\":\n      tags:\n        - config\n"),
            });
        }
    }

    private readonly Server _server = new();
    private readonly List<string> _ids = new();
    private string? _picked;

    public override void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        base.Dispose();
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(Dir, name)).FullName;

    private AppServices Services() => new(new Outside
    {
        Hotkey = () => new Keys(), Sounds = () => new Silent(), Startup = () => new NoStartup(),
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
        Direct = () => true, PendingSignOut = () => false, Capture = _ => _ => Task.FromResult<ICaptureHost>(new FakeHost()),
        SettingsData = Folder("data"), Folders = new UserFolders(Folder("user"), Folder("user/Documents"), null, null, null, null),
        CatalogueHandler = _server, CatalogueLimits = new CatalogueLimits(MinGames: 1), PickFile = () => _picked,
        RunningPrograms = () => Array.Empty<string>(),
    });

    private RecordingMeta Add(AppServices s, GameRecord game, int minute, GameSettingsSnapshot settings, string driver = "1.0")
    {
        var meta = Settled.Add(s.Store, game, minute, settings, driver);
        _ids.Add(meta.Id);
        return meta;
    }

    [Fact]
    public async Task CompareShowsAllRecordedSettingsEvenWhenThePreviewIsCollapsed()
    {
        var s = Services();
        var game = Settled.Game();
        GameSettingsSnapshot Many(string value) => Settled.Snapshot(Enumerable.Range(10, 15).Select(i => ($"Invented{i}Quality", value)).ToArray());
        var first = Add(s, game, 1, Many("1"));
        var second = Add(s, game, 2, Many("2"), driver: "2.0");
        var shell = new ShellViewModel(s, new NoNotice(), new FactsCache(Path.Combine(Dir, "facts.json")));
        await shell.Library.ReloadAsync();
        shell.Compare.Open(second.Id);
        shell.Compare.First = shell.Compare.Choices.Single(c => c.Row.Meta.Id == first.Id);
        await shell.Compare.Pending;

        var c = shell.Compare;
        Assert.Equal("15 graphics settings changed.", c.OutcomeText);
        Assert.Equal((CompareViewModel.CollapsedCount, true, "Show all 15"), (c.Changes.Count, c.HasMore, c.ShowAllText));
        Assert.Equal(15, c.RecordedSettings.Count);
        Assert.All(c.RecordedSettings, row => Assert.Equal(("1", "2", "Changed"), (row.Before, row.After, row.Change)));
        c.ShowAllCommand.Execute(null);
        Assert.Equal((15, false), (c.Changes.Count, c.HasMore));
        Assert.True(c.HasAsWritten);
        Assert.False(c.AskPlayer);
        Assert.Contains(c.SystemChanges, x => x.Name == "Graphics driver");
        Assert.Contains("GameHitch's list", c.HowFound);
    }

    [Fact]
    public async Task WhenNothingWasSavedThePlayerIsAskedAndTheAnswerIsKept()
    {
        var s = Services();
        var game = Settled.Game();
        var first = Add(s, game, 1, Settled.Battlefield("2"));
        var second = Add(s, game, 2, Settled.Battlefield("2"));
        var shell = new ShellViewModel(s, new NoNotice(), new FactsCache(Path.Combine(Dir, "facts.json")));
        await shell.Library.ReloadAsync();
        shell.Compare.Open(second.Id);
        shell.Compare.First = shell.Compare.Choices.Single(c => c.Row.Meta.Id == first.Id);
        await shell.Compare.Pending;
        Assert.Equal(SettingsComparer.NoSavedChangeText, shell.Compare.OutcomeText);
        Assert.True(shell.Compare.AskPlayer);
        Assert.Contains(shell.Compare.RecordedSettings, row => row.Name == "Frame rate limit value"
            && row.Before == "144 FPS" && row.After == "144 FPS" && row.Change == "");
        shell.Compare.PlayerNote = "Closed the browser";
        Assert.Equal("Closed the browser", s.Store.List().Single(m => m.Id == second.Id).Notes);
        Assert.Equal("Closed the browser", shell.Compare.AfterNote);
    }

    private const string Ini = "[Video]\nWidth=1920\nHeight=1080\nShadowQuality=2\nTextureQuality=2\nVSync=1\n";

    [Fact]
    public async Task FindItForMeFindsTheChangedFileAndRemembersIt()
    {
        var s = Services();
        var game = Settled.Game();
        var path = Path.Combine(Folder("user/Documents/Invented Racer"), "video.ini");
        File.WriteAllText(path, Ini);
        var find = new FindViewModel(s);

        find.Open(game);
        Assert.Equal((FindStep.Choose, false), (find.Step, find.CanForget));
        find.StartCommand.Execute(null); await find.Pending;
        Assert.Equal(FindStep.ChangeIt, find.Step);
        File.WriteAllText(path, Ini.Replace("ShadowQuality=2", "ShadowQuality=0"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        find.DoneCommand.Execute(null); await find.Pending;
        var found = Assert.Single(find.Candidates);
        Assert.Equal("video.ini", found.File);
        Assert.Equal("1 setting in it changed.", found.Detail);

        find.UseCommand.Execute(found);
        Assert.Contains("next recording", find.Message);
        Assert.True(s.Capturer(game).HasChoice(game));
        Assert.Equal(DiscoveryMethod.UserChoice, s.Capturer(game).Capture(game).Method);

        find.Open(game);
        Assert.True(find.CanForget);
        find.ForgetCommand.Execute(null);
        Assert.False(s.Capturer(game).HasChoice(game));
    }

    [Fact]
    public async Task APickedFileIsCheckedShownAndConfirmed()
    {
        var s = Services();
        var game = Settled.Game();
        var find = new FindViewModel(s);
        find.Open(game);
        find.PickCommand.Execute(null); await find.Pending;               // cancelled dialog
        Assert.Equal(FindStep.Choose, find.Step);

        _picked = Path.Combine(Folder("user/Documents/Elsewhere"), "bad.bin");
        File.WriteAllBytes(_picked, new byte[] { 0, 1, 2, 0, 0, 3 });
        find.PickCommand.Execute(null); await find.Pending;
        Assert.Equal(FindStep.Message, find.Step);
        Assert.False(s.Capturer(game).HasChoice(game));

        _picked = Path.Combine(Folder("user/Documents/Elsewhere"), "video.ini");
        File.WriteAllText(_picked, Ini);
        find.PickCommand.Execute(null); await find.Pending;
        Assert.Equal(FindStep.Confirm, find.Step);
        Assert.NotEmpty(find.ConfirmPreview);
        Assert.False(s.Capturer(game).HasChoice(game));
        find.ConfirmCommand.Execute(null);
        Assert.True(s.Capturer(game).HasChoice(game));
    }

    [Fact]
    public async Task NothingIsScannedOrDownloadedWhileRecording()
    {
        var s = Services();
        s.Recorder.Saved += m => _ids.Add(m.Id);
        await s.Recorder.ArmAsync();
        await s.Recorder.StartAsync(new AppSettings());
        Assert.True(s.Measuring);

        var find = new FindViewModel(s);
        find.Open(Settled.Game());
        find.StartCommand.Execute(null); await find.Pending;
        Assert.Equal(FindStep.Message, find.Step);
        Assert.Contains("recording", find.Message);

        s.Settings.LookUpSettingsLocations = true;
        await s.RefreshCatalogueAsync();
        Assert.Equal(0, _server.Requests);
        await s.Recorder.StopAsync();
        await s.SettingsRecorder.Idle;
    }

    [Fact]
    public async Task TurningTheListOffDeletesTheDownloadedCopy()
    {
        var s = Services();
        var index = Path.Combine(Dir, "data", "settings-catalogue.json");
        try
        {
            s.Settings.LookUpSettingsLocations = true;
            await s.RefreshCatalogueAsync();
            Assert.True(File.Exists(index));
            await s.SetCatalogueAsync(false);
            Assert.False(File.Exists(index));
            await s.RefreshCatalogueAsync();
            Assert.Equal(1, _server.Requests);                           // off: nothing is asked for
        }
        finally { s.Settings.LookUpSettingsLocations = true; s.Settings.Save(); }
    }
}
