using System.Text.RegularExpressions;
using PCVision.Api;

namespace GpuModelSpike;

// ====================================================================== 统一数据模型
/// <summary>单个指标的可追溯状态。任何数值都必须同时带 status / source / sampledAt。</summary>
public sealed class MetricValue
{
    public string Status { get; init; } = "unknown";   // valid | sleeping | unknown | not_supported | read_failed | stale | unavailable
    public double? Value { get; init; }
    public string Unit { get; init; } = "";
    public string Source { get; init; } = "";          // nvml | pdh | dxgi
    public DateTimeOffset? SampledAt { get; init; }
    public double? AgeMs { get; init; }
    public string? Note { get; init; }
}

public sealed class GpuSnapshot
{
    public string Id { get; init; } = "";              // DXGI LUID，或降级时的 NVML PCI 标识
    public string Name { get; init; } = "";
    public string Vendor { get; init; } = "";          // nvidia | intel | microsoft | unknown
    public string Kind { get; init; } = "";            // discrete | integrated | virtual
    public string IdentitySource { get; init; } = "";  // dxgi+nvml | dxgi | pdh-luid-only | nvml-only
    public string State { get; init; } = "unknown";    // active | sleeping | unknown | unavailable | counters-only
    public string? StateReason { get; init; }
    public Dictionary<string, MetricValue> Metrics { get; init; } = new();
    public DateTimeOffset SnapshotAt { get; init; }
}

// ====================================================================== 数据源抽象
public readonly record struct R(bool Ok, string Code)
{
    public static R Success => new(true, "SUCCESS");
    public static R Err(string code) => new(false, code);
    public override string ToString() => Code;
}

public sealed record FastReading(R Util, double? GpuUtil, double? MemUtil, R Mem, double? MemUsed, double? MemTotal, double? MemFree, R Temp, double? TempC);
public sealed record SlowReading(R GraphicsClock, double? GraphicsMHz, double? MemMHz, double? VideoMHz, R PstateRc, double? Pstate);

/// <summary>NVML 设备遥测源。真实实现包装 nvml.dll；测试用假实现按脚本返回。</summary>
public interface INvmlTelemetrySource : IDisposable
{
    string Name { get; }
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    uint PciDeviceId { get; }            // 高 16 位为 PCI device id，用于与 DXGI 适配器匹配
    FastReading ReadFast();
    SlowReading ReadSlow();
}

public sealed record EngineGroup(double UtilSum, int Instances, IReadOnlyList<string> EngineTypes);
public sealed record AdapterMemory(double? SharedBytes, double? DedicatedBytes);

/// <summary>Windows GPU 性能计数器源（按 LUID 分组）。真实实现包装 PDH；测试用假实现可按需抛异常。</summary>
public interface IEngineCounterSource : IDisposable
{
    Dictionary<string, EngineGroup> ReadUtilization();
    Dictionary<string, AdapterMemory> ReadMemory();
}

// ====================================================================== 真实实现
public sealed class RealNvmlTelemetrySource : INvmlTelemetrySource
{
    private IntPtr _module; private IntPtr _handle; private uint _deviceId;
    public string Name { get; private set; } = "(nvml)";
    public bool IsAvailable { get; private set; }
    public string? UnavailableReason { get; private set; }
    public uint PciDeviceId => _deviceId;

    public static RealNvmlTelemetrySource Open(uint index = 0, string? dll = null)
    {
        var s = new RealNvmlTelemetrySource();
        var path = dll ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvml.dll");
        var (ok, err, h) = NvmlSpike.Nvml.LoadFrom(path);
        s._module = h;
        if (!ok) { s.UnavailableReason = $"LoadLibrary 失败 win32={err}"; return s; }
        var rc = NvmlSpike.Nvml.nvmlInit_v2();
        if (rc != NvmlSpike.NvmlReturn.SUCCESS) { s.UnavailableReason = $"nvmlInit_v2 → {rc}"; return s; }
        var rcH = NvmlSpike.Nvml.nvmlDeviceGetHandleByIndex(index, out s._handle);
        if (rcH != NvmlSpike.NvmlReturn.SUCCESS) { s.UnavailableReason = $"nvmlDeviceGetHandleByIndex → {rcH}"; return s; }
        var name = new System.Text.StringBuilder(96); NvmlSpike.Nvml.nvmlDeviceGetName(s._handle, name, 96); s.Name = name.ToString();
        NvmlSpike.Nvml.nvmlDeviceGetPciInfo(s._handle, out var pci); s._deviceId = pci.PciDeviceId;
        s.IsAvailable = true;
        return s;
    }

