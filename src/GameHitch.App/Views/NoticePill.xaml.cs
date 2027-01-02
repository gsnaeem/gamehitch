using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GameHitch.App;

public partial class NoticePill : UserControl
{
    public NoticePill() => InitializeComponent();

    public void Set(NoticeKind kind, string detail, string? subDetail = null)
    {
        (Title.Text, var colour) = kind switch
        {
            NoticeKind.Recording => ("Recording", Color.FromRgb(0xF0, 0x6A, 0x6A)),
            NoticeKind.Saved => ("Saved", Color.FromRgb(0x4C, 0xD4, 0x8B)),
            NoticeKind.NoFrames => ("No frames yet", Color.FromRgb(0xF2, 0xB4, 0x4C)),
            NoticeKind.Countdown => ("Timed test", Color.FromRgb(0x32, 0xC7, 0xA8)),
            NoticeKind.Incomplete => ("Test incomplete", Color.FromRgb(0xF2, 0xB4, 0x4C)),
            _ => ("Couldn't record", Color.FromRgb(0xF2, 0xB4, 0x4C)),
        };
        Dot.Fill = new SolidColorBrush(colour);
        Detail.Text = detail;
        Detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool hasSub = !string.IsNullOrWhiteSpace(subDetail);
        SubDetail.Text = subDetail ?? "";
        SubDetail.Visibility = hasSub ? Visibility.Visible : Visibility.Collapsed;
        Detail.MaxWidth = hasSub ? 420 : 300;
        Shell.CornerRadius = new CornerRadius(hasSub ? 12 : 21);
        Shell.Padding = hasSub ? new Thickness(16, 8, 18, 9) : new Thickness(16, 0, 18, 0);
    }
}
