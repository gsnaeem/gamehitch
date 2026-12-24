using System.Globalization;
using GameBench.Core;
using GameBench.Core.Analysis;
using GameBench.Platform.Recording;

namespace GameBench.App;

public enum Smoothness { Smooth, SomeStutters, NeedsAttention }

/// <summary>Everything the app says about a recording, in plain words. Pure functions: no UI, no I/O.</summary>
public static class Words
{
    public static string Num(double v, string fmt = "0") => v.ToString(fmt, CultureInfo.InvariantCulture);

    // ---- time --------------------------------------------------------------------------------------------------------
    public static string Clock(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, sec));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    public static string Duration(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Round(Math.Max(0, sec)));
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes:00} min";
        return t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds:00} s" : $"{t.Seconds} s";
    }

    public static string When(DateTime local, DateTime now)
    {
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        int days = (now.Date - local.Date).Days;
        return days switch
        {
            <= 0 => $"Today {time}",
            1 => $"Yesterday {time}",
            < 7 => $"{days} days ago",
            _ => local.ToString(local.Year == now.Year ? "d MMM" : "d MMM yyyy", CultureInfo.InvariantCulture),
        };
    }

    // ---- hotkey ------------------------------------------------------------------------------------------------------
    public static string[] HotkeyKeys(string hotkey) =>
        hotkey.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(k => k.ToUpperInvariant() switch
        {
            "CTRL" or "CONTROL" => "Ctrl", "SHIFT" => "Shift", "ALT" => "Alt", "PAUSE" => "Pause", "INSERT" => "Insert", "DELETE" => "Delete",
            "HOME" => "Home", "END" => "End", "PAGEUP" => "Page Up", "PAGEDOWN" => "Page Down", "SCROLL" => "Scroll Lock",
            "PRINTSCREEN" => "Print Screen", "SPACE" => "Space", var other => other,
        }).ToArray();

    public static string Hotkey(string hotkey) => string.Join(" + ", HotkeyKeys(hotkey));

    // ---- games -------------------------------------------------------------------------------------------------------
    /// <summary>The game's name; for something GameBench doesn't know, the app's file name without ".exe".</summary>
    public static string GameName(RecordingMeta m) => m.GameName.Length > 0 ? m.GameName : AppName(m.Process);
    public static string AppName(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe.Length > 0 ? exe : "Unknown game";
    public static string Initial(string name) => name.Length > 0 ? name[..1].ToUpperInvariant() : "?";

    /// <summary>What the user called the recording, or null while it still has the automatic name.</summary>
    public static string? CustomTitle(RecordingMeta m)
    {
        if (string.IsNullOrWhiteSpace(m.Title)) return null;
        var name = m.GameName.Length > 0 ? m.GameName : m.Process;
        return m.Title.StartsWith(name + " · ", StringComparison.Ordinal) ? null : m.Title;
    }

    // ---- what holds the frame rate back ------------------------------------------------------------------------------
    public static string LimitName(LimiterKind k) => k switch
    {
        LimiterKind.Gpu => "Graphics card", LimiterKind.Cpu => "Processor", LimiterKind.Cap => "Frame rate limit", LimiterKind.Mixed => "Mixed", _ => "Unknown",
    };

    /// <summary>Short label for a list row: low confidence reads as "Probably …".</summary>
    public static string LimitShort(LimiterKind k, Confidence c) =>
        c == Confidence.Low && k is LimiterKind.Gpu or LimiterKind.Cpu or LimiterKind.Cap ? "Probably " + LimitName(k).ToLowerInvariant() : LimitName(k);

    public static string LimitBadge(LimiterKind k, Confidence c) => k switch
    {
        LimiterKind.Mixed or LimiterKind.Unknown => LimitName(k),
        _ => c == Confidence.Low ? LimitShort(k, c) : $"{LimitName(k)} · {c.ToString().ToLowerInvariant()} confidence",
    };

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

    // ---- smoothness --------------------------------------------------------------------------------------------------
    public const string AsWrittenNote = "Some settings are shown as written in the game's file.";
    public const double SomePerMin = 0.5, ManyPerMin = 3;

    public static Smoothness Smooth(HitchReport h, double avgFps, double p1Fps)
    {
        if (h.PerMin >= ManyPerMin) return Smoothness.NeedsAttention;
        bool uneven = avgFps > 0 && p1Fps > 0 && p1Fps / avgFps < 0.5;
        return (h.Count > 0 && h.PerMin >= SomePerMin) || uneven ? Smoothness.SomeStutters : Smoothness.Smooth;
    }

    public static string SmoothBadge(Smoothness s) => s switch
    {
        Smoothness.Smooth => "Smooth", Smoothness.SomeStutters => "Some stutters", _ => "Needs attention",
    };

    public static string Stutters(int n) => n switch { 0 => "No stutters", 1 => "1 stutter", _ => $"{n} stutters" };

    /// <summary>The one-line answer at the top of a report.</summary>
    public static string Headline(LimiterResult l, HitchReport h, double avgFps, double p1Fps)
    {
        string fps = Num(avgFps);
        string probably = l.Confidence == Confidence.Low ? "probably " : "";
        string limit = l.Verdict switch
        {
            LimiterKind.Gpu => $"Your graphics card {probably}set the pace at {fps} FPS",
            LimiterKind.Cpu => $"Your processor {probably}set the pace at {fps} FPS",
            LimiterKind.Cap => $"A frame rate limit {probably}held the game at {Num(l.CapFps ?? avgFps)} FPS",
            LimiterKind.Mixed => $"You averaged {fps} FPS, held back by the processor and the graphics card in turns",
            _ => $"You averaged {fps} FPS, but GameBench couldn't tell what held it back",
        };
        return Smooth(h, avgFps, p1Fps) switch
        {
            Smoothness.NeedsAttention => limit + ", and frequent stutters broke up the smoothness.",
            Smoothness.SomeStutters => limit + ", with some stutters along the way.",
            _ => limit + ". It ran smoothly.",
        };
    }

    /// <summary>One thing to try next, chosen from the evidence (the same tests the text report suggests). Never predicts a gain.</summary>
    public static (string Title, string Why) TryNext(LimiterResult l, HitchReport h, double avgFps)
    {
        if (h.PerMin >= ManyPerMin)
            return ("Close background apps and overlays, then record again.",
                    $"Stutters came {Num(h.PerMin, "0.0")} times a minute. Change nothing else, record the same scene, and compare the two recordings.");
        string maybe = l.Confidence == Confidence.Low ? "probably " : "";
        return l.Verdict switch
        {
            LimiterKind.Gpu => ("Lower only the resolution scale, or turn on upscaling.",
                $"Your graphics card {maybe}set the pace. Record the same scene again: if average FPS goes up, it was the limit."),
            LimiterKind.Cpu when l.Confidence == Confidence.High => ("Lower view distance or crowd density one step.",
                "Your processor set the pace (high confidence), so resolution is unlikely to matter. Change only this, then record the same scene and compare."),
            LimiterKind.Cpu => ("Lower only the resolution scale, as a test.",
                $"Your processor {maybe}set the pace. If average FPS barely moves, that confirms it, and view distance is the next thing to try."),
            LimiterKind.Cap when l.CapAtRefresh => ("Keep your settings. There is nothing to gain in frame rate.",
                $"The limit is about {Num(l.CapFps ?? avgFps)} FPS, which is all your {Num(l.RefreshHz)} Hz screen can show. Lowering settings will not raise it." +
                (l.Confidence == Confidence.High ? "" : " Some frames missed the limit.")),
            LimiterKind.Cap => ("Raise or turn off the frame rate limit or V-Sync.",
                $"That shows what your PC can do without it. If {Num(l.CapFps ?? avgFps)} FPS is what you want, change nothing."),
            LimiterKind.Mixed => ("Lower only the resolution scale, then compare.",
                "Neither side clearly held you back. Change one thing, record the same scene, and see whether average FPS moves."),
            _ => ("Record the same scene again.", "This recording had no graphics card timing, so GameBench can't point to a setting."),
        };
    }

    // ---- stutters and excluded stretches -----------------------------------------------------------------------------
    /// <summary>What was measured during a slow frame (from the analysis labels), in plain words. Not a cause.</summary>
    public static string StutterDetail(string label) => label switch
    {
        "long CPU frame (no GPU data)" or "long frame (no GPU data)" => "No graphics card timing",
        "GPU idle, long CPU frame" => "Processor took long, graphics card waiting",
        "GPU partly idle, long CPU frame" => "Processor took long, graphics card partly waiting",
        "long CPU frame, GPU busy" => "Processor and graphics card both busy",
        "GPU busy for most of the frame" => "Graphics card busy",
        "CPU and GPU both mostly idle" => "Both were waiting",
        _ => "Neither side stood out",
    };

    public const string GroupProcessor = "Waiting on processor", GroupGraphics = "Waiting on graphics card", GroupBothBusy = "Both busy", GroupNeither = "Neither busy", GroupUnclear = "Unclear";

    /// <summary>Short insight group for a stutter, derived from <see cref="StutterDetail"/>. Never a proven cause.</summary>
    public static string StutterGroup(string cause) => StutterDetail(cause) switch
    {
        "Processor took long, graphics card waiting" or "Processor took long, graphics card partly waiting" => GroupProcessor,
        "Graphics card busy" => GroupGraphics,
        "Processor and graphics card both busy" => GroupBothBusy,
        "Both were waiting" => GroupNeither,
        _ => GroupUnclear,
    };

    public static string ExcludedReason(string reason) =>
        reason.StartsWith("startup", StringComparison.OrdinalIgnoreCase) ? "Startup"
        : reason.StartsWith("focus", StringComparison.OrdinalIgnoreCase) ? "Game not in front"
        : reason.StartsWith("loading", StringComparison.OrdinalIgnoreCase) ? "Loading" : "Not gameplay";

    // ---- home --------------------------------------------------------------------------------------------------------
    /// <summary>Short phrase describing the smoothness of a recording on Home's latest result card.</summary>
    public static string HomeSmoothness(Facts? f)
    {
        if (f is null) return "Reading…";
        bool uneven = f.Avg > 0 && f.P1 > 0 && f.P1 / f.Avg < 0.5;
        string count = f.Stutters == 1 ? "1 stutter" : $"{f.Stutters} stutters";
        if (f.Stutters == 0 && !uneven) return "Smooth · 0 stutters";
        if (f.Stutters == 0) return "0 stutters · uneven lows";
        return count;
    }

    // ---- comparing ---------------------------------------------------------------------------------------------------
    public static int PercentChange(double before, double after) => before > 0 ? (int)Math.Round((after - before) / before * 100) : 0;

    public static string CompareHeadline(double avgA, double avgB, double stuttersPerMinA, double stuttersPerMinB)
    {
        double diff = Math.Round(avgB - avgA);
        double dr = Math.Round(stuttersPerMinB - stuttersPerMinA, 1);
        string fpsPart = Math.Abs(PercentChange(avgA, avgB)) < 3 || diff == 0
            ? "Same FPS"
            : $"{(diff > 0 ? "+" : "−")}{Num(Math.Abs(diff))} FPS";
        if (Math.Abs(dr) < 0.5) return fpsPart;
        return $"{fpsPart}  ·  {(dr > 0 ? "+" : "−")}{Num(Math.Abs(dr), "0.#")} stutters/min";
    }
}
