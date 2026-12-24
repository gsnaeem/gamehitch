using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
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

/// <summary>A plain bar showing a share of something, e.g. memory in use. Neutral ink by default: more is neither good nor bad.</summary>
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
        dc.DrawRoundedRectangle(B("Surface2"), null, new Rect(RenderSize), ActualHeight / 2, ActualHeight / 2);
        double w = ActualWidth * Math.Clamp(Value, 0, 1);
        if (w > 0) dc.DrawRoundedRectangle(B(BrushKey), null, new Rect(0, 0, w, ActualHeight), ActualHeight / 2, ActualHeight / 2);
    }
}

/// <summary>A thin average-FPS line with a very light fill and no axes. Cheap to draw; give several the same <see cref="Max"/>
/// to compare runs by eye. Gaps (null points) break the line and fill cleanly.</summary>
public sealed class TraceLine : ThemedVisual
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<double?>), typeof(TraceLine),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaxProperty = DependencyProperty.Register(nameof(Max), typeof(double), typeof(TraceLine),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty RefreshProperty = DependencyProperty.Register(nameof(Refresh), typeof(double), typeof(TraceLine),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowBaselineProperty = DependencyProperty.Register(nameof(ShowBaseline), typeof(bool), typeof(TraceLine),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowRefreshLabelProperty = DependencyProperty.Register(nameof(ShowRefreshLabel), typeof(bool), typeof(TraceLine),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LineBrushKeyProperty = DependencyProperty.Register(nameof(LineBrushKey), typeof(string), typeof(TraceLine),
        new FrameworkPropertyMetadata("Accent", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(nameof(Thickness), typeof(double), typeof(TraceLine),
        new FrameworkPropertyMetadata(1.5, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillOpacityProperty = DependencyProperty.Register(nameof(FillOpacity), typeof(double), typeof(TraceLine),
        new FrameworkPropertyMetadata(0.12, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double?>? Points { get => (IReadOnlyList<double?>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public double Max { get => (double)GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
    public double Refresh { get => (double)GetValue(RefreshProperty); set => SetValue(RefreshProperty, value); }
    public bool ShowBaseline { get => (bool)GetValue(ShowBaselineProperty); set => SetValue(ShowBaselineProperty, value); }
    public bool ShowRefreshLabel { get => (bool)GetValue(ShowRefreshLabelProperty); set => SetValue(ShowRefreshLabelProperty, value); }
    public string LineBrushKey { get => (string)GetValue(LineBrushKeyProperty); set => SetValue(LineBrushKeyProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public double FillOpacity { get => (double)GetValue(FillOpacityProperty); set => SetValue(FillOpacityProperty, value); }

    private IReadOnlyList<double?>? _geomPoints;
    private double _geomW, _geomH, _geomMax;
    private StreamGeometry? _strokeGeom, _fillGeom;
    private List<Point>? _singles;

    public static double ScaleMax(IReadOnlyList<double?> points, double explicitMax, double refreshHz)
    {
        if (explicitMax > 0) return explicitMax;
        double dataMax = 0;
        foreach (var v in points)
            if (v is double d && double.IsFinite(d) && d > dataMax) dataMax = d;
        bool showRef = refreshHz > 0 && dataMax > 0 && dataMax >= refreshHz * 0.45;
        double top = Math.Max(dataMax * 1.10, showRef ? refreshHz * 1.18 : 0);
        return top > 0 ? top : 0;
    }

    public static bool ShouldShowRefresh(double dataMax, double refreshHz, double scaleMax) =>
        refreshHz > 0 && scaleMax > 0 && dataMax > 0 && dataMax >= refreshHz * 0.45 && refreshHz <= scaleMax && refreshHz >= scaleMax * 0.12;

    protected override Size MeasureOverride(Size available) => new(0, 28);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 8 || h < 8) return;

        double padTop = Math.Max(2, Thickness);
        double plotBottom = h - 1;
        double plotHeight = Math.Max(1, plotBottom - padTop);

        if (ShowBaseline)
        {
            double by = Math.Floor(plotBottom) + 0.5;
            dc.DrawLine(new Pen(B("Border"), 1), new Point(0, by), new Point(w, by));
        }

        var pts = Points;
        if (pts is null || pts.Count == 0) return;

        double dataMax = 0;
        foreach (var v in pts)
            if (v is double d && double.IsFinite(d) && d > dataMax) dataMax = d;
        double max = ScaleMax(pts, Max, Refresh);
        if (max <= 0) return;

        if (ShouldShowRefresh(dataMax, Refresh, max))
        {
            double ry = Math.Round(plotBottom - (Refresh / max) * plotHeight) + 0.5;
            var dashPen = new Pen(B("ChartRef"), 1.2) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
            dc.DrawLine(dashPen, new Point(0, ry), new Point(w, ry));
            if (ShowRefreshLabel)
            {
                var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var label = new FormattedText($"{Words.Num(Refresh)} Hz", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                    11, B("Text3"), dpi);
                double ly = ry - label.Height - 2 >= 0 ? ry - label.Height - 2 : Math.Min(plotBottom - label.Height - 1, ry + 2);
                dc.DrawText(label, new Point(Math.Max(0, w - label.Width), Math.Max(0, ly)));
            }
        }

        EnsureGeometry(pts, w, plotBottom, plotHeight, max);

        var lineBrush = B(LineBrushKey);
        if (_fillGeom is not null && FillOpacity > 0)
        {
            var fill = lineBrush.Clone();
            fill.Opacity = FillOpacity;
            fill.Freeze();
            dc.DrawGeometry(fill, null, _fillGeom);
        }
        if (_strokeGeom is not null)
        {
            var pen = new Pen(lineBrush, Thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            dc.DrawGeometry(null, pen, _strokeGeom);
        }
        if (_singles is not null)
        {
            double r = Math.Max(1.0, Thickness * 0.75);
            foreach (var p in _singles) dc.DrawEllipse(lineBrush, null, p, r, r);
        }
    }

    private void EnsureGeometry(IReadOnlyList<double?> pts, double w, double plotBottom, double plotHeight, double max)
    {
        if (ReferenceEquals(_geomPoints, pts) && Math.Abs(_geomW - w) < 0.1 && Math.Abs(_geomH - plotHeight) < 0.1 && Math.Abs(_geomMax - max) < 0.1)
            return;

        _geomPoints = pts; _geomW = w; _geomH = plotHeight; _geomMax = max;
        int n = pts.Count;
        double padTop = plotBottom - plotHeight;
        double X(int i) => n == 1 ? w / 2 : i * w / (n - 1);
        double Y(double v) => Math.Clamp(plotBottom - (v / max) * plotHeight, padTop, plotBottom);

        var stroke = new StreamGeometry();
        var fill = new StreamGeometry();
        List<Point>? singles = null;
        bool hasStroke = false, hasFill = false;

        using (var sg = stroke.Open())
        using (var fg = fill.Open())
        {
            int start = -1;
            for (int i = 0; i <= n; i++)
            {
                bool valid = i < n && pts[i] is double d && double.IsFinite(d) && d > 0;
                if (valid)
                {
                    if (start < 0) start = i;
                    continue;
                }
                if (start >= 0)
                {
                    int len = i - start;
                    if (len == 1)
                    {
                        (singles ??= new()).Add(new Point(X(start), Y(pts[start]!.Value)));
                    }
                    else
                    {
                        var first = new Point(X(start), Y(pts[start]!.Value));
                        sg.BeginFigure(first, false, false);
                        fg.BeginFigure(new Point(first.X, plotBottom), true, true);
                        fg.LineTo(first, false, false);
                        for (int k = start + 1; k < i; k++)
                        {
                            var p = new Point(X(k), Y(pts[k]!.Value));
                            sg.LineTo(p, true, false);
                            fg.LineTo(p, false, false);
                        }
                        fg.LineTo(new Point(X(i - 1), plotBottom), false, false);
                        hasStroke = true;
                        hasFill = true;
                    }
                    start = -1;
                }
            }
        }
        if (hasStroke) { stroke.Freeze(); _strokeGeom = stroke; } else _strokeGeom = null;
        if (hasFill) { fill.Freeze(); _fillGeom = fill; } else _fillGeom = null;
        _singles = singles;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DecorativePeer(this);

    private sealed class DecorativePeer : FrameworkElementAutomationPeer
    {
        public DecorativePeer(TraceLine owner) : base(owner) { }
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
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
