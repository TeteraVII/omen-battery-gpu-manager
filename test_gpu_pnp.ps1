$ErrorActionPreference = 'Stop'

$outFile = Join-Path $env:TEMP 'omen_gpu_pnp_test.txt'
if (Test-Path $outFile) { Remove-Item $outFile -Force }

$elevated = @'
$ErrorActionPreference = 'Continue'
$sb = New-Object System.Text.StringBuilder
function L($s) {
    $line = ("[{0}] {1}" -f (Get-Date).ToString('HH:mm:ss.fff'), $s)
    [void]$sb.AppendLine($line)
}

$gpuDev = Get-PnpDevice -Class Display -PresentOnly -ErrorAction SilentlyContinue |
    Where-Object { $_.InstanceId -like 'PCI\VEN_10DE*' } | Select-Object -First 1
if (-not $gpuDev) {
    L "ABORT: No NVIDIA dGPU (PCI\VEN_10DE*) found."
    $sb.ToString() | Out-File -FilePath '__OUTFILE__' -Encoding UTF8
    exit 2
}
$idGpu = $gpuDev.InstanceId
$parentProp = Get-PnpDeviceProperty -InstanceId $idGpu -KeyName 'DEVPKEY_Device_Parent' -ErrorAction SilentlyContinue
$idRootPort = if ($parentProp) { [string]$parentProp.Data } else { '' }
$idHda = ''
if ($idRootPort) {
    $siblings = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object {
        $_.InstanceId -ne $idGpu -and $_.InstanceId -like 'PCI\VEN_10DE*'
    }
    foreach ($sib in $siblings) {
        $sp = Get-PnpDeviceProperty -InstanceId $sib.InstanceId -KeyName 'DEVPKEY_Device_Parent' -ErrorAction SilentlyContinue
        if ($sp -and [string]$sp.Data -eq $idRootPort) {
            $idHda = $sib.InstanceId
            break
        }
    }
}

L ("Detected GPU: {0} ({1})" -f $gpuDev.FriendlyName, $idGpu)
L ("Detected Root Port: {0}" -f $idRootPort)
L ("Detected Sibling HDA: {0}" -f $idHda)

$code = @"
using System;
using System.Runtime.InteropServices;

public static class CfgMgrNative
{
    public const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
    public const uint CM_DISABLE_POLITE = 0x00000000;
    public const uint CM_DISABLE_UI_NOT_OK = 0x00000004;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);
}
"@

Add-Type -TypeDefinition $code -Language CSharp

function Get-PowerState([string]$instanceId) {
    if (-not $instanceId) { return -1 }
    try {
        $p = Get-PnpDeviceProperty -InstanceId $instanceId -KeyName 'DEVPKEY_Device_PowerData' -ErrorAction Stop
        if ($p -and $p.Data -and $p.Data.Length -ge 8) {
            return [BitConverter]::ToInt32($p.Data, 4)
        }
        return -1
    } catch {
        return -2
    }
}

function Get-GpuLuid([string]$instanceId) {
    try {
        $p = Get-PnpDeviceProperty -InstanceId $instanceId -KeyName '{60B193CB-5276-4D0F-96FC-F173ABAD3EC6} 2' -ErrorAction Stop
        if ($p -and $null -ne $p.Data) {
            [uint64]$v = [uint64]$p.Data
            return ("0x{0:X16}" -f $v)
        }
        return '<null>'
    } catch {
        return ("<err: {0}>" -f $_.Exception.Message)
    }
}

function Get-DevStatus([string]$instanceId) {
    if (-not $instanceId) { return @{ Rc = 1; DevInst = 0; Status = 0; Problem = 0; Found = $false } }
    [uint32]$devInst = 0
    $rc = [CfgMgrNative]::CM_Locate_DevNodeW([ref]$devInst, $instanceId, [CfgMgrNative]::CM_LOCATE_DEVNODE_NORMAL)
    if ($rc -ne 0) {
        return @{ Rc = $rc; DevInst = 0; Status = 0; Problem = 0; Found = $false }
    }
    [uint32]$st = 0
    [uint32]$pr = 0
    $rc2 = [CfgMgrNative]::CM_Get_DevNode_Status([ref]$st, [ref]$pr, $devInst, 0)
    return @{ Rc = $rc2; DevInst = $devInst; Status = $st; Problem = $pr; Found = $true }
}

function Sample-State([string]$label) {
    $pG = Get-PowerState $idGpu
    $pH = Get-PowerState $idHda
    $pR = Get-PowerState $idRootPort
    $ds = Get-DevStatus $idGpu
    $b = Get-CimInstance -Namespace root\wmi -ClassName BatteryStatus -ErrorAction SilentlyContinue
    $ac = if ($b) { $b.PowerOnline } else { '?' }
    $dis = if ($b) { $b.Discharging } else { '?' }
    $dr = if ($b) { $b.DischargeRate } else { -1 }
    $mv = if ($b) { $b.Voltage } else { -1 }
    $luid = Get-GpuLuid $idGpu
    L ("$label | dGPU=D$pG HDA=D$pH PCIe=D$pR | St=0x{0:X8} Prob={1} LUID={2} | AC={3} Dis={4} Rate={5}mW V={6}mV" -f $ds.Status, $ds.Problem, $luid, $ac, $dis, $dr, $mv)
    return @{ PGpu = $pG; PHda = $pH; PRoot = $pR; DischargeRate = $dr }
}

L "=== ELEVATION CHECK ==="
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$princ = New-Object Security.Principal.WindowsPrincipal($id)
L ("IsAdmin: " + $princ.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))

