using GpuModelSpike;

namespace GpuModelSpike;

public sealed record GpuIdentity(string Id, string Name, string Vendor, string Kind, bool IsPhysical, string? ExcludedReason, uint DeviceId);

/// <summary>
/// 设备身份映射：
///  1. DXGI 枚举为权威列表（LUID = 主键）；VendorId 决定 nvidia / intel / microsoft。
///  2. Microsoft Basic Render Driver（vendor 0x1414）标记为 virtual 且 IsPhysical=false，不出现在输出里。
///  3. NVML 源通过 PCI device id（NVML pciDeviceId 高 16 位 == DXGI DeviceId）关联到 DXGI 适配器。
///  4. DXGI 失败时降级：PDH 分组只带 LUID → identitySource = pdh-luid-only；NVML 设备单独列出 → nvml-only。
/// </summary>
public static class IdentityMapper
{
    public sealed record MappingResult(List<GpuIdentity> Gpus, List<string> Notes, bool DxgiOk, string? DxgiError);

    public static MappingResult Build(bool useDxgi, IReadOnlyList<INvmlTelemetrySource> nvmlSources, IEnumerable<string> pdhLuids)
    {
        var notes = new List<string>();
        var gpus = new List<GpuIdentity>();
        var dxgiOk = false; string? dxgiError = null;
        if (useDxgi)
        {
            var (adapters, err) = NvmlSpike.DxgiProbe.Enumerate();
            dxgiError = err; dxgiOk = err == null;
            if (!dxgiOk) notes.Add("DXGI 枚举失败，归属降级：" + err);
            foreach (var a in adapters)
            {
                var (vendor, kind, physical, reason) = a.VendorId switch
                {
                    0x10DE => ("nvidia", "discrete", true, (string?)null),
                    0x8086 => ("intel", "integrated", true, null),
                    0x1414 => ("microsoft", "virtual", false, "Basic Render Driver 是软件渲染器，不是物理 GPU"),
                    _ => ("unknown", "unknown", true, null),
                };
                gpus.Add(new GpuIdentity(a.Luid, a.Description, vendor, kind, physical, reason, a.DeviceId));
            }
            // NVML 匹配
            foreach (var s in nvmlSources)
            {
                var dev = (ushort)(s.PciDeviceId >> 16);
                var match = gpus.FirstOrDefault(g => g.Vendor == "nvidia" && g.DeviceId == dev);
                if (match != null) notes.Add($"NVML '{s.Name}' (device 0x{dev:X4}) ↔ DXGI '{match.Name}' via PCI device id");
                else notes.Add($"NVML '{s.Name}' 未能匹配到任何 DXGI 适配器（device 0x{dev:X4}）");
            }
        }
        else
        {
            notes.Add("DXGI 未启用（模拟降级）：仅按 PDH LUID 分组，归属未知");
            foreach (var l in pdhLuids) gpus.Add(new GpuIdentity(l, "(未知适配器 " + l + ")", "unknown", "unknown", true, null, 0));
            foreach (var s in nvmlSources) gpus.Add(new GpuIdentity("nvml:" + (s.PciDeviceId >> 16).ToString("X4"), s.Name, "nvidia", "discrete", true, null, (ushort)(s.PciDeviceId >> 16)));
        }
        return new MappingResult(gpus, notes, dxgiOk, dxgiError);
    }
}

public sealed class AggregatorOptions
{
    public TimeSpan SlowInterval = TimeSpan.FromSeconds(10);
    public TimeSpan StaleAfter = TimeSpan.FromSeconds(30);
    public int FailThreshold = 3;
}

/// <summary>
/// 统一聚合器：每 tick 调用 Build() 得到所有 GPU 的统一快照。
/// 快车道（每 tick）：NVML util/mem/temp + PDH 引擎/共享显存；慢车道（后台任务）：频率/pstate。
/// </summary>
public sealed class Aggregator : IDisposable
{
    private readonly IReadOnlyList<INvmlTelemetrySource> _nvml;
    private readonly IEngineCounterSource _engine;
    private readonly IdentityMapper.MappingResult _map;
    private readonly AggregatorOptions _opt;
    private readonly Dictionary<string, (SlowReading r, DateTimeOffset at)> _slow = new();
    private readonly Dictionary<string, int> _failStreak = new();
    private readonly Dictionary<string, string> _state = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _slowTask;
    public List<string> SlowLaneLog { get; } = new();
    public double LastFastMs { get; private set; }

