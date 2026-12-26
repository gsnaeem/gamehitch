using System.Text.Json;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Summary;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

/// <summary>A limiter that some frames miss, and what must not be mistaken for one. Numbers follow real recordings.</summary>
public class SoftCapTests
{
    private const double Hz = 165;
    private static readonly string[] Modes = { "unknown", "Hardware: Independent Flip" };

    /// <summary>
    /// <paramref name="held"/> of the frames sit at <paramref name="floor"/> ms (+2 %), the rest trail off to
    /// <paramref name="slowest"/> ms. CPUWait is over 0.5 ms in <paramref name="waited"/> of all frames.
    /// </summary>
    private static List<FrameRow> Play(double floor, double held, double slowest, double waited, double gpu, int seconds = 60,
                                       int sync = 0, List<FrameRow>? after = null)
    {
        var list = after ?? new List<FrameRow>();
        var rng = new Random(7 + list.Count);
        double t = list.Count == 0 ? 0 : list[^1].TimeSec, end = t + seconds;
        while (t < end)
        {
            double pick = rng.NextDouble();
            double ms = pick < held ? floor * (0.995 + rng.NextDouble() * 0.02)
                : floor * 1.03 + (slowest - floor * 1.03) * Math.Pow(rng.NextDouble(), 1.5);
            double wait = rng.NextDouble() < waited ? 1.5 : 0.1;
            t += ms / 1000;
            list.Add(new FrameRow(t, ms, gpu, ms - wait, sync, 1, 0, 0, (float)wait));
        }
        return list;
    }

    private static List<FrameRow> Measured(int seconds = 120) => Play(6.03, 0.67, 7.8, 0.72, 3.14, seconds);

    /// <summary>The same game really held back by the processor: a wide spread and hardly any waiting.</summary>
    private static List<FrameRow> ProcessorLimited(int seconds = 120, List<FrameRow>? after = null)
    {
        var list = after ?? new List<FrameRow>();
        var rng = new Random(11);
        double t = list.Count == 0 ? 0 : list[^1].TimeSec, end = t + seconds;
        while (t < end)
        {
            double u = rng.NextDouble();
            double ms = u < 0.5 ? 6.6 + u * 2.34 : 7.77 + (u - 0.5) * 6.4;
            double wait = rng.NextDouble() < 0.02 ? 1.2 : 0.25;
            t += ms / 1000;
            list.Add(new FrameRow(t, ms, 4.5, ms - wait, 0, 1, 0, 0, (float)wait));
        }
        return list;
    }

    private static RecordingAnalysis Analyze(List<FrameRow> f) => RecordingAnalyzer.Analyze(f, Modes, Hz, OptimizeMode.Balanced);
    private static SummaryContext Context => new() { Id = "r", StartedUtc = new DateTime(2026, 1, 1), Process = "game.exe", System = new SystemSummary { MaxHz = 165 } };

    [Fact]
    public void ALimitAtTheRefreshRateThatSomeFramesMissIsACap()
    {
        var a = Analyze(Measured());
        Assert.Equal((LimiterKind.Cap, Confidence.Medium), (a.Limiter.Verdict, a.Limiter.Confidence));
        Assert.InRange(a.Limiter.CapFps!.Value, 160, 167);
        Assert.True(a.Limiter.CapAtRefresh);
        Assert.Equal(1, a.Limiter.Shares.Capped, 3);

        var s = RecordingSummary.Build(Context, a);
        Assert.True(s.Presentation.Cap.Detected);
        Assert.InRange(s.Presentation.Cap.Fps!.Value, 160, 167);
        Assert.InRange(s.Presentation.Cap.PotentialFps!.Value, 310, 325);
        Assert.Contains("lowering settings will not raise the frame rate", ReportBuilder.Markdown(s));
        Assert.Contains("lowering settings will not raise", RecordingInsights.AdviceFor(a.Limiter));
        var (title, why) = Words.TryNext(a.Limiter, a.Hitches, a.Summary.AvgFps);
        Assert.StartsWith("Keep your settings", title);
        Assert.Contains("165 Hz screen", why);
        Assert.Contains("Some frames missed", why);
    }

    [Fact]
    public void ProcessorLimitedPlayStaysProcessorWithHighConfidence()
    {
        var a = Analyze(ProcessorLimited());
        Assert.Equal((LimiterKind.Cpu, Confidence.High), (a.Limiter.Verdict, a.Limiter.Confidence));
        Assert.Equal(0, a.Limiter.Shares.Capped);
    }

    [Theory]
    [InlineData(60)] [InlineData(120)] [InlineData(141)] [InlineData(158)]
    public void ALimitWithAOneSidedTailIsFoundAtAnyRate(double fps)
    {
        var a = Analyze(Play(1000 / fps, 0.7, 1000 / fps * 1.3, 0.75, 3));
        Assert.Equal(LimiterKind.Cap, a.Limiter.Verdict);
        Assert.InRange(a.Limiter.CapFps!.Value, fps * 0.97, fps * 1.01);
    }

