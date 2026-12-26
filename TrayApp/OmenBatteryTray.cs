using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using OmenBatteryManager.Shared;

namespace OmenBatteryManager.TrayApp
{
    public class TrayAppContext : ApplicationContext
    {
        private NotifyIcon _notifyIcon;
        private ContextMenuStrip _contextMenu;
        private FlyoutForm _flyout;
        private System.Windows.Forms.Timer _pollTimer;
        private IntPtr _currentIconHandle = IntPtr.Zero;
        private Icon _currentIcon = null;
        private StatusResponse _lastStatus = null;
        private volatile bool _pollInFlight = false;
        private bool _pendingRefresh = false;
        private long _requestSeq = 0;
        private long _lastAppliedSeq = 0;
        private long _latestMutationSeq = 0;
        private string _lastIconKey = "";
        private string _lastTooltip = "";

        private bool? _lastAcState = null;
        private DateTime _lastAlertCheckUtc = DateTime.MinValue;
        private DateTime _gpuAwakeSinceUtc = DateTime.MinValue;
        private DateTime _highDrainSinceUtc = DateTime.MinValue;
        private DateTime _lastAlertUtc = DateTime.MinValue;
        private int _lastAlertTargetTab = 2;

        private ToolStripMenuItem _miStatus;
        private ToolStripMenuItem _miRuntimeStatus;
        private ToolStripMenuItem _miGpuStatus;
        private ToolStripMenuItem _miToggleBoostDc;
        private ToolStripMenuItem _miToggleLimit;
        private ToolStripMenuItem _miOneTimeFull;
        private ToolStripMenuItem[] _miPresets;
        private readonly int[] Presets = new int[] { 60, 75, 80, 90, 100 };

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public TrayAppContext()
        {
            BuildContextMenu();

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Text = "OMEN Battery Manager - Conectando...";
            _notifyIcon.ContextMenuStrip = _contextMenu;
            _notifyIcon.Visible = true;
            _notifyIcon.MouseClick += OnTrayMouseClick;
            _notifyIcon.BalloonTipClicked += delegate(object s, EventArgs e)
            {
                ShowFlyout(_lastAlertTargetTab);
            };

            _flyout = new FlyoutForm(this);
            _flyout.VisibleChanged += delegate(object s, EventArgs e)
            {
                SetFastPolling(_flyout.Visible);
            };

            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;

            UpdateTrayIcon(null);

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 10000;
            _pollTimer.Tick += delegate(object s, EventArgs e) { RefreshAsync(); };
            _pollTimer.Start();

            RefreshAsync();
        }

