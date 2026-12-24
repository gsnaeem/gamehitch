using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;

namespace GameBench.App;

public partial class ReportView : UserControl
{
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(nameof(IsCompact), typeof(bool), typeof(ReportView));
    /// <summary>A narrow window: the header loses the pace ruler and the tabs take less room.</summary>
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); private set => SetValue(IsCompactProperty, value); }

    public ReportView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is ShellViewModel shell) shell.Report.Opened += () =>
            {
                Overview.ScrollToTop(); Smoothness.ScrollToTop(); HardwarePage.ScrollToTop(); GameSettings.ScrollToTop(); NotesPage.ScrollToTop();
            };
        };
        PreviewKeyDown += TabKey;
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    private void Arrange(double width)
    {
        IsCompact = width < 900;
        Ruler.Visibility = IsCompact ? Visibility.Collapsed : Visibility.Visible;
        Ruler.Width = width >= 1400 ? 360 : 300;
        Verdict.FontSize = IsCompact ? 19 : 23;
        Verdict.LineHeight = IsCompact ? 24 : 29;
        Page.Margin = IsCompact ? new Thickness(18, 12, 18, 0) : new Thickness(28, 16, 28, 0);
    }

    /// <summary>Left, Right, Home and End on a tab header; Ctrl+Tab from anywhere on the report.</summary>
    private void TabKey(object sender, KeyEventArgs e)
    {
        if (Shell is not { Report.Has: true } shell) return;
        var modifiers = Keyboard.Modifiers;
        if (TabKeys.Next(shell.Report.SelectedTab, Tabs.Items.Count, e.Key, modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Shift),
                         Keyboard.FocusedElement is TabItem) is not int next) return;
        shell.Report.SelectedTab = next;
        ((TabItem)Tabs.Items[next]).Focus();
        e.Handled = true;
    }

    private void CompareClick(object sender, RoutedEventArgs e)
    {
        if (Shell is { Report.Meta: { } meta } shell)
            shell.CompareCommand.Execute(shell.Library.Rows.FirstOrDefault(r => r.Meta.Id == meta.Id));
    }

    private async void CopyForAiClick(object sender, RoutedEventArgs e)
    {
        if (Shell is not { Report.Data: { } data } shell) return;
        try
        {
            var services = shell.Services;
            var id = data.Meta.Id;
            Clipboard.SetText(await Task.Run(() => Sharing.ForAi(services.Store, id, services.Log)));
            shell.ShowToast("Copied. Paste it into your chat assistant.");
        }
        catch (Exception ex)
        {
            shell.Services.Log("Copy for AI failed: " + ex.Message);
            shell.ShowToast("Couldn't copy. Try again.");
        }
    }

    private void MoreClick(object sender, RoutedEventArgs e)
    {
        if (Shell is not { Report.Meta: { } meta } shell) return;
        if (shell.Library.Rows.FirstOrDefault(r => r.Meta.Id == meta.Id) is not { } row) return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        menu.Items.Add(Menus.Item("Rename", () => shell.RenameCommand.Execute(row)));
        menu.Items.Add(Menus.Item("Save as image", () => SaveImage(shell)));
        menu.Items.Add(Menus.Item("Show files", () => Process.Start("explorer.exe", $"\"{shell.Services.Store.Dir(meta.Id)}\"")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Menus.Item("Delete", () => shell.DeleteCommand.Execute(row)));
        menu.IsOpen = true;
    }

    /// <summary>Asks where, then writes the picture there.</summary>
    private async void SaveImage(ShellViewModel shell)
    {
        if (shell.Report.Data is null) return;
        var dialog = new SaveFileDialog { Filter = "PNG image|*.png", FileName = $"{Sharing.FileName(shell.Report.GameName)}-gamebench.png" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var card = ShareCard.For(shell.Report, await shell.Services.HardwareAsync);
            ShareCard.Save(ShareCard.Render(card), dialog.FileName);
            shell.ShowToast("Saved");
        }
        catch (Exception ex)
        {
            shell.Services.Log("Save as image failed: " + ex.Message);
            shell.ShowToast("Couldn't save the image.");
        }
    }
}
