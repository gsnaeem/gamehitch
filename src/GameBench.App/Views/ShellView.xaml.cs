using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace GameBench.App;

public partial class ShellView : UserControl
{
    private IInputElement? _before;

    public ShellView()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 1020;
            Responsive.SetCompact(this, compact);
            Rail.Width = compact ? 184 : 208;
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ShellViewModel old) old.PropertyChanged -= OnShell;
            if (e.NewValue is ShellViewModel shell) shell.PropertyChanged += OnShell;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || DataContext is not ShellViewModel { HasDialog: true } shell) return;
            shell.Answer(0); e.Handled = true;
        };
    }

    private void OnShell(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ShellViewModel shell) return;
        if (e.PropertyName == nameof(ShellViewModel.Dialog))
        {
            // behind a question nothing can be reached by keyboard; focus returns where it was afterwards
            Main.IsEnabled = !shell.HasDialog;
            if (shell.HasDialog)
            {
                _before = Keyboard.FocusedElement;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (shell.Dialog is { HasInput: true }) { DialogInput.Focus(); DialogInput.SelectAll(); }
                    else DialogBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                });
            }
            else Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _before?.Focus());
        }
    }

    private void DialogButtonLoaded(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.Tag is string style && TryFindResource(style) is Style s) button.Style = s;
        if (button.DataContext is DialogButton b)
        {
            button.IsCancel = b.Result == 0;
            button.IsDefault = b.Style == "Primary";
        }
    }

    private void DialogButtonClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel shell && ((FrameworkElement)sender).DataContext is DialogButton b) shell.Answer(b.Result);
    }
}
