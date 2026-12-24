using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using GameBench.Platform;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

public sealed class BoolToVisConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type t, object p, CultureInfo c) => (value is true) ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class ZeroToVisibleConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is int n && n == 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var a = e.Args;

        // Headless modes (no window): used by the installer, by support, and by the elevated capture helper.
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

        // Off-screen render of the real window to a PNG, using throwaway demo data: UI verification that never touches the user's screen or data.
        if (a.Length >= 2 && a[0] == "--screenshot")
        {
            await Screenshot.RenderAsync(a[1], page: ArgAfter(a, "--page") ?? "Recordings", compare: a.Contains("--compare"), pick: ArgAfter(a, "--pick"),
                                         scroll: double.TryParse(ArgAfter(a, "--scroll"), out var sc) ? sc : 0);
            Shutdown(0); return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            File.AppendAllText(Path.Combine(AppPaths.Logs, "crash.log"), $"{DateTime.Now:o} {ex.Exception}\n");
            MessageBox.Show(ex.Exception.Message + "\n\nDetails were written to " + Path.Combine(AppPaths.Logs, "crash.log"), "GameBench", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        var instance = SingleInstance.TryAcquire(beforeSignal: () => AllowSetForegroundWindow(-1));
        if (instance is null) { Shutdown(0); return; }              // the running window comes to the front instead
        _instance = instance;

        var services = new AppServices();
        var shell = new ShellViewModel(services);
        var w = new MainWindow { DataContext = shell };
        var gate = new ShutdownGate();
        w.Closing += (_, ev) =>
        {
            if (gate.Done) return;
            ev.Cancel = true; w.IsEnabled = false;
            _ = gate.RunAsync(async () => { await System.Windows.Threading.Dispatcher.Yield(); await services.ShutdownAsync(); },    // never exit from inside Closing
                              () => Shutdown(0), ex => services.Log("Shutdown failed: " + ex), TimeSpan.FromMinutes(3));
        };
        w.Show();
        instance.Listen(() => Dispatcher.BeginInvoke(() => BringToFront(w)));
        var scan = services.RescanAsync();
        _ = RefreshAfterRecoveryAsync(services, shell, scan);
        // The one admin prompt happens now, with the app on screen — never in the middle of a game.
        if (services.Settings.ArmOnStartup) await shell.Recorder.ArmAsync();
        await scan;
    }

    private SingleInstance? _instance;                              // held until the process ends

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    private static void BringToFront(Window w)
    {
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        w.Topmost = true; w.Topmost = false;
    }

    private static async Task RefreshAfterRecoveryAsync(AppServices services, ShellViewModel shell, Task scan)
    {
        if (await services.RecoverRecordingsAsync(scan) > 0) shell.Recordings.Reload();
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

    private static string? ArgAfter(string[] a, string name) => a.SkipWhile(x => x != name).Skip(1).FirstOrDefault();
}
