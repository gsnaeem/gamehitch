using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Input;
using GameBench.App;
using GameBench.Core.Analysis;
using GameBench.Platform.Recording;

namespace GameBench.Tests;

public class WordsTests
{
    private static HitchReport Stutters(double perMin) => new((int)(perMin * 10), perMin, 0, Array.Empty<Spike>());
    private static LimiterResult Limit(LimiterKind k, Confidence c) => new(k, c, 8, 1, 6, new LimiterShares(.5, .5, 0, 0), false, k == LimiterKind.Cap ? 144 : null);

    [Fact]
    public void LowConfidenceReadsAsProbably()
    {
        Assert.Equal("Probably processor", Words.LimitBadge(LimiterKind.Cpu, Confidence.Low));
        Assert.Equal("Graphics card · high confidence", Words.LimitBadge(LimiterKind.Gpu, Confidence.High));
        Assert.Contains("probably", Words.Headline(Limit(LimiterKind.Gpu, Confidence.Low), Stutters(0), 90, 80));
        Assert.Equal("Mixed", Words.LimitBadge(LimiterKind.Mixed, Confidence.Low));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(0.605, 0.395, 0)]
    [InlineData(0.333, 0.333, 0.334)]
    public void PercentagesAddToOneHundred(double a, double b, double c) => Assert.Equal(100, Words.Percent(a, b, c).Sum());

    [Theory]
    [InlineData(LimiterKind.Gpu)]
    [InlineData(LimiterKind.Cpu)]
    [InlineData(LimiterKind.Cap)]
    [InlineData(LimiterKind.Mixed)]
    [InlineData(LimiterKind.Unknown)]
    public void TryNextNeverPromisesAGain(LimiterKind kind)
    {
        foreach (var perMin in new[] { 0.0, 6.0 })
            foreach (var confidence in new[] { Confidence.Low, Confidence.High })
            {
                var (title, why) = Words.TryNext(Limit(kind, confidence), Stutters(perMin), 100);
                Assert.NotEmpty(title);
                Assert.DoesNotMatch(@"(?i)\+\s?\d+\s?(fps|%)|you('ll| will) (get|gain)|boost", title + " " + why);
            }
    }

    [Fact]
    public void FrequentStuttersComeFirst() => Assert.Contains("background", Words.TryNext(Limit(LimiterKind.Gpu, Confidence.High), Stutters(8), 100).Title);

    [Fact]
    public void ErrorsKeepEveryLineAndUsePlainWords()
    {
        var text = Plain.Error("PresentMon could not open the ETW session.\nThe swap chain of the process had 3 hitches.");
        Assert.Contains("\n", text);
        Assert.DoesNotMatch(BannedWords.Pattern, text);
    }
}

internal static class BannedWords
{
    public const string Pattern = @"(?i)\b(arm|armed|arming|ETW|PresentMon|swap ?chain|process|processes|hitch|hitches)\b";
}

public class UserTextTests
{
    private static string AppSource => Path.Combine(TestEnv.RepoRoot(), "src", "GameBench.App");

    [Fact]
    public void ScreensUseNoEngineWords()
    {
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppSource, "Views"), "*.xaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "(?:Text|Content|Tag|ToolTip|AutomationProperties\\.Name)=\"([^\"{]+)\""))
                if (Regex.IsMatch(m.Groups[1].Value, BannedWords.Pattern)) found.Add($"{Path.GetFileName(file)}: {m.Groups[1].Value}");
        Assert.Empty(found);
    }

    [Fact]
    public void SpokenStringsUseNoEngineWords()
    {
        var files = new[] { "Logic/Words.cs", "ViewModels/HomeViewModel.cs", "ViewModels/SettingsViewModel.cs", "ViewModels/ShellViewModel.cs",
                            "ViewModels/ReportViewModel.cs", "ViewModels/CompareViewModel.cs", "ViewModels/Dialogs.cs", "TrayMenu.cs" };
        var found = new List<string>();
        foreach (var file in files)
            foreach (var line in File.ReadLines(Path.Combine(AppSource, file)))
            {
                var code = line.TrimStart();
                if (code.StartsWith("//") || code.Contains("Log(")) continue;           // the log is for troubleshooting
                // the code inside {…} of an interpolated string is not something the user reads
                code = Regex.Replace(code, @"\{[^{}]*\}", "");
                foreach (Match m in Regex.Matches(code, "\"((?:[^\"\\\\]|\\\\.)*)\""))
                {
                    var text = m.Groups[1].Value;
                    if (text.Contains(' ') && Regex.IsMatch(text, BannedWords.Pattern)) found.Add($"{file}: {text}");
                }
            }
        Assert.Empty(found);
    }
}

public class ChartLogicTests
{
    [Fact]
    public void CloseStuttersMergeAtTheWorstOne()
    {
        var marks = StutterMarks.Cluster(new[] { (1.0, 40.0), (2.0, 90.0), (3.0, 50.0), (60.0, 45.0) }, t => t, 10);
        Assert.Equal(2, marks.Count);
        Assert.Equal((2.0, 90.0, 3), (marks[0].Time, marks[0].WorstMs, marks[0].Count));
        Assert.Equal(60.0, marks[1].Time);
    }

    [Fact]
    public void TrimEndsNeverCross()
    {
        var trim = new TrimRange();
        trim.Load(100, 0, 0);
        trim.SetFrom(500);
        Assert.True(trim.To - trim.From >= TrimRange.MinSpan);
        trim.SetTo(-5);
        Assert.True(trim.From >= 0 && trim.To - trim.From >= TrimRange.MinSpan);
        trim.Reset();
        Assert.True(trim.IsWhole);
    }

