using System.Globalization;
using System.Runtime.InteropServices;
using GameHitch.Core.Summary;
using GameHitch.Platform.Sys;

namespace GameHitch.Platform.Telemetry;

/// <summary>NVIDIA's management library, as installed by the display driver.</summary>
internal sealed class Nvml : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryInfo { public ulong Total, Free, Used; }

    private delegate int Plain();
    private delegate int Count(out uint count);
    private delegate int ByIndex(uint index, out IntPtr device);
    private delegate int GetUInt(IntPtr device, out uint value);
    private delegate int GetTyped(IntPtr device, int type, out uint value);
    private delegate int GetUtilization(IntPtr device, out Utilization value);
    private delegate int GetMemory(IntPtr device, out MemoryInfo value);
    private delegate int GetULong(IntPtr device, out ulong value);

    private IntPtr _library, _device;
    private Plain _shutdown = null!;
    private GetTyped? _temperature, _clock;
    private GetUtilization? _utilization;
    private GetMemory? _memory;
    private GetUInt? _power, _limit;
    private GetULong? _throttle;

    private Nvml() { }

    /// <summary>Null when the library or an NVIDIA GPU isn't there.</summary>
    public static Nvml? TryOpen(string fullPath)
    {
        if (!Path.IsPathFullyQualified(fullPath) || !NativeLibrary.TryLoad(fullPath, out var lib)) return null;
        var n = new Nvml { _library = lib };
        T? Find<T>(string name) where T : Delegate => NativeLibrary.TryGetExport(lib, name, out var p) ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;
        var init = Find<Plain>("nvmlInit_v2"); var shutdown = Find<Plain>("nvmlShutdown");
        var count = Find<Count>("nvmlDeviceGetCount_v2"); var byIndex = Find<ByIndex>("nvmlDeviceGetHandleByIndex_v2");
        if (init is null || shutdown is null || count is null || byIndex is null || init() != 0) { NativeLibrary.Free(lib); return null; }
        n._shutdown = shutdown;
        n._temperature = Find<GetTyped>("nvmlDeviceGetTemperature");
        n._clock = Find<GetTyped>("nvmlDeviceGetClockInfo");
        n._utilization = Find<GetUtilization>("nvmlDeviceGetUtilizationRates");
        n._memory = Find<GetMemory>("nvmlDeviceGetMemoryInfo");
        n._power = Find<GetUInt>("nvmlDeviceGetPowerUsage");
        n._limit = Find<GetUInt>("nvmlDeviceGetEnforcedPowerLimit");
        n._throttle = Find<GetULong>("nvmlDeviceGetCurrentClocksThrottleReasons");

        // with several GPUs, the one with the most memory is the one games run on
        ulong best = 0;
        if (count(out var devices) == 0)
            for (uint i = 0; i < devices; i++)
                if (byIndex(i, out var d) == 0)
                {
                    ulong total = n._memory is not null && n._memory(d, out var m) == 0 ? m.Total : 0;
                    if (n._device == IntPtr.Zero || total > best) { n._device = d; best = total; }
                }
        if (n._device != IntPtr.Zero) return n;
        n.Dispose();
        return null;
    }

    public TelemetrySample Read(TelemetrySample s)
    {
        double? Typed(GetTyped? f, int type) => f is not null && f(_device, type, out var v) == 0 ? v : null;
        double? Watts(GetUInt? f) => f is not null && f(_device, out var mw) == 0 ? mw / 1000.0 : null;
        bool hasUtil = _utilization is not null; Utilization u = default;
        hasUtil = hasUtil && _utilization!(_device, out u) == 0;
        MemoryInfo m = default;
        bool hasMemory = _memory is not null && _memory(_device, out m) == 0;
        ulong bits = 0;
        bool hasReasons = _throttle is not null && _throttle(_device, out bits) == 0;
        return s with
        {
            GpuTempC = Typed(_temperature, 0), GpuCoreMhz = Typed(_clock, 0), GpuMemMhz = Typed(_clock, 2),
            GpuUtilPct = hasUtil ? u.Gpu : null, GpuPowerW = Watts(_power), GpuPowerLimitW = Watts(_limit),
            Throttle = hasReasons ? TelemetryCsv.Reasons.Where(r => (bits & r.Bit) != 0).Select(r => r.Name).ToList() : null,
            VramUsedMb = hasMemory ? m.Used >> 20 : null, VramTotalMb = hasMemory ? m.Total >> 20 : null,
        };
    }

    public void Dispose()
    {
        if (_library == IntPtr.Zero) return;
        _shutdown();
        NativeLibrary.Free(_library);
        _library = IntPtr.Zero;
    }
}

