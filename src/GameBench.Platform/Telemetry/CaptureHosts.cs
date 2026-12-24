using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace GameBench.Platform.Telemetry;

/// <param name="AllProcesses">Self-test only: capture every process (no --process_name filter) to prove ETW works.</param>
/// <param name="Standby">Always-on capture: PresentMon streams CSV to stdout with no time limit and recordings are cut from the stream
/// (CsvPath and TimedSeconds are ignored). Lets the trace session start before an anti-cheat game that blocks new sessions.</param>
public sealed record CaptureRequest(string SessionName, string CsvPath, IReadOnlyList<string> ProcessNames, int TimedSeconds, bool AllProcesses = false, bool ExcludeSystem = false, bool Standby = false);

public sealed record CaptureExit(int ExitCode, string Log);

/// <summary>Whether the always-on capture's trace session can still deliver frames. Unknown never triggers any action.</summary>
public enum CaptureHealth { Unknown, Healthy, Broken }

/// <summary>Builds the PresentMon command line. The elevated helper re-validates every request through this same code.</summary>
public static class PresentMonArgs
{
    /// <summary>
    /// Records for a fixed time starting NOW and then exits. The capture trigger (hotkey) is handled by GameBench itself,
    /// not by PresentMon's --hotkey, so the start is under our control and reported to the user.
    /// </summary>
    /// <summary>Processes that always present frames but are never "the game" (and GameBench's own window).</summary>
    public static readonly string[] SystemProcesses =
    {
        "dwm.exe", "explorer.exe", "SearchHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "TextInputHost.exe",
        "LockApp.exe", "ApplicationFrameHost.exe", "SystemSettings.exe", "GameBench.exe",
    };

    public static List<string> Build(CaptureRequest r)
    {
        var a = new List<string>();
        if (!r.AllProcesses)
            foreach (var n in r.ProcessNames) { a.Add("--process_name"); a.Add(n); }
        else if (r.ExcludeSystem)
            foreach (var n in SystemProcesses) { a.Add("--exclude"); a.Add(n); }
        a.AddRange(new[] { "--session_name", r.SessionName, "--stop_existing_session" });
        if (r.Standby) a.Add("--output_stdout");
        else { a.Add("--output_file"); a.Add(r.CsvPath); }
        a.AddRange(new[] { "--no_console_stats", "--v2_metrics", "--no_track_input" });
        if (!r.Standby) a.AddRange(new[] { "--timed", r.TimedSeconds.ToString(), "--terminate_after_timed" });
        return a;
    }

    /// <summary>Recording files may only be written inside GameBench's own folders.</summary>
    public static void ValidateCsvPath(string path)
    {
        var full = Path.GetFullPath(path);
        bool inside = new[] { AppPaths.Captures, AppPaths.Recordings }.Any(d => full.StartsWith(Path.GetFullPath(d) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (!inside || !full.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("csv path must be inside the GameBench captures folder");
    }

    /// <summary>The helper runs elevated, so it accepts only requests that look exactly like ours.</summary>
    public static void Validate(CaptureRequest r)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(r.SessionName, @"^gb_[A-Za-z0-9_]{1,40}$")) throw new ArgumentException("bad session name");
        if (!r.Standby) ValidateCsvPath(r.CsvPath);
        if (!r.AllProcesses && (r.ProcessNames.Count == 0 || r.ProcessNames.Count > 200 || r.ProcessNames.Any(n => !n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)))
            throw new ArgumentException("bad process names");
        if (!r.Standby && r.TimedSeconds is < 5 or > 6 * 3600) throw new ArgumentException("bad duration");
    }
}

public interface ICaptureHost : IAsyncDisposable
{
    string Description { get; }
    Task StartAsync(CaptureRequest request, CancellationToken ct);
    Task<CaptureExit> WaitExitAsync(CancellationToken ct);
    void Stop();
    /// <summary>Why might PresentMon be refused? Runs where PresentMon runs (helper or app). Only call when no capture is running.</summary>
    Task<string> DiagnoseAsync(CancellationToken ct) => Task.FromResult("(diagnostics not supported by this host)");

