$ErrorActionPreference = 'Stop'

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$installDir = 'C:\Program Files\OmenBatteryManager'
$serviceName = 'OmenBatteryManagerService'
$svcExe = "$installDir\OmenBatteryService.exe"

$elevatedScript = @"
`$ErrorActionPreference = 'Continue'
Get-Process -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
for (`$i = 0; `$i -lt 20; `$i++) {
    if (-not (Get-Process -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 150
}
`$svc = Get-Service -Name '$serviceName' -ErrorAction SilentlyContinue
if (`$svc) {
    Stop-Service -Name '$serviceName' -Force -ErrorAction SilentlyContinue
    for (`$i = 0; `$i -lt 20; `$i++) {
        Start-Sleep -Milliseconds 250
        `$cur = Get-Service -Name '$serviceName' -ErrorAction SilentlyContinue
        if (-not `$cur -or `$cur.Status -eq 'Stopped') { break }
    }
}
for (`$i = 0; `$i -lt 20; `$i++) {
    if (-not (Get-Process -Name 'OmenBatteryService' -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 250
}
if (Get-Process -Name 'OmenBatteryService' -ErrorAction SilentlyContinue) {
    Get-Process -Name 'OmenBatteryService' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}
if (Test-Path '$svcExe') {
    Start-Process -FilePath '$svcExe' -ArgumentList '--restore-normal' -Wait -NoNewWindow
}
if (`$svc) {
    sc.exe delete '$serviceName' | Out-Null
    for (`$i = 0; `$i -lt 40; `$i++) {
        Start-Sleep -Milliseconds 250
        if (-not (Get-Service -Name '$serviceName' -ErrorAction SilentlyContinue)) { break }
    }
}
if (Test-Path '$installDir') {
    Remove-Item -Path '$installDir' -Recurse -Force -ErrorAction SilentlyContinue
}
exit 0
"@

$b64 = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($elevatedScript))
Write-Host "Solicitando elevación UAC para desinstalar el servicio y restaurar EC Normal..." -ForegroundColor Yellow
try {
    $proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $b64)
} catch {
    Write-Host "Desinstalación cancelada (UAC rechazado): $($_.Exception.Message)" -ForegroundColor Yellow
    exit 1
}
if ($proc.ExitCode -ne 0) {
    Write-Host "La desinstalación elevada falló (ExitCode=$($proc.ExitCode))." -ForegroundColor Red
    exit $proc.ExitCode
}

Remove-ItemProperty -Path $runKey -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue
Write-Host "Desinstalación finalizada correctamente." -ForegroundColor Green
