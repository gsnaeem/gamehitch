using System.IO.Pipelines;
using System.Text.Json;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Platform;
using GameHitch.Platform.Changes;
using GameHitch.Platform.Config;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GameHitch.Tests;

/// <summary>
/// A suggestion from the MCP server to the player's click in the app, with the real readers and the real settings table,
/// on an invented game whose folders are all in a temp folder. No real game, folder or registry is touched.
/// </summary>
[Collection("Shared settings file")]
public sealed class ChangesInAppTests : TempDirTest
{
    private sealed class NoRegistry : ICurrentUserRegistry
    {
        public IReadOnlyList<(string Name, object? Value)>? Read(string subKey) => null;
    }

    private sealed class NoStartup : IStartup { public bool Enabled => false; public void Set(bool on) { } }
    private sealed class NoKeys : IHotkey
    {
        public event Action? Pressed { add { } remove { } }
        public string? Current => null;
        public string? Register(string hotkey) => null;
        public void Unregister() { }
        public void Dispose() { }
    }

    private const string Original = "[ScalabilityGroups]\r\nsg.ShadowQuality=3\r\nsg.ResolutionQuality=100.000000\r\n";

    private readonly UserFolders _folders;
    private readonly GameRecord _game;
    private readonly List<string> _running = new();
    private readonly string _file;

    public ChangesInAppTests()
    {
        var user = Path.Combine(Dir, "user");
        _folders = new UserFolders(user, Path.Combine(user, "Documents"), null, null, null, null);
        var config = Directory.CreateDirectory(Path.Combine(user, "Documents", "My Games", "Invented Racer", "Game", "Saved", "Config", "Windows")).FullName;
        _file = Path.Combine(config, "GameUserSettings.ini");
        File.WriteAllText(_file, Original);
        _game = new GameRecord
        {
            Id = "manual:changes-" + Guid.NewGuid().ToString("N")[..8], Name = "Invented Racer", Store = Store.Manual,
            InstallDir = Directory.CreateDirectory(Path.Combine(Dir, "install")).FullName, ExeNames = new() { "racer.exe" }, Engine = "Unreal Engine",
        };
    }

    private AppServices Services() => new(new Outside
    {
        Hotkey = () => new NoKeys(), Startup = () => new NoStartup(), Games = () => new() { _game },
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
        Direct = () => true, PendingSignOut = () => false, Capture = _ => _ => Task.FromResult<ICaptureHost>(new FakeHost()),
        Folders = _folders, Registry = new NoRegistry(), RunningPrograms = () => _running,
        Agents = () => new AgentConnector(AgentRoots.Empty(), new RealProcessRunner(), @"C:\Test\GameHitch.exe"),
    });

    /// <summary>The MCP side, built the way it is built on a PC but on the fake folders: a separate object graph that shares
    /// only GameHitch's data folder with the app.</summary>
    private SettingProposals Proposals(RecordingQueries queries, Func<bool> enabled) => new(queries, () => new[] { _game },
        new SettingChanges(new ChangeStore(AppPaths.Root), Core.Settings.Tuning.DefaultTuning.Table,
            game => GameCapturer.For(game, ProfileRepository.Installed().Profiles, new UserChoiceStore(AppPaths.Root), null, _folders, new NoRegistry()),
            enabled, running: () => _running));

