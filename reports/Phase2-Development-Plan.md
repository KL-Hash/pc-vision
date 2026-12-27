# PC Vision — Phase 2 硬件能力接口支持矩阵与开发方案

- 版本：v0.2.0-plan（基于 `reports/Phase2-Hardware-Capabilities.json` 的真实探测结果编制）
- 探测时间：2026-12-27；环境：Windows 11 26300 x64 / i5-8265U / 8 GB / MX250 + UHD 620 / 致钛 Ti600 4TB NVMe
- 状态：**方案草案，待用户验收后才会进入开发。本文件不授权安装任何依赖。**

## 1. 一句话结论

本机**不装任何第三方软件**即可稳定采集：CPU 每核心使用率与频率、NVIDIA 全套遥测（利用率 / 显存 / 温度 / 频率）、SSD 实时读写 / IOPS / 响应时间、内存全套压力指标。拿不到的是：CPU 核心温度与功耗（需管理员或厂商接口）、Intel 集显温度 / 频率 / 功耗（需 Intel 组件）、SSD SMART 健康（NVMe 无原生 SMART WMI，可靠性计数器需管理员）。

## 2. 接口支持矩阵（全部为真实读取结果）

| 数据项 | 采集接口 | 支持设备 | 采集频率 | 权限 | 资源开销 | 可靠性 | 限制 | 状态 |
|---|---|---|---|---|---|---|---|---|
| CPU 总体 / 每核心使用率 | PDH `\Processor Information(*)\% Processor Time` | CPU | 1 Hz | 普通用户 | 低（一次查询 <10 ms） | 稳定（Phase 1 已验证） | 速率计数器需 2 次采样 | 已支持 |
| CPU 总体频率 | PDH `\Processor Information(_Total)\Processor Frequency` | CPU | 1 Hz | 普通用户 | 低 | 稳定 | 返回基频 1600 MHz，不随睿频变化 | 部分支持 |
| CPU 睿频状态 | PDH `\Processor Information(_Total)\% Processor Performance` | CPU | 1 Hz | 普通用户 | 低 | 稳定 | 相对值（实测 129.9%），非绝对 MHz | 部分支持 |
| CPU 温度 | PDH `Thermal Zone Information` / WMI `MSAcpi_ThermalZoneTemperature` | 主板 ACPI | 1 Hz | 计数器普通用户；WMI 需管理员 | 低 | 计数器返回 26.9 °C，疑似固件静态值 | ACPI 热区 ≠ CPU 核心温度 | 部分支持 / 权限不足 |
| CPU 功耗 / 功率限制 | 无 | — | — | — | — | — | Windows 原生无此计数器；需厂商接口 | 不支持 |
| NVIDIA 利用率 / 显存 / 温度 / 频率 | `nvidia-smi --query-gpu`（驱动自带） | MX250 | 建议 ≤ 0.5 Hz | 普通用户 | **高**：每次调用约 320 ms（进程启动开销） | 稳定 | 进程调用方式不适合 1 Hz 常驻采样 | 已支持（调用方式待优化） |
| NVIDIA 同上（进程内） | `nvml.dll` P/Invoke（文件已存在于 System32，无需安装） | MX250 | 1 Hz | 普通用户 | 低（毫秒级） | **未验证**，需 Phase 2 做验证 spike | 需自写 P/Invoke 绑定，无第三方依赖 | 待验证 |
| NVIDIA 功耗 | `nvidia-smi power.draw` | MX250 | — | 普通用户 | — | 返回 `[N/A]` | 该硬件 / 驱动组合不暴露 | 不支持 |
| GPU 引擎利用率（3D / 视频） | PDH `GPU Engine(*)\Utilization Percentage` | 两块 GPU + 虚拟适配器 | 1 Hz | 普通用户 | 低 | 稳定（321 个实例） | 实例按 LUID 分组，**无法归属到具体显卡** | 部分支持 |
| GPU 显存已用（专用 / 共享） | PDH `GPU Adapter Memory(*)` | 两块 GPU + 虚拟适配器 | 1 Hz | 普通用户 | 低 | 稳定 | 同上，LUID 无法映射 | 部分支持 |
| GPU 进程级显存 | PDH `GPU Process Memory(*)` | 全部 | 1 Hz | 普通用户 | 低 | 稳定（28 个进程实例） | 实例名含 PID，可关联进程 | 已支持 |
| 显卡名称 / 驱动 / 显存容量 | WMI `Win32_VideoController` + 注册表 `qwMemorySize` | 两块 GPU | 启动时 1 次 | 普通用户 | 低 | 稳定 | WMI `AdapterRAM` 为 32 位会溢出，须用注册表值 | 已支持 |
| Intel 温度 / 频率 / 功耗 | Intel IGCL 等厂商组件 | UHD 620 | — | — | — | — | 本机未安装 IGCL；**需用户确认后才评估** | 未检测 |
| LUID → 显卡名映射 | DXGI `IDXGIFactory::EnumAdapters` | 全部 | 启动时 1 次 | 普通用户 | 低 | **PowerShell 内两种调用均失败（返回空 / 崩溃）** | 需在 .NET 后端进程内单独验证 | 读取失败 |
| SSD 实时读 / 写速率、IOPS、活动时间、响应时间、队列长度 | PDH `PhysicalDisk(*)` | 磁盘 0（NVMe） | 1 Hz | 普通用户 | 低 | 稳定 | 实例名含盘符，需解析磁盘编号 | 已支持 |
| SSD 健康信息 | `Get-StorageReliabilityCounter` | 磁盘 0 | 低频（如 1 分钟） | **可能需管理员** | 中（CIM 调用） | 本次非管理员读取失败 | 需管理员身份复核 | 读取失败 |
| SSD SMART | WMI `MSStorageDriver_FailurePredictStatus` | — | — | — | — | — | NVMe 盘无此接口 | 不支持 |
| 内存安装 / 可见 / 保留 | WMI `Win32_PhysicalMemory` + `Win32_OperatingSystem` | 全部 | 启动时 1 次 | 普通用户 | 低 | 稳定：安装 8 GB，可见 7.85 GB，保留 154 MB | — | 已支持 |
| 内存提交 / 缓存 / 分页 / 缺页 / 页面文件 | PDH `Memory` + `Paging File` 计数器、WMI `Win32_PageFileUsage` | 全部 | 1 Hz | 普通用户 | 低（一次多路径查询） | 稳定（11 项全部读到） | — | 已支持 |

