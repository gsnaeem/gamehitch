using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace GameBench.App;

/// <summary>Dark and light, chosen or following Windows, switched while the app runs.</summary>
public static class ThemeManager
{
    private static string _preference = "system";
    private static bool _watching;

    public static bool IsDark { get; private set; } = true;
    /// <summary>Raised after the colours changed; custom drawn controls redraw.</summary>
    public static event Action? Changed;

    public static bool ResolveDark(string? preference, bool windowsUsesLight) =>
        preference?.ToLowerInvariant() switch { "dark" => true, "light" => false, _ => !windowsUsesLight };

    public static bool WindowsUsesLight()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    public static void Apply(string preference)
    {
        _preference = preference;
        Load(ResolveDark(preference, WindowsUsesLight()));
    }

    /// <summary>Follows later changes of the Windows setting while the preference is "system".</summary>
    public static void Watch()
    {
        if (_watching) return;
        _watching = true;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General) Ui.Post(() => Apply(_preference));
        };
    }

    public static void Load(bool dark)
    {
        var app = Application.Current;
        if (app is null) return;
        var source = new Uri($"/GameBench;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative);
        app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = source };
        IsDark = dark;
        foreach (Window w in app.Windows) ColorTitleBar(w);
        Changed?.Invoke();
    }

    public static void ColorTitleBar(Window w)
    {
        var handle = new WindowInteropHelper(w).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        Native.DwmSetWindowAttribute(handle, 20 /* immersive dark mode */, ref dark, sizeof(int));
    }
}
