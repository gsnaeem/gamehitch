using System.Globalization;

namespace GameHitch.Core;

/// <summary>Clock abstraction so timed test logic can be tested with a fake clock and no real waits.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Periodic tick source for lead-in and on-screen timers, replaceable in tests.</summary>
public interface ITickSource : IDisposable
{
    event Action? Tick;
    void Start(TimeSpan interval);
    void Stop();
}

public enum TimedTestPhase { Idle, LeadIn, Starting, Running }

public enum TimedTestActionKind
{
    None,
    ShowCountdown,
    CancelLeadIn,
    StartCapture,
    UpdateRunTimer,
    StopComplete,
    StopIncomplete,
}

public readonly record struct TimedTestTransition(TimedTestActionKind Action, int Seconds = 0, int TestSeconds = 0);

/// <summary>Minimal recording metadata needed to choose comparable tests and build warnings.</summary>
public sealed record TimedTestRecord(
    string Id,
    DateTime CreatedUtc,
    string GameId,
    string Process,
    double DurationSec,
    int? TestSeconds,
    bool? TestCompleted,
    OverlayLevel? Overlay = null)
{
    public bool IsTimedTest => TestSeconds is not null;
    public bool IsCompletedTest => TestSeconds is not null && TestCompleted == true;
    public bool IsIncompleteTest => TimedTestRules.IsIncomplete(TestSeconds, TestCompleted);
}

public readonly record struct TimedTestStats(double AvgFps, double P1Fps, int Stutters);

public readonly record struct TimedTestNoticeText(string Detail, string SubDetail, bool Incomplete);

/// <summary>
/// Pure state machine for the 5-second lead-in, capture start, per-second countdown, cancel and early stop.
/// The test length counts from <see cref="CaptureStarted"/>, when recording actually starts.
/// </summary>
public sealed class TimedTestMachine
{
    public const int LeadInSeconds = 5;
    public const int DefaultTestSeconds = 60;
    public static readonly IReadOnlyList<int> AllowedTestSeconds = new[] { 30, 60, 120 };
    private const double Eps = 1e-6;

    private DateTimeOffset _leadInStarted;
    private DateTimeOffset _runStarted;
    private int _lastSecond;
    private bool _cancelPending;

    public TimedTestPhase Phase { get; private set; } = TimedTestPhase.Idle;
    public int TestSeconds { get; private set; }
    public int SecondsLeft { get; private set; }
    public bool IsActive => Phase != TimedTestPhase.Idle;

    public TimedTestTransition Start(int testSeconds, DateTimeOffset now)
    {
        if (Phase != TimedTestPhase.Idle) return new(TimedTestActionKind.None);
        TestSeconds = TimedTestRules.NormalizeSeconds(testSeconds);
        _leadInStarted = now;
        _lastSecond = LeadInSeconds;
        _cancelPending = false;
        SecondsLeft = LeadInSeconds;
        Phase = TimedTestPhase.LeadIn;
        return new(TimedTestActionKind.ShowCountdown, LeadInSeconds, TestSeconds);
    }

    public TimedTestTransition Tick(DateTimeOffset now)
    {
        if (Phase == TimedTestPhase.LeadIn)
        {
            double elapsed = Math.Max(0, (now - _leadInStarted).TotalSeconds);
            if (elapsed + Eps >= LeadInSeconds)
            {
                Phase = TimedTestPhase.Starting;
                SecondsLeft = TestSeconds;
                return new(TimedTestActionKind.StartCapture, 0, TestSeconds);
            }
            int remaining = (int)Math.Ceiling(LeadInSeconds - elapsed - Eps);
            if (remaining < _lastSecond)
            {
                _lastSecond = remaining;
                SecondsLeft = remaining;
                return new(TimedTestActionKind.ShowCountdown, remaining, TestSeconds);
            }
            return new(TimedTestActionKind.None);
        }

        if (Phase == TimedTestPhase.Running)
        {
            double elapsed = Math.Max(0, (now - _runStarted).TotalSeconds);
            if (elapsed + Eps >= TestSeconds)
            {
                int length = TestSeconds;
                Reset();
                return new(TimedTestActionKind.StopComplete, 0, length);
            }
            int remaining = (int)Math.Ceiling(TestSeconds - elapsed - Eps);
            if (remaining < _lastSecond)
            {
                _lastSecond = remaining;
                SecondsLeft = remaining;
                return new(TimedTestActionKind.UpdateRunTimer, remaining, TestSeconds);
            }
            return new(TimedTestActionKind.None);
        }

        return new(TimedTestActionKind.None);
    }

