using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace GameBench.App;

/// <summary>A small line chart drawn in the theme's colours: grid, reference line, shaded left-out stretches and stutter marks.
/// Hover or use the arrow keys to read values.</summary>
public sealed class TimeChart : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(ChartData), typeof(TimeChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((TimeChart)d)._cursor = null));

    public ChartData? Data { get => (ChartData?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    /// <summary>Hide axes and tooltip (the small live trace keeps only grid and line).</summary>
    public bool Quiet { get; set; }

    private const double Left = 40, Right = 10, Bottom = 22, LaneHeight = 18;
    private double? _cursor;                 // time under the mouse or keyboard cursor
    private readonly Typeface _face = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private readonly Action _redraw;

    public TimeChart()
    {
        Focusable = true;
        FocusVisualStyle = (Style?)Application.Current?.TryFindResource("Focus");
        _redraw = InvalidateVisual;
        Loaded += (_, _) => ThemeManager.Changed += _redraw;
        Unloaded += (_, _) => ThemeManager.Changed -= _redraw;
    }

    private Brush B(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;
    private FormattedText Text(string s, double size, Brush brush, bool bold = false) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bold ? new Typeface(_face.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal) : _face,
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private double Top => Data is { Stutters.Count: > 0 } ? LaneHeight + 4 : 8;
    private Rect Plot => new(Quiet ? 34 : Left, Top, Math.Max(1, ActualWidth - (Quiet ? 34 : Left) - Right), Math.Max(1, ActualHeight - Top - (Quiet ? 6 : Bottom)));
    private double X(double t, Rect p) => p.Left + (t - Data!.XFrom) / Math.Max(1e-9, Data.XTo - Data.XFrom) * p.Width;
    private double Y(double v, Rect p) => p.Bottom - Math.Clamp(v / Data!.YMax, 0, 1) * p.Height;

    public static double NiceStep(double max)
    {
        double raw = max / 3, mag = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-6)))), n = raw / mag;
        return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 3 ? 3 : n <= 6 ? 5 : 10) * mag;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var d = Data;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));          // hit testing over the whole area
        if (d is null || ActualWidth < 80 || ActualHeight < 40 || d.XTo <= d.XFrom) return;
        var p = Plot;
        var grid = new Pen(B("Grid"), 1);
        var label = B("Text3");

        double step = NiceStep(d.YMax);
        for (double v = 0; v <= d.YMax * 1.001; v += step)
        {
            if (d.Reference is double r0 && Math.Abs(v - r0) < d.YMax * 0.11) continue;
            double y = Math.Round(Y(v, p)) + 0.5;
            dc.DrawLine(grid, new Point(p.Left, y), new Point(p.Right, y));
            var t = Text(v.ToString("0.#", CultureInfo.InvariantCulture), 11, label);
            dc.DrawText(t, new Point(p.Left - t.Width - 8, y - t.Height / 2));
        }

        DrawShades(dc, d, p);

        if (d.Reference is double r && r <= d.YMax)
        {
            double y = Math.Round(Y(r, p)) + 0.5;
            dc.DrawLine(new Pen(B("ChartRef"), 1.2) { DashStyle = new DashStyle(new double[] { 4, 4 }, 0) }, new Point(p.Left, y), new Point(p.Right, y));
            var t = Text(r.ToString("0.#", CultureInfo.InvariantCulture), 11, B("Text2"), true);
            dc.DrawText(t, new Point(p.Left - t.Width - 8, y - t.Height / 2));
        }

        if (!Quiet)
        {
            int ticks = p.Width > 420 ? 4 : 2;
            for (int i = 0; i <= ticks; i++)
            {
                double time = d.XFrom + (d.XTo - d.XFrom) * i / ticks;
                var t = Text(d.XLabel(time), 11, label);
                double x = X(time, p);
                dc.DrawText(t, new Point(i == 0 ? x : i == ticks ? x - t.Width : x - t.Width / 2, p.Bottom + 5));
            }
        }

        var marks = StutterMarks.Cluster(d.Stutters.Where(s => s.Time >= d.XFrom && s.Time <= d.XTo), t => X(t, p), 16);
        var faint = B("Warn").Clone(); faint.Opacity = 0.28;
        // with many marks, full height lines would bury the trace: the lane alone shows when
        if (marks.Count <= 12) foreach (var m in marks) dc.DrawLine(new Pen(faint, 1), new Point(m.X, LaneHeight - 4), new Point(m.X, p.Bottom));

        dc.PushClip(new RectangleGeometry(new Rect(p.Left, p.Top - 2, p.Width, p.Height + 4)));
        foreach (var s in d.Series)
        {
            var pen = new Pen(B(s.BrushKey), s.Thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (s.Dashed) pen.DashStyle = new DashStyle(new double[] { 3, 2.5 }, 0);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                bool open = false;
                foreach (var pt in s.Points)
                {
                    if (double.IsNaN(pt.Y)) { open = false; continue; }
                    var at = new Point(X(pt.X, p), Y(pt.Y, p));
                    if (!open) { g.BeginFigure(at, false, false); g.LineTo(at, true, false); open = true; }
                    else g.LineTo(at, true, false);
                }
            }
            geometry.Freeze();
            dc.DrawGeometry(null, pen, geometry);
        }
        dc.Pop();

        var warn = B("Warn");
        var outline = new Pen(B("Bg"), 1.2);
        foreach (var m in marks)
        {
            double half = m.Count > 1 ? 6 : 4.5, y = LaneHeight / 2;
            var diamond = new StreamGeometry();
            using (var g = diamond.Open())
            {
                g.BeginFigure(new Point(m.X, y - half), true, true);
                g.PolyLineTo(new[] { new Point(m.X + half, y), new Point(m.X, y + half), new Point(m.X - half, y) }, true, false);
            }
            dc.DrawGeometry(warn, outline, diamond);
        }

        if (!Quiet && _cursor is double c && c >= d.XFrom && c <= d.XTo) DrawReadout(dc, d, p, c, marks);
    }

    private void DrawShades(DrawingContext dc, ChartData d, Rect p)
    {
        if (d.Shades.Count == 0) return;
        var line = new Pen(B("Hatch"), 2);
        var tile = new DrawingGroup();
        using (var g = tile.Open())
        {
            g.DrawRectangle(B("HatchBg"), null, new Rect(0, 0, 8, 8));
            g.DrawLine(line, new Point(0, 8), new Point(8, 0));
            g.DrawLine(line, new Point(-2, 2), new Point(2, -2));
            g.DrawLine(line, new Point(6, 10), new Point(10, 6));
        }
        var hatch = new DrawingBrush(tile) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 8, 8), ViewportUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 8, 8), ViewboxUnits = BrushMappingMode.Absolute };
        foreach (var s in d.Shades)
        {
            double from = Math.Max(s.From, d.XFrom), to = Math.Min(s.To, d.XTo);
            if (to <= from) continue;
            var area = new Rect(X(from, p), p.Top, Math.Max(3, X(to, p) - X(from, p)), p.Height);
            dc.DrawRectangle(hatch, new Pen(B("BorderStrong"), 1), area);
            var t = Text(s.Label, 11, B("Text2"), true);
            double tx = Math.Clamp(area.Left + 6, p.Left + 4, Math.Max(p.Left + 4, p.Right - t.Width - 4));
            // the label sits on a plate so it stays readable over the hatch, and may run past a narrow stretch
            dc.DrawRoundedRectangle(B("Surface"), new Pen(B("Border"), 1), new Rect(tx - 5, p.Bottom - t.Height - 9, t.Width + 10, t.Height + 4), 4, 4);
            dc.DrawText(t, new Point(tx, p.Bottom - t.Height - 7));
        }
    }

    private void DrawReadout(DrawingContext dc, ChartData d, Rect p, double time, List<StutterMark> marks)
    {
        double x = X(time, p);
        dc.DrawLine(new Pen(B("BorderStrong"), 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) }, new Point(x, p.Top), new Point(x, p.Bottom));
        var lines = new List<(string Text, Brush Brush, bool Bold)> { (d.XLabel(time), B("Text"), true) };
        var shade = d.Shades.FirstOrDefault(s => time >= s.From && time <= s.To);
        if (shade is not null) lines.Add(($"Left out: {shade.Label.ToLowerInvariant()}", B("Text2"), false));
        else
            foreach (var s in d.Series)
            {
                var near = Nearest(s.Points, time);
                if (near is Point n && !double.IsNaN(n.Y)) lines.Add(($"{s.Name}  {n.Y.ToString(d.ValueFormat, CultureInfo.InvariantCulture)}{d.ValueSuffix}", B("Text2"), false));
            }
        var mark = marks.OrderBy(m => Math.Abs(m.X - x)).FirstOrDefault();
        if (mark is not null && Math.Abs(mark.X - x) <= 8)
            lines.Add((mark.Count == 1 ? $"Stutter, {Words.Num(mark.WorstMs)} ms frame" : $"{mark.Count} stutters, worst {Words.Num(mark.WorstMs)} ms", B("Warn"), true));

        var texts = lines.Select(l => Text(l.Text, 12, l.Brush, l.Bold)).ToList();
        double w = texts.Max(t => t.Width) + 20, h = texts.Sum(t => t.Height) + 14;
        double left = x + 12 + w > p.Right ? x - 12 - w : x + 12;
        dc.DrawRoundedRectangle(B("Surface"), new Pen(B("BorderStrong"), 1), new Rect(left, p.Top + 4, w, h), 6, 6);
        double y = p.Top + 11;
        foreach (var t in texts) { dc.DrawText(t, new Point(left + 10, y)); y += t.Height; }
    }

    private static Point? Nearest(IReadOnlyList<Point> points, double time)
    {
        if (points.Count == 0) return null;
        int lo = 0, hi = points.Count - 1;
        while (lo < hi) { int mid = (lo + hi) / 2; if (points[mid].X < time) lo = mid + 1; else hi = mid; }
        return lo > 0 && time - points[lo - 1].X < points[lo].X - time ? points[lo - 1] : points[lo];
    }

    private void MoveCursor(double? time) { if (_cursor != time) { _cursor = time; InvalidateVisual(); } }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Data is not { } d || Quiet) return;
        var p = Plot; double x = e.GetPosition(this).X;
        MoveCursor(x < p.Left || x > p.Right ? null : d.XFrom + (x - p.Left) / p.Width * (d.XTo - d.XFrom));
    }

    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (!IsKeyboardFocused) MoveCursor(null); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Data is not { } d || Quiet || e.Key is not (Key.Left or Key.Right or Key.Escape)) return;
        double step = (d.XTo - d.XFrom) / 60;
        MoveCursor(e.Key == Key.Escape ? null : Math.Clamp((_cursor ?? d.XFrom - (e.Key == Key.Right ? step : -step)) + (e.Key == Key.Right ? step : -step), d.XFrom, d.XTo));
        e.Handled = true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); MoveCursor(null); }
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
