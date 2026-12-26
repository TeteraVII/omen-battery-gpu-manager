$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "No se encontró el compilador C# en $csc"
}

$dist = Join-Path $root 'dist'
if (-not (Test-Path $dist)) {
    New-Item -ItemType Directory -Path $dist | Out-Null
}

$asmInfo = Join-Path $root 'Shared\AssemblyInfo.cs'
$models = Join-Path $root 'Shared\Models.cs'
$wmi = Join-Path $root 'Shared\HpWmiController.cs'
$gpu = Join-Path $root 'Shared\GpuPowerController.cs'
$runtime = Join-Path $root 'Shared\RuntimeEstimator.cs'
$powerSaver = Join-Path $root 'Shared\PowerSaverController.cs'
$svcSrc = Join-Path $root 'Service\OmenBatteryService.cs'
$displayHelper = Join-Path $root 'TrayApp\DisplayPowerHelper.cs'
$traySrc = Join-Path $root 'TrayApp\OmenBatteryTray.cs'

$svcOut = Join-Path $dist 'OmenBatteryService.exe'
$trayOut = Join-Path $dist 'OmenBatteryTray.exe'

Write-Host "Compilando OmenBatteryService.exe..." -ForegroundColor Cyan
& $csc /nologo /warn:4 /target:exe /platform:x64 /optimize+ /out:$svcOut `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Management.dll `
    /reference:System.ServiceProcess.dll `
    /reference:System.Web.Extensions.dll `
    $asmInfo $models $wmi $gpu $runtime $powerSaver $svcSrc
if ($LASTEXITCODE -ne 0) {
    throw "Fallo al compilar OmenBatteryService.exe (exit $LASTEXITCODE)"
}

Write-Host "Compilando OmenBatteryTray.exe..." -ForegroundColor Cyan
& $csc /nologo /warn:4 /target:winexe /platform:x64 /optimize+ /out:$trayOut `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Management.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.Web.Extensions.dll `
    $asmInfo $models $powerSaver $displayHelper $traySrc
if ($LASTEXITCODE -ne 0) {
    throw "Fallo al compilar OmenBatteryTray.exe (exit $LASTEXITCODE)"
}

Write-Host "Compilación completada correctamente:" -ForegroundColor Green
Get-ChildItem $dist | Select-Object Name, Length, LastWriteTime