/// <summary>Windows performance counters: CPU per logical processor, and (for GPUs without NVML) GPU use and dedicated memory.</summary>
internal sealed class PdhCounters : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct CounterValue { public uint Status; public double Value; }
    [StructLayout(LayoutKind.Sequential)] private struct Item { public IntPtr Name; public CounterValue Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);

    private const uint Double = 0x200, NoCap100 = 0x8000, MoreData = 0x800007D2;

    private IntPtr _query;
    private readonly IntPtr _cpu, _engines, _dedicated;
    private readonly string? _adapter;                 // the DXGI adapter's LUID as the counter instances spell it
    private readonly double? _vramTotalMb;
    private IntPtr _buffer;
    private uint _capacity;

    public PdhCounters(bool gpu)
    {
        if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) throw new InvalidOperationException("performance counters are unavailable");
        if (PdhAddEnglishCounterW(_query, @"\Processor Information(*)\% Processor Time", IntPtr.Zero, out _cpu) != 0) _cpu = IntPtr.Zero;
        if (gpu)
        {
            var adapter = Dxgi.Enumerate().Where(a => !a.IsSoftware && a.VendorId != 0x1414 && a.DedicatedVideoMemory > 0).OrderByDescending(a => a.DedicatedVideoMemory).FirstOrDefault();
            if (adapter is not null)
            {
                _adapter = string.Create(CultureInfo.InvariantCulture, $"luid_0x{(uint)(adapter.Luid >> 32):X8}_0x{(uint)adapter.Luid:X8}_");
                _vramTotalMb = adapter.DedicatedVideoMemory >> 20;
                if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _engines) != 0) _engines = IntPtr.Zero;
                if (PdhAddEnglishCounterW(_query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _dedicated) != 0) _dedicated = IntPtr.Zero;
            }
        }
        PdhCollectQueryData(_query);                    // rates need two collections
    }

    private IEnumerable<(string Name, double Value)> Values(IntPtr counter)
    {
        var list = new List<(string, double)>();
        if (counter == IntPtr.Zero) return list;
        uint size = _capacity;
        uint result = PdhGetFormattedCounterArrayW(counter, Double | NoCap100, ref size, out var count, _buffer);
        if (result == MoreData)
        {
            _capacity = size + size / 4;
            _buffer = _buffer == IntPtr.Zero ? Marshal.AllocHGlobal((int)_capacity) : Marshal.ReAllocHGlobal(_buffer, (IntPtr)_capacity);
            size = _capacity;
            result = PdhGetFormattedCounterArrayW(counter, Double | NoCap100, ref size, out count, _buffer);
        }
        if (result != 0) return list;
        int step = Marshal.SizeOf<Item>();
        for (int i = 0; i < count; i++)
        {
            var item = Marshal.PtrToStructure<Item>(_buffer + i * step);
            if (item.Value.Status is 0 or 1) list.Add((Marshal.PtrToStringUni(item.Name) ?? "", item.Value.Value));   // valid or new data
        }
        return list;
    }

    public TelemetrySample Read(TelemetrySample s)
    {
        if (PdhCollectQueryData(_query) != 0) return s;
        var cpu = Values(_cpu).ToList();
        // instances are "group,processor" plus "group,_Total" and "_Total"
        var cores = cpu.Where(x => !x.Name.Contains("_Total", StringComparison.Ordinal))
                       .Select(x => (Parts: x.Name.Split(','), x.Value)).Where(x => x.Parts.Length == 2)
                       .OrderBy(x => int.TryParse(x.Parts[0], out var g) ? g : 0).ThenBy(x => int.TryParse(x.Parts[1], out var n) ? n : 0)
                       .Select(x => Math.Clamp(x.Value, 0, 100)).ToList();
        foreach (var x in cpu) if (x.Name == "_Total") s = s with { CpuPct = Math.Clamp(x.Value, 0, 100) };
        if (cores.Count > 0) s = s with { CorePct = cores, BusiestCorePct = cores.Max() };

        if (_adapter is null) return s;
        // as Task Manager does: add up each engine over the processes, then take the busiest engine
        var engines = Values(_engines).Where(x => x.Name.Contains(_adapter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (engines.Count > 0)
            s = s with { GpuUtilPct = Math.Min(100, engines.GroupBy(x => x.Name[x.Name.IndexOf(_adapter, StringComparison.OrdinalIgnoreCase)..]).Max(g => g.Sum(x => x.Value))) };
        var memory = Values(_dedicated).Where(x => x.Name.Contains(_adapter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (memory.Count > 0) s = s with { VramUsedMb = memory.Sum(x => x.Value) / (1 << 20), VramTotalMb = _vramTotalMb };
        return s;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _query = _buffer = IntPtr.Zero;
    }
}

internal static class Memory
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Status { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref Status status);

    public static TelemetrySample Read(TelemetrySample s)
    {
        var m = new Status { Length = (uint)Marshal.SizeOf<Status>() };
        return GlobalMemoryStatusEx(ref m) ? s with { RamUsedMb = (m.TotalPhys - m.AvailPhys) >> 20, RamTotalMb = m.TotalPhys >> 20 } : s;
    }
}

/// <summary>
/// CPU time per program from one system-wide snapshot (NtQuerySystemInformation), which names every process without opening
/// any of them. .NET's Process class would open a handle per process, which anti-cheat software may object to.
/// </summary>
internal sealed class ProcessSampler : IDisposable
{
    [DllImport("ntdll.dll")] private static extern uint NtQuerySystemInformation(int kind, IntPtr buffer, int length, out int needed);
    private const int SystemProcessInformation = 5;
    private const uint LengthMismatch = 0xC0000004;

    private readonly HashSet<string> _exclude;
    private Dictionary<(long Pid, long Created), long> _previous = new();
    private long _when;
    private IntPtr _buffer;
    private int _capacity = 1 << 19;

    public ProcessSampler(IReadOnlyCollection<string> exclude)
    {
        _exclude = new HashSet<string>(exclude, StringComparer.OrdinalIgnoreCase);
        _buffer = Marshal.AllocHGlobal(_capacity);
    }

    /// <summary>The busiest programs since the last call, as percent of the whole CPU, by name only.</summary>
    public IReadOnlyList<(string Name, double Pct)> Read()
    {
        uint status;
        while ((status = NtQuerySystemInformation(SystemProcessInformation, _buffer, _capacity, out var needed)) == LengthMismatch && _capacity < 1 << 26)
        {
            _capacity = Math.Max(_capacity * 2, needed + (1 << 16));
            _buffer = Marshal.ReAllocHGlobal(_buffer, (IntPtr)_capacity);
        }
        if (status != 0) throw new InvalidOperationException($"process snapshot failed (0x{status:X8})");

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        var current = new Dictionary<(long, long), long>();
        var busy = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        // SYSTEM_PROCESS_INFORMATION field offsets on 64-bit Windows (winternl.h layout)
        for (IntPtr p = _buffer; ; )
        {
            long pid = Marshal.ReadInt64(p, 80);
            var key = (pid, Marshal.ReadInt64(p, 32));                                     // id + creation time: ids get reused
            long cpu = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48);                // user + kernel, 100 ns units
            current[key] = cpu;
            if (pid != 0 && _previous.TryGetValue(key, out var before) && cpu > before)
            {
                int bytes = (ushort)Marshal.ReadInt16(p, 56);
                var name = bytes > 0 ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, 64), bytes / 2)! : "System";
                if (!_exclude.Contains(name)) busy[name] = busy.GetValueOrDefault(name) + (cpu - before);
            }
            int next = Marshal.ReadInt32(p);
            if (next == 0) break;
            p += next;
        }
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_when, now).Ticks * (double)Environment.ProcessorCount;
        bool first = _previous.Count == 0;
        _previous = current; _when = now;
        if (first || elapsed <= 0) return Array.Empty<(string, double)>();
        return busy.Select(x => (x.Key, Pct: Math.Min(100, 100 * x.Value / elapsed))).Where(x => x.Pct >= 1)
                   .OrderByDescending(x => x.Pct).Take(6).Select(x => (x.Key, Math.Round(x.Pct, 1))).ToList();
    }

    public void Dispose()
    {
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _buffer = IntPtr.Zero;
    }
}
