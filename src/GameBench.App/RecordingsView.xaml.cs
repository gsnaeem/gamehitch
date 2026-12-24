using System.Windows;
using System.Windows.Controls;

namespace GameBench.App;

public partial class RecordingsView : UserControl
{
    private RecordingsViewModel? _vm;
    public void ScrollAnalysisTo(double y) { AnalysisScroll.ScrollToVerticalOffset(y); AnalysisScroll.UpdateLayout(); }

    public RecordingsView()
    {
        InitializeComponent();
        foreach (var p in new[] { FpsPlot, FrameTimePlot, LoadPlot, LimitPlot, HistPlot, PctPlot, InspectPlot }) ChartBuilder.Style(p);
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null) { _vm.AnalysisChanged -= RebuildAll; _vm.InspectChanged -= RebuildInspect; }
            _vm = e.NewValue as RecordingsViewModel;
            if (_vm is not null) { _vm.AnalysisChanged += RebuildAll; _vm.InspectChanged += RebuildInspect; RebuildAll(); }
        };
    }

    private void RebuildAll()
    {
        if (_vm is null) return;
        var a = _vm.A; var b = _vm.B; var goal = _vm.GoalTargets;
        ChartBuilder.Fps(FpsPlot, a, b, goal, _vm.NameA, _vm.NameB);
        ChartBuilder.FrameTime(FrameTimePlot, a, b, goal, _vm.NameA, _vm.NameB);
        ChartBuilder.Load(LoadPlot, a, b);
        ChartBuilder.LimitStrip(LimitPlot, a);
        ChartBuilder.Histogram(HistPlot, a, b, goal);
        ChartBuilder.Percentiles(PctPlot, a, b);
        RebuildInspect();
    }

    private void RebuildInspect()
    {
        if (_vm is null) return;
        ChartBuilder.Inspect(InspectPlot, _vm.A, _vm.InspectStart, _vm.InspectWindow, _vm.GoalTargets);
    }
}
