using System.Media;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using GameBench.Platform.Telemetry;

namespace GameBench.App;

public enum Cue { Started, Stopped, Saved, Error }

/// <summary>
/// One persistent global hotkey (RegisterHotKey on a message-only window) plus audible cues — the game is full-screen, so sound is the feedback.
/// RegisterHotKey is a plain user32 API: it hooks nothing and injects nothing into any game.
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312, Id = 0x6B01;
    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private HwndSource? _src;
    private bool _registered;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public event Action? Pressed;
    public string? Current { get; private set; }

    /// <summary>Registers (or re-registers) the hotkey. Returns an error message, or null on success.</summary>
    public string? Register(string hotkey)
    {
        Unregister();
        if (!HotkeyParser.TryParse(hotkey, out var spec, out var error)) return error;
        _src ??= CreateWindow();
        if (!RegisterHotKey(_src.Handle, Id, spec.Modifiers, spec.VirtualKey))
        {
            int err = Marshal.GetLastWin32Error();
            return err == 1409 ? $"{spec.Display} is already used by another program — pick a different hotkey in Settings."
                               : $"Could not register {spec.Display} (Windows error {err}).";
        }
        _registered = true; Current = spec.Display;
        return null;
    }

    private HwndSource CreateWindow()
    {
        var src = new HwndSource(new HwndSourceParameters("GameBenchHotkey") { ParentWindow = HWND_MESSAGE, Width = 0, Height = 0 });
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

    public static void Play(Cue cue)
    {
        try
        {
            switch (cue)
            {
                case Cue.Started: SystemSounds.Asterisk.Play(); break;
                case Cue.Stopped: SystemSounds.Exclamation.Play(); break;
                case Cue.Saved: SystemSounds.Beep.Play(); break;
                default: SystemSounds.Hand.Play(); break;
            }
        }
        catch { /* no audio device */ }
    }

    public void Dispose() { Unregister(); _src?.Dispose(); _src = null; }
}
