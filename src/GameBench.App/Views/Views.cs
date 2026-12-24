using System.Windows.Controls;

namespace GameBench.App;
// Code-behind for views with no behaviour of their own.
public partial class FirstRunView : UserControl { public FirstRunView() => InitializeComponent(); }
public partial class HomeView : UserControl { public HomeView() => InitializeComponent(); }
public partial class CompareView : UserControl { public CompareView() => InitializeComponent(); }
public partial class RecordingsView : UserControl
{
    public RecordingsView() => InitializeComponent();
    private void MoreClick(object sender, System.Windows.RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (DataContext is ShellViewModel shell && button.DataContext is RecordingRow row) Menus.ForRecording(shell, row, button).IsOpen = true;
    }
}
