using System.Windows;
using System.Windows.Controls;

namespace GameHitch.App;

/// <summary>Groups of different heights in as many equal columns as fit, each group going to the shortest column.</summary>
public sealed class ColumnsPanel : Panel
{
    private const double MinColumn = 230;

    protected override Size MeasureOverride(Size available) => Lay(double.IsInfinity(available.Width) ? MinColumn * 2 : available.Width, false);
    protected override Size ArrangeOverride(Size size) { Lay(size.Width, true); return size; }

    private Size Lay(double width, bool arrange)
    {
        int columns = Math.Max(1, (int)(width / MinColumn));
        var heights = new double[columns];
        double w = width / columns;
        foreach (UIElement child in InternalChildren)
        {
            int c = Array.IndexOf(heights, heights.Min());
            if (arrange) child.Arrange(new Rect(c * w, heights[c], w, child.DesiredSize.Height));
            else child.Measure(new Size(w, double.PositiveInfinity));
            heights[c] += child.DesiredSize.Height;
        }
        return new Size(width, heights.Max());
    }
}
