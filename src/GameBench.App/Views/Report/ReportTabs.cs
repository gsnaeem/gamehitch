using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace GameBench.App;

// Each tab only lays itself out again when the window is narrow; everything else is in its XAML.

public partial class OverviewTab : UserControl
{
    private bool _narrow;

    public OverviewTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
    }

    public void ScrollToTop() => Scroll.ScrollToTop();

    private void Arrange(double width)
    {
        bool narrow = width < 760;
        SideColumn.Width = new GridLength(narrow ? 0 : width >= 1400 ? 320 : 264);
        Fill.MaxFill = narrow ? double.PositiveInfinity : 680;
        if (narrow == _narrow) return;
        _narrow = narrow;
        Grid.SetRow(PcPanel, narrow ? 1 : 0);
        Grid.SetColumn(PcPanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(PcPanel, narrow ? 2 : 1);
        Grid.SetRow(TryPanel, narrow ? 2 : 1);
        PcPanel.Margin = new Thickness(narrow ? 0 : 20, narrow ? 8 : 0, 0, 0);
        PcPanel.Padding = narrow ? new Thickness(0) : new Thickness(16, 12, 16, 12);
        if (narrow) { PcPanel.Background = null; PcPanel.BorderThickness = new Thickness(0); }
        else { PcPanel.ClearValue(Border.BackgroundProperty); PcPanel.ClearValue(Border.BorderThicknessProperty); }
        Meters.ItemTemplate = (DataTemplate)Resources[narrow ? "Narrow" : "Wide"];
        Meters.ItemsPanel = new ItemsPanelTemplate(narrow ? Factory() : new FrameworkElementFactory(typeof(StackPanel)));
        MetersNote.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        TryPanel.Padding = new Thickness(16, narrow ? 8 : 12, 16, narrow ? 8 : 12);
        TryPanel.Margin = new Thickness(0, narrow ? 10 : 12, 0, 0);

        static FrameworkElementFactory Factory()
        {
            var grid = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.UniformGrid));
            grid.SetValue(System.Windows.Controls.Primitives.UniformGrid.ColumnsProperty, 4);
            return grid;
        }
    }
}

public partial class SmoothnessTab : UserControl
{
    private bool _narrow;

    public SmoothnessTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        // clicking the row already chosen, or Enter on it, goes back to that moment after zooming elsewhere
        List.PreviewMouseLeftButtonUp += (_, e) => { if (e.OriginalSource is DependencyObject o && ItemsControl.ContainerFromElement(List, o) is ListBoxItem item) Choose(item); };
        List.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem item) { Choose(item); e.Handled = true; } };
        DataContextChanged += (_, _) => Follow();
        // showing the chosen row must not scroll a narrow window past the chart and the strip
        Side.RequestBringIntoView += (_, e) => { if (!List.IsKeyboardFocusWithin) e.Handled = true; };
    }

    public void ScrollToTop() => Scroll.ScrollToTop();

    private ReportViewModel? _followed;

    /// <summary>A stutter chosen elsewhere (a diamond on Overview) is scrolled into view in the list.</summary>
    private void Follow()
    {
        if (_followed is not null) _followed.PropertyChanged -= Changed;
        _followed = DataContext as ReportViewModel;
        if (_followed is not null) _followed.PropertyChanged += Changed;
        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ReportViewModel.SelectedStutter) && _followed?.SelectedStutter is { } row) List.ScrollIntoView(row);
        }
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        if (List?.SelectedItem is { } row) Dispatcher.BeginInvoke(() => List.ScrollIntoView(row));
    }

    private void Choose(ListBoxItem item)
    {
        if (DataContext is ReportViewModel report && item.DataContext is StutterRow row) report.ChooseStutter(row.Time);
    }

    /// <summary>In a narrow window the list goes under the strip, and how long frames took goes last.</summary>
    private void Arrange(double width)
    {
        bool narrow = width < 760;
        SideColumn.Width = new GridLength(narrow ? 0 : width >= 1400 ? 420 : 344);
        Fill.MaxFill = narrow ? double.PositiveInfinity : 800;
        if (narrow == _narrow) return;
        _narrow = narrow;
        var root = (Grid)Content;
        if (narrow) { root.Children.Remove(Side); Main.Children.Add(Side); }
        else { Main.Children.Remove(Side); root.Children.Add(Side); }
        Grid.SetColumn(Side, narrow ? 0 : 1);
        Grid.SetRow(Side, narrow ? 2 : 0);
        Side.Margin = new Thickness(narrow ? 0 : 20, narrow ? 4 : 0, narrow ? 0 : 0, narrow ? 0 : 14);
        Side.MaxHeight = narrow ? 270 : double.PositiveInfinity;
    }
}

public partial class HardwareTab : UserControl
{
    public HardwareTab() => InitializeComponent();
    public void ScrollToTop() => Scroll.ScrollToTop();
}

public partial class GameSettingsTab : UserControl
{
    public GameSettingsTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => SideColumn.Width = new GridLength(e.NewSize.Width < 760 ? 230 : e.NewSize.Width >= 1400 ? 420 : 320);
    }

    public void ScrollToTop() { Scroll.ScrollToTop(); SideScroll.ScrollToTop(); }
}

public partial class NotesTab : UserControl
{
    public NotesTab() => InitializeComponent();
    public void ScrollToTop() => Scroll.ScrollToTop();
}
