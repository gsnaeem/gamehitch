using System.Diagnostics;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;
using GameHitch.Core.Summary;

namespace GameHitch.Tests;

public class TargetPlannerTests
{
    private static readonly FakeTable Table = new();

    private static double Product(TargetPlan p, Func<PlannedChange, double> saving) => p.Changes.Aggregate(1.0, (left, c) => left * (1 - saving(c)));

    [Fact]
    public void ATargetTheAverageReachesIsAlreadyMet()
    {
        var p = TargetPlanner.Plan(Fakes.Request(Table, 60, 1000.0 / 59.5, 16, LimiterKind.Gpu));
        Assert.Equal(TargetStatus.AlreadyMet, p.Status);
        Assert.Empty(p.Changes);
        Assert.Contains("little to spare", Assert.Single(p.Notes));
        Assert.Equal(1000.0 / 60 * 0.95, p.BudgetMs, 6);
        Assert.Empty(TargetPlanner.Plan(Fakes.Request(Table, 60, 10, 9, LimiterKind.Gpu)).Notes);
        // met needs no limiter at all
        Assert.Equal(TargetStatus.AlreadyMet, TargetPlanner.Plan(Fakes.Request(Table, 60, 10, null, LimiterKind.Unknown)).Status);
    }

    [Fact]
    public void AFrameCapBlocksAHigherTargetAndNothingIsListed()
    {
        var r = Fakes.Request(Table, 144, 1000.0 / 60, 8, LimiterKind.Cap) with { Limiter = Fakes.Limiter(LimiterKind.Cap, capFps: 60) };
        var p = TargetPlanner.Plan(r);
        Assert.Equal(TargetStatus.BlockedByCap, p.Status);
        Assert.Empty(p.Changes);
        Assert.Null(p.Estimate);
        Assert.Contains("60 FPS", p.Headline);

        var atRefresh = TargetPlanner.Plan(r with { TargetFps = 240, Limiter = Fakes.Limiter(LimiterKind.Cap, capFps: 165) });
        Assert.Contains(atRefresh.Notes, n => n.Contains("165"));

        // a cap that would allow the target, with an average that still fell short: no claim either way
        var short_ = TargetPlanner.Plan(r with { TargetFps = 60, Frames = Fakes.Figures(1000.0 / 52, 8) });
        Assert.Equal((TargetStatus.CannotTell, CannotTellReason.CapAllowsTarget), (short_.Status, short_.Reason));
    }

    [Theory]
    [InlineData(LimiterKind.Mixed, 20.0, CannotTellReason.UnclearLimiter)]
    [InlineData(LimiterKind.Unknown, 20.0, CannotTellReason.UnclearLimiter)]
    [InlineData(LimiterKind.Unknown, null, CannotTellReason.NoGraphicsData)]
    [InlineData(LimiterKind.Gpu, null, CannotTellReason.NoGraphicsData)]
    public void AnUnclearLimitIsNotGuessed(LimiterKind kind, double? gpu, CannotTellReason reason)
    {
        var p = TargetPlanner.Plan(Fakes.Request(Table, 120, 20, gpu, kind));
        Assert.Equal((TargetStatus.CannotTell, reason), (p.Status, p.Reason));
        Assert.Empty(p.Changes);
        Assert.Null(p.Estimate);
    }

