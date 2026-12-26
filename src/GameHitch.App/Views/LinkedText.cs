using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace GameHitch.App;

/// <summary>Shows a text with its web addresses as links that open in the browser.</summary>
public static partial class LinkedText
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(LinkedText), new PropertyMetadata(null, OnText));
    public static void SetText(DependencyObject o, string value) => o.SetValue(TextProperty, value);
    public static string GetText(DependencyObject o) => (string)o.GetValue(TextProperty);

    [GeneratedRegex("(https://[^\\s,()]+?)(?=\\.?(?:[\\s,()]|$))")]
    private static partial Regex Address();

    public static IReadOnlyList<(string Text, Uri? Link)> Split(string text) =>
        Address().Split(text).Select((part, i) => (part, i % 2 == 1 ? new Uri(part) : null)).ToList();

    private static void OnText(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not TextBlock block) return;
        block.Inlines.Clear();
        foreach (var (text, link) in Split(e.NewValue as string ?? ""))
        {
            if (link is null) { block.Inlines.Add(new Run(text)); continue; }
            var hyperlink = new Hyperlink(new Run(text)) { NavigateUri = link };
            hyperlink.SetResourceReference(TextElement.ForegroundProperty, "AccentText");
            hyperlink.RequestNavigate += (_, a) =>
            {
                try { Process.Start(new ProcessStartInfo(a.Uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception) { /* no browser to open it with: the address is on screen */ }
                a.Handled = true;
            };
            block.Inlines.Add(hyperlink);
        }
    }
}
