$ErrorActionPreference = 'Stop'

Write-Host "Deteniendo OmenBatteryTray..." -ForegroundColor Cyan
Get-Process -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
Remove-ItemProperty -Path $runKey -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue

$installDir = 'C:\Program Files\OmenBatteryManager'
$serviceName = 'OmenBatteryManagerService'
$svcExe = "$installDir\OmenBatteryService.exe"

$elevatedScript = @"
`$ErrorActionPreference = 'Continue'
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
if (Test-Path '$svcExe') {
    Start-Process -FilePath '$svcExe' -ArgumentList '--restore-normal' -Wait -NoNewWindow
}
if (`$svc) {
    sc.exe delete '$serviceName' | Out-Null
    Start-Sleep -Seconds 1
}
if (Test-Path '$installDir') {
    Remove-Item -Path '$installDir' -Recurse -Force -ErrorAction SilentlyContinue
}
exit 0
"@

$b64 = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($elevatedScript))
Write-Host "Solicitando elevación UAC para desinstalar el servicio y restaurar EC Normal..." -ForegroundColor Yellow
$proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $b64)
if ($proc.ExitCode -ne 0) {
    Write-Host "La desinstalación elevada falló o fue cancelada (ExitCode=$($proc.ExitCode))." -ForegroundColor Red
    exit $proc.ExitCode
}
Write-Host "Desinstalación finalizada correctamente." -ForegroundColor Green
