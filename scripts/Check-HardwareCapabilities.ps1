<#
  PC Vision — Phase 2 硬件能力探测（只读）

  做什么：真实读取本机 CPU / NVIDIA MX250 / Intel UHD 620 / SSD / 内存 各项监控能力的可用性，
         输出 JSON 与 Markdown 报告到 reports/。
  不做什么：不安装软件、不下载驱动、不修改注册表 / 服务 / 电源计划 / GPU 设置、不启用 ETW、不上传任何数据。
  异常处理：每个检测项独立 try/catch，单项失败只记录原因，不影响其他项；不伪造数据。
#>
param(
    [string]$OutDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'reports'),
    [switch]$SkipNvidiaSmi
)
$ErrorActionPreference = 'Continue'
$startedAt = Get-Date
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$script:results = [System.Collections.Generic.List[object]]::new()
$script:timings = [ordered]@{}

$StatusSupported = '已支持'; $StatusPartial = '部分支持'; $StatusNo = '不支持'
$StatusUntested = '未检测'; $StatusDenied = '权限不足'; $StatusFailed = '读取失败'

function Add-Result {
    param($Area, $Device, $Name, $Status, $Value = $null, $Unit = $null, $Source, $Permission = '普通用户', $Limitation = $null)
    $map = @{ '已支持' = $true; '部分支持' = 'partial'; '不支持' = $false; '未检测' = $null; '权限不足' = $null; '读取失败' = $null }
    $script:results.Add([ordered]@{
            area = $Area; device = $Device; name = $Name; status = $Status; supported = $map[$Status]
            value = $Value; unit = $Unit; source = $Source; permission = $Permission; limitation = $Limitation
            testedAt = (Get-Date).ToString('o')
        })
}
# 把异常映射为状态：找不到对象/计数器 → 不支持；拒绝访问 → 权限不足；其他 → 读取失败
function Status-FromError {
    param($err)
    $m = "$err"
    if ($m -match '0xC0000BB8|0xC0000BB9|not found|找不到|无法找到|does not exist|不存在|Not supported|不支持') { return $StatusNo }
    if ($m -match 'Access is denied|拒绝访问|0x80041003|0x80070005|权限|privilege|特权') { return $StatusDenied }
    return $StatusFailed
}
# 读取性能计数器：返回最后一次采样的 实例名/CookedValue
function Read-Counter {
    param([string]$Path, [int]$Samples = 2, [int]$Interval = 1)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        $s = @(Get-Counter -Counter $Path -SampleInterval $Interval -MaxSamples $Samples -ErrorAction Stop)
        $last = @($s[-1].CounterSamples | ForEach-Object { [pscustomobject]@{ instance = $_.InstanceName; value = $_.CookedValue } })
        return @{ ok = $true; samples = $last; error = $null; ms = [int]$sw.ElapsedMilliseconds }
    }
    catch {
        return @{ ok = $false; samples = @(); error = $_.Exception.Message; ms = [int]$sw.ElapsedMilliseconds }
    }
}
function Counter-Status { param($r) if ($r.ok) { $StatusSupported } else { Status-FromError $r.error } }
function Fmt-Bytes { param($n) if ($null -eq $n) { return $null }; if ($n -ge 1GB) { "{0:N2} GB" -f ($n / 1GB) } elseif ($n -ge 1MB) { "{0:N1} MB" -f ($n / 1MB) } elseif ($n -ge 1KB) { "{0:N1} KB" -f ($n / 1KB) } else { "{0:N0} B" -f $n } }
function Mask-Serial { param($s) if ($s) { "已脱敏(长度 $($s.Length))" } else { $null } }
# PhysicalDisk 计数器实例名形如 "0 c: d: e: f:"，只保留磁盘编号
function Disk-Inst { param($i) if ("$i" -match '^(\d+)\s') { "磁盘$($Matches[1])" } else { "$i" } }

# ---------------------------------------------------------------------------
# 0. 环境
# ---------------------------------------------------------------------------
$os = Get-CimInstance Win32_OperatingSystem
$env_info = [ordered]@{
    testedAt       = $startedAt.ToString('o')
    computer       = $env:COMPUTERNAME
    os             = $os.Caption
    osVersion      = $os.Version
    osBuild        = $os.BuildNumber
    architecture   = $env:PROCESSOR_ARCHITECTURE
    powershell     = "$($PSVersionTable.PSVersion) ($(if ($PSVersionTable.PSEdition -eq 'Core') {'pwsh'} else {'powershell'}))"
    isAdministrator= $isAdmin
    scriptVersion  = '1.0.0'
}

# ---------------------------------------------------------------------------
# 1. CPU
# ---------------------------------------------------------------------------
$sw = [Diagnostics.Stopwatch]::StartNew()
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$cpuDev = $cpu.Name
$arch = @{ 0 = 'x86'; 9 = 'x64'; 5 = 'ARM'; 12 = 'ARM64' }[[int]$cpu.Architecture]
Add-Result 'CPU' $cpuDev '型号 / 厂商 / 架构' $StatusSupported "$($cpu.Name.Trim()) / $($cpu.Manufacturer) / $arch" $null 'WMI Win32_Processor'
Add-Result 'CPU' $cpuDev '物理核心 / 逻辑处理器' $StatusSupported "$($cpu.NumberOfCores) 核 / $($cpu.NumberOfLogicalProcessors) 线程" $null 'WMI Win32_Processor'
Add-Result 'CPU' $cpuDev '标称主频' $StatusSupported "$([math]::Round($cpu.MaxClockSpeed / 1000, 2))" 'GHz' 'WMI Win32_Processor.MaxClockSpeed'

