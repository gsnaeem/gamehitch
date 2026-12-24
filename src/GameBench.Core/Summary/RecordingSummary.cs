using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GameBench.Core.Analysis;

namespace GameBench.Core.Summary;

/// <summary>Hardware and display facts the caller knows; leave anything it doesn't as null.</summary>
public sealed record SystemSummary(string? Gpu = null, string? Driver = null, long? VramMb = null, string? Cpu = null,
                                   double? RamGb = null, string? Resolution = null, int? Hz = null);

/// <summary>What the caller supplies besides the analysis itself.</summary>
public sealed record SummaryContext
{
    public required string Id { get; init; }
    public required DateTime StartedUtc { get; init; }
    public string? Game { get; init; }
    public required string Process { get; init; }
    public SystemSummary System { get; init; } = new();
    public IReadOnlyDictionary<string, string>? Settings { get; init; }
    /// <summary>True when frame generation was seen or declared, false when known to be off, null when unknown.</summary>
    public bool? FrameGen { get; init; }
}

public sealed record RangeSummary(double From, double To);
public sealed record ExcludedSummary(double From, double To, string Reason);
public sealed record FpsSummary(double Avg, double P1, double P01, string Method);
public sealed record FrameMsSummary(double Median, double P99, double Max);
public sealed record SharesSummary(double Gpu, double Cpu, double Capped, double Unclear);
public sealed record LimiterSummary(string Verdict, string Confidence, double? GpuBusyPct, double? GpuWaitPct, double CpuBusyPct, SharesSummary Shares);
public sealed record ModeSummary(string Mode, double Pct);
public sealed record CapSummary(bool Detected, double? Fps, double? PotentialFps);
public sealed record PresentationSummary(IReadOnlyList<ModeSummary> Modes, bool Vsync, CapSummary Cap, bool? FrameGen);
public sealed record HitchSummary(double T, double Ms, double CpuMs, double GpuMs, string Label);
public sealed record HitchesSummary(int Count, double PerMin, double MsLost, IReadOnlyList<HitchSummary> Top10);

/// <summary>The machine-readable form of a recording (summary.json). Times are seconds from the start of the recording.</summary>
public sealed record RecordingSummary
{
    public const int CurrentSchema = 1, MaxBytes = 8 * 1024;
    public const string FpsMethod = "avg = 1000 / mean frame time; p1 = 1000 / 99th-percentile frame time; p01 = 1000 / 99.9th-percentile frame time";

    public int SchemaVersion { get; init; } = CurrentSchema;
    public required string Id { get; init; }
    public required string StartedUtc { get; init; }
    public string? Game { get; init; }
    public required string Process { get; init; }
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
    public object? Telemetry { get; init; }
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
        if (sys.Hz is null) missing.Add("refresh rate");
        if (c.Settings is null) missing.Add("in-game settings");
        if (c.FrameGen is null) missing.Add("whether frame generation was on");
        missing.Add("temperatures, clocks, power, VRAM use and per-core CPU load");
        missing.Add("what was running in the background and the cause of hitches");

        var result = new RecordingSummary
        {
            Id = Clip(c.Id)!,
            StartedUtc = DateTime.SpecifyKind(c.StartedUtc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Game = Clip(c.Game), Process = Clip(c.Process)!,
            DurationSec = R(a.TotalSec),
            AnalysedRange = new(R(a.FromSec), R(a.ToSec)),
            Excluded = a.Excluded.Ranges.Select(x => new ExcludedSummary(R(x.From), R(x.To), x.Reason)).ToList(),
            System = sys with { Gpu = Clip(sys.Gpu), Driver = Clip(sys.Driver), Cpu = Clip(sys.Cpu), Resolution = Clip(sys.Resolution) },
            Settings = c.Settings is null ? null : new SortedDictionary<string, string>(
                c.Settings.ToDictionary(k => Clip(k.Key)!, k => Clip(k.Value) ?? ""), StringComparer.Ordinal),
            Fps = new(R(s.AvgFps), R(s.P1Fps), R(s.P01Fps), FpsMethod),
            FrameMs = new(R(a.MedianMs), R(s.P99Ms), R(a.Frames.Max(f => f.FrameMs))),
            Limiter = new(l.Verdict.ToString().ToLowerInvariant(), l.Confidence.ToString().ToLowerInvariant(),
                Pct(l.GpuBusy), Pct(l.GpuWait), R(l.CpuBusy * 100),
                new(R(l.Shares.Gpu * 100), R(l.Shares.Cpu * 100), R(l.Shares.Capped * 100), R(l.Shares.Unclear * 100))),
            Presentation = new(a.PresentModes.Take(5).Select(m => new ModeSummary(Clip(m.Mode)!, R(m.Share * 100))).ToList(),
                l.VSync, new(capped, capped && l.CapFps is double f ? R(f) : null, capped && s.HasGpuBusy ? R(s.PotentialAvgFps) : null), c.FrameGen),
            Hitches = new(a.Hitches.Count, R(a.Hitches.PerMin), R(a.Hitches.MsLost),
                a.Hitches.All.OrderByDescending(h => h.Ms).ThenBy(h => h.T).Take(10)
                    .Select(h => new HitchSummary(R(h.T), R(h.Ms), R(h.CpuMs), R(h.GpuMs), h.Cause)).ToList()),
            Missing = missing,
        };
        return Fit(result);
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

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
                s = s with { Settings = new SortedDictionary<string, string>(set.Take(set.Count * 3 / 4).ToDictionary(k => k.Key, k => k.Value), StringComparer.Ordinal) };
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
