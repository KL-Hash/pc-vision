# PC Vision Phase 2 · 模块 2B Spike 报告 —— NVML 与 Windows GPU 引擎计数器技术验证

- 分支：`phase2`（2A 验收提交 `47f4084` 之上；`main` 与 `v0.1.0-phase1-accepted` 未动）
- 性质：**独立 Spike，未集成到正式后端**。Spike 代码在 `spikes/NvmlSpike/`，仅链接主后端的只读文件 `PdhCounters.cs`，不修改主后端任何文件。
- 测试时间：2026-12-27 13:20～14:10，普通用户权限，未安装任何软件/驱动/NuGet 包，未修改注册表、服务、系统设置。
- 状态：**待用户验收**。2C 未开始。

## 1. 结论

| 问题 | 结论 |
|---|---|
| NVML 可用吗 | 可用。`C:\Windows\System32\nvml.dll`（驱动自带，微软 WHQL 签名有效），初始化约 258 ms，一次初始化后可长期复用 |
| MX250 能读到什么 | 显存总量/已用/可用、温度、核心/显存/视频频率、最大频率、性能状态；利用率在 GPU 唤醒时可读 |
| 读不到什么 | 风扇转速、功耗、功耗上限、编码器/解码器利用率 → `NOT_SUPPORTED`（nvidia-smi 同样为 N/A，两边一致） |
| 关键限制 | **MX250 空闲时休眠（Optimus），休眠期间利用率返回 `UNKNOWN`**，频率类调用阻塞约 170～200 ms/次。这是硬件电源管理行为，不是接口故障 |
| 与 nvidia-smi 对照 | 温度、频率逐次一致；功耗/风扇两边均 N/A；nvidia-smi 每次调用约 1.2 秒，不适合 1 Hz 采样 |
| Windows GPU 引擎计数器 | 可用，按 LUID 分组；**DXGI 映射在本 Spike 中验证成功**（3 个适配器 LUID 一一对应），`Shared Usage` 有效，`Dedicated Usage` 驱动未填充（恒为 0） |
| 对主后端影响 | 无。Spike 为独立进程，全部运行期间 `/api/health` 与 2A 端点始终 ok |

## 2. 设备与驱动信息

| 项目 | 值 | 来源 |
|---|---|---|
| NVML DLL | `C:\Windows\System32\nvml.dll`，1,322,216 字节，文件版本 8.17.15.8228，产品 "NVIDIA Management Library 582.28"，签名 Microsoft Windows Hardware Compatibility Publisher（有效） | 文件属性 + Authenticode |
| 驱动版本 | 582.28（即 32.0.15.8228） | `nvmlSystemGetDriverVersion` |
| NVML 版本 | 13.582.28 | `nvmlSystemGetNVMLVersion` |
| 设备数 | 1 | `nvmlDeviceGetCount` |
| 设备 0 | NVIDIA GeForce MX250，VBIOS 86.08.2d.00.b4，PCI 0000:01:00.0，device-id 0x1D5210DE | `nvmlDeviceGetName` 等 |
| DXGI 适配器 | Intel(R) UHD Graphics 620（0x8086/0x3EA0，LUID …01062E，专用 128 MB）；NVIDIA GeForce MX250（0x10DE/0x1D52，LUID …0109B2，专用 1,968 MB）；Microsoft Basic Render Driver（LUID …010964） | `IDXGIFactory1::EnumAdapters1` |

## 3. 指标读取结果（MX250）

| 指标 | NVML 返回 | 实测值 | 说明 |
|---|---|---|---|
| utilization.gpu / utilization.memory | SUCCESS 或 UNKNOWN | 0～1% | **GPU 休眠时 UNKNOWN**（见 §6） |
| memory.total | SUCCESS | 2,147,483,648 B（2 GiB） | 稳定 |
| memory.used / free | SUCCESS | 83,431,424 B / 2,064,052,224 B | 10 分钟内恒定（GPU 空闲） |
| temperature.gpu | SUCCESS | 51～56 °C | 随时间变化 |
| clocks.current.graphics / sm | SUCCESS | 936 MHz | 10 分钟内恒定，休眠态下疑似缓存值 |
| clocks.current.memory | SUCCESS | 3003 MHz | 同上 |
| clocks.current.video | SUCCESS | 835～860 MHz | 有变化 |
| clocks.max.graphics / memory | SUCCESS | 1911 / 3004 MHz | 静态 |
| pstate | SUCCESS 或 UNKNOWN | 0（P0） | 休眠态可能 UNKNOWN |
| fan.speed | NOT_SUPPORTED | — | 笔记本无风扇读数 |
| power.draw / power.limit | NOT_SUPPORTED | — | 该驱动不提供 |
| enforced.power.limit | SUCCESS | **5001 W** | 返回成功但数值明显是占位值，**不可信，不采用** |
| encoder / decoder.utilization | NOT_SUPPORTED 或 UNKNOWN | — | 不可用 |

## 4. nvidia-smi 对照（8～10 次抽样，间隔 1 s）

