using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Summary;

namespace GameHitch.Tests;

/// <summary>An invented table: none of these ratings describes a real game.</summary>
internal sealed class FakeTuning : ITuningTable
{
    private static readonly TuningValue[] Levels = { new("0", "Low"), new("1", "Medium"), new("2", "High"), new("3", "Epic") };

    private static TuningEntry Choice(string key, string name, Affects affects, double saving, Rating cost = Rating.Medium, Rating visual = Rating.Medium) =>
        new("", null, key, name, Levels, affects, cost, visual, saving, "invented");

    private static readonly TuningEntry[] Entries =
    {
        Choice("Shadows", "Shadows", Affects.Graphics | Affects.Processor, 0.10, Rating.High),
        Choice("Effects", "Effects", Affects.Graphics, 0.02, Rating.Low),
        Choice("Crowds", "Crowds", Affects.Processor, 0.15, Rating.High),
        Choice("Textures", "Textures", Affects.GraphicsMemory, 0, Rating.Low),
        Choice("GstRender.ShadowQuality", "Shadow quality", Affects.Graphics, 0.08),
        new("", null, "Scale", "Render scale", Array.Empty<TuningValue>(), Affects.Graphics, Rating.High, Rating.High, 0.10, "invented", 50, 100),
        new("", null, "Fraction", "Fraction scale", Array.Empty<TuningValue>(), Affects.Graphics, Rating.High, Rating.High, 0.10, "invented", 0.5, 1),
    };

    public TuningEntry? Find(string engine, string section, string key) => Entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}

public class LimitReportTests
{
    private static LimiterResult Limit(LimiterKind kind, double? capFps = null, double cpuBusy = 0.5, Confidence confidence = Confidence.High) =>
        new(kind, confidence, 0.97, 0.01, cpuBusy, new(0.82, 0.12, 0, 0.06), false, capFps) { RefreshHz = 165 };

    private static SettingsFile File(params (string Key, string Value)[] values) => new()
    {
        Label = "{Documents}/Invented/video.ini", Status = SettingsFileStatus.Read,
        Entries = values.Select(v => new SettingEntry("", v.Key, v.Value)).ToList(),
    };

    private static GameSettingsSnapshot Settings(params (string Key, string Value)[] values) => new() { Files = new() { File(values) } };

    private static TelemetrySummary Pc(double vramPeakMb) => new()
    {
        Samples = 60, GpuUtilPct = new(90, 98, 100), CpuPct = new(30, 41, 60), BusiestCorePct = new(70, 88, 100),
        VramUsedMb = new(4000, 5000, vramPeakMb), VramTotalMb = 8192,
    };

    private static readonly (string, string)[] Everything = { ("Shadows", "3"), ("Effects", "2"), ("Crowds", "2"), ("Textures", "3"), ("Unheard", "9") };

    private static LimitReport Assess(LimiterKind kind, TelemetrySummary? pc = null, GameSettingsSnapshot? settings = null) =>
        LimitReport.Assess(Limit(kind, kind == LimiterKind.Cap ? 60 : null), pc, settings ?? Settings(Everything), new FakeTuning());

    private static string[] Names(LimitReport r) => r.Easing.Select(k => k.Entry.Name).ToArray();

    [Fact]
    public void AGraphicsCardLimitListsGraphicsSettingsBiggestGainFirst()
    {
        var r = Assess(LimiterKind.Gpu, Pc(5000));
        Assert.Equal(new[] { "Shadows", "Effects" }, Names(r));
        Assert.Equal(("Epic", "High"), (r.Easing[0].Current, r.Easing[0].Next));
        Assert.Contains("one setting", r.Advice);
        // the unknown key gets no tag; the others are tagged whether or not they would help
        Assert.Equal(new[] { "Shadows", "Effects", "Crowds", "Textures" }, r.Known.Select(k => k.Entry.Name));
    }

    [Fact]
    public void AProcessorLimitListsProcessorSettings() => Assert.Equal(new[] { "Crowds", "Shadows" }, Names(Assess(LimiterKind.Cpu, Pc(5000))));

    [Fact]
    public void TheGainCountsEveryStepStillAvailable()
    {
        // one step of Crowds saves more than one of Shadows, but Shadows has two more steps to give
        var r = Assess(LimiterKind.Cpu, settings: Settings(("Crowds", "1"), ("Shadows", "3")));
        Assert.Equal(new[] { "Shadows", "Crowds" }, Names(r));
        Assert.Equal(1 - Math.Pow(0.9, 3), r.Easing[0].Saving, 6);
    }

    [Fact]
    public void SettingsAlreadyCheapestOrWithUnlistedValuesAreNotListed()
    {
        var r = Assess(LimiterKind.Gpu, settings: Settings(("Shadows", "0"), ("Effects", "7")));
        Assert.Empty(r.Easing);
        Assert.Equal(("Low", "7"), (r.Known[0].Current, r.Known[1].Current));
        Assert.Contains("None of the settings", r.Advice);
    }

