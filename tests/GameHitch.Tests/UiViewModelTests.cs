using System.IO;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

/// <summary>The view models against a fake capture, fake hotkey, sounds and notice. App data is the throwaway folder of TestInit.</summary>
[Collection("Shared settings file")]   // one at a time: they load and save the same file
public class UiViewModelTests : IDisposable
{
    private sealed class Keys : IHotkey
    {
        public event Action? Pressed;
        public string? Current { get; private set; }
        public string? Register(string hotkey) { Current = hotkey; return null; }
        public void Unregister() => Current = null;
        public void Press() => Pressed?.Invoke();
        public void Dispose() { }
    }
    private sealed class Heard : ISounds { public readonly List<Cue> Cues = new(); public void Play(Cue cue, int volume) => Cues.Add(cue); }
    private sealed class NoStartup : IStartup { public bool Enabled { get; private set; } public void Set(bool on) => Enabled = on; }
    private sealed class Pill : INotice
    {
        public readonly List<(NoticeKind Kind, RecorderState? State)> Shown = new();
        public readonly List<(NoticeKind Kind, string Detail, string? SubDetail, TimeSpan? Dwell)> Detailed = new();
        public readonly List<(NoticeKind Kind, string Detail, RecorderState? State)> Persistent = new();
        public readonly List<(NoticeKind Kind, string Detail)> Updated = new();
        public int Closes;
        public Func<RecorderState>? State;
        public Task ShowAsync(NoticeKind kind, string detail, NoticeCorner corner) { Shown.Add((kind, State?.Invoke())); Detailed.Add((kind, detail, null, null)); return Task.CompletedTask; }
        public Task ShowAsync(NoticeKind kind, string detail, string? subDetail, TimeSpan dwell, NoticeCorner corner) { Shown.Add((kind, State?.Invoke())); Detailed.Add((kind, detail, subDetail, dwell)); return Task.CompletedTask; }
        public void ShowPersistent(NoticeKind kind, string detail, NoticeCorner corner) => Persistent.Add((kind, detail, State?.Invoke()));
        public void Update(NoticeKind kind, string detail) => Updated.Add((kind, detail));
        public void ShowOverlay(GameHitch.Core.OverlayFrame frame, NoticeCorner corner) { }
        public void Close() => Closes++;
    }

