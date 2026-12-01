using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ReactionSpeedLab
{
    public enum TestMode
    {
        MouseDown = 0,
        MouseUp = 1,
        KeyDown = 2,
        KeyUp = 3
    }

    public enum MouseButtonTarget
    {
        Left = 0,
        Right = 1,
        Middle = 2,
        X1 = 3,
        X2 = 4
    }

    public enum TimingBaseline
    {
        HardwarePresent = 0,
        RawDraw = 1
    }

    public struct KeyTarget : IEquatable<KeyTarget>
    {
        public ushort VKey;
        public ushort MakeCode;
        public bool IsE0;
        public string DisplayName;

        public KeyTarget(ushort vKey, ushort makeCode, bool isE0, string displayName)
        {
            VKey = vKey;
            MakeCode = makeCode;
            IsE0 = isE0;
            DisplayName = displayName;
        }

        public string TargetId
        {
            get
            {
                return string.Format("K:{0:X2}:{1:X2}:{2}", VKey, MakeCode, IsE0 ? 1 : 0);
            }
        }

        public static KeyTarget CreateSpaceDefault()
        {
            return new KeyTarget(0x20, 0x39, false, "Space");
        }

        public bool Matches(ushort vKey, ushort makeCode, bool isE0)
        {
            if (MakeCode != 0 && makeCode != 0)
            {
                return MakeCode == makeCode && IsE0 == isE0;
            }
            return VKey == vKey;
        }

        public bool Equals(KeyTarget other)
        {
            return VKey == other.VKey && MakeCode == other.MakeCode && IsE0 == other.IsE0;
        }

        public override bool Equals(object obj)
        {
            if (obj is KeyTarget)
            {
                return Equals((KeyTarget)obj);
            }
            return false;
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = VKey.GetHashCode();
                hash = (hash * 397) ^ MakeCode.GetHashCode();
                hash = (hash * 397) ^ IsE0.GetHashCode();
                return hash;
            }
        }
    }

    public struct RawInputEvent
    {
        public bool IsMouse;
        public MouseButtonTarget MouseButton;
        public ushort VKey;
        public ushort MakeCode;
        public bool IsE0;
        public bool IsDown;
        public long QpcTimestamp;
    }

    public sealed class RawInputParser : IDisposable
    {
        private IntPtr _buffer;
        private uint _bufferCapacity;
        private readonly uint _headerSize;
        private readonly uint _rawInputMinSize;
        private readonly RawInputEvent[] _scratchEvents;

        public RawInputParser()
        {
            _headerSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTHEADER));
            _rawInputMinSize = (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUT));
            _bufferCapacity = Math.Max(128u, _rawInputMinSize);
            _buffer = Marshal.AllocHGlobal((int)_bufferCapacity);
            _scratchEvents = new RawInputEvent[10];
        }

        public bool TryParse(IntPtr hRawInput, long qpcTimestamp, out RawInputEvent[] events, out int eventCount)
        {
            events = _scratchEvents;
            eventCount = 0;

            uint size = 0;
            uint res = NativeMethods.GetRawInputData(
                hRawInput,
                NativeMethods.RID_INPUT,
                IntPtr.Zero,
                ref size,
                _headerSize);

            if (res == uint.MaxValue || size == 0)
            {
                return false;
            }

            if (size > _bufferCapacity)
            {
                Marshal.FreeHGlobal(_buffer);
                _bufferCapacity = size;
                _buffer = Marshal.AllocHGlobal((int)_bufferCapacity);
            }

            uint readSize = _bufferCapacity;
            uint copied = NativeMethods.GetRawInputData(
                hRawInput,
                NativeMethods.RID_INPUT,
                _buffer,
                ref readSize,
                _headerSize);

            if (copied == uint.MaxValue || copied < _headerSize)
            {
                return false;
            }

            NativeMethods.RAWINPUTHEADER header = (NativeMethods.RAWINPUTHEADER)Marshal.PtrToStructure(
                _buffer,
                typeof(NativeMethods.RAWINPUTHEADER));

            if (header.dwType == NativeMethods.RIM_TYPEMOUSE)
            {
                if (copied < _headerSize + (uint)Marshal.SizeOf(typeof(NativeMethods.RAWMOUSE)))
                {
                    return false;
                }

                IntPtr mousePtr = new IntPtr(_buffer.ToInt64() + _headerSize);
                NativeMethods.RAWMOUSE mouse = (NativeMethods.RAWMOUSE)Marshal.PtrToStructure(
                    mousePtr,
                    typeof(NativeMethods.RAWMOUSE));

                ushort flags = mouse.usButtonFlags;
                if (flags == 0)
                {
                    return false;
                }

                eventCount = ParseMouseFlagsIntoScratch(flags, qpcTimestamp);
                return eventCount > 0;
            }
            else if (header.dwType == NativeMethods.RIM_TYPEKEYBOARD)
            {
                if (copied < _headerSize + (uint)Marshal.SizeOf(typeof(NativeMethods.RAWKEYBOARD)))
                {
                    return false;
                }

                IntPtr kbdPtr = new IntPtr(_buffer.ToInt64() + _headerSize);
                NativeMethods.RAWKEYBOARD kbd = (NativeMethods.RAWKEYBOARD)Marshal.PtrToStructure(
                    kbdPtr,
                    typeof(NativeMethods.RAWKEYBOARD));

                // Ignore Windows Raw Input synthetic overrun/fake codes (0xFF)
                if (kbd.VKey == 0xFF || kbd.VKey == 0)
                {
                    return false;
                }

                // Ignore Pause/PrintScreen E1 sequence noise unless it's Pause itself
                bool isBreak = (kbd.Flags & NativeMethods.RI_KEY_BREAK) != 0;
                bool isE0 = (kbd.Flags & NativeMethods.RI_KEY_E0) != 0;

                _scratchEvents[0] = new RawInputEvent
                {
                    IsMouse = false,
                    MouseButton = MouseButtonTarget.Left,
                    VKey = kbd.VKey,
                    MakeCode = kbd.MakeCode,
                    IsE0 = isE0,
                    IsDown = !isBreak,
                    QpcTimestamp = qpcTimestamp
                };
                eventCount = 1;
                return true;
            }

            return false;
        }

        internal int ParseMouseFlagsIntoScratch(ushort flags, long qpcTimestamp)
        {
            int idx = 0;
            if ((flags & NativeMethods.RI_MOUSE_LEFT_BUTTON_DOWN) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.Left, true, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_LEFT_BUTTON_UP) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.Left, false, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_RIGHT_BUTTON_DOWN) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.Right, true, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_RIGHT_BUTTON_UP) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.Right, false, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_MIDDLE_BUTTON_DOWN) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.Middle, true, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_MIDDLE_BUTTON_UP) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.Middle, false, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_BUTTON_4_DOWN) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.X1, true, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_BUTTON_4_UP) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.X1, false, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_BUTTON_5_DOWN) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.X2, true, qpcTimestamp);
            }
            if ((flags & NativeMethods.RI_MOUSE_BUTTON_5_UP) != 0)
            {
                _scratchEvents[idx++] = CreateMouseEvent(MouseButtonTarget.X2, false, qpcTimestamp);
            }
            return idx;
        }

        private static RawInputEvent CreateMouseEvent(MouseButtonTarget button, bool isDown, long qpc)
        {
            RawInputEvent ev = new RawInputEvent();
            ev.IsMouse = true;
            ev.MouseButton = button;
            ev.VKey = 0;
            ev.MakeCode = 0;
            ev.IsE0 = false;
            ev.IsDown = isDown;
            ev.QpcTimestamp = qpc;
            return ev;
        }

        public static string GetMouseButtonDisplayName(MouseButtonTarget button)
        {
            switch (button)
            {
                case MouseButtonTarget.Left:
                    return "鼠标左键 (LMB)";
                case MouseButtonTarget.Right:
                    return "鼠标右键 (RMB)";
                case MouseButtonTarget.Middle:
                    return "鼠标中键 (MMB)";
                case MouseButtonTarget.X1:
                    return "鼠标侧键1 (X1)";
                case MouseButtonTarget.X2:
                    return "鼠标侧键2 (X2)";
                default:
                    return "鼠标左键";
            }
        }

        public static string ResolveKeyDisplayName(ushort vKey, ushort makeCode, bool isE0)
        {
            // Distinguish left/right modifiers explicitly using scan code & E0 flag
            if (vKey == 0x10) // VK_SHIFT
            {
                return makeCode == 0x36 ? "Right Shift" : "Left Shift";
            }
            if (vKey == 0x11) // VK_CONTROL
            {
                return isE0 ? "Right Ctrl" : "Left Ctrl";
            }
            if (vKey == 0x12) // VK_MENU
            {
                return isE0 ? "Right Alt" : "Left Alt";
            }

            switch (vKey)
            {
                case 0x20: return "Space";
                case 0x0D: return isE0 ? "Numpad Enter" : "Enter";
                case 0x09: return "Tab";
                case 0x1B: return "Esc";
                case 0x08: return "Backspace";
                case 0x14: return "Caps Lock";
                case 0x5B: return "Left Win";
                case 0x5C: return "Right Win";
                case 0x25: return "Left Arrow";
                case 0x26: return "Up Arrow";
                case 0x27: return "Right Arrow";
                case 0x28: return "Down Arrow";
            }

            if (makeCode != 0)
            {
                int lParam = (makeCode & 0xFF) << 16;
                if (isE0)
                {
                    lParam |= (1 << 24);
                }
                StringBuilder sb = new StringBuilder(64);
                int len = NativeMethods.GetKeyNameText(lParam, sb, sb.Capacity);
                if (len > 0)
                {
                    return sb.ToString();
                }
            }

            uint mappedScan = NativeMethods.MapVirtualKey(vKey, NativeMethods.MAPVK_VK_TO_VSC);
            if (mappedScan != 0)
            {
                int lParam = ((int)mappedScan & 0xFF) << 16;
                if (isE0)
                {
                    lParam |= (1 << 24);
                }
                StringBuilder sb = new StringBuilder(64);
                int len = NativeMethods.GetKeyNameText(lParam, sb, sb.Capacity);
                if (len > 0)
                {
                    return sb.ToString();
                }
            }

            return string.Format("VK_0x{0:X2}", vKey);
        }

        public static bool RegisterForWindow(IntPtr hwnd, uint flags, out int lastError)
        {
            NativeMethods.RAWINPUTDEVICE[] devices = new NativeMethods.RAWINPUTDEVICE[2];

            // Mouse (UsagePage 0x01, Usage 0x02)
            devices[0].usUsagePage = 0x01;
            devices[0].usUsage = 0x02;
            devices[0].dwFlags = flags;
            devices[0].hwndTarget = hwnd;

            // Keyboard (UsagePage 0x01, Usage 0x06)
            devices[1].usUsagePage = 0x01;
            devices[1].usUsage = 0x06;
            devices[1].dwFlags = flags;
            devices[1].hwndTarget = hwnd;

            bool ok = NativeMethods.RegisterRawInputDevices(
                devices,
                (uint)devices.Length,
                (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICE)));

            lastError = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        public static void UnregisterAll()
        {
            NativeMethods.RAWINPUTDEVICE[] devices = new NativeMethods.RAWINPUTDEVICE[2];
            devices[0].usUsagePage = 0x01;
            devices[0].usUsage = 0x02;
            devices[0].dwFlags = NativeMethods.RIDEV_REMOVE;
            devices[0].hwndTarget = IntPtr.Zero;

            devices[1].usUsagePage = 0x01;
            devices[1].usUsage = 0x06;
            devices[1].dwFlags = NativeMethods.RIDEV_REMOVE;
            devices[1].hwndTarget = IntPtr.Zero;

            NativeMethods.RegisterRawInputDevices(
                devices,
                (uint)devices.Length,
                (uint)Marshal.SizeOf(typeof(NativeMethods.RAWINPUTDEVICE)));
        }

        public void Dispose()
        {
            if (_buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
            }
        }
    }
}
