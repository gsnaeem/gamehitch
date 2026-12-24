using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace GameBench.App;

/// <summary>A 24×24 stroke icon drawn in the surrounding text colour. Decoration only: the control around it carries the name.</summary>
public sealed class Icon : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(Icon),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size available) => new(Size, Size);

    protected override void OnRender(DrawingContext dc)
    {
        if (Data is null) return;
        dc.PushTransform(new ScaleTransform(Size / 24, Size / 24));
        dc.DrawGeometry(null, new Pen(Foreground, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, Data);
        dc.Pop();
    }
}

/// <summary>The hotkey as keyboard keys.</summary>
public sealed class KeyCaps : ContentControl
{
    public static readonly DependencyProperty KeysProperty = DependencyProperty.Register(nameof(Keys), typeof(IReadOnlyList<string>), typeof(KeyCaps),
        new PropertyMetadata(null, (d, _) => ((KeyCaps)d).Build()));
    public IReadOnlyList<string>? Keys { get => (IReadOnlyList<string>?)GetValue(KeysProperty); set => SetValue(KeysProperty, value); }
    private bool _large = true;
    public bool Large { get => _large; set { _large = value; Build(); } }

    public KeyCaps() { Focusable = false; IsTabStop = false; }

    private void Build()
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        bool first = true;
        foreach (var key in Keys ?? Array.Empty<string>())
        {
            if (!first)
            {
                var plus = new TextBlock { Text = "+", FontSize = Large ? 14 : 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Large ? 7 : 4, 0, Large ? 7 : 4, 0) };
                plus.SetResourceReference(TextBlock.ForegroundProperty, "Text3");
                panel.Children.Add(plus);
            }
            first = false;
            var text = new TextBlock { Text = key, FontWeight = FontWeights.SemiBold, FontSize = Large ? 18 : 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            text.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            double radius = Large ? 9 : 5;
            var face = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(radius), Child = text, MinWidth = Large ? 56 : 26, Height = Large ? 50 : 22, Padding = new Thickness(Large ? 16 : 7, 0, Large ? 16 : 7, 0) };
            face.SetResourceReference(Border.BackgroundProperty, "KeyBg");
            face.SetResourceReference(Border.BorderBrushProperty, "KeyBorder");
            var edge = new Border { CornerRadius = new CornerRadius(radius), Padding = new Thickness(0, 0, 0, Large ? 4 : 2), Child = face };
            edge.SetResourceReference(Border.BackgroundProperty, "KeyEdge");
            panel.Children.Add(edge);
        }
        Content = panel;
        AutomationProperties.SetName(this, "Hotkey: " + string.Join(" plus ", Keys ?? Array.Empty<string>()));
    }
}

/// <summary>Lays children out in a row and hides the optional ones when space runs out.</summary>
public static class Responsive
{
    /// <summary>True when the window is narrower than 1020 px; inherited by every view.</summary>
    public static readonly DependencyProperty CompactProperty = DependencyProperty.RegisterAttached("Compact", typeof(bool), typeof(Responsive),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static void SetCompact(DependencyObject o, bool v) => o.SetValue(CompactProperty, v);
    public static bool GetCompact(DependencyObject o) => (bool)o.GetValue(CompactProperty);
}