    [Theory]
    [InlineData("85", "85%", "75%")]
    [InlineData("55.000000", "55%", "50%")]
    [InlineData("50", "50%", null)]
    [InlineData("0", "0", null)]                // below the range: likely "automatic"
    [InlineData("auto", "auto", null)]
    public void ANumericSettingStepsTenPointsDownToItsMinimum(string raw, string current, string? next)
    {
        var known = Assess(LimiterKind.Gpu, settings: Settings(("Scale", raw))).Known.Single();
        Assert.Equal((current, next), (known.Current, known.Next));
        Assert.Equal(next is not null, known.EasesLimit);
    }

    [Fact]
    public void AScaleKeptAsAFractionStepsByATenth()
    {
        var known = Assess(LimiterKind.Gpu, settings: Settings(("Fraction", "0.75"))).Easing.Single();
        Assert.Equal(("75%", "65%"), (known.Current, known.Next));
    }

    [Fact]
    public void NearlyFullGraphicsMemoryAddsTheSettingsThatFreeIt()
    {
        var r = Assess(LimiterKind.Gpu, Pc(7800));
        Assert.True(r.MemoryNearlyFull);
        Assert.Equal(new[] { "Shadows", "Effects", "Textures" }, Names(r));
        Assert.Contains(r.Evidence, e => e.Label == "Video memory" && e.Value == "Up to 7.6 of 8 GB, all programs. Nearly full");
        Assert.Contains("Textures", Names(Assess(LimiterKind.Cpu, Pc(7800))));
        Assert.DoesNotContain("Textures", Names(Assess(LimiterKind.Gpu, Pc(7000))));
    }

    [Theory]
    [InlineData(LimiterKind.Cap, "Raise or remove the cap.")]
    [InlineData(LimiterKind.Mixed, "no settings are suggested")]
    [InlineData(LimiterKind.Unknown, "no settings are suggested")]
    public void ACapAMixedAndAnUnknownVerdictRecommendNothing(LimiterKind kind, string advice)
    {
        var r = Assess(kind, Pc(7800));
        Assert.Empty(r.Easing);
        Assert.All(r.Known, k => Assert.False(k.EasesLimit));
        Assert.Contains(advice, r.Advice);
        Assert.NotEmpty(r.Evidence);
    }

    [Fact]
    public void ACapAtTheRefreshRateSaysThereMayBeNothingToGain()
    {
        var r = LimitReport.Assess(Limit(LimiterKind.Cap, capFps: 165), null, null, new FakeTuning());
        Assert.StartsWith("Raise or remove the cap.", r.Advice);
        Assert.Contains("refresh rate", r.Advice);
        Assert.Contains(r.Evidence, e => e is { Label: "Frame rate held at", Value: "165 FPS" });
    }

    [Fact]
    public void TheEvidenceGivesTheNumbersAndNeverTheProcessorTimePerFrame()
    {
        var r = Assess(LimiterKind.Gpu, Pc(5000));
        Assert.Equal(new[]
        {
            "Graphics card busy: 97% of each frame", "Graphics card use: 98% on average", "Processor use: 41% on average, all cores together",
            "Busiest core: 88% on average", "Video memory: Up to 4.9 of 8 GB, all programs",
            "Time at each limit: graphics card 82%, processor 12%, unclear 6%",
        }, r.Evidence.Select(e => $"{e.Label}: {e.Value}"));
        var other = LimitReport.Assess(Limit(LimiterKind.Gpu, cpuBusy: 0.99), Pc(5000), Settings(Everything), new FakeTuning());
        Assert.Equal(r.Evidence, other.Evidence);
    }

    [Fact]
    public void AReadingThatWasNotTakenSaysSo()
    {
        var r = LimitReport.Assess(Limit(LimiterKind.Gpu, confidence: Confidence.Low) with { GpuBusy = null }, null, null, new FakeTuning());
        Assert.Equal("Not recorded", r.Evidence[0].Value);
        Assert.All(r.Evidence.Skip(1).Take(4), e => Assert.Equal("Not read", e.Value));
        Assert.Contains("low confidence", r.Why);
        Assert.Contains("no saved settings", r.Advice);
    }

    [Fact]
    public void TheMainFileWinsAndUnreadFilesAreIgnored()
    {
        var main = File(("Shadows", "1")); main.Rank = 0;
        var other = File(("Shadows", "3")); other.Rank = 1;
        var broken = File(("Effects", "3")); broken.Status = SettingsFileStatus.Binary;
        var r = LimitReport.Assess(Limit(LimiterKind.Gpu), null, new GameSettingsSnapshot { Files = new() { other, main, broken } }, new FakeTuning());
        Assert.Equal("Medium", r.Known.Single().Current);
    }

    [Fact]
    public void TheShippedTableIsTheOnlyThingThatNamesSettings()
    {
        var r = LimitReport.Assess(Limit(LimiterKind.Gpu), null, Settings(Everything), new EmptyTable());
        Assert.Empty(r.Known);
        Assert.Contains("does not know", r.Advice);
    }

    private sealed class EmptyTable : ITuningTable { public TuningEntry? Find(string engine, string section, string key) => null; }
}
