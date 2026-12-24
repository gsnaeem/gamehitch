using GameBench.Core;
using GameBench.Core.Analysis;
using ScottPlot;
using ScottPlot.TickGenerators;
using ScottPlot.WPF;

namespace GameBench.App;

/// <summary>Builds every chart from a <see cref="RecordingAnalysis"/> (and an optional second one for comparison). Pure drawing; no state.</summary>
internal static class ChartBuilder
{
    private static readonly ScottPlot.Color Bg = ScottPlot.Color.FromHex("#171A21"), Bg2 = ScottPlot.Color.FromHex("#12151B"), GridC = ScottPlot.Color.FromHex("#2A303C"),
        TextC = ScottPlot.Color.FromHex("#C9CEDA"), MutedC = ScottPlot.Color.FromHex("#8D95A8");
    public static readonly ScottPlot.Color A = ScottPlot.Color.FromHex("#4C8DFF"), ALow = ScottPlot.Color.FromHex("#9CC2FF"),
        B = ScottPlot.Color.FromHex("#F5B93D"), BLow = ScottPlot.Color.FromHex("#FFD98A"),
        Gpu = ScottPlot.Color.FromHex("#FF8A5B"), Cpu = ScottPlot.Color.FromHex("#4C8DFF"), Goal = ScottPlot.Color.FromHex("#3DD68C"), Bad = ScottPlot.Color.FromHex("#FF6B6B");

    public static ScottPlot.Color LimitColor(Diagnosis d) => d switch
    {
        Diagnosis.GpuBound => Gpu, Diagnosis.CpuBound => Cpu, Diagnosis.Capped => ScottPlot.Color.FromHex("#8D95A8"), Diagnosis.Stutter => Bad,
        Diagnosis.Balanced => ScottPlot.Color.FromHex("#B58CFF"), _ => ScottPlot.Color.FromHex("#262B36"),
    };

    public static void Style(WpfPlot p)
    {
        var plot = p.Plot;
        plot.FigureBackground.Color = Bg;
        plot.DataBackground.Color = Bg2;
        plot.Axes.Color(TextC);
        plot.Grid.MajorLineColor = GridC;
        plot.Legend.BackgroundColor = Bg;
        plot.Legend.FontColor = TextC;
        plot.Legend.OutlineColor = GridC;
        plot.Legend.ShadowColor = ScottPlot.Colors.Transparent;
        // the page scrolls with the mouse wheel; plots pan with drag, zoom with right-drag, reset with double-click
        p.UserInputProcessor.UserActionResponses.RemoveAll(r => r is ScottPlot.Interactivity.UserActionResponses.MouseWheelZoom);
    }

    private static void Reset(WpfPlot p) { p.Plot.Clear(); p.Plot.Legend.ManualItems.Clear(); p.Plot.HideLegend(); }
    private static void Align(WpfPlot p, float bottom = 52) => p.Plot.Layout.Fixed(new PixelPadding(72, 16, bottom, 14));

