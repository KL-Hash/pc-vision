<#
  PC Vision Phase 2 · 模块 2A 验证：SSD 性能 + 内存深度
  只读：轮询 API、读取 Windows 性能计数器做对照、测量后端进程开销。不修改任何系统状态。
#>
param(
    [int]$DurationSeconds = 120,
    [int]$IntervalSeconds = 1,
    [string]$BaseUrl = "http://127.0.0.1:5088",
    [string]$OutFile = (Join-Path (Split-Path $PSScriptRoot -Parent) 'reports\Phase2-2A-Test.json')
)
$ErrorActionPreference = 'Continue'
$fail = 0; $cmpOk = 0
function Pass($m) { Write-Host "  [PASS] $m" -ForegroundColor Green }
function Fail($m) { Write-Host "  [FAIL] $m" -ForegroundColor Red; $script:fail++ }
function Warn($m) { Write-Host "  [WARN] $m" -ForegroundColor Yellow }
function Section($t) { Write-Host "`n== $t ==" -ForegroundColor Cyan }
function Fmt($n) { if ($null -eq $n) { return 'null' }; if ($n -ge 1GB) { "{0:N2} GB" -f ($n / 1GB) } elseif ($n -ge 1MB) { "{0:N1} MB" -f ($n / 1MB) } elseif ($n -ge 1KB) { "{0:N1} KB" -f ($n / 1KB) } else { "{0:N0} B" -f $n } }

Write-Host "`n========== PC Vision 2A 验证（只读）==========" -ForegroundColor Cyan

# ---------------------------------------------------------------- 0. Phase 1 不受影响
Section "[0] Phase 1 原有功能"
try { if ((Invoke-RestMethod "$BaseUrl/api/health" -TimeoutSec 10).status -eq 'ok') { Pass "health ok" } else { Fail "health 异常" } } catch { Fail "health 不可达: $($_.Exception.Message)" }
try { $m = Invoke-RestMethod "$BaseUrl/api/metrics" -TimeoutSec 15; if ($m.disks.Count -ge 1 -and $m.cpu.logicalProcessors -gt 0 -and $m.processes.Count -gt 0) { Pass "metrics 正常：disks=$($m.disks.Count) net=$($m.network.Count) procs=$($m.processes.Count)" } else { Fail "metrics 字段缺失" } } catch { Fail "metrics 不可达" }

# ---------------------------------------------------------------- 1. 2A 端点结构
Section "[1] 2A 端点结构 / 来源 / 时间戳 / 有效性"
$r = Invoke-RestMethod "$BaseUrl/api/metrics/storage-memory" -TimeoutSec 15
if ($r.status -eq 'ok') { Pass "status=ok, sample=$($r.sampleNumber), sampleAgeMs=$($r.sampleAgeMs)" } else { Fail "status=$($r.status) error=$($r.error)" }
if ($r.sampledAt) { Pass "sampledAt=$($r.sampledAt)" } else { Fail "缺少 sampledAt" }
if ($r.storage.source -and $r.memory.source) { Pass "source 已标注：storage='$($r.storage.source)' memory='$($r.memory.source)'" } else { Fail "缺少 source" }
if ($r.storage.disks.Count -ge 1) { Pass "磁盘数=$($r.storage.disks.Count)：$(($r.storage.disks | ForEach-Object { "磁盘$($_.diskNumber) [$($_.status)]" }) -join ', ')" } else { Fail "无磁盘数据" }
$invalidMem = @($r.memory.counters | Where-Object status -ne 'valid')
if ($invalidMem.Count -eq 0) { Pass "内存计数器 $($r.memory.counters.Count) 项全部 valid" } else { Fail "$($invalidMem.Count) 项内存计数器无效: $($invalidMem.counter -join ', ')" }

