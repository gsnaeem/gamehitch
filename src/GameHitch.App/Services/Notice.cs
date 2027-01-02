using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using GameHitch.Core;

namespace GameHitch.App;

/// <summary><see cref="Timer"/> is the simple overlay: the recording dot and the time, nothing else.</summary>
public enum NoticeKind { Recording, Saved, Failed, NoFrames, Countdown, Incomplete, Timer }

public interface INotice
{
    /// <summary>Shows the pill for <see cref="Notice.Dwell"/> and closes it; completes once it is gone.</summary>
    Task ShowAsync(NoticeKind kind, string detail, NoticeCorner corner);
    /// <summary>Shows the pill with an optional second line for <paramref name="dwell"/> and closes it; completes once it is gone.</summary>
    Task ShowAsync(NoticeKind kind, string detail, string? subDetail, TimeSpan dwell, NoticeCorner corner);
    /// <summary>Shows the pill until <see cref="Close"/> or another show call replaces it.</summary>
    void ShowPersistent(NoticeKind kind, string detail, NoticeCorner corner);
    /// <summary>Updates the currently open pill in place without closing or reopening its window.</summary>
    void Update(NoticeKind kind, string detail);
    /// <summary>Shows the full overlay until closed or replaced; updates it in place when a pill is already staying up.</summary>
    void ShowOverlay(OverlayFrame frame, NoticeCorner corner);
    void Close();
}

public sealed class NoNotice : INotice
{
    public Task ShowAsync(NoticeKind kind, string detail, NoticeCorner corner) => Task.CompletedTask;
    public Task ShowAsync(NoticeKind kind, string detail, string? subDetail, TimeSpan dwell, NoticeCorner corner) => Task.CompletedTask;
    public void ShowPersistent(NoticeKind kind, string detail, NoticeCorner corner) { }
    public void Update(NoticeKind kind, string detail) { }
    public void ShowOverlay(OverlayFrame frame, NoticeCorner corner) { }
    public void Close() { }
}

/// <summary>
/// The pill over the game: a small topmost window that ignores the mouse, never takes focus and is not in Alt+Tab.
/// It is a normal window of GameHitch's own (nothing is injected into the game) and is destroyed, not hidden, when done.
/// </summary>
public sealed class Notice : INotice
{
    public static readonly TimeSpan Dwell = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan ResultDwell = TimeSpan.FromSeconds(6);
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

    private Window? _window;
    private NoticePill? _pill;
    private NoticeCorner _corner;
    private PixelRect _area;
    private double _scale;
    private bool _dwelling;                     // the open pill closes itself after a while
    private TaskCompletionSource? _gone;

    public Task ShowAsync(NoticeKind kind, string detail, NoticeCorner corner) => ShowAsync(kind, detail, null, Dwell, corner);

    public Task ShowAsync(NoticeKind kind, string detail, string? subDetail, TimeSpan dwell, NoticeCorner corner)
    {
        var (window, gone) = Open(pill => pill.Set(kind, detail, subDetail), corner);
        _dwelling = true;
        var timer = new DispatcherTimer { Interval = dwell };
        timer.Tick += (_, _) => { timer.Stop(); if (ReferenceEquals(_window, window)) Close(); };
        timer.Start();
        return gone.Task;
    }

    public void ShowPersistent(NoticeKind kind, string detail, NoticeCorner corner) => Open(pill => pill.Set(kind, detail), corner);

    public void ShowOverlay(OverlayFrame frame, NoticeCorner corner)
    {
        if (_window is null || _pill is null || _dwelling) { Open(pill => pill.SetOverlay(frame), corner); return; }
        _pill.SetOverlay(frame);
        Position();
    }

    public void Update(NoticeKind kind, string detail)
    {
        if (_window is null || _pill is null) return;
        _pill.Set(kind, detail);
        Position();
    }

    private (Window Window, TaskCompletionSource Gone) Open(Action<NoticePill> fill, NoticeCorner corner)
    {
        Close();
        _dwelling = false;
        var pill = new NoticePill();
        fill(pill);
        var (area, scale) = Native.ForegroundMonitor();
        var window = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = null, ShowInTaskbar = false, ShowActivated = false,
            Topmost = true, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight, Content = pill,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000, Focusable = false, IsHitTestVisible = false, Title = "GameHitch notice",
        };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            var style = (long)Native.GetWindowLongPtr(handle, GWL_EXSTYLE);
            Native.SetWindowLongPtr(handle, GWL_EXSTYLE, (IntPtr)(style | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE));
        };
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _window = window; _gone = gone; _pill = pill; _corner = corner; _area = area; _scale = scale;
        window.Show();
        Position();
        return (window, gone);
    }

    private void Position()
    {
        if (_window is null || _pill is null) return;
        // measured at the monitor's scale, then placed in physical pixels; the second call settles after a DPI change
        _pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var at = Placement.Position(_area, _pill.DesiredSize.Width, _pill.DesiredSize.Height, _scale, _corner);
        var hwnd = new WindowInteropHelper(_window).Handle;
        for (int i = 0; i < 2; i++) Native.SetWindowPos(hwnd, -1, at.Left, at.Top, at.Width, at.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public void Close()
    {
        var window = _window; _window = null;
        _pill = null;
        window?.Close();
        _gone?.TrySetResult(); _gone = null;
    }
}
