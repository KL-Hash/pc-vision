using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GpuModelSpike;

namespace GpuModelSpike;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOpt = new() { WriteIndented = true };

    public static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "snapshot";
        var jsonOut = Arg(args, "--json");
        var seconds = int.TryParse(Arg(args, "--seconds"), out var s) ? s : 60;
        var noDxgi = args.Contains("--no-dxgi");
        switch (mode)
        {
            case "snapshot": return Snapshot(jsonOut, noDxgi);
            case "perf": return Perf(seconds, jsonOut, noDxgi);
            case "tests": return Tests(jsonOut);
            default: Console.WriteLine("模式: snapshot | perf | tests  [--json 文件] [--seconds N] [--no-dxgi]"); return 1;
        }
    }

    private static string? Arg(string[] a, string n) { var i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
    private static void Dump(string? path, object data) { if (path == null) return; Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!); File.WriteAllText(path, JsonSerializer.Serialize(data, JsonOpt)); Console.WriteLine("JSON 已写入 " + path); }

    private static string[] PdhLuids()
    {
        try { using var e = new RealEngineCounterSource(); return e.ReadUtilization().Keys.ToArray(); } catch { return Array.Empty<string>(); }
    }

    private static RealNvmlTelemetrySource RealNvml() => RealNvmlTelemetrySource.Open(0, Arg(Environment.GetCommandLineArgs(), "--dll"));

    // ------------------------------------------------------------------ snapshot：真实数据源，单次统一快照
    private static int Snapshot(string? jsonOut, bool noDxgi)
    {
        using var nvml = RealNvml(); using var engine = new RealEngineCounterSource();
        using var agg = new Aggregator(!noDxgi, new INvmlTelemetrySource[] { nvml }, engine, null, PdhLuids());
        Print(agg.Build(), agg);
        Dump(jsonOut, new { sampledAt = DateTimeOffset.Now, identityNotes = agg.Map.Notes, excluded = agg.Excluded, gpus = agg.Build() });
        return 0;
    }

    private static void Print(List<GpuSnapshot> list, Aggregator agg)
    {
        Console.WriteLine($"身份映射：DXGI={(agg.Map.DxgiOk ? "成功" : "失败/降级")}  快车道单次 NVML 读取 {agg.LastFastMs:F2} ms");
        foreach (var n in agg.Map.Notes) Console.WriteLine("  · " + n);
        foreach (var x in agg.Excluded) Console.WriteLine("  ✗ 已排除：" + x);
        foreach (var g in list)
        {
            Console.WriteLine($"GPU [{g.Vendor}/{g.Kind}] {g.Name}  id={g.Id}  身份来源={g.IdentitySource}  状态={g.State}" + (g.StateReason != null ? $"（{g.StateReason}）" : ""));
            foreach (var m in g.Metrics)
            {
                var v = m.Value.Value is double d ? (m.Value.Unit == "B" ? (d / 1048576).ToString("N0") + " MiB" : d.ToString("0.##") + " " + m.Value.Unit) : "-";
                var age = m.Value.AgeMs is double a ? $"  age {a:F0} ms" : "";
                Console.WriteLine($"    {m.Key,-30} {m.Value.Status,-13} {v,-14} src={m.Value.Source,-5}{age}{(m.Value.Note != null ? "  // " + m.Value.Note : "")}");
            }
        }
    }

    // ------------------------------------------------------------------ perf：真实数据源，1 Hz 循环
    private static int Perf(int seconds, string? jsonOut, bool noDxgi)
    {
        var p = Process.GetCurrentProcess(); p.Refresh(); var cpuInit = p.TotalProcessorTime.TotalSeconds; var initSw = Stopwatch.StartNew();
        using var nvml = RealNvml(); using var engine = new RealEngineCounterSource();
        using var agg = new Aggregator(!noDxgi, new INvmlTelemetrySource[] { nvml }, engine, null, PdhLuids());
        initSw.Stop(); Thread.Sleep(500); p.Refresh(); // 初始化完成后开始统计稳态
        var cpu0 = p.TotalProcessorTime.TotalSeconds; var ws0 = p.WorkingSet64 / 1048576.0; var initCpuPct = (cpu0 - cpuInit) / initSw.Elapsed.TotalSeconds * 100;
        var fast = new List<double>(); var states = new Dictionary<string, Dictionary<string, int>>(); var stateChanges = new List<string>();
        string? lastState = null;
        var wall = Stopwatch.StartNew(); var next = Stopwatch.GetTimestamp();
        var ticks = 0;
        while (ticks < seconds)
        {
            next += Stopwatch.Frequency; var wait = next - Stopwatch.GetTimestamp(); if (wait > 0) Thread.Sleep(TimeSpan.FromTicks(wait));
            var sw = Stopwatch.StartNew(); var list = agg.Build(); sw.Stop(); fast.Add(sw.Elapsed.TotalMilliseconds); ticks++;
            foreach (var g in list)
            {
                if (!states.TryGetValue(g.Name, out var d)) states[g.Name] = d = new();
                d[g.State] = d.GetValueOrDefault(g.State) + 1;
                if (g.Vendor == "nvidia" && g.State != lastState) { stateChanges.Add($"{DateTime.Now:HH:mm:ss} {g.State}" + (g.StateReason != null ? " — " + g.StateReason : "")); lastState = g.State; }
            }
        }
        wall.Stop(); p.Refresh();
        var cpuPct = (p.TotalProcessorTime.TotalSeconds - cpu0) / wall.Elapsed.TotalSeconds * 100;
        Console.WriteLine($"== 性能（{seconds} s，1 Hz，{ticks} 次）==");
        Console.WriteLine($"初始化（NVML + DXGI + PDH 预热）耗时 {initSw.Elapsed.TotalMilliseconds:F0} ms，期间 CPU 单核口径 {initCpuPct:F1}%（一次性，不计入稳态）");
        Console.WriteLine($"快车道 Build() 耗时：均值 {fast.Average():F2} ms  最大 {fast.Max():F2} ms（含 PDH 采集 + NVML 快字段）");
        Console.WriteLine($"进程开销：CPU 单核口径 {cpuPct:F3}%（总算力 {cpuPct / Environment.ProcessorCount:F3}%）  工作集 {ws0:F1} → {p.WorkingSet64 / 1048576.0:F1} MB  线程 {p.Threads.Count}");
        foreach (var kv in states) Console.WriteLine($"状态分布 {kv.Key}: " + string.Join(", ", kv.Value.Select(e => e.Key + "×" + e.Value)));
        Console.WriteLine("MX250 状态变化: " + (stateChanges.Count == 0 ? "无" : string.Join(" | ", stateChanges.Take(12))));
        var slowCopy = new List<string>(); lock (agg.SlowLaneLog) slowCopy.AddRange(agg.SlowLaneLog);
        Console.WriteLine("慢车道记录（前 5 条）: " + (slowCopy.Count == 0 ? "无" : string.Join(" | ", slowCopy.Take(5))));
        var final = agg.Build();
        Dump(jsonOut, new { seconds, ticks, init = new { ms = initSw.Elapsed.TotalMilliseconds, cpuSingleCorePercent = initCpuPct }, fastMs = new { avg = fast.Average(), max = fast.Max() }, process = new { cpuSingleCorePercent = cpuPct, workingSetStartMb = ws0, workingSetEndMb = p.WorkingSet64 / 1048576.0, threads = p.Threads.Count }, stateDistribution = states, nvidiaStateChanges = stateChanges, slowLane = slowCopy, identityNotes = agg.Map.Notes, excluded = agg.Excluded, gpus = final });
        return 0;
    }

    // ------------------------------------------------------------------ tests：可重复的状态机/异常恢复测试（假数据源 + 真实 DXGI 枚举）
    private sealed class T { public string Name = ""; public string? Expected; public string? Actual; public bool Pass; public string? Detail; }

    private static int Tests(string? jsonOut)
    {
        var results = new List<T>();
        void Check(string name, string expected, string actual, bool pass, string? detail = null) { results.Add(new T { Name = name, Expected = expected, Actual = actual, Pass = pass, Detail = detail }); Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] {name}  期望={expected}  实际={actual}" + (detail != null ? "  " + detail : "")); }

        // 真实 DXGI 适配器（只用于取得 LUID 和名称；计数器用假数据，避免依赖当前 GPU 活动）
        var (adapters, dxgiErr) = NvmlSpike.DxgiProbe.Enumerate();
        var mx = adapters.FirstOrDefault(a => a.VendorId == 0x10DE); var uh = adapters.FirstOrDefault(a => a.VendorId == 0x8086); var brr = adapters.FirstOrDefault(a => a.VendorId == 0x1414);
        Check("DXGI 枚举可用", "成功", dxgiErr ?? "成功", dxgiErr == null);
        if (mx == null || uh == null) { Console.WriteLine("未找到 MX250/UHD 620，测试中止"); Dump(jsonOut, results); return 2; }

        var fakeEngine = new FakeEngineCounterSource
        {
            Utilization = new() { [uh.Luid] = new EngineGroup(7.5, 120, new List<string> { "3D", "VideoDecode" }), [mx.Luid] = new EngineGroup(0, 8, new List<string> { "3D" }) },
            Memory = new() { [uh.Luid] = new AdapterMemory(600 * 1048576, 0), [mx.Luid] = new AdapterMemory(0.2 * 1048576, 0) }
        };
        var opt = new AggregatorOptions { SlowInterval = TimeSpan.FromMilliseconds(50), StaleAfter = TimeSpan.FromSeconds(5), FailThreshold = 3 };

        // T1 身份映射
        GpuSnapshot mxS, uhS; List<string> excluded;
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { new FakeNvmlSource("NVIDIA GeForce MX250 (fake)", 0x1D5210DE, FakeNvmlSource.Active()) }, fakeEngine, opt))
        {
            var list = agg.Build(); mxS = list.First(g => g.Vendor == "nvidia"); uhS = list.First(g => g.Vendor == "intel"); excluded = agg.Excluded;
            Check("物理 GPU 数量", "2", list.Count.ToString(), list.Count == 2);
            Check("MX250 身份来源", "dxgi+nvml", mxS.IdentitySource, mxS.IdentitySource == "dxgi+nvml");
            Check("MX250 名称来自 DXGI", mx.Description, mxS.Name, mxS.Name == mx.Description);
            Check("UHD 620 身份来源", "dxgi", uhS.IdentitySource, uhS.IdentitySource == "dxgi");
            Check("UHD 620 类型", "integrated", uhS.Kind, uhS.Kind == "integrated");
            Check("Basic Render Driver 已排除", brr != null ? "1 个" : "n/a", excluded.Count.ToString(), brr == null || (excluded.Count == 1 && excluded[0].Contains("Basic Render Driver")));
            Check("MX250 专用显存(NVML)与共享显存(PDH)分列不合并", "两个独立键", string.Join(",", mxS.Metrics.Keys.Where(k => k.StartsWith("memory."))), mxS.Metrics.ContainsKey("memory.dedicated.used") && mxS.Metrics.ContainsKey("memory.shared.usage") && !mxS.Metrics.ContainsKey("memory.total"));
            Check("Dedicated Usage(PDH) 标记不可用", "not_supported", mxS.Metrics["memory.dedicated.windows"].Status, mxS.Metrics["memory.dedicated.windows"].Status == "not_supported");
            Check("UHD 620 共享显存来源", "pdh", uhS.Metrics["memory.shared.usage"].Source, uhS.Metrics["memory.shared.usage"].Source == "pdh" && uhS.Metrics["memory.shared.usage"].Value == 600 * 1048576);
            Check("UHD 620 利用率来自 Windows 引擎计数器", "pdh/7.5", uhS.Metrics["utilization.engine.windows"].Source + "/" + uhS.Metrics["utilization.engine.windows"].Value, uhS.Metrics["utilization.engine.windows"].Value == 7.5 && uhS.Metrics["utilization.gpu"].Status == "not_supported");
            Check("功耗标记不支持", "not_supported", mxS.Metrics.TryGetValue("power.draw", out var pd) ? pd.Status : "missing (" + mxS.State + ": " + string.Join(",", mxS.Metrics.Keys) + ")", mxS.Metrics.TryGetValue("power.draw", out var pd2) && pd2.Status == "not_supported");
        }

        // T2 休眠→唤醒 状态转换
        var script = new[] { FakeNvmlSource.Active(12), FakeNvmlSource.Sleeping(), FakeNvmlSource.Sleeping(), FakeNvmlSource.Active(3) };
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { new FakeNvmlSource("MX250", 0x1D5210DE, script) }, fakeEngine, opt))
        {
            var s = Enumerable.Range(0, 4).Select(_ => agg.Build().First(g => g.Vendor == "nvidia")).ToList();
            Check("状态序列 active→sleeping→sleeping→active", "active,sleeping,sleeping,active", string.Join(",", s.Select(x => x.State)), s[0].State == "active" && s[1].State == "sleeping" && s[2].State == "sleeping" && s[3].State == "active");
            Check("休眠时 utilization.gpu = sleeping 且无数值", "sleeping/null", s[1].Metrics["utilization.gpu"].Status + "/" + (s[1].Metrics["utilization.gpu"].Value?.ToString() ?? "null"), s[1].Metrics["utilization.gpu"].Status == "sleeping" && s[1].Metrics["utilization.gpu"].Value == null);
            Check("休眠时显存/温度仍有效", "valid,valid", s[1].Metrics["memory.dedicated.used"].Status + "," + s[1].Metrics["temperature.gpu"].Status, s[1].Metrics["memory.dedicated.used"].Status == "valid" && s[1].Metrics["temperature.gpu"].Status == "valid");
            Check("休眠时 Windows 引擎利用率独立保留", "valid/pdh", s[1].Metrics["utilization.engine.windows"].Status + "/" + s[1].Metrics["utilization.engine.windows"].Source, s[1].Metrics["utilization.engine.windows"].Status == "valid");
            Check("唤醒后利用率恢复为数值", "valid/3", s[3].Metrics["utilization.gpu"].Status + "/" + s[3].Metrics["utilization.gpu"].Value, s[3].Metrics["utilization.gpu"].Status == "valid" && s[3].Metrics["utilization.gpu"].Value == 3);
        }

        // T3 连续失败阈值与恢复
        var failScript = new[] { FakeNvmlSource.Failed(), FakeNvmlSource.Failed(), FakeNvmlSource.Failed(), FakeNvmlSource.Active(1) };
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { new FakeNvmlSource("MX250", 0x1D5210DE, failScript) }, fakeEngine, opt))
        {
            var lists = Enumerable.Range(0, 4).Select(_ => agg.Build()).ToList(); var s = lists.Select(l => l.First(g => g.Vendor == "nvidia")).ToList();
            Check("连续失败 3 次后进入 unknown", "active,active,unknown,active", string.Join(",", s.Select(x => x.State)), s[2].State == "unknown" && s[3].State == "active");
            Check("失败期间指标为 read_failed 且无数值", "read_failed/null", s[0].Metrics["utilization.gpu"].Status + "/" + (s[0].Metrics["utilization.gpu"].Value?.ToString() ?? "null"), s[0].Metrics["utilization.gpu"].Status == "read_failed" && s[0].Metrics["utilization.gpu"].Value == null);
            Check("失败不影响 UHD 620", "active", lists[2].First(g => g.Vendor == "intel").State, lists[2].First(g => g.Vendor == "intel").State == "active");
        }

        // T4 NVML 调用抛异常
        var thrower = new FakeNvmlSource("MX250", 0x1D5210DE, FakeNvmlSource.Active()) { ThrowOnRead = true };
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { thrower }, fakeEngine, opt))
        {
            var s1 = agg.Build().First(g => g.Vendor == "nvidia"); agg.Build(); var s3 = agg.Build().First(g => g.Vendor == "nvidia");
            Check("NVML 异常被捕获", "read_failed", s1.Metrics["temperature.gpu"].Status, s1.Metrics["temperature.gpu"].Status == "read_failed");
            Check("异常累计后 unknown", "unknown", s3.State, s3.State == "unknown");
            thrower.ThrowOnRead = false; var s4 = agg.Build().First(g => g.Vendor == "nvidia");
            Check("异常后恢复正常", "active", s4.State, s4.State == "active");
        }

        // T5 驱动不可用（真实：加载不存在的 DLL）
        using (var realBad = RealNvmlTelemetrySource.Open(0, Path.Combine(Path.GetTempPath(), "no-such-nvml.dll")))
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { realBad }, fakeEngine, opt))
        {
            var list = agg.Build(); var m = list.First(g => g.Vendor == "nvidia"); var u = list.First(g => g.Vendor == "intel");
            Check("驱动不可用：MX250 状态", "unavailable", m.State, m.State == "unavailable" && (m.StateReason ?? "").Contains("LoadLibrary"));
            Check("驱动不可用：NVML 指标 unavailable 且无数值", "unavailable/null", m.Metrics["memory.dedicated.used"].Status + "/" + (m.Metrics["memory.dedicated.used"].Value?.ToString() ?? "null"), m.Metrics["memory.dedicated.used"].Status == "unavailable" && m.Metrics["memory.dedicated.used"].Value == null);
            Check("驱动不可用：Windows 计数器仍可用", "valid", m.Metrics["utilization.engine.windows"].Status, m.Metrics["utilization.engine.windows"].Status == "valid");
            Check("驱动不可用：UHD 620 不受影响", "active", u.State, u.State == "active");
        }

        // T6 DXGI 失败降级
        using (var agg = new Aggregator(false, new INvmlTelemetrySource[] { new FakeNvmlSource("NVIDIA GeForce MX250", 0x1D5210DE, FakeNvmlSource.Active()) }, fakeEngine, opt, fakeEngine.Utilization.Keys))
        {
            var list = agg.Build();
            Check("DXGI 降级：产生 GPU 条目", "≥1", list.Count.ToString(), list.Count >= 1);
            Check("DXGI 降级：归属标记为未知", "pdh-luid-only 或 nvml-only", string.Join(",", list.Select(g => g.IdentitySource).Distinct()), list.All(g => g.IdentitySource is "pdh-luid-only" or "nvml-only"));
            Check("DXGI 降级：名称不冒充真实型号", "(未知适配器…)/NVML 名", string.Join(" | ", list.Select(g => g.Name)), list.All(g => g.Name.StartsWith("(未知适配器") || g.IdentitySource == "nvml-only"));
            Check("DXGI 降级：NVML 指标仍有效", "valid", list.First(g => g.Vendor == "nvidia").Metrics["memory.dedicated.used"].Status, list.First(g => g.Vendor == "nvidia").Metrics["memory.dedicated.used"].Status == "valid");
            Check("DXGI 降级：记录降级说明", "有", agg.Map.Notes.Count.ToString(), agg.Map.Notes.Any(n => n.Contains("降级")));
        }

        // T7 PDH 异常恢复
        var flaky = new FakeEngineCounterSource { Utilization = fakeEngine.Utilization, Memory = fakeEngine.Memory, ThrowTimes = 1 };
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { new FakeNvmlSource("MX250", 0x1D5210DE, FakeNvmlSource.Active()) }, flaky, opt))
        {
            var a = agg.Build().First(g => g.Vendor == "intel"); var b = agg.Build().First(g => g.Vendor == "intel");
            Check("PDH 异常：本次标为异常", "unknown", a.Metrics["utilization.engine.windows"].Status, a.Metrics["utilization.engine.windows"].Status == "unknown");
            Check("PDH 异常：下一 tick 恢复", "valid", b.Metrics["utilization.engine.windows"].Status, b.Metrics["utilization.engine.windows"].Status == "valid");
            Check("PDH 异常：UHD 620 状态随之恢复", "unknown→active", a.State + "→" + b.State, a.State == "unknown" && b.State == "active");
        }

        // T8 慢车道：低频、有效→过期
        var slowFake = new FakeNvmlSource("MX250", 0x1D5210DE, FakeNvmlSource.Active()) { Slow = new SlowReading(R.Success, 936, 3003, 835, R.Success, 0), SlowReadsLeft = 1 }; // 只成功采样一次，之后模拟慢车道读取失败 → 验证过期标记
        var slowOpt = new AggregatorOptions { SlowInterval = TimeSpan.FromMilliseconds(50), StaleAfter = TimeSpan.FromMilliseconds(150), FailThreshold = 3 };
        using (var agg = new Aggregator(true, new INvmlTelemetrySource[] { slowFake }, fakeEngine, slowOpt))
        {
        using (var aggNoSlow = new Aggregator(true, new INvmlTelemetrySource[] { new FakeNvmlSource("MX250", 0x1D5210DE, FakeNvmlSource.Active()) }, fakeEngine, new AggregatorOptions { SlowInterval = TimeSpan.FromSeconds(10) }))
        {
            var early = aggNoSlow.Build().First(g => g.Vendor == "nvidia");
            var earlyStatus = early.Metrics.TryGetValue("clocks.graphics", out var e0) ? e0.Status : "missing";
            Check("慢车道：首 tick 前为 unknown", "unknown", earlyStatus, earlyStatus == "unknown");
        }
        GpuSnapshot fresh; var tries = 0;
            do { Thread.Sleep(60); fresh = agg.Build().First(g => g.Vendor == "nvidia"); tries++; } while (fresh.Metrics["clocks.graphics"].Status != "valid" && tries < 20);
            Thread.Sleep(400); var stale = agg.Build().First(g => g.Vendor == "nvidia");
            Check("慢车道：后台采样后为 valid", "valid", fresh.Metrics["clocks.graphics"].Status, fresh.Metrics["clocks.graphics"].Status == "valid" && fresh.Metrics["clocks.graphics"].Value == 936);
            Check("慢车道：采样停止超过时限后为 stale（保留旧值并标注）", "stale/936", stale.Metrics["clocks.graphics"].Status + "/" + stale.Metrics["clocks.graphics"].Value + " age=" + (stale.Metrics["clocks.graphics"].AgeMs ?? -1), stale.Metrics["clocks.graphics"].Status == "stale" && stale.Metrics["clocks.graphics"].Value == 936);
            Check("慢车道运行于独立任务", "running", agg.SlowLaneRunning.ToString(), agg.SlowLaneRunning);
        }

        var passed = results.Count(r => r.Pass);
        Console.WriteLine($"\n测试结果：{passed}/{results.Count} 通过");
        Dump(jsonOut, new { testedAt = DateTimeOffset.Now, passed, total = results.Count, dxgiAdapters = adapters, results, modelSample = SampleModel(fakeEngine) });
        return passed == results.Count ? 0 : 1;
    }

    private static object SampleModel(FakeEngineCounterSource engine)
    {
        using var agg = new Aggregator(true, new INvmlTelemetrySource[] { new FakeNvmlSource("NVIDIA GeForce MX250", 0x1D5210DE, FakeNvmlSource.Sleeping()) { Slow = new SlowReading(R.Success, 936, 3003, 835, R.Success, 0) } }, engine, new AggregatorOptions { SlowInterval = TimeSpan.FromMilliseconds(50) });
        Thread.Sleep(120); return agg.Build();
    }
}
