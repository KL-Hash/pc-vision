# PC Vision Phase 2 · 模块 2C Spike 报告 —— GPU 身份映射、统一数据模型与状态机验证

- 分支：`phase2`（基于 `cc523ea`，2A/2B/管理员复核均已验收）；`main` = `62e5148`、`v0.1.0-phase1-accepted` 未动
- 性质：**独立 Spike，未集成正式 API**。代码在 `spikes/GpuModelSpike/`，通过链接复用 2B 的 `Nvml.cs`/`DxgiProbe.cs` 和主后端的只读 `PdhCounters.cs`，未复制或修改任何现有文件
- 时间：2026-12-27 13:50～14:05，普通用户权限，未安装任何软件/驱动，未修改系统配置
- 状态：**待用户验收**。不进入 2D。

## 1. 结论

| 目标 | 结果 |
|---|---|
| GPU 设备身份映射 | DXGI 枚举为权威列表，LUID 为主键；NVML 通过 PCI device id 关联到 NVIDIA 适配器（`dxgi+nvml`）；Intel 集显仅 DXGI（`dxgi`）；**Basic Render Driver 已排除**，不出现在输出中 |
| 统一数据模型 | 每个 GPU 一个 `GpuSnapshot`，每个指标一个 `MetricValue{status,value,unit,source,sampledAt,ageMs,note}`；状态枚举：`valid / sleeping / unknown / not_supported / read_failed / stale / unavailable` |
| 两块 GPU 独立采集 | MX250：NVML 专用显存 80/2048 MiB、温度 58 °C、频率 936/3003 MHz、利用率；UHD 620：Windows 引擎利用率 3.9%、共享显存 541 MiB。两者数据不混用 |
| 休眠不误报为 0% | NVML 利用率 UNKNOWN → `utilization.gpu.status = sleeping`，`value = null`，GPU 状态 `sleeping` 并附原因；Windows 引擎利用率作为**独立指标** `utilization.engine.windows` 保留，不合并 |
| 显存不混淆 | `memory.dedicated.*`（NVML）、`memory.shared.usage`（PDH）、`memory.dedicated.windows`（标记 not_supported）三个独立键，无任何求和 |
| 频率异步低频 | 慢车道后台任务，每 10 s 一次；快车道不受 180 ms 阻塞影响；超时未刷新标为 `stale` 并保留旧值 |
| 异常与恢复 | 39/39 自动化测试通过：休眠→唤醒、连续失败阈值、NVML 异常、驱动不可用、DXGI 降级、PDH 异常恢复、慢车道过期 |
| 开销 | 稳态 CPU 单核 0.44%、工作集 59 MB、16 线程；初始化一次性 2.3 s |
| 主后端隔离 | Spike 为独立进程，全程 `/api/health` ok |

## 2. 设备身份映射

| GPU | Id（LUID） | Vendor / Kind | 身份来源 | 匹配依据 |
|---|---|---|---|---|
| NVIDIA GeForce MX250 | `luid_0x00000000_0x000109B2` | nvidia / discrete | **dxgi+nvml** | NVML `pciDeviceId` 0x1D5210DE 高 16 位 = 0x1D52 = DXGI `DeviceId` |
| Intel(R) UHD Graphics 620 | `luid_0x00000000_0x0001062E` | intel / integrated | **dxgi** | VendorId 0x8086；无 NVML，数据只来自 Windows 计数器 |
| Microsoft Basic Render Driver | `luid_0x00000000_0x00010964` | microsoft / virtual | — | **排除**（软件渲染器，非物理 GPU），记录在 `excluded` |

降级规则（`--no-dxgi` 模拟，结果见 `Phase2-2C-Model-Sample-Degraded.json`）：
- DXGI 失败时，PDH 分组只带 LUID → 条目名称为 `(未知适配器 luid_…)`，`identitySource = pdh-luid-only`，`state = counters-only`；
- NVML 设备单独列出，`identitySource = nvml-only`，其 NVML 指标仍有效；
- 映射记录中有明确的"归属未知/降级"说明，不冒充真实型号。

