using GameHitch.Core.Profiles;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Core.Settings;
using System.Text;
using System.Text.Json;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Summary;
using GameHitch.Platform;
using GameHitch.Platform.Config;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Tests;

/// <summary>A throwaway folder per test.</summary>
public abstract class TempDirTest : IDisposable
{
    protected readonly string Dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gb-ctx-" + Guid.NewGuid().ToString("N"))).FullName;
    public virtual void Dispose()
    {
        RecordingFiles.Idle.Wait(TimeSpan.FromSeconds(10));
        try { Directory.Delete(Dir, true); } catch { }
    }
}

public class RecordingFilesTests : TempDirTest
{
    private readonly List<string> _log = new();
    private RecordingStore Store() => new(Path.Combine(Dir, "recordings")) { Log = _log.Add };

    private static RecordingMeta Add(RecordingStore store, string id, int day = 1, string app = "game.exe")
    {
        Synth.WriteCsv(store.CsvPath(id), new[] { new Synth.Segment(30, 9.0, 4.0) }, app);
        var m = new RecordingMeta { Id = id, CreatedUtc = new DateTime(2026, 1, day, 12, 0, 0, DateTimeKind.Utc), Process = app, Pid = 100, Swap = "0x1", RefreshHz = 165, GameName = "A Game" };
        store.Save(m);
        return m;
    }

    private static string Read(RecordingStore s, params string[] parts) => File.ReadAllText(Path.Combine(new[] { s.Root }.Concat(parts).ToArray()));
    private static string[] Ids(RecordingStore s) => JsonDocument.Parse(Read(s, "index.json")).RootElement.GetProperty("recordings").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public void WritesEveryFileAndAnIndexEntry()
    {
        var s = Store(); Add(s, "a");
        Assert.True(RecordingFiles.Regenerate(s, "a", _log.Add));
        foreach (var f in new[] { "summary.json", "report.md", "timeline.csv" }) Assert.True(File.Exists(Path.Combine(s.Root, "a", f)), f);
        Assert.Equal(FolderReadme.Text, Read(s, "README.md"));
        var e = JsonDocument.Parse(Read(s, "index.json")).RootElement.GetProperty("recordings")[0];
        foreach (var name in new[] { "id", "game", "startedUtc", "durationSec", "avgFps", "p1Fps", "limiter", "confidence", "stutters" }) Assert.True(e.TryGetProperty(name, out _), name);
        Assert.Equal(("A Game", "gpu"), (e.GetProperty("game").GetString(), e.GetProperty("limiter").GetString()));
        Assert.Empty(_log);
    }

    [Fact]
    public void BackfillAddsOnlyWhatIsMissingAndListsNewestFirst()
    {
        var s = Store(); Add(s, "old", 1); Add(s, "new", 2);
        Assert.Equal(2, RecordingFiles.Backfill(s, _log.Add));
        Assert.Equal(new[] { "new", "old" }, Ids(s));
        Assert.Equal(0, RecordingFiles.Backfill(s, _log.Add));
    }