    private static string Clock(double sec) => TimeSpan.FromSeconds(Math.Max(0, sec)).ToString(sec >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private static void TimeAxis(WpfPlot p) => p.Plot.Axes.Bottom.TickGenerator = new NumericAutomatic { LabelFormatter = v => Clock(v) };

    private static (double[] x, double[] y) Series(RecordingAnalysis a, Func<TimelinePoint, double> f)
    {
        var pts = a.Timeline.Where(t => t.Frames > 0).ToArray();
        return (pts.Select(t => t.T).ToArray(), pts.Select(f).ToArray());
    }

    private static void Line(WpfPlot p, double[] x, double[] y, ScottPlot.Color c, float width, string legend, bool dashed = false)
    {
        if (x.Length == 0) return;
        var s = p.Plot.Add.Scatter(x, y);
        s.Color = c; s.LineWidth = width; s.MarkerSize = 0; s.LegendText = legend;
        if (dashed) s.LinePattern = LinePattern.Dashed;
    }

    private static void HLine(WpfPlot p, double y, ScottPlot.Color c, string label)
    {
        var l = p.Plot.Add.HorizontalLine(y); l.Color = c; l.LineWidth = 1; l.LinePattern = LinePattern.Dashed; l.LegendText = label;
    }

    private static void Done(WpfPlot p, string yLabel, string? xLabel = null, bool legend = true, bool zeroBase = true)
    {
        p.Plot.Axes.Left.Label.Text = yLabel;
        if (xLabel is not null) p.Plot.Axes.Bottom.Label.Text = xLabel;
        p.Plot.Axes.Left.Label.ForeColor = MutedC; p.Plot.Axes.Bottom.Label.ForeColor = MutedC;
        p.Plot.Axes.AutoScale();
        if (zeroBase) p.Plot.Axes.SetLimitsY(0, p.Plot.Axes.GetLimits().Top * 1.08);
        if (legend) p.Plot.ShowLegend(Alignment.UpperRight);
        p.Refresh();
    }

    // ---- 1. FPS over time -------------------------------------------------------------------------------------------------
    public static void Fps(WpfPlot p, RecordingAnalysis? a, RecordingAnalysis? b, Targets goal, string an, string bn)
    {
        Reset(p); if (a is null) { p.Refresh(); return; }
        TimeAxis(p); Align(p);
        var (x, avg) = Series(a, t => t.AvgFps); var (_, low) = Series(a, t => t.LowFps);
        Line(p, x, avg, A, 2f, b is null ? "Average FPS" : $"A · {an}");
        Line(p, x, low, b is null ? ScottPlot.Colors.Orange : ALow, 1.2f, b is null ? "1% low (per bucket)" : "A · 1% low");
        if (b is not null) { var (bx, bavg) = Series(b, t => t.AvgFps); var (_, blow) = Series(b, t => t.LowFps); Line(p, bx, bavg, B, 2f, $"B · {bn}"); Line(p, bx, blow, BLow, 1.2f, "B · 1% low"); }
        HLine(p, goal.AvgMin, Goal, $"goal avg {goal.AvgMin:0}");
        HLine(p, goal.P1Min, ScottPlot.Color.FromHex("#2E9E6A"), $"goal 1% low {goal.P1Min:0}");
        Done(p, "FPS", "time in recording");
    }

    // ---- 2. frame time over time ------------------------------------------------------------------------------------------
    public static void FrameTime(WpfPlot p, RecordingAnalysis? a, RecordingAnalysis? b, Targets goal, string an, string bn)
    {
        Reset(p); if (a is null) { p.Refresh(); return; }
        TimeAxis(p); Align(p);
        var (x, avg) = Series(a, t => t.AvgMs); var (_, max) = Series(a, t => t.MaxMs);
        Line(p, x, avg, A, 2f, b is null ? "Average frame time" : $"A · {an}");
        Line(p, x, max, b is null ? Bad : ALow, 1f, b is null ? "Worst frame (spikes)" : "A · worst frame");
        if (b is not null) { var (bx, bavg) = Series(b, t => t.AvgMs); var (_, bmax) = Series(b, t => t.MaxMs); Line(p, bx, bavg, B, 2f, $"B · {bn}"); Line(p, bx, bmax, BLow, 1f, "B · worst frame"); }
        HLine(p, 1000.0 / goal.AvgMin, Goal, $"goal {1000.0 / goal.AvgMin:0.0} ms");
        HLine(p, 1000.0 / a.RefreshHz, MutedC, $"one refresh ({a.RefreshHz:0} Hz)");
        Done(p, "frame time (ms)", "time in recording");
        double cap = Math.Min(p.Plot.Axes.GetLimits().Top, Math.Max(60, 6 * a.MedianMs));      // spikes of hundreds of ms would flatten everything else
        p.Plot.Axes.SetLimitsY(0, Math.Max(cap, 1000.0 / goal.AvgMin * 3)); p.Refresh();
    }

    // ---- 3. CPU vs GPU load + what limited you ----------------------------------------------------------------------------
    public static void Load(WpfPlot p, RecordingAnalysis? a, RecordingAnalysis? b)
    {
        Reset(p); if (a is null) { p.Refresh(); return; }
        TimeAxis(p); Align(p);
        var (x, g) = Series(a, t => t.GpuMs); var (_, c) = Series(a, t => t.CpuMs); var (_, ft) = Series(a, t => t.AvgMs);
        Line(p, x, ft, ScottPlot.Colors.White.WithAlpha(0.55), 1.2f, "Frame time", dashed: true);
        Line(p, x, g, Gpu, 2f, b is null ? "GPU busy" : "A · GPU busy");
        Line(p, x, c, Cpu, 2f, b is null ? "CPU busy" : "A · CPU busy");
        if (b is not null)
        {
            var (bx, bg) = Series(b, t => t.GpuMs); var (_, bc) = Series(b, t => t.CpuMs);
            Line(p, bx, bg, ScottPlot.Color.FromHex("#FFC4A8"), 1.5f, "B · GPU busy", true); Line(p, bx, bc, ScottPlot.Color.FromHex("#A9C8FF"), 1.5f, "B · CPU busy", true);
        }
        Done(p, "ms per frame", "time in recording");
    }

    public static void LimitStrip(WpfPlot p, RecordingAnalysis? a)
    {
        Reset(p); if (a is null || a.Timeline.Length == 0) { p.Refresh(); return; }
        TimeAxis(p);
        double bin = a.Timeline.Length > 1 ? a.Timeline[1].T - a.Timeline[0].T : 1;
        int i = 0;
        while (i < a.Timeline.Length)
        {
            int j = i; var kind = a.Timeline[i].Frames == 0 ? Diagnosis.Undetermined : a.Timeline[i].Limit;
            while (j + 1 < a.Timeline.Length && (a.Timeline[j + 1].Frames == 0 ? Diagnosis.Undetermined : a.Timeline[j + 1].Limit) == kind) j++;
            var r = p.Plot.Add.Rectangle(a.Timeline[i].T - bin / 2, a.Timeline[j].T + bin / 2, 0, 1);
            r.FillColor = LimitColor(kind); r.LineWidth = 0;
            i = j + 1;
        }
        Align(p, 34);
        p.Plot.Axes.Left.TickGenerator = new NumericManual(Array.Empty<Tick>());
        p.Plot.Axes.Left.Label.Text = "limit"; p.Plot.Axes.Left.Label.ForeColor = MutedC;
        p.Plot.Axes.AutoScale(); p.Plot.Axes.SetLimitsY(0, 1);
        p.Refresh();
    }

    // ---- 4. frame-time distribution --------------------------------------------------------------------------------------
    public static void Histogram(WpfPlot p, RecordingAnalysis? a, RecordingAnalysis? b, Targets goal)
    {
        Reset(p); if (a is null) { p.Refresh(); return; }
        void Bars(RecordingAnalysis r, ScottPlot.Color c, string label, double dx)
        {
            double n = r.Histogram.Counts.Sum();
            var pos = Enumerable.Range(0, r.Histogram.Counts.Length).Select(i => r.Histogram.Center(i) + dx).ToArray();
            var val = r.Histogram.Counts.Select(v => v / n * 100.0).ToArray();
            var bp = p.Plot.Add.Bars(pos, val);
            foreach (var bar in bp.Bars) { bar.Size = r.Histogram.BinWidthMs * (b is null ? 0.9 : 0.42); bar.FillColor = c.WithAlpha(0.85); bar.LineWidth = 0; }
            bp.LegendText = label;
        }
        double w = a.Histogram.BinWidthMs;
        Bars(a, A, b is null ? "frames" : "A", b is null ? 0 : -w * 0.22);
        if (b is not null) Bars(b, B, "B", w * 0.22);
        var v1 = p.Plot.Add.VerticalLine(1000.0 / goal.AvgMin); v1.Color = Goal; v1.LinePattern = LinePattern.Dashed; v1.LegendText = $"goal {1000.0 / goal.AvgMin:0.0} ms";
        var v2 = p.Plot.Add.VerticalLine(1000.0 / a.RefreshHz); v2.Color = MutedC; v2.LinePattern = LinePattern.Dashed; v2.LegendText = "one refresh";
        Done(p, "% of frames", "frame time (ms)", legend: true);
        p.Plot.Axes.SetLimitsX(0, a.Histogram.BinWidthMs * a.Histogram.Counts.Length);
        p.Refresh();
    }

    // ---- 5. percentile (stutter tail) -----------------------------------------------------------------------------------
    public static void Percentiles(WpfPlot p, RecordingAnalysis? a, RecordingAnalysis? b)
    {
        Reset(p); if (a is null) { p.Refresh(); return; }
        void Curve(RecordingAnalysis r, ScottPlot.Color c, string label)
        {
            var x = r.Percentiles.Select(q => Math.Log10(q.WorstPercent)).ToArray(); var y = r.Percentiles.Select(q => q.Fps).ToArray();
            var s = p.Plot.Add.Scatter(x, y); s.Color = c; s.LineWidth = 2; s.MarkerSize = 5; s.LegendText = label;
        }
        Curve(a, A, b is null ? "FPS the worst X% of frames run at" : "A"); if (b is not null) Curve(b, B, "B");
        double[] marks = { 0.01, 0.1, 1, 10, 100 };
        p.Plot.Axes.Bottom.TickGenerator = new NumericManual(marks.Select(m => new Tick(Math.Log10(m), m + "%")).ToArray());
        Done(p, "FPS", "worst X% of frames", legend: true);
    }

    // ---- 6. raw frames in a window ----------------------------------------------------------------------------------------
    public static void Inspect(WpfPlot p, RecordingAnalysis? a, double startRel, double windowSec, Targets goal)
    {
        Reset(p); if (a is null) { p.Refresh(); return; }
        double t0 = a.FromSec + startRel, t1 = t0 + windowSec;
        var win = a.Frames.Where(f => f.TimeSec >= t0 && f.TimeSec < t1).ToArray();
        if (win.Length == 0) { p.Refresh(); return; }
        TimeAxis(p);
        var x = win.Select(f => f.TimeSec - a.FromSec).ToArray();
        void Pts(double[] y, ScottPlot.Color c, string label, float lw, bool markers)
        {
            var s = p.Plot.Add.Scatter(x, y); s.Color = c; s.LineWidth = lw; s.MarkerSize = markers ? 3 : 0; s.LegendText = label;
        }
        Pts(win.Select(f => f.FrameMs).ToArray(), ScottPlot.Colors.White, "Frame time", 1.2f, win.Length < 1500);
        if (a.Summary.HasGpuBusy) Pts(win.Select(f => f.GpuBusyMs).ToArray(), Gpu.WithAlpha(0.9), "GPU busy", 1f, false);
        Pts(win.Select(f => f.CpuBusyMs).ToArray(), Cpu.WithAlpha(0.9), "CPU busy", 1f, false);
        HLine(p, 1000.0 / goal.AvgMin, Goal, "goal");
        Done(p, "ms", "time in recording (every frame)");
        double top = Math.Max(win.Max(f => f.FrameMs) * 1.1, 1000.0 / goal.AvgMin * 2);
        p.Plot.Axes.SetLimitsY(0, top); p.Refresh();
    }

    public static void LiveFps(WpfPlot p, IReadOnlyList<double> history)
    {
        Reset(p);
        if (history.Count > 1)
        {
            var s = p.Plot.Add.Signal(history.ToArray(), 1.0); s.Color = A; s.LineWidth = 2;
            p.Plot.Axes.Bottom.TickGenerator = new NumericAutomatic { LabelFormatter = v => Clock(v) };
            p.Plot.Axes.AutoScale(); p.Plot.Axes.SetLimitsY(0, Math.Max(60, history.Max() * 1.15));
        }
        p.Plot.Axes.Left.Label.Text = "FPS"; p.Plot.Axes.Left.Label.ForeColor = MutedC;
        p.Refresh();
    }
}