    /// <summary>Called once the capture has actually started. The test length counts from <paramref name="now"/>.</summary>
    public TimedTestTransition CaptureStarted(DateTimeOffset now)
    {
        if (Phase != TimedTestPhase.Starting) return new(TimedTestActionKind.None);
        if (_cancelPending)
        {
            int length = TestSeconds;
            Reset();
            return new(TimedTestActionKind.StopIncomplete, length, length);
        }
        _runStarted = now;
        _lastSecond = TestSeconds;
        SecondsLeft = TestSeconds;
        Phase = TimedTestPhase.Running;
        return new(TimedTestActionKind.UpdateRunTimer, TestSeconds, TestSeconds);
    }

    public void CaptureFailed() => Reset();

    /// <summary>Called when either global shortcut is pressed while the timed test may be active.</summary>
    public TimedTestTransition OnShortcutPressed(DateTimeOffset now)
    {
        if (Phase == TimedTestPhase.LeadIn)
        {
            int length = TestSeconds;
            Reset();
            return new(TimedTestActionKind.CancelLeadIn, 0, length);
        }
        if (Phase == TimedTestPhase.Starting)
        {
            _cancelPending = true;
            return new(TimedTestActionKind.None, 0, TestSeconds);
        }
        if (Phase == TimedTestPhase.Running)
        {
            double elapsed = Math.Max(0, (now - _runStarted).TotalSeconds);
            int remaining = Math.Max(0, (int)Math.Ceiling(TestSeconds - elapsed - Eps));
            int length = TestSeconds;
            Reset();
            return new(TimedTestActionKind.StopIncomplete, remaining, length);
        }
        return new(TimedTestActionKind.None);
    }

    public void StopExternally() => Reset();

    private void Reset()
    {
        Phase = TimedTestPhase.Idle;
        SecondsLeft = 0;
        _lastSecond = 0;
        _cancelPending = false;
    }
}

/// <summary>Tracks whole elapsed seconds once a second for manual recordings.</summary>
public sealed class ElapsedTimerTracker
{
    private const double Eps = 1e-6;
    private bool _running;
    private DateTimeOffset _started;
    private int _lastSecond = -1;

    public bool Running => _running;
    public int ElapsedSeconds => Math.Max(0, _lastSecond);

    public int Start(DateTimeOffset now)
    {
        _running = true;
        _started = now;
        _lastSecond = 0;
        return 0;
    }

    public int? Tick(DateTimeOffset now)
    {
        if (!_running) return null;
        int sec = Math.Max(0, (int)Math.Floor((now - _started).TotalSeconds + Eps));
        if (sec <= _lastSecond) return null;
        _lastSecond = sec;
        return sec;
    }

    public void Stop()
    {
        _running = false;
        _lastSecond = -1;
    }
}

/// <summary>Shared rules for timed test metadata, picking comparable tests, warnings, and plain-English labels.</summary>
public static class TimedTestRules
{
    public static int NormalizeSeconds(int seconds) =>
        TimedTestMachine.AllowedTestSeconds.Contains(seconds) ? seconds : TimedTestMachine.DefaultTestSeconds;

    public static bool IsIncomplete(int? testSeconds, bool? testCompleted) =>
        testSeconds is not null && testCompleted != true;

    public static string TypeLabel(int? testSeconds, bool? testCompleted) => testSeconds is null
        ? "manual"
        : testCompleted == true ? "timed test" : "timed test (incomplete)";

    public static string BadgeText(int? testSeconds, bool? testCompleted) => testSeconds is int s
        ? testCompleted == true ? $"{s} s test" : $"{s} s · incomplete"
        : "";

    public static string DetailLabel(int? testSeconds, bool? testCompleted) => testSeconds is int s
        ? testCompleted == true ? $"{s} s timed test" : $"{s} s timed test (incomplete)"
        : "Manual";

    public static string ReportLabel(int? testSeconds, bool? testCompleted) => testSeconds is int s
        ? testCompleted == true ? $"{s} s test" : $"{s} s test, incomplete"
        : "";

    public static bool SameGame(TimedTestRecord a, TimedTestRecord b) => SameGame(a.GameId, a.Process, b.GameId, b.Process);