    // ---- always-on capture: PresentMon runs from arm time, recordings are segments of its stream -----------------------
    /// <summary>Starts (or keeps) the always-on PresentMon. Returns null when it is running, otherwise why it could not start.</summary>
    Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct) => Task.FromResult<string?>("always-on capture is not supported by this host");
    bool StandbyAlive => false;
    /// <summary>False once the process that runs PresentMon for us (the elevated helper) is gone: the recorder must be armed again.</summary>
    bool Connected => true;
    /// <summary>The always-on capture ended without being asked to (or the helper died, exit code -2).</summary>
    event Action<CaptureExit>? StandbyExited { add { } remove { } }
    /// <summary>From now on, write the stream (header + rows) to <paramref name="csvPath"/>.</summary>
    Task BeginSegmentAsync(string csvPath, CancellationToken ct) => Task.FromException(new NotSupportedException("no always-on capture"));
    /// <summary>Stop writing the segment; returns the number of rows written. The always-on capture keeps running.</summary>
    Task<long> EndSegmentAsync(CancellationToken ct) => Task.FromResult(0L);
    /// <summary>Ends the always-on capture on purpose (<see cref="StandbyExited"/> is not raised).</summary>
    Task StopStandbyAsync(CancellationToken ct) => Task.CompletedTask;
    /// <summary>One look at the always-on trace session. Broken: it is gone, or no longer listens to the display events. The caller
    /// decides what that means (a session never seen Healthy proves nothing).</summary>
    Task<CaptureHealth> CheckStandbyAsync(CancellationToken ct) => Task.FromResult(CaptureHealth.Unknown);
}

/// <summary>
/// Killing PresentMon does not end its ETW trace session: Windows keeps it running, still subscribed to the display providers.
/// Leaked sessions pile up and can leave later recordings with no frames, so every stop ends the session explicitly (needs admin
/// or Performance Log Users, same as PresentMon itself). Only names we created (gb_…) are ever touched.
/// </summary>
public static class EtwSessions
{
    private static readonly System.Text.RegularExpressions.Regex Ours = new(@"^gb_[A-Za-z0-9_]{1,40}$");
    private static readonly System.Text.RegularExpressions.Regex Owned = new(@"^gb_p([0-9]{1,10})_");

    /// <summary>A new session name carrying the owning GameBench's process id, so another live instance leaves it alone.</summary>
    public static string NewSessionName(int? ownerPid = null) => $"gb_p{ownerPid ?? Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..12]}";

    /// <summary>Ours, not the one to keep, and either owned by us, owned by nobody alive, or in the old format without an owner.</summary>
    public static bool IsLeaked(string name, string? keep, int selfPid, Func<int, bool> ownerAlive)
    {
        if (!Ours.IsMatch(name) || string.Equals(name, keep, StringComparison.OrdinalIgnoreCase)) return false;
        var m = Owned.Match(name);
        return !m.Success || !int.TryParse(m.Groups[1].Value, out int pid) || pid == selfPid || !ownerAlive(pid);
    }

    /// <summary>Is a process with this name a possible owner of a session? A running GameBench always is, whoever is asking
    /// (the caller may be another program that hosts this code, such as a test runner).</summary>
    public static bool IsOwnerName(string processName, string selfName) =>
        string.Equals(processName, "GameBench", StringComparison.OrdinalIgnoreCase) || string.Equals(processName, selfName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Looks up only the pid we recorded ourselves (no handle is opened). A reused pid with another program's name doesn't count.</summary>
    private static bool OwnerAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            using var me = Process.GetCurrentProcess();
            return IsOwnerName(p.ProcessName, me.ProcessName);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>What logman printed, or null when it could not run, timed out or reported an error.</summary>
    private static string? RunLogman(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "logman.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(8000)) { try { p.Kill(true); } catch { } return null; }
            return output.Wait(2000) && p.ExitCode == 0 ? output.Result : null;
        }
        catch { return null; }
    }

