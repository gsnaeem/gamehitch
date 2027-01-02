using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings.Changes;
using GameHitch.Platform.Changes;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.App;

/// <summary>
/// Developer tool: <c>GameHitch.exe --screenshot outDir [--screens a,b] [--theme dark,light] [--size 1280x800] [--scale 1]</c>.
/// Renders screens off-screen (no window is ever visible) with invented recordings in a throwaway folder. Nothing on this
/// PC is touched: no hotkey, sound, autostart entry, hardware probe or real library.
/// </summary>
internal static class Screenshot
{
    private sealed class FakeHotkey : IHotkey
    {
        public bool Taken;
        public event Action? Pressed { add { } remove { } }
        public string? Current { get; private set; }
        public string? Register(string hotkey) { if (Taken) return "taken"; Current = hotkey; return null; }
        public void Unregister() => Current = null;
        public void Dispose() { }
    }
    private sealed class Silent : ISounds { public void Play(Cue cue, int volume) { } }
    private sealed class NoStartup : IStartup { public bool Enabled { get; private set; } = true; public void Set(bool on) => Enabled = on; }
    private sealed class NoTicks : GameHitch.Core.ITickSource { public event Action? Tick { add { } remove { } } public void Start(TimeSpan interval) { } public void Stop() { } public void Dispose() { } }

