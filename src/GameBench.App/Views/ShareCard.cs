using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameBench.Platform.Sys;

namespace GameBench.App;

/// <summary>The picture people post: game name, the numbers, the verdict and the PC parts. Nothing else:
/// no titles, notes, dates, paths or account names.</summary>
public static class ShareCard
{
    public const int Width = 1200, Height = 630;

    public static FrameworkElement For(ReportViewModel report, HardwareInfo? hardware)
    {
        var stack = new StackPanel { ClipToBounds = true };
        stack.Children.Add(Text(report.GameName, 40, "Text", FontWeights.SemiBold, 0, trim: true));
        stack.Children.Add(Text(report.Headline, 24, "Text2", FontWeights.Normal, 6));

        var figures = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 26, 0, 0) };
        foreach (var (value, name) in new[] { (report.Avg, "average FPS"), (report.Low, "1% low FPS"), (report.StutterCount, report.StutterUnit) })
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 64, 0) };
            cell.Children.Add(Text(value, 64, "Text", FontWeights.SemiBold, 0));
            cell.Children.Add(Text(name, 18, "Text3", FontWeights.Normal, 0));
            figures.Children.Add(cell);
        }
        stack.Children.Add(figures);

        // the whole recording, whatever stretch the report happens to be zoomed to
        var chart = new TimeChart { Data = report.Data is { } data ? ReportViewModel.BuildFpsChart(data) : null, Height = 170, Margin = new Thickness(0, 20, 0, 0), Focusable = false };
        stack.Children.Add(chart);

        stack.Children.Add(Text($"{report.LimitName}: {report.LimitDetail}", 20, "Text", FontWeights.SemiBold, 20));
        stack.Children.Add(new PaceRuler { Low = report.LowValue, Average = report.AvgValue, Refresh = report.RefreshValue, BrushKey = report.RulerBrush,
                                           Size = RulerSize.Large, Labels = RulerLabels.Values, Margin = new Thickness(0, 10, 0, 0) });

        var footer = new DockPanel();
        var brand = Text("GameBench", 18, "AccentText", FontWeights.SemiBold, 0);
        DockPanel.SetDock(brand, Dock.Right);
        footer.Children.Add(brand);
        footer.Children.Add(Text(Parts(hardware), 16, "Text3", FontWeights.Normal, 0, trim: true));

        var page = new DockPanel { Margin = new Thickness(56, 36, 56, 26) };
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(footer);
        page.Children.Add(stack);
        var root = new Border { Width = Width, Height = Height, Child = page };
        root.SetResourceReference(Border.BackgroundProperty, "Bg");
        return root;
    }

    public static string Parts(HardwareInfo? h)
    {
        if (h is null) return "";
        var display = h.Display.Width > 0 ? $"{h.Display.Width}×{h.Display.Height} at {h.Display.CurrentHz} Hz" : "";
        return string.Join("  ·  ", new[] { h.Gpu.Name, h.Cpu.Trim(), display }.Where(x => x.Length > 0));
    }

    private static TextBlock Text(string text, double size, string brush, FontWeight weight, double top, bool trim = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = weight, Margin = new Thickness(0, top, 0, 0), TextWrapping = trim ? TextWrapping.NoWrap : TextWrapping.Wrap };
        if (trim) block.TextTrimming = TextTrimming.CharacterEllipsis;
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        block.SetResourceReference(TextBlock.FontFamilyProperty, size >= 24 ? "DisplayFont" : "UiFont");
        return block;
    }

    public static BitmapSource Render(FrameworkElement card)
    {
        card.Measure(new Size(Width, Height));
        card.Arrange(new Rect(0, 0, Width, Height));
        card.UpdateLayout();
        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(card);
        bitmap.Freeze();
        return bitmap;
    }

    public static void Save(BitmapSource image, string path)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }
}
