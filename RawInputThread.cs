using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace ReactionSpeedLab
{
    public sealed class RawInputThread : IDisposable
    {
        public delegate void RawInputCallback(RawInputEvent ev, bool cursorInsideStimulus);

        private readonly RawInputCallback _onRawInput;
        private readonly NativeMethods.WndProcDelegate _wndProcPinned;
        private readonly ManualResetEventSlim _readyEvent = new ManualResetEventSlim(false);
        private readonly object _rectLock = new object();
        private readonly Thread _thread;
        private readonly string _className;

        private RawInputParser _threadParser;
        private volatile IntPtr _mainWindowHwnd;
        private volatile bool _foregroundActive;
        private volatile bool _disposing;
        private bool _resourcesDisposed;
        private volatile bool _isRegistered;
        private volatile uint _nativeThreadId;

        private IntPtr _msgHwnd;
        private IntPtr _hInstance;
        private int _stimLeft;
        private int _stimTop;
        private int _stimRight;
        private int _stimBottom;

        public RawInputThread(RawInputCallback onRawInput)
        {
            if (onRawInput == null)
            {
                throw new ArgumentNullException("onRawInput");
            }
            _onRawInput = onRawInput;
            _wndProcPinned = new NativeMethods.WndProcDelegate(MessageWndProc);
            _className = "ReactionLabRawInput_" + Guid.NewGuid().ToString("N");

            _thread = new Thread(ThreadMain);
            _thread.IsBackground = true;
            _thread.Name = "RawInputMessageThread";
            _thread.Priority = ThreadPriority.Highest;
            _thread.Start();

            bool signaled = _readyEvent.Wait(3000);
            if (!signaled)
            {
                StartupTimedOut = true;
                _isRegistered = false;
                LastError = -1;
            }
        }

        public bool StartupTimedOut { get; private set; }
        public bool ShutdownTimedOut { get; private set; }
        public bool IsRegistered { get { return _isRegistered; } }
        public int LastError { get; private set; }
        public bool IsRunning
        {
            get { return _thread.IsAlive && _msgHwnd != IntPtr.Zero; }
        }

        public void SetMainWindow(IntPtr mainWindowHwnd, bool isActive)
        {
            _mainWindowHwnd = mainWindowHwnd;
            _foregroundActive = isActive;
        }

        public void SetForegroundActive(bool isActive)
        {
            _foregroundActive = isActive;
        }

        public void UpdateStimulusScreenRect(Rectangle screenRect)
        {
            lock (_rectLock)
            {
                _stimLeft = screenRect.Left;
                _stimTop = screenRect.Top;
                _stimRight = screenRect.Right;
                _stimBottom = screenRect.Bottom;
            }
        }

        private bool IsMessagePosInsideStimulus()
        {
            uint packed = NativeMethods.GetMessagePos();
            int x = unchecked((short)(packed & 0xFFFF));
            int y = unchecked((short)((packed >> 16) & 0xFFFF));
            lock (_rectLock)
            {
                return x >= _stimLeft && x < _stimRight &&
                       y >= _stimTop && y < _stimBottom;
            }
        }

        private void ThreadMain()
        {
            bool classRegistered = false;
            bool rawRegistered = false;
            try
            {
                _nativeThreadId = NativeMethods.GetCurrentThreadId();
                _threadParser = new RawInputParser();
                _hInstance = NativeMethods.GetModuleHandle(null);
                NativeMethods.WNDCLASSEX wc = new NativeMethods.WNDCLASSEX();
                wc.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.WNDCLASSEX));
                wc.lpfnWndProc = _wndProcPinned;
                wc.hInstance = _hInstance;
                wc.lpszClassName = _className;

                ushort atom = NativeMethods.RegisterClassEx(ref wc);
                if (atom == 0)
                {
                    LastError = Marshal.GetLastWin32Error();
                    _isRegistered = false;
                    return;
                }
                classRegistered = true;

                _msgHwnd = NativeMethods.CreateWindowEx(
                    0,
                    _className,
                    "ReactionLabRawInputSink",
                    0,
                    0, 0, 0, 0,
                    NativeMethods.HWND_MESSAGE,
                    IntPtr.Zero,
                    _hInstance,
                    IntPtr.Zero);

                if (_msgHwnd == IntPtr.Zero)
                {
                    LastError = Marshal.GetLastWin32Error();
                    _isRegistered = false;
                    return;
                }

                int regErr;
                rawRegistered = RawInputParser.RegisterForWindow(_msgHwnd, NativeMethods.RIDEV_INPUTSINK, out regErr);
                _isRegistered = rawRegistered;
                LastError = regErr;

                _readyEvent.Set();

                if (!_disposing)
                {
                    NativeMethods.MSG msg;
                    while (NativeMethods.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        NativeMethods.TranslateMessage(ref msg);
                        NativeMethods.DispatchMessage(ref msg);
                    }
                }
            }
            finally
            {
                try { _readyEvent.Set(); } catch { }

                if (rawRegistered)
                {
                    RawInputParser.UnregisterAll();
                }
                _isRegistered = false;

                if (_msgHwnd != IntPtr.Zero)
                {
                    NativeMethods.DestroyWindow(_msgHwnd);
                    _msgHwnd = IntPtr.Zero;
                }
                if (classRegistered)
                {
                    NativeMethods.UnregisterClass(_className, _hInstance);
                }
                if (_threadParser != null)
                {
                    _threadParser.Dispose();
                    _threadParser = null;
                }
            }
        }

        private IntPtr MessageWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == NativeMethods.WM_INPUT)
            {
                long qpc;
                NativeMethods.QueryPerformanceCounter(out qpc);

                if (!_disposing && _foregroundActive && _threadParser != null)
                {
                    IntPtr mainHwnd = _mainWindowHwnd;
                    if (mainHwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() == mainHwnd)
                    {
                        RawInputEvent[] events;
                        int count;
                        if (_threadParser.TryParse(lParam, qpc, out events, out count))
                        {
                            bool insideStimulus = false;
                            bool checkedCursor = false;
                            for (int i = 0; i < count; i++)
                            {
                                RawInputEvent ev = events[i];
                                if (ev.IsMouse && !checkedCursor)
                                {
                                    insideStimulus = IsMessagePosInsideStimulus();
                                    checkedCursor = true;
                                }
                                _onRawInput(ev, ev.IsMouse ? insideStimulus : false);
                            }
                        }
                    }
                }
                return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
            }

            if (msg == NativeMethods.WM_APP_STOP || msg == NativeMethods.WM_CLOSE)
            {
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (_resourcesDisposed)
            {
                return;
            }
            _disposing = true;

            if (_thread.IsAlive)
            {
                IntPtr hwnd = _msgHwnd;
                bool posted = false;
                if (hwnd != IntPtr.Zero)
                {
                    posted = NativeMethods.PostMessage(hwnd, NativeMethods.WM_APP_STOP, IntPtr.Zero, IntPtr.Zero);
                }
                if (!posted)
                {
                    uint tid = _nativeThreadId;
                    if (tid != 0)
                    {
                        NativeMethods.PostThreadMessage(tid, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                _thread.Join(2000);
            }

            bool alive = _thread.IsAlive;
            ShutdownTimedOut = alive;
            if (!alive && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                _readyEvent.Dispose();
            }
        }
    }
}
