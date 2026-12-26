$ErrorActionPreference = 'Stop'

$testsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $testsDir
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

$outExe = Join-Path $testsDir 'UnitTests.exe'

& $csc /nologo /warn:4 /target:exe /platform:x64 /out:$outExe `
    /main:OmenBatteryManager.Tests.UnitTests `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Management.dll `
    /reference:System.ServiceProcess.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.Web.Extensions.dll `
    (Join-Path $root 'Shared\Models.cs') `
    (Join-Path $root 'Shared\HpWmiController.cs') `
    (Join-Path $root 'Shared\GpuPowerController.cs') `
    (Join-Path $root 'Shared\RuntimeEstimator.cs') `
    (Join-Path $root 'Shared\PowerSaverController.cs') `
    (Join-Path $root 'Service\OmenBatteryService.cs') `
    (Join-Path $root 'TrayApp\DisplayPowerHelper.cs') `
    (Join-Path $root 'TrayApp\OmenBatteryTray.cs') `
    (Join-Path $testsDir 'UnitTests.cs')

if ($LASTEXITCODE -ne 0) {
    throw "Test compilation failed with exit code $LASTEXITCODE"
}

& $outExe @args
$rc = $LASTEXITCODE
Remove-Item $outExe -Force -ErrorAction SilentlyContinue
exit $rc
