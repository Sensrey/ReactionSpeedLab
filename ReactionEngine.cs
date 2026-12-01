using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ReactionSpeedLab
{
    public enum EngineState
    {
        Idle = 0,
        WaitingRed = 1,
        PresentingGreen = 2,
        StimulusGreen = 3,
        ResolvingPresent = 4,
        Result = 5,
        FalseStart = 6,
        SessionComplete = 7
    }

    public enum PresentTimeSource
    {
        Pending = 0,
        DxgiSyncQpc = 1,
        DwmVBlankEstimate = 2,
        Unavailable = 3
    }

    public enum TrialValidity
    {
        Valid = 0,
        EarlyBeforeOrigin = 1,
        PresentUnavailable = 2
    }

    public struct StimulusPresentResult
    {
        public bool Success;
        public long DrawSubmitQpc;
        public long PresentReturnQpc;
        public uint PresentId;
        public uint SwapChainEpoch;
        public int StageGeneration;
        public ulong DwmRefreshBefore;
        public ulong DwmDroppedBefore;
        public bool HasDwmBefore;
        public string ErrorMessage;
    }

    public struct PresentResolution
    {
        public PresentTimeSource Source;
        public long PresentQpc;
        public uint PresentRefreshCount;
        public uint SyncRefreshCount;
        public bool FrameDropped;
    }

    public sealed class TrialRecord
    {
        public int GlobalIndex { get; set; }
        public TestMode Mode { get; set; }
        public string TargetId { get; set; }
        public string TargetLabel { get; set; }
        public long DrawSubmitQpc { get; set; }
        public long PresentReturnQpc { get; set; }
        public long PresentQpc { get; set; }
        public long InputQpc { get; set; }
        public uint PresentRefreshCount { get; set; }
        public uint SyncRefreshCount { get; set; }
        public PresentTimeSource PresentSource { get; set; }
        public uint PresentId { get; set; }
        public bool FrameDropped { get; set; }
        public TimingBaseline ActiveBaselineAtTrial { get; set; }
        public bool RealTimeFalseStart { get; set; }
        public DateTime Timestamp { get; set; }

        public void Evaluate(TimingBaseline baseline, long qpcFreq, out double? durationMs, out TrialValidity validity)
        {
            if (baseline == TimingBaseline.RawDraw)
            {
                double ms = (InputQpc - DrawSubmitQpc) * 1000.0 / qpcFreq;
                durationMs = ms;
                validity = InputQpc < DrawSubmitQpc ? TrialValidity.EarlyBeforeOrigin : TrialValidity.Valid;
                return;
            }

            if (PresentSource == PresentTimeSource.Unavailable || PresentSource == PresentTimeSource.Pending || PresentQpc <= 0)
            {
                durationMs = null;
                validity = TrialValidity.PresentUnavailable;
                return;
            }

            double presentMs = (InputQpc - PresentQpc) * 1000.0 / qpcFreq;
            durationMs = presentMs;
            validity = InputQpc < PresentQpc ? TrialValidity.EarlyBeforeOrigin : TrialValidity.Valid;
        }

        public double? GetDrawToPresentMs(long qpcFreq)
        {
            if (PresentSource == PresentTimeSource.Unavailable || PresentSource == PresentTimeSource.Pending || PresentQpc <= 0)
            {
                return null;
            }
            return (PresentQpc - DrawSubmitQpc) * 1000.0 / qpcFreq;
        }
    }

    public struct SessionStats
    {
        public int ValidCount;
        public int TotalRecordedCount;
        public int FalseStarts;
        public double MedianMs;
        public double MeanMs;
        public double TrimmedMeanMs;
        public double MinMs;
        public double MaxMs;
        public double StdDevMs;
    }

    public sealed class VisualSnapshot
    {
        public EngineState State { get; set; }
        public TestMode Mode { get; set; }
        public MouseButtonTarget MouseTarget { get; set; }
        public KeyTarget KeyTarget { get; set; }
        public TimingBaseline Baseline { get; set; }
        public int TargetRounds { get; set; }
        public int CompletedValidRounds { get; set; }
        public bool PendingStartRelease { get; set; }
        public TrialRecord LastTrial { get; set; }
        public string StatusDetail { get; set; }
        public bool IsUsingDxgi { get; set; }
        public long QpcFrequency { get; set; }
    }

    public sealed class DashboardSnapshot
    {
        public TestMode Mode { get; set; }
        public string TargetLabel { get; set; }
        public TimingBaseline Baseline { get; set; }
        public bool IsUsingDxgi { get; set; }
        public long QpcFrequency { get; set; }
        public SessionStats Stats { get; set; }
        public List<TrialRecord> ViewTrials { get; set; }
    }

    public sealed class ReactionEngine : IDisposable
    {
        private const int MinDelayMs = 1800;
        private const int MaxDelayMs = 4800;
        private const double ExpLambdaMs = 950.0;
        private const int PostTrialCooldownMs = 280;

        private readonly object _stateLock = new object();
        private readonly long _qpcFreq;
        private readonly Random _rng = new Random();

        // Append-only full trial history (never physically deleted on reset or session rollover)
        private readonly List<TrialRecord> _allTrials = new List<TrialRecord>();
        private readonly Dictionary<string, int> _viewStartGlobalIndex = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _falseStartsByView = new Dictionary<string, int>();
        private int _nextGlobalIndex;

        private readonly Func<bool> _ensureStageVisible;
        private readonly Func<int, StimulusPresentResult> _presentRed;
        private readonly Func<int, StimulusPresentResult> _presentGreen;
        private readonly Func<StimulusPresentResult, int, PresentResolution> _waitPresentResolution;
        private readonly Action _onStateChangedAsync;

        private readonly AutoResetEvent _wakeWorker = new AutoResetEvent(false);
        private readonly Thread _workerThread;
        private volatile bool _disposing;
        private int _disposedOnce;
        private volatile EngineState _volatileState = EngineState.Idle;
        private volatile int _volatileToken;
        private volatile bool _isUsingDxgi;

        private EngineState _state = EngineState.Idle;
        private TestMode _mode = TestMode.MouseDown;
        private MouseButtonTarget _mouseTarget = MouseButtonTarget.Left;
        private KeyTarget _keyTarget = KeyTarget.CreateSpaceDefault();
        private TimingBaseline _baseline = TimingBaseline.HardwarePresent;
        private TimingBaseline _activeTrialBaseline = TimingBaseline.HardwarePresent;
        private int _targetRounds = 10; // 0 means unlimited

        // O(1) incremental cache for active view
        private int _activeViewValidCount;
        private int _activeViewFalseStarts;
        private TrialRecord _activeViewLastTrial;

        private int _trialToken;
        private long _scheduledTargetQpc;
        private long _tDrawSubmitQpc;
        private long _tPresentReturnQpc;
        private long _tPresentQpc;
        private uint _greenPresentId;
        private uint _greenPresentRefreshCount;
        private uint _greenSyncRefreshCount;
        private PresentTimeSource _presentSource = PresentTimeSource.Pending;
        private bool _frameDropped;
        private long _pendingReactionInputQpc;

        private bool _hasBufferedPresentInput;
        private long _bufferedPresentInputQpc;

        private bool _targetHeld;
        private bool _pendingStartRelease;
        private MouseButtonTarget? _pendingStartMouseButton;
        private long _cooldownUntilQpc;
        private string _statusDetail = string.Empty;

        private double _detectedRefreshHz = 60.0;
        private long _detectedRefreshTicks;

        public ReactionEngine(
            long qpcFrequency,
            bool isUsingDxgi,
            Func<bool> ensureStageVisible,
            Func<int, StimulusPresentResult> presentRed,
            Func<int, StimulusPresentResult> presentGreen,
            Func<StimulusPresentResult, int, PresentResolution> waitPresentResolution,
            Action onStateChangedAsync)
        {
            if (qpcFrequency <= 0)
            {
                throw new ArgumentOutOfRangeException("qpcFrequency");
            }
            _qpcFreq = qpcFrequency;
            _isUsingDxgi = isUsingDxgi;
            _ensureStageVisible = ensureStageVisible;
            _presentRed = presentRed;
            _presentGreen = presentGreen;
            _waitPresentResolution = waitPresentResolution;
            _onStateChangedAsync = onStateChangedAsync;

            RefreshDisplayTiming();

            _workerThread = new Thread(WorkerLoop);
            _workerThread.IsBackground = true;
            _workerThread.Name = "ReactionPrecisionWorker";
            _workerThread.Priority = ThreadPriority.Highest;
            _workerThread.Start();
        }

        public long QpcFrequency
        {
            get { return _qpcFreq; }
        }

        public EngineState LiveState
        {
            get { return _volatileState; }
        }

        public int LiveToken
        {
            get { return _volatileToken; }
        }

        public bool IsTokenActiveForDraw(int expectedToken, EngineState expectedState)
        {
            return !_disposing && _volatileToken == expectedToken && _volatileState == expectedState;
        }

        public bool IsUsingDxgi
        {
            get { return _isUsingDxgi; }
            set { _isUsingDxgi = value; }
        }

        public double DetectedRefreshHz
        {
            get { return _detectedRefreshHz; }
        }

        public double DetectedFrameMs
        {
            get { return _detectedRefreshHz > 1.0 ? 1000.0 / _detectedRefreshHz : 16.6667; }
        }

        public void RefreshDisplayTiming()
        {
            NativeMethods.DWM_TIMING_INFO info = new NativeMethods.DWM_TIMING_INFO();
            info.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(NativeMethods.DWM_TIMING_INFO));
            int hr = NativeMethods.DwmGetCompositionTimingInfo(IntPtr.Zero, ref info);
            if (hr == 0 && info.rateRefresh.uiDenominator > 0 && info.rateRefresh.uiNumerator > 0)
            {
                double hz = (double)info.rateRefresh.uiNumerator / (double)info.rateRefresh.uiDenominator;
                if (hz >= 23.0 && hz <= 1000.0)
                {
                    _detectedRefreshHz = hz;
                    _detectedRefreshTicks = (long)Math.Round(_qpcFreq / hz);
                    return;
                }
            }
            _detectedRefreshHz = 60.0;
            _detectedRefreshTicks = (long)Math.Round(_qpcFreq / 60.0);
        }

        public void SetMode(TestMode mode)
        {
            lock (_stateLock)
            {
                if (_mode == mode)
                {
                    return;
                }
                _mode = mode;
                CancelActiveTrialLocked(EngineState.Idle, string.Empty);
                RecomputeActiveViewCacheLocked();
            }
            NotifyStateChanged();
        }

        public void SetMouseTarget(MouseButtonTarget button)
        {
            lock (_stateLock)
            {
                if (_mouseTarget == button)
                {
                    return;
                }
                _mouseTarget = button;
                CancelActiveTrialLocked(EngineState.Idle, string.Empty);
                RecomputeActiveViewCacheLocked();
            }
            NotifyStateChanged();
        }

        public void SetKeyTarget(KeyTarget keyTarget)
        {
            lock (_stateLock)
            {
                _keyTarget = keyTarget;
                CancelActiveTrialLocked(EngineState.Idle, string.Empty);
                RecomputeActiveViewCacheLocked();
            }
            NotifyStateChanged();
        }

        public void SetBaseline(TimingBaseline baseline)
        {
            lock (_stateLock)
            {
                if (_baseline == baseline)
                {
                    return;
                }
                _baseline = baseline;
                RecomputeActiveViewCacheLocked();

                // Update quiescent display state if not mid-trial
                if (_state == EngineState.Result || _state == EngineState.SessionComplete ||
                    _state == EngineState.FalseStart || _state == EngineState.Idle)
                {
                    if (_targetRounds > 0 && _activeViewValidCount >= _targetRounds)
                    {
                        _state = EngineState.SessionComplete;
                        _volatileState = _state;
                        _statusDetail = string.Format("当前分组已完成 {0} 轮有效测试", _targetRounds);
                    }
                    else if (_activeViewLastTrial != null)
                    {
                        _state = EngineState.Result;
                        _volatileState = _state;
                        _statusDetail = string.Empty;
                    }
                    else
                    {
                        _state = EngineState.Idle;
                        _volatileState = _state;
                        _statusDetail = string.Empty;
                    }
                }
            }
            NotifyStateChanged();
        }

        public void SetTargetRounds(int rounds)
        {
            lock (_stateLock)
            {
                _targetRounds = rounds;
                if (_state == EngineState.SessionComplete && (_targetRounds == 0 || _activeViewValidCount < _targetRounds))
                {
                    _state = _activeViewLastTrial != null ? EngineState.Result : EngineState.Idle;
                    _volatileState = _state;
                    _statusDetail = string.Empty;
                }
                else if (_state == EngineState.Result && _targetRounds > 0 && _activeViewValidCount >= _targetRounds)
                {
                    _state = EngineState.SessionComplete;
                    _volatileState = _state;
                    _statusDetail = string.Format("当前分组已完成 {0} 轮有效测试", _targetRounds);
                }
            }
            NotifyStateChanged();
        }

        // Advances only the current (Mode, TargetId, Baseline) view boundary; preserves other baselines & full CSV history
        public void ResetCurrentView()
        {
            lock (_stateLock)
            {
                AdvanceCurrentViewBoundaryLocked();
                CancelActiveTrialLocked(EngineState.Idle, string.Empty);
                RecomputeActiveViewCacheLocked();
            }
            NotifyStateChanged();
        }

        public void AbortActiveTrial(string reason)
        {
            AbortActiveTrial(reason, false);
        }

        public void AbortActiveTrial(string reason, bool preservePhysicalHold)
        {
            bool changed = false;
            lock (_stateLock)
            {
                if (_state == EngineState.WaitingRed ||
                    _state == EngineState.PresentingGreen ||
                    _state == EngineState.StimulusGreen ||
                    _state == EngineState.ResolvingPresent ||
                    _pendingStartRelease)
                {
                    CancelActiveTrialLocked(EngineState.Idle, reason ?? string.Empty, preservePhysicalHold);
                    changed = true;
                }
                else if (!preservePhysicalHold)
                {
                    _targetHeld = false;
                }
            }
            if (changed)
            {
                NotifyStateChanged();
            }
        }

        public bool IsInActiveTrialOrArming()
        {
            lock (_stateLock)
            {
                return _state == EngineState.WaitingRed ||
                       _state == EngineState.PresentingGreen ||
                       _state == EngineState.StimulusGreen ||
                       _state == EngineState.ResolvingPresent ||
                       _pendingStartRelease;
            }
        }

        public void HandleRawInput(RawInputEvent ev, bool cursorInsideStimulus)
        {
            bool stateChanged = false;
            bool shouldWakeWorker = false;

            lock (_stateLock)
            {
                if (_disposing)
                {
                    return;
                }

                if (_mode == TestMode.MouseDown || _mode == TestMode.MouseUp)
                {
                    if (!ev.IsMouse)
                    {
                        return;
                    }
                    stateChanged = HandleMouseInputLocked(ev, cursorInsideStimulus, out shouldWakeWorker);
                }
                else
                {
                    if (ev.IsMouse)
                    {
                        stateChanged = HandleOptionalMouseStartForKeyboardModeLocked(ev, cursorInsideStimulus, out shouldWakeWorker);
                    }
                    else
                    {
                        stateChanged = HandleKeyboardInputLocked(ev, out shouldWakeWorker);
                    }
                }
            }

            if (shouldWakeWorker)
            {
                _wakeWorker.Set();
            }
            if (stateChanged)
            {
                NotifyStateChanged();
            }
        }

        private bool HandleMouseInputLocked(RawInputEvent ev, bool cursorInsideStimulus, out bool wakeWorker)
        {
            wakeWorker = false;

            if (_mode == TestMode.MouseDown)
            {
                if (_state == EngineState.Idle || _state == EngineState.Result ||
                    _state == EngineState.FalseStart || _state == EngineState.SessionComplete)
                {
                    if (_pendingStartRelease)
                    {
                        if (!ev.IsDown && _pendingStartMouseButton.HasValue && ev.MouseButton == _pendingStartMouseButton.Value)
                        {
                            _pendingStartRelease = false;
                            _pendingStartMouseButton = null;
                            _targetHeld = false;
                            if (IsCurrentViewCompletedLocked())
                            {
                                AdvanceCurrentViewBoundaryLocked();
                                RecomputeActiveViewCacheLocked();
                            }
                            StartWaitingRedLocked(ev.QpcTimestamp);
                            wakeWorker = true;
                            return true;
                        }
                        return false;
                    }

                    if (ev.IsDown)
                    {
                        bool wasHeld = false;
                        if (ev.MouseButton == _mouseTarget)
                        {
                            wasHeld = _targetHeld;
                            _targetHeld = true;
                        }
                        if (!wasHeld && cursorInsideStimulus && ev.QpcTimestamp >= _cooldownUntilQpc &&
                            (ev.MouseButton == _mouseTarget || ev.MouseButton == MouseButtonTarget.Left))
                        {
                            _pendingStartRelease = true;
                            _pendingStartMouseButton = ev.MouseButton;
                            _statusDetail = string.Format("请松开 {0} 进入红色等待区...", RawInputParser.GetMouseButtonDisplayName(ev.MouseButton));
                            return true;
                        }
                        return false;
                    }
                    if (ev.MouseButton == _mouseTarget)
                    {
                        _targetHeld = false;
                    }
                    return false;
                }

                if (ev.MouseButton != _mouseTarget)
                {
                    return false;
                }

                // Always track release even if pointer moved or during ResolvingPresent
                if (!ev.IsDown)
                {
                    _targetHeld = false;
                    return false;
                }

                if (_state == EngineState.ResolvingPresent)
                {
                    _targetHeld = true;
                    return false;
                }

                // MouseDown requires pointer inside stimulus zone during active trial
                if (!cursorInsideStimulus)
                {
                    return false;
                }

                if (_state == EngineState.WaitingRed)
                {
                    if (!_targetHeld)
                    {
                        _targetHeld = true;
                        TriggerFalseStartLocked(ev.QpcTimestamp, "抢跑！尚未变绿就按下了目标键");
                        return true;
                    }
                    return false;
                }

                if (_state == EngineState.PresentingGreen)
                {
                    if (!_targetHeld)
                    {
                        _targetHeld = true;
                        if (!_hasBufferedPresentInput)
                        {
                            _hasBufferedPresentInput = true;
                            _bufferedPresentInputQpc = ev.QpcTimestamp;
                        }
                    }
                    return false;
                }

                if (_state == EngineState.StimulusGreen)
                {
                    if (!_targetHeld)
                    {
                        _targetHeld = true;
                        return ProcessGreenReactionLocked(ev.QpcTimestamp);
                    }
                    return false;
                }
            }
            else // TestMode.MouseUp
            {
                if (ev.MouseButton != _mouseTarget)
                {
                    return false;
                }

                if (_state == EngineState.Idle || _state == EngineState.Result ||
                    _state == EngineState.FalseStart || _state == EngineState.SessionComplete)
                {
                    if (ev.IsDown)
                    {
                        bool wasHeld = _targetHeld;
                        _targetHeld = true;
                        if (!wasHeld && cursorInsideStimulus && ev.QpcTimestamp >= _cooldownUntilQpc)
                        {
                            if (IsCurrentViewCompletedLocked())
                            {
                                AdvanceCurrentViewBoundaryLocked();
                                RecomputeActiveViewCacheLocked();
                            }
                            StartWaitingRedLocked(ev.QpcTimestamp);
                            wakeWorker = true;
                            return true;
                        }
                        return false;
                    }
                    _targetHeld = false;
                    return false;
                }

                if (_state == EngineState.ResolvingPresent)
                {
                    _targetHeld = ev.IsDown;
                    return false;
                }

                if (_state == EngineState.WaitingRed)
                {
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                        TriggerFalseStartLocked(ev.QpcTimestamp, "抢跑！尚未变绿就松开了鼠标按键");
                        return true;
                    }
                    return false;
                }

                if (_state == EngineState.PresentingGreen)
                {
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                        if (!_hasBufferedPresentInput)
                        {
                            _hasBufferedPresentInput = true;
                            _bufferedPresentInputQpc = ev.QpcTimestamp;
                        }
                    }
                    else
                    {
                        _targetHeld = true;
                    }
                    return false;
                }

                if (_state == EngineState.StimulusGreen)
                {
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                        return ProcessGreenReactionLocked(ev.QpcTimestamp);
                    }
                    return false;
                }
            }

            return false;
        }

        private bool HandleOptionalMouseStartForKeyboardModeLocked(RawInputEvent ev, bool cursorInsideStimulus, out bool wakeWorker)
        {
            wakeWorker = false;
            if (_mode != TestMode.KeyDown)
            {
                return false;
            }

            if ((_state == EngineState.Idle || _state == EngineState.Result ||
                 _state == EngineState.FalseStart || _state == EngineState.SessionComplete) &&
                !_pendingStartRelease && !_targetHeld &&
                ev.IsDown && ev.MouseButton == MouseButtonTarget.Left &&
                cursorInsideStimulus && ev.QpcTimestamp >= _cooldownUntilQpc)
            {
                if (IsCurrentViewCompletedLocked())
                {
                    AdvanceCurrentViewBoundaryLocked();
                    RecomputeActiveViewCacheLocked();
                }
                StartWaitingRedLocked(ev.QpcTimestamp);
                wakeWorker = true;
                return true;
            }

            return false;
        }

        private bool HandleKeyboardInputLocked(RawInputEvent ev, out bool wakeWorker)
        {
            wakeWorker = false;
            if (!_keyTarget.Matches(ev.VKey, ev.MakeCode, ev.IsE0))
            {
                return false;
            }

            if (_mode == TestMode.KeyDown)
            {
                if (_state == EngineState.Idle || _state == EngineState.Result ||
                    _state == EngineState.FalseStart || _state == EngineState.SessionComplete)
                {
                    if (_pendingStartRelease)
                    {
                        if (!ev.IsDown)
                        {
                            _pendingStartRelease = false;
                            _targetHeld = false;
                            if (IsCurrentViewCompletedLocked())
                            {
                                AdvanceCurrentViewBoundaryLocked();
                                RecomputeActiveViewCacheLocked();
                            }
                            StartWaitingRedLocked(ev.QpcTimestamp);
                            wakeWorker = true;
                            return true;
                        }
                        return false;
                    }

                    if (ev.IsDown)
                    {
                        bool wasHeld = _targetHeld;
                        _targetHeld = true;
                        if (!wasHeld && ev.QpcTimestamp >= _cooldownUntilQpc)
                        {
                            _pendingStartRelease = true;
                            _statusDetail = string.Format("请松开 [{0}] 进入红色等待区...", _keyTarget.DisplayName);
                            return true;
                        }
                        return false;
                    }
                    _targetHeld = false;
                    return false;
                }

                // Always keep _targetHeld synchronized during ResolvingPresent so key release is never lost
                if (_state == EngineState.ResolvingPresent)
                {
                    _targetHeld = ev.IsDown;
                    return false;
                }

                if (_state == EngineState.WaitingRed)
                {
                    if (ev.IsDown && !_targetHeld)
                    {
                        _targetHeld = true;
                        TriggerFalseStartLocked(ev.QpcTimestamp, string.Format("抢跑！尚未变绿就按下了 [{0}]", _keyTarget.DisplayName));
                        return true;
                    }
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                    }
                    return false;
                }

                if (_state == EngineState.PresentingGreen)
                {
                    if (ev.IsDown && !_targetHeld)
                    {
                        _targetHeld = true;
                        if (!_hasBufferedPresentInput)
                        {
                            _hasBufferedPresentInput = true;
                            _bufferedPresentInputQpc = ev.QpcTimestamp;
                        }
                    }
                    else if (!ev.IsDown)
                    {
                        _targetHeld = false;
                    }
                    return false;
                }

                if (_state == EngineState.StimulusGreen)
                {
                    if (ev.IsDown && !_targetHeld)
                    {
                        _targetHeld = true;
                        return ProcessGreenReactionLocked(ev.QpcTimestamp);
                    }
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                    }
                    return false;
                }
            }
            else // TestMode.KeyUp
            {
                if (_state == EngineState.Idle || _state == EngineState.Result ||
                    _state == EngineState.FalseStart || _state == EngineState.SessionComplete)
                {
                    if (ev.IsDown)
                    {
                        bool wasHeld = _targetHeld;
                        _targetHeld = true;
                        if (!wasHeld && ev.QpcTimestamp >= _cooldownUntilQpc)
                        {
                            if (IsCurrentViewCompletedLocked())
                            {
                                AdvanceCurrentViewBoundaryLocked();
                                RecomputeActiveViewCacheLocked();
                            }
                            StartWaitingRedLocked(ev.QpcTimestamp);
                            wakeWorker = true;
                            return true;
                        }
                        return false;
                    }
                    _targetHeld = false;
                    return false;
                }

                if (_state == EngineState.ResolvingPresent)
                {
                    _targetHeld = ev.IsDown;
                    return false;
                }

                if (_state == EngineState.WaitingRed)
                {
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                        TriggerFalseStartLocked(ev.QpcTimestamp, string.Format("抢跑！尚未变绿就松开了 [{0}]", _keyTarget.DisplayName));
                        return true;
                    }
                    return false;
                }

                if (_state == EngineState.PresentingGreen)
                {
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                        if (!_hasBufferedPresentInput)
                        {
                            _hasBufferedPresentInput = true;
                            _bufferedPresentInputQpc = ev.QpcTimestamp;
                        }
                    }
                    else
                    {
                        _targetHeld = true;
                    }
                    return false;
                }

                if (_state == EngineState.StimulusGreen)
                {
                    if (!ev.IsDown)
                    {
                        _targetHeld = false;
                        return ProcessGreenReactionLocked(ev.QpcTimestamp);
                    }
                    return false;
                }
            }

            return false;
        }

        private bool IsCurrentViewCompletedLocked()
        {
            return _targetRounds > 0 && _activeViewValidCount >= _targetRounds;
        }

        private void AdvanceCurrentViewBoundaryLocked()
        {
            string vKey = GetCurrentViewKeyLocked();
            _viewStartGlobalIndex[vKey] = _nextGlobalIndex;
            _falseStartsByView[vKey] = 0;
        }

        private void StartWaitingRedLocked(long nowQpc)
        {
            _trialToken++;
            _volatileToken = _trialToken;
            _activeTrialBaseline = _baseline; // Freeze real-time evaluation baseline for this trial
            _state = EngineState.WaitingRed;
            _volatileState = _state;
            _tDrawSubmitQpc = 0;
            _tPresentReturnQpc = 0;
            _tPresentQpc = 0;
            _greenPresentId = 0;
            _greenPresentRefreshCount = 0;
            _greenSyncRefreshCount = 0;
            _presentSource = PresentTimeSource.Pending;
            _frameDropped = false;
            _pendingReactionInputQpc = 0;
            _hasBufferedPresentInput = false;
            _bufferedPresentInputQpc = 0;
            _statusDetail = string.Empty;

            double delayMs = SampleNonAgingDelayMs();
            long delayTicks = (long)Math.Round(delayMs * _qpcFreq / 1000.0);
            _scheduledTargetQpc = nowQpc + delayTicks;
        }

        private double SampleNonAgingDelayMs()
        {
            double u = _rng.NextDouble();
            double maxOffset = MaxDelayMs - MinDelayMs;
            double maxCdf = 1.0 - Math.Exp(-maxOffset / ExpLambdaMs);
            double offset = -ExpLambdaMs * Math.Log(1.0 - u * maxCdf);
            return MinDelayMs + offset;
        }

        private void TriggerFalseStartLocked(long qpcTimestamp, string message)
        {
            _trialToken++;
            _volatileToken = _trialToken;
            // Attribute false start to the trial's frozen baseline, not a hot-switched UI view
            string trialViewKey = GetViewKey(_mode, GetCurrentTargetIdLocked(), _activeTrialBaseline);
            int currentFs;
            _falseStartsByView.TryGetValue(trialViewKey, out currentFs);
            _falseStartsByView[trialViewKey] = currentFs + 1;

            if (_baseline == _activeTrialBaseline)
            {
                _activeViewFalseStarts = currentFs + 1;
            }

            _state = EngineState.FalseStart;
            _volatileState = _state;
            _statusDetail = message;
            _cooldownUntilQpc = qpcTimestamp + MsToTicks(PostTrialCooldownMs);
        }

        private bool ProcessGreenReactionLocked(long inputQpc)
        {
            // Strict ordering check: input earlier than green draw submission is ALWAYS a false start, never 0 ms
            if (inputQpc < _tDrawSubmitQpc)
            {
                TriggerFalseStartLocked(inputQpc, "抢跑！输入时间戳早于画面变绿");
                return true;
            }

            if (_presentSource == PresentTimeSource.Pending)
            {
                _pendingReactionInputQpc = inputQpc;
                _state = EngineState.ResolvingPresent;
                _volatileState = _state;
                return false;
            }

            FinalizeReactionLocked(inputQpc);
            return true;
        }

        private void FinalizeReactionLocked(long inputQpc)
        {
            if (inputQpc < _tDrawSubmitQpc)
            {
                TriggerFalseStartLocked(inputQpc, "抢跑！输入时间戳早于画面变绿");
                return;
            }

            bool isRealTimePresentFalseStart =
                _activeTrialBaseline == TimingBaseline.HardwarePresent &&
                _presentSource != PresentTimeSource.Unavailable &&
                _tPresentQpc > 0 &&
                inputQpc < _tPresentQpc;

            string targetId = GetCurrentTargetIdLocked();
            TrialRecord record = new TrialRecord
            {
                GlobalIndex = ++_nextGlobalIndex,
                Mode = _mode,
                TargetId = targetId,
                TargetLabel = GetCurrentTargetLabelLocked(),
                DrawSubmitQpc = _tDrawSubmitQpc,
                PresentReturnQpc = _tPresentReturnQpc,
                PresentQpc = _presentSource == PresentTimeSource.Unavailable ? 0 : _tPresentQpc,
                InputQpc = inputQpc,
                PresentRefreshCount = _greenPresentRefreshCount,
                SyncRefreshCount = _greenSyncRefreshCount,
                PresentSource = _presentSource,
                PresentId = _greenPresentId,
                FrameDropped = _frameDropped,
                ActiveBaselineAtTrial = _activeTrialBaseline,
                RealTimeFalseStart = isRealTimePresentFalseStart,
                Timestamp = DateTime.Now
            };

            // Always append to full history so switching baselines (e.g. RawDraw) retains valid records & CSV export is complete
            _allTrials.Add(record);
            _cooldownUntilQpc = inputQpc + MsToTicks(PostTrialCooldownMs);

            if (isRealTimePresentFalseStart)
            {
                string trialHwViewKey = GetViewKey(_mode, targetId, TimingBaseline.HardwarePresent);
                int fsCount;
                _falseStartsByView.TryGetValue(trialHwViewKey, out fsCount);
                _falseStartsByView[trialHwViewKey] = fsCount + 1;

                if (_baseline == TimingBaseline.HardwarePresent)
                {
                    _activeViewFalseStarts = fsCount + 1;
                    _activeViewLastTrial = record;
                }
                else
                {
                    RecomputeActiveViewCacheLocked();
                }

                _trialToken++;
                _volatileToken = _trialToken;
                _state = EngineState.FalseStart;
                _volatileState = _state;
                _statusDetail = "抢跑！输入时间戳早于实际呈帧时刻（已留档供绘制基准复算）";
                return;
            }

            // Update active view incremental cache if the currently viewed baseline matches evaluation validity
            double? evalMs;
            TrialValidity evalVal;
            record.Evaluate(_baseline, _qpcFreq, out evalMs, out evalVal);
            _activeViewLastTrial = record;
            if (evalVal == TrialValidity.Valid)
            {
                _activeViewValidCount++;
            }

            if (_targetRounds > 0 && _activeViewValidCount >= _targetRounds)
            {
                _state = EngineState.SessionComplete;
                _volatileState = _state;
                _statusDetail = string.Format("当前分组已完成 {0} 轮有效测试", _targetRounds);
            }
            else
            {
                _state = EngineState.Result;
                _volatileState = _state;
                _statusDetail = string.Empty;
            }
        }

        private void CancelActiveTrialLocked(EngineState nextState, string detail)
        {
            CancelActiveTrialLocked(nextState, detail, false);
        }

        private void CancelActiveTrialLocked(EngineState nextState, string detail, bool preservePhysicalHold)
        {
            _trialToken++;
            _volatileToken = _trialToken;
            _pendingStartRelease = false;
            _pendingStartMouseButton = null;
            if (!preservePhysicalHold)
            {
                _targetHeld = false;
            }
            _pendingReactionInputQpc = 0;
            _hasBufferedPresentInput = false;
            _bufferedPresentInputQpc = 0;
            _state = nextState;
            _volatileState = nextState;
            _statusDetail = detail ?? string.Empty;
        }

        private void RecomputeActiveViewCacheLocked()
        {
            string targetId = GetCurrentTargetIdLocked();
            string vKey = GetViewKey(_mode, targetId, _baseline);
            int startIdx;
            _viewStartGlobalIndex.TryGetValue(vKey, out startIdx);

            int fs;
            _falseStartsByView.TryGetValue(vKey, out fs);
            _activeViewFalseStarts = fs;

            int valid = 0;
            TrialRecord last = null;
            for (int i = 0; i < _allTrials.Count; i++)
            {
                TrialRecord tr = _allTrials[i];
                if (tr.GlobalIndex > startIdx && tr.Mode == _mode && tr.TargetId == targetId)
                {
                    last = tr;
                    double? ms;
                    TrialValidity v;
                    tr.Evaluate(_baseline, _qpcFreq, out ms, out v);
                    if (v == TrialValidity.Valid)
                    {
                        valid++;
                    }
                }
            }
            _activeViewValidCount = valid;
            _activeViewLastTrial = last;
        }

        private string GetCurrentTargetIdLocked()
        {
            if (_mode == TestMode.MouseDown || _mode == TestMode.MouseUp)
            {
                return "M:" + _mouseTarget.ToString();
            }
            return _keyTarget.TargetId;
        }

        private string GetCurrentTargetLabelLocked()
        {
            if (_mode == TestMode.MouseDown || _mode == TestMode.MouseUp)
            {
                return RawInputParser.GetMouseButtonDisplayName(_mouseTarget);
            }
            return _keyTarget.DisplayName;
        }

        private string GetCurrentViewKeyLocked()
        {
            return GetViewKey(_mode, GetCurrentTargetIdLocked(), _baseline);
        }

        public static string GetViewKey(TestMode mode, string targetId, TimingBaseline baseline)
        {
            return string.Format("{0}|{1}|{2}", (int)mode, targetId ?? string.Empty, (int)baseline);
        }

        private long MsToTicks(int ms)
        {
            return (long)Math.Round(ms * (double)_qpcFreq / 1000.0);
        }

        private void WorkerLoop()
        {
            while (!_disposing)
            {
                _wakeWorker.WaitOne(200);
                if (_disposing)
                {
                    break;
                }

                int myToken;
                long targetQpc;
                long frameTicks;

                lock (_stateLock)
                {
                    if (_state != EngineState.WaitingRed)
                    {
                        continue;
                    }
                    myToken = _trialToken;
                    targetQpc = _scheduledTargetQpc;
                    frameTicks = _detectedRefreshTicks > 0 ? _detectedRefreshTicks : (_qpcFreq / 60);
                }

                // Step 0: Ensure DXGI stage control is visible BEFORE presenting RED (outside _stateLock)
                if (_ensureStageVisible != null)
                {
                    bool visibleOk = _ensureStageVisible();
                    if (!visibleOk)
                    {
                        lock (_stateLock)
                        {
                            if (_trialToken == myToken && _state == EngineState.WaitingRed)
                            {
                                CancelActiveTrialLocked(EngineState.Idle, "测试舞台未就绪，已取消本轮");
                            }
                        }
                        NotifyStateChanged();
                        continue;
                    }
                }

                // Render RED stimulus outside _stateLock
                if (_presentRed != null)
                {
                    StimulusPresentResult redRes = _presentRed(myToken);
                    bool needRecoverRepaint = false;
                    lock (_stateLock)
                    {
                        if (_disposing || _trialToken != myToken || _state != EngineState.WaitingRed)
                        {
                            if (redRes.Success && !_disposing)
                            {
                                needRecoverRepaint = true;
                            }
                            goto CheckRecoverAfterRed;
                        }
                        if (!redRes.Success)
                        {
                            CancelActiveTrialLocked(EngineState.Idle, "红色画面绘制失败，已取消本轮: " + (redRes.ErrorMessage ?? "未知错误"));
                            goto NotifyCancel;
                        }
                        long minRedEndQpc = redRes.PresentReturnQpc + MsToTicks(MinDelayMs);
                        if (targetQpc < minRedEndQpc)
                        {
                            targetQpc = minRedEndQpc;
                            _scheduledTargetQpc = targetQpc;
                        }
                    }
                    goto AfterRedSuccess;

                CheckRecoverAfterRed:
                    if (needRecoverRepaint)
                    {
                        NotifyStateChanged();
                    }
                    continue;

                AfterRedSuccess:
                    ;
                }

                // Step 1: Sleep coarsely until ~1.6 frames before targetQpc
                long coarseLeadTicks = (long)(frameTicks * 1.6);
                while (!_disposing)
                {
                    long nowQpc;
                    NativeMethods.QueryPerformanceCounter(out nowQpc);
                    long remainingTicks = targetQpc - nowQpc;
                    if (remainingTicks <= coarseLeadTicks)
                    {
                        break;
                    }

                    lock (_stateLock)
                    {
                        if (_trialToken != myToken || _state != EngineState.WaitingRed)
                        {
                            goto TrialCancelled;
                        }
                    }

                    double remainingMs = (remainingTicks - coarseLeadTicks) * 1000.0 / _qpcFreq;
                    if (remainingMs >= 2.0)
                    {
                        int sleepMs = (int)Math.Min(15.0, remainingMs - 1.0);
                        if (sleepMs < 1)
                        {
                            sleepMs = 1;
                        }
                        Thread.Sleep(sleepMs);
                    }
                    else
                    {
                        Thread.Sleep(0);
                    }
                }

                // Step 2: Align to DWM VBlank boundary right before targetQpc
                long halfFrameTicks = frameTicks / 2;
                while (!_disposing)
                {
                    lock (_stateLock)
                    {
                        if (_trialToken != myToken || _state != EngineState.WaitingRed)
                        {
                            goto TrialCancelled;
                        }
                    }

                    long nowQpc;
                    NativeMethods.QueryPerformanceCounter(out nowQpc);
                    if (nowQpc >= targetQpc - halfFrameTicks)
                    {
                        break;
                    }

                    if (NativeMethods.DwmFlush() != 0)
                    {
                        Thread.Sleep(1);
                    }
                }

                // Step 3: Transition to PresentingGreen and call _presentGreen OUTSIDE _stateLock
                lock (_stateLock)
                {
                    if (_disposing || _trialToken != myToken || _state != EngineState.WaitingRed)
                    {
                        goto TrialCancelled;
                    }
                    _state = EngineState.PresentingGreen;
                    _volatileState = _state;
                    _hasBufferedPresentInput = false;
                    _bufferedPresentInputQpc = 0;
                }

                StimulusPresentResult greenRes = _presentGreen(myToken);

                bool immediateFalseStartOrResolved = false;
                bool needRecoverGreenRepaint = false;
                lock (_stateLock)
                {
                    if (_disposing || _trialToken != myToken || _state != EngineState.PresentingGreen)
                    {
                        if (greenRes.Success && !_disposing)
                        {
                            needRecoverGreenRepaint = true;
                        }
                        goto CheckRecoverAfterGreen;
                    }
                    if (!greenRes.Success)
                    {
                        CancelActiveTrialLocked(EngineState.Idle, "绿色刺激呈现失败，已取消本轮: " + (greenRes.ErrorMessage ?? "未知错误"));
                        goto NotifyCancel;
                    }

                    _tDrawSubmitQpc = greenRes.DrawSubmitQpc;
                    _tPresentReturnQpc = greenRes.PresentReturnQpc;
                    _greenPresentId = greenRes.PresentId;
                    _tPresentQpc = 0;
                    _greenPresentRefreshCount = 0;
                    _greenSyncRefreshCount = 0;
                    _presentSource = PresentTimeSource.Pending;
                    _frameDropped = false;
                    _state = EngineState.StimulusGreen;
                    _volatileState = _state;

                    if (_hasBufferedPresentInput)
                    {
                        long bufferedQpc = _bufferedPresentInputQpc;
                        _hasBufferedPresentInput = false;
                        if (bufferedQpc < _tDrawSubmitQpc)
                        {
                            TriggerFalseStartLocked(bufferedQpc, "抢跑！输入时间戳早于画面变绿");
                            immediateFalseStartOrResolved = true;
                        }
                        else
                        {
                            _pendingReactionInputQpc = bufferedQpc;
                            _state = EngineState.ResolvingPresent;
                            _volatileState = _state;
                        }
                    }
                }
                goto AfterGreenLock;

            CheckRecoverAfterGreen:
                if (needRecoverGreenRepaint)
                {
                    NotifyStateChanged();
                }
                goto TrialCancelled;

            AfterGreenLock:
                if (immediateFalseStartOrResolved)
                {
                    NotifyStateChanged();
                    goto TrialCancelled;
                }

                // Step 4: Resolve hardware present timestamp OUTSIDE _stateLock
                PresentResolution resolution = _waitPresentResolution(greenRes, 5);

                bool needNotifyState = false;
                lock (_stateLock)
                {
                    if (!_disposing && _trialToken == myToken)
                    {
                        _presentSource = resolution.Source;
                        _tPresentQpc = (resolution.Source == PresentTimeSource.Unavailable) ? 0 : resolution.PresentQpc;
                        _greenPresentRefreshCount = resolution.PresentRefreshCount;
                        _greenSyncRefreshCount = resolution.SyncRefreshCount;
                        _frameDropped = resolution.FrameDropped;

                        if (_state == EngineState.ResolvingPresent)
                        {
                            FinalizeReactionLocked(_pendingReactionInputQpc);
                            needNotifyState = true;
                        }
                    }
                }

                if (needNotifyState)
                {
                    NotifyStateChanged();
                }

                goto TrialCancelled;

            NotifyCancel:
                NotifyStateChanged();

            TrialCancelled:
                continue;
            }
        }

        private void NotifyStateChanged()
        {
            if (_onStateChangedAsync != null)
            {
                _onStateChangedAsync();
            }
        }

        // Single-lock UI snapshot: zero _allTrials scan during active states; ComputeStats runs OUTSIDE lock
        public void GetUiSnapshot(out VisualSnapshot visual, out DashboardSnapshot dashboard)
        {
            List<TrialRecord> copiedViewTrials = null;
            TestMode mode;
            string targetLabel;
            TimingBaseline baseline;
            int falseStarts;
            bool isQuiescent;

            lock (_stateLock)
            {
                isQuiescent = _state == EngineState.Idle ||
                              _state == EngineState.Result ||
                              _state == EngineState.FalseStart ||
                              _state == EngineState.SessionComplete;

                visual = new VisualSnapshot
                {
                    State = _state,
                    Mode = _mode,
                    MouseTarget = _mouseTarget,
                    KeyTarget = _keyTarget,
                    Baseline = _baseline,
                    TargetRounds = _targetRounds,
                    CompletedValidRounds = _activeViewValidCount,
                    PendingStartRelease = _pendingStartRelease,
                    LastTrial = _activeViewLastTrial,
                    StatusDetail = _statusDetail,
                    IsUsingDxgi = _isUsingDxgi,
                    QpcFrequency = _qpcFreq
                };

                mode = _mode;
                targetLabel = GetCurrentTargetLabelLocked();
                baseline = _baseline;
                falseStarts = _activeViewFalseStarts;

                if (isQuiescent)
                {
                    string targetId = GetCurrentTargetIdLocked();
                    string vKey = GetViewKey(_mode, targetId, _baseline);
                    int startIdx;
                    _viewStartGlobalIndex.TryGetValue(vKey, out startIdx);

                    copiedViewTrials = new List<TrialRecord>();
                    for (int i = 0; i < _allTrials.Count; i++)
                    {
                        TrialRecord tr = _allTrials[i];
                        if (tr.GlobalIndex > startIdx && tr.Mode == _mode && tr.TargetId == targetId)
                        {
                            copiedViewTrials.Add(tr);
                        }
                    }
                }
            }

            if (!isQuiescent || copiedViewTrials == null)
            {
                dashboard = null;
                return;
            }

            dashboard = new DashboardSnapshot
            {
                Mode = mode,
                TargetLabel = targetLabel,
                Baseline = baseline,
                IsUsingDxgi = _isUsingDxgi,
                QpcFrequency = _qpcFreq,
                Stats = ComputeStats(copiedViewTrials, falseStarts, baseline, _qpcFreq),
                ViewTrials = copiedViewTrials
            };
        }

        public List<TrialRecord> GetAllTrialsCopy()
        {
            lock (_stateLock)
            {
                return new List<TrialRecord>(_allTrials);
            }
        }

        public static SessionStats ComputeStats(
            IList<TrialRecord> trials,
            int falseStarts,
            TimingBaseline baseline,
            long qpcFreq)
        {
            SessionStats stats = new SessionStats();
            stats.FalseStarts = falseStarts;

            if (trials == null || trials.Count == 0)
            {
                return stats;
            }

            stats.TotalRecordedCount = trials.Count;
            List<double> validValues = new List<double>(trials.Count);
            double sum = 0.0;
            double min = double.MaxValue;
            double max = double.MinValue;

            for (int i = 0; i < trials.Count; i++)
            {
                double? ms;
                TrialValidity validity;
                trials[i].Evaluate(baseline, qpcFreq, out ms, out validity);
                if (validity == TrialValidity.Valid && ms.HasValue)
                {
                    double v = ms.Value;
                    validValues.Add(v);
                    sum += v;
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
            }

            int n = validValues.Count;
            stats.ValidCount = n;
            if (n == 0)
            {
                return stats;
            }

            validValues.Sort();

            stats.MinMs = min;
            stats.MaxMs = max;
            stats.MeanMs = sum / n;
            stats.MedianMs = (n % 2 == 1)
                ? validValues[n / 2]
                : (validValues[n / 2 - 1] + validValues[n / 2]) * 0.5;

            if (n >= 4)
            {
                double trimmedSum = 0.0;
                for (int i = 1; i < n - 1; i++)
                {
                    trimmedSum += validValues[i];
                }
                stats.TrimmedMeanMs = trimmedSum / (n - 2);
            }
            else
            {
                stats.TrimmedMeanMs = stats.MeanMs;
            }

            if (n >= 2)
            {
                double sq = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double diff = validValues[i] - stats.MeanMs;
                    sq += diff * diff;
                }
                stats.StdDevMs = Math.Sqrt(sq / (n - 1));
            }
            else
            {
                stats.StdDevMs = 0.0;
            }

            return stats;
        }

        public void ExportCsv(string filePath)
        {
            List<TrialRecord> copy = GetAllTrialsCopy();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("全局序号,模式,触发目标,绘制起算_ms,呈帧起算_ms,呈帧状态,绘制到呈帧_ms,呈帧来源,DXGI_PresentId,PresentRefresh,SyncRefresh,掉帧风险,实时判抢跑,DrawSubmitQpc,PresentReturnQpc,PresentQpc,InputQpc,时间戳");

            for (int i = 0; i < copy.Count; i++)
            {
                TrialRecord r = copy[i];
                double? drawMs;
                TrialValidity drawVal;
                r.Evaluate(TimingBaseline.RawDraw, _qpcFreq, out drawMs, out drawVal);

                double? presMs;
                TrialValidity presVal;
                r.Evaluate(TimingBaseline.HardwarePresent, _qpcFreq, out presMs, out presVal);

                double? d2p = r.GetDrawToPresentMs(_qpcFreq);

                string drawStr = drawMs.HasValue ? drawMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "不可用";
                string presStr = presMs.HasValue ? presMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "不可用";
                string d2pStr = d2p.HasValue ? d2p.Value.ToString("F3", CultureInfo.InvariantCulture) : "不可用";

                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14},{15},{16},{17}\r\n",
                    r.GlobalIndex,
                    GetModeShortName(r.Mode),
                    EscapeCsv(r.TargetLabel),
                    drawStr,
                    presStr,
                    FormatValidity(presVal),
                    d2pStr,
                    FormatSource(r.PresentSource),
                    r.PresentId,
                    r.PresentRefreshCount,
                    r.SyncRefreshCount,
                    r.FrameDropped ? "是" : "否",
                    r.RealTimeFalseStart ? "是" : "否",
                    r.DrawSubmitQpc,
                    r.PresentReturnQpc,
                    r.PresentQpc,
                    r.InputQpc,
                    r.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            }

            File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(true));
        }

        public static string FormatValidity(TrialValidity v)
        {
            switch (v)
            {
                case TrialValidity.Valid: return "有效";
                case TrialValidity.EarlyBeforeOrigin: return "呈帧前无效";
                case TrialValidity.PresentUnavailable: return "不可用";
                default: return "未知";
            }
        }

        public static string FormatSource(PresentTimeSource s)
        {
            switch (s)
            {
                case PresentTimeSource.DxgiSyncQpc: return "DXGI_SyncQPCTime";
                case PresentTimeSource.DwmVBlankEstimate: return "DWM_qpcVBlank估计";
                case PresentTimeSource.Unavailable: return "不可用";
                case PresentTimeSource.Pending: return "等待中";
                default: return "未知";
            }
        }

        public static string GetModeShortName(TestMode mode)
        {
            switch (mode)
            {
                case TestMode.MouseDown: return "鼠标按下";
                case TestMode.MouseUp: return "鼠标抬起";
                case TestMode.KeyDown: return "按键按下";
                case TestMode.KeyUp: return "按键抬起";
                default: return "鼠标按下";
            }
        }

        private static string EscapeCsv(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }
            if (s.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }

        internal void SimulatePresentingGreenForTest()
        {
            lock (_stateLock)
            {
                _trialToken++;
                _volatileToken = _trialToken;
                _activeTrialBaseline = _baseline;
                _hasBufferedPresentInput = false;
                _bufferedPresentInputQpc = 0;
                _targetHeld = (_mode == TestMode.MouseUp || _mode == TestMode.KeyUp);
                _state = EngineState.PresentingGreen;
                _volatileState = _state;
            }
        }

        internal bool CommitSimulatedPresentingGreenForTest(long drawSubmitQpc, uint presentId)
        {
            lock (_stateLock)
            {
                if (_state != EngineState.PresentingGreen)
                {
                    return false;
                }
                _tDrawSubmitQpc = drawSubmitQpc;
                _tPresentReturnQpc = drawSubmitQpc;
                _greenPresentId = presentId;
                _presentSource = PresentTimeSource.Pending;
                _state = EngineState.StimulusGreen;
                _volatileState = _state;
                if (_hasBufferedPresentInput)
                {
                    long bufferedQpc = _bufferedPresentInputQpc;
                    _hasBufferedPresentInput = false;
                    if (bufferedQpc < _tDrawSubmitQpc)
                    {
                        TriggerFalseStartLocked(bufferedQpc, "抢跑！输入时间戳早于画面变绿");
                    }
                    else
                    {
                        _pendingReactionInputQpc = bufferedQpc;
                        _state = EngineState.ResolvingPresent;
                        _volatileState = _state;
                    }
                }
                return true;
            }
        }

        internal void SimulateWaitingRedAndDrawGreenForTest(long drawSubmitQpc, uint presentId)
        {
            lock (_stateLock)
            {
                _trialToken++;
                _volatileToken = _trialToken;
                _activeTrialBaseline = _baseline;
                _tDrawSubmitQpc = drawSubmitQpc;
                _tPresentReturnQpc = drawSubmitQpc;
                _greenPresentId = presentId;
                _tPresentQpc = 0;
                _greenPresentRefreshCount = 0;
                _greenSyncRefreshCount = 0;
                _presentSource = PresentTimeSource.Pending;
                _frameDropped = false;
                _pendingReactionInputQpc = 0;
                _hasBufferedPresentInput = false;
                _bufferedPresentInputQpc = 0;
                _targetHeld = (_mode == TestMode.MouseUp || _mode == TestMode.KeyUp);
                _state = EngineState.StimulusGreen;
                _volatileState = _state;
            }
        }

        internal void SimulateResolvePresentForTest(PresentResolution res)
        {
            lock (_stateLock)
            {
                _presentSource = res.Source;
                _tPresentQpc = res.Source == PresentTimeSource.Unavailable ? 0 : res.PresentQpc;
                _greenPresentRefreshCount = res.PresentRefreshCount;
                _greenSyncRefreshCount = res.SyncRefreshCount;
                _frameDropped = res.FrameDropped;
                if (_state == EngineState.ResolvingPresent)
                {
                    FinalizeReactionLocked(_pendingReactionInputQpc);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposedOnce, 1) != 0)
            {
                return;
            }
            _disposing = true;
            _wakeWorker.Set();
            if (_workerThread.IsAlive)
            {
                _workerThread.Join(500);
            }
            _wakeWorker.Dispose();
        }
    }
}
