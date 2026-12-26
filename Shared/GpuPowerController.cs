using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace OmenBatteryManager.Shared
{
    public static class GpuPowerController
    {
        private static readonly object GpuLock = new object();
        private static string _cachedGpuInstanceId = "";
        private static string _cachedGpuName = "NVIDIA dGPU";
        private static string _lastGpuAction = "";
        private static DateTime _lastProcScanUtc = DateTime.MinValue;
        private static GpuProcessInfo[] _cachedProcs = new GpuProcessInfo[0];
        private static string _cachedProcNote = "";
        private static ulong _cachedProcLuid = 0;
        private static bool _procScanInFlight = false;
        private static int _procScanGeneration = 0;

        private const uint CR_SUCCESS = 0x00000000;
        private const uint CR_BUFFER_SMALL = 0x0000001A;
        private const uint CR_REMOVE_VETOED = 0x00000017;
        private const uint CM_LOCATE_DEVNODE_NORMAL = 0x00000000;
        private const uint CM_DISABLE_POLITE = 0x00000000;
        private const uint CM_DISABLE_UI_NOT_OK = 0x00000004;
        // NEVER use CM_DISABLE_PERSIST (0x08) so a cold reboot always restores the GPU automatically.

        private const uint DN_STARTED = 0x00000008;
        private const uint DN_NEED_RESTART = 0x00000100;
        private const uint DN_HAS_PROBLEM = 0x00000400;
        private const uint CM_PROB_DISABLED = 22;

        private static readonly string[] ProtectedProcessNames = new string[]
        {
            "system", "idle", "dwm", "csrss", "wininit", "winlogon", "logonui", "services", "lsass", "smss", "svchost",
            "sihost", "shellexperiencehost", "startmenuexperiencehost", "textinputhost", "lockapp",
            "fontdrvhost", "audiodg", "ctfmon", "wmiprvse", "conhost", "dashost",
            "radeonsoftware", "amdrsserv", "nvcontainer", "nvdisplay.container",
            "omencommandcenterbackground", "omenbatteryservice", "omenbatterytray", "explorer"
        };

        private static readonly Regex PidRegex = new Regex(@"pid_(\d+)_", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;

            public DEVPROPKEY(Guid g, uint p)
            {
                fmtid = g;
                pid = p;
            }
        }

        private static DEVPROPKEY DEVPKEY_Device_PowerData =
            new DEVPROPKEY(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 32);

        private static DEVPROPKEY DEVPKEY_GPU_LUID =
            new DEVPROPKEY(new Guid("60B193CB-5276-4D0F-96FC-F173ABAD3EC6"), 2);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_Child(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_Sibling(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_IDW(uint dnDevInst, StringBuilder buffer, int bufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_DevNode_PropertyW(
            uint dnDevInst,
            ref DEVPROPKEY propertyKey,
            out uint propertyType,
            byte[] propertyBuffer,
            ref uint propertyBufferSize,
            uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);

        private static string GetDeviceId(uint devInst)
        {
            StringBuilder sb = new StringBuilder(512);
            uint rc = CM_Get_Device_IDW(devInst, sb, sb.Capacity, 0);
            if (rc == CR_SUCCESS) return sb.ToString();
            return "";
        }

        private static bool LocateGpu(out uint gpuDevInst)
        {
            gpuDevInst = 0;
            if (!string.IsNullOrEmpty(_cachedGpuInstanceId))
            {
                if (CM_Locate_DevNodeW(out gpuDevInst, _cachedGpuInstanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
                {
                    return true;
                }
            }

            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                    "SELECT PNPDeviceID, Name FROM Win32_PnPEntity WHERE PNPClass = 'Display' AND PNPDeviceID LIKE 'PCI\\\\VEN_10DE%'"))
                using (ManagementObjectCollection col = s.Get())
                {
                    foreach (ManagementObject mo in col)
                    {
                        using (mo)
                        {
                            string id = mo["PNPDeviceID"] as string;
                            string name = mo["Name"] as string;
                            if (!string.IsNullOrEmpty(id))
                            {
                                if (CM_Locate_DevNodeW(out gpuDevInst, id, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
                                {
                                    _cachedGpuInstanceId = id;
                                    if (!string.IsNullOrEmpty(name))
                                    {
                                        _cachedGpuName = name.Trim();
                                    }
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(
                    "SELECT PNPDeviceID, Name FROM Win32_VideoController WHERE PNPDeviceID LIKE 'PCI\\\\VEN_10DE%'"))
                using (ManagementObjectCollection col = s.Get())
                {
                    foreach (ManagementObject mo in col)
                    {
                        using (mo)
                        {
                            string id = mo["PNPDeviceID"] as string;
                            string name = mo["Name"] as string;
                            if (!string.IsNullOrEmpty(id))
                            {
                                if (CM_Locate_DevNodeW(out gpuDevInst, id, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
                                {
                                    _cachedGpuInstanceId = id;
                                    if (!string.IsNullOrEmpty(name))
                                    {
                                        _cachedGpuName = name.Trim();
                                    }
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static uint FindSiblingHda(uint rootPortDevInst, uint gpuDevInst)
        {
            if (rootPortDevInst == 0) return 0;
            uint child;
            if (CM_Get_Child(out child, rootPortDevInst, 0) != CR_SUCCESS) return 0;
            uint cur = child;
            for (int i = 0; i < 64; i++)
            {
                if (cur != gpuDevInst)
                {
                    string id = GetDeviceId(cur);
                    if (!string.IsNullOrEmpty(id) && id.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return cur;
                    }
                }
                uint next;
                if (CM_Get_Sibling(out next, cur, 0) != CR_SUCCESS) break;
                cur = next;
            }
            return 0;
        }

        private static int ReadPowerState(uint devInst)
        {
            if (devInst == 0) return -1;
            DEVPROPKEY key = DEVPKEY_Device_PowerData;
            uint propType = 0;
            uint size = 64;
            byte[] buf = new byte[size];
            uint rc = CM_Get_DevNode_PropertyW(devInst, ref key, out propType, buf, ref size, 0);
            if (rc == CR_BUFFER_SMALL && size > 0 && size <= 512)
            {
                buf = new byte[size];
                rc = CM_Get_DevNode_PropertyW(devInst, ref key, out propType, buf, ref size, 0);
            }
            if (rc == CR_SUCCESS && size >= 8)
            {
                return BitConverter.ToInt32(buf, 4);
            }
            return -1;
        }

        private static ulong ReadGpuLuid(uint gpuDevInst)
        {
            if (gpuDevInst == 0) return 0;
            DEVPROPKEY key = DEVPKEY_GPU_LUID;
            uint propType = 0;
            uint size = 8;
            byte[] buf = new byte[8];
            uint rc = CM_Get_DevNode_PropertyW(gpuDevInst, ref key, out propType, buf, ref size, 0);
            if (rc == CR_SUCCESS && size >= 8)
            {
                return BitConverter.ToUInt64(buf, 0);
            }
            return 0;
        }

        private static string FormatLuidToken(ulong luid)
        {
            uint high = (uint)(luid >> 32);
            uint low = (uint)(luid & 0xFFFFFFFF);
            return string.Format("luid_0x{0:x8}_0x{1:x8}", high, low);
        }

        private static string[] GetAttachedMonitors(uint gpuDevInst)
        {
            List<string> list = new List<string>();
            if (gpuDevInst == 0) return list.ToArray();

            uint child;
            if (CM_Get_Child(out child, gpuDevInst, 0) != CR_SUCCESS) return list.ToArray();

            uint cur = child;
            for (int i = 0; i < 64; i++)
            {
                string id = GetDeviceId(cur);
                if (!string.IsNullOrEmpty(id) && id.StartsWith("DISPLAY\\", StringComparison.OrdinalIgnoreCase))
                {
                    uint st, prob;
                    if (CM_Get_DevNode_Status(out st, out prob, cur, 0) == CR_SUCCESS)
                    {
                        if ((st & DN_STARTED) != 0)
                        {
                            list.Add(id);
                        }
                    }
                }
                uint next;
                if (CM_Get_Sibling(out next, cur, 0) != CR_SUCCESS) break;
                cur = next;
            }
            return list.ToArray();
        }

        public static bool IsProtectedProcessName(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            string low = name.Trim().ToLowerInvariant();
            for (int i = 0; i < ProtectedProcessNames.Length; i++)
            {
                if (low == ProtectedProcessNames[i]) return true;
            }
            return false;
        }

        private static void AccumulateCategoryCounter(
            InstanceDataCollection col,
            string luidToken,
            Dictionary<int, double> bucket)
        {
            if (col == null) return;
            foreach (InstanceData id in col.Values)
            {
                if (id == null || string.IsNullOrEmpty(id.InstanceName)) continue;
                if (id.InstanceName.IndexOf(luidToken, StringComparison.OrdinalIgnoreCase) < 0) continue;

                long raw = id.Sample.RawValue;
                if (raw <= 0) continue;

                Match m = PidRegex.Match(id.InstanceName);
                if (!m.Success) continue;
                int pid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;

                bucket[pid] = (bucket.ContainsKey(pid) ? bucket[pid] : 0.0) + raw;
            }
        }

        private static GpuProcessInfo[] ReadActiveGpuProcesses(string luidToken, out string note)
        {
            note = "";
            List<GpuProcessInfo> result = new List<GpuProcessInfo>();
            if (string.IsNullOrEmpty(luidToken))
            {
                return result.ToArray();
            }

            Dictionary<int, double> dedicated = new Dictionary<int, double>();
            Dictionary<int, double> shared = new Dictionary<int, double>();

            try
            {
                PerformanceCounterCategory cat = new PerformanceCounterCategory("GPU Process Memory");
                InstanceDataCollectionCollection data = cat.ReadCategory();
                if (data != null)
                {
                    if (data.Contains("Dedicated Usage"))
                    {
                        AccumulateCategoryCounter(data["Dedicated Usage"], luidToken, dedicated);
                    }
                    if (data.Contains("Shared Usage"))
                    {
                        AccumulateCategoryCounter(data["Shared Usage"], luidToken, shared);
                    }
                }

                HashSet<int> pids = new HashSet<int>();
                foreach (int k in dedicated.Keys) pids.Add(k);
                foreach (int k in shared.Keys) pids.Add(k);

                foreach (int pid in pids)
                {
                    string name = "PID " + pid;
                    bool isProtected = false;
                    try
                    {
                        using (Process p = Process.GetProcessById(pid))
                        {
                            name = p.ProcessName;
                            isProtected = (p.SessionId == 0) || IsProtectedProcessName(name);
                        }
                    }
                    catch
                    {
                        isProtected = true;
                    }

                    GpuProcessInfo info = new GpuProcessInfo();
                    info.Pid = pid;
                    info.Name = name;
                    info.DedicatedMb = dedicated.ContainsKey(pid) ? Math.Round(dedicated[pid] / (1024.0 * 1024.0), 1) : 0;
                    info.SharedMb = shared.ContainsKey(pid) ? Math.Round(shared[pid] / (1024.0 * 1024.0), 1) : 0;
                    info.Protected = isProtected;
                    result.Add(info);
                }

                result.Sort(delegate(GpuProcessInfo a, GpuProcessInfo b)
                {
                    double ta = a.DedicatedMb + a.SharedMb;
                    double tb = b.DedicatedMb + b.SharedMb;
                    return tb.CompareTo(ta);
                });
            }
            catch (Exception ex)
            {
                note = "No se pudieron leer contadores WDDM: " + ex.Message;
            }

            return result.ToArray();
        }

        public static bool IsGpuDisabledPnp()
        {
            lock (GpuLock)
            {
                uint gpuDevInst;
                if (!LocateGpu(out gpuDevInst)) return false;
                uint st, prob;
                if (CM_Get_DevNode_Status(out st, out prob, gpuDevInst, 0) != CR_SUCCESS) return false;
                return ((st & DN_HAS_PROBLEM) != 0 && prob == CM_PROB_DISABLED);
            }
        }

        public static GpuStatus ReadGpuStatus(bool includeProcesses)
        {
            return ReadGpuStatus(includeProcesses, false, false);
        }

        public static GpuStatus ReadGpuStatus(bool includeProcesses, bool forceRefreshProcesses)
        {
            return ReadGpuStatus(includeProcesses, forceRefreshProcesses, false);
        }

        public static GpuStatus ReadGpuStatus(bool includeProcesses, bool forceRefreshProcesses, bool syncScan)
        {
            lock (GpuLock)
            {
                return ReadGpuStatusUnlocked(includeProcesses, forceRefreshProcesses, syncScan);
            }
        }

        private static GpuStatus ReadGpuStatusUnlocked(bool includeProcesses)
        {
            return ReadGpuStatusUnlocked(includeProcesses, true, true);
        }

        private static void TriggerBackgroundProcessScan(ulong luid)
        {
            if (_procScanInFlight) return;
            _procScanInFlight = true;
            int myGeneration = _procScanGeneration;
            string luidToken = FormatLuidToken(luid);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    string note;
                    GpuProcessInfo[] scanned = ReadActiveGpuProcesses(luidToken, out note);
                    lock (GpuLock)
                    {
                        if (myGeneration == _procScanGeneration)
                        {
                            _cachedProcs = scanned;
                            _cachedProcLuid = luid;
                            _lastProcScanUtc = DateTime.UtcNow;
                            if (!string.IsNullOrEmpty(note))
                            {
                                _cachedProcNote = note;
                            }
                            else if (scanned.Length == 0)
                            {
                                _cachedProcNote = "Despierta sin uso WDDM >0 MB (posible sondeo NVML/sensor o transición reciente).";
                            }
                            else
                            {
                                _cachedProcNote = "";
                            }
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    lock (GpuLock)
                    {
                        _procScanInFlight = false;
                    }
                }
            });
        }

        public static void ClassifyGpuState(
            bool isDisabledPnp,
            int gpuPowerState,
            int hdaPowerState,
            int rootPortPowerState,
            out string stateCode,
            out string stateLabel)
        {
            bool hdaSleeping = (hdaPowerState == 4 || hdaPowerState < 0);
            if (isDisabledPnp)
            {
                stateCode = "DisabledPnp";
                stateLabel = rootPortPowerState == 1
                    ? "Deshabilitada PnP (PCIe en D0!)"
                    : "Deshabilitada (PnP)";
            }
            else if (gpuPowerState == 4 && hdaSleeping && rootPortPowerState == 4)
            {
                stateCode = "D3cold";
                stateLabel = "Apagada (D3cold ~0 W)";
            }
            else if (gpuPowerState == 4 && (rootPortPowerState == 1 || hdaPowerState == 1))
            {
                stateCode = "D3hot";
                stateLabel = "Reposo parcial (D3hot)";
            }
            else if (gpuPowerState == 1)
            {
                stateCode = "D0";
                stateLabel = "Despierta (D0)";
            }
            else
            {
                stateCode = "Unknown";
                stateLabel = string.Format("Estado D{0}/D{1}/D{2}", gpuPowerState, hdaPowerState, rootPortPowerState);
            }
        }

        private static GpuStatus ReadGpuStatusUnlocked(bool includeProcesses, bool forceRefreshProcesses, bool syncScan)
        {
            GpuStatus gs = new GpuStatus();
            gs.LastGpuAction = _lastGpuAction;

            uint gpuDevInst;
            if (!LocateGpu(out gpuDevInst))
            {
                gs.Found = false;
                gs.StateCode = "Unknown";
                gs.StateLabel = "No encontrada";
                gs.Error = "No se encontró ninguna dGPU NVIDIA (PCI\\VEN_10DE).";
                return gs;
            }

            gs.Found = true;
            gs.GpuName = _cachedGpuName;
            uint rootPortDevInst = 0;
            CM_Get_Parent(out rootPortDevInst, gpuDevInst, 0);
            uint hdaDevInst = FindSiblingHda(rootPortDevInst, gpuDevInst);

            uint st = 0;
            uint prob = 0;
            CM_Get_DevNode_Status(out st, out prob, gpuDevInst, 0);
            gs.IsDisabledPnp = ((st & DN_HAS_PROBLEM) != 0 && prob == CM_PROB_DISABLED);
            gs.NeedsRestart = ((st & DN_NEED_RESTART) != 0);

            gs.GpuPowerState = ReadPowerState(gpuDevInst);
            gs.HdaPowerState = ReadPowerState(hdaDevInst);
            gs.Gpp9PowerState = ReadPowerState(rootPortDevInst);

            ulong luid = ReadGpuLuid(gpuDevInst);
            if (luid != 0)
            {
                gs.LuidHex = string.Format("0x{0:X16}", luid);
            }

            gs.AttachedMonitors = GetAttachedMonitors(gpuDevInst);

            string stateCode;
            string stateLabel;
            ClassifyGpuState(gs.IsDisabledPnp, gs.GpuPowerState, gs.HdaPowerState, gs.Gpp9PowerState, out stateCode, out stateLabel);
            gs.StateCode = stateCode;
            gs.StateLabel = stateLabel;

            if (includeProcesses && !gs.IsDisabledPnp && gs.GpuPowerState == 1 && luid != 0)
            {
                bool needScan = forceRefreshProcesses ||
                                (_cachedProcLuid != luid) ||
                                ((DateTime.UtcNow - _lastProcScanUtc).TotalSeconds >= 3.0);
                if (needScan)
                {
                    if (syncScan)
                    {
                        string note;
                        GpuProcessInfo[] scanned = ReadActiveGpuProcesses(FormatLuidToken(luid), out note);
                        _cachedProcs = scanned;
                        _cachedProcLuid = luid;
                        _lastProcScanUtc = DateTime.UtcNow;
                        if (!string.IsNullOrEmpty(note))
                        {
                            _cachedProcNote = note;
                        }
                        else if (scanned.Length == 0)
                        {
                            _cachedProcNote = "Despierta sin uso WDDM >0 MB (posible sondeo NVML/sensor o transición reciente).";
                        }
                        else
                        {
                            _cachedProcNote = "";
                        }
                    }
                    else
                    {
                        if (_cachedProcLuid != luid || _lastProcScanUtc == DateTime.MinValue)
                        {
                            _cachedProcs = new GpuProcessInfo[0];
                            _cachedProcNote = "Escaneando procesos WDDM en segundo plano...";
                        }
                        TriggerBackgroundProcessScan(luid);
                    }
                }
                gs.ActiveProcesses = _cachedProcs;
                gs.ProcessNote = _cachedProcNote;
            }
            else if (gs.StateCode == "D3cold" || gs.IsDisabledPnp)
            {
                _procScanGeneration++;
                _cachedProcs = new GpuProcessInfo[0];
                _cachedProcNote = "";
                _lastProcScanUtc = DateTime.MinValue;
                if (gs.StateCode == "D3cold")
                {
                    gs.ProcessNote = "En D3cold (~0 W). Ninguna app la mantiene despierta.";
                }
            }

            return gs;
        }

        public static GpuStatus SleepBounceGpu()
        {
            lock (GpuLock)
            {
                uint gpuDevInst;
                if (!LocateGpu(out gpuDevInst))
                {
                    GpuStatus nf = new GpuStatus();
                    nf.Error = "No se encontró ninguna dGPU NVIDIA.";
                    return nf;
                }

                string[] monitors = GetAttachedMonitors(gpuDevInst);
                if (monitors.Length > 0)
                {
                    GpuStatus blocked = ReadGpuStatusUnlocked(false);
                    blocked.Error = "Bloqueado por seguridad: hay pantalla activa en la dGPU NVIDIA (" + string.Join(", ", monitors) + ").";
                    return blocked;
                }

                Logger.Write("GPU Bounce: deshabilitando dGPU NVIDIA temporalmente (sin persistencia)...");
                uint rcDis = CM_Disable_DevNode(gpuDevInst, CM_DISABLE_POLITE | CM_DISABLE_UI_NOT_OK);
                if (rcDis == CR_REMOVE_VETOED)
                {
                    GpuStatus veto = ReadGpuStatusUnlocked(true);
                    veto.Error = "El driver vetó el reinicio (CR_REMOVE_VETOED). Cierra las apps activas en la dGPU primero.";
                    Logger.Write("GPU Bounce: CR_REMOVE_VETOED (0x17).");
                    return veto;
                }
                if (rcDis != CR_SUCCESS)
                {
                    GpuStatus err = ReadGpuStatusUnlocked(false);
                    err.Error = string.Format("CM_Disable_DevNode falló (CONFIGRET=0x{0:X}).", rcDis);
                    Logger.Write("GPU Bounce: disable error 0x" + rcDis.ToString("X"));
                    return err;
                }

                Thread.Sleep(1800);

                uint gpuDevInst2;
                if (LocateGpu(out gpuDevInst2))
                {
                    uint rcEn = CM_Enable_DevNode(gpuDevInst2, 0);
                    Logger.Write(string.Format("GPU Bounce: CM_Enable_DevNode => 0x{0:X}", rcEn));
                }
                else
                {
                    Logger.Write("GPU Bounce: intentando re-habilitar devInst original.");
                    CM_Enable_DevNode(gpuDevInst, 0);
                }

                Thread.Sleep(1200);
                _lastGpuAction = "Bounce completado (adaptador reiniciado para volver a D3cold).";
                return ReadGpuStatusUnlocked(true);
            }
        }

        public static GpuStatus DisableGpuPnp()
        {
            lock (GpuLock)
            {
                uint gpuDevInst;
                if (!LocateGpu(out gpuDevInst))
                {
                    GpuStatus nf = new GpuStatus();
                    nf.Error = "No se encontró ninguna dGPU NVIDIA.";
                    return nf;
                }

                string[] monitors = GetAttachedMonitors(gpuDevInst);
                if (monitors.Length > 0)
                {
                    GpuStatus blocked = ReadGpuStatusUnlocked(false);
                    blocked.Error = "Bloqueado por seguridad: hay pantalla activa en la dGPU NVIDIA (" + string.Join(", ", monitors) + ").";
                    return blocked;
                }

                uint rc = CM_Disable_DevNode(gpuDevInst, CM_DISABLE_POLITE | CM_DISABLE_UI_NOT_OK);
                if (rc == CR_REMOVE_VETOED)
                {
                    GpuStatus veto = ReadGpuStatusUnlocked(true);
                    veto.Error = "Windows vetó deshabilitar la dGPU NVIDIA (CR_REMOVE_VETOED). Cierra las apps que la usan.";
                    Logger.Write("GPU Disable PnP: CR_REMOVE_VETOED (0x17).");
                    return veto;
                }
                if (rc != CR_SUCCESS)
                {
                    GpuStatus err = ReadGpuStatusUnlocked(false);
                    err.Error = string.Format("CM_Disable_DevNode falló (CONFIGRET=0x{0:X}).", rc);
                    Logger.Write("GPU Disable PnP: error 0x" + rc.ToString("X"));
                    return err;
                }

                Thread.Sleep(800);
                _lastGpuAction = _cachedGpuName + " deshabilitada por PnP (no persistente). Verifica el estado del puerto PCIe.";
                Logger.Write(_lastGpuAction);
                return ReadGpuStatusUnlocked(false);
            }
        }

        public static GpuStatus EnableGpuPnp()
        {
            lock (GpuLock)
            {
                uint gpuDevInst;
                if (!LocateGpu(out gpuDevInst))
                {
                    GpuStatus nf = new GpuStatus();
                    nf.Error = "No se encontró ninguna dGPU NVIDIA.";
                    return nf;
                }

                uint rootPortDevInst = 0;
                CM_Get_Parent(out rootPortDevInst, gpuDevInst, 0);
                uint hdaDevInst = FindSiblingHda(rootPortDevInst, gpuDevInst);
                if (hdaDevInst != 0)
                {
                    uint stH, probH;
                    if (CM_Get_DevNode_Status(out stH, out probH, hdaDevInst, 0) == CR_SUCCESS &&
                        (stH & DN_HAS_PROBLEM) != 0 && probH == CM_PROB_DISABLED)
                    {
                        uint rcH = CM_Enable_DevNode(hdaDevInst, 0);
                        Logger.Write(string.Format("GPU Enable PnP (HDA) => 0x{0:X}", rcH));
                    }
                }

                uint rc = CM_Enable_DevNode(gpuDevInst, 0);
                if (rc != CR_SUCCESS)
                {
                    GpuStatus err = ReadGpuStatusUnlocked(false);
                    err.Error = string.Format("CM_Enable_DevNode falló (CONFIGRET=0x{0:X}).", rc);
                    Logger.Write("GPU Enable PnP: error 0x" + rc.ToString("X"));
                    return err;
                }

                Thread.Sleep(1500);
                _lastGpuAction = _cachedGpuName + " re-habilitada correctamente.";
                Logger.Write(_lastGpuAction);
                return ReadGpuStatusUnlocked(false);
            }
        }

        public static string KillSafeUserProcesses(int[] pids)
        {
            if (pids == null || pids.Length == 0) return "Sin PIDs especificados.";
            int killed = 0;
            int skipped = 0;
            List<string> names = new List<string>();

            for (int i = 0; i < pids.Length; i++)
            {
                int pid = pids[i];
                if (pid <= 4) { skipped++; continue; }
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        string pname = p.ProcessName;
                        if (p.SessionId == 0 || IsProtectedProcessName(pname))
                        {
                            skipped++;
                            continue;
                        }
                        p.Kill();
                        killed++;
                        names.Add(pname);
                    }
                }
                catch
                {
                    skipped++;
                }
            }

            string msg = killed > 0
                ? string.Format("Cerrados {0} proceso(s): {1}.", killed, string.Join(", ", names.ToArray()))
                : "No se cerró ningún proceso de usuario.";
            if (skipped > 0)
            {
                msg += string.Format(" (omitidos/protegidos: {0})", skipped);
            }
            lock (GpuLock)
            {
                _lastGpuAction = msg;
            }
            Logger.Write("GPU KillSafeUserProcesses: " + msg);
            return msg;
        }
    }
}
