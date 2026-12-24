using System.Net;
using System.Text;
using GameBench.Core;
using GameBench.Core.Settings;
using GameBench.Platform.SettingsCapture;

namespace GameBench.Tests;

/// <summary>The catalogue, "find it for me" and manual choice. Every catalogue entry here is invented.</summary>
public sealed class SettingsCatalogueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gb-catalogue-").FullName;
    private UserFolders Folders => new(Dir("user"), Dir("user/Documents"), Dir("user/Saved Games"), Dir("user/AppData/Local"),
        Dir("user/AppData/Roaming"), Dir("user/AppData/LocalLow"));

    private const string Ini = "[Video]\nWidth=1920\nHeight=1080\nShadowQuality=2\nVSync=1\n";

    private const string Manifest = """
        "Invented Game: Deluxe":
          files:
            "<winLocalAppData>/Invented/<storeUserId>":
              tags:
                - config
              when:
                - os: windows
            "<winDocuments>/Invented/Saves":
              tags:
                - save
            "<xdgConfig>/invented":
              tags:
                - config
              when:
                - os: linux
          installDir:
            InventedDir: {}
          registry:
            HKEY_CURRENT_USER/Software/Invented/Game:
              tags:
                - config
          steam:
            id: 111
          id:
            steamExtra:
              - 112
        Invented Alias:
          alias: "Invented Game: Deluxe"
        Twin One:
          files:
            "<base>/twin.ini":
              tags:
                - config
          installDir:
            SharedDir: {}
        Twin Two:
          installDir:
            SharedDir: {}
        Same Name:
          files:
            "<base>/a.ini":
              tags:
                - config
          steam:
            id: 500
        "Same Name!":
          files:
            "<base>/b.ini":
              tags:
                - config
        Mac Only:
          files:
            "<home>/Library/x":
              tags:
                - config
              when:
                - os: mac
                  store: steam
        Store Only:
          files:
            "<base>/s.ini":
              tags:
                - config
              when:
                - store: steam

        """;

    private static string Text => Manifest.Replace("\r\n", "\n");

    private string Dir(string relative) => Directory.CreateDirectory(Path.Combine(_root, relative)).FullName;

    private string Write(string relative, string content)
    {
        var path = Path.GetFullPath(Path.Combine(_root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private GameRecord Game(string name, Store store = Store.Manual, string appId = "", string? folder = null) =>
        new() { Id = "test:" + appId, Name = name, Store = store, StoreAppId = appId, InstallDir = Dir("games/" + (folder ?? "g")) };

    private sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Ok(string body)
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        r.Headers.TryAddWithoutValidation("ETag", "W/\"v1\"");
        return r;
    }

    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private LudusaviCatalogue Catalogue(HttpMessageHandler server, CatalogueLimits? limits = null) =>
        new(Dir("data"), server, limits ?? new CatalogueLimits(MinGames: 1), () => _now);

    private async Task<LudusaviCatalogue> Loaded()
    {
        var c = Catalogue(new Server(_ => Ok(Text)));
        Assert.Equal(CatalogueRefresh.Updated, await c.RefreshAsync(true, () => false));
        return c;
    }

    private sealed class NoRegistry : ICurrentUserRegistry
    {
        public IReadOnlyList<(string Name, object? Value)>? Read(string subKey) => null;
    }

    private SettingsCapturer Capturer(LudusaviCatalogue? catalogue = null, LocationRules? rules = null, ICurrentUserRegistry? registry = null) =>
        new(rules ?? new LocationRules(), Folders, registry ?? new NoRegistry(), new[] { "Zebediah" }, new UserChoiceStore(Dir("data")), catalogue);

    // ---- parsing and matching

    [Fact]
    public void OnlyWindowsConfigEntriesAreIndexed()
    {
        var index = LudusaviParser.Parse(new StringReader(Text))!;
        Assert.Equal(new[] { "Invented Game: Deluxe", "Same Name", "Same Name!", "Store Only", "Twin One" },
            index.Games.Select(g => g.Title).Order(StringComparer.Ordinal));
        var game = index.Games.Single(g => g.Title.StartsWith("Invented"));
        Assert.Equal(new[] { "<winLocalAppData>/Invented/<storeUserId>" }, game.Paths);
        Assert.Equal(new[] { "HKEY_CURRENT_USER/Software/Invented/Game" }, game.RegistryKeys);
        Assert.Equal(new[] { "111", "112" }, game.SteamIds);
        Assert.Contains("shareddir", index.AmbiguousDirs);
        Assert.Contains("samename", index.AmbiguousTitles);
    }

    [Fact]
    public async Task MatchesByStoreIdThenFolderThenTitleAndRefusesAmbiguity()
    {
        var c = await Loaded();
        string? Title(GameRecord g) => c.Match(g)?.Title;
        Assert.Equal("Invented Game: Deluxe", Title(Game("whatever", Store.Steam, "112")));
        Assert.Equal("Invented Game: Deluxe", Title(Game("whatever", folder: "InventedDir")));
        Assert.Equal("Invented Game: Deluxe", Title(Game("Invented Game™ - Deluxe")));
        Assert.Equal("Invented Game: Deluxe", Title(Game("Invented Alias")));
        Assert.Null(Title(Game("unknown", folder: "SharedDir")));               // two games install there
        Assert.Null(Title(Game("Same Name")));                                  // two games are called that
        Assert.Null(Title(Game("Invented Game: Deluxe", Store.Steam, "999")));  // same title, different Steam id
        Assert.Null(Title(Game("No Such Game")));
    }

    [Theory]
    [InlineData("<winDocuments>/A/B.ini", "{Documents}/A/B.ini")]
    [InlineData("<home>/AppData/LocalLow/Studio/Game", "{LocalLow}/Studio/Game")]
    [InlineData("<home>/Saved Games/A", "{SavedGames}/A")]
    [InlineData("<winLocalAppData>/A/<storeUserId>/c.ini", "{LocalAppData}/A/*/c.ini")]
    [InlineData("<base>", "{InstallDir}")]
    [InlineData("<winDocuments>/../../Windows/win.ini", null)]
    [InlineData("<winDocuments>/A/..", null)]
    [InlineData("<winDocuments>", null)]
    [InlineData("<home>/*", null)]
    [InlineData("<winAppData>/*/*", null)]
    [InlineData("C:/Windows/win.ini", null)]
    [InlineData("//nas/share/x.ini", null)]
    [InlineData("\\\\.\\PhysicalDrive0", null)]
    [InlineData("<winProgramData>/A/x.ini", null)]
    [InlineData("<winDir>/win.ini", null)]
    [InlineData("<root>/userdata/x", null)]
    [InlineData("<winDocuments>/<osUserName>/x.ini", null)]
    [InlineData("<winDocuments>/{Project}/x.ini", null)]
    [InlineData("<winDocuments>/A/**/x.ini", null)]
    [InlineData("<winDocuments>/A/x.ini:stream", null)]
    [InlineData("<winDocuments>/a/b/c/d/e/f/g/h/i/j/k", null)]
    [InlineData("<winDocuments>x/A", null)]
    public void CataloguePathsAreTranslatedOrRefused(string catalogued, string? expected) =>
        Assert.Equal(expected, LudusaviCatalogue.ToRulePath(catalogued));

    [Theory]
    [InlineData("HKEY_CURRENT_USER/Software/Studio/Game", @"Software\Studio\Game")]
    [InlineData("HKEY_LOCAL_MACHINE/SOFTWARE/Studio/Game", null)]
    [InlineData("HKEY_CURRENT_USER/Software/Microsoft/Windows", null)]
    [InlineData("HKEY_CURRENT_USER/Software", null)]
    [InlineData("HKEY_CURRENT_USER/Software/Studio", @"Software\Studio")]
    [InlineData("HKEY_CURRENT_USER/Software/Studio/*", null)]
    public void RegistryEntriesMustBeInTheUsersSoftwareKey(string catalogued, string? expected) =>
        Assert.Equal(expected, LudusaviCatalogue.ToUserSubKey(catalogued));

    [Fact]
    public void BrokenManifestsAreRefused()
    {
        Assert.Null(LudusaviParser.Parse(new StringReader("<html><body>Not found</body></html>\n")));
        Assert.Null(LudusaviParser.Parse(new StringReader("")));
        Assert.Null(LudusaviParser.Parse(new StringReader(string.Concat(Enumerable.Repeat("\t\"unterminated\n", 50)))));
        Assert.Throws<InvalidDataException>(() => LudusaviParser.Parse(new StringReader(Text + "Cut Off:\n  files:\n    \"<ba")));
        // One enormous line is dropped without being buffered; the rest still parses.
        var huge = LudusaviParser.Parse(new StringReader(Text + new string('x', 10_000_000) + "\n"));
        Assert.Equal(5, huge!.Games.Count);
    }

    // ---- download

    [Fact]
    public async Task DownloadSendsNothingAboutTheUserAndRefreshesWeeklyWithTheETag()
    {
        bool changed = true;
        var server = new Server(_ => changed ? Ok(Text) : new HttpResponseMessage(HttpStatusCode.NotModified));
        var c = Catalogue(server);
        Assert.Equal(CatalogueRefresh.Updated, await c.RefreshAsync(true, () => false));
        var sent = Assert.Single(server.Requests);
        Assert.Equal(LudusaviCatalogue.Url, sent.RequestUri!.ToString());
        Assert.StartsWith("https://", LudusaviCatalogue.Url);
        Assert.Equal(new[] { "User-Agent" }, sent.Headers.Select(h => h.Key));
        Assert.Equal("GameBench/1", sent.Headers.UserAgent.ToString());

        _now = _now.AddDays(6);
        Assert.Equal(CatalogueRefresh.NotDue, await c.RefreshAsync(true, () => false));
        _now = _now.AddDays(2);
        changed = false;
        Assert.Equal(CatalogueRefresh.Unchanged, await c.RefreshAsync(true, () => false));
        Assert.Equal("W/\"v1\"", server.Requests[1].Headers.IfNoneMatch.Single().ToString());
    }

    [Fact]
    public async Task NoNetworkOrABadDownloadKeepsThePreviousCopy()
    {
        var good = await Loaded();
        var offline = new Server(_ => throw new HttpRequestException("offline"));
        foreach (var server in new[]
                 {
                     offline, new Server(_ => Ok("garbage\n")), new Server(_ => Ok(Text[..^20])),
                     new Server(_ => new HttpResponseMessage(HttpStatusCode.Found)),
                     new Server(_ => Ok("Tiny:\n  files:\n    \"<base>/x.ini\":\n      tags:\n        - config\n")),   // shrank too far
                 })
        {
            _now = _now.AddDays(8);
            Assert.Equal(CatalogueRefresh.Failed, await Catalogue(server).RefreshAsync(true, () => false));
            Assert.Equal(5, Catalogue(server).Load()!.Games.Count);
        }
        _now = _now.AddDays(8);
        Assert.Equal(CatalogueRefresh.Failed, await Catalogue(new Server(_ => Ok(Text)), new CatalogueLimits(MaxDownloadBytes: 100, MinGames: 1))
            .RefreshAsync(true, () => false));
    }

    [Fact]
    public async Task OfflineWithNoCopySkipsTheLayerAndOffOrRecordingSendsNothing()
    {
        var server = new Server(_ => throw new HttpRequestException("offline"));
        var c = Catalogue(server);
        Assert.Equal(CatalogueRefresh.Disabled, await c.RefreshAsync(false, () => false));
        Assert.Equal(CatalogueRefresh.Recording, await c.RefreshAsync(true, () => true));
        Assert.Empty(server.Requests);
        Assert.Equal(CatalogueRefresh.Failed, await c.RefreshAsync(true, () => false));
        Assert.Null(c.Match(Game("Invented Alias")));
        Assert.Empty(Capturer(c).Capture(Game("Invented Alias")).Files);

        int asked = 0;                                                      // a recording starts mid-download
        _now = _now.AddDays(2);
        Assert.Equal(CatalogueRefresh.Recording, await Catalogue(new Server(_ => Ok(Text))).RefreshAsync(true, () => ++asked > 1));
    }

    // ---- folder entries and layer order

    [Fact]
    public async Task AFolderEntryKeepsTheFilesWithTheMostGraphicsSettings()
    {
        var c = await Loaded();
        const string at = "user/AppData/Local/Invented/76561198000000000/";
        Write(at + "video.ini", Ini);
        Write(at + "My Secret Folder/extra.cfg", "r_shadows 1\nr_width 800\nr_vsync 0\n");
        Write(at + "one.ini", "[A]\nWidth=1\n");
        Write(at + "save.json", "{\"gold\": 5, \"hero\": \"SECRET\"}");
        Write(at + "blob.ini", "\0\0\0\u0001");
        Write(at + "backup/video.ini", Ini);

        var s = Capturer(c).Capture(Game("Invented Alias"));
        Assert.Equal(DiscoveryMethod.Catalogue, s.Method);
        Assert.Equal(new[] { "{LocalAppData}/Invented/*/*/extra.cfg", "{LocalAppData}/Invented/*/video.ini" }, s.Files.Select(f => f.Label));
        Assert.DoesNotContain("SECRET", SnapshotBuilder.ToJson(s), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UsersChoiceBeatsRulesWhichBeatTheCatalogue()
    {
        var c = await Loaded();
        var game = Game("Invented Alias");
        Write("user/AppData/Local/Invented/1/video.ini", Ini);
        var rules = LocationRules.Parse("""{"games":[{"id":"x","names":["inventedalias"],"files":[{"path":"{Documents}/rule.ini","format":"Ini"}]}]}""");

        Assert.Equal(DiscoveryMethod.Catalogue, Capturer(c, rules).Capture(game).Method);        // rule file missing
        Write("user/Documents/rule.ini", Ini);
        Assert.Equal(DiscoveryMethod.KnownGameRule, Capturer(c, rules).Capture(game).Method);

        var capturer = Capturer(c, rules);
        var check = capturer.CheckFile(game, Write("user/Documents/mine.ini", Ini));
        Assert.True(check.Usable);
        capturer.Remember(game, new[] { check.Choice! });
        var chosen = Capturer(c, rules).Capture(game);
        Assert.Equal(DiscoveryMethod.UserChoice, chosen.Method);
        Assert.Equal("{Documents}/mine.ini", Assert.Single(chosen.Files).Label);

        capturer.Forget(game);
        Assert.Equal(DiscoveryMethod.KnownGameRule, Capturer(c, rules).Capture(game).Method);
    }

    // ---- manual

    [Fact]
    public void ManualChoiceSaysWhyAFileCannotBeUsed()
    {
        var capturer = Capturer();
        var game = Game("Manual Game");
        FileProblem Problem(string relative, byte[] content)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            var check = capturer.CheckFile(game, path);
            Assert.False(check.Usable);
            Assert.Null(check.Choice);
            Assert.NotEmpty(check.Message);
            return check.Problem;
        }
        var random = new byte[4096];
        new Random(1).NextBytes(random);
        Assert.Equal(FileProblem.Encrypted, Problem("user/Documents/enc.cfg", random));
        Assert.Equal(FileProblem.Binary, Problem("user/Documents/bin.cfg", Enumerable.Range(0, 600).Select(i => (byte)(i % 3)).ToArray()));
        Assert.Equal(FileProblem.TooLarge, Problem("user/Documents/big.ini", new byte[3 * 1024 * 1024]));
        Assert.Equal(FileProblem.NoGraphicsSettings, Problem("user/Documents/chat.ini", Encoding.UTF8.GetBytes("[A]\nNickname=x\n")));
        Assert.Equal(FileProblem.OutsideAllowedFolders, Problem("outside/v.ini", Encoding.UTF8.GetBytes(Ini)));
        Assert.Equal(FileProblem.NotFound, capturer.CheckFile(game, Path.Combine(Dir("user/Documents"), "no.ini")).Problem);
        Assert.Equal(FileProblem.OutsideAllowedFolders, capturer.CheckFile(game, @"\\nas\share\v.ini").Problem);
        Assert.Equal(FileProblem.OutsideAllowedFolders, capturer.CheckFile(game, "v.ini").Problem);
    }

    [Fact]
    public void TheSharedRuleHoldsNoValuesOrNames()
    {
        var capturer = Capturer();
        var game = Game("Invented", Store.Steam, "4242");
        var path = Write("user/Documents/Studio/Profiles/SECRETPERSONA/Zebediah/76561198000000000/Zebediah.ini", Ini);
        capturer.Remember(game, new[] { capturer.CheckFile(game, path).Choice! });

        var shared = capturer.ShareRule(game)!;
        Assert.Contains("{Documents}/Studio/Profiles/*/*/*/*.ini", shared);
        Assert.Contains("4242", shared);
        foreach (var secret in new[] { "SECRET", "Zebediah", "76561198", "1920", _root })
            Assert.DoesNotContain(secret, shared, StringComparison.OrdinalIgnoreCase);
        Assert.Null(capturer.ShareRule(Game("Other", Store.Steam, "1")));
    }

    // ---- find it for me

    [Fact]
    public void FindItRanksTheFileWhoseGraphicsSettingsChanged()
    {
        var capturer = Capturer();
        var game = Game("Obscure Game", folder: "Obscure Game");
        var video = Write("user/Documents/My Games/Obscure Game/video.ini", Ini);
        var other = Write("user/AppData/Local/Obscure Game/window.ini", "[W]\nWidth=100\nHeight=100\nVSync=0\n");
        Write("user/AppData/Local/Obscure Game/untouched.ini", Ini);
        var stranger = Write("user/AppData/Local/SomeApp/state.json", "{\"width\": 1}");
        var before = capturer.StartFind(game);

        File.WriteAllText(video, Ini.Replace("ShadowQuality=2", "ShadowQuality=3").Replace("VSync=1", "VSync=0"));
        File.WriteAllText(other, "[W]\nWidth=100\nHeight=100\nVSync=0\n\n");     // saved again, nothing different
        File.WriteAllText(stranger, "{\"width\": 2}");
        var found = capturer.FinishFind(game, before);

        Assert.Equal(new[] { video, other }, found.Select(f => f.Path));
        Assert.Equal(2, found[0].ChangedKeys);
        Assert.Equal("{Documents}/My Games/Obscure Game/video.ini", found[0].Choice.Path);
        capturer.Remember(game, new[] { found[0].Choice });
        Assert.Equal(DiscoveryMethod.UserChoice, capturer.Capture(game).Method);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }
}
