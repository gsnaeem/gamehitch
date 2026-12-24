using GameBench.Core;
using GameBench.Core.Profiles;
using GameBench.Core.Solver;
using GameBench.Platform.Discovery;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

public class BalancedModeTests
{
    [Fact]
    public void BalancedTargets90FpsWithAProportionalOnePercentLow()
    {
        var t = Targets.For(OptimizeMode.Balanced, 165);
        Assert.Equal(90, t.AvgMin);
        Assert.Equal(75, t.P1Min);
    }

    [Fact]
    public void BalancedIsClampedOnSlowMonitors()
    {
        Assert.Equal(54, Targets.For(OptimizeMode.Balanced, 60).AvgMin, 3);      // 90% of 60 Hz: still reachable on that display
        Assert.Null(Targets.CapFor(OptimizeMode.Balanced, 60));                  // no 90 FPS cap on a 60 Hz panel
    }

    [Theory]
    [InlineData(OptimizeMode.Visuals, 165, 60)]
    [InlineData(OptimizeMode.Balanced, 165, 90)]
    [InlineData(OptimizeMode.Balanced, 144, 90)]
    public void CapPerMode(OptimizeMode m, int hz, int expected) => Assert.Equal(expected, Targets.CapFor(m, hz));

    [Fact] public void PerformanceHasNoCap() => Assert.Null(Targets.CapFor(OptimizeMode.Performance, 165));

    [Fact]
    public void BalancedUsesTheFidelityFirstRulesUnlessProfileSaysOtherwise()
    {
        var s = new ProfileSetting();
        s.Modes["visuals"] = new ModeRule { RaiseEligible = true, VisualWeightScale = 1.0 };
        s.Modes["performance"] = new ModeRule { RaiseEligible = false };
        Assert.True(s.Rule(OptimizeMode.Balanced).RaiseEligible);
        Assert.False(s.Rule(OptimizeMode.Performance).RaiseEligible);
        s.Modes["balanced"] = new ModeRule { RaiseEligible = false };
        Assert.False(s.Rule(OptimizeMode.Balanced).RaiseEligible);               // explicit entry wins
    }

    [Fact]
    public void BalancedSitsBetweenVisualsAndPerformanceInFidelity()
    {
        // same machine, three goals: higher FPS target must never yield MORE visual fidelity
        var p = TestEnv.Profile("ue-generic");
        double Fid(OptimizeMode mode)
        {
            var game = new FakeGame(p, 16, 6, 4);
            var top = new SettingsState(); foreach (var s in p.Settings) top[s.Id] = s.Levels.Count - 1;
            var opt = new Optimizer(p, mode, 165);
            opt.Observe(top, FrameStats.Summarize(game.Run(top), 165));
            return opt.Fidelity(opt.Plan());
        }
        double v = Fid(OptimizeMode.Visuals), b = Fid(OptimizeMode.Balanced), pf = Fid(OptimizeMode.Performance);
        Assert.True(v >= b - 1e-9, $"visuals {v:0.00} < balanced {b:0.00}");
        Assert.True(b >= pf - 0.02, $"balanced {b:0.00} < performance {pf:0.00}");
    }
}

public class HotkeyParserTests
{
    [Theory]
    [InlineData("CTRL+SHIFT+F9", 0x2u | 0x4u, 0x78u)]
    [InlineData("ctrl+alt+f10", 0x2u | 0x1u, 0x79u)]
    [InlineData("ALT+Z", 0x1u, (uint)'Z')]
    [InlineData("F12", 0u, 0x7Bu)]
    [InlineData("CTRL+Pause", 0x2u, 0x13u)]
    public void Parses(string text, uint mods, uint vk)
    {
        Assert.True(HotkeyParser.TryParse(text, out var s, out var err), err);
        Assert.Equal(mods, s.Modifiers & ~HotkeyParser.ModNoRepeat);
        Assert.Equal(vk, s.VirtualKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("CTRL+SHIFT")]
    [InlineData("A")]                       // bare letter would fire while typing
    [InlineData("CTRL+A+B")]
    [InlineData("CTRL+F99")]
    [InlineData("CTRL+Banana")]
    public void RejectsBadHotkeys(string text)
    {
        Assert.False(HotkeyParser.TryParse(text, out _, out var err));
        Assert.NotEmpty(err);
    }
}

public class EaProviderTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-ea-" + Guid.NewGuid().ToString("N"))).FullName;

