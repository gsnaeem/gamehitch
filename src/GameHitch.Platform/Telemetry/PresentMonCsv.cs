using System.Globalization;
using GameHitch.Core;

namespace GameHitch.Platform.Telemetry;

/// <summary>Column positions found by sniffing the header (PresentMon 2.x names, or 1.x via --v1_metrics).</summary>
public sealed class CsvColumns
{
    public int App = -1, Pid = -1, Swap = -1, Frame = -1, Gpu = -1, Cpu = -1, Sync = -1, Type = -1, Mode = -1, DisplayLatency = -1, GpuWait = -1, CpuWait = -1, Max;

    public static CsvColumns FromHeader(string header)
    {
        var h = header.Split(',').Select(x => x.Trim().Trim('"')).ToArray();
        int Col(params string[] names) => Array.FindIndex(h, c => names.Any(n => string.Equals(c, n, StringComparison.OrdinalIgnoreCase)));
        var c = new CsvColumns
        {
            App = Col("Application"), Pid = Col("ProcessID"), Swap = Col("SwapChainAddress"), Frame = Col("FrameTime", "MsBetweenPresents"),
            Gpu = Col("GPUBusy", "MsGPUBusy"), Cpu = Col("CPUBusy", "MsCPUBusy"), Sync = Col("SyncInterval"), Type = Col("FrameType"),
            Mode = Col("PresentMode"), DisplayLatency = Col("DisplayLatency"), GpuWait = Col("GPUWait", "MsGPUWait"),
            CpuWait = Col("CPUWait", "MsCPUWait"),
        };
        if (c.Frame < 0) throw new InvalidDataException($"Unrecognised PresentMon CSV (no FrameTime/MsBetweenPresents column). Header: {header}");
        c.Max = new[] { c.App, c.Pid, c.Swap, c.Frame, c.Gpu, c.Cpu, c.Sync, c.Type, c.Mode, c.DisplayLatency, c.GpuWait, c.CpuWait }.Max();
        return c;
    }
}

/// <summary>Live numbers while a recording is running (read from the growing CSV).</summary>
public sealed record LiveStats(string Process, int Frames, double ElapsedSec, double Fps, int Processes)
{
    /// <summary>The numbers for the full overlay; null unless it is on.</summary>
    public LiveReading? Overlay { get; init; }
}

/// <summary>Incrementally turns CSV rows into per-process frame lists. Used for whole-file reads and for the live tail.</summary>
public sealed class CsvAccumulator
{
    private sealed class Group
    {
        public required ProcessCapture Cap; public double T; public bool Any;
    }

    private readonly CsvColumns _c;
    private readonly Dictionary<(string app, int pid, string swap), Group> _groups = new();
    private readonly List<string> _modes = new();
    private readonly Dictionary<string, byte> _modeIds = new(StringComparer.Ordinal);
    private string _lastApp = "", _lastSwap = ""; private int _lastPid = -1; private Group? _lastGroup;
    private string _lastMode = ""; private byte _lastModeId;
    public string Header { get; }
    public int Skipped { get; private set; }
    public long Rows { get; private set; }

    public CsvAccumulator(string header) { Header = header; _c = CsvColumns.FromHeader(header); }

    public void Add(ReadOnlySpan<char> line)
    {
        line = line.TrimEnd('\r');
        if (line.IsWhiteSpace()) return;

        ReadOnlySpan<char> app = default, pid = default, swap = default, frame = default, gpu = default, cpu = default, sync = default, type = default, mode = default, dl = default, wait = default, cpuWait = default;
        int idx = 0, start = 0;
        for (int i = 0; i <= line.Length; i++)
        {
            if (i != line.Length && line[i] != ',') continue;
            var f = line[start..i];
            if (idx == _c.App) app = f; else if (idx == _c.Pid) pid = f; else if (idx == _c.Swap) swap = f; else if (idx == _c.Frame) frame = f;
            else if (idx == _c.Gpu) gpu = f; else if (idx == _c.Cpu) cpu = f; else if (idx == _c.Sync) sync = f; else if (idx == _c.Type) type = f;
            else if (idx == _c.Mode) mode = f; else if (idx == _c.DisplayLatency) dl = f; else if (idx == _c.GpuWait) wait = f;
            else if (idx == _c.CpuWait) cpuWait = f;
            idx++; start = i + 1;
            if (idx > _c.Max) break;
        }
        if (idx <= _c.Frame) return;                                       // truncated last line while PresentMon was still writing

        if (type.Length > 0 && !type.SequenceEqual("NotSet") && !type.SequenceEqual("Application")) { Skipped++; return; }
        double ft = Num(frame);
        if (ft <= 0) return;

        int p = int.TryParse(pid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pv) ? pv : 0;
        var g = GroupFor(app, p, swap);
        double t = g.Any ? g.T + ft / 1000.0 : 0; g.Any = true; g.T = t;

        double gpuMs = Num(gpu);
        if (gpuMs > 0.0001) g.Cap.HasGpuBusy = true;
        g.Cap.Frames.Add(new FrameRow(t, ft, gpuMs, Num(cpu), sync.Length > 0 ? (int)Num(sync) : 0, ModeId(mode), (float)Num(dl),
                                    Optional(wait), Optional(cpuWait)));
        Rows++;
    }

