using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

namespace GameBench.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); return true;
    }
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    /// <summary>Every property may have changed.</summary>
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public sealed class RelayCommand : ICommand
{
    private readonly Func<object?, Task> _run; private readonly Func<bool>? _can;
    public RelayCommand(Func<Task> run, Func<bool>? can = null) : this(_ => run(), can) { }
    public RelayCommand(Action run, Func<bool>? can = null) : this(_ => { run(); return Task.CompletedTask; }, can) { }
    public RelayCommand(Action<object?> run, Func<bool>? can = null) : this(p => { run(p); return Task.CompletedTask; }, can) { }
    public RelayCommand(Func<object?, Task> run, Func<bool>? can = null) { _run = run; _can = can; }
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
    public bool CanExecute(object? p) => _can?.Invoke() ?? true;
    public async void Execute(object? p)
    {
        try { await _run(p); }
        catch (Exception ex) { MessageBox.Show(Plain.Error(ex.Message), "GameBench", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}

public static class Ui
{
    public static void Post(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) a(); else d.BeginInvoke(a);
    }

    /// <summary>Corner radius for the button templates.</summary>
    public static readonly DependencyProperty RadiusProperty =
        DependencyProperty.RegisterAttached("Radius", typeof(CornerRadius), typeof(Ui), new PropertyMetadata(new CornerRadius(6)));
    public static void SetRadius(DependencyObject o, CornerRadius v) => o.SetValue(RadiusProperty, v);
    public static CornerRadius GetRadius(DependencyObject o) => (CornerRadius)o.GetValue(RadiusProperty);
}
