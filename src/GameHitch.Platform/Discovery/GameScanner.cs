using GameHitch.Core;

namespace GameHitch.Platform.Discovery;

public sealed class GameScanner
{
    public IReadOnlyList<IGameProvider> Providers { get; } = new IGameProvider[]
    {
        new SteamProvider(), new EpicProvider(), new EaProvider(), new GogProvider(), new XboxProvider(), new CommonFoldersProvider(),
    };

    /// <summary>Discover every installed game, classify engine + anti-cheat, find exe names. Safe to call from a background thread.</summary>
    public List<GameRecord> Scan(Action<string>? log = null)
    {
        var all = new Dictionary<string, GameRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Providers)
        {
            try
            {
                foreach (var g in p.Discover())
                {
                    // Same folder found by two providers (e.g. Epic game also under E:\Games): keep the store-backed one.
                    if (all.Values.Any(x => SameDir(x.InstallDir, g.InstallDir))) continue;
                    all[g.Id] = g;
                }
            }
            catch (Exception ex) { log?.Invoke($"{p.Name} scan failed: {ex.Message}"); }
        }

        Parallel.ForEach(all.Values, g =>
        {
            g.ExeNames = ExeFinder.Find(g.InstallDir);
            g.Engine = EngineDetector.Detect(g.InstallDir, g.ExeNames);
            AntiCheatDetector.Apply(g);
        });
        return all.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool SameDir(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Watches store folders and raises a debounced "library changed" event. A periodic rescan covers dropped events.</summary>
public sealed class LibraryWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly System.Threading.Timer _debounce;
    public event Action? Changed;

    public LibraryWatcher(IEnumerable<IGameProvider> providers)
    {
        _debounce = new System.Threading.Timer(_ => Changed?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
        foreach (var path in providers.SelectMany(p => p.WatchPaths()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var w = new FileSystemWatcher(path) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName };
                FileSystemEventHandler h = (_, _) => _debounce.Change(2500, Timeout.Infinite);
                w.Created += h; w.Deleted += h; w.Changed += h; w.Renamed += (_, _) => _debounce.Change(2500, Timeout.Infinite);
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _debounce.Dispose();
    }
}
