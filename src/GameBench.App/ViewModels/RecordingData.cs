using System.IO;
using System.Text.Json;
using GameBench.Core;
using GameBench.Core.Analysis;
using GameBench.Core.Summary;
using GameBench.Platform;
using GameBench.Platform.Recording;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

/// <summary>One recording, analysed over the range and app the user chose.</summary>
public sealed record Analysed(RecordingMeta Meta, ProcessCapture Capture, RecordingAnalysis Analysis, double RefreshHz)
{
    /// <summary>Hardware readings taken while recording; empty when there are none.</summary>
    public IReadOnlyList<TelemetrySample> Telemetry { get; init; } = Array.Empty<TelemetrySample>();
}

/// <summary>Reads captures and analyses them off the UI thread. Keeps the last two captures in memory.</summary>
public sealed class Analyser
{
    private readonly AppServices _s;
    private readonly object _gate = new();
    private readonly List<(string Id, Lazy<Task<Loaded>> Set)> _cache = new();

    public Analyser(AppServices s) => _s = s;

    private sealed record Loaded(CaptureSet Set, IReadOnlyList<TelemetrySample> Telemetry);

    private Task<Loaded> Load(string id, bool keep)
    {
        lock (_gate)
        {
            var hit = _cache.FirstOrDefault(c => c.Id == id);
            if (hit.Set is not null && !hit.Set.Value.IsFaulted) return hit.Set.Value;
            var load = new Lazy<Task<Loaded>>(() => Task.Run(() => new Loaded(PresentMonCsv.ReadAll(_s.Store.CsvPath(id)),
                RecordingFiles.ReadTelemetry(Path.Combine(_s.Store.Root, id), _s.Log) ?? Array.Empty<TelemetrySample>())));
            if (keep)
            {
                _cache.RemoveAll(c => c.Id == id);
                _cache.Add((id, load));
                while (_cache.Count > 2) _cache.RemoveAt(0);                 // an hour of play is about 100 MB in memory
            }
            return load.Value;
        }
    }

    public void Forget(string id) { lock (_gate) _cache.RemoveAll(c => c.Id == id); }

    public static ProcessCapture Pick(CaptureSet set, RecordingMeta m) =>
        set.Processes.FirstOrDefault(p => p.Name == m.Process && p.Pid == m.Pid && p.Swap == m.Swap)
        ?? set.Processes.FirstOrDefault(p => p.Name == m.Process) ?? set.Processes[0];

    public double Refresh(RecordingMeta m) => m.RefreshHz > 0 ? m.RefreshHz : _s.Hardware?.Display.MaxHzAtResolution ?? 60;

    /// <param name="keep">Keep the frames in memory (the recording the user is looking at).</param>
    public async Task<Analysed> Run(RecordingMeta m, bool keep = true)
    {
        var (set, telemetry) = await Load(m.Id, keep);
        double hz = Refresh(m), from = m.RangeFrom, to = m.RangeTo > 0 ? m.RangeTo : double.PositiveInfinity;
        var goal = _s.Settings.Goal;
        return await Task.Run(() =>
        {
            if (set.Processes.Count == 0) throw new InvalidOperationException("The recording has no frames.");
            var capture = Pick(set, m);
            return new Analysed(m, capture, RecordingAnalyzer.Analyze(capture.Frames, set.PresentModes, hz, goal, from, to), hz) { Telemetry = telemetry };
        });
    }
}

/// <summary>The few numbers a list row needs, so the list doesn't re-read every capture each time.</summary>
public sealed record Facts(string Key, double Avg, double P1, int Stutters, double PerMin, LimiterKind Limit, Confidence Confidence, double?[]? Trace = null)
{
    public const int MaxTracePoints = 120;

    public static string KeyFor(RecordingMeta m) =>
        FormattableString.Invariant($"t1|{RecordingSummary.CurrentAnalysis}|{m.Process}|{m.Pid}|{m.Swap}|{m.RangeFrom:0}|{m.RangeTo:0}");

