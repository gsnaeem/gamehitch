using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GameHitch.Core;
using GameHitch.Core.Analysis;

namespace GameHitch.App;

public partial class NoticePill : UserControl
{
    private static readonly Brush Higher = Frozen(0x4F, 0xD1, 0x8B), Lower = Frozen(0xF2, 0x6D, 0x6D), Same = Frozen(0xEC, 0xEE, 0xF2);

    public NoticePill() => InitializeComponent();

    public void Set(NoticeKind kind, string detail, string? subDetail = null)
    {
        Card.Visibility = Visibility.Collapsed;
        Shell.Visibility = Visibility.Visible;
        // the simple overlay is only the dot and the time, so the time takes the title's place
        if (kind == NoticeKind.Timer) { (Title.Text, detail) = (detail, ""); }
        else Title.Text = kind switch
        {
            NoticeKind.Recording => "Recording",
            NoticeKind.Saved => "Saved",
            NoticeKind.NoFrames => "No frames yet",
            NoticeKind.Countdown => "Timed test",
            NoticeKind.Incomplete => "Test incomplete",
            _ => "Couldn't record",
        };
        Dot.Fill = new SolidColorBrush(kind switch
        {
            NoticeKind.Recording or NoticeKind.Timer => Color.FromRgb(0xF0, 0x6A, 0x6A),
            NoticeKind.Saved => Color.FromRgb(0x4C, 0xD4, 0x8B),
            NoticeKind.Countdown => Color.FromRgb(0x32, 0xC7, 0xA8),
            _ => Color.FromRgb(0xF2, 0xB4, 0x4C),
        });
        Detail.Text = detail;
        Detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool hasSub = !string.IsNullOrWhiteSpace(subDetail);
        SubDetail.Text = subDetail ?? "";
        SubDetail.Visibility = hasSub ? Visibility.Visible : Visibility.Collapsed;
        Detail.MaxWidth = hasSub ? 420 : 300;
        Shell.CornerRadius = new CornerRadius(hasSub ? 12 : 21);
        Shell.Padding = hasSub ? new Thickness(16, 8, 18, 9) : new Thickness(16, 0, 18, 0);
    }

    /// <summary>
    /// Shows the full overlay. The limit and the comparison get their rows when they first have something to say and keep
    /// them from then on, so the card grows at most twice and never jumps back.
    /// </summary>
    public void SetOverlay(OverlayFrame frame)
    {
        Shell.Visibility = Visibility.Collapsed;
        Card.Visibility = Visibility.Visible;
        var t = frame.Text;
        Time.Text = frame.Time;
        Caption.Text = frame.Caption;
        Fps.Text = t.Fps;
        Low.Text = t.Low;
        FrameMs.Text = t.FrameMs;
        FrameUnit.Text = t.FrameMs == OverlayText.NoValue ? "" : " ms";

        Reserve(LimitRow, t.HasLimit);
        LimitName.Text = t.LimitName;
        LimitSure.Text = t.LimitConfidence;
        GpuMark.Visibility = t.Limit == LimiterKind.Gpu ? Visibility.Visible : Visibility.Hidden;
        CpuMark.Visibility = t.Limit == LimiterKind.Cpu ? Visibility.Visible : Visibility.Hidden;
        CapMark.Visibility = t.Limit == LimiterKind.Cap ? Visibility.Visible : Visibility.Hidden;

        Reserve(DiffRow, t.HasDiff);
        AvgDiff.Text = t.AvgDiff;
        AvgDiff.Foreground = Tone(t.AvgTone);
        LowDiff.Text = t.LowDiff;
        LowDiff.Foreground = Tone(t.LowTone);
        LowDiffBlock.Visibility = t.LowDiff.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool footer = LimitRow.Visibility != Visibility.Collapsed || DiffRow.Visibility != Visibility.Collapsed;
        Footer.Visibility = footer ? Visibility.Visible : Visibility.Collapsed;
        DiffRow.Margin = new Thickness(0, LimitRow.Visibility == Visibility.Collapsed ? 0 : 4, 0, 0);
    }

    private static void Reserve(UIElement row, bool has) =>
        row.Visibility = has ? Visibility.Visible : row.Visibility == Visibility.Collapsed ? Visibility.Collapsed : Visibility.Hidden;

    private static Brush Tone(int tone) => tone > 0 ? Higher : tone < 0 ? Lower : Same;

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