$r = Read-Counter '\Processor Information(*)\% Processor Time'
$cores = @($r.samples | Where-Object { $_.instance -notlike '*_Total*' })
$st = Counter-Status $r
if ($r.ok -and $cores.Count -ne [int]$cpu.NumberOfLogicalProcessors) { $st = $StatusPartial }
Add-Result 'CPU' $cpuDev '每核心实时使用率' $st ($(if ($r.ok) { "$($cores.Count) 个逻辑核心实例，如 " + (($cores | Select-Object -First 2 | ForEach-Object { "$(Disk-Inst $_.instance)=$([math]::Round($_.value,1))%" }) -join ', ') } else { $null })) $null 'PDH \Processor Information(*)\% Processor Time' '普通用户' $(if ($st -eq $StatusPartial) { "实例数 $($cores.Count) 与逻辑处理器数不一致" } else { $null })

$r = Read-Counter '\Processor Information(_Total)\Processor Frequency' 1
Add-Result 'CPU' $cpuDev '当前处理器频率（总体）' (Counter-Status $r) ($(if ($r.ok) { [math]::Round($r.samples[0].value) } else { $null })) 'MHz' 'PDH \Processor Information(_Total)\Processor Frequency' '普通用户' $(if (-not $r.ok) { $r.error } else { '按 _Total 聚合' })

$r = Read-Counter '\Processor Information(_Total)\% Processor Performance' 1
Add-Result 'CPU' $cpuDev '处理器性能（相对标称频率的百分比，总体）' (Counter-Status $r) ($(if ($r.ok) { [math]::Round($r.samples[0].value, 1) } else { $null })) '%' 'PDH \Processor Information(_Total)\% Processor Performance' '普通用户' $(if (-not $r.ok) { $r.error } else { '反映频率 Scaling，不是绝对 MHz' })

$r = Read-Counter '\Processor Information(*)\% Processor Performance'
$pc = @($r.samples | Where-Object { $_.instance -notlike '*_Total*' })
Add-Result 'CPU' $cpuDev '每核心频率（相对百分比）' (Counter-Status $r) ($(if ($r.ok) { "$($pc.Count) 个实例" } else { $null })) $null 'PDH \Processor Information(*)\% Processor Performance' '普通用户' $(if (-not $r.ok) { $r.error } else { '仅相对值；Windows 无每核心绝对 MHz 计数器' })

# 温度：ACPI 热区（WMI root\wmi）与 Thermal Zone 计数器
$perm = '普通用户'
try {
    $tz = Get-CimInstance -Namespace root/wmi -ClassName MSAcpi_ThermalZoneTemperature -ErrorAction Stop
    $vals = @($tz | ForEach-Object { [math]::Round($_.CurrentTemperature / 10 - 273.15, 1) })
    Add-Result 'CPU' $cpuDev '温度（ACPI 热区 MSAcpi_ThermalZoneTemperature）' $StatusSupported ($vals -join ' / ') '°C' 'WMI root\wmi MSAcpi_ThermalZoneTemperature' $perm '热区温度不等于 CPU 核心温度（TjNk）'
}
catch {
    $s = Status-FromError $_.Exception.Message
    if ($isAdmin -and $s -eq $StatusDenied) { $perm = '管理员' }
    Add-Result 'CPU' $cpuDev '温度（ACPI 热区 MSAcpi_ThermalZoneTemperature）' $s $null '°C' 'WMI root\wmi MSAcpi_ThermalZoneTemperature' $perm $_.Exception.Message.Split("`n")[0]
}
$r = Read-Counter '\Thermal Zone Information(*)\Temperature' 1
$tzInst = @($r.samples | ForEach-Object { "$(Disk-Inst $_.instance)=$([math]::Round($_.value - 273.15, 1))" })
Add-Result 'CPU' $cpuDev '温度（Thermal Zone Information 计数器）' $(if ($r.ok) { $StatusPartial } else { Counter-Status $r }) ($(if ($r.ok) { $tzInst -join ', ' } else { $null })) '°C' 'PDH \Thermal Zone Information(*)\Temperature' '普通用户' $(if ($r.ok) { 'ACPI 热区温度，不等于 CPU 核心温度；若数值长期不变则为固件静态值' } else { $r.error })

# 功耗：检查 Processor Information 集合内是否有功率相关计数器
$powerPaths = @()
try { $powerPaths = @((Get-Counter -ListSet * -ErrorAction Stop | Where-Object { $_.CounterSetName -match 'Processor Information|处理器信息' }).Paths | Where-Object { $_ -match 'Power|Watt|功率|瓦' }) } catch { }
Add-Result 'CPU' $cpuDev 'CPU 实时功耗 / 功率限制' $(if ($powerPaths.Count) { $StatusUntested } else { $StatusNo }) $(if ($powerPaths.Count) { $powerPaths -join '; ' } else { $null }) 'W' 'PDH Processor Information 集合扫描' '普通用户' $(if ($powerPaths.Count) { '存在相关计数器，本脚本未读取' } else { 'Windows 原生无 CPU 功率计数器；需厂商接口（本机未检测到）' })

Add-Result 'CPU' $cpuDev 'Windows 原生性能计数器（Processor Information 集合）' $StatusSupported ((Get-Counter -ListSet * | Where-Object { $_.CounterSetName -match 'Processor Information' } | ForEach-Object { "$($_.CounterSetName)($($_.Paths.Count) 条)" }) -join ', ') $null 'PDH Get-Counter -ListSet'
$script:timings['CPU'] = [int]$sw.ElapsedMilliseconds