    private Group GroupFor(ReadOnlySpan<char> app, int pid, ReadOnlySpan<char> swap)
    {
        if (_lastGroup is not null && pid == _lastPid && app.SequenceEqual(_lastApp) && swap.SequenceEqual(_lastSwap)) return _lastGroup;
        string a = app.SequenceEqual(_lastApp) ? _lastApp : app.ToString(), s = swap.SequenceEqual(_lastSwap) ? _lastSwap : swap.ToString();
        if (!_groups.TryGetValue((a, pid, s), out var g))
            _groups[(a, pid, s)] = g = new Group { Cap = new ProcessCapture { Name = a.Length == 0 ? "?" : a, Pid = pid, Swap = s } };
        (_lastApp, _lastPid, _lastSwap, _lastGroup) = (a, pid, s, g);
        return g;
    }

    private byte ModeId(ReadOnlySpan<char> mode)
    {
        if (mode.Length == 0) return 0;
        if (mode.SequenceEqual(_lastMode)) return _lastModeId;
        string m = mode.ToString();
        if (!_modeIds.TryGetValue(m, out var id)) { id = (byte)Math.Min(250, _modes.Count + 1); _modeIds[m] = id; _modes.Add(m); }
        (_lastMode, _lastModeId) = (m, id);
        return id;
    }

    private static float Optional(ReadOnlySpan<char> s) => s.Length > 0 && !s.SequenceEqual("NA") ? (float)Num(s) : -1;

    private static double Num(ReadOnlySpan<char> s) =>
        s.Length > 0 && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) ? v : 0;

    /// <summary>Finished capture: busiest process first; tiny noise processes (&lt; 100 frames) dropped unless nothing else exists.</summary>
    public CaptureSet ToCaptureSet()
    {
        var all = _groups.Values.Select(g => g.Cap).OrderByDescending(c => c.Frames.Count).ToList();
        var kept = all.Where(c => c.Frames.Count >= 100).ToList();
        if (kept.Count == 0) kept = all.Take(1).ToList();
        // PresentMode id 0 means "none"; ids are 1-based, so the table is shifted by one
        var modes = new List<string> { "unknown" }; modes.AddRange(_modes);
        return new CaptureSet { Processes = kept, PresentModes = modes, Header = Header, GeneratedFramesSkipped = Skipped };
    }

    /// <summary>
    /// The process with the most frames so far and those frames (the live list, still growing). A preferred process (a
    /// known game) wins over a busier one when it has at least 15 % as many frames, as when the recording is saved.
    /// </summary>
    public (string Name, IReadOnlyList<FrameRow> Frames)? Busiest(Func<string, bool> preferred)
    {
        Group? top = null, known = null;
        foreach (var g in _groups.Values)
        {
            if (top is null || g.Cap.Frames.Count > top.Cap.Frames.Count) top = g;
            if (preferred(g.Cap.Name) && (known is null || g.Cap.Frames.Count > known.Cap.Frames.Count)) known = g;
        }
        if (top is null) return null;
        var best = known is not null && known.Cap.Frames.Count >= 0.15 * top.Cap.Frames.Count ? known : top;
        return (best.Cap.Name, best.Cap.Frames);
    }

    /// <summary>Busiest process so far and its current FPS (last second), for the live recording display.</summary>
    public LiveStats? Snapshot()
    {
        Group? best = null;
        foreach (var g in _groups.Values) if (best is null || g.Cap.Frames.Count > best.Cap.Frames.Count) best = g;
        if (best is null) return null;
        var f = best.Cap.Frames; double ms = 0; int n = 0;
        for (int i = f.Count - 1; i >= 0 && ms < 1000; i--) { ms += f[i].FrameMs; n++; }
        return new LiveStats(best.Cap.Name, f.Count, best.T, ms > 0 ? n * 1000.0 / ms : 0, _groups.Count);
    }
}