    /// <summary>Test seam: the names the leftover clean-up looks through. Tests replace it so they never stop a session of this PC.</summary>
    public static Func<IEnumerable<string>> LeftoverCandidates { get; set; } = () => SessionNames(RunLogman(new[] { "query", "-ets" }));

    /// <summary>The first word of every line of a session listing.</summary>
    public static IEnumerable<string> SessionNames(string? listing) =>
        (listing ?? "").Split('\n').Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()).OfType<string>();

    /// <summary>Microsoft-Windows-DxgKrnl: without it a session receives no presented frames.</summary>
    public const string DxgKrnlProvider = "{802EC45A-1E99-4B83-9920-87C98277BA9D}";

    /// <summary>Reads two logman queries. The text is localised, so only the session name and the provider's id are looked for.</summary>
    /// <param name="listing">All sessions, or null if that could not be asked.</param>
    /// <param name="detail">The one session, or null if that could not be asked.</param>
    public static CaptureHealth Classify(string? listing, string? detail, string name)
    {
        if (string.IsNullOrWhiteSpace(listing)) return CaptureHealth.Unknown;
        if (!SessionNames(listing).Contains(name, StringComparer.OrdinalIgnoreCase)) return CaptureHealth.Broken;
        if (detail is null || !detail.Contains(name, StringComparison.OrdinalIgnoreCase)) return CaptureHealth.Unknown;
        return detail.Contains(DxgKrnlProvider, StringComparison.OrdinalIgnoreCase) ? CaptureHealth.Healthy : CaptureHealth.Broken;
    }

    /// <summary>Looks at one of our sessions (read-only). Blocks for up to a few seconds: call it off the UI thread.</summary>
    public static CaptureHealth Check(string name)
    {
        if (!Ours.IsMatch(name)) return CaptureHealth.Unknown;
        var listing = RunLogman(new[] { "query", "-ets" });
        return Classify(listing, listing is null ? null : RunLogman(new[] { "query", name, "-ets" }), name);
    }

    /// <summary>Ends one of our trace sessions. Safe to call when it no longer exists.</summary>
    public static void Stop(string? name)
    {
        if (name is null || !Ours.IsMatch(name)) return;
        RunLogman(new[] { "stop", name, "-ets" });
    }

    /// <summary>Ends the gb_ sessions left behind by earlier recordings, except <paramref name="keep"/> (the live always-on
    /// session) and those of another GameBench that is still running. Returns how many were stopped.</summary>
    /// <param name="selfPid">Who "we" are: the app's pid (the elevated helper passes its parent's).</param>
    public static int StopLeaked(string? keep = null, int? selfPid = null)
    {
        int n = 0;
        foreach (var name in LeftoverCandidates())
            if (IsLeaked(name, keep, selfPid ?? Environment.ProcessId, OwnerAlive)) { Stop(name); n++; }
        return n;
    }
}

/// <summary>Runs PresentMon as our own child. Needs this process to be elevated or in "Performance Log Users".</summary>
public sealed class DirectCaptureHost : ICaptureHost
{
    private Process? _proc;
    private string? _session;
    private readonly StringBuilder _log = new();
    public string Description => "PresentMon (direct)";