    [Fact]
    public void VsyncWithMissedFramesIsACap()
    {
        var a = Analyze(Play(1000 / Hz, 0.7, 12.1, 0.75, 3, sync: 1));
        Assert.Equal(LimiterKind.Cap, a.Limiter.Verdict);
    }

    [Theory]
    [InlineData(0.97, LimiterKind.Gpu)]     // the CPU side waits for the graphics card here, so GPU busy has to decide
    [InlineData(0.88, LimiterKind.Cpu)]
    public void WaitingWithABusyGraphicsCardIsNotACap(double busy, LimiterKind kind)
    {
        var frames = Play(8, 0.67, 10.4, 0.9, 1).Select(f => f with { GpuBusyMs = f.FrameMs * busy }).ToList();
        var a = Analyze(frames);
        Assert.Equal(kind, a.Limiter.Verdict);
        Assert.Equal(0, a.Limiter.Shares.Capped);
    }

    [Fact]
    public void SteadyProcessorLimitedPlayThatDoesNotWaitIsNotACap()
    {
        var a = Analyze(Play(9, 0.67, 11, 0.02, 4));
        Assert.Equal((LimiterKind.Cpu, Confidence.High), (a.Limiter.Verdict, a.Limiter.Confidence));
        Assert.Equal(0, a.Limiter.Shares.Capped);
    }

    [Fact]
    public void APileWithoutCpuWaitDataClaimsNothing()
    {
        var a = Analyze(Measured().Select(f => f with { CpuWaitMs = -1 }).ToList());
        Assert.Equal(LimiterKind.Cpu, a.Limiter.Verdict);
    }

    [Fact]
    public void WithoutGpuDataAPileIsNotACap()
    {
        var a = Analyze(Measured().Select(f => f with { GpuBusyMs = 0 }).ToList());
        Assert.Equal(LimiterKind.Unknown, a.Limiter.Verdict);
    }

    [Fact]
    public void AMenuAtTheLimitDoesNotHideUncappedPlay()
    {
        var a = Analyze(ProcessorLimited(90, Measured(30)));
        Assert.Equal(LimiterKind.Cpu, a.Limiter.Verdict);
        Assert.InRange(a.Limiter.Shares.Capped, 0.15, 0.3);
        Assert.NotEqual(Confidence.High, a.Limiter.Confidence);
    }

    [Fact]
    public void NearlyHalfHeldAtALimitIsOnlyAProbableProcessorLimit()
    {
        var a = Analyze(ProcessorLimited(60, Measured(45)));
        Assert.Equal((LimiterKind.Cpu, Confidence.Low), (a.Limiter.Verdict, a.Limiter.Confidence));
    }

    [Fact]
    public void ACapWellUnderTheRefreshRateStillSuggestsRaisingIt()
    {
        var a = Analyze(Play(1000.0 / 60, 0.95, 20, 0.8, 4));
        Assert.False(a.Limiter.CapAtRefresh);
        Assert.StartsWith("Raise or turn off", Words.TryNext(a.Limiter, a.Hitches, 60).Title);
    }

    [Fact]
    public void ParserReadsCpuWaitAndLoadsRecordingsWithoutIt()
    {
        var with = PresentMonCsv.ParseLines(new[] { "Application,ProcessID,FrameTime,CPUBusy,CPUWait,GPUBusy", "g.exe,1,10,8,2,5" });
        Assert.Equal((2f, -1f), (with.Frames[0].CpuWaitMs, with.Frames[0].GpuWaitMs));
        var without = PresentMonCsv.ParseLines(new[] { "Application,ProcessID,FrameTime,GPUBusy", "g.exe,1,10,8" });
        Assert.Equal(-1f, without.Frames[0].CpuWaitMs);
    }
}

public class DuplicateSettingTests
{
    private static SettingsFile File(string label, int? rank, int minute, params (string Key, string Value)[] values) => new()
    {
        Label = label, Rank = rank, Engine = "frostbite", Format = SettingsFormat.Ini, Status = SettingsFileStatus.Read,
        ModifiedUtc = new DateTime(2026, 3, 1, 12, minute, 0, DateTimeKind.Utc), Hash = label + string.Join(",", values.Select(v => v.Value)),
        Entries = values.Select(v => new SettingEntry("", v.Key, v.Value)).ToList(),
    };

    private const string Main = "{LocalAppData}/Game/fcsetup.ini", Other = "{LocalAppData}/Game/settings/overrideAutodetect.lua";

