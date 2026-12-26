using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameHitch.Platform.Sys;

/// <summary>The PC as it was when a recording was saved. Anything that could not be read is null.</summary>
public sealed class MachineInfo
{
    public string? Gpu { get; set; }
    public string? Driver { get; set; }
    public long? VramMb { get; set; }
    public string? Cpu { get; set; }
    public double? RamGb { get; set; }
    public string? Windows { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>The desktop refresh rate at save time (RecordingMeta.RefreshHz stays the maximum).</summary>
    public int? CurrentHz { get; set; }
    public string? PowerPlan { get; set; }
    public bool? GameMode { get; set; }
    public bool? GpuScheduling { get; set; }
    public string? AppVersion { get; set; }
    public string? PresentMon { get; set; }

    public static MachineInfo Capture(HardwareInfo? hw)
    {
        static T? Try<T>(Func<T?> get) { try { return get(); } catch { return default; } }
        static string? Known(string? s) => string.IsNullOrWhiteSpace(s) || s.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) ? null : s;
        var display = Try(() => SystemInfo.GetPrimaryDisplay() is { DeviceName: not "unknown" } d ? d : null);
        return new MachineInfo
        {
            Gpu = Known(hw?.Gpu.Name), Driver = Known(hw?.Gpu.Driver), Cpu = Known(hw?.Cpu),
            VramMb = hw is { Gpu.VramBytes: > 0 } ? hw.Gpu.VramBytes >> 20 : null,
            RamGb = hw is { RamGb: > 0 } ? Math.Round(hw.RamGb, 1) : null,
            Width = display?.Width, Height = display?.Height, CurrentHz = display?.CurrentHz is > 1 ? display.CurrentHz : null,
            Windows = Try(ReadWindows), PowerPlan = Try(ReadPowerPlan),
            GameMode = Try(() => Flag(Registry.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, 0)),
            GpuScheduling = Try(() => Flag(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, 1)),
            AppVersion = Try(() => Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3)),
            PresentMon = Try(() => PresentMonVersion(AppPaths.PresentMonExe)),
        };
    }

    /// <summary>A missing value means Windows' default, which differs by machine: unknown, not guessed.</summary>
    private static bool? Flag(RegistryKey root, string path, string name, int on, int off)
    {
        using var key = root.OpenSubKey(path);
        return key?.GetValue(name) is int v ? v == on ? true : v == off ? false : null : null;
    }

    private static string ReadWindows()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        int build = Environment.OSVersion.Version.Build;
        var release = key?.GetValue("DisplayVersion") as string;
        return $"Windows {(build >= 22000 ? "11" : "10")}{(release is null ? "" : " " + release)} build {build}" + (key?.GetValue("UBR") is int ubr ? $".{ubr}" : "");
    }

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(IntPtr root, IntPtr scheme, IntPtr sub, IntPtr setting, byte[] buffer, ref uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);

    private static string? ReadPowerPlan()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var scheme) != 0) return null;
        try
        {
            var buffer = new byte[512];
            uint size = (uint)buffer.Length;
            if (PowerReadFriendlyName(IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0) return null;
            var name = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
            return name.Length > 0 ? name : null;
        }
        finally { LocalFree(scheme); }
    }

    private static (string Path, DateTime Stamp, string? Version)? _presentMon;

    /// <summary>The bundled build has no version resource, but carries its own file name ("PresentMon-2.6.0-x64") inside.</summary>
    public static string? PresentMonVersion(string exe)
    {
        if (!File.Exists(exe)) return null;
        var stamp = File.GetLastWriteTimeUtc(exe);
        if (_presentMon is { } c && c.Path == exe && c.Stamp == stamp) return c.Version;
        var version = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
        if (string.IsNullOrWhiteSpace(version) && new FileInfo(exe).Length < 20 << 20)
        {
            var m = Regex.Match(Encoding.Latin1.GetString(File.ReadAllBytes(exe)), @"PresentMon-(\d+\.\d+\.\d+)-x64");
            version = m.Success ? m.Groups[1].Value : null;
        }
        _presentMon = (exe, stamp, version);
        return version;
    }
}
