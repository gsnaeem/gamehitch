using System.Windows;
using System.Windows.Controls;

namespace GameHitch.App;
// Code-behind for views with no behaviour of their own.
public partial class FirstRunView : UserControl { public FirstRunView() => InitializeComponent(); }
public partial class HomeView : UserControl { public HomeView() => InitializeComponent(); }
public partial class CompareView : UserControl
{
    public CompareView()
    {
        InitializeComponent();
        Scroll.IsVisibleChanged += (_, _) => { if (Scroll.IsVisible) Scroll.ScrollToTop(); };
    }
}

/// <summary>Keep the label, Before, After and change aligned across all sections and the pinned pickers.</summary>
public sealed class CompareColumns : Grid
{
    public CompareColumns()
    {
        foreach (int width in new[] { 4, 5, 5, 2 })
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
    }
}

public partial class RecordingsView : UserControl
{
    public RecordingsView() => InitializeComponent();
}

public partial class ChangesView : UserControl
{
    public ChangesView() => InitializeComponent();
}
