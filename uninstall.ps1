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
    Start-Sleep -Seconds 2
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
"@

$b64 = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($elevatedScript))
Write-Host "Solicitando elevación UAC para desinstalar el servicio y restaurar EC Normal..." -ForegroundColor Yellow
$proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $b64)
Write-Host "Desinstalación finalizada (ExitCode=$($proc.ExitCode))." -ForegroundColor Green
