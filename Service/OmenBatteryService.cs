using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using OmenBatteryManager.Shared;

namespace OmenBatteryManager.Service
{
    public class OmenBatteryService : ServiceBase
    {
        private const uint DEVICE_NOTIFY_CALLBACK = 2;
        private const uint PBT_APMSUSPEND = 4;

        private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            public DeviceNotifyCallbackRoutine Callback;
            public IntPtr Context;
        }

        [DllImport("powrprof.dll")]
        private static extern uint PowerRegisterSuspendResumeNotification(
            uint flags,
            ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
            out IntPtr registrationHandle);

        [DllImport("powrprof.dll")]
        private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

        private const int MaxIpcLineChars = 65536;

        private readonly object StateLock = new object();
        private readonly object EvalLock = new object();
        private readonly string _pipeName;
        private volatile bool _running = false;
        private Thread _evalThread;
        private Thread _pipeThread;
        private AutoResetEvent _wakeEvent = new AutoResetEvent(false);

        private DeviceNotifyCallbackRoutine _suspendCallback;
        private IntPtr _suspendNotifyHandle = IntPtr.Zero;

        private AppConfig _config;
        private StatusResponse _lastStatus;
        private RuntimeEstimator _runtimeEstimator = new RuntimeEstimator();
        private bool? _lastAcOnline = null;
        private bool _forceApplyAutoOverlay = false;
        private bool _forceNormalOnRaise = false;
        private bool _forceSyncAfterResume = false;
        private string _lastAction = "Iniciado";

        public OmenBatteryService()
            : this(Constants.PipeName)
        {
        }

        internal OmenBatteryService(string pipeName)
        {
            _pipeName = string.IsNullOrEmpty(pipeName) ? Constants.PipeName : pipeName;
            ServiceName = Constants.ServiceName;
            CanHandlePowerEvent = true;
            CanShutdown = true;
            CanStop = true;
        }

