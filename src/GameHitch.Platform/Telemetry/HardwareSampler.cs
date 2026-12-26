using System.Diagnostics;
using GameHitch.Core.Summary;
using GameHitch.Platform.Sys;

namespace GameHitch.Platform.Telemetry;

/// <summary>
/// Reads the hardware about once a second on its own low-priority thread while a recording runs, and appends each reading to
/// telemetry.csv. It opens no handle to any process and loads no driver. It never throws into the caller: a source that fails
/// is logged once and left out.
/// </summary>
public sealed class HardwareSampler : IDisposable
{
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;
    private readonly Action<string> _log;

    public sealed record Options
    {
        public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);
        /// <summary>The NVIDIA driver's library. Only ever loaded from this full path.</summary>
        public string NvmlPath { get; init; } = Path.Combine(Environment.SystemDirectory, "nvml.dll");
        /// <summary>Program names never listed as background (the games).</summary>
        public IReadOnlyCollection<string> Exclude { get; init; } = Array.Empty<string>();
    }

    public HardwareSampler(string csvPath, Action<string> log, Options? options = null)
    {
        _log = log;
        var o = options ?? new Options();
        var clock = Stopwatch.StartNew();                       // t = 0 is the start of the recording
        _thread = new Thread(() => Run(csvPath, o, clock)) { IsBackground = true, Name = "GameHitch telemetry", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    private void Run(string csvPath, Options o, Stopwatch clock)
    {
        Nvml? nvml = null; PdhCounters? counters = null; ProcessSampler? processes = null;
        var failed = new HashSet<string>();
        void Try(string what, Action a)
        {
            if (failed.Contains(what)) return;
            try { a(); }
            catch (Exception ex) { failed.Add(what); Log($"Telemetry without {what}: {ex.Message}"); }
        }
        try
        {
            // a start that fails at once costs nothing: no file, no driver library
            if (_stop.Wait(o.Interval / 2)) return;
            using var writer = new StreamWriter(new FileStream(csvPath, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete));
            writer.Write(TelemetryCsv.Header + "\n");
            writer.Flush();

            Try("NVIDIA GPU readings", () => nvml = Nvml.TryOpen(o.NvmlPath));
            Try("CPU counters", () => counters = new PdhCounters(gpu: nvml is null));
            Try("background programs", () => { processes = new ProcessSampler(o.Exclude); processes.Read(); });

            var next = o.Interval;
            while (true)
            {
                var wait = next - clock.Elapsed;
                if (wait > TimeSpan.Zero && _stop.Wait(wait)) break;
                if (_stop.IsSet) break;
                next += o.Interval;
                if (next < clock.Elapsed) next = clock.Elapsed + o.Interval;          // after a stall, don't catch up in a burst

                var s = new TelemetrySample { T = Math.Round(clock.Elapsed.TotalSeconds, 1) };
                Try("NVIDIA GPU readings", () => { if (nvml is not null) s = nvml.Read(s); });
                Try("CPU counters", () => { if (counters is not null) s = counters.Read(s); });
                Try("memory use", () => s = Memory.Read(s));
                Try("background programs", () => { if (processes is not null) s = s with { Processes = processes.Read() }; });
                writer.Write(TelemetryCsv.Row(s) + "\n");
                writer.Flush();
            }
        }
        catch (Exception ex) { Log("Telemetry stopped: " + ex.Message); }       // e.g. the disk is full
        finally
        {
            try { nvml?.Dispose(); counters?.Dispose(); processes?.Dispose(); }
            catch (Exception ex) { Log("Closing telemetry failed: " + ex.Message); }
        }
    }

    private void Log(string message) { try { _log(message); } catch { } }

    /// <summary>Stops and waits for the file to be closed. Safe to call more than once.</summary>
    public void Dispose()
    {
        _stop.Set();
        if (!_thread.Join(TimeSpan.FromSeconds(3))) Log("Telemetry did not stop in time; it is left to finish on its own.");
    }
}
