using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace GameHitch.App;

public partial class ReportView : UserControl
{
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(nameof(IsCompact), typeof(bool), typeof(ReportView));
    /// <summary>A narrow window: tighter margins and tab padding.</summary>
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); private set => SetValue(IsCompactProperty, value); }

    public ReportView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is ShellViewModel shell) shell.Report.Opened += () =>
            {
                Overview.ScrollToTop(); LimitPage.ScrollToTop(); Smoothness.ScrollToTop(); HardwarePage.ScrollToTop(); GameSettings.ScrollToTop();
            };
        };
        PreviewKeyDown += TabKey;
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    private void Arrange(double width)
    {
        IsCompact = width < 900;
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
            Clipboard.SetText(await Task.Run(() => Sharing.ForAi(services.Store, id, services.Tuning, services.Log)));
            shell.ShowToast("Copied. Paste it into your chat assistant.");
        }
        catch (Exception ex)
        {
            shell.Services.Log("Copy for AI failed: " + ex.Message);
            shell.ShowToast("Couldn't copy. Try again.");
        }
    }

    private void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (Shell is { Report.Meta: { } meta } shell)
            shell.DeleteCommand.Execute(shell.Library.Rows.FirstOrDefault(r => r.Meta.Id == meta.Id));
    }
}
