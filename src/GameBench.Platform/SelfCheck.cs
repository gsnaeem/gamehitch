using System.Text;
using GameBench.Core;
using GameBench.Platform.Config;
using GameBench.Platform.Discovery;
using GameBench.Platform.Engine;
using GameBench.Platform.Sys;

namespace GameBench.Platform;

/// <summary>Headless diagnostics: <c>GameBench.exe --selfcheck</c>. Prints what the app can see on this machine.</summary>
public static class SelfCheck
{
    public static string Run()
    {
        var sb = new StringBuilder();
        void L(string s = "") => sb.AppendLine(s);

        var hw = SystemInfo.GetHardware();
        L("== System");
        L($"GPU      {hw.Gpu.Name}  {hw.Gpu.VramGb:0.#} GB  driver {hw.Gpu.Driver}");
        L($"CPU      {hw.Cpu}");
        L($"RAM      {hw.RamGb:0.#} GB");
        L($"Display  {hw.Display}");
        L($"Elevated {Elevation.IsElevated()}   Performance Log Users {Elevation.InPerformanceLogUsers()}   → capture mode: {(Elevation.CanRunPresentMonDirectly() ? "direct" : "elevated helper (one UAC prompt per session)")}");
        L($"PresentMon {AppPaths.PresentMonExe}  exists={File.Exists(AppPaths.PresentMonExe)}");

        var repo = new ProfileRepository(AppPaths.BundledProfiles, AppPaths.UserProfiles, Path.Combine(AppPaths.AppDir, "..", "..", "..", "..", "..", "profiles"));
        L();
        L($"== Profiles loaded: {string.Join(", ", repo.Profiles.Select(p => p.Id))}");
        foreach (var e in repo.LoadErrors) L($"  PROFILE ERROR {e}");

        L();
        L("== Library");
        var games = new GameScanner().Scan(m => L("  ! " + m));
        foreach (var g in games)
        {
            var bind = repo.Bind(g);
            L($"{g.Name}  [{g.Store}]  {g.Engine}");
            L($"    dir       {g.InstallDir}");
            L($"    anti-cheat {AntiCheatDetector.Describe(g.AntiCheat)}{(g.AntiCheatEvidence.Count > 0 ? "  (" + string.Join("; ", g.AntiCheatEvidence) + ")" : "")}");
            L($"    exes      {g.ExeNames.Count}: {string.Join(", ", g.ExeNames.Take(6))}{(g.ExeNames.Count > 6 ? ", …" : "")}");
            if (bind is null) { L("    profile   none → no settings snapshot for this game"); continue; }
            L($"    profile   {bind.Profile.Id}  files: {string.Join("; ", bind.Files.Select(f => f.Path))}");
            var (cfg, unmapped) = new ConfigReader(bind).Read();
            L($"    settings  {cfg.Count}/{bind.Profile.Settings.Count} readable");
            foreach (var s in bind.Profile.Settings)
                if (cfg.TryGetValue(s.Id, out var l)) L($"      {s.Label,-32} = {s.Levels[l].Label ?? s.Levels[l].Value}");
            foreach (var u in unmapped) L($"      (not touched) {u}");
        }
        return sb.ToString();
    }
}
