using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace GameBench.App;

public enum RulerSize { Small, Regular, Large }

/// <summary>What is written on a <see cref="PaceRuler"/>: nothing, one sentence under it, or each mark's number.</summary>
public enum RulerLabels { None, Caption, Values }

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
    public RulerSize Size { get => (RulerSize)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public RulerLabels Labels { get => (RulerLabels)GetValue(LabelsProperty); set => SetValue(LabelsProperty, value); }

    public static double Scale(double max, double average, double refresh) =>
        max > 0 ? max : Math.Max(10, Math.Ceiling(Math.Max(average, refresh) * 1.2 / 10) * 10);

    private double Track => Size switch { RulerSize.Small => 6, RulerSize.Large => 12, _ => 8 };
    private double Band => Track + 10;

    protected override Size MeasureOverride(Size available) =>
        new(Math.Min(available.Width, 120), Band + (Labels == RulerLabels.None ? 0 : 20));

    /// <summary>The words for a screen reader, and for the caption.</summary>
    public string Description => $"1% low {Words.Num(Low)}, average {Words.Num(Average)} FPS" + (Refresh > 0 ? $", screen {Words.Num(Refresh)} Hz" : "");

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 20 || Average <= 0) return;
        double max = Scale(Max, Average, Refresh), mid = Band / 2, t = Track;
        double X(double v) => Math.Clamp(v / max, 0, 1) * (ActualWidth - 12) + 6;
        var ink = B(BrushKey);
        dc.DrawRoundedRectangle(B("Surface2"), null, new Rect(0, mid - t / 2, ActualWidth, t), t / 2, t / 2);
        var span = ink.Clone(); span.Opacity = 0.55;
        dc.DrawRectangle(span, null, new Rect(X(Math.Min(Low, Average)), mid - t / 2, Math.Max(0, X(Average) - X(Low)), t));
        dc.DrawRoundedRectangle(ink, null, new Rect(X(Low) - 2, mid - t / 2 - 4, 4, t + 8), 2, 2);
        dc.DrawEllipse(ink, new Pen(B("Bg"), 1.5), new Point(X(Average), mid), t / 2 + 2.5, t / 2 + 2.5);
        if (Refresh > 0)
        {
            var pen = new Pen(B("Text"), 1.6) { DashStyle = new DashStyle(new double[] { 2, 1.6 }, 0) };
            dc.DrawLine(pen, new Point(X(Refresh), 0), new Point(X(Refresh), Band));
        }
        if (Labels == RulerLabels.Caption)
        {
            var text = Text("1% low to average" + (Refresh > 0 ? $", dashed line is your {Words.Num(Refresh)} Hz screen" : ""), "Text3");
            text.MaxTextWidth = ActualWidth; text.MaxLineCount = 1; text.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(text, new Point(ActualWidth - text.Width, Band + 3));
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
                dc.DrawText(text, new Point(left, Band + 3));
                taken = left + text.Width;
            }
        }
    }

    private FormattedText Text(string s, string brush) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
        new Typeface("Segoe UI Variable Text, Segoe UI"), 11.5, B(brush), VisualTreeHelper.GetDpi(this).PixelsPerDip);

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
