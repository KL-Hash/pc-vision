using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;

namespace PCVision.Api;

/// <summary>
/// Phase 2 · 模块 2A：SSD 物理磁盘性能 + 内存深度指标采集器。
/// - 后台 1 Hz 独立采样（不依赖前端轮询），数据来自 Windows PDH（普通用户权限，零依赖）
/// - 每条数据都带：来源（source）、采样时间（sampledAt）、有效性（status / valid）
/// - 任一计数器读取失败只影响自身，不会抛出到 API；不伪造无效值（无效值 value=null）
/// </summary>
internal sealed class StorageMemoryCollector : BackgroundService
{
    public const string StorageSource = @"PDH \PhysicalDisk(*)\*";
    public const string MemorySource = @"PDH \Memory\* + \Paging File(_Total)\% Usage";

    private static readonly string[] DiskPaths =
    {
        @"\PhysicalDisk(*)\Disk Read Bytes/sec",
        @"\PhysicalDisk(*)\Disk Write Bytes/sec",
        @"\PhysicalDisk(*)\Disk Reads/sec",
        @"\PhysicalDisk(*)\Disk Writes/sec",
        @"\PhysicalDisk(*)\% Disk Time",
        @"\PhysicalDisk(*)\Avg. Disk sec/Read",
        @"\PhysicalDisk(*)\Avg. Disk sec/Write",
        @"\PhysicalDisk(*)\Avg. Disk Queue Length",
    };
    private static readonly string[] MemoryPaths =
    {
        @"\Memory\Committed Bytes", @"\Memory\Commit Limit", @"\Memory\% Committed Bytes In Use",
        @"\Memory\Cache Bytes",
        @"\Memory\Standby Cache Normal Priority Bytes", @"\Memory\Standby Cache Reserve Bytes", @"\Memory\Standby Cache Core Bytes",
        @"\Memory\Modified Page List Bytes",
        @"\Memory\Pages/sec", @"\Memory\Page Faults/sec", @"\Memory\Available MBytes",
        @"\Paging File(_Total)\% Usage",
    };

    private readonly object _gate = new();
    private object? _latest;
    private DateTimeOffset _sampledAt;
    private DateTimeOffset _collectStartedAt;
    private DateTimeOffset _prevCollectStartedAt;
    private long _samples;
    private double _collectMs;
    private string _status = "warming-up";
    private string? _error;

    public object GetPayload()
    {
        lock (_gate)
        {
            return new
            {
                status = _status,
                error = _error,
                sampleNumber = _samples,
                sampledAt = _sampledAt == default ? (DateTimeOffset?)null : _sampledAt,
                sampleAgeMs = _sampledAt == default ? (long?)null : (long)(DateTimeOffset.UtcNow - _sampledAt).TotalMilliseconds,
                sampleIntervalMs = _prevCollectStartedAt == default || _collectStartedAt == default ? (double?)null : (_collectStartedAt - _prevCollectStartedAt).TotalMilliseconds,
                collectMs = _samples == 0 ? (double?)null : Math.Round(_collectMs, 2),
                storage = new { source = StorageSource, status = _status == "ok" ? "ok" : _status, disks = DiskList(_latest) },
                memory = new { source = MemorySource, status = _status == "ok" ? "ok" : _status, counters = MemoryList(_latest) },
            };
        }
    }

