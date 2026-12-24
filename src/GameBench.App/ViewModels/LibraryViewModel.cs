using GameBench.Core.Analysis;
using GameBench.Platform.Recording;

namespace GameBench.App;

public sealed class RecordingRow : Observable
{
    public RecordingMeta Meta { get; }
    public RecordingRow(RecordingMeta m, Facts? f) { Meta = m; _facts = f; }

    private Facts? _facts;
    public Facts? Facts { get => _facts; set { _facts = value; RaiseAll(); } }

    public string GameName => Words.GameName(Meta);
    public string Initial => Words.Initial(GameName);
    public DateTime Local => Meta.CreatedUtc.ToLocalTime();
    public string When => Words.When(Local, DateTime.Now);
    public string Label => Words.CustomTitle(Meta) ?? When;
    public string Sub => Words.CustomTitle(Meta) is null ? Words.Duration(Meta.DurationSec) : $"{When} · {Words.Duration(Meta.DurationSec)}";
    public string Avg => Words.Num(Facts?.Avg ?? Meta.AvgFps);
    public string Low => Words.Num(Facts?.P1 ?? Meta.P1Fps);
    public string Stutters => Facts is null ? "" : Words.Stutters(Facts.Stutters);
    public bool ManyStutters => Facts is { PerMin: >= Words.ManyPerMin };
    public LimiterKind Limit => Facts?.Limit ?? LimiterKind.Unknown;
    public string LimitText => Facts is null ? "Reading…" : Words.LimitShort(Facts.Limit, Facts.Confidence);
    public string Note => Meta.Notes.Split('\n')[0].Trim();
    public string AccessibleName => $"{GameName}, {Label}, {Avg} frames per second on average, {Stutters}, {LimitText}";
}

public sealed record GameGroup(string Name, IReadOnlyList<RecordingRow> Rows, IReadOnlyList<double> Trend)
{
    public string Initial => Words.Initial(Name);
    public string CountText => Rows.Count == 1 ? "1 recording" : $"{Rows.Count} recordings";
    public string TrendText => Trend.Count > 1 ? $"{Words.Num(Trend[0])} to {Words.Num(Trend[^1])} FPS" : "";
    public bool HasTrend => Trend.Count > 1;
    public RecordingRow Latest => Rows[0];
}

public enum ListFilter { All, Stutters, Gpu, Cpu }

/// <summary>All saved recordings, grouped by game, with search and filters. Loading and analysing happen off the UI thread.</summary>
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
    public RecordingRow? Latest => Rows.Count > 0 ? Rows[0] : null;
    /// <summary>Finishes when every row has its numbers.</summary>
    public Task Indexed => _index;

    private string _search = "";
    public string Search { get => _search; set { if (Set(ref _search, value ?? "")) Regroup(); } }
    private ListFilter _filter;
    public ListFilter Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) { Regroup(); foreach (var n in new[] { nameof(IsAll), nameof(IsStutters), nameof(IsGpu), nameof(IsCpu) }) Raise(n); } }
    }
    public bool IsAll { get => Filter == ListFilter.All; set { if (value) Filter = ListFilter.All; } }
    public bool IsStutters { get => Filter == ListFilter.Stutters; set { if (value) Filter = ListFilter.Stutters; } }
    public bool IsGpu { get => Filter == ListFilter.Gpu; set { if (value) Filter = ListFilter.Gpu; } }
    public bool IsCpu { get => Filter == ListFilter.Cpu; set { if (value) Filter = ListFilter.Cpu; } }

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
            if (Filter != ListFilter.All) Regroup(); else Changed?.Invoke();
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
        bool filter = Filter switch
        {
            ListFilter.Stutters => r.Facts is { Stutters: > 0 },
            ListFilter.Gpu => r.Facts is { Limit: LimiterKind.Gpu },
            ListFilter.Cpu => r.Facts is { Limit: LimiterKind.Cpu },
            _ => true,
        };
        if (!filter || Search.Trim().Length == 0) return filter;
        var text = $"{r.GameName} {r.Label} {r.Meta.Notes} {r.When} {r.Local:d MMMM yyyy}";
        return Search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private void Regroup()
    {
        // games in order of their latest recording; rows newest first
        Groups = Rows.Where(Matches).GroupBy(r => r.GameName).Select(g =>
            new GameGroup(g.Key, g.ToList(), Rows.Where(r => r.GameName == g.Key).Reverse().Select(r => r.Facts?.Avg ?? r.Meta.AvgFps).Where(v => v > 0).TakeLast(8).ToList())).ToList();
        foreach (var n in new[] { nameof(Rows), nameof(Groups), nameof(IsEmpty), nameof(NoMatches), nameof(Count), nameof(Latest), nameof(Loaded) }) Raise(n);
        Changed?.Invoke();
    }

    public void Rename(RecordingRow row, string title)
    {
        title = title.Trim();
        var m = row.Meta;
        m.Title = title.Length > 0 ? title : $"{(m.GameName.Length > 0 ? m.GameName : m.Process)} · {m.CreatedUtc.ToLocalTime():MMM d, HH:mm}";
        Save(m);
        row.Facts = row.Facts;
        Regroup();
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