## 3. 统一数据模型

```
GpuSnapshot {
  id, name, vendor, kind, identitySource, state, stateReason, snapshotAt,
  metrics: { <name>: MetricValue { status, value, unit, source, sampledAt, ageMs, note } }
}
```

MX250 指标集：`utilization.gpu`、`utilization.memory`、`memory.dedicated.used/total/free`、`temperature.gpu`（快车道，nvml）；`clocks.graphics`、`clocks.memory`、`pstate`（慢车道，nvml，低频）；`power.draw`、`fan.speed`（not_supported）；`utilization.engine.windows`、`memory.shared.usage`（pdh）；`memory.dedicated.windows`（not_supported）。

UHD 620 指标集：`utilization.engine.windows`、`memory.shared.usage`（pdh）；`utilization.gpu`、`temperature.gpu`、`memory.dedicated.total`（not_supported，附原因）。

样例：`reports/Phase2-2C-Model-Sample.json`（正常）、`Phase2-2C-Model-Sample-Degraded.json`（降级）、`Phase2-2C-Tests.json` 内含 `modelSample`。

## 4. 状态机

| 条件 | GPU 状态 | utilization.gpu |
|---|---|---|
| NVML util SUCCESS | `active` | valid |
| util UNKNOWN 且显存/温度 SUCCESS | `sleeping`（原因：GPU 空闲休眠） | **sleeping，value=null** |
| 其它错误，连续 < 3 次 | `active`（附失败原因） | read_failed |
| 连续 ≥ 3 次失败 / 异常 | `unknown` | read_failed |
| 恢复 SUCCESS | `active` | valid |
| NVML 初始化失败 | `unavailable`（附原因） | unavailable |
| 集显：PDH 本次异常 | `unknown` | — |
| 集显：PDH 恢复 | `active` | — |

## 5. 测试记录（39/39 通过）

| 组 | 覆盖内容 | 结果 |
|---|---|---|
| 身份映射 | 物理 GPU=2、MX250 dxgi+nvml、UHD dxgi、Basic Render Driver 排除、显存三类分列、Dedicated Usage 不可用、集显数据来源 | 12/12 |
| 休眠→唤醒 | active→sleeping→sleeping→active；休眠时 util 为 sleeping/null，显存温度仍 valid，引擎利用率独立保留，唤醒后恢复数值 | 5/5 |
| 失败阈值与恢复 | 连续 3 次失败进入 unknown；失败期间 read_failed/null；不影响 UHD 620 | 3/3 |
| NVML 异常 | 异常被捕获为 read_failed；累计后 unknown；恢复后 active | 3/3 |
| 驱动不可用（真实：加载不存在的 DLL） | MX250 unavailable、指标 unavailable/null、Windows 计数器仍 valid、UHD 不受影响 | 4/4 |
| DXGI 降级 | 产生条目、归属标为未知、名称不冒充、NVML 指标仍有效、有降级说明 | 5/5 |
| PDH 异常恢复 | 本次 unknown，下一 tick 恢复 valid，集显状态 unknown→active | 3/3 |
| 慢车道 | 首 tick 前 unknown；后台采样后 valid；采样停止超时后 stale 并保留旧值；运行于独立任务 | 4/4 |

测试过程中发现并修复的真实缺陷（已回归）：
1. 慢车道后台任务与快车道并发读写同一字典，触发 .NET 并发修改异常，被外层 catch 吞掉后把整组快字段误标为 read_failed → 加锁修复。
2. NVML 初始化失败时拿不到 PCI id，MX250 被降为 `counters-only` 而非 `unavailable` → 仅在"唯一 NVIDIA 适配器 + 唯一 NVML 源"时按唯一性匹配。
3. PDH 速率计数器首次 Collect 无有效值 → 真实计数器源预热两次。
4. LUID 键大小写格式不一致导致两块 GPU 都找不到引擎实例 → 统一为 DXGI 的 `luid_0x????????_0x????????` 格式。

