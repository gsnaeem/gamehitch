using System.Text;
using System.Text.Json;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Summary;
using GameHitch.Platform.Config;
using GameHitch.Platform.SettingsCapture;
using GameHitch.Platform.Telemetry;

namespace GameHitch.Platform.Recording;

/// <summary>One line of recordings/index.json.</summary>
public sealed record IndexEntry(string Id, string Game, string StartedUtc, double DurationSec, double AvgFps, double P1Fps, string Limiter, string Confidence, int Stutters,
                                int? TestSeconds = null, bool? TestCompleted = null, bool? TimerShown = null,
                                string? OverlayLevel = null);

public sealed record RecordingIndex(int SchemaVersion, List<IndexEntry> Recordings);

/// <summary>
/// The files that explain a recording to a person or an AI agent: summary.json, report.md and timeline.csv in its folder,
/// README.md and index.json in the recordings root. All are derived from recording.json and the captures, so they can be made
/// again at any time. Nothing here throws: a failure is logged and the recording is untouched.
/// </summary>
public static class RecordingFiles
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    /// <summary>One writer at a time (and no delete underneath it).</summary>
    internal static readonly object Gate = new();

    private static readonly HashSet<string> Queued = new(StringComparer.OrdinalIgnoreCase);
    private static Task _tail = Task.CompletedTask;

    /// <summary>Completes when everything queued so far has been written.</summary>
    public static Task Idle { get { lock (Queued) return _tail; } }

    /// <summary>Writes a recording's files on a background thread. Requests for one already waiting are merged.</summary>
    public static Task Queue(RecordingStore store, string id, Action<string> log)
    {
        var key = Path.Combine(store.Root, id);
        lock (Queued)
        {
            if (!Queued.Add(key)) return _tail;
            return _tail = _tail.ContinueWith(_ =>
            {
                lock (Queued) Queued.Remove(key);
                Regenerate(store, id, log);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>Makes a recording's files again, after a trim, a note or a different app selection. False if it couldn't.</summary>
    public static bool Regenerate(RecordingStore store, string id, Action<string> log)
    {
        try
        {
            lock (Gate)
            {
                var dir = Path.Combine(store.Root, id);
                if (!File.Exists(Path.Combine(dir, "recording.json"))) return false;
                var summary = WriteFolder(store, dir, log);
                Attempt("README.md", log, () => WriteReadme(store));
                Attempt("index.json", log, () => UpdateIndex(store, summary, log));
                return true;
            }
        }
        catch (Exception ex) { Say(log, $"Could not write the summary files of recording {id}: {ex.Message}"); return false; }
    }

    /// <summary>Gives every saved recording without a summary one, and renews those made by an older analysis. Oldest first, as a
    /// recording is compared with the one before it. Returns how many were written.</summary>
    /// <param name="busy">True while a recording is being made: the rest then waits for the next start.</param>
    public static int Backfill(RecordingStore store, Action<string> log, Func<bool>? busy = null)
    {
        int written = 0;
        try
        {
            foreach (var m in store.List().AsEnumerable().Reverse())
            {
                if (busy?.Invoke() == true) break;
                if (Outdated(Path.Combine(store.Root, m.Id, "summary.json")) && Regenerate(store, m.Id, log)) written++;
            }
            lock (Gate) { WriteReadme(store); UpdateIndex(store, null, log); }
            if (written > 0) Say(log, $"Wrote the summary files of {written} older recording(s).");
        }
        catch (Exception ex) { Say(log, "Updating summary files failed: " + ex.Message); }
        return written;
    }

    /// <summary>Missing, unreadable, or made by an analysis that has been improved since.</summary>
    private static bool Outdated(string summary)
    {
        if (!File.Exists(summary)) return true;
        try
        {
            using var doc = JsonDocument.Parse(ReadShared(summary));
            return doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("analysisVersion", out var v)
                   || !v.TryGetInt32(out int made) || made < RecordingSummary.CurrentAnalysis;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }      // in use: next time
    }

    /// <summary>Drops deleted recordings from the index.</summary>
    internal static void Forget(RecordingStore store, Action<string> log) =>
        Attempt("index.json", log, () => { lock (Gate) if (File.Exists(Path.Combine(store.Root, "index.json"))) UpdateIndex(store, null, log); });

    /// <summary>The content of summary.json and report.md for a saved recording, worked out now. Throws if it can't be read.</summary>
    public static RecordingSummary Summarize(RecordingStore store, string id, Action<string> log) =>
        Read(store, Path.Combine(store.Root, id), log).Summary;

    /// <summary>summary.json when it is there and current, otherwise <see cref="Summarize"/>. Throws if neither can be read.</summary>
    public static RecordingSummary Saved(RecordingStore store, string id, Action<string> log)
    {
        var path = Path.Combine(store.Root, id, "summary.json");
        if (!Outdated(path))
        {
            try { if (JsonSerializer.Deserialize<RecordingSummary>(ReadShared(path), Json) is { } saved) return saved; }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return Summarize(store, id, log);
    }

    /// <summary>The content of report.md for a saved recording, worked out now. Throws if it can't be read.</summary>
    public static string Report(RecordingStore store, string id, ITuningTable table, Action<string> log) =>
        Markdown(Path.Combine(store.Root, id), Summarize(store, id, log), table);

    private static string Markdown(string dir, RecordingSummary summary, ITuningTable table) => ReportBuilder.Markdown(summary,
        LimitReport.Assess(summary, CapturedSettings.Read(dir, summary.Process)?.Primary, table));

    /// <summary><see cref="Summarize"/> with the frames and the analysis behind it. Writes nothing.</summary>
    public static (RecordingSummary Summary, List<FrameRow> Frames, RecordingAnalysis Analysis) Analyze(RecordingStore store, string id, Action<string> log) =>
        Read(store, Path.Combine(store.Root, id), log);

    /// <summary>The short form of a recording's settings, as summary.json lists them; null when there is none.</summary>
    public static SettingsSnapshot? ShortSettings(RecordingMeta meta, CapturedSettings? captured, Action<string> log)
    {
        var settings = captured?.Digest ?? meta.Settings;
        // with two files or more, work the short form out again: earlier versions could list one setting twice
        if (captured?.Primary is { } snapshot && snapshot.Files.Count(f => f.Status == SettingsFileStatus.Read && f.Entries.Count > 0) > 1)
            Attempt("the settings", log, () => settings = SettingsDigest.Digest(snapshot, SettingsHistory.Profile(captured.Digest?.ProfileId)) ?? settings);
        return settings;
    }

    /// <summary>The hardware readings in a recording's folder; null when there are none or the file can't be read.</summary>
    public static IReadOnlyList<TelemetrySample>? ReadTelemetry(string dir, Action<string> log)
    {
        List<TelemetrySample>? telemetry = null;
        var csv = Path.Combine(dir, "telemetry.csv");
        if (File.Exists(csv)) Attempt("telemetry", log, () => telemetry = TelemetryCsv.Parse(ReadShared(csv).Split('\n')));
        return telemetry;
    }

    private static (RecordingSummary Summary, List<FrameRow> Frames, RecordingAnalysis Analysis) Read(RecordingStore store, string dir, Action<string> log)
    {
        var meta = JsonSerializer.Deserialize<RecordingMeta>(ReadShared(Path.Combine(dir, "recording.json")), Json)
                   ?? throw new InvalidDataException("recording.json is empty");
        var set = PresentMonCsv.ReadAll(Path.Combine(dir, "capture.csv"));
        // the same choice of process the app makes
        var process = set.Processes.FirstOrDefault(p => p.Name == meta.Process && p.Pid == meta.Pid && p.Swap == meta.Swap)
                      ?? set.Processes.FirstOrDefault(p => p.Name == meta.Process) ?? set.Processes.FirstOrDefault()
                      ?? throw new InvalidDataException("the capture has no frames");
        var analysis = RecordingAnalyzer.Analyze(process.Frames, set.PresentModes, meta.RefreshHz > 0 ? meta.RefreshHz : 60, OptimizeMode.Balanced,
                                                 meta.RangeFrom, meta.RangeTo > 0 ? meta.RangeTo : double.PositiveInfinity);

        var telemetry = ReadTelemetry(dir, log);

        var m = meta.Machine;
        var settings = ShortSettings(meta, CapturedSettings.Read(dir, meta.Process), log);
        ChangesSummary? changes = null;
        Attempt("the previous recording", log, () =>
        {
            if (SettingsHistory.Previous(store, meta) is not { } previous) return;
            var cap = analysis.Limiter.Verdict == LimiterKind.Cap ? analysis.Limiter.CapFps : null;
            changes = SettingsHistory.Compare(store, previous, SettingsHistory.SystemFromDisk(store, previous),
                meta, SettingsHistory.SystemFor(meta, analysis.PresentModes.FirstOrDefault().Mode, cap)).ToSummary();
        });
        static string? Text(string? s) => string.IsNullOrWhiteSpace(s) || s.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) ? null : s;
        var summary = RecordingSummary.Build(new SummaryContext
        {
            Id = Path.GetFileName(dir), StartedUtc = meta.CreatedUtc, Game = Text(meta.GameName), Process = process.Name, Notes = meta.Notes,
            System = new SystemSummary(Text(m?.Gpu) ?? Text(meta.Gpu), m?.Driver, m?.VramMb, Text(m?.Cpu) ?? Text(meta.Cpu), m?.RamGb,
                                       m is { Width: int w, Height: int h } ? $"{w}x{h}" : null, m?.CurrentHz)
            {
                MaxHz = meta.RefreshHz > 0 ? (int)Math.Round(meta.RefreshHz) : null,
                Windows = m?.Windows, PowerPlan = m?.PowerPlan, GameMode = m?.GameMode, GpuScheduling = m?.GpuScheduling,
                AppVersion = m?.AppVersion, PresentMon = m?.PresentMon,
            },
            Settings = settings?.Labels is { Count: > 0 } labels ? labels : null,
            SettingsSource = settings?.SourceFile is { } file
                ? new SettingsSourceSummary(file, settings.SourceModifiedUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture), settings.Verified)
                    { DifferingFiles = settings.DifferingFiles }
                : null,
            FrameLimitFps = settings?.FrameLimitFps,
            FrameGen = set.GeneratedFramesSkipped > 0 ? true : settings?.FrameGen,
            Telemetry = telemetry,
            Changes = changes,
            TestSeconds = meta.TestSeconds,
            TestCompleted = meta.TestCompleted,
            TimerShown = meta.TimerShown,
            OverlayLevel = meta.OverlayLevel,
        }, analysis);
        return (summary, process.Frames, analysis);
    }

    private static RecordingSummary WriteFolder(RecordingStore store, string dir, Action<string> log)
    {
        var (summary, frames, analysis) = Read(store, dir, log);

        // each on its own: one that can't be written doesn't cost the others
        Attempt("summary.json", log, () => Write(Path.Combine(dir, "summary.json"), summary.ToJson()));
        Attempt("report.md", log, () => Write(Path.Combine(dir, "report.md"), Markdown(dir, summary, DefaultTuning.Table)));
        Attempt("timeline.csv", log, () => Write(Path.Combine(dir, "timeline.csv"), TimelineCsv.Build(frames, analysis)));
        return summary;
    }

    private static void WriteReadme(RecordingStore store)
    {
        var path = Path.Combine(store.Root, "README.md");
        if (!File.Exists(path) || File.ReadAllText(path) != FolderReadme.Text) Write(path, FolderReadme.Text);
    }

    private static void UpdateIndex(RecordingStore store, RecordingSummary? changed, Action<string> log)
    {
        var path = Path.Combine(store.Root, "index.json");
        List<IndexEntry>? entries = null;
        if (File.Exists(path))
        {
            try
            {
                var index = JsonSerializer.Deserialize<RecordingIndex>(ReadShared(path), Json);
                if (index is { SchemaVersion: 1, Recordings: not null } && index.Recordings.All(e => e?.Id is not null && e.StartedUtc is not null)) entries = index.Recordings;
            }
            catch (JsonException) { }
            if (entries is null) Say(log, "index.json was damaged; rebuilding it.");
        }
        bool Saved(string id) => id.Length > 0 && id == Path.GetFileName(id) && File.Exists(Path.Combine(store.Root, id, "recording.json"));
        entries ??= Rebuild(store);
        if (changed is not null) { entries.RemoveAll(e => e.Id == changed.Id); entries.Add(Entry(changed)); }
        entries = entries.Where(e => Saved(e.Id)).GroupBy(e => e.Id).Select(g => g.Last())
                         .OrderByDescending(e => e.StartedUtc, StringComparer.Ordinal).ThenByDescending(e => e.Id, StringComparer.Ordinal).ToList();
        Write(path, JsonSerializer.Serialize(new RecordingIndex(1, entries), Json));
    }

    private static List<IndexEntry> Rebuild(RecordingStore store)
    {
        var list = new List<IndexEntry>();
        foreach (var dir in Directory.EnumerateDirectories(store.Root))
        {
            var file = Path.Combine(dir, "summary.json");
            if (!File.Exists(file)) continue;
            try { if (JsonSerializer.Deserialize<RecordingSummary>(ReadShared(file), Json) is { } s) list.Add(Entry(s)); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NullReferenceException) { /* that one is left out */ }
        }
        return list;
    }

    private static IndexEntry Entry(RecordingSummary s) =>
        new(s.Id, s.Game ?? s.Process, s.StartedUtc, s.DurationSec, s.Fps.Avg, s.Fps.P1, s.Limiter.Verdict, s.Limiter.Confidence, s.Hitches.Count,
            s.TestSeconds, s.TestCompleted, s.TimerShown, s.OverlayLevel);

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    private static void Write(string path, string text) =>
        RecordingStore.WriteAtomic(path, fs => fs.Write(new UTF8Encoding(false).GetBytes(text)));

    private static void Attempt(string what, Action<string> log, Action action)
    {
        try { action(); }
        catch (Exception ex) { Say(log, $"Could not write or read {what}: {ex.Message}"); }
    }

    private static void Say(Action<string> log, string message) { try { log(message); } catch { } }
}
