using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using GameHitch.Core;
using GameHitch.Platform;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

/// <summary>The running app: one instance, the window, the tray icon, and getting in and out cleanly.</summary>
internal sealed class AppHost
{
    private readonly Application _app;
    private readonly bool _background;
    private readonly ShutdownGate _gate = new();
    private SingleInstance? _instance;
    private AppServices _services = null!;
    private ShellViewModel _shell = null!;
    private MainWindow _window = null!;
    private TrayIcon? _tray;
    private bool _quitting, _closeQuestionOpen;

    public AppHost(Application app, bool background) { _app = app; _background = background; }

    public async Task StartAsync()
    {
        // started with Windows while already running: say nothing, and above all don't pop the window up
        if (_background && Mutex.TryOpenExisting(@"Local\GameHitch.instance", out var running)) { running.Dispose(); _app.Shutdown(0); return; }
        _instance = SingleInstance.TryAcquire(beforeSignal: () => Native.AllowSetForegroundWindow(-1));
        if (_instance is null) { _app.Shutdown(0); return; }                 // the running window comes to the front instead

        _app.DispatcherUnhandledException += OnCrash;
        _services = new AppServices();
        ThemeManager.Apply(_services.Settings.Theme);
        ThemeManager.Watch();
        _shell = new ShellViewModel(_services, new Notice());
        _window = new MainWindow(_shell);
        _shell.WindowActive = () => _window.IsVisible && _window.IsActive;
        _shell.Home.RunningAntiCheatGame = RunningAntiCheatGame;
        _shell.Home.RestartRequested += () => _ = QuitAsync(restart: true);

        _window.Closing += OnClosing;
        _window.Activated += (_, _) => _ = _shell.LookForChangesAsync();
        _window.IsVisibleChanged += (_, _) => TrackVisibility();
        _window.StateChanged += (_, _) => TrackVisibility();
        _app.SessionEnding += (_, _) =>
        {
            _quitting = true;
            // best effort: an unfinished recording is also picked up at the next start
            if (_services.Recorder.State == RecorderState.Recording) _ = _services.Recorder.StopAsync();
        };

        _tray = new TrayIcon(() => TrayMenu.Build(_shell, Show, ShowLatest, () => _ = AskQuitAsync()), Show);
        _shell.Home.StateChanged += UpdateTray;
        UpdateTray();
        _instance.Listen(() => _app.Dispatcher.BeginInvoke(Show));

        bool firstRun = !_services.Settings.FirstRunDone;
        if (firstRun && !_background) _shell.Go(Page.FirstRun);
        if (!_background) _window.Show();
        TrackVisibility();

        _ = KeepListFreshAsync();                                             // only now that the window or tray is there
        var changes = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        changes.Tick += (_, _) => { if (_window.IsVisible && _window.WindowState != WindowState.Minimized) _ = _shell.LookForChangesAsync(); };
        changes.Start();
        var scan = _services.RescanAsync();
        _ = LoadAsync(scan);
        _ = _services.HardwareAsync.ContinueWith(_ => Ui.Post(_shell.HardwareArrived), TaskScheduler.Default);

        // the Windows prompt, if any, happens now with the window on screen: never in the middle of a game, never from the tray
        if (PermissionRules.ShouldPrepareOnLaunch(_services.Outside.Direct(), _background, !firstRun, _services.Settings.ArmOnStartup, Native.FullScreenAppRunning()))
            await _shell.Home.PrepareAsync();
    }

    /// <summary>The list of settings locations, looked at now and then while nothing is being recorded.</summary>
    private async Task KeepListFreshAsync()
    {
        var wait = TimeSpan.FromSeconds(20);
        while (!_quitting)
        {
            await Task.Delay(wait);
            wait = TimeSpan.FromHours(1);
            // not before the first-run screen, which says what is downloaded, has been passed
            if (!_quitting && _services.Settings.FirstRunDone && !_services.Measuring) await _services.RefreshCatalogueAsync();
        }
    }

