using System.Globalization;
using System.Text;
using System.Text.Json;
using GameBench.Core;
using GameBench.Core.Analysis;
using GameBench.Core.Solver;
using GameBench.Core.Summary;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

public class DiagnosisTests
{
    private static readonly string[] Modes = { "unknown", "Hardware: Independent Flip", "Composed: Flip" };

    /// <summary>Frames of <paramref name="ms"/> ± jitter with the GPU busy for a given share; CPU busy is 95 % as in real data.</summary>
    private static List<FrameRow> Play(double seconds, double ms = 8, double gpu = 0.97, double jitter = 0.15, int sync = 0,
                                       byte mode = 1, List<FrameRow>? after = null, int seed = 1)
    {
        var list = after ?? new List<FrameRow>();
        var rng = new Random(seed + list.Count);
        double t = list.Count == 0 ? 0 : list[^1].TimeSec, end = t + seconds;
        while (t < end)
        {
            double f = ms * (1 + (rng.NextDouble() - 0.5) * 2 * jitter);
            t += f / 1000;
            list.Add(new FrameRow(t, f, f * gpu, f * 0.95, sync, mode, 0, (float)(f * Math.Max(0, 1 - gpu))));
        }
        return list;
    }

    private static List<FrameRow> Long(List<FrameRow> list, double ms, byte mode = 1)
    {
        list.Add(new FrameRow(list[^1].TimeSec + ms / 1000, ms, 1, ms * 0.99, 0, mode, 0, 0));
        return list;
    }

    private static RecordingAnalysis Analyze(List<FrameRow> f, double from = 0, double to = double.PositiveInfinity) =>
        RecordingAnalyzer.Analyze(f, Modes, 165, OptimizeMode.Balanced, from, to);

    // ---- limiter -------------------------------------------------------------------------------------------------
    [Theory]
    [InlineData(0.965, LimiterKind.Gpu, Confidence.High)]
    [InlineData(0.93, LimiterKind.Gpu, Confidence.Medium)]
    [InlineData(0.86, LimiterKind.Cpu, Confidence.Low)]
    [InlineData(0.80, LimiterKind.Cpu, Confidence.Medium)]
    [InlineData(0.50, LimiterKind.Cpu, Confidence.High)]
    public void LimiterFollowsGpuBusyNotCpuBusy(double gpu, LimiterKind kind, Confidence confidence)
    {
        var l = Analyze(Play(60, gpu: gpu)).Limiter;
        Assert.Equal((kind, confidence), (l.Verdict, l.Confidence));
        Assert.Equal(gpu, l.GpuBusy!.Value, 3);
        Assert.Equal(1 - gpu, l.GpuWait!.Value, 3);
        Assert.Equal(0.95, l.CpuBusy, 3);
    }

    [Fact]
    public void ALimitThatMovesIsCalledMixedAndStillGetsAdvice()
    {
        var f = Play(30, gpu: 0.98);
        var a = Analyze(Play(30, gpu: 0.70, after: f));
        Assert.Equal(LimiterKind.Mixed, a.Limiter.Verdict);
        Assert.Equal(Diagnosis.Balanced, a.Summary.Diagnosis);
        Assert.Contains(RecordingInsights.AdviceFor(a.Limiter), a.Insights);
    }

    [Theory]
    [InlineData(LimiterKind.Gpu)] [InlineData(LimiterKind.Cpu)] [InlineData(LimiterKind.Cap)]
    [InlineData(LimiterKind.Mixed)] [InlineData(LimiterKind.Unknown)]
    public void EveryVerdictHasAdvice(LimiterKind kind)
    {
        var l = new LimiterResult(kind, Confidence.Low, 0.8, 0.2, 0.95, new(0, 1, 0, 0), false, null);
        Assert.NotEmpty(RecordingInsights.AdviceFor(l));
        Assert.NotEmpty(RecordingInsights.LimiterText(l));
    }

    [Theory]
    [InlineData(1000.0 / 60, 1)]     // V-Sync
    [InlineData(1000.0 / 165, 1)]    // V-Sync at the refresh rate
    [InlineData(1000.0 / 120, 0)]    // in-game limiter
    [InlineData(1000.0 / 117, 0)]    // custom limiter value
    public void ACappedGameIsNeverCalledCpuLimited(double ms, int sync)
    {
        var a = Analyze(Play(60, ms: ms, gpu: 0.5, jitter: 0.005, sync: sync));
        Assert.Equal(LimiterKind.Cap, a.Limiter.Verdict);
        Assert.Equal(Diagnosis.Capped, a.Summary.Diagnosis);
        Assert.Equal(1000 / ms, a.Limiter.CapFps!.Value, 0);
        Assert.Contains(a.Insights, i => i.StartsWith("Actual:") && i.Contains("Potential"));
        Assert.DoesNotContain(a.Insights, i => i.Contains("CPU-bound") || i.Contains("judder"));
    }