        internal void SignalWake()
        {
            try
            {
                AutoResetEvent ev = _wakeEvent;
                if (ev != null)
                {
                    ev.Set();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch
            {
            }
        }

        protected override void OnStart(string[] args)
        {
            StartCore();
        }

        protected override void OnStop()
        {
            StopCore();
        }

        private void EnsureGpuEnabledForPowerTransition(string reason)
        {
            try
            {
                if (GpuPowerController.IsGpuDisabledPnp())
                {
                    Logger.Write(reason + ": dGPU NVIDIA estaba deshabilitada PnP; re-habilitando para evitar BSOD/FastStartup.");
                    GpuPowerController.EnableGpuPnp();
                }
            }
            catch (Exception ex)
            {
                Logger.Write(reason + " GPU restore error: " + ex.Message);
            }
        }

        private uint OnSuspendResumeCallback(IntPtr context, uint type, IntPtr setting)
        {
            try
            {
                if (type == PBT_APMSUSPEND)
                {
                    Logger.Write("ModernStandby/Suspend callback (PBT_APMSUSPEND).");
                    EnsureGpuEnabledForPowerTransition("S0ix/Suspend");
                }
                else
                {
                    Logger.Write("SuspendResume callback type=" + type.ToString());
                    _runtimeEstimator.Reset();
                    lock (StateLock)
                    {
                        _forceSyncAfterResume = true;
                    }
                    SignalWake();
                }
            }
            catch (Exception ex)
            {
                Logger.Write("OnSuspendResumeCallback error: " + ex.Message);
            }
            return 0;
        }

        protected override void OnShutdown()
        {
            EnsureGpuEnabledForPowerTransition("OnShutdown");
            try
            {
                bool keepInhibit = false;
                lock (StateLock)
                {
                    keepInhibit = (_config != null && _config.KeepInhibitOnShutdown);
                }
                if (!keepInhibit)
                {
                    Logger.Write("OnShutdown: restaurando EC a modo Normal.");
                    HpWmiController.SetEcChargeMode(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Write("OnShutdown error: " + ex.Message);
            }
            StopCore();
        }

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            if (powerStatus == PowerBroadcastStatus.Suspend)
            {
                EnsureGpuEnabledForPowerTransition("OnPowerEvent.Suspend");
            }
            else if (powerStatus == PowerBroadcastStatus.ResumeAutomatic ||
                     powerStatus == PowerBroadcastStatus.ResumeSuspend ||
                     powerStatus == PowerBroadcastStatus.ResumeCritical ||
                     powerStatus == PowerBroadcastStatus.PowerStatusChange)
            {
                Logger.Write("OnPowerEvent: " + powerStatus.ToString());
                if (powerStatus != PowerBroadcastStatus.PowerStatusChange)
                {
                    _runtimeEstimator.Reset();
                    lock (StateLock)
                    {
                        _forceSyncAfterResume = true;
                    }
                }
                SignalWake();
            }
            return base.OnPowerEvent(powerStatus);
        }

        public void StartCore()
        {
            StartCoreInternal(true, true);
        }

        internal void StartPipeOnlyForTest()
        {
            StartCoreInternal(false, false);
        }

        private void StartCoreInternal(bool startEvalLoop, bool registerPowerNotifications)
        {
            if (_wakeEvent == null)
            {
                _wakeEvent = new AutoResetEvent(false);
            }
            _config = startEvalLoop ? ConfigStore.Load() : new AppConfig();
            _forceApplyAutoOverlay = _config.AutoPowerProfileEnabled;
            _lastStatus = new StatusResponse();
            _lastStatus.Config = _config.Clone();
            _running = true;

            if (registerPowerNotifications)
            {
                try
                {
                    _suspendCallback = new DeviceNotifyCallbackRoutine(OnSuspendResumeCallback);
                    DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS param = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS();
                    param.Callback = _suspendCallback;
                    param.Context = IntPtr.Zero;
                    uint rc = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref param, out _suspendNotifyHandle);
                    Logger.Write(string.Format("PowerRegisterSuspendResumeNotification rc={0} handle=0x{1:X}", rc, _suspendNotifyHandle.ToInt64()));
                }
                catch (Exception ex)
                {
                    Logger.Write("PowerRegisterSuspendResumeNotification error: " + ex.Message);
                }
            }

            if (startEvalLoop)
            {
                Logger.Write(string.Format("Servicio iniciado. LimitEnabled={0}, MaxLimit={1}%, Hysteresis={2}%, OneTimeFullCharge={3}",
                    _config.LimitEnabled, _config.MaxLimit, _config.Hysteresis, _config.OneTimeFullCharge));

                _evalThread = new Thread(EvalLoop);
                _evalThread.IsBackground = true;
                _evalThread.Start();
            }

            _pipeThread = new Thread(PipeServerLoop);
            _pipeThread.IsBackground = true;
            _pipeThread.Start();
        }

        public void StopCore()
        {
            if (!_running && _evalThread == null && _pipeThread == null && _suspendNotifyHandle == IntPtr.Zero)
            {
                return;
            }
            _running = false;
            SignalWake();
            if (_suspendNotifyHandle != IntPtr.Zero)
            {
                try
                {
                    PowerUnregisterSuspendResumeNotification(_suspendNotifyHandle);
                }
                catch { }
                _suspendNotifyHandle = IntPtr.Zero;
            }
            bool evalExited = true;
            try
            {
                if (_evalThread != null && _evalThread.IsAlive)
                {
                    evalExited = _evalThread.Join(2000);
                }
            }
            catch { }
            _evalThread = null;
            try
            {
                if (_pipeThread != null && _pipeThread.IsAlive)
                {
                    _pipeThread.Join(1500);
                }
            }
            catch { }
            _pipeThread = null;
            if (evalExited && _wakeEvent != null)
            {
                AutoResetEvent ev = _wakeEvent;
                _wakeEvent = null;
                try { ev.Close(); } catch { }
            }
            Logger.Write("Servicio detenido.");
        }

        private void EvalLoop()
        {
            while (_running)
            {
                try
                {
                    EvaluateAndApply(true, false);
                }
                catch (Exception ex)
                {
                    Logger.Write("EvalLoop error: " + ex.Message);
                }
                AutoResetEvent ev = _wakeEvent;
                if (ev == null || !_running) break;
                try { ev.WaitOne(15000); }
                catch (ObjectDisposedException) { break; }
            }
        }

        private StatusResponse EvaluateAndApply(bool allowEcWrite, bool includeGpuProcesses)
        {
            return EvaluateAndApply(allowEcWrite, includeGpuProcesses, false, false);
        }

        private StatusResponse EvaluateAndApply(bool allowEcWrite, bool includeGpuProcesses, bool forceRefresh)
        {
            return EvaluateAndApply(allowEcWrite, includeGpuProcesses, forceRefresh, false);
        }

        private StatusResponse EvaluateAndApply(bool allowEcWrite, bool includeGpuProcesses, bool forceRefresh, bool syncGpuScan)
        {
            lock (EvalLock)
            {
                return EvaluateAndApplyLocked(allowEcWrite, includeGpuProcesses, forceRefresh, syncGpuScan);
            }
        }

        private StatusResponse EvaluateAndApplyLocked(bool allowEcWrite, bool includeGpuProcesses, bool forceRefresh, bool syncGpuScan)
        {
            TelemetryResult tel = HpWmiController.ReadBatteryTelemetry(!forceRefresh);
            EcResult ec = HpWmiController.ReadEcChargeOverride();
            BiosSettingsResult bios = HpWmiController.ReadBiosBatterySettings(forceRefresh);

            AppConfig cfgCopy;
            bool forceNormal;
            bool forceResume;
            string actionNote = "";
            string errorNote = "";

            lock (StateLock)
            {
                if (_config == null) _config = ConfigStore.Load();
                if (_config.OneTimeFullCharge && !tel.AcOnline)
                {
                    _config.OneTimeFullCharge = false;
                    ConfigStore.Save(_config);
                    actionNote = "Batería desconectada: modo 100% único desactivado automáticamente.";
                    Logger.Write(actionNote);
                }
                cfgCopy = _config.Clone();
                forceNormal = _forceNormalOnRaise;
                forceResume = _forceSyncAfterResume;
            }

            if (!ec.Ok)
            {
                errorNote = ec.Error;
            }
            else if (!bios.Ok && string.IsNullOrEmpty(errorNote))
            {
                errorNote = bios.Error;
            }

            if (allowEcWrite && ec.Ok)
            {
                bool? desiredInhibit = null;
                if (!cfgCopy.LimitEnabled || cfgCopy.OneTimeFullCharge || cfgCopy.MaxLimit >= 100)
                {
                    desiredInhibit = false;
                }
                else
                {
                    int resumeAt = Math.Max(20, cfgCopy.MaxLimit - cfgCopy.Hysteresis);
                    if (tel.BatteryPercent >= cfgCopy.MaxLimit)
                    {
                        desiredInhibit = true;
                    }
                    else if (tel.BatteryPercent <= resumeAt)
                    {
                        desiredInhibit = false;
                    }
                    else if (forceNormal)
                    {
                        desiredInhibit = false;
                    }
                }

                if (desiredInhibit.HasValue && tel.AcOnline)
                {
                    bool isInhibited = string.Equals(ec.Mode, "Inhibit", StringComparison.Ordinal);
                    bool isNonInhibited = HpWmiController.IsNonInhibitedOperationalMode(ec.Mode);

                    if (desiredInhibit.Value)
                    {
                        if (!isInhibited || forceResume)
                        {
                            EcResult writeRes = HpWmiController.SetEcChargeMode(true);
                            if (writeRes.Ok)
                            {
                                ec = writeRes;
                                actionNote = forceResume && isInhibited
                                    ? "Límite reafirmado tras reanudar suspensión."
                                    : string.Format("EC cambiado a Inhibit (batería {0}%, límite {1}%, hex=[{2}])",
                                        tel.BatteryPercent, cfgCopy.MaxLimit, ec.RawHex);
                                Logger.Write(actionNote);
                            }
                            else
                            {
                                errorNote = writeRes.Error;
                                Logger.Write("Fallo al cambiar EC a Inhibit: " + writeRes.Error);
                                ec = HpWmiController.ReadEcChargeOverride();
                            }
                        }
                    }
                    else
                    {
                        if (isInhibited || !isNonInhibited)
                        {
                            EcResult writeRes = HpWmiController.SetEcChargeMode(false);
                            if (writeRes.Ok)
                            {
                                ec = writeRes;
                                actionNote = string.Format("EC cambiado a {0} (batería {1}%, límite {2}%, hex=[{3}])",
                                    ec.Mode, tel.BatteryPercent, cfgCopy.MaxLimit, ec.RawHex);
                                Logger.Write(actionNote);
                            }
                            else
                            {
                                errorNote = writeRes.Error;
                                Logger.Write("Fallo al cambiar EC a Normal: " + writeRes.Error);
                                ec = HpWmiController.ReadEcChargeOverride();
                            }
                        }
                    }
                }

                lock (StateLock)
                {
                    if (forceNormal && HpWmiController.IsNonInhibitedOperationalMode(ec.Mode))
                    {
                        _forceNormalOnRaise = false;
                    }
                    if (tel.AcOnline)
                    {
                        _forceSyncAfterResume = false;
                    }
                }
            }

            // Automatic AC/Battery Windows Power Overlay switching (only on AC/DC transition or explicit config update)
            if (allowEcWrite)
            {
                bool acChanged = false;
                bool forceOverlay = false;
                lock (StateLock)
                {
                    if (!_lastAcOnline.HasValue || _lastAcOnline.Value != tel.AcOnline)
                    {
                        acChanged = _lastAcOnline.HasValue;
                        _lastAcOnline = tel.AcOnline;
                    }
                    forceOverlay = _forceApplyAutoOverlay;
                    if (forceOverlay)
                    {
                        _forceApplyAutoOverlay = false;
                    }
                }

                if (cfgCopy.AutoPowerProfileEnabled && (acChanged || forceOverlay))
                {
                    string desiredOverlay = tel.AcOnline ? cfgCopy.AcPowerOverlay : cfgCopy.DcPowerOverlay;
                    PowerSaverStatus psCheck = PowerSaverController.ReadStatus(tel.EnergySaverActive, tel.FastStartupEnabled);
                    if (!string.Equals(psCheck.ActiveOverlay, desiredOverlay, StringComparison.OrdinalIgnoreCase))
                    {
                        string ovErr;
                        if (PowerSaverController.SetPowerOverlay(desiredOverlay, out ovErr))
                        {
                            string msg = string.Format("Modo Windows auto ({0}): {1}",
                                tel.AcOnline ? "AC" : "Batería", PowerSaverController.FormatOverlayLabel(desiredOverlay));
                            if (string.IsNullOrEmpty(actionNote)) actionNote = msg;
                            Logger.Write(msg);
                        }
                        else
                        {
                            Logger.Write("Fallo al cambiar modo Windows auto: " + ovErr);
                        }
                    }
                }
            }

            GpuStatus gpu = GpuPowerController.ReadGpuStatus(includeGpuProcesses, forceRefresh, syncGpuScan);
            RuntimeEstimate runtime = _runtimeEstimator.UpdateAndEstimate(tel, cfgCopy, ec.Mode);
            PowerSaverStatus powerSaver = PowerSaverController.ReadStatus(tel.EnergySaverActive, tel.FastStartupEnabled);

            StatusResponse resp = new StatusResponse();
            resp.Ok = string.IsNullOrEmpty(errorNote);
            resp.Error = errorNote;
            resp.BatteryPercent = tel.BatteryPercent;
            resp.AcOnline = tel.AcOnline;
            resp.Charging = tel.Charging;
            resp.Discharging = tel.Discharging;
            resp.RemainingMwh = tel.RemainingMwh;
            resp.FullChargedMwh = tel.FullChargedMwh;
            resp.VoltageMv = tel.VoltageMv;
            resp.ChargeRateMw = tel.ChargeRateMw;
            resp.DischargeRateMw = tel.DischargeRateMw;
            resp.CycleCount = tel.CycleCount;
            resp.EcMode = ec.Mode;
            resp.EcRawHex = ec.RawHex;
            resp.Config = cfgCopy;
            resp.AdaptiveExtenderValue = bios.AdaptiveExtenderValue;
            resp.AdaptiveExtenderStatus = bios.AdaptiveExtenderStatus;
            resp.BatteryHealthManagerValue = bios.BatteryHealthManagerValue;
            resp.FastStartupEnabled = tel.FastStartupEnabled;
            resp.Gpu = gpu;
            resp.Runtime = runtime;
            resp.PowerSaver = powerSaver;
            resp.TimestampUtc = DateTime.UtcNow.ToString("o");

            lock (StateLock)
            {
                if (!string.IsNullOrEmpty(actionNote))
                {
                    _lastAction = actionNote;
                }
                resp.LastAction = _lastAction;
                _lastStatus = resp;
            }
            return resp;
        }

        internal static PipeSecurity CreatePipeSecurity()
        {
            PipeSecurity ps = new PipeSecurity();
            SecurityIdentifier networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
            SecurityIdentifier systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            // Deny remote SMB network clients; allow only local authenticated users & administrators.
            ps.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
            ps.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(adminsSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            try
            {
                using (WindowsIdentity currentId = WindowsIdentity.GetCurrent())
                {
                    if (currentId != null && currentId.User != null &&
                        currentId.User != systemSid && currentId.User != adminsSid)
                    {
                        // Needed so --console / non-LocalSystem runs can create multiple pipe server instances.
                        // Under LocalSystem service, currentId.User == systemSid so no extra SID is added.
                        ps.AddAccessRule(new PipeAccessRule(currentId.User, PipeAccessRights.FullControl, AccessControlType.Allow));
                    }
                }
            }
            catch
            {
            }
            ps.AddAccessRule(new PipeAccessRule(authUsersSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return ps;
        }

        internal static string ReadBoundedLine(StreamReader reader, int maxChars, out bool truncated)
        {
            truncated = false;
            if (reader == null) return null;
            StringBuilder sb = new StringBuilder();
            bool sawAnyChar = false;
            while (true)
            {
                int ch = reader.Read();
                if (ch == -1)
                {
                    return sawAnyChar ? sb.ToString() : null;
                }
                sawAnyChar = true;
                if (ch == '\n')
                {
                    break;
                }
                if (ch == '\r')
                {
                    if (reader.Peek() == '\n')
                    {
                        reader.Read();
                    }
                    break;
                }
                if (sb.Length >= maxChars)
                {
                    truncated = true;
                    // Drain up to a modest cap or EOF so the client can read our error cleanly.
                    int drained = 0;
                    while (drained < maxChars)
                    {
                        int d = reader.Read();
                        if (d == -1 || d == '\n') break;
                        drained++;
                    }
                    return sb.ToString();
                }
                sb.Append((char)ch);
            }
            return sb.ToString();
        }

        private void PipeServerLoop()
        {
            PipeSecurity ps = CreatePipeSecurity();
            while (_running)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        4,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        4096,
                        4096,
                        ps);

                    IAsyncResult ar = server.BeginWaitForConnection(null, null);
                    while (_running && !ar.AsyncWaitHandle.WaitOne(500))
                    {
                    }
                    if (!_running)
                    {
                        try { server.Dispose(); } catch { }
                        break;
                    }
                    server.EndWaitForConnection(ar);

                    NamedPipeServerStream clientPipe = server;
                    server = null;
                    ThreadPool.QueueUserWorkItem(delegate(object state)
                    {
                        HandlePipeClient((NamedPipeServerStream)state);
                    }, clientPipe);
                }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        Logger.Write("PipeServerLoop error: " + ex.Message);
                        Thread.Sleep(500);
                    }
                    if (server != null)
                    {
                        try { server.Dispose(); } catch { }
                    }
                }
            }
        }

