using System.IO;
using GameBench.App;
using GameBench.Core.Analysis;
using GameBench.Core.Settings;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

public class HomeCompareTests : IDisposable
{
    private sealed class FakeKeys : IHotkey
    {
        public bool Taken;
        public event Action? Pressed { add { } remove { } }
        public string? Current { get; private set; }
        public string? Register(string hotkey) { if (Taken) return "taken"; Current = hotkey; return null; }
        public void Unregister() => Current = null;
        public void Dispose() { }
    }
    private sealed class Silent : ISounds { public void Play(Cue cue, int volume) { } }
    private sealed class NoStartup : IStartup { public bool Enabled => false; public void Set(bool on) { } }

    private readonly FakeKeys _keys = new();
    private readonly List<string> _ids = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "gb-hc-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    private AppServices Services() => new(new Outside
    {
        Hotkey = () => _keys, Sounds = () => new Silent(), Startup = () => new NoStartup(),
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(2560, 1440, 165, 165, "d")),
        Direct = () => true, PendingSignOut = () => false,
    });

    public void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        try { File.Delete(_cache); } catch { }
    }

    private RecordingMeta SaveRun(RecordingStore store, string game, DateTime utc, double durationSec = 60,
                                  double gpuMs = 8.0, double cpuMs = 5.0, double spikeEvery = 0, double spikeMs = 0,
                                  double refreshHz = 165, double capMs = 0, GameSettingsSnapshot? settings = null)
    {
        var id = "hc-" + Guid.NewGuid().ToString("N")[..10];
        _ids.Add(id);
        var exe = game.ToLowerInvariant().Replace(" ", "") + ".exe";
        if (capMs > 0)
        {
            var csv = store.CsvPath(id);
            using var w = new StreamWriter(csv);
            w.WriteLine(Synth.Header);
            for (double t = 0; t < durationSec; t += capMs / 1000.0)
                w.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{exe},100,0x1,DXGI,0,0,1,Hardware: Independent Flip,Application,0,{capMs:0.###},{cpuMs:0.###},0,1,{gpuMs:0.###},{gpuMs:0.###},0,{capMs + 4:0.##}"));
        }
        else
        {
            Synth.WriteCsv(store.CsvPath(id),
                new[] { new Synth.Segment(durationSec, gpuMs, cpuMs, SpikeEverySec: spikeEvery, SpikeMs: spikeMs) },
                app: exe, pid: 100);
        }
        var meta = new RecordingMeta
        {
            Id = id, CreatedUtc = utc, GameId = "test:" + game, GameName = game,
            Process = exe, Pid = 100, Swap = "0x1",
            DurationSec = durationSec, RefreshHz = refreshHz,
        };
        store.Save(meta);
        if (settings is not null)
            new GameBench.Platform.Recording.CapturedSettings(meta.Process, settings, settings, null,
                GameBench.Platform.SettingsCapture.SettingsDigest.Digest(settings, null)).Write(Path.Combine(store.Root, id));
        return meta;
    }

    [Fact]
    public void FrameWindowIsSharedAndExpandsOnlyForLongStutters()
    {
        Assert.Equal(0.5, CompareFrameWindow.ChooseWindowSec(null, null));
        Assert.Equal(0.5, CompareFrameWindow.ChooseWindowSec(new Spike(10, 60, 1, 2, ""), null));
        Assert.Equal(0.8, CompareFrameWindow.ChooseWindowSec(new Spike(10, 550, 1, 2, ""), new Spike(20, 40, 1, 2, "")));
        Assert.Equal(CompareFrameWindow.MaxSec, CompareFrameWindow.ChooseWindowSec(new Spike(10, 5000, 1, 2, ""), null));
    }

    [Fact]
    public void HomeSmoothnessAndHotkeyErrorState()
    {
        Assert.Contains("Reading", Words.HomeSmoothness(null));
        Assert.Equal("Smooth throughout, with no stutters.", Words.HomeSmoothness(new Facts("k", 120, 100, 0, 0, LimiterKind.Gpu, Confidence.High)));
        Assert.Equal("Mostly smooth, with 1 stutter.", Words.HomeSmoothness(new Facts("k", 120, 100, 1, 0.2, LimiterKind.Cpu, Confidence.High)));
        Assert.Contains("Frequent stutters", Words.HomeSmoothness(new Facts("k", 120, 90, 20, 4.0, LimiterKind.Cpu, Confidence.High)));
        Assert.Contains("1 stutter", Words.HomeSmoothness(new Facts("k", 120, 90, 1, 6.0, LimiterKind.Cpu, Confidence.High)));

        _keys.Taken = true;
        var shell = new ShellViewModel(Services(), new NoNotice(), new FactsCache(_cache));
        Assert.True(shell.Home.HasHotkeyError);
        Assert.Equal("Choose a new hotkey in Settings", shell.Home.Instruction);
        Assert.Equal("--", shell.Home.LiveFps);
        Assert.Equal("--", shell.Home.LiveLowest);
    }

    [Fact]
    public async Task HomeOtherGamesShareOnePaceRulerScale()
    {
        var services = Services();
        var tag = Guid.NewGuid().ToString("N")[..6];
        var future = DateTime.UtcNow.AddDays(30);
        SaveRun(services.Store, "Alpha " + tag, future, gpuMs: 12, cpuMs: 5, refreshHz: 165);
        SaveRun(services.Store, "Beta " + tag, future.AddMinutes(-10), gpuMs: 4.5, cpuMs: 4, refreshHz: 165);
        SaveRun(services.Store, "Gamma " + tag, future.AddMinutes(-20), gpuMs: 14, cpuMs: 6, refreshHz: 165);

        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        await shell.Library.ReloadAsync();
        await shell.Library.Indexed;

        Assert.Equal("Alpha " + tag, shell.Home.LatestGameName);
        Assert.Contains(shell.Home.OtherGames, g => g.Name == "Beta " + tag);
        Assert.Contains(shell.Home.OtherGames, g => g.Name == "Gamma " + tag);
        Assert.All(shell.Home.OtherGames, g => Assert.Equal(shell.Home.HomeRulerMax, g.RulerMax));
        Assert.True(shell.Home.HomeRulerMax >= shell.Home.OtherGames.Max(g => g.Avg));
    }

    [Fact]
    public async Task ComparePutsOlderAsBeforeWhetherOpenedFromOlderOrNewer()
    {
        var services = Services();
        var now = DateTime.UtcNow;
        var older = SaveRun(services.Store, "Racer", now.AddHours(-2), gpuMs: 10, cpuMs: 5, spikeEvery: 15, spikeMs: 70);
        var newer = SaveRun(services.Store, "Racer", now.AddHours(-1), gpuMs: 7, cpuMs: 5);

        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        await shell.Library.ReloadAsync();

        shell.Compare.Open(newer.Id);
        await shell.Compare.Pending;
        Assert.Equal(older.Id, shell.Compare.First!.Row.Meta.Id);
        Assert.Equal(newer.Id, shell.Compare.Second!.Row.Meta.Id);

        shell.Compare.Open(older.Id);
        await shell.Compare.Pending;
        Assert.Equal(older.Id, shell.Compare.First!.Row.Meta.Id);
        Assert.Equal(newer.Id, shell.Compare.Second!.Row.Meta.Id);

        // Fair strips use the exact same duration scale; Before picked its longest stutter, After picked a typical moment.
        Assert.True(shell.Compare.HasBeforeStrip);
        Assert.True(shell.Compare.HasAfterStrip);
        Assert.Equal(500, shell.Compare.StripDurationMs);
        Assert.StartsWith("Longest stutter", shell.Compare.BeforeStripLabel);
        Assert.StartsWith("Typical moment", shell.Compare.AfterStripLabel);
        // Real minutes on the chart X axis (not percent).
        Assert.Equal("1:00", shell.Compare.Chart!.XLabel(60));
    }

    [Fact]
    public async Task CompareShowsAllCautionsWithoutClaimingCausation()
    {
        var services = Services();
        var now = DateTime.UtcNow;
        var capA = SaveRun(services.Store, "Alpha", now.AddHours(-2), durationSec: 30, gpuMs: 3, cpuMs: 3, capMs: 1000.0 / 120);
        var capB = SaveRun(services.Store, "Beta", now.AddHours(-1), durationSec: 120, gpuMs: 3, cpuMs: 3, capMs: 1000.0 / 144);

        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        await shell.Library.ReloadAsync();

        shell.Compare.Open(capB.Id);
        shell.Compare.First = shell.Compare.Choices.Single(c => c.Row.Meta.Id == capA.Id);
        shell.Compare.Second = shell.Compare.Choices.Single(c => c.Row.Meta.Id == capB.Id);
        await shell.Compare.Pending;

        Assert.Contains(shell.Compare.Cautions, c => c.Contains("two different games"));
        Assert.Contains(shell.Compare.Cautions, c => c.Contains("very different lengths"));
        Assert.Contains(shell.Compare.Cautions, c => c.Contains("frame rate limit"));
        Assert.Contains(shell.Compare.PcAndStutters, r => r.Name == "Stutters per minute");

        // Same game with several settings changed at once.
        var s1 = Settled.Snapshot(("ShadowQuality", "3"), ("TextureQuality", "3"));
        var s2 = Settled.Snapshot(("ShadowQuality", "1"), ("TextureQuality", "1"));
        var g1 = SaveRun(services.Store, "Gamma", now.AddMinutes(-30), durationSec: 60, gpuMs: 10, cpuMs: 5, settings: s1);
        var g2 = SaveRun(services.Store, "Gamma", now.AddMinutes(-10), durationSec: 60, gpuMs: 7, cpuMs: 5, settings: s2);
        await shell.Library.ReloadAsync();
        shell.Compare.Open(g2.Id);
        await shell.Compare.Pending;

        Assert.Contains(shell.Compare.Cautions, c => c.Contains("2 settings changed at once"));
        Assert.DoesNotContain("caused", shell.Compare.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("because", shell.Compare.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompareHeadlineUsesPlainWordsAndNoCausation()
    {
        Assert.Equal("Faster and more even after: up 37 FPS.", Words.CompareHeadline(122, 159, 0.7, 0.1));
        Assert.Equal("Slower and less even after: down 20 FPS.", Words.CompareHeadline(100, 80, 0.5, 2.0));
        Assert.Equal("About the same frame rate, with about as many stutters.", Words.CompareHeadline(100, 101, 0.5, 0.6));
    }
}
