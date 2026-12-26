using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;

namespace OmenBatteryManager.TrayApp
{
    public class DisplayRefreshInfo
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public int CurrentHz { get; set; }
        public int[] AvailableHz { get; set; }

        public DisplayRefreshInfo()
        {
            AvailableHz = new int[0];
        }
    }

    public static class DisplayPowerHelper
    {
        private const int ENUM_CURRENT_SETTINGS = -1;
        private const uint DM_DISPLAYFREQUENCY = 0x00400000;
        private const uint CDS_UPDATEREGISTRY = 0x00000001;
        private const int DISP_CHANGE_SUCCESSFUL = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public ushort dmSpecVersion;
            public ushort dmDriverVersion;
            public ushort dmSize;
            public ushort dmDriverExtra;
            public uint dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public uint dmDisplayOrientation;
            public uint dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel;
            public uint dmPelsWidth;
            public uint dmPelsHeight;
            public uint dmDisplayFlags;
            public uint dmDisplayFrequency;
            public uint dmICMMethod;
            public uint dmICMIntent;
            public uint dmMediaType;
            public uint dmDitherType;
            public uint dmReserved1;
            public uint dmReserved2;
            public uint dmPanningWidth;
            public uint dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettingsEx(
            string lpszDeviceName,
            int iModeNum,
            ref DEVMODE lpDevMode,
            uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettingsEx(
            string lpszDeviceName,
            ref DEVMODE lpDevMode,
            IntPtr hwnd,
            uint dwflags,
            IntPtr lParam);

        public static DisplayRefreshInfo GetDisplayRefreshInfo()
        {
            DisplayRefreshInfo info = new DisplayRefreshInfo();
            try
            {
                DEVMODE cur = new DEVMODE();
                cur.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                if (!EnumDisplaySettingsEx(null, ENUM_CURRENT_SETTINGS, ref cur, 0))
                {
                    return info;
                }

                info.Width = (int)cur.dmPelsWidth;
                info.Height = (int)cur.dmPelsHeight;
                info.CurrentHz = (int)cur.dmDisplayFrequency;

                List<int> freqs = new List<int>();
                DEVMODE mode = new DEVMODE();
                mode.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                for (int i = 0; EnumDisplaySettingsEx(null, i, ref mode, 0); i++)
                {
                    if (mode.dmPelsWidth == cur.dmPelsWidth &&
                        mode.dmPelsHeight == cur.dmPelsHeight &&
                        mode.dmBitsPerPel == cur.dmBitsPerPel &&
                        mode.dmDisplayFrequency > 0)
                    {
                        int hz = (int)mode.dmDisplayFrequency;
                        if (!freqs.Contains(hz))
                        {
                            freqs.Add(hz);
                        }
                    }
                }
                freqs.Sort();
                info.AvailableHz = freqs.ToArray();
            }
            catch
            {
            }
            return info;
        }

        public static bool SetRefreshRate(int targetHz, out string error)
        {
            int appliedHz;
            return SetRefreshRate(targetHz, false, out appliedHz, out error);
        }

        public static bool SetRefreshRate(int targetHz, bool allowNearestFallback, out int appliedHz, out string error)
        {
            error = "";
            appliedHz = 0;
            if (targetHz < 24 || targetHz > 480)
            {
                error = string.Format("Frecuencia solicitada fuera de rango válido (24..480 Hz): {0} Hz.", targetHz);
                return false;
            }

            try
            {
                DEVMODE cur = new DEVMODE();
                cur.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                if (!EnumDisplaySettingsEx(null, ENUM_CURRENT_SETTINGS, ref cur, 0))
                {
                    error = "No se pudo leer el modo de pantalla actual.";
                    return false;
                }

                List<int> supported = new List<int>();
                DEVMODE candidate = new DEVMODE();
                candidate.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                for (int i = 0; EnumDisplaySettingsEx(null, i, ref candidate, 0); i++)
                {
                    if (candidate.dmPelsWidth == cur.dmPelsWidth &&
                        candidate.dmPelsHeight == cur.dmPelsHeight &&
                        candidate.dmBitsPerPel == cur.dmBitsPerPel &&
                        candidate.dmDisplayFrequency > 0)
                    {
                        int hz = (int)candidate.dmDisplayFrequency;
                        if (!supported.Contains(hz)) supported.Add(hz);
                    }
                }
                supported.Sort();

                int chosenHz = 0;
                if (supported.Contains(targetHz))
                {
                    chosenHz = targetHz;
                }
                else if (allowNearestFallback && supported.Count > 0)
                {
                    // Prefer highest supported Hz <= targetHz; if all supported are > targetHz, pick lowest supported
                    for (int i = supported.Count - 1; i >= 0; i--)
                    {
                        if (supported[i] <= targetHz)
                        {
                            chosenHz = supported[i];
                            break;
                        }
                    }
                    if (chosenHz == 0) chosenHz = supported[0];
                }
                else
                {
                    error = string.Format("La pantalla actual ({0}x{1}) no soporta {2} Hz.",
                        cur.dmPelsWidth, cur.dmPelsHeight, targetHz);
                    return false;
                }

                appliedHz = chosenHz;
                if ((int)cur.dmDisplayFrequency == chosenHz)
                {
                    return true;
                }

                cur.dmDisplayFrequency = (uint)chosenHz;
                cur.dmFields = DM_DISPLAYFREQUENCY;
                int rc = ChangeDisplaySettingsEx(null, ref cur, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                if (rc != DISP_CHANGE_SUCCESSFUL)
                {
                    error = string.Format("ChangeDisplaySettingsEx({0} Hz) devolvió código {1}.", chosenHz, rc);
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

        public static int GetBrightness()
        {
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                using (ManagementObjectCollection col = s.Get())
                {
                    foreach (ManagementObject mo in col)
                    {
                        using (mo)
                        {
                            return Convert.ToInt32(mo["CurrentBrightness"]);
                        }
                    }
                }
            }
            catch
            {
            }
            return -1;
        }

        public static bool SetBrightness(int percent, out string error)
        {
            error = "";
            if (percent < 5) percent = 5;
            if (percent > 100) percent = 100;

            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods"))
                using (ManagementObjectCollection col = s.Get())
                {
                    bool found = false;
                    foreach (ManagementObject mo in col)
                    {
                        using (mo)
                        {
                            found = true;
                            mo.InvokeMethod("WmiSetBrightness", new object[] { (uint)0, (byte)percent });
                            break;
                        }
                    }
                    if (!found)
                    {
                        error = "No se encontró control WMI de brillo en esta pantalla.";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "Error al ajustar brillo: " + ex.Message;
                return false;
            }
        }
    }
}
