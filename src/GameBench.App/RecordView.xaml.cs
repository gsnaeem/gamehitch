using System.Windows.Controls;

namespace GameBench.App;

public partial class RecordView : UserControl
{
    private RecorderViewModel? _vm;

    public RecordView()
    {
        InitializeComponent();
        ChartBuilder.Style(LivePlot);
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null) _vm.LiveUpdated -= Redraw;
            _vm = e.NewValue as RecorderViewModel;
            if (_vm is not null) _vm.LiveUpdated += Redraw;
        };
    }

    private void Redraw() { if (_vm is not null) ChartBuilder.LiveFps(LivePlot, _vm.LiveHistory); }
}
