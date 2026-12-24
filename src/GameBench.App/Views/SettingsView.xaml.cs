using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace GameBench.App;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private SettingsViewModel? Model => (DataContext as ShellViewModel)?.Settings;

    private void HotkeyClick(object sender, RoutedEventArgs e) => Model?.StartCapture();

    private void HotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (Model is not { Capturing: true } model) return;
        if (e.Key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift) { model.CancelCapture(); return; }
        // Alt combinations and F10 arrive as "system" keys
        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= ModifierKeys.Windows;
        model.Press(key, mods);
        e.Handled = true;
    }

    private void HotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e) => Model?.CancelCapture();
}
