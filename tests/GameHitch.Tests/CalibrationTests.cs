using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Solver;

namespace GameHitch.Tests;

public class CalibrationTests
{
    private static readonly FakeTable Table = new();
    private static readonly DateTime Day = new(2027, 1, 1, 18, 0, 0, DateTimeKind.Utc);

    private static CalibrationRun Run(string id, Dictionary<string, string> settings, double frameMs, double gpuMs,
                                      LimiterKind kind = LimiterKind.Gpu, int minutes = 0) => new()
    {
        Test = new TimedTestRecord(id, Day.AddMinutes(minutes), "fake:1", "game.exe", 60, 60, true),
        Frames = Fakes.Figures(frameMs, gpuMs), Limiter = kind, Settings = FakeTable.Snapshot(settings),
        Gpu = "Test GPU", Cpu = "Test CPU", Driver = "1.0", Resolution = "2560x1440",
    };

    private static Dictionary<string, string> With(string key, string value)
    {
        var s = Table.Top();
        s[key] = value;
        return s;
    }

    private static (CalibrationRun High, CalibrationRun Low) GoodPair() =>
        (Run("a", Table.Top(), 20.4, 20), Run("b", With("Lighting", "1"), 16.7, 16.2, minutes: 5));

    [Fact]
    public void TwoTestsThatDifferInOneSettingMeasureItsStep()
    {
        var (high, low) = GoodPair();
        var m = Assert.Single(Calibration.Measure(new[] { low, high }, Table));
        Assert.Equal(("Lighting", CostPart.Graphics, 2.0, "a", "b"), (m.Key, m.Part, m.Steps, m.HigherId, m.LowerId));
        Assert.Equal(("3", "1"), (m.HigherRaw, m.LowerRaw));
        Assert.Equal(1 - Math.Sqrt(16.2 / 20), m.StepSaving, 4);

        // the other way round in time: raising a setting measures the same thing
        var raised = Assert.Single(Calibration.Measure(new[] { high with { Test = high.Test with { CreatedUtc = Day.AddHours(1) } }, low }, Table));
        Assert.Equal(m.StepSaving, raised.StepSaving);
        Assert.Equal("a", raised.HigherId);
    }

    [Fact]
    public void RunsWithTheSameOverlayLevelArePaired()
    {
        var (high, low) = GoodPair();
        CalibrationRun At(CalibrationRun r, OverlayLevel level) => r with { Test = r.Test with { Overlay = level } };
        Assert.Single(Calibration.Measure(new[] { At(high, OverlayLevel.Full), At(low, OverlayLevel.Full) }, Table));
        Assert.Empty(Calibration.Measure(new[] { At(high, OverlayLevel.Full), At(low, OverlayLevel.Off) }, Table));
    }

    [Fact]
    public void ANumericSettingIsMeasuredPerTenPoints()
    {
        var runs = new[] { Run("a", Table.Top(), 20, 20), Run("b", With("RenderScale", "70"), 14, 13.5, minutes: 5) };
        var m = Assert.Single(Calibration.Measure(runs, Table));
        Assert.Equal(3, m.Steps);
        Assert.Equal(1 - Math.Pow(13.5 / 20, 1.0 / 3), m.StepSaving, 4);
        // under a whole step the noise would be blown up
        Assert.Empty(Calibration.Measure(new[] { runs[0], Run("c", With("RenderScale", "95"), 19, 19, minutes: 5) }, Table));
    }

    [Fact]
    public void AKnownSettingThatLooksLikeACounterStillCounts()
    {
        var table = new FakeTable(FakeTable.Choice("ShadowCascadeCount", "Shadow cascades", Core.Settings.Tuning.Affects.Graphics,
            Core.Settings.Tuning.Rating.Low, 0.1));
        var runs = new[]
        {
            Run("a", new() { ["ShadowCascadeCount"] = "3" }, 20.4, 20),
            Run("b", new() { ["ShadowCascadeCount"] = "0" }, 16.7, 16.2, minutes: 5),
        };
        Assert.Single(Calibration.Measure(runs, table));
    }

