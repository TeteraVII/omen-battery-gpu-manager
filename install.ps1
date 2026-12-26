$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'
$svcSrc = Join-Path $dist 'OmenBatteryService.exe'
$traySrc = Join-Path $dist 'OmenBatteryTray.exe'

if (-not (Test-Path $svcSrc) -or -not (Test-Path $traySrc)) {
    # Support flat extracted GitHub Release zip where binaries live next to install.ps1
    $svcSrc = Join-Path $root 'OmenBatteryService.exe'
    $traySrc = Join-Path $root 'OmenBatteryTray.exe'
}

if (-not (Test-Path $svcSrc) -or -not (Test-Path $traySrc)) {
    throw "Faltan binarios (OmenBatteryService.exe / OmenBatteryTray.exe) en $dist ni en $root. Ejecuta primero .\build.ps1 o extrae el zip de release completo."
}

Write-Host "Cerrando OmenBatteryTray si está en ejecución..." -ForegroundColor Cyan
Get-Process -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

$installDir = 'C:\Program Files\OmenBatteryManager'
$serviceName = 'OmenBatteryManagerService'
$selfTestLog = Join-Path $env:TEMP 'omen_battery_selftest.txt'
$installLog = Join-Path $env:TEMP 'omen_battery_install.txt'
if (Test-Path $selfTestLog) { Remove-Item $selfTestLog -Force }
if (Test-Path $installLog) { Remove-Item $installLog -Force }

$escSvcSrc = $svcSrc.Replace("'", "''")
$escTraySrc = $traySrc.Replace("'", "''")
$escSelfTestLog = $selfTestLog.Replace("'", "''")
$escInstallLog = $installLog.Replace("'", "''")

$elevatedScript = @"
`$ErrorActionPreference = 'Continue'
`$log = New-Object System.Text.StringBuilder
function L(`$s) { [void]`$log.AppendLine(`$s) }

try {
    L "=== STOP EXISTING TRAY & SERVICE ==="
    Get-Process -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    for (`$i = 0; `$i -lt 20; `$i++) {
        if (-not (Get-Process -Name 'OmenBatteryTray' -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 150
    }
    `$svc = Get-Service -Name '$serviceName' -ErrorAction SilentlyContinue
    if (`$svc) {
        if (`$svc.Status -ne 'Stopped') {
            Stop-Service -Name '$serviceName' -Force -ErrorAction SilentlyContinue
            for (`$i = 0; `$i -lt 20; `$i++) {
                Start-Sleep -Milliseconds 250
                `$cur = Get-Service -Name '$serviceName' -ErrorAction SilentlyContinue
                if (-not `$cur -or `$cur.Status -eq 'Stopped') { break }
            }
        }
        sc.exe delete '$serviceName' | Out-String | ForEach-Object { L `$_.Trim() }
        for (`$i = 0; `$i -lt 40; `$i++) {
            Start-Sleep -Milliseconds 250
            if (-not (Get-Service -Name '$serviceName' -ErrorAction SilentlyContinue)) { break }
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

    L "=== COPY BINARIES ==="
    if (-not (Test-Path '$installDir')) {
        New-Item -ItemType Directory -Path '$installDir' -Force -ErrorAction Stop | Out-Null
    }
    Copy-Item -Path '$escSvcSrc' -Destination '$installDir\OmenBatteryService.exe' -Force -ErrorAction Stop
    Copy-Item -Path '$escTraySrc' -Destination '$installDir\OmenBatteryTray.exe' -Force -ErrorAction Stop
    L "Copied to $installDir"

    L "=== RUN LIVE SELF-TEST ==="
    `$p = Start-Process -FilePath '$installDir\OmenBatteryService.exe' -ArgumentList '--self-test' -Wait -PassThru -NoNewWindow -RedirectStandardOutput '$escSelfTestLog' -RedirectStandardError '$escSelfTestLog.err'
    L ("SelfTestExitCode=" + `$p.ExitCode)
    if (`$p.ExitCode -ne 0) {
        L "ABORT: Self-test failed; service will not be installed."
        `$log.ToString() | Out-File -FilePath '$escInstallLog' -Encoding UTF8
        exit `$p.ExitCode
    }

    L "=== CREATE & START SERVICE ==="
    `$binPath = '"$installDir\OmenBatteryService.exe"'
    New-Service -Name '$serviceName' -BinaryPathName `$binPath -DisplayName 'OMEN Battery Manager Service' -Description 'HP OMEN Battery Charge Limit Manager (WMI 0x2B + BIOS)' -StartupType Automatic -ErrorAction Stop | Out-String | ForEach-Object { L `$_.Trim() }
    sc.exe failure '$serviceName' reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-String | ForEach-Object { L `$_.Trim() }
    Start-Service -Name '$serviceName' -ErrorAction Stop
    Start-Sleep -Seconds 1
    `$s = Get-Service -Name '$serviceName'
    L ("ServiceStatus=" + `$s.Status)
    `$log.ToString() | Out-File -FilePath '$escInstallLog' -Encoding UTF8
    exit 0
} catch {
    L ("ERROR: " + `$_.Exception.Message)
    `$log.ToString() | Out-File -FilePath '$escInstallLog' -Encoding UTF8
    exit 10
}
"@

$b64 = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($elevatedScript))
Write-Host "Solicitando elevación UAC para ejecutar el self-test e instalar el servicio..." -ForegroundColor Yellow
try {
    $proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $b64)
} catch {
    throw "Elevación UAC cancelada o no disponible: $($_.Exception.Message)"
}

Write-Host "`n=== RESULTADO SELF-TEST ===" -ForegroundColor Cyan
if (Test-Path $selfTestLog) {
    Get-Content $selfTestLog -Raw
    Remove-Item $selfTestLog -Force
}
if (Test-Path "$selfTestLog.err") {
    $errText = Get-Content "$selfTestLog.err" -Raw
    if ($errText) { Write-Host "STDERR: $errText" -ForegroundColor Red }
    Remove-Item "$selfTestLog.err" -Force
}

Write-Host "`n=== RESULTADO INSTALACIÓN ===" -ForegroundColor Cyan
if (Test-Path $installLog) {
    Get-Content $installLog -Raw
    Remove-Item $installLog -Force
}

if ($proc.ExitCode -ne 0) {
    throw "La instalación elevada falló con código $($proc.ExitCode)."
}

Write-Host "Registrando inicio automático de OmenBatteryTray en HKCU Run..." -ForegroundColor Cyan
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$trayInstalled = "$installDir\OmenBatteryTray.exe"
Set-ItemProperty -Path $runKey -Name 'OmenBatteryTray' -Value ('"' + $trayInstalled + '"')

Write-Host "Iniciando OmenBatteryTray.exe..." -ForegroundColor Cyan
Start-Process -FilePath 'explorer.exe' -ArgumentList ('"' + $trayInstalled + '"')

Write-Host "Instalación completada correctamente." -ForegroundColor Green
