using System.Windows;

namespace GameHitch.App;

public sealed class MainWindow : Window
{
    public MainWindow(ShellViewModel shell)
    {
        Title = "GameHitch";
        Width = 1200; Height = 800; MinWidth = 900; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        DataContext = shell;
        Content = new ShellView();
        SetResourceReference(BackgroundProperty, "Bg");
        SourceInitialized += (_, _) => ThemeManager.ColorTitleBar(this);
    }
}