    [Fact]
    public void SummariesFromAnOlderAnalysisAreRenewedButNotDuringARecording()
    {
        var s = Store(); Add(s, "a", 1); Add(s, "b", 2);
        RecordingFiles.Backfill(s, _log.Add);
        var file = Path.Combine(s.Root, "a", "summary.json");
        var old = File.ReadAllText(file).Replace($"\"analysisVersion\": {RecordingSummary.CurrentAnalysis},", "").Replace("\"verdict\": \"gpu\"", "\"verdict\": \"cpu\"");
        File.WriteAllText(file, old);

        Assert.Equal(0, RecordingFiles.Backfill(s, _log.Add, () => true));
        Assert.Equal(old, File.ReadAllText(file));
        Assert.Equal(1, RecordingFiles.Backfill(s, _log.Add));
        Assert.Contains("\"verdict\": \"gpu\"", File.ReadAllText(file));
        Assert.Equal(0, RecordingFiles.Backfill(s, _log.Add));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":1,\"recordings\":[null]}")]
    public void ACorruptOrMissingIndexIsRebuilt(string damaged)
    {
        var s = Store(); Add(s, "a", 1); Add(s, "b", 2);
        RecordingFiles.Backfill(s, _log.Add);
        File.WriteAllText(Path.Combine(s.Root, "index.json"), damaged);
        RecordingFiles.Regenerate(s, "a", _log.Add);
        Assert.Equal(new[] { "b", "a" }, Ids(s));
        File.Delete(Path.Combine(s.Root, "index.json"));
        RecordingFiles.Regenerate(s, "a", _log.Add);
        Assert.Equal(new[] { "b", "a" }, Ids(s));
    }

    [Fact]
    public void DeletingARecordingTakesItOutOfTheIndex()
    {
        var s = Store(); Add(s, "a", 1); Add(s, "b", 2);
        RecordingFiles.Backfill(s, _log.Add);
        s.Delete("b");
        Assert.Equal(new[] { "a" }, Ids(s));
    }

    [Fact]
    public async Task SavingATrimmedRecordingUpdatesItsSummary()
    {
        var s = Store(); var m = Add(s, "a");
        RecordingFiles.Regenerate(s, "a", _log.Add);
        m.RangeFrom = 10; m.RangeTo = 20;
        s.Save(m);
        await RecordingFiles.Idle;
        var range = JsonDocument.Parse(Read(s, "a", "summary.json")).RootElement.GetProperty("analysedRange");
        Assert.InRange(range.GetProperty("from").GetDouble(), 9.5, 10.5);
        Assert.InRange(range.GetProperty("to").GetDouble(), 19.5, 20.5);
    }

    [Fact]
    public async Task NotesAndAChangedAppSelectionAreRegenerated()
    {
        var s = Store(); var m = Add(s, "a");
        RecordingFiles.Regenerate(s, "a", _log.Add);
        Synth.WriteCsv(s.CsvPath("a"), new[] { new Synth.Segment(30, 3.0, 8.0) }, "other.exe", 200);
        m.Notes = "low settings\nsecond line"; m.Process = "other.exe"; m.Pid = 200;
        s.Save(m);
        await RecordingFiles.Idle;
        var json = JsonDocument.Parse(Read(s, "a", "summary.json")).RootElement;
        Assert.Equal(("other.exe", "low settings second line"), (json.GetProperty("process").GetString(), json.GetProperty("notes").GetString()));
        Assert.Contains("User's notes: low settings", Read(s, "a", "report.md"));
    }

    [Fact]
    public void ThePresentMonVersionComesFromTheBundledBuild() =>
        Assert.Equal("2.6.0", MachineInfo.PresentMonVersion(Path.Combine(TestEnv.ProfilesDir, "..", "tools", "PresentMon", "PresentMon.exe")));

    [Fact]
    public void ADiskErrorIsLoggedAndCostsOnlyThatFile()
    {
        var s = Store(); Add(s, "a");
        Directory.CreateDirectory(Path.Combine(s.Root, "a", "report.md"));        // report.md cannot be written
        Directory.CreateDirectory(Path.Combine(s.Root, "index.json"));            // nor the index
        var before = Read(s, "a", "recording.json");
        Assert.True(RecordingFiles.Regenerate(s, "a", _log.Add));
        Assert.True(File.Exists(Path.Combine(s.Root, "a", "summary.json")));
        Assert.True(File.Exists(Path.Combine(s.Root, "a", "timeline.csv")));
        Assert.Contains(_log, l => l.Contains("report.md"));
        Assert.Contains(_log, l => l.Contains("index.json"));
        Assert.Equal(before, Read(s, "a", "recording.json"));
    }

    [Fact]
    public void ABrokenRecordingIsLoggedAndTheOthersStillGetFiles()
    {
        var s = Store(); Add(s, "good"); Add(s, "bad", 2);
        File.WriteAllText(s.CsvPath("bad"), "nothing useful");
        Assert.Equal(1, RecordingFiles.Backfill(s, _log.Add));
        Assert.Equal(new[] { "good" }, Ids(s));
        Assert.Contains(_log, l => l.Contains("bad"));
    }

    [Fact]
    public async Task TheRecorderSavesContextAndWritesTheFilesAfterSaved()
    {
        var store = new RecordingStore(Path.Combine(AppPaths.Recordings, "ctx-" + Guid.NewGuid().ToString("N")));
        try
        {
            var rec = new Recorder(_ => Task.FromResult<ICaptureHost>(new ScriptHost()), () => Array.Empty<GameRecord>(),
                () => new HardwareInfo(new GpuInfo("Test GPU", "NVIDIA", 12L << 30, "1.2"), "Test CPU", 32, new DisplayInfo(2560, 1440, 60, 165, "x")), store);
            bool filesAtSaved = true;
            rec.Saved += m => filesAtSaved = File.Exists(Path.Combine(store.Root, m.Id, "summary.json"));
            await rec.ArmAsync();
            await rec.StartAsync(new AppSettings());
            // the header and at least one reading; opening the Windows counters can take seconds on a cold machine
            bool HasReading() => Directory.EnumerateFiles(store.Root, "telemetry.csv", SearchOption.AllDirectories).Any(f =>
            {
                using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                return TelemetryCsv.Parse(r.ReadToEnd().Split('\n')).Count > 0;
            });
            for (int i = 0; i < 300 && !HasReading(); i++) await Task.Delay(100);
            var meta = await rec.StopAsync();
            await rec.DisposeAsync();                                             // waits for the files
            Assert.NotNull(meta);
            Assert.False(filesAtSaved);
            Assert.Equal((165d, "Test GPU", "1.2", 12288L), (meta!.RefreshHz, meta.Machine!.Gpu, meta.Machine.Driver, meta.Machine.VramMb!.Value));
            var dir = Path.Combine(store.Root, meta.Id);
            var readings = TelemetryCsv.Parse(File.ReadAllLines(Path.Combine(dir, "telemetry.csv")));
            Assert.NotEmpty(readings);
            Assert.All(readings, r => Assert.NotNull(r.RamUsedMb));
            Assert.True(File.Exists(Path.Combine(dir, "summary.json")));
        }
        finally { try { Directory.Delete(store.Root, true); } catch { } }
    }
}

