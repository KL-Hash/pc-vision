using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PCVision.Api;

namespace NvmlSpike;

public record MetricResult(string Name, NvmlReturn Rc, double? Value, string Unit)
{
    public string Status => Rc switch
    {
        NvmlReturn.SUCCESS => Value is null ? "ok" : "supported",
        NvmlReturn.NOT_SUPPORTED => "not_supported",
        NvmlReturn.NO_DATA => "no_data",
        NvmlReturn.UNINITIALIZED => "not_initialized",
        _ => "error_" + Rc,
    };
}

/// <summary>
/// NVML / GPU 引擎计数器 Spike。独立进程，不与 PC Vision 主后端共享任何代码路径（仅链接只读的 PDH 封装源文件）。
/// 用法：
///   NvmlSpike info
///   NvmlSpike stability --seconds 600
///   NvmlSpike compare --samples 10
///   NvmlSpike gpuengine
///   任意模式可加 --dll &lt;完整路径&gt; 覆盖 DLL 路径（用于模拟驱动不可用），--json &lt;文件&gt; 输出 JSON
/// 退出码：0 成功；2 NVML 不可用/失败（程序本身未崩溃）；1 其它错误
/// </summary>
public static class Program
{
    private static string DefaultDll => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvml.dll");

    public static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "info";
        string? dll = ArgValue(args, "--dll") ?? DefaultDll;
        string? jsonOut = ArgValue(args, "--json");
        int seconds = int.TryParse(ArgValue(args, "--seconds"), out var s) ? s : 600;
        int samples = int.TryParse(ArgValue(args, "--samples"), out var n) ? n : 10;

