using System.Runtime.InteropServices;
using System.Text;

namespace NvmlSpike;

/// <summary>nvml.dll 返回码（NVML 8.x），只列出本 Spike 用到的。</summary>
public enum NvmlReturn
{
    SUCCESS = 0,
    UNINITIALIZED = 1,
    INVALID_ARGUMENT = 2,
    NOT_SUPPORTED = 3,
    NO_PERMISSION = 4,
    ALREADY_INITIALIZED = 5,
    NOT_FOUND = 6,
    INSUFFICIENT_SIZE = 7,
    INSUFFICIENT_POWER = 8,
    DRIVER_NOT_LOADED = 9,
    TIMEOUT = 10,
    IRQ_ISSUE = 11,
    LIBRARY_NOT_FOUND = 12,
    FUNCTION_NOT_FOUND = 13,
    CORRUPTED_INFOROM = 14,
    GPU_IS_LOST = 15,
    RESET_REQUIRED = 16,
    OPERATING_SYSTEM = 17,
    LIB_RM_VERSION_MISMATCH = 18,
    IN_USE = 19,
    MEMORY = 20,
    NO_DATA = 21,
    VGPU_ECC_NOT_SUPPORTED = 22,
    INSUFFICIENT_RESOURCES = 23,
    UNKNOWN = 999,
}

[StructLayout(LayoutKind.Sequential)]
public struct NvmlMemory
{
    public ulong Total;
    public ulong Free;
    public ulong Used;
}

[StructLayout(LayoutKind.Sequential)]
public struct NvmlUtilization
{
    public uint Gpu;
    public uint Memory;
}

[StructLayout(LayoutKind.Sequential)]
public struct NvmlPciInfo
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] BusId;
    public uint Domain;
    public uint Bus;
    public uint Device;
    public uint PciDeviceId;
    public uint PciSubSystemId;
}

/// <summary>
/// NVML 的最小 P/Invoke 绑定。只绑定本 Spike 用到的函数；DLL 由 Program 按完整路径 LoadLibrary 后再解析，
/// 不从 NuGet 或其他来源引入任何二进制。
/// </summary>
public static class Nvml
{
    private const string Dll = "nvml.dll";

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr h);

    /// <summary>按完整路径加载 DLL（必须是已验证来源的系统文件），失败返回错误码。</summary>
    public static (bool ok, int win32Error, IntPtr handle) LoadFrom(string fullPath)
    {
        var h = LoadLibraryW(fullPath);
        return (h != IntPtr.Zero, h == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0, h);
    }

    public static void Unload(IntPtr h) { if (h != IntPtr.Zero) FreeLibrary(h); }

    [DllImport(Dll)] public static extern NvmlReturn nvmlInit_v2();
    [DllImport(Dll)] public static extern NvmlReturn nvmlShutdown();

    [DllImport(Dll, EntryPoint = "nvmlErrorString")]
    private static extern IntPtr nvmlErrorStringNative(NvmlReturn r);

    public static string ErrorString(NvmlReturn r)
    {
        var p = nvmlErrorStringNative(r);
        return p == IntPtr.Zero ? r.ToString() : Marshal.PtrToStringAnsi(p) ?? r.ToString();
    }

    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern NvmlReturn nvmlSystemGetDriverVersion(StringBuilder s, uint len);
    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern NvmlReturn nvmlSystemGetNVMLVersion(StringBuilder s, uint len);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetCount(out uint count);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetHandleByIndex(uint index, out IntPtr handle);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetIndex(IntPtr h, out uint index);
    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern NvmlReturn nvmlDeviceGetName(IntPtr h, StringBuilder s, uint len);
    [DllImport(Dll, CharSet = CharSet.Ansi)] public static extern NvmlReturn nvmlDeviceGetVbiosVersion(IntPtr h, StringBuilder s, uint len);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetPciInfo(IntPtr h, out NvmlPciInfo pci);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetMemoryInfo(IntPtr h, out NvmlMemory mem);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetUtilizationRates(IntPtr h, out NvmlUtilization u);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetTemperature(IntPtr h, int sensor, out uint temp);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetFanSpeed(IntPtr h, out uint speed);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetPowerUsage(IntPtr h, out uint milliwatts);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetPowerManagementLimit(IntPtr h, out uint milliwatts);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetEnforcedPowerLimit(IntPtr h, out uint milliwatts);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetPerformanceState(IntPtr h, out int pstate);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetClockInfo(IntPtr h, int type, out uint mhz);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetMaxClockInfo(IntPtr h, int type, out uint mhz);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetEncoderUtilization(IntPtr h, out uint percent, out uint samplingPeriodMs);
    [DllImport(Dll)] public static extern NvmlReturn nvmlDeviceGetDecoderUtilization(IntPtr h, out uint percent, out uint samplingPeriodMs);

    public const int TEMPERATURE_GPU = 0;
    public const int CLOCK_GRAPHICS = 0;
    public const int CLOCK_SM = 1;
    public const int CLOCK_MEM = 2;
    public const int CLOCK_VIDEO = 3;
}