    [Fact]
    public void ProcessorTimeNeedsTheProcessorToBeTheLimitInBoth()
    {
        var high = Run("a", Table.Top(), 20, 10, LimiterKind.Cpu);
        var low = Run("b", With("ViewDistance", "0"), 15, 10, LimiterKind.Cpu, 5);
        var m = Assert.Single(Calibration.Measure(new[] { high, low }, Table));
        Assert.Equal((CostPart.Processor, 3.0), (m.Part, m.Steps));
        Assert.Equal(1 - Math.Pow(0.75, 1.0 / 3), m.StepSaving, 4);
        Assert.Empty(Calibration.Measure(new[] { high, low with { Limiter = LimiterKind.Gpu } }, Table));
        // a graphics setting measured while the processor was the limit says nothing sure
        Assert.Empty(Calibration.Measure(new[] { high, Run("c", With("Lighting", "0"), 20, 8, LimiterKind.Cpu, 5) }, Table));
        // a setting that loads both is measured on the part that was the limit
        var shadows = Run("d", With("Shadows", "2"), 19, 10, LimiterKind.Cpu, 5);
        Assert.Equal(CostPart.Processor, Assert.Single(Calibration.Measure(new[] { high, shadows }, Table)).Part);
    }

    public static TheoryData<string, Func<CalibrationRun, CalibrationRun>> Spoilers => new()
    {
        { "manual recording", r => r with { Test = r.Test with { TestSeconds = null, TestCompleted = null } } },
        { "incomplete", r => r with { Test = r.Test with { TestCompleted = false } } },
        { "other overlay level", r => r with { Test = r.Test with { Overlay = OverlayLevel.Full } } },
        { "other length", r => r with { Test = r.Test with { TestSeconds = 30 } } },
        { "other game", r => r with { Test = r.Test with { GameId = "fake:2" } } },
        { "weeks apart", r => r with { Test = r.Test with { CreatedUtc = Day.AddDays(30) } } },
        { "other graphics card", r => r with { Gpu = "Another GPU" } },
        { "other processor", r => r with { Cpu = "Another CPU" } },
        { "other driver", r => r with { Driver = "2.0" } },
        { "other resolution", r => r with { Resolution = "1920x1080" } },
        { "frame capped", r => r with { Limiter = LimiterKind.Cap } },
        { "partly capped", r => r with { CappedShare = 0.4 } },
        { "unclear limit", r => r with { Limiter = LimiterKind.Mixed } },
        { "no settings", r => r with { Settings = null } },
        { "second setting changed", r => r with { Settings = FakeTable.Snapshot(new Dictionary<string, string>(With("Lighting", "1")) { ["Effects"] = "0" }) } },
        { "unknown setting changed too", r => r with { Settings = FakeTable.Snapshot(new Dictionary<string, string>(With("Lighting", "1")) { ["Mystery"] = "0" }) } },
        { "saved other values on exit", r => r with { LaterSettings = FakeTable.Snapshot(Table.Top()) } },
        { "settings cut short", r => r with { Settings = Cut(r.Settings!) } },
    };

    private static GameSettingsSnapshot Cut(GameSettingsSnapshot s)
    {
        s.Files[0].Truncated = true;
        return s;
    }

    [Theory]
    [MemberData(nameof(Spoilers))]
    public void APairThatIsNotComparableMeasuresNothing(string why, Func<CalibrationRun, CalibrationRun> spoil)
    {
        var (high, low) = GoodPair();
        Assert.True(Calibration.Measure(new[] { high, spoil(low) }, Table).Count == 0, why);
    }

