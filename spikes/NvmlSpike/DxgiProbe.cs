using System.Runtime.InteropServices;

namespace NvmlSpike;

/// <summary>
/// DXGI 适配器枚举（只读），用于把 PDH GPU 引擎计数器实例名中的 LUID 映射到具体显卡。
/// 以独立进程运行：即使 COM 调用失败也只影响本 Spike 进程，不影响 PC Vision 服务。
/// </summary>
public static class DxgiProbe
{
    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public int AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    // vtable 顺序必须与 dxgi.h 一致：IDXGIObject(4) → IDXGIAdapter(3) → IDXGIAdapter1(1)
    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        int SetPrivateData();
        int SetPrivateDataInterface();
        int GetPrivateData();
        int GetParent();
        int EnumOutputs();
        int GetDesc();
        int CheckInterfaceSupport();
        int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    // IDXGIObject(4) → IDXGIFactory(5) → IDXGIFactory1(2)
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        int SetPrivateData();
        int SetPrivateDataInterface();
        int GetPrivateData();
        int GetParent();
        int EnumAdapters();
        int MakeWindowAssociation();
        int GetWindowAssociation();
        int CreateSwapChain();
        int CreateSoftwareAdapter();
        int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        int IsCurrent();
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 factory);

    /// <summary>查找指定厂商的适配器并返回其 COM 指针（调用方负责 Marshal.Release），用于 D3D11CreateDevice 定向唤醒某块 GPU。</summary>
    public static (IntPtr adapter, string description, string? error) FindAdapterPointer(uint vendorId)
    {
        IDXGIFactory1? factory = null;
        try
        {
            var iid = IID_IDXGIFactory1;
            var hr = CreateDXGIFactory1(ref iid, out factory);
            if (hr != 0) return (IntPtr.Zero, "", $"CreateDXGIFactory1 失败 hr=0x{hr:X8}");
            for (uint i = 0; ; i++)
            {
                int r;
                IDXGIAdapter1 adapter;
                try { r = factory!.EnumAdapters1(i, out adapter); }
                catch (COMException ex) when ((uint)ex.HResult == 0x887A0002) { break; }
                if (r == DXGI_ERROR_NOT_FOUND) break;
                if (r != 0) return (IntPtr.Zero, "", $"EnumAdapters1({i}) 失败 hr=0x{r:X8}");
                r = adapter.GetDesc1(out var d);
                if (r == 0 && d.VendorId == vendorId) return (Marshal.GetIUnknownForObject(adapter), d.Description, null);
                Marshal.ReleaseComObject(adapter);
            }
            return (IntPtr.Zero, "", $"未找到 vendor 0x{vendorId:X4} 的适配器");
        }
        catch (Exception ex) { return (IntPtr.Zero, "", ex.GetType().Name + ": " + ex.Message); }
        finally { if (factory != null) Marshal.ReleaseComObject(factory); }
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr immediateContext);

    /// <summary>在指定适配器上创建 D3D11 设备（会唤醒该 GPU）。返回设备与上下文指针，调用方用完后 Release。</summary>
    public static (IntPtr device, IntPtr context, string? error) CreateD3D11Device(IntPtr adapter)
    {
        var hr = D3D11CreateDevice(adapter, 0 /* D3D_DRIVER_TYPE_UNKNOWN */, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out var dev, out _, out var ctx);
        return hr == 0 ? (dev, ctx, null) : (IntPtr.Zero, IntPtr.Zero, $"D3D11CreateDevice 失败 hr=0x{hr:X8}");
    }

    public sealed record AdapterInfo(string Description, uint VendorId, uint DeviceId, string Luid,
        ulong DedicatedVideoMemory, ulong SharedSystemMemory, uint Flags);

    /// <summary>枚举所有 DXGI 适配器；失败时返回错误信息，不抛出异常。</summary>
    public static (IReadOnlyList<AdapterInfo> adapters, string? error) Enumerate()
    {
        var list = new List<AdapterInfo>();
        IDXGIFactory1? factory = null;
        try
        {
            var iid = IID_IDXGIFactory1;
            var hr = CreateDXGIFactory1(ref iid, out factory);
            if (hr != 0) return (list, $"CreateDXGIFactory1 失败 hr=0x{hr:X8}");
            for (uint i = 0; ; i++)
            {
                IDXGIFactory1? f = factory;
                IDXGIAdapter1 adapter;
                int r;
                try { r = f.EnumAdapters1(i, out adapter); }
                catch (COMException ex) when ((uint)ex.HResult == 0x887A0002) { break; } // DXGI_ERROR_NOT_FOUND：枚举正常结束
                if (r == DXGI_ERROR_NOT_FOUND) break;
                if (r != 0) return (list, $"EnumAdapters1({i}) 失败 hr=0x{r:X8}");
                r = adapter.GetDesc1(out var d);
                if (r != 0) return (list, $"GetDesc1({i}) 失败 hr=0x{r:X8}");
                var luid = $"luid_0x{(uint)d.AdapterLuidHigh:X8}_0x{(uint)d.AdapterLuidLow:X8}";
                list.Add(new AdapterInfo(d.Description, d.VendorId, d.DeviceId, luid,
                    d.DedicatedVideoMemory.ToUInt64(), d.SharedSystemMemory.ToUInt64(), d.Flags));
                Marshal.ReleaseComObject(adapter);
            }
            return (list, null);
        }
        catch (Exception ex) { return (list, ex.GetType().Name + ": " + ex.Message); }
        finally { if (factory != null) Marshal.ReleaseComObject(factory); }
    }
}
