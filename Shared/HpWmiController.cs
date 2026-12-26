using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace OmenBatteryManager.Shared
{
    public class EcResult
    {
        public bool Ok { get; set; }
        public byte[] Data { get; set; }
        public string Mode { get; set; }
        public string RawHex { get; set; }
        public uint ReturnCode { get; set; }
        public string Sign { get; set; }
        public string Error { get; set; }

        public EcResult()
        {
            Data = new byte[0];
            Mode = "Unknown";
            RawHex = "";
            Sign = "";
            Error = "";
        }
    }

    public class BiosSettingsResult
    {
        public bool Ok { get; set; }
        public string AdaptiveExtenderValue { get; set; }
        public string AdaptiveExtenderStatus { get; set; }
        public string BatteryHealthManagerValue { get; set; }
        public string Error { get; set; }

        public BiosSettingsResult()
        {
            AdaptiveExtenderValue = "";
            AdaptiveExtenderStatus = "";
            BatteryHealthManagerValue = "";
            Error = "";
        }
    }

    public class TelemetryResult
    {
        public int BatteryPercent { get; set; }
        public bool AcOnline { get; set; }
        public bool Charging { get; set; }
        public bool Discharging { get; set; }
        public int RemainingMwh { get; set; }
        public int FullChargedMwh { get; set; }
        public int VoltageMv { get; set; }
        public int ChargeRateMw { get; set; }
        public int DischargeRateMw { get; set; }
        public int CycleCount { get; set; }
        public bool FastStartupEnabled { get; set; }
        public bool EnergySaverActive { get; set; }
        public int WindowsBatteryLifeTimeSec { get; set; }
    }

    public static class HpWmiController
    {
        private static readonly object WmiLock = new object();
        private static DateTime _lastSlowTelemetryUtc = DateTime.MinValue;
        private static int _cachedFullChargedMwh = 0;
        private static int _cachedCycleCount = 0;
        private static bool _cachedFastStartup = false;
        private static DateTime _lastBiosReadUtc = DateTime.MinValue;
        private static BiosSettingsResult _cachedBios = null;

        private const uint CmdRead = 1;
        private const uint CmdWrite = 2;
        private const uint CmdTypeBatteryChargeOverride = 0x2B;

        private static readonly byte[] SignSecu = new byte[] { 0x53, 0x45, 0x43, 0x55 };

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        public static string FormatHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0) sb.Append(" ");
                sb.Append(bytes[i].ToString("X2"));
            }
            return sb.ToString();
        }

        public static bool IsNormalOrChargingMode(string mode)
        {
            return string.Equals(mode, "Normal", StringComparison.Ordinal) ||
                   string.Equals(mode, "Charging", StringComparison.Ordinal);
        }

        public static bool IsNonInhibitedOperationalMode(string mode)
        {
            return IsNormalOrChargingMode(mode) ||
                   string.Equals(mode, "Discharge", StringComparison.Ordinal);
        }

        public static string InterpretEcMode(byte[] data)
        {
            if (data == null || data.Length < 1) return "Unknown";
            if (data[0] == 0x04 || data[0] == 0x05)
            {
                return "Inhibit";
            }
            if (data[0] == 0x01 || data[0] == 0x03)
            {
                return "Charging";
            }
            if (data[0] == 0x00)
            {
                return "Normal";
            }
            if (data[0] == 0x02)
            {
                return "Discharge";
            }
            if (data[0] == 0x06)
            {
                return "Shipping";
            }
            return "Unknown";
        }

        private static EcResult InvokeHpqInt4(uint command, uint commandType, uint size, byte[] payload)
        {
            EcResult res = new EcResult();
            ManagementObjectSearcher searcher = null;
            ManagementObjectCollection results = null;
            ManagementObject inst = null;
            ManagementClass inDataClass = null;
            ManagementObject inData = null;
            ManagementBaseObject inParams = null;
            ManagementBaseObject outParams = null;
            ManagementBaseObject outData = null;

            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();

                ObjectQuery query = new ObjectQuery("SELECT * FROM hpqBIntM");
                searcher = new ManagementObjectSearcher(scope, query);
                results = searcher.Get();
                foreach (ManagementObject mo in results)
                {
                    inst = mo;
                    break;
                }

                if (inst == null)
                {
                    res.Error = "No se encontró instancia hpqBIntM en root\\wmi.";
                    return res;
                }

                inDataClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
                inData = inDataClass.CreateInstance();
                inData["Sign"] = SignSecu;
                inData["Command"] = command;
                inData["CommandType"] = commandType;
                inData["Size"] = size;
                inData["hpqBData"] = payload;

                inParams = inst.GetMethodParameters("hpqBIOSInt4");
                inParams["InData"] = inData;

                outParams = inst.InvokeMethod("hpqBIOSInt4", inParams, null);
                outData = outParams != null ? (outParams["OutData"] as ManagementBaseObject) : null;
                if (outData == null)
                {
                    res.Error = "OutData es nulo en respuesta hpqBIOSInt4.";
                    return res;
                }

                res.ReturnCode = Convert.ToUInt32(outData["rwReturnCode"]);
                byte[] signBytes = outData["Sign"] as byte[];
                if (signBytes != null && signBytes.Length > 0)
                {
                    res.Sign = Encoding.ASCII.GetString(signBytes).TrimEnd('\0');
                }
                byte[] dataBytes = outData["Data"] as byte[];
                if (dataBytes != null)
                {
                    res.Data = dataBytes;
                    res.RawHex = FormatHex(dataBytes);
                    res.Mode = InterpretEcMode(dataBytes);
                }

                res.Ok = (res.ReturnCode == 0 && string.Equals(res.Sign, "PASS", StringComparison.OrdinalIgnoreCase));
                if (!res.Ok)
                {
                    res.Error = string.Format("hpqBIOSInt4 devolvió ReturnCode={0}, Sign='{1}', Data=[{2}]",
                        res.ReturnCode, res.Sign, res.RawHex);
                }
            }
            catch (Exception ex)
            {
                res.Ok = false;
                res.Error = ex.Message;
            }
            finally
            {
                if (outData != null) outData.Dispose();
                if (outParams != null) outParams.Dispose();
                if (inParams != null) inParams.Dispose();
                if (inData != null) inData.Dispose();
                if (inDataClass != null) inDataClass.Dispose();
                if (inst != null) inst.Dispose();
                if (results != null) results.Dispose();
                if (searcher != null) searcher.Dispose();
            }

            return res;
        }

        public static EcResult ReadEcChargeOverride()
        {
            lock (WmiLock)
            {
                byte[] empty = new byte[] { 0x00, 0x00, 0x00, 0x00 };
                return InvokeHpqInt4(CmdRead, CmdTypeBatteryChargeOverride, 0, empty);
            }
        }

        /// <summary>
        /// Writes ONLY allowlisted EC modes (Normal=0x00, Inhibit=0x05).
        /// NEVER allows 0x06 (Shipping Mode) or 0x07 (Storage Mode).
        /// Always waits 350ms and reads back GBCO because SBCO silently swallows EC errors in AML.
        /// </summary>
        public static EcResult SetEcChargeMode(bool inhibit)
        {
            lock (WmiLock)
            {
                // Strict safety allowlist: ONLY 0x00 (Normal) or 0x05 (Inhibit/Passthrough).
                byte[] payload = inhibit
                    ? new byte[] { 0x00, 0x05, 0x00, 0x00 }
                    : new byte[] { 0x00, 0x00, 0x00, 0x00 };

                EcResult writeRes = InvokeHpqInt4(CmdWrite, CmdTypeBatteryChargeOverride, 4, payload);
                if (!writeRes.Ok)
                {
                    writeRes.Error = "Error al escribir SBCO: " + writeRes.Error;
                    return writeRes;
                }

                // Critical AML requirement: SBCO returns rwReturnCode=0 even if EC rejected the write.
                // Always read back GBCO to verify actual EC register state.
                Thread.Sleep(350);
                EcResult readBack = InvokeHpqInt4(CmdRead, CmdTypeBatteryChargeOverride, 0, new byte[] { 0x00, 0x00, 0x00, 0x00 });
                if (!readBack.Ok)
                {
                    readBack.Error = "No se pudo verificar GBCO tras escribir SBCO: " + readBack.Error;
                    return readBack;
                }

                bool verified = inhibit
                    ? string.Equals(readBack.Mode, "Inhibit", StringComparison.Ordinal)
                    : IsNonInhibitedOperationalMode(readBack.Mode);
                if (!verified)
                {
                    string expectedMode = inhibit ? "Inhibit" : "Normal/Charging/Discharge";
                    readBack.Ok = false;
                    readBack.Error = string.Format(
                        "El EC no cambió al modo solicitado '{0}'. Lectura GBCO tras escritura: [{1}] (modo='{2}').",
                        expectedMode, readBack.RawHex, readBack.Mode);
                }
                return readBack;
            }
        }

        private static BiosSettingsResult CloneBiosResult(BiosSettingsResult src)
        {
            BiosSettingsResult copy = new BiosSettingsResult();
            copy.Ok = src.Ok;
            copy.AdaptiveExtenderValue = src.AdaptiveExtenderValue;
            copy.AdaptiveExtenderStatus = src.AdaptiveExtenderStatus;
            copy.BatteryHealthManagerValue = src.BatteryHealthManagerValue;
            copy.Error = src.Error;
            return copy;
        }

        public static BiosSettingsResult ReadBiosBatterySettings()
        {
            return ReadBiosBatterySettings(false);
        }

        public static BiosSettingsResult ReadBiosBatterySettings(bool forceRefresh)
        {
            lock (WmiLock)
            {
                if (!forceRefresh && _cachedBios != null && _cachedBios.Ok &&
                    (DateTime.UtcNow - _lastBiosReadUtc).TotalSeconds < 60.0)
                {
                    return CloneBiosResult(_cachedBios);
                }

                BiosSettingsResult res = new BiosSettingsResult();
                ManagementObjectSearcher searcher = null;
                ManagementObjectCollection results = null;
                try
                {
                    ManagementScope scope = new ManagementScope(@"\\.\root\HP\InstrumentedBIOS");
                    scope.Connect();
                    ObjectQuery query = new ObjectQuery("SELECT Name, CurrentValue FROM HP_BIOSEnumeration");
                    searcher = new ManagementObjectSearcher(scope, query);
                    results = searcher.Get();
                    foreach (ManagementObject mo in results)
                    {
                        using (mo)
                        {
                            string name = mo["Name"] as string;
                            string val = mo["CurrentValue"] as string;
                            if (string.Equals(name, "Adaptive Battery Extender", StringComparison.OrdinalIgnoreCase))
                            {
                                res.AdaptiveExtenderValue = val != null ? val.Trim() : "";
                            }
                            else if (string.Equals(name, "Adaptive Battery Extender Status", StringComparison.OrdinalIgnoreCase))
                            {
                                res.AdaptiveExtenderStatus = val != null ? val.Trim() : "";
                            }
                            else if (string.Equals(name, "Battery Health Manager", StringComparison.OrdinalIgnoreCase))
                            {
                                res.BatteryHealthManagerValue = val != null ? val.Trim() : "";
                            }
                        }
                    }
                    res.Ok = true;
                    _cachedBios = CloneBiosResult(res);
                    _lastBiosReadUtc = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.Error = ex.Message;
                }
                finally
                {
                    if (results != null) results.Dispose();
                    if (searcher != null) searcher.Dispose();
                }
                return res;
            }
        }

        public static bool SetBiosBatterySetting(string name, string value, out string error)
        {
            error = "";
            bool allowed = false;
            if (string.Equals(name, "Adaptive Battery Extender", StringComparison.Ordinal) &&
                (string.Equals(value, "Enable", StringComparison.Ordinal) ||
                 string.Equals(value, "Disable", StringComparison.Ordinal)))
            {
                allowed = true;
            }
            else if (string.Equals(name, "Battery Health Manager", StringComparison.Ordinal) &&
                (string.Equals(value, "Maximize my battery health On", StringComparison.Ordinal) ||
                 string.Equals(value, "Maximize my battery health Off", StringComparison.Ordinal)))
            {
                allowed = true;
            }

            if (!allowed)
            {
                error = string.Format("Ajuste BIOS no permitido: '{0}' = '{1}'.", name, value);
                return false;
            }

            lock (WmiLock)
            {
                ManagementObjectSearcher searcher = null;
                ManagementObjectCollection results = null;
                ManagementObject iface = null;
                ManagementBaseObject inParams = null;
                ManagementBaseObject outParams = null;
                try
                {
                    ManagementScope scope = new ManagementScope(@"\\.\root\HP\InstrumentedBIOS");
                    scope.Connect();
                    ObjectQuery query = new ObjectQuery("SELECT * FROM HP_BIOSSettingInterface");
                    searcher = new ManagementObjectSearcher(scope, query);
                    results = searcher.Get();
                    foreach (ManagementObject mo in results)
                    {
                        iface = mo;
                        break;
                    }
                    if (iface == null)
                    {
                        error = "No se encontró HP_BIOSSettingInterface.";
                        return false;
                    }

                    inParams = iface.GetMethodParameters("SetBIOSSetting");
                    inParams["Name"] = name;
                    inParams["Value"] = value;
                    inParams["Password"] = "";

                    outParams = iface.InvokeMethod("SetBIOSSetting", inParams, null);
                    if (outParams == null || outParams["Return"] == null)
                    {
                        error = string.Format("SetBIOSSetting no devolvió código de retorno para '{0}'='{1}'.", name, value);
                        return false;
                    }
                    uint ret = Convert.ToUInt32(outParams["Return"]);
                    _lastBiosReadUtc = DateTime.MinValue;
                    _cachedBios = null;
                    if (ret != 0)
                    {
                        error = string.Format("SetBIOSSetting devolvió código {0} para '{1}'='{2}'.", ret, name, value);
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
                finally
                {
                    if (outParams != null) outParams.Dispose();
                    if (inParams != null) inParams.Dispose();
                    if (iface != null) iface.Dispose();
                    if (results != null) results.Dispose();
                    if (searcher != null) searcher.Dispose();
                }
            }
        }

        public static TelemetryResult ReadBatteryTelemetry()
        {
            return ReadBatteryTelemetry(false);
        }

        public static void InvalidateSlowCache()
        {
            lock (WmiLock)
            {
                _lastSlowTelemetryUtc = DateTime.MinValue;
                _lastBiosReadUtc = DateTime.MinValue;
                _cachedBios = null;
            }
        }

        public static TelemetryResult ReadBatteryTelemetry(bool fastOnly)
        {
            TelemetryResult t = new TelemetryResult();
            t.WindowsBatteryLifeTimeSec = -1;
            try
            {
                SYSTEM_POWER_STATUS sps;
                if (GetSystemPowerStatus(out sps))
                {
                    t.AcOnline = (sps.ACLineStatus == 1);
                    t.EnergySaverActive = ((sps.SystemStatusFlag & 1) != 0);
                    t.WindowsBatteryLifeTimeSec = sps.BatteryLifeTime;
                    if (sps.BatteryLifePercent <= 100)
                    {
                        t.BatteryPercent = sps.BatteryLifePercent;
                    }
                }
            }
            catch
            {
            }

            bool refreshSlow;
            lock (WmiLock)
            {
                refreshSlow = (!fastOnly) ||
                              (_cachedFullChargedMwh == 0) ||
                              ((DateTime.UtcNow - _lastSlowTelemetryUtc).TotalSeconds >= 30.0);

                try
                {
                    using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT Charging, Discharging, PowerOnline, RemainingCapacity, Voltage, ChargeRate, DischargeRate FROM BatteryStatus"))
                    using (ManagementObjectCollection col = s.Get())
                    {
                        foreach (ManagementObject mo in col)
                        {
                            using (mo)
                            {
                                t.Charging = Convert.ToBoolean(mo["Charging"]);
                                t.Discharging = Convert.ToBoolean(mo["Discharging"]);
                                t.AcOnline = Convert.ToBoolean(mo["PowerOnline"]);
                                t.RemainingMwh = SafeToInt(mo["RemainingCapacity"]);
                                t.VoltageMv = SafeToInt(mo["Voltage"]);
                                t.ChargeRateMw = SafeToInt(mo["ChargeRate"]);
                                t.DischargeRateMw = SafeToInt(mo["DischargeRate"]);
                            }
                            break;
                        }
                    }
                }
                catch
                {
                }

                if (refreshSlow)
                {
                    try
                    {
                        using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                        using (ManagementObjectCollection col = s.Get())
                        {
                            foreach (ManagementObject mo in col)
                            {
                                using (mo)
                                {
                                    _cachedFullChargedMwh = SafeToInt(mo["FullChargedCapacity"]);
                                }
                                break;
                            }
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT CycleCount FROM BatteryCycleCount"))
                        using (ManagementObjectCollection col = s.Get())
                        {
                            foreach (ManagementObject mo in col)
                            {
                                using (mo)
                                {
                                    _cachedCycleCount = SafeToInt(mo["CycleCount"]);
                                }
                                break;
                            }
                        }
                    }
                    catch
                    {
                    }

                    try
                    {
                        using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power"))
                        {
                            if (key != null)
                            {
                                object v = key.GetValue("HiberbootEnabled");
                                _cachedFastStartup = (v != null && Convert.ToInt32(v) == 1);
                            }
                        }
                    }
                    catch
                    {
                    }

                    _lastSlowTelemetryUtc = DateTime.UtcNow;
                }

                t.FullChargedMwh = _cachedFullChargedMwh;
                t.CycleCount = _cachedCycleCount;
                t.FastStartupEnabled = _cachedFastStartup;
            }

            if (t.FullChargedMwh > 0 && t.BatteryPercent == 0)
            {
                int pct = (int)Math.Round((double)t.RemainingMwh * 100.0 / t.FullChargedMwh);
                if (pct < 0) pct = 0;
                if (pct > 100) pct = 100;
                t.BatteryPercent = pct;
            }

            return t;
        }

        private static int SafeToInt(object val)
        {
            if (val == null) return 0;
            try
            {
                long l = Convert.ToInt64(val);
                if (l < 0 || l > int.MaxValue) return 0;
                return (int)l;
            }
            catch
            {
                return 0;
            }
        }
    }
}
