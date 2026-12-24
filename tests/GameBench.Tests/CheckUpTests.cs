using System.IO;
using System.Windows.Controls;
using GameBench.App;
using GameBench.Platform.Recording;
using GameBench.Platform.Sys;
using GameBench.Platform.Telemetry;

namespace GameBench.Tests;

/// <summary>"Check what's wrong", the settings rows and the short menus. The capture is always a stand-in.</summary>
public class CheckUpTests : IDisposable
{
    private sealed class Keys : IHotkey
    {
        public event Action? Pressed { add { } remove { } }
        public string? Current { get; private set; }
        public string? Register(string hotkey) { Current = hotkey; return null; }
        public void Unregister() => Current = null;
        public void Dispose() { }
    }
    private sealed class Heard : ISounds { public readonly List<Cue> Cues = new(); public void Play(Cue cue, int volume) => Cues.Add(cue); }
    private sealed class NoStartup : IStartup { public bool Enabled { get; private set; } public void Set(bool on) => Enabled = on; }

    /// <summary>A capture whose test recording ends at once, with or without frames.</summary>
    private sealed class Probe : ICaptureHost
    {
        public bool Frames = true;
        public int Tests, DeepChecks, Stops, Segments;
        public string Description => "probe";
        public Task StartAsync(CaptureRequest request, CancellationToken ct)
        {
            Tests++;
            if (Frames) Synth.WriteCsv(request.CsvPath, new[] { new Synth.Segment(6, 6.0, 4.0) }, app: "video.exe", pid: 7);
            else File.WriteAllText(request.CsvPath, Synth.Header + "\n");
            return Task.CompletedTask;
        }
        public Task<CaptureExit> WaitExitAsync(CancellationToken ct) => Task.FromResult(new CaptureExit(0, ""));
        public void Stop() => Stops++;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<string> DiagnoseAsync(CancellationToken ct)
        {
            DeepChecks++;
            return Task.FromResult($"user {Environment.UserDomainName}\\{Environment.UserName}  sid S-1-5-21-111-222-333-1001");
        }
        public Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct) => Task.FromResult<string?>(null);
        public bool StandbyAlive => true;
        public Task BeginSegmentAsync(string csvPath, CancellationToken ct)
        {
            Segments++;
            Synth.WriteCsv(csvPath, new[] { new Synth.Segment(10, 6.0, 4.0) }, app: "bf6.exe", pid: 4242);
            return Task.CompletedTask;
        }
        public Task<long> EndSegmentAsync(CancellationToken ct) => Task.FromResult(1000L);
    }

    private readonly Heard _heard = new();
    private readonly List<string> _ids = new();
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "gb-check-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        foreach (var id in _ids) { try { new RecordingStore().Delete(id); } catch { } }
        try { File.Delete(_cache); } catch { }
    }

    private (ShellViewModel Shell, AppServices Services) Shell(Probe probe, bool direct = true)
    {
        var services = new AppServices(new Outside
        {
            Hotkey = () => new Keys(), Sounds = () => _heard, Startup = () => new NoStartup(),
            Hardware = () => new HardwareInfo(new GpuInfo("GPU", "NVIDIA", 1, "1.0"), "CPU", 16, new DisplayInfo(1920, 1080, 144, 144, "d")),
            Direct = () => direct, PendingSignOut = () => false,
            Capture = _ => _ => Task.FromResult<ICaptureHost>(probe),
        });
        services.Recorder.CollectTelemetry = false;
        services.Recorder.Saved += m => _ids.Add(m.Id);
        return (new ShellViewModel(services, new NoNotice(), new FactsCache(_cache)), services);
    }

    private static async Task Check(SettingsViewModel settings)
    {
        settings.CheckCommand.Execute(null);
        await Wait.Until(() => !settings.Checking);
    }

    [Fact]
    public async Task AWorkingPcGetsOnePlainResultAndAReportToCopy()
    {
        var probe = new Probe();
        var (shell, _) = Shell(probe);
        await shell.Home.PrepareAsync();
        string? copied = null;
        shell.Settings.CopyText = t => copied = t;

        await Check(shell.Settings);
        Assert.StartsWith("Recording works.", shell.Settings.Result);
        Assert.False(shell.Settings.ResultNeedsAttention);
        Assert.Equal((1, 0), (probe.Tests, probe.DeepChecks));              // the slow checks only when something fails

        shell.Settings.CopyReportCommand.Execute(null);
        Assert.Equal(shell.Settings.Report, copied);
        Assert.Contains("== Test recording", copied);
        Assert.Contains("== Recent log", copied);
    }

    [Fact]
    public async Task AFailedTestGathersMoreAndNamesNobody()
    {
        var probe = new Probe { Frames = false };
        var (shell, services) = Shell(probe);
        await shell.Home.PrepareAsync();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        services.Log($@"Could not open {home}\Documents\notes.txt for {Environment.UserName}");

        await Check(shell.Settings);
        Assert.StartsWith("The test saw no frames.", shell.Settings.Result);
        Assert.True(shell.Settings.ResultNeedsAttention);
        Assert.Equal(1, probe.DeepChecks);
        var report = shell.Settings.Report;
        Assert.Contains("== Extra checks", report);
        Assert.Contains(@"%USERPROFILE%\Documents\notes.txt", report);
        Assert.DoesNotContain(home, report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S-1-5-21-111", report);
        Assert.DoesNotMatch($@"(?i)(?<![\p{{L}}\p{{N}}]){System.Text.RegularExpressions.Regex.Escape(Environment.UserName)}(?![\p{{L}}\p{{N}}])", report);
    }

    [Fact]
    public async Task ARunningRecordingIsNeverDisturbed()
    {
        var probe = new Probe();
        var (shell, services) = Shell(probe);
        await shell.Home.PrepareAsync();
        await shell.Home.ToggleAsync();
        Assert.Equal(RecorderState.Recording, services.Recorder.State);

        await Check(shell.Settings);
        Assert.StartsWith("Finish your recording first", shell.Settings.Result);
        Assert.False(shell.Settings.HasReport);
        Assert.Equal((0, 0, 0), (probe.Tests, probe.DeepChecks, probe.Stops));
        Assert.Equal(RecorderState.Recording, services.Recorder.State);
        await shell.Home.ToggleAsync();
    }

    [Fact]
    public async Task WithoutPermissionNothingPromptsAndNothingRecords()
    {
        var probe = new Probe();
        var (shell, services) = Shell(probe, direct: false);
        await Check(shell.Settings);
        Assert.Equal(RecorderState.NotArmed, services.Recorder.State);
        Assert.Equal(0, probe.Tests);
        Assert.Contains("Allow now", shell.Settings.Result);
        Assert.True(shell.Settings.HasReport);
        Assert.True(shell.Settings.NeedsPermission);
    }

    [Fact]
    public void TheNoticeCornerAndVolumeToneWorkFromOneControlEach()
    {
        var (shell, services) = Shell(new Probe());
        var settings = shell.Settings;
        services.Settings.NoticeCorner = "BottomLeft";                       // as saved by an earlier version
        Assert.Equal(2, settings.CornerIndex);
        settings.CornerIndex = 3;
        Assert.Equal("BottomRight", services.Settings.NoticeCorner);
        settings.CornerIndex = -1;
        Assert.Equal("BottomRight", services.Settings.NoticeCorner);

        // in memory only: the settings file is shared with the other test classes, which listen for sounds
        services.Settings.SoundsEnabled = true;
        settings.PlayVolumeTone();
        Assert.Single(_heard.Cues);
        services.Settings.SoundsEnabled = false;
        settings.PlayVolumeTone();
        Assert.Single(_heard.Cues);
        services.Settings.SoundsEnabled = true;
        settings.CornerIndex = 1;
    }

    [Fact]
    public async Task TheMenusHoldOnlyWhatIsNeeded()
    {
        var (shell, services) = Shell(new Probe());
        var id = "ui-" + Guid.NewGuid().ToString("N")[..10];
        _ids.Add(id);
        var meta = new RecordingMeta { Id = id, CreatedUtc = DateTime.UtcNow, GameName = "Game", Process = "bf6.exe", DurationSec = 60 };

        var (tray, row) = OnUiThread(() =>
        {
            static string[] Items(ContextMenu menu) => menu.Items.OfType<MenuItem>().Where(i => i.IsEnabled || i.InputGestureText.Length > 0 || (string)i.Header == "Latest result")
                                                           .Select(i => (string)i.Header).ToArray();
            return (Items(TrayMenu.Build(shell, () => { }, () => { }, () => { })),
                    Items(Menus.ForRecording(shell, new RecordingRow(meta, null), new Button())));
        });
        Assert.Equal(new[] { "Start recording", "Latest result", "Open GameBench", "Quit" }, tray);
        Assert.Equal(new[] { "Rename", "Show files", "Delete" }, row);
        await Task.CompletedTask;
    }

    private static T OnUiThread<T>(Func<T> make)
    {
        T result = default!;
        Exception? failed = null;
        var thread = new Thread(() => { try { result = make(); } catch (Exception ex) { failed = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return failed is null ? result : throw new InvalidOperationException("The UI thread failed.", failed);
    }
}

public class RedactTests
{
    private static string Clean(string text) => Redact.Personal(text,
        new[] { (@"C:\Users\Sam Doe", "%USERPROFILE%"), (@"C:\Users\Sam Doe\AppData\Local", "%LOCALAPPDATA%") },
        new[] { "Sam Doe", "SAM-PC" });

    [Theory]
    [InlineData(@"C:\Users\Sam Doe\AppData\Local\GameBench\logs\session.log", @"%LOCALAPPDATA%\GameBench\logs\session.log")]
    [InlineData(@"c:/users/sam doe/Documents/x.ini", @"%USERPROFILE%/Documents/x.ini")]
    [InlineData(@"--output_file D:\Family Stuff\captures\t.csv --timed 6", @"--output_file ...\t.csv --timed 6")]
    [InlineData(@"C:\Users\SAMDOE~1\AppData\Local\Temp\a.csv", @"...\a.csv")]
    [InlineData(@"\\nas\homes\sam\games\a.exe", @"...\a.exe")]
    [InlineData(@"PresentMon C:\Program Files\GameBench\PresentMon.exe exists=True", @"PresentMon C:\Program Files\GameBench\PresentMon.exe exists=True")]
    [InlineData(@"user SAM-PC\Sam Doe  sid S-1-5-21-1-2-3-1001", @"user <you>\<you>  sid <account>")]
    [InlineData("mail sam@example.com, see https://example.com/a", "mail <email>, see https://example.com/a")]
    public void PathsAndNamesAreTakenOut(string raw, string clean) => Assert.Equal(clean, Clean(raw));
}
