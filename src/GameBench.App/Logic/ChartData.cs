namespace GameBench.App;

/// <summary>Stutter marks drawn close together are merged so a busy stretch stays readable.</summary>
public sealed record StutterMark(double X, double Time, double WorstMs, int Count);

public static class StutterMarks
{
    /// <param name="events">Time and length of each stutter.</param>
    /// <param name="toX">Time to pixels.</param>
    /// <param name="minGap">Marks closer than this many pixels become one, at the time of the worst.</param>
    public static List<StutterMark> Cluster(IEnumerable<(double Time, double Ms)> events, Func<double, double> toX, double minGap)
    {
        var result = new List<StutterMark>();
        double start = double.NegativeInfinity;
        foreach (var (time, ms) in events.OrderBy(e => e.Time))
        {
            double x = toX(time);
            if (x - start >= minGap) { result.Add(new StutterMark(x, time, ms, 1)); start = x; continue; }
            var last = result[^1];
            result[^1] = ms > last.WorstMs ? new StutterMark(x, time, ms, last.Count + 1) : last with { Count = last.Count + 1 };
        }
        return result;
    }
}

/// <summary>The part of a recording to analyse. Start and end can never cross.</summary>
public sealed class TrimRange
{
    public const double MinSpan = 5;
    public double Total { get; private set; }
    public double From { get; private set; }
    public double To { get; private set; }

    /// <param name="to">0 or less means the end of the recording.</param>
    public void Load(double total, double from, double to)
    {
        Total = Math.Max(0, total);
        To = to > 0 ? Math.Min(to, Total) : Total;
        From = Math.Clamp(from, 0, Math.Max(0, To - MinSpan));
    }

    public void SetFrom(double v) => From = Math.Clamp(Math.Round(v), 0, Math.Max(0, To - MinSpan));
    public void SetTo(double v) => To = v >= Total - 1 ? Total : Math.Clamp(Math.Round(v), Math.Min(Total, From + MinSpan), Total);
    public void Reset() { From = 0; To = Total; }
    public bool IsWhole => From <= 0 && To >= Total - 1;
}

/// <summary>A scrollable window into a time series: the scroll limit follows the window size.</summary>
public sealed class ZoomWindow
{
    private double _span, _window = double.PositiveInfinity, _start;
    public double Span { get => _span; set { _span = Math.Max(0, value); Clamp(); } }
    /// <summary>Seconds shown at once; infinity shows everything.</summary>
    public double Window { get => _window; set { _window = value > 0 ? value : double.PositiveInfinity; Clamp(); } }
    public double Start { get => _start; set { _start = value; Clamp(); } }
    public double Shown => Math.Min(Window, Span);
    public double Max => Math.Max(0, Span - Shown);
    private void Clamp() => _start = Math.Clamp(_start, 0, Max);
}
