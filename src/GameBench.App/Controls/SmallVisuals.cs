using System.Windows;
using System.Windows.Media;
using GameBench.Core.Analysis;

namespace GameBench.App;

/// <summary>Base for tiny drawn elements that follow the theme.</summary>
public abstract class ThemedVisual : FrameworkElement
{
    private readonly Action _redraw;
    protected ThemedVisual()
    {
        _redraw = InvalidateVisual;
        Loaded += (_, _) => ThemeManager.Changed += _redraw;
        Unloaded += (_, _) => ThemeManager.Changed -= _redraw;
    }
    protected Brush B(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;
}

/// <summary>Colour and shape per limiter, so it never relies on colour alone: square = graphics card, ring = processor,
/// bar = frame rate limit, hollow square = mixed or unknown.</summary>
public sealed class LimitGlyph : ThemedVisual
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(LimiterKind), typeof(LimitGlyph),
        new FrameworkPropertyMetadata(LimiterKind.Unknown, FrameworkPropertyMetadataOptions.AffectsRender));
    public LimiterKind Kind { get => (LimiterKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    protected override Size MeasureOverride(Size available) => new(10, 10);

    protected override void OnRender(DrawingContext dc)
    {
        switch (Kind)
        {
            case LimiterKind.Gpu: dc.DrawRoundedRectangle(B("Gpu"), null, new Rect(0.5, 0.5, 9, 9), 2, 2); break;
            case LimiterKind.Cpu: dc.DrawEllipse(null, new Pen(B("Cpu"), 2.5), new Point(5, 5), 3.5, 3.5); break;
            case LimiterKind.Cap:
                dc.DrawRectangle(B("Other"), null, new Rect(0.5, 1, 9, 3));
                dc.DrawRectangle(B("Other"), null, new Rect(0.5, 6, 9, 3)); break;
            default: dc.DrawRoundedRectangle(null, new Pen(B("Other"), 1.6), new Rect(1.3, 1.3, 7.4, 7.4), 2, 2); break;
        }
    }
}

/// <summary>A plain bar showing a share of something, e.g. memory in use. Default neutral ink; optional BrushKey for grouped bars.</summary>
public sealed class Meter : ThemedVisual
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(Meter),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BrushKeyProperty = DependencyProperty.Register(nameof(BrushKey), typeof(string), typeof(Meter),
        new FrameworkPropertyMetadata("Text2", FrameworkPropertyMetadataOptions.AffectsRender));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string BrushKey { get => (string)GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }

    protected override Size MeasureOverride(Size available) => new(0, 8);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRoundedRectangle(B("Surface2"), null, new Rect(RenderSize), 4, 4);
        double w = ActualWidth * Math.Clamp(Value, 0, 1);
        if (w > 0) dc.DrawRoundedRectangle(B(BrushKey), null, new Rect(0, 0, w, ActualHeight), 4, 4);
    }
}

/// <summary>A tiny trend line.</summary>
public sealed class Sparkline : ThemedVisual
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public IReadOnlyList<double>? Values { get => (IReadOnlyList<double>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    protected override Size MeasureOverride(Size available) => new(74, 22);

    protected override void OnRender(DrawingContext dc)
    {
        if (Values is not { Count: > 1 } v) return;
        double min = v.Min(), max = v.Max(), pad = Math.Max(6, (max - min) * 0.2);
        min -= pad; max += pad;
        Point P(int i) => new(2 + i * (ActualWidth - 4) / (v.Count - 1), ActualHeight - 2 - (v[i] - min) / (max - min) * (ActualHeight - 4));
        var pen = new Pen(B("Accent"), 1.8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        for (int i = 1; i < v.Count; i++) dc.DrawLine(pen, P(i - 1), P(i));
        dc.DrawEllipse(B("Accent"), null, P(v.Count - 1), 2.5, 2.5);
    }
}