    public Task StartAsync(CaptureRequest request, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(AppPaths.PresentMonExe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            WorkingDirectory = AppPaths.Captures,
        };
        foreach (var a in PresentMonArgs.Build(request)) psi.ArgumentList.Add(a);
        EtwSessions.StopLeaked(keep: _standby?.Session);
        _session = request.SessionName;
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PresentMon.");
        _proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_log) _log.AppendLine(e.Data); };
        _proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_log) _log.AppendLine(e.Data); };
        _proc.BeginOutputReadLine(); _proc.BeginErrorReadLine();
        return Task.CompletedTask;
    }

    public async Task<CaptureExit> WaitExitAsync(CancellationToken ct)
    {
        await _proc!.WaitForExitAsync(ct);
        lock (_log) return new CaptureExit(_proc.ExitCode, _log.ToString());
    }

    public void Stop()
    {
        try { if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true); } catch { }
        EtwSessions.Stop(_session);
    }
    public Task<string> DiagnoseAsync(CancellationToken ct) => Task.Run(() => CaptureDiagnostics.Run(AppPaths.PresentMonExe), ct);

    private StandbyStream? _standby;
    private volatile bool _disposed;
    public bool StandbyAlive => _standby?.Alive == true;
    public event Action<CaptureExit>? StandbyExited;

    public async Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct)
    {
        if (StandbyAlive) return null;
        _standby?.Dispose(); _standby = null;
        EtwSessions.StopLeaked();
        var (s, err) = await StandbyStream.StartAsync(AppPaths.PresentMonExe, request, ct);
        _standby = s;
        if (s is not null)
            _ = s.Exited.ContinueWith(t => { if (!_disposed && ReferenceEquals(s, _standby)) StandbyExited?.Invoke(t.Result); }, TaskScheduler.Default);
        return err;
    }

    public Task BeginSegmentAsync(string csvPath, CancellationToken ct)
    {
        if (_standby is null) throw new InvalidOperationException("The always-on capture is not running.");
        _standby.BeginSegment(csvPath);
        return Task.CompletedTask;
    }

    public Task<long> EndSegmentAsync(CancellationToken ct) => _standby?.EndSegmentAsync() ?? Task.FromResult(0L);

    public Task StopStandbyAsync(CancellationToken ct)
    {
        var old = _standby; _standby = null;                       // first, so that its exit is not reported
        return Task.Run(() => old?.Dispose(), CancellationToken.None);
    }

    public Task<CaptureHealth> CheckStandbyAsync(CancellationToken ct) =>
        _standby is { Alive: true } s ? Task.Run(() => EtwSessions.Check(s.Session), ct) : Task.FromResult(CaptureHealth.Unknown);

    public ValueTask DisposeAsync() { _disposed = true; Stop(); _proc?.Dispose(); _standby?.Dispose(); _standby = null; return ValueTask.CompletedTask; }
}

/// <summary>
/// Launches a copy of this exe elevated (ONE UAC prompt per session) that runs PresentMon on our behalf.
/// The pipe is ACL'd to the current user and the helper only executes the bundled PresentMon.exe with validated arguments.
/// </summary>
public sealed class HelperCaptureHost : ICaptureHost
{
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private TaskCompletionSource<CaptureExit>? _exit;
    private Process? _helper;
    public string Description => "PresentMon (elevated helper)";

    /// <param name="launcher">Test hook: starts the helper some other way than an elevated child process (name, parent pid).</param>
    public static async Task<HelperCaptureHost> ConnectAsync(CancellationToken ct, Action<string, int>? launcher = null)
    {
        var host = new HelperCaptureHost();
        string name = "gamebench-" + Guid.NewGuid().ToString("N");
        var user = WindowsIdentity.GetCurrent().User!;
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        host._pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);

        if (launcher is not null) launcher(name, Environment.ProcessId);
        else
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            psi.ArgumentList.Add("--capture-helper"); psi.ArgumentList.Add(name); psi.ArgumentList.Add(Environment.ProcessId.ToString());
            try { host._helper = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            { throw new OperationCanceledException("Administrator approval (UAC) was declined; PresentMon needs it to read ETW events."); }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await host._pipe.WaitForConnectionAsync(timeout.Token);
        host._reader = new StreamReader(host._pipe, new UTF8Encoding(false));
        host._writer = new StreamWriter(host._pipe, new UTF8Encoding(false)) { AutoFlush = true };
        var ready = await host._reader.ReadLineAsync(timeout.Token);
        if (ready is null || !ready.Contains("ready")) throw new InvalidOperationException("Capture helper did not start correctly.");
        return host;
    }