    public FastReading ReadFast()
    {
        var u = NvmlSpike.Nvml.nvmlDeviceGetUtilizationRates(_handle, out var util);
        var m = NvmlSpike.Nvml.nvmlDeviceGetMemoryInfo(_handle, out var mem);
        var t = NvmlSpike.Nvml.nvmlDeviceGetTemperature(_handle, NvmlSpike.Nvml.TEMPERATURE_GPU, out var temp);
        return new FastReading(Conv(u), u == 0 ? util.Gpu : null, u == 0 ? util.Memory : null, Conv(m),
            m == 0 ? mem.Used : null, m == 0 ? mem.Total : null, m == 0 ? mem.Free : null, Conv(t), t == 0 ? temp : null);
    }

    public SlowReading ReadSlow()
    {
        var g = NvmlSpike.Nvml.nvmlDeviceGetClockInfo(_handle, NvmlSpike.Nvml.CLOCK_GRAPHICS, out var cg);
        var mm = NvmlSpike.Nvml.nvmlDeviceGetClockInfo(_handle, NvmlSpike.Nvml.CLOCK_MEM, out var cm);
        var v = NvmlSpike.Nvml.nvmlDeviceGetClockInfo(_handle, NvmlSpike.Nvml.CLOCK_VIDEO, out var cv);
        var p = NvmlSpike.Nvml.nvmlDeviceGetPerformanceState(_handle, out var ps);
        return new SlowReading(Conv(g), g == 0 ? cg : null, mm == 0 ? cm : null, v == 0 ? cv : null, Conv(p), p == 0 ? ps : null);
    }

    private static R Conv(NvmlSpike.NvmlReturn rc) => rc == NvmlSpike.NvmlReturn.SUCCESS ? R.Success : R.Err(rc.ToString());

    public void Dispose()
    {
        if (IsAvailable) NvmlSpike.Nvml.nvmlShutdown();
        NvmlSpike.Nvml.Unload(_module);
    }
}

public sealed class RealEngineCounterSource : IEngineCounterSource
{
    private const string UtilPath = @"\GPU Engine(*)\Utilization Percentage";
    private const string SharedPath = @"\GPU Adapter Memory(*)\Shared Usage";
    private const string DedicatedPath = @"\GPU Adapter Memory(*)\Dedicated Usage";
    private readonly PdhQuery _query = new(new[] { UtilPath, SharedPath, DedicatedPath });
    public RealEngineCounterSource() { _query.Collect(); Thread.Sleep(250); _query.Collect(); } // 速率计数器需要两次采样才有效：预热
    private Dictionary<string, (string Instance, double Value, bool Valid)[]>? _tick; private long _tickAt;
    // 每个 tick 只 Collect 一次，利用率与显存共用同一份数据（GPU Engine 实例近 300 个，重复 Collect 是主要 CPU 开销）
    private Dictionary<string, (string Instance, double Value, bool Valid)[]> Tick()
    {
        var now = Environment.TickCount64;
        if (_tick == null || now - _tickAt > 100) { _tick = _query.Collect(); _tickAt = now; }
        return _tick;
    }
    private static readonly Regex Luid = new(@"luid_(0x[0-9A-Fa-f]{8})_(0x[0-9A-Fa-f]{8})", RegexOptions.Compiled);
    private static readonly Regex EngType = new(@"engtype_([^_]+)$", RegexOptions.Compiled);

