using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ReactionSpeedLab
{
    internal sealed class DxgiStageControl : Control
    {
        public DxgiStageControl()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.Opaque |
                ControlStyles.Selectable,
                true);
            DoubleBuffered = false;
            TabStop = false;
            BackColor = Color.FromArgb(198, 40, 40);
        }

        protected override void OnPaintBackground(PaintEventArgs pevent)
        {
            // Never paint GDI background over a DXGI Flip-Model swapchain HWND
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Intentionally empty: DXGI swapchain owns all pixels when visible
        }
    }

    public sealed class StimulusPanel : Control
    {
        private enum GdiCommittedColor
        {
            None = 0,
            Red = 1,
            Green = 2
        }

        private static readonly Color BgIdle = Color.FromArgb(22, 27, 34);
        private static readonly Color BgRed = Color.FromArgb(198, 40, 40);
        private static readonly Color BgGreen = Color.FromArgb(0, 200, 83);
        private static readonly Color BgResult = Color.FromArgb(19, 34, 46);
        private static readonly Color BgFalseStart = Color.FromArgb(74, 44, 10);

        private const float RedR = 198f / 255f;
        private const float RedG = 40f / 255f;
        private const float RedB = 40f / 255f;
        private const float GreenR = 0f;
        private const float GreenG = 200f / 255f;
        private const float GreenB = 83f / 255f;

        private readonly DxgiStageControl _dxgiStage;
        private readonly object _gdiLock = new object();

        private volatile DxgiPresenter _dxgi;
        private IntPtr _redBrush;
        private IntPtr _greenBrush;
        private GdiCommittedColor _gdiCommittedColor = GdiCommittedColor.None;
        private int _gdiCommittedToken = -1;
        private volatile IntPtr _cachedSelfHwnd;
        private int _stageGeneration;
        private volatile bool _dxgiDisabledForTest;
        private volatile Func<EngineState> _liveStateProvider;
        private volatile Func<int> _liveTokenProvider;
        private volatile Func<int, EngineState, bool> _tokenActiveValidator;
        private volatile Action<string, bool> _onStageInvalidated;
        private VisualSnapshot _snapshot;
        private string _dxgiInitError = string.Empty;

        public StimulusPanel()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.Opaque |
                ControlStyles.ResizeRedraw |
                ControlStyles.Selectable,
                true);
            DoubleBuffered = false;
            TabStop = false;

            _redBrush = NativeMethods.CreateSolidBrush(NativeMethods.ToColorRef(BgRed.R, BgRed.G, BgRed.B));
            _greenBrush = NativeMethods.CreateSolidBrush(NativeMethods.ToColorRef(BgGreen.R, BgGreen.G, BgGreen.B));

            _dxgiStage = new DxgiStageControl();
            _dxgiStage.Dock = DockStyle.Fill;
            _dxgiStage.Visible = false;
            _dxgiStage.HandleCreated += new EventHandler(OnStageHandleCreated);
            _dxgiStage.HandleDestroyed += new EventHandler(OnStageHandleDestroyed);
            Controls.Add(_dxgiStage);
        }

        public bool IsUsingDxgi
        {
            get { return _dxgi != null; }
        }

        public string DxgiInitError
        {
            get { return _dxgiInitError; }
        }

        public void SetCallbacks(
            Func<EngineState> liveStateProvider,
            Action<string, bool> onStageInvalidated,
            Func<int, EngineState, bool> tokenActiveValidator,
            Func<int> liveTokenProvider)
        {
            _liveStateProvider = liveStateProvider;
            _onStageInvalidated = onStageInvalidated;
            _tokenActiveValidator = tokenActiveValidator;
            _liveTokenProvider = liveTokenProvider;
        }

        public void SetCallbacks(
            Func<EngineState> liveStateProvider,
            Action<string> onStageInvalidated,
            Func<int, EngineState, bool> tokenActiveValidator)
        {
            Action<string, bool> wrapped = onStageInvalidated != null
                ? new Action<string, bool>(delegate(string r, bool preserve) { onStageInvalidated(r); })
                : null;
            SetCallbacks(liveStateProvider, wrapped, tokenActiveValidator, null);
        }

        public void SetCallbacks(Func<EngineState> liveStateProvider, Action<string> onStageInvalidated)
        {
            SetCallbacks(liveStateProvider, onStageInvalidated, null);
        }

        private int ReadStageGeneration()
        {
            return Interlocked.CompareExchange(ref _stageGeneration, 0, 0);
        }

        private int BumpStageGeneration()
        {
            return Interlocked.Increment(ref _stageGeneration);
        }

        internal void DisableDxgiForTest()
        {
            _dxgiDisabledForTest = true;
            BumpStageGeneration();
            DxgiPresenter old = _dxgi;
            _dxgi = null;
            if (old != null)
            {
                old.Dispose();
            }
            if (_dxgiStage.Visible)
            {
                _dxgiStage.Visible = false;
            }
        }

        internal IntPtr EnsureStageHandleCreated()
        {
            return _dxgiStage.Handle;
        }

        private void OnStageHandleCreated(object sender, EventArgs e)
        {
            BumpStageGeneration();
            if (_dxgiDisabledForTest)
            {
                return;
            }

            DxgiPresenter old = _dxgi;
            _dxgi = null;
            if (old != null)
            {
                old.Dispose();
            }

            IntPtr stageHandle = _dxgiStage.Handle;
            string err;
            DxgiPresenter created = DxgiPresenter.TryCreate(stageHandle, Math.Max(64, _dxgiStage.Width), Math.Max(64, _dxgiStage.Height), out err);
            _dxgiInitError = err ?? string.Empty;
            _dxgi = created;
            if (created != null)
            {
                long subQpc, retQpc;
                uint pid, epoch;
                created.PresentSolidColor(RedR, RedG, RedB, out subQpc, out retQpc, out pid, out epoch);
            }
        }

        private void OnStageHandleDestroyed(object sender, EventArgs e)
        {
            BumpStageGeneration();
            Action<string, bool> inv = _onStageInvalidated;
            if (inv != null)
            {
                inv("测试舞台句柄重建，已安全取消本轮", true);
            }
            DxgiPresenter old = _dxgi;
            _dxgi = null;
            if (old != null)
            {
                old.Dispose();
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _cachedSelfHwnd = Handle;
            BumpStageGeneration();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            BumpStageGeneration();
            Action<string, bool> inv = _onStageInvalidated;
            if (inv != null)
            {
                inv("窗口句柄重建，已安全取消本轮", true);
            }
            _cachedSelfHwnd = IntPtr.Zero;
            base.OnHandleDestroyed(e);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Action<string, bool> inv = _onStageInvalidated;
            Func<EngineState> lsp = _liveStateProvider;
            if (inv != null && lsp != null)
            {
                EngineState st = lsp();
                if (IsActiveEngineState(st))
                {
                    inv("测试区尺寸发生变化，已安全取消本轮", true);
                }
            }
            DxgiPresenter dxgi = _dxgi;
            if (dxgi != null && Width > 0 && Height > 0)
            {
                dxgi.RequestResize(Width, Height);
            }
        }

        private static bool IsActiveEngineState(EngineState st)
        {
            return st == EngineState.WaitingRed ||
                   st == EngineState.PresentingGreen ||
                   st == EngineState.StimulusGreen ||
                   st == EngineState.ResolvingPresent;
        }

        public bool EnsureDxgiStageVisible()
        {
            DxgiPresenter dxgiBefore = _dxgi;
            if (dxgiBefore == null)
            {
                lock (_gdiLock)
                {
                    _gdiCommittedColor = GdiCommittedColor.None;
                    _gdiCommittedToken = -1;
                }
                return true;
            }
            if (IsDisposed || !IsHandleCreated)
            {
                return false;
            }

            int genBefore = ReadStageGeneration();
            bool uiReady = false;
            try
            {
                if (InvokeRequired)
                {
                    object result = Invoke(new Func<bool>(EnsureDxgiStageVisibleOnUi));
                    uiReady = result is bool && (bool)result;
                }
                else
                {
                    uiReady = EnsureDxgiStageVisibleOnUi();
                }
            }
            catch
            {
                return false;
            }

            DxgiPresenter dxgiAfter = _dxgi;
            if (!uiReady || dxgiAfter == null || dxgiAfter != dxgiBefore || ReadStageGeneration() != genBefore)
            {
                return false;
            }

            bool dxgiReady = dxgiAfter.EnsureReady(_dxgiStage.Width, _dxgiStage.Height);
            if (!dxgiReady)
            {
                _dxgiInitError = dxgiAfter.LastError ?? "EnsureReady failed";
            }
            return dxgiReady;
        }

        private bool EnsureDxgiStageVisibleOnUi()
        {
            if (IsDisposed || !IsHandleCreated || _dxgi == null)
            {
                return false;
            }
            if (!_dxgiStage.Visible)
            {
                _dxgiStage.Visible = true;
            }
            _dxgiStage.BringToFront();
            return _dxgiStage.Visible && _dxgiStage.IsHandleCreated && Width >= 16 && Height >= 16;
        }

        public void UpdateSnapshot(VisualSnapshot snapshot)
        {
            _snapshot = snapshot;
            if (snapshot != null && !IsActiveEngineState(snapshot.State))
            {
                lock (_gdiLock)
                {
                    EngineState live = _liveStateProvider != null ? _liveStateProvider() : snapshot.State;
                    if (!IsActiveEngineState(live))
                    {
                        _gdiCommittedColor = GdiCommittedColor.None;
                        _gdiCommittedToken = -1;
                    }
                }
            }

            DxgiPresenter dxgi = _dxgi;
            if (dxgi != null && snapshot != null)
            {
                bool showDxgiStage = IsActiveEngineState(snapshot.State);
                if (_dxgiStage.Visible != showDxgiStage)
                {
                    _dxgiStage.Visible = showDxgiStage;
                }
                if (!showDxgiStage)
                {
                    Invalidate();
                }
            }
            else
            {
                if (_dxgiStage.Visible)
                {
                    _dxgiStage.Visible = false;
                }
                Invalidate();
            }
        }

        public StimulusPresentResult PresentRed()
        {
            return PresentRed(-1);
        }

        public StimulusPresentResult PresentRed(int expectedToken)
        {
            DxgiPresenter dxgi = _dxgi;
            int gen = ReadStageGeneration();
            if (dxgi != null)
            {
                long subQpc, retQpc;
                uint pid, epoch;
                bool ok = dxgi.PresentSolidColor(RedR, RedG, RedB, out subQpc, out retQpc, out pid, out epoch);
                if (ok && ReadStageGeneration() != gen)
                {
                    ok = false;
                }
                return new StimulusPresentResult
                {
                    Success = ok,
                    DrawSubmitQpc = subQpc,
                    PresentReturnQpc = retQpc,
                    PresentId = pid,
                    SwapChainEpoch = epoch,
                    StageGeneration = gen,
                    ErrorMessage = ok ? string.Empty : (dxgi.LastError ?? "DXGI Present Red failed")
                };
            }

            return PaintGdiSolid(_redBrush, GdiCommittedColor.Red, expectedToken);
        }

        public StimulusPresentResult PresentGreen()
        {
            return PresentGreen(-1);
        }

        public StimulusPresentResult PresentGreen(int expectedToken)
        {
            DxgiPresenter dxgi = _dxgi;
            int gen = ReadStageGeneration();
            if (dxgi != null)
            {
                long subQpc, retQpc;
                uint pid, epoch;
                bool ok = dxgi.PresentSolidColor(GreenR, GreenG, GreenB, out subQpc, out retQpc, out pid, out epoch);
                if (ok && ReadStageGeneration() != gen)
                {
                    ok = false;
                }
                return new StimulusPresentResult
                {
                    Success = ok,
                    DrawSubmitQpc = subQpc,
                    PresentReturnQpc = retQpc,
                    PresentId = pid,
                    SwapChainEpoch = epoch,
                    StageGeneration = gen,
                    ErrorMessage = ok ? string.Empty : (dxgi.LastError ?? "DXGI Present Green failed")
                };
            }

            return PaintGdiSolid(_greenBrush, GdiCommittedColor.Green, expectedToken);
        }

        public PresentResolution WaitPresentResolution(StimulusPresentResult greenRes, int maxWaitFrames)
        {
            if (!greenRes.Success || greenRes.StageGeneration <= 0 || greenRes.StageGeneration != ReadStageGeneration())
            {
                return new PresentResolution { Source = PresentTimeSource.Unavailable };
            }

            DxgiPresenter dxgi = _dxgi;
            if (dxgi != null)
            {
                long syncQpc;
                uint presRefresh;
                uint syncRefresh;
                bool dropped;
                if (dxgi.WaitForFrameStatistics(
                    greenRes.PresentId,
                    greenRes.SwapChainEpoch,
                    maxWaitFrames,
                    out syncQpc,
                    out presRefresh,
                    out syncRefresh,
                    out dropped) && greenRes.StageGeneration == ReadStageGeneration())
                {
                    return new PresentResolution
                    {
                        Source = PresentTimeSource.DxgiSyncQpc,
                        PresentQpc = syncQpc,
                        PresentRefreshCount = presRefresh,
                        SyncRefreshCount = syncRefresh,
                        FrameDropped = dropped
                    };
                }
                return new PresentResolution
                {
                    Source = PresentTimeSource.Unavailable,
                    PresentQpc = 0,
                    PresentRefreshCount = presRefresh,
                    SyncRefreshCount = syncRefresh,
                    FrameDropped = dropped
                };
            }

            if (!greenRes.HasDwmBefore)
            {
                return new PresentResolution { Source = PresentTimeSource.Unavailable };
            }

            int flushHr = NativeMethods.DwmFlush();
            if (flushHr != 0 || greenRes.StageGeneration != ReadStageGeneration())
            {
                return new PresentResolution { Source = PresentTimeSource.Unavailable };
            }

            NativeMethods.DWM_TIMING_INFO afterInfo = new NativeMethods.DWM_TIMING_INFO();
            afterInfo.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.DWM_TIMING_INFO));
            int timingHr = NativeMethods.DwmGetCompositionTimingInfo(IntPtr.Zero, ref afterInfo);
            if (timingHr != 0 ||
                greenRes.StageGeneration != ReadStageGeneration() ||
                afterInfo.qpcVBlank == 0 ||
                afterInfo.cRefresh <= greenRes.DwmRefreshBefore ||
                afterInfo.qpcVBlank < (ulong)greenRes.DrawSubmitQpc)
            {
                return new PresentResolution
                {
                    Source = PresentTimeSource.Unavailable,
                    PresentQpc = 0,
                    FrameDropped = false
                };
            }

            bool droppedGdi = afterInfo.cFramesDropped > greenRes.DwmDroppedBefore;
            return new PresentResolution
            {
                Source = PresentTimeSource.DwmVBlankEstimate,
                PresentQpc = (long)afterInfo.qpcVBlank,
                PresentRefreshCount = (uint)Math.Min(uint.MaxValue, afterInfo.cRefresh),
                SyncRefreshCount = (uint)Math.Min(uint.MaxValue, afterInfo.cRefresh),
                FrameDropped = droppedGdi
            };
        }

        private StimulusPresentResult PaintGdiSolid(IntPtr brush, GdiCommittedColor committedColor, int expectedToken)
        {
            StimulusPresentResult res = new StimulusPresentResult();
            if (brush == IntPtr.Zero)
            {
                res.Success = false;
                res.ErrorMessage = "GDI brush invalid";
                return res;
            }

            lock (_gdiLock)
            {
                int genBefore = ReadStageGeneration();
                IntPtr hwnd = _cachedSelfHwnd;
                if (hwnd == IntPtr.Zero)
                {
                    res.Success = false;
                    res.ErrorMessage = "Stimulus HWND invalid";
                    return res;
                }

                Func<int, EngineState, bool> validator = _tokenActiveValidator;
                if (expectedToken >= 0 && validator != null)
                {
                    EngineState reqState = committedColor == GdiCommittedColor.Red
                        ? EngineState.WaitingRed
                        : EngineState.PresentingGreen;
                    if (!validator(expectedToken, reqState))
                    {
                        res.Success = false;
                        res.ErrorMessage = "Trial token stale before GDI draw";
                        return res;
                    }
                }

                NativeMethods.DWM_TIMING_INFO beforeInfo = new NativeMethods.DWM_TIMING_INFO();
                beforeInfo.cbSize = (uint)Marshal.SizeOf(typeof(NativeMethods.DWM_TIMING_INFO));
                if (NativeMethods.DwmGetCompositionTimingInfo(IntPtr.Zero, ref beforeInfo) == 0)
                {
                    res.HasDwmBefore = true;
                    res.DwmRefreshBefore = beforeInfo.cRefresh;
                    res.DwmDroppedBefore = beforeInfo.cFramesDropped;
                }

                NativeMethods.RECT rect;
                if (!NativeMethods.GetClientRect(hwnd, out rect))
                {
                    res.Success = false;
                    res.ErrorMessage = "GetClientRect failed";
                    return res;
                }

                IntPtr hdc = NativeMethods.GetDC(hwnd);
                if (hdc == IntPtr.Zero)
                {
                    res.Success = false;
                    res.ErrorMessage = "GetDC failed";
                    return res;
                }

                try
                {
                    long subQpc;
                    NativeMethods.QueryPerformanceCounter(out subQpc);
                    res.DrawSubmitQpc = subQpc;

                    int fillOk = NativeMethods.FillRect(hdc, ref rect, brush);
                    if (fillOk == 0)
                    {
                        res.Success = false;
                        res.ErrorMessage = "FillRect failed";
                        return res;
                    }
                    bool flushed = NativeMethods.GdiFlush();
                    if (!flushed)
                    {
                        res.Success = false;
                        res.ErrorMessage = "GdiFlush failed";
                        return res;
                    }

                    if (_cachedSelfHwnd != hwnd || _cachedSelfHwnd == IntPtr.Zero || ReadStageGeneration() != genBefore)
                    {
                        res.Success = false;
                        res.ErrorMessage = "Stimulus handle recreated during GDI draw";
                        return res;
                    }

                    // Publish committed GDI color + trial token + stage generation under _gdiLock upon verified flush
                    _gdiCommittedColor = committedColor;
                    _gdiCommittedToken = expectedToken;
                    res.StageGeneration = genBefore;
                }
                finally
                {
                    NativeMethods.ReleaseDC(hwnd, hdc);
                }
            }

            long retQpc;
            NativeMethods.QueryPerformanceCounter(out retQpc);
            res.Success = true;
            res.PresentReturnQpc = retQpc;
            res.PresentId = 0;
            return res;
        }

        private bool DoesCommittedTokenMatch(EngineState state)
        {
            if (_gdiCommittedColor == GdiCommittedColor.None)
            {
                return false;
            }
            Func<int> tokenProvider = _liveTokenProvider;
            if (tokenProvider != null)
            {
                int liveToken = tokenProvider();
                return (_gdiCommittedToken == liveToken) || (_gdiCommittedToken < 0 && liveToken < 0);
            }
            Func<int, EngineState, bool> validator = _tokenActiveValidator;
            if (validator != null && _gdiCommittedToken >= 0)
            {
                return validator(_gdiCommittedToken, state);
            }
            return (_gdiCommittedColor == GdiCommittedColor.Green &&
                    (state == EngineState.PresentingGreen ||
                     state == EngineState.StimulusGreen ||
                     state == EngineState.ResolvingPresent)) ||
                   (_gdiCommittedColor == GdiCommittedColor.Red && state == EngineState.WaitingRed);
        }

        private Color ResolveActiveGdiColor(EngineState state)
        {
            if (DoesCommittedTokenMatch(state))
            {
                if (_gdiCommittedColor == GdiCommittedColor.Green)
                {
                    return BgGreen;
                }
                if (_gdiCommittedColor == GdiCommittedColor.Red)
                {
                    return BgRed;
                }
            }
            return (state == EngineState.StimulusGreen || state == EngineState.ResolvingPresent) ? BgGreen : BgRed;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            EngineState initialState;

            lock (_gdiLock)
            {
                initialState = _liveStateProvider != null
                    ? _liveStateProvider()
                    : (_snapshot != null ? _snapshot.State : EngineState.Idle);

                if (IsActiveEngineState(initialState))
                {
                    Color activeColor = ResolveActiveGdiColor(initialState);
                    using (SolidBrush br = new SolidBrush(activeColor))
                    {
                        e.Graphics.FillRectangle(br, ClientRectangle);
                    }
                    return;
                }

                // Engine is quiescent: clear any residual active committed color
                _gdiCommittedColor = GdiCommittedColor.None;
                _gdiCommittedToken = -1;
            }

            // Render quiescent screen into offscreen buffer, then re-verify under _gdiLock before blitting
            using (BufferedGraphics buf = BufferedGraphicsManager.Current.Allocate(e.Graphics, ClientRectangle))
            {
                PaintQuiescentScreen(buf.Graphics, initialState);

                lock (_gdiLock)
                {
                    EngineState postState = _liveStateProvider != null ? _liveStateProvider() : initialState;
                    bool hasCommittedCurrent = _liveStateProvider == null
                        ? _gdiCommittedColor != GdiCommittedColor.None
                        : DoesCommittedTokenMatch(postState);
                    if (IsActiveEngineState(postState) || hasCommittedCurrent)
                    {
                        Color activeColor = ResolveActiveGdiColor(postState);
                        using (SolidBrush br = new SolidBrush(activeColor))
                        {
                            e.Graphics.FillRectangle(br, ClientRectangle);
                        }
                        return;
                    }
                    buf.Render(e.Graphics);
                }
            }
        }

        private void PaintQuiescentScreen(Graphics g, EngineState liveState)
        {
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            VisualSnapshot snap = _snapshot;
            if (snap == null)
            {
                using (SolidBrush bg = new SolidBrush(BgIdle))
                {
                    g.FillRectangle(bg, ClientRectangle);
                }
                return;
            }

            Color bgColor = BgIdle;
            if (liveState == EngineState.Result || liveState == EngineState.SessionComplete)
            {
                bgColor = BgResult;
            }
            else if (liveState == EngineState.FalseStart)
            {
                bgColor = BgFalseStart;
            }

            using (SolidBrush bg = new SolidBrush(bgColor))
            {
                g.FillRectangle(bg, ClientRectangle);
            }

            using (Pen borderPen = new Pen(Color.FromArgb(42, 49, 66), 1f))
            {
                g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
            }

            string targetName = (snap.Mode == TestMode.MouseDown || snap.Mode == TestMode.MouseUp)
                ? RawInputParser.GetMouseButtonDisplayName(snap.MouseTarget)
                : snap.KeyTarget.DisplayName;

            string bigText = string.Empty;
            string titleText = string.Empty;
            string subText = string.Empty;
            string hintText = string.Empty;
            Color bigColor = Color.FromArgb(110, 231, 183);
            Color titleColor = Color.FromArgb(240, 246, 252);
            Color subColor = Color.FromArgb(180, 192, 208);

            string baselineDesc = snap.Baseline == TimingBaseline.RawDraw
                ? "绘制提交时刻"
                : (snap.IsUsingDxgi ? "DXGI 呈帧同步" : "桌面合成时间估计 (DWM)");

            switch (liveState)
            {
                case EngineState.Idle:
                    titleText = BuildStartPrompt(snap, targetName);
                    subText = string.Format("当前模式：{0}  ·  目标：{1}  ·  计时基准：{2}",
                        ReactionEngine.GetModeShortName(snap.Mode),
                        targetName,
                        baselineDesc);
                    hintText = !string.IsNullOrEmpty(snap.StatusDetail)
                        ? snap.StatusDetail
                        : "屏幕变红后等待随机 1.8~4.8 秒，变绿瞬间执行动作";
                    break;

                case EngineState.FalseStart:
                    titleText = "抢跑无效 (False Start)";
                    subText = string.IsNullOrEmpty(snap.StatusDetail) ? "过早触发动作，未计入有效成绩" : snap.StatusDetail;
                    hintText = BuildStartPrompt(snap, targetName);
                    titleColor = Color.FromArgb(255, 213, 128);
                    subColor = Color.FromArgb(255, 236, 179);
                    break;

                case EngineState.Result:
                case EngineState.SessionComplete:
                    if (snap.LastTrial != null)
                    {
                        TrialRecord tr = snap.LastTrial;
                        double? activeMs;
                        TrialValidity activeVal;
                        tr.Evaluate(snap.Baseline, snap.QpcFrequency, out activeMs, out activeVal);

                        double? drawMs;
                        TrialValidity drawVal;
                        tr.Evaluate(TimingBaseline.RawDraw, snap.QpcFrequency, out drawMs, out drawVal);

                        double? presMs;
                        TrialValidity presVal;
                        tr.Evaluate(TimingBaseline.HardwarePresent, snap.QpcFrequency, out presMs, out presVal);

                        double? d2p = tr.GetDrawToPresentMs(snap.QpcFrequency);

                        if (activeVal == TrialValidity.Valid && activeMs.HasValue)
                        {
                            bigText = string.Format("{0:F2} ms", activeMs.Value);
                            bigColor = Color.FromArgb(110, 231, 183);
                        }
                        else if (activeVal == TrialValidity.EarlyBeforeOrigin && activeMs.HasValue)
                        {
                            bigText = string.Format("无效 ({0:F2} ms)", activeMs.Value);
                            bigColor = Color.FromArgb(245, 158, 11);
                        }
                        else
                        {
                            bigText = "不可用";
                            bigColor = Color.FromArgb(245, 158, 11);
                        }

                        string roundInfo = snap.TargetRounds > 0
                            ? string.Format("分组有效 {0} / {1} 轮", snap.CompletedValidRounds, snap.TargetRounds)
                            : string.Format("分组有效 {0} 轮", snap.CompletedValidRounds);

                        string presStr = presVal == TrialValidity.PresentUnavailable || !presMs.HasValue
                            ? "不可用"
                            : (presVal == TrialValidity.EarlyBeforeOrigin
                                ? string.Format("{0:F2} ms(呈帧前)", presMs.Value)
                                : string.Format("{0:F2} ms", presMs.Value));

                        string drawStr = drawMs.HasValue ? string.Format("{0:F2} ms", drawMs.Value) : "不可用";
                        string d2pStr = d2p.HasValue ? string.Format("{0:F2} ms", d2p.Value) : "不可用";
                        string srcLabel = ReactionEngine.FormatSource(tr.PresentSource);
                        string dropNote = tr.FrameDropped ? "  [掉帧/跨刷新]" : string.Empty;

                        subText = string.Format(
                            "{0}  ·  呈帧起算: {1}  |  绘制起算: {2}  |  Δ呈帧: {3} ({4}){5}",
                            roundInfo, presStr, drawStr, d2pStr, srcLabel, dropNote);
                    }
                    if (liveState == EngineState.SessionComplete)
                    {
                        titleText = string.Format("本组 {0} 轮测试完成！", snap.CompletedValidRounds);
                        hintText = BuildStartPrompt(snap, targetName) + "（继续将留档并开启下一轮组）";
                    }
                    else
                    {
                        hintText = string.IsNullOrEmpty(snap.StatusDetail)
                            ? BuildStartPrompt(snap, targetName) + " 继续下一轮"
                            : snap.StatusDetail;
                    }
                    break;
            }

            DrawCenteredContent(g, bigText, bigColor, titleText, subText, hintText, titleColor, subColor);
        }

        private static string BuildStartPrompt(VisualSnapshot snap, string targetName)
        {
            if (snap.PendingStartRelease && !string.IsNullOrEmpty(snap.StatusDetail))
            {
                return snap.StatusDetail;
            }
            switch (snap.Mode)
            {
                case TestMode.MouseDown:
                    return string.Format("点击此处 [{0}] 开始测试", targetName);
                case TestMode.MouseUp:
                    return string.Format("在测试区内按住 [{0}] 不放开始测试", targetName);
                case TestMode.KeyDown:
                    return string.Format("按下并松开 [{0}]（或左键点击此处）开始测试", targetName);
                case TestMode.KeyUp:
                    return string.Format("按住键盘 [{0}] 不放开始测试", targetName);
                default:
                    return "开始测试";
            }
        }

        private void DrawCenteredContent(
            Graphics g,
            string bigText,
            Color bigColor,
            string titleText,
            string subText,
            string hintText,
            Color titleColor,
            Color subColor)
        {
            Rectangle area = new Rectangle(24, 16, Math.Max(100, Width - 48), Math.Max(80, Height - 32));
            int centerY = Height / 2;

            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;

                if (!string.IsNullOrEmpty(bigText))
                {
                    using (Font bigFont = new Font("Consolas", 46f, FontStyle.Bold, GraphicsUnit.Point))
                    using (Brush bigBrush = new SolidBrush(bigColor))
                    {
                        Rectangle bigRect = new Rectangle(area.Left, centerY - 96, area.Width, 84);
                        g.DrawString(bigText, bigFont, bigBrush, bigRect, sf);
                    }

                    if (!string.IsNullOrEmpty(titleText))
                    {
                        using (Font titleFont = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold, GraphicsUnit.Point))
                        using (Brush titleBrush = new SolidBrush(titleColor))
                        {
                            Rectangle titleRect = new Rectangle(area.Left, centerY - 6, area.Width, 34);
                            g.DrawString(titleText, titleFont, titleBrush, titleRect, sf);
                        }
                    }

                    if (!string.IsNullOrEmpty(subText))
                    {
                        using (Font subFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Regular, GraphicsUnit.Point))
                        using (Brush subBrush = new SolidBrush(subColor))
                        {
                            Rectangle subRect = new Rectangle(area.Left, centerY + 32, area.Width, 30);
                            g.DrawString(subText, subFont, subBrush, subRect, sf);
                        }
                    }

                    if (!string.IsNullOrEmpty(hintText))
                    {
                        using (Font hintFont = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Regular, GraphicsUnit.Point))
                        using (Brush hintBrush = new SolidBrush(Color.FromArgb(200, 212, 226)))
                        {
                            Rectangle hintRect = new Rectangle(area.Left, centerY + 70, area.Width, 34);
                            g.DrawString(hintText, hintFont, hintBrush, hintRect, sf);
                        }
                    }
                }
                else
                {
                    using (Font titleFont = new Font("Microsoft YaHei UI", 23f, FontStyle.Bold, GraphicsUnit.Point))
                    using (Brush titleBrush = new SolidBrush(titleColor))
                    {
                        Rectangle titleRect = new Rectangle(area.Left, centerY - 46, area.Width, 52);
                        g.DrawString(titleText, titleFont, titleBrush, titleRect, sf);
                    }

                    if (!string.IsNullOrEmpty(subText))
                    {
                        using (Font subFont = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Regular, GraphicsUnit.Point))
                        using (Brush subBrush = new SolidBrush(subColor))
                        {
                            Rectangle subRect = new Rectangle(area.Left, centerY + 14, area.Width, 32);
                            g.DrawString(subText, subFont, subBrush, subRect, sf);
                        }
                    }

                    if (!string.IsNullOrEmpty(hintText))
                    {
                        using (Font hintFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point))
                        using (Brush hintBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
                        {
                            Rectangle hintRect = new Rectangle(area.Left, centerY + 54, area.Width, 28);
                            g.DrawString(hintText, hintFont, hintBrush, hintRect, sf);
                        }
                    }
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            DxgiPresenter old = _dxgi;
            _dxgi = null;
            if (old != null)
            {
                old.Dispose();
            }
            if (_redBrush != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(_redBrush);
                _redBrush = IntPtr.Zero;
            }
            if (_greenBrush != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(_greenBrush);
                _greenBrush = IntPtr.Zero;
            }
            base.Dispose(disposing);
        }
    }
}