    // One reader for the whole connection: the always-on capture means events can arrive at any time, so replies are routed
    // here instead of being read by whichever call happens to be waiting.
    private readonly SemaphoreSlim _send = new(1, 1);
    private TaskCompletionSource<JsonElement>? _pending;          // one request at a time: standby / seg-begin / seg-end / diagnose
    private volatile bool _standbyAlive;
    private volatile bool _connected = true, _disposed;
    private readonly SemaphoreSlim _request = new(1, 1);          // _pending holds one request: callers take turns
    private int _pumping;
    public bool Connected => _connected;
    public event Action<CaptureExit>? StandbyExited;

    private void EnsurePump()
    {
        if (Interlocked.Exchange(ref _pumping, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            string closed = "Helper connection closed.";
            try
            {
                while (await _reader!.ReadLineAsync() is { } line)
                {
                    JsonElement root;
                    using (var doc = JsonDocument.Parse(line)) root = doc.RootElement.Clone();
                    switch (root.GetProperty("event").GetString())
                    {
                        case "exited":
                            _exit?.TrySetResult(new CaptureExit(root.GetProperty("code").GetInt32(), root.GetProperty("log").GetString() ?? ""));
                            break;
                        case "standby-exited":
                            _standbyAlive = false;
                            if (!_disposed)
                                StandbyExited?.Invoke(new CaptureExit(root.TryGetProperty("code", out var c) ? c.GetInt32() : -1,
                                                                      root.TryGetProperty("log", out var l) ? l.GetString() ?? "" : ""));
                            break;
                        case "health":                                 // answered out of order: not one of the queued requests
                            if (_health is { } h && root.TryGetProperty("id", out var id) && id.GetInt32() == h.Id)
                                h.Reply.TrySetResult(Enum.TryParse<CaptureHealth>(root.GetProperty("state").GetString(), out var state) ? state : CaptureHealth.Unknown);
                            break;
                        case "error":
                            var msg = root.GetProperty("msg").GetString() ?? "helper error";
                            if (Interlocked.Exchange(ref _pending, null) is { } p) p.TrySetException(new InvalidOperationException(msg));
                            else _exit?.TrySetResult(new CaptureExit(-1, msg));
                            break;
                        default:                                      // standby, standby-stopped, seg-begun, seg-ended, diag
                            // set here, in message order, so a following "standby-exited" can't be overwritten by the caller
                            if (root.GetProperty("event").GetString() == "standby") _standbyAlive = root.GetProperty("ok").GetBoolean();
                            if (root.GetProperty("event").GetString() == "standby-stopped") _standbyAlive = false;
                            Interlocked.Exchange(ref _pending, null)?.TrySetResult(root);
                            break;
                    }
                }
            }
            catch (Exception ex) { closed = ex.Message; }
            _connected = false;
            _standbyAlive = false;
            _health?.Reply.TrySetResult(CaptureHealth.Unknown);
            _exit?.TrySetResult(new CaptureExit(-2, closed));
            Interlocked.Exchange(ref _pending, null)?.TrySetException(new InvalidOperationException(closed));
            if (!_disposed) StandbyExited?.Invoke(new CaptureExit(-2, closed));
        });
    }

    private async Task SendAsync(object msg)
    {
        await _send.WaitAsync();
        try { await _writer!.WriteLineAsync(JsonSerializer.Serialize(msg)); }
        finally { _send.Release(); }
    }

    private async Task<JsonElement> RequestAsync(object msg, TimeSpan timeout, CancellationToken ct)
    {
        EnsurePump();
        await _request.WaitAsync(ct);
        try
        {
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = tcs;
            if (!_connected) throw new InvalidOperationException("Helper connection closed.");
            await SendAsync(msg);
            return await tcs.Task.WaitAsync(timeout, ct);
        }
        finally { _pending = null; _request.Release(); }
    }

    public async Task StartAsync(CaptureRequest request, CancellationToken ct)
    {
        _exit = new TaskCompletionSource<CaptureExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnsurePump();
        await SendAsync(new { cmd = "start", request });
    }

