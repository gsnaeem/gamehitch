using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Summary;

namespace GameHitch.Core.Solver;

/// <summary>What calibration needs to know about one timed test.</summary>
public sealed record CalibrationRun
{
    public required TimedTestRecord Test { get; init; }
    public required FrameFigures Frames { get; init; }
    public required LimiterKind Limiter { get; init; }
    /// <summary>Share of the run held by a frame limit, 0..1.</summary>
    public double CappedShare { get; init; }
    /// <summary>CapturedSettings.Primary.</summary>
    public GameSettingsSnapshot? Settings { get; init; }
    /// <summary>CapturedSettings.Later.</summary>
    public GameSettingsSnapshot? LaterSettings { get; init; }
    public string? Gpu { get; init; }
    public string? Cpu { get; init; }
    public string? Driver { get; init; }
    public string? Resolution { get; init; }

    public static CalibrationRun From(TimedTestRecord test, RecordingSummary s, GameSettingsSnapshot? settings, GameSettingsSnapshot? later) => new()
    {
        Test = test, Frames = FrameFigures.From(s), Settings = settings, LaterSettings = later,
        Limiter = Enum.TryParse<LimiterKind>(s.Limiter.Verdict, ignoreCase: true, out var kind) ? kind : LimiterKind.Unknown,
        CappedShare = s.Limiter.Shares.Capped / 100,
        Gpu = s.System.Gpu, Cpu = s.System.Cpu, Driver = s.System.Driver, Resolution = s.System.Resolution,
    };
}

/// <summary>One saving measured from one pair of timed tests.</summary>
/// <param name="Steps">How far apart the two values are: values of a choice, or tens of percentage points.</param>
/// <param name="HigherId">The recording with the costlier value.</param>
public sealed record CalibrationMeasurement(
    string Engine, string Section, string Key, CostPart Part, double StepSaving, double Steps, string HigherRaw, string LowerRaw,
    string HigherId, string LowerId, DateTime MeasuredUtc, string? Gpu, string? Cpu);

/// <summary>
/// What has been measured for one game on this PC. Stored as JSON (camelCase, <see cref="CurrentSchema"/>) in one file per game:
/// <code>
/// { "schemaVersion": 1, "gameKey": "steam:1172470", "measurements": [ { "engine": "unreal", "section": "ScalabilityGroups",
///   "key": "sg.ShadowQuality", "part": "graphics", "stepSaving": 0.11, "steps": 3, "higherRaw": "3", "lowerRaw": "0",
///   "higherId": "20270101-180000-000", "lowerId": "20270101-181500-000", "measuredUtc": "2027-01-01T18:16:00Z",
///   "gpu": "...", "cpu": "..." } ] }
/// </code>
/// </summary>
public sealed record CalibrationFile(int SchemaVersion, string GameKey, IReadOnlyList<CalibrationMeasurement> Measurements)
{
    public const int CurrentSchema = 1, MaxMeasurements = 200;

    public static CalibrationFile Empty(string gameKey) => new(CurrentSchema, gameKey, Array.Empty<CalibrationMeasurement>());

    /// <summary>The key a game is stored under: its id, or its process name when it is not in the library.</summary>
    public static string KeyFor(string gameId, string process) =>
        gameId.Length > 0 ? gameId : "process:" + process.ToLowerInvariant();

    /// <summary>
    /// Takes the result of <see cref="Calibration.Measure"/> over <paramref name="runs"/>. What was stored for a pair of
    /// those runs is replaced, and dropped if the pair no longer counts (say the game saved other settings on exit).
    /// </summary>
    public CalibrationFile With(IReadOnlyList<CalibrationRun> runs, IReadOnlyList<CalibrationMeasurement> measured)
    {
        var ids = runs.Select(r => r.Test.Id).ToHashSet(StringComparer.Ordinal);
        var kept = Measurements.Where(m => !(ids.Contains(m.HigherId) && ids.Contains(m.LowerId)));
        return this with
        {
            Measurements = kept.Concat(measured).OrderByDescending(m => m.MeasuredUtc)
                .ThenBy(m => m.Key, StringComparer.Ordinal).Take(MaxMeasurements).ToList(),
        };
    }

    /// <summary>One saving per setting and part, the median of the pairs measured on this graphics card and processor.</summary>
    public IReadOnlyList<MeasuredSaving> Savings(string? gpu, string? cpu) => Measurements
        .Where(m => m.Gpu == gpu && m.Cpu == cpu && m.StepSaving is >= 0 and < 1)
        .GroupBy(m => (m.Engine, Section: m.Section.ToLowerInvariant(), Key: m.Key.ToLowerInvariant(), m.Part))
        .Select(g =>
        {
            var v = g.Select(m => m.StepSaving).OrderBy(x => x).ToList();
            double median = (v[(v.Count - 1) / 2] + v[v.Count / 2]) / 2;
            var first = g.First();
            return new MeasuredSaving(first.Engine, first.Section, first.Key, first.Part, median, v.Count);
        }).ToList();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Null when the text is not a calibration file of this version.</summary>
    public static CalibrationFile? FromJson(string json)
    {
        try
        {
            var f = JsonSerializer.Deserialize<CalibrationFile>(json, Json);
            return f is { SchemaVersion: CurrentSchema, GameKey: not null, Measurements: not null }
                   && f.Measurements.All(m => m is { Engine: not null, Section: not null, Key: not null, HigherId: not null, LowerId: not null })
                ? f : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return null; }
    }
}