    private async Task LoadAsync(Task scan)
    {
        try
        {
            await _shell.Library.ReloadAsync();
            await scan;
            if (await _services.RecoverRecordingsAsync(scan) > 0) await _shell.Library.ReloadAsync();
            await _shell.Changes.CheckKeptAsync();                            // a game may have closed while GameHitch wasn't running
        }
        catch (Exception ex) { _services.Log("Loading the library failed: " + ex.Message); }
    }

    private void Show()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true; _window.Topmost = false;
    }

    private void ShowLatest()
    {
        if (_shell.Library.Latest is { } row) _shell.OpenReport(row.Meta);
        Show();
    }

    private void TrackVisibility() => _shell.Home.Visible = _window.IsVisible && _window.WindowState != WindowState.Minimized;

    private void UpdateTray()
    {
        bool recording = _shell.Home.State == RecorderState.Recording;
        _tray?.Update(recording, recording ? "GameHitch · Recording" : $"GameHitch · {_shell.RailStatus}");
    }

    /// <summary>A running game with anti-cheat, by comparing names in the task list. No handle to the game is opened.</summary>
    private string? RunningAntiCheatGame()
    {
        try
        {
            var protectedGames = _services.Games.Where(g => g.AntiCheat is not (AntiCheatKind.None or AntiCheatKind.Unknown)).ToList();
            if (protectedGames.Count == 0) return null;
            var names = Process.GetProcesses().Select(p => { using (p) return p.ProcessName; }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return protectedGames.FirstOrDefault(g => g.ExeNames.Any(x => names.Contains(Path.GetFileNameWithoutExtension(x))))?.Name;
        }
        catch (Exception ex) { _services.Log("Looking for running games failed: " + ex.Message); return null; }
    }

    // ---- closing and quitting ----------------------------------------------------------------------------------------
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_gate.Done || _quitting) return;
        e.Cancel = true;                                      // the X only puts GameHitch away
        if (_services.Settings.TrayHintShown) { _window.Hide(); return; }
        if (_closeQuestionOpen) return;
        _closeQuestionOpen = true;
        _ = _shell.Ask(Dialogs.KeepsRunning(_shell.Home.HotkeyText)).ContinueWith(t => _app.Dispatcher.BeginInvoke(() =>
        {
            _closeQuestionOpen = false;
            if (t.Result == 0) return;
            _services.Settings.TrayHintShown = true; _services.Settings.Save();
            if (t.Result == 2) _ = AskQuitAsync(); else _window.Hide();
        }), TaskScheduler.Default);
    }

    private async Task AskQuitAsync()
    {
        if (_services.Recorder.State is RecorderState.Starting or RecorderState.Recording)
        {
            Show();
            int answer = await _shell.Ask(Dialogs.QuitWhileRecording());
            if (answer != 1) return;
        }
        await QuitAsync(restart: false);
    }

    private async Task QuitAsync(bool restart)
    {
        _quitting = true;
        _window.IsEnabled = false;
        await _gate.RunAsync(
            async () => { await Dispatcher.Yield(); await _services.ShutdownAsync(); },
            () =>
            {
                _tray?.Dispose();
                _instance?.Dispose();                          // released first, so the new copy can take over
                if (restart && Environment.ProcessPath is { } exe)
                {
                    try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); }
                    catch (Exception ex) { _services.Log("Restart failed: " + ex.Message); }
                }
                _app.Shutdown(0);
            },
            ex => _services.Log("Shutdown failed: " + ex), TimeSpan.FromMinutes(3));
    }

    private void OnCrash(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var file = Path.Combine(AppPaths.Logs, "crash.log");
        try { File.AppendAllText(file, $"{DateTime.Now:o} {e.Exception}\n"); } catch { }
        MessageBox.Show($"{Plain.Error(e.Exception.Message)}\n\nDetails were written to {file}", "GameHitch", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
