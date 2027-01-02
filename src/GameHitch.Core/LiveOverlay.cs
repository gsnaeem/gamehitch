using System.Globalization;
using GameHitch.Core.Analysis;

namespace GameHitch.Core;

/// <summary>How much the notice over the game shows while recording.</summary>
public enum OverlayLevel { Off, Simple, Full }

/// <summary>Names of the overlay levels, as saved with settings and recordings.</summary>
public static class OverlayLevels
{
    /// <summary>The Settings value; anything unknown means the default.</summary>
    public static OverlayLevel Parse(string? text) => TryParse(text) ?? OverlayLevel.Simple;

    private static OverlayLevel? TryParse(string? text) =>
        Enum.TryParse<OverlayLevel>(text, ignoreCase: true, out var level) && Enum.IsDefined(level) ? level : null;

    /// <summary>What a recording stores: "off", "simple" or "full".</summary>
    public static string Key(OverlayLevel level) => level.ToString().ToLowerInvariant();

    /// <summary>
    /// The level a recording was made with. Recordings from before the levels existed only say whether the timer was
    /// shown, which is what "simple" shows. Null when not recorded.
    /// </summary>
    public static OverlayLevel? OfRecording(string? key, bool? timerShown) =>
        TryParse(key) ?? timerShown switch { true => OverlayLevel.Simple, false => OverlayLevel.Off, _ => null };
}

/// <summary>Average and 1% low of a growing set of frame times, without keeping or sorting them.</summary>
public sealed class FrameHistogram
{
    private const double BinMs = 0.05;
    private const int Bins = 10_000;                              // up to 500 ms; anything slower counts as 500
    private readonly int[] _counts = new int[Bins];
    private double _totalMs;

    public int Count { get; private set; }
    public double AvgFps => _totalMs > 0 ? Count * 1000.0 / _totalMs : 0;

    public void Add(double frameMs)
    {
        if (frameMs <= 0) return;
        _counts[Math.Min(Bins - 1, (int)(frameMs / BinMs))]++;
        _totalMs += frameMs;
        Count++;
    }

    /// <summary>1000 / the 99th-percentile frame time (nearest rank, as in the report), to within a bin.</summary>
    public double P1Fps
    {
        get
        {
            if (Count == 0) return 0;
            int above = Count - (int)Math.Ceiling(0.99 * Count);        // frames slower than the one wanted
            for (int i = Bins - 1; i >= 0; i--)
            {
                above -= _counts[i];
                if (above < 0) return 1000.0 / ((i + 0.5) * BinMs);
            }
            return 0;
        }
    }
}

/// <summary>The frames of an earlier completed timed test, to measure the current one against.</summary>
public sealed record PreviousRun(string GameId, string Process, IReadOnlyList<FrameRow> Frames);

/// <summary>The live numbers over the game. Anything that can't be told from the data is null.</summary>
public sealed record LiveReading
{
    public static readonly LiveReading None = new();

    /// <summary>Frames per second over the last second.</summary>
    public double? Fps { get; init; }
    /// <summary>Average frame time over the same second.</summary>
    public double? FrameMs { get; init; }
    /// <summary>1% low over the last 10 seconds.</summary>
    public double? P1Fps { get; init; }
    /// <summary>What is holding the frame rate back right now; only graphics card, processor or cap.</summary>
    public LimiterKind? Limit { get; init; }
    public Confidence LimitConfidence { get; init; }
    /// <summary>Whole-FPS difference of the average so far from the previous test at the same point in its run.</summary>
    public int? AvgDiff { get; init; }
    /// <summary>The same for the 1% low so far.</summary>
    public int? P1Diff { get; init; }
}

/// <summary>
/// Turns the frames seen so far into the live numbers. Fed about once a second while a game is being measured, so each call
/// only looks at the new frames and the last few seconds.
/// </summary>
public sealed class LiveMeter
{
    public const double FpsWindowSec = 1, RecentWindowSec = 10;
    /// <summary>Less recent data than this is too little for a 1% low or a limit.</summary>
    public const double MinRecentSec = 3;
    /// <summary>The comparison starts once the run is long enough to mean something.</summary>
    public const double MinCompareSec = 5;
    private const double CompareSlackSec = 1;
    private const int MinRecentFrames = 30, MinCompareLowFrames = 100;
    /// <summary>No new frames for this long and the numbers are blanked rather than left standing.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);

    private readonly IClock _clock;
    private readonly double _refreshHz;
    private readonly List<FrameRow> _recent = new();

    private IReadOnlyList<FrameRow>? _frames, _previousFrames;
    private FrameHistogram _run = new(), _previous = new();
    private int _seen, _previousSeen;
    private DateTimeOffset _grewAt;
    private LiveReading _last = LiveReading.None;
    private (LimiterKind Kind, Confidence Confidence)? _limit, _pending;
    private bool _hasPending;

    public LiveMeter(IClock clock, double refreshHz) { _clock = clock; _refreshHz = refreshHz; }

