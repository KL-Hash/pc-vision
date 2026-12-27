using System.Runtime.InteropServices;

namespace PCVision.Api;

/// <summary>
/// 零依赖的 PDH（Windows 性能计数器）封装。
/// - 直接 P/Invoke 系统自带 pdh.dll，普通用户权限，不引入任何 NuGet 包
/// - 使用 PdhAddEnglishCounterW：英文计数器路径在任何语言的 Windows 上都可用
/// - 支持通配实例（如 \PhysicalDisk(*)\...），一次 Collect 返回全部实例
/// - 速率计数器需至少两次 Collect 才有有效值；每个值的 CStatus 会转为 Valid 标记，调用方不得把无效值当有效数据
/// </summary>
internal sealed class PdhQuery : IDisposable
{
    private IntPtr _query;
    private readonly List<Entry> _counters = new();

    private readonly record struct Entry(string Path, IntPtr Handle, bool Wildcard);

    public PdhQuery(IEnumerable<string> paths)
    {
        Check(PdhOpenQueryW(null, IntPtr.Zero, out _query), "PdhOpenQuery");
        try
        {
            foreach (var p in paths)
            {
                Check(PdhAddEnglishCounterW(_query, p, IntPtr.Zero, out var h), $"PdhAddEnglishCounter({p})");
                _counters.Add(new Entry(p, h, p.Contains("(*)")));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>采集一次。返回：计数器路径 → (实例名, 值, 是否有效)。</summary>
    public Dictionary<string, (string Instance, double Value, bool Valid)[]> Collect()
    {
        Check(PdhCollectQueryData(_query), "PdhCollectQueryData");
        var result = new Dictionary<string, (string, double, bool)[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _counters)
        {
            if (c.Wildcard) result[c.Path] = ReadArray(c.Handle);
            else { var (value, valid) = ReadSingle(c.Handle); result[c.Path] = new[] { ("", value, valid) }; }
        }
        return result;
    }

    private static (double Value, bool Valid) ReadSingle(IntPtr h)
    {
        if (PdhGetFormattedCounterValue(h, FmtDouble | FmtNoCap100, IntPtr.Zero, out PDH_FMT_COUNTERVALUE v) != 0)
            return (0, false);
        return (v.doubleValue, StatusValid(v.CStatus));
    }

    private static (string Instance, double Value, bool Valid)[] ReadArray(IntPtr h)
    {
        uint size = 0, count = 0;
        int rc = PdhGetFormattedCounterArrayW(h, FmtDouble | FmtNoCap100, ref size, ref count, IntPtr.Zero);
        if (rc != PdhMoreData && rc != 0) return Array.Empty<(string, double, bool)>();
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            rc = PdhGetFormattedCounterArrayW(h, FmtDouble | FmtNoCap100, ref size, ref count, buf);
            if (rc != 0) return Array.Empty<(string, double, bool)>();
            var items = new (string, double, bool)[count];
            int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(buf + i * itemSize);
                string name = item.szName == IntPtr.Zero ? "" : Marshal.PtrToStringUni(item.szName) ?? "";
                items[i] = (name, item.FmtValue.doubleValue, StatusValid(item.FmtValue.CStatus));
            }
            return items;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // PDH_CSTATUS_VALID_DATA = 0, PDH_CSTATUS_NEW_DATA = 1；高位为 1 表示无效（含 INVALID_DATA / NO_INSTANCE 等）
    private static bool StatusValid(uint s) => (s & 0x80000000) == 0;

    private static void Check(int rc, string what)
    {
        if (rc != 0) throw new InvalidOperationException($"{what} failed, PDH code 0x{rc:X8}");
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) { PdhCloseQuery(_query); _query = IntPtr.Zero; }
    }

    private const int PdhMoreData = unchecked((int)0x800007D2);
    private const uint FmtDouble = 0x00000200, FmtNoCap100 = 0x00008000;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE { public uint CStatus; public double doubleValue; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W { public IntPtr szName; public PDH_FMT_COUNTERVALUE FmtValue; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint dwFormat, IntPtr lpdwType, out PDH_FMT_COUNTERVALUE pValue);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);
    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(IntPtr query);
}
