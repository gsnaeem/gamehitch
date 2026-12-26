namespace GameHitch.Core.Analysis;

/// <summary>A stretch of a recording left out of the analysis, in seconds from the start of the recording.</summary>
public sealed record ExcludedRange(double From, double To, string Reason);

/// <param name="Note">Set when stretches were detected but nothing was excluded.</param>
public sealed record ExclusionResult(IReadOnlyList<ExcludedRange> Ranges, string? Note)
{
    public static readonly ExclusionResult None = new(Array.Empty<ExcludedRange>(), null);
    public bool Contains(double t) => Ranges.Any(r => t >= r.From && t <= r.To);
}

/// <summary>Finds stretches that are not gameplay. Deliberately narrow: an ordinary hitch, even a long single one, stays.</summary>
public static class Exclusions
{
    public const double StartupWindowSec = 30, StartupGapSec = 10, StallMs = 250, LoadingStallSec = 2, MaxExcludedShare = 0.25;
    private const double PadSec = 1;

    public static ExclusionResult Detect(IReadOnlyList<FrameRow> frames, IReadOnlyList<string> presentModes)
    {
        if (frames.Count == 0) return ExclusionResult.None;
        double end = frames[^1].TimeSec;
        var composed = ComposedRuns(frames, presentModes);

        var ms = frames.Select(f => f.FrameMs).ToArray();
        Array.Sort(ms);
        double stall = Math.Max(StallMs, 10 * ms[ms.Length / 2]);
        var stalls = frames.Where(f => f.FrameMs >= stall).Select(f => (From: Math.Max(0, f.TimeSec - f.FrameMs / 1000), To: f.TimeSec, f.FrameMs)).ToList();

        var found = new List<ExcludedRange>();

        // startup: focus changes or very long frames right after the recording began
        // Each must follow the start, or the one before it, closely: a lone long frame half a minute in is not startup.
        double startupTo = 0;
        foreach (var (from, to) in composed.Concat(stalls.Select(s => (s.From, s.To))).OrderBy(x => x.From))
            if (from <= StartupWindowSec && from <= startupTo + StartupGapSec && to <= 2 * StartupWindowSec) startupTo = Math.Max(startupTo, to);
        if (startupTo > 0) found.Add(new ExcludedRange(0, Math.Min(end, startupTo + PadSec), "startup (long frames or game window not in front)"));

        foreach (var (from, to) in composed)
            found.Add(new ExcludedRange(Math.Max(0, from - PadSec), Math.Min(end, to + PadSec), "focus lost (presentation switched to Composed)"));

        // loading: several very long frames close together that add up to seconds of standing still
        for (int i = 0; i < stalls.Count;)
        {
            int j = i; double stalled = stalls[i].FrameMs / 1000;
            while (j + 1 < stalls.Count && stalls[j + 1].From - stalls[j].To <= 5) stalled += stalls[++j].FrameMs / 1000;
            if (stalled >= LoadingStallSec) found.Add(new ExcludedRange(stalls[i].From, stalls[j].To, "loading stall"));
            i = j + 1;
        }

        var merged = Merge(found);
        double excluded = merged.Sum(r => r.To - r.From);
        if (merged.Count > 0 && excluded > MaxExcludedShare * end)
            return new ExclusionResult(Array.Empty<ExcludedRange>(),
                FormattableString.Invariant($"Nothing was excluded: the stretches that look like startup, loading or focus loss cover {100 * excluded / end:0}% of the recording, too much to drop automatically. Trim the range by hand."));
        return new ExclusionResult(merged, null);
    }

    /// <summary>Composed presentation lasting a second or more, only in a recording that otherwise flips independently
    /// (a windowed game is Composed throughout, which is not focus loss).</summary>
    private static List<(double From, double To)> ComposedRuns(IReadOnlyList<FrameRow> frames, IReadOnlyList<string> modes)
    {
        var isComposed = modes.Select(m => m.StartsWith("Composed", StringComparison.OrdinalIgnoreCase)).ToArray();
        var isFlip = modes.Select(m => m.Contains("Independent Flip", StringComparison.OrdinalIgnoreCase)).ToArray();
        double total = 0, flip = 0;
        foreach (var f in frames) { total += f.FrameMs; if (f.PresentMode < isFlip.Length && isFlip[f.PresentMode]) flip += f.FrameMs; }
        var runs = new List<(double From, double To)>();
        if (flip < 0.7 * total) return runs;

        foreach (var f in frames)
        {
            if (f.PresentMode >= isComposed.Length || !isComposed[f.PresentMode]) continue;
            double from = Math.Max(0, f.TimeSec - f.FrameMs / 1000);
            if (runs.Count > 0 && from - runs[^1].To <= 2) runs[^1] = (runs[^1].From, f.TimeSec);
            else runs.Add((from, f.TimeSec));
        }
        runs.RemoveAll(r => r.To - r.From < 1);
        return runs;
    }

    private static List<ExcludedRange> Merge(List<ExcludedRange> ranges)
    {
        var result = new List<ExcludedRange>();
        foreach (var r in ranges.OrderBy(r => r.From))
        {
            if (result.Count > 0 && r.From <= result[^1].To)
                result[^1] = result[^1] with { To = Math.Max(result[^1].To, r.To) };
            else result.Add(r);
        }
        return result;
    }
}
