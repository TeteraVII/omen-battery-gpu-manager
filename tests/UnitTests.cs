using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using OmenBatteryManager.Service;
using OmenBatteryManager.Shared;
using OmenBatteryManager.TrayApp;

namespace OmenBatteryManager.Tests
{
    public static class UnitTests
    {
        private static int _passed = 0;
        private static int _failed = 0;

        private static void AssertTrue(bool cond, string name)
        {
            if (cond)
            {
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            else
            {
                _failed++;
                Console.WriteLine("[FAIL] " + name);
            }
        }

        private static void AssertEqual<T>(T expected, T actual, string name)
        {
            bool eq = (expected == null && actual == null) || (expected != null && expected.Equals(actual));
            if (eq)
            {
                _passed++;
                Console.WriteLine("[PASS] " + name);
            }
            else
            {
                _failed++;
                Console.WriteLine(string.Format("[FAIL] {0} (expected='{1}', actual='{2}')", name, expected, actual));
            }
        }

        private static void TestRuntimeSteadyDischarge()
        {
            RuntimeEstimator est = new RuntimeEstimator();
            AppConfig cfg = new AppConfig();
            DateTime t0 = new DateTime(2026, 12, 26, 15, 0, 0, DateTimeKind.Utc);
            DateTime loc = new DateTime(2026, 12, 26, 16, 0, 0, DateTimeKind.Local);

            RuntimeEstimate r = null;
            for (int i = 0; i < 6; i++)
            {
                TelemetryResult tel = new TelemetryResult();
                tel.AcOnline = false;
                tel.Discharging = true;
                tel.BatteryPercent = 75;
                tel.RemainingMwh = 60000;
                tel.FullChargedMwh = 80000;
                tel.DischargeRateMw = 12000; // 12 W => 5h 00m total; usable (to 5%=4000mWh) = 56000/12000*60 = 280m = 4h40m
                r = est.UpdateAndEstimate(t0.AddSeconds(i * 10), loc.AddSeconds(i * 10), tel, cfg, "Normal");
            }

            AssertEqual("Discharging", r.State, "Steady discharge state");
            AssertEqual(300, r.EstimatedMinutes, "Steady discharge 60Wh/12W = 300m");
            AssertEqual(280, r.UsableMinutes, "Steady discharge usable (5% reserve) = 280m");
            AssertEqual("5h 00m", r.Label, "Steady discharge formatted label");
            AssertEqual("5h00m", r.ShortLabel, "Steady discharge short label");
            AssertEqual(12.0, r.AvgPowerW, "Steady discharge avg 12.0 W");
            AssertEqual(6, r.SampleCount, "Steady discharge sample count = 6");
            AssertTrue(r.EndTimeText.StartsWith("hasta ~21:00"), "Steady discharge end time (~21:00)");
        }

        private static void TestRuntimeOutlierRejection()
        {
            RuntimeEstimator est = new RuntimeEstimator();
            AppConfig cfg = new AppConfig();
            DateTime t0 = new DateTime(2026, 12, 26, 15, 0, 0, DateTimeKind.Utc);
            DateTime loc = new DateTime(2026, 12, 26, 16, 0, 0, DateTimeKind.Local);

            int[] rates = new int[] { 10000, 10000, 50000, 10000, 10000 }; // single 50W spike!
            RuntimeEstimate r = null;
            for (int i = 0; i < rates.Length; i++)
            {
                TelemetryResult tel = new TelemetryResult();
                tel.AcOnline = false;
                tel.Discharging = true;
                tel.BatteryPercent = 60;
                tel.RemainingMwh = 50000;
                tel.FullChargedMwh = 80000;
                tel.DischargeRateMw = rates[i];
                r = est.UpdateAndEstimate(t0.AddSeconds(i * 10), loc.AddSeconds(i * 10), tel, cfg, "Normal");
            }

            AssertTrue(Math.Abs(r.AvgPowerW - 10.0) < 0.05, "Outlier spike 50W trimmed -> avg stays 10.0W (got " + r.AvgPowerW + ")");
            AssertEqual(300, r.EstimatedMinutes, "Outlier spike 50W trimmed -> 50Wh/10W = 300m");

            // Multi-sample burst (30 samples with 3 recent 55W burst spikes) -> 10% trim rejects all 3 spikes
            RuntimeEstimator estBurst = new RuntimeEstimator();
            RuntimeEstimate rBurst = null;
            for (int i = 0; i < 30; i++)
            {
                TelemetryResult tel = new TelemetryResult();
                tel.AcOnline = false;
                tel.Discharging = true;
                tel.BatteryPercent = 60;
                tel.RemainingMwh = 50000;
                tel.FullChargedMwh = 80000;
                tel.DischargeRateMw = (i >= 24 && i <= 26) ? 55000 : 10000;
                rBurst = estBurst.UpdateAndEstimate(t0.AddSeconds(i * 3), loc.AddSeconds(i * 3), tel, cfg, "Normal");
            }
            AssertTrue(Math.Abs(rBurst.AvgPowerW - 10.0) < 0.05,
                "30-sample 10% trim rejects 3x 55W burst spikes (got " + rBurst.AvgPowerW + " W)");
        }

        private static void TestRuntimeRecencyWeighting()
        {
            RuntimeEstimator est = new RuntimeEstimator();
            AppConfig cfg = new AppConfig();
            DateTime t0 = new DateTime(2026, 12, 26, 15, 0, 0, DateTimeKind.Utc);
            DateTime loc = new DateTime(2026, 12, 26, 16, 0, 0, DateTimeKind.Local);

            // First 60s at 24W, then 60s at 10W => recency weighted average must be much closer to 10W than 17W
            RuntimeEstimate r = null;
            for (int i = 0; i < 12; i++)
            {
                TelemetryResult tel = new TelemetryResult();
                tel.AcOnline = false;
                tel.Discharging = true;
                tel.RemainingMwh = 50000;
                tel.FullChargedMwh = 80000;
                tel.DischargeRateMw = (i < 6) ? 24000 : 10000;
                r = est.UpdateAndEstimate(t0.AddSeconds(i * 10), loc.AddSeconds(i * 10), tel, cfg, "Normal");
            }

            AssertTrue(r.AvgPowerW < 15.0 && r.AvgPowerW > 10.0,
                "Recency weighting pulls avg toward recent 10W (got " + r.AvgPowerW + " W)");
        }

        private static void TestRuntimeTransitionsAndGaps()
        {
            RuntimeEstimator est = new RuntimeEstimator();
            AppConfig cfg = new AppConfig();
            DateTime t0 = new DateTime(2026, 12, 26, 15, 0, 0, DateTimeKind.Utc);
            DateTime loc = new DateTime(2026, 12, 26, 16, 0, 0, DateTimeKind.Local);

            // Feed 4 high-power discharge samples
            for (int i = 0; i < 4; i++)
            {
                TelemetryResult tel = new TelemetryResult();
                tel.AcOnline = false;
                tel.Discharging = true;
                tel.RemainingMwh = 50000;
                tel.FullChargedMwh = 80000;
                tel.DischargeRateMw = 30000;
                est.UpdateAndEstimate(t0.AddSeconds(i * 5), loc, tel, cfg, "Normal");
            }

            // Transition to Charging with 80% limit
            TelemetryResult chg = new TelemetryResult();
            chg.AcOnline = true;
            chg.Charging = true;
            chg.BatteryPercent = 60;
            chg.RemainingMwh = 48000;
            chg.FullChargedMwh = 80000; // 80% = 64000 => delta = 16000 mWh
            chg.ChargeRateMw = 32000;   // 32W => 30 min to 80%
            RuntimeEstimate rChg = est.UpdateAndEstimate(t0.AddSeconds(25), loc, chg, cfg, "Charging");

            AssertEqual("Charging", rChg.State, "Transition to charging state");
            AssertEqual(1, rChg.SampleCount, "Transition clears old discharge samples");
            AssertEqual(80, rChg.TargetPercent, "Charging target = 80% when limit active");
            AssertEqual(30, rChg.EstimatedMinutes, "Charging ETA 16Wh/32W = 30 min");
            AssertEqual("30 min (80%)", rChg.Label, "Charging ETA label to 80%");

            // One-time full charge (100%) applies continuous CC+CV taper (60%->80% linear 30m + 80%->100% CV 37.5m = 68m)
            AppConfig cfgFull = cfg.Clone();
            cfgFull.OneTimeFullCharge = true;
            RuntimeEstimate rFull = est.UpdateAndEstimate(t0.AddSeconds(30), loc, chg, cfgFull, "Charging");
            AssertEqual(100, rFull.TargetPercent, "OneTimeFullCharge target = 100%");
            AssertEqual(68, rFull.EstimatedMinutes, "Charging ETA to 100% with continuous CC+CV taper = 68 min");

            // Monotonic CV taper across 84% -> 85% boundary (no discontinuous jump)
            TelemetryResult chg84 = new TelemetryResult { AcOnline = true, Charging = true, BatteryPercent = 84, RemainingMwh = 67200, FullChargedMwh = 80000, ChargeRateMw = 32000 };
            TelemetryResult chg85 = new TelemetryResult { AcOnline = true, Charging = true, BatteryPercent = 85, RemainingMwh = 68000, FullChargedMwh = 80000, ChargeRateMw = 32000 };
            RuntimeEstimator estMono = new RuntimeEstimator();
            RuntimeEstimate r84 = estMono.UpdateAndEstimate(t0.AddSeconds(10), loc, chg84, cfgFull, "Charging");
            RuntimeEstimate r85 = estMono.UpdateAndEstimate(t0.AddSeconds(20), loc, chg85, cfgFull, "Charging");
            AssertTrue(r85.EstimatedMinutes < r84.EstimatedMinutes && (r84.EstimatedMinutes - r85.EstimatedMinutes) <= 3,
                string.Format("CV taper smooth across 84%->85% ({0}m -> {1}m)", r84.EstimatedMinutes, r85.EstimatedMinutes));

            // Hybrid AC drain (low-watt USB-C charger where AcOnline=true but Discharging=true)
            TelemetryResult hybrid = new TelemetryResult { AcOnline = true, Charging = false, Discharging = true, BatteryPercent = 70, RemainingMwh = 45000, FullChargedMwh = 80000, DischargeRateMw = 15000 };
            RuntimeEstimator estHyb = new RuntimeEstimator();
            RuntimeEstimate rHyb = estHyb.UpdateAndEstimate(t0.AddSeconds(10), loc, hybrid, cfg, "Normal");
            AssertEqual("Discharging", rHyb.State, "Hybrid AC drain enters Discharging state");
            AssertEqual(180, rHyb.EstimatedMinutes, "Hybrid AC drain 45Wh/15W = 180m");

            // Passthrough AC
            TelemetryResult pass = new TelemetryResult();
            pass.AcOnline = true;
            pass.Charging = false;
            pass.BatteryPercent = 80;
            RuntimeEstimate rPass = est.UpdateAndEstimate(t0.AddSeconds(35), loc, pass, cfg, "Inhibit");
            AssertEqual("Passthrough", rPass.State, "AC Inhibit => Passthrough state");
            AssertEqual("Passthrough AC", rPass.Label, "AC Inhibit label");

            // Sleep gap (>90s) resets stale buffer
            TelemetryResult dis1 = new TelemetryResult();
            dis1.AcOnline = false;
            dis1.Discharging = true;
            dis1.RemainingMwh = 60000;
            dis1.FullChargedMwh = 80000;
            dis1.DischargeRateMw = 25000;
            est.UpdateAndEstimate(t0.AddSeconds(40), loc, dis1, cfg, "Normal");

            TelemetryResult dis2 = new TelemetryResult();
            dis2.AcOnline = false;
            dis2.Discharging = true;
            dis2.RemainingMwh = 60000;
            dis2.FullChargedMwh = 80000;
            dis2.DischargeRateMw = 10000;
            RuntimeEstimate rAfterGap = est.UpdateAndEstimate(t0.AddSeconds(200), loc, dis2, cfg, "Normal");
            AssertEqual(1, rAfterGap.SampleCount, "Gap >90s resets buffer to 1 fresh sample");
            AssertEqual(10.0, rAfterGap.AvgPowerW, "After gap avg is strictly fresh 10.0W");
        }

        private static void TestRuntimeEdgeCases()
        {
            RuntimeEstimator est = new RuntimeEstimator();
            AppConfig cfg = new AppConfig();
            DateTime t0 = new DateTime(2026, 12, 26, 15, 0, 0, DateTimeKind.Utc);
            DateTime loc = new DateTime(2026, 12, 26, 16, 0, 0, DateTimeKind.Local);

            // Null telemetry
            RuntimeEstimate rNull = est.UpdateAndEstimate(t0, loc, null, cfg, "Unknown");
            AssertEqual("Estimating", rNull.State, "Null telemetry returns safe Estimating");

            // Zero rate + Windows fallback
            TelemetryResult tWin = new TelemetryResult();
            tWin.AcOnline = false;
            tWin.Discharging = true;
            tWin.RemainingMwh = 50000;
            tWin.DischargeRateMw = 0;
            tWin.WindowsBatteryLifeTimeSec = 14400; // 4h
            RuntimeEstimate rWin = est.UpdateAndEstimate(t0.AddSeconds(5), loc, tWin, cfg, "Normal");
            AssertEqual(240, rWin.EstimatedMinutes, "Zero mW falls back to Windows 240m");
            AssertTrue(rWin.Label.Contains("4h 00m"), "Windows fallback label shows 4h 00m");

            // Absurd sensor spike (>250W) rejected
            TelemetryResult tBad = new TelemetryResult();
            tBad.AcOnline = false;
            tBad.Discharging = true;
            tBad.RemainingMwh = 50000;
            tBad.DischargeRateMw = 999999;
            tBad.WindowsBatteryLifeTimeSec = -1;
            RuntimeEstimate rBad = est.UpdateAndEstimate(t0.AddSeconds(10), loc, tBad, cfg, "Normal");
            AssertEqual(0, rBad.SampleCount, "Absurd 999W reading rejected");
            AssertEqual("Estimating", rBad.State, "No valid sample => Estimating");

            // 24h+ ultra-low drain includes +1d marker
            RuntimeEstimator estLong = new RuntimeEstimator();
            TelemetryResult tLong = new TelemetryResult { AcOnline = false, Discharging = true, RemainingMwh = 80000, FullChargedMwh = 80000, DischargeRateMw = 2000 };
            RuntimeEstimate rLong = estLong.UpdateAndEstimate(t0.AddSeconds(30), loc, tLong, cfg, "Normal");
            AssertTrue(rLong.EndTimeText.Contains("+1d"), "24h+ EndTimeText includes +1d (" + rLong.EndTimeText + ")");

            // Rapid sub-second polling throttled
            TelemetryResult tFast = new TelemetryResult();
            tFast.AcOnline = false;
            tFast.Discharging = true;
            tFast.RemainingMwh = 50000;
            tFast.DischargeRateMw = 10000;
            RuntimeEstimate rFast = null;
            for (int i = 0; i < 10; i++)
            {
                rFast = est.UpdateAndEstimate(t0.AddSeconds(20).AddMilliseconds(i * 100), loc, tFast, cfg, "Normal");
            }
            AssertEqual(1, rFast.SampleCount, "10 calls in 1.0s throttled to 1 sample");
        }

        private static void TestAppConfigBackwardsCompatAndBounds()
        {
            string legacyJson = "{\"LimitEnabled\":true,\"MaxLimit\":80,\"Hysteresis\":5,\"OneTimeFullCharge\":false,\"KeepInhibitOnShutdown\":true}";
            AppConfig cfg = JsonHelper.Deserialize<AppConfig>(legacyJson);
            cfg.Normalize();

            AssertEqual(true, cfg.LimitEnabled, "Legacy JSON LimitEnabled preserved");
            AssertEqual(80, cfg.MaxLimit, "Legacy JSON MaxLimit preserved");
            AssertEqual(true, cfg.KeepInhibitOnShutdown, "Legacy JSON KeepInhibitOnShutdown preserved");
            AssertEqual(false, cfg.AutoPowerProfileEnabled, "Legacy JSON new AutoPowerProfileEnabled defaults false");
            AssertEqual(false, cfg.AutoRefreshRateEnabled, "Legacy JSON new AutoRefreshRateEnabled defaults false");
            AssertEqual(false, cfg.AutoBrightnessEnabled, "Legacy JSON new AutoBrightnessEnabled defaults false");
            AssertEqual(true, cfg.AlertOnHighDrainBattery, "Legacy JSON new AlertOnHighDrainBattery defaults true");
            AssertEqual("Balanced", cfg.AcPowerOverlay, "Legacy JSON AcPowerOverlay defaults Balanced");
            AssertEqual("Efficiency", cfg.DcPowerOverlay, "Legacy JSON DcPowerOverlay defaults Efficiency");

            // Boundary clamping
            cfg.MaxLimit = 10;
            cfg.Hysteresis = 99;
            cfg.AcRefreshRateHz = 999;
            cfg.DcRefreshRateHz = 5;
            cfg.AcBrightnessPercent = 200;
            cfg.DcBrightnessPercent = 1;
            cfg.HighDrainThresholdW = 2;
            cfg.AcPowerOverlay = "invalid_mode";
            cfg.Normalize();

            AssertEqual(50, cfg.MaxLimit, "Normalize clamps MaxLimit min=50");
            AssertEqual(20, cfg.Hysteresis, "Normalize clamps Hysteresis max=20");
            AssertEqual(480, cfg.AcRefreshRateHz, "Normalize clamps AcRefreshRateHz max=480");
            AssertEqual(60, cfg.DcRefreshRateHz, "Normalize resets invalid DcRefreshRateHz<24 to 60");
            AssertEqual(100, cfg.AcBrightnessPercent, "Normalize clamps AcBrightnessPercent max=100");
            AssertEqual(5, cfg.DcBrightnessPercent, "Normalize clamps DcBrightnessPercent min=5");
            AssertEqual(10, cfg.HighDrainThresholdW, "Normalize clamps HighDrainThresholdW min=10");
            AssertEqual("Balanced", cfg.AcPowerOverlay, "Normalize resets invalid overlay to fallback");

            AppConfig clone = cfg.Clone();
            clone.DcBrightnessPercent = 55;
            AssertEqual(5, cfg.DcBrightnessPercent, "Clone is independent copy");
        }

        private static void TestPowerSaverLiveReadOnly()
        {
            AssertEqual("Efficiency", PowerSaverController.OverlayGuidToName(PowerSaverController.OverlayEfficiency), "Overlay GUID->Efficiency");
            AssertEqual("Balanced", PowerSaverController.OverlayGuidToName(PowerSaverController.OverlayBalanced), "Overlay GUID->Balanced");
            AssertEqual("Performance", PowerSaverController.OverlayGuidToName(PowerSaverController.OverlayPerformance), "Overlay GUID->Performance");

            TelemetryResult tel = HpWmiController.ReadBatteryTelemetry(false);
            PowerSaverStatus ps = PowerSaverController.ReadStatus(tel.EnergySaverActive, tel.FastStartupEnabled);

            AssertEqual("", ps.Error, "Live PowerSaverController.ReadStatus has no error");
            AssertTrue(ps.CpuBoostDcMode >= 0 && ps.CpuBoostDcMode <= 6, "Live CpuBoostDcMode valid (" + ps.CpuBoostDcMode + ")");
            AssertTrue(ps.MaxCpuStateDc >= 50 && ps.MaxCpuStateDc <= 100, "Live MaxCpuStateDc valid (" + ps.MaxCpuStateDc + "%)");
            AssertTrue(ps.EnergySaverDcThreshold >= 0 && ps.EnergySaverDcThreshold <= 100, "Live EnergySaverDcThreshold valid (" + ps.EnergySaverDcThreshold + "%)");
            AssertTrue(ps.PcieAspmDc >= 0 && ps.PcieAspmDc <= 2, "Live PcieAspmDc valid (" + ps.PcieAspmDc + ")");
            AssertTrue(ps.ActiveOverlay == "Efficiency" || ps.ActiveOverlay == "Balanced" || ps.ActiveOverlay == "Performance",
                "Live ActiveOverlay recognized (" + ps.ActiveOverlay + ")");

            string err;
            AssertEqual(false, PowerSaverController.SetCpuBoostDcMode(99, out err), "Out-of-range Boost mode rejected cleanly");
            AssertEqual(false, PowerSaverController.SetPowerOverlay("bogus_overlay", out err), "Unknown PowerOverlay rejected cleanly");
            AssertEqual("Efficiency", PowerSaverController.GetPresetOverlay("eco"), "GetPresetOverlay(eco)");
            AssertEqual("Balanced", PowerSaverController.GetPresetOverlay("balanced"), "GetPresetOverlay(balanced)");
            AssertEqual("Performance", PowerSaverController.GetPresetOverlay("performance"), "GetPresetOverlay(performance)");
            AssertEqual("eco", PowerSaverController.DetectMatchingPreset(new PowerSaverStatus { CpuBoostDcMode = 0, MaxCpuStateDc = 80, EnergySaverDcThreshold = 100 }), "DetectMatchingPreset(eco)");
            AssertEqual("balanced", PowerSaverController.DetectMatchingPreset(new PowerSaverStatus { CpuBoostDcMode = 3, MaxCpuStateDc = 100, EnergySaverDcThreshold = 30 }), "DetectMatchingPreset(balanced)");
            AssertEqual("performance", PowerSaverController.DetectMatchingPreset(new PowerSaverStatus { CpuBoostDcMode = 2, MaxCpuStateDc = 100, EnergySaverDcThreshold = 0 }), "DetectMatchingPreset(performance)");
            AssertEqual("", PowerSaverController.DetectMatchingPreset(new PowerSaverStatus { CpuBoostDcMode = 0, MaxCpuStateDc = 100, EnergySaverDcThreshold = 30 }), "DetectMatchingPreset(custom)");
            string summary;
            AssertEqual(false, PowerSaverController.ApplyPreset("nonexistent_preset", out summary, out err), "Unknown preset rejected cleanly");

            // Safe live no-op write back of current DC Boost & current Power Overlay
            AssertEqual(true, PowerSaverController.SetCpuBoostDcMode(ps.CpuBoostDcMode, out err), "Live no-op SetCpuBoostDcMode succeeds");
            AssertEqual(true, PowerSaverController.SetPowerOverlay(ps.ActiveOverlay, out err), "Live no-op SetPowerOverlay succeeds");
        }

        private static void TestDisplayHelperLiveReadOnly()
        {
            DisplayRefreshInfo di = DisplayPowerHelper.GetDisplayRefreshInfo();
            AssertTrue(di.Width > 0 && di.Height > 0, string.Format("Live display resolution {0}x{1}", di.Width, di.Height));
            AssertTrue(di.CurrentHz > 0, "Live display CurrentHz=" + di.CurrentHz);
            AssertTrue(di.AvailableHz != null && di.AvailableHz.Length > 0, "Live AvailableHz count=" + (di.AvailableHz != null ? di.AvailableHz.Length : 0));
            AssertTrue(Array.IndexOf(di.AvailableHz, di.CurrentHz) >= 0, "AvailableHz contains CurrentHz");

            string err;
            AssertEqual(false, DisplayPowerHelper.SetRefreshRate(999, out err), "Unsupported 999 Hz rejected safely");
            int appliedHz;
            AssertEqual(false, DisplayPowerHelper.SetRefreshRate(999, true, out appliedHz, out err), "Out-of-bounds 999 Hz rejected even with fallback");
            AssertEqual(true, DisplayPowerHelper.SetRefreshRate(di.CurrentHz, true, out appliedHz, out err), "Fallback SetRefreshRate(CurrentHz) no-op succeeds");
            AssertEqual(di.CurrentHz, appliedHz, "Fallback SetRefreshRate reports appliedHz == CurrentHz");

            int br = DisplayPowerHelper.GetBrightness();
            AssertTrue(br >= 0 && br <= 100, "Live WMI brightness valid (" + br + "%)");
        }

        private static void TestGpuNonBlockingRead()
        {
            Stopwatch swCold = Stopwatch.StartNew();
            GpuStatus gCold = GpuPowerController.ReadGpuStatus(true, false, false);
            swCold.Stop();

            AssertTrue(gCold.Found, "Live NVIDIA dGPU found via cfgmgr32");
            AssertTrue(!string.IsNullOrEmpty(gCold.GpuName), "Live NVIDIA dGPU name detected (" + gCold.GpuName + ")");
            AssertTrue(swCold.ElapsedMilliseconds < 2000, "Initial discovery ReadGpuStatus reasonable (" + swCold.ElapsedMilliseconds + " ms)");

            Stopwatch swWarm = Stopwatch.StartNew();
            GpuStatus g = GpuPowerController.ReadGpuStatus(true, false, false);
            swWarm.Stop();

            AssertTrue(swWarm.ElapsedMilliseconds < 150, "Non-blocking cached ReadGpuStatus fast (" + swWarm.ElapsedMilliseconds + " ms)");
            Console.WriteLine(string.Format("       GPU Live: State={0} Trio=D{1}/D{2}/D{3} Cold={4}ms Warm={5}ms",
                g.StateCode, g.GpuPowerState, g.HdaPowerState, g.Gpp9PowerState, swCold.ElapsedMilliseconds, swWarm.ElapsedMilliseconds));
        }

        private static void TestGpuStateClassificationAndProtection()
        {
            string code, label;

            GpuPowerController.ClassifyGpuState(false, 4, 4, 4, out code, out label);
            AssertEqual("D3cold", code, "ClassifyGpuState D4/D4/D4 => D3cold");

            GpuPowerController.ClassifyGpuState(false, 4, -1, 4, out code, out label);
            AssertEqual("D3cold", code, "ClassifyGpuState D4/no-HDA/D4 => D3cold");

            GpuPowerController.ClassifyGpuState(false, 4, 4, 1, out code, out label);
            AssertEqual("D3hot", code, "ClassifyGpuState D4/D4/D1 => D3hot");

            GpuPowerController.ClassifyGpuState(false, 4, 1, 4, out code, out label);
            AssertEqual("D3hot", code, "ClassifyGpuState D4/D1/D4 => D3hot");

            GpuPowerController.ClassifyGpuState(false, 1, 1, 1, out code, out label);
            AssertEqual("D0", code, "ClassifyGpuState D1/D1/D1 => D0");

            GpuPowerController.ClassifyGpuState(true, 4, 4, 1, out code, out label);
            AssertEqual("DisabledPnp", code, "ClassifyGpuState DisabledPnp with PCIe D0");
            AssertTrue(label.IndexOf("D0", StringComparison.OrdinalIgnoreCase) >= 0, "DisabledPnp PCIe D0 label warns about D0");

            GpuPowerController.ClassifyGpuState(true, 4, -1, 4, out code, out label);
            AssertEqual("DisabledPnp", code, "ClassifyGpuState DisabledPnp with PCIe D3");
            AssertTrue(label.IndexOf("D0", StringComparison.OrdinalIgnoreCase) < 0, "DisabledPnp PCIe D3 label has no D0 warning");

            AssertEqual(true, GpuPowerController.IsProtectedProcessName("dwm"), "Protected: dwm");
            AssertEqual(true, GpuPowerController.IsProtectedProcessName("WinLogon"), "Protected: WinLogon (case-insensitive)");
            AssertEqual(true, GpuPowerController.IsProtectedProcessName("sihost"), "Protected: sihost");
            AssertEqual(true, GpuPowerController.IsProtectedProcessName("audiodg"), "Protected: audiodg");
            AssertEqual(true, GpuPowerController.IsProtectedProcessName(""), "Protected: empty name");
            AssertEqual(false, GpuPowerController.IsProtectedProcessName("chrome"), "Non-protected: chrome");
            AssertEqual(false, GpuPowerController.IsProtectedProcessName("blender"), "Non-protected: blender");
        }

        private static void TestHpWmiPureHelpers()
        {
            AssertEqual("Normal", HpWmiController.InterpretEcMode(new byte[] { 0x00, 0x00, 0x00, 0x00 }), "EC 0x00 => Normal");
            AssertEqual("Charging", HpWmiController.InterpretEcMode(new byte[] { 0x01, 0x00, 0x00, 0x00 }), "EC 0x01 => Charging");
            AssertEqual("Discharge", HpWmiController.InterpretEcMode(new byte[] { 0x02, 0x00, 0x00, 0x00 }), "EC 0x02 => Discharge");
            AssertEqual("Charging", HpWmiController.InterpretEcMode(new byte[] { 0x03, 0x00, 0x00, 0x00 }), "EC 0x03 => Charging");
            AssertEqual("Inhibit", HpWmiController.InterpretEcMode(new byte[] { 0x04, 0x00, 0x00, 0x00 }), "EC 0x04 => Inhibit");
            AssertEqual("Inhibit", HpWmiController.InterpretEcMode(new byte[] { 0x05, 0x00, 0x00, 0x00 }), "EC 0x05 => Inhibit");
            AssertEqual("Shipping", HpWmiController.InterpretEcMode(new byte[] { 0x06, 0x00, 0x00, 0x00 }), "EC 0x06 => Shipping");
            AssertEqual("Unknown", HpWmiController.InterpretEcMode(null), "EC null => Unknown");
            AssertEqual("Unknown", HpWmiController.InterpretEcMode(new byte[0]), "EC empty => Unknown");
            AssertEqual(true, HpWmiController.IsNormalOrChargingMode("Normal"), "IsNormalOrChargingMode(Normal)");
            AssertEqual(true, HpWmiController.IsNormalOrChargingMode("Charging"), "IsNormalOrChargingMode(Charging)");
            AssertEqual(false, HpWmiController.IsNormalOrChargingMode("Inhibit"), "IsNormalOrChargingMode(Inhibit)");
            AssertEqual(true, HpWmiController.IsNonInhibitedOperationalMode("Normal"), "IsNonInhibitedOperationalMode(Normal)");
            AssertEqual(true, HpWmiController.IsNonInhibitedOperationalMode("Charging"), "IsNonInhibitedOperationalMode(Charging)");
            AssertEqual(true, HpWmiController.IsNonInhibitedOperationalMode("Discharge"), "IsNonInhibitedOperationalMode(Discharge)");
            AssertEqual(false, HpWmiController.IsNonInhibitedOperationalMode("Inhibit"), "IsNonInhibitedOperationalMode(Inhibit)");
            AssertEqual(false, HpWmiController.IsNonInhibitedOperationalMode("Shipping"), "IsNonInhibitedOperationalMode(Shipping)");
            AssertEqual(false, HpWmiController.IsNonInhibitedOperationalMode("Unknown"), "IsNonInhibitedOperationalMode(Unknown)");

            string biosErr;
            AssertEqual(false, HpWmiController.SetBiosBatterySetting("Arbitrary BIOS Key", "Enable", out biosErr), "BIOS allowlist rejects arbitrary key");
            AssertEqual(false, HpWmiController.SetBiosBatterySetting("Adaptive Battery Extender", "InvalidVal", out biosErr), "BIOS allowlist rejects invalid value");
        }

        private static string SendRawPipeLine(string pipeName, string lineToSend)
        {
            using (NamedPipeClientStream cli = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                cli.Connect(2000);
                using (StreamWriter w = new StreamWriter(cli, new UTF8Encoding(false), 4096, true))
                using (StreamReader r = new StreamReader(cli, Encoding.UTF8, false, 4096, true))
                {
                    if (lineToSend != null)
                    {
                        w.WriteLine(lineToSend);
                        w.Flush();
                    }
                    return r.ReadLine();
                }
            }
        }

        private static void TestServicePipeSecurityAndIpc()
        {
            // 1. Verify PipeSecurity ACL rules directly
            PipeSecurity ps = OmenBatteryService.CreatePipeSecurity();
            AuthorizationRuleCollection rules = ps.GetAccessRules(true, false, typeof(SecurityIdentifier));
            SecurityIdentifier networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
            SecurityIdentifier systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            bool hasNetworkDeny = false;
            bool hasSystemFull = false;
            bool hasAdminsFull = false;
            bool hasAuthReadWriteOnly = false;
            bool authHasCreateNewInstance = false;

            foreach (PipeAccessRule rule in rules)
            {
                if (rule.IdentityReference.Equals(networkSid) &&
                    rule.AccessControlType == AccessControlType.Deny &&
                    (rule.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl)
                {
                    hasNetworkDeny = true;
                }
                if (rule.IdentityReference.Equals(systemSid) &&
                    rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl)
                {
                    hasSystemFull = true;
                }
                if (rule.IdentityReference.Equals(adminsSid) &&
                    rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl)
                {
                    hasAdminsFull = true;
                }
                if (rule.IdentityReference.Equals(authUsersSid) &&
                    rule.AccessControlType == AccessControlType.Allow)
                {
                    if ((rule.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite)
                    {
                        hasAuthReadWriteOnly = true;
                    }
                    if ((rule.PipeAccessRights & PipeAccessRights.CreateNewInstance) != 0)
                    {
                        authHasCreateNewInstance = true;
                    }
                }
            }

            AssertEqual(true, hasNetworkDeny, "PipeSecurity denies NetworkSid FullControl");
            AssertEqual(true, hasSystemFull, "PipeSecurity allows LocalSystem FullControl");
            AssertEqual(true, hasAdminsFull, "PipeSecurity allows Administrators FullControl");
            AssertEqual(true, hasAuthReadWriteOnly, "PipeSecurity allows AuthenticatedUsers ReadWrite");
            AssertEqual(false, authHasCreateNewInstance, "PipeSecurity does NOT grant AuthenticatedUsers CreateNewInstance");

            // 2. Verify multi-instance pipe creation works under current user (--console regression test)
            string multiPipe = "OmenBattMultiTest_" + Guid.NewGuid().ToString("N");
            bool multiOk = false;
            try
            {
                using (NamedPipeServerStream s1 = new NamedPipeServerStream(multiPipe, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, ps))
                using (NamedPipeServerStream s2 = new NamedPipeServerStream(multiPipe, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, ps))
                {
                    multiOk = (s1 != null && s2 != null);
                }
            }
            catch
            {
                multiOk = false;
            }
            AssertEqual(true, multiOk, "PipeSecurity allows multi-instance pipe server for current process owner");

            // 3. Verify ReadBoundedLine helper (normal, CRLF, EOF, oversized truncation)
            bool trunc;
            using (MemoryStream ms = new MemoryStream(Encoding.UTF8.GetBytes("{\"Action\":\"get_status\"}\r\n")))
            using (StreamReader sr = new StreamReader(ms, Encoding.UTF8))
            {
                string line = OmenBatteryService.ReadBoundedLine(sr, 1024, out trunc);
                AssertEqual("{\"Action\":\"get_status\"}", line, "ReadBoundedLine reads normal CRLF line");
                AssertEqual(false, trunc, "ReadBoundedLine normal line not truncated");
            }
            using (MemoryStream ms = new MemoryStream(new byte[0]))
            using (StreamReader sr = new StreamReader(ms, Encoding.UTF8))
            {
                string line = OmenBatteryService.ReadBoundedLine(sr, 1024, out trunc);
                AssertEqual((string)null, line, "ReadBoundedLine returns null on immediate EOF");
                AssertEqual(false, trunc, "ReadBoundedLine EOF not truncated");
            }
            using (MemoryStream ms = new MemoryStream(Encoding.UTF8.GetBytes(new string('A', 200) + "\n")))
            using (StreamReader sr = new StreamReader(ms, Encoding.UTF8))
            {
                string line = OmenBatteryService.ReadBoundedLine(sr, 64, out trunc);
                AssertEqual(true, trunc, "ReadBoundedLine flags oversized line as truncated");
                AssertEqual(64, line.Length, "ReadBoundedLine caps length at maxChars");
            }

            // 4. Live OmenBatteryService pipe server end-to-end IPC test on isolated pipe name
            string testPipe = "OmenBattSvcTest_" + Guid.NewGuid().ToString("N");
            OmenBatteryService svc = new OmenBatteryService(testPipe);
            svc.StartPipeOnlyForTest();
            try
            {
                Thread.Sleep(150);

                // 4a. Malformed JSON returns structured JSON error instead of dropping pipe
                string badJsonRespStr = SendRawPipeLine(testPipe, "{not valid json!!!");
                AssertTrue(!string.IsNullOrEmpty(badJsonRespStr), "Live pipe malformed JSON returns response");
                StatusResponse badJsonResp = JsonHelper.Deserialize<StatusResponse>(badJsonRespStr);
                AssertEqual(false, badJsonResp.Ok, "Live pipe malformed JSON sets Ok=false");
                AssertTrue(badJsonResp.Error.IndexOf("inválida", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Live pipe malformed JSON returns descriptive error");

                // 4b. Immediate EOF disconnect does not crash or stall server
                using (NamedPipeClientStream eofCli = new NamedPipeClientStream(".", testPipe, PipeDirection.InOut))
                {
                    eofCli.Connect(2000);
                }
                Thread.Sleep(80);

                // 4c. Oversized >64KB line returns structured error without OOM
                string hugeLine = new string('X', 70000);
                string hugeRespStr = SendRawPipeLine(testPipe, hugeLine);
                AssertTrue(!string.IsNullOrEmpty(hugeRespStr), "Live pipe oversized request returns response");
                StatusResponse hugeResp = JsonHelper.Deserialize<StatusResponse>(hugeRespStr);
                AssertEqual(false, hugeResp.Ok, "Live pipe oversized request sets Ok=false");
                AssertTrue(hugeResp.Error.IndexOf("grande", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Live pipe oversized request reports size limit");

                // 4d. Unknown action returns structured error and confirms server stays responsive across multiple requests
                string unkRespStr = SendRawPipeLine(testPipe, "{\"Action\":\"nonexistent_action_xyz\"}");
                StatusResponse unkResp = JsonHelper.Deserialize<StatusResponse>(unkRespStr);
                AssertEqual(false, unkResp.Ok, "Live pipe unknown action sets Ok=false");
                AssertTrue(unkResp.Error.IndexOf("desconocida", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Live pipe unknown action reports error");
            }
            finally
            {
                svc.StopCore();
                // Verify StopCore idempotency and SignalWake safety after disposal
                svc.StopCore();
                svc.SignalWake();
                AssertTrue(true, "OmenBatteryService StopCore() is idempotent and SignalWake() after stop is safe");
            }
        }

        private static void TestTrayHelpersAndRaceGuards()
        {
            // Stale poll sequence dropping (prevents in-flight get_status from reverting UI during set_config)
            AssertEqual(true, TrayAppContext.ShouldDropStalePoll(true, 10, 9, 11), "Drop get_status started before pending mutation");
            AssertEqual(true, TrayAppContext.ShouldDropStalePoll(true, 8, 9, 5), "Drop get_status older than lastAppliedSeq");
            AssertEqual(false, TrayAppContext.ShouldDropStalePoll(true, 12, 9, 11), "Accept get_status started after latest mutation");
            AssertEqual(false, TrayAppContext.ShouldDropStalePoll(false, 10, 11, 12), "Never drop explicit mutation response");

            // UserGpuPreferences boundary regex & safe path display
            AssertEqual(true, FlyoutForm.IsHighPerfGpuPreferenceValue("GpuPreference=2;"), "Detect GpuPreference=2;");
            AssertEqual(true, FlyoutForm.IsHighPerfGpuPreferenceValue("DirectX=1;gpupreference=2;Swap=0;"), "Detect lowercase gpupreference=2 with delimiters");
            AssertEqual(false, FlyoutForm.IsHighPerfGpuPreferenceValue("GpuPreference=20;"), "Ignore GpuPreference=20");
            AssertEqual(false, FlyoutForm.IsHighPerfGpuPreferenceValue("MyGpuPreference=2;"), "Ignore MyGpuPreference=2");
            AssertEqual("DirectX=1;GpuPreference=1;Swap=0;",
                FlyoutForm.RewriteHighPerfToPowerSaving("DirectX=1;gpupreference=2;Swap=0;"),
                "RewriteHighPerfToPowerSaving preserves surrounding settings");
            AssertEqual("app.exe", FlyoutForm.SafeDisplayPathName(@"C:\Program Files\Demo\app.exe"), "SafeDisplayPathName normal path");
            AssertEqual("bad|path<name>*?", FlyoutForm.SafeDisplayPathName("bad|path<name>*?"), "SafeDisplayPathName survives invalid path chars");
        }

        private static void TestFlyoutUiStateMatrix()
        {
            using (FlyoutForm form = new FlyoutForm(null))
            {
                form.SelectTab(0);
                AssertEqual(0, form.ActiveTab, "Flyout SelectTab(0)");
                form.SelectTab(1);
                AssertEqual(1, form.ActiveTab, "Flyout SelectTab(1)");
                form.SelectTab(2);
                AssertEqual(2, form.ActiveTab, "Flyout SelectTab(2)");

                // 1. Offline / null Config
                StatusResponse offline = new StatusResponse();
                offline.Ok = false;
                offline.Error = "Servicio offline";
                form.UpdateData(offline);

                // 2. Legacy service response (Runtime=null, PowerSaver=null)
                StatusResponse legacy = new StatusResponse();
                legacy.Ok = true;
                legacy.BatteryPercent = 80;
                legacy.AcOnline = true;
                legacy.Config = new AppConfig();
                legacy.Runtime = null;
                legacy.PowerSaver = null;
                form.UpdateData(legacy);

                // 3. Discharging with real runtime + GPU D0 + active processes
                StatusResponse bat = new StatusResponse();
                bat.Ok = true;
                bat.BatteryPercent = 72;
                bat.AcOnline = false;
                bat.Discharging = true;
                bat.RemainingMwh = 50400;
                bat.FullChargedMwh = 70000;
                bat.VoltageMv = 12150;
                bat.DischargeRateMw = 11200;
                bat.Config = new AppConfig();
                bat.Runtime = new RuntimeEstimate { State = "Discharging", AvgPowerW = 10.8, InstantPowerW = 11.2, EstimatedMinutes = 280, UsableMinutes = 260, Label = "4h 40m", ShortLabel = "4h40m", EndTimeText = "hasta ~20:30", SampleCount = 12 };
                bat.PowerSaver = new PowerSaverStatus { CpuBoostDcMode = 0, MaxCpuStateDc = 80, EnergySaverDcThreshold = 100, EnergySaverActive = true, ActiveOverlay = "Efficiency", FastStartupEnabled = false };
                bat.Gpu = new GpuStatus
                {
                    Found = true,
                    StateCode = "D0",
                    StateLabel = "Despierta (D0)",
                    GpuPowerState = 1,
                    HdaPowerState = 1,
                    Gpp9PowerState = 1,
                    LuidHex = "0x0000000000012345",
                    ActiveProcesses = new GpuProcessInfo[]
                    {
                        new GpuProcessInfo { Pid = 1234, Name = "chrome", DedicatedMb = 120.5, SharedMb = 12.0, Protected = false },
                        new GpuProcessInfo { Pid = 4, Name = "System", DedicatedMb = 1.0, SharedMb = 0, Protected = true }
                    }
                };
                form.UpdateData(bat);

                // 4. Passthrough AC + GPU DisabledPnp
                StatusResponse pass = new StatusResponse();
                pass.Ok = true;
                pass.BatteryPercent = 80;
                pass.AcOnline = true;
                pass.EcMode = "Inhibit";
                pass.Config = new AppConfig();
                pass.Runtime = new RuntimeEstimate { State = "Passthrough", Label = "Passthrough AC", ShortLabel = "Passthru" };
                pass.PowerSaver = new PowerSaverStatus { CpuBoostDcMode = 3, MaxCpuStateDc = 100, EnergySaverDcThreshold = 30, EnergySaverActive = false, ActiveOverlay = "Balanced", FastStartupEnabled = true };
                pass.Gpu = new GpuStatus { Found = true, IsDisabledPnp = true, StateCode = "DisabledPnp", StateLabel = "Deshabilitada PnP (GPP9 en D0!)", GpuPowerState = 4, HdaPowerState = 4, Gpp9PowerState = 1 };
                form.UpdateData(pass);

                // 5. Unplugged battery with stale EcMode=Inhibit must NOT claim Passthrough
                StatusResponse staleInhibitBat = new StatusResponse();
                staleInhibitBat.Ok = true;
                staleInhibitBat.BatteryPercent = 79;
                staleInhibitBat.AcOnline = false;
                staleInhibitBat.Discharging = true;
                staleInhibitBat.EcMode = "Inhibit";
                staleInhibitBat.Config = new AppConfig();
                staleInhibitBat.Runtime = new RuntimeEstimate { State = "Discharging", AvgPowerW = 9.5, EstimatedMinutes = 360, UsableMinutes = 340, Label = "6h 00m", ShortLabel = "6h00m" };
                form.UpdateData(staleInhibitBat);

                // Verify status pill says "En batería", NOT "Límite activo (Passthrough)"
                string pillText = "";
                foreach (Control c in form.Controls)
                {
                    Label lbl = c as Label;
                    if (lbl != null && (lbl.Text == "En batería" || lbl.Text.IndexOf("Passthrough", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        pillText = lbl.Text;
                        break;
                    }
                }
                AssertEqual("En batería", pillText, "Unplugged with stale EcMode=Inhibit shows 'En batería' (not Passthrough)");

                // 6. Verify Alt+F4 / UserClosing hides FlyoutForm instead of disposing it
                form.Location = new System.Drawing.Point(-20000, -20000);
                form.Show();
                form.Close();
                AssertEqual(false, form.IsDisposed, "FlyoutForm UserClosing does not dispose form");
                AssertEqual(false, form.Visible, "FlyoutForm UserClosing hides form");

                // Repeat identical GPU process list update to ensure diff-check path stays clean
                form.UpdateData(bat);
                form.UpdateData(bat);

                // AllowClose lets Close() succeed cleanly
                form.AllowClose();
                form.Close();
                AssertEqual(true, form.IsDisposed, "FlyoutForm AllowClose()+Close() disposes cleanly");

                AssertTrue(true, "FlyoutForm UpdateData succeeded across all 5 state matrices & 3 tabs");
            }
        }

        private static void TestIpcJsonRoundTrip()
        {
            IpcRequest req = new IpcRequest();
            req.Action = "set_power_saver";
            req.CpuBoostDcMode = 0;
            req.MaxCpuStateDc = 80;
            req.EnergySaverDcThreshold = 100;
            req.PcieAspmDc = 2;
            req.PowerOverlay = "Efficiency";
            req.FastStartupEnabled = false;
            req.AutoRefreshRateEnabled = true;
            req.DcRefreshRateHz = 60;
            req.AcRefreshRateHz = 240;

            string jsonReq = JsonHelper.Serialize(req);
            IpcRequest req2 = JsonHelper.Deserialize<IpcRequest>(jsonReq);
            AssertEqual("set_power_saver", req2.Action, "IPC request Action round-trip");
            AssertEqual(0, req2.CpuBoostDcMode.Value, "IPC request CpuBoostDcMode round-trip");
            AssertEqual(80, req2.MaxCpuStateDc.Value, "IPC request MaxCpuStateDc round-trip");
            AssertEqual(100, req2.EnergySaverDcThreshold.Value, "IPC request EnergySaverDcThreshold round-trip");
            AssertEqual(false, req2.FastStartupEnabled.Value, "IPC request FastStartupEnabled round-trip");
            AssertEqual(240, req2.AcRefreshRateHz.Value, "IPC request AcRefreshRateHz round-trip");

            StatusResponse resp = new StatusResponse();
            resp.Ok = true;
            resp.BatteryPercent = 82;
            resp.Config = new AppConfig();
            resp.Runtime = new RuntimeEstimate { State = "Discharging", AvgPowerW = 10.85, EstimatedMinutes = 318, UsableMinutes = 295, Label = "5h 18m", ShortLabel = "5h18m", EndTimeText = "hasta ~20:55", SampleCount = 9 };
            resp.PowerSaver = new PowerSaverStatus { CpuBoostDcMode = 0, MaxCpuStateDc = 80, EnergySaverDcThreshold = 100, EnergySaverActive = true, PcieAspmDc = 2, ActiveOverlay = "Efficiency", FastStartupEnabled = false };

            string jsonResp = JsonHelper.Serialize(resp);
            StatusResponse resp2 = JsonHelper.Deserialize<StatusResponse>(jsonResp);
            AssertEqual("5h 18m", resp2.Runtime.Label, "IPC response Runtime.Label round-trip");
            AssertEqual(10.85, resp2.Runtime.AvgPowerW, "IPC response Runtime.AvgPowerW round-trip");
            AssertEqual(0, resp2.PowerSaver.CpuBoostDcMode, "IPC response PowerSaver.CpuBoostDcMode round-trip");
            AssertEqual(true, resp2.PowerSaver.EnergySaverActive, "IPC response PowerSaver.EnergySaverActive round-trip");
        }

        private static void RenderUiPreview(string outDir)
        {
            if (!System.IO.Directory.Exists(outDir)) System.IO.Directory.CreateDirectory(outDir);
            using (FlyoutForm form = new FlyoutForm(null))
            {
                StatusResponse bat = new StatusResponse();
                bat.Ok = true;
                bat.BatteryPercent = 82;
                bat.AcOnline = false;
                bat.Discharging = true;
                bat.RemainingMwh = 57413;
                bat.FullChargedMwh = 70100;
                bat.VoltageMv = 12243;
                bat.DischargeRateMw = 11313;
                bat.CycleCount = 12;
                bat.EcMode = "Normal";
                bat.EcRawHex = "00 00 00 00";
                bat.AdaptiveExtenderValue = "Enable";
                bat.AdaptiveExtenderStatus = "Activated";
                bat.BatteryHealthManagerValue = "Maximize my battery health Off";
                bat.LastAction = "Perfil Eco Máximo: Boost Bat=Desactivado, CPU máx=80%, Ahorro Win=100%";
                bat.Config = new AppConfig();
                bat.Config.AutoPowerProfileEnabled = true;
                bat.Config.DcPowerOverlay = "Efficiency";
                bat.Config.AcPowerOverlay = "Performance";
                bat.Config.AutoRefreshRateEnabled = true;
                bat.Config.AutoBrightnessEnabled = true;
                bat.Runtime = new RuntimeEstimate { State = "Discharging", AvgPowerW = 10.8, InstantPowerW = 11.3, EstimatedMinutes = 319, UsableMinutes = 299, Label = "5h 19m", ShortLabel = "5h19m", EndTimeText = "hasta ~21:09", SampleCount = 14 };
                bat.PowerSaver = new PowerSaverStatus { CpuBoostDcMode = 0, MaxCpuStateDc = 80, EnergySaverDcThreshold = 100, EnergySaverActive = true, PcieAspmDc = 2, ActiveOverlay = "Efficiency", FastStartupEnabled = false };
                bat.Gpu = new GpuStatus { Found = true, StateCode = "D3cold", StateLabel = "Apagada (D3cold ~0 W)", GpuPowerState = 4, HdaPowerState = 4, Gpp9PowerState = 4, LuidHex = "0x0000000000018E6C", ProcessNote = "En D3cold (~0 W). Ninguna app la mantiene despierta." };

                form.UpdateData(bat);
                form.Location = new System.Drawing.Point(-20000, -20000);
                form.Show();
                Application.DoEvents();
                for (int tab = 0; tab < 3; tab++)
                {
                    form.SelectTab(tab);
                    form.Refresh();
                    Application.DoEvents();
                    using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(form.Width, form.Height))
                    {
                        form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, form.Width, form.Height));
                        bmp.Save(System.IO.Path.Combine(outDir, "tab_" + tab + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                form.Hide();
            }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("=== OmenBatteryManager Automated Test Suite ===");
            TestRuntimeSteadyDischarge();
            TestRuntimeOutlierRejection();
            TestRuntimeRecencyWeighting();
            TestRuntimeTransitionsAndGaps();
            TestRuntimeEdgeCases();
            TestAppConfigBackwardsCompatAndBounds();
            TestIpcJsonRoundTrip();
            TestPowerSaverLiveReadOnly();
            TestDisplayHelperLiveReadOnly();
            TestGpuNonBlockingRead();
            TestGpuStateClassificationAndProtection();
            TestHpWmiPureHelpers();
            TestServicePipeSecurityAndIpc();
            TestTrayHelpersAndRaceGuards();
            TestFlyoutUiStateMatrix();

            if (args != null && args.Length >= 2 && args[0] == "--render-preview")
            {
                RenderUiPreview(args[1]);
                Console.WriteLine("Rendered UI previews to " + args[1]);
            }

            Console.WriteLine(string.Format("\nSummary: {0} passed, {1} failed.", _passed, _failed));
            return _failed == 0 ? 0 : 1;
        }
    }
}