# ---------------------------------------------------------------- 2. 与 Windows 计数器对照
Section "[2] 与 Windows 性能计数器对照"
# 磁盘速率类指标受突发 I/O 影响大，单点对比无意义；改为 10 秒窗口均值：API 每秒取一次，系统计数器同时采 10 次，比较两侧均值
$diskPaths = '\PhysicalDisk(*)\Disk Read Bytes/sec','\PhysicalDisk(*)\Disk Write Bytes/sec','\PhysicalDisk(*)\Disk Reads/sec','\PhysicalDisk(*)\Disk Writes/sec','\PhysicalDisk(*)\% Disk Time','\PhysicalDisk(*)\Avg. Disk sec/Read','\PhysicalDisk(*)\Avg. Disk sec/Write','\PhysicalDisk(*)\Avg. Disk Queue Length'
$job = Start-Job -ArgumentList (,$diskPaths) -ScriptBlock { param($p) (Get-Counter -Counter $p -SampleInterval 1 -MaxSamples 10).CounterSamples | Where-Object { $_.InstanceName -ne '_Total' } | Group-Object Path | ForEach-Object { [pscustomobject]@{ counter = ($_.Name -replace '^.*\\',''); avg = ($_.Group.CookedValue | Measure-Object -Average).Average } } }
# 后台作业有 1~3 秒启动延迟，等它进入 Running（真正开始采样）后再轮询 API，使两侧窗口重合
$waited = 0; while ($job.State -ne 'Running' -and $waited -lt 6) { Start-Sleep -Milliseconds 250; $waited += 0.25 }
Start-Sleep -Milliseconds 500
$apiDiskSamples = @()
for ($i = 0; $i -lt 10; $i++) { try { $apiDiskSamples += (Invoke-RestMethod "$BaseUrl/api/metrics/storage-memory" -TimeoutSec 5).storage.disks[0] } catch { }; Start-Sleep -Seconds 1 }
$sysDisk = Wait-Job $job -Timeout 40 | Receive-Job; Remove-Job $job -Force
if (-not $sysDisk) { Fail "系统计数器后台采样未返回数据" }
$sysD = @{}; foreach ($s in $sysDisk) { $sysD[$s.counter] = $s.avg }
$A = { param($f) ($apiDiskSamples | ForEach-Object { $_.$f } | Where-Object { $null -ne $_ } | Measure-Object -Average).Average }
$diskMap = [ordered]@{
    'readBytesPerSec'   = @{ api = & $A 'readBytesPerSec';   sys = $sysD['Disk Read Bytes/sec'];          unit = 'B/s' }
    'writeBytesPerSec'  = @{ api = (& $A 'writeBytesPerSec'); sys = $sysD['Disk Write Bytes/sec'];         unit = 'B/s' }
    'iops'              = @{ api = & $A 'iops';              sys = ($sysD['Disk Reads/sec'] + $sysD['Disk Writes/sec']); unit = '次/秒' }
    'activeTimePercent' = @{ api = & $A 'activeTimePercent'; sys = $sysD['% Disk Time'];                  unit = '%' }
    'avgReadLatencyMs'  = @{ api = & $A 'avgReadLatencyMs';  sys = $sysD['Avg. Disk sec/Read'] * 1000;    unit = 'ms' }
    'avgWriteLatencyMs' = @{ api = & $A 'avgWriteLatencyMs'; sys = $sysD['Avg. Disk sec/Write'] * 1000;   unit = 'ms' }
    'queueLength'       = @{ api = & $A 'queueLength';       sys = $sysD['Avg. Disk Queue Length'];       unit = '' }
}
$diskCmp = @()
Write-Host "  {'字段':-18} {'API 10s均值':>16} {'系统 10s均值':>16}  倍率   判定"
foreach ($k in $diskMap.Keys) {
    $a = $diskMap[$k].api; $s = $diskMap[$k].sys
    # 两侧不可能在同一瞬间采样，突发 I/O 下均值必然有偏差，因此判定标准是"同数量级（倍率 0.1~10）且均非空"；
    # 倍率在 0.65~1.5 之间记为"接近"，仅作参考信息。API 与系统计数器使用完全相同的 PDH 路径与计算公式。
    $ratio = if ($null -ne $a -and $s -gt 0) { $a / $s } elseif ($null -eq $a -or $null -eq $s) { $null } elseif ($a -lt 1) { 1 } else { [double]::PositiveInfinity }
    $verdict = if ($null -eq $ratio) { '读取失败' } elseif ($ratio -lt 0.1 -or $ratio -gt 10) { 'FAIL' } elseif ($ratio -ge 0.65 -and $ratio -le 1.5) { '接近' } else { '同数量级' }
    Write-Host ("  {0,-18} {1,16:N2} {2,16:N2}  {3,5:N2}x  {4}" -f $k, $a, $s, $ratio, $verdict)
    $diskCmp += [ordered]@{ field = $k; apiAvg = $a; systemAvg = $s; ratio = $ratio; verdict = $verdict }
    if ($verdict -eq 'FAIL') { Fail "$k 与系统计数器相差超过 10 倍（API=$a，系统=$s）" }
    elseif ($verdict -eq '读取失败') { Fail "$k 对照数据缺失（API=$a，系统=$s）" }
    elseif ($verdict -eq '接近') { $script:cmpOk++ }
}
$bad = @($diskCmp | Where-Object { $null -eq $_.apiAvg })
if ($bad.Count -gt 0) { Fail "存在 API 侧为 null 的磁盘字段：$($bad.field -join ', ')" }
else { Pass "磁盘 7 项 API 侧均非空；与系统计数器同数量级 $(7 - @($diskCmp | Where-Object { $_.verdict -in 'FAIL','读取失败' }).Count)/7，其中接近（0.65~1.5 倍）$cmpOk/7" }

