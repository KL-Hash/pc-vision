<#
.SYNOPSIS
  PC Vision Phase 2 管理员只读复核：SSD 健康状态、SSD 温度、ACPI 热区温度。
.DESCRIPTION
  只读。不写入、不修复、不更新驱动、不改注册表/服务。唯一写操作是把结果 JSON 写到 -OutFile（项目 reports 目录）。
  可在普通权限和管理员权限下各运行一次，用 -Label 区分，便于对比。
.EXAMPLE
  .\Invoke-AdminHardwareReview.ps1 -Label user  -OutFile ..\reports\Phase2-AdminReview-user.json
  .\Invoke-AdminHardwareReview.ps1 -Label admin -OutFile ..\reports\Phase2-AdminReview-admin.json
#>
param(
    [string]$Label = 'user',
    [string]$OutFile = (Join-Path $PSScriptRoot '..\reports\Phase2-AdminReview.json')
)

$ErrorActionPreference = 'Continue'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

function Try-Read {
    param([string]$Name, [scriptblock]$Block)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try { $v = & $Block; $sw.Stop(); return [ordered]@{ name = $Name; ok = $true; ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); value = $v; error = $null } }
    catch { $sw.Stop(); return [ordered]@{ name = $Name; ok = $false; ms = [math]::Round($sw.Elapsed.TotalMilliseconds, 1); value = $null; error = ($_.Exception.Message -replace '\s+', ' ') } }
}

$r = [ordered]@{
    label = $Label; isAdmin = $isAdmin; testedAt = (Get-Date).ToString('o'); psVersion = $PSVersionTable.PSVersion.ToString()
}

# ---------------------------------------------------------------- 1. 物理磁盘基本属性（普通权限通常可读）
$r.physicalDisks = Try-Read 'Get-PhysicalDisk' {
    Get-PhysicalDisk | ForEach-Object {
        $sn = "$($_.SerialNumber)".Trim(); if ($sn.Length -gt 6) { $sn = '***' + $sn.Substring($sn.Length - 6) }
        [pscustomobject]@{ deviceId = $_.DeviceId; friendlyName = $_.FriendlyName; mediaType = "$($_.MediaType)"; busType = "$($_.BusType)"; sizeGB = [math]::Round($_.Size / 1GB, 1); firmware = $_.FirmwareVersion; healthStatus = "$($_.HealthStatus)"; operationalStatus = "$($_.OperationalStatus)"; serialMasked = $sn; spindleSpeed = $_.SpindleSpeed }
    }
}
$r.diskToPartition = Try-Read 'Get-Partition/Get-Disk' {
    Get-Disk | ForEach-Object { $d = $_; [pscustomobject]@{ diskNumber = $d.Number; friendlyName = $d.FriendlyName; partitions = @((Get-Partition -DiskNumber $d.Number -ErrorAction SilentlyContinue | ForEach-Object { if ($_.DriveLetter) { "$($_.DriveLetter):" } else { "(无盘符 $([math]::Round($_.Size/1GB,1))GB)" } })) } }
}

# ---------------------------------------------------------------- 2. SSD 可靠性计数器（需要管理员）
$r.storageReliability = Try-Read 'Get-StorageReliabilityCounter' {
    Get-PhysicalDisk | ForEach-Object {
        $c = $_ | Get-StorageReliabilityCounter -ErrorAction Stop
        [pscustomobject]@{ deviceId = $_.DeviceId; temperatureC = $c.Temperature; temperatureMaxC = $c.TemperatureMax; wearPercent = $c.Wear; powerOnHours = $c.PowerOnHours; readErrorsTotal = $c.ReadErrorsTotal; readErrorsCorrected = $c.ReadErrorsCorrected; readErrorsUncorrected = $c.ReadErrorsUncorrected; writeErrorsTotal = $c.WriteErrorsTotal; writeErrorsCorrected = $c.WriteErrorsCorrected; writeErrorsUncorrected = $c.WriteErrorsUncorrected; startStopCycleCount = $c.StartStopCycleCount; loadUnloadCycleCount = $c.LoadUnloadCycleCount; manufacturer = $c.Manufacturer }
    }
}
$r.failurePredict = Try-Read 'MSStorageDriver_FailurePredictStatus' {
    Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_FailurePredictStatus -ErrorAction Stop | Select-Object InstanceName, PredictFailure, Reason
}
$r.nvmeSmart = Try-Read 'MSFT_PhysicalDisk(storage WMI)' {
    Get-CimInstance -Namespace root/Microsoft/Windows/Storage -ClassName MSFT_PhysicalDisk -ErrorAction Stop | Select-Object DeviceId, HealthStatus, OperationalStatus, PhysicalLocation, CannotPoolReason
}
$r.atapiSmart = Try-Read 'MSStorageDriver_ATAPISmartData' {
    Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_ATAPISmartData -ErrorAction Stop | Select-Object InstanceName, @{n = 'bytes'; e = { $_.VendorSpecific.Length } }
}