        private void HandlePipeClient(NamedPipeServerStream pipe)
        {
            using (pipe)
            {
                try
                {
                    using (StreamReader reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                    using (StreamWriter writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true))
                    {
                        bool truncated;
                        string line = ReadBoundedLine(reader, MaxIpcLineChars, out truncated);
                        if (line == null && !truncated)
                        {
                            // Client disconnected immediately without sending a request.
                            return;
                        }

                        StatusResponse resp;
                        if (truncated)
                        {
                            resp = new StatusResponse();
                            resp.Ok = false;
                            resp.Error = "Solicitud IPC demasiado grande (máx. 64 KB).";
                        }
                        else if (string.IsNullOrEmpty(line.Trim()))
                        {
                            resp = EvaluateAndApply(false, false);
                        }
                        else
                        {
                            try
                            {
                                IpcRequest req = JsonHelper.Deserialize<IpcRequest>(line);
                                resp = ProcessRequest(req);
                            }
                            catch (Exception parseEx)
                            {
                                resp = new StatusResponse();
                                resp.Ok = false;
                                resp.Error = "Solicitud IPC inválida: " + parseEx.Message;
                            }
                        }
                        writer.WriteLine(JsonHelper.Serialize(resp));
                        writer.Flush();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Write("HandlePipeClient error: " + ex.Message);
                }
            }
        }

        private StatusResponse ProcessRequest(IpcRequest req)
        {
            if (req == null || string.IsNullOrEmpty(req.Action))
            {
                return EvaluateAndApply(false, false);
            }

            string action = req.Action.Trim().ToLowerInvariant();
            if (action == "get_status")
            {
                StatusResponse cached;
                AppConfig cfgCopy;
                string cachedAction;
                lock (StateLock)
                {
                    cached = _lastStatus;
                    cfgCopy = _config != null ? _config.Clone() : new AppConfig();
                    cachedAction = _lastAction;
                }

                if (cached != null && (cached.BatteryPercent > 0 || cached.FullChargedMwh > 0))
                {
                    TelemetryResult tel = HpWmiController.ReadBatteryTelemetry(true);
                    if (cached.AcOnline != tel.AcOnline)
                    {
                        SignalWake();
                    }
                    string effectiveEcMode = (!tel.AcOnline && string.Equals(cached.EcMode, "Inhibit", StringComparison.OrdinalIgnoreCase))
                        ? "Normal"
                        : cached.EcMode;
                    GpuStatus gpu = GpuPowerController.ReadGpuStatus(req.IncludeGpuProcesses, false, false);
                    RuntimeEstimate rt = _runtimeEstimator.UpdateAndEstimate(tel, cfgCopy, effectiveEcMode);
                    PowerSaverStatus ps = PowerSaverController.ReadStatus(tel.EnergySaverActive, tel.FastStartupEnabled);

                    StatusResponse snap = new StatusResponse();
                    snap.Ok = cached.Ok;
                    snap.Error = cached.Error;
                    snap.BatteryPercent = tel.BatteryPercent;
                    snap.AcOnline = tel.AcOnline;
                    snap.Charging = tel.Charging;
                    snap.Discharging = tel.Discharging;
                    snap.RemainingMwh = tel.RemainingMwh;
                    snap.FullChargedMwh = tel.FullChargedMwh;
                    snap.VoltageMv = tel.VoltageMv;
                    snap.ChargeRateMw = tel.ChargeRateMw;
                    snap.DischargeRateMw = tel.DischargeRateMw;
                    snap.CycleCount = tel.CycleCount;
                    snap.EcMode = effectiveEcMode;
                    snap.EcRawHex = cached.EcRawHex;
                    snap.Config = cfgCopy;
                    snap.AdaptiveExtenderValue = cached.AdaptiveExtenderValue;
                    snap.AdaptiveExtenderStatus = cached.AdaptiveExtenderStatus;
                    snap.BatteryHealthManagerValue = cached.BatteryHealthManagerValue;
                    snap.FastStartupEnabled = tel.FastStartupEnabled;
                    snap.LastAction = cachedAction;
                    snap.Gpu = gpu;
                    snap.Runtime = rt;
                    snap.PowerSaver = ps;
                    snap.TimestampUtc = DateTime.UtcNow.ToString("o");
                    return snap;
                }
                return EvaluateAndApply(false, req.IncludeGpuProcesses, false);
            }
            else if (action == "recheck")
            {
                return EvaluateAndApply(true, req.IncludeGpuProcesses, true);
            }
            else if (action == "set_config")
            {
                lock (StateLock)
                {
                    if (_config == null) _config = ConfigStore.Load();
                    int oldLimit = _config.MaxLimit;
                    if (req.LimitEnabled.HasValue) _config.LimitEnabled = req.LimitEnabled.Value;
                    if (req.MaxLimit.HasValue) _config.MaxLimit = req.MaxLimit.Value;
                    if (req.Hysteresis.HasValue) _config.Hysteresis = req.Hysteresis.Value;
                    if (req.OneTimeFullCharge.HasValue) _config.OneTimeFullCharge = req.OneTimeFullCharge.Value;
                    if (req.KeepInhibitOnShutdown.HasValue) _config.KeepInhibitOnShutdown = req.KeepInhibitOnShutdown.Value;

                    if (req.AutoPowerProfileEnabled.HasValue)
                    {
                        _config.AutoPowerProfileEnabled = req.AutoPowerProfileEnabled.Value;
                        if (_config.AutoPowerProfileEnabled) _forceApplyAutoOverlay = true;
                    }
                    if (!string.IsNullOrEmpty(req.AcPowerOverlay))
                    {
                        _config.AcPowerOverlay = req.AcPowerOverlay;
                        if (_config.AutoPowerProfileEnabled) _forceApplyAutoOverlay = true;
                    }
                    if (!string.IsNullOrEmpty(req.DcPowerOverlay))
                    {
                        _config.DcPowerOverlay = req.DcPowerOverlay;
                        if (_config.AutoPowerProfileEnabled) _forceApplyAutoOverlay = true;
                    }
                    if (req.AutoRefreshRateEnabled.HasValue) _config.AutoRefreshRateEnabled = req.AutoRefreshRateEnabled.Value;
                    if (req.AcRefreshRateHz.HasValue) _config.AcRefreshRateHz = req.AcRefreshRateHz.Value;
                    if (req.DcRefreshRateHz.HasValue) _config.DcRefreshRateHz = req.DcRefreshRateHz.Value;
                    if (req.AutoBrightnessEnabled.HasValue) _config.AutoBrightnessEnabled = req.AutoBrightnessEnabled.Value;
                    if (req.AcBrightnessPercent.HasValue) _config.AcBrightnessPercent = req.AcBrightnessPercent.Value;
                    if (req.DcBrightnessPercent.HasValue) _config.DcBrightnessPercent = req.DcBrightnessPercent.Value;
                    if (req.AlertOnHighDrainBattery.HasValue) _config.AlertOnHighDrainBattery = req.AlertOnHighDrainBattery.Value;
                    if (req.HighDrainThresholdW.HasValue) _config.HighDrainThresholdW = req.HighDrainThresholdW.Value;

                    _config.Normalize();
                    if (_config.MaxLimit > oldLimit)
                    {
                        _forceNormalOnRaise = true;
                    }
                    ConfigStore.Save(_config);
                    bool touchedLimit = req.LimitEnabled.HasValue || req.MaxLimit.HasValue ||
                                        req.Hysteresis.HasValue || req.OneTimeFullCharge.HasValue;
                    if (touchedLimit)
                    {
                        _lastAction = string.Format("Config actualizada: Límite={0} ({1}%), 100%x1={2}",
                            _config.LimitEnabled ? "ON" : "OFF",
                            _config.MaxLimit,
                            _config.OneTimeFullCharge ? "ON" : "OFF");
                    }
                    else
                    {
                        _lastAction = "Configuración de ahorro y automatización guardada.";
                    }
                    Logger.Write(_lastAction);
                }
                StatusResponse resp = EvaluateAndApply(true, false);
                SignalWake();
                return resp;
            }
            else if (action == "set_power_saver")
            {
                System.Collections.Generic.List<string> changes = new System.Collections.Generic.List<string>();
                System.Collections.Generic.List<string> errors = new System.Collections.Generic.List<string>();
                string err;

                if (req.CpuBoostDcMode.HasValue)
                {
                    if (PowerSaverController.SetCpuBoostDcMode(req.CpuBoostDcMode.Value, out err))
                        changes.Add("Boost Bat=" + PowerSaverController.FormatBoostModeLabel(req.CpuBoostDcMode.Value));
                    else
                        errors.Add(err);
                }
                if (req.MaxCpuStateDc.HasValue)
                {
                    int clampedCpu = Math.Max(50, Math.Min(100, req.MaxCpuStateDc.Value));
                    if (PowerSaverController.SetMaxCpuStateDc(clampedCpu, out err))
                        changes.Add("CPU máx Bat=" + clampedCpu + "%");
                    else
                        errors.Add(err);
                }
                if (req.EnergySaverDcThreshold.HasValue)
                {
                    int clampedEs = Math.Max(0, Math.Min(100, req.EnergySaverDcThreshold.Value));
                    if (PowerSaverController.SetEnergySaverDcThreshold(clampedEs, out err))
                        changes.Add("Ahorro Win=" + clampedEs + "%");
                    else
                        errors.Add(err);
                }
                if (req.PcieAspmDc.HasValue)
                {
                    int clampedAspm = Math.Max(0, Math.Min(2, req.PcieAspmDc.Value));
                    if (PowerSaverController.SetPcieAspmDc(clampedAspm, out err))
                        changes.Add("ASPM Bat=" + clampedAspm);
                    else
                        errors.Add(err);
                }
                if (!string.IsNullOrEmpty(req.PowerOverlay))
                {
                    if (PowerSaverController.SetPowerOverlay(req.PowerOverlay, out err))
                        changes.Add("Modo Win=" + PowerSaverController.FormatOverlayLabel(req.PowerOverlay));
                    else
                        errors.Add(err);
                }
                if (req.FastStartupEnabled.HasValue)
                {
                    if (PowerSaverController.SetFastStartup(req.FastStartupEnabled.Value, out err))
                    {
                        HpWmiController.InvalidateSlowCache();
                        changes.Add("FastStartup=" + (req.FastStartupEnabled.Value ? "ON" : "OFF"));
                    }
                    else
                        errors.Add(err);
                }

                string msg = changes.Count > 0 ? ("Ahorro: " + string.Join(", ", changes.ToArray())) : "Sin cambios de ahorro.";
                Logger.Write("set_power_saver => " + msg + (errors.Count > 0 ? (" | ERR: " + string.Join("; ", errors.ToArray())) : ""));

                StatusResponse resp = EvaluateAndApply(false, false, true);
                if (errors.Count > 0)
                {
                    resp.Ok = false;
                    resp.Error = string.Join(" | ", errors.ToArray());
                }
                else
                {
                    resp.LastAction = msg;
                    lock (StateLock) { _lastAction = msg; }
                }
                return resp;
            }
            else if (action == "apply_power_preset")
            {
                string summary, err;
                bool ok = PowerSaverController.ApplyPreset(req.PowerPreset, out summary, out err);
                Logger.Write(string.Format("apply_power_preset('{0}') => Ok={1} Summary='{2}' Err='{3}'",
                    req.PowerPreset, ok, summary, err));
                StatusResponse resp = EvaluateAndApply(false, false, true);
                if (!ok)
                {
                    resp.Ok = false;
                    resp.Error = err;
                }
                else
                {
                    resp.LastAction = summary;
                    lock (StateLock) { _lastAction = summary; }
                }
                return resp;
            }
            else if (action == "set_bios_setting")
            {
                string err;
                bool ok = HpWmiController.SetBiosBatterySetting(req.BiosName, req.BiosValue, out err);
                Logger.Write(string.Format("SetBIOSSetting('{0}' = '{1}') => Ok={2} Err='{3}'",
                    req.BiosName, req.BiosValue, ok, err));
                StatusResponse resp = EvaluateAndApply(false, false);
                if (!ok)
                {
                    resp.Ok = false;
                    resp.Error = err;
                }
                else
                {
                    resp.LastAction = string.Format("BIOS: {0} -> {1}", req.BiosName, req.BiosValue);
                    lock (StateLock) { _lastAction = resp.LastAction; }
                }
                return resp;
            }
            else if (action == "gpu_sleep_bounce")
            {
                GpuStatus g = GpuPowerController.SleepBounceGpu();
                StatusResponse resp = EvaluateAndApply(false, false);
                resp.Gpu = g;
                if (!string.IsNullOrEmpty(g.Error))
                {
                    resp.Ok = false;
                    resp.Error = g.Error;
                }
                else
                {
                    resp.LastAction = g.LastGpuAction;
                    lock (StateLock) { _lastAction = resp.LastAction; }
                }
                return resp;
            }
            else if (action == "gpu_disable_pnp")
            {
                GpuStatus g = GpuPowerController.DisableGpuPnp();
                StatusResponse resp = EvaluateAndApply(false, false);
                resp.Gpu = g;
                if (!string.IsNullOrEmpty(g.Error))
                {
                    resp.Ok = false;
                    resp.Error = g.Error;
                }
                else
                {
                    resp.LastAction = g.LastGpuAction;
                    lock (StateLock) { _lastAction = resp.LastAction; }
                }
                return resp;
            }
            else if (action == "gpu_enable_pnp")
            {
                GpuStatus g = GpuPowerController.EnableGpuPnp();
                StatusResponse resp = EvaluateAndApply(false, false);
                resp.Gpu = g;
                if (!string.IsNullOrEmpty(g.Error))
                {
                    resp.Ok = false;
                    resp.Error = g.Error;
                }
                else
                {
                    resp.LastAction = g.LastGpuAction;
                    lock (StateLock) { _lastAction = resp.LastAction; }
                }
                return resp;
            }
            else if (action == "gpu_kill_pids")
            {
                string summary = GpuPowerController.KillSafeUserProcesses(req.Pids);
                Thread.Sleep(400);
                StatusResponse resp = EvaluateAndApply(false, true, true, true);
                resp.LastAction = summary;
                lock (StateLock) { _lastAction = summary; }
                return resp;
            }
            else
            {
                StatusResponse r = EvaluateAndApply(false, false);
                r.Ok = false;
                r.Error = "Acción IPC desconocida: " + req.Action;
                return r;
            }
        }

        private static void PrintGpuCheck(string label)
        {
            GpuStatus g = GpuPowerController.ReadGpuStatus(true, true, true);
            Console.WriteLine(string.Format("GPU ({0}): Found={1} State={2} ({3}) Trio=D{4}/D{5}/D{6} LUID={7} Monitors={8} ActiveProcs={9}",
                label, g.Found, g.StateCode, g.StateLabel, g.GpuPowerState, g.HdaPowerState, g.Gpp9PowerState,
                g.LuidHex, g.AttachedMonitors.Length, g.ActiveProcesses.Length));
        }

        private static int RunSelfTest()
        {
            Console.WriteLine("=== OmenBatteryManager Live Self-Test ===");
            TelemetryResult tel = HpWmiController.ReadBatteryTelemetry();
            Console.WriteLine(string.Format("Battery: {0}% | AC={1} | Charging={2} | {3}/{4} mWh | {5} mV | Disch={6} mW | Chg={7} mW | Cycles={8} | FastStartup={9}",
                tel.BatteryPercent, tel.AcOnline, tel.Charging, tel.RemainingMwh, tel.FullChargedMwh,
                tel.VoltageMv, tel.DischargeRateMw, tel.ChargeRateMw, tel.CycleCount, tel.FastStartupEnabled));

            RuntimeEstimator est = new RuntimeEstimator();
            RuntimeEstimate rt = est.UpdateAndEstimate(tel, ConfigStore.Load(), "Unknown");
            Console.WriteLine(string.Format("Runtime: State={0} | Label='{1}' | End='{2}' | Inst={3:0.0}W | Avg={4:0.0}W | WinEst={5}m",
                rt.State, rt.Label, rt.EndTimeText, rt.InstantPowerW, rt.AvgPowerW, rt.WindowsEstimatedMinutes));

            PowerSaverStatus ps = PowerSaverController.ReadStatus(tel.EnergySaverActive, tel.FastStartupEnabled);
            Console.WriteLine(string.Format("PowerSaver: BoostDC={0}({1}) | MaxCpuDC={2}% | ESThreshDC={3}% (Active={4}) | ASPM_DC={5} | Overlay={6} | Err='{7}'",
                ps.CpuBoostDcMode, PowerSaverController.FormatBoostModeLabel(ps.CpuBoostDcMode),
                ps.MaxCpuStateDc, ps.EnergySaverDcThreshold, ps.EnergySaverActive,
                ps.PcieAspmDc, ps.ActiveOverlay, ps.Error));

            BiosSettingsResult bios = HpWmiController.ReadBiosBatterySettings();
            Console.WriteLine(string.Format("BIOS Ok={0} | AdaptiveExtender='{1}' (Status='{2}') | BatteryHealthManager='{3}' | Err='{4}'",
                bios.Ok, bios.AdaptiveExtenderValue, bios.AdaptiveExtenderStatus, bios.BatteryHealthManagerValue, bios.Error));

            PrintGpuCheck("PRE");

            EcResult baseline = HpWmiController.ReadEcChargeOverride();
            Console.WriteLine(string.Format("GBCO Baseline: Ok={0} Mode='{1}' Hex=[{2}] Sign='{3}' RC={4} Err='{5}'",
                baseline.Ok, baseline.Mode, baseline.RawHex, baseline.Sign, baseline.ReturnCode, baseline.Error));
            if (!baseline.Ok)
            {
                Console.WriteLine("SELF-TEST FAIL: No se pudo leer GBCO baseline.");
                return 1;
            }

            if (!tel.AcOnline)
            {
                Console.WriteLine("OMITIDO (en batería): prueba de escritura SBCO solo aplica con cargador conectado.");
                PrintGpuCheck("POST");
                Console.WriteLine("SELF-TEST PASS: Lecturas EC/BIOS y telemetría GPU Zero-Wake verificadas (modo batería).");
                return 0;
            }

            Console.WriteLine("Probando SBCO -> Inhibit (0x05)...");
            EcResult inhibitRes = HpWmiController.SetEcChargeMode(true);
            Console.WriteLine(string.Format("SBCO Inhibit Verify: Ok={0} Mode='{1}' Hex=[{2}] Err='{3}'",
                inhibitRes.Ok, inhibitRes.Mode, inhibitRes.RawHex, inhibitRes.Error));

            Console.WriteLine("Restaurando SBCO -> Normal (0x00)...");
            EcResult normalRes = HpWmiController.SetEcChargeMode(false);
            Console.WriteLine(string.Format("SBCO Normal Verify: Ok={0} Mode='{1}' Hex=[{2}] Err='{3}'",
                normalRes.Ok, normalRes.Mode, normalRes.RawHex, normalRes.Error));

            PrintGpuCheck("POST");

            if (!inhibitRes.Ok)
            {
                Console.WriteLine("SELF-TEST FAIL: SBCO Inhibit (0x05) no modificó GBCO.");
                return 2;
            }
            if (!normalRes.Ok)
            {
                Console.WriteLine("SELF-TEST FAIL: SBCO Normal (0x00) no restauró GBCO.");
                return 3;
            }

            Console.WriteLine("SELF-TEST PASS: Control EC 0x2B (GBCO/SBCO) y telemetría GPU Zero-Wake verificados.");
            return 0;
        }

        private static int RunRestoreNormal()
        {
            if (GpuPowerController.IsGpuDisabledPnp())
            {
                GpuPowerController.EnableGpuPnp();
            }
            EcResult res = HpWmiController.SetEcChargeMode(false);
            Console.WriteLine(string.Format("RestoreNormal: Ok={0} Mode='{1}' Hex=[{2}] Err='{3}'",
                res.Ok, res.Mode, res.RawHex, res.Error));
            return res.Ok ? 0 : 1;
        }

        public static int Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                try { Console.OutputEncoding = Encoding.UTF8; } catch { }
                string mode = args[0].Trim().ToLowerInvariant();
                if (mode == "--self-test")
                {
                    return RunSelfTest();
                }
                if (mode == "--restore-normal")
                {
                    return RunRestoreNormal();
                }
                if (mode == "--console")
                {
                    OmenBatteryService svc = new OmenBatteryService();
                    svc.StartCore();
                    Console.WriteLine("Ejecutando en modo consola. Pulsa Enter para salir...");
                    Console.ReadLine();
                    svc.StopCore();
                    return 0;
                }
            }

            ServiceBase.Run(new OmenBatteryService());
            return 0;
        }
    }
}