    [Fact]
    public async Task ASuggestionThroughMcpIsAppliedOnlyByTheClickAndCanBeUndone()
    {
        var saved = AppSettings.Load();
        var changesFolder = Path.Combine(AppPaths.Root, "changes");
        string? later = null;
        try
        {
            if (Directory.Exists(changesFolder)) Directory.Delete(changesFolder, true);
            var store = new RecordingStore(Path.Combine(Dir, "recordings"));
            var recording = Settled.Add(store, _game, 1);
            var queries = new RecordingQueries(store.Root);
            var services = Services();
            services.Settings.AllowSettingChanges = false;
            await services.RescanAsync();
            var changes = new ShellViewModel(services, new NoNotice(), new FactsCache(Path.Combine(Dir, "facts.json"))).Changes;

            bool on = false;
            var proposals = Proposals(queries, () => on);
            Pipe toServer = new(), toClient = new();
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), McpHost.Options(queries, proposals));
            _ = server.RunAsync(stop.Token);
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: stop.Token);
            async Task<(bool Error, string Text)> Suggest(string value)
            {
                var result = await client.CallToolAsync("propose_setting_change", new Dictionary<string, object?>
                {
                    ["section"] = "ScalabilityGroups", ["key"] = "sg.ShadowQuality", ["value"] = value, ["id"] = recording.Id,
                }, cancellationToken: stop.Token);
                return (result.IsError == true, ((TextContentBlock)result.Content[0]).Text);
            }

            var off = await Suggest("2");
            Assert.True(off.Error);
            Assert.Contains("turned off", off.Text);
            Assert.False(Directory.Exists(changesFolder));

            on = true;
            services.Settings.AllowSettingChanges = true;
            var snapshot = services.Capturer(_game).Capture(_game);
            new CapturedSettings("racer.exe", snapshot, snapshot, null, SettingsDigest.Digest(snapshot, null)).Write(Path.Combine(store.Root, recording.Id));
            var got = await client.CallToolAsync("get_settings", new Dictionary<string, object?> { ["id"] = recording.Id }, cancellationToken: stop.Token);
            Assert.Contains("\"key\":\"sg.ShadowQuality\"", ((TextContentBlock)got.Content[0]).Text);

            var ok = await Suggest("2");
            Assert.False(ok.Error, ok.Text);
            var answer = JsonDocument.Parse(ok.Text).RootElement;
            Assert.False(answer.GetProperty("applied").GetBoolean());
            Assert.DoesNotContain(Dir.Replace("\\", "\\\\"), ok.Text);
            Assert.Equal(Original, File.ReadAllText(_file));

            await changes.RefreshAsync();
            var card = changes.Pending!;
            Assert.Equal(("Shadows", _file), (card.Name, card.File));
            Assert.True(card.CanApply, card.Status);
            Assert.NotEqual(card.From, card.To);

            _running.Add("racer");
            await changes.RefreshAsync();
            Assert.False(changes.Pending!.CanApply);
            await changes.ApplyAsync(changes.Pending);
            Assert.Equal(Original, File.ReadAllText(_file));
            await changes.ApplyAsync(card);                              // the card as it was before the game started
            Assert.Equal(Original, File.ReadAllText(_file));

            _running.Clear();
            await changes.RefreshAsync();
            await changes.ApplyAsync(changes.Pending);
            var applied = Original.Replace("ShadowQuality=3", "ShadowQuality=2");
            Assert.Equal(applied, File.ReadAllText(_file));
            Assert.Null(changes.Pending);
            var row = Assert.Single(changes.History);
            Assert.True(row.CanUndo);
            Assert.Equal(_file, row.File);
            Assert.True(changes.ShowNav);

            later = "set-kept-" + Guid.NewGuid().ToString("N")[..8];
            Synth.WriteCsv(services.Store.CsvPath(later), new[] { new Synth.Segment(30, 9.0, 4.0) }, app: "racer.exe", pid: 7);
            services.Store.Save(new RecordingMeta { Id = later, CreatedUtc = DateTime.UtcNow.AddSeconds(1), GameId = _game.Id, GameName = _game.Name });
            await changes.CheckKeptAsync(later);
            row = Assert.Single(changes.History);
            Assert.Equal("The game kept it.", row.Note);

            await changes.UndoAsync(row);
            Assert.Equal(Original, File.ReadAllText(_file));
            Assert.False(Assert.Single(changes.History).CanUndo);
        }
        finally
        {
            saved.Save();
            if (later is not null) new RecordingStore().Delete(later);
            if (Directory.Exists(changesFolder)) Directory.Delete(changesFolder, true);
        }
    }
}