public static class PresentMonCsv
{
    /// <summary>Is there anything in the file beyond the header? True when it can't be read, so that it is never thrown away unseen.</summary>
    public static bool HasFrameRows(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var sr = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            bool header = false;
            while (sr.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line.Trim('\0'))) continue;
                if (header) return true;
                header = true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Parse a finished CSV. Streams the file in large chunks (a 2-hour recording is a few hundred MB).</summary>
    public static CaptureSet ReadAll(string path, IProgress<double>? progress = null)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
        long len = Math.Max(1, fs.Length);
        CsvAccumulator? acc = null; long read = 0, lastReport = 0;
        using var sr = new StreamReader(fs, System.Text.Encoding.UTF8, true, 1 << 20);
        var buf = new char[1 << 20]; int carry = 0;
        while (true)
        {
            int n = sr.Read(buf, carry, buf.Length - carry);
            bool eof = n == 0;
            int total = carry + n, s = 0;
            for (int i = 0; i < total; i++)
            {
                if (buf[i] != '\n') continue;
                Feed(ref acc, buf.AsSpan(s, i - s));
                s = i + 1;
            }
            if (eof && s < total) Feed(ref acc, buf.AsSpan(s, total - s));       // last line without newline (may be truncated; the accumulator drops it if so)
            carry = total - s;
            if (carry == buf.Length) throw new InvalidDataException("CSV line longer than 1M characters.");
            if (s > 0 && carry > 0) Array.Copy(buf, s, buf, 0, carry);
            read += n;
            if (progress is not null && read - lastReport > len / 50) { progress.Report(Math.Min(1.0, (double)fs.Position / len)); lastReport = read; }
            if (eof) break;
        }
        if (acc is null) throw new InvalidDataException("CSV is empty (PresentMon recorded nothing).");
        var set = acc.ToCaptureSet();
        if (set.Processes.Count == 0 || set.Processes[0].Frames.Count == 0) throw new InvalidDataException("CSV contained no usable frames.");
        return set;

        static void Feed(ref CsvAccumulator? a, ReadOnlySpan<char> line)
        {
            if (a is null) { if (!line.IsWhiteSpace()) a = new CsvAccumulator(line.TrimEnd('\r').ToString()); }
            else a.Add(line);
        }
    }

    /// <summary>Test/compat helper: parse lines and return the busiest process as a single capture.</summary>
    public static CaptureData ParseLines(IReadOnlyList<string> lines)
    {
        if (lines.Count < 2) throw new InvalidDataException("CSV has no frames (capture never recorded anything).");
        var acc = new CsvAccumulator(lines[0]);
        for (int i = 1; i < lines.Count; i++) acc.Add(lines[i]);
        var set = acc.ToCaptureSet();
        if (set.Processes.Count == 0 || set.Processes[0].Frames.Count == 0) throw new InvalidDataException("CSV contained no usable frames.");
        var top = set.Processes[0];
        var cols = CsvColumns.FromHeader(lines[0]);
        return new CaptureData { ProcessName = top.Name, ProcessId = top.Pid, Frames = top.Frames, Header = lines[0], HasGpuBusy = top.HasGpuBusy, HasCpuBusy = cols.Cpu >= 0, DroppedGeneratedFrames = acc.Skipped };
    }

    /// <summary>Frames per process in a capture, busiest first. Used by the capture self-test.</summary>
    public static List<(string app, int frames)> ProcessCounts(IReadOnlyList<string> lines)
    {
        return lines.Count < 2 ? new() : CountByApplication(lines);
    }

    private static List<(string app, int frames)> CountByApplication(IReadOnlyList<string> lines)
    {
        var header = lines[0].Split(',');
        int iApp = Array.FindIndex(header, h => h.Trim().Equals("Application", StringComparison.OrdinalIgnoreCase));
        if (iApp < 0) return new();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int n = 1; n < lines.Count; n++)
        {
            var c = lines[n].Split(',');
            if (c.Length > iApp && lines[n].Length > 0) counts[c[iApp]] = counts.GetValueOrDefault(c[iApp]) + 1;
        }
        return counts.OrderByDescending(k => k.Value).Select(k => (k.Key, k.Value)).ToList();
    }
}

/// <summary>Reads a CSV that another process is still writing, handing complete new lines to a <see cref="CsvAccumulator"/>.</summary>
public sealed class CsvTail
{
    private readonly string _path;
    private long _pos;
    private string _carry = "";
    private CsvAccumulator? _acc;

    public CsvTail(string path) => _path = path;
    public CsvAccumulator? Accumulator => _acc;

    /// <summary>Consume whatever was appended since the last poll. Never throws on a missing/locked file; returns the live numbers.</summary>
    public LiveStats? Poll()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= _pos) return _acc?.Snapshot();
            fs.Seek(_pos, SeekOrigin.Begin);
            var bytes = new byte[fs.Length - _pos];
            int got = fs.Read(bytes, 0, bytes.Length);
            _pos += got;
            var text = _carry + System.Text.Encoding.UTF8.GetString(bytes, 0, got);
            int last = text.LastIndexOf('\n');
            if (last < 0) { _carry = text; return _acc?.Snapshot(); }
            _carry = text[(last + 1)..];
            foreach (var line in text[..last].Split('\n'))
            {
                if (_acc is null) { if (line.Trim().Length > 0) { try { _acc = new CsvAccumulator(line.TrimEnd('\r')); } catch (InvalidDataException) { return null; } } }
                else _acc.Add(line);
            }
            return _acc?.Snapshot();
        }
        catch (IOException) { return _acc?.Snapshot(); }
    }
}
