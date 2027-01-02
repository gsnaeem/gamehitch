using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

public sealed class RecordingRow : Observable
{
    public RecordingMeta Meta { get; }
    public RecordingRow(RecordingMeta m, Facts? f) { Meta = m; _facts = f; }

    private Facts? _facts;
    public Facts? Facts { get => _facts; set { _facts = value; RaiseAll(); } }

    public string GameName => Words.GameName(Meta);
    public DateTime Local => Meta.CreatedUtc.ToLocalTime();
    public string When => Words.When(Local, DateTime.Now);
    public string Label => Words.CustomTitle(Meta) ?? When;
    public bool IsTimedTest => Meta.TestSeconds is not null;
    public bool IsIncompleteTest => TimedTestRules.IsIncomplete(Meta.TestSeconds, Meta.TestCompleted);
    public string TestBadge => TimedTestRules.BadgeText(Meta.TestSeconds, Meta.TestCompleted);
    public string Sub => string.Join(" · ", new[]
    {
        Words.CustomTitle(Meta) is null ? null : When,
        Words.Duration(Meta.DurationSec),
        IsTimedTest ? TestBadge : null,
    }.Where(x => !string.IsNullOrEmpty(x)));
    public string Avg => Words.Num(Facts?.Avg ?? Meta.AvgFps);
    public string Low => Words.Num(Facts?.P1 ?? Meta.P1Fps);
    public string Stutters => Facts is null ? "" : Words.Stutters(Facts.Stutters);
    public string StutterCount => Facts is null ? "" : Words.Num(Facts.Stutters);
    public bool ManyStutters => Facts is { PerMin: >= Words.ManyPerMin };
    public LimiterKind Limit => Facts?.Limit ?? LimiterKind.Unknown;
    public string LimitText => Facts is null ? "Reading…" : Words.LimitShort(Facts.Limit, Facts.Confidence);
    public string Note => Meta.Notes.Split('\n')[0].Trim();
    public IReadOnlyList<double?>? Trace => Facts?.Trace;
    public string AccessibleName => $"{GameName}, {Label}{(IsTimedTest ? $", {TimedTestRules.DetailLabel(Meta.TestSeconds, Meta.TestCompleted)}" : "")}, {Avg} FPS avg, {Low} 1% low, {Stutters}, {LimitText}";
}

public sealed record GameGroup(string Name, IReadOnlyList<RecordingRow> Rows, double TraceMax)
{
    public RecordingRow Latest => Rows[0];
}

/// <summary>All saved recordings, grouped by game, with search. Loading and analysing happen off the UI thread.</summary>
public sealed class LibraryViewModel : Observable
{
    private readonly AppServices _s;
    private readonly Analyser _analyser;
    private readonly FactsCache _cache;
    private int _version;
    private Task _index = Task.CompletedTask;

    public LibraryViewModel(AppServices s, Analyser analyser, FactsCache? cache = null)
    {
        _s = s; _analyser = analyser; _cache = cache ?? new FactsCache();
    }

    /// <summary>True while a game is being measured: background analysis waits so it can't disturb the numbers.</summary>
    public Func<bool> Busy { get; set; } = () => false;
    public event Action? Changed;

    public IReadOnlyList<RecordingRow> Rows { get; private set; } = Array.Empty<RecordingRow>();
    public IReadOnlyList<GameGroup> Groups { get; private set; } = Array.Empty<GameGroup>();
    public bool Loaded { get; private set; }
    public bool IsEmpty => Loaded && Rows.Count == 0;
    public bool NoMatches => Rows.Count > 0 && Groups.Count == 0;
    public int Count => Rows.Count;
    public bool ShowSearch => Rows.Count >= 8 || Search.Length > 0;
    public RecordingRow? Latest => Rows.Count > 0 ? Rows[0] : null;
    /// <summary>Finishes when every row has its numbers.</summary>
    public Task Indexed => _index;

    private string _search = "";
    public string Search { get => _search; set { if (Set(ref _search, value ?? "")) Regroup(); } }
    /// <summary>For screenshots: the state of a library with nothing in it.</summary>
    internal void ShowEmpty() { _version++; Rows = Array.Empty<RecordingRow>(); Loaded = true; Regroup(); }

    public async Task ReloadAsync()
    {
        int version = ++_version;
        var metas = await Task.Run(() => _s.Store.List());
        if (version != _version) return;
        Rows = metas.Select(m => new RecordingRow(m, _cache.Get(m))).ToList();
        Loaded = true;
        Regroup();
        _index = IndexAsync(version);
    }

    /// <summary>Fills in stutter counts and limiters for rows that have none yet, one at a time.</summary>
    private async Task IndexAsync(int version)
    {
        bool measured = false;
        foreach (var row in Rows.Where(r => r.Facts is null).ToList())
        {
            while (Busy() && version == _version) await Task.Delay(1000);
            if (version != _version) return;
            try
            {
                var facts = Facts.From(await _analyser.Run(row.Meta, keep: false));
                _cache.Put(row.Meta.Id, facts);
                row.Facts = facts;
            }
            catch (Exception ex) { _s.Log($"Could not read “{row.Meta.DisplayName}”: {ex.Message}"); continue; }
            Changed?.Invoke();
            measured = true;
        }
        if (measured && version == _version) Regroup();          // the trends use the same averages as the rows
    }

    /// <summary>The report has just analysed a recording: keep the list in step.</summary>
    public void Update(Analysed a)
    {
        var row = Rows.FirstOrDefault(r => r.Meta.Id == a.Meta.Id);
        var facts = Facts.From(a);
        _cache.Put(a.Meta.Id, facts);
        if (row is null || row.Facts == facts) return;
        row.Facts = facts;
        Regroup();
    }

    public bool Matches(RecordingRow r)
    {
        var type = r.IsTimedTest ? TimedTestRules.DetailLabel(r.Meta.TestSeconds, r.Meta.TestCompleted) : "manual";
        var text = $"{r.GameName} {r.Label} {r.Meta.Notes} {type} {r.When} {r.Local:d MMMM yyyy}";
        return Search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private void Regroup()
    {
        // games in order of their latest recording; rows newest first
        Groups = Rows.Where(Matches).GroupBy(r => r.GameName).Select(g =>
            new GameGroup(g.Key, g.ToList(), GroupTraceMax(Rows.Where(r => r.GameName == g.Key)))).ToList();
        foreach (var n in new[] { nameof(Rows), nameof(Groups), nameof(IsEmpty), nameof(NoMatches), nameof(Count), nameof(ShowSearch), nameof(Latest), nameof(Loaded) }) Raise(n);
        Changed?.Invoke();
    }

    private static double GroupTraceMax(IEnumerable<RecordingRow> rows)
    {
        double max = 0;
        foreach (var r in rows)
            if (r.Facts?.Trace is { } trace)
                foreach (var p in trace)
                    if (p is double d && double.IsFinite(d) && d > max) max = d;
        return max;
    }

    public void Save(RecordingMeta m)
    {
        try { _s.Store.Save(m); } catch (Exception ex) { _s.Log("Could not save the recording's details: " + ex.Message); }
    }

    public async Task DeleteAsync(RecordingRow row)
    {
        _analyser.Forget(row.Meta.Id);
        _cache.Remove(row.Meta.Id);
        await Task.Run(() => _s.Store.Delete(row.Meta.Id));
        await ReloadAsync();
    }
}
