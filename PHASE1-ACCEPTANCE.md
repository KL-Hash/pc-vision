# PC Vision v0.1.0 — Phase 1 验收记录

- 验收日期：2026-12-27
- 版本：v0.1.0（Phase 1 starter + 验收期修复）
- 基线标签：`v0.1.0-phase1-accepted`
- 结论：**通过**。Phase 2 开发不得直接修改本基线；需要变更时从此标签拉分支。

## 1. 验收环境

| 项目 | 值 |
|---|---|
| 操作系统 | Windows 11 专业工作站版 10.0.26300 x64 |
| CPU | Intel Core i5-8265U（4 核 8 线程） |
| 内存 | 7.85 GB |
| GPU | NVIDIA GeForce MX250（驱动 32.0.15.8228）、Intel UHD Graphics 620（驱动 31.0.101.2140） |
| 磁盘 | ZHITAI Ti600 4TB；分区 C: 300 GB、D: 300 GB、E: 705.8 GB、F: 2 TB |
| .NET SDK | 10.0.405（本次通过 winget 安装 Microsoft.DotNet.SDK.10） |
| Node.js / npm | v22.23.2 / 10.9.8 |
| 后端地址 | http://127.0.0.1:5088（仅本机监听） |
| 前端地址 | Vite 开发服务器 http://localhost:5173 |

## 2. 验收结果

| 验收项 | 结果 | 证据 |
|---|---|---|
| API 数据结构完整 | 通过 | `/api/health` 返回 `status=ok`；`/api/metrics` 含 cpu / memory / network / disks / processes / hardware |
| 磁盘 C、D、E、F 完整 | 通过 | 四个卷的总容量、剩余空间与 `Win32_LogicalDisk` 逐项一致，无多余卷 |
| GPU 硬件识别 | 通过 | 两块 GPU 均识别，5 分钟内数量稳定 |
| CPU 持续更新 | 通过 | 282 次采样无空值，187 个不同值；同时间窗口对照系统计数器，4/5 样本差值 < 1 个百分点 |
| 内存持续更新 | 通过 | 7.37 / 7.85 GB 与系统一致，5 分钟内波动 183 MB |
| 网络上下行合理 | 通过（修复后） | 3 个真实网卡（WLAN、VMnet1、VMnet8）IP 与系统一致，速率随活动变化 |
| 进程列表与排序 | 通过 | 20 个 PID 全部有效，按内存严格降序，无空值 |
| 前后端数据一致 | 通过 | 前端字段与 API 一一对应；Vite 下发代码确认不再截断磁盘 |
| 仅监听 127.0.0.1 | 通过 | 5088 端口仅有 127.0.0.1 监听 |
| 5 分钟稳定性 | 通过 | 300 秒 282 次请求零失败，刷新间隔 ≈ 1.06 秒，结束后后端正常 |

原始输出见 `Phase1-Acceptance-Report.txt`；复测命令：

```powershell
.\scripts\Test-Phase1Acceptance.ps1            # 默认 5 分钟
.\scripts\Test-Phase1Acceptance.ps1 -DurationSeconds 60   # 快速复测
```

## 3. 验收期修复清单

| 文件 | 问题 | 修复 |
|---|---|---|
| `frontend/src/App.tsx` | STORAGE 卡片 `disks.slice(0,3)` 写死只渲染 3 个卷，F 盘不显示 | 去掉截断，遍历全部卷 |
| `frontend/src/App.tsx` | `cpu` 变量类型 `number \| null \| undefined` 传入 `Meter` 组件，`npm run build` 失败（原包自带） | 补 `?? null` |
| `backend/PCVision.Api/Program.cs` | `ReadNetwork` 把 WFP / QoS 轻量过滤驱动接口当成网卡返回，其计数与物理网卡相同，前端求和后网速约放大 6 倍 | 跳过无单播地址的接口 |

## 4. 已知限制（Phase 1 范围内，不视为缺陷）

- GPU 仅为硬件清单识别，不含利用率 / 显存 / 温度。
- 网络速率基于 `GetIPv4Statistics`，IPv6 流量未计入。
- 网络速率为网卡聚合值，无进程级归因。
- 磁盘仅容量信息，无 per-process 文件 I/O。
- 进程 CPU 为尽力估算，进程首次采样时为空。
- API 仅面向本机开发，未做身份认证；不得改为 `0.0.0.0` 监听。
- 非安装包、非 Windows 服务；无需管理员权限运行。

## 5. 回退方式

```powershell
git checkout v0.1.0-phase1-accepted
# 或从此基线开新分支做 Phase 2
git checkout -b phase2 v0.1.0-phase1-accepted
```

完整源码备份（不含 node_modules / bin / obj / dist）：`F:\备份\PC Vision\<时间戳>\`。