# ---------------------------------------------------------------- 3. ACPI 热区温度（需要管理员；单位 0.1 K）
$zoneSamples = @()
$zoneErr = $null
try {
    for ($i = 0; $i -lt 3; $i++) {
        $z = Get-CimInstance -Namespace root/wmi -ClassName MSAcpi_ThermalZoneTemperature -ErrorAction Stop
        $zoneSamples += , @($z | ForEach-Object { [pscustomobject]@{ instance = $_.InstanceName; tempC = [math]::Round([double]$_.CurrentTemperature[0] / 10 - 273.15, 1); criticalC = if ($_.CriticalTripPoint) { [math]::Round([double]$_.CriticalTripPoint[0] / 10 - 273.15, 1) } else { $null }; passiveC = if ($_.PassiveTripPoint) { [math]::Round([double]$_.PassiveTripPoint[0] / 10 - 273.15, 1) } else { $null }; activeC = if ($_.ActiveTripPoint) { [math]::Round([double]$_.ActiveTripPoint[0] / 10 - 273.15, 1) } else { $null } } })
        if ($i -lt 2) { Start-Sleep -Seconds 2 }
    }
    $r.acpiThermalZones = [ordered]@{ ok = $true; samples = $zoneSamples; error = $null; note = '3 次采样间隔 2 秒；若三次完全相同则疑似静态值' }
}
catch { $r.acpiThermalZones = [ordered]@{ ok = $false; samples = @(); error = ($_.Exception.Message -replace '\s+', ' ') } }

# ---------------------------------------------------------------- 4. 其它温度来源（对照用）
$r.win32TemperatureProbe = Try-Read 'Win32_TemperatureProbe' { @(Get-CimInstance Win32_TemperatureProbe -ErrorAction Stop | Select-Object Name, Description, Status, CurrentReading) }
$r.acpiThermalZoneInfo = Try-Read 'MSAcpi_ThermalZoneInfo' { Get-CimInstance -Namespace root/wmi -ClassName MSAcpi_ThermalZoneInfo -ErrorAction Stop | Select-Object InstanceName, ThermalZoneSupportsSampling, ThermalZoneSamplingPeriod }

# ---------------------------------------------------------------- 5. 输出
New-Item -ItemType Directory -Path (Split-Path $OutFile) -Force | Out-Null
$r | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutFile -Encoding UTF8
Write-Host "[$Label] isAdmin=$isAdmin  结果已写入 $OutFile"
foreach ($k in 'physicalDisks', 'storageReliability', 'failurePredict', 'nvmeSmart', 'atapiSmart', 'win32TemperatureProbe', 'acpiThermalZoneInfo') {
    $x = $r[$k]; Write-Host ("  {0,-26} {1}" -f $k, $(if ($x.ok) { "OK ($($x.ms) ms)" } else { "FAIL: $($x.error)" }))
}
Write-Host ("  {0,-26} {1}" -f 'acpiThermalZones', $(if ($r.acpiThermalZones.ok) { "OK ($(@($r.acpiThermalZones.samples[0]).Count) 个热区)" } else { "FAIL: $($r.acpiThermalZones.error)" }))
