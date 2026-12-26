using System;
using System.Collections.Generic;

namespace OmenBatteryManager.Shared
{
    public class RuntimeEstimator
    {
        private struct PowerSample
        {
            public DateTime TimestampUtc;
            public int RateMw;
            public int RemainingMwh;
        }

        private readonly object _lock = new object();
        private readonly List<PowerSample> _samples = new List<PowerSample>();
        private string _currentPhase = "";
        private DateTime _lastSampleUtc = DateTime.MinValue;

        public const double WindowSeconds = 180.0;
        public const double MaxGapSeconds = 90.0;
        public const double MinSampleSpacingSeconds = 1.8;
        public const int MaxSamples = 120;
        public const int MinValidRateMw = 500;
        public const int MaxValidRateMw = 250000;
        public const double DecayTauSeconds = 60.0;

        public void Reset()
        {
            lock (_lock)
            {
                _samples.Clear();
                _currentPhase = "";
                _lastSampleUtc = DateTime.MinValue;
            }
        }

        public RuntimeEstimate UpdateAndEstimate(TelemetryResult tel, AppConfig cfg, string ecMode)
        {
            return UpdateAndEstimate(DateTime.UtcNow, DateTime.Now, tel, cfg, ecMode);
        }

        public RuntimeEstimate UpdateAndEstimate(
            DateTime utcNow,
            DateTime localNow,
            TelemetryResult tel,
            AppConfig cfg,
            string ecMode)
        {
            RuntimeEstimate est = new RuntimeEstimate();
            if (tel == null)
            {
                return est;
            }

            if (tel.WindowsBatteryLifeTimeSec > 0 && tel.WindowsBatteryLifeTimeSec < 172800)
            {
                est.WindowsEstimatedMinutes = tel.WindowsBatteryLifeTimeSec / 60;
            }

            string phase;
            if (!tel.AcOnline || (!tel.Charging && tel.Discharging && tel.DischargeRateMw >= MinValidRateMw))
            {
                phase = "Discharging";
            }
            else if (tel.Charging)
            {
                phase = "Charging";
            }
            else
            {
                phase = "Other";
            }

            double avgMw = 0.0;
            int sampleCount = 0;
            int spanSeconds = 0;

            lock (_lock)
            {
                bool phaseChanged = !string.Equals(_currentPhase, phase, StringComparison.Ordinal);
                bool gapExceeded = (_lastSampleUtc != DateTime.MinValue) &&
                                   ((utcNow - _lastSampleUtc).TotalSeconds > MaxGapSeconds || utcNow < _lastSampleUtc);

                if (phaseChanged || gapExceeded)
                {
                    _samples.Clear();
                    _currentPhase = phase;
                    _lastSampleUtc = DateTime.MinValue;
                }

                if (phase == "Discharging" || phase == "Charging")
                {
                    int rateMw = (phase == "Discharging") ? tel.DischargeRateMw : tel.ChargeRateMw;
                    if (rateMw >= MinValidRateMw && rateMw <= MaxValidRateMw)
                    {
                        if (_lastSampleUtc == DateTime.MinValue ||
                            (utcNow - _lastSampleUtc).TotalSeconds >= MinSampleSpacingSeconds)
                        {
                            PowerSample s = new PowerSample();
                            s.TimestampUtc = utcNow;
                            s.RateMw = rateMw;
                            s.RemainingMwh = tel.RemainingMwh;
                            _samples.Add(s);
                            _lastSampleUtc = utcNow;
                        }
                    }

                    DateTime cutoff = utcNow.AddSeconds(-WindowSeconds);
                    int removeCount = 0;
                    while (removeCount < _samples.Count && _samples[removeCount].TimestampUtc < cutoff)
                    {
                        removeCount++;
                    }
                    if (removeCount > 0)
                    {
                        _samples.RemoveRange(0, removeCount);
                    }
                    if (_samples.Count > MaxSamples)
                    {
                        _samples.RemoveRange(0, _samples.Count - MaxSamples);
                    }

                    sampleCount = _samples.Count;
                    if (sampleCount >= 2)
                    {
                        spanSeconds = (int)Math.Round((_samples[sampleCount - 1].TimestampUtc - _samples[0].TimestampUtc).TotalSeconds);
                    }

                    avgMw = ComputeWeightedTrimmedAvg(_samples, utcNow);
                    if (avgMw <= 0 && rateMw >= MinValidRateMw && rateMw <= MaxValidRateMw)
                    {
                        avgMw = rateMw;
                    }
                }
            }

            est.SampleCount = sampleCount;
            est.WindowSeconds = spanSeconds;

            if (phase == "Discharging")
            {
                est.State = "Discharging";
                est.InstantPowerW = tel.DischargeRateMw > 0 ? Math.Round(tel.DischargeRateMw / 1000.0, 2) : 0.0;
                est.AvgPowerW = avgMw > 0 ? Math.Round(avgMw / 1000.0, 2) : est.InstantPowerW;
                est.TargetPercent = 0;

                if (avgMw >= MinValidRateMw && tel.RemainingMwh > 0)
                {
                    double exactMin = ((double)tel.RemainingMwh / avgMw) * 60.0;
                    est.EstimatedMinutes = ClampInt((int)Math.Round(exactMin), 1, 2880);

                    double reserveMwh = tel.FullChargedMwh > 0 ? (tel.FullChargedMwh * 0.05) : 0.0;
                    double usableMwh = Math.Max(0.0, tel.RemainingMwh - reserveMwh);
                    est.UsableMinutes = ClampInt((int)Math.Round((usableMwh / avgMw) * 60.0), 0, 2880);

                    string prefix = (sampleCount < 3) ? "~" : "";
                    est.Label = prefix + FormatDuration(est.EstimatedMinutes);
                    est.ShortLabel = FormatDurationShort(est.EstimatedMinutes);
                    DateTime endLocal = localNow.AddMinutes(est.EstimatedMinutes);
                    est.EndTimeText = (est.EstimatedMinutes >= 1440)
                        ? ("hasta ~+1d " + endLocal.ToString("HH:mm"))
                        : ("hasta ~" + endLocal.ToString("HH:mm"));
                }
                else if (est.WindowsEstimatedMinutes > 0)
                {
                    est.EstimatedMinutes = est.WindowsEstimatedMinutes;
                    est.UsableMinutes = est.WindowsEstimatedMinutes;
                    est.Label = "~" + FormatDuration(est.EstimatedMinutes) + " (Win)";
                    est.ShortLabel = "~" + FormatDurationShort(est.EstimatedMinutes);
                    est.EndTimeText = "estabilizando...";
                }
                else
                {
                    est.State = "Estimating";
                    est.Label = "Calculando...";
                    est.ShortLabel = "...";
                    est.EndTimeText = "";
                }
            }
            else if (phase == "Charging")
            {
                est.State = "Charging";
                est.InstantPowerW = tel.ChargeRateMw > 0 ? Math.Round(tel.ChargeRateMw / 1000.0, 2) : 0.0;
                est.AvgPowerW = avgMw > 0 ? Math.Round(avgMw / 1000.0, 2) : est.InstantPowerW;

                int targetPct = (cfg != null && cfg.LimitEnabled && !cfg.OneTimeFullCharge && cfg.MaxLimit < 100)
                    ? cfg.MaxLimit
                    : 100;
                est.TargetPercent = targetPct;

                double targetMwh = tel.FullChargedMwh > 0 ? (tel.FullChargedMwh * (targetPct / 100.0)) : 0.0;
                if (avgMw >= MinValidRateMw && targetMwh > 0 && targetMwh > tel.RemainingMwh)
                {
                    // Continuous, monotonic CC + CV taper model:
                    // Below 80% SOC: linear CC (1.0x). Above 80% SOC: mild CV taper that smoothly
                    // decays toward 1.0x as SOC approaches target (where measured avgMw has already tapered).
                    double cvStartMwh = tel.FullChargedMwh * 0.80;
                    double effectiveDeltaMwh;
                    if (targetMwh <= cvStartMwh)
                    {
                        effectiveDeltaMwh = targetMwh - tel.RemainingMwh;
                    }
                    else
                    {
                        double ccMwh = Math.Max(0.0, cvStartMwh - tel.RemainingMwh);
                        double cvActualStart = Math.Max((double)tel.RemainingMwh, cvStartMwh);
                        double cvMwh = Math.Max(0.0, targetMwh - cvActualStart);
                        double cvSpan = Math.Max(1.0, targetMwh - cvStartMwh);
                        double cvRemainingFrac = cvMwh / cvSpan;
                        effectiveDeltaMwh = ccMwh + cvMwh * (1.0 + 0.25 * cvRemainingFrac);
                    }
                    double exactMin = (effectiveDeltaMwh / avgMw) * 60.0;
                    est.EstimatedMinutes = ClampInt((int)Math.Round(exactMin), 1, 1440);
                    est.UsableMinutes = est.EstimatedMinutes;
                    est.Label = string.Format("{0} ({1}%)", FormatDuration(est.EstimatedMinutes), targetPct);
                    est.ShortLabel = FormatDurationShort(est.EstimatedMinutes) + "->" + targetPct + "%";
                    est.EndTimeText = "listo ~" + localNow.AddMinutes(est.EstimatedMinutes).ToString("HH:mm");
                }
                else if (targetMwh > 0 && tel.RemainingMwh >= targetMwh)
                {
                    est.EstimatedMinutes = 0;
                    est.UsableMinutes = 0;
                    est.Label = string.Format("Límite {0}% OK", targetPct);
                    est.ShortLabel = targetPct + "% OK";
                    est.EndTimeText = "";
                }
                else
                {
                    est.Label = "Cargando...";
                    est.ShortLabel = "Carg.";
                    est.EndTimeText = "";
                }
            }
            else
            {
                est.InstantPowerW = 0.0;
                est.AvgPowerW = 0.0;
                if (string.Equals(ecMode, "Inhibit", StringComparison.OrdinalIgnoreCase))
                {
                    est.State = "Passthrough";
                    est.Label = "Passthrough AC";
                    est.ShortLabel = "Passthru";
                }
                else if (tel.BatteryPercent >= 99)
                {
                    est.State = "Full";
                    est.Label = "Carga completa";
                    est.ShortLabel = "100% AC";
                }
                else
                {
                    est.State = "Idle";
                    est.Label = "Conectado (AC)";
                    est.ShortLabel = "AC";
                }
            }

            return est;
        }

