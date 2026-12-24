using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace GameBench.App;

public static class Menus
{
    public static MenuItem Item(string text, Action run, string? gesture = null)
    {
        var item = new MenuItem { Header = text, InputGestureText = gesture ?? "" };
        item.Click += (_, _) => run();
        return item;
    }

    public static ContextMenu ForRecording(ShellViewModel shell, RecordingRow row, UIElement anchor)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Open report", () => shell.OpenReport(row.Meta)));
        menu.Items.Add(Item("Compare with another", () => shell.CompareCommand.Execute(row)));
        menu.Items.Add(Item("Rename", () => shell.RenameCommand.Execute(row)));
        menu.Items.Add(Item("Show files", () => Process.Start("explorer.exe", $"\"{shell.Services.Store.Dir(row.Meta.Id)}\"")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Delete", () => shell.DeleteCommand.Execute(row)));
        return menu;
    }
}
