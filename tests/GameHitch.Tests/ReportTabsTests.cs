using System.IO;
using System.Windows.Input;
using GameHitch.App;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Platform.Config;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

/// <summary>The report's header and five tabs: default longest stutter, lazy strip, prev/next, zoom against trim, settings dedupe.</summary>
[Collection("Shared settings file")]   // one at a time: they load and save the same file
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
    private ITuningTable _tuning = DefaultTuning.Table;
    private AppServices? _made;
    private AppServices _services => _made ??= new(new Outside
    {
        Hotkey = () => new FakeKeys(), Sounds = () => new Silent(), Startup = () => new NoStartup(),
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
        Direct = () => true, PendingSignOut = () => false, Tuning = new Later(() => _tuning),
    });

    /// <summary>Lets a test choose the table after the recording is saved.</summary>
    private sealed class Later(Func<ITuningTable> table) : ITuningTable
    {
        public TuningEntry? Find(string engine, string section, string key) => table().Find(engine, section, key);
    }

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
        Assert.Equal(ReportViewModel.OverviewTab, report.SelectedTab);
        Assert.False(report.IsTrimmed);
        Assert.Equal("", report.TrimMarker);
        // no telemetry.csv and no settings: everything says so, nothing shows a zero
        Assert.All(report.Meters, m => { Assert.Equal(PcReadings.NotRead, m.Value); Assert.Null(m.Share); });
        Assert.True(report.NoHardware);
        Assert.True(report.NoSettings);
        Assert.NotEqual("", report.SettingsNote);
        Assert.All(report.Stutters, s => Assert.Equal((PcReadings.NotRead, PcReadings.NotRead), (s.Gpu, s.Cpu)));
        Assert.All(report.Stutters, s => { Assert.Null(s.GpuPct); Assert.Null(s.CpuPct); });
    }

    [Fact]
    public async Task TheLimitTabShowsTheNumbersAndTheSettingsThatWouldEaseIt()
    {
        var meta = Saved(spikeEvery: 0);
        var folder = Path.Combine(_services.Store.Root, meta.Id);
        var settings = Settled.Snapshot(("GstRender.ShadowQuality", "3"));
        new CapturedSettings("bf6.exe", settings, settings, null, SettingsDigest.Digest(settings, null)).Write(folder);
        _tuning = new FakeTuning();
        var report = await Open(meta);

        Assert.Equal(LimiterKind.Gpu, report.Limit);
        Assert.NotEqual("", report.LimitWhy);
        Assert.Contains(report.Evidence, e => e.Label == "Busiest core" && e.Value == "Not read");
        var row = Assert.Single(report.Easing);
        Assert.Equal(("Shadow quality", "Epic → High"), (row.Name, row.Change));
        Assert.Contains("graphics card", row.Tags);
        Assert.True(report.HasSettings);                       // the full list is still there

        report.ShowLimitCommand.Execute(null);
        Assert.Equal(ReportViewModel.LimitTab, report.SelectedTab);
        report.ShowSettingsCommand.Execute(null);
        Assert.Equal(ReportViewModel.SettingsTab, report.SelectedTab);
    }

    [Fact]
    public async Task LongestStutterIsSelectedAutomaticallyAndStripLoadsLazily()
    {
        var report = await Open(Saved());
        var longest = report.Stutters.OrderByDescending(s => s.Ms).ThenBy(s => s.Time).First();

        // auto-selected on open, but strip NOT loaded while still on Overview
        Assert.Same(longest, report.SelectedStutter);
        Assert.False(report.HasStrip);
        Assert.Equal(report.FrameChart!.SelectedStutterTime, longest.Time);

        // switching to Stutters tab triggers lazy strip load
        report.SelectedTab = ReportViewModel.StuttersTab;
        await report.StripPending;

        Assert.True(report.HasStrip);
        Assert.Equal("", report.StripProblem);
        Assert.Contains(report.StripFrames, ms => ms >= report.StripSlowFromMs);
    }

    [Fact]
    public async Task ChoosingAStutterDoesNotZoomAndLoadsItsFrames()
    {
        var report = await Open(Saved());
        var row = report.Stutters[1];
        var average = report.Avg;

        report.ChooseStutter(row.Time);
        await report.StripPending;

        Assert.Equal(ReportViewModel.StuttersTab, report.SelectedTab);
        Assert.Same(row, report.SelectedStutter);
        Assert.False(report.IsZoomed);
        Assert.Equal(row.Time, report.FrameChart!.SelectedStutterTime);
        Assert.False(report.FrameChart.ShowDiamonds);
        Assert.True(report.HasStrip);
        Assert.Equal("", report.StripProblem);
        Assert.Contains(report.StripFrames, ms => ms >= report.StripSlowFromMs);
        Assert.Equal(average, report.Avg);
        // no telemetry: GPU/CPU readings are omitted from strip header
        Assert.False(report.HasStripGpu);
        Assert.False(report.HasStripCpu);
    }

    [Fact]
    public async Task PreviousAndNextStepBetweenStuttersInOrder()
    {
        var report = await Open(Saved());
        Assert.True(report.Stutters.Count >= 3);

        report.ChooseStutter(report.Stutters[0].Time);
        await report.StripPending;
        Assert.False(report.CanPreviousStutter);
        Assert.True(report.CanNextStutter);

        report.NextStutter();
        await report.StripPending;
        Assert.Same(report.Stutters[1], report.SelectedStutter);
        Assert.True(report.CanPreviousStutter);

        report.PreviousStutter();
        await report.StripPending;
        Assert.Same(report.Stutters[0], report.SelectedStutter);

        report.ChooseStutter(report.Stutters[^1].Time);
        await report.StripPending;
        Assert.True(report.CanPreviousStutter);
        Assert.False(report.CanNextStutter);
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
        Assert.True(report.HasStripProblem);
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
    public async Task ZoomChangesChartsOnlyAndTrimFromZoomUpdatesNumbersAndUndoRestores()
    {
        var report = await Open(Saved());
        var numbers = (report.Avg, report.Low, report.StutterCount);

        report.Zoom(20, 45);
        Assert.True(report.IsZoomed);
        Assert.Equal((20.0, 45.0), (report.FpsChart!.XFrom, report.FpsChart.XTo));
        Assert.Equal((20.0, 45.0), (report.FrameChart!.XFrom, report.FrameChart.XTo));
        Assert.Equal(numbers, (report.Avg, report.Low, report.StutterCount));
        Assert.False(report.IsTrimmed);

        report.TrimToZoomCommand.Execute(null);
        Assert.False(report.IsZoomed);
        await report.Pending;
        Assert.True(report.IsTrimmed);
        Assert.Equal("Trimmed 0:20–0:45", report.TrimMarker);
        Assert.NotEqual(numbers.StutterCount, report.StutterCount);
        Assert.All(report.Stutters, s => Assert.InRange(s.Time, 20, 45));

        report.ResetTrimCommand.Execute(null);
        await report.Pending;
        Assert.False(report.IsTrimmed);
        Assert.Equal("", report.TrimMarker);
        Assert.Equal(numbers, (report.Avg, report.Low, report.StutterCount));
    }

    [Fact]
    public async Task NoStuttersIsAStateOfItsOwn()
    {
        var report = await Open(Saved(spikeEvery: 0));

        Assert.True(report.NoStutters);
        Assert.Empty(report.Stutters);
        Assert.Empty(report.StutterCauses);
        Assert.Null(report.SelectedStutter);
        Assert.False(report.HasStrip);
        Assert.Equal("", report.LongestStutterText);
        Assert.Equal("", report.TypicalStutterText);
        Assert.Equal("", report.StuttersPerMinText);
    }

    [Theory]
    [InlineData("long CPU frame (no GPU data)", Words.GroupUnclear)]
    [InlineData("long frame (no GPU data)", Words.GroupUnclear)]
    [InlineData("GPU idle, long CPU frame", Words.GroupProcessor)]
    [InlineData("GPU partly idle, long CPU frame", Words.GroupProcessor)]
    [InlineData("long CPU frame, GPU busy", Words.GroupBothBusy)]
    [InlineData("GPU busy for most of the frame", Words.GroupGraphics)]
    [InlineData("CPU and GPU both mostly idle", Words.GroupNeither)]
    [InlineData("no single side busy", Words.GroupUnclear)]
    public void StutterLabelsGroupSensibly(string label, string expected) =>
        Assert.Equal(expected, Words.StutterGroup(label));

    [Fact]
    public void StutterCauseBarsSortByCountKeepUnclearLastAndOmitEmpty()
    {
        var spikes = new[]
        {
            new Spike(1, 50, 0, 0, "long frame (no GPU data)"),
            new Spike(2, 55, 0, 0, "long frame (no GPU data)"),
            new Spike(3, 60, 0, 0, "long frame (no GPU data)"),
            new Spike(4, 65, 0, 0, "GPU busy for most of the frame"),
            new Spike(5, 70, 0, 0, "GPU idle, long CPU frame"),
            new Spike(6, 75, 0, 0, "GPU idle, long CPU frame"),
        };

        var bars = StutterInsights.Group(spikes);

        Assert.Equal(3, bars.Count); // Both busy omitted because count = 0
        Assert.Equal(new[] { Words.GroupProcessor, Words.GroupGraphics, Words.GroupUnclear }, bars.Select(b => b.Label));
        Assert.Equal(new[] { 2, 1, 3 }, bars.Select(b => b.Count));
        Assert.Equal(1.0, bars[^1].Share);
        Assert.Equal(62.5, StutterInsights.Median(spikes.Select(s => s.Ms)));
    }

    [Fact]
    public async Task ChangedSettingsAreNotRepeatedInUnchangedSections()
    {
        var t1 = DateTime.UtcNow.AddHours(-2);
        var t2 = DateTime.UtcNow.AddHours(-1);
        var before = Saved(change: m => { m.GameId = "g:1"; m.CreatedUtc = t1; });
        var after = Saved(change: m => { m.GameId = "g:1"; m.CreatedUtc = t2; });

        void WriteSettings(RecordingMeta m, string shadows, string textures)
        {
            var snap = new GameSettingsSnapshot
            {
                GameId = "g:1", Method = DiscoveryMethod.KnownGameRule, CapturedUtc = m.CreatedUtc,
                Files = new()
                {
                    new SettingsFile
                    {
                        Label = "settings.ini", Format = SettingsFormat.KeyValues, Status = SettingsFileStatus.Read,
                        ModifiedUtc = m.CreatedUtc,
                        Entries = new() { new("", "ShadowQuality", shadows), new("", "TextureQuality", textures) },
                    },
                },
            };
            new CapturedSettings(m.Process, snap, snap, null, SettingsDigest.Digest(snap, null)).Write(_services.Store.Dir(m.Id));
        }

        WriteSettings(before, "High", "Ultra");
        WriteSettings(after, "Low", "Ultra");

        var report = await Open(after);

        Assert.True(report.HasChanged);
        Assert.Contains(report.Changed, c => c.Name.Contains("Shadow", StringComparison.OrdinalIgnoreCase));
        var unchangedNames = report.UnchangedSections.SelectMany(s => s.Lines).Select(l => l.Name).ToList();
        foreach (var changed in report.Changed)
            Assert.DoesNotContain(changed.Name, unchangedNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(unchangedNames, n => n.Contains("Texture", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OtherAppsDropdownOnlyShowsWhenAnotherAppHasAtLeastTwentyPercentFrames()
    {
        var smallOther = Saved(change: m => m.Processes = new()
        {
            new ProcessInfo { Name = "bf6.exe", Pid = 4242, Swap = "0x1", Frames = 1000, DurationSec = 60 },
            new ProcessInfo { Name = "discord.exe", Pid = 777, Swap = "0x9", Frames = 199, DurationSec = 10 },
        });
        var bigOther = Saved(change: m => m.Processes = new()
        {
            new ProcessInfo { Name = "bf6.exe", Pid = 4242, Swap = "0x1", Frames = 1000, DurationSec = 60 },
            new ProcessInfo { Name = "overlay.exe", Pid = 777, Swap = "0x9", Frames = 200, DurationSec = 12 },
        });

        Assert.False((await Open(smallOther)).HasOtherApps);
        Assert.True((await Open(bigOther)).HasOtherApps);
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
            m.Settings = new SettingsSnapshot { Labels = new() { ["Shadows"] = "High" } };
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
        Assert.StartsWith("GameHitch can't look", report.FindUnavailable);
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
    [InlineData(0, Key.Left, false, false, true, 3)]
    [InlineData(3, Key.Right, false, false, true, 0)]
    [InlineData(2, Key.Home, false, false, true, 0)]
    [InlineData(2, Key.End, false, false, true, 3)]
    [InlineData(3, Key.Tab, true, false, false, 0)]
    [InlineData(0, Key.Tab, true, true, false, 3)]
    [InlineData(2, Key.Left, false, false, false, null)]
    [InlineData(2, Key.Tab, false, false, true, null)]
    public void KeysMoveBetweenFourTabs(int from, Key key, bool control, bool shift, bool onHeader, int? expected) =>
        Assert.Equal(expected, TabKeys.Next(from, 4, key, control, shift, onHeader));

    [Fact]
    public void ThePaceRulerScaleLeavesRoomForTheScreensRate()
    {
        Assert.Equal(200, PaceRuler.Scale(200, 100, 144));
        Assert.True(PaceRuler.Scale(0, 100, 144) > 144);
        Assert.True(PaceRuler.Scale(double.NaN, 0, 0) >= 10);
    }
}
