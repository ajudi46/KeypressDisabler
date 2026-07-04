using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace KeypressDisabler
{
    public sealed class KeyboardDevice
    {
        public string Name           { get; set; } = string.Empty;
        public string InstanceId     { get; set; } = string.Empty;
        public string ConnectionType { get; set; } = string.Empty;   // "Built-in", "USB", …
        public bool   IsDriverEnabled { get; set; }   // reported by Windows device tree
        public uint   DevInst         { get; set; }
        public IntPtr RawInputHandle  { get; set; }   // HANDLE used by Raw Input API
    }

    public static class DeviceManager
    {
        static readonly Guid GUID_DEVCLASS_KEYBOARD = new Guid("{4D36E96B-E325-11CE-BFC1-08002BE10318}");

        // SetupDi flags / properties
        const uint DIGCF_PRESENT         = 0x00000002;
        const uint SPDRP_DEVICEDESC      = 0x00000000;
        const uint SPDRP_FRIENDLYNAME    = 0x0000000C;
        const uint SPDRP_ENUMERATOR_NAME = 0x00000016;

        // ── Disabled-state detection ───────────────────────────────────────────
        // 0x8 in status is DN_STARTED ("driver is running") — NOT a disabled flag.
        // A disabled device has problem code 22 (CM_PROB_DISABLED).
        const uint CM_PROB_DISABLED = 22;

        // Virtual-device enumerators — not physical keyboards.
        static readonly string[] VirtualEnumerators = { "ROOT", "TERMINPUT", "SW" };

        static readonly IntPtr INVALID_HANDLE = new IntPtr(-1);

        // ── Raw Input constants ───────────────────────────────────────────────
        const uint RIDI_DEVICENAME   = 0x20000007;
        const uint RIM_TYPEKEYBOARD  = 1;

        // ── P/Invoke — SetupDi ────────────────────────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, string Enumerator,
            IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex,
            ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetupDiGetDeviceRegistryProperty(IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData, uint Property, out uint PropertyRegDataType,
            StringBuilder PropertyBuffer, uint PropertyBufferSize, out uint RequiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        // ── P/Invoke — Configuration Manager ─────────────────────────────────

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern uint CM_Get_Device_ID(uint dnDevInst, StringBuilder Buffer,
            uint BufferLen, uint ulFlags);

        [DllImport("cfgmgr32.dll")]
        static extern uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber,
            uint dnDevInst, uint ulFlags);

        // ── P/Invoke — Raw Input ──────────────────────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint   dwType;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetRawInputDeviceList(
            [Out] RAWINPUTDEVICELIST[] pList, ref uint puiNumDevices, uint cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetRawInputDeviceInfo(
            IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

        // ── Public API ────────────────────────────────────────────────────────

        public static List<KeyboardDevice> GetKeyboards()
        {
            var keyboards = new List<KeyboardDevice>();
            var guid = GUID_DEVCLASS_KEYBOARD;

            IntPtr hDevInfo = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (hDevInfo == INVALID_HANDLE)
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Failed to enumerate keyboard devices.");

            try
            {
                var devInfoData = new SP_DEVINFO_DATA();
                devInfoData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                for (uint i = 0; SetupDiEnumDeviceInfo(hDevInfo, i, ref devInfoData); i++)
                {
                    string enumerator = GetStringProp(hDevInfo, ref devInfoData, SPDRP_ENUMERATOR_NAME);
                    if (IsVirtual(enumerator)) continue;

                    string name        = GetDeviceName(hDevInfo, ref devInfoData);
                    string instanceId  = GetDeviceInstanceId(devInfoData.DevInst);
                    string connType    = GuessConnectionType(enumerator, instanceId);
                    bool   driverOk    = GetDriverEnabled(devInfoData.DevInst);
                    IntPtr rawHandle   = GetRawInputHandle(instanceId);

                    keyboards.Add(new KeyboardDevice
                    {
                        Name            = name,
                        InstanceId      = instanceId,
                        ConnectionType  = connType,
                        IsDriverEnabled = driverOk,
                        DevInst         = devInfoData.DevInst,
                        RawInputHandle  = rawHandle
                    });
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }

            return keyboards;
        }

        /// <summary>
        /// Finds the Raw Input device HANDLE that corresponds to a SetupDi instance ID.
        /// The raw input device path is the instance ID with '\' replaced by '#', wrapped
        /// in \\?\...#{interface-GUID} — we strip the prefix and suffix to compare.
        /// </summary>
        public static IntPtr GetRawInputHandle(string instanceId)
        {
            string target = instanceId.ToUpperInvariant();

            uint count = 0;
            uint listItemSize = (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICELIST));
            GetRawInputDeviceList(null, ref count, listItemSize);
            if (count == 0) return IntPtr.Zero;

            var list = new RAWINPUTDEVICELIST[count];
            GetRawInputDeviceList(list, ref count, listItemSize);

            foreach (var entry in list)
            {
                if (entry.dwType != RIM_TYPEKEYBOARD) continue;

                uint sz = 0;
                GetRawInputDeviceInfo(entry.hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref sz);
                if (sz == 0) continue;

                // sz is in characters for RIDI_DEVICENAME
                IntPtr buf = Marshal.AllocHGlobal((int)(sz * 2));
                try
                {
                    GetRawInputDeviceInfo(entry.hDevice, RIDI_DEVICENAME, buf, ref sz);
                    string path = Marshal.PtrToStringUni(buf) ?? string.Empty;
                    if (DevicePathToInstanceId(path).ToUpperInvariant() == target)
                        return entry.hDevice;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return IntPtr.Zero;
        }

        // ── Private helpers ───────────────────────────────────────────────────

        static string DevicePathToInstanceId(string path)
        {
            // \\?\HID#VID_xxx&PID_xxx#instance#{interface-guid}
            // →  HID\VID_xxx&PID_xxx\instance
            if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(4);
            int last = path.LastIndexOf('#');
            if (last > 0) path = path.Substring(0, last);
            return path.Replace('#', '\\');
        }

        static bool IsVirtual(string enumerator)
        {
            foreach (string v in VirtualEnumerators)
                if (string.Equals(enumerator, v, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        static string GuessConnectionType(string enumerator, string instanceId)
        {
            if (string.Equals(enumerator, "ACPI", StringComparison.OrdinalIgnoreCase))
                return "Built-in";

            if (string.Equals(enumerator, "HID", StringComparison.OrdinalIgnoreCase))
            {
                if (instanceId.IndexOf("ACPI", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "Built-in";
                if (instanceId.IndexOf("VID_", StringComparison.OrdinalIgnoreCase) >= 0)
                    return instanceId.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "USB" : "USB/BT";
            }

            return string.IsNullOrEmpty(enumerator) ? "Unknown" : enumerator;
        }

        static string GetDeviceName(IntPtr hDevInfo, ref SP_DEVINFO_DATA d)
        {
            string s = GetStringProp(hDevInfo, ref d, SPDRP_FRIENDLYNAME);
            if (!string.IsNullOrEmpty(s)) return s;
            s = GetStringProp(hDevInfo, ref d, SPDRP_DEVICEDESC);
            if (!string.IsNullOrEmpty(s)) return s;
            return "Unknown Keyboard";
        }

        static string GetStringProp(IntPtr hDevInfo, ref SP_DEVINFO_DATA d, uint prop)
        {
            var buf = new StringBuilder(256);
            uint regType, reqSize;
            return SetupDiGetDeviceRegistryProperty(hDevInfo, ref d, prop,
                out regType, buf, 256, out reqSize)
                ? buf.ToString() : string.Empty;
        }

        static string GetDeviceInstanceId(uint devInst)
        {
            var buf = new StringBuilder(256);
            CM_Get_Device_ID(devInst, buf, 256, 0);
            return buf.ToString();
        }

        static bool GetDriverEnabled(uint devInst)
        {
            uint status, problem;
            CM_Get_DevNode_Status(out status, out problem, devInst, 0);
            return problem != CM_PROB_DISABLED;
        }
    }
}