    private readonly Keys _keys = new();
    private readonly Heard _heard = new();
    private readonly List<string> _ids = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "gb-ui-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        try { File.Delete(_cache); } catch { }
    }

    private AppServices Services(bool direct = true, Func<CancellationToken, Task<ICaptureHost>>? capture = null) => new(new Outside
    {
        Hotkey = () => _keys, Sounds = () => _heard, Startup = () => new NoStartup(),
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
        Direct = () => direct, PendingSignOut = () => false,
        Capture = _ => capture ?? (_ => Task.FromResult<ICaptureHost>(new FakeHost())),
        Agents = () => new AgentConnector(AgentRoots.Empty(), new RealProcessRunner(), @"C:\Test\GameHitch.exe"),
    });

    private RecordingMeta Saved(RecordingStore store, string game)
    {
        var id = "ui-" + Guid.NewGuid().ToString("N")[..10];
        _ids.Add(id);
        Synth.WriteCsv(store.CsvPath(id), new[] { new Synth.Segment(60, 6.0, 4.0) }, app: "bf6.exe", pid: 4242);
        var meta = new RecordingMeta { Id = id, CreatedUtc = DateTime.UtcNow, GameName = game, Process = "bf6.exe", Pid = 4242, DurationSec = 60, RefreshHz = 144 };
        store.Save(meta);
        return meta;
    }

    [Fact]
    public void OneRightClickOnTheTrayIconOpensOneMenu()
    {
        int[] rightClick = { 0x0204, 0x0205, 0x007B };               // button down, button up, context menu: what Windows sends
        Assert.Single(rightClick, m => TrayIcon.ClickFor(m) == TrayIcon.Click.Menu);
        int[] leftClick = { 0x0201, 0x0202, 0x0400 };
        Assert.Single(leftClick, m => TrayIcon.ClickFor(m) == TrayIcon.Click.Open);
    }

    [Fact]
    public void ADeletedRecordingIsLogged()
    {
        var services = Services();
        var meta = Saved(services.Store, "Game");
        services.Store.Delete(meta.Id);
        Assert.Contains($"Deleted recording {meta.Id}.", services.LogText);
    }

    [Fact]
    public async Task TheNoticeIsGoneBeforeRecordingStarts()
    {
        var services = Services();
        services.Recorder.Saved += m => _ids.Add(m.Id);              // only this test's own: others run at the same time
        var pill = new Pill { State = () => services.Recorder.State };
        var home = new ShellViewModel(services, pill, new FactsCache(_cache)).Home;
        await home.PrepareAsync();
        Assert.Equal(RecorderState.Ready, services.Recorder.State);

        await home.ToggleAsync();
        Assert.Equal((NoticeKind.Recording, (RecorderState?)RecorderState.Ready), pill.Shown[0]);
        Assert.Equal(RecorderState.Recording, services.Recorder.State);
        Assert.Contains(Cue.Started, _heard.Cues);

        await home.ToggleAsync();
        Assert.Contains(Cue.Stopped, _heard.Cues);
    }

    [Fact]
    public async Task NoFramesIsSaidOnHomeAndAFailureIsLoggedOnce()
    {
        var services = Services(capture: _ => Task.FromResult<ICaptureHost>(new ScriptHost { Standby = true, Write = csv => File.WriteAllText(csv, Synth.Header + "\n") }));
        services.Recorder.NoFramesAfter = TimeSpan.FromMilliseconds(30);
        services.Recorder.PollEvery = TimeSpan.FromMilliseconds(10);
        var pill = new Pill();
        var home = new ShellViewModel(services, pill, new FactsCache(_cache)).Home;
        await home.PrepareAsync();
        await home.ToggleAsync();
        Assert.Equal("Waiting for frames", home.RecordingTitle);
        await Wait.Until(() => home.HasFrameWarning);
        Assert.Contains(Cue.Error, _heard.Cues);
        Assert.Contains(pill.Shown, p => p.Kind == NoticeKind.NoFrames);

        await home.ToggleAsync();
        await Wait.Until(() => home.HasError);
        Assert.Single(services.LogText.Split('\n'), l => l.Contains("Recording failed"));
    }

    [Fact]
    public void TheHotkeyNeverAsksForPermission()
    {
        bool connected = false;
        var services = Services(direct: false, capture: _ => { connected = true; return Task.FromResult<ICaptureHost>(new FakeHost()); });
        var pill = new Pill();
        var home = new ShellViewModel(services, pill, new FactsCache(_cache)).Home;
        _keys.Press();
        Assert.False(connected);
        Assert.Equal(NoticeKind.Failed, Assert.Single(pill.Shown).Kind);
        Assert.Equal(HomeMode.Problem, home.Mode);
    }

    [Fact]
    public async Task DecliningThePromptIsExplained()
    {
        var home = new ShellViewModel(Services(direct: false, capture: _ => throw new OperationCanceledException("declined")), new NoNotice(), new FactsCache(_cache)).Home;
        await home.PrepareAsync();
        Assert.Equal(PermissionState.Declined, home.Permission);
        Assert.False(home.HasError);
    }

    [Theory]
    [InlineData(RecorderState.Recording, PermissionState.NeedsPrompt, false, HomeMode.Recording)]
    [InlineData(RecorderState.Ready, PermissionState.CanRecord, true, HomeMode.Empty)]
    [InlineData(RecorderState.Ready, PermissionState.AntiCheatFirst, false, HomeMode.Problem)]
    [InlineData(RecorderState.Saving, PermissionState.CanRecord, false, HomeMode.Saving)]
    public void HomeShowsOneState(RecorderState state, PermissionState permission, bool empty, HomeMode expected) =>
        Assert.Equal(expected, HomeViewModel.ModeFor(state, permission, empty, starting: false));

    [Fact]
    public async Task ATrimIsNeverAppliedToTheNextRecording()
    {
        var services = Services();
        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        var first = Saved(services.Store, "First");
        var second = Saved(services.Store, "Second");
        shell.Report.TrimDelay = TimeSpan.FromMilliseconds(100);

        await shell.Report.Open(first);
        shell.Report.From = 20;
        var waiting = shell.Report.Pending;
        await shell.Report.Open(second);                     // inside the delay
        await waiting;
        await Task.Delay(200);
        Assert.Equal(0, second.RangeFrom);
        Assert.Equal(0, first.RangeFrom);

        shell.Report.From = 20;
        await shell.Report.Pending;
        Assert.Equal(20, second.RangeFrom);
    }

    [Fact]
    public async Task SearchAndExistingCustomTitleInTheLibrary()
    {
        var services = Services();
        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        var meta = Saved(services.Store, "Zeta Racer " + Guid.NewGuid().ToString("N")[..6]);
        meta.Title = "Night race";
        services.Store.Save(meta);
        await shell.Library.ReloadAsync();
        await shell.Library.Indexed;
        shell.Library.Search = meta.GameName;
        var row = Assert.Single(Assert.Single(shell.Library.Groups).Rows);
        Assert.Equal("Night race", row.Label);
        Assert.Contains("·", row.Sub);
        Assert.Contains("1% low", row.AccessibleName);
        Assert.True(shell.Library.ShowSearch);
        shell.Library.Search = "nothing matches this";
        Assert.True(shell.Library.NoMatches);
    }

    [Fact]
    public async Task GroupTraceMaxUsesHighestTracePointAcrossTheGame()
    {
        var services = Services();
        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        var game = "Trace " + Guid.NewGuid().ToString("N")[..6];
        Saved(services.Store, game);
        Saved(services.Store, game);
        await shell.Library.ReloadAsync();
        await shell.Library.Indexed;
        var group = Assert.Single(shell.Library.Groups, g => g.Name == game);
        Assert.All(group.Rows, r => { Assert.NotNull(r.Trace); Assert.InRange(r.Trace.Count, 1, Facts.MaxTracePoints); });
        double expectedMax = group.Rows.SelectMany(r => r.Trace!).OfType<double>().Max();
        Assert.Equal(expectedMax, group.TraceMax);
    }

    [Fact]
    public void FactsTraceCapsPointsUsesNullForGapsAndInvalidatesOldCache()
    {
        Assert.Empty(Facts.BuildTrace(Array.Empty<GameHitch.Core.Analysis.TimelinePoint>()));

        var shortLine = new[]
        {
            new GameHitch.Core.Analysis.TimelinePoint(0, 100, 80, 10, 12, 8, 4, GameHitch.Core.Diagnosis.GpuBound, 60),
            new GameHitch.Core.Analysis.TimelinePoint(1, 0, 0, 0, 0, 0, 0, GameHitch.Core.Diagnosis.Undetermined, 0),
            new GameHitch.Core.Analysis.TimelinePoint(2, double.NaN, 0, 0, 0, 0, 0, GameHitch.Core.Diagnosis.Undetermined, 10),
            new GameHitch.Core.Analysis.TimelinePoint(3, 120.46, 90, 8.3, 11, 7, 4, GameHitch.Core.Diagnosis.GpuBound, 60),
        };
        Assert.Equal(new double?[] { 100, null, null, 120.5 }, Facts.BuildTrace(shortLine));

        var longLine = Enumerable.Range(0, 360)
            .Select(i => i is >= 120 and < 126
                ? new GameHitch.Core.Analysis.TimelinePoint(i, 0, 0, 0, 0, 0, 0, GameHitch.Core.Diagnosis.Undetermined, 0)
                : new GameHitch.Core.Analysis.TimelinePoint(i, 90 + (i % 30), 70, 10, 14, 8, 4, GameHitch.Core.Diagnosis.GpuBound, 60))
            .ToArray();
        var compressed = Facts.BuildTrace(longLine);
        Assert.Equal(Facts.MaxTracePoints, compressed.Length);
        Assert.Contains(compressed, p => p is null);
        Assert.All(compressed.OfType<double>(), p => Assert.True(double.IsFinite(p)));

        var meta = new RecordingMeta { Id = "cache-test", Process = "game.exe", Pid = 1, Swap = "0x1" };
        var path = Path.Combine(Path.GetTempPath(), "gb-fc-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            // Old entry without a trace must be recomputed.
            var oldKey = FormattableString.Invariant($"{GameHitch.Core.Summary.RecordingSummary.CurrentAnalysis}|{meta.Process}|{meta.Pid}|{meta.Swap}|{meta.RangeFrom:0}|{meta.RangeTo:0}");
            File.WriteAllText(path, "{\"cache-test\":{\"Key\":\"" + oldKey + "\",\"Avg\":120,\"P1\":90,\"Stutters\":2,\"PerMin\":1,\"Limit\":1,\"Confidence\":2}}");
            Assert.NotEqual(oldKey, Facts.KeyFor(meta));
            Assert.Null(new FactsCache(path).Get(meta));

            // Entry with matching key but null Trace must be recomputed.
            File.WriteAllText(path, "{\"cache-test\":{\"Key\":\"" + Facts.KeyFor(meta) + "\",\"Avg\":120,\"P1\":90,\"Stutters\":2,\"PerMin\":1,\"Limit\":1,\"Confidence\":2}}");
            Assert.Null(new FactsCache(path).Get(meta));

            // Unreadable JSON cache is harmless.
            File.WriteAllText(path, "{not valid json");
            Assert.Null(new FactsCache(path).Get(meta));

            // Round-trip with null gaps produces valid JSON and preserves exact points.
            var cache = new FactsCache(path);
            var saved = new Facts(Facts.KeyFor(meta), 120, 90, 2, 1.0, GameHitch.Core.Analysis.LimiterKind.Gpu, GameHitch.Core.Analysis.Confidence.High, new double?[] { 100, null, 140.5 });
            cache.Put(meta.Id, saved);
            var json = File.ReadAllText(path);
            Assert.DoesNotContain("NaN", json);
            Assert.Contains("null", json);
            var loaded = new FactsCache(path).Get(meta);
            Assert.NotNull(loaded);
            Assert.Equal(saved, loaded);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void SettingsNoticeModePersistsAndLegacyJsonDefaultsToBriefly()
    {
        var legacy = System.Text.Json.JsonSerializer.Deserialize<GameHitch.Platform.Engine.AppSettings>("{\"NoticeEnabled\":true}");
        Assert.NotNull(legacy);
        Assert.True(legacy.NoticeEnabled);
        Assert.False(legacy.KeepNoticeWhileRecording);

        var services = Services();
        services.Settings.NoticeEnabled = true;
        services.Settings.KeepNoticeWhileRecording = false;
        var settings = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache)).Settings;
        try
        {
            Assert.False(settings.NoticeOff);
            Assert.True(settings.NoticeBrief);
            Assert.False(settings.NoticeWhileRecording);
            Assert.Equal("At start, stop and save", settings.NoticeHint);

            settings.NoticeWhileRecording = true;
            Assert.True(services.Settings.NoticeEnabled);
            Assert.True(services.Settings.KeepNoticeWhileRecording);
            Assert.True(settings.NoticeWhileRecording);
            Assert.Equal("Stays until you stop. May slightly affect frame pacing.", settings.NoticeHint);

            settings.NoticeOff = true;
            Assert.False(services.Settings.NoticeEnabled);
            Assert.True(settings.NoticeOff);
            Assert.False(settings.NoticeWhileRecording);
            Assert.Equal("At start, stop and save", settings.NoticeHint);

            settings.NoticeBrief = true;
            Assert.True(services.Settings.NoticeEnabled);
            Assert.False(services.Settings.KeepNoticeWhileRecording);
            Assert.True(settings.NoticeBrief);
        }
        finally
        {
            services.Settings.NoticeEnabled = true;
            services.Settings.KeepNoticeWhileRecording = false;
            services.Settings.Save();
        }
    }

    [Fact]
    public async Task PersistentNoticeShowsWithoutBlockingUpdatesAndClosesOnStop()
    {
        string? csvPath = null;
        var services = Services(capture: _ => Task.FromResult<ICaptureHost>(new ScriptHost { Standby = true, Write = csv => { csvPath = csv; File.WriteAllText(csv, Synth.Header + "\n"); } }));
        services.Recorder.Saved += m => _ids.Add(m.Id);
        services.Recorder.NoFramesAfter = TimeSpan.FromMilliseconds(30);
        services.Recorder.PollEvery = TimeSpan.FromMilliseconds(10);
        services.Settings.NoticeEnabled = true;
        services.Settings.KeepNoticeWhileRecording = true;
        var pill = new Pill { State = () => services.Recorder.State };
        var home = new ShellViewModel(services, pill, new FactsCache(_cache)).Home;
        await home.PrepareAsync();

        await home.ToggleAsync();
        Assert.Empty(pill.Shown);
        var shown = Assert.Single(pill.Persistent);
        Assert.Equal((NoticeKind.Timer, "0:00"), (shown.Kind, shown.Detail));       // the simple overlay: dot and time
        Assert.Equal(RecorderState.Ready, shown.State);
        Assert.Equal(RecorderState.Recording, services.Recorder.State);

        await Wait.Until(() => home.HasFrameWarning);
        Assert.Contains(pill.Updated, u => u.Kind == NoticeKind.NoFrames);

        home.OnLive(new LiveStats("bf6.exe", 120, 120, 120, 1), 2);
        Assert.Equal((NoticeKind.Timer, "0:00"), pill.Updated[^1]);                // the warning is taken down

        Synth.WriteCsv(csvPath!, new[] { new Synth.Segment(2, 6.0, 4.0) }, app: "bf6.exe", pid: 4242);
        await home.ToggleAsync();
        Assert.True(pill.Closes >= 1);
        await Wait.Until(() => pill.Shown.Any(p => p.Kind == NoticeKind.Saved));
    }

    [Fact]
    public async Task PersistentNoticeClosesOnUnexpectedFailureOrNotArmed()
    {
        var host = new ScriptHost { Standby = true };
        var services = Services(capture: _ => Task.FromResult<ICaptureHost>(host));
        services.Recorder.Saved += m => _ids.Add(m.Id);
        services.Settings.NoticeEnabled = true;
        services.Settings.KeepNoticeWhileRecording = true;
        var pill = new Pill { State = () => services.Recorder.State };
        var home = new ShellViewModel(services, pill, new FactsCache(_cache)).Home;
        await home.PrepareAsync();
        await home.ToggleAsync();
        Assert.Single(pill.Persistent);

        // Unexpected transition to NotArmed without Saved/Failed closes the persistent pill
        home.OnState(RecorderState.NotArmed);
        Assert.True(pill.Closes >= 1);
        await home.ToggleAsync();

        // With NoticeEnabled still true and StartAsync throwing, Failed pill replaces persistent pill
        var failing = Services(capture: _ => Task.FromResult<ICaptureHost>(new ScriptHost { Standby = true, Write = _ => throw new InvalidOperationException("boom") }));
        failing.Settings.NoticeEnabled = true;
        failing.Settings.KeepNoticeWhileRecording = true;
        var pill2 = new Pill { State = () => failing.Recorder.State };
        var home2 = new ShellViewModel(failing, pill2, new FactsCache(_cache)).Home;
        await home2.PrepareAsync();
        await home2.ToggleAsync();
        Assert.Single(pill2.Persistent);
        Assert.Contains(pill2.Shown, p => p.Kind == NoticeKind.Failed);
    }

    [Fact]
    public async Task BriefNoticeKeepsExistingShowAsyncBehavior()
    {
        var services = Services();
        services.Recorder.Saved += m => _ids.Add(m.Id);
        services.Settings.NoticeEnabled = true;
        services.Settings.KeepNoticeWhileRecording = false;
        var pill = new Pill { State = () => services.Recorder.State };
        var home = new ShellViewModel(services, pill, new FactsCache(_cache)).Home;
        await home.PrepareAsync();

        await home.ToggleAsync();
        Assert.Empty(pill.Persistent);
        Assert.Equal((NoticeKind.Recording, (RecorderState?)RecorderState.Ready), pill.Shown[0]);

        await home.ToggleAsync();
    }
}
