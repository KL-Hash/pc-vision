using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Management;
using PCVision.Api;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5088");
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
          .AllowAnyHeader().AllowAnyMethod()));

// Phase 2 · 模块 2A：SSD 性能 + 内存深度采集（后台 1 Hz，独立端点，不改变 /api/metrics）
builder.Services.AddSingleton<StorageMemoryCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageMemoryCollector>());

var app = builder.Build();
app.UseCors();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", app = "PC Vision", version = "0.1.0" }));
app.MapGet("/api/metrics", () => Results.Ok(Monitor.Read()));
app.MapGet("/api/metrics/storage-memory", () => Results.Ok(app.Services.GetRequiredService<StorageMemoryCollector>().GetPayload()));

app.Run();

static class Monitor
{
    private static readonly object Gate = new();
    private static ulong _lastIdle, _lastKernel, _lastUser;
    private static DateTime _lastCpu = DateTime.UtcNow;
    private static readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> ProcessSamples = new();
    private static Dictionary<string, (long Received, long Sent)> _networkSamples = new();

    public static object Read()
    {
        var now = DateTime.UtcNow;
        var cpu = ReadCpu();
        var memory = ReadMemory();
        var network = ReadNetwork(now);
        var disks = ReadDisks();
        var processes = ReadProcesses(now);
        var hardware = ReadHardware();

        return new {
            timestamp = now,
            cpu,
            memory,
            network,
            disks,
            processes,
            hardware
        };
    }

    private static object ReadCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return new { usagePercent = (double?)null, logicalProcessors = Environment.ProcessorCount };

        ulong i = ToUInt64(idle), k = ToUInt64(kernel), u = ToUInt64(user);
        lock (Gate)
        {
            double? usage = null;
            if (_lastKernel != 0)
            {
                ulong total = (k - _lastKernel) + (u - _lastUser);
                ulong idleDelta = i - _lastIdle;
                if (total > 0) usage = Math.Clamp((double)(total - idleDelta) / total * 100.0, 0, 100);
            }
            _lastIdle = i; _lastKernel = k; _lastUser = u; _lastCpu = DateTime.UtcNow;
            return new { usagePercent = usage, logicalProcessors = Environment.ProcessorCount };
        }
    }

    private static object ReadMemory()
    {
        var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref m))
            return new { totalBytes = 0UL, availableBytes = 0UL, usedBytes = 0UL, usagePercent = (double?)null };
        ulong used = m.TotalPhys - m.AvailPhys;
        return new {
            totalBytes = m.TotalPhys,
            availableBytes = m.AvailPhys,
            usedBytes = used,
            usagePercent = m.TotalPhys == 0 ? 0 : Math.Round((double)used / m.TotalPhys * 100, 1)
        };
    }

    private static object ReadNetwork(DateTime now)
    {
        var current = new Dictionary<string, (long Received, long Sent)>();
        var items = new List<object>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            // 排除 WFP / QoS 等轻量过滤驱动：它们没有自己的地址，计数与物理网卡完全相同，会造成重复统计
            if (ni.GetIPProperties().UnicastAddresses.Count == 0) continue;
            try
            {
                var s = ni.GetIPv4Statistics();
                long rx = s.BytesReceived, tx = s.BytesSent;
                current[ni.Id] = (rx, tx);
                double down = 0, up = 0;
                if (_networkSamples.TryGetValue(ni.Id, out var prev))
                {
                    double seconds = Math.Max(0.2, (now - _lastNetworkAt).TotalSeconds);
                    down = Math.Max(0, rx - prev.Received) / seconds;
                    up = Math.Max(0, tx - prev.Sent) / seconds;
                }
                var props = ni.GetIPProperties();
                items.Add(new {
                    name = ni.Name,
                    description = ni.Description,
                    type = ni.NetworkInterfaceType.ToString(),
                    ipv4 = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString(),
                    gateway = props.GatewayAddresses.FirstOrDefault()?.Address.ToString(),
                    dns = props.DnsAddresses.Select(x => x.ToString()).ToArray(),
                    receivedBytesPerSec = Math.Round(down, 0),
                    sentBytesPerSec = Math.Round(up, 0),
                    totalReceivedBytes = rx,
                    totalSentBytes = tx
                });
            } catch { }
        }
        _networkSamples = current;
        _lastNetworkAt = now;
        return items;
    }
    private static DateTime _lastNetworkAt = DateTime.UtcNow;

    private static object ReadDisks()
    {
        var volumes = new List<object>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                volumes.Add(new {
                    name = d.Name,
                    label = d.VolumeLabel,
                    format = d.DriveFormat,
                    totalBytes = d.TotalSize,
                    freeBytes = d.AvailableFreeSpace,
                    usedBytes = d.TotalSize - d.AvailableFreeSpace,
                    usagePercent = d.TotalSize == 0 ? 0 : Math.Round((double)(d.TotalSize - d.AvailableFreeSpace) / d.TotalSize * 100, 1)
                });
            } catch { }
        }
        return volumes;
    }

    private static object ReadProcesses(DateTime now)
    {
        var result = new List<object>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var cpuTime = p.TotalProcessorTime;
                double? cpuPct = null;
                if (ProcessSamples.TryGetValue(p.Id, out var prev))
                {
                    double elapsed = (now - prev.At).TotalSeconds;
                    if (elapsed > 0) cpuPct = Math.Round(Math.Clamp((cpuTime - prev.Cpu).TotalMilliseconds /
                        (elapsed * Environment.ProcessorCount * 10.0), 0, 100), 1);
                }
                ProcessSamples[p.Id] = (cpuTime, now);
                result.Add(new {
                    pid = p.Id,
                    name = Safe(() => p.ProcessName),
                    workingSetBytes = SafeLong(() => p.WorkingSet64),
                    cpuPercent = cpuPct
                });
            } catch { }
            finally { p.Dispose(); }
        }
        var liveIds = result.Select(x => (int)x.GetType().GetProperty("pid")!.GetValue(x)!).ToHashSet();
        foreach (var id in ProcessSamples.Keys.Where(k => !liveIds.Contains(k)).ToArray()) ProcessSamples.Remove(id);
        return result.OrderByDescending(x => (long)x.GetType().GetProperty("workingSetBytes")!.GetValue(x)!)
                     .Take(20).ToArray();
    }

    private static object ReadHardware()
    {
        string? cpuName = null;
        var gpus = new List<object>();
        try {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            cpuName = searcher.Get().Cast<ManagementObject>().FirstOrDefault()?["Name"]?.ToString();
        } catch { }
        try {
            using var searcher = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
            foreach (ManagementObject item in searcher.Get())
                gpus.Add(new { name = item["Name"]?.ToString(), driverVersion = item["DriverVersion"]?.ToString() });
        } catch { }
        return new { cpuName, gpus };
    }

    private static string Safe(Func<string> f) { try { return f(); } catch { return "unknown"; } }
    private static long SafeLong(Func<long> f) { try { return f(); } catch { return 0L; } }
    private static ulong ToUInt64(FileTime ft) => ((ulong)ft.High << 32) | ft.Low;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
