using System.Globalization;
using GameHitch.Core.Settings.Tuning;

namespace GameHitch.Tests;

public class TuningTableTests
{
    private static readonly IReadOnlyList<TuningEntry> All = TuningTable.Default.Entries;

    private static TuningEntry Entry(string engine, string key) => All.Single(e => e.Engine == engine && e.Key == key);

    [Fact]
    public void EveryEntryIsCompleteAndHasASource()
    {
        Assert.NotEmpty(All);
        Assert.All(All, e =>
        {
            Assert.Contains(e.Engine, new[] { "unreal", "unreal3" });
            Assert.False(string.IsNullOrWhiteSpace(e.Section), e.Key);
            Assert.False(string.IsNullOrWhiteSpace(e.Name), e.Key);
            Assert.False(string.IsNullOrWhiteSpace(e.Source), e.Key);
            Assert.All(e.Source.Split(' '), url => Assert.StartsWith("https://", url));
            Assert.NotEqual(Affects.None, e.Affects);
            Assert.True(Enum.IsDefined(e.Cost), e.Key);
            Assert.True(Enum.IsDefined(e.VisualCost), e.Key);
            Assert.InRange(e.StepSaving, 0, 0.25);
        });
        Assert.Equal(All.Count, All.Select(e => (e.Engine, e.Section!.ToLowerInvariant(), e.Key.ToLowerInvariant())).Distinct().Count());
    }

    [Fact]
    public void ValuesAreUniqueAndOrderedFromCheapest()
    {
        Assert.All(All, e =>
        {
            if (e.Values.Count == 0)
            {
                Assert.True(e.Min < e.Max, e.Key);
                return;
            }
            Assert.Null(e.Min);
            Assert.Null(e.Max);
            Assert.True(e.Values.Count > 1, e.Key);
            Assert.Equal(e.Values.Count, e.Values.Select(v => v.Raw.ToLowerInvariant()).Distinct().Count());
            Assert.Equal(e.Values.Count, e.Values.Select(v => v.Label).Distinct().Count());
            if (e.Values[0].Raw == "False")
            {
                Assert.Equal(new[] { "False", "True" }, e.Values.Select(v => v.Raw));
                return;
            }
            var numbers = e.Values.Select(v => double.Parse(v.Raw, CultureInfo.InvariantCulture)).ToList();
            Assert.Equal(numbers.Distinct().Order(), numbers);
        });
    }

    [Fact]
    public void LookupIgnoresCase()
    {
        var table = TuningTable.Default;
        Assert.Equal("Shadows", table.Find("unreal", "scalabilitygroups", "SG.SHADOWQUALITY")?.Name);
        Assert.Equal("Dynamic shadows", table.Find("Unreal3", "SYSTEMSETTINGS", "dynamicshadows")?.Name);
        Assert.Null(table.Find("unreal", "SystemSettings", "sg.ShadowQuality"));
        Assert.Null(table.Find("unreal3", "ScalabilityGroups", "sg.ShadowQuality"));
        Assert.Null(table.Find("unreal", "ScalabilityGroups", "sg.Unknown"));
    }

    [Theory]
    [InlineData("unreal", "/Script/Engine.GameUserSettings", "FrameRateLimit")]
    [InlineData("unreal", "/Script/Engine.GameUserSettings", "bUseVSync")]
    [InlineData("unreal3", "SystemSettings", "UseVsync")]
    public void AFrameCapIsNotALoadSetting(string engine, string section, string key) =>
        Assert.Null(TuningTable.Default.Find(engine, section, key));

    [Theory]
    [InlineData("unreal", "sg.ShadowQuality", "3", "2")]
    [InlineData("unreal", "sg.ShadowQuality", "4", "3")]
    [InlineData("unreal", "sg.ShadowQuality", " 3.000000 ", "2")]
    [InlineData("unreal", "sg.ShadowQuality", "0", null)]
    [InlineData("unreal", "sg.ShadowQuality", "7", null)]
    [InlineData("unreal", "sg.ShadowQuality", "High", null)]
    [InlineData("unreal", "sg.ShadowQuality", "", null)]
    [InlineData("unreal", "sg.ShadowQuality", null, null)]
    [InlineData("unreal3", "DynamicShadows", "true", "False")]
    [InlineData("unreal3", "DynamicShadows", "False", null)]
    [InlineData("unreal3", "FoliageDrawRadiusMultiplier", "1", "0.500000")]
    [InlineData("unreal3", "MaxWholeSceneDominantShadowResolution", "1536", null)]
    [InlineData("unreal", "sg.ResolutionQuality", "100", "90")]
    [InlineData("unreal", "sg.ResolutionQuality", "100.000000", "90.000000")]
    [InlineData("unreal", "sg.ResolutionQuality", "66.7", "56.7")]
    [InlineData("unreal", "sg.ResolutionQuality", "55", "50")]
    [InlineData("unreal", "sg.ResolutionQuality", "50.000000", null)]
    [InlineData("unreal", "sg.ResolutionQuality", "0.000000", null)]
    [InlineData("unreal", "sg.ResolutionQuality", "150", null)]
    [InlineData("unreal", "sg.ResolutionQuality", "NaN", null)]
    [InlineData("unreal", "sg.ResolutionQuality", "auto", null)]
    public void NextCheaper(string engine, string key, string? current, string? expected) =>
        Assert.Equal(expected, Entry(engine, key).NextCheaper(current));
}
