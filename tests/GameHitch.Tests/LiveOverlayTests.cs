using System.IO;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

public sealed class LiveOverlayTests
{
    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        public void Advance(double seconds) => UtcNow += TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Frames of one game, growing like the live list does. The first frame is at time 0.</summary>
    private sealed class Run
    {
        public readonly List<FrameRow> Frames = new();
        private double _t;

        public Run Add(double seconds, double frameMs, double gpuBusy = 0.99)
        {
            for (double end = _t + seconds; _t < end - 1e-9;)
            {
                if (Frames.Count > 0) _t += frameMs / 1000;
                else _t = 0.000001;
                Frames.Add(new FrameRow(_t, frameMs, gpuBusy * frameMs, frameMs, 0));
            }
            return this;
        }
    }

    private static readonly Clock Fake = new();

    /// <summary>A steady rate with a little scatter, so it doesn't look like a frame rate cap.</summary>
    private static Run Wobbly(double seconds, double frameMs, double gpuBusy)
    {
        var run = new Run();
        for (int i = 0; run.Frames.Count == 0 || run.Frames[^1].TimeSec < seconds; i++)
            run.Add(frameMs / 1000, frameMs * (0.8 + 0.1 * (i % 5)), gpuBusy);
        return run;
    }

    [Fact]
    public void FpsAndFrameTimeCoverTheLastSecondAndOnePercentLowTheLastTen()
    {
        var run = new Run().Add(5, 40).Add(12, 10);          // 25 FPS, then 100 FPS for longer than the window
        var reading = new LiveMeter(Fake, 144).Update(run.Frames);

        Assert.Equal(100, reading.Fps!.Value, 3);
        Assert.Equal(10, reading.FrameMs!.Value, 3);
        Assert.Equal(100, reading.P1Fps!.Value, 3);          // the slow start is more than 10 s ago
    }

    [Fact]
    public void OnePercentLowSeesSlowFramesInTheWindow()
    {
        var run = new Run().Add(4, 10).Add(0.2, 50).Add(1.5, 10);       // 4 slow frames in about 550: over 1 % would need 6
        var meter = new LiveMeter(Fake, 144);
        Assert.Equal(100, meter.Update(run.Frames).P1Fps!.Value, 3);

        run.Add(0.4, 50).Add(1.2, 10);                                  // now well over 1 % of the window
        Assert.Equal(20, meter.Update(run.Frames).P1Fps!.Value, 3);
    }

    [Fact]
    public void ShowsNothingItCannotTell()
    {
        var meter = new LiveMeter(Fake, 144);
        Assert.Equal(LiveReading.None, meter.Update(new List<FrameRow>()));

        var early = meter.Update(new Run().Add(2, 10).Frames);          // too little for a 1% low or a limit
        Assert.NotNull(early.Fps);
        Assert.Null(early.P1Fps);
        Assert.Null(early.Limit);
        Assert.Null(early.AvgDiff);

        var noGpu = new Run().Add(8, 10, gpuBusy: 0);
        meter.Update(noGpu.Frames);
        noGpu.Add(1, 10, gpuBusy: 0);
        var reading = meter.Update(noGpu.Frames);
        Assert.NotNull(reading.P1Fps);
        Assert.Null(reading.Limit);
        Assert.Equal("", OverlayText.From(reading).LimitName);
    }

    [Theory]
    [InlineData(0.99, LimiterKind.Gpu, "Graphics card limit")]
    [InlineData(0.50, LimiterKind.Cpu, "Processor limit")]
    public void NamesTheLimitOnceItHasBeenSeenTwice(double busy, LimiterKind kind, string name)
    {
        var run = Wobbly(6, 10, busy);
        var meter = new LiveMeter(Fake, 144);
        Assert.Null(meter.Update(run.Frames).Limit);

        run.Frames.Add(run.Frames[^1] with { TimeSec = run.Frames[^1].TimeSec + 0.01 });
        var reading = meter.Update(run.Frames);
        Assert.Equal(kind, reading.Limit);
        Assert.NotEqual(Confidence.Low, reading.LimitConfidence);
        Assert.Equal(name, OverlayText.From(reading).LimitName);
    }

