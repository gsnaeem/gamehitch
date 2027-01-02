using System.Windows.Controls;
using GameHitch.Platform.Recording;

namespace GameHitch.App;

/// <summary>What a right click on the tray icon offers.</summary>
public static class TrayMenu
{
    public static ContextMenu Build(ShellViewModel shell, Action open, Action latest, Action quit)
    {
        var home = shell.Home;
        var menu = new ContextMenu { MinWidth = 240 };
        bool recording = home.State == RecorderState.Recording;
        bool counting = home.IsCountingDown;
        string status = recording ? "Recording" : counting ? "Starting test" : shell.RailStatus;
        menu.Items.Add(new MenuItem { Header = $"{status} · {home.HotkeyText}", IsEnabled = false });
        menu.Items.Add(new Separator());

        var toggle = Menus.Item(counting ? "Cancel timed test" : recording ? "Stop recording" : "Start recording",
                                () => _ = home.ToggleAsync(), home.HotkeyText);
        toggle.IsEnabled = counting || home.State is RecorderState.Ready or RecorderState.Recording;
        menu.Items.Add(toggle);
        var last = Menus.Item("Latest result", latest);
        last.IsEnabled = shell.Library.Latest is not null;
        menu.Items.Add(last);
        menu.Items.Add(Menus.Item("Open GameHitch", open));
        menu.Items.Add(new Separator());

        menu.Items.Add(Menus.Item("Quit", quit));
        return menu;
    }
}
