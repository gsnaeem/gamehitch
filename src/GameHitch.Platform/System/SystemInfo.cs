using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GameHitch.Platform.Sys;

public sealed record DisplayInfo(int Width, int Height, int CurrentHz, int MaxHzAtResolution, string DeviceName)
{
    public override string ToString() => $"{Width}×{Height} @ {CurrentHz} Hz (max {MaxHzAtResolution} Hz at this resolution)";
}

public sealed record GpuInfo(string Name, string Vendor, long VramBytes, string Driver)
{
    public double VramGb => VramBytes / 1024.0 / 1024 / 1024;
}

public sealed record HardwareInfo(GpuInfo Gpu, string Cpu, double RamGb, DisplayInfo Display);

public static class SystemInfo
{
    // ---- Display: EnumDisplaySettingsEx on the primary display ------------------------------------------------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string? deviceName, int modeNum, ref DEVMODE devMode, int flags);
    private const int ENUM_CURRENT_SETTINGS = -1;

    public static DisplayInfo GetPrimaryDisplay()
    {
        var cur = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettingsEx(null, ENUM_CURRENT_SETTINGS, ref cur, 0))
            return new DisplayInfo(1920, 1080, 60, 60, "unknown");

        int max = cur.dmDisplayFrequency;
        var m = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        for (int i = 0; EnumDisplaySettingsEx(null, i, ref m, 0); i++)
            if (m.dmPelsWidth == cur.dmPelsWidth && m.dmPelsHeight == cur.dmPelsHeight && m.dmDisplayFrequency > max)
                max = m.dmDisplayFrequency;
        return new DisplayInfo(cur.dmPelsWidth, cur.dmPelsHeight, cur.dmDisplayFrequency, max, cur.dmDeviceName);
    }

    // ---- GPU / CPU / RAM ------------------------------------------------------------------------------------------
    public static HardwareInfo GetHardware()
    {
        return new HardwareInfo(GetGpu(), GetCpu(), GetRamGb(), GetPrimaryDisplay());
    }

    private static GpuInfo GetGpu()
    {
        // Preferred: DXGI (real dedicated VRAM, no 4 GB cap). WMI only supplies the driver version.
        var dxgi = Dxgi.Enumerate().Where(a => !a.IsSoftware && a.VendorId != 0x1414 && a.DedicatedVideoMemory > 0).OrderByDescending(a => a.DedicatedVideoMemory).FirstOrDefault();
        if (dxgi is not null)
        {
            string driver = "";
            try
            {
                using var s = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
                foreach (ManagementObject o in s.Get())
                    if (string.Equals(o["Name"]?.ToString(), dxgi.Name, StringComparison.OrdinalIgnoreCase)) driver = o["DriverVersion"]?.ToString() ?? "";
            }
            catch { }
            return new GpuInfo(dxgi.Name, Dxgi.VendorName(dxgi.VendorId), dxgi.DedicatedVideoMemory, driver);
        }
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, AdapterCompatibility, DriverVersion, PNPDeviceID FROM Win32_VideoController");
            GpuInfo? best = null;
            foreach (ManagementObject o in s.Get())
            {
                string name = o["Name"]?.ToString() ?? "";
                if (name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
                var g = new GpuInfo(name, o["AdapterCompatibility"]?.ToString() ?? "", VramFromRegistry(name), o["DriverVersion"]?.ToString() ?? "");
                if (best is null || g.VramBytes > best.VramBytes) best = g;
            }
            return best ?? new GpuInfo("Unknown GPU", "", 0, "");
        }
        catch { return new GpuInfo("Unknown GPU", "", 0, ""); }
    }

    /// <summary>WMI AdapterRAM is a 32-bit field (caps at 4 GB); the driver key holds the real 64-bit size.</summary>
    private static long VramFromRegistry(string gpuName)
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11cd-bfc1-08002be10318}");
            if (cls is null) return 0;
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
            {
                using var k = cls.OpenSubKey(sub);
                if (k?.GetValue("DriverDesc")?.ToString() != gpuName) continue;
                return k.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                    _ => 0,
                };
            }
        }
        catch { }
        return 0;
    }

    private static string GetCpu()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (ManagementObject o in s.Get()) return (o["Name"]?.ToString() ?? "").Trim();
        }
        catch { }
        return "Unknown CPU";
    }

    private static double GetRamGb()
    {
        try
        {
            using var s = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
            foreach (ManagementObject o in s.Get()) return Convert.ToInt64(o["TotalPhysicalMemory"]) / 1024.0 / 1024 / 1024;
        }
        catch { }
        return 0;
    }
}