    [Fact]
    public void BlanksTheNumbersWhenFramesStopArriving()
    {
        var clock = new Clock();
        var run = new Run().Add(6, 10);
        var meter = new LiveMeter(clock, 144);
        var first = meter.Update(run.Frames);

        clock.Advance(2);
        Assert.Equal(first, meter.Update(run.Frames));                  // a short pause keeps the last numbers
        clock.Advance(2);
        Assert.Equal(LiveReading.None, meter.Update(run.Frames));

        run.Add(1, 10);
        Assert.NotNull(meter.Update(run.Frames).Fps);
    }

    [Fact]
    public void ComparesWithThePreviousTestAtTheSamePointInTheRun()
    {
        // the earlier run was 100 FPS for 10 s and only then 50 FPS
        var before = new Run().Add(10, 10).Add(20, 20).Frames;
        var now = new Run().Add(4, 8);
        var meter = new LiveMeter(Fake, 144);

        Assert.Null(meter.Update(now.Frames, before).AvgDiff);         // too early to mean anything

        now.Add(4, 8);                                                 // 8 s in: 125 against 100
        var at8 = meter.Update(now.Frames, before);
        Assert.Equal(25, at8.AvgDiff);
        Assert.Equal(25, at8.P1Diff);
        Assert.Equal("+25", OverlayText.From(at8).AvgDiff);
        Assert.Equal(1, OverlayText.From(at8).AvgTone);

        now.Add(12, 20);                                               // 20 s in: both have slowed
        var at20 = meter.Update(now.Frames, before);
        var expected = (int)(Math.Round(Average(now.Frames, 20)) - Math.Round(Average(before, now.Frames[^1].TimeSec)));
        Assert.Equal(expected, at20.AvgDiff);

        now.Add(15, 20);                                               // past the end of the earlier run
        Assert.Null(meter.Update(now.Frames, before).AvgDiff);

        static double Average(IReadOnlyList<FrameRow> frames, double until)
        {
            var part = frames.Where(f => f.TimeSec <= until + 1e-9).ToList();
            return part.Count * 1000.0 / part.Sum(f => f.FrameMs);
        }
    }

    [Fact]
    public void AnotherProcessBecomingTheGameStartsAgain()
    {
        var meter = new LiveMeter(Fake, 144);
        meter.Update(new Run().Add(8, 40).Frames);
        var reading = meter.Update(new Run().Add(4, 10).Frames);
        Assert.Equal(100, reading.Fps!.Value, 3);
        Assert.Equal(100, reading.P1Fps!.Value, 3);
    }

    [Fact]
    public void HistogramMatchesTheReportsOnePercentLow()
    {
        var histogram = new FrameHistogram();
        var times = Enumerable.Range(0, 5000).Select(i => 6.0 + (i * 37 % 100) / 10.0 + (i % 97 == 0 ? 30 : 0)).ToArray();
        foreach (var t in times) histogram.Add(t);

        Assert.Equal(1000 / times.Average(), histogram.AvgFps, 6);
        Assert.Equal(1000 / Core.Solver.FrameStats.Percentile(times, 99), histogram.P1Fps, 0);
    }

    [Fact]
    public void TextIsSteadyAndPlain()
    {
        var text = OverlayText.From(new LiveReading { Fps = 141.6, P1Fps = 95.4, FrameMs = 7.062, AvgDiff = -4, P1Diff = 1 });
        Assert.Equal(("142", "95", "7.1"), (text.Fps, text.Low, text.FrameMs));
        Assert.Equal(("−4", "+1", -1, 0), (text.AvgDiff, text.LowDiff, text.AvgTone, text.LowTone));

        var none = OverlayText.From(null);
        Assert.Equal(("–", "–", "–"), (none.Fps, none.Low, none.FrameMs));
        Assert.False(none.HasLimit);
        Assert.False(none.HasDiff);
        Assert.Equal("same", OverlayText.From(new LiveReading { AvgDiff = 0 }).AvgDiff);
    }