    [Fact]
    public void VsyncWithAnUnpinnedFrameRateIsNotACap()
    {
        var a = Analyze(Play(60, ms: 9, gpu: 0.6, sync: 1));
        Assert.Equal(LimiterKind.Cpu, a.Limiter.Verdict);
        Assert.DoesNotContain(a.Insights, i => i.Contains("judder"));
    }

    [Fact]
    public void WithoutGpuDataTheLimiterIsUnknown()
    {
        var a = Analyze(Play(60).Select(f => f with { GpuBusyMs = 0, GpuWaitMs = -1 }).ToList());
        Assert.Equal((LimiterKind.Unknown, Confidence.Low), (a.Limiter.Verdict, a.Limiter.Confidence));
        Assert.Null(a.Limiter.GpuBusy);
        var s = RecordingSummary.Build(Context, a);
        Assert.Null(s.Limiter.GpuBusyPct);
        Assert.Contains(s.Missing, m => m.StartsWith("GPU Busy"));
    }

    [Fact]
    public void ParserReadsGpuWaitAndMarksItUnknownWhenAbsent()
    {
        var with = PresentMonCsv.ParseLines(new[] { "Application,ProcessID,FrameTime,GPUBusy,GPUWait", "g.exe,1,10,8,2" });
        Assert.Equal(2f, with.Frames[0].GpuWaitMs);
        var without = PresentMonCsv.ParseLines(new[] { "Application,ProcessID,FrameTime,GPUBusy", "g.exe,1,10,8" });
        Assert.Equal(-1f, without.Frames[0].GpuWaitMs);
    }

    // ---- hitches -------------------------------------------------------------------------------------------------
    [Fact]
    public void AllHitchesAreCountedNotJustTheTwelveListed()
    {
        var f = Play(5);
        for (int i = 0; i < 40; i++) { Long(f, 40); Play(3, after: f); }
        var a = Analyze(f);
        Assert.Equal(40, a.Hitches.Count);
        Assert.Equal(12, a.Spikes.Length);
        Assert.Equal(40 / (a.AnalysedSec / 60), a.Hitches.PerMin, 6);
        Assert.InRange(a.Hitches.MsLost, 40 * 31, 40 * 33);
        Assert.Empty(a.Excluded.Ranges);                                       // ordinary hitches are never excluded
        Assert.Contains(a.Insights, i => i.StartsWith("40 hitch"));
    }

    [Fact]
    public void HitchLabelsReportMeasurementsNotCauses()
    {
        Assert.Equal("GPU idle, long CPU frame", Hitches.Label(new FrameRow(0, 40, 4, 39, 0)));
        var f = Play(5);
        var a = Analyze(Play(5, after: Long(f, 60)));
        Assert.DoesNotContain(a.Insights.Concat(a.Spikes.Select(s => s.Cause)),
            i => i.Contains("garbage", StringComparison.OrdinalIgnoreCase) || i.Contains("shader", StringComparison.OrdinalIgnoreCase));
    }

    // ---- exclusions ----------------------------------------------------------------------------------------------
    [Fact]
    public void StartupStallsAreExcludedByDefaultButNotAfterATrim()
    {
        var f = Play(3, mode: 2);
        Long(f, 1600, mode: 2);
        Play(120, after: f);
        var a = Analyze(f);
        var x = Assert.Single(a.Excluded.Ranges);
        Assert.Equal(0, x.From);
        Assert.InRange(x.To, 4.6, 7);
        Assert.StartsWith("startup", x.Reason);
        Assert.Equal(0, a.Hitches.Count);
        Assert.Contains(a.Insights, i => i.StartsWith("Excluded from the analysis"));
        var trimmed = Analyze(f, from: 2);
        Assert.Empty(trimmed.Excluded.Ranges);
        Assert.Equal(1, trimmed.Hitches.Count);
    }

    [Fact]
    public void ALoneLongFrameWellIntoTheRecordingIsNotStartup()
    {
        var f = Play(25);
        Long(f, 400);
        var a = Analyze(Play(100, after: f));
        Assert.Empty(a.Excluded.Ranges);
        Assert.Equal(1, a.Hitches.Count);
    }

    [Fact]
    public void FocusLossMidRecordingIsExcluded()
    {
        var f = Play(100);
        Play(10, ms: 30, after: f, mode: 2);
        var a = Analyze(Play(100, after: f));
        var x = Assert.Single(a.Excluded.Ranges);
        Assert.InRange(x.From, 98, 100);
        Assert.InRange(x.To, 110, 112);
        Assert.StartsWith("focus lost", x.Reason);
        Assert.InRange(a.Summary.AvgFps, 120, 130);
    }