L "=== DISPLAY SAFETY GUARD ==="
$monitors = Get-PnpDevice -Class Monitor -PresentOnly -ErrorAction SilentlyContinue
$blocked = $false
foreach ($m in $monitors) {
    $mp = Get-PnpDeviceProperty -InstanceId $m.InstanceId -KeyName 'DEVPKEY_Device_Parent' -ErrorAction SilentlyContinue
    $parent = if ($mp) { [string]$mp.Data } else { '<unknown>' }
    L ("Monitor: {0} ({1}) -> Parent={2}" -f $m.FriendlyName, $m.InstanceId, $parent)
    if ($parent -eq $idGpu) {
        $blocked = $true
        L ("ABORT: Active monitor attached to NVIDIA dGPU: " + $m.InstanceId)
    }
}
if ($blocked) {
    $sb.ToString() | Out-File -FilePath '__OUTFILE__' -Encoding UTF8
    exit 99
}

L "=== BASELINE (3 samples, 2s) ==="
$baseRates = @()
for ($i = 1; $i -le 3; $i++) {
    $s = Sample-State ("BASE-$i")
    if ($s.DischargeRate -gt 0) { $baseRates += $s.DischargeRate }
    if ($i -lt 3) { Start-Sleep -Seconds 2 }
}
$avgBase = if ($baseRates.Count -gt 0) { [int](($baseRates | Measure-Object -Average).Average) } else { 0 }
L ("Baseline avg DischargeRate = $avgBase mW")

$dsGpu = Get-DevStatus $idGpu
$dsHda = Get-DevStatus $idHda
if (-not $dsGpu.Found) {
    L "ABORT: devInst not found for NVIDIA dGPU."
    $sb.ToString() | Out-File -FilePath '__OUTFILE__' -Encoding UTF8
    exit 2
}

$disabledGpu = $false
$disabledHda = $false
$flags = [CfgMgrNative]::CM_DISABLE_POLITE -bor [CfgMgrNative]::CM_DISABLE_UI_NOT_OK
L ("=== DISABLE TEST (flags=0x{0:X8}, NO CM_DISABLE_PERSIST) ===" -f $flags)

try {
    $rcG = [CfgMgrNative]::CM_Disable_DevNode($dsGpu.DevInst, $flags)
    L ("CM_Disable_DevNode(dGPU) => CONFIGRET={0} (0x{0:X})" -f $rcG)
    if ($rcG -eq 0) {
        $disabledGpu = $true
        Start-Sleep -Seconds 2
        $paradox = $false
        for ($i = 1; $i -le 4; $i++) {
            $s = Sample-State ("DISGPU-$i")
            if ($s.PRoot -ne 4 -or ($avgBase -gt 0 -and $s.DischargeRate -gt ($avgBase + 4000))) {
                $paradox = $true
            }
            if ($i -lt 4) { Start-Sleep -Seconds 2 }
        }
        if ($paradox -and $dsHda.Found) {
            L "D3cold paradox / PCIe!=D3 detected; also testing disabling sibling HDA..."
            $rcH = [CfgMgrNative]::CM_Disable_DevNode($dsHda.DevInst, $flags)
            L ("CM_Disable_DevNode(HDA) => CONFIGRET={0} (0x{0:X})" -f $rcH)
            if ($rcH -eq 0) {
                $disabledHda = $true
                Start-Sleep -Seconds 2
                for ($i = 1; $i -le 3; $i++) {
                    [void](Sample-State ("DISBOTH-$i"))
                    if ($i -lt 3) { Start-Sleep -Seconds 2 }
                }
            }
        }
    } elseif ($rcG -eq 0x17) {
        L "CR_REMOVE_VETOED (0x17): a process/service holds open handles to the dGPU."
    }
} finally {
    L "=== RESTORE (FINALLY) ==="
    if ($disabledHda) {
        $dsH2 = Get-DevStatus $idHda
        if ($dsH2.Found) {
            $rH = [CfgMgrNative]::CM_Enable_DevNode($dsH2.DevInst, 0)
            L ("CM_Enable_DevNode(HDA) => CONFIGRET={0} (0x{0:X})" -f $rH)
        }
    }
    if ($disabledGpu) {
        $dsG2 = Get-DevStatus $idGpu
        if ($dsG2.Found) {
            $rG = [CfgMgrNative]::CM_Enable_DevNode($dsG2.DevInst, 0)
            L ("CM_Enable_DevNode(dGPU) => CONFIGRET={0} (0x{0:X})" -f $rG)
        }
        Start-Sleep -Seconds 3
        for ($i = 1; $i -le 4; $i++) {
            [void](Sample-State ("RESTORE-$i"))
            if ($i -lt 4) { Start-Sleep -Seconds 3 }
        }
    }
}

L "=== TEST COMPLETE ==="
$sb.ToString() | Out-File -FilePath '__OUTFILE__' -Encoding UTF8
'@

$elevated = $elevated.Replace('__OUTFILE__', $outFile)
$b64 = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($elevated))
Write-Host "Requesting UAC elevation for safe non-persistent (~20s) NVIDIA dGPU PnP test..." -ForegroundColor Yellow
$proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $b64)
Write-Host ("Elevated ExitCode: " + $proc.ExitCode)
if (Test-Path $outFile) {
    Get-Content $outFile -Raw
    Remove-Item $outFile -Force
} else {
    Write-Output "ERROR: Report file not generated (UAC cancelled?)."
}
