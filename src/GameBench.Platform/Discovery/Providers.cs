using System.Text.Json;
using System.Xml.Linq;
using GameBench.Core;
using Microsoft.Win32;

namespace GameBench.Platform.Discovery;

public interface IGameProvider
{
    string Name { get; }
    IEnumerable<GameRecord> Discover();
    /// <summary>Folders whose changes should trigger a rescan.</summary>
    IEnumerable<string> WatchPaths();
}

public sealed class SteamProvider : IGameProvider
{
    public string Name => "Steam";

    private static readonly string[] NotGames = { "Proton", "Steamworks Common", "Steam Linux Runtime", "SteamVR", "Steam Controller", "Wallpaper Engine" };

    public static string? SteamPath()
    {
        foreach (var (hive, key, val) in new[]
        {
            (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
        })
        {
            try
            {
                using var k = hive.OpenSubKey(key);
                if (k?.GetValue(val) is string s && Directory.Exists(s)) return Path.GetFullPath(s);
            }
            catch { }
        }
        return null;
    }

    public IEnumerable<string> Libraries()
    {
        var steam = SteamPath();
        if (steam is null) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (seen.Add(steam)) yield return steam;
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;
        Dictionary<string, object>? root = null;
        try { root = Vdf.ParseFile(vdf).Obj("libraryfolders"); } catch { }
        if (root is null) yield break;
        foreach (var kv in root)
            if (kv.Value is Dictionary<string, object> lib && lib.Str("path") is { } p && Directory.Exists(p) && seen.Add(Path.GetFullPath(p)))
                yield return Path.GetFullPath(p);
    }

    public IEnumerable<GameRecord> Discover()
    {
        foreach (var lib in Libraries())
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                GameRecord? g = null;
                try
                {
                    var st = Vdf.ParseFile(acf).Obj("AppState");
                    if (st is null) continue;
                    string? name = st.Str("name"), dir = st.Str("installdir"), id = st.Str("appid");
                    if (name is null || dir is null || id is null) continue;
                    if (NotGames.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase))) continue;
                    // StateFlags bit 4 = fully installed (an update-pending game, flags 6, is still installed)
                    if (!int.TryParse(st.Str("StateFlags"), out int flags) || (flags & 4) == 0) continue;
                    var install = Path.Combine(apps, "common", dir);
                    if (!Directory.Exists(install)) continue;
                    g = new GameRecord
                    {
                        Id = $"steam:{id}", Name = name, Store = Store.Steam, InstallDir = install,
                        StoreAppId = id, LaunchUri = $"steam://rungameid/{id}",
                    };
                }
                catch { }
                if (g is not null) yield return g;
            }
        }
    }

    public IEnumerable<string> WatchPaths() => Libraries().Select(l => Path.Combine(l, "steamapps")).Where(Directory.Exists);
}

public sealed class EpicProvider : IGameProvider
{
    public string Name => "Epic Games";
    public static string ManifestDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Epic", "EpicGamesLauncher", "Data", "Manifests");

    public IEnumerable<GameRecord> Discover()
    {
        if (!Directory.Exists(ManifestDir)) yield break;
        foreach (var f in Directory.EnumerateFiles(ManifestDir, "*.item"))
        {
            GameRecord? g = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                string name = Str(r, "DisplayName"), loc = Str(r, "InstallLocation"), exe = Str(r, "LaunchExecutable");
                string app = Str(r, "AppName"), ns = Str(r, "CatalogNamespace"), item = Str(r, "CatalogItemId");
                if (name == "" || loc == "" || exe == "") continue;            // DLC / content-only entries have no launch exe
                if (r.TryGetProperty("bIsIncompleteInstall", out var inc) && inc.ValueKind == JsonValueKind.True) continue;
                if (!Directory.Exists(loc)) continue;
                g = new GameRecord
                {
                    Id = $"epic:{app}", Name = name.Replace("®", "").Replace("™", "").Trim(), Store = Store.Epic, InstallDir = loc, StoreAppId = app,
                    LaunchUri = $"com.epicgames.launcher://apps/{ns}%3A{item}%3A{app}?action=launch&silent=true",
                };
            }
            catch { }
            if (g is not null) yield return g;
        }
    }

    private static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    public IEnumerable<string> WatchPaths() => Directory.Exists(ManifestDir) ? new[] { ManifestDir } : Array.Empty<string>();
}

