using System.Reflection;
using GameBench.Core;
using GameBench.Platform.Config;
using GameBench.Platform.Discovery;
using GameBench.Platform.Telemetry;
using GameBench.Core.Profiles;

namespace GameBench.Tests;

internal static class TestEnv
{
    /// <summary>The repo root is recorded at build time (GameBench.Tests.csproj), so it does not depend on where the test output lands.</summary>
    public static string RepoRoot() =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "GameBenchRepoRoot")?.Value
        ?? throw new InvalidOperationException("GameBenchRepoRoot is missing from the test assembly (see GameBench.Tests.csproj)");

    public static string ProfilesDir => Path.Combine(RepoRoot(), "profiles");
    public static GameProfile Profile(string id) => GameProfile.Load(Path.Combine(ProfilesDir, id + ".json"));

    private static readonly string Scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-tests-" + Guid.NewGuid().ToString("N"))).FullName;
    static TestEnv() => AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(Scratch, true); } catch { } };

    public static string ScratchPath(string name) => Path.Combine(Scratch, name);

    public static string TempFile(string content, System.Text.Encoding? enc = null)
    {
        enc ??= new System.Text.UTF8Encoding(false);
        var p = ScratchPath("t-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllBytes(p, enc.GetPreamble().Concat(enc.GetBytes(content)).ToArray());
        return p;
    }
}

public class VdfTests
{
    [Fact]
    public void ParsesLibraryFolders()
    {
        var v = Vdf.Parse("\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t\t\"apps\" { \"228980\" \"1\" }\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"E:\\\\SteamLibrary\"\n\t}\n}");
        var lf = v.Obj("libraryfolders")!;
        Assert.Equal(@"C:\Program Files (x86)\Steam", lf.Obj("0")!.Str("path"));
        Assert.Equal(@"E:\SteamLibrary", lf.Obj("1")!.Str("path"));
    }

    [Fact]
    public void ParsesAppManifest()
    {
        var acf = Vdf.Parse("\"AppState\"\n{\n\t\"appid\"\t\t\"1172470\"\n\t\"name\"\t\t\"Apex Legends\"\n\t\"StateFlags\"\t\t\"6\"\n\t\"installdir\"\t\t\"Apex Legends\"\n}").Obj("AppState")!;
        Assert.Equal("1172470", acf.Str("appid"));
        Assert.Equal("6", acf.Str("StateFlags"));
    }
}

public class IniDocumentTests
{
    private static ProfileSetting S(string section, string key) => new() { Locator = new SettingLocator { Section = section, Key = key } };

    [Fact]
    public void SetsExistingKeyAndKeepsEverythingElse()
    {
        var path = TestEnv.TempFile("[A]\r\nX=1\r\nY=2\r\n\r\n[B]\r\nX=9\r\n");
        var d = new IniDocument(path);
        d.Set(S("A", "X"), "5"); d.Save();
        Assert.Equal("[A]\r\nX=5\r\nY=2\r\n\r\n[B]\r\nX=9\r\n", File.ReadAllText(path));   // section B untouched, CRLF + trailing newline preserved
    }

    [Fact]
    public void AddsMissingKeyInsideItsSection_AndMissingSection()
    {
        var path = TestEnv.TempFile("[A]\nX=1\n\n[B]\nZ=1\n");
        var d = new IniDocument(path);
        d.Set(S("A", "New"), "7"); d.Set(S("C", "K"), "v"); d.Save();
        Assert.Equal("[A]\nX=1\nNew=7\n\n[B]\nZ=1\n[C]\nK=v\n", File.ReadAllText(path));
    }

    [Fact]
    public void PreservesUtf8Bom()
    {
        var path = TestEnv.TempFile("[A]\nX=1\n", new System.Text.UTF8Encoding(true));
        var d = new IniDocument(path); d.Set(S("A", "X"), "2"); d.Save();
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
    }

    [Fact]
    public void KeyLookupIsCaseInsensitiveAndFirstSectionWins()
    {
        var path = TestEnv.TempFile("[SystemSettings]\nDetailMode=1\n[Other]\n[SystemSettings]\nDetailMode=0\n");
        Assert.Equal("1", new IniDocument(path).Get("systemsettings", "detailmode"));
    }
}

public class KvCfgTests
{
    [Fact]
    public void SetsValueKeepingWhitespaceStyle()
    {
        var path = TestEnv.TempFile("\"VideoConfig\"\n{\n\t\"setting.ssao_quality\"\t\t\"3\"\n\t\"setting.gamma\"\t\t\"1.0\"\n}\n");
        var s = new ProfileSetting { Locator = new SettingLocator { CfgKey = "setting.ssao_quality" } };
        var d = new KvCfgDocument(path);
        Assert.Equal("3", d.Get(s));
        d.Set(s, "1"); d.Save();
        Assert.Equal("\"VideoConfig\"\n{\n\t\"setting.ssao_quality\"\t\t\"1\"\n\t\"setting.gamma\"\t\t\"1.0\"\n}\n", File.ReadAllText(path));
    }
}