        private static double ComputeWeightedTrimmedAvg(List<PowerSample> samples, DateTime utcNow)
        {
            int n = samples.Count;
            if (n == 0) return 0.0;
            if (n == 1) return samples[0].RateMw;

            int firstRate = samples[0].RateMw;
            bool allSame = true;
            for (int i = 1; i < n; i++)
            {
                if (samples[i].RateMw != firstRate)
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame) return firstRate;

            bool[] excluded = new bool[n];
            if (n >= 5)
            {
                int[] order = new int[n];
                for (int i = 0; i < n; i++) order[i] = i;
                Array.Sort(order, delegate(int a, int b)
                {
                    return samples[a].RateMw.CompareTo(samples[b].RateMw);
                });

                // Trim 10% from each end (at least 1 each when n >= 5, leaving >= 3 samples)
                int trimCount = Math.Max(1, n / 10);
                int maxTrim = (n - 3) / 2;
                if (trimCount > maxTrim) trimCount = maxTrim;

                for (int t = 0; t < trimCount; t++)
                {
                    excluded[order[t]] = true;
                    excluded[order[n - 1 - t]] = true;
                }
            }

            double weightedSum = 0.0;
            double weightTotal = 0.0;
            for (int i = 0; i < n; i++)
            {
                if (excluded[i]) continue;
                double ageSec = Math.Max(0.0, (utcNow - samples[i].TimestampUtc).TotalSeconds);
                double w = Math.Exp(-ageSec / DecayTauSeconds);
                weightedSum += samples[i].RateMw * w;
                weightTotal += w;
            }

            return weightTotal > 0.0 ? (weightedSum / weightTotal) : 0.0;
        }

        public static string FormatDuration(int totalMinutes)
        {
            return RuntimeEstimate.FormatDuration(totalMinutes);
        }

        public static string FormatDurationShort(int totalMinutes)
        {
            return RuntimeEstimate.FormatDurationShort(totalMinutes);
        }

        private static int ClampInt(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}