        private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend || e.Mode == PowerModes.Resume)
            {
                _gpuAwakeSinceUtc = DateTime.MinValue;
                _highDrainSinceUtc = DateTime.MinValue;
                _lastAlertCheckUtc = DateTime.MinValue;
            }
            if (e.Mode == PowerModes.StatusChange || e.Mode == PowerModes.Resume)
            {
                try
                {
                    if (_flyout != null && !_flyout.IsDisposed && _flyout.IsHandleCreated)
                    {
                        _flyout.BeginInvoke((MethodInvoker)delegate { RefreshAsync(true); });
                    }
                }
                catch { }
            }
        }

        public void SetFastPolling(bool fast)
        {
            if (_pollTimer == null) return;
            int target = fast ? 1000 : 10000;
            if (_pollTimer.Interval != target)
            {
                _pollTimer.Interval = target;
            }
            if (fast)
            {
                RefreshAsync();
            }
        }

        private void BuildContextMenu()
        {
            _contextMenu = new ContextMenuStrip();
            _miStatus = new ToolStripMenuItem("Conectando al servicio...");
            _miStatus.Enabled = false;
            _contextMenu.Items.Add(_miStatus);

            _miRuntimeStatus = new ToolStripMenuItem("Autonomía: calculando...");
            _miRuntimeStatus.Enabled = false;
            _contextMenu.Items.Add(_miRuntimeStatus);

            _miGpuStatus = new ToolStripMenuItem("dGPU NVIDIA: leyendo...");
            _miGpuStatus.Enabled = false;
            _contextMenu.Items.Add(_miGpuStatus);
            _contextMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem miOpen = new ToolStripMenuItem("Abrir panel (Batería)");
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miOpen.Click += delegate(object s, EventArgs e) { ShowFlyout(0); };
            _contextMenu.Items.Add(miOpen);

            ToolStripMenuItem miOpenPower = new ToolStripMenuItem("Abrir pestaña Ahorro");
            miOpenPower.Click += delegate(object s, EventArgs e) { ShowFlyout(1); };
            _contextMenu.Items.Add(miOpenPower);

            ToolStripMenuItem miOpenGpu = new ToolStripMenuItem("Abrir pestaña GPU NVIDIA");
            miOpenGpu.Click += delegate(object s, EventArgs e) { ShowFlyout(2); };
            _contextMenu.Items.Add(miOpenGpu);

            _contextMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem miEcoMax = new ToolStripMenuItem("Activar perfil Eco Máximo");
            miEcoMax.Click += delegate(object s, EventArgs e)
            {
                IpcRequest req = new IpcRequest();
                req.Action = "apply_power_preset";
                req.PowerPreset = "eco";
                SendRequestAsync(req);
            };
            _contextMenu.Items.Add(miEcoMax);

            _miToggleBoostDc = new ToolStripMenuItem("Desactivar Turbo Boost en batería");
            _miToggleBoostDc.Click += delegate(object s, EventArgs e)
            {
                bool isOff = (_lastStatus != null && _lastStatus.PowerSaver != null && _lastStatus.PowerSaver.CpuBoostDcMode == 0);
                IpcRequest req = new IpcRequest();
                req.Action = "set_power_saver";
                req.CpuBoostDcMode = isOff ? 3 : 0;
                SendRequestAsync(req);
            };
            _contextMenu.Items.Add(_miToggleBoostDc);

            ToolStripMenuItem miBounceGpu = new ToolStripMenuItem("Dormir dGPU NVIDIA (Bounce)");
            miBounceGpu.Click += delegate(object s, EventArgs e)
            {
                IpcRequest req = new IpcRequest();
                req.Action = "gpu_sleep_bounce";
                SendRequestAsync(req);
            };
            _contextMenu.Items.Add(miBounceGpu);

            _contextMenu.Items.Add(new ToolStripSeparator());

            _miToggleLimit = new ToolStripMenuItem("Activar límite de carga");
            _miToggleLimit.CheckOnClick = false;
            _miToggleLimit.Click += delegate(object s, EventArgs e)
            {
                bool cur = (_lastStatus != null && _lastStatus.Config != null) ? _lastStatus.Config.LimitEnabled : true;
                IpcRequest req = new IpcRequest();
                req.Action = "set_config";
                req.LimitEnabled = !cur;
                req.OneTimeFullCharge = false;
                SendRequestAsync(req);
            };
            _contextMenu.Items.Add(_miToggleLimit);

            _miOneTimeFull = new ToolStripMenuItem("Cargar al 100% (1 vez)");
            _miOneTimeFull.Click += delegate(object s, EventArgs e)
            {
                bool cur = (_lastStatus != null && _lastStatus.Config != null) ? _lastStatus.Config.OneTimeFullCharge : false;
                IpcRequest req = new IpcRequest();
                req.Action = "set_config";
                req.OneTimeFullCharge = !cur;
                SendRequestAsync(req);
            };
            _contextMenu.Items.Add(_miOneTimeFull);

            _contextMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem miLimitsHeader = new ToolStripMenuItem("Límite máximo");
            miLimitsHeader.Enabled = false;
            _contextMenu.Items.Add(miLimitsHeader);

            _miPresets = new ToolStripMenuItem[Presets.Length];
            for (int i = 0; i < Presets.Length; i++)
            {
                int pct = Presets[i];
                ToolStripMenuItem item = new ToolStripMenuItem(pct.ToString() + "%");
                item.Click += delegate(object s, EventArgs e)
                {
                    IpcRequest req = new IpcRequest();
                    req.Action = "set_config";
                    req.LimitEnabled = (pct < 100);
                    req.MaxLimit = pct;
                    req.OneTimeFullCharge = false;
                    SendRequestAsync(req);
                };
                _miPresets[i] = item;
                _contextMenu.Items.Add(item);
            }

            _contextMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem miExit = new ToolStripMenuItem("Salir");
            miExit.Click += delegate(object s, EventArgs e) { ExitApp(); };
            _contextMenu.Items.Add(miExit);
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_flyout.Visible)
                {
                    _flyout.Hide();
                }
                else
                {
                    ShowFlyout(_flyout.ActiveTab);
                }
            }
        }

        public void ShowFlyout(int tabIndex)
        {
            _flyout.SelectTab(tabIndex);
            RefreshAsync();
            _flyout.ShowNearTray();
        }

        public void RefreshAsync()
        {
            RefreshAsync(false);
        }

        public void RefreshAsync(bool queueIfBusy)
        {
            if (_pollInFlight)
            {
                if (queueIfBusy) _pendingRefresh = true;
                return;
            }
            IpcRequest req = new IpcRequest();
            req.Action = "get_status";
            req.IncludeGpuProcesses = (_flyout != null && _flyout.Visible && _flyout.ActiveTab == 2);
            SendRequestAsync(req);
        }

        public static bool ShouldDropStalePoll(bool isGetStatus, long seq, long lastAppliedSeq, long latestMutationSeq)
        {
            return isGetStatus && (seq < lastAppliedSeq || seq < latestMutationSeq);
        }

        public void SendRequestAsync(IpcRequest req)
        {
            bool isGetStatus = (req != null && string.Equals(req.Action, "get_status", StringComparison.OrdinalIgnoreCase));
            if (isGetStatus) _pollInFlight = true;
            long seq = Interlocked.Increment(ref _requestSeq);
            if (!isGetStatus)
            {
                Interlocked.Exchange(ref _latestMutationSeq, seq);
            }

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                StatusResponse resp = SendPipeRequest(req);
                EnsureUserSessionOverlayFallback(req, resp);
                if (_flyout != null && !_flyout.IsDisposed)
                {
                    try
                    {
                        if (_flyout.IsHandleCreated)
                        {
                            _flyout.BeginInvoke((MethodInvoker)delegate
                            {
                                ApplyStatus(resp, isGetStatus, seq);
                            });
                        }
                        else
                        {
                            ApplyStatusDeferred(resp, isGetStatus, seq);
                        }
                    }
                    catch
                    {
                        if (isGetStatus) _pollInFlight = false;
                    }
                }
                else
                {
                    if (isGetStatus) _pollInFlight = false;
                }
            });
        }

        private void EnsureUserSessionOverlayFallback(IpcRequest req, StatusResponse resp)
        {
            if (req == null || resp == null) return;
            string desiredOverlay = "";
            string action = (req.Action ?? "").Trim().ToLowerInvariant();
            if (action == "apply_power_preset")
            {
                desiredOverlay = PowerSaverController.GetPresetOverlay(req.PowerPreset);
            }
            else if (action == "set_power_saver" && !string.IsNullOrEmpty(req.PowerOverlay))
            {
                desiredOverlay = AppConfig.NormalizeOverlayName(req.PowerOverlay, "");
            }
            else if (action == "set_config" && resp.Config != null && resp.Config.AutoPowerProfileEnabled)
            {
                desiredOverlay = resp.AcOnline ? resp.Config.AcPowerOverlay : resp.Config.DcPowerOverlay;
            }

            if (string.IsNullOrEmpty(desiredOverlay)) return;

            string currentOverlay = (resp.PowerSaver != null) ? resp.PowerSaver.ActiveOverlay : "";
            if (!string.Equals(currentOverlay, desiredOverlay, StringComparison.OrdinalIgnoreCase))
            {
                string ovErr;
                if (PowerSaverController.SetPowerOverlay(desiredOverlay, out ovErr))
                {
                    if (resp.PowerSaver != null) resp.PowerSaver.ActiveOverlay = desiredOverlay;
                    if (!resp.Ok && !string.IsNullOrEmpty(resp.Error) &&
                        resp.Error.IndexOf("PowerSetActiveOverlayScheme", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        resp.Ok = true;
                        resp.Error = "";
                    }
                }
            }
        }

        private void ApplyStatusDeferred(StatusResponse resp, bool isGetStatus, long seq)
        {
            try
            {
                if (_notifyIcon != null && _contextMenu != null && _contextMenu.IsHandleCreated)
                {
                    _contextMenu.BeginInvoke((MethodInvoker)delegate { ApplyStatus(resp, isGetStatus, seq); });
                }
                else
                {
                    if (isGetStatus) _pollInFlight = false;
                }
            }
            catch
            {
                if (isGetStatus) _pollInFlight = false;
            }
        }

        private StatusResponse SendPipeRequest(IpcRequest req)
        {
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", Constants.PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(1500);
                    using (StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true))
                    using (StreamReader reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                    {
                        writer.WriteLine(JsonHelper.Serialize(req));
                        writer.Flush();
                        string line = reader.ReadLine();
                        if (!string.IsNullOrEmpty(line))
                        {
                            return JsonHelper.Deserialize<StatusResponse>(line);
                        }
                    }
                }
                StatusResponse empty = new StatusResponse();
                empty.Ok = false;
                empty.Error = "Respuesta vacía del servicio.";
                return empty;
            }
            catch (Exception ex)
            {
                StatusResponse err = new StatusResponse();
                err.Ok = false;
                err.Error = "Servicio no disponible: " + ex.Message;
                return err;
            }
        }

        public string ApplyDisplayAutomation(bool acOnline, AppConfig cfg)
        {
            if (cfg == null) return "";
            List<string> notes = new List<string>();
            string err;

            if (cfg.AutoRefreshRateEnabled)
            {
                int targetHz = acOnline ? cfg.AcRefreshRateHz : cfg.DcRefreshRateHz;
                int appliedHz;
                if (DisplayPowerHelper.SetRefreshRate(targetHz, true, out appliedHz, out err))
                {
                    notes.Add(appliedHz == targetHz
                        ? (appliedHz + " Hz")
                        : string.Format("{0} Hz (ajustado desde {1})", appliedHz, targetHz));
                }
                else if (!string.IsNullOrEmpty(err))
                {
                    notes.Add("Hz err: " + err);
                }
            }

            if (cfg.AutoBrightnessEnabled)
            {
                int targetBr = acOnline ? cfg.AcBrightnessPercent : cfg.DcBrightnessPercent;
                if (DisplayPowerHelper.SetBrightness(targetBr, out err))
                {
                    notes.Add("Brillo " + targetBr + "%");
                }
                else if (!string.IsNullOrEmpty(err))
                {
                    notes.Add("Brillo err: " + err);
                }
            }

            return notes.Count > 0 ? ("Pantalla (" + (acOnline ? "AC" : "Bat") + "): " + string.Join(", ", notes.ToArray())) : "";
        }

        private void CheckPowerTransitionsAndAlerts(StatusResponse resp)
        {
            if (resp == null || resp.Config == null) return;

            bool acChanged = (_lastAcState.HasValue && _lastAcState.Value != resp.AcOnline);
            _lastAcState = resp.AcOnline;

            if (acChanged)
            {
                _gpuAwakeSinceUtc = DateTime.MinValue;
                _highDrainSinceUtc = DateTime.MinValue;
                _lastAlertUtc = DateTime.MinValue;

                if (resp.Config.AutoPowerProfileEnabled)
                {
                    string desiredOverlay = resp.AcOnline ? resp.Config.AcPowerOverlay : resp.Config.DcPowerOverlay;
                    string curOverlay = (resp.PowerSaver != null) ? resp.PowerSaver.ActiveOverlay : "";
                    if (!string.Equals(curOverlay, desiredOverlay, StringComparison.OrdinalIgnoreCase))
                    {
                        string ovErr;
                        if (PowerSaverController.SetPowerOverlay(desiredOverlay, out ovErr) && resp.PowerSaver != null)
                        {
                            resp.PowerSaver.ActiveOverlay = desiredOverlay;
                        }
                    }
                }

                string dispMsg = ApplyDisplayAutomation(resp.AcOnline, resp.Config);
                if (!string.IsNullOrEmpty(dispMsg) && _flyout != null && !_flyout.IsDisposed)
                {
                    _flyout.SetLocalActionNote(dispMsg, dispMsg.IndexOf("err:", StringComparison.OrdinalIgnoreCase) >= 0);
                    _flyout.RefreshDisplayInfo();
                }
            }

            if (resp.AcOnline || !resp.Config.AlertOnHighDrainBattery)
            {
                _gpuAwakeSinceUtc = DateTime.MinValue;
                _highDrainSinceUtc = DateTime.MinValue;
                _lastAlertCheckUtc = DateTime.UtcNow;
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (_lastAlertCheckUtc != DateTime.MinValue &&
                ((now - _lastAlertCheckUtc).TotalSeconds > 60.0 || now < _lastAlertCheckUtc))
            {
                // System likely resumed from sleep/hibernate: reset alert timers to prevent false positives
                _gpuAwakeSinceUtc = DateTime.MinValue;
                _highDrainSinceUtc = DateTime.MinValue;
            }
            _lastAlertCheckUtc = now;
            bool cooldownOk = (_lastAlertUtc == DateTime.MinValue) || ((now - _lastAlertUtc).TotalMinutes >= 10.0);

            bool gpuAwake = resp.Gpu != null &&
                            (resp.Gpu.StateCode == "D0" ||
                             (resp.Gpu.StateCode == "DisabledPnp" && resp.Gpu.Gpp9PowerState == 1));
            if (gpuAwake)
            {
                if (_gpuAwakeSinceUtc == DateTime.MinValue) _gpuAwakeSinceUtc = now;
                else if (cooldownOk && (now - _gpuAwakeSinceUtc).TotalSeconds >= 45.0)
                {
                    double w = (resp.Runtime != null && resp.Runtime.AvgPowerW > 0)
                        ? resp.Runtime.AvgPowerW
                        : (resp.DischargeRateMw / 1000.0);
                    _lastAlertUtc = now;
                    _lastAlertTargetTab = 2;
                    _notifyIcon.ShowBalloonTip(
                        6000,
                        "dGPU NVIDIA activa en batería",
                        string.Format("La GPU dedicada lleva más de 45s despierta ({0:0.0} W). Pulsa para ver procesos o dormirla (Bounce).", w),
                        ToolTipIcon.Warning);
                    return;
                }
            }
            else
            {
                _gpuAwakeSinceUtc = DateTime.MinValue;
            }

            double drainW = (resp.Runtime != null && resp.Runtime.AvgPowerW > 0)
                ? resp.Runtime.AvgPowerW
                : (resp.DischargeRateMw / 1000.0);
            if (drainW >= resp.Config.HighDrainThresholdW)
            {
                if (_highDrainSinceUtc == DateTime.MinValue) _highDrainSinceUtc = now;
                else if (cooldownOk && (now - _highDrainSinceUtc).TotalSeconds >= 60.0)
                {
                    string rtLabel = (resp.Runtime != null && !string.IsNullOrEmpty(resp.Runtime.Label)) ? resp.Runtime.Label : "--";
                    _lastAlertUtc = now;
                    _lastAlertTargetTab = 1;
                    _notifyIcon.ShowBalloonTip(
                        6000,
                        "Consumo alto en batería",
                        string.Format("Consumo medio: {0:0.0} W (autonomía {1}). Pulsa para activar ahorro o quitar Turbo Boost.", drainW, rtLabel),
                        ToolTipIcon.Warning);
                }
            }
            else
            {
                _highDrainSinceUtc = DateTime.MinValue;
            }
        }

        private void ApplyStatus(StatusResponse resp, bool isGetStatus, long seq)
        {
            if (isGetStatus) _pollInFlight = false;

            // Drop stale background get_status responses that started before a newer action or completed after one
            long latestMut = Interlocked.Read(ref _latestMutationSeq);
            if (ShouldDropStalePoll(isGetStatus, seq, _lastAppliedSeq, latestMut))
            {
                if (_pendingRefresh)
                {
                    _pendingRefresh = false;
                    RefreshAsync(false);
                }
                return;
            }
            if (seq > _lastAppliedSeq) _lastAppliedSeq = seq;

            if (resp != null && resp.Config != null)
            {
                _lastStatus = resp;
            }
            else if (_lastStatus == null)
            {
                _lastStatus = resp;
            }
            else if (resp != null && !resp.Ok)
            {
                _lastStatus.Ok = false;
                _lastStatus.Error = resp.Error;
            }

            CheckPowerTransitionsAndAlerts(resp);
            UpdateTrayIcon(resp);
            UpdateContextMenu(resp);
            if (_flyout != null && !_flyout.IsDisposed)
            {
                _flyout.UpdateData(resp);
            }

            if (isGetStatus && _pendingRefresh)
            {
                _pendingRefresh = false;
                RefreshAsync(false);
            }
        }

        private void UpdateContextMenu(StatusResponse resp)
        {
            if (resp == null || resp.Config == null)
            {
                _miStatus.Text = "Servicio offline";
                _miRuntimeStatus.Text = "Autonomía: --";
                _miGpuStatus.Text = "dGPU NVIDIA: --";
                return;
            }
            string modeLabel = (resp.AcOnline && resp.EcMode == "Inhibit") ? "Límite activo" : (resp.Charging ? "Cargando" : (resp.AcOnline ? "AC normal" : "En batería"));
            _miStatus.Text = string.Format("Batería: {0}% | {1}", resp.BatteryPercent, modeLabel);

            if (resp.Runtime != null)
            {
                string rtLine = "Autonomía: " + resp.Runtime.Label;
                if (resp.Runtime.AvgPowerW > 0)
                {
                    rtLine += string.Format(" ({0:0.0} W)", resp.Runtime.AvgPowerW);
                }
                if (!string.IsNullOrEmpty(resp.Runtime.EndTimeText))
                {
                    rtLine += " · " + resp.Runtime.EndTimeText;
                }
                _miRuntimeStatus.Text = rtLine;
            }
            else
            {
                _miRuntimeStatus.Text = "Autonomía: --";
            }

            _miGpuStatus.Text = resp.Gpu != null
                ? ("GPU: " + resp.Gpu.StateLabel)
                : "dGPU NVIDIA: --";

            if (resp.PowerSaver != null)
            {
                bool boostOff = (resp.PowerSaver.CpuBoostDcMode == 0);
                _miToggleBoostDc.Checked = boostOff;
                _miToggleBoostDc.Text = boostOff
                    ? "Turbo Boost en batería: Desactivado"
                    : "Desactivar Turbo Boost en batería";
            }

            _miToggleLimit.Checked = resp.Config.LimitEnabled;
            _miOneTimeFull.Checked = resp.Config.OneTimeFullCharge;
            _miOneTimeFull.Text = resp.Config.OneTimeFullCharge
                ? string.Format("Volver al límite ({0}%)", resp.Config.MaxLimit)
                : "Cargar al 100% (1 vez)";

            for (int i = 0; i < Presets.Length; i++)
            {
                bool active = (resp.Config.LimitEnabled && resp.Config.MaxLimit == Presets[i]) ||
                              (!resp.Config.LimitEnabled && Presets[i] == 100);
                _miPresets[i].Checked = active;
            }
        }

        private void UpdateTrayIcon(StatusResponse resp)
        {
            Color bg = Color.FromArgb(200, 50, 50); // Offline red
            string text = "!";
            string tooltip = "OMEN Battery Manager - Servicio offline";

            if (resp != null && resp.Config != null)
            {
                text = resp.BatteryPercent >= 100 ? "F" : resp.BatteryPercent.ToString();
                string gpuShort = (resp.Gpu != null && !string.IsNullOrEmpty(resp.Gpu.StateCode)) ? resp.Gpu.StateCode : "?";
                string rtShort = (resp.Runtime != null && !string.IsNullOrEmpty(resp.Runtime.ShortLabel)) ? resp.Runtime.ShortLabel : "";

                if (resp.AcOnline && resp.EcMode == "Inhibit")
                {
                    bg = Color.FromArgb(0, 175, 200);
                    tooltip = string.Format("OMEN: {0}% (Límite {1}%) | GPU: {2}", resp.BatteryPercent, resp.Config.MaxLimit, gpuShort);
                }
                else if (resp.Charging)
                {
                    bg = Color.FromArgb(40, 185, 95);
                    string chgInfo = !string.IsNullOrEmpty(rtShort) ? rtShort : "Cargando";
                    tooltip = string.Format("OMEN: {0}% ({1}) | GPU: {2}", resp.BatteryPercent, chgInfo, gpuShort);
                }
                else if (!resp.AcOnline)
                {
                    bg = Color.FromArgb(225, 145, 30);
                    double avgW = (resp.Runtime != null && resp.Runtime.AvgPowerW > 0) ? resp.Runtime.AvgPowerW : (resp.DischargeRateMw / 1000.0);
                    tooltip = string.Format("OMEN: {0}% · {1} (-{2:0.0}W) | GPU: {3}",
                        resp.BatteryPercent, string.IsNullOrEmpty(rtShort) ? "Bat" : rtShort, avgW, gpuShort);
                }
                else if (resp.Config.OneTimeFullCharge || !resp.Config.LimitEnabled || resp.Config.MaxLimit >= 100)
                {
                    bg = Color.FromArgb(75, 125, 230);
                    tooltip = string.Format("OMEN: {0}% (Modo 100%) | GPU: {1}", resp.BatteryPercent, gpuShort);
                }
                else
                {
                    bg = Color.FromArgb(40, 185, 95);
                    tooltip = string.Format("OMEN: {0}% (Límite {1}%) | GPU: {2}", resp.BatteryPercent, resp.Config.MaxLimit, gpuShort);
                }
            }

            if (tooltip.Length > 63) tooltip = tooltip.Substring(0, 63);
            if (!string.Equals(tooltip, _lastTooltip, StringComparison.Ordinal))
            {
                _lastTooltip = tooltip;
                _notifyIcon.Text = tooltip;
            }

            string iconKey = text + "|" + bg.ToArgb().ToString();
            if (string.Equals(iconKey, _lastIconKey, StringComparison.Ordinal) && _currentIcon != null)
            {
                return;
            }
            _lastIconKey = iconKey;

            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Transparent);

                using (Brush b = new SolidBrush(bg))
                {
                    g.FillEllipse(b, 1, 1, 30, 30);
                }
                using (Pen p = new Pen(Color.FromArgb(220, 255, 255, 255), 1.5f))
                {
                    g.DrawEllipse(p, 1.5f, 1.5f, 29, 29);
                }
                float fontSize = text.Length >= 2 ? 12.0f : 14.0f;
                using (Font f = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(text, f, Brushes.White, new RectangleF(0, 1, 32, 31), sf);
                }

                IntPtr newHandle = bmp.GetHicon();
                Icon newIcon = Icon.FromHandle(newHandle);
                _notifyIcon.Icon = newIcon;

                if (_currentIcon != null)
                {
                    _currentIcon.Dispose();
                    _currentIcon = null;
                }
                if (_currentIconHandle != IntPtr.Zero)
                {
                    DestroyIcon(_currentIconHandle);
                }
                _currentIconHandle = newHandle;
                _currentIcon = newIcon;
            }
        }

        public void ExitApp()
        {
            try { SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged; } catch { }
            if (_pollTimer != null)
            {
                _pollTimer.Stop();
                _pollTimer.Dispose();
                _pollTimer = null;
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
            }
            if (_currentIcon != null)
            {
                _currentIcon.Dispose();
                _currentIcon = null;
            }
            if (_currentIconHandle != IntPtr.Zero)
            {
                DestroyIcon(_currentIconHandle);
                _currentIconHandle = IntPtr.Zero;
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
            if (_contextMenu != null)
            {
                _contextMenu.Dispose();
                _contextMenu = null;
            }
            if (_flyout != null && !_flyout.IsDisposed)
            {
                _flyout.AllowClose();
                _flyout.Close();
                _flyout.Dispose();
            }
            Application.Exit();
        }
    }

    public class FlyoutForm : Form
    {
        private readonly TrayAppContext _ctx;
        private bool _updatingUi = false;
        private bool _allowClose = false;
        private bool _suppressDeactivateHide = false;
        private StatusResponse _currentStatus = null;
        private int _activeTab = 0;
        private DateTime _localActionUntilUtc = DateTime.MinValue;

        private readonly Color BgColor = Color.FromArgb(24, 26, 32);
        private readonly Color CardColor = Color.FromArgb(34, 37, 46);
        private readonly Color BorderColor = Color.FromArgb(55, 60, 74);
        private readonly Color TextColor = Color.FromArgb(238, 240, 245);
        private readonly Color MutedColor = Color.FromArgb(158, 166, 184);
        private readonly Color AccentColor = Color.FromArgb(0, 180, 210);
        private readonly Color GreenColor = Color.FromArgb(46, 196, 110);
        private readonly Color AmberColor = Color.FromArgb(235, 165, 50);
        private readonly Color RedColor = Color.FromArgb(220, 75, 75);

        private Button _btnTabBattery;
        private Button _btnTabPower;
        private Button _btnTabGpu;
        private Panel _panelBattery;
        private Panel _panelPower;
        private Panel _panelGpu;

        private Label _lblStatusPill;
        private Label _lblLastAction;

        // Battery tab controls
        private Label _lblPercentBig;
        private Label _lblRuntimeBig;
        private Label _lblRuntimeSub;
        private Label _lblTelemetry;
        private CheckBox _chkLimitEnabled;
        private TrackBar _trackLimit;
        private Label _lblLimitValue;
        private Label _lblHysteresis;
        private Button[] _btnPresets;
        private Button _btnOneTimeFull;
        private Label _lblAdaptiveInfo;
        private Label _lblAdaptiveNote;
        private Button _btnToggleAdaptive;
        private Label _lblBhmInfo;
        private Button _btnToggleBhm;
        private readonly int[] Presets = new int[] { 60, 75, 80, 90, 100 };

        // Power Saver tab controls
        private Button _btnPresetEco;
        private Button _btnPresetBal;
        private Button _btnPresetPerf;
        private Button _btnBoostOff;
        private Button _btnBoostEff;
        private Button _btnBoostAgg;
        private ComboBox _cmbMaxCpuDc;
        private Label _lblOverlayLive;
        private Label _lblEnergySaverLive;
        private ComboBox _cmbEnergySaverDc;
        private CheckBox _chkAutoPowerOverlay;
        private ComboBox _cmbOverlayDc;
        private ComboBox _cmbOverlayAc;
        private Label _lblDisplayLive;
        private Button _btnApplyDisplayNow;
        private CheckBox _chkAutoHz;
        private ComboBox _cmbHzDc;
        private ComboBox _cmbHzAc;
        private CheckBox _chkAutoBright;
        private ComboBox _cmbBrightDc;
        private ComboBox _cmbBrightAc;
        private CheckBox _chkHighDrainAlert;
        private ComboBox _cmbDrainThreshold;
        private CheckBox _chkKeepInhibitShutdown;
        private CheckBox _chkFastStartup;

        private readonly int[] MaxCpuOptions = new int[] { 60, 70, 80, 85, 100 };
        private readonly int[] EnergySaverOptions = new int[] { 100, 30, 20, 0 };
        private readonly string[] OverlayOptionKeys = new string[] { "Efficiency", "Balanced", "Performance" };
        private readonly int[] BrightOptions = new int[] { 20, 30, 40, 50, 60, 70, 80, 90, 100 };
        private readonly int[] DrainThresholds = new int[] { 15, 20, 25, 30 };
        private int[] _availableHz = new int[] { 60, 120, 144, 240 };

        // GPU tab controls
        private Label _lblGpuStateBig;
        private Label _lblGpuTrio;
        private Label _lblGpuMonitors;
        private Label _lblGpuProcNote;
        private ListBox _lstGpuProcs;
        private Button _btnGpuBounce;
        private Button _btnGpuKillProcs;
        private Label _lblGpuPrefs;
        private Button _btnFixGpuPrefs;
        private Button _btnGpuPnpToggle;
        private int[] _killablePids = new int[0];

        public int ActiveTab { get { return _activeTab; } }

        public void AllowClose()
        {
            _allowClose = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        public FlyoutForm(TrayAppContext ctx)
        {
            _ctx = ctx;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = BgColor;
            ForeColor = TextColor;
            Font = new Font("Segoe UI", 9.0f, FontStyle.Regular);
            Size = new Size(404, 594);
            KeyPreview = true;
            DoubleBuffered = true;

            BuildUi();
            SelectTab(0);

            Deactivate += delegate(object s, EventArgs e)
            {
                if (!_suppressDeactivateHide) Hide();
            };
            KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) Hide();
            };
            Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(BorderColor, 1))
                {
                    e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
                }
            };

            IntPtr h = this.Handle;
            if (h == IntPtr.Zero) { }
        }

        private DialogResult ShowOwnedMessageBox(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            _suppressDeactivateHide = true;
            try
            {
                return MessageBox.Show(this, text, caption, buttons, icon);
            }
            finally
            {
                _suppressDeactivateHide = false;
            }
        }

        private static void SetComboIndexIfChanged(ComboBox cmb, int idx)
        {
            if (cmb == null || idx < 0 || idx >= cmb.Items.Count) return;
            if (cmb.SelectedIndex != idx)
            {
                cmb.SelectedIndex = idx;
            }
        }

        private Panel CreateCard(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = CardColor;
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(BorderColor, 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private Button CreateDarkButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = BorderColor;
            b.FlatAppearance.BorderSize = 1;
            b.BackColor = Color.FromArgb(44, 48, 60);
            b.ForeColor = TextColor;
            b.Cursor = Cursors.Hand;
            return b;
        }

        private ComboBox CreateDarkCombo(int x, int y, int w)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.FlatStyle = FlatStyle.Flat;
            c.BackColor = Color.FromArgb(44, 48, 60);
            c.ForeColor = TextColor;
            c.Font = new Font("Segoe UI", 8.2f);
            c.Location = new Point(x, y);
            c.Size = new Size(w, 23);
            return c;
        }

        public void SetLocalActionNote(string text, bool isWarning)
        {
            if (_lblLastAction == null) return;
            _localActionUntilUtc = DateTime.UtcNow.AddSeconds(5);
            _lblLastAction.Text = text;
            _lblLastAction.ForeColor = isWarning ? AmberColor : GreenColor;
        }

        private void BuildUi()
        {
            // Header
            Label lblTitle = new Label();
            lblTitle.Text = "OMEN Battery & Power";
            lblTitle.UseMnemonic = false;
            lblTitle.Font = new Font("Segoe UI", 11.2f, FontStyle.Bold);
            lblTitle.ForeColor = TextColor;
            lblTitle.Location = new Point(14, 11);
            lblTitle.AutoSize = true;
            Controls.Add(lblTitle);

            _lblStatusPill = new Label();
            _lblStatusPill.Text = "Conectando...";
            _lblStatusPill.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            _lblStatusPill.ForeColor = Color.White;
            _lblStatusPill.BackColor = Color.FromArgb(90, 95, 110);
            _lblStatusPill.TextAlign = ContentAlignment.MiddleCenter;
            _lblStatusPill.Location = new Point(224, 11);
            _lblStatusPill.Size = new Size(166, 22);
            Controls.Add(_lblStatusPill);

            // 3 Tabs
            _btnTabBattery = CreateDarkButton("Batería", 14, 40, 121, 28);
            _btnTabBattery.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            _btnTabBattery.Click += delegate(object s, EventArgs e)
            {
                SelectTab(0);
                _ctx.RefreshAsync();
            };
            Controls.Add(_btnTabBattery);

            _btnTabPower = CreateDarkButton("Ahorro", 141, 40, 122, 28);
            _btnTabPower.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            _btnTabPower.Click += delegate(object s, EventArgs e)
            {
                SelectTab(1);
                RefreshDisplayInfo();
                _ctx.RefreshAsync();
            };
            Controls.Add(_btnTabPower);

            _btnTabGpu = CreateDarkButton("GPU NVIDIA", 269, 40, 121, 28);
            _btnTabGpu.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            _btnTabGpu.Click += delegate(object s, EventArgs e)
            {
                SelectTab(2);
                RefreshGpuPrefs();
                IpcRequest req = new IpcRequest();
                req.Action = "get_status";
                req.IncludeGpuProcesses = true;
                _ctx.SendRequestAsync(req);
            };
            Controls.Add(_btnTabGpu);

            // Tab 0 Panel: Battery
            _panelBattery = new Panel();
            _panelBattery.Location = new Point(0, 74);
            _panelBattery.Size = new Size(404, 456);
            _panelBattery.BackColor = BgColor;
            BuildBatteryTab(_panelBattery);
            Controls.Add(_panelBattery);

            // Tab 1 Panel: Power Saver
            _panelPower = new Panel();
            _panelPower.Location = new Point(0, 74);
            _panelPower.Size = new Size(404, 456);
            _panelPower.BackColor = BgColor;
            BuildPowerTab(_panelPower);
            Controls.Add(_panelPower);

            // Tab 2 Panel: GPU
            _panelGpu = new Panel();
            _panelGpu.Location = new Point(0, 74);
            _panelGpu.Size = new Size(404, 456);
            _panelGpu.BackColor = BgColor;
            BuildGpuTab(_panelGpu);
            Controls.Add(_panelGpu);

            // Last action line
            _lblLastAction = new Label();
            _lblLastAction.Text = "";
            _lblLastAction.AutoEllipsis = true;
            _lblLastAction.Font = new Font("Segoe UI", 7.6f);
            _lblLastAction.ForeColor = MutedColor;
            _lblLastAction.Location = new Point(14, 534);
            _lblLastAction.Size = new Size(376, 18);
            Controls.Add(_lblLastAction);

            // Footer buttons
            Button btnRefresh = CreateDarkButton("Actualizar", 14, 556, 120, 27);
            btnRefresh.Click += delegate(object s, EventArgs e)
            {
                RefreshDisplayInfo();
                RefreshGpuPrefs();
                IpcRequest req = new IpcRequest();
                req.Action = "recheck";
                req.IncludeGpuProcesses = (_activeTab == 2);
                _ctx.SendRequestAsync(req);
            };
            Controls.Add(btnRefresh);

            Button btnLog = CreateDarkButton("Ver log", 142, 556, 120, 27);
            btnLog.Click += delegate(object s, EventArgs e)
            {
                try
                {
                    if (File.Exists(Constants.LogPath))
                    {
                        Process.Start("notepad.exe", Constants.LogPath);
                    }
                    else
                    {
                        ShowOwnedMessageBox("Aún no existe el archivo de log.", "OMEN Battery Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                }
                catch { }
            };
            Controls.Add(btnLog);

            Button btnExit = CreateDarkButton("Salir", 270, 556, 120, 27);
            btnExit.Click += delegate(object s, EventArgs e) { _ctx.ExitApp(); };
            Controls.Add(btnExit);
        }

        private void BuildBatteryTab(Panel parent)
        {
            Panel cardTel = CreateCard(14, 4, 376, 102);

            _lblPercentBig = new Label();
            _lblPercentBig.Text = "--%";
            _lblPercentBig.Font = new Font("Segoe UI", 22.0f, FontStyle.Bold);
            _lblPercentBig.ForeColor = AccentColor;
            _lblPercentBig.Location = new Point(10, 6);
            _lblPercentBig.Size = new Size(106, 42);
            _lblPercentBig.TextAlign = ContentAlignment.MiddleLeft;
            cardTel.Controls.Add(_lblPercentBig);

            _lblRuntimeBig = new Label();
            _lblRuntimeBig.Text = "Calculando...";
            _lblRuntimeBig.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _lblRuntimeBig.ForeColor = GreenColor;
            _lblRuntimeBig.AutoEllipsis = true;
            _lblRuntimeBig.Location = new Point(12, 50);
            _lblRuntimeBig.Size = new Size(132, 22);
            cardTel.Controls.Add(_lblRuntimeBig);

            _lblRuntimeSub = new Label();
            _lblRuntimeSub.Text = "";
            _lblRuntimeSub.Font = new Font("Segoe UI", 7.6f);
            _lblRuntimeSub.ForeColor = MutedColor;
            _lblRuntimeSub.Location = new Point(12, 74);
            _lblRuntimeSub.Size = new Size(130, 18);
            cardTel.Controls.Add(_lblRuntimeSub);

            _lblTelemetry = new Label();
            _lblTelemetry.Text = "Leyendo sensores de batería...";
            _lblTelemetry.Font = new Font("Segoe UI", 8.1f);
            _lblTelemetry.ForeColor = MutedColor;
            _lblTelemetry.Location = new Point(144, 10);
            _lblTelemetry.Size = new Size(222, 84);
            cardTel.Controls.Add(_lblTelemetry);
            parent.Controls.Add(cardTel);

            Panel cardLimit = CreateCard(14, 114, 376, 168);
            _chkLimitEnabled = new CheckBox();
            _chkLimitEnabled.Text = "Activar límite máximo de carga";
            _chkLimitEnabled.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _chkLimitEnabled.ForeColor = TextColor;
            _chkLimitEnabled.Location = new Point(12, 10);
            _chkLimitEnabled.AutoSize = true;
            _chkLimitEnabled.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                IpcRequest req = new IpcRequest();
                req.Action = "set_config";
                req.LimitEnabled = _chkLimitEnabled.Checked;
                req.OneTimeFullCharge = false;
                _ctx.SendRequestAsync(req);
            };
            cardLimit.Controls.Add(_chkLimitEnabled);

            _lblLimitValue = new Label();
            _lblLimitValue.Text = "80%";
            _lblLimitValue.Font = new Font("Segoe UI", 12.0f, FontStyle.Bold);
            _lblLimitValue.ForeColor = AccentColor;
            _lblLimitValue.Location = new Point(308, 8);
            _lblLimitValue.Size = new Size(54, 24);
            _lblLimitValue.TextAlign = ContentAlignment.MiddleRight;
            cardLimit.Controls.Add(_lblLimitValue);

            _trackLimit = new TrackBar();
            _trackLimit.Minimum = 50;
            _trackLimit.Maximum = 100;
            _trackLimit.Value = 80;
            _trackLimit.TickFrequency = 5;
            _trackLimit.SmallChange = 5;
            _trackLimit.LargeChange = 5;
            _trackLimit.BackColor = CardColor;
            _trackLimit.Location = new Point(8, 36);
            _trackLimit.Size = new Size(360, 36);
            _trackLimit.Scroll += delegate(object s, EventArgs e)
            {
                int hyst = (_currentStatus != null && _currentStatus.Config != null) ? _currentStatus.Config.Hysteresis : 5;
                _lblLimitValue.Text = _trackLimit.Value.ToString() + "%";
                _lblHysteresis.Text = string.Format("Reanuda carga al {0}% (histéresis {1}%)",
                    Math.Max(20, _trackLimit.Value - hyst), hyst);
            };
            _trackLimit.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (_updatingUi) return;
                SendLimit(_trackLimit.Value);
            };
            _trackLimit.KeyUp += delegate(object s, KeyEventArgs e)
            {
                if (_updatingUi) return;
                if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right || e.KeyCode == Keys.Enter)
                {
                    SendLimit(_trackLimit.Value);
                }
            };
            cardLimit.Controls.Add(_trackLimit);

            _btnPresets = new Button[Presets.Length];
            for (int i = 0; i < Presets.Length; i++)
            {
                int pct = Presets[i];
                Button b = CreateDarkButton(pct.ToString() + "%", 12 + (i * 71), 76, 66, 28);
                b.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
                b.Click += delegate(object s, EventArgs e) { SendLimit(pct); };
                _btnPresets[i] = b;
                cardLimit.Controls.Add(b);
            }

            _lblHysteresis = new Label();
            _lblHysteresis.Text = "Reanuda carga al 75% (histéresis 5%)";
            _lblHysteresis.Font = new Font("Segoe UI", 8.0f);
            _lblHysteresis.ForeColor = MutedColor;
            _lblHysteresis.Location = new Point(12, 108);
            _lblHysteresis.Size = new Size(352, 16);
            cardLimit.Controls.Add(_lblHysteresis);

            _btnOneTimeFull = CreateDarkButton("Cargar al 100% ahora (1 vez)", 12, 128, 352, 30);
            _btnOneTimeFull.BackColor = Color.FromArgb(46, 86, 150);
            _btnOneTimeFull.FlatAppearance.BorderColor = Color.FromArgb(72, 122, 200);
            _btnOneTimeFull.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            _btnOneTimeFull.Click += delegate(object s, EventArgs e)
            {
                bool cur = (_currentStatus != null && _currentStatus.Config != null) ? _currentStatus.Config.OneTimeFullCharge : false;
                IpcRequest req = new IpcRequest();
                req.Action = "set_config";
                req.OneTimeFullCharge = !cur;
                _ctx.SendRequestAsync(req);
            };
            cardLimit.Controls.Add(_btnOneTimeFull);
            parent.Controls.Add(cardLimit);

            Panel cardBios = CreateCard(14, 290, 376, 158);
            Label lblBiosTitle = new Label();
            lblBiosTitle.Text = "Ajustes nativos de BIOS (sin reiniciar a F10)";
            lblBiosTitle.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            lblBiosTitle.ForeColor = TextColor;
            lblBiosTitle.Location = new Point(12, 8);
            lblBiosTitle.AutoSize = true;
            cardBios.Controls.Add(lblBiosTitle);

            _lblAdaptiveInfo = new Label();
            _lblAdaptiveInfo.Text = "Adaptive Battery Extender: --";
            _lblAdaptiveInfo.Font = new Font("Segoe UI", 8.25f);
            _lblAdaptiveInfo.ForeColor = TextColor;
            _lblAdaptiveInfo.Location = new Point(12, 32);
            _lblAdaptiveInfo.Size = new Size(250, 30);
            cardBios.Controls.Add(_lblAdaptiveInfo);

            _btnToggleAdaptive = CreateDarkButton("Desactivar", 266, 32, 98, 26);
            _btnToggleAdaptive.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnToggleAdaptive.Click += delegate(object s, EventArgs e)
            {
                if (_currentStatus == null) return;
                string nextVal = string.Equals(_currentStatus.AdaptiveExtenderValue, "Enable", StringComparison.OrdinalIgnoreCase)
                    ? "Disable" : "Enable";
                IpcRequest req = new IpcRequest();
                req.Action = "set_bios_setting";
                req.BiosName = "Adaptive Battery Extender";
                req.BiosValue = nextVal;
                _ctx.SendRequestAsync(req);
            };
            cardBios.Controls.Add(_btnToggleAdaptive);

            _lblAdaptiveNote = new Label();
            _lblAdaptiveNote.Text = "";
            _lblAdaptiveNote.Font = new Font("Segoe UI", 7.6f);
            _lblAdaptiveNote.ForeColor = AmberColor;
            _lblAdaptiveNote.Location = new Point(12, 64);
            _lblAdaptiveNote.Size = new Size(352, 36);
            cardBios.Controls.Add(_lblAdaptiveNote);

            _lblBhmInfo = new Label();
            _lblBhmInfo.Text = "Battery Health Manager: --";
            _lblBhmInfo.Font = new Font("Segoe UI", 8.25f);
            _lblBhmInfo.ForeColor = TextColor;
            _lblBhmInfo.Location = new Point(12, 108);
            _lblBhmInfo.Size = new Size(250, 34);
            cardBios.Controls.Add(_lblBhmInfo);

            _btnToggleBhm = CreateDarkButton("Activar", 266, 110, 98, 26);
            _btnToggleBhm.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnToggleBhm.Click += delegate(object s, EventArgs e)
            {
                if (_currentStatus == null) return;
                bool isOn = _currentStatus.BatteryHealthManagerValue != null &&
                            _currentStatus.BatteryHealthManagerValue.IndexOf("On", StringComparison.OrdinalIgnoreCase) >= 0;
                IpcRequest req = new IpcRequest();
                req.Action = "set_bios_setting";
                req.BiosName = "Battery Health Manager";
                req.BiosValue = isOn ? "Maximize my battery health Off" : "Maximize my battery health On";
                _ctx.SendRequestAsync(req);
            };
            cardBios.Controls.Add(_btnToggleBhm);
            parent.Controls.Add(cardBios);
        }

        private void BuildPowerTab(Panel parent)
        {
            // Quick Presets bar
            _btnPresetEco = CreateDarkButton("Eco Máximo", 14, 4, 121, 30);
            _btnPresetEco.BackColor = Color.FromArgb(28, 105, 76);
            _btnPresetEco.FlatAppearance.BorderColor = GreenColor;
            _btnPresetEco.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            _btnPresetEco.Click += delegate(object s, EventArgs e) { ApplyQuickPreset("eco"); };
            parent.Controls.Add(_btnPresetEco);

            _btnPresetBal = CreateDarkButton("Equilibrado", 141, 4, 122, 30);
            _btnPresetBal.BackColor = Color.FromArgb(35, 86, 122);
            _btnPresetBal.FlatAppearance.BorderColor = AccentColor;
            _btnPresetBal.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            _btnPresetBal.Click += delegate(object s, EventArgs e) { ApplyQuickPreset("balanced"); };
            parent.Controls.Add(_btnPresetBal);

            _btnPresetPerf = CreateDarkButton("Rendimiento", 269, 4, 121, 30);
            _btnPresetPerf.BackColor = Color.FromArgb(118, 72, 32);
            _btnPresetPerf.FlatAppearance.BorderColor = AmberColor;
            _btnPresetPerf.Font = new Font("Segoe UI", 8.6f, FontStyle.Bold);
            _btnPresetPerf.Click += delegate(object s, EventArgs e) { ApplyQuickPreset("performance"); };
            parent.Controls.Add(_btnPresetPerf);

            // Card 1: CPU & Windows Power Plan
            Panel cardCpu = CreateCard(14, 42, 376, 168);
            Label lblCpuTitle = new Label();
            lblCpuTitle.Text = "Procesador y plan (batería)";
            lblCpuTitle.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            lblCpuTitle.ForeColor = TextColor;
            lblCpuTitle.Location = new Point(12, 8);
            lblCpuTitle.AutoSize = true;
            cardCpu.Controls.Add(lblCpuTitle);

            _lblOverlayLive = new Label();
            _lblOverlayLive.Text = "Modo: --";
            _lblOverlayLive.Font = new Font("Segoe UI", 7.9f, FontStyle.Bold);
            _lblOverlayLive.ForeColor = AccentColor;
            _lblOverlayLive.Location = new Point(206, 9);
            _lblOverlayLive.Size = new Size(158, 18);
            _lblOverlayLive.TextAlign = ContentAlignment.MiddleRight;
            cardCpu.Controls.Add(_lblOverlayLive);

            Label lblBoost = new Label();
            lblBoost.Text = "Turbo Boost bat.:";
            lblBoost.Font = new Font("Segoe UI", 8.3f);
            lblBoost.ForeColor = MutedColor;
            lblBoost.Location = new Point(12, 34);
            lblBoost.Size = new Size(112, 20);
            cardCpu.Controls.Add(lblBoost);

            _btnBoostOff = CreateDarkButton("Desact.", 128, 30, 76, 26);
            _btnBoostOff.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnBoostOff.Click += delegate(object s, EventArgs e) { SendCpuBoostDc(0); };
            cardCpu.Controls.Add(_btnBoostOff);

            _btnBoostEff = CreateDarkButton("Eficiente", 208, 30, 76, 26);
            _btnBoostEff.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnBoostEff.Click += delegate(object s, EventArgs e) { SendCpuBoostDc(3); };
            cardCpu.Controls.Add(_btnBoostEff);

            _btnBoostAgg = CreateDarkButton("Agresivo", 288, 30, 76, 26);
            _btnBoostAgg.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnBoostAgg.Click += delegate(object s, EventArgs e) { SendCpuBoostDc(2); };
            cardCpu.Controls.Add(_btnBoostAgg);

            Label lblMaxCpu = new Label();
            lblMaxCpu.Text = "Estado máx. CPU bat.:";
            lblMaxCpu.Font = new Font("Segoe UI", 8.3f);
            lblMaxCpu.ForeColor = MutedColor;
            lblMaxCpu.Location = new Point(12, 68);
            lblMaxCpu.Size = new Size(140, 20);
            cardCpu.Controls.Add(lblMaxCpu);

            _cmbMaxCpuDc = CreateDarkCombo(156, 65, 74);
            for (int i = 0; i < MaxCpuOptions.Length; i++)
            {
                _cmbMaxCpuDc.Items.Add(MaxCpuOptions[i] + "%");
            }
            _cmbMaxCpuDc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi || _cmbMaxCpuDc.SelectedIndex < 0) return;
                IpcRequest req = new IpcRequest();
                req.Action = "set_power_saver";
                req.MaxCpuStateDc = MaxCpuOptions[_cmbMaxCpuDc.SelectedIndex];
                _ctx.SendRequestAsync(req);
            };
            cardCpu.Controls.Add(_cmbMaxCpuDc);

            _lblEnergySaverLive = new Label();
            _lblEnergySaverLive.Text = "Ahorro Win: --";
            _lblEnergySaverLive.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _lblEnergySaverLive.ForeColor = MutedColor;
            _lblEnergySaverLive.Location = new Point(236, 68);
            _lblEnergySaverLive.Size = new Size(130, 20);
            _lblEnergySaverLive.TextAlign = ContentAlignment.MiddleRight;
            cardCpu.Controls.Add(_lblEnergySaverLive);

            Label lblEs = new Label();
            lblEs.Text = "Ahorro energía Win:";
            lblEs.Font = new Font("Segoe UI", 8.3f);
            lblEs.ForeColor = MutedColor;
            lblEs.Location = new Point(12, 100);
            lblEs.Size = new Size(140, 20);
            cardCpu.Controls.Add(lblEs);

            _cmbEnergySaverDc = CreateDarkCombo(156, 97, 208);
            _cmbEnergySaverDc.Items.Add("Siempre en batería (100%)");
            _cmbEnergySaverDc.Items.Add("Automático al 30%");
            _cmbEnergySaverDc.Items.Add("Automático al 20%");
            _cmbEnergySaverDc.Items.Add("Desactivado (0%)");
            _cmbEnergySaverDc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi || _cmbEnergySaverDc.SelectedIndex < 0) return;
                IpcRequest req = new IpcRequest();
                req.Action = "set_power_saver";
                req.EnergySaverDcThreshold = EnergySaverOptions[_cmbEnergySaverDc.SelectedIndex];
                _ctx.SendRequestAsync(req);
            };
            cardCpu.Controls.Add(_cmbEnergySaverDc);

            _chkAutoPowerOverlay = new CheckBox();
            _chkAutoPowerOverlay.Text = "Modo auto:";
            _chkAutoPowerOverlay.Font = new Font("Segoe UI", 8.2f);
            _chkAutoPowerOverlay.ForeColor = TextColor;
            _chkAutoPowerOverlay.Location = new Point(12, 132);
            _chkAutoPowerOverlay.Size = new Size(88, 22);
            _chkAutoPowerOverlay.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendPowerProfileConfig();
            };
            cardCpu.Controls.Add(_chkAutoPowerOverlay);

            Label lblOvBat = new Label();
            lblOvBat.Text = "Bat";
            lblOvBat.Font = new Font("Segoe UI", 7.8f);
            lblOvBat.ForeColor = MutedColor;
            lblOvBat.Location = new Point(102, 135);
            lblOvBat.Size = new Size(22, 18);
            cardCpu.Controls.Add(lblOvBat);

            _cmbOverlayDc = CreateDarkCombo(125, 131, 108);
            _cmbOverlayDc.Items.AddRange(new object[] { "Eficiencia", "Equilibrado", "Rendimiento" });
            _cmbOverlayDc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendPowerProfileConfig();
            };
            cardCpu.Controls.Add(_cmbOverlayDc);

            Label lblOvAc = new Label();
            lblOvAc.Text = "AC";
            lblOvAc.Font = new Font("Segoe UI", 7.8f);
            lblOvAc.ForeColor = MutedColor;
            lblOvAc.Location = new Point(236, 135);
            lblOvAc.Size = new Size(20, 18);
            cardCpu.Controls.Add(lblOvAc);

            _cmbOverlayAc = CreateDarkCombo(257, 131, 107);
            _cmbOverlayAc.Items.AddRange(new object[] { "Eficiencia", "Equilibrado", "Rendimiento" });
            _cmbOverlayAc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendPowerProfileConfig();
            };
            cardCpu.Controls.Add(_cmbOverlayAc);
            parent.Controls.Add(cardCpu);

            // Card 2: Automatic Display (Hz & Brightness)
            Panel cardDisp = CreateCard(14, 218, 376, 112);

            _lblDisplayLive = new Label();
            _lblDisplayLive.Text = "Pantalla: leyendo...";
            _lblDisplayLive.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _lblDisplayLive.ForeColor = TextColor;
            _lblDisplayLive.Location = new Point(12, 9);
            _lblDisplayLive.Size = new Size(286, 20);
            cardDisp.Controls.Add(_lblDisplayLive);

            _btnApplyDisplayNow = CreateDarkButton("Aplicar", 302, 6, 62, 24);
            _btnApplyDisplayNow.Font = new Font("Segoe UI", 7.8f, FontStyle.Bold);
            _btnApplyDisplayNow.Click += delegate(object s, EventArgs e)
            {
                if (_currentStatus == null || _currentStatus.Config == null) return;
                AppConfig cfg = _currentStatus.Config.Clone();
                cfg.AutoRefreshRateEnabled = _chkAutoHz.Checked;
                cfg.AutoBrightnessEnabled = _chkAutoBright.Checked;
                if (_cmbHzDc.SelectedIndex >= 0 && _cmbHzDc.SelectedIndex < _availableHz.Length) cfg.DcRefreshRateHz = _availableHz[_cmbHzDc.SelectedIndex];
                if (_cmbHzAc.SelectedIndex >= 0 && _cmbHzAc.SelectedIndex < _availableHz.Length) cfg.AcRefreshRateHz = _availableHz[_cmbHzAc.SelectedIndex];
                if (_cmbBrightDc.SelectedIndex >= 0) cfg.DcBrightnessPercent = BrightOptions[_cmbBrightDc.SelectedIndex];
                if (_cmbBrightAc.SelectedIndex >= 0) cfg.AcBrightnessPercent = BrightOptions[_cmbBrightAc.SelectedIndex];

                // Apply requested Hz/Brightness immediately even if checkbox is checked
                if (!cfg.AutoRefreshRateEnabled && !cfg.AutoBrightnessEnabled)
                {
                    cfg.AutoRefreshRateEnabled = true;
                    cfg.AutoBrightnessEnabled = true;
                }
                string msg = _ctx.ApplyDisplayAutomation(_currentStatus.AcOnline, cfg);
                RefreshDisplayInfo();
                if (!string.IsNullOrEmpty(msg)) SetLocalActionNote(msg, msg.IndexOf("err:", StringComparison.OrdinalIgnoreCase) >= 0);
            };
            cardDisp.Controls.Add(_btnApplyDisplayNow);

            _chkAutoHz = new CheckBox();
            _chkAutoHz.Text = "Hz auto:";
            _chkAutoHz.Font = new Font("Segoe UI", 8.3f);
            _chkAutoHz.ForeColor = TextColor;
            _chkAutoHz.Location = new Point(12, 41);
            _chkAutoHz.Size = new Size(86, 22);
            _chkAutoHz.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendDisplayConfig(_chkAutoHz.Checked, false);
            };
            cardDisp.Controls.Add(_chkAutoHz);

            Label lblHzBat = new Label();
            lblHzBat.Text = "Bat";
            lblHzBat.Font = new Font("Segoe UI", 7.8f);
            lblHzBat.ForeColor = MutedColor;
            lblHzBat.Location = new Point(106, 43);
            lblHzBat.Size = new Size(24, 18);
            cardDisp.Controls.Add(lblHzBat);

            _cmbHzDc = CreateDarkCombo(132, 39, 96);
            _cmbHzDc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                bool applyNow = _chkAutoHz.Checked && _currentStatus != null && !_currentStatus.AcOnline;
                SendDisplayConfig(applyNow, false);
            };
            cardDisp.Controls.Add(_cmbHzDc);

            Label lblHzAc = new Label();
            lblHzAc.Text = "AC";
            lblHzAc.Font = new Font("Segoe UI", 7.8f);
            lblHzAc.ForeColor = MutedColor;
            lblHzAc.Location = new Point(240, 43);
            lblHzAc.Size = new Size(22, 18);
            cardDisp.Controls.Add(lblHzAc);

            _cmbHzAc = CreateDarkCombo(264, 39, 100);
            _cmbHzAc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                bool applyNow = _chkAutoHz.Checked && _currentStatus != null && _currentStatus.AcOnline;
                SendDisplayConfig(applyNow, false);
            };
            cardDisp.Controls.Add(_cmbHzAc);

            _chkAutoBright = new CheckBox();
            _chkAutoBright.Text = "Brillo auto:";
            _chkAutoBright.Font = new Font("Segoe UI", 8.3f);
            _chkAutoBright.ForeColor = TextColor;
            _chkAutoBright.Location = new Point(12, 75);
            _chkAutoBright.Size = new Size(92, 22);
            _chkAutoBright.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendDisplayConfig(false, _chkAutoBright.Checked);
            };
            cardDisp.Controls.Add(_chkAutoBright);

            Label lblBrBat = new Label();
            lblBrBat.Text = "Bat";
            lblBrBat.Font = new Font("Segoe UI", 7.8f);
            lblBrBat.ForeColor = MutedColor;
            lblBrBat.Location = new Point(106, 77);
            lblBrBat.Size = new Size(24, 18);
            cardDisp.Controls.Add(lblBrBat);

            _cmbBrightDc = CreateDarkCombo(132, 73, 96);
            for (int i = 0; i < BrightOptions.Length; i++) _cmbBrightDc.Items.Add(BrightOptions[i] + "%");
            _cmbBrightDc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                bool applyNow = _chkAutoBright.Checked && _currentStatus != null && !_currentStatus.AcOnline;
                SendDisplayConfig(false, applyNow);
            };
            cardDisp.Controls.Add(_cmbBrightDc);

            Label lblBrAc = new Label();
            lblBrAc.Text = "AC";
            lblBrAc.Font = new Font("Segoe UI", 7.8f);
            lblBrAc.ForeColor = MutedColor;
            lblBrAc.Location = new Point(240, 77);
            lblBrAc.Size = new Size(22, 18);
            cardDisp.Controls.Add(lblBrAc);

            _cmbBrightAc = CreateDarkCombo(264, 73, 100);
            for (int i = 0; i < BrightOptions.Length; i++) _cmbBrightAc.Items.Add(BrightOptions[i] + "%");
            _cmbBrightAc.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                bool applyNow = _chkAutoBright.Checked && _currentStatus != null && _currentStatus.AcOnline;
                SendDisplayConfig(false, applyNow);
            };
            cardDisp.Controls.Add(_cmbBrightAc);
            parent.Controls.Add(cardDisp);

            // Card 3: Alerts & System
            Panel cardSys = CreateCard(14, 338, 376, 110);

            _chkHighDrainAlert = new CheckBox();
            _chkHighDrainAlert.Text = "Avisar en batería si >";
            _chkHighDrainAlert.Font = new Font("Segoe UI", 8.3f);
            _chkHighDrainAlert.ForeColor = TextColor;
            _chkHighDrainAlert.Location = new Point(12, 11);
            _chkHighDrainAlert.Size = new Size(146, 22);
            _chkHighDrainAlert.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendAlertConfig();
            };
            cardSys.Controls.Add(_chkHighDrainAlert);

            _cmbDrainThreshold = CreateDarkCombo(160, 9, 68);
            for (int i = 0; i < DrainThresholds.Length; i++) _cmbDrainThreshold.Items.Add(DrainThresholds[i] + " W");
            _cmbDrainThreshold.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                SendAlertConfig();
            };
            cardSys.Controls.Add(_cmbDrainThreshold);

            Label lblAlertTail = new Label();
            lblAlertTail.Text = "o dGPU activa";
            lblAlertTail.Font = new Font("Segoe UI", 8.2f);
            lblAlertTail.ForeColor = MutedColor;
            lblAlertTail.Location = new Point(234, 13);
            lblAlertTail.Size = new Size(132, 20);
            cardSys.Controls.Add(lblAlertTail);

            _chkKeepInhibitShutdown = new CheckBox();
            _chkKeepInhibitShutdown.Text = "Mantener límite de carga (EC) al apagar el portátil";
            _chkKeepInhibitShutdown.Font = new Font("Segoe UI", 8.3f);
            _chkKeepInhibitShutdown.ForeColor = TextColor;
            _chkKeepInhibitShutdown.Location = new Point(12, 44);
            _chkKeepInhibitShutdown.Size = new Size(352, 22);
            _chkKeepInhibitShutdown.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                IpcRequest req = new IpcRequest();
                req.Action = "set_config";
                req.KeepInhibitOnShutdown = _chkKeepInhibitShutdown.Checked;
                _ctx.SendRequestAsync(req);
            };
            cardSys.Controls.Add(_chkKeepInhibitShutdown);

            _chkFastStartup = new CheckBox();
            _chkFastStartup.Text = "Inicio rápido Windows (Fast Startup / Hiberboot)";
            _chkFastStartup.Font = new Font("Segoe UI", 8.3f);
            _chkFastStartup.ForeColor = TextColor;
            _chkFastStartup.Location = new Point(12, 74);
            _chkFastStartup.Size = new Size(352, 22);
            _chkFastStartup.CheckedChanged += delegate(object s, EventArgs e)
            {
                if (_updatingUi) return;
                IpcRequest req = new IpcRequest();
                req.Action = "set_power_saver";
                req.FastStartupEnabled = _chkFastStartup.Checked;
                _ctx.SendRequestAsync(req);
            };
            cardSys.Controls.Add(_chkFastStartup);
            parent.Controls.Add(cardSys);

            RefreshDisplayInfo();
        }

        private void ApplyQuickPreset(string preset)
        {
            IpcRequest req = new IpcRequest();
            req.Action = "apply_power_preset";
            req.PowerPreset = preset;
            _ctx.SendRequestAsync(req);
        }

        private void SendCpuBoostDc(int mode)
        {
            IpcRequest req = new IpcRequest();
            req.Action = "set_power_saver";
            req.CpuBoostDcMode = mode;
            _ctx.SendRequestAsync(req);
        }

        private void SendPowerProfileConfig()
        {
            IpcRequest req = new IpcRequest();
            req.Action = "set_config";
            req.AutoPowerProfileEnabled = _chkAutoPowerOverlay.Checked;
            if (_cmbOverlayDc.SelectedIndex >= 0 && _cmbOverlayDc.SelectedIndex < OverlayOptionKeys.Length)
                req.DcPowerOverlay = OverlayOptionKeys[_cmbOverlayDc.SelectedIndex];
            if (_cmbOverlayAc.SelectedIndex >= 0 && _cmbOverlayAc.SelectedIndex < OverlayOptionKeys.Length)
                req.AcPowerOverlay = OverlayOptionKeys[_cmbOverlayAc.SelectedIndex];
            _ctx.SendRequestAsync(req);
        }

        private void SendDisplayConfig(bool applyHzNow, bool applyBrightNow)
        {
            IpcRequest req = new IpcRequest();
            req.Action = "set_config";
            req.AutoRefreshRateEnabled = _chkAutoHz.Checked;
            req.AutoBrightnessEnabled = _chkAutoBright.Checked;
            if (_cmbHzDc.SelectedIndex >= 0 && _cmbHzDc.SelectedIndex < _availableHz.Length)
                req.DcRefreshRateHz = _availableHz[_cmbHzDc.SelectedIndex];
            if (_cmbHzAc.SelectedIndex >= 0 && _cmbHzAc.SelectedIndex < _availableHz.Length)
                req.AcRefreshRateHz = _availableHz[_cmbHzAc.SelectedIndex];
            if (_cmbBrightDc.SelectedIndex >= 0 && _cmbBrightDc.SelectedIndex < BrightOptions.Length)
                req.DcBrightnessPercent = BrightOptions[_cmbBrightDc.SelectedIndex];
            if (_cmbBrightAc.SelectedIndex >= 0 && _cmbBrightAc.SelectedIndex < BrightOptions.Length)
                req.AcBrightnessPercent = BrightOptions[_cmbBrightAc.SelectedIndex];
            _ctx.SendRequestAsync(req);

            if ((applyHzNow || applyBrightNow) && _currentStatus != null)
            {
                AppConfig tmp = _currentStatus.Config != null ? _currentStatus.Config.Clone() : new AppConfig();
                tmp.AutoRefreshRateEnabled = applyHzNow;
                tmp.AutoBrightnessEnabled = applyBrightNow;
                if (req.DcRefreshRateHz.HasValue) tmp.DcRefreshRateHz = req.DcRefreshRateHz.Value;
                if (req.AcRefreshRateHz.HasValue) tmp.AcRefreshRateHz = req.AcRefreshRateHz.Value;
                if (req.DcBrightnessPercent.HasValue) tmp.DcBrightnessPercent = req.DcBrightnessPercent.Value;
                if (req.AcBrightnessPercent.HasValue) tmp.AcBrightnessPercent = req.AcBrightnessPercent.Value;
                string msg = _ctx.ApplyDisplayAutomation(_currentStatus.AcOnline, tmp);
                RefreshDisplayInfo();
                if (!string.IsNullOrEmpty(msg)) SetLocalActionNote(msg, msg.IndexOf("err:", StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        private void SendAlertConfig()
        {
            IpcRequest req = new IpcRequest();
            req.Action = "set_config";
            req.AlertOnHighDrainBattery = _chkHighDrainAlert.Checked;
            if (_cmbDrainThreshold.SelectedIndex >= 0 && _cmbDrainThreshold.SelectedIndex < DrainThresholds.Length)
                req.HighDrainThresholdW = DrainThresholds[_cmbDrainThreshold.SelectedIndex];
            _ctx.SendRequestAsync(req);
        }

        public void RefreshDisplayInfo()
        {
            if (_lblDisplayLive == null) return;
            DisplayRefreshInfo di = DisplayPowerHelper.GetDisplayRefreshInfo();
            int br = DisplayPowerHelper.GetBrightness();

            string brText = br >= 0 ? (br + "%") : "N/D";
            if (di.Width > 0 && di.CurrentHz > 0)
            {
                _lblDisplayLive.Text = string.Format("Pantalla: {0}x{1} @ {2} Hz | Brillo: {3}",
                    di.Width, di.Height, di.CurrentHz, brText);
            }
            else
            {
                _lblDisplayLive.Text = "Pantalla: Brillo " + brText;
            }

            int targetDcHz = (_currentStatus != null && _currentStatus.Config != null) ? _currentStatus.Config.DcRefreshRateHz : 60;
            int targetAcHz = (_currentStatus != null && _currentStatus.Config != null) ? _currentStatus.Config.AcRefreshRateHz : 240;

            if (di.AvailableHz != null && di.AvailableHz.Length > 0 &&
                !ArraysEqual(_availableHz, di.AvailableHz) &&
                !_cmbHzDc.DroppedDown && !_cmbHzAc.DroppedDown)
            {
                _availableHz = di.AvailableHz;
                bool prevUpdating = _updatingUi;
                _updatingUi = true;
                try
                {
                    _cmbHzDc.Items.Clear();
                    _cmbHzAc.Items.Clear();
                    for (int i = 0; i < _availableHz.Length; i++)
                    {
                        string lbl = _availableHz[i] + " Hz";
                        _cmbHzDc.Items.Add(lbl);
                        _cmbHzAc.Items.Add(lbl);
                    }
                    SetComboIndexIfChanged(_cmbHzDc, FindClosestIndex(_availableHz, targetDcHz));
                    SetComboIndexIfChanged(_cmbHzAc, FindClosestIndex(_availableHz, targetAcHz));
                }
                finally
                {
                    _updatingUi = prevUpdating;
                }
            }
            else if (_cmbHzDc.Items.Count == 0)
            {
                bool prevUpdating = _updatingUi;
                _updatingUi = true;
                try
                {
                    for (int i = 0; i < _availableHz.Length; i++)
                    {
                        _cmbHzDc.Items.Add(_availableHz[i] + " Hz");
                        _cmbHzAc.Items.Add(_availableHz[i] + " Hz");
                    }
                    _cmbHzDc.SelectedIndex = FindClosestIndex(_availableHz, targetDcHz);
                    _cmbHzAc.SelectedIndex = FindClosestIndex(_availableHz, targetAcHz);
                }
                finally
                {
                    _updatingUi = prevUpdating;
                }
            }
        }

        private static bool ArraysEqual(int[] a, int[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static int FindClosestIndex(int[] options, int value)
        {
            if (options == null || options.Length == 0) return -1;
            int bestIdx = 0;
            int bestDiff = Math.Abs(options[0] - value);
            for (int i = 1; i < options.Length; i++)
            {
                int d = Math.Abs(options[i] - value);
                if (d < bestDiff)
                {
                    bestDiff = d;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private void BuildGpuTab(Panel parent)
        {
            // Card 1: Zero-Wake Status
            Panel cardState = CreateCard(14, 4, 376, 88);
            _lblGpuStateBig = new Label();
            _lblGpuStateBig.Text = "Leyendo estado (Zero-Wake)...";
            _lblGpuStateBig.Font = new Font("Segoe UI", 12.0f, FontStyle.Bold);
            _lblGpuStateBig.ForeColor = AccentColor;
            _lblGpuStateBig.Location = new Point(12, 8);
            _lblGpuStateBig.Size = new Size(352, 24);
            cardState.Controls.Add(_lblGpuStateBig);

            _lblGpuTrio = new Label();
            _lblGpuTrio.Text = "dGPU: -- | Audio: -- | PCIe: --";
            _lblGpuTrio.Font = new Font("Segoe UI", 8.25f);
            _lblGpuTrio.ForeColor = MutedColor;
            _lblGpuTrio.Location = new Point(12, 35);
            _lblGpuTrio.Size = new Size(352, 20);
            cardState.Controls.Add(_lblGpuTrio);

            _lblGpuMonitors = new Label();
            _lblGpuMonitors.Text = "Pantallas en dGPU: verificando...";
            _lblGpuMonitors.Font = new Font("Segoe UI", 8.0f);
            _lblGpuMonitors.ForeColor = GreenColor;
            _lblGpuMonitors.Location = new Point(12, 58);
            _lblGpuMonitors.Size = new Size(352, 22);
            cardState.Controls.Add(_lblGpuMonitors);
            parent.Controls.Add(cardState);

            // Card 2: Mode 1 - Sleep D3cold (~0 W) [Recommended]
            Panel cardSleep = CreateCard(14, 100, 376, 214);
            Label lblSleepTitle = new Label();
            lblSleepTitle.Text = "Modo 1: Dormir a D3cold (~0 W)  [Recomendado]";
            lblSleepTitle.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            lblSleepTitle.ForeColor = GreenColor;
            lblSleepTitle.Location = new Point(12, 8);
            lblSleepTitle.AutoSize = true;
            cardSleep.Controls.Add(lblSleepTitle);

            _lblGpuProcNote = new Label();
            _lblGpuProcNote.Text = "Monitor pasivo: jamás despierta la dGPU.";
            _lblGpuProcNote.Font = new Font("Segoe UI", 7.8f);
            _lblGpuProcNote.ForeColor = MutedColor;
            _lblGpuProcNote.Location = new Point(12, 28);
            _lblGpuProcNote.Size = new Size(352, 18);
            cardSleep.Controls.Add(_lblGpuProcNote);

            _lstGpuProcs = new ListBox();
            _lstGpuProcs.Location = new Point(12, 48);
            _lstGpuProcs.Size = new Size(352, 68);
            _lstGpuProcs.BackColor = Color.FromArgb(24, 26, 32);
            _lstGpuProcs.ForeColor = TextColor;
            _lstGpuProcs.BorderStyle = BorderStyle.FixedSingle;
            _lstGpuProcs.Font = new Font("Segoe UI", 8.0f);
            cardSleep.Controls.Add(_lstGpuProcs);

            _btnGpuBounce = CreateDarkButton("Forzar sueño (Bounce)", 12, 124, 172, 28);
            _btnGpuBounce.BackColor = Color.FromArgb(30, 120, 95);
            _btnGpuBounce.FlatAppearance.BorderColor = GreenColor;
            _btnGpuBounce.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnGpuBounce.Click += delegate(object s, EventArgs e)
            {
                IpcRequest req = new IpcRequest();
                req.Action = "gpu_sleep_bounce";
                _ctx.SendRequestAsync(req);
            };
            cardSleep.Controls.Add(_btnGpuBounce);

            _btnGpuKillProcs = CreateDarkButton("Cerrar apps usuario", 192, 124, 172, 28);
            _btnGpuKillProcs.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnGpuKillProcs.Enabled = false;
            _btnGpuKillProcs.Click += delegate(object s, EventArgs e)
            {
                if (_killablePids == null || _killablePids.Length == 0) return;
                int[] pidsSnapshot = (int[])_killablePids.Clone();
                DialogResult dr = ShowOwnedMessageBox(
                    "¿Cerrar las aplicaciones de usuario que están manteniendo activa la dGPU NVIDIA?",
                    "OMEN Battery & Power",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (dr == DialogResult.Yes)
                {
                    IpcRequest req = new IpcRequest();
                    req.Action = "gpu_kill_pids";
                    req.Pids = pidsSnapshot;
                    _ctx.SendRequestAsync(req);
                }
            };
            cardSleep.Controls.Add(_btnGpuKillProcs);

            _lblGpuPrefs = new Label();
            _lblGpuPrefs.Text = "Apps forzadas en dGPU (Windows): verificando...";
            _lblGpuPrefs.Font = new Font("Segoe UI", 7.8f);
            _lblGpuPrefs.ForeColor = MutedColor;
            _lblGpuPrefs.Location = new Point(12, 160);
            _lblGpuPrefs.Size = new Size(232, 44);
            cardSleep.Controls.Add(_lblGpuPrefs);

            _btnFixGpuPrefs = CreateDarkButton("Pasar a iGPU", 252, 166, 112, 26);
            _btnFixGpuPrefs.Font = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            _btnFixGpuPrefs.Click += delegate(object s, EventArgs e) { FixForcedHighPerfPrefs(); };
            cardSleep.Controls.Add(_btnFixGpuPrefs);
            parent.Controls.Add(cardSleep);

            // Card 3: Mode 2 - PnP Disable (No Reboot)
            Panel cardPnp = CreateCard(14, 322, 376, 124);
            Label lblPnpTitle = new Label();
            lblPnpTitle.Text = "Modo 2: Bloqueo PnP sin reinicio (Ocultar GPU)";
            lblPnpTitle.Font = new Font("Segoe UI", 9.0f, FontStyle.Bold);
            lblPnpTitle.ForeColor = AmberColor;
            lblPnpTitle.Location = new Point(12, 8);
            lblPnpTitle.AutoSize = true;
            cardPnp.Controls.Add(lblPnpTitle);

            Label lblPnpWarn = new Label();
            lblPnpWarn.Text = "Aviso: en muchos HP OMEN/Victus deshabilitar PnP oculta la dGPU a todas las apps, pero el puerto PCIe puede quedar en D0 (+10–15 W extra). No persistente: se reactiva sola al suspender o apagar.";
            lblPnpWarn.Font = new Font("Segoe UI", 7.6f);
            lblPnpWarn.ForeColor = AmberColor;
            lblPnpWarn.Location = new Point(12, 30);
            lblPnpWarn.Size = new Size(352, 46);
            cardPnp.Controls.Add(lblPnpWarn);

            _btnGpuPnpToggle = CreateDarkButton("Apagar dGPU (PnP)", 12, 82, 352, 30);
            _btnGpuPnpToggle.Font = new Font("Segoe UI", 8.7f, FontStyle.Bold);
            _btnGpuPnpToggle.Click += delegate(object s, EventArgs e)
            {
                bool isDis = (_currentStatus != null && _currentStatus.Gpu != null && _currentStatus.Gpu.IsDisabledPnp);
                if (!isDis)
                {
                    DialogResult dr = ShowOwnedMessageBox(
                        "¿Deshabilitar la dGPU NVIDIA por PnP (sin reiniciar)?\r\n\r\n" +
                        "Aviso: en varios portátiles HP OMEN/Victus, al deshabilitar PnP el puerto PCIe raíz se queda activo en D0 y puede aumentar el consumo en batería (+10–15 W respecto a D3cold).\r\n\r\n" +
                        "Es seguro y no persistente: se reactivará sola antes de suspender/apagar o al pulsar Encender dGPU.",
                        "Confirmar Bloqueo PnP",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (dr != DialogResult.Yes) return;
                }
                IpcRequest req = new IpcRequest();
                req.Action = isDis ? "gpu_enable_pnp" : "gpu_disable_pnp";
                _ctx.SendRequestAsync(req);
            };
            cardPnp.Controls.Add(_btnGpuPnpToggle);
            parent.Controls.Add(cardPnp);

            RefreshGpuPrefs();
        }

        private static readonly Regex HighPerfPrefRegex =
            new Regex(@"(?<=^|;)GpuPreference=2(?=;|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsHighPerfGpuPreferenceValue(string val)
        {
            return !string.IsNullOrEmpty(val) && HighPerfPrefRegex.IsMatch(val);
        }

        public static string RewriteHighPerfToPowerSaving(string val)
        {
            if (string.IsNullOrEmpty(val)) return val;
            return HighPerfPrefRegex.Replace(val, "GpuPreference=1");
        }

        public static string SafeDisplayPathName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                string fileName = Path.GetFileName(path);
                return string.IsNullOrEmpty(fileName) ? path : fileName;
            }
            catch
            {
                return path;
            }
        }

        private List<string> FindForcedHighPerfApps()
        {
            List<string> hits = new List<string>();
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
                {
                    if (key != null)
                    {
                        string[] names = key.GetValueNames();
                        for (int i = 0; i < names.Length; i++)
                        {
                            string val = key.GetValue(names[i]) as string;
                            if (IsHighPerfGpuPreferenceValue(val))
                            {
                                hits.Add(names[i]);
                            }
                        }
                    }
                }
            }
            catch { }
            return hits;
        }

        private void RefreshGpuPrefs()
        {
            if (_lblGpuPrefs == null || _btnFixGpuPrefs == null) return;
            List<string> hits = FindForcedHighPerfApps();
            if (hits.Count == 0)
            {
                _lblGpuPrefs.Text = "Apps forzadas en dGPU (Windows):\r\nNinguna (todo optimizado).";
                _lblGpuPrefs.ForeColor = MutedColor;
                _btnFixGpuPrefs.Enabled = false;
            }
            else
            {
                List<string> shortNames = new List<string>();
                for (int i = 0; i < hits.Count; i++)
                {
                    shortNames.Add(SafeDisplayPathName(hits[i]));
                }
                _lblGpuPrefs.Text = "Forzadas en dGPU (" + hits.Count + "):\r\n" + string.Join(", ", shortNames.ToArray());
                _lblGpuPrefs.ForeColor = AmberColor;
                _btnFixGpuPrefs.Enabled = true;
            }
        }

        private void FixForcedHighPerfPrefs()
        {
            List<string> hits = FindForcedHighPerfApps();
            if (hits.Count == 0) return;
            StringBuilder namesList = new StringBuilder();
            for (int i = 0; i < hits.Count; i++)
            {
                namesList.AppendLine("- " + SafeDisplayPathName(hits[i]));
            }
            DialogResult dr = ShowOwnedMessageBox(
                "¿Cambiar estas apps de Alto rendimiento (dGPU NVIDIA) a Ahorro de energía (iGPU)?\r\n\r\n" + namesList.ToString(),
                "Optimizar preferencias de gráficos",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (dr != DialogResult.Yes) return;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", true))
                {
                    if (key != null)
                    {
                        for (int i = 0; i < hits.Count; i++)
                        {
                            string oldVal = key.GetValue(hits[i]) as string;
                            if (!string.IsNullOrEmpty(oldVal))
                            {
                                string newVal = RewriteHighPerfToPowerSaving(oldVal);
                                key.SetValue(hits[i], newVal, RegistryValueKind.String);
                            }
                        }
                    }
                }
                SetLocalActionNote("Preferencias actualizadas a iGPU (ahorro).", false);
            }
            catch (Exception ex)
            {
                ShowOwnedMessageBox("Error al actualizar registro: " + ex.Message, "OMEN Battery & Power", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            RefreshGpuPrefs();
        }

        public void SelectTab(int index)
        {
            if (index < 0 || index > 2) index = 0;
            _activeTab = index;
            _panelBattery.Visible = (_activeTab == 0);
            _panelPower.Visible = (_activeTab == 1);
            _panelGpu.Visible = (_activeTab == 2);

            StyleTabButton(_btnTabBattery, _activeTab == 0);
            StyleTabButton(_btnTabPower, _activeTab == 1);
            StyleTabButton(_btnTabGpu, _activeTab == 2);
        }

        private void StyleTabButton(Button b, bool active)
        {
            b.BackColor = active ? Color.FromArgb(0, 130, 155) : Color.FromArgb(36, 40, 50);
            b.FlatAppearance.BorderColor = active ? AccentColor : BorderColor;
        }

        private void StyleSegmentButton(Button b, bool active, Color activeBg, Color activeBorder)
        {
            b.BackColor = active ? activeBg : Color.FromArgb(44, 48, 60);
            b.FlatAppearance.BorderColor = active ? activeBorder : BorderColor;
        }

        private static string FormatDState(int pdState)
        {
            if (pdState == 1) return "D0";
            if (pdState == 2) return "D1";
            if (pdState == 3) return "D2";
            if (pdState == 4) return "D3";
            if (pdState == 0) return "Unk";
            return "?";
        }

        private void SendLimit(int pct)
        {
            IpcRequest req = new IpcRequest();
            req.Action = "set_config";
            req.MaxLimit = pct;
            req.LimitEnabled = (pct < 100);
            req.OneTimeFullCharge = false;
            _ctx.SendRequestAsync(req);
        }

        public void ShowNearTray()
        {
            RefreshDisplayInfo();
            Screen screen = Screen.FromPoint(Cursor.Position);
            Rectangle wa = (screen != null) ? screen.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            int x = wa.Right - Width - 10;
            int y = wa.Bottom - Height - 10;
            if (x < wa.Left + 4) x = wa.Left + 4;
            if (y < wa.Top + 4) y = wa.Top + 4;
            Location = new Point(x, y);
            Show();
            Activate();
        }

        public void UpdateData(StatusResponse resp)
        {
            if (resp == null) return;
            _currentStatus = resp;
            _updatingUi = true;
            try
            {
                if (resp.Config == null)
                {
                    _lblStatusPill.Text = "Servicio offline";
                    _lblStatusPill.BackColor = Color.FromArgb(190, 50, 50);
                    _lblLastAction.Text = resp.Error;
                    return;
                }

                // Battery tab update
                _lblPercentBig.Text = resp.BatteryPercent.ToString() + "%";
                if (resp.AcOnline && resp.EcMode == "Inhibit")
                {
                    _lblStatusPill.Text = "Límite activo (Passthrough)";
                    _lblStatusPill.BackColor = Color.FromArgb(0, 150, 175);
                    _lblPercentBig.ForeColor = AccentColor;
                }
                else if (resp.Charging)
                {
                    _lblStatusPill.Text = "Cargando";
                    _lblStatusPill.BackColor = Color.FromArgb(35, 155, 85);
                    _lblPercentBig.ForeColor = GreenColor;
                }
                else if (!resp.AcOnline)
                {
                    _lblStatusPill.Text = "En batería";
                    _lblStatusPill.BackColor = Color.FromArgb(200, 130, 25);
                    _lblPercentBig.ForeColor = AmberColor;
                }
                else
                {
                    _lblStatusPill.Text = resp.Config.OneTimeFullCharge || !resp.Config.LimitEnabled ? "Carga al 100%" : "AC Normal";
                    _lblStatusPill.BackColor = Color.FromArgb(60, 105, 195);
                    _lblPercentBig.ForeColor = Color.FromArgb(120, 170, 255);
                }

                // Real runtime card update
                RuntimeEstimate rt = resp.Runtime ?? new RuntimeEstimate();
                _lblRuntimeBig.Text = rt.Label;
                if (rt.State == "Discharging")
                {
                    _lblRuntimeBig.ForeColor = (rt.EstimatedMinutes > 0 && rt.EstimatedMinutes < 60) ? RedColor
                        : ((rt.EstimatedMinutes >= 180) ? GreenColor : AmberColor);
                }
                else if (rt.State == "Charging")
                {
                    _lblRuntimeBig.ForeColor = GreenColor;
                }
                else
                {
                    _lblRuntimeBig.ForeColor = AccentColor;
                }
                _lblRuntimeSub.Text = !string.IsNullOrEmpty(rt.EndTimeText)
                    ? rt.EndTimeText
                    : (rt.UsableMinutes >= 0 && rt.State == "Discharging"
                        ? string.Format("útil (5%): {0}", RuntimeEstimate.FormatDuration(rt.UsableMinutes))
                        : "");

                double volts = resp.VoltageMv > 0 ? resp.VoltageMv / 1000.0 : 0;
                double remWh = resp.RemainingMwh > 0 ? resp.RemainingMwh / 1000.0 : 0;
                double fullWh = resp.FullChargedMwh > 0 ? resp.FullChargedMwh / 1000.0 : 0;
                string rateText = resp.ChargeRateMw > 0
                    ? string.Format("+{0:0.0} W", resp.ChargeRateMw / 1000.0)
                    : (resp.DischargeRateMw > 0 ? string.Format("-{0:0.0} W", resp.DischargeRateMw / 1000.0) : "0.0 W");

                string avgLine;
                if (rt.State == "Discharging" && rt.AvgPowerW > 0)
                {
                    string usableStr = rt.UsableMinutes > 0 ? string.Format(" | Útil: {0}", RuntimeEstimate.FormatDurationShort(rt.UsableMinutes)) : "";
                    avgLine = string.Format("Media: -{0:0.0} W ({1}){2}", rt.AvgPowerW, rt.SampleCount, usableStr);
                }
                else if (rt.State == "Charging" && rt.AvgPowerW > 0)
                {
                    avgLine = string.Format("Media: +{0:0.0} W ({1} muestras)", rt.AvgPowerW, rt.SampleCount);
                }
                else
                {
                    string esStr = (resp.PowerSaver != null && resp.PowerSaver.EnergySaverActive) ? "Ahorro Win: ACTIVO" : "Sin descarga activa";
                    avgLine = esStr;
                }

                _lblTelemetry.Text = string.Format(
                    "{0:0.0} / {1:0.0} Wh  ({2} inst.)\r\n{3}\r\n{4:0.00} V  |  Ciclos: {5}\r\nEC 0x2B: {6} [{7}]",
                    remWh, fullWh, rateText, avgLine, volts, resp.CycleCount, resp.EcMode, resp.EcRawHex);

                _chkLimitEnabled.Checked = resp.Config.LimitEnabled;
                int lim = Math.Max(50, Math.Min(100, resp.Config.MaxLimit));
                if (!_trackLimit.Capture)
                {
                    _trackLimit.Value = lim;
                    _lblLimitValue.Text = lim.ToString() + "%";
                    _lblHysteresis.Text = string.Format("Reanuda carga al {0}% (histéresis {1}%)",
                        Math.Max(20, lim - resp.Config.Hysteresis), resp.Config.Hysteresis);
                }

                for (int i = 0; i < Presets.Length; i++)
                {
                    bool active = (resp.Config.LimitEnabled && resp.Config.MaxLimit == Presets[i]) ||
                                  (!resp.Config.LimitEnabled && Presets[i] == 100);
                    _btnPresets[i].BackColor = active ? Color.FromArgb(0, 140, 165) : Color.FromArgb(44, 48, 60);
                    _btnPresets[i].FlatAppearance.BorderColor = active ? AccentColor : BorderColor;
                }

                if (resp.Config.OneTimeFullCharge)
                {
                    _btnOneTimeFull.Text = string.Format("Volver al límite ({0}%)", resp.Config.MaxLimit);
                    _btnOneTimeFull.BackColor = Color.FromArgb(0, 130, 155);
                }
                else
                {
                    _btnOneTimeFull.Text = "Cargar al 100% ahora (1 vez)";
                    _btnOneTimeFull.BackColor = Color.FromArgb(46, 86, 150);
                }

                bool abeEnabled = string.Equals(resp.AdaptiveExtenderValue, "Enable", StringComparison.OrdinalIgnoreCase);
                bool abeActivated = string.Equals(resp.AdaptiveExtenderStatus, "Activated", StringComparison.OrdinalIgnoreCase);
                _lblAdaptiveInfo.Text = string.Format("Adaptive Battery Extender: {0}\r\nEstado: {1}",
                    string.IsNullOrEmpty(resp.AdaptiveExtenderValue) ? "--" : resp.AdaptiveExtenderValue,
                    string.IsNullOrEmpty(resp.AdaptiveExtenderStatus) ? "--" : resp.AdaptiveExtenderStatus);
                _btnToggleAdaptive.Text = abeEnabled ? "Desactivar" : "Activar";

                if (abeActivated)
                {
                    _lblAdaptiveNote.Text = "Nota: la BIOS está limitando la capacidad reportada por Windows. Desactívalo si quieres usar el slider sobre la capacidad física completa.";
                    _lblAdaptiveNote.ForeColor = AmberColor;
                }
                else
                {
                    _lblAdaptiveNote.Text = "Escalado de BIOS desactivado: la batería puede cargarse a su capacidad real completa.";
                    _lblAdaptiveNote.ForeColor = MutedColor;
                }

                bool bhmOn = resp.BatteryHealthManagerValue != null &&
                             resp.BatteryHealthManagerValue.IndexOf("On", StringComparison.OrdinalIgnoreCase) >= 0;
                _lblBhmInfo.Text = string.Format("Battery Health Manager:\r\n{0}",
                    string.IsNullOrEmpty(resp.BatteryHealthManagerValue) ? "--" : resp.BatteryHealthManagerValue);
                _btnToggleBhm.Text = bhmOn ? "Desactivar" : "Activar (80%)";

                // Power Saver tab update
                PowerSaverStatus ps = resp.PowerSaver;
                if (ps != null)
                {
                    string activePreset = PowerSaverController.DetectMatchingPreset(ps);
                    StyleSegmentButton(_btnPresetEco, activePreset == "eco", Color.FromArgb(26, 125, 84), GreenColor);
                    StyleSegmentButton(_btnPresetBal, activePreset == "balanced", Color.FromArgb(20, 110, 148), AccentColor);
                    StyleSegmentButton(_btnPresetPerf, activePreset == "performance", Color.FromArgb(148, 84, 28), AmberColor);

                    if (_lblOverlayLive != null)
                    {
                        _lblOverlayLive.Text = "Modo: " + PowerSaverController.FormatOverlayLabel(ps.ActiveOverlay);
                        if (string.Equals(ps.ActiveOverlay, "Efficiency", StringComparison.OrdinalIgnoreCase))
                            _lblOverlayLive.ForeColor = GreenColor;
                        else if (string.Equals(ps.ActiveOverlay, "Performance", StringComparison.OrdinalIgnoreCase))
                            _lblOverlayLive.ForeColor = AmberColor;
                        else
                            _lblOverlayLive.ForeColor = AccentColor;
                    }

                    StyleSegmentButton(_btnBoostOff, ps.CpuBoostDcMode == 0, Color.FromArgb(28, 125, 85), GreenColor);
                    StyleSegmentButton(_btnBoostEff, ps.CpuBoostDcMode == 3 || ps.CpuBoostDcMode == 4 || ps.CpuBoostDcMode == 1, Color.FromArgb(0, 125, 155), AccentColor);
                    StyleSegmentButton(_btnBoostAgg, ps.CpuBoostDcMode == 2 || ps.CpuBoostDcMode == 5, Color.FromArgb(145, 85, 30), AmberColor);

                    if (!_cmbMaxCpuDc.DroppedDown)
                    {
                        SetComboIndexIfChanged(_cmbMaxCpuDc, FindClosestIndex(MaxCpuOptions, ps.MaxCpuStateDc));
                    }
                    if (!_cmbEnergySaverDc.DroppedDown)
                    {
                        SetComboIndexIfChanged(_cmbEnergySaverDc, FindClosestIndex(EnergySaverOptions, ps.EnergySaverDcThreshold));
                    }

                    _lblEnergySaverLive.Text = ps.EnergySaverActive ? "Ahorro Win: ACTIVO" : "Ahorro Win: Inactivo";
                    _lblEnergySaverLive.ForeColor = ps.EnergySaverActive ? GreenColor : MutedColor;
                    _chkFastStartup.Checked = ps.FastStartupEnabled;
                }
                else
                {
                    _chkFastStartup.Checked = resp.FastStartupEnabled;
                }

                _chkAutoPowerOverlay.Checked = resp.Config.AutoPowerProfileEnabled;
                if (!_cmbOverlayDc.DroppedDown)
                {
                    int idx = Array.IndexOf(OverlayOptionKeys, resp.Config.DcPowerOverlay);
                    SetComboIndexIfChanged(_cmbOverlayDc, idx >= 0 ? idx : 0);
                }
                if (!_cmbOverlayAc.DroppedDown)
                {
                    int idx = Array.IndexOf(OverlayOptionKeys, resp.Config.AcPowerOverlay);
                    SetComboIndexIfChanged(_cmbOverlayAc, idx >= 0 ? idx : 1);
                }

                _chkAutoHz.Checked = resp.Config.AutoRefreshRateEnabled;
                if (!_cmbHzDc.DroppedDown && _cmbHzDc.Items.Count > 0)
                {
                    SetComboIndexIfChanged(_cmbHzDc, FindClosestIndex(_availableHz, resp.Config.DcRefreshRateHz));
                }
                if (!_cmbHzAc.DroppedDown && _cmbHzAc.Items.Count > 0)
                {
                    SetComboIndexIfChanged(_cmbHzAc, FindClosestIndex(_availableHz, resp.Config.AcRefreshRateHz));
                }

                _chkAutoBright.Checked = resp.Config.AutoBrightnessEnabled;
                if (!_cmbBrightDc.DroppedDown)
                {
                    SetComboIndexIfChanged(_cmbBrightDc, FindClosestIndex(BrightOptions, resp.Config.DcBrightnessPercent));
                }
                if (!_cmbBrightAc.DroppedDown)
                {
                    SetComboIndexIfChanged(_cmbBrightAc, FindClosestIndex(BrightOptions, resp.Config.AcBrightnessPercent));
                }

                _chkHighDrainAlert.Checked = resp.Config.AlertOnHighDrainBattery;
                if (!_cmbDrainThreshold.DroppedDown)
                {
                    SetComboIndexIfChanged(_cmbDrainThreshold, FindClosestIndex(DrainThresholds, resp.Config.HighDrainThresholdW));
                }
                _chkKeepInhibitShutdown.Checked = resp.Config.KeepInhibitOnShutdown;

                // GPU tab update
                if (resp.Gpu != null)
                {
                    GpuStatus g = resp.Gpu;
                    _lblGpuStateBig.Text = g.StateLabel;
                    if (g.StateCode == "D3cold") _lblGpuStateBig.ForeColor = AccentColor;
                    else if (g.StateCode == "D0") _lblGpuStateBig.ForeColor = AmberColor;
                    else if (g.StateCode == "DisabledPnp") _lblGpuStateBig.ForeColor = RedColor;
                    else _lblGpuStateBig.ForeColor = AmberColor;

                    string luidShort = string.IsNullOrEmpty(g.LuidHex) ? "--" : g.LuidHex;
                    _lblGpuTrio.Text = string.Format("dGPU: {0} | Audio: {1} | PCIe: {2} | {3}",
                        FormatDState(g.GpuPowerState), FormatDState(g.HdaPowerState), FormatDState(g.Gpp9PowerState), rateText);
                    if (g.AttachedMonitors != null && g.AttachedMonitors.Length > 0)
                    {
                        _lblGpuMonitors.Text = "Pantalla en dGPU: " + g.AttachedMonitors[0] + " (bloqueo activo)";
                        _lblGpuMonitors.ForeColor = RedColor;
                        _btnGpuBounce.Enabled = false;
                        _btnGpuPnpToggle.Enabled = g.IsDisabledPnp;
                    }
                    else
                    {
                        _lblGpuMonitors.Text = "Pantallas en dGPU: Ninguna (seguro) | " + luidShort;
                        _lblGpuMonitors.ForeColor = GreenColor;
                        _btnGpuBounce.Enabled = !g.IsDisabledPnp;
                        _btnGpuPnpToggle.Enabled = true;
                    }

                    if (!string.IsNullOrEmpty(g.ProcessNote))
                    {
                        _lblGpuProcNote.Text = g.ProcessNote;
                    }
                    else
                    {
                        _lblGpuProcNote.Text = "Monitor pasivo: jamás despierta la dGPU.";
                    }

                    List<string> procLines = new List<string>();
                    List<int> killList = new List<int>();
                    if (g.ActiveProcesses != null && g.ActiveProcesses.Length > 0)
                    {
                        for (int i = 0; i < g.ActiveProcesses.Length; i++)
                        {
                            GpuProcessInfo pi = g.ActiveProcesses[i];
                            string tag = pi.Protected ? " [sistema]" : "";
                            procLines.Add(string.Format("{0} (PID {1}) — {2:0.0} MB{3}",
                                pi.Name, pi.Pid, pi.DedicatedMb + pi.SharedMb, tag));
                            if (!pi.Protected) killList.Add(pi.Pid);
                        }
                    }
                    else
                    {
                        procLines.Add(g.StateCode == "D3cold"
                            ? "En reposo D3cold (~0 W). Ninguna app activa."
                            : "Ninguna app WDDM con uso >0 MB.");
                    }

                    bool listChanged = (_lstGpuProcs.Items.Count != procLines.Count);
                    if (!listChanged)
                    {
                        for (int i = 0; i < procLines.Count; i++)
                        {
                            if (!string.Equals(_lstGpuProcs.Items[i] as string, procLines[i], StringComparison.Ordinal))
                            {
                                listChanged = true;
                                break;
                            }
                        }
                    }
                    if (listChanged)
                    {
                        _lstGpuProcs.BeginUpdate();
                        try
                        {
                            _lstGpuProcs.Items.Clear();
                            for (int i = 0; i < procLines.Count; i++)
                            {
                                _lstGpuProcs.Items.Add(procLines[i]);
                            }
                        }
                        finally
                        {
                            _lstGpuProcs.EndUpdate();
                        }
                    }
                    _killablePids = killList.ToArray();
                    _btnGpuKillProcs.Enabled = (_killablePids.Length > 0);

                    if (g.IsDisabledPnp)
                    {
                        _btnGpuPnpToggle.Text = "Encender dGPU (PnP)";
                        _btnGpuPnpToggle.BackColor = Color.FromArgb(30, 120, 95);
                        _btnGpuPnpToggle.FlatAppearance.BorderColor = GreenColor;
                    }
                    else
                    {
                        _btnGpuPnpToggle.Text = "Apagar dGPU (PnP — posible +W en PCIe)";
                        _btnGpuPnpToggle.BackColor = Color.FromArgb(125, 65, 35);
                        _btnGpuPnpToggle.FlatAppearance.BorderColor = AmberColor;
                    }
                }

                if (!string.IsNullOrEmpty(resp.Error))
                {
                    _lblLastAction.Text = "Error: " + resp.Error;
                    _lblLastAction.ForeColor = AmberColor;
                }
                else if (!string.IsNullOrEmpty(resp.LastAction) && DateTime.UtcNow >= _localActionUntilUtc)
                {
                    _lblLastAction.Text = resp.LastAction;
                    _lblLastAction.ForeColor = MutedColor;
                }
            }
            finally
            {
                _updatingUi = false;
            }
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            bool createdNew;
            using (Mutex mutex = new Mutex(true, @"Local\OmenBatteryTray_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayAppContext());
            }
        }
    }
}
