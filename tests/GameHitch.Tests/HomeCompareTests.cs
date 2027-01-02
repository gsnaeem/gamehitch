using System.IO;
using GameHitch.App;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Summary;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

[Collection("Shared settings file")]   // one at a time: they load and save the same file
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
            new GameHitch.Platform.Recording.CapturedSettings(meta.Process, settings, settings, null,
                GameHitch.Platform.SettingsCapture.SettingsDigest.Digest(settings, null)).Write(Path.Combine(store.Root, id));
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
    public void HotkeyErrorStateAndTraceScaleRules()
    {
        _keys.Taken = true;
        var shell = new ShellViewModel(Services(), new NoNotice(), new FactsCache(_cache));
        Assert.True(shell.Home.HasHotkeyError);
        Assert.Equal("Choose a new hotkey in Settings", shell.Home.Instruction);
        Assert.Equal("–", shell.Home.LiveFps);
        Assert.Equal("–", shell.Home.LiveLowest);

        double?[] nearData = { 120, 130, null, 110 };
        var maxNear = TraceLine.ScaleMax(nearData, 0, 165);
        Assert.True(TraceLine.ShouldShowRefresh(130, 165, maxNear));

        var lowData = new double?[] { 40, 45, 50 };
        var maxFar = TraceLine.ScaleMax(lowData, 0, 240);
        Assert.False(TraceLine.ShouldShowRefresh(50, 240, maxFar));
        Assert.Equal(200, TraceLine.ScaleMax(lowData, 200, 165));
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
        var distinctHz = shell.Home.OtherGames.Select(g => Math.Round(g.Refresh)).Where(h => h > 0).Distinct().ToList();
        string expectedLegend = distinctHz.Count == 1 ? $"{Words.Num(distinctHz[0])} Hz" : distinctHz.Count > 1 ? "Screen Hz" : "";
        Assert.Equal(expectedLegend, shell.Home.OtherGamesRefreshLegend);
        Assert.Equal(distinctHz.Count > 0, shell.Home.HasOtherGamesRefreshLegend);
        Assert.NotNull(shell.Home.LatestTrace);
        Assert.NotEmpty(shell.Home.LatestTrace);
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
    public async Task CompareUsesEachReportsTrimAndLetsYouInspectEitherTimelineIndependently()
    {
        var services = Services();
        var now = DateTime.UtcNow;
        var first = SaveRun(services.Store, "Moments", now.AddMinutes(-10), gpuMs: 11, spikeEvery: 6, spikeMs: 75);
        first.RangeFrom = 10;
        first.RangeTo = 45;
        services.Store.Save(first);
        var second = SaveRun(services.Store, "Moments", now, gpuMs: 7);
        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        await shell.Library.ReloadAsync();
        await shell.Report.Open(first);
        await shell.Report.ChangesPending;
        var c = shell.Compare;
        c.Open(second.Id);
        await c.Pending;

        Assert.True(c.Ready, c.Error);
        var before = c.Before!; var after = c.After!;
        Assert.Equal(shell.Report.TryTitle, before.TryTitle);
        Assert.Equal(shell.Report.LimitDetail, before.LimitDetail);
        Assert.Equal(shell.Report.Stutters.Select(s => s.Time), before.FrameChart!.Stutters.Select(s => s.Time));
        Assert.Equal(shell.Report.StutterCauses.Sum(g => g.Count), c.DuringStutters.Sum(r => int.Parse(r.Before)));
        Assert.Equal(before.FrameChart.YMax, after.FrameChart!.YMax);
        Assert.Contains(c.RunDetails, r => r.Name == "Trimmed to" && r.Before == "0:10 to 0:45" && r.After == "Whole recording");
        Assert.Contains(c.FrameRates, r => r.Name == "1% low" && r.Better == true && r.Change.StartsWith('+'));
        Assert.Contains(c.PcAndStutters, r => r.Name == "Stutters per minute" && r.Better == true);
        Assert.Contains(c.StutterStats, r => r.Name == "Typical stutter" && r.Before == shell.Report.TypicalStutterText
                                             && r.After == "No stutters" && r.Change == "");
        Assert.Contains(c.Chart!.Series, s => s.Floor is not null);

        var another = shell.Report.Stutters.First(s => s.Time != before.FrameChart.SelectedStutterTime);
        var typical = after.StripFrames;
        before.ChooseCommand.Execute(another.Time);
        Assert.Equal(another.Time, before.FrameChart.SelectedStutterTime);
        var capture = before.Data.Capture;
        var window = CompareFrameWindow.Pick(before.Data.Analysis, c.StripDurationMs / 1000, before.Selected);
        var slice = FrameSlice.Read(services.Store.CsvPath(first.Id), capture.Name, capture.Pid, capture.Swap, window.From, window.To);
        Assert.Equal(slice.Frames.Select(f => f.Ms), before.StripFrames);
        Assert.Contains(another.Ms, before.StripFrames);
        Assert.Same(typical, after.StripFrames);
        Assert.Null(after.FrameChart.SelectedStutterTime);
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

        Assert.Contains(shell.Compare.Cautions, c => c.Contains("Different games"));
        Assert.Contains(shell.Compare.Cautions, c => c.Contains("Different lengths"));
        Assert.Contains(shell.Compare.Cautions, c => c.Contains("capped"));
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
        Assert.Equal("+37 FPS  ·  −0.6 stutters/min", Words.CompareHeadline(122, 159, 0.7, 0.1));
        Assert.Equal("−20 FPS  ·  +1.5 stutters/min", Words.CompareHeadline(100, 80, 0.5, 2.0));
        Assert.Equal("Same FPS", Words.CompareHeadline(100, 101, 0.5, 0.6));
    }

    [Fact]
    public async Task ThePickedTargetIsPlannedFromTheGamesTimedTestsAndNextAgreesWithTheList()
    {
        var services = Services();
        var now = DateTime.UtcNow;
        var game = "Planned " + Guid.NewGuid().ToString("N")[..8];
        static GameSettingsSnapshot Settings(string shadows) => new()
        {
            Files =
            {
                new SettingsFile
                {
                    Label = "{LocalAppData}/Game/Saved/Config/Windows/GameUserSettings.ini", Engine = "unreal", Status = SettingsFileStatus.Read,
                    Entries = { new SettingEntry("ScalabilityGroups", "sg.ShadowQuality", shadows), new SettingEntry("ScalabilityGroups", "sg.GlobalIlluminationQuality", "3") },
                },
            },
        };
        RecordingMeta Test(int minutesAgo, string shadows, double gpuMs)
        {
            var meta = SaveRun(services.Store, game, now.AddMinutes(-minutesAgo), gpuMs: gpuMs, settings: Settings(shadows));
            meta.TestSeconds = 60;
            meta.TestCompleted = true;
            services.Store.Save(meta);
            return meta;
        }
        Test(20, "0", 14);
        var latest = Test(10, "3", 20);

        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        await shell.Library.ReloadAsync();
        var report = shell.Report;
        await report.Open(latest);

        Assert.False(report.HasTarget);
        Assert.Contains(report.Easing[0].Name, report.TryTitle);
        Assert.Contains($"Lower only {report.Easing[0].Name} one step", Sharing.ForAi(services.Store, latest.Id, services.Tuning, _ => { }));

        report.Target = report.Targets.Single(t => t.Fps == 60);
        await report.PlanPending;
        Assert.True(report.HasTarget);
        Assert.StartsWith("Estimate", report.Plan!.Headline);
        Assert.Contains("if the processor keeps up", report.Plan.Headline);
        Assert.Contains(report.Plan.Changes, c => c.Name == "Shadows" && c.Tags.Contains("Half from your timed tests (1 pair)"));

        report.Target = report.Targets[0];
        await report.PlanPending;
        Assert.False(report.HasTarget);
        Assert.Null(report.Plan);
    }

    [Fact]
    public async Task CompareBuildsPairedSharesForPcAndStutters()
    {
        var services = Services();
        var now = DateTime.UtcNow;
        var a = SaveRun(services.Store, "Bars", now.AddMinutes(-20), durationSec: 60, gpuMs: 10, cpuMs: 5, spikeEvery: 15, spikeMs: 70);
        var b = SaveRun(services.Store, "Bars", now.AddMinutes(-10), durationSec: 60, gpuMs: 8, cpuMs: 5, spikeEvery: 30, spikeMs: 70);

        void WriteTel(string id, double gpu, double cpu, double vram, double ram)
        {
            using var w = new StreamWriter(Path.Combine(services.Store.Root, id, "telemetry.csv"));
            w.WriteLine(TelemetryCsv.Header);
            for (int t = 1; t <= 58; t += 2)
                w.WriteLine(TelemetryCsv.Row(new TelemetrySample
                {
                    T = t, GpuUtilPct = gpu, CpuPct = cpu,
                    VramUsedMb = vram, VramTotalMb = 12288,
                    RamUsedMb = ram * 1024, RamTotalMb = 32 * 1024,
                }));
        }
        WriteTel(a.Id, 60, 30, 6144, 16);
        WriteTel(b.Id, 90, 45, 9216, 24);

        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(_cache));
        await shell.Library.ReloadAsync();
        shell.Compare.Open(b.Id);
        await shell.Compare.Pending;

        var gpuRow = shell.Compare.PcAndStutters.Single(r => r.Name == PcReadings.GraphicsUse);
        Assert.InRange(gpuRow.BeforeShare, 0.59, 0.61);
        Assert.InRange(gpuRow.AfterShare, 0.89, 0.91);
        Assert.Contains("before 60%", gpuRow.AccessibleName);
        Assert.Contains("after 90%", gpuRow.AccessibleName);

        var vramRow = shell.Compare.PcAndStutters.Single(r => r.Name == PcReadings.VideoMemory);
        Assert.InRange(vramRow.BeforeShare, 0.49, 0.51);
        Assert.InRange(vramRow.AfterShare, 0.74, 0.76);

        var stutterRow = shell.Compare.PcAndStutters.Single(r => r.Name.StartsWith("Stutters"));
        Assert.Equal(1.0, Math.Max(stutterRow.BeforeShare, stutterRow.AfterShare), 3);
        Assert.True(stutterRow.BeforeShare > stutterRow.AfterShare);

        var c = shell.Compare;
        Assert.Equal("+30 pts", gpuRow.Change);
        Assert.Null(gpuRow.Better);
        Assert.Equal("+3.0 GB", vramRow.Change);
        c.ZoomCommand.Execute((12d, 32d));
        Assert.True(c.IsZoomed);
        Assert.Equal((12d, 32d), (c.Chart!.XFrom, c.Chart.XTo));
        Assert.Equal((12d, 32d), (c.Before!.FrameChart!.XFrom, c.After!.FrameChart!.XTo));
        Assert.All(c.Hardware, pair =>
        {
            var x = pair.Before!.Chart; var y = pair.After!.Chart;
            Assert.Equal((12d, 32d), (x.XFrom, x.XTo));
            Assert.Equal((x.XFrom, x.XTo, x.YMin, x.YMax), (y.XFrom, y.XTo, y.YMin, y.YMax));
        });
        Assert.Equal(gpuRow, c.PcAndStutters.Single(r => r.Name == PcReadings.GraphicsUse));
        c.ResetZoomCommand.Execute(null);
        Assert.False(c.IsZoomed);
        Assert.Equal(0, c.After.FrameChart.XFrom);
    }
}
