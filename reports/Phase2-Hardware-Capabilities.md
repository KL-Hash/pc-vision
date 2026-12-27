# PC Vision — Phase 2 硬件能力探测报告

- 探测时间：2026-12-27 12:00:27（本机时间）
- 环境：Microsoft Windows 11 专业工作站版 26300 AMD64；PowerShell 7.6.4 (pwsh)；管理员权限：False
- 探测方式：只读。未安装软件、未修改注册表/服务/电源计划/GPU 设置、未启用 ETW、未上传任何数据。
- 脚本：`scripts/Check-HardwareCapabilities.ps1` v1.0.0；总耗时 62787 ms

## 状态说明

| 状态 | 含义 |
|---|---|
| 已支持 | 真实读取到有效数据 |
| 部分支持 | 可读但受限（如仅相对值、无法归属、字段缺失） |
| 不支持 | 系统/驱动未提供该接口 |
| 未检测 | 需管理员权限或第三方组件，本脚本不安装/不提权，未实测 |
| 权限不足 | 需要管理员权限 |
| 读取失败 | 接口存在但本次读取出错 |

## 各区域探测耗时（资源开销参考）

| 区域 | 耗时 (ms) |
|---|---|
| CPU | 15899 |
| GPU 公共 | 5356 |
| GPU NVIDIA MX250 | 389 |
| GPU Intel UHD 620 | 0 |
| SSD | 17546 |
| 内存 | 23340 |

## CPU

| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |
|---|---|---|---|---|---|---|---|
| 型号 / 厂商 / 架构 | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz / GenuineIntel / x64 |  | WMI Win32_Processor | 普通用户 |  |
| 物理核心 / 逻辑处理器 | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | 4 核 / 8 线程 |  | WMI Win32_Processor | 普通用户 |  |
| 标称主频 | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | 1.8 | GHz | WMI Win32_Processor.MaxClockSpeed | 普通用户 |  |
| 每核心实时使用率 | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | 8 个逻辑核心实例，如 0,0=18.6%, 0,1=27.8% |  | PDH \Processor Information(*)\% Processor Time | 普通用户 |  |
| 当前处理器频率（总体） | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | 1600 | MHz | PDH \Processor Information(_Total)\Processor Frequency | 普通用户 | 按 _Total 聚合 |
| 处理器性能（相对标称频率的百分比，总体） | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | 139.9 | % | PDH \Processor Information(_Total)\% Processor Performance | 普通用户 | 反映频率 Scaling，不是绝对 MHz |
| 每核心频率（相对百分比） | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | 8 个实例 |  | PDH \Processor Information(*)\% Processor Performance | 普通用户 | 仅相对值；Windows 无每核心绝对 MHz 计数器 |
| 温度（ACPI 热区 MSAcpi_ThermalZoneTemperature） | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 权限不足 |  | °C | WMI root\wmi MSAcpi_ThermalZoneTemperature | 普通用户 | 拒绝访问  |
| 温度（Thermal Zone Information 计数器） | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 部分支持 | \_tz.tz00=26.9 | °C | PDH \Thermal Zone Information(*)\Temperature | 普通用户 | ACPI 热区温度，不等于 CPU 核心温度；若数值长期不变则为固件静态值 |
| CPU 实时功耗 / 功率限制 | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 不支持 |  | W | PDH Processor Information 集合扫描 | 普通用户 | Windows 原生无 CPU 功率计数器；需厂商接口（本机未检测到） |
| Windows 原生性能计数器（Processor Information 集合） | Intel(R) Core(TM) i5-8265U CPU @ 1.60GHz | 已支持 | Processor Information(29 条) |  | PDH Get-Counter -ListSet | 普通用户 |  |

## GPU

| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |
|---|---|---|---|---|---|---|---|
| DXGI 适配器枚举（名称 / LUID / 显存上限） | 公共 | 读取失败 |  |  | DXGI（本脚本已移除调用） | 普通用户 | 探测中两种调用方式均失败（返回空 / 宿主进程崩溃），为保证脚本安全已移除；LUID→显卡名映射需在 Phase 2 于 .NET 后端内验证 |
| Windows GPU 引擎利用率计数器（按适配器 / 引擎类型） | 公共 | 已支持 | luid_0x00000000_0x00010964: 无活动引擎; 专用=0 B 共享=8.0 KB \| luid_0x00000000_0x000109b2: 无活动引擎; 专用=0 B 共享=256.0 KB \| luid_0x00000000_0x0001062e: 无活动引擎; 专用=0 B 共享=534.2 MB | % | PDH \GPU Engine(*)\Utilization Percentage | 普通用户 | 需 DXGI 的 LUID 把计数器实例映射到显卡；采样间隔建议 ≥ 1 秒 |
| Windows GPU 适配器显存计数器（专用 / 共享） | 公共 | 已支持 | luid_0x00000000_0x00010964: 无活动引擎; 专用=0 B 共享=8.0 KB \| luid_0x00000000_0x000109b2: 无活动引擎; 专用=0 B 共享=256.0 KB \| luid_0x00000000_0x0001062e: 无活动引擎; 专用=0 B 共享=534.2 MB |  | PDH \GPU Adapter Memory(*)\Dedicated Usage / Shared Usage | 普通用户 | 专用 = 独立显存；共享 = 从系统内存借用。两者不可混为一谈 |
| Windows GPU 进程级显存计数器 | 公共 | 已支持 | 27 个进程实例 |  | PDH \GPU Process Memory(*)\Dedicated Usage | 普通用户 | 实例名含 PID，可关联到进程（Phase 2 后续） |

## GPU NVIDIA MX250

| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |
|---|---|---|---|---|---|---|---|
| 设备状态 / 驱动版本 / 驱动日期 | NVIDIA GeForce MX250 | 已支持 | OK; 驱动 32.0.15.8228; 日期 2026-01-20 |  | WMI Win32_VideoController + 注册表显示适配器类(.NET Registry API) | 普通用户 |  |
| 显存容量（注册表 qwMemorySize，64 位精确值） | NVIDIA GeForce MX250 | 已支持 | 2.00 GB |  | 注册表 HardwareInformation.qwMemorySize | 普通用户 | WMI AdapterRAM 为 32 位字段，本机报告 2147483648，超过 4GB 会溢出 |
| GPU 引擎利用率（Windows 计数器，经 LUID 归属） | NVIDIA GeForce MX250 | 部分支持 |  | % | PDH GPU Engine（按 LUID 分组） | 普通用户 | 计数器可用，但本机未建立 LUID→显卡名映射（见 DXGI 项），暂不能把数值归属到此显卡 |
| 显存已用（Windows 计数器：专用 / 共享） | NVIDIA GeForce MX250 | 部分支持 |  |  | PDH GPU Adapter Memory（按 LUID 分组） | 普通用户 | 计数器可用，但未建立 LUID→显卡名映射，暂不能归属到此显卡 |
| NVIDIA 官方监控接口存在性（nvidia-smi / nvml.dll） | NVIDIA GeForce MX250 | 已支持 | nvidia-smi=C:\Windows\System32\nvidia-smi.exe; nvml.dll=True |  | 文件存在性检查 | 普通用户 |  |
| GPU 核心利用率 | NVIDIA GeForce MX250 | 已支持 | 0 | % | nvidia-smi --query-gpu (单次调用 352 ms) | 普通用户 |  |
| 显存已用 / 总量 | NVIDIA GeForce MX250 | 已支持 | 0 B / 2.00 GB |  | nvidia-smi --query-gpu (单次调用 352 ms) | 普通用户 |  |
| GPU 温度 | NVIDIA GeForce MX250 | 已支持 | 54 | °C | nvidia-smi --query-gpu (单次调用 352 ms) | 普通用户 |  |
| GPU 核心频率 / 显存频率 | NVIDIA GeForce MX250 | 已支持 | 936 / 3003 | MHz | nvidia-smi --query-gpu (单次调用 352 ms) | 普通用户 |  |
| GPU 实时功耗 / 功耗上限 | NVIDIA GeForce MX250 | 部分支持 | [N/A] / [N/A] | W | nvidia-smi --query-gpu (单次调用 352 ms) | 普通用户 | 驱动对该卡返回 N/A：此硬件/驱动组合不暴露功耗，不是读取失败 |

## GPU Intel UHD 620

| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |
|---|---|---|---|---|---|---|---|
| 设备状态 / 驱动版本 / 驱动日期 | Intel(R) UHD Graphics 620 | 已支持 | OK; 驱动 31.0.101.2140; 日期 2025-11-05 |  | WMI Win32_VideoController + 注册表显示适配器类(.NET Registry API) | 普通用户 |  |
| 显存容量（注册表 qwMemorySize，64 位精确值） | Intel(R) UHD Graphics 620 | 不支持 |  |  | 注册表 HardwareInformation.qwMemorySize | 普通用户 | 注册表未提供该值（集显通常不写此字段） |
| GPU 引擎利用率（Windows 计数器，经 LUID 归属） | Intel(R) UHD Graphics 620 | 部分支持 |  | % | PDH GPU Engine（按 LUID 分组） | 普通用户 | 计数器可用，但本机未建立 LUID→显卡名映射（见 DXGI 项），暂不能把数值归属到此显卡 |
| 显存已用（Windows 计数器：专用 / 共享） | Intel(R) UHD Graphics 620 | 部分支持 |  |  | PDH GPU Adapter Memory（按 LUID 分组） | 普通用户 | 计数器可用，但未建立 LUID→显卡名映射，暂不能归属到此显卡 |
| GPU 引擎利用率（3D / 视频编解码等，Windows 计数器） | Intel(R) UHD Graphics 620 | 部分支持 | 见上方计数器结果 | % | PDH GPU Engine（Windows 自带） | 普通用户 | Intel 集显引擎类型含 3D / VideoDecode / VideoEncode 等 |
| Intel 官方监控接口（IGCL / Intel Graphics Command Center SDK） | Intel(R) UHD Graphics 620 | 未检测 |  |  | 文件/程序存在性检查 | 普通用户 | 本机未检测到 IGCL 运行库；如需 GPU 温度 / 频率 / 功耗，需用户确认后安装 Intel 官方组件，本脚本不安装 |
| GPU 温度 / 核心频率 / 功耗 | Intel(R) UHD Graphics 620 | 未检测 |  |  | Windows 原生无此数据 | 普通用户 | Windows GPU 计数器不提供温度、频率、功耗；Intel 侧需厂商接口（见上） |

## SSD

| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |
|---|---|---|---|---|---|---|---|
| 物理磁盘清单（型号 / 接口 / 固件 / 健康 / 序列号已脱敏） | ZHITAI Ti600 4TB | 已支持 | ZHITAI Ti600 4TB [NVMe/SSD] 3,726.02 GB 固件 ZTA23004 健康=Healthy 序列号 已脱敏(长度 40) |  | Storage cmdlet Get-PhysicalDisk | 普通用户 |  |
| 物理磁盘 → 分区 → 盘符对应关系 | 全部 | 已支持 | 磁盘0 → C: 300.00 GB, 磁盘0 → D: 300.00 GB, 磁盘0 → E: 705.81 GB, 磁盘0 → F: 2,000.00 GB |  | Get-Partition / Get-Disk | 普通用户 | Phase 1 的容量监控是逻辑卷级别，与此处的物理磁盘性能是两套指标 |
| 实时读取速度 | 全部 | 已支持 | 磁盘0=496.9 KB/s | B/s | PDH \PhysicalDisk(*)\Disk Read Bytes/sec | 普通用户 | 速率计数器需 ≥ 2 次采样（1 秒） |
| 实时写入速度 | 全部 | 已支持 | 磁盘0=324.6 KB/s | B/s | PDH \PhysicalDisk(*)\Disk Write Bytes/sec | 普通用户 |  |
| IOPS（读 + 写 次数/秒） | 全部 | 已支持 | 磁盘0=138.7 | 次/秒 | PDH \PhysicalDisk(*)\Disk Reads/sec + Disk Writes/sec | 普通用户 |  |
| 磁盘活动时间（% Disk Time） | 全部 | 已支持 | 磁盘0=19.4% | % | PDH \PhysicalDisk(*)\% Disk Time | 普通用户 | 队列长度 >1 时可超过 100% |
| 平均响应时间（读 / 写） | 全部 | 已支持 | 磁盘0 读=0ms 写=1.128ms |  | PDH \PhysicalDisk(*)\Avg. Disk sec/Read + sec/Write | 普通用户 |  |
| 平均磁盘队列长度 | 全部 | 已支持 | 磁盘0=0.07 |  | PDH \PhysicalDisk(*)\Avg. Disk Queue Length | 普通用户 |  |
| 健康信息（Get-StorageReliabilityCounter） | 全部 | 读取失败 |  |  | Storage Get-StorageReliabilityCounter | 普通用户 | 无法从客户端中访问 CIM 资源。；该接口通常需要管理员权限，待用户确认后以管理员身份复核 |
| SMART 故障预测（MSStorageDriver_FailurePredictStatus） | 全部 | 不支持 |  |  | WMI root\wmi MSStorageDriver_FailurePredictStatus | 普通用户 | 不支持  |

