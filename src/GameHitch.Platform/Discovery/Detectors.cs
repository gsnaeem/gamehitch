using GameHitch.Core;

namespace GameHitch.Platform.Discovery;

public static class ExeFinder
{
    private static readonly string[] Skip =
    {
        "crash", "uninstall", "unins", "setup", "redist", "vc_redist", "dxsetup", "installer", "webhelper", "helper",
        "unitycrashhandler", "easyanticheat_eos_setup", "dotnet", "vcredist", "7z", "cef", "touchup", "cleanup",
    };

    private static readonly string[] AntiCheatHelpers = { "BEService", "EasyAntiCheat", "EAAntiCheat", "start_protected_game" };

    /// <summary>Exe file names (not paths) under the install dir, depth &lt;= 4. Passed to PresentMon --process_name.</summary>
    public static List<string> Find(string installDir, int maxDepth = 4)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(string dir, int depth)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
                {
                    var n = Path.GetFileName(f);
                    if (Skip.Any(s => n.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                    // Anti-cheat services/bootstraps can linger after the game exits and never present frames: not "the game".
                    if (AntiCheatHelpers.Any(s => n.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
                    found.Add(n);
                }
                if (depth >= maxDepth) return;
                foreach (var d in Directory.EnumerateDirectories(dir)) Walk(d, depth + 1);
            }
            catch { /* access denied / vanished */ }
        }
        if (Directory.Exists(installDir)) Walk(installDir, 0);
        return found.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public static class EngineDetector
{
    public static string Detect(string installDir, IReadOnlyList<string> exes)
    {
        if (exes.Any(e => e.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) ||
                          e.EndsWith("-WinGDK-Shipping.exe", StringComparison.OrdinalIgnoreCase)))
            return Directory.Exists(Path.Combine(installDir, "Engine", "Binaries", "ThirdParty")) || exes.Any(e => e.Contains("Shipping")) ? "Unreal Engine 4/5" : "Unreal Engine";
        try
        {
            // Frostbite (Battlefield, EA SPORTS FC, ...): *.BuildSettings next to the exe and Engine.*PlatformPc* modules
            if (Directory.EnumerateFiles(installDir, "*.BuildSettings", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(installDir, "Engine.*PlatformPc*.dll", SearchOption.TopDirectoryOnly).Any()) return "Frostbite";
            if (Directory.Exists(Path.Combine(installDir, "TAGame")) || Directory.Exists(Path.Combine(installDir, "Engine", "Config"))) return "Unreal Engine 3";
            if (File.Exists(Path.Combine(installDir, "UnityPlayer.dll"))) return "Unity";
            if (exes.Any(e => e.StartsWith("r5apex", StringComparison.OrdinalIgnoreCase))) return "Source (Respawn)";
            if (Directory.EnumerateFiles(installDir, "*.pak", SearchOption.TopDirectoryOnly).Any()) return "Unreal Engine";
        }
        catch { }
        return "Unknown";
    }
}

/// <summary>
/// Finds anti-cheat evidence. SAFETY: any evidence caps a game at Tier 2 (assisted, observe-only).
/// "None" only means no evidence was found — it is not a statement that a game is safe to automate.
/// </summary>
public static class AntiCheatDetector
{
    private static readonly (string pattern, AntiCheatKind kind)[] FileSignatures =
    {
        ("EasyAntiCheat*", AntiCheatKind.Eac), ("*_EAC_EOS*", AntiCheatKind.Eac), ("start_protected_game.exe", AntiCheatKind.Eac),
        ("BattlEye", AntiCheatKind.BattlEye), ("BEService*", AntiCheatKind.BattlEye), ("BEClient*", AntiCheatKind.BattlEye), ("BELauncher*", AntiCheatKind.BattlEye),
        ("EAAntiCheat*", AntiCheatKind.EaAntiCheat),
        ("vgc.exe", AntiCheatKind.Vanguard), ("xigncode*", AntiCheatKind.Other), ("GameGuard*", AntiCheatKind.Other), ("npggNT*", AntiCheatKind.Other),
        ("Ricochet*", AntiCheatKind.Ricochet),
    };

    /// <summary>Titles known to use anti-cheat even when it is not visible in the install dir (steam appid, or name fragment).</summary>
    private static readonly (string steamAppId, string nameFragment, AntiCheatKind kind)[] KnownTitles =
    {
        ("730", "Counter-Strike", AntiCheatKind.Vac), ("1172470", "Apex Legends", AntiCheatKind.EaAntiCheat),
        ("252490", "Rust", AntiCheatKind.Eac), ("359550", "Rainbow Six", AntiCheatKind.BattlEye), ("578080", "PUBG", AntiCheatKind.BattlEye),
        ("1085660", "Destiny 2", AntiCheatKind.BattlEye), ("1938090", "Call of Duty", AntiCheatKind.Ricochet),
        ("1245620", "ELDEN RING", AntiCheatKind.Eac), ("", "VALORANT", AntiCheatKind.Vanguard), ("", "Fortnite", AntiCheatKind.Eac),
        ("", "Rocket League", AntiCheatKind.Eac), ("", "Overwatch", AntiCheatKind.Other), ("", "Escape from Tarkov", AntiCheatKind.BattlEye),
        ("", "Battlefield", AntiCheatKind.EaAntiCheat), ("", "EA SPORTS FC", AntiCheatKind.EaAntiCheat), ("", "Skate", AntiCheatKind.EaAntiCheat),
    };

    public static void Apply(GameRecord g)
    {
        var evidence = new List<string>();
        AntiCheatKind kind = AntiCheatKind.None;

        foreach (var hit in ScanFiles(g.InstallDir))
        {
            kind = kind == AntiCheatKind.None ? hit.kind : kind;
            evidence.Add($"file: {hit.name}");
        }
        foreach (var t in KnownTitles)
        {
            bool byId = t.steamAppId != "" && g.Store == Store.Steam && g.StoreAppId == t.steamAppId;
            bool byName = g.Name.Contains(t.nameFragment, StringComparison.OrdinalIgnoreCase);
            if (!byId && !byName) continue;
            if (kind == AntiCheatKind.None) kind = t.kind;
            evidence.Add($"known title: {t.nameFragment}");
            break;
        }
        g.AntiCheat = kind;
        g.AntiCheatEvidence = evidence.Distinct().Take(6).ToList();
    }

    private static IEnumerable<(string name, AntiCheatKind kind)> ScanFiles(string root, int maxDepth = 5)
    {
        var results = new List<(string, AntiCheatKind)>();
        void Walk(string dir, int depth)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    var n = Path.GetFileName(entry);
                    foreach (var (pattern, kind) in FileSignatures)
                        if (Like(n, pattern)) { results.Add((n, kind)); break; }
                    if (depth < maxDepth && Directory.Exists(entry)) Walk(entry, depth + 1);
                }
            }
            catch { }
        }
        if (Directory.Exists(root)) Walk(root, 0);
        return results;
    }

    private static bool Like(string name, string pattern)
    {
        if (pattern.StartsWith('*') && pattern.EndsWith('*')) return name.Contains(pattern.Trim('*'), StringComparison.OrdinalIgnoreCase);
        if (pattern.EndsWith('*')) return name.StartsWith(pattern.TrimEnd('*'), StringComparison.OrdinalIgnoreCase);
        if (pattern.StartsWith('*')) return name.EndsWith(pattern.TrimStart('*'), StringComparison.OrdinalIgnoreCase);
        return name.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }

    public static string Describe(AntiCheatKind k) => k switch
    {
        AntiCheatKind.None => "none detected",
        AntiCheatKind.Eac => "Easy Anti-Cheat",
        AntiCheatKind.BattlEye => "BattlEye",
        AntiCheatKind.Vanguard => "Riot Vanguard",
        AntiCheatKind.Ricochet => "Ricochet",
        AntiCheatKind.Vac => "Valve Anti-Cheat",
        AntiCheatKind.EaAntiCheat => "EA Javelin / EA Anti-Cheat",
        _ => "anti-cheat",
    };
}
