using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameBench.App;

/// <summary>The icon next to the clock, through the Windows shell API directly (no extra package).</summary>
public sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8000 + 1, WM_LBUTTONUP = 0x0202, WM_CONTEXTMENU = 0x007B, NIN_KEYSELECT = 0x0401;
    private const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_SHOWTIP = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize; public IntPtr hWnd; public int uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconFromResourceEx(byte[] bits, int size, bool icon, int version, int cx, int cy, int flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private readonly HwndSource _window;
    private readonly int _taskbarCreated;
    private readonly Func<ContextMenu> _menu;
    private readonly Action _open;
    private IntPtr _icon;
    private bool _recording;
    private string _tip = "GameBench";

    public TrayIcon(Func<ContextMenu> menu, Action open)
    {
        _menu = menu; _open = open;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        // a hidden top level window (not message only): Explorer's "taskbar restarted" broadcast must reach it
        _window = new HwndSource(new HwndSourceParameters("GameBenchTray") { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 });
        _window.AddHook(Handle);
        _icon = CreateIcon(false);
        Send(NIM_ADD);
        var data = Data(); data.uVersion = 4; Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    public void Update(bool recording, string tip)
    {
        if (recording != _recording)
        {
            _recording = recording;
            var old = _icon; _icon = CreateIcon(recording);
            _tip = tip; Send(NIM_MODIFY);
            DestroyIcon(old);
        }
        else if (tip != _tip) { _tip = tip; Send(NIM_MODIFY); }
    }

    private NotifyIconData Data() => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(), hWnd = _window.Handle, uID = 1, uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
        uCallbackMessage = CallbackMessage, hIcon = _icon, szTip = _tip, szInfo = "", szInfoTitle = "",
    };

    private void Send(int message) { var data = Data(); Shell_NotifyIcon(message, ref data); }

    public enum Click { None, Open, Menu }

    /// <summary>What an icon message asks for. With version 4 icons one right click sends WM_RBUTTONUP and then WM_CONTEXTMENU:
    /// only the second may open the menu, or it opens twice.</summary>
    public static Click ClickFor(int message) => message switch
    {
        WM_LBUTTONUP or NIN_KEYSELECT => Click.Open,
        WM_CONTEXTMENU => Click.Menu,
        _ => Click.None,
    };

    private IntPtr Handle(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated) { Send(NIM_ADD); var d = Data(); d.uVersion = 4; Shell_NotifyIcon(NIM_SETVERSION, ref d); return IntPtr.Zero; }
        if (msg != CallbackMessage) return IntPtr.Zero;
        handled = true;
        switch (ClickFor((int)((long)lParam & 0xFFFF)))
        {
            case Click.Open: _open(); break;
            case Click.Menu:
                OpenMenu(_menu(), _window.Handle);
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>Opens the menu at the mouse. The hidden owner window comes to the front first, or the menu would not close on a
    /// click elsewhere. The menu's own window must not be brought to the front after that: WPF then drops the mouse capture
    /// and the menu closes at once.</summary>
    public static void OpenMenu(ContextMenu menu, IntPtr owner)
    {
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        Native.SetForegroundWindow(owner);
        menu.IsOpen = true;
        menu.Focus();                                              // for Esc and the arrow keys
    }

    private static IntPtr CreateIcon(bool recording)
    {
        int size = Math.Max(16, GetSystemMetrics(49 /* small icon width */));
        var png = Png(Draw(size, recording));
        return CreateIconFromResourceEx(png, png.Length, true, 0x00030000, size, size, 0);
    }

    /// <summary>The brand mark at any size, with a red dot while recording.</summary>
    public static BitmapSource Draw(int size, bool recording)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            double s = size / 24.0;
            dc.PushTransform(new ScaleTransform(s, s));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x14, 0x17, 0x1B)), null, new Rect(0, 0, 24, 24), 6, 6);
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x32, 0xC7, 0xA8)), 2.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            dc.DrawGeometry(null, pen, Geometry.Parse("M4.5,15.3 L8.7,10.2 12,13.6 17,7 19.5,9.5"));
            if (recording) dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xF2, 0x6D, 0x6D)), new Pen(Brushes.White, 1.2), new Point(17.5, 17.5), 5.5, 5.5);
            dc.Pop();
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static byte[] Png(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new System.IO.MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public void Dispose()
    {
        var data = Data();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        DestroyIcon(_icon);
        _window.Dispose();
    }
}
