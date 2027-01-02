using GameHitch.Core;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Platform.Recording;

/// <summary>
/// Feeds the full overlay from the frames the recording is already reading. It picks the game's process the way the saved
/// recording does, and once the earlier tests are loaded, the one of that game.
/// </summary>
public sealed class LiveFeed
{
    private readonly LiveMeter _meter;
    private readonly Task<IReadOnlyList<PreviousRun>>? _previous;

    public LiveFeed(IClock clock, double refreshHz, Task<IReadOnlyList<PreviousRun>>? previous = null)
    {
        _meter = new LiveMeter(clock, refreshHz);
        _previous = previous;
    }

    public LiveReading Read(CsvAccumulator frames, IReadOnlyList<GameRecord> games)
    {
        GameRecord? GameOf(string process) => games.FirstOrDefault(g => g.ExeNames.Contains(process, StringComparer.OrdinalIgnoreCase));
        if (frames.Busiest(p => GameOf(p) is not null) is not { } busiest) return LiveReading.None;
        string gameId = GameOf(busiest.Name)?.Id ?? "";
        var previous = _previous is { IsCompletedSuccessfully: true }
            ? _previous.Result.FirstOrDefault(p => TimedTestRules.SameGame(p.GameId, p.Process, gameId, busiest.Name))
            : null;
        return _meter.Update(busiest.Frames, previous?.Frames);
    }
}

/// <summary>
/// The last completed timed test of each recently tested game. Read before the run starts (during the countdown), so that
/// no files are parsed while the game is being measured.
/// </summary>
public static class PreviousRuns
{
    public const int MaxGames = 8;

    public static IReadOnlyList<PreviousRun> Load(RecordingStore store, int testSeconds, Action<string> log)
    {
        var runs = new List<PreviousRun>();
        try
        {
            var seen = new List<RecordingMeta>();
            foreach (var m in store.List())                                      // newest first
            {
                if (runs.Count == MaxGames) break;
                if (m.TestSeconds != testSeconds || m.TestCompleted != true) continue;
                if (seen.Any(s => TimedTestRules.SameGame(s.GameId, s.Process, m.GameId, m.Process))) continue;
                seen.Add(m);                                     // only the last one counts, even if it can't be read
                try
                {
                    var set = PresentMonCsv.ReadAll(Path.Combine(store.Root, m.Id, "capture.csv"));
                    var process = set.Processes.FirstOrDefault(p => p.Name == m.Process && p.Pid == m.Pid && p.Swap == m.Swap)
                                  ?? set.Processes.FirstOrDefault(p => p.Name == m.Process);
                    if (process is not null) runs.Add(new PreviousRun(m.GameId, m.Process, process.Frames));
                }
                catch (Exception ex) { log("Couldn't read an earlier test to compare with: " + ex.Message); }
            }
        }
        catch (Exception ex) { log("Couldn't look for an earlier test to compare with: " + ex.Message); }
        return runs;
    }
}
