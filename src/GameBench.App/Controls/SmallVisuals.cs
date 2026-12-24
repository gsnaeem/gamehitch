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

/// <summary>A plain bar showing a share of something, e.g. memory in use. Neutral ink: more is neither good nor bad.</summary>
public sealed class Meter : ThemedVisual
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(Meter),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    protected override Size MeasureOverride(Size available) => new(0, 8);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRoundedRectangle(B("Surface2"), null, new Rect(RenderSize), 4, 4);
        double w = ActualWidth * Math.Clamp(Value, 0, 1);
        if (w > 0) dc.DrawRoundedRectangle(B("Text2"), null, new Rect(0, 0, w, ActualHeight), 4, 4);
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

/// <summary>How many frames took how long.</summary>
public sealed record HistogramBars(double BinMs, IReadOnlyList<int> Counts, double SlowFromMs);

public sealed class Histogram : ThemedVisual
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(HistogramBars), typeof(Histogram),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public HistogramBars? Data { get => (HistogramBars?)GetValue(DataProperty); set => SetValue(DataProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var d = Data;
        if (d is null || d.Counts.Count == 0 || ActualWidth < 60 || ActualHeight < 40) return;
        int last = d.Counts.Count - 1;
        while (last > 0 && d.Counts[last] == 0) last--;
        int bins = last + 1;
        double plot = ActualHeight - 22, w = ActualWidth / bins, max = Math.Max(1, d.Counts.Max());
        dc.DrawLine(new Pen(B("Border"), 1), new Point(0, plot + 0.5), new Point(ActualWidth, plot + 0.5));
        for (int i = 0; i < bins; i++)
        {
            if (d.Counts[i] == 0) continue;
            // square root keeps the rare slow frames visible next to the tall bar of normal ones
            double h = Math.Max(2, Math.Sqrt(d.Counts[i] / max) * (plot - 6));
            // the last of the 64 bins also holds everything slower than the axis
            bool slow = i * d.BinMs >= d.SlowFromMs || i == d.Counts.Count - 1;
            dc.DrawRoundedRectangle(B(slow ? "Warn" : "Text2"), null, new Rect(i * w + 1, plot - h, Math.Max(1.5, w - 2), h), 1.5, 1.5);
        }
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface("Segoe UI");
        double edge = d.SlowFromMs / d.BinMs * w;
        if (edge > 0 && edge < ActualWidth)
        {
            dc.DrawLine(new Pen(B("ChartRef"), 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) }, new Point(edge, 0), new Point(edge, plot));
            var slowText = new FormattedText($"stutters: {Words.Num(d.SlowFromMs)} ms and up", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 11, B("Text2"), dpi);
            dc.DrawText(slowText, new Point(Math.Min(edge + 5, ActualWidth - slowText.Width), 0));
        }
        foreach (var (at, align) in new[] { (0.0, 0.0), (0.5, 0.5), (1.0, 1.0) })
        {
            var t = new FormattedText($"{Words.Num(bins * d.BinMs * at, "0")} ms{(at == 1 && bins == d.Counts.Count ? " or more" : "")}", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 11, B("Text3"), dpi);
            dc.DrawText(t, new Point(ActualWidth * at - t.Width * align, plot + 5));
        }
    }
}