    [Fact]
    public void CompareSaysWhenTheOverlayDiffered()
    {
        var when = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        TimedTestRecord Record(OverlayLevel? overlay) => new("x", when, "g", "g.exe", 60, 60, true, overlay);

        Assert.Contains("Different live overlay (Full vs Off)", TimedTestRules.CompareCautions(Record(OverlayLevel.Full), Record(OverlayLevel.Off)));
        Assert.Contains(TimedTestRules.CompareCaveats(Record(OverlayLevel.Simple), Record(OverlayLevel.Full)), c => c.Contains("simple and full"));
        Assert.Empty(TimedTestRules.CompareCautions(Record(OverlayLevel.Full), Record(OverlayLevel.Full)));
        Assert.Empty(TimedTestRules.CompareCautions(Record(null), Record(OverlayLevel.Full)));

        // recordings from before the levels: the timer switch says which it was
        Assert.Equal(OverlayLevel.Simple, new RecordingMeta { TimerShown = true }.ToTimedTestRecord().Overlay);
        Assert.Equal(OverlayLevel.Off, new RecordingMeta { TimerShown = false }.ToTimedTestRecord().Overlay);
        Assert.Null(new RecordingMeta().ToTimedTestRecord().Overlay);
        Assert.Equal(OverlayLevel.Full, new RecordingMeta { TimerShown = true, OverlayLevel = "full" }.ToTimedTestRecord().Overlay);
    }

    [Fact]
    public void TheOldTimerSwitchBecomesAnOverlayLevel()
    {
        Assert.Equal("Simple", AppSettings.Read("{}").Overlay);
        Assert.Equal("Off", AppSettings.Read("{\"ShowNoticeTimer\":false}").Overlay);
        var on = AppSettings.Read("{\"ShowNoticeTimer\":true,\"Overlay\":\"Full\"}");
        Assert.Equal("Full", on.Overlay);
        Assert.Null(on.ShowNoticeTimer);
        Assert.DoesNotContain("ShowNoticeTimer", System.Text.Json.JsonSerializer.Serialize(on));
        Assert.Equal(OverlayLevel.Simple, OverlayLevels.Parse("7"));
        Assert.Equal(OverlayLevel.Simple, OverlayLevels.Parse(null));
    }

    [Fact]
    public void TheFeedPicksTheGameOverABusierAppAndComparesWithItsOwnTest()
    {
        var csv = new CsvAccumulator("Application,ProcessID,SwapChainAddress,FrameTime,GPUBusy,CPUBusy");
        void Rows(string app, int pid, int n, double ms) { for (int i = 0; i < n; i++) csv.Add(FormattableString.Invariant($"{app},{pid},0x1,{ms},{ms},{ms}")); }
        Rows("video.exe", 1, 1000, 8);
        Rows("game.exe", 2, 600, 10);
        var games = new[] { new GameRecord { Id = "g:1", Name = "Game", Store = Store.Manual, InstallDir = "x", ExeNames = new() { "game.exe" } } };
        var previous = new[]
        {
            new PreviousRun("g:2", "other.exe", new Run().Add(30, 5).Frames),
            new PreviousRun("g:1", "game.exe", new Run().Add(30, 20).Frames),
        };

        var reading = new LiveFeed(Fake, 144, Task.FromResult<IReadOnlyList<PreviousRun>>(previous)).Read(csv, games);

        Assert.Equal(100, reading.Fps!.Value, 3);
        Assert.Equal(50, reading.AvgDiff);
    }

    [Fact]
    public void LoadsOnlyTheLastCompletedTestOfThatLengthForEachGame()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-ov-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var store = new RecordingStore(root);
            var at = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
            void Save(string id, int minutes, string game, int? seconds, bool? completed, double ms)
            {
                Synth.WriteCsv(store.CsvPath(id), new[] { new Synth.Segment(5, ms, ms) }, app: game + ".exe", pid: 7);
                store.Save(new RecordingMeta
                {
                    Id = id, CreatedUtc = at.AddMinutes(minutes), GameId = game, Process = game + ".exe", Pid = 7,
                    TestSeconds = seconds, TestCompleted = completed,
                });
            }
            Save("old", 1, "a", 60, true, 20);
            Save("last", 2, "a", 60, true, 10);
            Save("stopped", 3, "a", 60, false, 5);
            Save("short", 4, "a", 30, true, 5);
            Save("manual", 5, "a", null, null, 5);
            Save("b", 6, "b", 60, true, 8);

            var runs = PreviousRuns.Load(store, 60, _ => { });

            Assert.Equal(new[] { "b", "a" }, runs.Select(r => r.GameId));
            Assert.Equal(10, runs[1].Frames.Average(f => f.FrameMs), 0);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