public sealed class GogProvider : IGameProvider
{
    public string Name => "GOG";
    public IEnumerable<GameRecord> Discover()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (root is null) yield break;
        foreach (var id in root.GetSubKeyNames())
        {
            GameRecord? g = null;
            try
            {
                using var k = root.OpenSubKey(id);
                string? name = k?.GetValue("gameName") as string, path = k?.GetValue("path") as string, exe = k?.GetValue("exe") as string;
                if (name is null || path is null || !Directory.Exists(path)) continue;
                g = new GameRecord
                {
                    Id = $"gog:{id}", Name = name, Store = Store.Gog, InstallDir = path, StoreAppId = id,
                    LaunchExe = exe is not null && File.Exists(exe) ? exe : null,
                };
            }
            catch { }
            if (g is not null) yield return g;
        }
    }
    public IEnumerable<string> WatchPaths() => Array.Empty<string>();
}

/// <summary>Xbox app / Game Pass PC titles installed under X:\XboxGames\&lt;Title&gt;\Content (readable; WindowsApps is ACL-locked).</summary>
public sealed class XboxProvider : IGameProvider
{
    public string Name => "Xbox / Game Pass";
    private static IEnumerable<string> Roots() =>
        DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                 .Select(d => Path.Combine(d.Name, "XboxGames")).Where(Directory.Exists);

    public IEnumerable<GameRecord> Discover()
    {
        foreach (var root in Roots())
            foreach (var title in Directory.EnumerateDirectories(root))
            {
                GameRecord? g = null;
                try
                {
                    var content = Path.Combine(title, "Content");
                    var cfg = Path.Combine(content, "MicrosoftGame.config");
                    if (!File.Exists(cfg)) continue;
                    var x = XDocument.Load(cfg).Root!;
                    string? ident = x.Element("Identity")?.Attribute("Name")?.Value;
                    string? display = x.Descendants("ShellVisuals").FirstOrDefault()?.Attribute("DefaultDisplayName")?.Value;
                    string? exe = x.Descendants("Executable").Select(e => e.Attribute("Name")?.Value).FirstOrDefault(n => n is not null);
                    string name = display is null || display.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(title) : display;
                    g = new GameRecord
                    {
                        Id = $"xbox:{ident ?? Path.GetFileName(title)}", Name = name, Store = Store.Xbox, InstallDir = content,
                        StoreAppId = ident ?? "", LaunchExe = exe is not null && File.Exists(Path.Combine(content, exe)) ? Path.Combine(content, exe) : null,
                    };
                }
                catch { }
                if (g is not null) yield return g;
            }
    }
    public IEnumerable<string> WatchPaths() => Roots();
}

/// <summary>
/// EA app (and legacy Origin) installs. EA registers every installed game under HKLM\SOFTWARE\EA Games\&lt;Title&gt;
/// ("Install Dir", "DisplayName", "Product GUID") and ships &lt;InstallDir&gt;\__Installer\installerdata.xml with the content id and launcher exe.
/// </summary>
public sealed class EaProvider : IGameProvider
{
    public string Name => "EA app";