    private string Install(string xml)
    {
        var game = Directory.CreateDirectory(Path.Combine(_dir, "Battlefield 6")).FullName;
        Directory.CreateDirectory(Path.Combine(game, "__Installer"));
        File.WriteAllText(Path.Combine(game, "__Installer", "installerdata.xml"), xml, new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(game, "bf6.exe"), "x");
        File.WriteAllText(Path.Combine(game, "EAAntiCheat.GameServiceLauncher.exe"), "x");
        Directory.CreateDirectory(Path.Combine(game, "SP")); File.WriteAllText(Path.Combine(game, "SP", "bf6.exe"), "x");
        return game;
    }

    private const string Xml = """
        <?xml version='1.0' encoding='utf-8'?>
        <DiPManifest version="4.0">
          <contentIDs><contentID>16426154</contentID></contentIDs>
          <gameTitles><gameTitle locale="en_US">Battlefield™ 6</gameTitle></gameTitles>
          <runtime>
            <launcher uid="1-2"><filePath>[HKEY_LOCAL_MACHINE\SOFTWARE\EA Games\Battlefield 6\Install Dir]EAAntiCheat.GameServiceLauncher.exe</filePath></launcher>
            <launcher uid="2-2"><filePath>[HKEY_LOCAL_MACHINE\SOFTWARE\EA Games\Battlefield 6\Install Dir]SP/bf6.exe</filePath></launcher>
          </runtime>
        </DiPManifest>
        """;

    [Fact]
    public void ReadsTitleContentIdAndTheMultiplayerLauncher_NotTheSinglePlayerExe()
    {
        var dir = Install(Xml);
        var g = EaProvider.FromInstall(dir, "Battlefield™ 6", "{C508544B-57BD-4C6C-96ED-8F57235285B4}");
        Assert.Equal("Battlefield 6", g.Name);                                    // ™ stripped
        Assert.Equal(Store.Ea, g.Store);
        Assert.Equal("16426154", g.StoreAppId);
        Assert.Equal("ea:c508544b-57bd-4c6c-96ed-8f57235285b4", g.Id);
        Assert.Equal(Path.Combine(dir, "EAAntiCheat.GameServiceLauncher.exe"), g.LaunchExe);
    }

    [Fact]
    public void WorksWithoutInstallerData_FallingBackToFolderName()
    {
        var dir = Path.Combine(_dir, "Some EA Game"); Directory.CreateDirectory(dir);
        var g = EaProvider.FromInstall(dir, null, null);
        Assert.Equal("Some EA Game", g.Name);
        Assert.Null(g.LaunchExe);
    }

    [Fact]
    public void BattlefieldIsClassifiedAsEaAntiCheat_AndAntiCheatHelpersAreNotWatchedAsTheGame()
    {
        var dir = Install(Xml);
        var g = EaProvider.FromInstall(dir, "Battlefield 6", null);
        g.ExeNames = ExeFinder.Find(dir);
        g.Engine = EngineDetector.Detect(dir, g.ExeNames);
        AntiCheatDetector.Apply(g);
        Assert.Equal(AntiCheatKind.EaAntiCheat, g.AntiCheat);
        Assert.Contains("bf6.exe", g.ExeNames);
        Assert.DoesNotContain(g.ExeNames, n => n.StartsWith("EAAntiCheat", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FrostbiteIsRecognisedFromItsBuildSettingsFile()
    {
        var dir = Install(Xml);
        File.WriteAllText(Path.Combine(dir, "Runtime_Win64_retail.BuildSettings"), "x");
        Assert.Equal("Frostbite", EngineDetector.Detect(dir, ExeFinder.Find(dir)));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
}

public class SelfTestCsvTests
{
    [Fact]
    public void CountsFramesPerProcessBusiestFirst()
    {
        var lines = new List<string> { "Application,ProcessID,FrameTime" };
        for (int i = 0; i < 5; i++) lines.Add("dwm.exe,1,16.6");
        for (int i = 0; i < 9; i++) lines.Add("chrome.exe,2,8.3");
        lines.Add("");
        var c = PresentMonCsv.ProcessCounts(lines);
        Assert.Equal(("chrome.exe", 9), c[0]);
        Assert.Equal(("dwm.exe", 5), c[1]);
    }

    [Fact] public void EmptyOrHeaderlessIsEmpty() { Assert.Empty(PresentMonCsv.ProcessCounts(new[] { "Application" })); Assert.Empty(PresentMonCsv.ProcessCounts(new[] { "A,B", "1,2" })); }
}