## 3. 两块 GPU 独立能力分析

### NVIDIA GeForce MX250（驱动 32.0.15.8228，2026-01-20）
- **能稳定拿到**：核心利用率、显存已用 / 总量（2.00 GB，注册表精确值）、GPU 温度（实测 53 °C）、核心 / 显存频率（936 / 3003 MHz）。来源是驱动自带的官方接口，普通用户即可。
- **拿不到**：实时功耗（驱动返回 N/A，属硬件 / 驱动限制，不是读取失败）。
- **Phase 2 要做的事**：把 `nvidia-smi` 进程调用改为进程内 `nvml.dll` 调用（文件已在系统里，不装任何东西），否则 1 Hz 采样开销不可接受。此项需先做验证 spike。
- **补充路径**：Windows GPU 计数器可作为利用率交叉校验，但需要先解决 LUID 映射（见下）。

### Intel UHD Graphics 620（驱动 31.0.101.2140，2025-11-05）
- **能稳定拿到**：设备信息、驱动版本；Windows GPU 计数器按 LUID 提供引擎利用率和共享显存使用（实测某 LUID 共享使用 408 MB，符合集显特征，但**这是推断，不是映射结果**）。
- **拿不到（当前环境）**：温度、核心频率、功耗。Windows 不提供，Intel 厂商组件（IGCL）本机未安装。
- **关键区别**：集显没有独立显存，注册表 `qwMemorySize` 为空属正常；它使用共享系统内存，**不能把共享显存当作独立显存展示**。
- **Phase 2 要做的事**：先解决 LUID 映射，才能把计数器数值标到"UHD 620"名下。Intel 遥测是否接入，交由用户决定是否安装 IGCL。

### 公共阻塞项：LUID → 显卡名映射
Windows GPU 计数器实例名形如 `luid_0x00000000_0x0001062e_phys_0_eng_0_engtype_3D`，需要 DXGI 把 LUID 翻译成显卡名。探测脚本在 PowerShell 内两种调用方式都失败（一种返回空，一种导致宿主进程崩溃，已从脚本移除）。Phase 2 需在 .NET 后端（C#）内单独验证，这是 Phase 2 GPU 模块的**前置风险**。

## 4. 资源开销评估

| 来源 | 实测 | 对 Phase 2 的含义 |
|---|---|---|
| 本探测脚本总耗时 | 62.8 s | 大头是每个速率计数器串行采样 2 次（每次 1 s）；这是探测脚本的一次性成本，不是常驻成本 |
| CPU 区 | 15.1 s | 3 个速率计数器串行 |
| SSD 区 | 17.8 s | 6 个速率计数器串行 |
| 内存区 | 23.4 s | 11 个计数器串行 |
| `nvidia-smi` 单次 | 319–342 ms | 进程启动开销；常驻采样应改用进程内 NVML |
| WMI 查询（型号、内存条、显卡） | 数十至数百毫秒 | 静态信息，启动时读一次并缓存 |
| PDH 计数器 | 单次查询毫秒级 | **常驻方案**：把所有计数器路径合并成一次查询，每秒 1 次，预计总开销 < 5% 单核、内存增量 < 10 MB（需在开发阶段实测确认） |

