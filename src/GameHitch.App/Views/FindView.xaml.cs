using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace GameHitch.App;

public partial class FindView : UserControl
{
    public FindView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ShellViewModel old) old.Find.PropertyChanged -= OnStep;
            if (e.NewValue is ShellViewModel shell) shell.Find.PropertyChanged += OnStep;
        };
    }

    // each step starts with the keyboard on its first button
    private void OnStep(object? sender, PropertyChangedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (sender is FindViewModel { IsOpen: true }) MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        });
}