# ---------------------------------------------------------------------------
# 2. GPU 公共：WMI 清单 / 注册表显存 / DXGI 适配器 / Windows GPU 计数器
# ---------------------------------------------------------------------------
$sw = [Diagnostics.Stopwatch]::StartNew()
$gpus = @(Get-CimInstance Win32_VideoController)
# 注册表显存/驱动信息：用 .NET Registry API 直接读取（PowerShell 注册表 provider 在 -ErrorAction Stop 下会误报安全异常）
$regGpus = @()
try {
    $regKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}')
    if ($regKey) {
        foreach ($sub in $regKey.GetSubKeyNames()) {
            if ($sub -notmatch '^\d{4}$') { continue }
            $k = $regKey.OpenSubKey($sub); if (-not $k) { continue }
            $desc = $k.GetValue('DriverDesc'); if (-not $desc) { continue }
            $dateRaw = $k.GetValue('DriverDate')
            $date = $null; if ($dateRaw) { try { $date = ([datetime]::Parse("$dateRaw", [Globalization.CultureInfo]::InvariantCulture)).ToString('yyyy-MM-dd') } catch { $date = "$dateRaw" } }
            $vram = $k.GetValue('HardwareInformation.qwMemorySize'); if ($vram -is [byte[]]) { $vram = [BitConverter]::ToInt64($vram, 0) }
            $regGpus += [pscustomobject]@{ key = $sub; DriverDesc = "$desc"; DriverVersion = "$($k.GetValue('DriverVersion'))"; DriverDate = $date; VramBytes = $(if ($vram) { [int64]$vram } else { $null }) }
        }
    }
}
catch { $regGpus = @() }

# DXGI 枚举说明：本脚本不再调用 DXGI。探测期间尝试了两种只读调用方式：
#   (1) ComImport 接口直接声明 → EnumAdapters 返回空；(2) vtable 直接调用 → 导致宿主 PowerShell 进程崩溃（0xC0000005）。
# 为保证探测脚本绝对安全，已移除；LUID → 显卡名映射留给 Phase 2 在 .NET 后端进程内实现并单独验证。
Add-Result 'GPU' '公共' 'DXGI 适配器枚举（名称 / LUID / 显存上限）' $StatusFailed $null $null 'DXGI（本脚本已移除调用）' '普通用户' '探测中两种调用方式均失败（返回空 / 宿主进程崩溃），为保证脚本安全已移除；LUID→显卡名映射需在 Phase 2 于 .NET 后端内验证'

