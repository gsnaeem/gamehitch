using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace GameHitch.App;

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

    public double Low { get => (double)GetValue(LowProperty); set => SetValue(LowProperty, value); }
    public double Average { get => (double)GetValue(AverageProperty); set => SetValue(AverageProperty, value); }
    /// <summary>The screen's refresh rate; 0 draws no line.</summary>
    public double Refresh { get => (double)GetValue(RefreshProperty); set => SetValue(RefreshProperty, value); }
    /// <summary>Right end of the scale; 0 picks one that fits the values.</summary>
    public double Max { get => (double)GetValue(MaxProperty); set => SetValue(MaxProperty, value); }
    public string BrushKey { get => (string)GetValue(BrushKeyProperty); set => SetValue(BrushKeyProperty, value); }
    /// <summary>Background brush key used to halo the average dot so it separates cleanly from the bar.</summary>
    public string TrackBgKey { get => (string)GetValue(TrackBgKeyProperty); set => SetValue(TrackBgKeyProperty, value); }

    public static double Scale(double max, double average, double refresh) =>
        max > 0 ? max : Math.Max(10, Math.Ceiling(Math.Max(average, refresh) * 1.2 / 10) * 10);

    private const double Track = 6, Band = 16, Pad = 6;

    protected override Size MeasureOverride(Size available) => new(Math.Min(available.Width, 120), Band);

    /// <summary>The words for a screen reader.</summary>
    public string Description => $"1% low {Words.Num(Low)}, average {Words.Num(Average)} FPS" + (Refresh > 0 ? $", screen {Words.Num(Refresh)} Hz" : "");

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 20 || Average <= 0) return;
        double max = Scale(Max, Average, Refresh), mid = Band / 2, t = Track;
        double X(double v) => Math.Clamp(v / max, 0, 1) * (ActualWidth - Pad * 2) + Pad;
        var ink = B(BrushKey);
        dc.DrawRoundedRectangle(B("Surface2"), null, new Rect(0, mid - t / 2, ActualWidth, t), t / 2, t / 2);
        var span = ink.Clone(); span.Opacity = 0.55;
        dc.DrawRectangle(span, null, new Rect(X(Math.Min(Low, Average)), mid - t / 2, Math.Max(0, X(Average) - X(Low)), t));
        dc.DrawRoundedRectangle(ink, null, new Rect(X(Low) - 2, mid - t / 2 - 4, 4, t + 8), 2, 2);
        if (Refresh > 0)
        {
            var pen = new Pen(B("Text"), 1.6) { DashStyle = new DashStyle(new double[] { 2, 1.6 }, 0) };
            dc.DrawLine(pen, new Point(X(Refresh), 0), new Point(X(Refresh), Band));
        }
        dc.DrawEllipse(ink, new Pen(B(TrackBgKey), 1.5), new Point(X(Average), mid), t / 2 + 2.5, t / 2 + 2.5);
    }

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
