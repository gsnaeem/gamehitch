using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;

namespace GameBench.App;

/// <summary>A line chart drawn in the theme's colours: grid, reference line, shaded left-out stretches and stutter marks.
/// Hover or use the arrow keys to read values. With <see cref="ZoomCommand"/> set, dragging zooms; the keyboard way is Shift with the
/// arrows then Enter, or plus and minus, and 0 shows everything.</summary>
public sealed class TimeChart : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(ChartData), typeof(TimeChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((TimeChart)d).OnData()));
    /// <summary>Asked to show a stretch of time: the parameter is a (From, To) pair in seconds.</summary>
    public static readonly DependencyProperty ZoomCommandProperty = DependencyProperty.Register(nameof(ZoomCommand), typeof(ICommand), typeof(TimeChart));
    /// <summary>A stutter diamond or spike was chosen: the parameter is its time.</summary>
    public static readonly DependencyProperty StutterCommandProperty = DependencyProperty.Register(nameof(StutterCommand), typeof(ICommand), typeof(TimeChart));
    /// <summary>A moment that is not a stutter was chosen: the parameter is its time.</summary>
    public static readonly DependencyProperty PointCommandProperty = DependencyProperty.Register(nameof(PointCommand), typeof(ICommand), typeof(TimeChart));
    /// <summary>Shared hover/crosshair time in seconds across aligned charts.</summary>
    public static readonly DependencyProperty HoverTimeProperty = DependencyProperty.Register(nameof(HoverTime), typeof(double?), typeof(TimeChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowTimeAxisProperty = DependencyProperty.Register(nameof(ShowTimeAxis), typeof(bool), typeof(TimeChart),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowShadeLabelsProperty = DependencyProperty.Register(nameof(ShowShadeLabels), typeof(bool), typeof(TimeChart),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(nameof(Compact), typeof(bool), typeof(TimeChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public ChartData? Data { get => (ChartData?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public ICommand? ZoomCommand { get => (ICommand?)GetValue(ZoomCommandProperty); set => SetValue(ZoomCommandProperty, value); }
    public ICommand? StutterCommand { get => (ICommand?)GetValue(StutterCommandProperty); set => SetValue(StutterCommandProperty, value); }
    public ICommand? PointCommand { get => (ICommand?)GetValue(PointCommandProperty); set => SetValue(PointCommandProperty, value); }
    public double? HoverTime { get => (double?)GetValue(HoverTimeProperty); set => SetValue(HoverTimeProperty, value); }
    public bool ShowTimeAxis { get => (bool)GetValue(ShowTimeAxisProperty); set => SetValue(ShowTimeAxisProperty, value); }
    public bool ShowShadeLabels { get => (bool)GetValue(ShowShadeLabelsProperty); set => SetValue(ShowShadeLabelsProperty, value); }
    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }
    /// <summary>Hide axes and tooltip (the small live trace keeps only grid and line).</summary>
    public bool Quiet { get; set; }

    private const double LeftNormal = 40, LeftCompact = 50, Right = 10, Bottom = 22, LaneHeight = 18;
    private double? _cursor;                 // local time under the mouse or keyboard cursor
    private double? _anchor;                 // the other end of a stretch being selected
    private double? _pressX;                 // where the mouse button went down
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

    private bool HasDiamondLane => Data is { ShowDiamonds: true, Stutters.Count: > 0 } && !Compact && !Quiet;
    private double Top => HasDiamondLane ? LaneHeight + 4 : Compact ? 6 : 8;
    private double LeftPad => Quiet ? 34 : Compact ? LeftCompact : LeftNormal;
    private double BottomPad => Quiet ? 6 : ShowTimeAxis ? (Compact ? 20 : Bottom) : 6;
    private Rect Plot => new(LeftPad, Top, Math.Max(1, ActualWidth - LeftPad - Right), Math.Max(1, ActualHeight - Top - BottomPad));
    private double X(double t, Rect p) => p.Left + (t - Data!.XFrom) / Math.Max(1e-9, Data.XTo - Data.XFrom) * p.Width;
    private double Y(double v, Rect p) => p.Bottom - Math.Clamp((v - Data!.YMin) / Math.Max(1e-9, Data.YMax - Data.YMin), 0, 1) * p.Height;
    private List<StutterMark> Marks(Rect p) => StutterMarks.Cluster(Data!.Stutters.Where(s => s.Time >= Data.XFrom && s.Time <= Data.XTo), t => X(t, p), 16);

    private void OnData()
    {
        _anchor = null; _pressX = null;
        if (Data is not { } d || _cursor < d.XFrom || _cursor > d.XTo || !IsKeyboardFocused) _cursor = null;
    }

    public static double NiceStep(double max)
    {
        double raw = max / 3, mag = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-6)))), n = raw / mag;
        return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 3 ? 3 : n <= 6 ? 5 : 10) * mag;
    }

    private double? ActiveCursor => _cursor ?? HoverTime;

    protected override void OnRender(DrawingContext dc)
    {
        var d = Data;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));          // hit testing over the whole area
        if (d is null || ActualWidth < 60 || ActualHeight < 28 || d.XTo <= d.XFrom) return;
        var p = Plot;
        var grid = new Pen(B("Grid"), 1);
        var label = B("Text3");

        if (Compact)
        {
            // At most two faint gridlines: min and max for an honest, uncluttered scale.
            foreach (var v in new[] { d.YMin, d.YMax })
            {
                double y = Math.Round(Y(v, p)) + 0.5;
                dc.DrawLine(grid, new Point(p.Left, y), new Point(p.Right, y));
                var t = Text(v.ToString("0.#", CultureInfo.InvariantCulture) + d.AxisSuffix, 10.5, label);
                double ty = Math.Clamp(y - t.Height / 2, 0, Math.Max(0, ActualHeight - t.Height));
                dc.DrawText(t, new Point(p.Left - t.Width - 7, ty));
            }
        }
        else
        {
            double step = NiceStep(d.YMax - d.YMin);
            if (p.Height < 56) step = d.YMax - d.YMin;
            for (double v = d.YMin; v <= d.YMax + step * 0.001; v += step)
            {
                if (d.Reference is double r0 && Math.Abs(v - r0) < (d.YMax - d.YMin) * 0.11) continue;
                double y = Math.Round(Y(v, p)) + 0.5;
                dc.DrawLine(grid, new Point(p.Left, y), new Point(p.Right, y));
                var t = Text(v.ToString("0.#", CultureInfo.InvariantCulture) + d.AxisSuffix, 11, label);
                dc.DrawText(t, new Point(p.Left - t.Width - 8, y - t.Height / 2));
            }
        }

        DrawShades(dc, d, p);

        if (d.Reference is double r && r <= d.YMax)
        {
            double y = Math.Round(Y(r, p)) + 0.5;
            dc.DrawLine(new Pen(B("ChartRef"), 1.2) { DashStyle = new DashStyle(new double[] { 4, 4 }, 0) }, new Point(p.Left, y), new Point(p.Right, y));
            var t = Text(r.ToString("0.#", CultureInfo.InvariantCulture), 11, B("Text2"), true);
            dc.DrawText(t, new Point(p.Left - t.Width - 8, y - t.Height / 2));
        }

        if (!Quiet && ShowTimeAxis)
        {
            int ticks = p.Width > 420 ? 4 : 2;
            for (int i = 0; i <= ticks; i++)
            {
                double time = d.XFrom + (d.XTo - d.XFrom) * i / ticks;
                var t = Text(d.XLabel(time), Compact ? 10.5 : 11, label);
                double x = X(time, p);
                dc.DrawText(t, new Point(i == 0 ? x : i == ticks ? x - t.Width : x - t.Width / 2, p.Bottom + 4));
            }
        }

        var marks = HasDiamondLane ? Marks(p) : new List<StutterMark>();
        if (HasDiamondLane)
        {
            var faint = B("Warn").Clone(); faint.Opacity = 0.28;
            if (marks.Count <= 12) foreach (var m in marks) dc.DrawLine(new Pen(faint, 1), new Point(m.X, LaneHeight - 4), new Point(m.X, p.Bottom));
        }

        // Draw series lines
        dc.PushClip(new RectangleGeometry(new Rect(p.Left, p.Top - 2, p.Width, p.Height + 4)));
        foreach (var s in d.Series)
        {
            if (s.Floor is not null) { DrawBand(dc, s, p); continue; }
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

        // Draw stutter diamonds (Overview) OR highlighted spikes (Stutters tab)
        if (HasDiamondLane)
        {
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
        }
        else if (!d.ShowDiamonds && !Compact && !Quiet && d.Stutters.Count > 0)
        {
            DrawStutterSpikes(dc, d, p);
        }

        if (_anchor is double a && _cursor is double b && a != b)
        {
            var fill = B("Accent").Clone(); fill.Opacity = 0.18;
            double left = Math.Clamp(X(Math.Min(a, b), p), p.Left, p.Right), right = Math.Clamp(X(Math.Max(a, b), p), p.Left, p.Right);
            dc.DrawRectangle(fill, new Pen(B("Accent"), 1), new Rect(left, p.Top, right - left, p.Height));
        }

        if (!Quiet && ActiveCursor is double c && c >= d.XFrom && c <= d.XTo)
        {
            if (Compact) DrawCompactReadout(dc, d, p, c);
            else DrawReadout(dc, d, p, c, marks);
        }
    }

    private void DrawStutterSpikes(DrawingContext dc, ChartData d, Rect p)
    {
        var warn = B("Warn");
        var stemBrush = warn.Clone(); stemBrush.Opacity = 0.45;
        var stemPen = new Pen(stemBrush, 1.2);
        var dotOutline = new Pen(B("Bg"), 1.2);
        (double Time, double Ms)? selected = null;

        foreach (var s in d.Stutters)
        {
            if (s.Time < d.XFrom || s.Time > d.XTo) continue;
            if (d.SelectedStutterTime is double sel && Math.Abs(s.Time - sel) < 1e-4)
            {
                selected = s;
                continue;
            }
            double sx = X(s.Time, p);
            double sy = Math.Max(p.Top + 4, Y(s.Ms, p));
            dc.DrawLine(stemPen, new Point(sx, p.Bottom), new Point(sx, sy));
            dc.DrawEllipse(warn, dotOutline, new Point(sx, sy), 3.3, 3.3);
        }

        // Draw selected spike on top with stronger stem + haloed peak marker
        if (selected is { } selSpike)
        {
            double sx = X(selSpike.Time, p);
            double sy = Math.Max(p.Top + 6, Y(selSpike.Ms, p));
            var selStem = new Pen(B("Bad"), 2.2);
            dc.DrawLine(selStem, new Point(sx, p.Bottom), new Point(sx, sy));
            dc.DrawEllipse(B("Bg"), new Pen(B("Text"), 2), new Point(sx, sy), 7.5, 7.5);
            dc.DrawEllipse(B("Bad"), null, new Point(sx, sy), 4.5, 4.5);
        }
    }

    /// <summary>The area between a series and its floor, one polygon per unbroken run.</summary>
    private void DrawBand(DrawingContext dc, ChartSeries s, Rect p)
    {
        var floor = s.Floor!;
        var fill = B(s.BrushKey).Clone(); fill.Opacity = 0.24;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            int start = -1, n = Math.Min(s.Points.Count, floor.Count);
            for (int i = 0; i <= n; i++)
            {
                bool ok = i < n && !double.IsNaN(s.Points[i].Y) && !double.IsNaN(floor[i].Y);
                if (ok) { if (start < 0) start = i; continue; }
                if (start >= 0 && i - start > 1)
                {
                    g.BeginFigure(new Point(X(floor[start].X, p), Y(floor[start].Y, p)), true, true);
                    for (int k = start + 1; k < i; k++) g.LineTo(new Point(X(floor[k].X, p), Y(floor[k].Y, p)), false, false);
                    for (int k = i - 1; k >= start; k--) g.LineTo(new Point(X(s.Points[k].X, p), Y(s.Points[k].Y, p)), false, false);
                }
                start = -1;
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(fill, null, geometry);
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
            if (!ShowShadeLabels) continue;
            var t = Text(s.Label, Compact ? 10 : 11, B("Text2"), true);
            double tx = Math.Clamp(area.Left + 6, p.Left + 4, Math.Max(p.Left + 4, p.Right - t.Width - 4));
            double ty = Compact ? p.Bottom - t.Height - 4 : p.Bottom - t.Height - 7;
            dc.DrawRoundedRectangle(B("Surface"), new Pen(B("Border"), 1), new Rect(tx - 5, ty - 2, t.Width + 10, t.Height + 4), 4, 4);
            dc.DrawText(t, new Point(tx, ty));
        }
    }

    private void DrawCompactReadout(DrawingContext dc, ChartData d, Rect p, double time)
    {
        double x = X(time, p);
        dc.DrawLine(new Pen(B("BorderStrong"), 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) }, new Point(x, p.Top), new Point(x, p.Bottom));

        string? valueText = null;
        var shade = d.Shades.FirstOrDefault(s => time >= s.From && time <= s.To);
        if (shade is not null) valueText = shade.Label;
        else if (d.Series.Count > 0)
        {
            var s = d.Series[0];
            var near = Nearest(s.Points, time);
            if (near is Point n && !double.IsNaN(n.Y))
            {
                double py = Y(n.Y, p);
                dc.DrawEllipse(B(s.BrushKey), new Pen(B("Surface"), 1.5), new Point(X(n.X, p), py), 3.5, 3.5);
                valueText = n.Y.ToString(d.ValueFormat, CultureInfo.InvariantCulture) + d.ValueSuffix;
            }
        }

        if (valueText is not null)
        {
            var t = Text(valueText, 11, B("Text"), true);
            double w = t.Width + 10, h = t.Height + 4;
            double left = x + 8 + w > p.Right ? x - 8 - w : x + 8;
            double top = p.Top + (p.Height - h) / 2;
            dc.DrawRoundedRectangle(B("Surface"), new Pen(B("BorderStrong"), 1), new Rect(left, top, w, h), 4, 4);
            dc.DrawText(t, new Point(left + 5, top + 2));
        }

        if (ShowTimeAxis)
        {
            var tt = Text(d.XLabel(time), 10.5, B("Text"), true);
            double w = tt.Width + 8, h = tt.Height + 2;
            double left = Math.Clamp(x - w / 2, p.Left, Math.Max(p.Left, p.Right - w));
            dc.DrawRoundedRectangle(B("Surface"), new Pen(B("BorderStrong"), 1), new Rect(left, p.Bottom + 2, w, h), 3, 3);
            dc.DrawText(tt, new Point(left + 4, p.Bottom + 3));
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

        if (HasDiamondLane)
        {
            var mark = marks.OrderBy(m => Math.Abs(m.X - x)).FirstOrDefault();
            if (mark is not null && Math.Abs(mark.X - x) <= 8)
                lines.Add((mark.Count == 1 ? $"Stutter, {Words.Num(mark.WorstMs)} ms frame" : $"{mark.Count} stutters, worst {Words.Num(mark.WorstMs)} ms", B("Warn"), true));
        }
        else if (!d.ShowDiamonds && d.Stutters.Count > 0)
        {
            var spike = NearestSpike(d, p, x, 10);
            if (spike is { } sp)
                lines.Add(($"Stutter, {Words.Num(sp.Ms)} ms frame", B("Warn"), true));
        }

        var texts = lines.Select(l => Text(l.Text, 12, l.Brush, l.Bold)).ToList();
        double w = texts.Max(t => t.Width) + 20, h = texts.Sum(t => t.Height) + 14;
        double left = x + 12 + w > p.Right ? x - 12 - w : x + 12;
        dc.DrawRoundedRectangle(B("Surface"), new Pen(B("BorderStrong"), 1), new Rect(left, p.Top + 4, w, h), 6, 6);
        double y = p.Top + 11;
        foreach (var t in texts) { dc.DrawText(t, new Point(left + 10, y)); y += t.Height; }
    }

    private (double Time, double Ms)? NearestSpike(ChartData d, Rect p, double x, double maxPx)
    {
        var hit = d.Stutters
            .Where(s => s.Time >= d.XFrom && s.Time <= d.XTo)
            .Select(s => (Spike: s, Dist: Math.Abs(X(s.Time, p) - x)))
            .Where(x2 => x2.Dist <= maxPx)
            .OrderBy(x2 => x2.Dist)
            .ThenByDescending(x2 => x2.Spike.Ms)
            .FirstOrDefault();
        return hit.Spike.Ms > 0 ? hit.Spike : null;
    }

    private static Point? Nearest(IReadOnlyList<Point> points, double time)
    {
        if (points.Count == 0) return null;
        int lo = 0, hi = points.Count - 1;
        while (lo < hi) { int mid = (lo + hi) / 2; if (points[mid].X < time) lo = mid + 1; else hi = mid; }
        return lo > 0 && time - points[lo - 1].X < points[lo].X - time ? points[lo - 1] : points[lo];
    }

    private void MoveCursor(double? time)
    {
        if (_cursor != time)
        {
            _cursor = time;
            InvalidateVisual();
        }
        if (Compact) SetCurrentValue(HoverTimeProperty, time);
    }

    private double TimeAt(double x, Rect p) => Data!.XFrom + Math.Clamp((x - p.Left) / p.Width, 0, 1) * (Data.XTo - Data.XFrom);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Data is null || Quiet) return;
        var p = Plot; double x = e.GetPosition(this).X;
        if (_pressX is double from && ZoomCommand is not null && Math.Abs(x - from) > 6)
        {
            _anchor = TimeAt(from, p); _cursor = TimeAt(x, p);
            InvalidateVisual();
        }
        else MoveCursor(x < p.Left || x > p.Right ? null : TimeAt(x, p));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_pressX is null) MoveCursor(null);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Data is null || Quiet || ZoomCommand is null) return;
        Focus();
        _pressX = e.GetPosition(this).X;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (Data is null || _pressX is not double from) return;
        _pressX = null;
        ReleaseMouseCapture();
        var p = Plot; double x = e.GetPosition(this).X;
        if (Math.Abs(x - from) > 6) Zoom(TimeAt(from, p), TimeAt(x, p));
        else if (x >= p.Left - 8 && x <= p.Right + 8) Choose(x, TimeAt(x, p));
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); if (_pressX is not null) { _pressX = null; _anchor = null; InvalidateVisual(); } }

    private void Zoom(double a, double b) { _anchor = null; ZoomCommand?.Execute((Math.Min(a, b), Math.Max(a, b))); InvalidateVisual(); }

    /// <summary>The stutter diamond or spike near this position, or else the moment itself.</summary>
    private void Choose(double x, double time)
    {
        if (Data is not { } d) return;
        var p = Plot;
        if (HasDiamondLane)
        {
            var mark = Marks(p).OrderBy(m => Math.Abs(m.X - x)).FirstOrDefault();
            if (mark is not null && Math.Abs(mark.X - x) <= 8 && StutterCommand is not null) { StutterCommand.Execute(mark.Time); return; }
        }
        else if (!d.ShowDiamonds && !Compact && StutterCommand is not null && d.Stutters.Count > 0)
        {
            if (NearestSpike(d, p, x, 12) is { } spike) { StutterCommand.Execute(spike.Time); return; }
        }
        PointCommand?.Execute(time);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Data is not { } d || Quiet || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        double span = d.XTo - d.XFrom, step = span / 60;
        bool zooms = ZoomCommand is not null;
        switch (e.Key)
        {
            case Key.Left or Key.Right:
                double move = e.Key == Key.Right ? step : -step;
                double at = _cursor ?? (e.Key == Key.Right ? d.XFrom - step : d.XTo + step);
                if (zooms && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _anchor ??= Math.Clamp(at, d.XFrom, d.XTo); else _anchor = null;
                MoveCursor(Math.Clamp(at + move, d.XFrom, d.XTo));
                break;
            case Key.Escape: _anchor = null; MoveCursor(null); InvalidateVisual(); break;
            case Key.Enter when zooms:
                if (_anchor is double a && _cursor is double b && a != b) Zoom(a, b);
                else if (_cursor is double c) Choose(X(c, Plot), c);
                break;
            case Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus when zooms:
                double middle = _cursor ?? d.XFrom + span / 2, half = span * (e.Key is Key.Add or Key.OemPlus ? 0.25 : 1);
                Zoom(middle - half, middle + half);
                break;
            case Key.D0 or Key.NumPad0 when zooms: Zoom(0, double.MaxValue); break;
            case Key.PageUp or Key.PageDown when d.Stutters.Count > 0:
                double from = _cursor ?? (e.Key == Key.PageDown ? d.XFrom : d.XTo);
                var times = d.Stutters.Select(s => s.Time).Where(t => t >= d.XFrom && t <= d.XTo && (e.Key == Key.PageDown ? t > from + 1e-6 : t < from - 1e-6)).ToList();
                if (times.Count > 0) MoveCursor(e.Key == Key.PageDown ? times.Min() : times.Max());
                break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); _anchor = null; MoveCursor(null); }
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