    private static object[] DiskList(object? latest)
    {
        if (latest is not Dictionary<string, (string Instance, double Value, bool Valid)[]> data) return Array.Empty<object>();
        var byDisk = new SortedDictionary<int, (Dictionary<string, (double Value, bool Valid)> Counters, string Instance)>();
        foreach (var (path, items) in data)
        {
            if (!path.StartsWith(@"\PhysicalDisk", StringComparison.OrdinalIgnoreCase)) continue;
            string counter = path[(path.LastIndexOf('\\') + 1)..];
            foreach (var (inst, value, valid) in items)
            {
                var m = Regex.Match(inst, @"^\s*(\d+)");
                if (!m.Success) continue; // 跳过 _Total
                int disk = int.Parse(m.Groups[1].Value);
                if (!byDisk.TryGetValue(disk, out var e)) byDisk[disk] = e = (new(StringComparer.OrdinalIgnoreCase), inst);
                e.Counters[counter] = (value, valid);
            }
        }
        var list = new List<object>();
        foreach (var (disk, (d, instance)) in byDisk)
        {
            double? V(string c) => d.TryGetValue(c, out var x) && x.Valid ? x.Value : null;
            bool coreValid = V("Disk Read Bytes/sec").HasValue && V("Disk Write Bytes/sec").HasValue;
            var readIops = V("Disk Reads/sec"); var writeIops = V("Disk Writes/sec");
            list.Add(new
            {
                diskNumber = disk,
                instanceName = instance,
                status = coreValid ? "valid" : "invalid",
                readBytesPerSec = V("Disk Read Bytes/sec"),
                writeBytesPerSec = V("Disk Write Bytes/sec"),
                readIops,
                writeIops,
                iops = readIops.HasValue && writeIops.HasValue ? (double?)(readIops.Value + writeIops.Value) : null,
                activeTimePercent = V("% Disk Time"),
                avgReadLatencyMs = V("Avg. Disk sec/Read") is double r ? (double?)(r * 1000.0) : null,
                avgWriteLatencyMs = V("Avg. Disk sec/Write") is double w ? (double?)(w * 1000.0) : null,
                queueLength = V("Avg. Disk Queue Length"),
            });
        }
        return list.ToArray();
    }

    private static object[] MemoryList(object? latest)
    {
        if (latest is not Dictionary<string, (string Instance, double Value, bool Valid)[]> data) return Array.Empty<object>();
        var list = new List<object>();
        foreach (var (path, items) in data)
        {
            if (path.StartsWith(@"\PhysicalDisk", StringComparison.OrdinalIgnoreCase)) continue;
            var (name, value, valid) = items.FirstOrDefault();
            list.Add(new
            {
                counter = path,
                value = valid ? (double?)value : null,
                unit = path.EndsWith("MBytes") ? "MB" : path.EndsWith("Bytes") ? "bytes" : path.EndsWith("/sec") ? "/sec" : path.EndsWith("% Usage") || path.Contains("% ") ? "percent" : path.EndsWith("Limit") ? "bytes" : null,
                status = valid ? "valid" : "invalid",
            });
        }
        return list.ToArray();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => RunLoop(stoppingToken);

    private async Task RunLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lock (_gate) { _status = "warming-up"; _error = null; }
                using var query = new PdhQuery(DiskPaths.Concat(MemoryPaths));
                query.Collect(); // 种子采集：速率计数器需要下一次采集才能算出速率
                                 // 调度：按整秒时间点对齐。若某次采集耗时超过周期，则重新对齐而不补采，
                                 // 保证相邻两次采样间隔 ≥ 1 秒（避免短窗口导致速率值失真）。
                var next = DateTimeOffset.UtcNow;
                while (true)
                {
                    var now = DateTimeOffset.UtcNow;
                    next = next + TimeSpan.FromSeconds(1);
                    if (next < now) next = now + TimeSpan.FromSeconds(1);
                    await Task.Delay(next - DateTimeOffset.UtcNow, ct);
                    // PDH 速率 = 两次 Collect 调用之间的差值，因此采样间隔必须按"采集起点"计算；
                    // 若按采集结束时间计算，长采集之后会出现虚假的短间隔
                    var collectStartedAt = DateTimeOffset.UtcNow;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var data = query.Collect();
                    sw.Stop();
                    lock (_gate)
                    {
                        _prevCollectStartedAt = _collectStartedAt == default ? collectStartedAt : _collectStartedAt;
                        _collectStartedAt = collectStartedAt;
                        _latest = data; _sampledAt = DateTimeOffset.UtcNow; _samples++; _collectMs = sw.Elapsed.TotalMilliseconds;
                        _status = "ok"; _error = null;
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                lock (_gate) { _status = "error"; _error = ex.Message; }
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; } // 出错后 2 秒重建查询
            }
        }
    }
}
