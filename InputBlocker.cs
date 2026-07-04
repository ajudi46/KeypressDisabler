using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeypressDisabler
{
    /// <summary>
    /// Per-device keyboard blocking that works even on keyboards Windows refuses to
    /// disable at the driver level (built-in PS/2, Bluetooth HID collections, …).
    ///
    /// A WH_KEYBOARD_LL hook cannot tell which physical keyboard sent a key, but it
    /// CAN suppress keys. Raw Input (WM_INPUT) can identify the device but cannot
    /// suppress. We combine them: while any blocking is active the hook drops EVERY
    /// real keystroke, and <see cref="ProcessRawInput"/> (driven by WM_INPUT, where the
    /// device handle is known) re-injects the keys that came from an allowed keyboard.
    /// Net effect: only the blocked device(s) actually go dead.
    ///
    /// Re-injected keys are tagged in dwExtraInfo (<see cref="INJECT_TAG"/>) and carry the
    /// injected flag, so the hook lets them through and we ignore them when they loop
    /// back through Raw Input.
    /// </summary>
    public static class InputBlocker
    {
        // Specific devices to drop (per-device "Block").
        static readonly HashSet<IntPtr> _blocked = new HashSet<IntPtr>();
        // "Block All": drop every keyboard, including ones we never enumerated.
        static bool _blockAll;

        static IntPtr _hookId = IntPtr.Zero;
        static KeyboardHookProc _hookProc;   // held so the delegate isn't GC'd

        // Stamped into dwExtraInfo of keys we re-inject ('K','P','D',0).
        const uint INJECT_TAG = 0x4B504400;

        delegate IntPtr KeyboardHookProc(int code, IntPtr wParam, IntPtr lParam);

        const int  WH_KEYBOARD_LL   = 13;
        const uint LLKHF_INJECTED   = 0x10;
        const uint RID_INPUT        = 0x10000003;
        const uint RIM_TYPEKEYBOARD = 1;

        // RAWKEYBOARD.Flags
        const ushort RI_KEY_BREAK = 0x01;   // key up
        const ushort RI_KEY_E0    = 0x02;   // extended key

        // SendInput
        const uint INPUT_KEYBOARD        = 1;
        const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        const uint KEYEVENTF_KEYUP       = 0x0002;
        const uint KEYEVENTF_SCANCODE    = 0x0008;

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWKEYBOARD
        {
            public ushort MakeCode, Flags, Reserved, VKey;
            public uint   Message;
            public uint   ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }

        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public InputUnion U; }

        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, KeyboardHookProc fn, IntPtr hMod, uint tid);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr id);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr id, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string n);
        [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRI, uint cmd, IntPtr buf, ref uint sz, uint hdrSz);
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int cbSize);

        // ── Public API ────────────────────────────────────────────────────────

        public static bool AnyBlocked => _blockAll || _blocked.Count > 0;

        /// <summary>True if keystrokes from this device are currently being dropped.</summary>
        public static bool IsBlocked(IntPtr device) => _blockAll || _blocked.Contains(device);

        public static void SetBlocked(IntPtr device, bool block)
        {
            if (device == IntPtr.Zero) return;
            if (block) _blocked.Add(device); else _blocked.Remove(device);
            UpdateHook();
        }

        public static void BlockAll()
        {
            _blockAll = true;
            UpdateHook();
        }

        public static void UnblockAll()
        {
            _blockAll = false;
            _blocked.Clear();
            UpdateHook();
        }

        public static void Dispose()
        {
            RemoveHook();
            _blocked.Clear();
            _blockAll = false;
        }

        /// <summary>
        /// Called for every WM_INPUT message. While blocking is active the hook drops
        /// every physical keystroke; here we replay the ones from an allowed keyboard so
        /// that only the blocked device(s) actually stop working.
        /// </summary>
        public static void ProcessRawInput(IntPtr hRawInput)
        {
            if (!AnyBlocked) return;

            uint hdrSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            uint size = 0;
            if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, hdrSize) != 0 || size == 0)
                return;

            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRawInput, RID_INPUT, buf, ref size, hdrSize) != size) return;

                var hdr = (RAWINPUTHEADER)Marshal.PtrToStructure(buf, typeof(RAWINPUTHEADER));
                if (hdr.dwType != RIM_TYPEKEYBOARD) return;

                var kbd = (RAWKEYBOARD)Marshal.PtrToStructure(
                    IntPtr.Add(buf, (int)hdrSize), typeof(RAWKEYBOARD));

                if (kbd.ExtraInformation == INJECT_TAG) return;  // our own replayed key
                if (hdr.hDevice == IntPtr.Zero) return;          // synthetic/injected — hook already let it pass
                if (IsBlocked(hdr.hDevice)) return;              // blocked device → leave it dropped

                Reinject(kbd.MakeCode, kbd.Flags, kbd.VKey);     // allowed device → replay the key
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ── Hook management ───────────────────────────────────────────────────

        static void UpdateHook()
        {
            if (AnyBlocked && _hookId == IntPtr.Zero) AddHook();
            else if (!AnyBlocked && _hookId != IntPtr.Zero) RemoveHook();
        }

        static void AddHook()
        {
            _hookProc = HookCallback;
            using (var proc = Process.GetCurrentProcess())
            using (var mod  = proc.MainModule)
                _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc,
                    GetModuleHandle(mod.ModuleName), 0);
        }

        static void RemoveHook()
        {
            if (_hookId == IntPtr.Zero) return;
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }

        static IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && AnyBlocked)
            {
                var ks = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                // Let injected keys through (incl. our own replays); drop every real key.
                // Allowed-device keys are replayed by ProcessRawInput().
                if ((ks.flags & LLKHF_INJECTED) == 0)
                    return new IntPtr(1);
            }
            return CallNextHookEx(_hookId, code, wParam, lParam);
        }

        // ── Re-injection ──────────────────────────────────────────────────────

        static void Reinject(ushort makeCode, ushort flags, ushort vkey)
        {
            if (vkey == 0 || vkey == 0xFF) return;   // overrun / no-map sentinel
            if (makeCode == 0) return;

            uint f = KEYEVENTF_SCANCODE;
            if ((flags & RI_KEY_BREAK) != 0) f |= KEYEVENTF_KEYUP;
            if ((flags & RI_KEY_E0)    != 0) f |= KEYEVENTF_EXTENDEDKEY;

            var inputs = new INPUT[1];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].U.ki = new KEYBDINPUT
            {
                wVk         = 0,
                wScan       = makeCode,
                dwFlags     = f,
                time        = 0,
                dwExtraInfo = (IntPtr)(long)INJECT_TAG
            };
            SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        }
    }
}
