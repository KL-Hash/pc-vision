# PC Vision Phase 2 · 管理员只读复核报告 —— SSD 健康与温度、ACPI 热区

- 时间：2026-12-27 13:45～13:52，本机
- 脚本：`scripts/Invoke-AdminHardwareReview.ps1`（只读；唯一写操作是把结果 JSON 写到 `reports/`）
- 两轮运行：普通权限 → `Phase2-AdminReview-user.json`；管理员权限（UAC 提权，一次性）→ `Phase2-AdminReview-admin.json`
- 未执行任何写入、修复、驱动更新、注册表或服务修改。提权进程已随脚本结束退出。

## 1. 结论

| 项目 | 普通权限 | 管理员权限 | 结论 |
|---|---|---|---|
| SSD 型号/固件/总线/健康状态 | 可读 | 可读 | 普通权限即可 |
| SSD 温度（Storage Reliability） | 不可读（"无法访问 CIM 资源"） | **可读：51～54 °C，上限 90 °C** | 需管理员 |
| SSD 磨损（Wear） | 不可读 | **可读：0%** | 需管理员 |
| SSD 通电时间 / 读写错误计数 | 不可读 | 可读但本盘全部为 **null** | 该致钛 Ti600 不提供 |
| SMART 预测失败（MSStorageDriver_FailurePredictStatus） | 不支持 | 不支持 | 本机不可用（接口仅支持 SATA 预测） |
| ATA SMART 原始数据（MSStorageDriver_ATAPISmartData） | 不支持 | 不支持 | 仅 SATA，本机为 NVMe |
| ACPI 热区温度 | 拒绝访问 | 可读：TZ00 = 26.9 °C，**三次采样完全相同** | 需管理员，但数值疑似静态占位 |
| Win32_TemperatureProbe | 1 个"数字传感器"，无读数 | 同左 | 无价值 |

## 2. SSD 详情

| 属性 | 值 |
|---|---|
| 型号 | ZHITAI Ti600 4TB（致钛 Ti600） |
| 介质 / 总线 | SSD / NVMe |
| 容量 | 3726.0 GB |
| 固件 | ZTA23004 |
| 健康状态 / 运行状态 | Healthy / OK（两种权限一致） |
| 位置 | PCI Slot 8 : Bus 2 : Device 0 : Function 0 |
| 分区 | 10 个（含 C/D/E/F 与 6 个无盘符分区） |
| 温度 | 51～54 °C（两轮读数不同，是实时值） |
| 温度上限 | 90 °C |
| 磨损 | 0% |
| 通电小时 / 读写错误 / 启停次数 | 本盘未提供（null） |

## 3. ACPI 热区

- 只有一个热区 `ACPI\ThermalZone\TZ00_0`，当前 26.9 °C，主动触发点 71.1 °C，无临界/被动触发点。
- 三次采样（间隔 2 秒）全部 26.9 °C，与 Phase 2 阶段一（数小时前）读到的 26.9 °C 完全相同 → **这是固件静态值，不是真实的实时温度**。
- 结论：ACPI 热区不能作为 CPU/主板温度的可靠来源；本机 CPU 温度目前没有普通或管理员权限下的原生读取途径。

## 4. 对 PC Vision 的含义

1. **可做**：SSD 温度（管理员一次采集后可定时刷新）和磨损值，数据来源明确（Storage Reliability Counter）。
2. **不可做（不伪造）**：SSD 通电时间/错误计数（本盘不提供）、SMART 预测（接口不支持 NVMe）、CPU 温度（ACPI 为静态值）。
3. 权限策略：PC Vision 当前以普通用户运行，不应为了读 SSD 温度而常驻管理员权限。可选方案（均需用户另行批准，本阶段不实施）：
   - a. 提供一个"一次性管理员复核"入口（即本脚本），由用户手动触发，结果写入报告供前端展示"上次复核值 + 时间"；
   - b. 以计划任务方式按低频（如每小时）以最高权限运行本脚本并写入 JSON，后端只读该文件；
   - c. 不做 SSD 温度，只展示健康状态（普通权限可得）。
   推荐 a 或 b，不推荐让后端本身提权。

## 5. 文件

- `scripts/Invoke-AdminHardwareReview.ps1`
- `reports/Phase2-AdminReview-user.json`、`reports/Phase2-AdminReview-admin.json`
- 本报告