| 指标 | NVML | nvidia-smi | 判定 |
|---|---|---|---|
| temperature.gpu | 51～56 °C | 51～56 °C，逐次一致 | 一致 |
| clocks.current.graphics / memory | 936 / 3003 MHz | 936 / 3003 MHz | 一致 |
| utilization.gpu | 唤醒时 0～1%；休眠时 UNKNOWN | 0～1% | 唤醒时一致；休眠时 smi 显示 0%、NVML 返回 UNKNOWN |
| memory.total | 2,147,483,648 B | 2048 MiB | 一致 |
| memory.used | 83,431,424 B | **0 MiB** | **不一致**：此驱动下 nvidia-smi 在 WDDM 模式报告 0，NVML 的 83 MB 更可信（与 DXGI 专用显存 1,968 MB 同口径） |
| power.draw / fan.speed | N/A | N/A | 一致（均不支持） |

nvidia-smi 单次调用约 1,230～1,270 ms（进程启动 + 查询），且结果为瞬时值；不能用于 1 Hz 采样。

## 5. 逐调用耗时（GPU 唤醒态 vs 休眠态）

| 调用 | 唤醒态（连续调用） | 休眠态（每次调用前空闲 1 s） |
|---|---|---|
| GetUtilizationRates | 0.12 ms，SUCCESS | 0.21 ms，UNKNOWN |
| GetMemoryInfo | 0.00 ms | 0.03 ms |
| GetTemperature | 0.00 ms | 0.02 ms |
| **GetClockInfo(GRAPHICS)** | 0.33 ms | **187 ms** |
| **GetClockInfo(MEM)** | 0.29 ms | **165 ms** |
| GetPerformanceState | 0.02 ms | 0.15 ms，UNKNOWN |
| GetFanSpeed | 0.03 ms | 148 ms，NOT_SUPPORTED |
| GetPowerManagementLimit | 0.08 ms | 182 ms，NOT_SUPPORTED |
| GetEnforcedPowerLimit | 0.02 ms | 199 ms（数值不可信） |
| GetEncoder/DecoderUtilization | 0.12 ms | 0.2～12 ms，UNKNOWN |

全量查询（19 个调用）在 1 Hz 空闲场景下均值 186 ms/次；CPU 单核口径 0.29%～0.53%，工作集 26.5→45.5 MB，线程 12→11。

## 6. 关键发现：MX250 休眠与 UNKNOWN

- 空闲 ≥ 1 秒后 `nvmlDeviceGetUtilizationRates` 返回 `UNKNOWN`，连续重读仍为 UNKNOWN，且耗时极短（0.1 ms）——说明驱动没有尝试唤醒 GPU，只是直接报告"无数据"。
- 用 D3D11 在 MX250 上创建设备后（GPU 唤醒），利用率持续可读；释放设备后若干秒内仍可读，随后随 GPU 再次休眠而回到 UNKNOWN。
- 后台进程偶尔唤醒 GPU 时，UNKNOWN 与 SUCCESS 会交替出现（1 s UNKNOWN → 2 s SUCCESS → 5 s UNKNOWN）。
- Windows GPU 引擎计数器在 GPU 休眠期间仍可读（显示 0%），因此它可作为"休眠 = 0%"的补充数据源。

设计含义（供 2C/2D 参考，本阶段不实现）：
1. 利用率返回 UNKNOWN 时，前端应显示"GPU 休眠/无数据"而非 0% 或错误。
2. 若需要"休眠时显示 0%"，可用 PDH GPU 引擎计数器（按 DXGI 验证的 LUID 归属）作为利用率的备用数据源。
3. 不建议为了读利用率而主动唤醒 MX250（D3D11 保活），这会增加功耗，违背监控工具的低开销目标。

## 7. Windows GPU 引擎计数器探测

| 项目 | 结果 |
|---|---|
| `\GPU Engine(*)\Utilization Percentage` | 可用。实例名含 `pid_*_luid_0x…_0x…_phys_0_eng_N_engtype_*`，按 LUID 求和得到该 GPU 的总占用 |
| `\GPU Adapter Memory(*)\Shared Usage` | 可用。UHD 620 约 575～616 MB，MX250 约 0.2 MB |
| `\GPU Adapter Memory(*)\Dedicated Usage` | **不可用**：所有适配器恒为 0（驱动未填充） |
| `\GPU Adapter Memory(*)\Total Committed` | 有实例，数值未进一步验证 |
| DXGI LUID 映射 | **成功**。`IDXGIFactory1::EnumAdapters1` 返回 3 个适配器，LUID 与计数器实例名中的 LUID 完全一致，归属可确认 |
| 引擎类型 | UHD 620：3D / GDI Render / VideoProcessing / VideoDecode / Copy / LegacyOverlay（168 个实例）；MX250：3D / Security / Copy（8 个实例）；Basic Render Driver：3D |

本次 UHD 620 引擎利用率合计 4.9%～14.5%（桌面合成），MX250 0%。

注意：DXGI 在 PowerShell 内直接调用曾出现空结果/宿主崩溃，在独立 .NET 进程中稳定；将来集成时应放在独立进程或严格隔离的代码路径中，并对 `DXGI_ERROR_NOT_FOUND`（枚举正常结束）做异常捕获。

