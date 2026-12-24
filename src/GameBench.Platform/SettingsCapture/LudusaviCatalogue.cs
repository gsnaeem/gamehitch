using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GameBench.Core;

namespace GameBench.Platform.SettingsCapture;

public enum CatalogueRefresh { Disabled, Recording, NotDue, Unchanged, Updated, Failed }

public sealed record CatalogueLimits(long MaxDownloadBytes = 64L * 1024 * 1024, int TimeoutSeconds = 90, int MinGames = 1000);

/// <summary>
/// The Ludusavi catalogue of game config locations, downloaded on the user's own PC and never shipped with GameBench.
/// The request carries nothing about the user or their games; matching happens locally.
/// </summary>
public sealed class LudusaviCatalogue
{
    public const string Url = "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";

    /// <summary>Show this wherever the setting that enables the catalogue is offered.</summary>
    public const string Attribution =
        "Settings locations for many games come from the Ludusavi Manifest (https://github.com/mtkennerly/ludusavi-manifest, MIT), "
        + "which is compiled from PCGamingWiki (https://www.pcgamingwiki.com), licensed CC BY-NC-SA 3.0 "
        + "(https://creativecommons.org/licenses/by-nc-sa/3.0/).";

    private static readonly TimeSpan AfterSuccess = TimeSpan.FromDays(7), AfterFailure = TimeSpan.FromDays(1);

    private sealed record State(string? ETag, DateTime CheckedUtc, bool Failed);

    private readonly string _indexPath, _statePath;
    private readonly HttpMessageHandler? _handler;
    private readonly CatalogueLimits _limits;
    private readonly Func<DateTime> _now;
    private CatalogueIndex? _index;
    private Lookup? _lookup;

