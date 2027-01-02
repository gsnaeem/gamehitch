using System.Text.Json;
using GameHitch.Core;
using GameHitch.Platform.Config;
using GameHitch.Platform.Sys;

namespace GameHitch.Platform.Recording;

public sealed class ProcessInfo
{
    public string Name { get; set; } = "";
    public int Pid { get; set; }
    public string Swap { get; set; } = "";
    public int Frames { get; set; }
    public double DurationSec { get; set; }
}

/// <summary>Everything about a recording except the frames themselves (those stay in capture.csv).</summary>
public sealed class RecordingMeta
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string Title { get; set; } = "";
    public string GameId { get; set; } = "";
    public string GameName { get; set; } = "";
    public string Process { get; set; } = "";
    public int Pid { get; set; }
    public string Swap { get; set; } = "";
    public double DurationSec { get; set; }
    public int Frames { get; set; }
    /// <summary>Headline numbers for the list view (whole recording, first 3 s skipped).</summary>
    public double AvgFps { get; set; }
    public double P1Fps { get; set; }
    public double RefreshHz { get; set; }
    public string Gpu { get; set; } = "";
    public string Cpu { get; set; } = "";
    /// <summary>Free text: the in-game settings used (the user's own description).</summary>
    public string Notes { get; set; } = "";
    /// <summary>Selected analysis range in seconds; 0/0 = whole recording.</summary>
    public double RangeFrom { get; set; }
    public double RangeTo { get; set; }
    public List<ProcessInfo> Processes { get; set; } = new();
    /// <summary>Only in recordings made by earlier versions; newer ones keep settings.json beside this file.</summary>
    public SettingsSnapshot? Settings { get; set; }
    /// <summary>The PC when the recording was saved; null for older and recovered recordings.</summary>
    public MachineInfo? Machine { get; set; }
    /// <summary>Planned timed test length in seconds (30, 60 or 120); null for a manual recording.</summary>
    public int? TestSeconds { get; set; }
    /// <summary>For a timed test: true when it ran to completion, false when stopped early or interrupted; null for manual.</summary>
    public bool? TestCompleted { get; set; }
    /// <summary>Whether the on-screen timer was shown during the recording; null for older recordings.</summary>
    public bool? TimerShown { get; set; }
    /// <summary>The live overlay over the game: "off", "simple" or "full"; null for older recordings.</summary>
    public string? OverlayLevel { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Title) ? $"{(GameName.Length > 0 ? GameName : Process)} · {CreatedUtc.ToLocalTime():MMM d, HH:mm}" : Title;
    public TimedTestRecord ToTimedTestRecord() => new(Id, CreatedUtc, GameId, Process, DurationSec, TestSeconds, TestCompleted,
                                                       OverlayLevels.OfRecording(OverlayLevel, TimerShown));
}

public sealed class RecordingStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public string Root { get; }

    public RecordingStore(string? root = null) => Root = Directory.CreateDirectory(root ?? AppPaths.Recordings).FullName;

    private RecordingStore(string root, bool readOnly) => Root = Path.GetFullPath(root);

    /// <summary>For readers such as the MCP server: opening it creates no folder. Use only <see cref="List"/> and <see cref="Root"/>:
    /// <see cref="Dir"/> and <see cref="CsvPath"/> create folders.</summary>
    public static RecordingStore ReadOnly(string root) => new(root, readOnly: true);

    public static string NewId() => DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");

    public string Dir(string id) => Directory.CreateDirectory(Path.Combine(Root, id)).FullName;
    public string CsvPath(string id) => Path.Combine(Dir(id), "capture.csv");
    private string MetaPath(string id) => Path.Combine(Dir(id), "recording.json");
    public string MarkerPath(string id) => Path.Combine(Root, id, "recording.pending");

    /// <summary>Written atomically (temp file, then replace): a crash leaves the old recording.json or the new one, never half.</summary>
    public void Save(RecordingMeta m)
    {
        WriteAtomic(MetaPath(m.Id), fs => JsonSerializer.Serialize(fs, m, Json));
        // a trim, note or app change: bring the derived files up to date (the first ones are queued by whoever saved it)
        if (File.Exists(Path.Combine(Root, m.Id, "summary.json"))) RecordingFiles.Queue(this, m.Id, x => Log?.Invoke(x));
    }

    /// <summary>Where failures in the derived files are reported.</summary>
    public Action<string>? Log { get; set; }

    internal static void WriteAtomic(string path, Action<FileStream> write)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            write(fs);
            fs.Flush(flushToDisk: true);
        }
        for (int attempt = 1; ; attempt++)
        {
            try { File.Move(tmp, path, overwrite: true); return; }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(50); }   // someone is reading it
        }
    }

    /// <summary>
    /// Marks a recording as started. The returned handle is held while recording: Windows releases it if the app dies, which is
    /// how recovery tells an unfinished recording from one in progress. Close it, then call <see cref="DeleteMarker"/> once saved.
    /// </summary>
    public FileStream WriteMarker(string id, DateTime createdUtc, int? testSeconds = null, bool? timerShown = null, string? overlayLevel = null)
    {
        Dir(id);
        var fs = new FileStream(MarkerPath(id), FileMode.Create, FileAccess.Write, FileShare.Read);
        try
        {
            var marker = new RecordingMeta
            {
                Id = id, CreatedUtc = createdUtc, TestSeconds = testSeconds,
                TestCompleted = testSeconds is null ? null : false, TimerShown = timerShown, OverlayLevel = overlayLevel,
            };
            JsonSerializer.Serialize(fs, marker, Json);
            fs.Flush(flushToDisk: true);
        }
        catch { fs.Dispose(); throw; }
        return fs;
    }

    public void DeleteMarker(string id) { try { File.Delete(MarkerPath(id)); } catch { /* recovery removes it next time */ } }

    public List<RecordingMeta> List()
    {
        var list = new List<RecordingMeta>();
        if (!Directory.Exists(Root)) return list;
        foreach (var d in Directory.EnumerateDirectories(Root))
        {
            var f = Path.Combine(d, "recording.json");
            if (!File.Exists(f)) continue;
            try { var m = JsonSerializer.Deserialize<RecordingMeta>(File.ReadAllText(f), Json); if (m is not null && File.Exists(Path.Combine(d, "capture.csv"))) { m.Id = Path.GetFileName(d); list.Add(m); } }   // the folder is the id: a copy keeps the old one inside
            catch { /* skip a corrupt entry rather than failing the whole list */ }
        }
        return list.OrderByDescending(m => m.CreatedUtc).ToList();
    }

    public void Delete(string id)
    {
        var d = Path.Combine(Root, id);
        if (!Directory.Exists(d) || !Path.GetFullPath(d).StartsWith(Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase)) return;
        lock (RecordingFiles.Gate) Directory.Delete(d, true);
        Log?.Invoke($"Deleted recording {id}.");
        RecordingFiles.Forget(this, x => Log?.Invoke(x));
    }
}

/// <summary>Chooses which process in an all-process capture is "the game".</summary>
public static class ProcessPicker
{
    public static ProcessCapture Pick(CaptureSet set, IReadOnlyList<GameRecord> library, out GameRecord? game)
    {
        var top = set.Processes[0];
        var known = set.Processes
            .Select(p => (cap: p, game: library.FirstOrDefault(g => g.ExeNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase))))
            .Where(x => x.game is not null && x.cap.Frames.Count >= 0.15 * top.Frames.Count)
            .OrderByDescending(x => x.cap.Frames.Count).FirstOrDefault();
        if (known.cap is not null) { game = known.game; return known.cap; }
        game = null;
        return top;
    }
}
