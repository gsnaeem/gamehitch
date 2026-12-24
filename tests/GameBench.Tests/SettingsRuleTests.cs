using GameBench.Core;
using GameBench.Core.Settings;
using GameBench.Platform.SettingsCapture;

namespace GameBench.Tests;

/// <summary>Location rules against an invented user profile and game folders in a temp directory.</summary>
public sealed class SettingsRuleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gb-settings-").FullName;
    private UserFolders Folders => new(Dir("user"), Dir("user/Documents"), Dir("user/Saved Games"), Dir("user/AppData/Local"),
        Dir("user/AppData/Roaming"), Dir("user/AppData/LocalLow"));

    private string Dir(string relative) => Directory.CreateDirectory(Path.Combine(_root, relative)).FullName;

    private string Write(string relative, string content)
    {
        var path = Path.GetFullPath(Path.Combine(_root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class FakeRegistry(Dictionary<string, List<(string, object?)>> keys) : ICurrentUserRegistry
    {
        public IReadOnlyList<(string Name, object? Value)>? Read(string subKey) => keys.GetValueOrDefault(subKey);
    }

    private SettingsCapturer Capturer(ICurrentUserRegistry? registry = null) =>
        new(folders: Folders, registry: registry ?? new FakeRegistry(new()), forbidden: new[] { "Zebediah" });

    private GameRecord Game(string name, string engine = "Unknown", string? install = null) =>
        new() { Id = "test:1", Name = name, Store = Store.Manual, InstallDir = install ?? Dir("games/" + name.Replace(":", "")), Engine = engine };

    private const string Ini = "[ScalabilityGroups]\nsg.ShadowQuality=2\n[SystemSettings]\nResX=1920\n[Display]\nMode=1\n[Rendering]\nQuality=2\n";
    private const string Cvar = "r_mode \"1\"\nGstRender.ShadowQuality 2\n";
    private const string Kv = "\"VideoConfig\"\n{\n \"setting.fullscreen\" \"1\"\n}\n";

    [Theory]
    [InlineData("Apex Legends", "user/Saved Games/Respawn/Apex/local/videoconfig.txt", Kv)]
    [InlineData("Battlefield™ 6", "user/Documents/Battlefield 6/settings/steam/PROFSAVE_profile", Cvar)]
    [InlineData("EA SPORTS FC™ 27", "user/AppData/Local/EA SPORTS FC 27/fcsetup.ini", Ini)]
    [InlineData("Fortnite", "user/AppData/Local/FortniteGame/Saved/Config/WindowsClient/GameUserSettings.ini", Ini)]
    [InlineData("Just Cause 4", "user/Documents/Square Enix/Just Cause 4/LocalData/startup_settings.json", "{\"DisplayVSync\":1}")]
    [InlineData("Mortal Shell", "user/Documents/My Games/MortalShell/Dungeonhaven/Saved/Config/WindowsNoEditor/GameUserSettings.ini", Ini)]
    [InlineData("PlanetSide 2", "games/PlanetSide 2/UserOptions.ini", Ini)]
    [InlineData("Rocket League", "user/Documents/My Games/Rocket League/TAGame/Config/TASystemSettings.ini", Ini)]
    [InlineData("Wolfenstein II", "user/Saved Games/MachineGames/Wolfenstein II The New Colossus/base/Wolfenstein II The New ColossusConfig.local", Cvar)]
    public void EveryGameRuleFindsAndReadsItsFile(string game, string path, string content)
    {
        var record = Game(game);
        Write(path, content);
        var file = Assert.Single(Capturer().Capture(record).Files);
        Assert.Equal(SettingsFileStatus.Read, file.Status);
        Assert.NotEmpty(file.Entries);
        Assert.StartsWith("{", file.Label);
        Assert.DoesNotContain(_root, file.Label);
    }

    [Theory]
    [InlineData("Unreal Engine 4/5", "user/AppData/Local/MyGame/Saved/Config/Windows/GameUserSettings.ini", Ini)]
    [InlineData("Unreal Engine 3", "user/Documents/My Games/My Game/TAGame/Config/XSystemSettings.ini", Ini)]
    [InlineData("Source", "games/My Game/mod/cfg/video.txt", Kv)]
    [InlineData("Unknown", "user/Saved Games/Studio/My Game/base/XConfig.local", Cvar)]
    [InlineData("Frostbite", "user/Documents/My Game/settings/PROFSAVE_profile", Cvar)]
    public void GenericEngineRules(string engine, string path, string content)
    {
        var record = Game("My Game", engine);
        Write(path, content);
        Assert.Equal(SettingsFileStatus.Read, Assert.Single(Capturer().Capture(record).Files).Status);
    }

    [Fact]
    public void UnityPlayerPrefsComeFromTheRegistry()
    {
        var record = Game("My Game", "Unity");
        Write("games/My Game/My Game_Data/app.info", "Studio\nProduct");
        var registry = new FakeRegistry(new()
        {
            [@"Software\Studio\Product"] = new()
            {
                ("Screenmanager Resolution Width_h182942802", 1920), ("UnityGraphicsQuality_h1669003810", 3),
                ("player_name_h1", "SECRET\0"u8.ToArray()), ("unity.cloud_userid_h2", "0123456789abcdef0123456789abcdef"u8.ToArray()),
                ("ShadowBlob_h3", new byte[] { 1, 2, 3 }),
            },
        });
        var file = Assert.Single(Capturer(registry).Capture(record).Files);
        Assert.Equal("{Registry}/Studio/Product", file.Label);
        Assert.Equal(new[] { "Screenmanager Resolution Width", "UnityGraphicsQuality" }, file.Entries.Select(e => e.Key));
        Assert.Equal(3, file.Dropped);
    }

    [Fact]
    public void AccountFoldersDoNotAppearInLabels()
    {
        var record = Game("My Game", "Unreal Engine 4/5");
        Write("user/Documents/My Games/My Game/76561198000000000/Saved/Config/Windows/GameUserSettings.ini", Ini);
        var label = Assert.Single(Capturer().Capture(record).Files).Label;
        Assert.Equal("{Documents}/My Games/My Game/*/Saved/Config/Windows/GameUserSettings.ini", label);
    }

    [Fact]
    public void RulesCannotLeaveTheAllowedFolders()
    {
        Write("outside/secret.ini", Ini);
        var resolver = new RuleResolver(Folders, Array.Empty<string>());
        var game = Game("My Game");
        foreach (var path in new[]
        {
            "{Documents}/../../outside/secret.ini", "{Documents}/..", Path.Combine(_root, "outside", "secret.ini").Replace('\\', '/'),
            "{Temp}/secret.ini", "{Documents}",
        })
            Assert.Empty(resolver.Locate(new FileRule { Path = path }, game));
        Assert.Empty(resolver.Locate(new FileRule { Path = "{InstallDir}/secret.ini" }, game with { InstallDir = @"\\nas\games\x" }));
        Assert.Empty(resolver.Locate(new FileRule { Path = "{InstallDir}/Windows/win.ini" }, game with { InstallDir = @"C:\" }));
    }

    [Fact]
    public void MissingGameGivesAnEmptySnapshotAndPathIdsAreHashed()
    {
        var s = Capturer().Capture(Game("Nothing Here") with { Id = @"manual:C:\Games\Nothing" });
        Assert.Empty(s.Files);
        Assert.StartsWith("hashed:", s.GameId);
    }

    [Fact]
    public void OversizedFilesAreReportedNotRead()
    {
        var record = Game("Fortnite");
        Write("user/AppData/Local/FortniteGame/Saved/Config/WindowsClient/GameUserSettings.ini", new string('a', 3 * 1024 * 1024));
        var file = Assert.Single(Capturer().Capture(record).Files);
        Assert.Equal(SettingsFileStatus.TooLarge, file.Status);
        Assert.Empty(file.Entries);
    }

    [Fact]
    public void CapturingDoesNotTouchTheFile()
    {
        var record = Game("Fortnite");
        var path = Write("user/AppData/Local/FortniteGame/Saved/Config/WindowsClient/GameUserSettings.ini", Ini);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);   // the game has it open
        var file = Assert.Single(Capturer().Capture(record).Files);
        Assert.Equal(SettingsFileStatus.Read, file.Status);
        Assert.Equal(stamp, file.ModifiedUtc);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
