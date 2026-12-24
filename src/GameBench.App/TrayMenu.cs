using System.Windows.Controls;
using GameBench.Platform.Recording;

namespace GameBench.App;

/// <summary>What a right click on the tray icon offers.</summary>
public static class TrayMenu
{
    public static ContextMenu Build(ShellViewModel shell, Action open, Action<Page> show, Action latest, Action quit)
    {
        var home = shell.Home;
        var menu = new ContextMenu { MinWidth = 240 };
        string status = home.State == RecorderState.Recording ? "Recording" : shell.RailStatus;
        menu.Items.Add(new MenuItem { Header = $"{status} · {home.HotkeyText}", IsEnabled = false });
        menu.Items.Add(new Separator());

        bool recording = home.State == RecorderState.Recording;
        var toggle = Menus.Item(recording ? "Stop recording" : "Start recording", () => _ = home.ToggleAsync(), home.HotkeyText);
        toggle.IsEnabled = home.State is RecorderState.Ready or RecorderState.Recording;
        menu.Items.Add(toggle);
        var last = Menus.Item("Latest result", latest);
        last.IsEnabled = shell.Library.Latest is not null;
        menu.Items.Add(last);
        menu.Items.Add(Menus.Item("Open GameBench", open));
        menu.Items.Add(new Separator());

        var notice = new MenuItem { Header = "On-screen notice", IsCheckable = true, IsChecked = shell.Settings.NoticeEnabled };
        notice.Click += (_, _) => shell.Settings.NoticeEnabled = notice.IsChecked;
        menu.Items.Add(notice);
        menu.Items.Add(Menus.Item("Settings", () => show(Page.Settings)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Menus.Item("Quit", quit));
        return menu;
    }
}