    public IEnumerable<GameRecord> Discover()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var root = hive.OpenSubKey(@"SOFTWARE\EA Games");
            if (root is null) continue;
            foreach (var sub in root.GetSubKeyNames())
            {
                GameRecord? g = null;
                try
                {
                    using var k = root.OpenSubKey(sub);
                    var dir = (k?.GetValue("Install Dir") as string)?.Trim().TrimEnd('\\', '/');
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || !seen.Add(dir)) continue;
                    g = FromInstall(dir, k?.GetValue("DisplayName") as string ?? sub, k?.GetValue("Product GUID") as string);
                }
                catch { }
                if (g is not null) yield return g;
            }
        }
    }

    /// <summary>Builds a record from an install folder (testable without the registry).</summary>
    public static GameRecord FromInstall(string installDir, string? displayName, string? productGuid)
    {
        string? contentId = null, titleFromXml = null; var launchers = new List<string>();
        var xml = Path.Combine(installDir, "__Installer", "installerdata.xml");
        if (File.Exists(xml))
        {
            try
            {
                var doc = XDocument.Load(xml).Root!;
                contentId = doc.Descendants("contentID").Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);
                titleFromXml = doc.Descendants("gameTitle").FirstOrDefault(e => (string?)e.Attribute("locale") == "en_US")?.Value;
                launchers = doc.Descendants("launcher").Select(l => l.Element("filePath")?.Value ?? "").Where(v => v.Length > 0).ToList();
            }
            catch { }
        }

        string name = Clean(displayName) is { Length: > 0 } d ? d : Clean(titleFromXml) is { Length: > 0 } x ? x : Path.GetFileName(installDir);

        // filePath looks like "[HKEY_LOCAL_MACHINE\SOFTWARE\EA Games\Battlefield 6\Install Dir]EAAntiCheat.GameServiceLauncher.exe"
        string? exe = launchers
            .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"^\[[^\]]*\]", "").Replace('/', '\\'))
            .Where(rel => !rel.Contains("\\SP\\", StringComparison.OrdinalIgnoreCase) && !rel.StartsWith("SP\\", StringComparison.OrdinalIgnoreCase))
            .Select(rel => Path.Combine(installDir, rel)).FirstOrDefault(File.Exists);
        exe ??= launchers.Select(l => Path.Combine(installDir, System.Text.RegularExpressions.Regex.Replace(l, @"^\[[^\]]*\]", "").Replace('/', '\\'))).FirstOrDefault(File.Exists);

        return new GameRecord
        {
            Id = $"ea:{(string.IsNullOrEmpty(productGuid) ? name.ToLowerInvariant() : productGuid.Trim('{', '}').ToLowerInvariant())}",
            Name = name, Store = Store.Ea, InstallDir = installDir, StoreAppId = contentId ?? "",
            LaunchExe = exe,          // EA's own launcher; goes through Explorer so it is not elevated. The EA app must be installed/logged in.
        };
    }

    private static string Clean(string? s) => (s ?? "").Replace("™", "").Replace("®", "").Replace("\u2122", "").Trim();

    public IEnumerable<string> WatchPaths()
    {
        var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop", "InstallData");
        return Directory.Exists(p) ? new[] { p } : Array.Empty<string>();
    }
}

/// <summary>Common install directories: only games with a recognisable engine fingerprint are listed, to avoid noise.</summary>
public sealed class CommonFoldersProvider : IGameProvider
{
    public string Name => "Common folders";
    public IEnumerable<GameRecord> Discover()
    {
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var games = Path.Combine(d.Name, "Games");
            if (!Directory.Exists(games)) continue;
            foreach (var dir in Directory.EnumerateDirectories(games))
            {
                // A folder carrying EA's installer data is an EA game even if the registry entry is missing.
                if (File.Exists(Path.Combine(dir, "__Installer", "installerdata.xml")))
                {
                    yield return EaProvider.FromInstall(dir, null, null);
                    continue;
                }
                var exes = ExeFinder.Find(dir);
                // Listed when the engine is recognisable, or when the folder clearly holds a game-sized executable (EA/Ubisoft/other titles).
                if (EngineDetector.Detect(dir, exes) == "Unknown" && !HasBigExe(dir, exes)) continue;
                yield return new GameRecord
                {
                    Id = $"manual:{dir.ToLowerInvariant()}", Name = Path.GetFileName(dir), Store = Store.Manual, InstallDir = dir,
                    LaunchExe = exes.Select(e => Path.Combine(dir, e)).FirstOrDefault(File.Exists),
                };
            }
        }
    }
    private static bool HasBigExe(string dir, IReadOnlyList<string> exes)
    {
        foreach (var e in exes)
        {
            try { if (File.Exists(Path.Combine(dir, e)) && new FileInfo(Path.Combine(dir, e)).Length >= 30L * 1024 * 1024) return true; } catch { }
        }
        return false;
    }

    public IEnumerable<string> WatchPaths() =>
        DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => Path.Combine(d.Name, "Games")).Where(Directory.Exists);
}
