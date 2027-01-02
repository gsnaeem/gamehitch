using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;

namespace GameHitch.Core.Summary;

/// <summary>Hardware and display facts the caller knows; leave anything it doesn't as null.</summary>
public sealed record SystemSummary(string? Gpu = null, string? Driver = null, long? VramMb = null, string? Cpu = null,
                                   double? RamGb = null, string? Resolution = null, int? Hz = null)
{
    public int? MaxHz { get; init; }
    public string? Windows { get; init; }
    public string? PowerPlan { get; init; }
    public bool? GameMode { get; init; }
    public bool? GpuScheduling { get; init; }
    public string? AppVersion { get; init; }
    public string? PresentMon { get; init; }
}

/// <summary>Where the in-game settings came from.</summary>
/// <param name="ModifiedUtc">When the game last wrote the file: settings changed since then are not in it.</param>
/// <param name="LevelNamesVerified">False when the names of keys or levels have not been checked against the game.</param>
public sealed record SettingsSourceSummary(string File, string? ModifiedUtc, bool LevelNamesVerified)
{
    /// <summary>Other files that held another value for some of the listed settings; null when none did.</summary>
    public IReadOnlyList<DifferingFile>? DifferingFiles { get; init; }
}

/// <summary>What the caller supplies besides the analysis itself.</summary>
public sealed record SummaryContext
{
    public required string Id { get; init; }
    public required DateTime StartedUtc { get; init; }
    public string? Game { get; init; }
    public required string Process { get; init; }
    /// <summary>The user's own description of the run.</summary>
    public string? Notes { get; init; }
    public SystemSummary System { get; init; } = new();
    public IReadOnlyDictionary<string, string>? Settings { get; init; }
    /// <summary>True when frame generation was seen or declared, false when known to be off, null when unknown.</summary>
    public bool? FrameGen { get; init; }
    public SettingsSourceSummary? SettingsSource { get; init; }
    /// <summary>The frame limit switched on in the game's settings; null when off or unknown.</summary>
    public double? FrameLimitFps { get; init; }
    /// <summary>Readings taken while recording (telemetry.csv); null or empty when there are none.</summary>
    public IReadOnlyList<TelemetrySample>? Telemetry { get; init; }
    /// <summary>What differs from the previous recording of the same game; null when there is none.</summary>
    public ChangesSummary? Changes { get; init; }
    /// <summary>Planned timed test length in seconds (30, 60 or 120); null for a manual recording.</summary>
    public int? TestSeconds { get; init; }
    /// <summary>For a timed test: true when it ran to completion, false when stopped early or interrupted; null for manual.</summary>
    public bool? TestCompleted { get; init; }
    /// <summary>Whether the on-screen timer was shown while recording; null for older recordings.</summary>
    public bool? TimerShown { get; init; }
    /// <summary>The live overlay over the game: "off", "simple" or "full"; null for older recordings.</summary>
    public string? OverlayLevel { get; init; }
}

/// <param name="AsWritten">The values are exactly what the game's file says, without a documented meaning.</param>
public sealed record SettingChangeSummary(string Name, string? Before, string? After, bool AsWritten);
public sealed record SystemChangeSummary(string Name, string Before, string After);
/// <param name="Found">How the settings files were located; null when none were.</param>
/// <param name="More">Changed settings left out to keep the file small.</param>
public sealed record ChangesSummary(string PreviousStartedUtc, string Outcome, string? Found, IReadOnlyList<SettingChangeSummary> Settings,
    IReadOnlyList<SystemChangeSummary> System, IReadOnlyList<string> Notices, int More = 0);

public sealed record RangeSummary(double From, double To);
public sealed record ExcludedSummary(double From, double To, string Reason);
public sealed record FpsSummary(double Avg, double P1, double P01, string Method);
public sealed record FrameMsSummary(double Median, double P99, double Max);
public sealed record SharesSummary(double Gpu, double Cpu, double Capped, double Unclear);
public sealed record LimiterSummary(string Verdict, string Confidence, double? GpuBusyPct, double? GpuWaitPct, double CpuBusyPct, SharesSummary Shares);
public sealed record ModeSummary(string Mode, double Pct);
/// <param name="SettingFps">The frame limit enabled in the game's settings.</param>
/// <param name="Setting">How it compares with what was measured: "matches" a detected cap, "exceeded" (so it was not active) or "not seen".</param>
public sealed record CapSummary(bool Detected, double? Fps, double? PotentialFps, double? SettingFps = null, string? Setting = null);
public sealed record PresentationSummary(IReadOnlyList<ModeSummary> Modes, bool Vsync, CapSummary Cap, bool? FrameGen);
public sealed record HitchSummary(double T, double Ms, double CpuMs, double GpuMs, string Label);
public sealed record HitchesSummary(int Count, double PerMin, double MsLost, IReadOnlyList<HitchSummary> Top10);