    /// <param name="frames">All frames of the game so far, in order; the same list each time, longer.</param>
    /// <param name="previous">The frames of the previous completed test, when there is one.</param>
    public LiveReading Update(IReadOnlyList<FrameRow> frames, IReadOnlyList<FrameRow>? previous = null)
    {
        var now = _clock.UtcNow;
        if (!ReferenceEquals(frames, _frames) || frames.Count < _seen)        // another process became the game
        {
            _frames = frames; _seen = 0; _run = new(); _previousFrames = null;
            _last = LiveReading.None; ForgetLimit();
        }
        if (frames.Count == 0) return LiveReading.None;
        if (frames.Count == _seen)
        {
            if (now - _grewAt <= StaleAfter) return _last;
            ForgetLimit();
            return _last = LiveReading.None;
        }
        for (; _seen < frames.Count; _seen++) _run.Add(frames[_seen].FrameMs);
        _grewAt = now;

        double end = frames[^1].TimeSec, fpsMs = 0, recentMs = 0;
        int fpsFrames = 0;
        _recent.Clear();
        for (int i = frames.Count - 1; i >= 0 && frames[i].TimeSec > end - RecentWindowSec; i--)
        {
            var f = frames[i];
            if (fpsMs < FpsWindowSec * 1000) { fpsMs += f.FrameMs; fpsFrames++; }
            recentMs += f.FrameMs;
            _recent.Add(f);
        }
        _recent.Reverse();

        bool enough = recentMs >= MinRecentSec * 1000 && _recent.Count >= MinRecentFrames;
        double? low = null;
        if (enough)
        {
            var times = new double[_recent.Count];
            for (int i = 0; i < times.Length; i++) times[i] = _recent[i].FrameMs;
            Array.Sort(times);
            low = 1000.0 / times[Math.Max(0, (int)Math.Ceiling(0.99 * times.Length) - 1)];
            Judge(Limiter.Assess(_recent, _refreshHz));
        }
        else ForgetLimit();

        var (avgDiff, lowDiff) = Compare(previous, end);
        return _last = new LiveReading
        {
            Fps = fpsMs > 0 ? fpsFrames * 1000.0 / fpsMs : null,
            FrameMs = fpsFrames > 0 ? fpsMs / fpsFrames : null,
            P1Fps = low,
            Limit = _limit?.Kind,
            LimitConfidence = _limit?.Confidence ?? Confidence.Low,
            AvgDiff = avgDiff,
            P1Diff = lowDiff,
        };
    }

    private void ForgetLimit() { _limit = _pending = null; _hasPending = false; }

    /// <summary>A change of verdict has to be seen twice before it is shown, so the line doesn't flicker on a boundary.</summary>
    private void Judge(LimiterResult result)
    {
        if (result.Verdict == LimiterKind.Unknown) { ForgetLimit(); return; }      // data is missing: show nothing at once
        // mixed and low-confidence verdicts are guesses
        (LimiterKind, Confidence)? seen = result.Verdict is LimiterKind.Gpu or LimiterKind.Cpu or LimiterKind.Cap && result.Confidence != Confidence.Low
            ? (result.Verdict, result.Confidence) : null;
        if (seen == _limit) _hasPending = false;
        else if (_hasPending && seen == _pending) { _limit = seen; _hasPending = false; }
        else { _pending = seen; _hasPending = true; }
    }

    private (int? Avg, int? Low) Compare(IReadOnlyList<FrameRow>? previous, double at)
    {
        if (previous is null || previous.Count == 0) return (null, null);
        if (!ReferenceEquals(previous, _previousFrames)) { _previousFrames = previous; _previousSeen = 0; _previous = new(); }
        while (_previousSeen < previous.Count && previous[_previousSeen].TimeSec <= at) _previous.Add(previous[_previousSeen++].FrameMs);

        if (at < MinCompareSec || at > previous[^1].TimeSec + CompareSlackSec || _previous.Count < MinRecentFrames) return (null, null);
        static int Diff(double before, double after) =>
            (int)(Math.Round(after, MidpointRounding.AwayFromZero) - Math.Round(before, MidpointRounding.AwayFromZero));
        int? low = _previous.Count >= MinCompareLowFrames && _run.Count >= MinCompareLowFrames ? Diff(_previous.P1Fps, _run.P1Fps) : null;
        return (Diff(_previous.AvgFps, _run.AvgFps), low);
    }
}

/// <summary>A <see cref="LiveReading"/> in the words and digits the overlay shows.</summary>
/// <param name="AvgTone">1 clearly higher than the previous test, −1 clearly lower, 0 about the same.</param>
public sealed record OverlayText(string Fps, string Low, string FrameMs, LimiterKind? Limit, string LimitName, string LimitConfidence,
                                 string AvgDiff, string LowDiff, int AvgTone, int LowTone)
{
    public const string NoValue = "–";
    public bool HasLimit => Limit is not null;
    public bool HasDiff => AvgDiff.Length > 0;

    public static OverlayText From(LiveReading? r)
    {
        r ??= LiveReading.None;
        static string Whole(double? v) => v is double x ? Math.Round(x, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : NoValue;
        static string Diff(int? d) => d switch { null => "", 0 => "same", > 0 => "+" + d, _ => "−" + -d };
        static int Tone(int? d) => d >= 2 ? 1 : d <= -2 ? -1 : 0;               // one frame either way is noise
        string name = r.Limit switch
        {
            LimiterKind.Gpu => "Graphics card limit", LimiterKind.Cpu => "Processor limit", LimiterKind.Cap => "Frame rate cap", _ => "",
        };
        return new OverlayText(
            Whole(r.Fps), Whole(r.P1Fps),
            r.FrameMs is double ms ? ms.ToString(ms >= 99.95 ? "0" : "0.0", CultureInfo.InvariantCulture) : NoValue,
            name.Length > 0 ? r.Limit : null, name, name.Length > 0 ? r.LimitConfidence.ToString().ToLowerInvariant() : "",
            Diff(r.AvgDiff), Diff(r.P1Diff), Tone(r.AvgDiff), Tone(r.P1Diff));
    }
}

/// <summary>Everything the full overlay shows at one moment.</summary>
/// <param name="Time">Time left in a timed test, or time elapsed.</param>
/// <param name="Caption">What kind of recording this is.</param>
public sealed record OverlayFrame(string Time, string Caption, OverlayText Text);