internal static class Read
{
    /// <summary>Reads one file through the settings engine, as a recording would.</summary>
    public static (GameSettingsSnapshot Raw, SettingsSnapshot? Digest) File(string dir, string file, SettingsFormat format, GameProfile? profile, string engine = "")
    {
        var rules = new LocationRules();
        rules.Games.Add(new GameRule { Id = "t", Names = new() { "g" }, Files = new() { new FileRule { Path = "{InstallDir}/" + file, Format = format, Engine = engine } } });
        var game = new GameRecord { Id = "g", Name = "g", Store = Store.Epic, InstallDir = dir };
        var raw = new SettingsCapturer(rules, new UserFolders(null, null, null, null, null, null), forbidden: Array.Empty<string>()).Capture(game);
        return (raw, SettingsDigest.Digest(raw, profile));
    }
}

public class Battlefield6SettingsTests : TempDirTest
{
    private const string Sample =
        "GstKeyBinding.default.Fire 1\nGstInput.MouseSensitivity 0.5\nGstRender.HUD-Enemy -1\nGstRender.ResolutionWidth 2560\nGstRender.ResolutionHeight 1440\n" +
        "GstRender.TextureQuality 2\nGstRender.FrameRateLimit 120.000000\nGstRender.FrameRateLimiterEnable 1\nGstRender.NVIDIAFrameGenerationEnabled 0\n" +
        "GstRender.FrameGeneration 0\nGstRender.ResolutionHertz 164.990997\n";

    private SettingsSnapshot? Digest(string text)
    {
        File.WriteAllText(Path.Combine(Dir, "PROFSAVE_profile"), text);
        return Read.File(Dir, "PROFSAVE_profile", SettingsFormat.KeyValues, null).Digest;
    }

    [Fact]
    public void KeepsTheValuesPlayersSawBeforeAndNothingElse()
    {
        var s = Digest(Sample)!;
        Assert.EndsWith("PROFSAVE_profile", s.SourceFile);
        Assert.NotNull(s.SourceModifiedUtc);
        Assert.Equal("2560x1440", s.Labels["Resolution"]);
        Assert.Equal("2 (raw)", s.Labels["Texture quality"]);
        Assert.Equal("On", s.Labels["Frame rate limiter"]);
        Assert.Equal("120 FPS", s.Labels["Frame rate limit value"]);
        Assert.Equal("164.99 Hz", s.Labels["Refresh rate"]);
        Assert.Equal(120, s.FrameLimitFps);
        Assert.False(s.FrameGen);
        Assert.False(s.Verified);
        Assert.DoesNotContain(s.Labels.Keys.Concat(s.Labels.Values), x => x.Contains("HUD") || x.Contains("Fire") || x.Contains("Mouse"));
    }

