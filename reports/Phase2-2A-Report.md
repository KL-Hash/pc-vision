# PC Vision Phase 2 · 模块 2A 交付报告 —— SSD 性能 + 内存深度监控

- 分支：`phase2`（基线 `main` = `62e5148`，标签 `v0.1.0-phase1-accepted`，未改动）
- 测试时间：2026-12-27 12:21～12:42（本机，普通用户权限）
- 状态：**待用户验收**。2B（GPU 引擎/DXGI Spike）未开始，验收通过后才会启动。

## 1. 结论

| 项目 | 结果 |
|---|---|
| 新端点 `GET /api/metrics/storage-memory` | 正常，后台 1 Hz 采集，请求时直接返回缓存 |
| 磁盘 7 项指标 vs Windows 性能计数器（10 秒均值） | 7/7 在 0.65～1.5 倍之间 |
| 内存 4 项指标 vs Windows 性能计数器 | 4/4 在 1 秒采样范围内 |
| 稳定性（120 秒、每秒轮询） | 119/119 成功，0 个无效值，采样间隔 984～1014 ms |
| 后端开销 | CPU 单核口径 0.21%（总算力 0.026%），工作集 80.7→83.5 MB，线程 30 |
| Phase 1 回归（含 300 秒稳定性） | 全部通过 |
| 新增依赖 / 系统修改 | 无（纯 P/Invoke 调用系统自带 pdh.dll） |

## 2. 代码改动清单

| 文件 | 类型 | 说明 |
|---|---|---|
| `backend/PCVision.Api/PdhCounters.cs` | 新增 | 零依赖封装 `pdh.dll`：打开查询、添加英文计数器（支持通配实例）、采集、读取格式化值/数组，按 CStatus 高位判定有效性 |
| `backend/PCVision.Api/StorageMemoryCollector.cs` | 新增 | `BackgroundService`，按整秒对齐采集 8 个磁盘 + 12 个内存/分页计数器；`GetPayload()` 返回带来源、时间戳、有效性的快照 |
| `backend/PCVision.Api/Program.cs` | 修改（+4 行） | 注册单例与后台服务；新增 `/api/metrics/storage-memory` 端点。原有 `/api/metrics`、`/api/health` 代码未改动，监听地址仍为 127.0.0.1:5088 |
| `scripts/Test-StorageMemory.ps1` | 新增 | 只读验证脚本：结构检查、与系统计数器对照、稳定性与开销、输出 `reports/Phase2-2A-Test.json` |
| `reports/Phase2-2A-Test.json` | 新增 | 验证脚本机器可读结果（每次运行覆盖） |

未改动：前端、Phase 1 任何端点的数据结构、默认监听地址。

## 3. 新增 API 字段说明

`GET http://127.0.0.1:5088/api/metrics/storage-memory`

顶层：

| 字段 | 含义 |
|---|---|
| `status` | `ok` / `error`（采集器整体状态） |
| `error` | 失败原因，正常时 `null` |
| `sampleNumber` | 采集序号，单调递增（启动后第一次为 1） |
| `sampledAt` | 本次采集完成时间（ISO 8601，含时区） |
| `sampleAgeMs` | 距上次采集过去的毫秒数（判断数据新鲜度） |
| `sampleIntervalMs` | 与上一次采集的间隔（按采集**起点**计算，即 PDH 实际使用的速率窗口） |
| `collectMs` | 本次 PDH 采集耗时 |

`storage`（`source` = `PDH \PhysicalDisk(*)\*`）→ `disks[]`，每块物理磁盘：

| 字段 | 单位 | 对应计数器 |
|---|---|---|
| `diskNumber` / `instanceName` | — | 如 `0` / `0 C: D: E: F:`（物理磁盘 0 承载 4 个分区） |
| `readBytesPerSec` / `writeBytesPerSec` | B/s | Disk Read/Write Bytes/sec |
| `readIops` / `writeIops` / `iops` | 次/秒 | Disk Reads/sec、Disk Writes/sec，`iops` 为两者之和 |
| `activeTimePercent` | % | % Disk Time |
| `avgReadLatencyMs` / `avgWriteLatencyMs` | ms | Avg. Disk sec/Read、sec/Write ×1000 |
| `queueLength` | — | Avg. Disk Queue Length |
| `status` | — | 每个磁盘 `valid` 或 `invalid`；无效时数值字段为 `null` |

`memory`（`source` = `PDH \Memory\* + \Paging File(_Total)\% Usage`）→ `counters[]`，每项含 `counter`（计数器路径）、`value`、`unit`、`status`，共 12 项：

