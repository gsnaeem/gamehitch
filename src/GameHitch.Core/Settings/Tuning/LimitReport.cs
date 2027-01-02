using System.Globalization;
using GameHitch.Core.Analysis;
using GameHitch.Core.Summary;

namespace GameHitch.Core.Settings.Tuning;

/// <summary>One number behind the verdict, in plain words.</summary>
public sealed record EvidenceLine(string Label, string Value);

/// <summary>A captured setting the table knows.</summary>
/// <param name="Current">What the value is called, or the file's own text when the table does not list it.</param>
/// <param name="Next">One step cheaper; null when it is already cheapest or the value is not one the table lists.</param>
/// <param name="Saving">Estimated share of the affected part's frame time saved by lowering it all the way; 0 when it can't be lowered.</param>
/// <param name="EasesLimit">Lowering it would ease what holds this recording back.</param>
public sealed record KnownSetting(TuningEntry Entry, string Current, string? Next, double Saving, bool EasesLimit);

/// <summary>Why a recording got its verdict, and which settings would ease that limit.</summary>
/// <param name="Why">The verdict in one sentence.</param>
/// <param name="Advice">What to do next, or why there is no list.</param>
/// <param name="Easing">Settings that would ease the limit and are not already cheapest, biggest likely gain first.</param>
/// <param name="Known">Every captured setting the table knows, whatever the verdict.</param>
public sealed record LimitReport(string Why, IReadOnlyList<EvidenceLine> Evidence, string Advice, bool MemoryNearlyFull,
                                 IReadOnlyList<KnownSetting> Easing, IReadOnlyList<KnownSetting> Known)
{
    /// <summary>Peak use at or above this share of the installed graphics memory counts as nearly full.</summary>
    public const double NearlyFull = 0.9;

    private const string NotRead = "Not read";
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    /// <param name="pc">Hardware readings over the analysed part; null when none were taken.</param>
    /// <param name="settings">The game's settings when the recording started; null when none were captured.</param>
    /// <remarks>CPUBusy is not used as evidence: see <see cref="Limiter"/>.</remarks>
    public static LimitReport Assess(LimiterResult limiter, TelemetrySummary? pc, GameSettingsSnapshot? settings, ITuningTable table)
    {
        bool full = pc is { VramUsedMb: { } used, VramTotalMb: > 0 } && used.Max / pc.VramTotalMb.Value >= NearlyFull;
        // a cap, a mixed verdict and an unknown one recommend nothing
        var limited = limiter.Verdict switch { LimiterKind.Gpu => Affects.Graphics, LimiterKind.Cpu => Affects.Processor, _ => Affects.None };
        var wanted = limited == Affects.None ? Affects.None : limited | (full ? Affects.GraphicsMemory : Affects.None);

        var read = (settings?.Files ?? new()).Where(f => f.Status == SettingsFileStatus.Read && f.Entries.Count > 0)
            .OrderBy(f => f.Rank ?? int.MaxValue).ThenByDescending(f => f.ModifiedUtc).ToList();       // the game's main file wins
        var known = new List<KnownSetting>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in read)
            foreach (var e in file.Entries)
                if (table.Find(file.Engine, e.Section, e.Key) is { } entry && seen.Add(entry.Name))
                    known.Add(Know(entry, e.Value, limited, wanted));

        var easing = known.Where(k => k.EasesLimit)
            .OrderByDescending(k => k.Saving).ThenByDescending(k => k.Entry.Cost).ThenBy(k => k.Entry.VisualCost)
            .ThenBy(k => k.Entry.Name, StringComparer.OrdinalIgnoreCase).ToList();

        return new LimitReport(Reason(limiter), Lines(limiter, pc, full), AdviceFor(limiter, read.Count > 0, known.Count > 0, easing.Count > 0),
                               full, easing, known);
    }

    /// <summary>The same report worked out from a saved summary, for report.md and the MCP server.</summary>
    public static LimitReport Assess(RecordingSummary s, GameSettingsSnapshot? settings, ITuningTable table)
    {
        static T Of<T>(string name, T fallback) where T : struct, Enum => Enum.TryParse<T>(name, true, out var v) ? v : fallback;
        var l = s.Limiter;
        var result = new LimiterResult(Of(l.Verdict, LimiterKind.Unknown), Of(l.Confidence, Confidence.Low), l.GpuBusyPct / 100, l.GpuWaitPct / 100,
            l.CpuBusyPct / 100, new(l.Shares.Gpu / 100, l.Shares.Cpu / 100, l.Shares.Capped / 100, l.Shares.Unclear / 100),
            s.Presentation.Vsync, s.Presentation.Cap.Fps) { RefreshHz = s.System.MaxHz ?? s.System.Hz ?? 0 };
        return Assess(result, s.Telemetry, settings, table);
    }

    private static KnownSetting Know(TuningEntry entry, string raw, Affects limited, Affects wanted)
    {
        string current = raw.Trim();
        string? next = null;
        double steps = 0;
        if (entry.Values.Count > 0)
        {
            int at = -1;
            for (int i = 0; i < entry.Values.Count && at < 0; i++)
                if (SettingsComparer.SameValue(entry.Values[i].Raw, raw)) at = i;
            if (at >= 0)
            {
                current = entry.Values[at].Label;
                if (at > 0) next = entry.Values[at - 1].Label;
                steps = at;
            }
        }
        else if (entry.Min is double min && double.TryParse(raw.Trim().TrimEnd('f'), NumberStyles.Float, C, out var value) && double.IsFinite(value))
        {
            // a scale kept as a fraction (0.75) steps by 0.1; kept as a percentage it steps by 10 points
            bool fraction = entry.Max is <= 2;
            double step = fraction ? 0.1 : 10, shown = fraction ? 100 : 1;
            string Percent(double v) => (v * shown).ToString("0.#", C) + "%";
            // below the known range a number usually means "automatic": leave it as written
            if (value >= min - 1e-9 && (entry.Max is not double max || value <= max + 1e-9))
            {
                current = Percent(value);
                if (value > min + 1e-6) { next = Percent(Math.Max(min, value - step)); steps = (value - min) / step; }
            }
        }

        double saving = steps > 0 ? 1 - Math.Pow(1 - Math.Clamp(entry.StepSaving, 0, 1), steps) : 0;
        bool eases = next is not null && ((saving > 0 && (entry.Affects & limited) != 0)
                                          || (wanted & entry.Affects & Affects.GraphicsMemory) != 0);
        return new KnownSetting(entry, current, next, saving, eases);
    }

    private static string Reason(LimiterResult l)
    {
        var why = l.Verdict switch
        {
            LimiterKind.Gpu => "The graphics card was working for almost all of each frame, so it set the pace.",
            LimiterKind.Cpu => "The graphics card had time to spare on each frame, so the processor side set the pace.",
            LimiterKind.Cap => "The frame rate sat at a steady limit, so a frame rate cap or V-Sync set the pace.",
            LimiterKind.Mixed => "The processor and the graphics card took turns holding the frame rate back.",
            _ => "GameHitch could not tell what held the frame rate back.",
        };
        return l.Confidence == Confidence.Low && l.Verdict is LimiterKind.Gpu or LimiterKind.Cpu or LimiterKind.Cap
            ? why + " This is a low confidence reading."
            : why;
    }

    private static string AdviceFor(LimiterResult l, bool settingsRead, bool anyKnown, bool anyEasing) => l.Verdict switch
    {
        LimiterKind.Cap => "Raise or remove the cap." + (l.CapAtRefresh ? " It is already near your screen's refresh rate, so you may see no difference." : ""),
        LimiterKind.Mixed => "No single limit stood out, so no settings are suggested.",
        LimiterKind.Unknown => "The limit is not known, so no settings are suggested.",
        _ when anyEasing => "Change one setting, record the same kind of play again, then compare.",
        _ when !settingsRead => "This recording has no saved settings file, so there is no list.",
        _ when !anyKnown => "GameHitch does not know yet what this game's settings cost, so there is no list.",
        _ => "None of the settings GameHitch knows here can be lowered to ease this limit.",
    };

    private static List<EvidenceLine> Lines(LimiterResult l, TelemetrySummary? pc, bool full)
    {
        static string N(double v) => v.ToString("0", C);
        var lines = new List<EvidenceLine>
        {
            new("Graphics card busy", l.GpuBusy is double busy ? $"{N(busy * 100)}% of each frame" : "Not recorded"),
            new("Graphics card use", pc?.GpuUtilPct is { } gpu ? $"{N(gpu.Avg)}% on average" : NotRead),
            new("Processor use", pc?.CpuPct is { } cpu ? $"{N(cpu.Avg)}% on average, all cores together" : NotRead),
            new("Busiest core", pc?.BusiestCorePct is { } core ? $"{N(core.Avg)}% on average" : NotRead),
            new("Video memory", Memory(pc, full)),
        };

        var shares = new[] { l.Shares.Gpu, l.Shares.Cpu, l.Shares.Capped, l.Shares.Unclear };
        var percent = Percent(shares);
        var names = new[] { "graphics card", "processor", "frame rate cap", "unclear" };
        var held = Enumerable.Range(0, shares.Length).Where(i => percent[i] > 0).Select(i => $"{names[i]} {percent[i]}%").ToList();
        if (held.Count > 0) lines.Add(new("Time at each limit", string.Join(", ", held)));

        if (l.Verdict == LimiterKind.Cap && l.CapFps is double fps) lines.Add(new("Frame rate held at", $"{N(fps)} FPS"));
        if (l.VSync) lines.Add(new("V-Sync", "On"));
        return lines;
    }

    private static string Memory(TelemetrySummary? pc, bool full)
    {
        if (pc?.VramUsedMb is not { } used) return NotRead;
        var peak = (used.Max / 1024).ToString("0.0", C);
        if (pc.VramTotalMb is not (double total and > 0)) return $"Up to {peak} GB, all programs";
        var text = $"Up to {peak} of {(total / 1024).ToString("0.#", C)} GB, all programs";
        return full ? text + ". Nearly full" : text;
    }

    /// <summary>Whole percentages that add up to 100 (largest remainder).</summary>
    public static int[] Percent(params double[] shares)
    {
        double total = shares.Sum();
        if (total <= 0) return new int[shares.Length];
        var exact = shares.Select(s => s / total * 100).ToArray();
        var result = exact.Select(x => (int)Math.Floor(x)).ToArray();
        foreach (var i in Enumerable.Range(0, shares.Length).OrderByDescending(i => exact[i] - result[i]).Take(100 - result.Sum())) result[i]++;
        return result;
    }

    /// <summary>"graphics card and video memory".</summary>
    public static string Loads(Affects affects)
    {
        var parts = new List<string>();
        if (affects.HasFlag(Affects.Graphics)) parts.Add("graphics card");
        if (affects.HasFlag(Affects.Processor)) parts.Add("processor");
        if (affects.HasFlag(Affects.GraphicsMemory)) parts.Add("video memory");
        return parts.Count <= 2 ? string.Join(" and ", parts) : $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}";
    }
}