/// <summary>The machine-readable form of a recording (summary.json). Times are seconds from the start of the recording.</summary>
public sealed record RecordingSummary
{
    /// <summary>Stutters this often are the first thing to look at, ahead of the frame rate.</summary>
    public const double ManyHitchesPerMin = 3;

    public const int CurrentSchema = 1, MaxBytes = 8 * 1024;
    public const string FpsMethod = "avg = 1000 / mean frame time; p1 = 1000 / 99th-percentile frame time; p01 = 1000 / 99.9th-percentile frame time";

    /// <summary>Raise this whenever the analysis can give another answer for the same frames: saved files with a lower number are
    /// worked out again. 2: a frame limit that some frames miss is recognised.</summary>
    public const int CurrentAnalysis = 2;

    public int SchemaVersion { get; init; } = CurrentSchema;
    /// <summary>The analysis that made the numbers. Zero in files from before this was written.</summary>
    public int AnalysisVersion { get; init; }
    public required string Id { get; init; }
    public required string StartedUtc { get; init; }
    public string? Game { get; init; }
    public required string Process { get; init; }
    public string? Notes { get; init; }
    public double DurationSec { get; init; }
    public required RangeSummary AnalysedRange { get; init; }
    public required IReadOnlyList<ExcludedSummary> Excluded { get; init; }
    public required SystemSummary System { get; init; }
    public IReadOnlyDictionary<string, string>? Settings { get; init; }
    public required FpsSummary Fps { get; init; }
    public required FrameMsSummary FrameMs { get; init; }
    public required LimiterSummary Limiter { get; init; }
    public required PresentationSummary Presentation { get; init; }
    public required HitchesSummary Hitches { get; init; }
    public SettingsSourceSummary? SettingsSource { get; init; }
    public TelemetrySummary? Telemetry { get; init; }
    public ChangesSummary? ChangedSincePrevious { get; init; }
    /// <summary>Planned timed test length in seconds; null for a manual recording.</summary>
    public int? TestSeconds { get; init; }
    /// <summary>For a timed test: true when it ran to completion, false when stopped early; null for a manual recording.</summary>
    public bool? TestCompleted { get; init; }
    /// <summary>Whether the on-screen timer was shown while recording; null for older recordings.</summary>
    public bool? TimerShown { get; init; }
    /// <summary>The live overlay over the game: "off", "simple" or "full"; null for older recordings.</summary>
    public string? OverlayLevel { get; init; }
    public required IReadOnlyList<string> Missing { get; init; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,        // a local file, never embedded in HTML
    };

