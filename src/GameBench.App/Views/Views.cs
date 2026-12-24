using System.Windows;
using System.Windows.Controls;

namespace GameBench.App;
// Code-behind for views with no behaviour of their own.
public partial class FirstRunView : UserControl { public FirstRunView() => InitializeComponent(); }
public partial class HomeView : UserControl { public HomeView() => InitializeComponent(); }
public partial class CompareView : UserControl
{
    private bool _narrow;
    public CompareView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
    }

    private void Arrange(double width)
    {
        CompareChart.Height = width >= 1600 ? 240 : width >= 1100 ? 190 : 162;
        bool narrow = width < 760;
        if (narrow == _narrow) return;
        _narrow = narrow;
        GapCol.Width = new GridLength(narrow ? 0 : 32);
        RightCol.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(PcPanel, narrow ? 0 : 2);
        Grid.SetRow(PcPanel, narrow ? 1 : 0);
        PcPanel.Margin = new Thickness(0, narrow ? 20 : 0, 0, 0);
    }
}
public partial class RecordingsView : UserControl
{
    public RecordingsView() => InitializeComponent();
    private void MoreClick(object sender, System.Windows.RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (DataContext is ShellViewModel shell && button.DataContext is RecordingRow row) Menus.ForRecording(shell, row, button).IsOpen = true;
    }
}
