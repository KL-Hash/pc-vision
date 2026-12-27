$ErrorActionPreference = "Continue"
Write-Host "`n=== PC Vision 环境检查（只读）===`n" -ForegroundColor Cyan

$os = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$gpu = Get-CimInstance Win32_VideoController
$ramGB = [math]::Round($os.TotalVisibleMemorySize / 1MB, 2)
$disks = Get-CimInstance Win32_DiskDrive

[pscustomobject]@{
    Windows = $os.Caption
    Version = $os.Version
    Build = $os.BuildNumber
    Architecture = $env:PROCESSOR_ARCHITECTURE
    CPU = $cpu.Name
    LogicalProcessors = $cpu.NumberOfLogicalProcessors
    PhysicalCores = $cpu.NumberOfCores
    MemoryGB = $ramGB
} | Format-List

Write-Host "GPU:" -ForegroundColor Yellow
$gpu | Select-Object Name, DriverVersion, AdapterRAM | Format-Table -AutoSize

Write-Host "Physical disks:" -ForegroundColor Yellow
$disks | Select-Object Model, MediaType, Size, Status | Format-Table -AutoSize

Write-Host "Toolchain:" -ForegroundColor Yellow
foreach ($tool in @("dotnet", "node", "npm", "git", "rustc", "cargo")) {
    $cmd = Get-Command $tool -ErrorAction SilentlyContinue
    if ($cmd) {
        $v = (& $tool --version 2>&1 | Select-Object -First 1)
        Write-Host ("{0}: {1}" -f $tool, $v) -ForegroundColor Green
    } else {
        Write-Host ("{0}: NOT FOUND" -f $tool) -ForegroundColor Red
    }
}

Write-Host "`n.NET SDKs:" -ForegroundColor Yellow
if (Get-Command dotnet -ErrorAction SilentlyContinue) { dotnet --list-sdks }

Write-Host "`nNetwork adapters:" -ForegroundColor Yellow
Get-NetIPConfiguration | Select-Object InterfaceAlias, IPv4Address, IPv4DefaultGateway, DNSServer |
    Format-Table -Wrap -AutoSize

Write-Host "`n检查完成。此脚本没有安装、删除或修改任何软件/系统设置。" -ForegroundColor Cyan