/// <summary>The calibration files in one folder (the app's data folder, "calibration"). It never throws for a bad or locked file.</summary>
public sealed class CalibrationStore(string folder)
{
    private const long MaxBytes = 1024 * 1024;

    public string PathFor(string gameKey)
    {
        var safe = new string(gameKey.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        if (safe.Length > 60) safe = safe[..60];
        // the hash keeps keys apart that clean up to the same name
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(gameKey)))[..8];
        return Path.Combine(folder, $"{safe}-{hash}.json");
    }

    /// <summary>Empty when there is no file or it can't be used.</summary>
    public CalibrationFile Load(string gameKey) => Read(gameKey).File ?? CalibrationFile.Empty(gameKey);

    private (bool Exists, CalibrationFile? File) Read(string gameKey)
    {
        try
        {
            var path = PathFor(gameKey);
            if (!System.IO.File.Exists(path)) return (false, null);
            if (new FileInfo(path).Length > MaxBytes) return (true, null);
            var f = CalibrationFile.FromJson(System.IO.File.ReadAllText(path));
            return (true, f?.GameKey == gameKey ? f : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (true, null); }
    }

    /// <summary>
    /// Writes atomically. False when it was not written: the folder can't be written, or the existing file can't be read (it
    /// may be a newer version's, so it is left alone).
    /// </summary>
    public bool Save(CalibrationFile file)
    {
        var existing = Read(file.GameKey);
        if (existing is { Exists: true, File: null }) return false;
        try
        {
            Directory.CreateDirectory(folder);
            var path = PathFor(file.GameKey);
            var tmp = path + ".tmp";
            System.IO.File.WriteAllText(tmp, file.ToJson(), new UTF8Encoding(false));
            System.IO.File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Forgets what was measured for a game.</summary>
    public void Delete(string gameKey)
    {
        try { System.IO.File.Delete(PathFor(gameKey)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Measures the pairs among <paramref name="runs"/> of one game, saves them and returns the game's file.</summary>
    public CalibrationFile Update(string gameKey, IReadOnlyList<CalibrationRun> runs, ITuningTable table)
    {
        var mine = runs.Where(r => CalibrationFile.KeyFor(r.Test.GameId, r.Test.Process) == gameKey).ToList();
        var before = Load(gameKey);
        var after = before.With(mine, Calibration.Measure(mine, table));
        if (!after.Measurements.SequenceEqual(before.Measurements)) Save(after);
        return after;
    }
}

/// <summary>
/// Works out a setting's saving from two timed tests that differ in that setting and nothing else that can be seen. The play
/// itself may still differ between two runs, and then the measurement is wrong by as much: more pairs even that out.
/// </summary>
public static class Calibration
{
    public const int MaxDaysApart = 14;
    private const double MaxCappedShare = 0.2;
    /// <summary>A lower setting that came out this much slower means the play differed: the pair is not used.</summary>
    private const double SlowerLimit = 1.10;
    private const double MaxStepSaving = 0.9;

    public static IReadOnlyList<CalibrationMeasurement> Measure(IReadOnlyList<CalibrationRun> runs, ITuningTable table)
    {
        var usable = runs.Where(r => Usable(r, table)).OrderBy(r => r.Test.CreatedUtc).ThenBy(r => r.Test.Id, StringComparer.Ordinal).ToList();
        var result = new List<CalibrationMeasurement>();
        for (int i = 0; i < usable.Count; i++)
            for (int j = i + 1; j < usable.Count; j++)
                if (Comparable(usable[i], usable[j]))
                    result.AddRange(Pair(usable[i], usable[j], table));
        return result;
    }

    private static bool Usable(CalibrationRun r, ITuningTable table) =>
        r.Test.IsCompletedTest && r.Frames.MeanMs > 0 && r.Settings is not null && r.CappedShare < MaxCappedShare
        && r.Limiter is LimiterKind.Gpu or LimiterKind.Cpu
        // a game that saved other values during or after the run may not have run with the ones first read
        && (r.LaterSettings is null || Differences(r.Settings, r.LaterSettings, table, sameFiles: false) is { Count: 0 });

    private static bool Comparable(CalibrationRun a, CalibrationRun b) =>
        TimedTestRules.SameGame(a.Test, b.Test) && a.Test.TestSeconds == b.Test.TestSeconds
        && Math.Abs((a.Test.CreatedUtc - b.Test.CreatedUtc).TotalDays) <= MaxDaysApart
        && a.Gpu == b.Gpu && a.Cpu == b.Cpu && a.Driver == b.Driver && a.Resolution == b.Resolution
        // the overlay is drawn over the game and can affect frame pacing, as Compare warns
        && a.Test.Overlay == b.Test.Overlay;

    private sealed record Difference(string Section, string Key, string Before, string After);

    /// <summary>
    /// Every value that differs, noise such as counters aside (a key the table knows is never noise). Null when the two can't be compared completely: nothing read,
    /// a file cut short or, with <paramref name="sameFiles"/>, a file or key that only one side has.
    /// </summary>
    private static List<Difference>? Differences(GameSettingsSnapshot a, GameSettingsSnapshot b, ITuningTable table, bool sameFiles)
    {
        static Dictionary<(string, SettingsFormat), SettingsFile> Read(GameSettingsSnapshot s) => s.Files
            .Where(f => f.Status == SettingsFileStatus.Read).GroupBy(f => (f.Label, f.Format)).ToDictionary(g => g.Key, g => g.First());
        var x = Read(a); var y = Read(b);
        if (sameFiles && (x.Count == 0 || x.Count != y.Count || !x.Keys.All(y.ContainsKey))) return null;

        var result = new List<Difference>();
        foreach (var (id, before) in x)
        {
            if (!y.TryGetValue(id, out var after)) continue;
            if (before.Truncated || after.Truncated) { if (before.Hash is null || before.Hash != after.Hash) return null; continue; }
            var old = before.Entries.GroupBy(e => (e.Section.ToLowerInvariant(), e.Key.ToLowerInvariant())).ToDictionary(g => g.Key, g => g.Last());
            var now = after.Entries.GroupBy(e => (e.Section.ToLowerInvariant(), e.Key.ToLowerInvariant())).ToDictionary(g => g.Key, g => g.Last());
            foreach (var key in old.Keys.Union(now.Keys))
            {
                old.TryGetValue(key, out var o); now.TryGetValue(key, out var n);
                var any = o ?? n!;
                if (SettingsComparer.IsNoise(any.Key) && table.Find(before.Engine, any.Section, any.Key) is null) continue;
                if (o is null || n is null) { if (sameFiles) return null; continue; }
                if (!SettingsComparer.SameValue(o.Value, n.Value)) result.Add(new Difference(any.Section, any.Key, o.Value, n.Value));
            }
        }
        return result;
    }

    private static IEnumerable<CalibrationMeasurement> Pair(CalibrationRun a, CalibrationRun b, ITuningTable table)
    {
        if (Differences(a.Settings!, b.Settings!, table, sameFiles: true) is not { Count: > 0 } diff) yield break;
        // exactly one setting: the same key with the same two values, in however many files hold it
        var first = diff[0];
        if (diff.Any(d => !d.Key.Equals(first.Key, StringComparison.OrdinalIgnoreCase) || !d.Section.Equals(first.Section, StringComparison.OrdinalIgnoreCase)
                          || !SettingsComparer.SameValue(d.Before, first.Before) || !SettingsComparer.SameValue(d.After, first.After))) yield break;

        TunableSetting? Find(CalibrationRun r) => TunableSetting.Read(r.Settings, table).FirstOrDefault(s =>
            s.Key.Equals(first.Key, StringComparison.OrdinalIgnoreCase) && s.Section.Equals(first.Section, StringComparison.OrdinalIgnoreCase));
        if (Find(a) is not { Understood: true } sa || Find(b) is not { Understood: true } sb) yield break;

        var ((high, highSetting), (low, lowSetting)) = sa.Position > sb.Position ? ((a, sa), (b, sb)) : ((b, sb), (a, sa));
        double steps = highSetting.StepsBetween(highSetting.Position, lowSetting.Position);
        if (steps < 1 - 1e-6) yield break;                 // less than one step would blow up the noise

        CalibrationMeasurement? Measured(CostPart part, double costlier, double cheaper)
        {
            double ratio = cheaper / costlier;
            if (!double.IsFinite(ratio) || ratio <= 0 || ratio > SlowerLimit) return null;
            double saving = Math.Clamp(1 - Math.Pow(ratio, 1 / steps), 0, MaxStepSaving);
            var when = a.Test.CreatedUtc > b.Test.CreatedUtc ? a.Test.CreatedUtc : b.Test.CreatedUtc;
            return new CalibrationMeasurement(highSetting.Engine, highSetting.Section, highSetting.Key, part, Math.Round(saving, 4),
                Math.Round(steps, 4), highSetting.Raw, lowSetting.Raw, high.Test.Id, low.Test.Id, when, high.Gpu, high.Cpu);
        }

        // Graphics time is only sure to be work when the card was the limit with the costlier value; processor time shows in
        // the frame time only when the processor was the limit in both.
        if (highSetting.Entry.Affects.HasFlag(Affects.Graphics) && high.Limiter == LimiterKind.Gpu
            && high.Frames.GpuMs is > 0 && low.Frames.GpuMs is > 0
            && Measured(CostPart.Graphics, high.Frames.GpuMs.Value, low.Frames.GpuMs.Value) is { } g)
            yield return g;
        if (highSetting.Entry.Affects.HasFlag(Affects.Processor) && high.Limiter == LimiterKind.Cpu && low.Limiter == LimiterKind.Cpu
            && Measured(CostPart.Processor, high.Frames.MeanMs, low.Frames.MeanMs) is { } p)
            yield return p;
    }
}