    public static bool SameGame(string gameA, string processA, string gameB, string processB) =>
        gameA.Length > 0 || gameB.Length > 0
            ? string.Equals(gameA, gameB, StringComparison.Ordinal)
            : string.Equals(processA, processB, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the newest earlier completed timed test of the same game and planned length, or null.</summary>
    public static TimedTestRecord? FindPreviousCompletedSameLength(TimedTestRecord current, IEnumerable<TimedTestRecord> all)
    {
        if (current.TestSeconds is not int length) return null;
        return all
            .Where(r => r.Id != current.Id && r.CreatedUtc < current.CreatedUtc && SameGame(r, current)
                        && r.TestSeconds == length && r.TestCompleted == true)
            .MaxBy(r => r.CreatedUtc);
    }

    /// <summary>
    /// Chooses the default counterpart in Compare: for a timed test, the previous completed test of the same game and
    /// length when one exists; otherwise the existing closest earlier same-game fallback.
    /// </summary>
    public static TimedTestRecord? FindCompareSuggestion(TimedTestRecord anchor, IEnumerable<TimedTestRecord> all)
    {
        var list = all as IReadOnlyCollection<TimedTestRecord> ?? all.ToList();
        if (FindPreviousCompletedSameLength(anchor, list) is { } match) return match;
        return list
            .Where(r => r.Id != anchor.Id)
            .OrderByDescending(r => SameGame(r, anchor))
            .ThenByDescending(r => r.CreatedUtc < anchor.CreatedUtc)
            .ThenBy(r => Math.Abs((r.CreatedUtc - anchor.CreatedUtc).TotalSeconds))
            .FirstOrDefault();
    }

    public static bool HasDifferentTestLengths(TimedTestRecord before, TimedTestRecord after) =>
        before.TestSeconds is int a && after.TestSeconds is int b && a != b;

    /// <summary>Short warning pills for the Compare view.</summary>
    public static IReadOnlyList<string> CompareCautions(TimedTestRecord before, TimedTestRecord after)
    {
        var list = new List<string>();
        if (before.IsIncompleteTest) list.Add("Before test is incomplete");
        if (after.IsIncompleteTest) list.Add("After test is incomplete");
        if (before.TestSeconds is int a && after.TestSeconds is int b && a != b)
            list.Add($"Different test lengths ({a} s vs {b} s)");
        else if (before.IsTimedTest != after.IsTimedTest)
            list.Add("Timed test vs manual recording");
        if (before.Overlay is { } x && after.Overlay is { } y && x != y)
            list.Add($"Different live overlay ({x} vs {y})");
        return list;
    }

    /// <summary>Plain-English caveats for MCP compare_recordings.</summary>
    public static IReadOnlyList<string> CompareCaveats(TimedTestRecord before, TimedTestRecord after)
    {
        var list = new List<string>();
        if (before.IsIncompleteTest)
            list.Add("The 'before' timed test is incomplete (stopped early), so it may not cover the full test length.");
        if (after.IsIncompleteTest)
            list.Add("The 'after' timed test is incomplete (stopped early), so it may not cover the full test length.");
        if (before.TestSeconds is int a && after.TestSeconds is int b && a != b)
            list.Add($"The timed tests have different planned lengths ({a} s and {b} s), so they may not cover the same play.");
        else if (before.IsTimedTest != after.IsTimedTest)
            list.Add("One run is a timed test and the other is a manual recording.");
        if (before.Overlay is { } o && after.Overlay is { } n && o != n)
            list.Add($"The runs used different live overlay levels ({OverlayLevels.Key(o)} and {OverlayLevels.Key(n)}). The overlay is drawn over the game and can affect frame pacing.");
        return list;
    }

    public static string FormatCountdown(int secondsLeft, int testSeconds) =>
        $"Starting in {Math.Max(1, secondsLeft)} · {testSeconds} s test";

    public static string FormatTimeLeft(int secondsLeft)
    {
        int s = Math.Max(0, secondsLeft);
        return $"{s / 60}:{s % 60:00} left";
    }

    public static string FormatElapsed(int elapsedSeconds)
    {
        int s = Math.Max(0, elapsedSeconds);
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    /// <summary>
    /// Formats the notice shown after a timed test finishes. Never claims a change helped when the play may differ.
    /// </summary>
    public static TimedTestNoticeText FormatResultNotice(int testSeconds, bool completed, TimedTestStats current, TimedTestStats? previous)
    {
        string avg = Num(current.AvgFps);
        string p1 = Num(current.P1Fps);
        string stutters = current.Stutters == 1 ? "1 stutter" : $"{current.Stutters} stutters";

        if (!completed)
        {
            return new(
                $"Avg {avg} FPS, 1% low {p1}, {stutters}",
                "Stopped early · Data kept and marked incomplete",
                Incomplete: true);
        }

        if (previous is { } prev)
        {
            return new(
                $"Avg {avg} ({SignedDiff(prev.AvgFps, current.AvgFps)}), 1% low {p1} ({SignedDiff(prev.P1Fps, current.P1Fps)}), {stutters} ({SignedDiff(prev.Stutters, current.Stutters)})",
                $"vs previous {testSeconds} s test · Play may differ, so this is not proof",
                Incomplete: false);
        }

        return new(
            $"Avg {avg} FPS, 1% low {p1}, {stutters}",
            $"{testSeconds} s test · First completed test of this length",
            Incomplete: false);
    }

    private static string SignedDiff(double before, double after)
    {
        double diff = Math.Round(after, MidpointRounding.AwayFromZero) - Math.Round(before, MidpointRounding.AwayFromZero);
        if (diff == 0) return "same";
        return (diff > 0 ? "+" : "−") + Num(Math.Abs(diff));
    }

    private static string Num(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
}
