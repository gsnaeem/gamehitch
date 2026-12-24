using System.Windows.Controls;

namespace GameBench.App;

public static class Menus
{
    public static MenuItem Item(string text, Action run, string? gesture = null)
    {
        var item = new MenuItem { Header = text, InputGestureText = gesture ?? "" };
        item.Click += (_, _) => run();
        return item;
    }
}
