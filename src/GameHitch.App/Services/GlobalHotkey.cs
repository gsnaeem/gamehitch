using System.Runtime.InteropServices;
using System.Windows.Interop;
using GameHitch.Platform.Telemetry;

namespace GameHitch.App;

public interface IHotkey : IDisposable
{
    event Action? Pressed;
    string? Current { get; }
    /// <summary>Registers (or re-registers) the hotkey. Returns an error message, or null on success.</summary>
    string? Register(string hotkey);
    void Unregister();
}

/// <summary>
/// One persistent global hotkey (RegisterHotKey on a message-only window).
/// RegisterHotKey is a plain user32 API: it hooks nothing and injects nothing into any game.
/// </summary>
public sealed class GlobalHotkey : IHotkey
{
    private const int WM_HOTKEY = 0x0312, Id = 0x6B01;
    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private HwndSource? _src;
    private bool _registered;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public event Action? Pressed;
    public string? Current { get; private set; }

    public string? Register(string hotkey)
    {
        Unregister();
        if (!HotkeyParser.TryParse(hotkey, out var spec, out var error)) return error;
        _src ??= CreateWindow();
        if (!RegisterHotKey(_src.Handle, Id, spec.Modifiers, spec.VirtualKey))
        {
            int err = Marshal.GetLastWin32Error();
            return err == 1409 ? $"{spec.Display} is already used by another program." : $"Could not register {spec.Display} (Windows error {err}).";
        }
        _registered = true; Current = spec.Display;
        return null;
    }

    private HwndSource CreateWindow()
    {
        var src = new HwndSource(new HwndSourceParameters("GameHitchHotkey") { ParentWindow = HWND_MESSAGE, Width = 0, Height = 0 });
        src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == Id) { handled = true; Pressed?.Invoke(); }
            return IntPtr.Zero;
        });
        return src;
    }

    public void Unregister()
    {
        if (_registered && _src is not null) UnregisterHotKey(_src.Handle, Id);
        _registered = false; Current = null;
    }

    public void Dispose() { Unregister(); _src?.Dispose(); _src = null; }
}

/// <summary>No-op hotkey used when tests replace the primary hotkey without supplying a second one.</summary>
public sealed class NoHotkey : IHotkey
{
    public event Action? Pressed { add { } remove { } }
    public string? Current { get; private set; }
    public string? Register(string hotkey) { Current = hotkey; return null; }
    public void Unregister() => Current = null;
    public void Dispose() { }
}

/// <summary>Runs periodic ticks on the WPF dispatcher thread for countdown and notice timers.</summary>
public sealed class DispatcherTickSource : GameHitch.Core.ITickSource
{
    private readonly System.Windows.Threading.DispatcherTimer _timer = new();
    public event Action? Tick;

    public DispatcherTickSource() => _timer.Tick += (_, _) => Tick?.Invoke();

    public void Start(TimeSpan interval)
    {
        _timer.Interval = interval;
        if (!_timer.IsEnabled) _timer.Start();
    }

    public void Stop() => _timer.Stop();
    public void Dispose() => _timer.Stop();
}
