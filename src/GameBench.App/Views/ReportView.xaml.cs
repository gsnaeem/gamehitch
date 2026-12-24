using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;

namespace GameBench.App;

public partial class ReportView : UserControl
{
    public ReportView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        DataContextChanged += (_, e) =>
        {
            // a newly opened recording starts at the top
            if (e.NewValue is ShellViewModel shell)
                shell.PropertyChanged += (_, p) => { if (p.PropertyName == nameof(ShellViewModel.Page)) Scroll.ScrollToTop(); };
        };
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    /// <summary>Narrow windows move "what's holding it back" to its own row and drop button words.</summary>
    private void Arrange(double width)
    {
        bool narrow = width < 880;
        Grid.SetRow(LimitCell, narrow ? 1 : 0);
        Grid.SetColumn(LimitCell, narrow ? 0 : 3);
        Grid.SetColumnSpan(LimitCell, narrow ? 3 : 1);
        LimitColumn.Width = narrow ? new GridLength(0) : new GridLength(1.9, GridUnitType.Star);
        LimitCell.BorderThickness = new Thickness(narrow ? 0 : 1, 0, 0, 0);
        LimitCell.Padding = new Thickness(narrow ? 0 : 18, 0, 0, 0);
        LimitCell.Margin = new Thickness(0, narrow ? 12 : 0, 0, 0);
        CompareText.Visibility = ShareText.Visibility = width < 780 ? Visibility.Collapsed : Visibility.Visible;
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

    private async void ShareClick(object sender, RoutedEventArgs e)
    {
        if (Shell is not { Report.Data: not null } shell) return;
        try
        {
            var hardware = await shell.Services.HardwareAsync;
            var card = ShareCard.For(shell.Report, hardware);
            new ShareWindow(ShareCard.Render(card), shell.Report.GameName) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
        catch (Exception ex)
        {
            shell.Services.Log("Share image failed: " + ex.Message);
            shell.ShowToast("Couldn't make the image.");
        }
    }

    private void MoreClick(object sender, RoutedEventArgs e)
    {
        if (Shell is not { Report.Meta: { } meta } shell) return;
        if (shell.Library.Rows.FirstOrDefault(r => r.Meta.Id == meta.Id) is not { } row) return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        menu.Items.Add(Menus.Item("Rename", () => shell.RenameCommand.Execute(row)));
        menu.Items.Add(Menus.Item("Show files", () => OpenFolderClick(sender, e)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Menus.Item("Delete", () => shell.DeleteCommand.Execute(row)));
        menu.IsOpen = true;
    }

    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (Shell is { Report.Meta: { } meta } shell) Process.Start("explorer.exe", $"\"{shell.Services.Store.Dir(meta.Id)}\"");
    }

    private void ExportClick(object sender, RoutedEventArgs e)
    {
        if (Shell is not { Report.Meta: { } meta } shell) return;
        var dialog = new SaveFileDialog { Filter = "CSV file|*.csv", FileName = $"{Sharing.FileName(shell.Report.GameName)}-frames.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try { File.Copy(shell.Services.Store.CsvPath(meta.Id), dialog.FileName, true); shell.ShowToast("Saved"); }
        catch (Exception ex) { shell.Services.Log("Export failed: " + ex.Message); shell.ShowToast("Couldn't save the file."); }
    }
}
