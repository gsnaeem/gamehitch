using System.Windows;
using System.Windows.Controls;

namespace GameHitch.App;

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
        Fill.MaxFill = narrow ? double.PositiveInfinity : 940;
        if (narrow == _narrow) return;
        _narrow = narrow;
        Grid.SetRow(PcPanel, narrow ? 1 : 0);
        Grid.SetColumn(PcPanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(PcPanel, narrow ? 2 : 1);
        Grid.SetRow(LoadingNote, narrow ? 2 : 1);
        Grid.SetRow(TryPanel, narrow ? 3 : 2);
        PcPanel.Margin = new Thickness(narrow ? 0 : 20, narrow ? 8 : 0, 0, 0);
        PcPanel.Padding = narrow ? new Thickness(0) : new Thickness(16, 12, 16, 12);
        if (narrow) { PcPanel.Background = null; PcPanel.BorderThickness = new Thickness(0); }
        else { PcPanel.ClearValue(Border.BackgroundProperty); PcPanel.ClearValue(Border.BorderThicknessProperty); }
        Meters.ItemTemplate = (DataTemplate)Resources[narrow ? "Narrow" : "Wide"];
        Meters.ItemsPanel = new ItemsPanelTemplate(narrow ? Factory() : new FrameworkElementFactory(typeof(StackPanel)));
        TryPanel.Padding = new Thickness(16, narrow ? 8 : 10, 16, narrow ? 8 : 10);
        TryPanel.Margin = new Thickness(0, narrow ? 10 : 12, 0, 0);

        static FrameworkElementFactory Factory()
        {
            var grid = new FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.UniformGrid));
            grid.SetValue(System.Windows.Controls.Primitives.UniformGrid.RowsProperty, 1);
            return grid;
        }
    }
}

public partial class LimitTab : UserControl
{
    private bool _narrow;

    public LimitTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
    }

    public void ScrollToTop() => Scroll.ScrollToTop();

    private void Arrange(double width)
    {
        bool narrow = width < 760;
        if (narrow == _narrow) return;
        _narrow = narrow;
        // narrow: the settings go under the numbers
        Grid.SetRow(EasingPanel, narrow ? 1 : 0);
        Grid.SetColumn(EasingPanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(EasingPanel, narrow ? 2 : 1);
        Grid.SetColumnSpan(EvidencePanel, narrow ? 2 : 1);
        EvidencePanel.Margin = new Thickness(0, 0, narrow ? 0 : 24, 0);
        EasingPanel.Margin = new Thickness(0, narrow ? 16 : 0, 0, 0);
    }
}

public partial class SmoothnessTab : UserControl
{
    private bool _narrow;

    public SmoothnessTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
    }

    public void ScrollToTop() => Scroll.ScrollToTop();

    private void Arrange(double width)
    {
        bool narrow = width < 760;
        Fill.MaxFill = narrow ? double.PositiveInfinity : 940;
        if (narrow == _narrow) return;
        _narrow = narrow;
        if (narrow)
        {
            StatsSpacer.Width = new GridLength(0);
            StatsCol.Width = new GridLength(0);
            Grid.SetRow(StatsPanel, 1);
            Grid.SetColumn(StatsPanel, 0);
            Grid.SetColumnSpan(StatsPanel, 3);
            StatsPanel.BorderThickness = new Thickness(0, 1, 0, 0);
            StatsPanel.Padding = new Thickness(0, 12, 0, 0);
            StatsPanel.Margin = new Thickness(0, 10, 0, 0);
        }
        else
        {
            StatsSpacer.Width = new GridLength(28);
            StatsCol.Width = GridLength.Auto;
            Grid.SetRow(StatsPanel, 0);
            Grid.SetColumn(StatsPanel, 2);
            Grid.SetColumnSpan(StatsPanel, 1);
            StatsPanel.BorderThickness = new Thickness(1, 0, 0, 0);
            StatsPanel.Padding = new Thickness(24, 2, 0, 2);
            StatsPanel.Margin = new Thickness(0);
        }
    }
}

public partial class HardwareTab : UserControl
{
    public HardwareTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Fill.MaxFill = e.NewSize.Width < 760 ? double.PositiveInfinity : 880;
    }

    public void ScrollToTop() => Scroll.ScrollToTop();
}

public partial class GameSettingsTab : UserControl
{
    public GameSettingsTab()
    {
        InitializeComponent();
        SizeChanged += (_, e) => SideColumn.Width = new GridLength(e.NewSize.Width < 760 ? 220 : e.NewSize.Width >= 1400 ? 340 : 280);
    }

    public void ScrollToTop() { Scroll.ScrollToTop(); SideScroll.ScrollToTop(); }
}