## 8. 10 分钟稳定性测试（1 Hz，600 次）

| 项目 | 结果 |
|---|---|
| 迭代次数 | 600/600（600.5 s），无中断、无异常 |
| 退出 | `nvmlShutdown` → SUCCESS |
| memory.total / used / free | 600/600 成功，值恒定（GPU 空闲） |
| temperature.gpu | 600/600 成功，54 °C |
| clocks.*、pstate、enforced.power.limit | 600/600 成功（频率值恒定，见 §10 第 5 条；enforced 功耗数值不可信） |
| utilization.gpu / memory | **1/600 成功，599 次 UNKNOWN**（GPU 全程休眠，仅初始化后第一次可读） |
| fan / power.draw / power.limit / encoder / decoder | 0/600，全部 NOT_SUPPORTED（预期内） |
| 单次全量查询耗时 | 均值 185.6 ms，最大 211.4 ms（几乎全部来自休眠态下的频率类调用，见 §5） |
| 进程开销 | CPU 单核口径 0.206%（总算力 0.026%），工作集 26.5→45.8 MB，线程 12→11 |
| 主后端（同时运行） | 测试前后 `/api/health` ok，2A 采样序号 2945→4513 连续无断，工作集 82.6 MB、27 线程，未受影响 |

## 9. 异常与退出验证

| 场景 | 结果 |
|---|---|
| 正常退出（info / compare / gpuengine / stability / timing / wakeprobe） | `nvmlShutdown` 返回 SUCCESS，进程退出码 0 |
| 驱动不可用模拟（`--dll` 指向不存在的路径） | `LoadLibrary` 失败 win32=126，程序以退出码 2 结束并输出原因，未崩溃 |
| 主后端隔离 | Spike 全程运行期间 `/api/health`、`/api/metrics/storage-memory` 均 ok；Spike 崩溃（如有）不会影响主后端进程 |

## 10. 风险与限制

1. 利用率在 GPU 休眠时不可读（UNKNOWN），这是本机硬件/驱动行为，无法通过软件绕过（除非主动唤醒 GPU，不建议）。
2. 功耗、风扇、功耗上限在这块 MX250 + 驱动上不支持，nvidia-smi 同样不支持，不应在 UI 中显示数值。
3. `enforced.power.limit` 返回 5001 W 的占位值，调用成功不代表数据可信，必须做合理性校验。
4. 休眠态下频率类调用阻塞约 170～200 ms，集成时必须异步/低频采集，不能放在请求路径中。
5. 休眠态下频率值恒定（936/3003 MHz），可能是缓存值，UI 应标注"最近一次有效值"。
6. `Dedicated Usage` 计数器不可用，专用显存只能来自 NVML（MX250）；UHD 620 没有专用显存概念，用 `Shared Usage` 表示。
7. NVML 绑定为手写 P/Invoke，结构体布局按 NVML 8.x 头文件定义；驱动升级后如 NVML ABI 变化需重新验证（历史兼容性好，风险低）。
8. 本 Spike 未验证多 NVIDIA GPU 场景（本机只有 1 块）。

## 11. 回退方式

Spike 代码与报告均为新增文件，未改动主后端：

```powershell
cd "D:\PC Vision\PC-Vision-Phase1"
git revert --no-edit <2B 提交哈希>     # 或 git reset --hard 47f4084
```

删除 `spikes/NvmlSpike/`、`reports/Phase2-2B-*.json` 即可完全清理；主后端无需重新编译或重启。

## 12. Spike 运行方式

```powershell
cd "D:\PC Vision\PC-Vision-Phase1\spikes\NvmlSpike"
& "C:\Program Files\dotnet\dotnet.exe" build
$exe = ".\bin\Debug\net10.0\NvmlSpike.exe"
& $exe info                                   # DLL/驱动/设备/各指标支持状态
& $exe stability --seconds 600 --json out.json # 1 Hz 稳定性
& $exe compare --samples 10                    # 与 nvidia-smi 对照
& $exe timing --samples 5 --gap 1              # 逐调用耗时
& $exe utilprobe                               # 利用率 UNKNOWN 根因探测
& $exe wakeprobe                               # D3D11 唤醒验证
& $exe gpuengine                               # Windows GPU 引擎计数器 + DXGI 映射
& $exe info --dll C:\nonexistent.dll           # 驱动不可用模拟（退出码 2）
```

## 13. 交付文件

- 源码：`spikes/NvmlSpike/NvmlSpike.csproj`、`Nvml.cs`（NVML P/Invoke）、`DxgiProbe.cs`（DXGI/D3D11）、`Program.cs`
- 数据：`reports/Phase2-2B-Nvml-Info.json`、`-Nvml-vs-smi.json`、`-Nvml-Timing.json`、`-Nvml-Timing-1Hz.json`、`-Nvml-UtilProbe.json`、`-Nvml-UtilProbe-awake.json`、`-Nvml-WakeProbe.json`、`-Nvml-Stability.json`、`-Nvml-Unavailable.json`、`-GpuEngine.json`
