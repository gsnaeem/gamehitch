using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GameBench.App;

/// <summary>One track with a handle for each end of a stretch (WPF has no such control). Each handle takes focus: arrows move it a
/// second, Page Up and Page Down ten, Home and End as far as it goes.</summary>
public sealed class RangeSlider : Panel
{
    private static DependencyProperty Register(string name, FrameworkPropertyMetadataOptions options) =>
        DependencyProperty.Register(name, typeof(double), typeof(RangeSlider),
            new FrameworkPropertyMetadata(0.0, options | FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), FrameworkPropertyMetadataOptions.None);
    public static readonly DependencyProperty FromProperty = Register(nameof(From), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault);
    public static readonly DependencyProperty ToProperty = Register(nameof(To), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault);

    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double From { get => (double)GetValue(FromProperty); set => SetValue(FromProperty, value); }
    public double To { get => (double)GetValue(ToProperty); set => SetValue(ToProperty, value); }

    private const double Handle = 22;
    private readonly RangeHandle _from, _to;
    private readonly Action _redraw;

    public RangeSlider()
    {
        _from = new RangeHandle(this, false); _to = new RangeHandle(this, true);
        Children.Add(_from); Children.Add(_to);
        _redraw = InvalidateVisual;
        Loaded += (_, _) => ThemeManager.Changed += _redraw;
        Unloaded += (_, _) => ThemeManager.Changed -= _redraw;
    }

    private double Fraction(double v) => Maximum > 0 ? Math.Clamp(v / Maximum, 0, 1) : 0;
    private double X(double v) => Handle / 2 + Fraction(v) * Math.Max(0, ActualWidth - Handle);

    internal double Value(bool end) => end ? To : From;
    internal void Move(bool end, double value)
    {
        value = Math.Clamp(value, end ? From : 0, end ? Maximum : To);
        SetCurrentValue(end ? ToProperty : FromProperty, value);
    }
    internal double PerPixel => Maximum / Math.Max(1, ActualWidth - Handle);

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement c in Children) c.Measure(new Size(Handle, Handle));
        return new Size(double.IsInfinity(available.Width) ? 200 : available.Width, Handle + 8);
    }

    protected override Size ArrangeOverride(Size size)
    {
        double X(double v) => Handle / 2 + Fraction(v) * Math.Max(0, size.Width - Handle);
        _from.Arrange(new Rect(X(From) - Handle / 2, (size.Height - Handle) / 2, Handle, Handle));
        _to.Arrange(new Rect(X(To) - Handle / 2, (size.Height - Handle) / 2, Handle, Handle));
        return size;
    }

    protected override void OnRender(DrawingContext dc)
    {
        Brush B(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;
        double y = ActualHeight / 2 - 3;
        dc.DrawRoundedRectangle(B("BorderStrong"), null, new Rect(Handle / 2, y, Math.Max(0, ActualWidth - Handle), 6), 3, 3);
        dc.DrawRectangle(B("Accent"), null, new Rect(X(From), y, Math.Max(0, X(To) - X(From)), 6));
    }
}

public sealed class RangeHandle : Thumb
{
    private readonly RangeSlider _owner;
    private readonly bool _end;
    private double _exact;

    internal RangeHandle(RangeSlider owner, bool end)
    {
        _owner = owner; _end = end;
        Focusable = true; IsTabStop = true; Cursor = Cursors.Hand;
        SetResourceReference(StyleProperty, "RangeHandle");
        AutomationProperties.SetName(this, end ? "End of the part to measure, in seconds" : "Start of the part to measure, in seconds");
        DragStarted += (_, _) => { Focus(); _exact = _owner.Value(_end); };
        DragDelta += (_, e) => { _exact += e.HorizontalChange * _owner.PerPixel; _owner.Move(_end, _exact); };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double v = _owner.Value(_end);
        double? next = e.Key switch
        {
            Key.Left or Key.Down => v - 1, Key.Right or Key.Up => v + 1, Key.PageDown => v - 10, Key.PageUp => v + 10,
            Key.Home => 0, Key.End => _owner.Maximum, _ => null,
        };
        if (next is not double n) return;
        _owner.Move(_end, n);
        e.Handled = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer : FrameworkElementAutomationPeer, IRangeValueProvider
    {
        public Peer(RangeHandle owner) : base(owner) { }
        private RangeHandle H => (RangeHandle)Owner;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.RangeValue ? this : base.GetPattern(pattern);
        public bool IsReadOnly => false;
        public double Minimum => 0;
        public double Maximum => H._owner.Maximum;
        public double SmallChange => 1;
        public double LargeChange => 10;
        public double Value => H._owner.Value(H._end);
        public void SetValue(double value) => H._owner.Move(H._end, value);
    }
}
