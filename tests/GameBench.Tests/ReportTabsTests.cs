using System.IO;
using System.Windows.Input;
using GameBench.App;
using GameBench.Core;
using GameBench.Platform.Config;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

/// <summary>The report's header and tabs: choosing a stutter, zoom against trim, empty states and old recordings.</summary>
public class ReportTabsTests : IDisposable
{
    private sealed class NoStartup : IStartup { public bool Enabled => false; public void Set(bool on) { } }
    private sealed class Silent : ISounds { public void Play(Cue cue, int volume) { } }
    private sealed class FakeKeys : IHotkey
    {
        public event Action? Pressed { add { } remove { } }
        public string? Current => null;
        public string? Register(string hotkey) => null;
        public void Unregister() { }
        public void Dispose() { }
    }

    private readonly List<string> _ids = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "gb-tabs-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    private readonly AppServices _services = new(new Outside
    {
        Hotkey = () => new FakeKeys(), Sounds = () => new Silent(), Startup = () => new NoStartup(),
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
        Direct = () => true, PendingSignOut = () => false,
    });

    public void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        try { File.Delete(_cache); } catch { }
    }

    /// <summary>A minute of play with a 60 ms stall every ten seconds, unless told otherwise.</summary>
    private RecordingMeta Saved(double spikeEvery = 10, Action<RecordingMeta>? change = null)
    {
        var id = "tabs-" + Guid.NewGuid().ToString("N")[..10];
        _ids.Add(id);
        Synth.WriteCsv(_services.Store.CsvPath(id), new[] { new Synth.Segment(60, 6.0, 4.0, SpikeEverySec: spikeEvery, SpikeMs: 60) }, app: "bf6.exe", pid: 4242);
        var meta = new RecordingMeta { Id = id, CreatedUtc = DateTime.UtcNow, GameName = "Game", Process = "bf6.exe", Pid = 4242, Swap = "0x1", DurationSec = 60, RefreshHz = 144 };
        change?.Invoke(meta);
        _services.Store.Save(meta);
        return meta;
    }

    private async Task<ReportViewModel> Open(RecordingMeta meta)
    {
        var report = new ShellViewModel(_services, new NoNotice(), new FactsCache(_cache)).Report;
        report.TrimDelay = TimeSpan.FromMilliseconds(10);
        await report.Open(meta);
        await report.ChangesPending;
        return report;
    }

    [Fact]
    public async Task TheHeaderAnswersAndAnOldRecordingSaysWhatWasNotRead()
    {
        var report = await Open(Saved());

        Assert.True(report.Has);
        Assert.NotEqual("", report.Headline);
        Assert.True(report.LowValue > 0 && report.LowValue <= report.AvgValue);
        Assert.Equal(144, report.RefreshValue);
        Assert.Equal(ReportViewModel.OverviewTab, report.SelectedTab);
        Assert.False(report.IsTrimmed);
        Assert.Equal("", report.TrimMarker);
        // no telemetry.csv and no settings: everything says so, nothing shows a zero
        Assert.All(report.Meters, m => { Assert.Equal(PcReadings.NotRead, m.Value); Assert.Null(m.Share); });
        Assert.True(report.NoHardware);
        Assert.True(report.NoSettings);
        Assert.NotEqual("", report.SettingsNote);
        Assert.All(report.Stutters, s => Assert.Equal((PcReadings.NotRead, PcReadings.NotRead), (s.Gpu, s.Cpu)));
    }

    [Fact]
    public async Task ChoosingAStutterShowsFiveSecondsEachSideAndItsFrames()
    {
        var report = await Open(Saved());
        var row = report.Stutters[1];
        var average = report.Avg;

        report.ChooseStutter(row.Time);
        await report.StripPending;

        Assert.Equal(ReportViewModel.SmoothnessTab, report.SelectedTab);
        Assert.Same(row, report.SelectedStutter);
        Assert.Equal(row.Time - ReportViewModel.Around, report.ViewFrom, 6);
        Assert.Equal(row.Time + ReportViewModel.Around, report.ViewTo, 6);
        Assert.True(report.HasStrip);
        Assert.Equal("", report.StripMessage);
        Assert.Contains(report.StripFrames, ms => ms >= report.StripSlowFromMs);
        Assert.Equal(row.Detail, report.MomentText);
        Assert.Equal(average, report.Avg);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMissingOrDamagedFrameFileIsSaid(bool missing)
    {
        var meta = Saved();
        var report = await Open(meta);
        var path = _services.Store.CsvPath(meta.Id);
        if (missing) File.Delete(path); else File.WriteAllText(path, "not a frame file\n1,2,3\n");

        report.ChooseStutter(report.Stutters[0].Time);
        await report.StripPending;

        Assert.False(report.HasStrip);
        Assert.NotEqual("", report.StripMessage);
    }

    [Fact]
    public void ASliceIsTimedLikeTheAnalysis()
    {
        var meta = Saved();
        var path = _services.Store.CsvPath(meta.Id);
        var all = PresentMonCsv.ReadAll(path).Processes[0].Frames;

        var slice = FrameSlice.Read(path, "bf6.exe", 4242, "0x1", 20, 21);

        Assert.Equal("", slice.Problem);
        var first = all.ToList().FindIndex(f => Math.Abs(f.TimeSec - slice.Frames[0].End) < 0.001);
        Assert.True(first >= 0);
        for (int i = 0; i < slice.Frames.Count; i++)
        {
            Assert.Equal(all[first + i].TimeSec, slice.Frames[i].End, 3);
            Assert.Equal(all[first + i].FrameMs, slice.Frames[i].Ms, 3);
        }
        Assert.InRange(slice.Frames[^1].End, 21, 21.2);
        Assert.Equal(FrameSlice.Nothing, FrameSlice.Read(path, "other.exe", 4242, "0x1", 20, 21).Problem);
        Assert.Equal(FrameSlice.Missing, FrameSlice.Read(path + ".gone", "bf6.exe", 4242, "0x1", 20, 21).Problem);
    }

    [Fact]
    public async Task ZoomChangesTheChartsOnlyAndTrimChangesTheNumbers()
    {
        var report = await Open(Saved());
        var numbers = (report.Avg, report.Low, report.StutterCount);

        report.Zoom(20, 30);
        Assert.True(report.IsZoomed);
        Assert.Equal((20.0, 30.0), (report.FpsChart!.XFrom, report.FpsChart.XTo));
        Assert.Equal((20.0, 30.0), (report.FrameChart!.XFrom, report.FrameChart.XTo));
        Assert.Equal(numbers, (report.Avg, report.Low, report.StutterCount));
        Assert.False(report.IsTrimmed);
        report.ShowAll();
        Assert.False(report.IsZoomed);

        report.From = 30;
        await report.Pending;
        Assert.True(report.IsTrimmed);
        Assert.Contains("0:30", report.TrimMarker);
        Assert.NotEqual(numbers.StutterCount, report.StutterCount);
        Assert.Contains(report.LeftOut, r => r.What.StartsWith("Start"));
        Assert.All(report.Stutters, s => Assert.True(s.Time >= 30));

        report.ResetTrimCommand.Execute(null);
        await report.Pending;
        Assert.False(report.IsTrimmed);
        Assert.Equal(numbers, (report.Avg, report.Low, report.StutterCount));
    }

    [Fact]
    public async Task NoStuttersIsAStateOfItsOwn()
    {
        var report = await Open(Saved(spikeEvery: 0));

        Assert.True(report.NoStutters);
        Assert.Empty(report.Stutters);
        Assert.False(report.HasStrip);
        Assert.StartsWith("No stutters", report.StripMessage);
    }

    private static GameRecord Known => new() { Id = "test:1", Name = "Game", Store = Store.Manual, InstallDir = @"C:\nowhere" };

    [Fact]
    public async Task SettingsCanBeLookedForWhenNoneWereFound()
    {
        _services.Games = new[] { Known };
        var report = await Open(Saved(change: m => m.GameId = Known.Id));

        Assert.True(report.NoSettings);
        Assert.True(report.CanFind);
        Assert.Equal("", report.FindUnavailable);
    }

    [Fact]
    public async Task SettingsCanBeLookedForAgainWhenSomeWereFound()
    {
        _services.Games = new[] { Known };
        var report = await Open(Saved(change: m =>
        {
            m.GameId = Known.Id;
            m.Settings = new SettingsSnapshot { Labels = new() { ["Shadows"] = "High" } };     // the form older versions saved
        }));

        Assert.True(report.HasSettings);
        Assert.Equal("High", Assert.Single(Assert.Single(report.SettingSections).Lines).Value);
        Assert.True(report.CanFind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("test:unknown")]
    public async Task AnUnknownGameSaysWhyItCannotLook(string id)
    {
        var report = await Open(Saved(change: m => m.GameId = id));

        Assert.False(report.CanFind);
        Assert.StartsWith("GameBench can't look", report.FindUnavailable);
    }

    [Fact]
    public void TheShownStretchStaysInsideTheRecording()
    {
        var range = new TimeRange();
        range.Load(600);
        Assert.True(range.IsAll);
        range.Set(-5, 5);
        Assert.Equal((0.0, 10.0), (range.From, range.To));
        range.Set(598, 608);
        Assert.Equal(600, range.To);
        range.Set(100, 100);
        Assert.Equal(TimeRange.MinSpan, range.To - range.From, 6);
        range.Load(50);
        Assert.InRange(range.To, range.From, 50);
    }

    [Theory]
    [InlineData(0, Key.Left, false, false, true, 4)]
    [InlineData(4, Key.Right, false, false, true, 0)]
    [InlineData(2, Key.Home, false, false, true, 0)]
    [InlineData(2, Key.End, false, false, true, 4)]
    [InlineData(4, Key.Tab, true, false, false, 0)]
    [InlineData(0, Key.Tab, true, true, false, 4)]
    [InlineData(2, Key.Left, false, false, false, null)]     // inside a tab the arrows belong to the chart or list
    [InlineData(2, Key.Tab, false, false, true, null)]
    public void KeysMoveBetweenTabs(int from, Key key, bool control, bool shift, bool onHeader, int? expected) =>
        Assert.Equal(expected, TabKeys.Next(from, 5, key, control, shift, onHeader));

    [Fact]
    public void ThePaceRulerScaleLeavesRoomForTheScreensRate()
    {
        Assert.Equal(200, PaceRuler.Scale(200, 100, 144));
        Assert.True(PaceRuler.Scale(0, 100, 144) > 144);
        Assert.True(PaceRuler.Scale(double.NaN, 0, 0) >= 10);
    }
}
