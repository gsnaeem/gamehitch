using System.IO;
using System.Text.Json;
using System.Windows.Input;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Core.Summary;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

public sealed class TimedTestLogicTests
{
    [Fact]
    public void LeadInCountsDownThenLengthStartsOnlyWhenCaptureActuallyStarts()
    {
        var t0 = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var m = new TimedTestMachine();

        var start = m.Start(60, t0);
        Assert.Equal(TimedTestPhase.LeadIn, m.Phase);
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.ShowCountdown, 5, 60), start);

        // Multiple ticks within the first second produce no duplicate updates.
        Assert.Equal(TimedTestActionKind.None, m.Tick(t0.AddMilliseconds(200)).Action);
        Assert.Equal(TimedTestActionKind.None, m.Tick(t0.AddMilliseconds(900)).Action);

        Assert.Equal(new TimedTestTransition(TimedTestActionKind.ShowCountdown, 4, 60), m.Tick(t0.AddSeconds(1)));
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.ShowCountdown, 3, 60), m.Tick(t0.AddSeconds(2)));
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.ShowCountdown, 2, 60), m.Tick(t0.AddSeconds(3)));
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.ShowCountdown, 1, 60), m.Tick(t0.AddSeconds(4)));

        var go = m.Tick(t0.AddSeconds(5));
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.StartCapture, 0, 60), go);
        Assert.Equal(TimedTestPhase.Starting, m.Phase);

        // Capture takes 2.5 s to actually start; the 60 s run must count from t0 + 7.5 s.
        Assert.Equal(TimedTestActionKind.None, m.Tick(t0.AddSeconds(6)).Action);
        var runStart = t0.AddSeconds(7.5);
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.UpdateRunTimer, 60, 60), m.CaptureStarted(runStart));
        Assert.Equal(TimedTestPhase.Running, m.Phase);

        Assert.Equal(TimedTestActionKind.None, m.Tick(runStart.AddMilliseconds(800)).Action);
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.UpdateRunTimer, 59, 60), m.Tick(runStart.AddSeconds(1)));
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.UpdateRunTimer, 1, 60), m.Tick(runStart.AddSeconds(59)));
        Assert.Equal(TimedTestActionKind.None, m.Tick(runStart.AddSeconds(59.9)).Action);

        var done = m.Tick(runStart.AddSeconds(60));
        Assert.Equal(new TimedTestTransition(TimedTestActionKind.StopComplete, 0, 60), done);
        Assert.Equal(TimedTestPhase.Idle, m.Phase);
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(60, 60)]
    [InlineData(120, 120)]
    [InlineData(45, 60)]
    [InlineData(0, 60)]
    public void NormalizesAllowedLengths(int requested, int expected)
    {
        Assert.Equal(expected, TimedTestRules.NormalizeSeconds(requested));
        var m = new TimedTestMachine();
        var t = m.Start(requested, DateTimeOffset.UtcNow);
        Assert.Equal(expected, t.TestSeconds);
    }

    [Fact]
    public void ShortcutCancelsLeadInOrStopsRunningAsIncomplete()
    {
        var t0 = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var m = new TimedTestMachine();

        m.Start(30, t0);
        var cancel = m.OnShortcutPressed(t0.AddSeconds(2));
        Assert.Equal(TimedTestActionKind.CancelLeadIn, cancel.Action);
        Assert.Equal(TimedTestPhase.Idle, m.Phase);

        // Cancel while capture is still starting stops as incomplete as soon as capture starts.
        m.Start(30, t0);
        m.Tick(t0.AddSeconds(5));
        Assert.Equal(TimedTestPhase.Starting, m.Phase);
        Assert.Equal(TimedTestActionKind.None, m.OnShortcutPressed(t0.AddSeconds(5.2)).Action);
        Assert.Equal(TimedTestActionKind.StopIncomplete, m.CaptureStarted(t0.AddSeconds(6)).Action);
        Assert.Equal(TimedTestPhase.Idle, m.Phase);

        // Pressing shortcut mid-run stops incomplete.
        m.Start(30, t0);
        m.Tick(t0.AddSeconds(5));
        m.CaptureStarted(t0.AddSeconds(5));
        var stopped = m.OnShortcutPressed(t0.AddSeconds(17));
        Assert.Equal(TimedTestActionKind.StopIncomplete, stopped.Action);
        Assert.Equal(18, stopped.Seconds);
        Assert.Equal(TimedTestPhase.Idle, m.Phase);
    }

    [Fact]
    public void ElapsedTimerTicksOncePerSecond()
    {
        var t0 = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var timer = new ElapsedTimerTracker();
        Assert.Equal(0, timer.Start(t0));
        Assert.Null(timer.Tick(t0.AddMilliseconds(400)));
        Assert.Null(timer.Tick(t0.AddMilliseconds(999)));
        Assert.Equal(1, timer.Tick(t0.AddSeconds(1)));
        Assert.Null(timer.Tick(t0.AddMilliseconds(1500)));
        Assert.Equal(5, timer.Tick(t0.AddSeconds(5)));
        timer.Stop();
        Assert.False(timer.Running);
        Assert.Null(timer.Tick(t0.AddSeconds(6)));
    }

    [Fact]
    public void PicksPreviousCompletedSameGameAndLengthOnly()
    {
        var baseTime = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        var oldMatch = new TimedTestRecord("old-60", baseTime.AddMinutes(-40), "game:a", "a.exe", 60, 60, true);
        var bestMatch = new TimedTestRecord("best-60", baseTime.AddMinutes(-20), "game:a", "a.exe", 60, 60, true);
        var wrongLen = new TimedTestRecord("other-30", baseTime.AddMinutes(-15), "game:a", "a.exe", 30, 30, true);
        var incomplete = new TimedTestRecord("inc-60", baseTime.AddMinutes(-10), "game:a", "a.exe", 20, 60, false);
        var manual = new TimedTestRecord("manual", baseTime.AddMinutes(-5), "game:a", "a.exe", 60, null, null);
        var otherGame = new TimedTestRecord("other-game", baseTime.AddMinutes(-2), "game:b", "b.exe", 60, 60, true);
        var current = new TimedTestRecord("now", baseTime, "game:a", "a.exe", 60, 60, true);
        var futureMatch = new TimedTestRecord("future", baseTime.AddMinutes(10), "game:a", "a.exe", 60, 60, true);

        var all = new[] { oldMatch, bestMatch, wrongLen, incomplete, manual, otherGame, current, futureMatch };

        Assert.Equal("best-60", TimedTestRules.FindPreviousCompletedSameLength(current, all)?.Id);
        Assert.Equal("best-60", TimedTestRules.FindCompareSuggestion(current, all)?.Id);
        Assert.Null(TimedTestRules.FindPreviousCompletedSameLength(wrongLen, all));
        Assert.Null(TimedTestRules.FindPreviousCompletedSameLength(manual, all));

        // Compare suggestion still falls back to closest earlier same-game when no matching completed test exists.
        Assert.Equal("best-60", TimedTestRules.FindCompareSuggestion(wrongLen, all)?.Id);
    }

    [Fact]
    public void BuildsWarningsAndResultNoticeWithoutCausation()
    {
        var t = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        var c60a = new TimedTestRecord("1", t, "g", "g.exe", 60, 60, true);
        var c60b = new TimedTestRecord("2", t.AddMinutes(5), "g", "g.exe", 60, 60, true);
        var c30 = new TimedTestRecord("3", t.AddMinutes(10), "g", "g.exe", 30, 30, true);
        var inc = new TimedTestRecord("4", t.AddMinutes(15), "g", "g.exe", 20, 60, false);
        var man = new TimedTestRecord("5", t.AddMinutes(20), "g", "g.exe", 60, null, null);

        Assert.Empty(TimedTestRules.CompareCautions(c60a, c60b));
        Assert.Empty(TimedTestRules.CompareCaveats(c60a, c60b));

        Assert.Contains(TimedTestRules.CompareCautions(c30, c60b), c => c.Contains("30 s vs 60 s"));
        Assert.Contains(TimedTestRules.CompareCaveats(c30, c60b), c => c.Contains("different planned lengths"));

        Assert.Contains(TimedTestRules.CompareCautions(inc, c60b), c => c.Contains("Before test is incomplete"));
        Assert.Contains(TimedTestRules.CompareCautions(c60a, inc), c => c.Contains("After test is incomplete"));
        Assert.Contains(TimedTestRules.CompareCautions(man, c60b), c => c.Contains("Timed test vs manual"));

        var withPrev = TimedTestRules.FormatResultNotice(60, true, new(128, 94, 2), new(122, 96, 3));
        Assert.False(withPrev.Incomplete);
        Assert.Contains("Avg 128 (+6)", withPrev.Detail);
        Assert.Contains("1% low 94 (−2)", withPrev.Detail);
        Assert.Contains("2 stutters (−1)", withPrev.Detail);
        Assert.Contains("Play may differ", withPrev.SubDetail);
        Assert.DoesNotContain("helped", withPrev.Detail + withPrev.SubDetail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("improved", withPrev.Detail + withPrev.SubDetail, StringComparison.OrdinalIgnoreCase);

        var first = TimedTestRules.FormatResultNotice(60, true, new(120, 90, 1), null);
        Assert.Contains("1 stutter", first.Detail);
        Assert.Contains("First completed test", first.SubDetail);

        var stopped = TimedTestRules.FormatResultNotice(60, false, new(110, 80, 4), new(122, 96, 3));
        Assert.True(stopped.Incomplete);
        Assert.Contains("incomplete", stopped.SubDetail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vs previous", stopped.SubDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyJsonDefaultsCorrectly()
    {
        var oldSettings = JsonSerializer.Deserialize<AppSettings>("{\"Hotkey\":\"CTRL+SHIFT+F9\"}")!;
        Assert.Equal("CTRL+SHIFT+F10", oldSettings.TimedTestHotkey);
        Assert.Equal(60, oldSettings.TimedTestSeconds);
        Assert.Equal("Simple", oldSettings.Overlay);

        var oldMeta = JsonSerializer.Deserialize<RecordingMeta>("{\"Id\":\"old\",\"Process\":\"game.exe\",\"DurationSec\":60}")!;
        Assert.Null(oldMeta.TestSeconds);
        Assert.Null(oldMeta.TestCompleted);
        Assert.Null(oldMeta.TimerShown);
        Assert.Equal("manual", TimedTestRules.TypeLabel(oldMeta.TestSeconds, oldMeta.TestCompleted));
        Assert.False(oldMeta.ToTimedTestRecord().IsTimedTest);
    }

    [Fact]
    public void ReportAndSummaryCarryTimedTestMetadata()
    {
        var frames = Synth.Frames(new[] { new Synth.Segment(60, 8.0, 5.0) });
        var analysis = GameHitch.Core.Analysis.RecordingAnalyzer.Analyze(frames, Synth.Modes, 165, OptimizeMode.Balanced);
        var summary = RecordingSummary.Build(new SummaryContext
        {
            Id = "tt1", StartedUtc = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc), Process = "game.exe",
            TestSeconds = 60, TestCompleted = false, TimerShown = true,
        }, analysis);

        Assert.Equal(60, summary.TestSeconds);
        Assert.Equal(false, summary.TestCompleted);
        Assert.Equal(true, summary.TimerShown);
        var md = ReportBuilder.Markdown(summary);
        Assert.Contains("Timed test: 60 s, incomplete (timer shown).", md);
    }
}

[Collection("Shared settings file")]
public sealed class TimedTestFlowTests : IDisposable
{
    private sealed class FakeClock(DateTimeOffset start) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = start;
        public void Advance(TimeSpan delta) => UtcNow += delta;
    }

    private sealed class FakeTicks : ITickSource
    {
        public event Action? Tick;
        public bool Running { get; private set; }
        public void Start(TimeSpan interval) => Running = true;
        public void Stop() => Running = false;
        public void Fire() { if (Running) Tick?.Invoke(); }
        public void Dispose() => Running = false;
    }

    private sealed class Keys : IHotkey
    {
        public event Action? Pressed;
        public string? Current { get; private set; }
        public string? Register(string hotkey) { Current = hotkey; return null; }
        public void Unregister() => Current = null;
        public void Press() => Pressed?.Invoke();
        public void Dispose() { }
    }

    private sealed class Heard : ISounds
    {
        public readonly List<Cue> Cues = new();
        public void Play(Cue cue, int volume) => Cues.Add(cue);
    }

    private sealed class NoStartup : IStartup { public bool Enabled => false; public void Set(bool on) { } }

    private sealed class Pill : INotice
    {
        public readonly List<(NoticeKind Kind, string Detail, string? SubDetail, TimeSpan? Dwell)> Shown = new();
        public readonly List<(NoticeKind Kind, string Detail)> Persistent = new();
        public readonly List<(NoticeKind Kind, string Detail)> Updated = new();
        public readonly List<OverlayFrame> Overlays = new();
        public int Closes;
        public Task ShowAsync(NoticeKind kind, string detail, NoticeCorner corner) { Shown.Add((kind, detail, null, null)); return Task.CompletedTask; }
        public Task ShowAsync(NoticeKind kind, string detail, string? subDetail, TimeSpan dwell, NoticeCorner corner) { Shown.Add((kind, detail, subDetail, dwell)); return Task.CompletedTask; }
        public void ShowPersistent(NoticeKind kind, string detail, NoticeCorner corner) => Persistent.Add((kind, detail));
        public void Update(NoticeKind kind, string detail) => Updated.Add((kind, detail));
        public void ShowOverlay(OverlayFrame frame, NoticeCorner corner) => Overlays.Add(frame);
        public void Close() => Closes++;
    }

    private readonly FakeClock _clock = new(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTicks _ticks = new();
    private readonly Keys _manualKeys = new();
    private readonly Keys _timedKeys = new();
    private readonly Heard _heard = new();
    private readonly List<string> _ids = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "gb-tt-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        try { File.Delete(_cache); } catch { }
    }

    private (AppServices Services, ShellViewModel Shell, Pill Pill) Create()
    {
        var services = new AppServices(new Outside
        {
            Hotkey = () => _manualKeys,
            TimedTestHotkey = () => _timedKeys,
            Clock = () => _clock,
            TickSource = () => _ticks,
            Sounds = () => _heard,
            Startup = () => new NoStartup(),
            Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
            Direct = () => true,
            PendingSignOut = () => false,
            Capture = _ => _ => Task.FromResult<ICaptureHost>(new FakeHost()),
            Agents = () => new AgentConnector(AgentRoots.Empty(), new RealProcessRunner(), @"C:\Test\GameHitch.exe"),
        });
        services.Settings.NoticeEnabled = true;
        services.Settings.KeepNoticeWhileRecording = false;
        services.Settings.Overlay = "Simple";
        services.Settings.TimedTestSeconds = 30;
        services.Settings.Hotkey = "CTRL+SHIFT+F9";
        services.Settings.TimedTestHotkey = "CTRL+SHIFT+F10";
        services.Recorder.Saved += m => _ids.Add(m.Id);
        var pill = new Pill();
        var shell = new ShellViewModel(services, pill, new FactsCache(_cache));
        return (services, shell, pill);
    }

    [Fact]
    public async Task FullTimedTestCountsDownRecordsStopsAndShowsDiffNotice()
    {
        var (services, shell, pill) = Create();
        var home = shell.Home;
        home.MeasureStats = _ => Task.FromResult<TimedTestStats?>(new(128, 94, 2));
        home.FindPreviousStats = _ => Task.FromResult<TimedTestStats?>(new(122, 96, 3));
        await home.PrepareAsync();

        _timedKeys.Press();
        Assert.Equal(TimedTestPhase.LeadIn, home.TimedTestPhase);
        Assert.Equal(NoticeKind.Countdown, Assert.Single(pill.Persistent).Kind);
        Assert.Contains("Starting in 5", pill.Persistent[0].Detail);
        Assert.Equal(RecorderState.Ready, services.Recorder.State);

        for (int s = 1; s <= 4; s++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _ticks.Fire();
        }
        Assert.Contains(pill.Updated, u => u.Kind == NoticeKind.Countdown && u.Detail.Contains("Starting in 1"));

        RecordingMeta? saved = null;
        services.Recorder.Saved += m => saved = m;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _ticks.Fire();
        await Wait.Until(() => services.Recorder.State == RecorderState.Recording);
        Assert.Contains(Cue.Started, _heard.Cues);
        Assert.Equal(TimedTestPhase.Running, home.TimedTestPhase);

        _clock.Advance(TimeSpan.FromSeconds(1));
        _ticks.Fire();
        Assert.Contains(pill.Updated, u => u.Kind == NoticeKind.Timer && u.Detail == "0:29 left");
        Assert.Empty(pill.Overlays);

        _clock.Advance(TimeSpan.FromSeconds(29));
        _ticks.Fire();
        await Wait.Until(() => saved is not null && pill.Shown.Count > 0);
        Assert.Equal(30, saved!.TestSeconds);
        Assert.True(saved.TestCompleted);
        Assert.True(saved.TimerShown);
        Assert.Contains(Cue.Stopped, _heard.Cues);
        var result = pill.Shown[^1];
        Assert.Equal(NoticeKind.Saved, result.Kind);
        Assert.Contains("Avg 128 (+6)", result.Detail);
        Assert.Contains("Play may differ", result.SubDetail);
    }

    [Fact]
    public async Task ManualShortcutCancelsLeadInAndTimedShortcutStopsRunAsIncomplete()
    {
        var (services, shell, pill) = Create();
        var home = shell.Home;
        home.MeasureStats = _ => Task.FromResult<TimedTestStats?>(new(115, 85, 3));
        await home.PrepareAsync();

        // Cancel during lead-in using the MANUAL shortcut.
        _timedKeys.Press();
        Assert.True(home.IsCountingDown);
        _manualKeys.Press();
        Assert.Equal(TimedTestPhase.Idle, home.TimedTestPhase);
        Assert.Equal(RecorderState.Ready, services.Recorder.State);
        Assert.True(pill.Closes >= 1);

        // Start again, let it begin, then stop early using the TIMED shortcut.
        RecordingMeta? saved = null;
        services.Recorder.Saved += m => saved = m;
        _timedKeys.Press();
        _clock.Advance(TimeSpan.FromSeconds(5));
        _ticks.Fire();
        await Wait.Until(() => services.Recorder.State == RecorderState.Recording);

        _clock.Advance(TimeSpan.FromSeconds(8));
        _timedKeys.Press();
        await Wait.Until(() => saved is not null && pill.Shown.Count > 0);
        Assert.Equal(30, saved!.TestSeconds);
        Assert.False(saved.TestCompleted);
        Assert.Equal(NoticeKind.Incomplete, pill.Shown[^1].Kind);
        Assert.Contains("incomplete", pill.Shown[^1].SubDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TurningTimerOffHidesCountdownAndMarksTimerHidden()
    {
        var (services, shell, pill) = Create();
        services.Settings.Overlay = "Off";
        var home = shell.Home;
        await home.PrepareAsync();

        RecordingMeta? saved = null;
        services.Recorder.Saved += m => saved = m;
        _timedKeys.Press();
        _clock.Advance(TimeSpan.FromSeconds(5));
        _ticks.Fire();
        await Wait.Until(() => services.Recorder.State == RecorderState.Recording);
        // with no timer to show, nothing stays over the game while it is measured
        Assert.Contains(pill.Shown, n => n.Kind == NoticeKind.Recording && n.Detail == "30 s test");
        Assert.DoesNotContain(pill.Persistent, n => n.Kind == NoticeKind.Recording);
        Assert.DoesNotContain(pill.Updated, n => n.Kind == NoticeKind.Recording);

        _clock.Advance(TimeSpan.FromSeconds(30));
        _ticks.Fire();
        await Wait.Until(() => saved is not null);
        Assert.False(saved!.TimerShown);
    }

    [Fact]
    public async Task ManualPersistentNoticeShowsElapsedTimerWhenEnabled()
    {
        var (services, shell, pill) = Create();
        services.Settings.KeepNoticeWhileRecording = true;
        var home = shell.Home;
        await home.PrepareAsync();

        RecordingMeta? saved = null;
        services.Recorder.Saved += m => saved = m;
        await home.ToggleAsync();
        Assert.Equal((NoticeKind.Timer, "0:00"), (pill.Persistent[^1].Kind, pill.Persistent[^1].Detail));

        _clock.Advance(TimeSpan.FromSeconds(1));
        _ticks.Fire();
        Assert.Contains(pill.Updated, u => u.Kind == NoticeKind.Timer && u.Detail == "0:01");

        await home.ToggleAsync();
        await Wait.Until(() => saved is not null);
        Assert.Null(saved!.TestSeconds);
        Assert.Null(saved.TestCompleted);
        Assert.True(saved.TimerShown);
    }

    [Fact]
    public async Task FullOverlayFollowsTheRunOncePerSecondAndIsStoredWithTheRecording()
    {
        var (services, shell, pill) = Create();
        services.Settings.Overlay = "Full";
        var home = shell.Home;
        await home.PrepareAsync();

        RecordingMeta? saved = null;
        services.Recorder.Saved += m => saved = m;
        _timedKeys.Press();
        _clock.Advance(TimeSpan.FromSeconds(5));
        _ticks.Fire();
        await Wait.Until(() => services.Recorder.State == RecorderState.Recording);

        var first = Assert.Single(pill.Overlays);                       // in place of the countdown
        Assert.Equal(("0:30 left", "30 s test"), (first.Time, first.Caption));
        Assert.Equal("–", first.Text.Fps);

        home.OnLive(new LiveStats("bf6.exe", 500, 5, 100, 1) { Overlay = new LiveReading { Fps = 142, P1Fps = 96, FrameMs = 7 } }, 5);
        Assert.Single(pill.Overlays);                                   // new numbers wait for the timer's second
        for (int i = 0; i < 5; i++) { _clock.Advance(TimeSpan.FromMilliseconds(200)); _ticks.Fire(); }
        Assert.Equal(2, pill.Overlays.Count);
        Assert.Equal(("0:29 left", "142", "96"), (pill.Overlays[^1].Time, pill.Overlays[^1].Text.Fps, pill.Overlays[^1].Text.Low));

        _clock.Advance(TimeSpan.FromSeconds(29));
        _ticks.Fire();
        await Wait.Until(() => saved is not null);
        Assert.Equal("full", saved!.OverlayLevel);
        Assert.True(saved.TimerShown);
        Assert.Equal("full", services.Store.List().First(m => m.Id == saved.Id).OverlayLevel);
    }

    [Fact]
    public async Task AManualRecordingStoresWhetherAnOverlayStayedUp()
    {
        var (services, shell, pill) = Create();
        services.Settings.Overlay = "Full";                             // notice set to Briefly: nothing stays up
        var home = shell.Home;
        await home.PrepareAsync();

        RecordingMeta? saved = null;
        services.Recorder.Saved += m => saved = m;
        await home.ToggleAsync();
        await home.ToggleAsync();
        await Wait.Until(() => saved is not null);

        Assert.Empty(pill.Overlays);
        Assert.Equal("off", saved!.OverlayLevel);
        Assert.False(saved.TimerShown);
    }

    [Fact]
    public void SettingsPreventsAssigningSameShortcutToBothActions()
    {
        var (_, shell, _) = Create();
        shell.Settings.StartTimedTestCapture();
        shell.Settings.PressTimedTest(Key.F9, ModifierKeys.Control | ModifierKeys.Shift);
        Assert.True(shell.Settings.CapturingTimedTest);
        Assert.Contains("already used for manual recording", shell.Settings.TimedTestHotkeyMessage);
        shell.Settings.CancelTimedTestCapture();
    }
}

public sealed class TimedTestMcpTests : TempDirTest
{
    [Fact]
    public void McpToolsExposeTimedTestMetadataAndWarnings()
    {
        var root = Path.Combine(Dir, "recordings");
        var store = new RecordingStore(root);
        var game = Settled.Game();
        var t1 = Settled.Add(store, game, 1, Settled.Battlefield("3"));
        t1.TestSeconds = 60; t1.TestCompleted = true; t1.TimerShown = true; store.Save(t1);
        var t2 = Settled.Add(store, game, 2, Settled.Battlefield("2"));
        t2.TestSeconds = 30; t2.TestCompleted = false; t2.TimerShown = false; store.Save(t2);
        var t3 = Settled.Add(store, game, 3, Settled.Battlefield("1"));
        t3.TestSeconds = 60; t3.TestCompleted = true; t3.TimerShown = true; store.Save(t3);

        var q = new RecordingQueries(root);
        var list = JsonDocument.Parse(q.List()).RootElement.GetProperty("recordings").EnumerateArray().ToList();
        Assert.Equal("timed test", list[0].GetProperty("recordingType").GetString());
        Assert.Equal(60, list[0].GetProperty("testSeconds").GetInt32());
        Assert.True(list[0].GetProperty("testCompleted").GetBoolean());
        Assert.Equal("timed test (incomplete)", list[1].GetProperty("recordingType").GetString());
        Assert.False(list[1].GetProperty("testCompleted").GetBoolean());

        // "previous" for completed 60 s t3 skips incomplete 30 s t2 and chooses completed 60 s t1.
        var cmp = JsonDocument.Parse(q.Compare("previous", t3.Id)).RootElement;
        Assert.Equal(t1.Id, cmp.GetProperty("before").GetProperty("id").GetString());
        Assert.Equal("timed test", cmp.GetProperty("after").GetProperty("recordingType").GetString());

        // Comparing differing lengths and incomplete test emits caveats.
        var warn = JsonDocument.Parse(q.Compare(t2.Id, t3.Id)).RootElement;
        var caveats = warn.GetProperty("caveats").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Contains(caveats, c => c.Contains("incomplete"));
        Assert.Contains(caveats, c => c.Contains("different planned lengths"));

        // get_settings, get_timeline, get_stutters include recordingType.
        Assert.Equal("timed test", JsonDocument.Parse(q.Settings(t3.Id)).RootElement.GetProperty("recordingType").GetString());
        Assert.Equal("timed test", JsonDocument.Parse(q.Timeline(t3.Id)).RootElement.GetProperty("recordingType").GetString());
        Assert.Equal("timed test", JsonDocument.Parse(q.Stutters(t3.Id)).RootElement.GetProperty("recordingType").GetString());
    }
}