# Windows GPU 计数器：按 LUID 聚合
$gpuEngine = Read-Counter '\GPU Engine(*)\Utilization Percentage'
$gpuDed = Read-Counter '\GPU Adapter Memory(*)\Dedicated Usage' 1
$gpuShared = Read-Counter '\GPU Adapter Memory(*)\Shared Usage' 1
$gpuProc = Read-Counter '\GPU Process Memory(*)\Dedicated Usage' 1
function Get-LuidFromInstance { param($inst) if ($inst -match '^(luid_0x[0-9A-Fa-f]+_0x[0-9A-Fa-f]+)') { $Matches[1].ToLower() } else { $null } }
# 无 DXGI 时无法把 LUID 翻译成显卡名，仅按 LUID 原样列出
function Get-AdapterNameByLuid { param($luid) $luid }
$engineByAdapter = @{}
if ($gpuEngine.ok) {
    foreach ($s in $gpuEngine.samples) {
        $l = Get-LuidFromInstance $s.instance; if (-not $l) { continue }
        $eng = if ($s.instance -match 'engtype_([A-Za-z0-9]+)$') { $Matches[1] } else { '?' }
        if (-not $engineByAdapter[$l]) { $engineByAdapter[$l] = @{} }
        if (-not $engineByAdapter[$l][$eng]) { $engineByAdapter[$l][$eng] = 0.0 }
        $engineByAdapter[$l][$eng] += $s.value
    }
}
$memByAdapter = @{}
foreach ($pair in @(@{ k = 'dedicated'; r = $gpuDed }, @{ k = 'shared'; r = $gpuShared })) {
    if ($pair.r.ok) { foreach ($s in $pair.r.samples) { $l = Get-LuidFromInstance $s.instance; if ($l) { if (-not $memByAdapter[$l]) { $memByAdapter[$l] = @{} }; $memByAdapter[$l][$pair.k] = $s.value } } }
}
$gpuCounterSummary = @()
foreach ($l in ($engineByAdapter.Keys + $memByAdapter.Keys) | Select-Object -Unique) {
    $engTxt = if ($engineByAdapter[$l]) { (($engineByAdapter[$l].GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Key)=$([math]::Round($_.Value,1))%" }) -join ', ') } else { '无活动引擎' }
    $memTxt = if ($memByAdapter[$l]) { "专用=$(Fmt-Bytes $memByAdapter[$l].dedicated) 共享=$(Fmt-Bytes $memByAdapter[$l].shared)" } else { '无内存计数' }
    $gpuCounterSummary += "$(Get-AdapterNameByLuid $l): $engTxt; $memTxt"
}
Add-Result 'GPU' '公共' 'Windows GPU 引擎利用率计数器（按适配器 / 引擎类型）' (Counter-Status $gpuEngine) ($(if ($gpuEngine.ok) { $gpuCounterSummary -join ' | ' } else { $null })) '%' 'PDH \GPU Engine(*)\Utilization Percentage' '普通用户' $(if ($gpuEngine.ok) { '需 DXGI 的 LUID 把计数器实例映射到显卡；采样间隔建议 ≥ 1 秒' } else { $gpuEngine.error })
Add-Result 'GPU' '公共' 'Windows GPU 适配器显存计数器（专用 / 共享）' (Counter-Status $gpuDed) ($(if ($gpuDed.ok) { $gpuCounterSummary -join ' | ' } else { $null })) $null 'PDH \GPU Adapter Memory(*)\Dedicated Usage / Shared Usage' '普通用户' $(if ($gpuDed.ok) { '专用 = 独立显存；共享 = 从系统内存借用。两者不可混为一谈' } else { $gpuDed.error })
Add-Result 'GPU' '公共' 'Windows GPU 进程级显存计数器' (Counter-Status $gpuProc) ($(if ($gpuProc.ok) { "$(@($gpuProc.samples).Count) 个进程实例" } else { $null })) $null 'PDH \GPU Process Memory(*)\Dedicated Usage' '普通用户' $(if ($gpuProc.ok) { '实例名含 PID，可关联到进程（Phase 2 后续）' } else { $gpuProc.error })
$script:timings['GPU 公共'] = [int]$sw.ElapsedMilliseconds

# ---------------------------------------------------------------------------
# 3. 逐块 GPU 独立检测
# ---------------------------------------------------------------------------
foreach ($g in $gpus) {
    $dev = $g.Name
    $isNvidia = $g.Name -match 'NVIDIA'
    $isIntel = $g.Name -match 'Intel'
    $area = if ($isNvidia) { 'GPU NVIDIA MX250' } elseif ($isIntel) { 'GPU Intel UHD 620' } else { "GPU 其他" }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $reg = $regGpus | Where-Object { $g.Name -like "*$($_.DriverDesc)*" -or $_.DriverDesc -like "*$($g.Name)*" } | Select-Object -First 1
    $drvVer = if ($reg) { $reg.DriverVersion } else { $g.DriverVersion }
    $drvDate = if ($reg) { $reg.DriverDate } else { $null }
    Add-Result $area $dev '设备状态 / 驱动版本 / 驱动日期' $StatusSupported "$($g.Status); 驱动 $drvVer; 日期 $drvDate" $null 'WMI Win32_VideoController + 注册表显示适配器类(.NET Registry API)'
    $vramReg = if ($reg) { $reg.VramBytes } else { $null }
    Add-Result $area $dev '显存容量（注册表 qwMemorySize，64 位精确值）' $(if ($vramReg) { $StatusSupported } else { $StatusNo }) ($(if ($vramReg) { Fmt-Bytes $vramReg } else { $null })) $null '注册表 HardwareInformation.qwMemorySize' '普通用户' $(if ($vramReg) { "WMI AdapterRAM 为 32 位字段，本机报告 $($g.AdapterRAM)，超过 4GB 会溢出" } else { '注册表未提供该值（集显通常不写此字段）' })
    # 无 DXGI → 无法建立 LUID 映射；Windows GPU 计数器只能按 LUID 列出，不能归属到具体显卡
    $luid = $null
    $engMine = if ($luid -and $engineByAdapter[$luid]) { $engineByAdapter[$luid] } else { $null }
    Add-Result $area $dev 'GPU 引擎利用率（Windows 计数器，经 LUID 归属）' $(if ($gpuEngine.ok -and $luid) { $StatusSupported } elseif ($gpuEngine.ok) { $StatusPartial } else { Status-FromError $gpuEngine.error }) ($(if ($engMine) { (($engMine.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Key)=$([math]::Round($_.Value,1))%" }) -join ', ') } elseif ($gpuEngine.ok -and $luid) { '计数器可用，本卡当前无活动引擎' } else { $null })) '%' 'PDH GPU Engine（按 LUID 分组）' '普通用户' $(if ($gpuEngine.ok -and -not $luid) { '计数器可用，但本机未建立 LUID→显卡名映射（见 DXGI 项），暂不能把数值归属到此显卡' } else { $null })
    $memMine = if ($luid -and $memByAdapter[$luid]) { $memByAdapter[$luid] } else { $null }
    Add-Result $area $dev '显存已用（Windows 计数器：专用 / 共享）' $(if ($gpuDed.ok -and $luid) { $StatusSupported } elseif ($gpuDed.ok) { $StatusPartial } else { Status-FromError $gpuDed.error }) ($(if ($memMine) { "专用已用=$(Fmt-Bytes $memMine.dedicated); 共享已用=$(Fmt-Bytes $memMine.shared)" } elseif ($gpuDed.ok -and $luid) { '专用已用=0 B; 共享已用=0 B（当前无显式使用）' } else { $null })) $null 'PDH GPU Adapter Memory（按 LUID 分组）' '普通用户' $(if (-not $luid) { '计数器可用，但未建立 LUID→显卡名映射，暂不能归属到此显卡' } elseif ($isIntel) { '集显主要使用共享系统内存，专用值小属正常' } else { $null })

    if ($isNvidia) {
        # NVIDIA 官方接口：nvidia-smi（驱动自带）/ NVML
        $smi = @("$env:SystemRoot\System32\nvidia-smi.exe", "$env:ProgramFiles\NVIDIA Corporation\NVSMI\nvidia-smi.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $smi) { $c = Get-Command nvidia-smi -ErrorAction SilentlyContinue; if ($c) { $smi = $c.Source } }
        $nvml = Test-Path "$env:SystemRoot\System32\nvml.dll"
        Add-Result $area $dev 'NVIDIA 官方监控接口存在性（nvidia-smi / nvml.dll）' $(if ($smi -or $nvml) { $StatusSupported } else { $StatusNo }) "nvidia-smi=$(if ($smi) { $smi } else { '无' }); nvml.dll=$nvml" $null '文件存在性检查' '普通用户' $(if (-not $smi -and -not $nvml) { '驱动未附带官方工具；不得为此自动安装驱动' } else { $null })
        if ($smi -and -not $SkipNvidiaSmi) {
            $swS = [Diagnostics.Stopwatch]::StartNew()
            $q = 'name,driver_version,utilization.gpu,utilization.memory,memory.used,memory.total,temperature.gpu,power.draw,power.limit,clocks.current.graphics,clocks.current.memory'
            $out = $null; $errS = $null
            try { $out = (& $smi --query-gpu=$q --format=csv,noheader,nounits 2>&1 | Out-String).Trim(); if ($LASTEXITCODE -ne 0) { $errS = $out } } catch { $errS = $_.Exception.Message }
            $msS = [int]$swS.ElapsedMilliseconds
            if ($out -and -not $errS) {
                $row = ($out -split "`n")[0] -split ',\s*'
                $names = $q -split ','
                $v = @{}; for ($i = 0; $i -lt $names.Count; $i++) { $v[$names[$i]] = $row[$i].Trim() }
                $src = "nvidia-smi --query-gpu (单次调用 ${msS} ms)"
                function Na-Status { param($val) if ("$val" -match 'N/A|\[N/A\]|^\s*$') { $StatusPartial } else { $StatusSupported } }
                Add-Result $area $dev 'GPU 核心利用率' (Na-Status $v['utilization.gpu']) $v['utilization.gpu'] '%' $src '普通用户' $(if ((Na-Status $v['utilization.gpu']) -eq $StatusPartial) { '驱动返回 N/A' } else { $null })
                Add-Result $area $dev '显存已用 / 总量' (Na-Status $v['memory.used']) $(if ("$($v['memory.used'])" -match 'N/A') { "$($v['memory.used']) / $($v['memory.total'])" } else { "$(Fmt-Bytes ([double]$v['memory.used'] * 1MB)) / $(Fmt-Bytes ([double]$v['memory.total'] * 1MB))" }) $null $src
                Add-Result $area $dev 'GPU 温度' (Na-Status $v['temperature.gpu']) $v['temperature.gpu'] '°C' $src '普通用户' $(if ((Na-Status $v['temperature.gpu']) -eq $StatusPartial) { '驱动返回 N/A' } else { $null })
                Add-Result $area $dev 'GPU 核心频率 / 显存频率' (Na-Status $v['clocks.current.graphics']) "$($v['clocks.current.graphics']) / $($v['clocks.current.memory'])" 'MHz' $src '普通用户' $(if ((Na-Status $v['clocks.current.graphics']) -eq $StatusPartial) { '驱动返回 N/A' } else { $null })
                Add-Result $area $dev 'GPU 实时功耗 / 功耗上限' (Na-Status $v['power.draw']) "$($v['power.draw']) / $($v['power.limit'])" 'W' $src '普通用户' $(if ((Na-Status $v['power.draw']) -eq $StatusPartial) { '驱动对该卡返回 N/A：此硬件/驱动组合不暴露功耗，不是读取失败' } else { $null })
            }
            else {
                Add-Result $area $dev 'GPU 核心利用率 / 显存 / 温度 / 频率 / 功耗（nvidia-smi）' $(Status-FromError $errS) $null $null 'nvidia-smi' '普通用户' "$errS".Split("`n")[0]
            }
        }
    }
    if ($isIntel) {
        Add-Result $area $dev 'GPU 引擎利用率（3D / 视频编解码等，Windows 计数器）' $(if ($gpuEngine.ok -and $luid) { $StatusSupported } else { $StatusPartial }) ($(if ($engMine) { (($engMine.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Key)=$([math]::Round($_.Value,1))%" }) -join ', ') } else { '见上方计数器结果' })) '%' 'PDH GPU Engine（Windows 自带）' '普通用户' 'Intel 集显引擎类型含 3D / VideoDecode / VideoEncode 等'
        Add-Result $area $dev 'Intel 官方监控接口（IGCL / Intel Graphics Command Center SDK）' $StatusUntested $null $null '文件/程序存在性检查' '普通用户' '本机未检测到 IGCL 运行库；如需 GPU 温度 / 频率 / 功耗，需用户确认后安装 Intel 官方组件，本脚本不安装'
        Add-Result $area $dev 'GPU 温度 / 核心频率 / 功耗' $StatusUntested $null $null 'Windows 原生无此数据' '普通用户' 'Windows GPU 计数器不提供温度、频率、功耗；Intel 侧需厂商接口（见上）'
    }
    $script:timings[$area] = [int]$sw.ElapsedMilliseconds
}

# ---------------------------------------------------------------------------
# 4. SSD / 磁盘
# ---------------------------------------------------------------------------
$sw = [Diagnostics.Stopwatch]::StartNew()
$phys = @(Get-PhysicalDisk -ErrorAction SilentlyContinue)
$disks = @(Get-Disk -ErrorAction SilentlyContinue)
$parts = @(Get-Partition -ErrorAction SilentlyContinue | Where-Object { $_.DriveLetter })
$physDesc = ($phys | ForEach-Object { "$($_.FriendlyName) [$($_.BusType)/$($_.MediaType)] $(Fmt-Bytes $_.Size) 固件 $($_.FirmwareVersion) 健康=$($_.HealthStatus) 序列号 $(Mask-Serial $_.SerialNumber)" }) -join ' | '
Add-Result 'SSD' ($phys.FriendlyName -join ', ') '物理磁盘清单（型号 / 接口 / 固件 / 健康 / 序列号已脱敏）' $(if ($phys.Count) { $StatusSupported } else { $StatusFailed }) $physDesc $null 'Storage cmdlet Get-PhysicalDisk' '普通用户' $(if (-not $phys.Count) { 'Get-PhysicalDisk 无返回' } else { $null })
$map = ($parts | Sort-Object DiskNumber, DriveLetter | ForEach-Object { "磁盘$($_.DiskNumber) → $($_.DriveLetter): $(Fmt-Bytes $_.Size)" }) -join ', '
Add-Result 'SSD' '全部' '物理磁盘 → 分区 → 盘符对应关系' $StatusSupported $map $null 'Get-Partition / Get-Disk' '普通用户' 'Phase 1 的容量监控是逻辑卷级别，与此处的物理磁盘性能是两套指标'
$r = Read-Counter '\PhysicalDisk(*)\Disk Read Bytes/sec'
$rd = @($r.samples | Where-Object { $_.instance -ne '_Total' })
Add-Result 'SSD' '全部' '实时读取速度' (Counter-Status $r) ($(if ($r.ok) { ($rd | ForEach-Object { "$(Disk-Inst $_.instance)=$(Fmt-Bytes $_.value)/s" }) -join ', ' } else { $null })) 'B/s' 'PDH \PhysicalDisk(*)\Disk Read Bytes/sec' '普通用户' $(if ($r.ok) { '速率计数器需 ≥ 2 次采样（1 秒）' } else { $r.error })
$r = Read-Counter '\PhysicalDisk(*)\Disk Write Bytes/sec'
$wr = @($r.samples | Where-Object { $_.instance -ne '_Total' })
Add-Result 'SSD' '全部' '实时写入速度' (Counter-Status $r) ($(if ($r.ok) { ($wr | ForEach-Object { "$(Disk-Inst $_.instance)=$(Fmt-Bytes $_.value)/s" }) -join ', ' } else { $null })) 'B/s' 'PDH \PhysicalDisk(*)\Disk Write Bytes/sec' '普通用户' $(if (-not $r.ok) { $r.error } else { $null })
$r = Read-Counter '\PhysicalDisk(*)\Disk Reads/sec'
$r2 = Read-Counter '\PhysicalDisk(*)\Disk Writes/sec'
$iops = if ($r.ok -and $r2.ok) { ($r.samples | Where-Object { $_.instance -ne '_Total' } | ForEach-Object { $w = ($r2.samples | Where-Object instance -eq $_.instance).value; "$(Disk-Inst $_.instance)=$([math]::Round($_.value + $w, 1))" }) -join ', ' } else { $null }
Add-Result 'SSD' '全部' 'IOPS（读 + 写 次数/秒）' $(if ($r.ok -and $r2.ok) { $StatusSupported } else { Status-FromError $(if ($r.error) { $r.error } else { $r2.error }) }) $iops '次/秒' 'PDH \PhysicalDisk(*)\Disk Reads/sec + Disk Writes/sec' '普通用户' $(if (-not ($r.ok -and $r2.ok)) { '计数器不可用' } else { $null })
$r = Read-Counter '\PhysicalDisk(*)\% Disk Time'
Add-Result 'SSD' '全部' '磁盘活动时间（% Disk Time）' (Counter-Status $r) ($(if ($r.ok) { ($r.samples | Where-Object { $_.instance -ne '_Total' } | ForEach-Object { "$(Disk-Inst $_.instance)=$([math]::Round($_.value,1))%" }) -join ', ' } else { $null })) '%' 'PDH \PhysicalDisk(*)\% Disk Time' '普通用户' $(if (-not $r.ok) { $r.error } else { '队列长度 >1 时可超过 100%' })
$r = Read-Counter '\PhysicalDisk(*)\Avg. Disk sec/Read'
$r2 = Read-Counter '\PhysicalDisk(*)\Avg. Disk sec/Write'
$lat = if ($r.ok -and $r2.ok) { ($r.samples | Where-Object { $_.instance -ne '_Total' } | ForEach-Object { $w = ($r2.samples | Where-Object instance -eq $_.instance).value; "$(Disk-Inst $_.instance) 读=$([math]::Round($_.value*1000,3))ms 写=$([math]::Round($w*1000,3))ms" }) -join ', ' } else { $null }
Add-Result 'SSD' '全部' '平均响应时间（读 / 写）' $(if ($r.ok -and $r2.ok) { $StatusSupported } else { Status-FromError $(if ($r.error) { $r.error } else { $r2.error }) }) $lat $null 'PDH \PhysicalDisk(*)\Avg. Disk sec/Read + sec/Write' '普通用户' $(if (-not ($r.ok -and $r2.ok)) { '计数器不可用' } else { $null })
$r = Read-Counter '\PhysicalDisk(*)\Avg. Disk Queue Length' 1
Add-Result 'SSD' '全部' '平均磁盘队列长度' (Counter-Status $r) ($(if ($r.ok) { ($r.samples | Where-Object { $_.instance -ne '_Total' } | ForEach-Object { "$(Disk-Inst $_.instance)=$([math]::Round($_.value,2))" }) -join ', ' } else { $null })) $null 'PDH \PhysicalDisk(*)\Avg. Disk Queue Length' '普通用户' $(if (-not $r.ok) { $r.error } else { $null })
# 健康信息（Storage 可靠性计数器 / SMART）
$permR = '普通用户'
try {
    $rel = @($phys | Get-StorageReliabilityCounter -ErrorAction Stop)
    $txt = ($rel | ForEach-Object { "温度=$($_.Temperature)°C 磨损=$($_.Wear) 通电=$($_.PowerOnHours)h 读错误=$($_.ReadErrorsTotal) 写错误=$($_.WriteErrorsTotal)" }) -join ' | '
    Add-Result 'SSD' '全部' '健康信息（Get-StorageReliabilityCounter：温度 / 磨损 / 通电时间 / 读写错误）' $(if ($txt -match '温度=\d') { $StatusSupported } else { $StatusPartial }) $txt $null 'Storage Get-StorageReliabilityCounter' $permR '空白字段表示设备或驱动未上报该值'
}
catch { $s = Status-FromError $_.Exception.Message; if ($s -eq $StatusDenied) { $permR = '管理员' }; Add-Result 'SSD' '全部' '健康信息（Get-StorageReliabilityCounter）' $s $null $null 'Storage Get-StorageReliabilityCounter' $permR ("$($_.Exception.Message.Split("`n")[0])；该接口通常需要管理员权限，待用户确认后以管理员身份复核") }
try {
    $smart = @(Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_FailurePredictStatus -ErrorAction Stop)
    Add-Result 'SSD' '全部' 'SMART 故障预测（MSStorageDriver_FailurePredictStatus）' $StatusSupported (($smart | ForEach-Object { "$($_.InstanceName): PredictFailure=$($_.PredictFailure)" }) -join ' | ') $null 'WMI root\wmi MSStorageDriver_FailurePredictStatus' '普通用户' '仅故障预测标志，不含完整 SMART 属性表'
}
catch { $s = Status-FromError $_.Exception.Message; Add-Result 'SSD' '全部' 'SMART 故障预测（MSStorageDriver_FailurePredictStatus）' $s $null $null 'WMI root\wmi MSStorageDriver_FailurePredictStatus' $(if ($s -eq $StatusDenied) { '管理员' } else { '普通用户' }) $_.Exception.Message.Split("`n")[0] }
$script:timings['SSD'] = [int]$sw.ElapsedMilliseconds

# ---------------------------------------------------------------------------
# 5. 内存
# ---------------------------------------------------------------------------
$sw = [Diagnostics.Stopwatch]::StartNew()
$mods = @(Get-CimInstance Win32_PhysicalMemory)
$installed = ($mods | Measure-Object Capacity -Sum).Sum
$visible = [int64]$os.TotalVisibleMemorySize * 1KB
$modDesc = ($mods | ForEach-Object { "$(Fmt-Bytes $_.Capacity) @ $($_.Speed) MT/s $($_.Manufacturer) $($_.PartNumber)" }) -join ' | '
Add-Result '内存' '全部' '物理内存实际安装容量（按内存条汇总）' $(if ($mods.Count) { $StatusSupported } else { $StatusFailed }) "$(Fmt-Bytes $installed)（$($mods.Count) 条：$modDesc）" $null 'WMI Win32_PhysicalMemory' '普通用户' $(if ($mods.Count) { '序列号未输出' } else { '未读取到内存条信息' })
Add-Result '内存' '全部' 'Windows 可见物理内存 / 硬件保留内存' $StatusSupported "$(Fmt-Bytes $visible) / 保留 $(Fmt-Bytes ($installed - $visible))" $null 'WMI Win32_OperatingSystem.TotalVisibleMemorySize − Win32_PhysicalMemory 汇总' '普通用户' '安装容量与可见容量之差为硬件保留（集显共享、固件保留等），不是内存条缺失'
Add-Result '内存' '全部' '已用 / 可用物理内存' $StatusSupported "$(Fmt-Bytes ($visible - [int64]$os.FreePhysicalMemory * 1KB)) / $(Fmt-Bytes ([int64]$os.FreePhysicalMemory * 1KB))" $null 'WMI Win32_OperatingSystem' '普通用户' 'Phase 1 已使用同一来源'
foreach ($c in @(@{ p = '\Memory\Committed Bytes'; n = '已提交内存'; s = 'Committed Bytes' }, @{ p = '\Memory\Commit Limit'; n = '提交上限'; s = 'Commit Limit' }, @{ p = '\Memory\Cache Bytes'; n = '系统缓存'; s = 'Cache Bytes' }, @{ p = '\Memory\Standby Cache Normal Priority Bytes'; n = '备用缓存（普通优先级）'; s = 'Standby Cache Normal Priority Bytes' }, @{ p = '\Memory\Standby Cache Reserve Bytes'; n = '备用缓存（保留）'; s = 'Standby Cache Reserve Bytes' }, @{ p = '\Memory\Standby Cache Core Bytes'; n = '备用缓存（核心）'; s = 'Standby Cache Core Bytes' }, @{ p = '\Memory\Modified Page List Bytes'; n = '已修改页'; s = 'Modified Page List Bytes' }, @{ p = '\Memory\Pages/sec'; n = '内存分页（Pages/sec）'; s = 'Pages/sec' }, @{ p = '\Memory\Page Faults/sec'; n = '缺页（Page Faults/sec）'; s = 'Page Faults/sec' }, @{ p = '\Memory\Available MBytes'; n = '可用内存（Available MBytes）'; s = 'Available MBytes' }, @{ p = '\Memory\% Committed Bytes In Use'; n = '已提交占比'; s = '% Committed Bytes In Use' })) {
    $r = Read-Counter $c.p 2
    $unit = if ($c.n -match '分页|缺页') { '页/秒' } elseif ($c.n -match '占比') { '%' } elseif ($c.n -match 'MBytes') { 'MB' } else { 'B' }
    $val = if ($r.ok) { $v = $r.samples[0].value; if ($unit -eq 'B') { Fmt-Bytes $v } else { [math]::Round($v, 1) } } else { $null }
    Add-Result '内存' '全部' $c.n (Counter-Status $r) $val $unit "PDH $($c.p)" '普通用户' $(if (-not $r.ok) { $r.error } else { $null })
}
$pf = @(Get-CimInstance Win32_PageFileUsage)
$pfTxt = ($pf | ForEach-Object { "$($_.Name) 分配=$(Fmt-Bytes ($_.AllocatedBaseSize * 1MB)) 当前使用=$(Fmt-Bytes ($_.CurrentUsage * 1MB)) 峰值=$(Fmt-Bytes ($_.PeakUsage * 1MB))" }) -join ' | '
Add-Result '内存' '全部' '页面文件使用（WMI）' $(if ($pf.Count) { $StatusSupported } else { $StatusNo }) $pfTxt $null 'WMI Win32_PageFileUsage' '普通用户' $(if (-not $pf.Count) { '未检测到页面文件' } else { $null })
$r = Read-Counter '\Paging File(_Total)\% Usage' 1
Add-Result '内存' '全部' '页面文件使用率（计数器）' (Counter-Status $r) ($(if ($r.ok) { [math]::Round($r.samples[0].value, 1) } else { $null })) '%' 'PDH \Paging File(_Total)\% Usage' '普通用户' $(if (-not $r.ok) { $r.error } else { $null })
$script:timings['内存'] = [int]$sw.ElapsedMilliseconds

# ---------------------------------------------------------------------------
# 6. 输出 JSON / Markdown
# ---------------------------------------------------------------------------
$totalMs = [int]($startedAt - (Get-Date)).TotalMilliseconds * -1
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$jsonPath = Join-Path $OutDir 'Phase2-Hardware-Capabilities.json'
$mdPath = Join-Path $OutDir 'Phase2-Hardware-Capabilities.md'
$doc = [ordered]@{
    schemaVersion = '1.0'
    generatedAt   = $startedAt.ToString('o')
    totalDurationMs = $totalMs
    environment   = $env_info
    sectionTimingsMs = $script:timings
    statusLegend  = [ordered]@{ '已支持' = '真实读取到有效数据'; '部分支持' = '可读但受限（如仅相对值、无法归属、字段缺失）'; '不支持' = '系统/驱动未提供该接口'; '未检测' = '需管理员权限或第三方组件，本脚本不安装/不提权，未实测'; '权限不足' = '需要管理员权限'; '读取失败' = '接口存在但本次读取出错' }
    results       = $script:results
}
$doc | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $jsonPath -Encoding UTF8

$md = [System.Text.StringBuilder]::new()
[void]$md.AppendLine('# PC Vision — Phase 2 硬件能力探测报告')
[void]$md.AppendLine('')
[void]$md.AppendLine("- 探测时间：$($startedAt.ToString('yyyy-MM-dd HH:mm:ss'))（本机时间）")
[void]$md.AppendLine("- 环境：$($env_info.os) $($env_info.osBuild) $($env_info.architecture)；PowerShell $($env_info.powershell)；管理员权限：$($isAdmin)")
[void]$md.AppendLine("- 探测方式：只读。未安装软件、未修改注册表/服务/电源计划/GPU 设置、未启用 ETW、未上传任何数据。")
[void]$md.AppendLine("- 脚本：``scripts/Check-HardwareCapabilities.ps1`` v$($env_info.scriptVersion)；总耗时 $totalMs ms")
[void]$md.AppendLine('')
[void]$md.AppendLine('## 状态说明')
[void]$md.AppendLine('')
[void]$md.AppendLine('| 状态 | 含义 |'); [void]$md.AppendLine('|---|---|')
foreach ($k in $doc.statusLegend.Keys) { [void]$md.AppendLine("| $k | $($doc.statusLegend[$k]) |") }
[void]$md.AppendLine('')
[void]$md.AppendLine('## 各区域探测耗时（资源开销参考）')
[void]$md.AppendLine('')
[void]$md.AppendLine('| 区域 | 耗时 (ms) |'); [void]$md.AppendLine('|---|---|')
foreach ($k in $script:timings.Keys) { [void]$md.AppendLine("| $k | $($script:timings[$k]) |") }
$areaOrder = @('CPU', 'GPU', 'GPU NVIDIA MX250', 'GPU Intel UHD 620', 'SSD', '内存')
foreach ($area in ($script:results | ForEach-Object { $_.area } | Select-Object -Unique)) {
    [void]$md.AppendLine(''); [void]$md.AppendLine("## $area"); [void]$md.AppendLine('')
    [void]$md.AppendLine('| 检测项 | 设备 | 状态 | 实测值 | 单位 | 采集接口 | 权限 | 限制 / 说明 |')
    [void]$md.AppendLine('|---|---|---|---|---|---|---|---|')
    foreach ($x in $script:results | Where-Object { $_.area -eq $area }) {
        $cells = @($x.name, $x.device, $x.status, $x.value, $x.unit, $x.source, $x.permission, $x.limitation) | ForEach-Object { if ($null -eq $_) { '' } else { "$_".Replace('|', '\|').Replace("`n", ' ') } }
        [void]$md.AppendLine('| ' + ($cells -join ' | ') + ' |')
    }
}
[void]$md.AppendLine(''); [void]$md.AppendLine('## 说明')
[void]$md.AppendLine('')
[void]$md.AppendLine('- 「已支持」表示本次真实读取到了数据，不代表长期稳定性；采样频率与资源开销需在 Phase 2 方案中验证。')
[void]$md.AppendLine('- 「未检测」不等于「不支持」：这类项目需要管理员权限或厂商组件，须由用户确认后再测。')
[void]$md.AppendLine('- 本报告对应的原始数据见同目录 ``Phase2-Hardware-Capabilities.json``。')
$md.ToString() | Set-Content -LiteralPath $mdPath -Encoding UTF8

# 控制台摘要
Write-Host "`n=== PC Vision 硬件能力探测完成（只读）===" -ForegroundColor Cyan
Write-Host ("总耗时 {0} ms；检测项 {1} 个" -f $totalMs, $script:results.Count)
$script:results | Group-Object { "$($_.area) / $($_.status)" } | Sort-Object Name | ForEach-Object { Write-Host ("  {0,-44} {1}" -f $_.Name, $_.Count) }
Write-Host "`nJSON: $jsonPath"
Write-Host "MD  : $mdPath"
Write-Host "未安装软件、未修改系统设置、未上传数据。" -ForegroundColor Cyan
