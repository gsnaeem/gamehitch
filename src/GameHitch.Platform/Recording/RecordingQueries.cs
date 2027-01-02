using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Summary;

namespace GameHitch.Platform.Recording;

/// <summary>A question that can't be answered. The message is safe to show: it holds no paths.</summary>
public sealed class QueryException(string message) : Exception(message);

/// <summary>
/// The answers about recordings that the MCP server gives, as JSON text. Strictly read-only: it never writes, deletes or
/// refreshes a file.
/// Numbers come from summary.json when it is up to date, otherwise from the same code that writes it.
/// </summary>
public sealed class RecordingQueries
{
    public const int DefaultList = 20, MaxList = 100, MaxPoints = 200, DefaultStutters = 10, MaxStutters = 50;
    private const int MaxSettings = 300;
    private const long MaxTextBytes = 20 * 1024 * 1024;
    /// <summary>How much capture.csv one list call may read for recordings whose summary is missing or old.</summary>
    private const long ListParseBytes = 300 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions SummaryJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    private sealed record Second(double T, double Fps, double MaxMs, double? GpuBusyPct, double CpuBusyPct, int Stutters, bool Excluded);

    private sealed class Cached
    {
        public required string Stamp;
        public RecordingSummary? Summary;
        public List<Second>? Seconds;
        public IReadOnlyList<HitchSummary>? Longest;
    }

    private readonly ITuningTable _tuning;
    private readonly RecordingStore _store;
    private readonly Action<string> _log;
    private readonly Dictionary<string, Cached> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <param name="root">The recordings folder. It need not exist, and is not created.</param>
    public RecordingQueries(string? root = null, Action<string>? log = null, ITuningTable? tuning = null)
    {
        _tuning = tuning ?? DefaultTuning.Table;
        _store = RecordingStore.ReadOnly(root ?? Path.Combine(AppPaths.Root, "recordings"));
        _log = log ?? (_ => { });
    }

    /// <summary>How many times a capture.csv has been parsed (tests).</summary>
    public int CapturesParsed { get; private set; }

    // ---- the tools ------------------------------------------------------------------------------------------------------