    public async Task<CaptureExit> WaitExitAsync(CancellationToken ct) => await _exit!.Task.WaitAsync(ct);

    public void Stop() { try { SendAsync(new { cmd = "stop" }).Wait(5000); } catch { } }

    public async Task<string> DiagnoseAsync(CancellationToken ct)
    {
        try
        {
            var r = await RequestAsync(new { cmd = "diagnose" }, TimeSpan.FromSeconds(120), ct);
            return r.GetProperty("text").GetString() ?? "";
        }
        catch (InvalidOperationException ex) { return "helper error: " + ex.Message; }
    }

    public bool StandbyAlive => _standbyAlive;

    public async Task<string?> StartStandbyAsync(CaptureRequest request, CancellationToken ct)
    {
        var r = await RequestAsync(new { cmd = "standby", request }, TimeSpan.FromSeconds(30), ct);
        bool ok = r.GetProperty("ok").GetBoolean();
        return ok ? null : (r.GetProperty("msg").GetString() is { Length: > 0 } m ? m : "PresentMon could not start.");
    }

    public async Task BeginSegmentAsync(string csvPath, CancellationToken ct) =>
        await RequestAsync(new { cmd = "seg-begin", path = csvPath }, TimeSpan.FromSeconds(10), ct);

    public async Task<long> EndSegmentAsync(CancellationToken ct)
    {
        var r = await RequestAsync(new { cmd = "seg-end" }, TimeSpan.FromSeconds(15), ct);
        return r.GetProperty("rows").GetInt64();
    }

    public async Task StopStandbyAsync(CancellationToken ct) => await RequestAsync(new { cmd = "standby-stop" }, TimeSpan.FromSeconds(30), ct);

    private sealed record HealthQuestion(int Id, TaskCompletionSource<CaptureHealth> Reply);
    private readonly SemaphoreSlim _healthGate = new(1, 1);
    private volatile HealthQuestion? _health;
    private int _healthId;

    /// <summary>Does not take the request queue, so a slow look never holds up a recording that is starting.</summary>
    public async Task<CaptureHealth> CheckStandbyAsync(CancellationToken ct)
    {
        EnsurePump();
        await _healthGate.WaitAsync(ct);
        try
        {
            var q = new HealthQuestion(++_healthId, new TaskCompletionSource<CaptureHealth>(TaskCreationOptions.RunContinuationsAsynchronously));
            _health = q;
            if (!_connected) return CaptureHealth.Unknown;
            await SendAsync(new { cmd = "health", id = q.Id });
            return await q.Reply.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException) { return CaptureHealth.Unknown; }
        finally { _health = null; _healthGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try { await SendAsync(new { cmd = "quit" }).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        await Task.Delay(100);
        _pipe?.Dispose();
    }
}

/// <summary>Elevated side. Entry: <c>GameBench.exe --capture-helper &lt;pipe&gt; &lt;parentPid&gt;</c>.</summary>
public static class CaptureHelper
{
    public static async Task<int> RunAsync(string pipeName, int parentPid, string? presentMonOverride = null)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(15000);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false));
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        var sendLock = new SemaphoreSlim(1, 1);                       // events come from several tasks; one writer at a time
        async Task Send(object o)
        {
            await sendLock.WaitAsync();
            try { await writer.WriteLineAsync(JsonSerializer.Serialize(o)); } catch { } finally { sendLock.Release(); }
        }
        await Send(new { @event = "ready" });

        string exe = presentMonOverride ?? AppPaths.PresentMonExe;
        var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        Process? pm = null;                                            // one-off capture (self-test, or fallback recording)
        string? session = null;
        StandbyStream? standby = null;                                 // always-on capture
        var log = new StringBuilder();
        // killing PresentMon leaves its ETW session running, so always end the session too
        void Halt() { try { pm?.Kill(true); } catch { } EtwSessions.Stop(session); }
        void HaltAll() { Halt(); try { standby?.Dispose(); } catch { } standby = null; }
        // exit with the parent so an orphaned elevated helper can never linger
        _ = Task.Run(async () =>
        {
            try { using var parent = Process.GetProcessById(parentPid); await parent.WaitForExitAsync(); } catch { }
            HaltAll();
            Environment.Exit(0);
        });

