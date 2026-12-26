using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace OmenBatteryManager.Shared
{
    public class AppConfig
    {
        public bool LimitEnabled { get; set; }
        public int MaxLimit { get; set; }
        public int Hysteresis { get; set; }
        public bool OneTimeFullCharge { get; set; }
        public bool KeepInhibitOnShutdown { get; set; }

        // Power-saving automation settings (backwards-compatible defaults)
        public bool AutoPowerProfileEnabled { get; set; }
        public string AcPowerOverlay { get; set; }
        public string DcPowerOverlay { get; set; }
        public bool AutoRefreshRateEnabled { get; set; }
        public int AcRefreshRateHz { get; set; }
        public int DcRefreshRateHz { get; set; }
        public bool AutoBrightnessEnabled { get; set; }
        public int AcBrightnessPercent { get; set; }
        public int DcBrightnessPercent { get; set; }
        public bool AlertOnHighDrainBattery { get; set; }
        public int HighDrainThresholdW { get; set; }

        public AppConfig()
        {
            LimitEnabled = true;
            MaxLimit = 80;
            Hysteresis = 5;
            OneTimeFullCharge = false;
            KeepInhibitOnShutdown = false;

            AutoPowerProfileEnabled = false;
            AcPowerOverlay = "Balanced";
            DcPowerOverlay = "Efficiency";
            AutoRefreshRateEnabled = false;
            AcRefreshRateHz = 240;
            DcRefreshRateHz = 60;
            AutoBrightnessEnabled = false;
            AcBrightnessPercent = 80;
            DcBrightnessPercent = 40;
            AlertOnHighDrainBattery = true;
            HighDrainThresholdW = 20;
        }

        public AppConfig Clone()
        {
            AppConfig copy = new AppConfig();
            copy.LimitEnabled = LimitEnabled;
            copy.MaxLimit = MaxLimit;
            copy.Hysteresis = Hysteresis;
            copy.OneTimeFullCharge = OneTimeFullCharge;
            copy.KeepInhibitOnShutdown = KeepInhibitOnShutdown;

            copy.AutoPowerProfileEnabled = AutoPowerProfileEnabled;
            copy.AcPowerOverlay = AcPowerOverlay;
            copy.DcPowerOverlay = DcPowerOverlay;
            copy.AutoRefreshRateEnabled = AutoRefreshRateEnabled;
            copy.AcRefreshRateHz = AcRefreshRateHz;
            copy.DcRefreshRateHz = DcRefreshRateHz;
            copy.AutoBrightnessEnabled = AutoBrightnessEnabled;
            copy.AcBrightnessPercent = AcBrightnessPercent;
            copy.DcBrightnessPercent = DcBrightnessPercent;
            copy.AlertOnHighDrainBattery = AlertOnHighDrainBattery;
            copy.HighDrainThresholdW = HighDrainThresholdW;
            return copy;
        }

        public static string NormalizeOverlayName(string name, string fallback)
        {
            if (string.IsNullOrEmpty(name)) return fallback;
            string low = name.Trim().ToLowerInvariant();
            if (low == "efficiency" || low == "eco" || low == "eficiencia") return "Efficiency";
            if (low == "balanced" || low == "equilibrado") return "Balanced";
            if (low == "performance" || low == "rendimiento") return "Performance";
            return fallback;
        }

        public void Normalize()
        {
            if (MaxLimit < 50) MaxLimit = 50;
            if (MaxLimit > 100) MaxLimit = 100;
            if (Hysteresis < 1) Hysteresis = 1;
            if (Hysteresis > 20) Hysteresis = 20;

            AcPowerOverlay = NormalizeOverlayName(AcPowerOverlay, "Balanced");
            DcPowerOverlay = NormalizeOverlayName(DcPowerOverlay, "Efficiency");
            if (AcRefreshRateHz < 24) AcRefreshRateHz = 60;
            if (AcRefreshRateHz > 480) AcRefreshRateHz = 480;
            if (DcRefreshRateHz < 24) DcRefreshRateHz = 60;
            if (DcRefreshRateHz > 480) DcRefreshRateHz = 480;
            if (AcBrightnessPercent < 5) AcBrightnessPercent = 5;
            if (AcBrightnessPercent > 100) AcBrightnessPercent = 100;
            if (DcBrightnessPercent < 5) DcBrightnessPercent = 5;
            if (DcBrightnessPercent > 100) DcBrightnessPercent = 100;
            if (HighDrainThresholdW < 10) HighDrainThresholdW = 10;
            if (HighDrainThresholdW > 80) HighDrainThresholdW = 80;
        }
    }

    public class RuntimeEstimate
    {
        public string State { get; set; }
        public double InstantPowerW { get; set; }
        public double AvgPowerW { get; set; }
        public int EstimatedMinutes { get; set; }
        public int UsableMinutes { get; set; }
        public int TargetPercent { get; set; }
        public string Label { get; set; }
        public string ShortLabel { get; set; }
        public string EndTimeText { get; set; }
        public int SampleCount { get; set; }
        public int WindowSeconds { get; set; }
        public int WindowsEstimatedMinutes { get; set; }

        public RuntimeEstimate()
        {
            State = "Estimating";
            EstimatedMinutes = -1;
            UsableMinutes = -1;
            WindowsEstimatedMinutes = -1;
            Label = "Calculando...";
            ShortLabel = "...";
            EndTimeText = "";
        }

        public static string FormatDuration(int totalMinutes)
        {
            if (totalMinutes < 0) return "--";
            int h = totalMinutes / 60;
            int m = totalMinutes % 60;
            if (h <= 0) return string.Format("{0} min", m);
            return string.Format("{0}h {1:00}m", h, m);
        }

        public static string FormatDurationShort(int totalMinutes)
        {
            if (totalMinutes < 0) return "--";
            int h = totalMinutes / 60;
            int m = totalMinutes % 60;
            if (h <= 0) return string.Format("{0}m", m);
            return string.Format("{0}h{1:00}m", h, m);
        }
    }

    public class PowerSaverStatus
    {
        public int CpuBoostDcMode { get; set; }
        public int CpuBoostAcMode { get; set; }
        public int MaxCpuStateDc { get; set; }
        public int MaxCpuStateAc { get; set; }
        public int EnergySaverDcThreshold { get; set; }
        public bool EnergySaverActive { get; set; }
        public int PcieAspmDc { get; set; }
        public string ActiveOverlay { get; set; }
        public string ActiveOverlayAc { get; set; }
        public string ActiveOverlayDc { get; set; }
        public bool FastStartupEnabled { get; set; }
        public string Error { get; set; }

        public PowerSaverStatus()
        {
            CpuBoostDcMode = -1;
            CpuBoostAcMode = -1;
            MaxCpuStateDc = 100;
            MaxCpuStateAc = 100;
            EnergySaverDcThreshold = 30;
            PcieAspmDc = -1;
            ActiveOverlay = "Unknown";
            ActiveOverlayAc = "Unknown";
            ActiveOverlayDc = "Unknown";
            Error = "";
        }
    }

    public class GpuProcessInfo
    {
        public int Pid { get; set; }
        public string Name { get; set; }
        public double DedicatedMb { get; set; }
        public double SharedMb { get; set; }
        public bool Protected { get; set; }

        public GpuProcessInfo()
        {
            Name = "";
        }
    }

    public class GpuStatus
    {
        public bool Found { get; set; }
        public string GpuName { get; set; }
        public string StateCode { get; set; }
        public string StateLabel { get; set; }
        public bool IsDisabledPnp { get; set; }
        public bool NeedsRestart { get; set; }
        public int GpuPowerState { get; set; }
        public int HdaPowerState { get; set; }
        public int Gpp9PowerState { get; set; }
        public string LuidHex { get; set; }
        public string[] AttachedMonitors { get; set; }
        public GpuProcessInfo[] ActiveProcesses { get; set; }
        public string ProcessNote { get; set; }
        public string LastGpuAction { get; set; }
        public string Error { get; set; }

        public GpuStatus()
        {
            GpuName = "NVIDIA dGPU";
            StateCode = "Unknown";
            StateLabel = "Desconocida";
            LuidHex = "";
            AttachedMonitors = new string[0];
            ActiveProcesses = new GpuProcessInfo[0];
            ProcessNote = "";
            LastGpuAction = "";
            Error = "";
        }
    }

    public class IpcRequest
    {
        public string Action { get; set; }
        public bool? LimitEnabled { get; set; }
        public int? MaxLimit { get; set; }
        public int? Hysteresis { get; set; }
        public bool? OneTimeFullCharge { get; set; }
        public bool? KeepInhibitOnShutdown { get; set; }
        public string BiosName { get; set; }
        public string BiosValue { get; set; }
        public int[] Pids { get; set; }
        public bool IncludeGpuProcesses { get; set; }

        // Config automation fields
        public bool? AutoPowerProfileEnabled { get; set; }
        public string AcPowerOverlay { get; set; }
        public string DcPowerOverlay { get; set; }
        public bool? AutoRefreshRateEnabled { get; set; }
        public int? AcRefreshRateHz { get; set; }
        public int? DcRefreshRateHz { get; set; }
        public bool? AutoBrightnessEnabled { get; set; }
        public int? AcBrightnessPercent { get; set; }
        public int? DcBrightnessPercent { get; set; }
        public bool? AlertOnHighDrainBattery { get; set; }
        public int? HighDrainThresholdW { get; set; }

        // Direct Power Saver actions
        public int? CpuBoostDcMode { get; set; }
        public int? MaxCpuStateDc { get; set; }
        public int? EnergySaverDcThreshold { get; set; }
        public int? PcieAspmDc { get; set; }
        public string PowerOverlay { get; set; }
        public bool? FastStartupEnabled { get; set; }
        public string PowerPreset { get; set; }
    }

    public class StatusResponse
    {
        public bool Ok { get; set; }
        public string Error { get; set; }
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
        public string EcMode { get; set; }
        public string EcRawHex { get; set; }
        public AppConfig Config { get; set; }
        public string AdaptiveExtenderValue { get; set; }
        public string AdaptiveExtenderStatus { get; set; }
        public string BatteryHealthManagerValue { get; set; }
        public bool FastStartupEnabled { get; set; }
        public string LastAction { get; set; }
        public string TimestampUtc { get; set; }
        public GpuStatus Gpu { get; set; }
        public RuntimeEstimate Runtime { get; set; }
        public PowerSaverStatus PowerSaver { get; set; }

        public StatusResponse()
        {
            EcMode = "Unknown";
            EcRawHex = "";
            AdaptiveExtenderValue = "";
            AdaptiveExtenderStatus = "";
            BatteryHealthManagerValue = "";
            LastAction = "";
            Error = "";
            TimestampUtc = DateTime.UtcNow.ToString("o");
            Gpu = new GpuStatus();
            Runtime = new RuntimeEstimate();
            PowerSaver = new PowerSaverStatus();
        }
    }

    public static class Constants
    {
        public const string PipeName = "OmenBatteryManagerPipe";
        public const string ServiceName = "OmenBatteryManagerService";
        public const string DataDirectory = @"C:\ProgramData\OmenBatteryManager";
        public const string ConfigPath = @"C:\ProgramData\OmenBatteryManager\config.json";
        public const string LogPath = @"C:\ProgramData\OmenBatteryManager\service.log";
    }

    public static class JsonHelper
    {
        public static string Serialize(object obj)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 1024 * 1024;
            return serializer.Serialize(obj);
        }

        public static T Deserialize<T>(string json)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 1024 * 1024;
            return serializer.Deserialize<T>(json);
        }
    }

    public static class ConfigStore
    {
        private static readonly object FileLock = new object();

        public static AppConfig Load()
        {
            lock (FileLock)
            {
                try
                {
                    if (!Directory.Exists(Constants.DataDirectory))
                    {
                        Directory.CreateDirectory(Constants.DataDirectory);
                    }
                    if (!File.Exists(Constants.ConfigPath))
                    {
                        AppConfig def = new AppConfig();
                        SaveInternal(def);
                        return def;
                    }
                    string text = File.ReadAllText(Constants.ConfigPath, Encoding.UTF8);
                    AppConfig cfg = JsonHelper.Deserialize<AppConfig>(text);
                    if (cfg == null)
                    {
                        cfg = new AppConfig();
                    }
                    cfg.Normalize();
                    return cfg;
                }
                catch (Exception ex)
                {
                    Logger.Write("ConfigStore.Load failed: " + ex.Message);
                    return new AppConfig();
                }
            }
        }

        public static void Save(AppConfig config)
        {
            if (config == null) return;
            config.Normalize();
            lock (FileLock)
            {
                SaveInternal(config);
            }
        }

        private static void SaveInternal(AppConfig config)
        {
            string tmp = Constants.ConfigPath + ".tmp";
            try
            {
                if (!Directory.Exists(Constants.DataDirectory))
                {
                    Directory.CreateDirectory(Constants.DataDirectory);
                }
                string json = JsonHelper.Serialize(config);
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(Constants.ConfigPath))
                {
                    try
                    {
                        File.Replace(tmp, Constants.ConfigPath, null, true);
                    }
                    catch
                    {
                        File.Delete(Constants.ConfigPath);
                        File.Move(tmp, Constants.ConfigPath);
                    }
                }
                else
                {
                    File.Move(tmp, Constants.ConfigPath);
                }
            }
            catch (Exception ex)
            {
                Logger.Write("ConfigStore.Save failed: " + ex.Message);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public static class Logger
    {
        private static readonly object LogLock = new object();
        private const long MaxLogBytes = 1024 * 1024;

        public static void Write(string message)
        {
            lock (LogLock)
            {
                try
                {
                    if (!Directory.Exists(Constants.DataDirectory))
                    {
                        Directory.CreateDirectory(Constants.DataDirectory);
                    }
                    if (File.Exists(Constants.LogPath))
                    {
                        FileInfo fi = new FileInfo(Constants.LogPath);
                        if (fi.Length > MaxLogBytes)
                        {
                            string oldPath = Constants.LogPath + ".old";
                            if (File.Exists(oldPath)) File.Delete(oldPath);
                            File.Move(Constants.LogPath, oldPath);
                        }
                    }
                    string line = string.Format("[{0}] {1}{2}",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                        message,
                        Environment.NewLine);
                    File.AppendAllText(Constants.LogPath, line, Encoding.UTF8);
                }
                catch
                {
                }
            }
        }
    }
}
