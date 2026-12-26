using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace OmenBatteryManager.Shared
{
    public static class PowerSaverController
    {
        private static readonly object PowerLock = new object();

        // Standard Windows Power Setting GUIDs
        private static readonly Guid SubProcessor = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        private static readonly Guid SettingPerfBoostMode = new Guid("be337238-0d82-4146-a960-4f3749d470c7");
        private static readonly Guid SettingProcThrottleMax = new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec");

        private static readonly Guid SubEnergySaver = new Guid("de830923-a562-41af-a086-e3a2c6bad2da");
        private static readonly Guid SettingEsBattThreshold = new Guid("e69653ca-cf7f-4f05-aa73-cb833fa90ad4");

        private static readonly Guid SubPciExpress = new Guid("501a4d13-42af-4429-9fd1-a8218c268e20");
        private static readonly Guid SettingAspm = new Guid("ee12f906-d277-404b-b6da-e5fa1a576df5");

        // Windows 11 Power Mode Overlay GUIDs
        public static readonly Guid OverlayEfficiency = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        public static readonly Guid OverlayBalanced = Guid.Empty; // 00000000-0000-0000-0000-000000000000
        public static readonly Guid OverlayBalancedScheme = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        public static readonly Guid OverlayBetterPerf = new Guid("3af9b8d9-7c97-431d-ad78-34a8bfea439f");
        public static readonly Guid OverlayPerformance = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupGuid,
            ref Guid powerSettingGuid,
            out uint acValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupGuid,
            ref Guid powerSettingGuid,
            out uint dcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupGuid,
            ref Guid powerSettingGuid,
            uint dcValueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static string OverlayGuidToName(Guid g)
        {
            if (g == OverlayEfficiency) return "Efficiency";
            if (g == OverlayPerformance) return "Performance";
            if (g == OverlayBalanced || g == OverlayBalancedScheme || g == OverlayBetterPerf) return "Balanced";
            return "Balanced";
        }

        public static string OverlayGuidStringToName(string guidStr)
        {
            if (string.IsNullOrEmpty(guidStr)) return "Balanced";
            try
            {
                Guid g = new Guid(guidStr.Trim());
                return OverlayGuidToName(g);
            }
            catch
            {
                return "Unknown";
            }
        }

        public static Guid OverlayNameToGuid(string name)
        {
            string norm = AppConfig.NormalizeOverlayName(name, "Balanced");
            if (norm == "Efficiency") return OverlayEfficiency;
            if (norm == "Performance") return OverlayPerformance;
            return OverlayBalanced;
        }

        public static string FormatBoostModeLabel(int mode)
        {
            switch (mode)
            {
                case 0: return "Desactivado";
                case 1: return "Habilitado";
                case 2: return "Agresivo";
                case 3: return "Eficiente";
                case 4: return "Efic. agresivo";
                case 5: return "Agresivo garant.";
                case 6: return "Efic. garant.";
                default: return "Desconocido";
            }
        }

        public static string FormatOverlayLabel(string name)
        {
            if (string.Equals(name, "Efficiency", StringComparison.OrdinalIgnoreCase)) return "Mejor eficiencia";
            if (string.Equals(name, "Performance", StringComparison.OrdinalIgnoreCase)) return "Mejor rendimiento";
            if (string.Equals(name, "Balanced", StringComparison.OrdinalIgnoreCase)) return "Equilibrado";
            return "--";
        }

        private static bool GetActiveSchemeGuid(out Guid schemeGuid, out string error)
        {
            schemeGuid = Guid.Empty;
            error = "";
            IntPtr ptr = IntPtr.Zero;
            try
            {
                uint rc = PowerGetActiveScheme(IntPtr.Zero, out ptr);
                if (rc != 0 || ptr == IntPtr.Zero)
                {
                    error = "PowerGetActiveScheme falló (rc=" + rc + ").";
                    return false;
                }
                schemeGuid = (Guid)Marshal.PtrToStructure(ptr, typeof(Guid));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    LocalFree(ptr);
                }
            }
        }

        public static PowerSaverStatus ReadStatus(bool energySaverActive, bool fastStartupEnabled)
        {
            PowerSaverStatus st = new PowerSaverStatus();
            st.EnergySaverActive = energySaverActive;
            st.FastStartupEnabled = fastStartupEnabled;

            lock (PowerLock)
            {
                Guid scheme;
                string err;
                if (GetActiveSchemeGuid(out scheme, out err))
                {
                    Guid subProc = SubProcessor;
                    Guid boost = SettingPerfBoostMode;
                    Guid maxCpu = SettingProcThrottleMax;
                    Guid subEs = SubEnergySaver;
                    Guid esThresh = SettingEsBattThreshold;
                    Guid subPcie = SubPciExpress;
                    Guid aspm = SettingAspm;

                    uint val;
                    if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref boost, out val) == 0)
                        st.CpuBoostDcMode = (int)val;
                    if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref boost, out val) == 0)
                        st.CpuBoostAcMode = (int)val;
                    if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxCpu, out val) == 0)
                        st.MaxCpuStateDc = (int)val;
                    if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxCpu, out val) == 0)
                        st.MaxCpuStateAc = (int)val;
                    if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subEs, ref esThresh, out val) == 0)
                        st.EnergySaverDcThreshold = (int)val;
                    if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subPcie, ref aspm, out val) == 0)
                        st.PcieAspmDc = (int)val;
                }
                else
                {
                    st.Error = err;
                }

                try
                {
                    Guid actualOverlay;
                    if (PowerGetActualOverlayScheme(out actualOverlay) == 0)
                    {
                        st.ActiveOverlay = OverlayGuidToName(actualOverlay);
                    }
                }
                catch
                {
                }

                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"))
                    {
                        if (key != null)
                        {
                            string acStr = key.GetValue("ActiveOverlayAcPowerScheme") as string;
                            string dcStr = key.GetValue("ActiveOverlayDcPowerScheme") as string;
                            st.ActiveOverlayAc = OverlayGuidStringToName(acStr);
                            st.ActiveOverlayDc = OverlayGuidStringToName(dcStr);
                        }
                    }
                }
                catch
                {
                }
            }

            return st;
        }

        private static bool WriteDcPowerSetting(Guid subGroup, Guid setting, uint value, out string error)
        {
            error = "";
            lock (PowerLock)
            {
                Guid scheme;
                if (!GetActiveSchemeGuid(out scheme, out error)) return false;

                uint rc = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, value);
                if (rc != 0)
                {
                    error = string.Format("PowerWriteDCValueIndex falló (rc={0}).", rc);
                    return false;
                }
                uint rcApply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                if (rcApply != 0)
                {
                    error = string.Format("PowerSetActiveScheme falló (rc={0}).", rcApply);
                    return false;
                }
                return true;
            }
        }

        public static bool SetCpuBoostDcMode(int mode, out string error)
        {
            if (mode < 0 || mode > 6)
            {
                error = "Modo Turbo Boost fuera de rango (0..6): " + mode;
                return false;
            }
            return WriteDcPowerSetting(SubProcessor, SettingPerfBoostMode, (uint)mode, out error);
        }

        public static bool SetMaxCpuStateDc(int percent, out string error)
        {
            if (percent < 50) percent = 50;
            if (percent > 100) percent = 100;
            return WriteDcPowerSetting(SubProcessor, SettingProcThrottleMax, (uint)percent, out error);
        }

        public static bool SetEnergySaverDcThreshold(int percent, out string error)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            return WriteDcPowerSetting(SubEnergySaver, SettingEsBattThreshold, (uint)percent, out error);
        }

        public static bool SetPcieAspmDc(int mode, out string error)
        {
            if (mode < 0) mode = 0;
            if (mode > 2) mode = 2;
            return WriteDcPowerSetting(SubPciExpress, SettingAspm, (uint)mode, out error);
        }

        public static string GetPresetOverlay(string presetName)
        {
            if (string.IsNullOrEmpty(presetName)) return "";
            string low = presetName.Trim().ToLowerInvariant();
            if (low == "eco" || low == "eco_max") return "Efficiency";
            if (low == "balanced" || low == "equilibrado") return "Balanced";
            if (low == "performance" || low == "rendimiento") return "Performance";
            return "";
        }

        public static string DetectMatchingPreset(PowerSaverStatus ps)
        {
            if (ps == null) return "";
            if (ps.CpuBoostDcMode == 0 && ps.MaxCpuStateDc <= 80 && ps.EnergySaverDcThreshold >= 95)
                return "eco";
            if (ps.CpuBoostDcMode == 3 && ps.MaxCpuStateDc >= 95 && ps.EnergySaverDcThreshold >= 20 && ps.EnergySaverDcThreshold <= 40)
                return "balanced";
            if (ps.CpuBoostDcMode == 2 && ps.MaxCpuStateDc >= 95 && ps.EnergySaverDcThreshold == 0)
                return "performance";
            return "";
        }

        public static bool SetPowerOverlay(string modeName, out string error)
        {
            error = "";
            string norm = AppConfig.NormalizeOverlayName(modeName, "");
            if (string.IsNullOrEmpty(norm))
            {
                error = "Modo de energía Windows desconocido: '" + (modeName ?? "") + "'.";
                return false;
            }
            Guid target = OverlayNameToGuid(norm);
            lock (PowerLock)
            {
                try
                {
                    uint rc = PowerSetActiveOverlayScheme(target);
                    if (rc != 0)
                    {
                        error = string.Format("PowerSetActiveOverlayScheme('{0}') falló (rc={1}).", norm, rc);
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        public static bool SetFastStartup(bool enabled, out string error)
        {
            error = "";
            lock (PowerLock)
            {
                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", true))
                    {
                        if (key == null)
                        {
                            error = "No se encontró clave de registro de Session Manager\\Power.";
                            return false;
                        }
                        key.SetValue("HiberbootEnabled", enabled ? 1 : 0, RegistryValueKind.DWord);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = "Error al modificar HiberbootEnabled: " + ex.Message;
                    return false;
                }
            }
        }

        public static bool ApplyPreset(string presetName, out string summary, out string error)
        {
            summary = "";
            error = "";
            if (string.IsNullOrEmpty(presetName))
            {
                error = "Preset vacío.";
                return false;
            }

            string low = presetName.Trim().ToLowerInvariant();
            int boostDc;
            int maxCpuDc;
            int esThreshDc;
            int aspmDc;
            string overlay;
            string label;

            if (low == "eco" || low == "eco_max")
            {
                boostDc = 0;       // Turbo Boost Desactivado en batería
                maxCpuDc = 80;     // Máx CPU 80% en batería
                esThreshDc = 100;  // Energy Saver siempre activo en batería
                aspmDc = 2;        // PCIe ASPM máximo ahorro
                overlay = "Efficiency";
                label = "Eco Máximo";
            }
            else if (low == "balanced" || low == "equilibrado")
            {
                boostDc = 3;       // Turbo Boost Eficiente en batería
                maxCpuDc = 100;    // Máx CPU 100%
                esThreshDc = 30;   // Energy Saver al 30%
                aspmDc = 2;        // PCIe ASPM máximo ahorro
                overlay = "Balanced";
                label = "Equilibrado";
            }
            else if (low == "performance" || low == "rendimiento")
            {
                boostDc = 2;       // Turbo Boost Agresivo
                maxCpuDc = 100;
                esThreshDc = 0;    // Energy Saver desactivado
                aspmDc = 1;        // ASPM moderado
                overlay = "Performance";
                label = "Rendimiento";
            }
            else
            {
                error = "Preset desconocido: " + presetName;
                return false;
            }

            List<string> errors = new List<string>();
            lock (PowerLock)
            {
                Guid scheme;
                string schemeErr;
                if (GetActiveSchemeGuid(out scheme, out schemeErr))
                {
                    Guid subProc = SubProcessor;
                    Guid boost = SettingPerfBoostMode;
                    Guid maxCpu = SettingProcThrottleMax;
                    Guid subEs = SubEnergySaver;
                    Guid esThresh = SettingEsBattThreshold;
                    Guid subPcie = SubPciExpress;
                    Guid aspm = SettingAspm;

                    uint rc1 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref boost, (uint)boostDc);
                    if (rc1 != 0) errors.Add("Boost DC rc=" + rc1);

                    uint rc2 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxCpu, (uint)maxCpuDc);
                    if (rc2 != 0) errors.Add("MaxCPU DC rc=" + rc2);

                    uint rc3 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subEs, ref esThresh, (uint)esThreshDc);
                    if (rc3 != 0) errors.Add("EnergySaver DC rc=" + rc3);

                    uint rc4 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subPcie, ref aspm, (uint)aspmDc);
                    if (rc4 != 0) errors.Add("ASPM DC rc=" + rc4);

                    uint rcApply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                    if (rcApply != 0) errors.Add("PowerSetActiveScheme rc=" + rcApply);
                }
                else
                {
                    errors.Add(schemeErr);
                }
            }

            string ovErr;
            if (!SetPowerOverlay(overlay, out ovErr))
            {
                errors.Add(ovErr);
            }

            if (errors.Count > 0)
            {
                error = string.Join(" | ", errors.ToArray());
                return false;
            }

            summary = string.Format("Perfil {0}: Boost Bat={1}, CPU máx={2}%, Ahorro Win={3}%, Modo={4}",
                label, FormatBoostModeLabel(boostDc), maxCpuDc, esThreshDc, FormatOverlayLabel(overlay));
            return true;
        }
    }
}