## 5. Phase 2 开发方案（分四个独立模块，每个模块可单独验收、可单独回退）

所有模块遵守：不改变现有 API 结构（只新增字段或新增端点）、不改变 127.0.0.1 监听、不改前端现有布局（只新增面板）、不引入依赖除非用户确认。

| 模块 | 内容 | 新增依赖 | 风险 | 建议顺序 |
|---|---|---|---|---|
| **2A — SSD 性能 + 内存深度** | PDH `PhysicalDisk` 7 项 + `Memory` 11 项，单次合并查询，1 Hz | 无 | 低。数据已验证可读 | 第一步 |
| **2B — NVIDIA 遥测（NVML 进程内）** | 先做 1 天验证 spike：C# P/Invoke `nvml.dll`，对比 `nvidia-smi` 数值；通过后接入利用率 / 显存 / 温度 / 频率 | 无（用系统已有 DLL，自写绑定） | 中。spike 失败则退回 `nvidia-smi` 0.5 Hz 方案 | 第二步 |
| **2C — GPU 计数器归属（DXGI）** | 先做验证 spike：.NET 内 `IDXGIFactory::EnumAdapters` 取 LUID，与计数器实例比对；通过后接入两块 GPU 的引擎利用率 / 显存，以及进程级显存 | 无 | **高**。PowerShell 内已失败一次，可能需要在独立线程 / MTA 下调用 | 第三步，spike 失败则 GPU 计数器整体标记"部分支持"不上线 |
| **2D — 硬件能力面板** | 后端提供 `/api/capabilities`（启动时读一次能力 JSON）；前端新增独立「硬件能力」区域 | 无 | 低 | 与 2A 并行 |
| 延后（需用户决定） | Intel 温度 / 频率 / 功耗（需 IGCL）；SSD 健康（需管理员）；CPU 核心温度（需管理员 ACPI 或厂商接口） | 见第 7 节 | — | 验收后逐项确认 |

### 采样频率建议
- CPU / 内存 / SSD / GPU 计数器：1 Hz（与 Phase 1 刷新一致）。
- NVIDIA NVML：1 Hz；若退回 `nvidia-smi`：0.5 Hz。
- 静态信息（型号、驱动、容量）：启动时一次。

### 「硬件能力」前端面板设计（只设计，本阶段不实现）
- 位置：现有六张卡片之后，新增一行独立面板，不改现有布局。
- 结构：CPU / NVIDIA MX250 / Intel UHD 620 / SSD / 内存 五个分组，每分组列出：基础信息一行 + 各能力状态徽标。
- 状态徽标六种，严格区分：已支持（绿）/ 部分支持（黄）/ 不支持（灰）/ 未检测（蓝）/ 权限不足（橙）/ 读取失败（红）。**「未检测」不得显示为「不支持」。**
- 数据来源：`/api/capabilities`，由后端在启动时读取 `reports/Phase2-Hardware-Capabilities.json` 或运行时等价探测生成。

## 6. 依赖安装建议（仅建议，不自动安装）

| 依赖 | 用途 | 是否必须 | 建议 |
|---|---|---|---|
| Intel IGCL / Intel 显卡驱动附带组件 | UHD 620 温度 / 频率 / 功耗 | 否 | 仅当用户明确需要集显遥测时再评估；安装前确认来源为 Intel 官方 |
| 第三方 NuGet（NVML / DXGI 封装） | 简化绑定 | 否 | **不建议**：`nvml.dll` 与 DXGI 均可自写 P/Invoke，零依赖即可完成 |
| 管理员运行 | SSD 健康、ACPI 温度 | 否 | 不建议常驻管理员；如需这些指标，考虑一次性提权采集或单独的"深度检测"操作 |

## 7. 需要用户确认的事项

1. 是否接受按 2A → 2B → 2C → 2D 的顺序推进（每步单独验收）。
2. 是否为 UHD 620 遥测安装 Intel 官方组件（否则集显只展示设备信息 + Windows 计数器）。
3. 是否允许以管理员身份做一次性复核：SSD 健康信息、ACPI 热区温度。
4. GPU 计数器 LUID 映射 spike 若在 .NET 内也失败，是否接受"GPU 引擎数据不按显卡归属"的降级方案。
