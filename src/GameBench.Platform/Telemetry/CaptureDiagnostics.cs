using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace GameBench.Platform.Telemetry;

/// <summary>
/// Runs INSIDE whichever process starts PresentMon (the elevated helper, or the app itself) and reports why PresentMon might be refused:
/// the token's elevation/integrity/privileges, which ETW sessions already exist, which anti-cheat services are up, and what several PresentMon
/// variants do. Read-only and bounded; the only processes it starts are the bundled PresentMon and logman.
/// </summary>
public static class CaptureDiagnostics
{
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr buf, int len, out int ret);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool LookupPrivilegeNameW(string? system, ref long luid, StringBuilder name, ref int len);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, int index);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private const int TokenPrivileges = 3, TokenElevationType = 18, TokenElevation = 20, TokenIntegrityLevel = 25;

    public static string Run(string presentMonExe)
    {
        var sb = new StringBuilder();
        void H(string s) => sb.AppendLine().AppendLine("== " + s);

        H("who is running PresentMon");
        try
        {
            var id = WindowsIdentity.GetCurrent();
            var p = new WindowsPrincipal(id);
            sb.AppendLine($"user {id.Name}  sid {id.User}");
            sb.AppendLine($"in Administrators role: {p.IsInRole(WindowsBuiltInRole.Administrator)}   in Performance Log Users: {p.IsInRole(new SecurityIdentifier("S-1-5-32-559"))}");
        }
        catch (Exception ex) { sb.AppendLine("identity: " + ex.Message); }
        sb.AppendLine(TokenReport());

        H("existing ETW trace sessions (logman query -ets)");
        var lm = RunTool("logman.exe", "query -ets", 20);
        var lines = lm.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        sb.AppendLine($"{Math.Max(0, lines.Count - 4)} session(s) listed (Windows allows 64 at a time)");
        foreach (var l in lines.Take(70)) sb.AppendLine("  " + l);

        H("anti-cheat / game services and processes right now");
        try
        {
            var names = Process.GetProcesses().Select(p => p.ProcessName).Where(n =>
                n.Contains("EAAntiCheat", StringComparison.OrdinalIgnoreCase) || n.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase) || n.Contains("BEService", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("vgc", StringComparison.OrdinalIgnoreCase) || n.Contains("Javelin", StringComparison.OrdinalIgnoreCase) || n.Equals("bf6", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("PresentMon", StringComparison.OrdinalIgnoreCase) || n.Contains("CapFrameX", StringComparison.OrdinalIgnoreCase) || n.Contains("RTSS", StringComparison.OrdinalIgnoreCase) || n.Contains("Afterburner", StringComparison.OrdinalIgnoreCase))
                .Distinct().OrderBy(n => n).ToList();
            sb.AppendLine(names.Count == 0 ? "(none)" : string.Join(", ", names));
        }
        catch (Exception ex) { sb.AppendLine("process list: " + ex.Message); }

        H("PresentMon variants (3 s each, no CSV written)");
        if (!File.Exists(presentMonExe)) { sb.AppendLine("PresentMon.exe not found: " + presentMonExe); return sb.ToString(); }
        string S() => "gb_diag_" + Guid.NewGuid().ToString("N")[..8];
        var variants = new (string label, string args)[]
        {
            ("A  our recording flags, unique session name", $"--session_name {S()} --stop_existing_session --no_console_stats --v2_metrics --no_track_input --no_csv --timed 3 --terminate_after_timed"),
            ("B  PresentMon's default session name", "--no_console_stats --no_csv --timed 3 --terminate_after_timed"),
            ("C  without display/GPU/input tracking", $"--session_name {S()} --no_console_stats --no_track_display --no_track_gpu --no_track_input --no_csv --timed 3 --terminate_after_timed"),
            ("D  legacy v1 metrics", $"--session_name {S()} --no_console_stats --v1_metrics --no_csv --timed 3 --terminate_after_timed"),
        };
        foreach (var (label, args) in variants)
        {
            var (code, text) = RunPresentMon(presentMonExe, args, 20);
            sb.AppendLine($"{label}: exit {code}" + (text.Length > 0 ? " — " + text.Replace("\r", "").Replace("\n", " | ") : ""));
        }
        return sb.ToString();
    }

    /// <summary>Elevation, integrity level and the interesting privileges of the current process token.</summary>
    public static string TokenReport()
    {
        var sb = new StringBuilder();
        if (!OpenProcessToken(GetCurrentProcess(), 0x8 /*TOKEN_QUERY*/, out var tok)) return "token: could not open (" + new Win32Exception(Marshal.GetLastWin32Error()).Message + ")";
        try
        {
            int Dword(int cls)
            {
                var buf = Marshal.AllocHGlobal(4);
                try { return GetTokenInformation(tok, cls, buf, 4, out _) ? Marshal.ReadInt32(buf) : -1; } finally { Marshal.FreeHGlobal(buf); }
            }
            int et = Dword(TokenElevationType), el = Dword(TokenElevation);
            sb.AppendLine($"token elevated: {(el == 1 ? "YES (full admin token)" : "NO")}   elevation type: {et switch { 1 => "default (no UAC split)", 2 => "full", 3 => "limited (filtered)", _ => "?" }}");

            GetTokenInformation(tok, TokenIntegrityLevel, IntPtr.Zero, 0, out int len);
            if (len > 0)
            {
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (GetTokenInformation(tok, TokenIntegrityLevel, buf, len, out _))
                    {
                        var sid = Marshal.ReadIntPtr(buf);
                        int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                        int rid = Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
                        sb.AppendLine($"integrity level: 0x{rid:X}  ({(rid >= 0x4000 ? "System" : rid >= 0x3000 ? "High (elevated)" : rid >= 0x2000 ? "Medium (normal user)" : "Low")})");
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }

            GetTokenInformation(tok, TokenPrivileges, IntPtr.Zero, 0, out len);
            if (len > 0)
            {
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (GetTokenInformation(tok, TokenPrivileges, buf, len, out _))
                    {
                        int n = Marshal.ReadInt32(buf); var names = new List<string>();
                        for (int i = 0; i < n; i++)
                        {
                            long luid = Marshal.ReadInt64(buf, 4 + i * 12); int attr = Marshal.ReadInt32(buf, 4 + i * 12 + 8);
                            var name = new StringBuilder(64); int nl = name.Capacity;
                            if (LookupPrivilegeNameW(null, ref luid, name, ref nl)) names.Add($"{name}{((attr & 3) != 0 ? "*" : "")}");
                        }
                        sb.AppendLine($"{n} privileges (* = enabled): " + string.Join(", ", names.Where(x => x.Contains("SystemProfile") || x.Contains("Debug") || x.Contains("Security") || x.Contains("Audit") || x.Contains("Tcb"))));
                        sb.Append($"has SeSystemProfilePrivilege: {names.Any(x => x.StartsWith("SeSystemProfilePrivilege"))}");
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { CloseHandle(tok); }
        return sb.ToString();
    }

    private static (int code, string output) RunPresentMon(string exe, string args, int timeoutSec) => RunProcess(exe, args, timeoutSec, Path.GetDirectoryName(exe));
    private static string RunTool(string exe, string args, int timeoutSec) => RunProcess(exe, args, timeoutSec, null).output;

    private static (int code, string output) RunProcess(string exe, string args, int timeoutSec, string? cwd)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (cwd is not null) psi.WorkingDirectory = cwd;
            using var p = Process.Start(psi)!;
            var o = new StringBuilder();
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (o) o.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (o) o.AppendLine(e.Data); };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(true); } catch { } lock (o) return (-999, o + "(timed out)"); }
            p.WaitForExit();
            lock (o) return (p.ExitCode, o.ToString().Trim());
        }
        catch (Exception ex) { return (-998, ex.Message); }
    }
}