    public LudusaviCatalogue(string dataDirectory, HttpMessageHandler? handler = null, CatalogueLimits? limits = null, Func<DateTime>? utcNow = null)
    {
        _indexPath = Path.Combine(dataDirectory, "settings-catalogue.json");
        _statePath = Path.Combine(dataDirectory, "settings-catalogue-state.json");
        _handler = handler;
        _limits = limits ?? new CatalogueLimits();
        _now = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Downloads a newer catalogue if one is due. Safe to call at every start-up. Runs on the thread pool, does not throw
    /// and keeps the previous copy on any failure.
    /// </summary>
    /// <param name="enabled">The user's setting.</param>
    /// <param name="isRecording">Asked before and during the download; no network or parsing work happens while it is true.</param>
    public Task<CatalogueRefresh> RefreshAsync(bool enabled, Func<bool> isRecording, CancellationToken cancel = default)
    {
        if (!enabled) return Task.FromResult(CatalogueRefresh.Disabled);
        if (isRecording()) return Task.FromResult(CatalogueRefresh.Recording);
        return Task.Run(() => Refresh(isRecording, cancel), CancellationToken.None);
    }

    private async Task<CatalogueRefresh> Refresh(Func<bool> isRecording, CancellationToken cancel)
    {
        var state = ReadJson<State>(_statePath);
        bool haveIndex = File.Exists(_indexPath);
        if (state is not null && _now() - state.CheckedUtc is var age && age >= TimeSpan.Zero
            && age < (state.Failed ? AfterFailure : AfterSuccess) && (haveIndex || state.Failed))
            return CatalogueRefresh.NotDue;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(_limits.TimeoutSeconds));
        try
        {
            var handler = _handler ?? new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip, ActivityHeadersPropagator = null,
            };
            using var client = new HttpClient(handler, disposeHandler: _handler is null);
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("GameBench", "1"));
            if (haveIndex && state?.ETag is { } etag && EntityTagHeaderValue.TryParse(etag, out var tag)) request.Headers.IfNoneMatch.Add(tag);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                Save(_statePath, new State(state!.ETag, _now(), false));
                return CatalogueRefresh.Unchanged;
            }
            if (response.StatusCode != HttpStatusCode.OK) return Fail(state);

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var guarded = new GuardedStream(body, _limits.MaxDownloadBytes, isRecording, timeout.Token);
            var index = LudusaviParser.Parse(new StreamReader(guarded));

            // A much smaller catalogue than last time is far more likely to be damaged than real.
            int previous = Load()?.Games.Count ?? 0;
            if (index is null || index.Games.Count < Math.Max(_limits.MinGames, previous / 2)) return Fail(state);

            Save(_indexPath, index);
            Save(_statePath, new State(response.Headers.ETag?.ToString(), _now(), false));
            _index = index; _lookup = null;
            return CatalogueRefresh.Updated;
        }
        catch (RecordingStartedException) { return CatalogueRefresh.Recording; }
        catch (Exception) { return Fail(state); }          // offline, timeout, too large, cut off, disk full
    }

    private CatalogueRefresh Fail(State? state)
    {
        try { Save(_statePath, new State(state?.ETag, _now(), true)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return CatalogueRefresh.Failed;
    }

    private sealed class RecordingStartedException : IOException;

    private sealed class GuardedStream(Stream inner, long max, Func<bool> isRecording, CancellationToken cancel) : Stream
    {
        private long _total;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (isRecording()) throw new RecordingStartedException();
            int n = inner.ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask().GetAwaiter().GetResult();
            if ((_total += n) > max) throw new IOException("Catalogue is larger than allowed");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _total; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 32 * 1024 * 1024) return null;
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, value);
        File.Move(temp, path, overwrite: true);
    }

    public CatalogueIndex? Load() => _index ??= ReadJson<CatalogueIndex>(_indexPath);

    /// <summary>Deletes the downloaded copy, for when the user turns the catalogue off.</summary>
    public void Delete()
    {
        _index = null; _lookup = null;
        foreach (var p in new[] { _indexPath, _statePath })
            if (File.Exists(p)) File.Delete(p);
    }

    private sealed class Lookup
    {
        public readonly Dictionary<string, List<CatalogueGame>> Steam = new(), Gog = new(), Dir = new(), Title = new();
    }

    private static void Index(Dictionary<string, List<CatalogueGame>> map, string key, CatalogueGame game)
    {
        if (key.Length == 0) return;
        if (!map.TryGetValue(key, out var list)) map[key] = list = new();
        if (!list.Contains(game)) list.Add(game);
    }

    /// <summary>Store id first, then install folder name, then title. More than one candidate means no match.</summary>
    public CatalogueGame? Match(GameRecord game)
    {
        if (Load() is not { } index) return null;
        if (_lookup is null)
        {
            var l = new Lookup();
            foreach (var g in index.Games)
            {
                foreach (var id in g.SteamIds) Index(l.Steam, id, g);
                foreach (var id in g.GogIds) Index(l.Gog, id, g);
                foreach (var d in g.InstallDirs) Index(l.Dir, LudusaviParser.Normalise(d), g);
                foreach (var t in g.Aliases.Prepend(g.Title)) Index(l.Title, LudusaviParser.Normalise(t), g);
            }
            _lookup = l;
        }

        var ids = game.Store switch { Store.Steam => _lookup.Steam, Store.Gog => _lookup.Gog, _ => null };
        if (ids is not null && ids.TryGetValue(game.StoreAppId, out var byId)) return byId.Count == 1 ? byId[0] : null;

        // An entry that names a different id in this game's store is a different game with a similar name.
        bool Conflicts(CatalogueGame g) =>
            (game.Store == Store.Steam && g.SteamIds.Count > 0 && !g.SteamIds.Contains(game.StoreAppId))
            || (game.Store == Store.Gog && g.GogIds.Count > 0 && !g.GogIds.Contains(game.StoreAppId));

        var folder = LudusaviParser.Normalise(Path.GetFileName(Path.TrimEndingDirectorySeparator(game.InstallDir)));
        foreach (var (map, ambiguous, key) in new[]
                 {
                     (_lookup.Dir, index.AmbiguousDirs, folder), (_lookup.Title, index.AmbiguousTitles, LudusaviParser.Normalise(game.Name)),
                 })
        {
            if (!map.TryGetValue(key, out var hits)) continue;
            return hits.Count == 1 && !ambiguous.Contains(key) && !Conflicts(hits[0]) ? hits[0] : null;
        }
        return null;
    }

    private static readonly (string from, string to)[] Placeholders =
    {
        ("<home>/Saved Games", "{SavedGames}"), ("<home>/AppData/LocalLow", "{LocalLow}"), ("<home>/AppData/Local", "{LocalAppData}"),
        ("<home>/AppData/Roaming", "{AppData}"), ("<home>/Documents", "{Documents}"), ("<winDocuments>", "{Documents}"),
        ("<winLocalAppDataLow>", "{LocalLow}"), ("<winLocalAppData>", "{LocalAppData}"), ("<winAppData>", "{AppData}"),
        ("<home>", "{UserProfile}"), ("<base>", "{InstallDir}"),
    };

    /// <summary>
    /// Turns an untrusted catalogue path into a rule path, or null if it uses anything but a known placeholder at the start,
    /// could climb out of it, or is so broad that it would sweep a whole user folder.
    /// </summary>
    public static string? ToRulePath(string catalogued)
    {
        var path = catalogued.Replace('\\', '/').TrimEnd('/');
        if (path.Contains('{') || path.Contains('}')) return null;
        var hit = Placeholders.FirstOrDefault(p => path.Equals(p.from, StringComparison.OrdinalIgnoreCase)
                                                   || path.StartsWith(p.from + "/", StringComparison.OrdinalIgnoreCase));
        if (hit.from is null) return null;

        var rest = path[hit.from.Length..].TrimStart('/');
        var parts = rest.Length == 0 ? Array.Empty<string>() : rest.Split('/');
        int wild = 0, literal = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "<storeUserId>") parts[i] = "*";
            var s = parts[i];
            if (s is "" or "." or ".." || s.EndsWith('.') || s.EndsWith(' ') || s.Contains("**")
                || s.IndexOfAny(new[] { '<', '>', ':', '?', '[', ']', '|', '"' }) >= 0 || s.Any(char.IsControl)) return null;
            if (s.Contains('*')) wild++; else literal++;
        }
        if (parts.Length > 10 || wild > 3 || (literal == 0 && hit.to != "{InstallDir}") || (hit.to == "{InstallDir}" && parts.Length == 0 && wild > 0))
            return null;
        return parts.Length == 0 ? hit.to : hit.to + "/" + string.Join('/', parts);
    }

    /// <summary>The HKCU subkey of a catalogued registry entry, or null if it is somewhere else or too broad.</summary>
    public static string? ToUserSubKey(string catalogued)
    {
        var parts = catalogued.Replace('\\', '/').Trim('/').Split('/');
        if (parts.Length is < 3 or > 8 || !parts[0].Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase)
            || !parts[1].Equals("Software", StringComparison.OrdinalIgnoreCase)) return null;
        if (parts.Skip(2).Any(p => p.Length == 0 || p.Contains('*') || p.Contains('<') || p.Any(char.IsControl))) return null;
        if (parts[2].ToLowerInvariant() is "microsoft" or "classes" or "policies" or "wow6432node") return null;
        return string.Join('\\', parts.Skip(1));
    }
}