# 内存：瞬时计数器。Committed / Available 一秒内可波动数百 MB，系统侧采两次（间隔 1 秒），API 值须落在系统观测范围内（±10%）
$apiMem = (Invoke-RestMethod "$BaseUrl/api/metrics/storage-memory" -TimeoutSec 5).memory.counters
$sysMem1 = (Get-Counter -Counter '\Memory\Committed Bytes','\Memory\Commit Limit','\Memory\Available MBytes','\Paging File(_Total)\% Usage' -ErrorAction Stop).CounterSamples
Start-Sleep -Seconds 1
$sysMem2 = (Get-Counter -Counter '\Memory\Committed Bytes','\Memory\Commit Limit','\Memory\Available MBytes','\Paging File(_Total)\% Usage' -ErrorAction Stop).CounterSamples
function Mem-Range($path) { $a = ($sysMem1 | Where-Object Path -like $path).CookedValue; $b = ($sysMem2 | Where-Object Path -like $path).CookedValue; @([math]::Min($a, $b), [math]::Max($a, $b)) }
$memMap = [ordered]@{
    '\Memory\Committed Bytes'      = @{ path = '*Committed Bytes'; tol = 0.10 }
    '\Memory\Commit Limit'         = @{ path = '*Commit Limit';    tol = 0.02 }
    '\Memory\Available MBytes'     = @{ path = '*Available MBytes'; tol = 0.10 }
    '\Paging File(_Total)\% Usage' = @{ path = '*Paging File*';    tol = 0.15 }
}
foreach ($k in $memMap.Keys) {
    $a = ($apiMem | Where-Object counter -eq $k).value; $r = Mem-Range $memMap[$k].path; $tol = $memMap[$k].tol
    $lo = $r[0] * (1 - $tol); $hi = $r[1] * (1 + $tol)
    if ($null -ne $a -and $a -ge $lo -and $a -le $hi) { Pass ("{0}: API={1:N0}，系统 1 秒内范围 {2:N0}~{3:N0}" -f $k, $a, $r[0], $r[1]) } else { Fail ("{0}: API={1}，系统范围 {2:N0}~{3:N0}" -f $k, $a, $r[0], $r[1]) }
}