    [Fact]
    public void ZoomStartStaysInsideTheRecording()
    {
        var zoom = new ZoomWindow { Span = 600, Window = 60, Start = 10_000 };
        Assert.Equal(540, zoom.Start);
        zoom.Window = double.PositiveInfinity;
        Assert.Equal((0.0, 0.0, 600.0), (zoom.Start, zoom.Max, zoom.Shown));
    }

    [Fact]
    public void EmptySlicesDoNotThrow()
    {
        var (typical, worst, max) = ReportViewModel.Buckets(Array.Empty<Core.FrameRow>(), 0, 100, 50);
        Assert.Equal(0, max);
        Assert.All(typical.Concat(worst), p => Assert.True(double.IsNaN(p.Y)));
    }
}

public class PermissionAndHotkeyTests
{
    [Fact]
    public void NeverPromptsFromTheTrayOrOverAFullScreenGame()
    {
        Assert.False(PermissionRules.ShouldPrepareOnLaunch(direct: false, background: true, firstRunDone: true, askOnStartup: true, fullScreenGame: false));
        Assert.False(PermissionRules.ShouldPrepareOnLaunch(false, false, true, true, fullScreenGame: true));
        Assert.False(PermissionRules.ShouldPrepareOnLaunch(false, false, firstRunDone: false, true, false));
        Assert.True(PermissionRules.ShouldPrepareOnLaunch(false, false, true, true, false));
        Assert.True(PermissionRules.ShouldPrepareOnLaunch(direct: true, background: true, false, false, true));
    }

    [Theory]
    [InlineData(RecorderState.NotArmed, false, false, false, false, PermissionState.NeedsPrompt)]
    [InlineData(RecorderState.NotArmed, true, false, false, false, PermissionState.CanRecord)]
    [InlineData(RecorderState.NotArmed, false, true, false, false, PermissionState.PendingSignOut)]
    [InlineData(RecorderState.NotArmed, false, false, true, false, PermissionState.Declined)]
    [InlineData(RecorderState.Ready, false, false, false, true, PermissionState.AntiCheatFirst)]
    public void PermissionCases(RecorderState state, bool direct, bool signOut, bool declined, bool antiCheat, PermissionState expected) =>
        Assert.Equal(expected, PermissionRules.Resolve(new PermissionFacts { Recorder = state, Direct = direct, PendingSignOut = signOut, Declined = declined, AntiCheatBlocked = antiCheat }));

    [Theory]
    [InlineData("CTRL+A")]
    [InlineData("A")]
    public void TakenOrInvalidHotkeyRestoresThePreviousOne(string candidate)
    {
        var registered = new List<string>();
        var error = HotkeyCapture.TryApply(candidate, "CTRL+SHIFT+F9", h => { registered.Add(h); return h == "CTRL+A" ? "already used" : null; });
        Assert.NotNull(error);
        Assert.Equal("CTRL+SHIFT+F9", registered[^1]);
    }

    [Fact]
    public void KeysBecomeAHotkey()
    {
        Assert.Equal("CTRL+SHIFT+F9", HotkeyCapture.Read(Key.F9, ModifierKeys.Control | ModifierKeys.Shift).Text);
        Assert.Equal(CaptureKind.Cancel, HotkeyCapture.Read(Key.Escape, ModifierKeys.None).Kind);
        Assert.Equal(CaptureKind.Wait, HotkeyCapture.Read(Key.LeftCtrl, ModifierKeys.Control).Kind);
        Assert.Equal(CaptureKind.Unsupported, HotkeyCapture.Read(Key.F9, ModifierKeys.Windows).Kind);
    }

    [Fact]
    public void NoticeSitsInsideTheChosenCornerAtAnyScale()
    {
        var monitor = new PixelRect(-2560, 0, 2560, 1440);
        foreach (var corner in Enum.GetValues<NoticeCorner>())
        {
            var r = Placement.Position(monitor, 300, 42, 1.5, corner);
            Assert.Equal(450, r.Width);
            Assert.True(r.Left >= monitor.Left && r.Left + r.Width <= 0 && r.Top >= 0 && r.Top + r.Height <= 1440);
        }
        Assert.Equal(NoticeCorner.TopRight, Placement.Corner("nonsense"));
    }

    [Fact]
    public void SoundsAreShortDifferentAndScaledByVolume()
    {
        var all = Enum.GetValues<Cue>().Select(c => Tones.Wav(c, 60)).ToList();
        Assert.All(all, w => Assert.InRange(w.Length, 1000, Tones.Rate * 2));
        Assert.Equal(all.Count, all.Select(Convert.ToBase64String).Distinct().Count());
        Assert.All(Tones.Wav(Cue.Saved, 0).Skip(44), b => Assert.Equal(0, b));
    }

    [Fact]
    public void StartupCommandStartsHidden() => Assert.Equal("\"C:\\a b\\GameBench.exe\" --background", RunKeyStartup.Command("C:\\a b\\GameBench.exe"));

    [Fact]
    public void ThemeFollowsWindowsOnlyWhenAsked()
    {
        Assert.False(ThemeManager.ResolveDark("system", windowsUsesLight: true));
        Assert.True(ThemeManager.ResolveDark("dark", true));
        Assert.False(ThemeManager.ResolveDark("light", false));
    }
}
