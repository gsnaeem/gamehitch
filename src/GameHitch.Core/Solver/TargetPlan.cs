using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Summary;

namespace GameHitch.Core.Solver;

/// <summary>The frame figures a plan is worked out from: averages over the analysed part of a recording.</summary>
/// <param name="GpuMs">Graphics-busy time per frame; null when it was not captured.</param>
public sealed record FrameFigures(int Frames, double Seconds, double MeanMs, double? GpuMs)
{
    public double AverageFps => MeanMs > 0 ? 1000.0 / MeanMs : 0;

    /// <summary>Pass <see cref="RecordingAnalysis.Frames"/>, so startup and loading stretches are already left out.</summary>
    public static FrameFigures From(IReadOnlyList<FrameRow> rows)
    {
        int n = 0; double total = 0, gpu = 0;
        foreach (var f in rows)
        {
            if (!(f.FrameMs > 0)) continue;
            n++; total += f.FrameMs; gpu += f.GpuBusyMs;
        }
        if (n == 0) return new FrameFigures(0, 0, 0, null);
        return new FrameFigures(n, total / 1000, total / n, gpu > 0.0001 * n ? gpu / n : null);
    }

    /// <summary>From summary.json, whose numbers are rounded to one decimal.</summary>
    public static FrameFigures From(RecordingSummary s)
    {
        if (!(s.Fps.Avg > 0)) return new FrameFigures(0, 0, 0, null);
        double mean = 1000.0 / s.Fps.Avg;
        double seconds = Math.Max(0, s.AnalysedRange.To - s.AnalysedRange.From
            - s.Excluded.Sum(x => Math.Max(0, Math.Min(x.To, s.AnalysedRange.To) - Math.Max(x.From, s.AnalysedRange.From))));
        double? gpu = s.Limiter.GpuBusyPct is > 0 and var pct ? mean * pct / 100 : null;
        return new FrameFigures((int)(seconds * s.Fps.Avg), seconds, mean, gpu);
    }
}

/// <summary>The part of the PC a saving applies to.</summary>
public enum CostPart { Graphics, Processor }

/// <summary>
/// A saving per step measured on this PC, for one setting and part. With fewer than <see cref="TargetPlanner.PairsToTrust"/>
/// pairs the planner limits it to twice the table's estimate and blends the two half and half; with that many it replaces
/// the estimate.
/// </summary>
/// <param name="Pairs">How many pairs of timed tests it is the median of.</param>
public sealed record MeasuredSaving(string Engine, string Section, string Key, CostPart Part, double StepSaving, int Pairs);

public sealed record TargetRequest
{
    public required double TargetFps { get; init; }
    public required FrameFigures Frames { get; init; }
    public required LimiterResult Limiter { get; init; }
    public required ITuningTable Table { get; init; }
    /// <summary>The settings the recording ran with (CapturedSettings.Primary); null when none could be read.</summary>
    public GameSettingsSnapshot? Settings { get; init; }
    /// <summary>A newer look at the same files (CapturedSettings.Later), to notice that <see cref="Settings"/> may be out of date.</summary>
    public GameSettingsSnapshot? LaterSettings { get; init; }
    /// <summary>From <see cref="CalibrationFile.Savings"/>.</summary>
    public IReadOnlyList<MeasuredSaving> Measured { get; init; } = Array.Empty<MeasuredSaving>();
    /// <summary>The frame limit switched on in the game's settings (SummaryContext.FrameLimitFps); null when off or unknown.</summary>
    public double? SettingsFrameLimitFps { get; init; }
}

public enum TargetStatus
{
    /// <summary>The average already reaches the target.</summary>
    AlreadyMet,
    /// <summary>By the estimates, <see cref="TargetPlan.Changes"/> reach the target.</summary>
    Reachable,
    /// <summary>By the estimates, the settings GameHitch knows do not reach it. <see cref="TargetPlan.Changes"/> are the best they can do.</summary>
    OutOfReach,
    /// <summary>A frame limit or V-Sync holds the frame rate below the target. No settings are listed.</summary>
    BlockedByCap,
    /// <summary>See <see cref="TargetPlan.Reason"/>. No settings are listed.</summary>
    CannotTell,
}

public enum CannotTellReason
{
    None,
    TooLittleData,
    NoGraphicsData,
    /// <summary>The limiter is mixed or unknown.</summary>
    UnclearLimiter,
    /// <summary>A frame limit is high enough for the target, but the average still fell short of it.</summary>
    CapAllowsTarget,
    /// <summary>The settings could not be read, or none of them is in the table.</summary>
    NoKnownSettings,
}

/// <summary>One setting to change, from the value the recording ran with.</summary>
/// <param name="File">The settings file's label; it never holds a personal path.</param>
/// <param name="Steps">Values moved down, or tens of percentage points.</param>
/// <param name="GraphicsSaving">Estimated share of graphics time saved by this change alone, 0..1.</param>
/// <param name="ProcessorSaving">Estimated share of processor time saved by this change alone, 0..1.</param>
/// <param name="MeasuredPairs">0 when both savings are the table's estimates; otherwise how many test pairs on this PC are behind
/// the measured one. Below <see cref="TargetPlanner.PairsToTrust"/> the saving is half the table's.</param>
public sealed record PlannedChange(
    string File, string Engine, string Section, string Key, string Name,
    string FromRaw, string FromLabel, string ToRaw, string ToLabel, double Steps,
    double GraphicsSaving, double ProcessorSaving, Rating VisualCost, int MeasuredPairs, string Source);

/// <summary>An estimate of the average frame rate after the changes. Never a measurement.</summary>
/// <param name="FpsLow">With every saving weaker than estimated: by 30%, or 15% for one measured by three or more pairs.</param>
/// <param name="FpsHigh">With every saving stronger by the same amounts.</param>
public sealed record EstimatedResult(double Fps, double FpsLow, double FpsHigh);

public sealed record TargetPlan
{
    public required TargetStatus Status { get; init; }
    public CannotTellReason Reason { get; init; }
    public required double TargetFps { get; init; }
    /// <summary>1000 / target, less the 5% margin.</summary>
    public required double BudgetMs { get; init; }
    public required double CurrentFps { get; init; }
    public required LimiterKind Limiter { get; init; }
    public required Confidence LimiterConfidence { get; init; }
    /// <summary>Share of graphics time that has to go, 0..1; null when it was not worked out.</summary>
    public double? NeededGraphicsCut { get; init; }
    /// <summary>Share of processor (frame) time that has to go, 0..1; null unless the processor is the limit.</summary>
    public double? NeededProcessorCut { get; init; }
    public IReadOnlyList<PlannedChange> Changes { get; init; } = Array.Empty<PlannedChange>();
    /// <summary>Null when no estimate can be made.</summary>
    public EstimatedResult? Estimate { get; init; }
    /// <summary>The graphics card was the limit, so nothing shows how fast the processor can go: the estimate holds only if it keeps up.</summary>
    public bool ProcessorHeadroomUnknown { get; init; }
    /// <summary>The game saved other values for some known settings during or after the recording.</summary>
    public bool SettingsMayBeStale { get; init; }
    /// <summary>Names of known settings whose current value the table does not list, so they were left alone.</summary>
    public IReadOnlyList<string> NotUnderstood { get; init; } = Array.Empty<string>();
    /// <summary>One plain sentence for the status.</summary>
    public required string Headline { get; init; }
    /// <summary>Caveats to show with it, most important first.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}