        var result = mode switch
        {
            "info" => RunInfo(dll),
            "stability" => RunStability(dll, seconds),
            "compare" => RunCompare(dll, samples),
            "gpuengine" => RunGpuEngine(),
            "timing" => RunTiming(dll, samples, int.TryParse(ArgValue(args, "--gap"), out var g) ? g : 0),
            "utilprobe" => RunUtilProbe(dll),
            "wakeprobe" => RunWakeProbe(dll),
            _ => (code: 1, text: "未知模式: " + mode, data: (object?)null),
        };
        Console.WriteLine(result.text);
        if (jsonOut != null && result.data != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonOut))!);
            File.WriteAllText(jsonOut, JsonSerializer.Serialize(result.data, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"JSON 已写入 {jsonOut}");
        }
        return result.code;
    }

    private static string? ArgValue(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // ------------------------------------------------------------------ DLL / 设备信息
    private sealed record NvmlSession : IDisposable
    {
        public IntPtr Module;
        public bool InitOk;
        public string? Error;
        public void Dispose() { if (InitOk) Nvml.nvmlShutdown(); Nvml.Unload(Module); }
    }

    private static NvmlSession Open(string dll, out double initMs)
    {
        var sw = Stopwatch.StartNew();
        var s = new NvmlSession();
        var (ok, err, h) = Nvml.LoadFrom(dll);
        s.Module = h;
        if (!ok) { s.Error = $"LoadLibrary 失败 win32={err}（路径 {dll}）"; initMs = sw.Elapsed.TotalMilliseconds; return s; }
        var rc = Nvml.nvmlInit_v2();
        initMs = sw.Elapsed.TotalMilliseconds;
        if (rc != NvmlReturn.SUCCESS) { s.Error = $"nvmlInit_v2 返回 {rc} ({Nvml.ErrorString(rc)})"; return s; }
        s.InitOk = true;
        return s;
    }

    private static string DllDescription(string path)
    {
        if (!File.Exists(path)) return $"{path}（不存在）";
        var fi = new FileInfo(path);
        var v = FileVersionInfo.GetVersionInfo(path);
        return $"{path}\n    大小 {fi.Length:N0} 字节  文件版本 {v.FileVersion}  产品 {v.ProductName}  公司 {v.CompanyName}  修改时间 {fi.LastWriteTime:yyyy-MM-dd}";
    }

    // 每个指标的成功/错误统计（引用类型，避免值类型自增丢失）
    private sealed class MetricStats { public int Ok; public readonly Dictionary<string, int> Errors = new(); public readonly List<double> Values = new(); }

    private static List<MetricResult> ReadAll(IntPtr h)
    {
        var list = new List<MetricResult>();
        NvmlReturn rc;
        rc = Nvml.nvmlDeviceGetUtilizationRates(h, out var u); list.Add(new("utilization.gpu", rc, rc == 0 ? u.Gpu : null, "%")); list.Add(new("utilization.memory", rc, rc == 0 ? u.Memory : null, "%"));
        rc = Nvml.nvmlDeviceGetMemoryInfo(h, out var m); list.Add(new("memory.used", rc, rc == 0 ? m.Used : null, "B")); list.Add(new("memory.total", rc, rc == 0 ? m.Total : null, "B")); list.Add(new("memory.free", rc, rc == 0 ? m.Free : null, "B"));
        rc = Nvml.nvmlDeviceGetTemperature(h, Nvml.TEMPERATURE_GPU, out var t); list.Add(new("temperature.gpu", rc, rc == 0 ? t : null, "°C"));
        rc = Nvml.nvmlDeviceGetFanSpeed(h, out var f); list.Add(new("fan.speed", rc, rc == 0 ? f : null, "%"));
        rc = Nvml.nvmlDeviceGetPowerUsage(h, out var p); list.Add(new("power.draw", rc, rc == 0 ? p / 1000.0 : null, "W"));
        rc = Nvml.nvmlDeviceGetPowerManagementLimit(h, out var pl); list.Add(new("power.limit", rc, rc == 0 ? pl / 1000.0 : null, "W"));
        rc = Nvml.nvmlDeviceGetEnforcedPowerLimit(h, out var epl); list.Add(new("enforced.power.limit", rc, rc == 0 ? epl / 1000.0 : null, "W"));
        rc = Nvml.nvmlDeviceGetClockInfo(h, Nvml.CLOCK_GRAPHICS, out var cg); list.Add(new("clocks.current.graphics", rc, rc == 0 ? cg : null, "MHz"));
        rc = Nvml.nvmlDeviceGetClockInfo(h, Nvml.CLOCK_SM, out var cs); list.Add(new("clocks.current.sm", rc, rc == 0 ? cs : null, "MHz"));
        rc = Nvml.nvmlDeviceGetClockInfo(h, Nvml.CLOCK_MEM, out var cm); list.Add(new("clocks.current.memory", rc, rc == 0 ? cm : null, "MHz"));
        rc = Nvml.nvmlDeviceGetClockInfo(h, Nvml.CLOCK_VIDEO, out var cv); list.Add(new("clocks.current.video", rc, rc == 0 ? cv : null, "MHz"));
        rc = Nvml.nvmlDeviceGetMaxClockInfo(h, Nvml.CLOCK_GRAPHICS, out var mg); list.Add(new("clocks.max.graphics", rc, rc == 0 ? mg : null, "MHz"));
        rc = Nvml.nvmlDeviceGetMaxClockInfo(h, Nvml.CLOCK_MEM, out var mm); list.Add(new("clocks.max.memory", rc, rc == 0 ? mm : null, "MHz"));
        rc = Nvml.nvmlDeviceGetPerformanceState(h, out var ps); list.Add(new("pstate", rc, rc == 0 ? ps : null, "Pn"));
        rc = Nvml.nvmlDeviceGetEncoderUtilization(h, out var eu, out var ep); list.Add(new("encoder.utilization", rc, rc == 0 ? eu : null, "%"));
        rc = Nvml.nvmlDeviceGetDecoderUtilization(h, out var du, out var dp); list.Add(new("decoder.utilization", rc, rc == 0 ? du : null, "%"));
        return list;
    }

    private static (int code, string text, object? data) RunInfo(string dll)
    {
        var sb = new StringBuilder();
        sb.AppendLine("== NVML DLL ==");
        sb.AppendLine("    " + DllDescription(dll));
        using var s = Open(dll, out var initMs);
        sb.AppendLine($"== 初始化 == nvmlInit_v2 耗时 {initMs:F1} ms → {(s.InitOk ? "成功" : "失败：" + s.Error)}");
        if (!s.InitOk) return (2, sb.ToString(), new { dll, initMs, ok = false, error = s.Error });

        var drv = new StringBuilder(80); var ver = new StringBuilder(80);
        var rcD = Nvml.nvmlSystemGetDriverVersion(drv, 80); var rcV = Nvml.nvmlSystemGetNVMLVersion(ver, 80);
        sb.AppendLine($"== 版本 == 驱动 {drv}（{rcD}）  NVML {ver}（{rcV}）");
        rcD = Nvml.nvmlDeviceGetCount(out var count);
        sb.AppendLine($"== 设备 == 数量 {count}（{rcD}）");
        var devices = new List<object>();
        for (uint i = 0; i < count; i++)
        {
            var rc = Nvml.nvmlDeviceGetHandleByIndex(i, out var h);
            if (rc != 0) { sb.AppendLine($"  设备 {i}: 获取句柄失败 {rc}"); devices.Add(new { index = i, error = rc.ToString() }); continue; }
            var name = new StringBuilder(96); Nvml.nvmlDeviceGetName(h, name, 96);
            var vbios = new StringBuilder(32); Nvml.nvmlDeviceGetVbiosVersion(h, vbios, 32);
            Nvml.nvmlDeviceGetPciInfo(h, out var pci);
            var busId = Encoding.ASCII.GetString(pci.BusId).TrimEnd('\0');
            sb.AppendLine($"  设备 {i}: {name}  VBIOS {vbios}  PCI {busId}  device-id 0x{pci.PciDeviceId:X8}");
            var metrics = ReadAll(h);
            foreach (var m in metrics)
                sb.AppendLine($"      {m.Name,-26} {m.Status,-22} {(m.Value is null ? "-" : m.Value.ToString() ?? "-")} {m.Unit}");
            devices.Add(new { index = i, name = name.ToString(), vbios = vbios.ToString(), pciBusId = busId, pciDeviceId = $"0x{pci.PciDeviceId:X8}", metrics });
        }
        return (0, sb.ToString(), new { dll, dllInfo = DllDescription(dll), initMs, driverVersion = drv.ToString(), nvmlVersion = ver.ToString(), deviceCount = count, devices });
    }

    // ------------------------------------------------------------------ 稳定性
    private static (double cpuSingleCorePct, double wsMb, int threads) SelfSnapshot(Process p) => (p.TotalProcessorTime.TotalSeconds, p.WorkingSet64 / 1024.0 / 1024, p.Threads.Count);

    private static (int code, string text, object? data) RunStability(string dll, int seconds)
    {
        var p = Process.GetCurrentProcess(); p.Refresh();
        var (cpu0, ws0, th0) = SelfSnapshot(p);
        var wall = Stopwatch.StartNew();
        using var s = Open(dll, out var initMs);
        if (!s.InitOk) return (2, "NVML 不可用：" + s.Error, new { dll, initMs, ok = false, error = s.Error });
        Nvml.nvmlDeviceGetCount(out var count);
        Nvml.nvmlDeviceGetHandleByIndex(0, out var h);
        var perMetric = new Dictionary<string, MetricStats>();
        var queryMs = new List<double>();
        var loopMs = new List<double>();
        int iterations = 0, failedMetricReads = 0;
        var prevTick = Stopwatch.GetTimestamp();
        while (iterations < seconds)
        {
            // 按整秒对齐，超时不补采
            var next = prevTick + Stopwatch.Frequency;
            var waitTicks = next - Stopwatch.GetTimestamp();
            if (waitTicks > 0) Thread.Sleep(TimeSpan.FromTicks(waitTicks));
            prevTick = next;
            var sw = Stopwatch.StartNew();
            iterations++;
            try
            {
                var all = ReadAll(h);
                sw.Stop(); queryMs.Add(sw.Elapsed.TotalMilliseconds);
                foreach (var m in all)
                {
                    if (!perMetric.TryGetValue(m.Name, out var st)) perMetric[m.Name] = st = new MetricStats();
                    if (m.Rc == NvmlReturn.SUCCESS) { st.Ok++; if (m.Value is double v) st.Values.Add(v); }
                    else { failedMetricReads++; st.Errors[m.Rc.ToString()] = st.Errors.TryGetValue(m.Rc.ToString(), out var c) ? c + 1 : 1; }
                }
            }
            catch (Exception ex) { sw.Stop(); failedMetricReads++; queryMs.Add(sw.Elapsed.TotalMilliseconds); if (!perMetric.TryGetValue("EXCEPTION", out var exs)) perMetric["EXCEPTION"] = exs = new MetricStats(); exs.Errors[ex.GetType().Name] = exs.Errors.TryGetValue(ex.GetType().Name, out var c) ? c + 1 : 1; }
            loopMs.Add(sw.Elapsed.TotalMilliseconds);
        }
        wall.Stop();
        p.Refresh();
        var (cpu1, ws1, th1) = SelfSnapshot(p);
        var shutdownRc = Nvml.nvmlShutdown(); s.InitOk = false;
        var cpuPct = (cpu1 - cpu0) / wall.Elapsed.TotalSeconds * 100;
        var sb = new StringBuilder();
        sb.AppendLine($"== 稳定性 == 目标 {seconds} s，实际 {wall.Elapsed.TotalSeconds:F1} s，迭代 {iterations}，指标级失败 {failedMetricReads}");
        sb.AppendLine($"初始化 {initMs:F1} ms；单次全量查询 均值 {queryMs.Average():F2} ms，最大 {queryMs.Max():F2} ms；循环周期 均值 {loopMs.Average():F2} ms，最大 {loopMs.Max():F2} ms");
        sb.AppendLine($"进程开销：CPU(单核口径) {cpuPct:F3}%  工作集 {ws0:F1} → {ws1:F1} MB  线程 {th0} → {th1}");
        sb.AppendLine($"nvmlShutdown → {shutdownRc}");
        foreach (var kv in perMetric)
        {
            var v = kv.Value.Values;
            var errText = kv.Value.Errors.Count > 0 ? "错误: " + string.Join(",", kv.Value.Errors.Select(e => e.Key + "×" + e.Value)) : "无数据"; var valText = v.Count > 0 ? $"min {v.Min():F1} avg {v.Average():F1} max {v.Max():F1}" : errText; sb.AppendLine("  " + kv.Key.PadRight(26) + "ok " + kv.Value.Ok.ToString().PadLeft(4) + "/" + iterations + "  " + valText);
        }
        var data = new
        {
            dll, initMs, secondsTarget = seconds, secondsActual = wall.Elapsed.TotalSeconds, iterations, failedMetricReads,
            queryMs = new { avg = queryMs.Average(), max = queryMs.Max(), min = queryMs.Min() },
            loopMs = new { avg = loopMs.Average(), max = loopMs.Max() },
            process = new { cpuSingleCorePercent = cpuPct, workingSetStartMb = ws0, workingSetEndMb = ws1, threadsStart = th0, threadsEnd = th1 },
            shutdownReturn = shutdownRc.ToString(),
            metrics = perMetric.ToDictionary(k => k.Key, v => (object)new { ok = v.Value.Ok, errors = v.Value.Errors, min = v.Value.Values.Count > 0 ? v.Value.Values.Min() : (double?)null, avg = v.Value.Values.Count > 0 ? v.Value.Values.Average() : (double?)null, max = v.Value.Values.Count > 0 ? v.Value.Values.Max() : (double?)null }),
        };
        // 指标级失败（如 NOT_SUPPORTED）不算程序失败，如实记录在数据中
        return (0, sb.ToString(), data);
    }

    // ------------------------------------------------------------------ 利用率 UNKNOWN 根因探测：空闲 N 秒后连读 3 次
    private static (int code, string text, object? data) RunUtilProbe(string dll)
    {
        using var s = Open(dll, out _);
        if (!s.InitOk) return (2, "NVML 不可用：" + s.Error, null);
        Nvml.nvmlDeviceGetHandleByIndex(0, out var h);
        var sb = new StringBuilder("== 利用率读取探测：空闲一段时间后连续读取 3 次（记录返回码 / 耗时 / 值）==");
        var rows = new List<object>();
        foreach (var idle in new[] { 0, 1, 2, 5, 10 })
        {
            Thread.Sleep(TimeSpan.FromSeconds(idle));
            var reads = new List<string>(); var objs = new List<object>();
            for (var i = 0; i < 3; i++)
            {
                var sw = Stopwatch.StartNew(); var rc = Nvml.nvmlDeviceGetUtilizationRates(h, out var u); sw.Stop();
                reads.Add($"{rc}({sw.Elapsed.TotalMilliseconds:F1} ms, gpu={u.Gpu}%)");
                objs.Add(new { rc = rc.ToString(), ms = sw.Elapsed.TotalMilliseconds, gpu = u.Gpu });
            }
            sb.AppendLine($"  空闲 {idle,2} s 后: {string.Join("  →  ", reads)}");
            rows.Add(new { idleSeconds = idle, reads });
        }
        return (0, sb.ToString(), rows);
    }

    // ------------------------------------------------------------------ 唤醒探测：D3D11 设备保活期间利用率是否可读
    private static string ReadUtil(IntPtr h)
    {
        var sw = Stopwatch.StartNew(); var rc = Nvml.nvmlDeviceGetUtilizationRates(h, out var u); sw.Stop();
        return $"{rc}({sw.Elapsed.TotalMilliseconds:F1} ms, gpu={u.Gpu}%)";
    }

    private static (int code, string text, object? data) RunWakeProbe(string dll)
    {
        using var s = Open(dll, out _);
        if (!s.InitOk) return (2, "NVML 不可用：" + s.Error, null);
        Nvml.nvmlDeviceGetHandleByIndex(0, out var h);
        var sb = new StringBuilder("== 唤醒探测：用 D3D11 在 NVIDIA 适配器上创建设备，观察利用率读取是否恢复 ==");
        var (adapter, desc, err) = DxgiProbe.FindAdapterPointer(0x10DE);
        if (adapter == IntPtr.Zero) { sb.AppendLine("  查找 NVIDIA 适配器失败：" + err); return (2, sb.ToString(), null); }
        sb.AppendLine($"  DXGI 找到适配器：{desc}");
        Thread.Sleep(3);
        sb.AppendLine($"  [休眠态] 读取：{ReadUtil(h)}");
        var (dev, ctx, derr) = DxgiProbe.CreateD3D11Device(adapter);
        if (dev == IntPtr.Zero) { sb.AppendLine("  " + derr); Marshal.Release(adapter); return (2, sb.ToString(), null); }
        sb.AppendLine("  D3D11 设备已创建（GPU 应被唤醒）");
        for (var i = 1; i <= 5; i++) { Thread.Sleep(1); sb.AppendLine($"  [唤醒后第 {i} 秒] 读取：{ReadUtil(h)}"); }
        // 清理 COM 引用，让 GPU 重新进入空闲
        Marshal.Release(ctx); Marshal.Release(dev); Marshal.Release(adapter);
        for (var i = 1; i <= 6; i++) { Thread.Sleep(1); sb.AppendLine($"  [释放后第 {i} 秒] 读取：{ReadUtil(h)}"); }
        return (0, sb.ToString(), new { adapter = desc });
    }

    // ------------------------------------------------------------------ 逐调用计时
    private static (int code, string text, object? data) RunTiming(string dll, int samples, int gapSeconds)
    {
        using var s = Open(dll, out _);
        if (!s.InitOk) return (2, "NVML 不可用：" + s.Error, null);
        Nvml.nvmlDeviceGetHandleByIndex(0, out var h);
        var calls = new (string name, Func<NvmlReturn> call)[]
        {
            ("nvmlDeviceGetUtilizationRates", () => Nvml.nvmlDeviceGetUtilizationRates(h, out _)),
            ("nvmlDeviceGetMemoryInfo", () => Nvml.nvmlDeviceGetMemoryInfo(h, out _)),
            ("nvmlDeviceGetTemperature", () => Nvml.nvmlDeviceGetTemperature(h, Nvml.TEMPERATURE_GPU, out _)),
            ("nvmlDeviceGetClockInfo(GRAPHICS)", () => Nvml.nvmlDeviceGetClockInfo(h, Nvml.CLOCK_GRAPHICS, out _)),
            ("nvmlDeviceGetClockInfo(MEM)", () => Nvml.nvmlDeviceGetClockInfo(h, Nvml.CLOCK_MEM, out _)),
            ("nvmlDeviceGetPerformanceState", () => Nvml.nvmlDeviceGetPerformanceState(h, out _)),
            ("nvmlDeviceGetFanSpeed", () => Nvml.nvmlDeviceGetFanSpeed(h, out _)),
            ("nvmlDeviceGetPowerUsage", () => Nvml.nvmlDeviceGetPowerUsage(h, out _)),
            ("nvmlDeviceGetPowerManagementLimit", () => Nvml.nvmlDeviceGetPowerManagementLimit(h, out _)),
            ("nvmlDeviceGetEnforcedPowerLimit", () => Nvml.nvmlDeviceGetEnforcedPowerLimit(h, out _)),
            ("nvmlDeviceGetEncoderUtilization", () => Nvml.nvmlDeviceGetEncoderUtilization(h, out _, out _)),
            ("nvmlDeviceGetDecoderUtilization", () => Nvml.nvmlDeviceGetDecoderUtilization(h, out _, out _)),
        };
        // 预热一次，排除首次调用的驱动加载开销
        foreach (var c in calls) c.call();
        var sb = new StringBuilder($"== 逐调用耗时（{samples} 次/调用，已预热，每次调用前空闲 {gapSeconds} s）==");
        var rows = new List<object>();
        foreach (var c in calls)
        {
            var ms = new List<double>(samples); var rcs = new Dictionary<string, int>();
            for (var i = 0; i < samples; i++) { if (gapSeconds > 0) Thread.Sleep(TimeSpan.FromSeconds(gapSeconds)); var sw = Stopwatch.StartNew(); var rc = c.call(); sw.Stop(); ms.Add(sw.Elapsed.TotalMilliseconds); rcs[rc.ToString()] = rcs.TryGetValue(rc.ToString(), out var n) ? n + 1 : 1; }
            var rcText = string.Join(",", rcs.Select(e => e.Key + "×" + e.Value));
            sb.AppendLine($"  {c.name,-36} 均值 {ms.Average(),7:F2} ms  最大 {ms.Max(),7:F2} ms  返回 {rcText}");
            rows.Add(new { call = c.name, avgMs = ms.Average(), maxMs = ms.Max(), returns = rcs });
        }
        return (0, sb.ToString(), new { samples, gapSeconds, rows });
    }

    // ------------------------------------------------------------------ 与 nvidia-smi 对照
    private static Dictionary<string, double>? QuerySmi()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu,clocks.current.graphics,clocks.current.memory,power.draw,fan.speed --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var proc = Process.Start(psi); if (proc == null) return null;
            var output = proc.StandardOutput.ReadToEnd(); proc.WaitForExit(5000);
            var parts = output.Split(',')[0].Length == 0 ? null : output.Split(',');
            if (parts == null || parts.Length < 8) return null;
            string[] keys = { "utilization.gpu", "memory.used", "memory.total", "temperature.gpu", "clocks.current.graphics", "clocks.current.memory", "power.draw", "fan.speed" };
            var d = new Dictionary<string, double>();
            // nvidia-smi 的 memory.* 以 MiB 输出，统一换算为字节与 NVML 对齐
            for (var i = 0; i < keys.Length; i++) if (double.TryParse(parts[i].Trim(), out var v)) d[keys[i]] = keys[i].StartsWith("memory.") ? v * 1048576 : v;
            return d;
        }
        catch { return null; }
    }

    private static (int code, string text, object? data) RunCompare(string dll, int samples)
    {
        using var s = Open(dll, out _);
        if (!s.InitOk) return (2, "NVML 不可用：" + s.Error, null);
        Nvml.nvmlDeviceGetHandleByIndex(0, out var h);
        var keys = new[] { "utilization.gpu", "memory.used", "memory.total", "temperature.gpu", "clocks.current.graphics", "clocks.current.memory", "power.draw", "fan.speed" };
        var nvmlVals = keys.ToDictionary(k => k, _ => new List<double>()); var smiVals = keys.ToDictionary(k => k, _ => new List<double>()); var smiMissing = new List<string>();
        var smiSw = Stopwatch.StartNew();
        var detail = new List<string>();
        for (var i = 0; i < samples; i++)
        {
            var nmAll = ReadAll(h);
            var nm = nmAll.Where(m => m.Rc == NvmlReturn.SUCCESS && m.Value != null).ToDictionary(m => m.Name, m => m.Value!.Value);
            var smi = QuerySmi();
            var smiText = smi == null ? "无输出" : $"util {smi.GetValueOrDefault("utilization.gpu", -1)}%  mem.used {smi.GetValueOrDefault("memory.used", -1) / 1048576:F0} MiB  temp {smi.GetValueOrDefault("temperature.gpu", -1)}°C";
            var u = nmAll.First(m => m.Name == "utilization.gpu").Status; var mu = nmAll.First(m => m.Name == "memory.used").Status; var tp = nmAll.First(m => m.Name == "temperature.gpu").Status; var cg = nmAll.First(m => m.Name == "clocks.current.graphics").Status;
            detail.Add($"    #{i,-3} NVML util.gpu={u}  mem.used={mu}  temp={tp}  clocks.gr={cg}  |  smi: {smiText}");
            foreach (var k in keys) if (nm.TryGetValue(k, out var v)) nvmlVals[k].Add(v);
            if (smi == null) smiMissing.Add($"#{i}"); else foreach (var k in keys) if (smi.TryGetValue(k, out var v)) smiVals[k].Add(v);
            Thread.Sleep(1000);
        }
        smiSw.Stop();
        var sb = new StringBuilder($"== NVML vs nvidia-smi（{samples} 次抽样，每次间隔 1 s；nvidia-smi 启动耗时约 {smiSw.Elapsed.TotalMilliseconds / samples:F0} ms/次）==");
        foreach (var line in detail) sb.AppendLine(line);
        sb.AppendLine("  " + "指标".PadRight(26) + "NVML 均值".PadLeft(12) + "smi 均值".PadLeft(12) + "NVML 范围".PadLeft(18) + "smi 范围".PadLeft(18) + "  单位   说明");
        var rows = new List<object>();
        foreach (var k in keys)
        {
            var a = nvmlVals[k]; var b = smiVals[k];
            string note = k switch { "power.draw" => "若 NVML 不支持而 smi 为 N/A 则两边一致为不支持", "fan.speed" => "笔记本通常无风扇读数", _ => "" };
            if (a.Count == 0 && b.Count == 0) note = "两侧均无数据（不支持/N/A）";
            var aRange = a.Count > 0 ? $"{a.Min():F0}~{a.Max():F0}" : "-";
            var bRange = b.Count > 0 ? $"{b.Min():F0}~{b.Max():F0}" : "-";
            var unit = k.Contains("clock") ? "MHz" : k.Contains("memory") ? "B" : k == "power.draw" ? "W" : k == "temperature.gpu" ? "°C" : "%";
            var aAvg = a.Count > 0 ? a.Average().ToString("F2") : "-";
            var bAvg = b.Count > 0 ? b.Average().ToString("F2") : "-";
            sb.AppendLine("  " + k.PadRight(26) + aAvg.PadLeft(12) + bAvg.PadLeft(12) + aRange.PadLeft(18) + bRange.PadLeft(18) + "  " + unit.PadRight(5) + "  " + note);
            rows.Add(new { metric = k, nvmlSamples = a.Count, smiSamples = b.Count, nvmlAvg = a.Count > 0 ? a.Average() : (double?)null, smiAvg = b.Count > 0 ? b.Average() : (double?)null, nvmlMin = a.Count > 0 ? a.Min() : (double?)null, nvmlMax = a.Count > 0 ? a.Max() : (double?)null, smiMin = b.Count > 0 ? b.Min() : (double?)null, smiMax = b.Count > 0 ? b.Max() : (double?)null });
        }
        if (smiMissing.Count > 0) sb.AppendLine($"  nvidia-smi 未返回数据的抽样：{smiMissing.Count} 次");
        return (0, sb.ToString(), new { samples, smiStartupMsPerCall = smiSw.Elapsed.TotalMilliseconds / samples, smiMissingCalls = smiMissing.Count, rows });
    }

    // ------------------------------------------------------------------ Windows GPU 引擎计数器
    private static (int code, string text, object? data) RunGpuEngine()
    {
        var paths = new[] { @"\GPU Engine(*)\Utilization Percentage", @"\GPU Adapter Memory(*)\Dedicated Usage", @"\GPU Adapter Memory(*)\Shared Usage", @"\GPU Adapter Memory(*)\Total Committed" };
        using var q = new PdhQuery(paths);
        q.Collect(); Thread.Sleep(1000); var d = q.Collect();
        var sb = new StringBuilder("== Windows GPU 性能计数器（PDH）==");
        var groups = new Dictionary<string, (double util, double ded, double shared, int engines, List<string> engTypes)>();
        var attrNote = "未做 DXGI 映射";
        if (d.TryGetValue(paths[0], out var engines))
        {
            foreach (var e in engines)
            {
                // 实例名形如 pid_1234_luid_0x00000000_0x0000C7B5_phys_0_eng_0_engtype_3D
                var m = System.Text.RegularExpressions.Regex.Match(e.Instance, @"luid_(0x[0-9A-Fa-f]{8})_(0x[0-9A-Fa-f]{8})_.*engtype_([^_]+)$");
                if (!m.Success) continue;
                var luid = $"luid_{m.Groups[1].Value}_{m.Groups[2].Value}";
                if (!groups.ContainsKey(luid)) groups[luid] = (0, 0, 0, 0, new List<string>());
                if (e.Valid) { var g = groups[luid]; g.util += e.Value; g.engines++; if (!g.engTypes.Contains(m.Groups[3].Value)) g.engTypes.Add(m.Groups[3].Value); groups[luid] = g; }
            }
        }
        var memByLuid = new Dictionary<string, (double? ded, double? shared, double? total)>();
        foreach (var (path, idx) in new[] { (paths[1], 0), (paths[2], 1), (paths[3], 2) })
            if (d.TryGetValue(path, out var arr))
                foreach (var e in arr)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(e.Instance, @"luid_(0x[0-9A-Fa-f]{8})_(0x[0-9A-Fa-f]{8})");
                    if (!m.Success) continue;
                    var luid = $"luid_{m.Groups[1].Value}_{m.Groups[2].Value}";
                    var cur = memByLuid.TryGetValue(luid, out var c) ? c : (null, null, null);
                    if (e.Valid) cur = idx switch { 0 => (e.Value, cur.shared, cur.total), 1 => (cur.ded, e.Value, cur.total), _ => (cur.ded, cur.shared, e.Value) };
                    memByLuid[luid] = cur;
                }
        // DXGI 映射（同一进程内，失败只影响本 Spike）
        var (adapters, dxgiError) = DxgiProbe.Enumerate();
        var dxgiOk = dxgiError == null;
        attrNote = dxgiOk ? "已通过 DXGI 枚举验证" : "DXGI 失败，归属未知：" + dxgiError;
        sb.AppendLine($"DXGI 枚举：{(dxgiOk ? "成功" : "失败 — " + dxgiError)}");
        foreach (var a in adapters) sb.AppendLine($"  DXGI 适配器: {a.Description}  vendor 0x{a.VendorId:X4} device 0x{a.DeviceId:X4}  {a.Luid}  专用显存 {a.DedicatedVideoMemory / 1024.0 / 1024:N0} MB  共享 {a.SharedSystemMemory / 1024.0 / 1024:N0} MB");
        var rows = new List<object>();
        foreach (var g in groups)
        {
            var name = adapters.FirstOrDefault(a => a.Luid == g.Key)?.Description ?? "(DXGI 未识别)";
            var mem = memByLuid.TryGetValue(g.Key, out var mv) ? mv : (null, null, null);
            sb.AppendLine($"  LUID {g.Key} → {name}  [{attrNote}]");
            var dedText = mem.ded.HasValue ? (mem.ded.Value / 1048576).ToString("N0") + " MB" : "无数据";
            var sharedText = mem.shared.HasValue ? (mem.shared.Value / 1048576).ToString("N0") + " MB" : "无数据";
            sb.AppendLine($"      引擎利用率合计 {g.Value.util:F2}%（{g.Value.engines} 个引擎实例，类型 {string.Join("/", g.Value.engTypes)}）  专用显存 {dedText}  共享 {sharedText}");
            rows.Add(new { luid = g.Key, adapter = dxgiOk ? name : null, attribution = attrNote, engineUtilSumPercent = g.Value.util, engineInstances = g.Value.engines, engineTypes = g.Value.engTypes, dedicatedUsageMb = mem.ded / 1048576, sharedUsageMb = mem.shared / 1048576 });
        }
        sb.AppendLine("说明：同一 LUID 下多个进程×引擎实例的 Utilization Percentage 相加得到该 GPU 总占用；归属只有在 DXGI 枚举成功且 LUID 匹配时才成立。");
        return (0, sb.ToString(), new { dxgiOk, dxgiError, adapters, counters = paths, groups = rows, sampledAt = DateTimeOffset.Now });
    }
}