    [Fact]
    public void ALimiterThatIsOffSetsNoLimitAndFrameGenerationOnIsReported()
    {
        var s = Digest(Sample.Replace("FrameRateLimiterEnable 1", "FrameRateLimiterEnable 0").Replace("NVIDIAFrameGenerationEnabled 0", "NVIDIAFrameGenerationEnabled 1"))!;
        Assert.Null(s.FrameLimitFps);
        Assert.True(s.FrameGen);
    }

    [Fact]
    public void TheBuiltInRulesFindBattlefieldByItsProgramName()
    {
        var docs = Path.Combine(Dir, "Documents");
        Directory.CreateDirectory(Path.Combine(docs, "Battlefield 6", "settings", "steam"));
        File.WriteAllText(Path.Combine(docs, "Battlefield 6", "settings", "steam", "PROFSAVE_profile"), Sample);
        var game = new GameRecord { Id = "x", Name = "Renamed by the player", Store = Store.Manual, InstallDir = Path.Combine(Dir, "none"), ExeNames = new() { "bf6.exe" } };
        var capturer = new SettingsCapturer(folders: new UserFolders(Dir, docs, null, null, null, null), forbidden: Array.Empty<string>());
        Assert.Equal(120, SettingsDigest.Digest(capturer.Capture(game), null)!.FrameLimitFps);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\u0001garbage")]
    [InlineData("GstRender.\nGstRender.TextureQuality\nGstKeyBinding.x 1\n")]
    public void MalformedFilesGiveNoSnapshot(string bad) => Assert.Null(Digest(bad));
}

public class ProfileSnapshotTests : TempDirTest
{
    private SettingsSnapshot Snapshot(string profile, string name, string text)
    {
        File.WriteAllText(Path.Combine(Dir, name), text);
        var p = TestEnv.Profile(profile);
        var format = p.Config.Files[0].Format == "kv-cfg" ? SettingsFormat.KeyValues : SettingsFormat.Ini;
        return Read.File(Dir, name, format, p, p.Config.Adapter == "ue-gameusersettings" ? "unreal" : "").Digest!;
    }

    [Theory]
    [InlineData("ue-generic", "/Script/Engine.GameUserSettings")]
    [InlineData("fortnite", "/Script/FortniteGame.FortGameUserSettings")]
    public void UnrealGamesRecordExactValuesResolutionAndFrameLimit(string profile, string section)
    {
        var s = Snapshot(profile, "GameUserSettings.ini",
            $"[ScalabilityGroups]\nsg.ResolutionQuality=90\nsg.ShadowQuality=3\n[{section}]\nFrameRateLimit=144.000000\nResolutionSizeX=2560\nResolutionSizeY=1440\nbUseVSync=False\n");
        Assert.Equal("90 (raw)", s.Labels[TestEnv.Profile(profile).ById["res_quality"].Label]);       // not rounded to the nearest level
        Assert.Equal(("2560x1440", "Off", "144 FPS"), (s.Labels["Resolution"], s.Labels["V-Sync"], s.Labels["Frame rate limit"]));
        Assert.Equal(144, s.FrameLimitFps);
        Assert.False(s.Verified);
        Assert.Contains("GameUserSettings.ini", s.SourceFile);
    }

    [Fact]
    public void ApexAndRocketLeagueWorkAsSnapshotOnly()
    {
        var apex = Snapshot("apex-legends", "videoconfig.txt", "\"VideoConfig\"\n{\n\t\"setting.ssao_quality\"\t\t\"9\"\n\t\"setting.volumetric_lighting\"\t\t\"1\"\n}\n");
        Assert.Contains("9 (raw)", apex.Labels.Values);
        Assert.Contains("On", apex.Labels.Values);
        Assert.Null(apex.FrameLimitFps);
        var rl = Snapshot("rocket-league", "TASystemSettings.ini", "[SystemSettings]\nDetailMode=1\nCustomFPS=0\n");
        Assert.Null(rl.FrameLimitFps);                                            // 0 is no limit
        Assert.StartsWith("{Documents}", TestEnv.Profile("rocket-league").Config.Files[0].PathTemplate);
    }

