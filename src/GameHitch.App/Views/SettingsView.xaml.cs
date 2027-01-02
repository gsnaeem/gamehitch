using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace GameHitch.App;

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

    private void TimedTestHotkeyClick(object sender, RoutedEventArgs e) => Model?.StartTimedTestCapture();

    private void TimedTestHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (Model is not { CapturingTimedTest: true } model) return;
        if (e.Key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift) { model.CancelTimedTestCapture(); return; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= ModifierKeys.Windows;
        model.PressTimedTest(key, mods);
        e.Handled = true;
    }

    private void TimedTestHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e) => Model?.CancelTimedTestCapture();

    // letting go of the volume slider, by mouse or key, plays the tone once
    private void VolumeMouseUp(object sender, MouseButtonEventArgs e) => Model?.PlayVolumeTone();

    private void VolumeKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End) Model?.PlayVolumeTone();
    }
}
