using System.Windows;
using System.Windows.Controls;

namespace GameHitch.App;

/// <summary>Inside a ScrollViewer: gives the child the whole visible height so its star rows (the charts) grow with the window,
/// and more than that only when the content needs it, which is when scrolling starts.</summary>
public sealed class FillViewport : Decorator
{
    public static readonly DependencyProperty ViewportProperty = DependencyProperty.Register(nameof(Viewport), typeof(double), typeof(FillViewport),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double Viewport { get => (double)GetValue(ViewportProperty); set => SetValue(ViewportProperty, value); }

    public static readonly DependencyProperty MaxFillProperty = DependencyProperty.Register(nameof(MaxFill), typeof(double), typeof(FillViewport),
        new FrameworkPropertyMetadata(double.PositiveInfinity, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double MaxFill { get => (double)GetValue(MaxFillProperty); set => SetValue(MaxFillProperty, value); }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null) return default;
        Child.Measure(new Size(constraint.Width, double.PositiveInfinity));
        double height = Math.Max(Child.DesiredSize.Height, Math.Min(Viewport, MaxFill));
        Child.Measure(new Size(constraint.Width, height));
        return new Size(Child.DesiredSize.Width, height);
    }
}