    public string List(string? game = null, string? since = null, int? limit = null)
    {
        lock (_gate)
        {
            DateTime? from = null;
            if (!string.IsNullOrWhiteSpace(since))
            {
                if (!DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var d))
                    throw new QueryException("since must be a date such as 2026-01-31.");
                from = d;
            }
            var all = All();
            var matching = all.Where(m => Matches(m, game) && (from is null || m.CreatedUtc >= from)).ToList();
            int take = Math.Clamp(limit ?? DefaultList, 1, MaxList);
            long budget = ListParseBytes;
            var rows = new List<object>();
            bool skipped = false;
            foreach (var m in matching.Take(take))
            {
                RecordingSummary? s = null;
                string? problem = null;
                long size = Length(m.Id, "capture.csv");
                if (Current(m.Id) is null && size > budget)
                {
                    skipped = true;
                    problem = "Numbers not worked out yet. Ask for this recording with get_recording.";
                }
                else
                {
                    if (Current(m.Id) is null) budget -= size;
                    try { s = Summary(m.Id); }
                    catch (QueryException ex) { problem = ex.Message; }
                }
                rows.Add(new
                {
                    m.Id, Game = Game(m), StartedUtc = Utc(m.CreatedUtc), StartedLocal = Local(m.CreatedUtc),
                    DurationSec = s?.DurationSec ?? Math.Round(m.DurationSec, 1),
                    RecordingType = TimedTestRules.TypeLabel(m.TestSeconds, m.TestCompleted),
                    m.TestSeconds, m.TestCompleted, m.TimerShown, m.OverlayLevel,
                    AvgFps = s?.Fps.Avg, P1LowFps = s?.Fps.P1, StuttersPerMin = s?.Hitches.PerMin,
                    Limiter = s?.Limiter.Verdict, LimiterConfidence = s?.Limiter.Confidence,
                    Note = Note(m), Problem = problem,
                });
            }
            var notes = new List<string>();
            if (all.Count == 0) notes.Add("There are no saved recordings.");
            else if (matching.Count == 0) notes.Add("No recording matches. Leave out game and since to see them all.");
            if (matching.Count > rows.Count) notes.Add($"{matching.Count - rows.Count} older recording(s) not shown. Raise limit (at most {MaxList}) or filter.");
            if (skipped) notes.Add("Some large recordings have no saved summary yet.");
            int other = Unlisted(all);
            if (other > 0) notes.Add($"{other} folder(s) are left out: still being recorded, not finished, or damaged.");
            return Out(new { Total = all.Count, Matching = matching.Count, Recordings = rows, Notes = notes });
        }
    }

    public string Get(string id, string? game = null)
    {
        lock (_gate)
        {
            var m = Find(id, game);
            var summary = JsonNode.Parse(Summary(m.Id).ToJson());
            return Out(new { Recording = summary });
        }
    }

    public string Compare(string before, string after, string? game = null)
    {
        lock (_gate)
        {
            var b = Find(after, game);
            RecordingMeta a;
            if (string.Equals(before, "previous", StringComparison.OrdinalIgnoreCase))
            {
                var all = All();
                var match = TimedTestRules.FindPreviousCompletedSameLength(b.ToTimedTestRecord(), all.Select(x => x.ToTimedTestRecord()));
                a = (match is not null ? all.FirstOrDefault(x => x.Id == match.Id) : null)
                    ?? SettingsHistory.Previous(_store, b)
                    ?? throw new QueryException("There is no earlier recording of the same game.");
            }
            else a = Find(before, game);
            if (a.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase)) throw new QueryException("before and after are the same recording.");
            var sa = Summary(a.Id); var sb = Summary(b.Id);

            static SystemSettings System(RecordingMeta m, RecordingSummary s) =>
                SettingsHistory.SystemFor(m, s.Presentation.Modes.FirstOrDefault()?.Mode, s.Presentation.Cap.Fps);
            ChangeReport report;
            try { report = SettingsHistory.Compare(_store, a, System(a, sa), b, System(b, sb)); }
            catch (Exception ex) { _log(ex.Message); throw new QueryException("The settings of these two recordings could not be compared."); }
            var c = report.Comparison;

            static object Delta(double x, double y) => new { Change = Math.Round(y - x, 1), Percent = x > 0 ? Math.Round((y - x) / x * 100, 1) : (double?)null };
            return Out(new
            {
                Before = Side(a, sa), After = Side(b, sb),
                Differences = new
                {
                    AvgFps = Delta(sa.Fps.Avg, sb.Fps.Avg), P1LowFps = Delta(sa.Fps.P1, sb.Fps.P1), P01LowFps = Delta(sa.Fps.P01, sb.Fps.P01),
                    StuttersPerMin = Delta(sa.Hitches.PerMin, sb.Hitches.PerMin),
                    Limiter = sa.Limiter.Verdict == sb.Limiter.Verdict ? $"{sb.Limiter.Verdict} in both" : $"{sa.Limiter.Verdict} before, {sb.Limiter.Verdict} after",
                },
                SettingsResult = c.Headline, SettingsFoundUsing = report.HowFound,
                SettingChanges = c.Changes.Take(MaxSettings).Select(x => new
                {
                    Group = x.Group.ToString(), Name = Clip(x.Name), Before = Clip(x.Before) ?? "not there", After = Clip(x.After) ?? "not there",
                    AsWritten = x.IsRaw ? true : (bool?)null,
                }).ToList(),
                PcChanges = c.SystemChanges.Select(x => new { x.Name, Before = Clip(x.Before), After = Clip(x.After) }).ToList(),
                Notices = c.Notices,
                Caveats = Caveats(a, sa, b, sb, c),
            });
        }
    }

    /// <summary>Which installed game a recording is of.</summary>
    public (string GameId, string Name) GameOf(string id, string? game = null)
    {
        lock (_gate)
        {
            var m = Find(id, game);
            return m.GameId.Length > 0 ? (m.GameId, Game(m))
                : throw new QueryException("That recording isn't linked to an installed game, so no change can be suggested for it.");
        }
    }

    public string Settings(string id, string? game = null)
    {
        lock (_gate)
        {
            var m = Find(id, game);
            var captured = CapturedSettings.Read(Folder(m.Id), m.Process);
            SettingsSnapshotView view;
            try { view = View(m, captured); }
            catch (Exception ex) { _log(ex.Message); throw new QueryException("The settings of this recording could not be read."); }
            var files = captured?.Primary?.Files.Take(20).Select(f => new
            {
                File = Clip(f.Label, 200), Status = f.Status.ToString(), ModifiedUtc = f.ModifiedUtc is { } t ? Utc(t) : null, SettingsStored = f.Entries.Count,
            }).ToList();
            var limit = Limit(m.Id, captured);
            return Out(new
            {
                m.Id, Game = Game(m), StartedUtc = Utc(m.CreatedUtc),
                RecordingType = TimedTestRules.TypeLabel(m.TestSeconds, m.TestCompleted),
                m.TestSeconds, m.TestCompleted, m.TimerShown, m.OverlayLevel,
                view.Settings, view.SourceFile, view.SourceModifiedUtc, view.NamesVerified,
                FoundUsing = captured?.Primary is { Files.Count: > 0 } p ? SettingsHistory.How(p.Method) : null,
                view.DifferingFiles, Files = files, Changeable = Changeable(captured?.Primary),
                Limit = limit is var (summary, report) ? new
                {
                    summary.Limiter.Verdict, summary.Limiter.Confidence, report.Why,
                    Evidence = report.Evidence.Select(x => $"{x.Label}: {x.Value}").ToList(), report.Advice,
                    WouldEase = report.Easing.Count == 0 ? null : report.Easing.Select(x => new { Name = Clip(x.Entry.Name), Current = Clip(x.Current), Try = Clip(x.Next) }).ToList(),
                } : null,
                SettingTags = limit?.Report.Known is { Count: > 0 } known ? known.Take(MaxSettings).Select(x => new
                {
                    Name = Clip(x.Entry.Name), Current = Clip(x.Current), Affects = AffectsNames(x.Entry.Affects),
                    Cost = x.Entry.Cost.ToString().ToLowerInvariant(), VisualCost = x.Entry.VisualCost.ToString().ToLowerInvariant(),
                    Source = Clip(x.Entry.Source, 200), x.EasesLimit,
                }).ToList() : null,
                PlayerNote = Note(m),
                Notes = view.Settings is null
                    ? new[] { "No graphics settings were captured for this recording. That does not mean they were at their defaults. Ask the player." }
                    : new[] { "Read from the game's file when recording started. A game that only saves on exit may have run with other values.",
                              "Values marked (raw) are the file's own numbers; their in-game names are not known." },
            });
        }
    }

    /// <summary>The captured settings a change could be suggested for: in the table and in a file on disk. Whether one can
    /// really be written is decided when it is suggested, and again when the player applies it.</summary>
    private object? Changeable(GameSettingsSnapshot? snapshot)
    {
        var list = (snapshot?.Files ?? new()).Where(f => f.Status == SettingsFileStatus.Read && f.Format != SettingsFormat.UnityPrefs)
            .SelectMany(f => f.Entries.Select(e => (File: f, Entry: e, Known: _tuning.Find(f.Engine, e.Section, e.Key))))
            .Where(x => x.Known is not null).Take(MaxSettings)
            .Select(x => new
            {
                Name = Clip(x.Known!.Name), Section = Clip(x.Entry.Section, 200), Key = Clip(x.Entry.Key, 200), File = Clip(x.File.Label, 600),
                Value = Clip(x.Entry.Value, 200),
                Allowed = x.Known.Values.Count > 0 ? string.Join(", ", x.Known.Values.Select(v => $"{v.Raw} = {v.Label}"))
                    : x.Known is { Min: double min, Max: double max } ? string.Create(CultureInfo.InvariantCulture, $"a number from {min} to {max}") : null,
            })
            .Where(x => x.Allowed is not null).ToList();
        return list.Count > 0 ? list : null;
    }

    /// <summary>The verdict, the numbers behind it and what the table knows. Null when the capture can't be analysed: the
    /// settings themselves can still be read.</summary>
    private (RecordingSummary Summary, LimitReport Report)? Limit(string id, CapturedSettings? captured)
    {
        try
        {
            var s = Summary(id);
            static T Of<T>(string name, T fallback) where T : struct, Enum => Enum.TryParse<T>(name, true, out var v) ? v : fallback;
            var l = s.Limiter;
            var result = new LimiterResult(Of(l.Verdict, LimiterKind.Unknown), Of(l.Confidence, Confidence.Low), l.GpuBusyPct / 100, l.GpuWaitPct / 100,
                l.CpuBusyPct / 100, new(l.Shares.Gpu / 100, l.Shares.Cpu / 100, l.Shares.Capped / 100, l.Shares.Unclear / 100),
                s.Presentation.Vsync, s.Presentation.Cap.Fps) { RefreshHz = s.System.MaxHz ?? s.System.Hz ?? 0 };
            return (s, LimitReport.Assess(result, s.Telemetry, captured?.Primary, _tuning));
        }
        catch (QueryException) { return null; }
        catch (Exception ex) { _log($"Recording {id}: {ex.Message}"); return null; }
    }

    private static string[] AffectsNames(Affects affects) => Enum.GetValues<Affects>()
        .Where(a => a != Affects.None && affects.HasFlag(a))
        .Select(a => a switch { Affects.Graphics => "graphics card", Affects.Processor => "processor", _ => "video memory" }).ToArray();

    public string Timeline(string id, double? fromSec = null, double? toSec = null, string? game = null)
    {
        lock (_gate)
        {
            if (fromSec is { } f0 && !double.IsFinite(f0) || toSec is { } t0 && !double.IsFinite(t0)) throw new QueryException("fromSec and toSec must be numbers.");
            var m = Find(id, game);
            var all = Seconds(m.Id);
            double first = Math.Max(0, fromSec ?? 0), last = toSec ?? double.MaxValue;
            var rows = all.Where(r => r.T + 1 > first && r.T <= last).ToList();
            if (rows.Count == 0) throw new QueryException($"No frames in that range. This recording runs from 0 to {(all.Count > 0 ? all[^1].T + 1 : 0):0} seconds.");
            double start = rows[0].T, span = rows[^1].T - start + 1;
            int width = Math.Max(1, (int)Math.Ceiling(span / MaxPoints));

            var telemetry = Telemetry(m.Id);
            var points = rows.GroupBy(r => (int)((r.T - start) / width)).Select(g =>
            {
                double t = start + g.Key * width;
                var hw = telemetry.Where(x => x.T >= t && x.T < t + width).ToList();
                double? Mean(Func<TelemetrySample, double?> get) => hw.Select(get).OfType<double>().ToList() is { Count: > 0 } v ? Math.Round(v.Average(), 1) : null;
                var gpu = g.Select(r => r.GpuBusyPct).OfType<double>().ToList();
                int excluded = g.Count(r => r.Excluded);
                return new
                {
                    T = t, Fps = Math.Round(g.Average(r => r.Fps), 1), WorstFrameMs = g.Max(r => r.MaxMs),
                    GpuBusyPct = gpu.Count > 0 ? Math.Round(gpu.Average()) : (double?)null, CpuBusyPct = Math.Round(g.Average(r => r.CpuBusyPct)),
                    Stutters = g.Sum(r => r.Stutters), ExcludedSec = excluded > 0 ? excluded : (int?)null,
                    GpuUsePct = Mean(x => x.GpuUtilPct), GpuTempC = Mean(x => x.GpuTempC), GpuPowerW = Mean(x => x.GpuPowerW),
                    VramUsedMb = Mean(x => x.VramUsedMb), CpuUsePct = Mean(x => x.CpuPct), BusiestCorePct = Mean(x => x.BusiestCorePct),
                };
            }).ToList();
            return Out(new
            {
                m.Id,
                RecordingType = TimedTestRules.TypeLabel(m.TestSeconds, m.TestCompleted),
                m.TestSeconds, m.TestCompleted,
                FromSec = start, ToSec = start + span, SecondsPerPoint = width, Points = points,
                Notes = new[]
                {
                    "t is seconds from the start of the recording. Hardware readings can be off by about a second.",
                    "excludedSec: seconds left out of the recording's headline numbers (startup, loading, focus loss or trimmed).",
                },
            });
        }
    }

    public string Stutters(string id, int? limit = null, string? game = null)
    {
        lock (_gate)
        {
            var m = Find(id, game);
            var s = Summary(m.Id);
            int want = Math.Clamp(limit ?? DefaultStutters, 1, MaxStutters);
            var list = s.Hitches.Top10;
            // summary.json holds at most 10 (fewer when it had to be kept small)
            if (list.Count < Math.Min(want, s.Hitches.Count)) list = Parsed(m.Id).Longest!;
            return Out(new
            {
                m.Id, Game = Game(m),
                RecordingType = TimedTestRules.TypeLabel(m.TestSeconds, m.TestCompleted),
                m.TestSeconds, m.TestCompleted,
                Total = s.Hitches.Count, s.Hitches.PerMin, s.Hitches.MsLost,
                Stutters = list.Take(want).Select(h => new
                {
                    AtSec = h.T, At = $"{(int)h.T / 60}:{(int)h.T % 60:00}", h.Ms, h.CpuMs, h.GpuMs, Measured = Clip(h.Label),
                }).ToList(),
                Notes = new[] { "Longest first. 'measured' says what was seen during the frame, not why it happened." },
            });
        }
    }

    // ---- recordings -----------------------------------------------------------------------------------------------------

    /// <summary>A recording id is the name of a folder directly inside the recordings folder, never a path.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 100 } && !id.Contains("..", StringComparison.Ordinal) && id[0] is not ('.' or ' ') && id[^1] is not ('.' or ' ')
        && id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' or '(' or ')');

    private List<RecordingMeta> All()
    {
        try { return _store.List().Where(m => IsValidId(m.Id)).ToList(); }
        catch (Exception ex) { _log(ex.Message); throw new QueryException("The recordings folder could not be read."); }
    }

    private int Unlisted(List<RecordingMeta> listed)
    {
        try
        {
            if (!Directory.Exists(_store.Root)) return 0;
            var known = listed.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Directory.EnumerateDirectories(_store.Root).Count(d => !known.Contains(Path.GetFileName(d))
                && (File.Exists(Path.Combine(d, "capture.csv")) || File.Exists(Path.Combine(d, "recording.pending")) || File.Exists(Path.Combine(d, "recording.json"))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private RecordingMeta Find(string? id, string? game)
    {
        var all = All();
        if (string.Equals(id, "latest", StringComparison.OrdinalIgnoreCase))
            return all.FirstOrDefault(m => Matches(m, game))
                   ?? throw new QueryException(all.Count == 0 ? "There are no saved recordings." : "No recording matches that game. Use list_recordings to see the names.");
        if (!IsValidId(id)) throw new QueryException("That is not a recording id. Use an id from list_recordings, or \"latest\".");
        if (all.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } found) return found;
        throw new QueryException(Directory.Exists(Folder(id!))
            ? "That recording is still being recorded, was not finished, or is damaged. Opening GameHitch may repair it."
            : "No recording has that id. Use list_recordings.");
    }

    private static bool Matches(RecordingMeta m, string? game) =>
        string.IsNullOrWhiteSpace(game) || m.GameName.Contains(game.Trim(), StringComparison.OrdinalIgnoreCase)
        || m.Process.Contains(game.Trim(), StringComparison.OrdinalIgnoreCase);

    private string Folder(string id) => Path.Combine(_store.Root, id);

    private long Length(string id, string file)
    {
        var f = new FileInfo(Path.Combine(Folder(id), file));
        return f.Exists ? f.Length : 0;
    }

    private Cached Entry(string id)
    {
        var stamp = string.Join('|', new[] { "recording.json", "capture.csv", "settings.json", "summary.json", "timeline.csv" }.Select(n =>
        {
            var f = new FileInfo(Path.Combine(Folder(id), n));
            return f.Exists ? $"{f.LastWriteTimeUtc.Ticks},{f.Length}" : "";
        }));
        if (!_cache.TryGetValue(id, out var c) || c.Stamp != stamp) _cache[id] = c = new Cached { Stamp = stamp };
        return c;
    }

    /// <summary>A derived file is up to date when nothing it is made from was written after it.</summary>
    private bool UpToDate(string id, string derived)
    {
        var made = new FileInfo(Path.Combine(Folder(id), derived));
        if (!made.Exists || made.Length > MaxTextBytes) return false;
        return new[] { "recording.json", "capture.csv", "settings.json" }
            .Select(n => new FileInfo(Path.Combine(Folder(id), n))).All(f => !f.Exists || f.LastWriteTimeUtc <= made.LastWriteTimeUtc);
    }

    /// <summary>The summary without parsing the capture: from memory or an up-to-date summary.json. Null when neither has it.</summary>
    private RecordingSummary? Current(string id)
    {
        var c = Entry(id);
        if (c.Summary is not null) return c.Summary;
        try
        {
            if (!UpToDate(id, "summary.json")) return null;
            var s = JsonSerializer.Deserialize<RecordingSummary>(ReadShared(Path.Combine(Folder(id), "summary.json")), SummaryJson);
            bool whole = s is { SchemaVersion: RecordingSummary.CurrentSchema, AnalysisVersion: >= RecordingSummary.CurrentAnalysis, Fps: not null, FrameMs: not null, Limiter.Verdict: not null,
                                Hitches.Top10: not null, Presentation.Modes: not null, Presentation.Cap: not null, Excluded: not null, Missing: not null }
                         && s.Id == id;
            return whole ? c.Summary = s : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    private RecordingSummary Summary(string id) => Current(id) ?? Parsed(id).Summary!;

    /// <summary>Reads the capture and analyses it, once per version of the files. Only the small results are kept.</summary>
    private Cached Parsed(string id)
    {
        var c = Entry(id);
        if (c.Longest is not null) return c;
        try
        {
            var (summary, frames, analysis) = RecordingFiles.Analyze(_store, id, _log);
            CapturesParsed++;
            c.Summary ??= summary;
            c.Seconds = ParseTimeline(TimelineCsv.Build(frames, analysis));
            c.Longest = analysis.Hitches.All.OrderByDescending(h => h.Ms).ThenBy(h => h.T).Take(MaxStutters)
                .Select(h => new HitchSummary(Math.Round(h.T, 1), Math.Round(h.Ms, 1), Math.Round(h.CpuMs, 1), Math.Round(h.GpuMs, 1), h.Cause)).ToList();
            return c;
        }
        catch (Exception ex)
        {
            _log($"Recording {id}: {ex.Message}");
            throw new QueryException("The frames of this recording could not be read. The file may be damaged, too short, or still being written.");
        }
    }

    private List<Second> Seconds(string id)
    {
        var c = Entry(id);
        if (c.Seconds is not null) return c.Seconds;
        try
        {
            if (UpToDate(id, "timeline.csv") && ParseTimeline(ReadShared(Path.Combine(Folder(id), "timeline.csv"))) is { Count: > 0 } rows) return c.Seconds = rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log(ex.Message); }
        return Parsed(id).Seconds!;
    }

    /// <summary>Empty when the text is not a whole timeline.csv.</summary>
    private static List<Second> ParseTimeline(string text)
    {
        var list = new List<Second>();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || lines[0].TrimEnd('\r') != TimelineCsv.Header) return list;
        var inv = CultureInfo.InvariantCulture;
        double N(string s) => double.TryParse(s, NumberStyles.Float, inv, out var v) && double.IsFinite(v) ? v : double.NaN;
        foreach (var line in lines.Skip(1))
        {
            var f = line.TrimEnd('\r').Split(',');
            if (f.Length != 9) return new();
            double t = N(f[0]), fps = N(f[1]), max = N(f[3]), gpu = N(f[4]), cpu = N(f[6]), hitches = N(f[7]);
            if (!double.IsFinite(t + fps + max + cpu + hitches)) return new();
            list.Add(new Second(t, fps, max, double.IsFinite(gpu) ? gpu : null, cpu, (int)hitches, f[8] == "1"));
        }
        return list;
    }

    private List<TelemetrySample> Telemetry(string id)
    {
        try
        {
            var path = Path.Combine(Folder(id), "telemetry.csv");
            return File.Exists(path) && new FileInfo(path).Length <= MaxTextBytes ? TelemetryCsv.Parse(ReadShared(path).Split('\n')) : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(); }
    }

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    // ---- shaping ----------------------------------------------------------------------------------------------------------

    private sealed record SettingsSnapshotView(Dictionary<string, string>? Settings, string? SourceFile, string? SourceModifiedUtc,
                                               bool? NamesVerified, IReadOnlyList<DifferingFile>? DifferingFiles);

    private SettingsSnapshotView View(RecordingMeta m, CapturedSettings? captured)
    {
        var s = RecordingFiles.ShortSettings(m, captured, _log);
        if (s?.Labels is not { Count: > 0 } labels) return new(null, null, null, null, null);
        var values = new Dictionary<string, string>();
        foreach (var (k, v) in labels.Take(MaxSettings)) values[Clip(k)!] = Clip(v) ?? "";
        return new(values, Clip(s.SourceFile, 200), s.SourceModifiedUtc is { } t ? Utc(t) : null, s.Verified,
                   s.DifferingFiles?.Take(20).Select(d => d with { File = Clip(d.File, 200)! }).ToList());
    }

    private static object Side(RecordingMeta m, RecordingSummary s)
    {
        var t = s.Telemetry;
        return new
        {
            m.Id, Game = Game(m), s.StartedUtc, s.DurationSec,
            RecordingType = TimedTestRules.TypeLabel(m.TestSeconds, m.TestCompleted),
            m.TestSeconds, m.TestCompleted, m.TimerShown, m.OverlayLevel,
            AnalysedSec = Math.Round(s.AnalysedRange.To - s.AnalysedRange.From - s.Excluded.Sum(x => x.To - x.From), 1),
            AvgFps = s.Fps.Avg, P1LowFps = s.Fps.P1, P01LowFps = s.Fps.P01, Stutters = s.Hitches.Count, StuttersPerMin = s.Hitches.PerMin,
            Limiter = s.Limiter.Verdict, LimiterConfidence = s.Limiter.Confidence, CappedAtFps = s.Presentation.Cap.Fps,
            s.System.Resolution,
            Hardware = t is null ? null : new
            {
                GpuUsePctAvg = t.GpuUtilPct?.Avg, GpuTempCMax = t.GpuTempC?.Max, GpuPowerWAvg = t.GpuPowerW?.Avg,
                VramUsedMbMax = t.VramUsedMb?.Max, t.VramTotalMb, CpuUsePctAvg = t.CpuPct?.Avg, BusiestCorePctAvg = t.BusiestCorePct?.Avg,
                RamUsedGbMax = t.RamUsedGb?.Max,
            },
            Note = Note(m),
        };
    }

    private static List<string> Caveats(RecordingMeta a, RecordingSummary sa, RecordingMeta b, RecordingSummary sb, SettingsComparison c)
    {
        var list = new List<string>();
        if (c.Outcome == ComparisonOutcome.DifferentGames) list.Add("These are different games, so the difference says nothing about a settings change.");
        if (a.CreatedUtc > b.CreatedUtc) list.Add("'before' was recorded after 'after'. Check the order.");
        double x = sa.DurationSec, y = sb.DurationSec;
        var recA = a.ToTimedTestRecord(); var recB = b.ToTimedTestRecord();
        list.AddRange(TimedTestRules.CompareCaveats(recA, recB));
        if (!TimedTestRules.HasDifferentTestLengths(recA, recB) && Math.Abs(x - y) > 0.25 * Math.Max(x, y))
            list.Add($"The recordings differ in length ({x:0} s and {y:0} s), so they may not cover the same play.");
        if (Math.Min(x, y) < 60) list.Add("A recording is shorter than a minute, so its numbers, the 1% low most of all, can easily be chance.");
        if (sa.System.Resolution is { } r1 && sb.System.Resolution is { } r2 && r1 != r2) list.Add($"The display resolution differs ({r1} and {r2}).");
        if (sa.Limiter.Verdict == "cap" || sb.Limiter.Verdict == "cap")
            list.Add("A run was held by a frame limit or V-Sync, so its average FPS does not show what the PC can do.");
        if (sa.Presentation.FrameGen != sb.Presentation.FrameGen) list.Add("Frame generation was on, off or unknown differently in the two runs.");
        if (c.Outcome is ComparisonOutcome.NothingReadable or ComparisonOutcome.FormatsDiffer)
            list.Add("The game's settings could not be compared. Ask the player what they changed.");
        else if (c.Outcome == ComparisonOutcome.NoSavedChange)
            list.Add("No settings change was found. That does not prove nothing changed; ask the player.");
        else if (c.Outcome == ComparisonOutcome.SavedLater)
            list.Add("The listed settings were saved late, so they may not have applied to the second run.");
        int changes = c.Changes.Count + c.SystemChanges.Count(s => s.Name is not ("Frame cap" or "Present mode"));
        if (changes > 1) list.Add($"{changes} things changed at once, so the difference can't be credited to any single one.");
        list.Add("One run each: differences of a few percent are normal between identical runs, and either run may include menus or another scene.");
        return list;
    }

    private static string Game(RecordingMeta m) => Clip(m.GameName.Length > 0 ? m.GameName : m.Process) ?? "";
    private static string? Note(RecordingMeta m) => string.IsNullOrWhiteSpace(m.Notes) ? null : Clip(m.Notes.ReplaceLineEndings(" ").Trim(), 500);
    private static string Utc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    private static string Local(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string? Clip(string? text, int max = 80)
    {
        if (text is null) return null;
        var clean = new string(text.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());
        if (clean.Length <= max) return clean;
        return clean[..(char.IsHighSurrogate(clean[max - 2]) ? max - 2 : max - 1)] + "…";
    }

    private static string Out(object o) => JsonSerializer.Serialize(o, Json);
}
