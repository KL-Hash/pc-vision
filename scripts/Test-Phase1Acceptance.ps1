# PC Vision Phase 1 数据完整性验收（只读）
# 对比 /api/metrics 与 Windows 自身数据，并持续采样检验刷新稳定性。
param(
    [int]$DurationSeconds = 300,
    [int]$IntervalSeconds = 1,
    [string]$BaseUrl = "http://127.0.0.1:5088"
)
$ErrorActionPreference = "Continue"
$fail = 0
function Pass($msg) { Write-Host "  [PASS] $msg" -ForegroundColor Green }
function Fail($msg) { Write-Host "  [FAIL] $msg" -ForegroundColor Red; $script:fail++ }
function Warn($msg) { Write-Host "  [WARN] $msg" -ForegroundColor Yellow }
function Section($title) { Write-Host "`n== $title ==" -ForegroundColor Cyan }

Write-Host "`n========== PC Vision Phase 1 数据验收 ==========" -ForegroundColor Cyan

Section "[0] API 健康"
try {
    $health = Invoke-RestMethod "$BaseUrl/api/health" -TimeoutSec 10
    if ($health.status -eq "ok") { Pass "health status=ok app=$($health.app) v$($health.version)" }
    else { Fail "health 返回异常: $($health | ConvertTo-Json -Compress)" }
} catch { Fail "API 不可达: $($_.Exception.Message)"; Write-Host "`n验收中止。" -ForegroundColor Red; exit 1 }

Section "[1] 监听地址（仅本机）"
$listeners = Get-NetTCPConnection -LocalPort 5088 -State Listen -ErrorAction SilentlyContinue
$external = $listeners | Where-Object { $_.LocalAddress -notin @("127.0.0.1", "::1") }
if ($listeners -and -not $external) { Pass "5088 仅监听 $($listeners.LocalAddress -join ',')" }
else { Fail "存在非本机监听: $($external.LocalAddress -join ',')" }

$data = Invoke-RestMethod "$BaseUrl/api/metrics" -TimeoutSec 15