        while (await reader.ReadLineAsync() is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                switch (doc.RootElement.GetProperty("cmd").GetString())
                {
                    case "start":
                        var req = doc.RootElement.GetProperty("request").Deserialize<CaptureRequest>(json)!;
                        PresentMonArgs.Validate(req);
                        if (req.Standby) throw new ArgumentException("use the standby command for always-on capture");
                        var psi = new ProcessStartInfo(exe)
                        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = AppPaths.Captures };
                        foreach (var a in PresentMonArgs.Build(req)) psi.ArgumentList.Add(a);
                        log.Clear();
                        EtwSessions.StopLeaked(keep: standby?.Session, selfPid: parentPid);
                        session = req.SessionName;
                        pm = Process.Start(psi)!;
                        pm.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.AppendLine(e.Data); };
                        pm.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (log) log.AppendLine(e.Data); };
                        pm.BeginOutputReadLine(); pm.BeginErrorReadLine();
                        var started = pm;
                        _ = Task.Run(async () =>
                        {
                            await started.WaitForExitAsync();
                            string text; lock (log) text = log.ToString();
                            await Send(new { @event = "exited", code = started.ExitCode, log = text });
                        });
                        break;
                    case "stop": Halt(); break;

                    case "standby":
                        var sreq = doc.RootElement.GetProperty("request").Deserialize<CaptureRequest>(json)!;
                        if (standby is { Alive: true }) { await Send(new { @event = "standby", ok = true, msg = "" }); break; }
                        try { standby?.Dispose(); } catch { }
                        standby = null;
                        EtwSessions.StopLeaked(selfPid: parentPid);
                        var (s, err) = await StandbyStream.StartAsync(exe, sreq, CancellationToken.None);
                        standby = s;
                        await Send(new { @event = "standby", ok = s is not null, msg = err ?? "" });
                        if (s is not null)                             // watched after the reply, so "exited" never overtakes "started"
                            _ = Task.Run(async () =>
                            {
                                var x = await s.Exited;
                                if (ReferenceEquals(standby, s)) await Send(new { @event = "standby-exited", code = x.ExitCode, log = x.Log });
                            });
                        break;
                    case "seg-begin":
                        if (standby is null) throw new InvalidOperationException("The always-on capture is not running.");
                        standby.BeginSegment(doc.RootElement.GetProperty("path").GetString() ?? "");   // path validated inside
                        await Send(new { @event = "seg-begun" });
                        break;
                    case "seg-end":
                        long rows = standby is null ? 0 : await standby.EndSegmentAsync();
                        await Send(new { @event = "seg-ended", rows });
                        break;

                    case "standby-stop":
                        var old = standby; standby = null;             // first, so that "standby-exited" is not sent for it
                        old?.Dispose();
                        await Send(new { @event = "standby-stopped" });
                        break;
                    case "health":                                     // off the command loop: recording commands go on meanwhile
                        int question = doc.RootElement.TryGetProperty("id", out var qid) && qid.TryGetInt32(out var qn) ? qn : 0;
                        var looked = standby;                          // only ever our own session, never a name from the pipe
                        _ = Task.Run(async () =>
                        {
                            var state = CaptureHealth.Unknown;
                            try { if (looked is { Alive: true }) state = EtwSessions.Check(looked.Session); } catch { }
                            await Send(new { @event = "health", id = question, state = state.ToString() });
                        });
                        break;

                    case "diagnose":
                        var report = await Task.Run(() => CaptureDiagnostics.Run(exe));
                        await Send(new { @event = "diag", text = report });
                        break;
                    case "quit": HaltAll(); return 0;
                }
            }
            catch (Exception ex)
            {
                await Send(new { @event = "error", msg = ex.Message });
            }
        }
        HaltAll();
        return 0;
    }
}