## 6. 性能与资源开销（真实数据源）

| 项目 | 值 |
|---|---|
| 初始化（NVML + DXGI + PDH 预热） | 一次性 2.3 s |
| 快车道 `Build()`（PDH 采集 + NVML 快字段 + 聚合） | 均值 3.4 ms，最大 70 ms（GPU 状态切换瞬间） |
| 慢车道 `ReadSlow`（频率类） | GPU 休眠时 180～184 ms/次，唤醒时 3 ms；在后台任务中，不影响快车道 |
| 稳态 CPU（60 s，不含初始化） | 单核口径 0.44%，总算力 0.055% |
| 工作集 / 线程 | 56→59 MB / 16 |
| 优化记录 | 每 tick 采集两次 PDH → 一次共用：Build 均值 8.7 ms → 1.9 ms |

120 s 连续观察（优化前）：UHD 620 `active×120`；MX250 `sleeping×114, active×6`。

## 7. 新发现与设计含义

1. **慢车道会短暂唤醒 MX250**：120 s 内 MX250 的 sleeping→active 切换周期恰为慢车道间隔 10 s，说明读频率的调用会唤醒 GPU。建议集成时慢车道间隔 30～60 s，或仅在 GPU 处于 active 时读频率，避免监控工具自身干扰 GPU 休眠。
2. **Windows 引擎计数器的 PDH 采集是主要开销来源**（GPU Engine 近 300 个实例），必须每 tick 只采一次并在多个消费者间共用。
3. 初始化 2.3 s 应放在后台，不阻塞服务启动；NVML/DXGI 任一失败都只影响对应数据源。

## 8. 风险与限制

- 集显没有温度和专用显存数据（无 Intel 官方组件），模型中以 not_supported 标注，不伪造。
- 休眠期间 NVML 频率值恒定（936/3003 MHz），可能是缓存值；集成时可考虑在 sleeping 状态下把频率标为 stale。
- 本 Spike 验证的是单 NVIDIA GPU + 单集显；多 NVIDIA GPU 场景按 PCI device id 匹配逻辑可扩展，但未实测。
- 假数据源驱动的测试证明的是状态机逻辑；真实驱动行为以 2B/2C 的实机数据为准。

## 9. 回退

Spike 全部为新增文件，未改动主后端：

```powershell
cd "D:\PC Vision\PC-Vision-Phase1"
git revert --no-edit <2C 提交哈希>     # 或 git reset --hard cc523ea
```

删除 `spikes/GpuModelSpike/` 与 `reports/Phase2-2C-*` 即可完全清理；主后端无需重编译或重启。

## 10. 运行方式与文件

```powershell
cd "D:\PC Vision\PC-Vision-Phase1\spikes\GpuModelSpike"
& "C:\Program Files\dotnet\dotnet.exe" build
$exe = ".\bin\Debug\net10.0\GpuModelSpike.exe"
& $exe tests                                    # 39 项状态机/异常恢复测试
& $exe snapshot --json out.json                 # 真实数据源统一快照
& $exe snapshot --no-dxgi --json out.json       # DXGI 降级快照
& $exe perf --seconds 60 --json out.json        # 1 Hz 性能测试
```

- 源码：`spikes/GpuModelSpike/GpuModelSpike.csproj`、`Model.cs`（数据模型、真实/假数据源）、`Aggregator.cs`（身份映射、快慢车道、状态机）、`Program.cs`
- 数据：`reports/Phase2-2C-Tests.json`、`Phase2-2C-Model-Sample.json`、`Phase2-2C-Model-Sample-Degraded.json`、`Phase2-2C-Perf.json`（120 s，优化前）、`Phase2-2C-Perf-60s-optimized.json`
