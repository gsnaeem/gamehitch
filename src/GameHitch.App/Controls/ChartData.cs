using System.Windows;

namespace GameHitch.App;

/// <param name="Points">X is time in seconds, Y the value; a NaN value breaks the line.</param>
/// <param name="Floor">When set, the series is a shaded band between <paramref name="Points"/> and these (same X) instead of a line.</param>
public sealed record ChartSeries(string Name, IReadOnlyList<Point> Points, string BrushKey, double Thickness = 2, bool Dashed = false,
                                 IReadOnlyList<Point>? Floor = null);
public sealed record ChartShade(double From, double To, string Label);

public sealed record ChartData
{
    public double XFrom { get; init; }
    public double XTo { get; init; }
    public double YMin { get; init; }
    public double YMax { get; init; } = 100;
    /// <summary>A dashed horizontal line, e.g. the screen's refresh rate.</summary>
    public double? Reference { get; init; }
    public IReadOnlyList<ChartSeries> Series { get; init; } = Array.Empty<ChartSeries>();
    public IReadOnlyList<ChartShade> Shades { get; init; } = Array.Empty<ChartShade>();
    /// <summary>Stutters: when, and how long the worst frame took.</summary>
    public IReadOnlyList<(double Time, double Ms)> Stutters { get; init; } = Array.Empty<(double, double)>();
    /// <summary>When true, draw stutter diamonds in a lane above the plot; when false, highlight spikes directly on the chart.</summary>
    public bool ShowDiamonds { get; init; } = true;
    /// <summary>The time of the selected stutter spike to emphasize on the chart.</summary>
    public double? SelectedStutterTime { get; init; }
    public Func<double, string> XLabel { get; init; } = Words.Clock;
    public string ValueFormat { get; init; } = "0";
    public string ValueSuffix { get; init; } = "";
    /// <summary>Written after each number of the vertical axis, e.g. "%".</summary>
    public string AxisSuffix { get; init; } = "";
}