public class PresentMonCsvTests
{
    private const string V2Header = "Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,FrameType,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait";

    private static string Row(string app, int pid, string frameType, double ft, double cpu, double gpu, int sync = 0) =>
        $"{app},{pid},0x1,DXGI,{sync},0,1,Hardware: Independent Flip,{frameType},0.0,{ft:0.###},{cpu:0.###},0.1,1,{gpu:0.###},{gpu:0.###},0";

    [Fact]
    public void PicksDominantProcessAndReadsBusyColumns()
    {
        var lines = new List<string> { V2Header };
        for (int i = 0; i < 100; i++) lines.Add(Row("game.exe", 10, "Application", 8.0, 3.0, 7.5));
        for (int i = 0; i < 20; i++) lines.Add(Row("dwm.exe", 99, "Application", 16.6, 1, 1));
        var d = PresentMonCsv.ParseLines(lines);
        Assert.Equal("game.exe", d.ProcessName);
        Assert.Equal(100, d.Frames.Count);
        Assert.True(d.HasGpuBusy);
        Assert.Equal(7.5, d.Frames[0].GpuBusyMs, 3);
        Assert.Equal(0.792, d.Frames[^1].TimeSec, 3);         // time axis = cumulative frame time (99 intervals × 8 ms)
    }

    [Fact]
    public void DropsGeneratedFramesAndCountsThem()
    {
        var lines = new List<string> { V2Header, Row("g.exe", 1, "Application", 10, 5, 9), Row("g.exe", 1, "AMD_AFMF", 5, 0, 0), Row("g.exe", 1, "NotSet", 10, 5, 9) };
        var d = PresentMonCsv.ParseLines(lines);
        Assert.Equal(2, d.Frames.Count);
        Assert.Equal(1, d.DroppedGeneratedFrames);
    }

    [Fact]
    public void AcceptsLegacyV1Header()
    {
        var lines = new List<string> { "Application,ProcessID,SwapChainAddress,SyncInterval,MsBetweenPresents", "g.exe,1,0x1,0,6.9", "g.exe,1,0x1,0,7.1" };
        var d = PresentMonCsv.ParseLines(lines);
        Assert.Equal(2, d.Frames.Count);
        Assert.False(d.HasGpuBusy);
    }

    [Fact]
    public void RejectsUnknownHeaderWithReadableError()
    {
        var ex = Assert.Throws<InvalidDataException>(() => PresentMonCsv.ParseLines(new[] { "A,B,C", "1,2,3" }));
        Assert.Contains("A,B,C", ex.Message);
    }

    [Fact]
    public void IgnoresTruncatedLastLine()
    {
        var lines = new List<string> { V2Header, Row("g.exe", 1, "Application", 10, 5, 9), "g.exe,1,0x1,DXGI" };
        Assert.Single(PresentMonCsv.ParseLines(lines).Frames);
    }
}

public class ProfileTests
{
    [Fact]
    public void AllBundledProfilesLoadAndValidate()
    {
        var repo = new ProfileRepository(TestEnv.ProfilesDir);
        Assert.Empty(repo.LoadErrors);
        Assert.True(repo.Profiles.Count >= 4);
        foreach (var p in repo.Profiles) foreach (var s in p.Settings) Assert.True(s.Levels.Count >= 2, $"{p.Id}/{s.Id}");
    }

    [Fact]
    public void AntiCheatProfileCannotAllowTier1()
    {
        var p = TestEnv.Profile("fortnite");
        p.AllowedTiers = new() { 1, 2 };
        Assert.Throws<InvalidDataException>(() => p.Validate("test"));
    }

    [Fact]
    public void AntiCheatProfileCannotWriteInstallDir()
    {
        var p = TestEnv.Profile("rocket-league");
        p.Config.Files[0].WriteLocation = "install-dir";
        Assert.Throws<InvalidDataException>(() => p.Validate("test"));
    }

    [Fact]
    public void SpecificProfilesWinOverGenericUnreal()
    {
        var repo = new ProfileRepository(TestEnv.ProfilesDir);
        var g = new GameRecord { Id = "epic:x", Name = "Fortnite", Store = Store.Epic, InstallDir = "x", ExeNames = new() { "FortniteClient-Win64-Shipping.exe" } };
        var matching = repo.Profiles.Where(p => ProfileRepository.Matches(p, g)).Select(p => p.Id).ToList();
        Assert.Equal("fortnite", matching[0]);
        Assert.Contains("ue-generic", matching);
    }
}
