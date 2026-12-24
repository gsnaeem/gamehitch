using System.Windows.Controls;

namespace GameBench.App;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();
    private void LogChanged(object sender, TextChangedEventArgs e) => ((TextBox)sender).ScrollToEnd();
}