Section "[2] 磁盘完整性（对照 Win32_LogicalDisk）"
$osDisks = Get-CimInstance Win32_LogicalDisk -Filter "DriveType=3"
foreach ($d in $osDisks) {
    $letter = $d.DeviceID
    $vol = $data.disks | Where-Object { $_.name -eq "$letter\" }
    if (-not $vol) { Fail "$letter 未出现在 API 中"; continue }
    $sizeDiffGB = [math]::Abs($vol.totalBytes - $d.Size) / 1GB
    $freeDiffGB = [math]::Abs($vol.freeBytes - $d.FreeSpace) / 1GB
    if ($sizeDiffGB -lt 0.01 -and $freeDiffGB -lt 0.5) {
        Pass ("{0} {1}  total={2:N1}GB free={3:N1}GB used={4:N1}% (与系统一致)" -f $letter, $vol.label, ($vol.totalBytes/1GB), ($vol.freeBytes/1GB), $vol.usagePercent)
    } else { Fail ("{0} 与系统不一致: API total={1:N1}GB/sys={2:N1}GB, API free={3:N1}GB/sys={4:N1}GB" -f $letter, ($vol.totalBytes/1GB), ($d.Size/1GB), ($vol.freeBytes/1GB), ($d.FreeSpace/1GB)) }
}
$extra = $data.disks | Where-Object { $osDisks.DeviceID -notcontains $_.name.TrimEnd('\') }
if ($extra) { Warn "API 多出系统未列出的卷: $($extra.name -join ', ')" } else { Pass "无多余/缺失卷，共 $($data.disks.Count) 个" }

Section "[3] GPU 硬件识别（对照 Win32_VideoController）"
$osGpus = (Get-CimInstance Win32_VideoController).Name
foreach ($g in $osGpus) {
    if ($data.hardware.gpus.name -contains $g) { Pass "识别: $g" } else { Fail "未识别: $g" }
}
if ($data.hardware.gpus.Count -eq $osGpus.Count) { Pass "GPU 数量一致 ($($osGpus.Count))" } else { Fail "GPU 数量不一致: API=$($data.hardware.gpus.Count) sys=$($osGpus.Count)" }
if ($data.hardware.cpuName) { Pass "CPU 识别: $($data.hardware.cpuName)" } else { Fail "CPU 名称缺失" }

Section "[4] 网络完整性（对照 Get-NetAdapter）"
$upAdapters = Get-NetAdapter | Where-Object Status -eq "Up"
$dupGroups = $data.network | Group-Object { $_.totalReceivedBytes } | Where-Object { $_.Count -gt 1 -and $_.Name -ne "0" }
$realIfaces = $data.network | Where-Object { $upAdapters.InterfaceDescription -contains $_.description }
foreach ($n in $realIfaces) {
    $sysIp = (Get-NetIPAddress -InterfaceAlias $n.name -AddressFamily IPv4 -ErrorAction SilentlyContinue).IPAddress
    $ipOk = if ($sysIp) { $sysIp -contains $n.ipv4 } else { -not $n.ipv4 }
    $typeOk = $n.receivedBytesPerSec -is [double] -or $n.receivedBytesPerSec -is [long] -or $n.receivedBytesPerSec -is [int64]
    if ($ipOk -and $typeOk) { Pass ("{0}  ip={1}  type={2}  ↓{3} B/s ↑{4} B/s" -f $n.name, ($n.ipv4 ?? '无'), $n.type, $n.receivedBytesPerSec, $n.sentBytesPerSec) }
    else { Fail ("{0} ip 不一致 (API={1} sys={2})" -f $n.name, $n.ipv4, ($sysIp -join ',')) }
}
$filterIfaces = $data.network | Where-Object { $upAdapters.InterfaceDescription -notcontains $_.description }
if ($filterIfaces) { Warn "API 含虚拟过滤接口（计数与物理网卡重复，前端求和会重复统计）: $(($filterIfaces | ForEach-Object { $_.name }) -join ' | ')" } else { Pass "无重复计数的过滤接口" }
if ($dupGroups) { Warn "检测到计数完全相同的接口组: $(($dupGroups | ForEach-Object { ($_.Group.name -join ' = ') }) -join '; ')" }

Section "[5] 进程完整性"
$procs = @($data.processes)
$liveCount = 0
foreach ($p in $procs) { if (Get-Process -Id $p.pid -ErrorAction SilentlyContinue) { $liveCount++ } }
if ($liveCount -eq $procs.Count) { Pass "全部 $($procs.Count) 个 PID 均有效" } else { Fail "$($procs.Count - $liveCount) 个 PID 在系统中不存在" }
$sorted = $true
for ($i = 1; $i -lt $procs.Count; $i++) { if ($procs[$i].workingSetBytes -gt $procs[$i-1].workingSetBytes) { $sorted = $false; break } }
if ($sorted) { Pass "按内存从高到低排序正确 (首位 $($procs[0].name) $([math]::Round($procs[0].workingSetBytes/1MB,1))MB)" } else { Fail "排序错误" }
$zeroWs = $procs | Where-Object { $_.workingSetBytes -le 0 }
if (-not $zeroWs) { Pass "无空/零内存值" } else { Fail "$($zeroWs.Count) 个进程内存为 0: $($zeroWs.name -join ',')" }
$unknown = $procs | Where-Object { $_.name -eq "unknown" }
if (-not $unknown) { Pass "进程名均可读" } else { Warn "$($unknown.Count) 个进程名为 unknown（可能受保护进程）" }
$sysTop = Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 3
Pass ("系统 Top3 内存: " + (($sysTop | ForEach-Object { "$($_.Name) $([math]::Round($_.WorkingSet64/1MB,1))MB" }) -join ', '))

Section "[6] CPU / 内存 对照"
$cnt = (Get-Counter '\Processor(_Total)\% Processor Time' -SampleInterval 1 -MaxSamples 3).CounterSamples.CookedValue
$sysCpu = [math]::Round(($cnt | Measure-Object -Average).Average, 1)
$d2 = Invoke-RestMethod "$BaseUrl/api/metrics" -TimeoutSec 15
$apiCpu = $d2.cpu.usagePercent
if ($null -eq $apiCpu) { Fail "CPU 使用率为 null" }
elseif ([math]::Abs($apiCpu - $sysCpu) -le 20) { Pass "API CPU=$apiCpu%  系统≈$sysCpu% (差值在采样误差内)" }
else { Warn "API CPU=$apiCpu% 与系统 $sysCpu% 差异较大，需人工复核" }
$osMem = Get-CimInstance Win32_OperatingSystem
$sysUsedGB = [math]::Round(($osMem.TotalVisibleMemorySize - $osMem.FreePhysicalMemory) / 1MB, 2)
$sysTotGB = [math]::Round($osMem.TotalVisibleMemorySize / 1MB, 2)
$apiUsedGB = [math]::Round($d2.memory.usedBytes / 1GB, 2)
$apiTotGB = [math]::Round($d2.memory.totalBytes / 1GB, 2)
if ([math]::Abs($apiTotGB - $sysTotGB) -lt 0.05 -and [math]::Abs($apiUsedGB - $sysUsedGB) -lt 0.3) {
    Pass "内存 API=$apiUsedGB/$apiTotGB GB  系统=$sysUsedGB/$sysTotGB GB"
} else { Fail "内存不一致: API=$apiUsedGB/$apiTotGB GB 系统=$sysUsedGB/$sysTotGB GB" }

Section "[7] 刷新稳定性（采样 $DurationSeconds 秒，间隔 $IntervalSeconds 秒）"
$samples = @()
$errors = 0
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt $DurationSeconds) {
    try { $samples += Invoke-RestMethod "$BaseUrl/api/metrics" -TimeoutSec 10 }
    catch { $errors++ }
    Start-Sleep -Seconds $IntervalSeconds
}
$sw.Stop()
if ($errors -eq 0) { Pass "$($samples.Count) 次请求全部成功，无超时/报错" } else { Fail "$errors 次请求失败" }
$ts = $samples.timestamp
$tsAdvanced = $true
for ($i = 1; $i -lt $ts.Count; $i++) { if ([datetime]$ts[$i] -le [datetime]$ts[$i-1]) { $tsAdvanced = $false; break } }
if ($tsAdvanced) { Pass "时间戳严格递增，刷新间隔 ≈ $([math]::Round((([datetime]$ts[-1] - [datetime]$ts[0]).TotalSeconds / ($ts.Count - 1)), 2)) 秒" } else { Fail "时间戳未递增" }
$cpuVals = $samples | ForEach-Object { $_.cpu.usagePercent } | Where-Object { $null -ne $_ }
$cpuDistinct = ($cpuVals | Select-Object -Unique).Count
if ($cpuVals.Count -eq $samples.Count) { Pass "CPU 使用率每次均有值 ($($cpuVals.Count)/$($samples.Count))" } else { Warn "CPU 有 $($samples.Count - $cpuVals.Count) 次为 null（仅首次采样允许）" }
if ($cpuDistinct -gt 3) { Pass "CPU 数值持续变化（$cpuDistinct 个不同值，范围 $([math]::Round(($cpuVals | Measure-Object -Minimum).Minimum,1))%~$([math]::Round(($cpuVals | Measure-Object -Maximum).Maximum,1))%）" } else { Fail "CPU 数值几乎不变（$cpuDistinct 个不同值）" }
$memVals = $samples | ForEach-Object { $_.memory.usedBytes }
$memDistinct = ($memVals | Select-Object -Unique).Count
if ($memDistinct -gt 3) { Pass "内存持续刷新（$memDistinct 个不同值，波动 $([math]::Round((($memVals | Measure-Object -Maximum).Maximum - ($memVals | Measure-Object -Minimum).Minimum)/1MB,1)) MB）" } else { Fail "内存数值几乎不变" }
$netSum = $samples | ForEach-Object { ($_.network | Where-Object { $_.name -eq 'WLAN' } | Measure-Object -Property receivedBytesPerSec, sentBytesPerSec -Sum).Sum }
$netDistinct = ($netSum | Select-Object -Unique).Count
if ($netDistinct -gt 1) { Pass "WLAN 流量随活动变化（$netDistinct 个不同值）" } else { Warn "采样期间 WLAN 流量恒定（可能确实无网络活动）" }
$diskCounts = $samples | ForEach-Object { $_.disks.Count } | Select-Object -Unique
if ($diskCounts.Count -eq 1) { Pass "磁盘数量全程稳定 ($($diskCounts[0]) 个)" } else { Fail "磁盘数量变化: $($diskCounts -join ',')" }
$gpuCounts = $samples | ForEach-Object { $_.hardware.gpus.Count } | Select-Object -Unique
if ($gpuCounts.Count -eq 1) { Pass "GPU 清单全程稳定 ($($gpuCounts[0]) 块)" } else { Fail "GPU 数量变化" }
$procCounts = $samples | ForEach-Object { $_.processes.Count }
Pass "进程列表数量范围 $(($procCounts | Measure-Object -Minimum).Minimum)~$(($procCounts | Measure-Object -Maximum).Maximum)"
$stillUp = (Invoke-RestMethod "$BaseUrl/api/health" -TimeoutSec 10).status
if ($stillUp -eq "ok") { Pass "采样结束后后端仍正常运行" } else { Fail "采样结束后后端异常" }

Section "验收结论"
if ($fail -eq 0) { Write-Host "  全部检查项通过（$DurationSeconds 秒稳定性采样）。" -ForegroundColor Green }
else { Write-Host "  $fail 项未通过，见上方 [FAIL]。" -ForegroundColor Red }
Write-Host "`n========== 检查结束 ==========" -ForegroundColor Green
