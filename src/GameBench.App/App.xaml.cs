using System.IO;
using System.Windows;
using GameBench.Platform;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var a = e.Args;

        // Headless modes (no window): used by the installer, by support, by the elevated capture helper and by AI agents.
        // --mcp comes before the single-instance check, so it works whether or not GameBench is running.
        if (a.Length >= 1 && a[0] == McpHost.Argument)
        {
            Shutdown(await Task.Run(McpHost.RunStdioAsync)); return;
        }
        if (a.Length >= 1 && a[0] == "--selfcheck")
        {
            var text = SelfCheck.Run() + HotkeyAndDataReport();
            if (a.Length >= 2) File.WriteAllText(a[1], text); else MessageBox.Show(text, "GameBench self-check");
            Shutdown(0); return;
        }
        if (a.Length >= 1 && a[0] == "--diagnose-capture")
        {
            // Run from an ADMIN terminal to see exactly what PresentMon is allowed to do:  GameBench.exe --diagnose-capture report.txt
            var report = CaptureDiagnostics.Run(AppPaths.PresentMonExe);
            if (a.Length >= 2) File.WriteAllText(a[1], report); else MessageBox.Show(report, "GameBench capture diagnostics");
            Shutdown(0); return;
        }
        if (a.Length >= 3 && a[0] == "--capture-helper")
        {
            int code;
            try { code = await CaptureHelper.RunAsync(a[1], int.Parse(a[2])); }
            catch (Exception ex) { File.AppendAllText(Path.Combine(AppPaths.Logs, "helper.log"), $"{DateTime.Now:o} {ex}\n"); code = 1; }
            Shutdown(code); return;
        }
        // Off-screen render of every screen with throwaway demo data: nothing appears on the user's screen or in their files.
        if (a.Length >= 2 && a[0] == "--screenshot")
        {
            int code = 0;
            try { await Screenshot.RunAsync(a[1], a.Skip(2).ToArray()); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(Directory.CreateDirectory(a[1]).FullName, "error.txt"), ex.ToString()); code = 1; }
            Shutdown(code); return;
        }

        var host = new AppHost(this, background: a.Contains(RunKeyStartup.BackgroundArg));
        await host.StartAsync();
    }

    /// <summary>Part of --selfcheck that needs the UI thread: can the hotkey be registered, and what is stored.</summary>
    private static string HotkeyAndDataReport()
    {
        var sb = new System.Text.StringBuilder();
        var settings = GameBench.Platform.Engine.AppSettings.Load();
        using (var hk = new GlobalHotkey())
        {
            var err = hk.Register(settings.Hotkey);
            sb.AppendLine().AppendLine("== Recording");
            sb.AppendLine($"Hotkey   {settings.Hotkey}  → {(err is null ? "registers OK (released again)" : "PROBLEM: " + err)}");
        }
        try
        {
            var recs = new GameBench.Platform.Recording.RecordingStore().List();
            sb.AppendLine($"Recordings  {recs.Count} in {AppPaths.Recordings}");
            foreach (var r in recs.Take(10)) sb.AppendLine($"    {r.Id}  {r.GameName,-22} {r.Process,-22} {r.DurationSec,6:0} s  {r.Frames,9:N0} frames");
        }
        catch (Exception ex) { sb.AppendLine("Recordings  could not be listed: " + ex.Message); }
        sb.AppendLine($"Settings    max recording {settings.MaxRecordMinutes} min, arm on startup {settings.ArmOnStartup}, goal {settings.Goal}");
        return sb.ToString();
    }
}