    public Dictionary<string, EngineGroup> ReadUtilization()
    {
        var d = Tick();
        var result = new Dictionary<string, EngineGroup>();
        if (!d.TryGetValue(UtilPath, out var arr)) return result;
        var acc = new Dictionary<string, (double sum, int n, SortedSet<string> types)>();
        foreach (var e in arr)
        {
            var m = Luid.Match(e.Instance); if (!m.Success) continue;
            var key = $"luid_0x{m.Groups[1].Value[2..].ToUpper()}_0x{m.Groups[2].Value[2..].ToUpper()}"; // 与 DXGI 的 luid_0x????????_0x???????? 格式严格一致
            if (!acc.TryGetValue(key, out var a)) a = (0, 0, new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
            if (e.Valid) { a.sum += e.Value; a.n++; var t = EngType.Match(e.Instance); if (t.Success) a.types.Add(t.Groups[1].Value); }
            acc[key] = a;
        }
        foreach (var kv in acc) result[kv.Key] = new EngineGroup(kv.Value.sum, kv.Value.n, kv.Value.types.ToList());
        return result;
    }

    public Dictionary<string, AdapterMemory> ReadMemory()
    {
        var d = Tick();
        var result = new Dictionary<string, AdapterMemory>();
        foreach (var (path, isShared) in new[] { (SharedPath, true), (DedicatedPath, false) })
        {
            if (!d.TryGetValue(path, out var arr)) continue;
            foreach (var e in arr)
            {
                var m = Luid.Match(e.Instance); if (!m.Success) continue;
                var key = $"luid_0x{m.Groups[1].Value[2..].ToUpper()}_0x{m.Groups[2].Value[2..].ToUpper()}"; // 与 DXGI 的 luid_0x????????_0x???????? 格式严格一致
                var cur = result.TryGetValue(key, out var c) ? c : new AdapterMemory(null, null);
                if (e.Valid) cur = isShared ? cur with { SharedBytes = e.Value } : cur with { DedicatedBytes = e.Value };
                result[key] = cur;
            }
        }
        return result;
    }

    public void Dispose() => _query.Dispose();
}

// ====================================================================== 测试用假实现
/// <summary>按脚本返回的 NVML 假源。script 为每个 tick 的 FastReading；循环使用。</summary>
public sealed class FakeNvmlSource : INvmlTelemetrySource
{
    private readonly FastReading[] _script; private int _i;
    public string Name { get; }
    public bool IsAvailable { get; set; } = true;
    public string? UnavailableReason { get; set; }
    public uint PciDeviceId { get; }
    public SlowReading Slow { get; set; }
    public bool ThrowOnRead { get; set; }
    public int SlowReadsLeft { get; set; } = int.MaxValue;
    public FakeNvmlSource(string name, uint pciDeviceId, params FastReading[] script) { Name = name; PciDeviceId = pciDeviceId; _script = script; }
    public FastReading ReadFast() { if (ThrowOnRead) throw new InvalidOperationException("模拟 NVML 调用异常"); return _script[_i++ % _script.Length]; }
    public SlowReading ReadSlow() { if (SlowReadsLeft-- <= 0) throw new InvalidOperationException("模拟慢车道读取失败"); return Slow; }
    public void Dispose() { }
    public static FastReading Active(double util = 5) => new(R.Success, util, 3, R.Success, 200_000_000, 2_147_483_648, 1_947_483_648, R.Success, 55);
    public static FastReading Sleeping() => new(R.Err("UNKNOWN"), null, null, R.Success, 200_000_000, 2_147_483_648, 1_947_483_648, R.Success, 54);
    public static FastReading Failed() => new(R.Err("GPU_IS_LOST"), null, null, R.Err("GPU_IS_LOST"), null, null, null, R.Err("GPU_IS_LOST"), null);
}

public sealed class FakeEngineCounterSource : IEngineCounterSource
{
    public Dictionary<string, EngineGroup> Utilization { get; set; } = new();
    public Dictionary<string, AdapterMemory> Memory { get; set; } = new();
    public int ThrowTimes { get; set; }
    public Dictionary<string, EngineGroup> ReadUtilization() { if (ThrowTimes-- > 0) throw new InvalidOperationException("模拟 PDH 采集异常"); return Utilization; }
    public Dictionary<string, AdapterMemory> ReadMemory() => Memory;
    public void Dispose() { }
}
