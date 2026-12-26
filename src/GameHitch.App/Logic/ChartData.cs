namespace GameHitch.App;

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

/// <summary>The stretch of time the report's charts show. Zooming only changes what is drawn, never the numbers
/// (that is what <see cref="TrimRange"/> does).</summary>
public sealed class TimeRange
{
    public const double MinSpan = 2;
    public double Total { get; private set; }
    public double From { get; private set; }
    public double To { get; private set; }
    public bool IsAll => From <= 0 && To >= Total;

    /// <summary>A new length keeps the stretch being shown where it still fits.</summary>
    public void Load(double total)
    {
        bool all = IsAll;
        Total = Math.Max(1, total);
        if (all) All(); else Set(From, To);
    }

    public void All() { From = 0; To = Total; }

    public void Set(double from, double to)
    {
        double span = Math.Clamp(to - from, Math.Min(MinSpan, Total), Total);
        double middle = Math.Clamp(from, 0, Total) / 2 + Math.Clamp(to, 0, Total) / 2;
        From = Math.Clamp(middle - span / 2, 0, Total - span);
        To = From + span;
    }
}

/// <summary>Which tab a key press on the report leads to; null when the key doesn't move between tabs.</summary>
public static class TabKeys
{
    public static int? Next(int current, int count, System.Windows.Input.Key key, bool control, bool shift, bool onHeader)
    {
        if (control) return key == System.Windows.Input.Key.Tab ? (current + (shift ? count - 1 : 1)) % count : null;
        if (!onHeader) return null;
        return key switch
        {
            System.Windows.Input.Key.Left => (current + count - 1) % count,
            System.Windows.Input.Key.Right => (current + 1) % count,
            System.Windows.Input.Key.Home => 0,
            System.Windows.Input.Key.End => count - 1,
            _ => null,
        };
    }
}
