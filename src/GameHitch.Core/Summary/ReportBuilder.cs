using System.Globalization;
using System.Text;
using GameHitch.Core.Settings.Tuning;

namespace GameHitch.Core.Summary;

/// <summary>report.md: the same facts as <see cref="RecordingSummary"/>, verdict first. No FPS predictions.</summary>
public static class ReportBuilder
{
    public const int MaxBytes = 4 * 1024;

    /// <param name="tab">What the report's Limit tab lists for this recording, so that the suggested tests name the same
    /// settings; null when it was not worked out.</param>
    public static string Markdown(RecordingSummary s, LimitReport? tab = null)
    {
        // over the limit: list fewer settings first, then fewer changes, so the next tests survive
        int changes = Math.Min(MaxChangesShown, s.ChangedSincePrevious?.Settings.Count ?? 0);
        for (int settings = s.Settings?.Count ?? 0; ;)
        {
            var text = Compose(s, tab, settings, changes);
            if (Encoding.UTF8.GetByteCount(text) <= MaxBytes || settings == 0 && changes <= 3) return Fit(text);
            if (settings > 0) settings = settings * 3 / 4;
            else changes = Math.Max(3, changes * 3 / 4);
        }
    }

    private const int MaxChangesShown = 12;

    private static string Compose(RecordingSummary s, LimitReport? tab, int settingsShown, int changesShown)
    {
        var b = new StringBuilder();
        void Line(string text = "") => b.Append(text).Append('\n');
        static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
        static string Clock(double sec) => Analysis.RecordingInsights.Clock(sec);

        var l = s.Limiter;
        string verdict = l.Verdict switch
        {
            "gpu" => "GPU-limited",
            "cpu" => "Mostly CPU-limited",
            "cap" => $"Limited by a frame cap / V-Sync at about {N(s.Presentation.Cap.Fps ?? 0)} FPS",
            "mixed" => "Mixed: neither CPU nor GPU dominates",
            _ => "Limiter unknown (no GPU Busy data)",
        };
        Line($"# {s.Game ?? s.Process}, {s.StartedUtc[..10]} {s.StartedUtc[11..16]} UTC");
        Line();
        Line($"**{verdict}** (confidence: {l.Confidence}). This is about average FPS, not hitches.");
        if (s.TestSeconds is int testSec)
            Line($"Timed test: {testSec} s, {(s.TestCompleted == true ? "completed" : "incomplete")}"
                 + (s.TimerShown is bool shown ? $" (timer {(shown ? "shown" : "hidden")})." : "."));
        if (s.OverlayLevel is { } overlay) Line($"Live overlay: {overlay}.");
        Line();
        if (s.Notes is { } notes) { Line($"User's notes: {notes}"); Line(); }
        Line("## Evidence");
        Line($"- FPS: average {N(s.Fps.Avg)}, 1% low {N(s.Fps.P1)}, 0.1% low {N(s.Fps.P01)}");
        Line($"- Frame time: median {N(s.FrameMs.Median)} ms, 99th percentile {N(s.FrameMs.P99)} ms, longest {N(s.FrameMs.Max)} ms");
        if (l.GpuBusyPct is double busy)
            Line($"- GPU busy {N(busy)}% of frame time" + (l.GpuWaitPct is double w ? $", GPU wait {N(w)}%" : "") + $" (CPU busy {N(l.CpuBusyPct)}%, which is not CPU load)");
        Line($"- Time by limiter: GPU {N(l.Shares.Gpu)}%, CPU {N(l.Shares.Cpu)}%, capped {N(l.Shares.Capped)}%, unclear {N(l.Shares.Unclear)}%");
        if (s.Presentation.Cap.Detected)
        {
            Line($"- Actual FPS (capped): {N(s.Fps.Avg)}");
            if (s.Presentation.Cap.PotentialFps is double pot)
                Line($"- Potential GPU-side FPS: about {N(pot)} (estimated from GPU Busy, not measured; the CPU may not reach it)");
        }
        if (s.Presentation.Cap is { SettingFps: double limit, Setting: var how })
            Line(how switch
            {
                "matches" => $"- The game's settings have a {N(limit)} FPS frame limit on, matching the measured cap",
                "exceeded" => $"- The settings file has a {N(limit)} FPS frame limit on, but the measured rate exceeded it: it was not active",
                _ => $"- The game's settings have a {N(limit)} FPS frame limit on; no steady cap at that rate was measured",
            });
        Line($"- Presentation: {string.Join(", ", s.Presentation.Modes.Select(m => $"{m.Mode} {N(m.Pct)}%"))}; V-Sync {(s.Presentation.Vsync ? "on" : "off")}");
        Line($"- Analysed {Clock(s.AnalysedRange.From)}–{Clock(s.AnalysedRange.To)} of {Clock(s.DurationSec)}");
        foreach (var x in s.Excluded.Take(4)) Line($"- Excluded {Clock(x.From)}–{Clock(x.To)}: {x.Reason}");
        if (s.Excluded.Count > 4) Line($"- …and {s.Excluded.Count - 4} more excluded ranges (see summary.json)");
        Line();
        if (s.ChangedSincePrevious is { } since)
        {
            Line("## Changed since the previous recording of this game");
            Line($"Previous recording: {since.PreviousStartedUtc[..10]} {since.PreviousStartedUtc[11..16]} UTC. {since.Outcome}");
            foreach (var x in since.Settings.Take(changesShown))
                Line($"- {x.Name}: {x.Before ?? "not there"} -> {x.After ?? "not there"}" + (x.AsWritten ? " (as written in the game's file)" : ""));
            int more = since.More + Math.Max(0, since.Settings.Count - changesShown);
            if (more > 0) Line($"- …and {more} more settings (see summary.json)");
            foreach (var x in since.System) Line($"- {x.Name}: {x.Before} -> {x.After}");
            foreach (var note in since.Notices.Take(3)) Line($"- Note: {note}");
            if (since.Found is not null) Line($"Settings found using {since.Found}.");
            Line();
        }
        Line("## Hitches");
        var h = s.Hitches;
        if (h.Count == 0) Line("None found.");
        else
        {
            Line($"{h.Count} in total, {N(h.PerMin)} per minute, {N(h.MsLost)} ms lost beyond a typical frame. Longest:");
            foreach (var x in h.Top10.Take(5)) Line($"- {Clock(x.T)}: {N(x.Ms)} ms (CPU {N(x.CpuMs)}, GPU {N(x.GpuMs)} ms): {x.Label}");
            Line("Labels say what was measured, not why.");
        }
        Line();
        Line("## Hardware during the recording");
        if (s.Telemetry is not { } t) Line("Not measured.");
        else
        {
            foreach (var c in t.Conclusions()) Line($"- **{c}**");
            foreach (var f in t.Figures()) Line($"- {f}");
        }
        var sys = s.System;
        var machine = new[]
        {
            sys.Gpu, sys.Driver is null ? null : $"driver {sys.Driver}", sys.Cpu, sys.RamGb is double gb ? $"{N(gb)} GB RAM" : null,
            sys.Resolution is null ? null : $"desktop {sys.Resolution}" + (sys.Hz is int hz ? $" at {hz} Hz" : ""),
            sys.Windows, sys.PowerPlan is null ? null : $"power plan {sys.PowerPlan}",
            sys.GameMode is bool gm ? $"Game Mode {(gm ? "on" : "off")}" : null,
            sys.GpuScheduling is bool gs ? $"GPU scheduling {(gs ? "on" : "off")}" : null,
        }.Where(x => !string.IsNullOrEmpty(x)).ToList();
        if (machine.Count > 0) Line("- " + string.Join("; ", machine));
        Line();
        Line("## Settings");
        if (s.Settings is not { Count: > 0 }) Line("Not captured.");
        else
        {
            if (s.SettingsSource is { } src)
                Line($"From {src.File}" + (src.ModifiedUtc is null ? "" : $", last written {src.ModifiedUtc}") +
                     (src.LevelNamesVerified ? "." : ". Names not verified against the game; \"(raw)\" values are the file's own numbers."));
            foreach (var other in s.SettingsSource?.DifferingFiles ?? Array.Empty<Settings.DifferingFile>())
                Line($"{other.File} held different values for {other.Settings} of these; the values above are from {s.SettingsSource!.File}.");
            foreach (var chunk in s.Settings.Take(settingsShown).Select(kv => $"{kv.Key}: {kv.Value}").Chunk(4)) Line("- " + string.Join("; ", chunk));
            if (s.Settings.Count > settingsShown) Line($"- …and {s.Settings.Count - settingsShown} more (see summary.json)");
        }
        Line();
        Line("## Unknown");
        Line(string.Join("; ", s.Missing) + ".");
        Line();
        Line("## Next tests (change one thing, record the same scene, compare)");
        int n = 0;
        void Test(string text) => Line($"{++n}. {text}");
        const string hitchTest = "For hitches: close background programs and overlays, change nothing else, and compare hitches per minute.";
        // frequent stutters come first, as in the app's "Next"
        bool hitchesFirst = h.PerMin >= RecordingSummary.ManyHitchesPerMin;
        if (hitchesFirst) Test(hitchTest);
        switch (l.Verdict)
        {
            // the same settings, in the same order, as the report's Limit tab
            case "gpu" or "cpu" when tab is { Easing.Count: > 0 }:
                var first = tab.Easing[0];
                Test($"Lower only {first.Entry.Name} one step ({first.Current} to {first.Next}), record the same scene and compare. " +
                     "It is first on the Limit tab's list of settings that would ease this limit (rough ratings, not measurements).");
                if (tab.Easing.Count > 1)
                    Test($"Then try the next one on that list: {tab.Easing[1].Entry.Name} ({tab.Easing[1].Current} to {tab.Easing[1].Next}). Change one at a time.");
                break;
            case "gpu" or "cpu" when tab is { Known.Count: > 0 }:
                Test("None of the settings GameHitch knows here can be lowered to ease this limit. Try one other graphics setting, record the same scene and compare.");
                break;
            case "gpu":
                Test("Lower only the resolution scale (or turn on upscaling). Average FPS should rise if the GPU is the limit.");
                Test("Then lower one heavy effect (shadows, global illumination, reflections) and compare.");
                break;
            case "cpu":
                Test("Lower only the resolution scale. If average FPS barely moves, the CPU side is confirmed.");
                Test("Lower only one CPU-side setting (view distance or object density).");
                break;
            case "cap" when Analysis.Limiter.NearRefresh(s.Presentation.Cap.Fps, s.System.MaxHz ?? s.System.Hz ?? 0):
                Test("The game is already at about your screen's refresh rate, so lowering settings will not raise the frame rate. Turn off the cap / V-Sync only to see the headroom.");
                break;
            case "cap":
                Test("Raise or remove the frame cap / V-Sync to see the uncapped frame rate and limiter.");
                break;
            case "mixed":
                Test("Neither side clearly held this run back, so no setting is suggested. Record again in one kind of play; a timed test helps.");
                break;
            default:
                Test("Record again and check that GPU Busy data is present.");
                break;
        }
        if (h.Count > 0 && !hitchesFirst) Test(hitchTest);

        return b.ToString();
    }

    private static string Fit(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxBytes) return text;
        const string tail = "\n(cut to fit; see summary.json)\n";
        var lines = text.Split('\n').ToList();
        while (lines.Count > 1 && Encoding.UTF8.GetByteCount(string.Join('\n', lines) + tail) > MaxBytes) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines) + tail;
    }
}
