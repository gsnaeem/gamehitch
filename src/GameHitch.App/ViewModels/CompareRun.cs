using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Core.Analysis;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Core.Summary;

namespace GameHitch.App;

/// <summary>One side of Compare. Each run has its own selected stutter, but both use the same time scales.</summary>
public sealed class CompareRun : Observable
{
    private static readonly IComparer<FrameRow> ByTime = Comparer<FrameRow>.Create((a, b) => a.TimeSec.CompareTo(b.TimeSec));
    private readonly Action _selectionChanged;
    private int _index;
    private MomentPick? _moment;

    internal CompareRun(Analysed data, bool before, double duration, Action selectionChanged, LimitReport limit)
    {
        Data = data;
        _selectionChanged = selectionChanged;
        Name = before ? "Before" : "After";
        BrushKey = before ? "ChartCompareA" : "Accent";
        var a = data.Analysis;
        (LimitName, LimitDetail) = ReportViewModel.LimitWords(a.Limiter);
        Verdict = Words.Headline(a.Limiter, a.Hitches, a.Summary.AvgFps, a.Summary.P1Fps);
        (TryTitle, TryWhy) = Words.TryNext(a.Limiter, a.Hitches, a.Summary.AvgFps, limit);
        var fps = ReportViewModel.BuildFpsChart(data);
        Fps = fps with
        {
            XTo = duration,
            Shades = duration > fps.XTo + 1 ? [.. fps.Shades, new ChartShade(fps.XTo, duration, "Not recorded")] : fps.Shades,
        };
        Readings = PcReadings.Summarize(data);
        Hardware = PcReadings.Rows(data.Telemetry, Readings, Fps);
        Unread = Hardware.Count == 0 ? "No hardware readings" : PcReadings.Unread(data.Telemetry);

        _index = HasStutters ? Enumerable.Range(0, Stutters.Count).MaxBy(i => Stutters[i].Ms) : -1;
        PreviousCommand = new RelayCommand(() => Select(_index - 1), () => _index > 0);
        NextCommand = new RelayCommand(() => Select(_index + 1), () => _index + 1 < Stutters.Count);
        ChooseCommand = new RelayCommand(p =>
        {
            if (p is double time && HasStutters)
                Select(Enumerable.Range(0, Stutters.Count).MinBy(i => Math.Abs(Stutters[i].T - time)));
        });
    }

    internal Analysed Data { get; }
    internal ChartData Fps { get; }
    internal TelemetrySummary? Readings { get; }
    internal IReadOnlyList<HardwareRow> Hardware { get; }
    public string Unread { get; }
    public string Name { get; }
    public string BrushKey { get; }
    public string Measured => Words.Duration(Data.Analysis.AnalysedSec);
    public LimiterKind Limit => Data.Analysis.Limiter.Verdict;
    public string LimitName { get; }
    public string LimitDetail { get; }
    public string Verdict { get; }
    public string TryTitle { get; }
    public string TryWhy { get; }

    private IReadOnlyList<Spike> Stutters => Data.Analysis.Hitches.All;
    internal Spike? Selected => _index >= 0 ? Stutters[_index] : null;
    public bool HasStutters => Stutters.Count > 0;
    public string Position => HasStutters ? $"{_index + 1} of {Stutters.Count}" : "No stutters";
    public ICommand PreviousCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand ChooseCommand { get; }
    public ChartData? FrameChart { get; private set; }
    public string StripLabel => _moment?.Label ?? "";
    public string StripDetail { get; private set; } = "";
    public string StripProblem { get; private set; } = "";
    public IReadOnlyList<double> StripFrames { get; private set; } = [];
    public bool HasStrip => StripFrames.Count > 0;
    public double SlowFromMs => Hitches.Threshold(Data.Analysis.MedianMs);

    internal ChartData FrameTimes(TimeRange range) => ReportViewModel.BuildFrameChart(Data, range.From, range.To, Selected?.T);

    internal IReadOnlyList<HardwareRow> HardwareAt(TimeRange range)
    {
        if (range.IsAll) return Hardware;
        var zoom = PcReadings.Rows(Data.Telemetry, Readings, Fps with { XFrom = range.From, XTo = range.To });
        // Keep the run's averages and rows even if there's a gap throughout the visible range.
        return Hardware.Select(row => zoom.FirstOrDefault(r => r.Title == row.Title)
            ?? row with { Chart = row.Chart with { Series = [] } }).ToList();
    }

    internal void SetFrameChart(ChartData chart, double top)
    {
        FrameChart = chart with
        {
            YMax = top, Shades = Fps.Shades,
            Series = [chart.Series[0] with { BrushKey = BrushKey }],
        };
        Raise(nameof(FrameChart));
    }

    private void Select(int index)
    {
        if (index == _index || index < 0 || index >= Stutters.Count) return;
        _index = index;
        _moment = null;
        if (FrameChart is not null) FrameChart = FrameChart with { SelectedStutterTime = Selected!.T };
        _selectionChanged();
    }

    internal void ShowMoment(double seconds)
    {
        var pick = CompareFrameWindow.Pick(Data.Analysis, seconds, Selected);
        if (_moment == pick) return;
        _moment = pick;
        StripDetail = "";
        if (Selected is { } spike)
        {
            var row = ReportViewModel.Row(spike, Data.Telemetry);
            StripDetail = $"Nearby: GPU {row.Gpu}   CPU {row.Cpu}\nSlow frame: {Words.StutterDetail(row.Cause)}";
        }

        // The capture is already loaded in time order. TimeSec marks the end of a frame, not its start.
        var frames = Data.Capture.Frames;
        int start = frames.BinarySearch(new FrameRow { TimeSec = pick.From }, ByTime);
        var times = new List<double>();
        for (int i = start < 0 ? ~start : start; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.TimeSec - frame.FrameMs / 1000 > pick.To) break;
            times.Add(frame.FrameMs);
        }
        StripFrames = times;
        StripProblem = HasStrip ? "" : FrameSlice.Nothing;
        RaiseAll();
    }

    internal void PreviewMissingStrip()
    {
        StripFrames = [];
        StripProblem = FrameSlice.Damaged;
        RaiseAll();
    }
}
