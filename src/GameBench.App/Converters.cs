using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace GameBench.App;

public sealed class BoolToVisConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type t, object p, CultureInfo c) => (value is true) ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Visible when a count is above zero, or with <see cref="WhenZero"/> when it is zero.</summary>
public sealed class CountToVisConverter : IValueConverter
{
    public bool WhenZero { get; set; }
    public object Convert(object value, Type t, object p, CultureInfo c) => (value is int n && n > 0) ^ WhenZero ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}