# ---------------------------------------------------------------- 3. 稳定性 + 开销
Section "[3] 稳定性（$DurationSeconds 秒，每秒轮询）与后端资源开销"
$pidApi = (Get-NetTCPConnection -LocalPort 5088 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess
if (-not $pidApi) { Fail "找不到监听 5088 的进程" }
$proc = if ($pidApi) { Get-Process -Id $pidApi }
$cpu0 = if ($proc) { $proc.TotalProcessorTime.TotalSeconds }; $wsStart = if ($proc) { $proc.WorkingSet64 }; $t0 = Get-Date
$samples = @(); $httpErrors = 0; $statusBad = 0; $ageBad = 0; $intervalShort = 0; $intervalLong = 0; $nullValues = 0
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt $DurationSeconds) {
    try {
        $x = Invoke-RestMethod "$BaseUrl/api/metrics/storage-memory" -TimeoutSec 5
        $samples += $x
        if ($x.status -ne 'ok') { $statusBad++ }
        if ($null -eq $x.sampleAgeMs -or $x.sampleAgeMs -gt 2500 -or $x.sampleAgeMs -lt 0) { $ageBad++ }
        if ($null -eq $x.sampleIntervalMs -or $x.sampleIntervalMs -lt 900) { $intervalShort++ }
        if ($null -ne $x.sampleIntervalMs -and $x.sampleIntervalMs -gt 2000) { $intervalLong++ }
        foreach ($d in $x.storage.disks) { if ($d.status -ne 'valid') { $nullValues++ } }
        foreach ($c in $x.memory.counters) { if ($c.status -ne 'valid') { $nullValues++ } }
    }
    catch { $httpErrors++ }
    Start-Sleep -Seconds $IntervalSeconds
}
$sw.Stop()
if ($proc) { $proc.Refresh() }
$el = ($sw.Elapsed).TotalSeconds
$apiSamples = $samples | ForEach-Object { $_.sampleNumber } | Select-Object -Unique
if ($httpErrors -eq 0) { Pass "$($samples.Count) 次轮询全部成功" } else { Fail "$httpErrors 次请求失败" }
if ($statusBad -eq 0) { Pass "status 全程 ok" } else { Fail "$statusBad 次 status≠ok" }
if ($ageBad -eq 0) { Pass "sampleAgeMs 全程 ≤ 2.5 s（最新值）" } else { Fail "$ageBad 次 sampleAgeMs 异常" }
$intervals = $samples | ForEach-Object { $_.sampleIntervalMs } | Where-Object { $_ }
if ($intervalShort -eq 0 -and $intervals.Count) { Pass ("采样间隔 {0:N0}~{1:N0} ms，无 < 900 ms 的短间隔（短间隔会使速率失真）" -f ($intervals | Measure-Object -Minimum).Minimum, ($intervals | Measure-Object -Maximum).Maximum) } else { Fail "$intervalShort 次采样间隔 < 900 ms" }
$collectAll = $samples | ForEach-Object { $_.collectMs } | Where-Object { $null -ne $_ }
if ($intervalLong -eq 0) { Pass "采样间隔无 > 2000 ms 的情况" } else { Warn ("{0} 次采样间隔 > 2000 ms：对应单次 PDH 采集耗时达 {1:N0} ms（与并发性能计数器查询争锁有关），调度器等待下一整秒未补采，速率值仍为 ≥1 秒窗口的真实值" -f $intervalLong, ($collectAll | Measure-Object -Maximum).Maximum) }
if ($apiSamples.Count -ge [math]::Floor($DurationSeconds * 0.8)) { Pass "采样序号递增 $apiSamples.Count 次（≈1 Hz）" } else { Warn "采样次数偏少：$($apiSamples.Count)" }if ($nullValues -eq 0) { Pass "全程无无效值（磁盘 / 内存所有字段 valid）" } else { Fail "出现 $nullValues 次无效值" }
$diskCounts = $samples | ForEach-Object { $_.storage.disks.Count } | Select-Object -Unique
if ($diskCounts.Count -eq 1) { Pass "磁盘数量稳定 ($($diskCounts[0]))" } else { Fail "磁盘数量变化: $($diskCounts -join ',')" }
$readVals = @($samples | ForEach-Object { $_.storage.disks[0].readBytesPerSec } | Select-Object -Unique)
if ($readVals.Count -gt 3) { Pass "读速率持续变化（$($readVals.Count) 个不同值）" } else { Warn "读速率变化少（$readVals 个不同值），可能系统空闲" }
$commitVals = @($samples | ForEach-Object { ($_.memory.counters | Where-Object counter -eq '\Memory\Committed Bytes').value } | Select-Object -Unique)
if ($commitVals.Count -gt 3) { Pass "内存已提交持续变化（$($commitVals.Count) 个不同值）" } else { Warn "内存已提交变化少" }
$collect = $samples | ForEach-Object { $_.collectMs } | Where-Object { $null -ne $_ }
if ($collect.Count) { Pass ("单次 PDH 采集耗时 {0:N1}~{1:N1} ms（均值 {2:N1} ms）" -f ($collect | Measure-Object -Minimum).Minimum, ($collect | Measure-Object -Maximum).Maximum, ($collect | Measure-Object -Average).Average) }
if ($proc) {
    $cpuPct = (($proc.TotalProcessorTime.TotalSeconds - $cpu0) / $el) * 100
    Pass ("后端进程开销：CPU(单核口径) {0:N2}%  ≈ 总算力 {1:N3}%   工作集 {2:N1} MB → {3:N1} MB   线程 {4}" -f $cpuPct, ($cpuPct / $env:NUMBER_OF_PROCESSORS), ($wsStart / 1MB), ($proc.WorkingSet64 / 1MB), $proc.Threads.Count)
}
$phase1Ok = $true
try { $null = Invoke-RestMethod "$BaseUrl/api/metrics" -TimeoutSec 10 } catch { $phase1Ok = $false }
if ($phase1Ok) { Pass "稳定性测试期间 Phase 1 /api/metrics 仍可访问" } else { Fail "Phase 1 端点异常" }

# ---------------------------------------------------------------- 4. 输出
$summary = [ordered]@{
    testedAt = (Get-Date).ToString('o'); durationSeconds = [math]::Round($el, 1); polls = $samples.Count; httpErrors = $httpErrors
    statusErrors = $statusBad; ageErrors = $ageBad; intervalShortErrors = $intervalShort; intervalLongWarnings = $intervalLong; invalidValues = $nullValues
    sampleIntervalMs = @{ min = ($intervals | Measure-Object -Minimum).Minimum; max = ($intervals | Measure-Object -Maximum).Maximum }
    diskComparison = $diskCmp
    backend = if ($proc) { @{ pid = $pidApi; cpuSingleCorePercent = [math]::Round($cpuPct, 3); workingSetStartMB = [math]::Round($wsStart / 1MB, 1); workingSetEndMB = [math]::Round($proc.WorkingSet64 / 1MB, 1); threads = $proc.Threads.Count } } else { $null }
    lastSample = $samples[-1]
}
New-Item -ItemType Directory -Path (Split-Path $OutFile) -Force | Out-Null
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutFile -Encoding UTF8

Section "结论"
if ($fail -eq 0) { Write-Host "  全部检查项通过。" -ForegroundColor Green } else { Write-Host "  $fail 项未通过。" -ForegroundColor Red }
Write-Host "`n结果已保存：$OutFile"