    [Fact]
    public void ProfileNamesAreUsedForSettingsAndTheirLevels()
    {
        var s = Snapshot("rocket-league", "TASystemSettings.ini", "[SystemSettings]\nDetailMode=1\nMaxAnisotropy=4\n");
        Assert.Equal("rocket-league", s.ProfileId);
        Assert.Equal("Quality", s.Labels["Render detail"]);
        Assert.Equal("4x", s.Labels["Anisotropic filtering"]);
    }
}

public class FrameLimitAndTelemetryTests
{
    private static RecordingAnalysis Analyze(double gpu, double cpu, int seconds = 30) =>
        RecordingAnalyzer.Analyze(Synth.Frames(new[] { new Synth.Segment(seconds, gpu, cpu) }), Synth.Modes, 165, OptimizeMode.Balanced);

    private static SummaryContext Context => new() { Id = "r", StartedUtc = new DateTime(2026, 1, 1), Process = "game.exe" };

    [Fact]
    public void AnEnabledLimitSupportsAMatchingCap()
    {
        var capped = Synth.Frames(new[] { new Synth.Segment(30, 4, 4) }).Select((f, i) => f with { FrameMs = 1000.0 / 90, TimeSec = i / 90.0 }).ToList();
        var a = RecordingAnalyzer.Analyze(capped, Synth.Modes, 165, OptimizeMode.Balanced);
        Assert.Equal(LimiterKind.Cap, a.Limiter.Verdict);
        var s = RecordingSummary.Build(Context with { FrameLimitFps = 90 }, a);
        Assert.Equal(("matches", "high", 90d), (s.Presentation.Cap.Setting, s.Limiter.Confidence, s.Presentation.Cap.SettingFps!.Value));
        Assert.Contains("90 FPS frame limit on, matching", ReportBuilder.Markdown(s));
    }

    [Fact]
    public void ALimitTheGameRanPastIsNotTreatedAsActive()
    {
        var s = RecordingSummary.Build(Context with { FrameLimitFps = 60 }, Analyze(9, 4));
        Assert.Equal("exceeded", s.Presentation.Cap.Setting);
        Assert.False(s.Presentation.Cap.Detected);
        Assert.Contains("it was not active", ReportBuilder.Markdown(s));
        Assert.Equal("not seen", RecordingSummary.Build(Context with { FrameLimitFps = 240 }, Analyze(9, 4)).Presentation.Cap.Setting);
        Assert.Null(RecordingSummary.Build(Context, Analyze(9, 4)).Presentation.Cap.Setting);
    }

    private static List<TelemetrySample> Readings() => Enumerable.Range(1, 30).Select(t => new TelemetrySample
    {
        T = t, GpuTempC = 70 + t % 3, GpuCoreMhz = 1800, GpuMemMhz = 9500, GpuUtilPct = 98, GpuPowerW = 349, GpuPowerLimitW = 350,
        Throttle = t <= 24 ? new[] { "power_limit" } : Array.Empty<string>(), VramUsedMb = 11900, VramTotalMb = 12288, CpuPct = 40,
        BusiestCorePct = 95, CorePct = new double[] { 95, 10 }, RamUsedMb = 12000, RamTotalMb = 32768,
        Processes = new[] { ("game.exe", 30.0), ("other,app:1.exe", 8.0) },
    }).ToList();

    [Fact]
    public void TelemetrySurvivesItsCsvAndSkipsDamagedRows()
    {
        var lines = Readings().Select(TelemetryCsv.Row).Prepend(TelemetryCsv.Header).Append("31,70,18").Append("").ToList();
        var back = TelemetryCsv.Parse(lines);
        Assert.Equal(30, back.Count);
        Assert.Equal((349d, "power_limit", "other_app_1.exe"), (back[0].GpuPowerW!.Value, back[0].Throttle![0], back[0].Processes[1].Name));
        var empty = TelemetryCsv.Parse(new[] { TelemetryCsv.Row(new TelemetrySample { T = 1 }) }).Single();
        Assert.Null(empty.GpuTempC); Assert.Null(empty.Throttle);
    }