    private static GameSettingsSnapshot Two(string cloth = "3", string otherCloth = "0", int? rank = 0) => new()
    {
        GameId = "g", Method = DiscoveryMethod.KnownGameRule,
        Files = new()
        {
            File(Main, rank, 1, ("CLOTH_QUALITY", cloth), ("WAITFORVSYNC", "1")),
            File(Other, rank is null ? null : 1, 5, ("ClothQuality", otherCloth), ("WaitForVSync", "true"), ("GrassQuality", "2")),
        },
    };

    [Fact]
    public void ASettingHeldByTwoFilesIsListedOnceFromTheMainFile()
    {
        var (items, differing) = SettingsDigest.Merge(Two(), null);
        Assert.Equal(("Cloth quality", "3"), items.Where(i => i.Name.StartsWith("Cloth")).Select(i => (i.Name, i.Value)).Single());
        Assert.Single(items, i => i.Name == "Wait for V-Sync");
        Assert.Contains(items, i => i.Value == "2");                        // only the second file has it
        Assert.Equal(new DifferingFile(Other, 1), Assert.Single(differing)); // "true" and "1" are not a disagreement
        Assert.Equal(Main, SettingsDigest.Digest(Two(), null)!.SourceFile);
    }

    [Fact]
    public void WithNoMainFileTheNewestOneWins()
    {
        var items = SettingsDigest.Items(Two(rank: null), null);
        Assert.Equal("0", items.Single(i => i.Name.StartsWith("Cloth")).Value);
    }

    [Fact]
    public void TheSummaryNamesTheFileThatDisagrees()
    {
        var digest = SettingsDigest.Digest(Two(), null)!;
        var a = RecordingAnalyzer.Analyze(Synth.Frames(new[] { new Synth.Segment(30, 9, 4) }), Synth.Modes, 165, OptimizeMode.Balanced);
        var s = RecordingSummary.Build(new SummaryContext
        {
            Id = "r", StartedUtc = new DateTime(2026, 1, 1), Process = "game.exe", Settings = digest.Labels,
            SettingsSource = new SettingsSourceSummary(digest.SourceFile!, null, false) { DifferingFiles = digest.DifferingFiles },
        }, a);
        using var json = JsonDocument.Parse(s.ToJson());
        Assert.Equal(Other, json.RootElement.GetProperty("settingsSource").GetProperty("differingFiles")[0].GetProperty("file").GetString());
        Assert.Contains($"{Other} held different values for 1 of these", ReportBuilder.Markdown(s));
    }

    [Fact]
    public void SettingsThatMatterMostSurviveTheSizeLimit()
    {
        var settings = Enumerable.Range(0, 300).ToDictionary(i => $"Aaa filler {i:000}", _ => new string('x', 60));
        settings["Shadow quality"] = "2";
        settings["Resolution"] = "2560x1440";
        var a = RecordingAnalyzer.Analyze(Synth.Frames(new[] { new Synth.Segment(30, 9, 4) }), Synth.Modes, 165, OptimizeMode.Balanced);
        var s = RecordingSummary.Build(new SummaryContext { Id = "r", StartedUtc = new DateTime(2026, 1, 1), Process = "game.exe", Settings = settings }, a);
        Assert.True(s.Settings!.Count < settings.Count);
        Assert.Equal(new[] { "Resolution", "Shadow quality" }, s.Settings.Keys.Take(2));
    }

    private static SettingsComparison Compare(GameSettingsSnapshot a, GameSettingsSnapshot b)
    {
        static RecordingSettings Side(GameSettingsSnapshot s) => new() { StartedUtc = new DateTime(2026, 3, 2), EndedUtc = new DateTime(2026, 3, 2, 0, 1, 0), Start = s };
        return SettingsComparer.Compare(Side(a), Side(b));
    }

    [Fact]
    public void ComparingListsASettingOnceAndStillSeesTheSecondFile()
    {
        var both = Compare(Two("3", "3"), Two("2", "1"));
        Assert.Equal(("3", "2"), both.Changes.Select(c => (c.Before!, c.After!)).Single());

        var second = Compare(Two("3", "0"), Two("3", "1"));
        Assert.Equal((ComparisonOutcome.Changed, Other), (second.Outcome, second.Changes.Single().File));
        Assert.Contains(second.Notices, n => n.Contains("only in " + Other));
    }

    [Theory]
    [InlineData("USE_GOAL_NETS_3D", "Use goal nets 3D")]
    [InlineData("WAITFORVSYNC", "Wait for V-Sync")]
    [InlineData("RESOLUTIONWIDTH", "Resolution width")]
    [InlineData("VSync", "V-Sync")]
    [InlineData("CLOTH_QUALITY", "Cloth quality")]
    public void NamesReadAsWords(string key, string name) => Assert.Equal(name, SettingMeanings.Tidy(key));
}