    public Aggregator(bool useDxgi, IReadOnlyList<INvmlTelemetrySource> nvml, IEngineCounterSource engine, AggregatorOptions? opt = null, IEnumerable<string>? pdhLuids = null)
    {
        _nvml = nvml; _engine = engine; _opt = opt ?? new();
        _map = IdentityMapper.Build(useDxgi, nvml, pdhLuids ?? Array.Empty<string>());
        _slowTask = Task.Run(SlowLoop);
    }

    public IdentityMapper.MappingResult Map => _map;
    public bool SlowLaneRunning => !_slowTask.IsCompleted;

    private async Task SlowLoop()
    {
        // 慢车道：独立线程，低频；NVML 调用阻塞 200 ms 也不会影响快车道
        while (!_cts.IsCancellationRequested)
        {
            foreach (var s in _nvml)
            {
                if (!s.IsAvailable) continue;
                var key = NvmlKey(s);
                try { var sw = System.Diagnostics.Stopwatch.StartNew(); var r = s.ReadSlow(); sw.Stop(); lock (_slow) _slow[key] = (r, DateTimeOffset.Now); lock (SlowLaneLog) SlowLaneLog.Add($"{DateTime.Now:HH:mm:ss} {s.Name} ReadSlow {sw.Elapsed.TotalMilliseconds:F0} ms ({r.GraphicsClock}/{r.Pstate})"); }
                catch (Exception ex) { lock (SlowLaneLog) SlowLaneLog.Add($"{DateTime.Now:HH:mm:ss} {s.Name} ReadSlow 异常 {ex.GetType().Name}"); }
            }
            try { await Task.Delay(_opt.SlowInterval, _cts.Token); } catch (TaskCanceledException) { }
        }
    }

    private static string NvmlKey(INvmlTelemetrySource s) => "nvml:" + (s.PciDeviceId >> 16).ToString("X4");

