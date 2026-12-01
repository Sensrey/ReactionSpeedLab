using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ReactionSpeedLab
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                bool writeLog = args.Length > 1 && string.Equals(args[1], "--log", StringComparison.OrdinalIgnoreCase);
                return RunSelfTest(writeLog);
            }

            try
            {
                if (!NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                {
                    NativeMethods.SetProcessDPIAware();
                }
            }
            catch
            {
                try { NativeMethods.SetProcessDPIAware(); } catch { }
            }

            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
            }
            catch
            {
            }

            long qpcFreq;
            if (!NativeMethods.QueryPerformanceFrequency(out qpcFreq) || qpcFreq <= 0)
            {
                MessageBox.Show("无法初始化高精度性能计数器 (QPC)。", "初始化失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            NativeMethods.timeBeginPeriod(1);
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(qpcFreq));
            }
            finally
            {
                NativeMethods.timeEndPeriod(1);
            }

            return 0;
        }

        private static int RunSelfTest(bool writeLog)
        {
            NativeMethods.AttachConsole(-1);

            bool ok = true;
            StringBuilder report = new StringBuilder();

            long qpcFreq;
            bool qpcOk = NativeMethods.QueryPerformanceFrequency(out qpcFreq) && qpcFreq > 0;
            report.AppendLine(string.Format("1. QPC Frequency: {0} Hz ({1})", qpcFreq, qpcOk ? "PASS" : "FAIL"));
            if (!qpcOk) ok = false;

            int headerSize = Marshal.SizeOf(typeof(NativeMethods.RAWINPUTHEADER));
            int mouseSize = Marshal.SizeOf(typeof(NativeMethods.RAWMOUSE));
            int kbdSize = Marshal.SizeOf(typeof(NativeMethods.RAWKEYBOARD));
            int rawInputSize = Marshal.SizeOf(typeof(NativeMethods.RAWINPUT));
            int timingSize = Marshal.SizeOf(typeof(NativeMethods.DWM_TIMING_INFO));
            int frameStatSize = Marshal.SizeOf(typeof(NativeMethods.DXGI_FRAME_STATISTICS));

            bool structSizesOk = headerSize == 24 && mouseSize == 24 && kbdSize == 16 &&
                                 rawInputSize == 48 && timingSize == 292 && frameStatSize == 32;
            report.AppendLine(string.Format(
                "2. Struct Sizes: HEADER={0}, MOUSE={1}, KBD={2}, RAWINPUT={3}, DWM_TIMING_INFO={4}, DXGI_FRAME_STATISTICS={5} ({6})",
                headerSize, mouseSize, kbdSize, rawInputSize, timingSize, frameStatSize, structSizesOk ? "PASS" : "FAIL"));
            if (!structSizesOk) ok = false;

            // 3. DXGI Flip-Model live swapchain + strict PresentRefreshCount == SyncRefreshCount + epoch check
            bool dxgiOk = false;
            string dxgiDetail = string.Empty;
            using (Form testForm = new Form())
            {
                testForm.FormBorderStyle = FormBorderStyle.None;
                testForm.ShowInTaskbar = false;
                testForm.StartPosition = FormStartPosition.Manual;
                testForm.Location = new System.Drawing.Point(40, 40);
                testForm.Size = new System.Drawing.Size(64, 64);
                testForm.Show();
                Application.DoEvents();

                string err;
                using (DxgiPresenter dxgi = DxgiPresenter.TryCreate(testForm.Handle, 64, 64, out err))
                {
                    if (dxgi == null)
                    {
                        dxgiDetail = "Init failed: " + err;
                    }
                    else
                    {
                        long sub1, ret1, sync1;
                        uint pid1, ep1, pr1, sr1;
                        bool dr1;
                        dxgi.PresentSolidColor(0.8f, 0.1f, 0.1f, out sub1, out ret1, out pid1, out ep1);
                        dxgi.WaitForFrameStatistics(pid1, ep1, 4, out sync1, out pr1, out sr1, out dr1);

                        long sub2, ret2, sync2;
                        uint pid2, ep2, pr2, sr2;
                        bool dr2;
                        bool p2Ok = dxgi.PresentSolidColor(0.0f, 0.8f, 0.3f, out sub2, out ret2, out pid2, out ep2);
                        bool stat2Ok = dxgi.WaitForFrameStatistics(pid2, ep2, 5, out sync2, out pr2, out sr2, out dr2);

                        // Verify stale epoch is rejected and RequestResize + EnsureReady recovers cleanly
                        long syncStale;
                        uint prStale, srStale;
                        bool drStale;
                        bool staleRejected = !dxgi.WaitForFrameStatistics(pid2, ep2 + 99, 1, out syncStale, out prStale, out srStale, out drStale);

                        dxgi.RequestResize(96, 96);
                        bool readyAfterResize = dxgi.EnsureReady(96, 96);

                        dxgiOk = p2Ok && pid2 > 0 && stat2Ok && sync2 > 0 && pr2 > 0 && pr2 == sr2 && sub2 <= ret2 && staleRejected && readyAfterResize;
                        double d2pMs = (sync2 - sub2) * 1000.0 / Math.Max(1L, qpcFreq);
                        dxgiDetail = string.Format("PresentId={0}, Epoch={1}, RefreshMatch={2}=={3}, SubmitToSync={4:F2}ms, StaleRejected={5}, ReadyAfterResize={6}",
                            pid2, ep2, pr2, sr2, d2pMs, staleRejected, readyAfterResize);
                    }
                }
                testForm.Close();
            }
            report.AppendLine(string.Format("3. DXGI Flip-Model Live Test: {0} ({1})", dxgiDetail, dxgiOk ? "PASS" : "FAIL"));
            if (!dxgiOk) ok = false;

            // 4. Dedicated RawInputThread + 10-flag mouse scratch capacity
            bool rawThreadOk = false;
            RawInputThread rawThread = new RawInputThread(delegate { });
            try
            {
                bool regBefore = rawThread.IsRegistered;
                rawThreadOk = rawThread.IsRunning && regBefore && rawThread.LastError == 0 && !rawThread.StartupTimedOut;
                rawThread.Dispose();
                bool regAfter = rawThread.IsRegistered;
                rawThreadOk = rawThreadOk && !rawThread.ShutdownTimedOut && !regAfter;
                report.AppendLine(string.Format("4a. RawInputThread Lifecycle: RegBeforeStop={0}, RegAfterStop={1}, Err={2}, StartTimeout={3}, StopTimeout={4} ({5})",
                    regBefore, regAfter, rawThread.LastError, rawThread.StartupTimedOut, rawThread.ShutdownTimedOut, rawThreadOk ? "PASS" : "FAIL"));
            }
            finally
            {
                rawThread.Dispose();
            }
            if (!rawThreadOk) ok = false;

            bool parser10Ok = false;
            using (RawInputParser parser = new RawInputParser())
            {
                int cnt = parser.ParseMouseFlagsIntoScratch(0x03FF, 12345L);
                parser10Ok = cnt == 10;
                report.AppendLine(string.Format("4b. RawInputParser 10-Flag Mouse Scratch: Count={0} ({1})",
                    cnt, parser10Ok ? "PASS" : "FAIL"));
            }
            if (!parser10Ok) ok = false;

            // 5. ReactionEngine boundary regressions (anchored ahead of live QPC so WorkerLoop never races deterministic state checks)
            long freq = 10000000L; // 10 MHz (1 ms = 10,000 ticks)
            long msTicks = 10000L;
            long realNowQpc;
            NativeMethods.QueryPerformanceCounter(out realNowQpc);
            long t0 = realNowQpc + Math.Max(60000L * msTicks, 60L * qpcFreq);

            using (ReactionEngine engine = new ReactionEngine(
                freq,
                true,
                delegate { return true; },
                delegate(int tok) { return new StimulusPresentResult { Success = true, DrawSubmitQpc = t0 + 1000 * msTicks, PresentReturnQpc = t0 + 1001 * msTicks, PresentId = 1, SwapChainEpoch = 1 }; },
                delegate(int tok) { return new StimulusPresentResult { Success = true, DrawSubmitQpc = t0 + 2000 * msTicks, PresentReturnQpc = t0 + 2001 * msTicks, PresentId = 2, SwapChainEpoch = 1 }; },
                delegate { return new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 2004 * msTicks, PresentRefreshCount = 10, SyncRefreshCount = 10 }; },
                null))
            {
                VisualSnapshot vis;
                DashboardSnapshot dash;

                // 5a: Early input (DrawSubmit - 1ms) under RawDraw -> FalseStart, 0 trials recorded
                engine.SetMode(TestMode.MouseDown);
                engine.SetMouseTarget(MouseButtonTarget.Left);
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 2000 * msTicks, 10);

                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Left, IsDown = true, QpcTimestamp = t0 + 1999 * msTicks }, true);
                engine.GetUiSnapshot(out vis, out dash);
                bool reg5a = engine.LiveState == EngineState.FalseStart && dash.Stats.ValidCount == 0 && dash.Stats.FalseStarts == 1 && engine.GetAllTrialsCopy().Count == 0;
                report.AppendLine(string.Format("5a. Early Input != 0ms: State={0}, Valid={1}, FS={2}, AllTrials={3} ({4})",
                    engine.LiveState, dash.Stats.ValidCount, dash.Stats.FalseStarts, engine.GetAllTrialsCopy().Count, reg5a ? "PASS" : "FAIL"));
                if (!reg5a) ok = false;

                // 5b: RawDraw accepts +1ms (when Present=+4ms), switching to HardwarePresent evaluates invalid (-3ms), resetting HardwarePresent preserves RawDraw & CSV!
                engine.ResetCurrentView();
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 2000 * msTicks, 11);
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Left, IsDown = true, QpcTimestamp = t0 + 2001 * msTicks }, true);
                bool resolving5b = engine.LiveState == EngineState.ResolvingPresent;
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 2004 * msTicks, PresentRefreshCount = 20, SyncRefreshCount = 20 });

                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.GetUiSnapshot(out vis, out dash);
                int hwValidBeforeReset = dash.Stats.ValidCount;
                engine.ResetCurrentView(); // Reset ONLY HardwarePresent view!

                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.GetUiSnapshot(out vis, out dash);
                bool reg5b = resolving5b && hwValidBeforeReset == 0 &&
                             dash.Stats.ValidCount == 1 && Math.Abs(dash.Stats.MedianMs - 1.0) < 1e-6 &&
                             engine.GetAllTrialsCopy().Count == 1;
                report.AppendLine(string.Format("5b. View-Scoped Reset Preserves RawDraw & CSV: Resolving={0}, HwValid={1}, RawValidAfterHwReset={2}, AllTrials={3} ({4})",
                    resolving5b, hwValidBeforeReset, dash.Stats.ValidCount, engine.GetAllTrialsCopy().Count, reg5b ? "PASS" : "FAIL"));
                if (!reg5b) ok = false;

                // 5c: HardwarePresent real-time FalseStart (+1ms after draw, -3ms before present) retains TrialRecord so RawDraw sees 1.00ms!
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.ResetCurrentView();
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.ResetCurrentView();
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 3000 * msTicks, 12);
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Left, IsDown = true, QpcTimestamp = t0 + 3001 * msTicks }, true);
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 3004 * msTicks, PresentRefreshCount = 30, SyncRefreshCount = 30 });
                engine.GetUiSnapshot(out vis, out dash);
                bool hwRtFs = engine.LiveState == EngineState.FalseStart && dash.Stats.ValidCount == 0 && dash.Stats.FalseStarts == 1;

                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.GetUiSnapshot(out vis, out dash);
                bool rawStillValid = dash.Stats.ValidCount == 1 && dash.Stats.FalseStarts == 0 && Math.Abs(dash.Stats.MedianMs - 1.0) < 1e-6;
                bool reg5c = hwRtFs && rawStillValid;
                report.AppendLine(string.Format("5c. HardwarePresent RT FalseStart Keeps RawDraw Record: HwFS={0}, RawValid={1} ({2})",
                    hwRtFs, rawStillValid, reg5c ? "PASS" : "FAIL"));
                if (!reg5c) ok = false;

                // 5d: Baseline freeze during ResolvingPresent + KeyUp release during ResolvingPresent updates _targetHeld
                engine.SetMode(TestMode.KeyDown);
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.ResetCurrentView();
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.ResetCurrentView();
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 4000 * msTicks, 13);
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 4001 * msTicks }, false);
                engine.SetBaseline(TimingBaseline.HardwarePresent); // Switch baseline mid-ResolvingPresent
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = false, QpcTimestamp = t0 + 4002 * msTicks }, false); // Release during ResolvingPresent
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 4004 * msTicks, PresentRefreshCount = 40, SyncRefreshCount = 40 });
                bool stayedResult = engine.LiveState == EngineState.Result; // Frozen RawDraw must NOT convert to HardwarePresent FalseStart!
                // Now after cooldown (5000ms), first fresh Space keydown must immediately arm _pendingStartRelease!
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 5000 * msTicks }, false);
                engine.GetUiSnapshot(out vis, out dash);
                bool reg5d = stayedResult && vis.PendingStartRelease;
                report.AppendLine(string.Format("5d. Freeze Baseline & KeyUp During ResolvingPresent: StayedResult={0}, NextKeyArmed={1} ({2})",
                    stayedResult, vis.PendingStartRelease, reg5d ? "PASS" : "FAIL"));
                if (!reg5d) ok = false;

                // 5e: MouseDown ignores outside-stimulus click during StimulusGreen
                engine.AbortActiveTrial(string.Empty);
                engine.SetMode(TestMode.MouseDown);
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 6000 * msTicks, 14);
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Left, IsDown = true, QpcTimestamp = t0 + 6150 * msTicks }, false);
                bool ignoredOutside = engine.LiveState == EngineState.StimulusGreen;
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Left, IsDown = true, QpcTimestamp = t0 + 6186 * msTicks }, true);
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 6004 * msTicks, PresentRefreshCount = 50, SyncRefreshCount = 50 });
                engine.GetUiSnapshot(out vis, out dash);
                bool reg5e = ignoredOutside && engine.LiveState == EngineState.Result && dash.Stats.ValidCount == 1;
                report.AppendLine(string.Format("5e. MouseDown Outside-Stimulus Ignored: IgnoredOutside={0}, ValidAfterInside={1} ({2})",
                    ignoredOutside, dash.Stats.ValidCount, reg5e ? "PASS" : "FAIL"));
                if (!reg5e) ok = false;

                // 5f: Unavailable present never substituted
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 7000 * msTicks, 15);
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Left, IsDown = true, QpcTimestamp = t0 + 7180 * msTicks }, true);
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.Unavailable, PresentQpc = 0 });
                engine.GetUiSnapshot(out vis, out dash);
                TrialValidity unavailVal = TrialValidity.Valid;
                double? unavailMs = 999.0;
                if (dash.ViewTrials.Count > 0)
                {
                    dash.ViewTrials[dash.ViewTrials.Count - 1].Evaluate(TimingBaseline.HardwarePresent, freq, out unavailMs, out unavailVal);
                }
                bool reg5f = unavailVal == TrialValidity.PresentUnavailable && !unavailMs.HasValue && dash.Stats.ValidCount == 1;
                report.AppendLine(string.Format("5f. Unavailable Present Not Substituted: Eval={0}, HasValue={1}, ValidCount={2} ({3})",
                    unavailVal, unavailMs.HasValue, dash.Stats.ValidCount, reg5f ? "PASS" : "FAIL"));
                if (!reg5f) ok = false;

                // 5g: Empty-view real-time HardwarePresent FalseStart immediately populates vis.LastTrial
                engine.SetMode(TestMode.MouseDown);
                engine.SetMouseTarget(MouseButtonTarget.Right);
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.ResetCurrentView();
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 8000 * msTicks, 16);
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Right, IsDown = true, QpcTimestamp = t0 + 8001 * msTicks }, true);
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 8004 * msTicks, PresentRefreshCount = 60, SyncRefreshCount = 60 });
                engine.GetUiSnapshot(out vis, out dash);
                bool reg5g = engine.LiveState == EngineState.FalseStart && vis.LastTrial != null && dash.Stats.FalseStarts == 1;
                report.AppendLine(string.Format("5g. RT HardwarePresent FalseStart Updates LastTrial: LastTrialSet={0}, FS={1} ({2})",
                    vis.LastTrial != null, dash.Stats.FalseStarts, reg5g ? "PASS" : "FAIL"));
                if (!reg5g) ok = false;

                // 5h: Early false start after switching baseline mid-trial attributes FS to frozen _activeTrialBaseline
                engine.SetMouseTarget(MouseButtonTarget.Middle);
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.ResetCurrentView();
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.ResetCurrentView();
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 9000 * msTicks, 17);
                engine.SetBaseline(TimingBaseline.RawDraw); // Hot switch UI baseline during StimulusGreen
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.Middle, IsDown = true, QpcTimestamp = t0 + 8999 * msTicks }, true);
                engine.GetUiSnapshot(out vis, out dash);
                int rawFs5h = dash.Stats.FalseStarts;
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.GetUiSnapshot(out vis, out dash);
                int hwFs5h = dash.Stats.FalseStarts;
                bool reg5h = rawFs5h == 0 && hwFs5h == 1;
                report.AppendLine(string.Format("5h. Early FalseStart Attributed to Frozen Baseline: RawFS={0}, HwFS={1} ({2})",
                    rawFs5h, hwFs5h, reg5h ? "PASS" : "FAIL"));
                if (!reg5h) ok = false;

                // 5i: Completed 5/5 group rolls over on next start even after switching modes away and back
                engine.SetMode(TestMode.MouseDown);
                engine.SetMouseTarget(MouseButtonTarget.X1);
                engine.SetBaseline(TimingBaseline.HardwarePresent);
                engine.ResetCurrentView();
                engine.SetTargetRounds(5);
                for (int r = 0; r < 5; r++)
                {
                    long baseQpc = t0 + (10000 + r * 500) * msTicks;
                    engine.SimulateWaitingRedAndDrawGreenForTest(baseQpc, (uint)(20 + r));
                    engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.X1, IsDown = true, QpcTimestamp = baseQpc + 180 * msTicks }, true);
                    engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = baseQpc + 4 * msTicks, PresentRefreshCount = (uint)(70 + r), SyncRefreshCount = (uint)(70 + r) });
                }
                bool completedAt5 = engine.LiveState == EngineState.SessionComplete;
                engine.SetMode(TestMode.KeyDown);
                engine.SetMode(TestMode.MouseDown); // Back to completed X1 view (now Idle with 5/5)
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.X1, IsDown = true, QpcTimestamp = t0 + 15000 * msTicks }, true);
                engine.HandleRawInput(new RawInputEvent { IsMouse = true, MouseButton = MouseButtonTarget.X1, IsDown = false, QpcTimestamp = t0 + 15050 * msTicks }, true);
                engine.GetUiSnapshot(out vis, out dash);
                bool reg5i = completedAt5 && engine.LiveState == EngineState.WaitingRed && vis.CompletedValidRounds == 0;
                report.AppendLine(string.Format("5i. Completed Group Rollover After Mode Switch: Completed={0}, NextState={1}, NewViewValid={2} ({3})",
                    completedAt5, engine.LiveState, vis.CompletedValidRounds, reg5i ? "PASS" : "FAIL"));
                if (!reg5i) ok = false;

                // 5j: KeyUp release + re-press during PresentingGreen keeps _targetHeld == true (auto-repeat won't start next trial)
                engine.AbortActiveTrial(string.Empty);
                engine.SetMode(TestMode.KeyUp);
                engine.SetBaseline(TimingBaseline.RawDraw);
                engine.ResetCurrentView();
                engine.SimulatePresentingGreenForTest();
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = false, QpcTimestamp = t0 + 16001 * msTicks }, false);
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 16002 * msTicks }, false);
                engine.CommitSimulatedPresentingGreenForTest(t0 + 16000 * msTicks, 30);
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 16004 * msTicks, PresentRefreshCount = 80, SyncRefreshCount = 80 });
                // Subsequent auto-repeat keydown (after cooldown) must NOT transition Result -> WaitingRed while key was re-held
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 17000 * msTicks }, false);
                bool reg5j = engine.LiveState == EngineState.Result;
                report.AppendLine(string.Format("5j. KeyUp Re-Press During PresentingGreen Resists Auto-Repeat: State={0} ({1})",
                    engine.LiveState, reg5j ? "PASS" : "FAIL"));
                if (!reg5j) ok = false;

                // 5k: KeyUp re-press DURING 280ms cooldown keeps _targetHeld == true, resisting auto-repeat at +500ms
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = false, QpcTimestamp = t0 + 17100 * msTicks }, false);
                engine.ResetCurrentView();
                engine.SimulateWaitingRedAndDrawGreenForTest(t0 + 18000 * msTicks, 31);
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = false, QpcTimestamp = t0 + 18150 * msTicks }, false);
                engine.SimulateResolvePresentForTest(new PresentResolution { Source = PresentTimeSource.DxgiSyncQpc, PresentQpc = t0 + 18004 * msTicks, PresentRefreshCount = 90, SyncRefreshCount = 90 });
                // +100ms (inside 280ms cooldown): re-press key
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 18250 * msTicks }, false);
                bool stillResultInCooldown = engine.LiveState == EngineState.Result;
                // +500ms (outside cooldown): OS auto-repeat while key stayed held MUST NOT start WaitingRed
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 18650 * msTicks }, false);
                bool stillResultAfterRepeat = engine.LiveState == EngineState.Result;
                bool reg5k = stillResultInCooldown && stillResultAfterRepeat;
                report.AppendLine(string.Format("5k. KeyUp Cooldown Re-Hold Resists Auto-Repeat: InCooldown={0}, AfterRepeat={1} ({2})",
                    stillResultInCooldown, stillResultAfterRepeat, reg5k ? "PASS" : "FAIL"));
                if (!reg5k) ok = false;

                // 5l: KeyUp resize abort (preservePhysicalHold=true) resists subsequent OS auto-repeat while held
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = false, QpcTimestamp = t0 + 18700 * msTicks }, false);
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 19000 * msTicks }, false);
                bool waitingBeforeResize = engine.LiveState == EngineState.WaitingRed;
                engine.AbortActiveTrial("resize", true);
                bool idleAfterResize = engine.LiveState == EngineState.Idle;
                engine.HandleRawInput(new RawInputEvent { IsMouse = false, VKey = 0x20, MakeCode = 0x39, IsDown = true, QpcTimestamp = t0 + 19200 * msTicks }, false);
                bool stillIdleOnRepeat = engine.LiveState == EngineState.Idle;
                bool reg5l = waitingBeforeResize && idleAfterResize && stillIdleOnRepeat;
                report.AppendLine(string.Format("5l. KeyUp Resize Abort Preserves Hold: Before={0}, After={1}, RepeatIgnored={2} ({3})",
                    waitingBeforeResize, idleAfterResize, stillIdleOnRepeat, reg5l ? "PASS" : "FAIL"));
                if (!reg5l) ok = false;
            }

            // 3b: StimulusPanel RecreateHandle rebinds DxgiPresenter to new child stage HWND
            bool recreateDxgiOk = false;
            using (Form spForm = new Form())
            using (StimulusPanel sp = new StimulusPanel())
            {
                spForm.FormBorderStyle = FormBorderStyle.None;
                spForm.ShowInTaskbar = false;
                spForm.StartPosition = FormStartPosition.Manual;
                spForm.Location = new System.Drawing.Point(40, 40);
                spForm.Size = new System.Drawing.Size(120, 120);
                sp.Dock = DockStyle.Fill;
                spForm.Controls.Add(sp);
                spForm.Show();
                IntPtr stage1 = sp.EnsureStageHandleCreated();
                Application.DoEvents();

                System.Reflection.MethodInfo recreateMethod = typeof(Control).GetMethod(
                    "RecreateHandle",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                recreateMethod.Invoke(sp, null);
                IntPtr stage2 = sp.EnsureStageHandleCreated();
                Application.DoEvents();

                bool ready2 = sp.EnsureDxgiStageVisible();
                StimulusPresentResult g2 = sp.PresentGreen();
                PresentResolution r2 = sp.WaitPresentResolution(g2, 5);
                recreateDxgiOk = stage1 != stage2 && ready2 && g2.Success && r2.Source == PresentTimeSource.DxgiSyncQpc;
                report.AppendLine(string.Format("3b. StimulusPanel RecreateHandle Rebinds DXGI: NewHandle={0}, PresentOk={1}, Source={2} ({3})",
                    stage1 != stage2, g2.Success, r2.Source, recreateDxgiOk ? "PASS" : "FAIL"));
                spForm.Close();
            }
            if (!recreateDxgiOk) ok = false;

            // 6. GDI PresentingGreen pixel test + stale-token draw cancellation + new-round WaitingRed + 3-arg SetCallbacks + GDI RecreateHandle rejection
            bool gdiColorOk = false;
            bool staleDrawRejected = false;
            bool newRoundRedOk = false;
            bool threeArgGdiOk = false;
            bool gdiRecreateRejected = false;
            using (Form gdiForm = new Form())
            using (StimulusPanel gdiPanel = new StimulusPanel())
            {
                gdiForm.FormBorderStyle = FormBorderStyle.None;
                gdiForm.ShowInTaskbar = false;
                gdiForm.StartPosition = FormStartPosition.Manual;
                gdiForm.Location = new System.Drawing.Point(80, 80);
                gdiForm.Size = new System.Drawing.Size(120, 120);
                gdiPanel.Dock = DockStyle.Fill;
                gdiForm.Controls.Add(gdiPanel);
                gdiForm.Show();
                Application.DoEvents();

                gdiPanel.DisableDxgiForTest();
                EngineState simState = EngineState.WaitingRed;
                int simToken = 1;
                gdiPanel.SetCallbacks(
                    delegate { return simState; },
                    null,
                    delegate(int tok, EngineState req) { return tok == simToken && simState == req; },
                    delegate { return simToken; });

                gdiPanel.PresentRed(1);
                simState = EngineState.PresentingGreen;
                gdiPanel.PresentGreen(1);
                gdiPanel.Refresh(); // Triggers OnPaint while LiveState is STILL PresentingGreen

                System.Drawing.Color px = ReadPanelPixel(gdiPanel, 60, 60);
                gdiColorOk = px.R == 0 && px.G == 200 && px.B == 83;
                report.AppendLine(string.Format("6a. GDI PresentingGreen Refresh Preserves Green: RGB=({0},{1},{2}) ({3})",
                    px.R, px.G, px.B, gdiColorOk ? "PASS" : "FAIL"));

                // 6b: Stale trial token trying to PresentRed onto FalseStart screen MUST be rejected without painting Red
                simState = EngineState.FalseStart;
                simToken = 2;
                StimulusPresentResult staleRed = gdiPanel.PresentRed(1);
                staleDrawRejected = !staleRed.Success;
                report.AppendLine(string.Format("6b. GDI Stale Token PresentRed Rejected: Rejected={0} ({1})",
                    staleDrawRejected, staleDrawRejected ? "PASS" : "FAIL"));

                // 6c: New round WaitingRed (token 3) after token 1 Green without intermediate quiescent UpdateSnapshot MUST paint Red, NOT token 1 Green
                simState = EngineState.WaitingRed;
                simToken = 3;
                gdiPanel.Refresh();
                System.Drawing.Color px3 = ReadPanelPixel(gdiPanel, 60, 60);
                newRoundRedOk = px3.R == 198 && px3.G == 40 && px3.B == 40;
                report.AppendLine(string.Format("6c. GDI New Round WaitingRed Ignores Prior Green: RGB=({0},{1},{2}) ({3})",
                    px3.R, px3.G, px3.B, newRoundRedOk ? "PASS" : "FAIL"));

                // 6d: Legacy 3-arg SetCallbacks overload also preserves Green on PresentingGreen repaint
                simState = EngineState.PresentingGreen;
                simToken = 11;
                gdiPanel.SetCallbacks(
                    delegate { return simState; },
                    (Action<string>)null,
                    delegate(int tok, EngineState req) { return tok == simToken && simState == req; });
                StimulusPresentResult gdi3Res = gdiPanel.PresentGreen(11);
                gdiPanel.Refresh();
                System.Drawing.Color px4 = ReadPanelPixel(gdiPanel, 60, 60);
                threeArgGdiOk = gdi3Res.Success && px4.R == 0 && px4.G == 200 && px4.B == 83;
                report.AppendLine(string.Format("6d. GDI 3-Arg SetCallbacks Refresh Preserves Green: RGB=({0},{1},{2}) ({3})",
                    px4.R, px4.G, px4.B, threeArgGdiOk ? "PASS" : "FAIL"));

                // 6e: GDI WaitPresentResolution rejects pre-RecreateHandle StimulusPresentResult and accepts fresh post-recreate result
                System.Reflection.MethodInfo recreateMi = typeof(Control).GetMethod(
                    "RecreateHandle",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                recreateMi.Invoke(gdiPanel, null);
                PresentResolution staleGdiWait = gdiPanel.WaitPresentResolution(gdi3Res, 5);
                StimulusPresentResult freshGdiRes = gdiPanel.PresentGreen(11);
                PresentResolution freshGdiWait = gdiPanel.WaitPresentResolution(freshGdiRes, 5);
                gdiRecreateRejected = gdi3Res.StageGeneration > 0 &&
                                      freshGdiRes.StageGeneration > gdi3Res.StageGeneration &&
                                      staleGdiWait.Source == PresentTimeSource.Unavailable &&
                                      freshGdiWait.Source == PresentTimeSource.DwmVBlankEstimate;
                report.AppendLine(string.Format("6e. GDI WaitPresentResolution Rejects Stale Handle: OldGen={0}, NewGen={1}, OldSrc={2}, NewSrc={3} ({4})",
                    gdi3Res.StageGeneration, freshGdiRes.StageGeneration, staleGdiWait.Source, freshGdiWait.Source, gdiRecreateRejected ? "PASS" : "FAIL"));

                gdiForm.Close();
            }
            if (!gdiColorOk || !staleDrawRejected || !newRoundRedOk || !threeArgGdiOk || !gdiRecreateRejected) ok = false;

            // 7. MainForm double-Dispose idempotence check
            bool doubleDisposeOk = false;
            try
            {
                MainForm mf = new MainForm(qpcFreq);
                mf.Dispose();
                mf.Dispose();
                doubleDisposeOk = true;
            }
            catch
            {
                doubleDisposeOk = false;
            }
            report.AppendLine(string.Format("7. MainForm Double-Dispose Idempotent: {0} ({1})",
                doubleDisposeOk, doubleDisposeOk ? "PASS" : "FAIL"));
            if (!doubleDisposeOk) ok = false;

            if (writeLog)
            {
                string logPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "self_test.log");
                System.IO.File.WriteAllText(logPath, report.ToString(), Encoding.UTF8);
            }
            Console.WriteLine(report.ToString());

            return ok ? 0 : 1;
        }

        private static System.Drawing.Color ReadPanelPixel(Control panel, int x, int y)
        {
            using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(1, 1))
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
            {
                IntPtr hdcBmp = g.GetHdc();
                IntPtr hdcSrc = NativeMethods.GetDC(panel.Handle);
                try
                {
                    NativeMethods.BitBlt(hdcBmp, 0, 0, 1, 1, hdcSrc, x, y, 0x00CC0020);
                }
                finally
                {
                    if (hdcSrc != IntPtr.Zero) NativeMethods.ReleaseDC(panel.Handle, hdcSrc);
                    g.ReleaseHdc(hdcBmp);
                }
                return bmp.GetPixel(0, 0);
            }
        }
    }
}