    [Fact]
    public void TooLittleDataAndABadTargetAreRejected()
    {
        var r = Fakes.Request(Table, 120, 20, 19, LimiterKind.Gpu);
        var p = TargetPlanner.Plan(r with { Frames = new FrameFigures(150, 3, 20, 19) });
        Assert.Equal(CannotTellReason.TooLittleData, p.Reason);
        Assert.Equal(CannotTellReason.TooLittleData, TargetPlanner.Plan(r with { Frames = FrameFigures.From(new List<FrameRow>()) }).Reason);
        foreach (var bad in new[] { 0, -60, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => TargetPlanner.Plan(r with { TargetFps = bad }));
    }

    [Fact]
    public void AGraphicsPlanCutsGraphicsTimeToTheBudgetAndOnlyUsesSettingsThatEaseIt()
    {
        var p = TargetPlanner.Plan(Fakes.Request(Table, 60, 22, 21.5, LimiterKind.Gpu));
        Assert.Equal(TargetStatus.Reachable, p.Status);
        Assert.True(p.ProcessorHeadroomUnknown);
        Assert.Null(p.NeededProcessorCut);
        Assert.Equal(1 - 1000.0 / 60 * 0.95 / 21.5, p.NeededGraphicsCut!.Value, 6);
        Assert.True(21.5 * Product(p, c => c.GraphicsSaving) <= p.BudgetMs + 1e-9);
        Assert.DoesNotContain(p.Changes, c => c.Key is "ViewDistance" or "Crowds" or "Textures");
        Assert.True(p.Estimate!.Fps >= 60);
        Assert.True(p.Estimate.FpsLow < p.Estimate.Fps && p.Estimate.Fps < p.Estimate.FpsHigh);
        Assert.Contains(p.Notes, n => n.Contains("Processor headroom is unknown"));
        Assert.EndsWith("if the processor keeps up.", p.Headline);
        Assert.All(p.Changes, c => Assert.Equal((0, "made up for tests"), (c.MeasuredPairs, c.Source)));
    }

    [Fact]
    public void AGraphicsPlanAlsoBringsTheWholeFrameInsideTheTarget()
    {
        // 91 % busy: graphics time is already inside the budget, the frame is not inside the target
        var p = TargetPlanner.Plan(Fakes.Request(Table, 62.5, 16.5, 15.0, LimiterKind.Gpu));
        Assert.Equal(TargetStatus.Reachable, p.Status);
        Assert.NotEmpty(p.Changes);
        Assert.True(p.Estimate!.Fps >= 62.5);
    }

    [Fact]
    public void AProcessorPlanCutsFrameTimeAndChecksTheGraphicsCardFitsToo()
    {
        // 25 ms frames, graphics 19 ms: a 60 FPS budget of 15.8 ms needs both cut
        var p = TargetPlanner.Plan(Fakes.Request(Table, 60, 25, 19, LimiterKind.Cpu));
        Assert.Equal(TargetStatus.Reachable, p.Status);
        Assert.False(p.ProcessorHeadroomUnknown);
        Assert.True(25 * Product(p, c => c.ProcessorSaving) <= p.BudgetMs + 1e-9);
        Assert.True(19 * Product(p, c => c.GraphicsSaving) <= p.BudgetMs + 1e-9);
        Assert.True(p.Estimate!.Fps >= 60);
        Assert.Contains(p.Changes, c => c.ProcessorSaving > 0 && c.GraphicsSaving == 0);

        // with the graphics card well inside the budget, no graphics-only setting is touched
        var cpuOnly = TargetPlanner.Plan(Fakes.Request(Table, 60, 20, 8, LimiterKind.Cpu));
        Assert.All(cpuOnly.Changes, c => Assert.True(c.ProcessorSaving > 0));
    }

    [Fact]
    public void OutOfReachShowsTheBestTheSettingsCanDo()
    {
        var gpu = TargetPlanner.Plan(Fakes.Request(Table, 500, 30, 29, LimiterKind.Gpu));
        Assert.Equal(TargetStatus.OutOfReach, gpu.Status);
        Assert.True(gpu.Estimate!.Fps < 500);
        // the best that is claimed is the cap on all savings together, and nothing is lowered beyond what that takes
        Assert.Equal(1000.0 / 30 / (1 - TargetPlanner.MaxTotalSaving), gpu.Estimate.Fps, 6);
        Assert.All(gpu.Changes, c => Assert.True(c.GraphicsSaving > 0));
        Assert.Contains("Out of reach", gpu.Headline);

        // processor limit that settings can only partly ease: graphics settings are not lowered further than that needs
        var cpu = TargetPlanner.Plan(Fakes.Request(Table, 240, 30, 16, LimiterKind.Cpu));
        Assert.Equal(TargetStatus.OutOfReach, cpu.Status);
        Assert.Equal(1000 / (30 * Math.Max(Product(cpu, c => c.ProcessorSaving), 1 - TargetPlanner.MaxTotalSaving)), cpu.Estimate!.Fps, 6);
        Assert.DoesNotContain(cpu.Changes, c => c.Key is "RenderScale" or "Lighting" or "Reflections" or "Effects" or "AntiAliasing");
    }

    [Fact]
    public void SettingsAlreadyAtTheirLowestAreOutOfReachWithNoChange()
    {
        var lowest = Table.Entries.ToDictionary(e => e.Key, e => e.Values.Count > 0 ? "0" : "50");
        var p = TargetPlanner.Plan(Fakes.Request(Table, 120, 20, 19.5, LimiterKind.Gpu, lowest));
        Assert.Equal(TargetStatus.OutOfReach, p.Status);
        Assert.Empty(p.Changes);
        Assert.Equal(50, p.Estimate!.Fps, 6);
    }

    [Fact]
    public void WithoutAnyKnownSettingItCannotTell()
    {
        var r = Fakes.Request(Table, 120, 20, 19.5, LimiterKind.Gpu, new() { ["Mystery"] = "3" });
        var p = TargetPlanner.Plan(r);
        Assert.Equal((TargetStatus.CannotTell, CannotTellReason.NoKnownSettings), (p.Status, p.Reason));
        Assert.NotNull(p.NeededGraphicsCut);
        Assert.Equal(CannotTellReason.NoKnownSettings, TargetPlanner.Plan(r with { Settings = null }).Reason);
    }

    [Fact]
    public void AValueTheTableDoesNotListIsLeftAloneAndNamed()
    {
        var settings = Table.Top();
        settings["Lighting"] = "9";
        settings["RenderScale"] = "0";           // some games write 0 for "automatic"
        var p = TargetPlanner.Plan(Fakes.Request(Table, 60, 22, 21, LimiterKind.Gpu, settings));
        Assert.Equal(new[] { "Global illumination", "Render scale" }, p.NotUnderstood);
        Assert.DoesNotContain(p.Changes, c => c.Key is "Lighting" or "RenderScale");
        Assert.Contains(p.Notes, n => n.Contains("Global illumination"));
    }

    [Theory]
    [InlineData("100", "90", 50, 100, "90%")]
    [InlineData("100.000000", "90.000000", 50, 100, "90%")]
    [InlineData("100.0f", "90.0f", 50, 100, "90%")]
    [InlineData("85", "75", 50, 100, "75%")]
    [InlineData("1.000000", "0.900000", 0.5, 1, "90%")]
    [InlineData("1", "0.9000", 0.5, 1, "90%")]
    public void ANumberIsWrittenTheWayTheFileWritesIt(string now, string next, double min, double max, string label)
    {
        var table = new FakeTable(FakeTable.Number("RenderScale", "Render scale", Affects.Graphics, Rating.High, 0.15, min, max));
        var p = TargetPlanner.Plan(Fakes.Request(table, 60, 18, 17.9, LimiterKind.Gpu, new() { ["RenderScale"] = now }));
        var c = Assert.Single(p.Changes);
        Assert.Equal((now, next, label, 1.0), (c.FromRaw, c.ToRaw, c.ToLabel, Math.Round(c.Steps, 4)));
        Assert.Equal(0.15, c.GraphicsSaving, 6);
    }

    [Fact]
    public void AShortLastStepSavesOnlyItsShare()
    {
        var table = new FakeTable(FakeTable.Number("RenderScale", "Render scale", Affects.Graphics, Rating.High, 0.2, 50, 100));
        var p = TargetPlanner.Plan(Fakes.Request(table, 120, 20, 19.5, LimiterKind.Gpu, new() { ["RenderScale"] = "55" }));
        var c = Assert.Single(p.Changes);
        Assert.Equal(("50", 0.5), (c.ToRaw, c.Steps));
        Assert.Equal(1 - Math.Sqrt(0.8), c.GraphicsSaving, 9);
    }

    [Fact]
    public void ASettingHeldByTwoFilesIsCountedOnceFromTheMainOne()
    {
        var table = new FakeTable(FakeTable.Choice("Shadows", "Shadows", Affects.Graphics, Rating.Low, 0.2));
        var snapshot = FakeTable.Snapshot(new Dictionary<string, string> { ["Shadows"] = "3" });
        var second = FakeTable.Snapshot(new Dictionary<string, string> { ["Shadows"] = "1" }, "{Documents}/Fake/old.ini").Files[0];
        second.Rank = 1;
        snapshot.Files.Insert(0, second);
        var p = TargetPlanner.Plan(Fakes.Request(table, 200, 20, 19.5, LimiterKind.Gpu) with { Settings = snapshot });
        var c = Assert.Single(p.Changes);
        Assert.Equal((FakeTable.File, "Ultra", "Low", 3.0), (c.File, c.FromLabel, c.ToLabel, c.Steps));
        Assert.Equal(1 - 0.8 * 0.8 * 0.8, c.GraphicsSaving, 9);
    }

    [Fact]
    public void SettingsSavedDifferentlyAfterTheRunAreFlagged()
    {
        var later = Table.Top();
        later["Lighting"] = "1";
        var r = Fakes.Request(Table, 60, 22, 21, LimiterKind.Gpu);
        Assert.False(TargetPlanner.Plan(r with { LaterSettings = FakeTable.Snapshot(Table.Top()) }).SettingsMayBeStale);
        var p = TargetPlanner.Plan(r with { LaterSettings = FakeTable.Snapshot(later) });
        Assert.True(p.SettingsMayBeStale);
        Assert.Contains(p.Notes, n => n.Contains("out of date"));
    }

    [Fact]
    public void AMeasuredSavingIsBlendedWithTheTableUntilThreePairs()
    {
        var table = new FakeTable(FakeTable.Choice("A", "First", Affects.Graphics, Rating.Low, 0.2),
            FakeTable.Choice("B", "Second", Affects.Graphics, Rating.Medium, 0.2));
        var r = Fakes.Request(table, 60, 18, 17.9, LimiterKind.Gpu);
        Assert.Equal("A", Assert.Single(TargetPlanner.Plan(r).Changes).Key);
        var p = TargetPlanner.Plan(r with { Measured = new[] { new MeasuredSaving(FakeTable.Engine, "graphics", "a", CostPart.Graphics, 0.0, 3) } });
        Assert.Equal("B", Assert.Single(p.Changes).Key);

        // one or two pairs: half the table's 0.2 and half the measurement
        foreach (var pairs in new[] { 1, 2 })
        {
            var blended = TargetPlanner.Plan(r with { Measured = new[] { new MeasuredSaving(FakeTable.Engine, "Graphics", "A", CostPart.Graphics, 0.3, pairs) } });
            Assert.Equal((0.25, pairs), (Math.Round(Assert.Single(blended.Changes).GraphicsSaving, 9), blended.Changes[0].MeasuredPairs));
        }

        var strong = TargetPlanner.Plan(r with { Measured = new[] { new MeasuredSaving(FakeTable.Engine, "Graphics", "A", CostPart.Graphics, 0.3, 3) } });
        var c = Assert.Single(strong.Changes);
        Assert.Equal((0.3, 3), (Math.Round(c.GraphicsSaving, 9), c.MeasuredPairs));
    }

    [Fact]
    public void TheRangeNarrowsOnlyAfterThreeMeasuringPairs()
    {
        var table = new FakeTable(FakeTable.Choice("A", "First", Affects.Graphics, Rating.Low, 0.2));
        var r = Fakes.Request(table, 60, 18, 17.9, LimiterKind.Gpu);
        double Spread(int pairs)
        {
            var e = TargetPlanner.Plan(r with { Measured = pairs == 0 ? Array.Empty<MeasuredSaving>()
                : new[] { new MeasuredSaving(FakeTable.Engine, "Graphics", "A", CostPart.Graphics, 0.2, pairs) } }).Estimate!;
            return e.FpsHigh - e.FpsLow;
        }
        Assert.Equal(Spread(0), Spread(1), 6);
        Assert.Equal(Spread(0), Spread(2), 6);
        Assert.True(Spread(3) < 0.6 * Spread(0));
    }

    [Fact]
    public void ALimitInTheSettingsAndAScreenBelowTheTargetAreSaid()
    {
        var p = TargetPlanner.Plan(Fakes.Request(Table, 200, 25, 24.5, LimiterKind.Gpu) with { SettingsFrameLimitFps = 60 });
        Assert.Contains(p.Notes, n => n.Contains("frame limit of 60"));
        Assert.Contains(p.Notes, n => n.Contains("at most 165"));
    }

    [Theory]
    [InlineData(LimiterKind.Gpu)]
    [InlineData(LimiterKind.Cpu)]
    public void TheSetTakenHasTheLeastVisualCostOfAllThatReach(LimiterKind kind)
    {
        var rng = new Random(kind == LimiterKind.Gpu ? 5 : 6);
        int reachable = 0;
        for (int trial = 0; trial < 300; trial++)
        {
            var entries = Enumerable.Range(0, 5).Select(i => FakeTable.Choice("S" + i, "Setting " + i,
                (rng.Next(3)) switch { 0 => Affects.Graphics, 1 => Affects.Processor, _ => Affects.Graphics | Affects.Processor },
                (Rating)(1 + rng.Next(3)), 0.02 + 0.18 * rng.NextDouble())).ToArray();
            var table = new FakeTable(entries);
            double frame = 20, gpu = kind == LimiterKind.Gpu ? 19.5 : 10 + 8 * rng.NextDouble();
            double target = 1000 / frame * (1.05 + 0.6 * rng.NextDouble());
            var p = TargetPlanner.Plan(Fakes.Request(table, target, frame, gpu, kind));
            double budget = p.BudgetMs;

            // every combination of steps down
            long? best = null;
            for (int code = 0; code < 1 << 10; code++)
            {
                double c = frame, g = gpu; long cost = 0;
                for (int i = 0; i < 5; i++)
                {
                    int k = (code >> (2 * i)) & 3;
                    if (entries[i].Affects.HasFlag(Affects.Processor)) c *= Math.Pow(1 - entries[i].StepSaving, k);
                    if (entries[i].Affects.HasFlag(Affects.Graphics)) g *= Math.Pow(1 - entries[i].StepSaving, k);
                    cost += Cost(entries[i].VisualCost, k);
                }
                bool fits = kind == LimiterKind.Cpu ? c <= budget && g <= budget
                    : g <= budget && frame * (g / gpu) <= 1000 / target;
                if (fits && (best is null || cost < best)) best = cost;
            }

            Assert.Equal(best is null ? TargetStatus.OutOfReach : TargetStatus.Reachable, p.Status);
            if (best is null) continue;
            reachable++;
            Assert.Equal(best, p.Changes.Sum(c => Cost(c.VisualCost, (int)c.Steps)));
        }
        Assert.InRange(reachable, 60, 299);

        static long Cost(Rating r, int k) => k == 0 ? 0 : 100L * (r switch { Rating.Low => 1, Rating.Medium => 3, _ => 8 }) * k * (k + 3) + 1;
    }

    [Fact]
    public void AVeryLongTableIsStillQuick()
    {
        var rng = new Random(3);
        var entries = Enumerable.Range(0, 60).Select(i => FakeTable.Choice("S" + i, "Setting " + i,
            i % 3 == 0 ? Affects.Processor : i % 3 == 1 ? Affects.Graphics : Affects.Graphics | Affects.Processor,
            (Rating)(1 + rng.Next(3)), 0.005 + 0.03 * rng.NextDouble(), values: 6)).ToArray();
        var table = new FakeTable(entries);
        var clock = Stopwatch.StartNew();
        var p = TargetPlanner.Plan(Fakes.Request(table, 100, 20, 19, LimiterKind.Cpu));
        Assert.True(clock.Elapsed.TotalSeconds < 10, $"took {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(TargetStatus.Reachable, p.Status);
        Assert.True(p.Estimate!.Fps >= 100);

        // the most all of them can do is still found reachable, and a step beyond it still lists what to lower
        var most = TargetPlanner.Plan(Fakes.Request(table, 1e6, 20, 19, LimiterKind.Cpu));
        Assert.Equal(TargetStatus.OutOfReach, most.Status);
        Assert.NotEmpty(most.Changes);
        var nearly = TargetPlanner.Plan(Fakes.Request(table, most.Estimate!.Fps * 0.949, 20, 19, LimiterKind.Cpu));
        Assert.Equal(TargetStatus.Reachable, nearly.Status);
    }

    [Fact]
    public void FiguresFromRowsAndFromTheSummaryAgree()
    {
        var rng = new Random(2);
        var rows = new List<FrameRow>();
        for (double t = 0; t < 60;)
        {
            double ms = 20 * (0.9 + 0.2 * rng.NextDouble());
            t += ms / 1000;
            rows.Add(new FrameRow(t, ms, ms * 0.96, ms * 0.5, 0));
        }
        var a = RecordingAnalyzer.Analyze(rows, new[] { "unknown" }, 165, OptimizeMode.Balanced);
        var s = RecordingSummary.Build(new SummaryContext { Id = "r", StartedUtc = new DateTime(2027, 1, 1), Process = "game.exe" }, a);
        var fromRows = FrameFigures.From(a.Frames);
        var fromSummary = FrameFigures.From(s);
        Assert.Equal(fromRows.MeanMs, fromSummary.MeanMs, 0.05);
        Assert.Equal(fromRows.GpuMs!.Value, fromSummary.GpuMs!.Value, 0.05);
        Assert.Equal(fromRows.Seconds, fromSummary.Seconds, 0.5);
        Assert.InRange(fromRows.AverageFps, 49, 51);
        Assert.Null(FrameFigures.From(rows.Select(r => r with { GpuBusyMs = 0 }).ToList()).GpuMs);
    }
}