    [Fact]
    public void UnknownSettingsCountersAndImplausibleResultsAreHandled()
    {
        var a = Table.Top(); a["LaunchCount"] = "4"; a["Mystery"] = "1";
        var b = new Dictionary<string, string>(a) { ["Lighting"] = "1", ["LaunchCount"] = "5" };
        var high = Run("a", a, 20.4, 20);
        Assert.Single(Calibration.Measure(new[] { high, Run("b", b, 16.7, 16.2, minutes: 5) }, Table));          // a counter is not a change
        var onlyUnknown = new Dictionary<string, string>(a) { ["Mystery"] = "2" };
        Assert.Empty(Calibration.Measure(new[] { high, Run("c", onlyUnknown, 16.7, 16.2, minutes: 5) }, Table)); // not in the table
        Assert.Empty(Calibration.Measure(new[] { high, Run("d", b, 24, 23.5, minutes: 5) }, Table));             // lower, yet far slower: the play differed
        var none = Assert.Single(Calibration.Measure(new[] { high, Run("e", b, 20.8, 20.4, minutes: 5) }, Table));
        Assert.Equal(0, none.StepSaving);                                                                        // within noise: no saving seen
    }

    [Fact]
    public void TheMedianOfThePairsIsUsedOnlyForTheSamePc()
    {
        var runs = new[]
        {
            Run("a", Table.Top(), 20.4, 20), Run("b", With("Lighting", "1"), 16.7, 16.2, minutes: 1),
            Run("c", With("Lighting", "1"), 17.2, 16.8, minutes: 2), Run("d", With("Lighting", "1"), 14, 13, minutes: 3),
        };
        var file = CalibrationFile.Empty("fake:1").With(runs, Calibration.Measure(runs, Table));
        Assert.Equal(3, file.Measurements.Count);
        var s = Assert.Single(file.Savings("Test GPU", "Test CPU"));
        Assert.Equal((3, CostPart.Graphics), (s.Pairs, s.Part));
        Assert.Equal(1 - Math.Sqrt(16.2 / 20), s.StepSaving, 4);
        Assert.Empty(file.Savings("Another GPU", "Test CPU"));

        // later knowledge that a run's settings were wrong takes its measurement back
        var revised = runs.Select(r => r.Test.Id == "d" ? r with { LaterSettings = FakeTable.Snapshot(Table.Top()) } : r).ToList();
        var after = file.With(revised, Calibration.Measure(revised, Table));
        Assert.Equal(2, after.Measurements.Count);
        // runs that are gone keep what they measured
        Assert.Equal(2, after.With(Array.Empty<CalibrationRun>(), Array.Empty<CalibrationMeasurement>()).Measurements.Count);
    }

    [Fact]
    public void TheStoreKeepsOneFilePerGameAndLeavesWhatItCannotRead()
    {
        var folder = Path.Combine(Path.GetTempPath(), "gb-calibration-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new CalibrationStore(folder);
            Assert.Empty(store.Load("fake:1").Measurements);
            Assert.False(Directory.Exists(folder));

            var (high, low) = GoodPair();
            var other = Run("z", Table.Top(), 20, 20) with { Test = high.Test with { Id = "z", GameId = "fake:2" } };
            var saved = store.Update("fake:1", new[] { high, low, other }, Table);
            Assert.Single(saved.Measurements);
            var path = store.PathFor("fake:1");
            var json = File.ReadAllText(path);
            Assert.Contains("\"schemaVersion\": 1", json);
            Assert.Contains("\"part\": \"graphics\"", json);
            Assert.Equal(saved.Measurements, new CalibrationStore(folder).Load("fake:1").Measurements);
            Assert.NotEqual(path, store.PathFor("fake_1"));
            Assert.Equal(folder, Path.GetDirectoryName(store.PathFor(@"process:..\..\evil.exe")));
            Assert.Equal("process:game.exe", CalibrationFile.KeyFor("", "Game.exe"));

            File.WriteAllText(path, "{\"schemaVersion\": 2}");
            Assert.Empty(store.Load("fake:1").Measurements);
            Assert.False(store.Save(saved));
            Assert.Equal("{\"schemaVersion\": 2}", File.ReadAllText(path));
            File.WriteAllText(path, "{\"schemaVersion\": 1, \"gameKey\": \"fake:1\", \"measurements\": [null]}");
            Assert.Empty(store.Load("fake:1").Measurements);

            store.Delete("fake:1");
            Assert.False(File.Exists(path));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}