    [Fact]
    public void SummaryAndReportStateWhatTheReadingsShowAndStayWithinTheirLimits()
    {
        var settings = Enumerable.Range(0, 60).ToDictionary(i => $"setting number {i:00}", i => "3 (raw)");
        var s = RecordingSummary.Build(Context with { Telemetry = Readings(), Settings = settings }, Analyze(9, 4));
        var t = s.Telemetry!;
        Assert.InRange(t.GpuThrottlePct!["power_limit"], 79, 84); Assert.Equal(12288, t.VramTotalMb);
        Assert.Equal("other,app:1.exe", Assert.Single(t.Background).Name);        // the game is not background
        Assert.DoesNotContain(s.Missing, m => m.StartsWith("temperatures"));
        Assert.Contains("CPU temperature", s.Missing);
        var md = ReportBuilder.Markdown(s);
        Assert.Contains("Graphics memory was up to 97% full", md);
        Assert.Contains("held at its power limit", md);
        Assert.Contains("busiest CPU core averaged 95%", md);
        Assert.Contains("## Next tests", md);
        Assert.True(Encoding.UTF8.GetByteCount(md) <= ReportBuilder.MaxBytes);
        Assert.True(Encoding.UTF8.GetByteCount(s.ToJson()) <= RecordingSummary.MaxBytes);
    }

    [Fact]
    public void NoReadingsIsSaidSo()
    {
        var s = RecordingSummary.Build(Context with { Telemetry = new List<TelemetrySample>() }, Analyze(9, 4));
        Assert.Null(s.Telemetry);
        Assert.Contains(s.Missing, m => m.StartsWith("temperatures"));
        Assert.Contains("Not measured.", ReportBuilder.Markdown(s));
    }
}

public class HardwareSamplerTests : TempDirTest
{
    /// <summary>Samples until <paramref name="done"/>: opening the Windows counters takes seconds on a busy or cold PC.</summary>
    private static List<TelemetrySample> Run(string csv, List<string> log, HardwareSampler.Options options, Func<List<TelemetrySample>, bool> done)
    {
        List<TelemetrySample> Read()
        {
            if (!File.Exists(csv)) return new();
            using var r = new StreamReader(new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return TelemetryCsv.Parse(r.ReadToEnd().Split('\n'));
        }
        using (new HardwareSampler(csv, log.Add, options))
            SpinWait.SpinUntil(() => { Thread.Sleep(50); return done(Read()); }, TimeSpan.FromSeconds(30));
        return Read();
    }

    [Fact]
    public void WorksWithoutNvmlAndStillReadsTheRest()
    {
        var log = new List<string>();
        var r = Run(Path.Combine(Dir, "t.csv"), log, new() { Interval = TimeSpan.FromMilliseconds(200), NvmlPath = Path.Combine(Dir, "nvml.dll") }, r => r.Count >= 2);
        Assert.NotEmpty(r);
        var last = r[^1];
        Assert.Null(last.GpuTempC); Assert.Null(last.Throttle);
        Assert.NotNull(last.CpuPct); Assert.NotNull(last.RamTotalMb);
        Assert.Equal(Environment.ProcessorCount, last.CorePct!.Count);
        Assert.Empty(log);
    }

    [Fact]
    public void ADamagedNvmlIsNotFatal()
    {
        var fake = Path.Combine(Dir, "nvml.dll"); File.WriteAllText(fake, "not a library");
        Assert.NotEmpty(Run(Path.Combine(Dir, "t.csv"), new(), new() { Interval = TimeSpan.FromMilliseconds(200), NvmlPath = fake }, r => r.Count >= 1));
    }

    [Fact]
    public void AnUnwritableFileIsLoggedAndNothingThrows()
    {
        var log = new List<string>();
        Run(Path.Combine(Dir, "no", "such", "t.csv"), log, new() { Interval = TimeSpan.FromMilliseconds(100) }, _ => log.Count > 0);
        Assert.Contains(log, l => l.StartsWith("Telemetry stopped"));
    }
}