    public List<GpuSnapshot> Build()
    {
        var now = DateTimeOffset.Now;
        var util = SafeUtil(); var mem = SafeMem();
        var snapshots = new List<GpuSnapshot>();
        var physical = _map.Gpus.Where(g => g.IsPhysical).ToList();
        if (physical.Count == 0) return snapshots;

        foreach (var g in physical)
        {
            var metrics = new Dictionary<string, MetricValue>();
            var source = MatchNvml(g);
            var idSource = _map.DxgiOk ? (source != null ? "dxgi+nvml" : "dxgi") : (_map.Notes.Any(n => n.Contains("DXGI 未启用")) && g.Id.StartsWith("nvml:") ? "nvml-only" : "pdh-luid-only");
            var state = "counters-only"; string? reason = null;

            // ---- NVML 部分（仅 discrete 且已匹配）
            if (source != null)
            {
                var key = NvmlKey(source);
                if (!source.IsAvailable)
                {
                    state = "unavailable"; reason = source.UnavailableReason;
                    foreach (var (n, u) in FastNames) metrics[n] = new MetricValue { Status = "unavailable", Unit = u, Source = "nvml", Note = reason };
                }
                else
                {
                    try
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew(); var f = source.ReadFast(); sw.Stop(); LastFastMs = sw.Elapsed.TotalMilliseconds;
                        // 状态机：util SUCCESS → active；util UNKNOWN 且 mem/temp 成功 → sleeping；其它错误 → read_failed，连续 ≥N 次 → unknown
                        if (f.Util.Ok) { state = "active"; _failStreak[key] = 0; }
                        else if (f.Util.Code == "UNKNOWN" && f.Mem.Ok && f.Temp.Ok) { state = "sleeping"; reason = "GPU 空闲休眠（NVML 利用率 UNKNOWN），显存/温度仍可读"; }
                        else { _failStreak[key] = _failStreak.GetValueOrDefault(key) + 1; state = _failStreak[key] >= _opt.FailThreshold ? "unknown" : "active"; reason = $"NVML 读取失败 {f.Util.Code}（连续 {_failStreak[key]} 次）"; }
                        metrics["utilization.gpu"] = f.Util.Ok ? V(f.GpuUtil, "%", "nvml", now) : f.Util.Code == "UNKNOWN" ? new MetricValue { Status = "sleeping", Unit = "%", Source = "nvml", SampledAt = now, Note = "休眠，无数据；不得视为 0%" } : new MetricValue { Status = "read_failed", Unit = "%", Source = "nvml", SampledAt = now, Note = f.Util.Code };
                        metrics["utilization.memory"] = f.Util.Ok ? V(f.MemUtil, "%", "nvml", now) : new MetricValue { Status = f.Util.Code == "UNKNOWN" ? "sleeping" : "read_failed", Unit = "%", Source = "nvml", SampledAt = now, Note = f.Util.Code };
                        metrics["memory.dedicated.used"] = f.Mem.Ok ? V(f.MemUsed, "B", "nvml", now) : Fail("B", f.Mem);
                        metrics["memory.dedicated.total"] = f.Mem.Ok ? V(f.MemTotal, "B", "nvml", now) : Fail("B", f.Mem);
                        metrics["memory.dedicated.free"] = f.Mem.Ok ? V(f.MemFree, "B", "nvml", now) : Fail("B", f.Mem);
                        metrics["temperature.gpu"] = f.Temp.Ok ? V(f.TempC, "°C", "nvml", now) : Fail("°C", f.Temp);
                        // 慢车道
                        (SlowReading r, DateTimeOffset at) slow; lock (_slow) slow = _slow.TryGetValue(key, out var sv) ? sv : default;
                        if (slow.r != null)
                        {
                            var age = Math.Max(0, (now - slow.at).TotalMilliseconds);
                            var st = age > _opt.StaleAfter.TotalMilliseconds ? "stale" : "valid";
                            metrics["clocks.graphics"] = slow.r.GraphicsClock.Ok ? new MetricValue { Status = st, Value = slow.r.GraphicsMHz, Unit = "MHz", Source = "nvml", SampledAt = slow.at, AgeMs = age, Note = "慢车道（低频）" } : Fail("MHz", slow.r.GraphicsClock);
                            metrics["clocks.memory"] = slow.r.GraphicsClock.Ok ? new MetricValue { Status = st, Value = slow.r.MemMHz, Unit = "MHz", Source = "nvml", SampledAt = slow.at, AgeMs = age } : Fail("MHz", slow.r.GraphicsClock);
                            metrics["pstate"] = slow.r.PstateRc.Ok ? new MetricValue { Status = st, Value = slow.r.Pstate, Unit = "P-state", Source = "nvml", SampledAt = slow.at, AgeMs = age } : Fail("", slow.r.PstateRc);
                        }
                        else metrics["clocks.graphics"] = new MetricValue { Status = "unknown", Unit = "MHz", Source = "nvml", Note = "慢车道尚未产生样本" };
                        // 明确不支持项（2B 已验证）
                        metrics["power.draw"] = new MetricValue { Status = "not_supported", Unit = "W", Source = "nvml", Note = "2B 验证：MX250 驱动返回 NOT_SUPPORTED" };
                        metrics["fan.speed"] = new MetricValue { Status = "not_supported", Unit = "%", Source = "nvml", Note = "2B 验证：NOT_SUPPORTED" };
                    }
                    catch (Exception ex)
                    {
                        _failStreak[key] = _failStreak.GetValueOrDefault(key) + 1;
                        state = _failStreak[key] >= _opt.FailThreshold ? "unknown" : "active"; reason = $"NVML 异常 {ex.GetType().Name}（连续 {_failStreak[key]} 次）";
                        foreach (var (n, u) in FastNames) metrics[n] = new MetricValue { Status = "read_failed", Unit = u, Source = "nvml", SampledAt = now, Note = ex.GetType().Name };
                    }
                }
            }
            else if (g.Vendor == "nvidia" && _nvml.Count > 0 && !_map.DxgiOk)
            {
                state = "unavailable"; reason = "DXGI 失败且 NVML 未匹配，归属未验证";
            }

            // ---- Windows 计数器部分（所有 GPU，按 LUID）
            if (util.TryGetValue(g.Id, out var eg))
                metrics["utilization.engine.windows"] = new MetricValue { Status = "valid", Value = Math.Round(eg.UtilSum, 2), Unit = "%", Source = "pdh", SampledAt = now, Note = $"Windows GPU 引擎计数器（{eg.Instances} 实例，{string.Join("/", eg.EngineTypes)}）；独立于 NVML 利用率，不合并" };
            else metrics["utilization.engine.windows"] = new MetricValue { Status = "unknown", Unit = "%", Source = "pdh", Note = _engineDown ? "PDH 采集异常" : "无该 LUID 的引擎实例" };
            if (mem.TryGetValue(g.Id, out var am) && am.SharedBytes is double sh)
                metrics["memory.shared.usage"] = new MetricValue { Status = "valid", Value = sh, Unit = "B", Source = "pdh", SampledAt = now, Note = g.Kind == "integrated" ? "集显共享内存（来自系统内存），不是专用显存" : "独显的共享内存占用；不得与 NVML 专用显存相加" };
            else metrics["memory.shared.usage"] = new MetricValue { Status = "unknown", Unit = "B", Source = "pdh" };
            metrics["memory.dedicated.windows"] = new MetricValue { Status = "not_supported", Unit = "B", Source = "pdh", Note = "2B 验证：当前驱动下 Dedicated Usage 恒为 0，不可用" };

            if (g.Kind == "integrated")
            {
                state = metrics["utilization.engine.windows"].Status == "valid" ? "active" : "unknown";
                metrics["utilization.gpu"] = new MetricValue { Status = "not_supported", Unit = "%", Source = "nvml", Note = "集显无 NVML；以 utilization.engine.windows 为准" };
                metrics["temperature.gpu"] = new MetricValue { Status = "not_supported", Unit = "°C", Note = "本机无 Intel 官方组件，Windows 计数器不提供温度" };
                metrics["memory.dedicated.total"] = new MetricValue { Status = "not_supported", Unit = "B", Note = "集显无专用显存概念（DXGI 报告的 128 MB 为预留量，不作为显存容量）" };
            }

            snapshots.Add(new GpuSnapshot { Id = g.Id, Name = g.Name, Vendor = g.Vendor, Kind = g.Kind, IdentitySource = idSource, State = state, StateReason = reason, Metrics = metrics, SnapshotAt = now });
        }
        return snapshots;
    }

    private bool _engineDown;
    private Dictionary<string, EngineGroup> SafeUtil() { try { var r = _engine.ReadUtilization(); _engineDown = false; return r; } catch { _engineDown = true; return new(); } }
    private Dictionary<string, AdapterMemory> SafeMem() { try { return _engine.ReadMemory(); } catch { return new(); } }

    private static readonly (string, string)[] FastNames = { ("utilization.gpu", "%"), ("utilization.memory", "%"), ("memory.dedicated.used", "B"), ("memory.dedicated.total", "B"), ("memory.dedicated.free", "B"), ("temperature.gpu", "°C") };
    private static MetricValue V(double? v, string u, string src, DateTimeOffset at) => new() { Status = v is null ? "unknown" : "valid", Value = v, Unit = u, Source = src, SampledAt = at, AgeMs = 0 };
    private static MetricValue Fail(string u, R rc) => new() { Status = rc.Code == "NOT_SUPPORTED" ? "not_supported" : "read_failed", Unit = u, Source = "nvml", Note = rc.Code };

    public List<string> Excluded => _map.Gpus.Where(g => !g.IsPhysical).Select(g => $"{g.Name} ({g.Id})：{g.ExcludedReason}").ToList();
    public INvmlTelemetrySource? MatchNvml(GpuIdentity g)
    {
        if (g.Vendor != "nvidia") return null;
        var byId = _nvml.FirstOrDefault(s => (s.PciDeviceId >> 16) == g.DeviceId && s.PciDeviceId != 0);
        if (byId != null) return byId;
        // NVML 初始化失败时拿不到 PCI id，无法按 id 核对；只有在"唯一 NVIDIA 适配器 + 唯一 NVML 源"时才按唯一性匹配，并保留说明
        var nvidiaAdapters = _map.Gpus.Count(x => x.Vendor == "nvidia" && x.IsPhysical);
        var unavailable = _nvml.Where(s => !s.IsAvailable).ToList();
        return nvidiaAdapters == 1 && unavailable.Count == 1 && _nvml.Count == 1 ? unavailable[0] : null;
    }

    public void Dispose() { _cts.Cancel(); try { _slowTask.Wait(2000); } catch { } foreach (var s in _nvml) s.Dispose(); _engine.Dispose(); }
}
