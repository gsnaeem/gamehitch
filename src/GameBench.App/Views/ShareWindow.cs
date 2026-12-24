using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GameBench.App;

/// <summary>Preview of the share picture with Save and Copy.</summary>
public sealed class ShareWindow : Window
{
    public ShareWindow(BitmapSource image, string gameName)
    {
        Title = "Share as image";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Body(image, gameName, this);
        SetResourceReference(BackgroundProperty, "Surface");
        SourceInitialized += (_, _) => ThemeManager.ColorTitleBar(this);
    }

    /// <summary>The dialog's content, also used by the off-screen screenshots.</summary>
    public static FrameworkElement Body(BitmapSource image, string gameName, Window? window)
    {
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = "Only the game name, your numbers and your PC parts are shown." };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Text3");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var save = new Button { Content = "Save…", Margin = new Thickness(0, 0, 8, 0) };
        save.Click += (_, _) =>
        {
            var dialog = new SaveFileDialog { Filter = "PNG image|*.png", FileName = $"{Sharing.FileName(gameName)}-gamebench.png" };
            if (dialog.ShowDialog(window) != true) return;
            try { ShareCard.Save(image, dialog.FileName); status.Text = "Saved."; }
            catch (Exception ex) { status.Text = "Couldn't save: " + Plain.Error(ex.Message); }
        };
        var copy = new Button { Content = "Copy image", IsDefault = true };
        copy.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetImage(image); status.Text = "Copied."; }
            catch (Exception) { status.Text = "Couldn't copy. Try again."; }
        };
        var close = new Button { Content = "Close", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        close.Click += (_, _) => window?.Close();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(save); buttons.Children.Add(copy); buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        bar.Children.Add(buttons); bar.Children.Add(status);

        var preview = new Image { Source = image, Width = 720, Height = 378 };
        AutomationProperties.SetName(preview, "Preview of the image");
        var frame = new Border { BorderThickness = new Thickness(1), Child = preview };
        frame.SetResourceReference(Border.BorderBrushProperty, "Border");
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(frame); panel.Children.Add(bar);
        var root = new Border { Child = panel };
        root.SetResourceReference(Border.BackgroundProperty, "Surface");
        return root;
    }
}
