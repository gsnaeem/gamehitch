using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Solver;

namespace GameHitch.Platform.Recording;

/// <summary>Gathers what <see cref="TargetPlanner"/> asks for about one saved recording. Only reads the recordings.</summary>
public static class TargetPlanning
{
    /// <param name="frames">The analysed frames (RecordingAnalysis.Frames), so startup and loading are already left out.</param>
    /// <param name="refresh">Measure the game's timed tests again first; false uses what was measured before, which is what
    /// to do while a recording is being made.</param>
    public static TargetPlan Plan(RecordingStore store, CalibrationStore calibration, ITuningTable table, RecordingMeta meta,
                                  IReadOnlyList<FrameRow> frames, LimiterResult limiter, double targetFps, bool refresh, Action<string> log)
    {
        var captured = CapturedSettings.Read(Path.Combine(store.Root, meta.Id), meta.Process);
        return TargetPlanner.Plan(new TargetRequest
        {
            TargetFps = targetFps, Table = table, Frames = FrameFigures.From(frames), Limiter = limiter,
            Settings = captured?.Primary, LaterSettings = captured?.Later,
            Measured = Measured(store, calibration, table, meta, refresh, log),
            SettingsFrameLimitFps = RecordingFiles.ShortSettings(meta, captured, log)?.FrameLimitFps is double limit and > 0 ? limit : null,
        });
    }

    /// <summary>What the game's completed timed tests measured on the graphics card and processor of this recording. Empty
    /// when nothing was measured or it can't be read: the plan then uses the table alone.</summary>
    public static IReadOnlyList<MeasuredSaving> Measured(RecordingStore store, CalibrationStore calibration, ITuningTable table,
                                                         RecordingMeta meta, bool refresh, Action<string> log)
    {
        try
        {
            var key = CalibrationFile.KeyFor(meta.GameId, meta.Process);
            CalibrationFile file;
            if (refresh)
            {
                var runs = new List<CalibrationRun>();
                foreach (var test in store.List().Where(m => m.TestSeconds is not null && m.TestCompleted == true
                                                             && CalibrationFile.KeyFor(m.GameId, m.Process) == key))
                {
                    // one test that can't be read doesn't cost the others
                    try
                    {
                        if (CapturedSettings.Read(Path.Combine(store.Root, test.Id), test.Process) is not { Primary: { } settings } captured) continue;
                        runs.Add(CalibrationRun.From(test.ToTimedTestRecord(), RecordingFiles.Saved(store, test.Id, log), settings, captured.Later));
                    }
                    catch (Exception ex) { log($"Could not use timed test {test.Id} for the plan: {ex.Message}"); }
                }
                file = calibration.Update(key, runs, table);
            }
            else file = calibration.Load(key);

            if (file.Measurements.Count == 0) return Array.Empty<MeasuredSaving>();
            // the names exactly as the tests recorded them
            var system = RecordingFiles.Saved(store, meta.Id, log).System;
            return file.Savings(system.Gpu, system.Cpu);
        }
        catch (Exception ex)
        {
            log("Could not work out what your timed tests measured: " + ex.Message);
            return Array.Empty<MeasuredSaving>();
        }
    }
}
