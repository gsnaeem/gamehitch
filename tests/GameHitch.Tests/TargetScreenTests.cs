using System.IO;
using System.Text;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;
using GameHitch.Core.Summary;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.Tests;

/// <summary>The real table against settings files as the games write them, and what the screen and report.md say about them.</summary>
public class RealSettingsTableTests
{
    private const string UnrealIni = """
        [/Script/Engine.GameUserSettings]
        bUseVSync=False
        ResolutionSizeX=2560
        ResolutionSizeY=1440
        FrameRateLimit=0.000000
        FullscreenMode=1
        Version=5

        [ScalabilityGroups]
        sg.ResolutionQuality=100.000000
        sg.ViewDistanceQuality=3
        sg.AntiAliasingQuality=3
        sg.ShadowQuality=3
        sg.GlobalIlluminationQuality=3
        sg.ReflectionQuality=3
        sg.PostProcessQuality=3
        sg.TextureQuality=3
        sg.EffectsQuality=3
        sg.FoliageQuality=3
        sg.ShadingQuality=3
        """;

    private const string Unreal3Ini = """
        [SystemSettings]
        DynamicShadows=True
        DynamicLights=True
        MaxWholeSceneDominantShadowResolution=2048
        bAllowLightShafts=True
        Distortion=True
        DetailMode=2
        FoliageDrawRadiusMultiplier=1.000000
        MaxAnisotropy=16
        UseVsync=False
        ResX=2560
        """;

    private static GameSettingsSnapshot Capture(string ini, string engine, params string[] sections) => new()
    {
        Files =
        {
            SnapshotBuilder.Build("{LocalAppData}/Game/Saved/Config/Windows/GameUserSettings.ini", engine, SettingsFormat.Ini,
                Encoding.UTF8.GetBytes(ini.Replace("\r\n", "\n").Replace("\n", "\r\n")), DateTime.UtcNow, new PrivacyFilter(),
                onlySections: sections.Length > 0 ? sections : null),
        },
    };

    private static List<string> Found(GameSettingsSnapshot s) => s.Files.SelectMany(f => f.Entries
        .Where(e => TuningTable.Default.Find(f.Engine, e.Section, e.Key) is not null).Select(e => e.Key)).ToList();

    [Theory]
    [InlineData("unreal", "unreal", UnrealIni)]
    [InlineData("", "unreal", UnrealIni)]
    [InlineData("unreal3", "unreal3", Unreal3Ini)]
    public void EveryTableEntryIsFoundInWhatTheGameWrites(string captured, string table, string ini)
    {
        var expected = TuningTable.Default.Entries.Where(e => e.Engine == table).Select(e => e.Key).Order().ToList();
        Assert.Equal(expected, Found(Capture(ini, captured)).Order().ToList());
    }

    [Fact]
    public void UnrealThreeNamesAreNotGuessedWithoutAnEngine() => Assert.Empty(Found(Capture(Unreal3Ini, "")));

