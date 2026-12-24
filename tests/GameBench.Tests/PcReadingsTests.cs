using System.IO;
using GameBench.App;
using GameBench.Core;
using GameBench.Core.Summary;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;

namespace GameBench.Tests;

/// <summary>The hardware readings on the report and the comparison.</summary>
public class PcReadingsTests : IDisposable
{
    private sealed class NoStartup : IStartup { public bool Enabled => false; public void Set(bool on) { } }
    private sealed class Silent : ISounds { public void Play(Cue cue, int volume) { } }

    private readonly List<string> _ids = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "gb-pc-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        try { File.Delete(_cache); } catch { }
    }

    private static AppServices Services() => new(new Outside
    {
        Hotkey = () => new FakeKeys(), Sounds = () => new Silent(), Startup = () => new NoStartup(),
        Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, ""), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
        Direct = () => true, PendingSignOut = () => false,
    });

    private sealed class FakeKeys : IHotkey
    {
        public event Action? Pressed { add { } remove { } }
        public string? Current => null;
        public string? Register(string hotkey) => null;
        public void Unregister() { }
        public void Dispose() { }
    }

    /// <summary>Use of the graphics card climbs with time, so a different range gives a different average.</summary>
    private static TelemetrySample Sample(int t) => new()
    {
        T = t, GpuUtilPct = t, CpuPct = 30, BusiestCorePct = 80, VramUsedMb = 4096, VramTotalMb = 12288, RamUsedMb = 8192, RamTotalMb = 32768,
        GpuTempC = 60, GpuCoreMhz = 1800, GpuPowerW = 200,
    };

    private RecordingMeta Saved(RecordingStore store, IEnumerable<string>? telemetry)
    {
        var id = "pc-" + Guid.NewGuid().ToString("N")[..10];
        _ids.Add(id);
        Synth.WriteCsv(store.CsvPath(id), new[] { new Synth.Segment(60, 6.0, 4.0) }, app: "bf6.exe", pid: 4242);
        if (telemetry is not null) File.WriteAllLines(Path.Combine(store.Root, id, "telemetry.csv"), telemetry.Prepend(TelemetryCsv.Header));
        var meta = new RecordingMeta { Id = id, CreatedUtc = DateTime.UtcNow, GameName = "Game", Process = "bf6.exe", Pid = 4242, DurationSec = 60, RefreshHz = 144 };
        store.Save(meta);
        return meta;
    }

    private static IEnumerable<string> Rows(int count = 60, Func<int, TelemetrySample>? make = null) =>
        Enumerable.Range(1, count).Select(t => TelemetryCsv.Row((make ?? Sample)(t)));

    private ShellViewModel Shell(AppServices services) => new(services, new NoNotice(), new FactsCache(_cache));

    private static PcReading Reading(ReportViewModel report, string name) => report.PcUse.Single(r => r.Name == name);

    [Fact]
    public async Task TheReportFollowsTheTrimAndAgreesWithSummaryJson()
    {
        var services = Services();
        var shell = Shell(services);
        var meta = Saved(services.Store, Rows());
        shell.Report.TrimDelay = TimeSpan.FromMilliseconds(10);
        await shell.Report.Open(meta);
        var whole = Reading(shell.Report, PcReadings.GraphicsUse).Value;

        shell.Report.From = 30;
        await shell.Report.Pending;

        var written = RecordingFiles.Summarize(services.Store, meta.Id, _ => { }).Telemetry!;
        var shown = PcReadings.Summarize(shell.Report.Data!)!;
        Assert.Equal(written.Samples, shown.Samples);
        Assert.Equal(written.GpuUtilPct, shown.GpuUtilPct);
        Assert.Equal(written.CpuPct, shown.CpuPct);
        Assert.Equal(written.VramUsedMb, shown.VramUsedMb);
        Assert.Equal(written.RamUsedGb, shown.RamUsedGb);
        Assert.Equal(Words.Num(written.GpuUtilPct!.Avg) + "%", Reading(shell.Report, PcReadings.GraphicsUse).Value);
        Assert.NotEqual(whole, Reading(shell.Report, PcReadings.GraphicsUse).Value);
        Assert.True(written.GpuUtilPct.Min >= 30);
    }

    [Fact]
    public async Task FourReadingsAndTheGraphicsCardFigures()
    {
        var services = Services();
        var shell = Shell(services);
        await shell.Report.Open(Saved(services.Store, Rows()));

        Assert.Equal(new[] { PcReadings.GraphicsUse, PcReadings.ProcessorUse, PcReadings.VideoMemory, PcReadings.Ram }, shell.Report.PcUse.Select(r => r.Name));
        Assert.Contains("Busiest core 80%", Reading(shell.Report, PcReadings.ProcessorUse).Note);
        Assert.Equal($"{Words.Num(4, "0.0")} of 12 GB", Reading(shell.Report, PcReadings.VideoMemory).Value);
        Assert.Equal($"{Words.Num(8, "0.0")} of 32 GB", Reading(shell.Report, PcReadings.Ram).Value);
        Assert.Equal(3, shell.Report.GraphicsFigures.Count);
        Assert.Null(shell.Report.UseChart);                       // only drawn once Details is open

        shell.Report.DetailsOpen = true;
        var chart = shell.Report.UseChart!;
        Assert.Equal((shell.Report.FpsChart!.XFrom, shell.Report.FpsChart.XTo), (chart.XFrom, chart.XTo));
        Assert.Equal(100, chart.YMax);
        Assert.True(shell.Report.HasGraphicsLine && shell.Report.HasProcessorLine);
        Assert.Contains(PcReadings.GraphicsUse, shell.Report.UseChartSummary);
    }

    [Fact]
    public async Task WhatWasNotReadIsLeftOutNotShownAsZero()
    {
        var services = Services();
        var shell = Shell(services);
        await shell.Report.Open(Saved(services.Store, Rows(make: t => new TelemetrySample { T = t, CpuPct = 40, VramUsedMb = 2048 })));
        shell.Report.DetailsOpen = true;

        Assert.Equal(new[] { PcReadings.ProcessorUse, PcReadings.VideoMemory }, shell.Report.PcUse.Select(r => r.Name));
        Assert.Equal("", Reading(shell.Report, PcReadings.ProcessorUse).Note);
        Assert.Equal($"{Words.Num(2, "0.0")} GB", Reading(shell.Report, PcReadings.VideoMemory).Value);
        Assert.False(shell.Report.HasGraphicsFigures);
        Assert.False(shell.Report.HasGraphicsLine);
        Assert.Single(shell.Report.UseChart!.Series);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not,a,reading\n12,70")]
    public async Task NoReadingsHidesEverything(string? content)
    {
        var services = Services();
        var shell = Shell(services);
        await shell.Report.Open(Saved(services.Store, content?.Split('\n')));
        shell.Report.DetailsOpen = true;

        Assert.True(shell.Report.Has);
        Assert.False(shell.Report.HasPcUse);
        Assert.False(shell.Report.HasUseChart);
        Assert.False(shell.Report.HasGraphicsFigures);
    }

    [Fact]
    public void ALongRecordingIsThinnedAndLeftOutStretchesBreakTheLine()
    {
        var samples = Enumerable.Range(1, 7200).Select(t => Sample(t) with { GpuUtilPct = t is > 1000 and < 2000 ? 100 : 50 }).ToList();
        var axis = new ChartData { XFrom = 0, XTo = 7200, Shades = new[] { new ChartShade(1000, 2000, "Trimmed") } };

        var line = PcReadings.UseChart(samples, axis)!.Series[0].Points;

        Assert.InRange(line.Count, 500, 700);
        Assert.DoesNotContain(line, p => p.Y > 50);                                    // nothing from inside the stretch
        Assert.Contains(line, p => p.X is > 1000 and < 2000 && double.IsNaN(p.Y));
    }

    [Fact]
    public async Task CompareShowsOnlyWhatBothRecordingsHave()
    {
        var services = Services();
        var shell = Shell(services);
        var full = Saved(services.Store, Rows());
        var cpuOnly = Saved(services.Store, Rows(make: t => new TelemetrySample { T = t, CpuPct = 40 }));
        var none = Saved(services.Store, null);
        await shell.Library.ReloadAsync();
        await shell.Library.Indexed;
        shell.Compare.Open(full.Id);
        CompareChoice Choice(RecordingMeta m) => shell.Compare.Choices.Single(c => c.Row.Meta.Id == m.Id);

        shell.Compare.First = Choice(cpuOnly);
        await shell.Compare.Pending;
        var row = Assert.Single(shell.Compare.PcUse);
        Assert.Equal((PcReadings.ProcessorUse, "40%", "30%"), (row.Name, row.A, row.B));

        shell.Compare.First = Choice(none);
        await shell.Compare.Pending;
        Assert.True(shell.Compare.Ready);
        Assert.False(shell.Compare.HasPcUse);
    }
}
