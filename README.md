# OMEN Battery & GPU Manager

A lightweight, zero-dependency Windows system tray app + `LocalSystem` service for **HP OMEN** and **Victus** laptops. Built with pure C# (.NET Framework 4.x, compiled with built-in `csc.exe`) — no third-party runtimes, no heavy Electron wrappers, and no BIOS reboots required for daily battery management.

## Features

### 1. Battery Charge Limiting (`Batería` tab)
- **Custom charge limit (50%–100%)** with quick presets (`60%`, `75%`, `80%`, `90%`, `100%`) and configurable hysteresis using HP's native WMI interface (`root\wmi:hpqBIntM`, command `0x2B` `GBCO`/`SBCO`).
- **One-time 100% charge** button — automatically restores your limit once you unplug AC.
- **Native BIOS toggles without entering F10** (`root\HP\InstrumentedBIOS`): toggle *Adaptive Battery Extender* and *Battery Health Manager*.
- **Real battery runtime & charging ETA**: 3-minute recency-weighted, 10%-trimmed rolling average watt estimator that rejects brief CPU spikes and models smooth CC+CV charging taper.
- **Adaptive polling**: refreshes every **1 s** while the flyout is open and every **10 s** while minimized in the tray.

### 2. Power Saving Profiles (`Ahorro` tab)
- **One-click presets**: `Eco Máximo`, `Equilibrado`, and `Rendimiento` with live active Windows Power Mode indicator.
- **DC-only CPU tuning** (never throttles AC gaming performance): CPU Turbo Boost mode on battery, maximum processor state, PCIe ASPM, and Windows Energy Saver threshold.
- **Automatic AC ↔ Battery switching**: Windows Power Overlay, display refresh rate (Hz, with safe nearest-Hz fallback for external displays), and independent AC/battery brightness.
- **Smart alerts**: debounced tray notifications if the laptop stays on battery with the dGPU awake or high watt draw.
- **Windows Fast Startup toggle (`HiberbootEnabled`)** to help keep charge limits active even when shut down.

### 3. Zero-Wake NVIDIA dGPU Monitor & Control (`GPU NVIDIA` tab)
- **Auto-discovers** your NVIDIA dGPU (`PCI\VEN_10DE`), its sibling HD Audio controller, and its parent PCIe root port via `cfgmgr32.dll` (no hardcoded hardware IDs).
- **100% Zero-Wake passive monitoring**: reads `DEVPKEY_Device_PowerData` on all 3 devices to distinguish true **`D3cold` (~0 W)**, **`D3hot`**, **`D0`**, and **`Disabled (PnP)`** — never calls `nvidia-smi`/NVML/DXGI.
- **Mode 1 — Sleep to `D3cold` (Recommended)**: non-blocking background WDDM process scan (`> 0 MB` filter), adapter **Bounce** (`CM_Disable_DevNode` → `CM_Enable_DevNode`), safe user-process closer (with protected system safelist), and one-click fixer for productivity apps forced to high performance in `HKCU\...\UserGpuPreferences`.
- **Mode 2 — Non-persistent PnP Disable / Enable (No reboot)**: hides the dGPU from apps without rebooting, protected by:
  - **Display Safety Guard** (refuses to disable if an active monitor is attached to the dGPU via HDMI or Advanced Optimus DDS).
  - **No `CM_DISABLE_PERSIST`** (a cold reboot always restores the dGPU automatically).
  - **Modern Standby (`S0ix`) & Shutdown auto-restore** via `PowerRegisterSuspendResumeNotification`.

## Important Technical & Safety Notes