    [Fact]
    public void LoadingStallsAreExcludedButASingleFreezeStays()
    {
        var f = Play(100);
        Long(f, 1600);
        Play(100, after: f);
        Assert.Empty(Analyze(f).Excluded.Ranges);
        for (int i = 0; i < 4; i++) { Long(f, 700); Play(0.5, after: f); }
        Play(100, after: f);
        var a = Analyze(f);
        Assert.Equal("loading stall", Assert.Single(a.Excluded.Ranges).Reason);
        Assert.Equal(1, a.Hitches.Count);
    }

    [Fact]
    public void AWindowedGameIsNotTreatedAsFocusLoss() => Assert.Empty(Analyze(Play(60, mode: 2)).Excluded.Ranges);

    [Fact]
    public void NothingIsExcludedWhenItWouldDropTooMuch()
    {
        var g = Play(75);
        var b = Analyze(Play(28, after: g, mode: 2));
        Assert.Empty(b.Excluded.Ranges);
        Assert.StartsWith("Nothing was excluded", b.Excluded.Note);
        Assert.Contains(b.Excluded.Note, b.Insights);
    }

    [Fact]
    public void EmptyAndVeryShortRecordingsAreErrorsOrPlainResults()
    {
        Assert.Throws<InvalidOperationException>(() => Analyze(new List<FrameRow>()));
        Assert.Throws<InvalidOperationException>(() => Analyze(Play(0.1)));
        Assert.Same(ExclusionResult.None, Exclusions.Detect(new List<FrameRow>(), Modes));
        var a = Analyze(Play(1));
        Assert.Equal(0, a.Hitches.Count);
        Assert.NotEmpty(ReportBuilder.Markdown(RecordingSummary.Build(Context, a)));
    }

    // ---- summary files -------------------------------------------------------------------------------------------
    private static SummaryContext Context => new() { Id = "r1", StartedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), Process = "game.exe" };

    private static List<FrameRow> Busy()
    {
        var f = Play(5);
        for (int i = 0; i < 30; i++) { Long(f, 40 + i); Play(20, after: f); }
        return f;
    }

    [Fact]
    public void SummaryJsonIsSmallCamelCaseAndSaysWhatIsMissing()
    {
        var settings = Enumerable.Range(0, 400).ToDictionary(i => $"setting number {i}", i => new string('v', 200));
        var s = RecordingSummary.Build(Context with { Settings = settings, Game = "Game\nName" }, Analyze(Busy()));
        var json = s.ToJson();
        Assert.True(Encoding.UTF8.GetByteCount(json) <= RecordingSummary.MaxBytes);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var name in new[] { "schemaVersion", "id", "startedUtc", "game", "process", "durationSec", "analysedRange", "excluded", "system",
                     "settings", "fps", "frameMs", "limiter", "presentation", "hitches", "telemetry", "missing" })
            Assert.True(root.TryGetProperty(name, out _), name);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("telemetry").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("system").GetProperty("gpu").ValueKind);
        Assert.Equal(30, root.GetProperty("hitches").GetProperty("count").GetInt32());
        Assert.Equal(10, root.GetProperty("hitches").GetProperty("top10").GetArrayLength());
        Assert.Equal("Game Name", s.Game);
        Assert.Contains("GPU name", s.Missing);
        var md = ReportBuilder.Markdown(s);
        Assert.True(Encoding.UTF8.GetByteCount(md) <= ReportBuilder.MaxBytes);
        Assert.StartsWith("**GPU-limited**", md.Split('\n')[2]);
    }

    [Fact]
    public void OutputIsDeterministicAndIgnoresTheCurrentCulture()
    {
        var frames = Busy();
        string All() { var a = Analyze(frames); var s = RecordingSummary.Build(Context, a); return s.ToJson() + ReportBuilder.Markdown(s) + TimelineCsv.Build(frames, a); }
        var previous = CultureInfo.CurrentCulture;
        var first = All();
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(first, All());
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void TimelineHasOneRowPerSecondAndMarksExcludedOnes()
    {
        var f = Play(3, mode: 2);
        Play(597, after: f);
        var csv = TimelineCsv.Build(f, Analyze(f));
        var rows = csv.TrimEnd('\n').Split('\n');
        Assert.Equal(TimelineCsv.Header, rows[0]);
        Assert.InRange(rows.Length, 600, 602);
        Assert.EndsWith(",1", rows[1]);
        Assert.EndsWith(",0", rows[^1]);
        Assert.All(rows, r => Assert.Equal(9, r.Split(',').Length));
        Assert.True(Encoding.UTF8.GetByteCount(csv) < 100 * 1024);
    }

    [Fact]
    public void FolderReadmeDefinesTheOnePercentLow() => Assert.Contains("1000 / 99th-percentile frame time", FolderReadme.Text);
}
