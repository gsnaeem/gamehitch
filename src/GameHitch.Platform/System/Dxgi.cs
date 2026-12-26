using System.Runtime.InteropServices;

namespace GameHitch.Platform.Sys;

/// <summary>Adapter list via DXGI (the only reliable source of dedicated VRAM &gt; 4 GB without a vendor SDK).</summary>
internal static class Dxgi
{
    public sealed record Adapter(string Name, uint VendorId, long DedicatedVideoMemory, bool IsSoftware, long Luid);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(ref Guid n, uint size, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid n, [MarshalAs(UnmanagedType.IUnknown)] object o);
        [PreserveSig] int GetPrivateData(ref Guid n, ref uint size, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumAdapters(uint i, out IntPtr adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr hwnd, uint flags);
        [PreserveSig] int GetWindowAssociation(out IntPtr hwnd);
        [PreserveSig] int CreateSwapChain(IntPtr dev, IntPtr desc, out IntPtr sc);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
        [PreserveSig] int EnumAdapters1(uint i, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1 adapter);
        [PreserveSig] int IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(ref Guid n, uint size, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid n, [MarshalAs(UnmanagedType.IUnknown)] object o);
        [PreserveSig] int GetPrivateData(ref Guid n, ref uint size, IntPtr data);
        [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
        [PreserveSig] int EnumOutputs(uint i, out IntPtr output);
        [PreserveSig] int GetDesc(IntPtr desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid g, out long umd);
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 factory);

    public static List<Adapter> Enumerate()
    {
        var list = new List<Adapter>();
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) != 0) return list;
            for (uint i = 0; factory.EnumAdapters1(i, out var a) == 0; i++)
            {
                if (a.GetDesc1(out var d) == 0)
                    list.Add(new Adapter(d.Description, d.VendorId, (long)d.DedicatedVideoMemory.ToUInt64(), (d.Flags & 2) != 0, d.AdapterLuid));
                Marshal.ReleaseComObject(a);
            }
            Marshal.ReleaseComObject(factory);
        }
        catch { }
        return list;
    }

    public static string VendorName(uint id) => id switch { 0x10DE => "NVIDIA", 0x1002 or 0x1022 => "AMD", 0x8086 => "Intel", 0x1414 => "Microsoft", _ => "" };
}
