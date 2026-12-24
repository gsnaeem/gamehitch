using System.Diagnostics;
using System.Text;

namespace GameBench.Platform.Telemetry;

/// <summary>
/// Always-on PresentMon: started once (when the recorder is armed) and left running, streaming CSV to stdout. Rows are thrown away
/// until a segment is open; between the two hotkey presses they go to the recording's CSV (header first). Nothing is written to disk
/// while idle.
/// <para>Why: some kernel anti-cheats (EA Javelin in Battlefield 6) make Windows refuse to CREATE trace sessions while the game runs,
/// but a session that already exists keeps working. Starting the session before the game, and never restarting it per recording,
/// lets those games be recorded, and lets the second, third… recording work too.</para>
/// Used both in the elevated helper and directly in the app (when it may run PresentMon itself).
/// </summary>
public sealed class StandbyStream : IDisposable
{
    private readonly Process _pm;
    private readonly object _gate = new();
    private readonly StringBuilder _err = new();
    private readonly Timer _flush;
    private string? _header;
    private StreamWriter? _seg;
    private long _rows;

    public string Session { get; }
    public Task<CaptureExit> Exited => _exited.Task;
    private readonly TaskCompletionSource<CaptureExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Alive => !_exited.Task.IsCompleted;

    private StandbyStream(Process pm, string session)
    {
        _pm = pm; Session = session;
        _flush = new Timer(_ => { lock (_gate) { try { _seg?.Flush(); } catch { } } }, null, 500, 500);   // live stats tail the file
    }

    /// <summary>Starts PresentMon. Waits briefly so an immediate refusal (e.g. "access denied", exit 6) is reported to the caller.</summary>
    public static async Task<(StandbyStream? stream, string? error)> StartAsync(string presentMonExe, CaptureRequest request, CancellationToken ct)
    {
        if (!request.Standby) throw new ArgumentException("not a standby request");
        PresentMonArgs.Validate(request);
        var psi = new ProcessStartInfo(presentMonExe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false), WorkingDirectory = AppPaths.Captures,
        };
        foreach (var a in PresentMonArgs.Build(request)) psi.ArgumentList.Add(a);
        return await StartProcessAsync(psi, request.SessionName, ct);
    }

    /// <summary>Runs any process that writes PresentMon-style CSV to stdout (PresentMon itself, or a stand-in in tests).</summary>
    public static async Task<(StandbyStream? stream, string? error)> StartProcessAsync(ProcessStartInfo psi, string session, CancellationToken ct)
    {
        psi.UseShellExecute = false; psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.StandardOutputEncoding ??= new UTF8Encoding(false);
        var pm = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PresentMon.");
        var s = new StandbyStream(pm, session);
        pm.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (s._err) s._err.AppendLine(e.Data); };
        pm.BeginErrorReadLine();
        _ = Task.Run(s.PumpAsync);

        // a refused session exits within a second; a working one keeps running
        if (await Task.WhenAny(s.Exited, Task.Delay(2000, ct)) == s.Exited)
        {
            var exit = await s.Exited;
            s.Dispose();
            string why = string.IsNullOrWhiteSpace(exit.Log) ? $"PresentMon exited with code {exit.ExitCode}." : exit.Log.Trim();
            return (null, exit.ExitCode == 6 ? "access denied — " + why : why);
        }
        return (s, null);
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await _pm.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                lock (_gate)
                {
                    if (_header is null)
                    {
                        _header = line;
                        _seg?.WriteLine(line);          // a segment opened before the first line arrived still gets the header
                        continue;
                    }
                    if (_seg is not null) { _seg.WriteLine(line); _rows++; }
                }
            }
        }
        catch { /* stream closed */ }
        try { await _pm.WaitForExitAsync(); } catch { }
        lock (_gate) { try { _seg?.Dispose(); } catch { } _seg = null; }
        string log; lock (_err) log = _err.ToString();
        int code; try { code = _pm.ExitCode; } catch { code = -1; }
        _exited.TrySetResult(new CaptureExit(code, log));
    }

    public void BeginSegment(string csvPath)
    {
        PresentMonArgs.ValidateCsvPath(csvPath);
        if (!Alive) throw new InvalidOperationException("The always-on capture is not running.");
        Directory.CreateDirectory(Path.GetDirectoryName(csvPath)!);
        lock (_gate)
        {
            try { _seg?.Dispose(); } catch { }
            var fs = new FileStream(csvPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _seg = new StreamWriter(fs, new UTF8Encoding(false), 1 << 16);
            _rows = 0;
            if (_header is not null) _seg.WriteLine(_header);
        }
    }

    /// <summary>Closes the segment after a short drain (PresentMon writes stdout in chunks) and returns the rows written.</summary>
    public async Task<long> EndSegmentAsync()
    {
        await Task.Delay(600);
        lock (_gate)
        {
            try { _seg?.Flush(); _seg?.Dispose(); } catch { }
            _seg = null;
            return _rows;
        }
    }

    /// <summary>Kills PresentMon AND ends its ETW session (killing alone would leave the session running).</summary>
    public void Stop()
    {
        try { if (!_pm.HasExited) _pm.Kill(entireProcessTree: true); } catch { }
        EtwSessions.Stop(Session);
    }

    public void Dispose()
    {
        Stop();
        _flush.Dispose();
        lock (_gate) { try { _seg?.Dispose(); } catch { } _seg = null; }
        _pm.Dispose();
    }
}