Committed Bytes、Commit Limit、% Committed Bytes In Use、Cache Bytes、Standby Cache Normal Priority/Reserve/Core Bytes、Modified Page List Bytes、Pages/sec、Page Faults/sec、Available MBytes、Paging File(_Total) % Usage。

有效性约定：计数器返回无效（CStatus 高位非 0）时 `status="invalid"`、数值为 `null`，不返回伪造的 0。

## 4. 实际采集结果（样本 #681，12:36:32）

- 磁盘 0（致钛 Ti600 4TB，含 C/D/E/F）：读 12.2 KB/s、写 16.2 KB/s、IOPS 3.0、活动时间 0.5%、读延迟 2.79 ms、写延迟 1.29 ms、队列长度 0.005
- 内存：已提交 12.04 GB / 上限 16.48 GB（73.1%）、可用 1401 MB、系统缓存 82.6 MB、备用缓存合计 616.5 MB、已修改页 21.8 MB、Pages/sec 3.0、页面文件使用 43.8%

## 5. 与 Windows 系统计数器对照

方法：API 每秒取 1 次 ×10，同时用 `Get-Counter` 在后台采 10 次，比较两侧 10 秒均值。

磁盘（最终一轮）：

| 字段 | API 10s 均值 | 系统 10s 均值 | 倍率 |
|---|---|---|---|
| readBytesPerSec | 536,130 | 675,424 | 0.79 |
| writeBytesPerSec | 293,508 | 201,205 | 1.46 |
| iops | 67.5 | 66.1 | 1.02 |
| activeTimePercent | 9.51 | 9.49 | 1.00 |
| avgReadLatencyMs | 1.60 | 2.23 | 0.72 |
| avgWriteLatencyMs | 1.53 | 1.81 | 0.85 |
| queueLength | 0.10 | 0.09 | 1.00 |

内存：Committed Bytes、Commit Limit、Available MBytes、Paging File % Usage 四项 API 值均落在系统 1 秒内两次采样的范围内。

说明：两侧不可能在同一瞬间采样，磁盘速率受突发 I/O 影响大，所以判定标准是"同数量级（0.1～10 倍）且非空"；相差超过 10 倍或 API 为 null 才判失败。三轮运行中曾出现读速率 3 倍（突发读落在窗口边缘）和一次窗口完全错开（脚本缺陷，已修正）的情况，修正后 7/7 项均在 0.65～1.5 倍。

## 6. 资源开销与稳定性

| 指标 | 实测 |
|---|---|
| 单次 PDH 采集耗时 | 均值 9.5 ms，最高 113 ms（测试脚本并发查询计数器时曾达 1.2 秒） |
| 采集间隔 | 984～1014 ms，无 < 900 ms 的短间隔 |
| 后端 CPU（单核口径） | 0.21%（前几轮 0.23%～1.54%，与测试并发负载相关） |
| 后端工作集 | 80.7→83.5 MB（Phase 1 基线约 73.5 MB，2A 增加约 7～10 MB） |
| 线程数 | 30 |
| 120 秒轮询 | 119/119 成功，status 全程 ok，无无效值 |
| Phase 1 回归 | `Test-Phase1Acceptance.ps1` 全部通过（含 300 秒稳定性） |

## 7. 已知限制

1. 采集耗时超过 1 秒时（系统繁忙或与外部计数器查询争锁），调度器跳过该整秒、不补采，`sampleIntervalMs` 会显示约 2 秒；速率值仍是 ≥1 秒窗口的真实值，不会失真。
2. 温度、SMART 健康、NVMe 专项信息不在本模块范围（需管理员权限，待用户批准后一次性只读复核）。
3. 前端尚未展示这些数据（属于 2D 阶段），当前只有 API。

## 8. 回退方法

本模块无数据库、无配置文件、无系统设置改动，回退只需代码层面操作：

```powershell
cd "D:\PC Vision\PC-Vision-Phase1"
git revert --no-edit <2A 提交哈希>      # 生成一个反向提交，历史保留
# 或彻底回到 2A 之前：
git reset --hard c3ce3f5
```

然后停止后端进程，重新 `dotnet build` 并运行即可恢复 Phase 2 阶段一状态；`main` 分支与 `v0.1.0-phase1-accepted` 标签始终未改动，随时可用 `git switch main` 回到 Phase 1。

## 9. 运行方式

```powershell
cd "D:\PC Vision\PC-Vision-Phase1\backend\PCVision.Api"
& "C:\Program Files\dotnet\dotnet.exe" build
& "C:\Program Files\dotnet\dotnet.exe" run --no-build --no-launch-profile
# 另开窗口验证（默认 120 秒）：
& "D:\PC Vision\PC-Vision-Phase1\scripts\Test-StorageMemory.ps1"
```