    public static Facts From(Analysed a) => new(KeyFor(a.Meta), a.Analysis.Summary.AvgFps, a.Analysis.Summary.P1Fps,
        a.Analysis.Hitches.Count, a.Analysis.Hitches.PerMin, a.Analysis.Limiter.Verdict, a.Analysis.Limiter.Confidence,
        BuildTrace(a.Analysis.Timeline, MaxTracePoints));

    /// <summary>At most <paramref name="maxPoints"/> average-FPS samples over the measured recording; gaps are null (never NaN).</summary>
    public static double?[] BuildTrace(IReadOnlyList<TimelinePoint> timeline, int maxPoints = MaxTracePoints)
    {
        if (timeline.Count == 0 || maxPoints <= 0) return Array.Empty<double?>();
        static double? Clean(double v) => double.IsFinite(v) && v > 0 ? Math.Round(v, 1) : null;
        if (timeline.Count <= maxPoints)
            return timeline.Select(p => p.Frames > 0 ? Clean(p.AvgFps) : null).ToArray();

        var result = new double?[maxPoints];
        for (int i = 0; i < maxPoints; i++)
        {
            int from = i * timeline.Count / maxPoints;
            int to = Math.Max(from + 1, (i + 1) * timeline.Count / maxPoints);
            double sum = 0; int count = 0;
            for (int j = from; j < to && j < timeline.Count; j++)
            {
                var p = timeline[j];
                if (p.Frames > 0 && double.IsFinite(p.AvgFps) && p.AvgFps > 0) { sum += p.AvgFps; count++; }
            }
            result[i] = count > 0 ? Math.Round(sum / count, 1) : null;
        }
        return result;
    }

    public bool Equals(Facts? other) =>
        other is not null
        && Key == other.Key && Avg == other.Avg && P1 == other.P1
        && Stutters == other.Stutters && PerMin == other.PerMin
        && Limit == other.Limit && Confidence == other.Confidence
        && (ReferenceEquals(Trace, other.Trace)
            || (Trace is not null && other.Trace is not null && Trace.SequenceEqual(other.Trace)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Key); hash.Add(Avg); hash.Add(P1); hash.Add(Stutters);
        hash.Add(PerMin); hash.Add(Limit); hash.Add(Confidence);
        hash.Add(Trace?.Length ?? -1);
        return hash.ToHashCode();
    }
}

public sealed class FactsCache
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, Facts> _items;

    public FactsCache(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.Root, "ui-cache.json");
        try { _items = JsonSerializer.Deserialize<Dictionary<string, Facts>>(File.ReadAllText(_path)) ?? new(); }
        catch { _items = new(); }
    }

    public Facts? Get(RecordingMeta m) { lock (_gate) return _items.TryGetValue(m.Id, out var f) && f is not null && f.Key == Facts.KeyFor(m) && f.Trace is not null ? f : null; }
    public void Put(string id, Facts f) { lock (_gate) { _items[id] = f; Save(); } }
    public void Remove(string id) { lock (_gate) if (_items.Remove(id)) Save(); }
    private void Save() { try { File.WriteAllText(_path, JsonSerializer.Serialize(_items)); } catch { /* only a cache */ } }
}

public static class Sharing
{
    public const string AiInstruction =
        "Here is a performance report for a PC game from GameBench. In plain words, explain what limits it and suggest what to try next, one change at a time, without promising a frame rate gain.";

    /// <summary>A game name that is safe to use in a file name.</summary>
    public static string FileName(string game)
    {
        var clean = string.Concat(game.Where(c => !System.IO.Path.GetInvalidFileNameChars().Contains(c))).Trim(' ', '.');
        return clean.Length > 0 ? clean : "recording";
    }

    /// <summary>The same content as report.md, with one line telling an assistant what to do with it.</summary>
    public static string ForAi(RecordingStore store, string id, Action<string> log) =>
        AiInstruction + "\n\n" + ReportBuilder.Markdown(RecordingFiles.Summarize(store, id, log));
}
