using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GameBench.App;

public partial class NoticePill : UserControl
{
    public NoticePill() => InitializeComponent();

    public void Set(NoticeKind kind, string detail)
    {
        (Title.Text, var colour) = kind switch
        {
            NoticeKind.Recording => ("Recording", Color.FromRgb(0xF0, 0x6A, 0x6A)),
            NoticeKind.Saved => ("Saved", Color.FromRgb(0x4C, 0xD4, 0x8B)),
            NoticeKind.NoFrames => ("No frames yet", Color.FromRgb(0xF2, 0xB4, 0x4C)),
            _ => ("Couldn't record", Color.FromRgb(0xF2, 0xB4, 0x4C)),
        };
        Dot.Fill = new SolidColorBrush(colour);
        Detail.Text = detail;
        Detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