    [Fact]
    public void TheCapturersOwnRuleForAnUnrealGameGivesNamesTheTableKnows()
    {
        var root = Directory.CreateTempSubdirectory("gb-table-").FullName;
        try
        {
            string Dir(string r) => Directory.CreateDirectory(Path.Combine(root, r)).FullName;
            var folders = new UserFolders(Dir("user"), Dir("user/Documents"), Dir("user/Saved Games"), Dir("user/Local"), Dir("user/Roaming"), Dir("user/LocalLow"));
            File.WriteAllText(Path.Combine(Dir("user/Local/FortniteGame/Saved/Config/WindowsClient"), "GameUserSettings.ini"), UnrealIni);
            var snapshot = new SettingsCapturer(folders: folders).Capture(new GameRecord
                { Id = "test:1", Name = "Fortnite", Store = Store.Manual, InstallDir = Dir("games/Fortnite"), Engine = "Unknown" });
            Assert.Equal(TuningTable.Default.Entries.Count(e => e.Engine == "unreal"), Found(snapshot).Count);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static LimiterResult Limiter(LimiterKind kind) =>
        new(kind, Confidence.High, 0.98, 0, 0.5, new(1, 0, 0, 0), false, null) { RefreshHz = 165 };

    [Theory]
    [InlineData(LimiterKind.Gpu)]
    [InlineData(LimiterKind.Cpu)]
    public void NextNamesTheFirstSettingOnTheLimitTabsList(LimiterKind kind)
    {
        var limit = LimitReport.Assess(Limiter(kind), null, Capture(UnrealIni, "unreal"), TuningTable.Default);
        var hitches = new HitchReport(0, 0, 0, Array.Empty<Spike>());
        var (title, _) = Words.TryNext(limit: limit, l: Limiter(kind), h: hitches, avgFps: 60);
        Assert.Contains(limit.Easing[0].Entry.Name, title);
        Assert.Contains(limit.Easing[0].Next!, title);
    }

    [Theory]
    [InlineData(LimiterKind.Mixed)]
    [InlineData(LimiterKind.Unknown)]
    [InlineData(LimiterKind.Cap)]
    public void NoSettingIsLoweredForAMixedUnknownOrCappedVerdict(LimiterKind kind)
    {
        var limit = LimitReport.Assess(Limiter(kind), null, Capture(UnrealIni, "unreal"), TuningTable.Default);
        var (title, _) = Words.TryNext(Limiter(kind), new HitchReport(0, 0, 0, Array.Empty<Spike>()), 60, limit);
        Assert.DoesNotContain("Lower", title);
        Assert.Empty(limit.Easing);
    }

    [Theory]
    [InlineData(LimiterKind.Gpu)]
    [InlineData(LimiterKind.Cpu)]
    public void LoweringEverythingNeverPromisesMoreThanTheCap(LimiterKind kind)
    {
        var request = Fakes.Request(new FakeTable(), 500, 20, kind == LimiterKind.Gpu ? 19.5 : 8, kind) with
        {
            Table = TuningTable.Default, Settings = Capture(UnrealIni.Replace("=3", "=4"), "unreal"),
        };
        var plan = TargetPlanner.Plan(request);
        Assert.Equal(TargetStatus.OutOfReach, plan.Status);
        Assert.InRange(plan.Estimate!.FpsHigh, plan.CurrentFps, plan.CurrentFps / (1 - TargetPlanner.MaxTotalSaving) + 1e-6);
        Assert.Contains(plan.Notes, n => n.Contains("overlap"));

        // a target past the cap is not "reachable" however the savings multiply
        var past = TargetPlanner.Plan(request with { TargetFps = plan.CurrentFps * 2.65 });
        Assert.Equal(TargetStatus.OutOfReach, past.Status);
    }

    [Fact]
    public void OnePairOfTestsCannotClaimAnExtremeSaving()
    {
        var table = new FakeTable(FakeTable.Choice("A", "First", Affects.Graphics, Rating.Low, 0.1));
        var request = Fakes.Request(table, 60, 18, 17.9, LimiterKind.Gpu);
        var plan = TargetPlanner.Plan(request with { Measured = new[] { new MeasuredSaving(FakeTable.Engine, "Graphics", "A", CostPart.Graphics, 0.9, 1) } });
        Assert.Equal(1 - Math.Pow(0.85, plan.Changes[0].Steps), plan.Changes[0].GraphicsSaving, 9);
    }

    [Fact]
    public void APlanSaysItIsAnEstimateAndKeepsTheProcessorCaveat()
    {
        var table = new FakeTable();
        var plan = TargetPlanner.Plan(Fakes.Request(table, 60, 22, 21.5, LimiterKind.Gpu));
        var view = PlanView.From(plan);
        Assert.StartsWith("Estimate", view.Headline);
        Assert.Contains("if the processor keeps up", view.Headline);
        Assert.Contains("Estimated average", view.Estimate);
        Assert.Contains("if the processor keeps up", view.Estimate);
        Assert.All(view.Changes, c => Assert.Contains("General estimate", c.Tags));

        var processor = PlanView.From(TargetPlanner.Plan(Fakes.Request(table, 60, 22, 10, LimiterKind.Cpu)));
        Assert.DoesNotContain("keeps up", processor.Headline + processor.Estimate);
    }
}