## 内存

| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |
|---|---|---|---|---|---|---|---|
| 物理内存实际安装容量（按内存条汇总） | 全部 | 已支持 | 8.00 GB（2 条：4.00 GB @ 2133 MT/s Micron MT52L512M32D2PF-09 \| 4.00 GB @ 2133 MT/s Micron MT52L512M32D2PF-09） |  | WMI Win32_PhysicalMemory | 普通用户 | 序列号未输出 |
| Windows 可见物理内存 / 硬件保留内存 | 全部 | 已支持 | 7.85 GB / 保留 154.3 MB |  | WMI Win32_OperatingSystem.TotalVisibleMemorySize − Win32_PhysicalMemory 汇总 | 普通用户 | 安装容量与可见容量之差为硬件保留（集显共享、固件保留等），不是内存条缺失 |
| 已用 / 可用物理内存 | 全部 | 已支持 | 7.48 GB / 379.8 MB |  | WMI Win32_OperatingSystem | 普通用户 | Phase 1 已使用同一来源 |
| 已提交内存 | 全部 | 已支持 | 11.15 GB | B | PDH \Memory\Committed Bytes | 普通用户 |  |
| 提交上限 | 全部 | 已支持 | 15.35 GB | B | PDH \Memory\Commit Limit | 普通用户 |  |
| 系统缓存 | 全部 | 已支持 | 127.3 MB | B | PDH \Memory\Cache Bytes | 普通用户 |  |
| 备用缓存（普通优先级） | 全部 | 已支持 | 327.9 MB | B | PDH \Memory\Standby Cache Normal Priority Bytes | 普通用户 |  |
| 备用缓存（保留） | 全部 | 已支持 | 8.0 KB | B | PDH \Memory\Standby Cache Reserve Bytes | 普通用户 |  |
| 备用缓存（核心） | 全部 | 已支持 | 0 B | B | PDH \Memory\Standby Cache Core Bytes | 普通用户 |  |
| 已修改页 | 全部 | 已支持 | 20.5 MB | B | PDH \Memory\Modified Page List Bytes | 普通用户 |  |
| 内存分页（Pages/sec） | 全部 | 已支持 | 15.8 | 页/秒 | PDH \Memory\Pages/sec | 普通用户 |  |
| 缺页（Page Faults/sec） | 全部 | 已支持 | 67347.1 | 页/秒 | PDH \Memory\Page Faults/sec | 普通用户 |  |
| 可用内存（Available MBytes） | 全部 | 已支持 | 363 | MB | PDH \Memory\Available MBytes | 普通用户 |  |
| 已提交占比 | 全部 | 已支持 | 72.4 | % | PDH \Memory\% Committed Bytes In Use | 普通用户 |  |
| 页面文件使用（WMI） | 全部 | 已支持 | C:\pagefile.sys 分配=7.50 GB 当前使用=2.65 GB 峰值=2.83 GB |  | WMI Win32_PageFileUsage | 普通用户 |  |
| 页面文件使用率（计数器） | 全部 | 已支持 | 35.4 | % | PDH \Paging File(_Total)\% Usage | 普通用户 |  |

## 说明

- 「已支持」表示本次真实读取到了数据，不代表长期稳定性；采样频率与资源开销需在 Phase 2 方案中验证。
- 「未检测」不等于「不支持」：这类项目需要管理员权限或厂商组件，须由用户确认后再测。
- 本报告对应的原始数据见同目录 ``Phase2-Hardware-Capabilities.json``。

