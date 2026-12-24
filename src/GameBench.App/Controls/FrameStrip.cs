using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace GameBench.App;

/// <summary>One block per frame, as wide as the time it stayed on screen. Smooth play looks like an even fence; a stutter is one
/// wide, taller block with its length written above it. It only needs frame times, so any screen can use it.</summary>
public sealed class FrameStrip : ThemedVisual
{
    public static readonly DependencyProperty FramesProperty = DependencyProperty.Register(nameof(Frames), typeof(IReadOnlyList<double>), typeof(FrameStrip),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SlowFromMsProperty = DependencyProperty.Register(nameof(SlowFromMs), typeof(double), typeof(FrameStrip),
        new FrameworkPropertyMetadata(double.PositiveInfinity, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowAxisProperty = DependencyProperty.Register(nameof(ShowAxis), typeof(bool), typeof(FrameStrip),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(nameof(DurationMs), typeof(double), typeof(FrameStrip),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BlockBrushKeyProperty = DependencyProperty.Register(nameof(BlockBrushKey), typeof(string), typeof(FrameStrip),
        new FrameworkPropertyMetadata("Text2", FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Frame times in milliseconds, in order.</summary>
    public IReadOnlyList<double>? Frames { get => (IReadOnlyList<double>?)GetValue(FramesProperty); set => SetValue(FramesProperty, value); }
    /// <summary>Frames at least this long are drawn and named as stutters.</summary>
    public double SlowFromMs { get => (double)GetValue(SlowFromMsProperty); set => SetValue(SlowFromMsProperty, value); }
    public bool ShowAxis { get => (bool)GetValue(ShowAxisProperty); set => SetValue(ShowAxisProperty, value); }
    /// <summary>Fixed time span in milliseconds for the full width (0 fits the frames).</summary>
    public double DurationMs { get => (double)GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }
    /// <summary>Brush key for normal frames.</summary>
    public string BlockBrushKey { get => (string)GetValue(BlockBrushKeyProperty); set => SetValue(BlockBrushKeyProperty, value); }

    private const double LabelHeight = 18, BlockHeight = 34, AxisHeight = 18;

    protected override Size MeasureOverride(Size available) => new(0, LabelHeight + BlockHeight + (ShowAxis ? AxisHeight : 0));

    public string Description
    {
        get
        {
            if (Frames is not { Count: > 0 } f) return "No frames to show";
            var slow = f.Where(ms => ms >= SlowFromMs).ToList();
            double spanSec = (DurationMs > 0 ? Math.Min(f.Sum(), DurationMs) : f.Sum()) / 1000;
            return $"{f.Count} frames over {Words.Num(spanSec, "0.00")} seconds" +
                   (slow.Count > 0 ? $", with a stutter of {Words.Num(slow.Max())} milliseconds" : ", with no stutter");
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Frames is not { Count: > 0 } frames || ActualWidth < 40) return;
        double total = DurationMs > 0 ? DurationMs : frames.Sum();
        if (total <= 0) return;
        double x = 0, worst = 0, worstAt = 0;
        var block = B(BlockBrushKey); var slow = B("Warn");
        dc.PushClip(new RectangleGeometry(new Rect(0, LabelHeight, ActualWidth, BlockHeight)));
        foreach (var ms in frames)
        {
            if (x > ActualWidth) break;
            double w = ms / total * ActualWidth, gap = Math.Min(2, w * 0.25);
            bool stutter = ms >= SlowFromMs;
            var area = new Rect(x, LabelHeight + (stutter ? 0 : 4), Math.Max(0.5, w - gap), BlockHeight - (stutter ? 0 : 8));
            dc.DrawRoundedRectangle(stutter ? slow : block, null, area, Math.Min(2, area.Width / 3), Math.Min(2, area.Width / 3));
            if (stutter && ms > worst) { worst = ms; worstAt = Math.Min(x + area.Width / 2, ActualWidth); }
            x += w;
        }
        dc.Pop();
        if (worst > 0)
        {
            var label = Text($"{Words.Num(worst)} ms stutter", "Warn", FontWeights.SemiBold, 12);
            dc.DrawText(label, new Point(Math.Clamp(worstAt - label.Width / 2, 0, Math.Max(0, ActualWidth - label.Width)), 0));
        }
        if (!ShowAxis) return;
        double seconds = total / 1000, step = TimeChart.NiceStep(seconds * 0.75);
        if (ActualWidth < 360) step *= 2;
        double y = LabelHeight + BlockHeight + 3;
        for (double s = 0; s <= seconds + 1e-9; s += step)
        {
            var t = Text(s == 0 ? "0" : s.ToString("0.##", CultureInfo.InvariantCulture) + " s", "Text3", FontWeights.Normal, 11);
            double at = s / seconds * ActualWidth;
            double left = s == 0 ? 0 : Math.Abs(s - seconds) < 1e-6 ? ActualWidth - t.Width : Math.Clamp(at - t.Width / 2, 0, Math.Max(0, ActualWidth - t.Width));
            dc.DrawText(t, new Point(left, y));
        }
    }

    private FormattedText Text(string s, string brush, FontWeight weight, double size) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal), size, B(brush),
        VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer : FrameworkElementAutomationPeer
    {
        public Peer(FrameStrip owner) : base(owner) { }
        protected override string GetNameCore() => ((FrameStrip)Owner).Description;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
    }
}
