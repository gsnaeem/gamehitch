
namespace GameBench.App;

public enum NoticeCorner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct PixelRect(int Left, int Top, int Width, int Height);

public static class Placement
{
    public const double MarginDip = 24;

    public static NoticeCorner Corner(string? text) => Enum.TryParse<NoticeCorner>(text, true, out var c) && Enum.IsDefined(c) ? c : NoticeCorner.TopRight;

    /// <summary>Where a window of <paramref name="widthDip"/> × <paramref name="heightDip"/> goes on a monitor, in pixels.</summary>
    public static PixelRect Position(PixelRect monitor, double widthDip, double heightDip, double scale, NoticeCorner corner)
    {
        int w = (int)Math.Ceiling(widthDip * scale), h = (int)Math.Ceiling(heightDip * scale), m = (int)Math.Round(MarginDip * scale);
        bool right = corner is NoticeCorner.TopRight or NoticeCorner.BottomRight, bottom = corner is NoticeCorner.BottomLeft or NoticeCorner.BottomRight;
        return new PixelRect(right ? monitor.Left + monitor.Width - w - m : monitor.Left + m,
                             bottom ? monitor.Top + monitor.Height - h - m : monitor.Top + m, w, h);
    }
}