    private sealed class Offline : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancel) =>
            throw new System.Net.Http.HttpRequestException("No network in screenshots.");
    }

    private static readonly string[] All =
    {
        "firstrun", "firstrun-done", "home-ready", "home-recording", "home-noframes", "home-starting", "home-saving", "home-problem-permission",
        "home-problem-declined", "home-problem-signout", "home-problem-helper", "home-problem-anticheat", "home-problem-hotkey",
        "home-empty", "recordings", "recordings-search", "recordings-empty", "report", "report-smoothness", "report-stutter", "report-hardware", "report-settings", "report-nosettings",
        "report-nosettings-overview", "report-nohardware", "report-trimmed",
        "report-limit", "report-limit-low", "report-limit-cap", "report-limit-none", "report-target", "report-target-far", "report-target-cap",
        "compare", "compare-all", "compare-nochange", "compare-legacy", "compare-diffgames", "compare-missingframes", "compare-empty", "settings", "settings-advanced",
        "changes-pending", "changes-blocked", "changes-history", "changes-empty", "changes-off",
        "find-start", "find-forget", "find-change", "find-working", "find-results", "find-none", "find-file", "find-problem", "find-done", "find-recording",
        "settings-check", "dialog-delete", "dialog-quit", "dialog-tray", "tray", "overlay-recording", "overlay-saved", "overlay-error",
        "overlay-countdown", "overlay-timed-running", "overlay-manual-elapsed", "overlay-timed-done", "overlay-timed-incomplete",
        "overlay-full-timed", "overlay-full-starting", "overlay-full-manual", "overlay-full-cap",
    };

    public static async Task RunAsync(string outDir, string[] args)
    {
        string? Arg(string name) => args.SkipWhile(x => x != name).Skip(1).FirstOrDefault();
        var screens = Arg("--screens")?.Split(',') ?? All;
        var themes = Arg("--theme")?.Split(',') ?? new[] { "dark", "light" };
        var size = (Arg("--size") ?? "1280x800").Split('x').Select(int.Parse).ToArray();
        double scale = double.Parse(Arg("--scale") ?? "1", System.Globalization.CultureInfo.InvariantCulture);

        Directory.CreateDirectory(outDir);
        var data = Path.Combine(Path.GetTempPath(), "gb-demo-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("GAMEHITCH_DATA", data);       // must happen before anything touches AppPaths
        var errors = new List<string>();
        try
        {
            var hotkey = new FakeHotkey();
            var outside = new Outside
            {
                Hotkey = () => hotkey, TimedTestHotkey = () => new FakeHotkey(), TickSource = () => new NoTicks(),
                Sounds = () => new Silent(), Startup = () => new NoStartup(),
                Hardware = () => new HardwareInfo(new GpuInfo("NVIDIA GeForce RTX 3080 Ti", "NVIDIA", 12L << 30, ""), "AMD Ryzen 7 5800X", 32,
                                                  new DisplayInfo(2560, 1440, 165, 165, "demo")),
                Direct = () => true, PendingSignOut = () => false,
                Capture = _ => _ => throw new InvalidOperationException("No capture in screenshots."),
                // settings: nothing of this PC's is read, downloaded or picked
                Tuning = new DemoTuning(),
                SettingsData = data, Folders = new UserFolders(null, null, null, null, null, null), PickFile = () => null,
                CatalogueHandler = new Offline(), RunningPrograms = () => Array.Empty<string>(),
                Agents = () => new AgentConnector(AgentRoots.Empty(), new RealProcessRunner(), @"C:\Program Files\GameHitch\GameHitch.exe"),
            };
            var services = new AppServices(outside);
            await services.HardwareAsync;
            DemoData.Seed(services.Store);
            services.Games = DemoData.Games;
            var empty = new AppServices(outside);
            await empty.HardwareAsync;

            foreach (var theme in themes)
            {
                ThemeManager.Load(theme == "dark");
                foreach (var screen in screens)
                {
                    var name = $"{screen}-{theme}-{size[0]}x{size[1]}{(scale == 1 ? "" : $"@{scale * 100:0}")}.png";
                    try
                    {
                        hotkey.Taken = screen == "home-problem-hotkey";
                        var image = await RenderAsync(screen, services, size[0], size[1], scale);
                        SavePng(image, Path.Combine(outDir, name));
                    }
                    catch (Exception ex) { errors.Add($"{name}: {ex}"); }
                }
            }
        }
        finally
        {
            var log = Path.Combine(outDir, "error.txt");
            if (errors.Count > 0) File.WriteAllLines(log, errors); else File.Delete(log);
            try { Directory.Delete(data, true); } catch { }
        }
    }

    private static Task Idle() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle).Task;

    private static async Task<BitmapSource> RenderAsync(string screen, AppServices services, int width, int height, double scale)
    {
        if (screen.StartsWith("overlay-"))
        {
            var pill = new NoticePill { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            int canvasWidth = 420;
            switch (screen)
            {
                case "overlay-recording":
                    pill.Set(NoticeKind.Recording, "Ctrl+Shift+F9 to stop");
                    break;
                case "overlay-saved":
                    pill.Set(NoticeKind.Saved, "Battlefield 6");
                    break;
                case "overlay-countdown":
                    pill.Set(NoticeKind.Countdown, GameHitch.Core.TimedTestRules.FormatCountdown(4, 60));
                    break;
                case "overlay-timed-running":
                    pill.Set(NoticeKind.Timer, GameHitch.Core.TimedTestRules.FormatTimeLeft(42));
                    break;
                case "overlay-manual-elapsed":
                    pill.Set(NoticeKind.Timer, GameHitch.Core.TimedTestRules.FormatElapsed(83));
                    break;
                case "overlay-full-timed":
                    pill.SetOverlay(Overlay("0:42 left", "60 s test", new() { Fps = 142, P1Fps = 96, FrameMs = 7.04,
                        Limit = LimiterKind.Gpu, LimitConfidence = Confidence.High, AvgDiff = 6, P1Diff = -3 }));
                    break;
                case "overlay-full-starting":
                    pill.SetOverlay(Overlay("1:00 left", "60 s test", LiveReading.None));
                    break;
                case "overlay-full-manual":
                    pill.SetOverlay(Overlay("12:07", "Recording", new() { Fps = 58, P1Fps = 41, FrameMs = 17.2,
                        Limit = LimiterKind.Cpu, LimitConfidence = Confidence.Medium }));
                    break;
                case "overlay-full-cap":
                    pill.SetOverlay(Overlay("0:08 left", "120 s test", new() { Fps = 1000, P1Fps = 987, FrameMs = 1.0,
                        Limit = LimiterKind.Cap, LimitConfidence = Confidence.High, AvgDiff = 0, P1Diff = 112 }));
                    break;
                case "overlay-timed-done":
                {
                    var text = GameHitch.Core.TimedTestRules.FormatResultNotice(60, true, new(128, 94, 2), new(122, 96, 3));
                    pill.Set(NoticeKind.Saved, text.Detail, text.SubDetail);
                    canvasWidth = 520;
                    break;
                }
                case "overlay-timed-incomplete":
                {
                    var text = GameHitch.Core.TimedTestRules.FormatResultNotice(60, false, new(118, 86, 4), null);
                    pill.Set(NoticeKind.Incomplete, text.Detail, text.SubDetail);
                    canvasWidth = 520;
                    break;
                }
                default:
                    pill.Set(NoticeKind.Failed, "Open GameHitch");
                    break;
            }
            var game = new Border { Background = new SolidColorBrush(Color.FromRgb(0x5B, 0x66, 0x72)), Child = pill };
            return await Capture(game, canvasWidth, screen.StartsWith("overlay-full") ? 180 : 100, scale);
        }

        var cacheFile = Path.Combine(Path.GetTempPath(), "gb-cache-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        var shell = new ShellViewModel(services, new NoNotice(), new FactsCache(cacheFile));
        var home = shell.Home;
        bool empty = screen is "home-empty" or "recordings-empty" or "compare-empty";
        if (!empty) { await shell.Library.ReloadAsync(); await shell.Library.Indexed; }
        else SetEmpty(shell.Library);
        RecordingRow Row(string game) => shell.Library.Rows.First(r => r.GameName == game);

        switch (screen)
        {
            case "firstrun": home.PreviewPermission = PermissionState.NeedsPrompt; shell.Go(Page.FirstRun); break;
            case "firstrun-done": shell.FirstRunPreviewDone = true; shell.Go(Page.FirstRun); break;
            case "home-recording":
                home.PreviewState = RecorderState.Recording;
                for (int i = 0; i < 30; i++)
                    home.OnLive(new LiveStats("bf6.exe", 100, 130 + i, 132 + 11 * Math.Sin(i / 3.0) - (i == 19 ? 46 : 0), 1), 133 + i);
                break;
            case "home-noframes":
                home.PreviewState = RecorderState.Recording;
                home.PreviewNoFrames();
                break;
            case "home-starting": home.PreviewState = RecorderState.Starting; break;
            case "home-saving": home.PreviewState = RecorderState.Saving; break;
            case "home-problem-permission": home.PreviewPermission = PermissionState.NeedsPrompt; break;
            case "home-problem-declined": home.PreviewPermission = PermissionState.Declined; break;
            case "home-problem-signout": home.PreviewPermission = PermissionState.PendingSignOut; break;
            case "home-problem-helper": home.PreviewPermission = PermissionState.HelperStopped; home.Error = "The recording helper closed unexpectedly."; break;
            case "home-problem-anticheat": home.PreviewPermission = PermissionState.AntiCheatFirst; home.RunningAntiCheatGame = () => "Battlefield 6"; break;
            case "recordings" or "recordings-empty": shell.Go(Page.Recordings); break;
            case "recordings-search": shell.Library.Search = "driver"; shell.Go(Page.Recordings); break;
            case "report" or "report-smoothness" or "report-stutter" or "report-hardware" or "report-settings"
                 or "report-nosettings" or "report-nosettings-overview" or "report-nohardware" or "report-trimmed"
                 or "report-limit" or "report-limit-low" or "report-limit-cap" or "report-limit-none"
                 or "report-target" or "report-target-far" or "report-target-cap":
                var report = shell.Report;
                var opened = Row(screen switch
                {
                    "report-nosettings" or "report-nosettings-overview" or "report-nohardware" or "report-limit-none" => "PlanetSide 2",
                    "report-limit-cap" or "report-target-cap" => "Rocket League",
                    _ => "Battlefield 6",
                }).Meta;
                // the older Battlefield run is the one the graphics card held back
                if (screen is "report-limit" or "report-target" or "report-target-far") opened = shell.Library.Rows.Last(r => r.GameName == "Battlefield 6").Meta;
                if (screen is "report-trimmed") { opened.RangeFrom = 30; opened.RangeTo = 0; }
                shell.OpenReport(opened);
                await report.Pending;
                report.SelectedTab = screen switch
                {
                    "report-smoothness" or "report-stutter" => ReportViewModel.StuttersTab, "report-hardware" or "report-nohardware" => ReportViewModel.HardwareTab,
                    "report-settings" or "report-nosettings" => ReportViewModel.SettingsTab,
                    "report-limit" or "report-limit-low" or "report-limit-cap" or "report-limit-none"
                        or "report-target" or "report-target-far" or "report-target-cap" => ReportViewModel.LimitTab,
                    _ => ReportViewModel.OverviewTab,
                };
                if (screen is "report-smoothness" or "report-stutter")
                {
                    if (screen == "report-stutter" && report.Stutters.Count > 0)
                        report.ChooseStutter(report.Stutters[report.Stutters.Count / 2].Time);
                    await report.StripPending;
                }
                await report.ChangesPending;
                if (screen.StartsWith("report-target"))
                {
                    double fps = screen == "report-target" ? 120 : screen == "report-target-far" ? 240 : 165;
                    report.Target = report.Targets.First(t => t.Fps == fps);
                    await report.PlanPending;
                }
                break;
            case "compare" or "compare-all" or "compare-nochange" or "compare-legacy" or "compare-diffgames" or "compare-missingframes" or "compare-empty":
                shell.Go(Page.Compare);
                if (screen == "compare-empty") { shell.Compare.Open(); break; }
                if (screen == "compare-diffgames")
                {
                    shell.Compare.Open(Row("Battlefield 6").Meta.Id);
                    shell.Compare.First = shell.Compare.Choices.First(c => c.Row.GameName == "Cyberpunk 2077");
                    shell.Compare.Second = shell.Compare.Choices.First(c => c.Row.GameName == "Battlefield 6");
                    await shell.Compare.Pending;
                    break;
                }
                if (screen == "compare-missingframes")
                {
                    shell.Compare.Open(Row("Battlefield 6").Meta.Id);
                    await shell.Compare.Pending;
                    shell.Compare.PreviewMissingBeforeStrip();
                    break;
                }
                shell.Compare.Open(Row(screen == "compare-nochange" ? "Cyberpunk 2077" : screen == "compare-legacy" ? "Rocket League" : "Battlefield 6").Meta.Id);
                await shell.Compare.Pending;
                if (screen == "compare-all") shell.Compare.ShowAllCommand.Execute(null);
                break;
            case "settings" or "settings-advanced" or "settings-check":
                home.PreviewPermission = PermissionState.CanRecord;
                shell.Go(Page.Settings);
                shell.Settings.AdvancedOpen = screen == "settings-advanced";
                if (screen is "settings" or "settings-advanced" or "settings-check")
                    shell.Settings.PreviewAgents(new[]
                    {
                        new AgentInfo(AgentId.ClaudeCode, "Claude Code", "", AgentState.Connected, "Restart Claude Code to pick up the change.", "Restart Claude Code to pick up the change.", true),
                        new AgentInfo(AgentId.CodexCli, "Codex CLI", "", AgentState.NotConnected, null, "Restart Codex to pick up the change.", true),
                        new AgentInfo(AgentId.GeminiCli, "Gemini CLI", "", AgentState.ConnectedOtherCopy, null, "Restart Gemini CLI to pick up the change.", false),
                        new AgentInfo(AgentId.Cursor, "Cursor", "", AgentState.NotConnected, null, "Restart Cursor to pick up the change.", false),
                        new AgentInfo(AgentId.ClaudeDesktop, "Claude Desktop", "", AgentState.Connected, "Quit Claude Desktop completely and open it again.", "Quit Claude Desktop completely and open it again.", false),
                    });
                if (screen == "settings-check")
                    shell.Settings.Show("Recording works. GameHitch saw frames from apps on your screen. If something else is wrong, copy the report and paste it where you ask for help.",
                                        attention: false, report: "GameHitch report");
                break;
            case var _ when screen.StartsWith("changes-"):
                PreviewChanges(shell.Changes, screen);
                shell.Go(Page.Changes);
                break;
            case var _ when screen.StartsWith("find-"):
                shell.OpenReport(Row("PlanetSide 2").Meta);
                await shell.Report.Pending;
                PreviewFind(shell.Find, screen);
                break;
            case "dialog-delete": shell.Go(Page.Recordings); _ = shell.DeleteAsync(Row("PlanetSide 2")); break;
            case "dialog-quit": home.PreviewState = RecorderState.Recording; _ = shell.Ask(Dialogs.QuitWhileRecording()); break;
            case "dialog-tray": _ = shell.Ask(Dialogs.KeepsRunning(home.HotkeyText)); break;
        }
        if (screen.StartsWith("home")) home.Refresh();
        shell.HardwareArrived();

        try
        {
            if (screen == "tray")
            {
                home.PreviewState = RecorderState.Ready;
                var menu = TrayMenu.Build(shell, () => { }, () => { }, () => { });
                return await Capture(menu, 0, 0, scale);
            }
            // pages that scroll are drawn whole only when expanded, so normal screenshots show what fits at the target window size
            var view = new ShellView { DataContext = shell, Width = width, Height = screen == "settings-advanced" ? Math.Max(height, 1320) : height };
            var compare = view.Pages.Children.OfType<CompareView>().Single();
            if (screen == "compare-missingframes") view.Loaded += (_, _) => compare.FrameTimes.BringIntoView();
            if (screen is "compare-nochange" or "compare-legacy") view.Loaded += (_, _) => compare.Scroll.ScrollToEnd();
            return await Capture(view, width, (int)view.Height, scale, screen == "compare-all" ? compare.Scroll : null);
        }
        finally { try { File.Delete(cacheFile); } catch { } }
    }

    /// <summary>A made-up suggestion and history, worded by the same code as the real ones. No file is read or written.</summary>
    private static void PreviewChanges(ChangesViewModel changes, string screen)
    {
        var game = new GameRecord { Id = "demo:invented-racer", Name = "Invented Racer", Store = Store.Manual, InstallDir = "" };
        const string Label = "{LocalAppData}/Invented Racer/Saved/Config/Windows/GameUserSettings.ini";
        const string Path = @"C:\Users\Alex\AppData\Local\Invented Racer\Saved\Config\Windows\GameUserSettings.ini";
        var now = DateTime.UtcNow;
        ChangeProposal Proposal(char id, string key, string from, string to, double hoursAgo) =>
            new(new string(id, 32), now.AddHours(-hoursAgo), game.Id, Label, new string('0', 32), "ScalabilityGroups", key, from, to);
        PastChange Past(ChangeProposal p, ChangeState state, string name, string from, string to, KeptState kept = KeptState.NotChecked, string? found = null) =>
            ChangesViewModel.Row(new ChangeRecord(p, state, game.Name, name, state == ChangeState.Dismissed ? null : p.CreatedUtc.AddMinutes(4),
                state == ChangeState.Undone ? p.CreatedUtc.AddHours(1) : null, kept, found), new ChangeDescription(name, from, to, found, Path), game);

        var pending = Proposal('a', "sg.ShadowQuality", "3", "2", 0.1);
        bool blocked = screen == "changes-blocked";
        var card = screen is "changes-pending" or "changes-blocked"
            ? ChangesViewModel.Card(new ChangePreview(pending, "Shadows", "Epic", "High", Path, null,
                blocked ? ChangeProblem.GameRunning : ChangeProblem.None, blocked ? ChangeResult.Text(ChangeProblem.GameRunning) : ""), pending, game)
            : null;
        var history = screen is "changes-empty" or "changes-pending" or "changes-blocked" ? Array.Empty<PastChange>() : new[]
        {
            Past(Proposal('b', "sg.EffectsQuality", "3", "1", 2), ChangeState.Applied, "Effects", "Epic", "Medium"),
            Past(Proposal('c', "sg.ViewDistanceQuality", "3", "2", 26), ChangeState.Applied, "View distance", "Epic", "High", KeptState.Kept, "2"),
            Past(Proposal('d', "sg.GlobalIlluminationQuality", "3", "2", 50), ChangeState.Applied, "Global illumination", "Epic", "High", KeptState.NotKept, "Epic"),
            Past(Proposal('e', "sg.AntiAliasingQuality", "3", "1", 74), ChangeState.Undone, "Anti-aliasing", "Epic", "Medium"),
            Past(Proposal('f', "sg.ResolutionQuality", "100", "75", 98), ChangeState.Dismissed, "Resolution scale", "100", "75"),
        };
        changes.Preview(enabled: screen != "changes-off", card, history,
            screen == "changes-history" ? "Changed. GameHitch saved a copy of the file first. Record again to see whether the game keeps it." : "");
    }

    private static OverlayFrame Overlay(string time, string caption, LiveReading reading) => new(time, caption, OverlayText.From(reading));

    private static void PreviewFind(FindViewModel find, string screen)
    {
        var game = DemoData.Games.First(g => g.Name == "PlanetSide 2");
        var lines = new[] { "Shadow Quality: 2", "Texture Quality: 3", "Fullscreen Mode: 1", "Frame Rate Limit: 144", "VSync: 0", "and 14 more" };
        CandidateRow Row(string file, string detail) => new(file, detail, @"C:\Games\PlanetSide 2\" + file, lines, new ChosenFile("{GameFolder}/" + file, default));
        switch (screen)
        {
            case "find-start": find.Preview(game, FindStep.Choose); break;
            case "find-forget": find.Preview(game, FindStep.Choose, hasChoice: true); break;
            case "find-change": find.Preview(game, FindStep.ChangeIt); break;
            case "find-working": find.Preview(game, FindStep.Working, "Looking for what changed. This can take 20 seconds."); break;
            case "find-results":
                find.Preview(game, FindStep.Results, candidates: new[]
                {
                    Row("UserOptions.ini", "3 settings in it changed."), Row("InputProfile.ini", "This file changed. It holds 4 graphics settings."),
                    Row("Launcher.ini", "The game saved this file, but no graphics setting in it changed."),
                });
                break;
            case "find-none": find.Preview(game, FindStep.Message, "No settings file changed. Check that you changed a graphics setting and closed the game, or pick the file yourself."); break;
            case "find-file": find.Preview(game, FindStep.Confirm, SettingsCapturer.Explain(default), path: @"C:\Games\PlanetSide 2\UserOptions.ini", lines: lines); break;
            case "find-problem": find.Preview(game, FindStep.Message, "That file is binary, so GameHitch can't read settings from it."); break;
            case "find-done": find.Preview(game, FindStep.Message, "Done. GameHitch will use this file from your next recording.", finished: true); break;
            case "find-recording": find.Preview(game, FindStep.Message, "You're recording. GameHitch doesn't look through files then. Finish the recording and try again."); break;
        }
    }

    private static void SetEmpty(LibraryViewModel library) => library.ShowEmpty();

    /// <summary>Lays an element out in a window that is never shown and renders it. A width of 0 means "as big as it wants".</summary>
    private static async Task<BitmapSource> Capture(FrameworkElement element, int width, int height, double scale, ScrollViewer? expand = null)
    {
        var parameters = new HwndSourceParameters("GameHitchScreenshot")
        {
            Width = 1, Height = 1, PositionX = -32000, PositionY = -32000, WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 | 0x08000000,
        };
        using var source = new HwndSource(parameters);
        source.RootVisual = element;
        for (int pass = 0; pass < 3; pass++)
        {
            var available = width > 0 ? new Size(width, height) : new Size(double.PositiveInfinity, double.PositiveInfinity);
            element.Measure(available);
            var size = width > 0 ? new Size(width, height) : element.DesiredSize;
            element.Arrange(new Rect(size));
            element.UpdateLayout();
            await Idle();
            await Task.Delay(60);
            if (pass < 2 && expand is { ScrollableHeight: > 0 })
            {
                height += (int)Math.Ceiling(expand.ScrollableHeight);
                element.Height = height;
            }
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        bitmap.Freeze();
        source.RootVisual = null;
        return bitmap;
    }

    private static void SavePng(BitmapSource image, string path)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }
}