    public static RecordingSummary Build(SummaryContext c, RecordingAnalysis a)
    {
        var s = a.Summary; var l = a.Limiter; var sys = c.System;
        bool capped = l.Verdict == LimiterKind.Cap;
        var missing = new List<string>();
        if (l.GpuBusy is null) missing.Add("GPU Busy (CPU/GPU limiter cannot be judged)");
        if (l.GpuWait is null) missing.Add("GPU Wait");
        if (sys.Gpu is null) missing.Add("GPU name");
        if (sys.Driver is null) missing.Add("GPU driver version");
        if (sys.VramMb is null) missing.Add("VRAM size");
        if (sys.Cpu is null) missing.Add("CPU name");
        if (sys.RamGb is null) missing.Add("RAM size");
        if (sys.Resolution is null) missing.Add("resolution");
        if (sys.Hz is null) missing.Add("current refresh rate");
        if (sys.Windows is null) missing.Add("Windows build");
        if (sys.PowerPlan is null) missing.Add("power plan");
        if (sys.GameMode is null) missing.Add("Game Mode");
        if (sys.GpuScheduling is null) missing.Add("GPU scheduling");
        if (c.Settings is null) missing.Add("in-game settings");
        if (c.FrameGen is null) missing.Add("whether frame generation was on");
        var telemetry = c.Telemetry is null ? null
            : TelemetrySummary.From(c.Telemetry, a.Covers, c.Process);
        if (telemetry is null) missing.Add("temperatures, clocks, power, VRAM use, CPU load and background programs");
        else
        {
            var gaps = new List<string>();
            if (telemetry.GpuTempC is null) gaps.Add("GPU temperature");
            if (telemetry.GpuCoreMhz is null) gaps.Add("GPU clocks");
            if (telemetry.GpuPowerW is null) gaps.Add("GPU power");
            if (telemetry.GpuThrottlePct is null) gaps.Add("GPU throttle reasons");
            if (telemetry.VramUsedMb is null) gaps.Add("VRAM use");
            if (telemetry.CpuPct is null) gaps.Add("CPU load");
            gaps.Add("CPU temperature");
            missing.AddRange(gaps);
        }
        missing.Add("the cause of hitches");

        // the measured rate beats the file: a limit the game ran past was not in force
        double? limit = c.FrameLimitFps is > 0 ? c.FrameLimitFps : null;
        string? setting = null;
        if (limit is double lim)
            setting = s.AvgFps > lim * 1.03 ? "exceeded" : capped && l.CapFps is double cf && Math.Abs(cf - lim) / lim < 0.03 ? "matches" : "not seen";
        var confidence = setting == "matches" ? Confidence.High : l.Confidence;

        var result = new RecordingSummary
        {
            AnalysisVersion = CurrentAnalysis,
            Id = Clip(c.Id)!,
            StartedUtc = DateTime.SpecifyKind(c.StartedUtc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Game = Clip(c.Game), Process = Clip(c.Process)!,
            Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : Clip(c.Notes.ReplaceLineEndings(" ").Trim()),
            DurationSec = R(a.TotalSec),
            AnalysedRange = new(R(a.FromSec), R(a.ToSec)),
            Excluded = a.Excluded.Ranges.Select(x => new ExcludedSummary(R(x.From), R(x.To), x.Reason)).ToList(),
            System = sys with { Gpu = Clip(sys.Gpu), Driver = Clip(sys.Driver), Cpu = Clip(sys.Cpu), Resolution = Clip(sys.Resolution), Windows = Clip(sys.Windows),
                PowerPlan = Clip(sys.PowerPlan), AppVersion = Clip(sys.AppVersion), PresentMon = Clip(sys.PresentMon) },
            // in the order of likely effect on performance, so that a cut list keeps what matters
            Settings = c.Settings is null ? null : c.Settings.OrderBy(k => Relevance(k.Key)).ThenBy(k => k.Key, StringComparer.Ordinal)
                .ToDictionary(k => Clip(k.Key)!, k => Clip(k.Value) ?? ""),
            Fps = new(R(s.AvgFps), R(s.P1Fps), R(s.P01Fps), FpsMethod),
            FrameMs = new(R(a.MedianMs), R(s.P99Ms), R(a.Frames.Max(f => f.FrameMs))),
            SettingsSource = c.SettingsSource is null ? null : c.SettingsSource with
            {
                File = Clip(c.SettingsSource.File)!,
                DifferingFiles = c.SettingsSource.DifferingFiles?.Take(3).Select(d => d with { File = Clip(d.File)! }).ToList(),
            },
            Telemetry = telemetry,
            ChangedSincePrevious = c.Changes is null ? null : Clean(c.Changes),
            TestSeconds = c.TestSeconds,
            TestCompleted = c.TestSeconds is null ? null : c.TestCompleted == true,
            TimerShown = c.TimerShown,
            OverlayLevel = c.OverlayLevel,
            Limiter = new(l.Verdict.ToString().ToLowerInvariant(), confidence.ToString().ToLowerInvariant(),
                Pct(l.GpuBusy), Pct(l.GpuWait), R(l.CpuBusy * 100),
                new(R(l.Shares.Gpu * 100), R(l.Shares.Cpu * 100), R(l.Shares.Capped * 100), R(l.Shares.Unclear * 100))),
            Presentation = new(a.PresentModes.Take(5).Select(m => new ModeSummary(Clip(m.Mode)!, R(m.Share * 100))).ToList(),
                l.VSync, new(capped, capped && l.CapFps is double f ? R(f) : null, capped && s.HasGpuBusy ? R(s.PotentialAvgFps) : null,
                    limit is double fl ? R(fl) : null, setting), c.FrameGen),
            Hitches = new(a.Hitches.Count, R(a.Hitches.PerMin), R(a.Hitches.MsLost),
                a.Hitches.All.OrderByDescending(h => h.Ms).ThenBy(h => h.T).Take(10)
                    .Select(h => new HitchSummary(R(h.T), R(h.Ms), R(h.CpuMs), R(h.GpuMs), h.Cause)).ToList()),
            Missing = missing,
        };
        return Fit(result);
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    private const int MaxChanges = 30;

    private static ChangesSummary Clean(ChangesSummary c) => c with
    {
        Settings = c.Settings.Take(MaxChanges).Select(x => x with { Name = Clip(x.Name)!, Before = Clip(x.Before), After = Clip(x.After) }).ToList(),
        System = c.System.Select(x => x with { Name = Clip(x.Name)!, Before = Clip(x.Before)!, After = Clip(x.After)! }).ToList(),
        More = c.More + Math.Max(0, c.Settings.Count - MaxChanges),
    };

    /// <summary>Keeps the file within <see cref="MaxBytes"/>: settings go first, then excluded ranges, then hitches. Says so in missing[].</summary>
    private static RecordingSummary Fit(RecordingSummary s)
    {
        bool Over() => Encoding.UTF8.GetByteCount(s.ToJson()) > MaxBytes;
        void Note(string text) { if (!s.Missing.Contains(text)) s = s with { Missing = s.Missing.Append(text).ToList() }; }
        while (Over())
        {
            if (s.Settings is { Count: > 0 } set)
            {
                Note("some settings (left out to keep the file small)");
                s = s with { Settings = set.Take(set.Count * 3 / 4).ToDictionary(k => k.Key, k => k.Value) };
            }
            else if (s.ChangedSincePrevious is { Settings.Count: > 0 } changed)
            {
                int keep = changed.Settings.Count * 3 / 4;
                s = s with { ChangedSincePrevious = changed with { Settings = changed.Settings.Take(keep).ToList(), More = changed.More + changed.Settings.Count - keep } };
            }
            else if (s.Telemetry is { Background.Count: > 1 } tel)
            {
                s = s with { Telemetry = tel with { Background = tel.Background.Take(tel.Background.Count - 1).ToList() } };
            }
            else if (s.Excluded.Count > 3)
            {
                Note("some excluded ranges (left out to keep the file small)");
                s = s with { Excluded = s.Excluded.Take(s.Excluded.Count * 3 / 4).ToList() };
            }
            else if (s.Hitches.Top10.Count > 0)
            {
                Note("some of the longest hitches (left out to keep the file small)");
                s = s with { Hitches = s.Hitches with { Top10 = s.Hitches.Top10.Take(s.Hitches.Top10.Count - 1).ToList() } };
            }
            else break;
        }
        return s;
    }

    private static int Relevance(string name) => SettingMeanings.Classify(name) switch
    {
        SettingGroup.Display => 0, SettingGroup.Upscaling => 1, SettingGroup.RayTracing => 2,
        SettingGroup.Preset => 3, SettingGroup.FrameRate => 4, SettingGroup.Shadows => 5,
        SettingGroup.Lighting => 6, SettingGroup.TexturesAndDetail => 7, SettingGroup.Effects => 8,
        SettingGroup.Latency => 9, _ => 10,
    };

    private static double R(double v) => double.IsFinite(v) ? Math.Round(v, 1) : 0;
    private static double? Pct(double? share) => share is double v ? R(v * 100) : null;

    /// <summary>One line, at most 80 characters: names and settings come from files and must not blow up the output.</summary>
    internal static string? Clip(string? text)
    {
        if (text is null) return null;
        var clean = new string(text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());
        if (clean.Length <= 80) return clean;
        return clean[..(char.IsHighSurrogate(clean[78]) ? 78 : 79)] + "…";
    }
}
