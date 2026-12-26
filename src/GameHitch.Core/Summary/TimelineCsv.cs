using System.Globalization;
using System.Text;
using GameHitch.Core.Analysis;

namespace GameHitch.Core.Summary;

/// <summary>timeline.csv: one row per second of the whole recording, about 30 KB per 10 minutes.</summary>
public static class TimelineCsv
{
    public const string Header = "second,fps,avg_ms,max_ms,gpu_busy_pct,gpu_wait_pct,cpu_busy_pct,hitches,excluded";

    /// <param name="all">Every frame of the recording, including excluded and trimmed ones.</param>
    public static string Build(IReadOnlyList<FrameRow> all, RecordingAnalysis a)
    {
        var b = new StringBuilder(Header).Append('\n');
        var hitches = a.Hitches.All.GroupBy(h => (long)h.T).ToDictionary(g => g.Key, g => g.Count());
        var c = CultureInfo.InvariantCulture;
        for (int i = 0; i < all.Count;)
        {
            long second = (long)all[i].TimeSec;
            int n = 0, waits = 0, outside = 0;
            double ms = 0, max = 0, gpu = 0, cpu = 0, wait = 0, waitMs = 0;
            bool hasGpu = false;
            for (; i < all.Count && (long)all[i].TimeSec == second; i++)
            {
                var f = all[i];
                n++; ms += f.FrameMs; max = Math.Max(max, f.FrameMs); gpu += f.GpuBusyMs; cpu += f.CpuBusyMs;
                if (f.GpuBusyMs > 0.0001) hasGpu = true;
                if (f.GpuWaitMs >= 0) { waits++; wait += f.GpuWaitMs; waitMs += f.FrameMs; }
                if (f.TimeSec < a.FromSec || f.TimeSec > a.ToSec || a.Excluded.Contains(f.TimeSec)) outside++;
            }
            if (ms <= 0) continue;
            string Pct(double part, double whole) => Math.Min(100, 100 * part / whole).ToString("0", c);
            b.Append(c, $"{second},{1000 * n / ms:0.0},{ms / n:0.00},{max:0.0},{(hasGpu ? Pct(gpu, ms) : "")},{(hasGpu && waits > 0 ? Pct(wait, waitMs) : "")},{Pct(cpu, ms)},{hitches.GetValueOrDefault(second)},{(outside * 2 > n ? 1 : 0)}\n");
        }
        return b.ToString();
    }
}
