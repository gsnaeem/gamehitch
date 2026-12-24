using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace GameBench.App;

public enum RulerSize { Small, Regular, Large }

/// <summary>What is written on a <see cref="PaceRuler"/>: nothing, one sentence under it, each mark's number, or the full Home callouts.</summary>
public enum RulerLabels { None, Caption, Values, Detailed }

/// <summary>One frame rate scale: a bar from the 1% low (upright tick) to the average (dot), and a dashed line at the screen's
/// refresh rate. It knows nothing about reports, so any screen can use it; give several the same <see cref="Max"/> to compare them.</summary>
public sealed class PaceRuler : ThemedVisual
{
    private static DependencyProperty Number(string name) => DependencyProperty.Register(name, typeof(double), typeof(PaceRuler),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LowProperty = Number(nameof(Low));
    public static readonly DependencyProperty AverageProperty = Number(nameof(Average));
    public static readonly DependencyProperty RefreshProperty = Number(nameof(Refresh));
    public static readonly DependencyProperty MaxProperty = Number(nameof(Max));
    public static readonly DependencyProperty BrushKeyProperty = DependencyProperty.Register(nameof(BrushKey), typeof(string), typeof(PaceRuler),
        new FrameworkPropertyMetadata("Accent", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackBgKeyProperty = DependencyProperty.Register(nameof(TrackBgKey), typeof(string), typeof(PaceRuler),
        new FrameworkPropertyMetadata("Bg", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(RulerSize), typeof(PaceRuler),
        new FrameworkPropertyMetadata(RulerSize.Regular, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LabelsProperty = DependencyProperty.Register(nameof(Labels), typeof(RulerLabels), typeof(PaceRuler),
        new FrameworkPropertyMetadata(RulerLabels.None, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public double Low { get => (double)GetValue(LowProperty); set => SetValue(LowProperty, value); }
    public double Average { get => (double)GetValue(AverageProperty); set => SetValue(AverageProperty, value); }
    /// <summary>The screen's refresh rate; 0 draws no line.</summary>
    public double Refresh { get => (double)GetValue(RefreshProperty); set => SetValue(RefreshProperty, value); }
    /// <summary>Right end of the scale; 0 picks one that fits the values.</summary>
    public double Max { get => (double)GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
    public string BrushKey { get => (string)GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }
    /// <summary>Background brush key used to halo the average dot so it separates cleanly from the bar.</summary>
    public string TrackBgKey { get => (string)GetValue(TrackBgKeyProperty); set => SetValue(TrackBgKeyProperty, value); }
    public RulerSize Size { get => (RulerSize)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public RulerLabels Labels { get => (RulerLabels)GetValue(LabelsProperty); set => SetValue(LabelsProperty, value); }

    public static double Scale(double max, double average, double refresh) =>
        max > 0 ? max : Math.Max(10, Math.Ceiling(Math.Max(average, refresh) * 1.2 / 10) * 10);

    private double Track => Size switch { RulerSize.Small => 6, RulerSize.Large => 12, _ => 8 };
    private double Band => Track + 10;
    private double TopPad => Labels == RulerLabels.Detailed ? 30 : 0;

    protected override Size MeasureOverride(Size available) => Labels == RulerLabels.Detailed
        ? new(Math.Min(available.Width, 120), TopPad + Band + 42)
        : new(Math.Min(available.Width, 120), Band + (Labels == RulerLabels.None ? 0 : 20));

    /// <summary>The words for a screen reader, and for the caption.</summary>
    public string Description => $"1% low {Words.Num(Low)}, average {Words.Num(Average)} FPS" + (Refresh > 0 ? $", screen {Words.Num(Refresh)} Hz" : "");

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 20 || Average <= 0) return;
        double max = Scale(Max, Average, Refresh), top = TopPad, mid = top + Band / 2, t = Track;
        double pad = Size == RulerSize.Large ? 8 : 6;
        double X(double v) => Math.Clamp(v / max, 0, 1) * (ActualWidth - pad * 2) + pad;
        var ink = B(BrushKey);
        dc.DrawRoundedRectangle(B("Surface2"), null, new Rect(0, mid - t / 2, ActualWidth, t), t / 2, t / 2);
        var span = ink.Clone(); span.Opacity = 0.55;
        dc.DrawRectangle(span, null, new Rect(X(Math.Min(Low, Average)), mid - t / 2, Math.Max(0, X(Average) - X(Low)), t));
        dc.DrawRoundedRectangle(ink, null, new Rect(X(Low) - 2, mid - t / 2 - 4, 4, t + 8), 2, 2);
        if (Refresh > 0)
        {
            var pen = new Pen(B("Text"), 1.6) { DashStyle = new DashStyle(new double[] { 2, 1.6 }, 0) };
            dc.DrawLine(pen, new Point(X(Refresh), Labels == RulerLabels.Detailed ? top - 10 : top), new Point(X(Refresh), top + Band));
        }
        dc.DrawEllipse(ink, new Pen(B(TrackBgKey), 1.5), new Point(X(Average), mid), t / 2 + 2.5, t / 2 + 2.5);

        if (Labels == RulerLabels.Caption)
        {
            var text = Text("1% low to average" + (Refresh > 0 ? $", dashed line is your {Words.Num(Refresh)} Hz screen" : ""), "Text3");
            text.MaxTextWidth = ActualWidth; text.MaxLineCount = 1; text.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(text, new Point(ActualWidth - text.Width, top + Band + 3));
        }
        else if (Labels == RulerLabels.Values)
        {
            double taken = double.NegativeInfinity;
            var marks = new List<(double At, string Text)> { (Low, "low " + Words.Num(Low)), (Average, "average " + Words.Num(Average)) };
            if (Refresh > 0) marks.Add((Refresh, Words.Num(Refresh) + " Hz"));
            foreach (var (at, words) in marks.OrderBy(m => m.At))
            {
                var text = Text(words, "Text2");
                double left = Math.Max(Math.Clamp(X(at) - text.Width / 2, 0, Math.Max(0, ActualWidth - text.Width)), taken + 6);
                if (left + text.Width > ActualWidth) continue;
                dc.DrawText(text, new Point(left, top + Band + 3));
                taken = left + text.Width;
            }
        }
        else if (Labels == RulerLabels.Detailed)
        {
            // Big average callout above the dot.
            var avgNum = Text(Words.Num(Average), "Text", 22, FontWeights.Bold, display: true);
            var avgUnit = Text(" FPS average", "Text2", 12, FontWeights.SemiBold);
            double avgW = avgNum.Width + avgUnit.Width;
            double avgLeft = Math.Clamp(X(Average) - avgW / 2, 0, Math.Max(0, ActualWidth - avgW));
            dc.DrawText(avgNum, new Point(avgLeft, top - avgNum.Height - 2));
            dc.DrawText(avgUnit, new Point(avgLeft + avgNum.Width, top - avgUnit.Height - 5));

            // Screen refresh label beside the dashed line.
            if (Refresh > 0 && ActualWidth >= 320)
            {
                var hz = Text($"Your screen: {Words.Num(Refresh)} Hz", "Text2", 11.5, FontWeights.Normal);
                double hx = X(Refresh);
                double hLeft = hx + 7 + hz.Width <= ActualWidth ? hx + 7 : Math.Max(0, hx - hz.Width - 7);
                if (hLeft > avgLeft + avgW + 10 || hLeft + hz.Width < avgLeft - 10)
                    dc.DrawText(hz, new Point(hLeft, top - 12));
            }

            // 1% low callout just below the tick.
            var lowNum = Text(Words.Num(Low), "Text", 13.5, FontWeights.Bold);
            var lowUnit = Text(ActualWidth < 360 ? " (1% low)" : " in the slowest moments (1% low)", "Text2", 12, FontWeights.Normal);
            double lowW = lowNum.Width + lowUnit.Width;
            double lowLeft = Math.Clamp(X(Low) - lowNum.Width / 2, 0, Math.Max(0, ActualWidth - lowW));
            double lowY = top + Band + 2;
            dc.DrawText(lowNum, new Point(lowLeft, lowY));
            dc.DrawText(lowUnit, new Point(lowLeft + lowNum.Width, lowY + 1.5));

            // Even scale ticks along the bottom.
            double step = NiceTick(max, ActualWidth);
            double tickY = top + Band + 24;
            for (double v = 0; v <= max + 1e-6; v += step)
            {
                var tick = Text(Words.Num(v), "Text3", 11, FontWeights.Normal);
                double tx = v == 0 ? 0 : Math.Abs(v - max) < 1e-6 ? ActualWidth - tick.Width : Math.Clamp(X(v) - tick.Width / 2, 0, ActualWidth - tick.Width);
                dc.DrawText(tick, new Point(tx, tickY));
            }
        }
    }

    private static double NiceTick(double max, double width)
    {
        int target = width < 380 ? 3 : 4;
        double raw = max / target;
        double[] steps = { 10, 20, 25, 30, 50, 60, 100, 150, 200, 250, 500 };
        foreach (var s in steps) if (s >= raw) return s;
        return Math.Ceiling(raw / 100) * 100;
    }

    private FormattedText Text(string s, string brush, double size = 11.5, FontWeight? weight = null, bool display = false) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily(display ? "Segoe UI Variable Display, Segoe UI Variable Text, Segoe UI" : "Segoe UI Variable Text, Segoe UI"),
                         FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, B(brush), VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer : FrameworkElementAutomationPeer
    {
        public Peer(PaceRuler owner) : base(owner) { }
        protected override string GetNameCore() => ((PaceRuler)Owner).Description;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
    }
}
