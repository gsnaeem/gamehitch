using GameHitch.Core;
using GameHitch.Platform.Config;
using GameHitch.Platform.Sys;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Platform.Recording;

/// <summary>Turns a parsed capture into the recording's metadata. Only the frames are essential: the rest is logged if it fails.</summary>
internal static class RecordingBuilder
{
    public static RecordingMeta Build(string id, DateTime createdUtc, CaptureSet set, Func<IReadOnlyList<GameRecord>> games, Func<HardwareInfo> hardware,
                                      Action<string> log, bool captureMachine = false,
                                      int? testSeconds = null, bool? testCompleted = null, bool? timerShown = null, string? overlayLevel = null)
    {
        T? Optional<T>(string what, Func<T> get)
        {
            try { return get(); }
            catch (Exception ex) { log($"Saving without {what}: {ex.Message}"); return default; }
        }

        var library = Optional("the game library", games) ?? Array.Empty<GameRecord>();
        var pick = ProcessPicker.Pick(set, library, out var game);
        var hw = Optional("hardware info", hardware);
        var meta = new RecordingMeta
        {
            Id = id, CreatedUtc = createdUtc, GameId = game?.Id ?? "", GameName = game?.Name ?? "", Process = pick.Name, Pid = pick.Pid, Swap = pick.Swap,
            DurationSec = pick.DurationSec, Frames = pick.Frames.Count, RefreshHz = hw?.Display.MaxHzAtResolution ?? 0, Gpu = hw?.Gpu.Name ?? "", Cpu = hw?.Cpu ?? "",
            Processes = set.Processes.Select(p => new ProcessInfo { Name = p.Name, Pid = p.Pid, Swap = p.Swap, Frames = p.Frames.Count, DurationSec = p.DurationSec }).ToList(),
            Machine = captureMachine ? Optional("system details", () => MachineInfo.Capture(hw)) : null,
            TestSeconds = testSeconds,
            TestCompleted = testSeconds is null ? null : testCompleted == true,
            TimerShown = timerShown,
            OverlayLevel = overlayLevel,
        };
        meta.Title = $"{(meta.GameName.Length > 0 ? meta.GameName : meta.Process)} · {meta.CreatedUtc.ToLocalTime():MMM d, HH:mm}";
        try
        {
            var s = Core.Solver.FrameStats.Summarize(pick.Frames, meta.RefreshHz, Math.Min(3.0, pick.DurationSec / 4));
            meta.AvgFps = s.AvgFps; meta.P1Fps = s.P1Fps;
        }
        catch (Exception ex) { log("Saving without summary numbers: " + ex.Message); }   // e.g. too short: the list just shows no numbers
        return meta;
    }
}

/// <summary>
/// Finishes recordings the app never got to save (crash, power cut, forced close): a capture.csv without a recording.json.
/// It never deletes a capture, and never touches one that is still being recorded.
/// </summary>
public static class RecordingRecovery
{
    /// <returns>How many recordings were recovered.</returns>
    public static int Run(RecordingStore store, IReadOnlyList<GameRecord> games, Func<HardwareInfo> hardware, Action<string> log, Func<bool>? busy = null)
    {
        int recovered = 0;
        foreach (var dir in Directory.EnumerateDirectories(store.Root))
        {
            var id = Path.GetFileName(dir);
            try { if (Recover(store, id, games, hardware, log)) recovered++; }
            catch (Exception ex) { log($"Could not recover recording {id} (kept in {dir}): {ex.Message}"); }
        }
        RecordingFiles.Backfill(store, log, busy);                  // recovered and older recordings get their summary files
        return recovered;
    }

    private static bool Recover(RecordingStore store, string id, IReadOnlyList<GameRecord> games, Func<HardwareInfo> hardware, Action<string> log)
    {
        var dir = Path.Combine(store.Root, id);
        var csv = Path.Combine(dir, "capture.csv");
        var json = Path.Combine(dir, "recording.json");
        var marker = store.MarkerPath(id);
        if (File.Exists(json)) { if (File.Exists(marker)) store.DeleteMarker(id); return false; }   // saved; only the marker was left
        if (!File.Exists(csv)) return false;

        // The recorder holds the marker while it records and saves; whoever writes the CSV holds that. Either means "in progress".
        FileStream? hold = null;
        try
        {
            if (File.Exists(marker))
            {
                try { hold = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Delete); }
                catch (IOException) { return false; }
            }
            try { using var probe = new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (IOException) { return false; }

            if (!PresentMonCsv.HasFrameRows(csv)) { log($"Unfinished recording {id} has no frames; left in {dir}."); return false; }
            var set = PresentMonCsv.ReadAll(csv);                       // tolerates a truncated last line
            var started = StartInfo(id, hold, csv);
            var meta = RecordingBuilder.Build(id, started.CreatedUtc, set, () => games, hardware, log,
                                              testSeconds: started.TestSeconds, testCompleted: started.TestSeconds is null ? null : false, timerShown: started.TimerShown, overlayLevel: started.OverlayLevel);
            store.Save(meta);
            store.DeleteMarker(id);
            log($"Recovered unfinished recording {id}: {meta.Process}, {meta.Frames:N0} frames, {meta.DurationSec:0} s.");
            return true;
        }
        finally { hold?.Dispose(); }
    }

    /// <summary>From the marker, else from the folder name (local time), else from the file.</summary>
    private static (DateTime CreatedUtc, int? TestSeconds, bool? TimerShown, string? OverlayLevel) StartInfo(string id, FileStream? marker, string csv)
    {
        if (marker is not null)
        {
            try { if (System.Text.Json.JsonSerializer.Deserialize<RecordingMeta>(marker) is { CreatedUtc.Year: > 1 } m) return (m.CreatedUtc, m.TestSeconds, m.TimerShown, m.OverlayLevel); }
            catch (System.Text.Json.JsonException) { /* cut off by the crash */ }
        }
        var created = DateTime.TryParseExact(id, "yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture,
                                             System.Globalization.DateTimeStyles.AssumeLocal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t)
            ? t : File.GetCreationTimeUtc(csv);
        return (created, null, null, null);
    }
}
