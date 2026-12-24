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
            if (e.OldValue is ShellViewModel old) { old.PropertyChanged -= OnShell; old.Find.PropertyChanged -= OnFind; }
            if (e.NewValue is ShellViewModel shell) { shell.PropertyChanged += OnShell; shell.Find.PropertyChanged += OnFind; }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || DataContext is not ShellViewModel shell) return;
            if (shell.HasDialog) shell.Answer(0);
            else if (shell.Find.IsOpen) shell.Find.Close();
            else return;
            e.Handled = true;
        };
    }

    private bool _finding;
    private IInputElement? _behindFind;

    // the page behind "Find my settings" is out of reach too; focus returns where it was
    private void OnFind(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not ShellViewModel shell || shell.Find.IsOpen == _finding) return;
        _finding = shell.Find.IsOpen;
        if (_finding) _behindFind = Keyboard.FocusedElement;
        Main.IsEnabled = !_finding && !shell.HasDialog;
        if (!_finding) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _behindFind?.Focus());
    }

    private void OnShell(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ShellViewModel shell) return;
        if (e.PropertyName == nameof(ShellViewModel.Dialog))
        {
            // behind a question nothing can be reached by keyboard; focus returns where it was afterwards
            Main.IsEnabled = !shell.HasDialog && !shell.Find.IsOpen;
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