- **Strict EC command allowlist**: `HpWmiController.SetEcChargeMode` only allows `0x00` (Normal) and `0x05` (Inhibit / AC passthrough). Dangerous modes (`0x06` Shipping Mode, `0x07` Storage Mode) are blocked.
- **Read-back verification**: On HP AMI firmware, `SBCO` always returns `rwReturnCode = 0` (`PASS`) even when rejected by the EC. Every write waits ~350 ms and verifies the actual hardware state via `GBCO` (`Data[0]`: `0x00` idle, `0x01`/`0x03` charging, `0x02` discharging, `0x04`/`0x05` inhibited).
- **The D3cold Paradox (PnP Disable vs. Driver Idle)**: On tested HP OMEN hardware (`AMD` + `RTX 5070`), disabling the dGPU via PnP unloads `nvlddmkm.sys`, which leaves the parent PCIe root port stuck in `D0` and **increases** idle battery draw by ~14 W compared to leaving the GPU enabled in `D3cold` (~0 W). Use **Mode 1 (`D3cold`)** for maximum battery life; Mode 2 is only for hiding the GPU from apps.
- **Elevated service**: `OmenBatteryManagerService` runs as `LocalSystem` and exposes a local-only Named Pipe (`OmenBatteryManagerPipe`, explicitly denying `NetworkSid`) accessible to local authenticated users so the tray app needs no UAC prompt on startup.

## Quick Install (Pre-built Release)

1. Download the latest `OmenBatteryManager-v*.zip` from [GitHub Releases](https://github.com/TeteraVII/omen-battery-gpu-manager/releases).
2. Extract the zip and run `.\install.ps1` in PowerShell (triggers one UAC prompt, runs the live EC/BIOS/GPU self-test, installs the service, and launches the tray app).
3. To uninstall cleanly and restore EC Normal mode, run `.\uninstall.ps1`.

## Build, Install & Test from Source (Zero External Dependencies)

Requires Windows 10/11 with the built-in .NET Framework 4.x compiler (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`).

```powershell
# 1. Compile dist\OmenBatteryService.exe and dist\OmenBatteryTray.exe
.\build.ps1

# 2. Run automated test suite (runtime math, config, power saver, display, GPU, UI)
.\tests\RunTests.ps1

# 3. Install service + tray autostart (triggers one UAC prompt & live self-test)
.\install.ps1

# Optional: Remove service, autostart, and restore EC to Normal
.\uninstall.ps1
```

Logs and configuration are stored in `C:\ProgramData\OmenBatteryManager\`.

## Tested Hardware

- **HP OMEN Gaming Laptop 16-ap0xxx** (AMI BIOS `F.13`, Windows 11, Modern Standby S0ix)
- Should work on most recent HP OMEN / Victus laptops exposing `root\wmi:hpqBIntM` (`0x2B`), `root\HP\InstrumentedBIOS`, and an NVIDIA dGPU. Use `.\test_gpu_pnp.ps1` to safely measure whether PnP disable keeps your root port in `D3cold` or `D0`.

## Resumen en español

**OMEN Battery & GPU Manager** es una aplicación ligera y sin dependencias externas para portátiles **HP OMEN / Victus** en Windows 10/11. Permite:
- Limitar la carga máxima de la batería (`50%–100%`) y activar la carga al `100% (1 vez)` desde la bandeja del sistema usando WMI `0x2B` de HP, además de cambiar ajustes nativos de BIOS sin reiniciar a F10.
- Ver la **autonomía real** estimada mediante media recortada ponderada de los últimos 3 minutos.
- Usar la pestaña **`Ahorro`**: presets (`Eco Máximo`, `Equilibrado`, `Rendimiento`), Turbo Boost del procesador solo en batería, modo de energía de Windows, brillo y Hz automáticos AC ↔ Batería, alertas de consumo alto y control de Inicio Rápido.
- Monitorizar la dGPU NVIDIA en modo **Zero-Wake** (`D3cold ~0 W`, `D3hot`, `D0`), forzar su regreso a reposo (*Bounce*), pasar apps forzadas a la iGPU y, si lo necesitas, deshabilitarla/habilitarla por PnP sin reiniciar (con guardia de pantalla y reactivación automática antes de suspender o apagar).

## License

[MIT](LICENSE)
