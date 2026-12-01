using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ReactionSpeedLab
{
    public sealed class DxgiPresenter : IDisposable
    {
        private const int D3D_DRIVER_TYPE_HARDWARE = 1;
        private const uint D3D11_SDK_VERSION = 7;
        private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
        private const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x00000020;
        private const uint DXGI_SCALING_STRETCH = 0;
        private const uint DXGI_SWAP_EFFECT_FLIP_DISCARD = 4;
        private const uint DXGI_ALPHA_MODE_IGNORE = 3;
        private const uint DXGI_MWA_NO_ALT_ENTER = 1;

        private const int DXGI_ERROR_WAS_STILL_DRAWING = unchecked((int)0x887A000A);
        private const int DXGI_ERROR_FRAME_STATISTICS_DISJOINT = unchecked((int)0x887A000B);

        private static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        private static readonly Guid IID_IDXGIFactory2 = new Guid("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
        private static readonly Guid IID_ID3D11Texture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SAMPLE_DESC
        {
            public uint Count;
            public uint Quality;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_SWAP_CHAIN_DESC1
        {
            public uint Width;
            public uint Height;
            public uint Format;
            public int Stereo;
            public DXGI_SAMPLE_DESC SampleDesc;
            public uint BufferUsage;
            public uint BufferCount;
            public uint Scaling;
            public uint SwapEffect;
            public uint AlphaMode;
            public uint Flags;
        }

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int DriverType,
            IntPtr Software,
            uint Flags,
            IntPtr pFeatureLevels,
            uint FeatureLevels,
            uint SDKVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDelegate(IntPtr self, ref Guid riid, out IntPtr ppvObject);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateRenderTargetViewDelegate(IntPtr self, IntPtr pResource, IntPtr pDesc, out IntPtr ppRTView);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ClearRenderTargetViewDelegate(IntPtr self, IntPtr pRenderTargetView, IntPtr colorRgba4);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FlushDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetAdapterDelegate(IntPtr self, out IntPtr ppAdapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetParentDelegate(IntPtr self, ref Guid riid, out IntPtr ppParent);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MakeWindowAssociationDelegate(IntPtr self, IntPtr windowHandle, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateSwapChainForHwndDelegate(
            IntPtr self,
            IntPtr pDevice,
            IntPtr hWnd,
            ref DXGI_SWAP_CHAIN_DESC1 pDesc,
            IntPtr pFullscreenDesc,
            IntPtr pRestrictToOutput,
            out IntPtr ppSwapChain);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int PresentDelegate(IntPtr self, uint syncInterval, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetBufferDelegate(IntPtr self, uint buffer, ref Guid riid, out IntPtr ppSurface);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ResizeBuffersDelegate(IntPtr self, uint bufferCount, uint width, uint height, uint newFormat, uint swapChainFlags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetFrameStatisticsDelegate(IntPtr self, out NativeMethods.DXGI_FRAME_STATISTICS pStats);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetLastPresentCountDelegate(IntPtr self, out uint pLastPresentCount);

        private readonly object _renderLock = new object();
        private readonly object _resizeParamLock = new object();
        private IntPtr _device;
        private IntPtr _context;
        private IntPtr _swapChain;
        private IntPtr _rtv;
        private IntPtr _colorBuffer;
        private readonly float[] _colorScratch = new float[4];

        private CreateRenderTargetViewDelegate _fnCreateRtv;
        private ClearRenderTargetViewDelegate _fnClearRtv;
        private FlushDelegate _fnFlush;
        private PresentDelegate _fnPresent;
        private GetBufferDelegate _fnGetBuffer;
        private ResizeBuffersDelegate _fnResizeBuffers;
        private GetFrameStatisticsDelegate _fnGetFrameStatistics;
        private GetLastPresentCountDelegate _fnGetLastPresentCount;

        private bool _disposed;
        private int _width;
        private int _height;
        private int _requestedWidth;
        private int _requestedHeight;
        private bool _resizePending;
        private int _swapChainEpoch = 1;

        private DxgiPresenter()
        {
            _colorBuffer = Marshal.AllocHGlobal(16);
        }

        public int LastHResult { get; private set; }
        public string LastError { get; private set; }

        public static DxgiPresenter TryCreate(IntPtr hwnd, int width, int height, out string errorMessage)
        {
            errorMessage = string.Empty;
            if (hwnd == IntPtr.Zero)
            {
                errorMessage = "Invalid HWND";
                return null;
            }

            DxgiPresenter presenter = new DxgiPresenter();
            int safeW = Math.Max(16, width);
            int safeH = Math.Max(16, height);

            if (!presenter.Initialize(hwnd, safeW, safeH))
            {
                errorMessage = presenter.LastError ?? string.Format("HRESULT 0x{0:X8}", presenter.LastHResult);
                presenter.Dispose();
                return null;
            }
            return presenter;
        }

        private bool Initialize(IntPtr hwnd, int width, int height)
        {
            IntPtr dxgiDevice = IntPtr.Zero;
            IntPtr adapter = IntPtr.Zero;
            IntPtr factory2 = IntPtr.Zero;

            try
            {
                int featureLevel;
                int hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    D3D11_SDK_VERSION,
                    out _device,
                    out featureLevel,
                    out _context);

                if (hr < 0 || _device == IntPtr.Zero || _context == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("D3D11CreateDevice failed: 0x{0:X8}", hr);
                    return false;
                }

                QueryInterfaceDelegate qiDevice = GetComMethod<QueryInterfaceDelegate>(_device, 0);
                Guid iidDxgiDev = IID_IDXGIDevice;
                hr = qiDevice(_device, ref iidDxgiDev, out dxgiDevice);
                if (hr < 0 || dxgiDevice == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("QI IDXGIDevice failed: 0x{0:X8}", hr);
                    return false;
                }

                GetAdapterDelegate getAdapter = GetComMethod<GetAdapterDelegate>(dxgiDevice, 7);
                hr = getAdapter(dxgiDevice, out adapter);
                if (hr < 0 || adapter == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("GetAdapter failed: 0x{0:X8}", hr);
                    return false;
                }

                GetParentDelegate getParent = GetComMethod<GetParentDelegate>(adapter, 6);
                Guid iidFactory2 = IID_IDXGIFactory2;
                hr = getParent(adapter, ref iidFactory2, out factory2);
                if (hr < 0 || factory2 == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("GetParent(IDXGIFactory2) failed: 0x{0:X8}", hr);
                    return false;
                }

                MakeWindowAssociationDelegate makeAssoc = GetComMethod<MakeWindowAssociationDelegate>(factory2, 8);
                makeAssoc(factory2, hwnd, DXGI_MWA_NO_ALT_ENTER);

                DXGI_SWAP_CHAIN_DESC1 desc = new DXGI_SWAP_CHAIN_DESC1();
                desc.Width = (uint)width;
                desc.Height = (uint)height;
                desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                desc.Stereo = 0;
                desc.SampleDesc.Count = 1;
                desc.SampleDesc.Quality = 0;
                desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
                desc.BufferCount = 2;
                desc.Scaling = DXGI_SCALING_STRETCH;
                desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
                desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
                desc.Flags = 0;

                CreateSwapChainForHwndDelegate createSwapChain = GetComMethod<CreateSwapChainForHwndDelegate>(factory2, 15);
                hr = createSwapChain(factory2, _device, hwnd, ref desc, IntPtr.Zero, IntPtr.Zero, out _swapChain);
                if (hr < 0 || _swapChain == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("CreateSwapChainForHwnd failed: 0x{0:X8}", hr);
                    return false;
                }

                _fnCreateRtv = GetComMethod<CreateRenderTargetViewDelegate>(_device, 9);
                _fnClearRtv = GetComMethod<ClearRenderTargetViewDelegate>(_context, 50);
                _fnFlush = GetComMethod<FlushDelegate>(_context, 111);
                _fnPresent = GetComMethod<PresentDelegate>(_swapChain, 8);
                _fnGetBuffer = GetComMethod<GetBufferDelegate>(_swapChain, 9);
                _fnResizeBuffers = GetComMethod<ResizeBuffersDelegate>(_swapChain, 13);
                _fnGetFrameStatistics = GetComMethod<GetFrameStatisticsDelegate>(_swapChain, 16);
                _fnGetLastPresentCount = GetComMethod<GetLastPresentCountDelegate>(_swapChain, 17);

                _width = width;
                _height = height;

                if (!CreateBackBufferRtvLocked())
                {
                    return false;
                }

                return true;
            }
            finally
            {
                SafeRelease(ref factory2);
                SafeRelease(ref adapter);
                SafeRelease(ref dxgiDevice);
            }
        }

        private bool CreateBackBufferRtvLocked()
        {
            SafeRelease(ref _rtv);
            IntPtr backBuffer = IntPtr.Zero;
            try
            {
                Guid iidTex = IID_ID3D11Texture2D;
                int hr = _fnGetBuffer(_swapChain, 0, ref iidTex, out backBuffer);
                if (hr < 0 || backBuffer == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("GetBuffer failed: 0x{0:X8}", hr);
                    return false;
                }

                hr = _fnCreateRtv(_device, backBuffer, IntPtr.Zero, out _rtv);
                if (hr < 0 || _rtv == IntPtr.Zero)
                {
                    LastHResult = hr;
                    LastError = string.Format("CreateRenderTargetView failed: 0x{0:X8}", hr);
                    return false;
                }

                return true;
            }
            finally
            {
                SafeRelease(ref backBuffer);
            }
        }

        public void RequestResize(int width, int height)
        {
            int safeW = Math.Max(16, width);
            int safeH = Math.Max(16, height);
            lock (_resizeParamLock)
            {
                _requestedWidth = safeW;
                _requestedHeight = safeH;
                _resizePending = true;
            }
            Interlocked.Increment(ref _swapChainEpoch);
        }

        public bool Resize(int width, int height)
        {
            RequestResize(width, height);
            return EnsureReady(width, height);
        }

        public bool EnsureReady(int fallbackWidth, int fallbackHeight)
        {
            lock (_renderLock)
            {
                if (_disposed || _swapChain == IntPtr.Zero)
                {
                    return false;
                }
                uint unusedEpoch;
                return ApplyPendingResizeOrRecoverLocked(fallbackWidth, fallbackHeight, out unusedEpoch);
            }
        }

        private bool ApplyPendingResizeOrRecoverLocked(int fallbackWidth, int fallbackHeight, out uint stableEpoch)
        {
            stableEpoch = 0;
            int reqW = 0;
            int reqH = 0;
            bool hasPending;
            lock (_resizeParamLock)
            {
                hasPending = _resizePending;
                reqW = _requestedWidth;
                reqH = _requestedHeight;
            }

            if (hasPending || _rtv == IntPtr.Zero)
            {
                int targetW = hasPending ? Math.Max(16, reqW) : Math.Max(16, Math.Max(_width, fallbackWidth));
                int targetH = hasPending ? Math.Max(16, reqH) : Math.Max(16, Math.Max(_height, fallbackHeight));

                SafeRelease(ref _rtv);
                Interlocked.Increment(ref _swapChainEpoch);
                int hr = _fnResizeBuffers(_swapChain, 0, (uint)targetW, (uint)targetH, 0, 0);
                if (hr < 0)
                {
                    LastHResult = hr;
                    LastError = string.Format("ResizeBuffers failed: 0x{0:X8}", hr);
                    return false;
                }

                _width = targetW;
                _height = targetH;
                if (!CreateBackBufferRtvLocked())
                {
                    return false;
                }

                lock (_resizeParamLock)
                {
                    if (_resizePending && _requestedWidth == targetW && _requestedHeight == targetH)
                    {
                        _resizePending = false;
                    }
                }
            }

            if (_rtv == IntPtr.Zero)
            {
                return false;
            }

            // Capture stableEpoch BEFORE re-checking _resizePending; RequestResize sets _resizePending=true BEFORE incrementing epoch
            stableEpoch = unchecked((uint)Interlocked.CompareExchange(ref _swapChainEpoch, 0, 0));
            lock (_resizeParamLock)
            {
                if (_resizePending)
                {
                    return false;
                }
            }
            return true;
        }

        public uint CurrentEpoch
        {
            get { return unchecked((uint)Interlocked.CompareExchange(ref _swapChainEpoch, 0, 0)); }
        }

        public bool PresentSolidColor(
            float r,
            float g,
            float b,
            out long drawSubmitQpc,
            out long presentReturnQpc,
            out uint presentId,
            out uint swapChainEpoch)
        {
            drawSubmitQpc = 0;
            presentReturnQpc = 0;
            presentId = 0;
            swapChainEpoch = 0;

            lock (_renderLock)
            {
                if (_disposed || _swapChain == IntPtr.Zero)
                {
                    return false;
                }
                uint epochBefore;
                if (!ApplyPendingResizeOrRecoverLocked(_width, _height, out epochBefore))
                {
                    LastError = LastError ?? "SwapChain not ready or resize pending";
                    return false;
                }

                _colorScratch[0] = r;
                _colorScratch[1] = g;
                _colorScratch[2] = b;
                _colorScratch[3] = 1.0f;
                Marshal.Copy(_colorScratch, 0, _colorBuffer, 4);

                _fnClearRtv(_context, _rtv, _colorBuffer);
                _fnFlush(_context);

                NativeMethods.QueryPerformanceCounter(out drawSubmitQpc);
                int hr = _fnPresent(_swapChain, 1, 0);
                NativeMethods.QueryPerformanceCounter(out presentReturnQpc);
                uint epochAfter = unchecked((uint)Interlocked.CompareExchange(ref _swapChainEpoch, 0, 0));

                if (hr < 0)
                {
                    LastHResult = hr;
                    LastError = string.Format("Present failed: 0x{0:X8}", hr);
                    return false;
                }

                if (epochAfter != epochBefore)
                {
                    LastError = "SwapChain resized during Present";
                    swapChainEpoch = epochBefore;
                    return false;
                }

                int countHr = _fnGetLastPresentCount(_swapChain, out presentId);
                if (countHr < 0)
                {
                    presentId = 0;
                }

                swapChainEpoch = epochBefore;
                return true;
            }
        }

        public bool WaitForFrameStatistics(
            uint targetPresentId,
            uint expectedEpoch,
            int maxWaitFrames,
            out long syncQpc,
            out uint presentRefreshCount,
            out uint syncRefreshCount,
            out bool frameDropped)
        {
            syncQpc = 0;
            presentRefreshCount = 0;
            syncRefreshCount = 0;
            frameDropped = false;

            if (targetPresentId == 0 || expectedEpoch == 0)
            {
                return false;
            }

            for (int frame = 0; frame < maxWaitFrames; frame++)
            {
                int flushHr = NativeMethods.DwmFlush();
                if (flushHr != 0)
                {
                    Thread.Sleep(2);
                }

                for (int retry = 0; retry < 2; retry++)
                {
                    NativeMethods.DXGI_FRAME_STATISTICS stats;
                    int hr;
                    lock (_renderLock)
                    {
                        uint liveEpoch = unchecked((uint)Interlocked.CompareExchange(ref _swapChainEpoch, 0, 0));
                        if (_disposed || _swapChain == IntPtr.Zero || liveEpoch != expectedEpoch)
                        {
                            return false;
                        }
                        hr = _fnGetFrameStatistics(_swapChain, out stats);
                    }

                    if (hr == 0)
                    {
                        if (stats.PresentCount == targetPresentId)
                        {
                            presentRefreshCount = stats.PresentRefreshCount;
                            syncRefreshCount = stats.SyncRefreshCount;
                            // Strict rule: accept SyncQPCTime ONLY when PresentRefreshCount == SyncRefreshCount > 0
                            if (stats.SyncQPCTime > 0 &&
                                stats.PresentRefreshCount > 0 &&
                                stats.PresentRefreshCount == stats.SyncRefreshCount)
                            {
                                syncQpc = stats.SyncQPCTime;
                                frameDropped = false;
                                return true;
                            }
                            frameDropped = stats.SyncRefreshCount != stats.PresentRefreshCount;
                            return false;
                        }
                        if (stats.PresentCount > targetPresentId)
                        {
                            // Present count moved beyond our target frame; cannot match exact SyncQPCTime
                            return false;
                        }
                        break;
                    }
                    else if (hr == DXGI_ERROR_FRAME_STATISTICS_DISJOINT)
                    {
                        continue;
                    }
                    else if (hr == DXGI_ERROR_WAS_STILL_DRAWING)
                    {
                        break;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            return false;
        }

        private static T GetComMethod<T>(IntPtr comPtr, int vtableIndex) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comPtr);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, vtableIndex * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero)
            {
                ReleaseDelegate rel = GetComMethod<ReleaseDelegate>(ptr, 2);
                rel(ptr);
                ptr = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            lock (_renderLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                SafeRelease(ref _rtv);
                SafeRelease(ref _swapChain);
                SafeRelease(ref _context);
                SafeRelease(ref _device);
                if (_colorBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_colorBuffer);
                    _colorBuffer = IntPtr.Zero;
                }
            }
        }
    }
}
