using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace ReactionSpeedLab
{
    public sealed class MainForm : Form
    {
        private static readonly Color BgWindow = Color.FromArgb(15, 17, 23);
        private static readonly Color BgSurface = Color.FromArgb(24, 28, 37);
        private static readonly Color BgCard = Color.FromArgb(30, 35, 47);
        private static readonly Color BorderColor = Color.FromArgb(44, 51, 68);
        private static readonly Color TextPrimary = Color.FromArgb(230, 237, 243);
        private static readonly Color TextSecondary = Color.FromArgb(148, 163, 184);
        private static readonly Color AccentBlue = Color.FromArgb(56, 139, 253);
        private static readonly Color AccentGreen = Color.FromArgb(46, 204, 113);
        private static readonly Color AccentAmber = Color.FromArgb(245, 158, 11);

        private readonly RawInputThread _rawInputThread;
        private readonly ReactionEngine _engine;
        private readonly StimulusPanel _stimulusPanel;

        private Panel _topBar;
        private Panel _promptBar;
        private Label _promptLabel;
        private Panel _dashboardPanel;
        private Label _telemetryLabel;

        private readonly Button[] _modeButtons = new Button[4];
        private readonly Button[] _roundButtons = new Button[4];
        private readonly Button[] _baselineButtons = new Button[2];

        private Label _targetPrefixLabel;
        private ComboBox _mouseTargetCombo;
        private Button _keyCaptureButton;

        private Button _resetButton;
        private Button _exportButton;
        private Button _fullscreenButton;

        private Label _kpiMedianVal;
        private Label _kpiMeanVal;
        private Label _kpiTrimmedVal;
        private Label _kpiMinVal;
        private Label _kpiStdDevVal;
        private Label _kpiFalseStartVal;

        private TrialHistoryChart _chartPanel;
        private TrialTablePanel _historyTable;

        private readonly object _captureRectLock = new object();
        private Rectangle _captureBtnScreenRect;
        private volatile bool _isCapturingKey;
        private bool _isFullscreen;
        private FormWindowState _savedWindowState;
        private FormBorderStyle _savedBorderStyle;
        private Rectangle _savedBounds;
        private bool _suppressComboEvents;
        private bool _formResourcesDisposed;

        public MainForm(long qpcFrequency)
        {
            Text = "ReactionSpeedLab · 低误差本地反应速度测试";
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1020, 700);
            ClientSize = new Size(1200, 820);
            BackColor = BgWindow;
            ForeColor = TextPrimary;
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            KeyPreview = false;

            _stimulusPanel = new StimulusPanel();
            _stimulusPanel.Dock = DockStyle.Fill;
            _stimulusPanel.LocationChanged += delegate { SyncScreenRects(); };
            _stimulusPanel.SizeChanged += delegate { SyncScreenRects(); };

            _engine = new ReactionEngine(
                qpcFrequency,
                false,
                new Func<bool>(_stimulusPanel.EnsureDxgiStageVisible),
                new Func<int, StimulusPresentResult>(_stimulusPanel.PresentRed),
                new Func<int, StimulusPresentResult>(_stimulusPanel.PresentGreen),
                new Func<StimulusPresentResult, int, PresentResolution>(_stimulusPanel.WaitPresentResolution),
                new Action(RequestUiRefreshAsync));

            _stimulusPanel.SetCallbacks(
                delegate { return _engine.LiveState; },
                delegate(string reason, bool preserveHold) { _engine.AbortActiveTrial(reason, preserveHold); },
                new Func<int, EngineState, bool>(_engine.IsTokenActiveForDraw),
                delegate { return _engine.LiveToken; });

            _rawInputThread = new RawInputThread(new RawInputThread.RawInputCallback(OnDedicatedRawInput));

            BuildLayout();
            RefreshUiFromSnapshot();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.EnableDarkTitleBar(Handle);

            // Force StimulusPanel and stage child handle creation so DxgiPresenter initializes before syncing flag
            IntPtr unused = _stimulusPanel.Handle;
            IntPtr unusedStage = _stimulusPanel.EnsureStageHandleCreated();
            _engine.IsUsingDxgi = _stimulusPanel.IsUsingDxgi;

            _rawInputThread.SetMainWindow(Handle, true);
            SyncScreenRects();
            RefreshUiFromSnapshot();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SyncScreenRects();
            _stimulusPanel.Focus();
        }

        protected override void OnMove(EventArgs e)
        {
            base.OnMove(e);
            SyncScreenRects();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            SyncScreenRects();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (_rawInputThread != null)
            {
                _rawInputThread.SetForegroundActive(true);
            }
            SyncScreenRects();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (_rawInputThread != null)
            {
                _rawInputThread.SetForegroundActive(false);
            }
            if (_isCapturingKey)
            {
                ExitKeyCaptureMode();
            }
            _engine.AbortActiveTrial("窗口失去焦点，已安全取消本轮");
        }

        private void SyncScreenRects()
        {
            if (_rawInputThread == null || !IsHandleCreated)
            {
                return;
            }
            if (_stimulusPanel != null && _stimulusPanel.IsHandleCreated)
            {
                Rectangle rect = _stimulusPanel.RectangleToScreen(_stimulusPanel.ClientRectangle);
                _rawInputThread.UpdateStimulusScreenRect(rect);
            }
            if (_keyCaptureButton != null && _keyCaptureButton.IsHandleCreated)
            {
                Rectangle capRect = _keyCaptureButton.RectangleToScreen(_keyCaptureButton.ClientRectangle);
                lock (_captureRectLock)
                {
                    _captureBtnScreenRect = capRect;
                }
            }
        }

        private void BuildLayout()
        {
            SuspendLayout();

            // Top Bar (2 compact rows inside 94px)
            _topBar = new Panel();
            _topBar.Dock = DockStyle.Top;
            _topBar.Height = 94;
            _topBar.BackColor = BgSurface;
            _topBar.Padding = new Padding(12, 8, 12, 6);
            _topBar.Paint += new PaintEventHandler(DrawBottomBorder);

            FlowLayoutPanel row1 = new FlowLayoutPanel();
            row1.Dock = DockStyle.Top;
            row1.Height = 40;
            row1.FlowDirection = FlowDirection.LeftToRight;
            row1.WrapContents = false;
            row1.BackColor = Color.Transparent;

            Label brandLabel = new Label();
            brandLabel.Text = "REACTION LAB";
            brandLabel.Font = new Font("Consolas", 11.5f, FontStyle.Bold, GraphicsUnit.Point);
            brandLabel.ForeColor = AccentGreen;
            brandLabel.AutoSize = true;
            brandLabel.Margin = new Padding(0, 8, 14, 0);
            row1.Controls.Add(brandLabel);

            string[] modeTitles = new string[] { "鼠标按下", "鼠标抬起", "按键按下", "按键抬起" };
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                Button btn = CreateFlatButton(modeTitles[i], 88, 32);
                btn.Click += delegate
                {
                    ExitKeyCaptureMode();
                    _engine.SetMode((TestMode)idx);
                    _stimulusPanel.Focus();
                };
                _modeButtons[i] = btn;
                row1.Controls.Add(btn);
            }

            row1.Controls.Add(CreateVerticalSpacer());

            _resetButton = CreateFlatButton("重置本组", 86, 32);
            _resetButton.Click += delegate
            {
                ExitKeyCaptureMode();
                _engine.ResetCurrentView();
                _stimulusPanel.Focus();
            };
            row1.Controls.Add(_resetButton);

            _exportButton = CreateFlatButton("导出CSV", 84, 32);
            _exportButton.Click += new EventHandler(OnExportCsvClick);
            row1.Controls.Add(_exportButton);

            _fullscreenButton = CreateFlatButton("全屏 F11", 86, 32);
            _fullscreenButton.Click += delegate
            {
                ExitKeyCaptureMode();
                ToggleFullscreen();
                _stimulusPanel.Focus();
            };
            row1.Controls.Add(_fullscreenButton);

            FlowLayoutPanel row2 = new FlowLayoutPanel();
            row2.Dock = DockStyle.Bottom;
            row2.Height = 38;
            row2.FlowDirection = FlowDirection.LeftToRight;
            row2.WrapContents = false;
            row2.BackColor = Color.Transparent;

            _targetPrefixLabel = new Label();
            _targetPrefixLabel.Text = "触发目标:";
            _targetPrefixLabel.ForeColor = TextSecondary;
            _targetPrefixLabel.AutoSize = true;
            _targetPrefixLabel.Margin = new Padding(0, 8, 6, 0);
            row2.Controls.Add(_targetPrefixLabel);

            _mouseTargetCombo = new ComboBox();
            _mouseTargetCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _mouseTargetCombo.Width = 152;
            _mouseTargetCombo.Height = 28;
            _mouseTargetCombo.BackColor = BgCard;
            _mouseTargetCombo.ForeColor = TextPrimary;
            _mouseTargetCombo.FlatStyle = FlatStyle.Flat;
            _mouseTargetCombo.TabStop = false;
            _mouseTargetCombo.Margin = new Padding(0, 4, 12, 0);
            _mouseTargetCombo.Items.Add("鼠标左键 (LMB)");
            _mouseTargetCombo.Items.Add("鼠标右键 (RMB)");
            _mouseTargetCombo.Items.Add("鼠标中键 (MMB)");
            _mouseTargetCombo.Items.Add("鼠标侧键1 (X1)");
            _mouseTargetCombo.Items.Add("鼠标侧键2 (X2)");
            _mouseTargetCombo.SelectedIndex = 0;
            _mouseTargetCombo.SelectedIndexChanged += delegate
            {
                if (_suppressComboEvents) return;
                if (_mouseTargetCombo.SelectedIndex >= 0)
                {
                    _engine.SetMouseTarget((MouseButtonTarget)_mouseTargetCombo.SelectedIndex);
                }
                _stimulusPanel.Focus();
            };
            row2.Controls.Add(_mouseTargetCombo);

            _keyCaptureButton = CreateFlatButton("按键: Space (点击重设)", 188, 30);
            _keyCaptureButton.Visible = false;
            _keyCaptureButton.Click += delegate
            {
                if (_isCapturingKey)
                {
                    ExitKeyCaptureMode();
                }
                else
                {
                    EnterKeyCaptureMode();
                }
                _stimulusPanel.Focus();
            };
            row2.Controls.Add(_keyCaptureButton);

            Label roundLabel = new Label();
            roundLabel.Text = "分组轮数:";
            roundLabel.ForeColor = TextSecondary;
            roundLabel.AutoSize = true;
            roundLabel.Margin = new Padding(4, 8, 6, 0);
            row2.Controls.Add(roundLabel);

            int[] roundCounts = new int[] { 5, 10, 20, 0 };
            string[] roundNames = new string[] { "5次", "10次", "20次", "无限" };
            for (int i = 0; i < 4; i++)
            {
                int rc = roundCounts[i];
                Button btn = CreateFlatButton(roundNames[i], 52, 30);
                btn.Click += delegate
                {
                    ExitKeyCaptureMode();
                    _engine.SetTargetRounds(rc);
                    _stimulusPanel.Focus();
                };
                _roundButtons[i] = btn;
                row2.Controls.Add(btn);
            }

            row2.Controls.Add(CreateVerticalSpacer());

            Label baseLabel = new Label();
            baseLabel.Text = "计时基准:";
            baseLabel.ForeColor = TextSecondary;
            baseLabel.AutoSize = true;
            baseLabel.Margin = new Padding(0, 8, 6, 0);
            row2.Controls.Add(baseLabel);

            _baselineButtons[0] = CreateFlatButton("DXGI 呈帧同步", 168, 30);
            _baselineButtons[0].Click += delegate
            {
                ExitKeyCaptureMode();
                _engine.SetBaseline(TimingBaseline.HardwarePresent);
                _stimulusPanel.Focus();
            };
            row2.Controls.Add(_baselineButtons[0]);

            _baselineButtons[1] = CreateFlatButton("绘制提交时刻", 106, 30);
            _baselineButtons[1].Click += delegate
            {
                ExitKeyCaptureMode();
                _engine.SetBaseline(TimingBaseline.RawDraw);
                _stimulusPanel.Focus();
            };
            row2.Controls.Add(_baselineButtons[1]);

            _topBar.Controls.Add(row2);
            _topBar.Controls.Add(row1);

            // Slim Prompt Strip above stimulus stage (keeps instructions visible without drawing over DXGI)
            _promptBar = new Panel();
            _promptBar.Dock = DockStyle.Top;
            _promptBar.Height = 30;
            _promptBar.BackColor = Color.FromArgb(18, 22, 30);
            _promptBar.Paint += new PaintEventHandler(DrawBottomBorder);

            _promptLabel = new Label();
            _promptLabel.Dock = DockStyle.Fill;
            _promptLabel.ForeColor = Color.FromArgb(186, 198, 214);
            _promptLabel.Font = new Font("Microsoft YaHei UI", 9.25f, FontStyle.Regular, GraphicsUnit.Point);
            _promptLabel.TextAlign = ContentAlignment.MiddleCenter;
            _promptLabel.Text = "准备就绪";
            _promptBar.Controls.Add(_promptLabel);

            // Bottom Dashboard Panel
            _dashboardPanel = new Panel();
            _dashboardPanel.Dock = DockStyle.Bottom;
            _dashboardPanel.Height = 216;
            _dashboardPanel.BackColor = BgSurface;
            _dashboardPanel.Padding = new Padding(12, 6, 12, 10);
            _dashboardPanel.Paint += new PaintEventHandler(DrawTopBorder);

            _telemetryLabel = new Label();
            _telemetryLabel.Dock = DockStyle.Top;
            _telemetryLabel.Height = 24;
            _telemetryLabel.ForeColor = TextSecondary;
            _telemetryLabel.Font = new Font("Consolas", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            _telemetryLabel.TextAlign = ContentAlignment.MiddleLeft;

            Panel dashBody = new Panel();
            dashBody.Dock = DockStyle.Fill;
            dashBody.Padding = new Padding(0, 4, 0, 0);

            _historyTable = new TrialTablePanel();
            _historyTable.Dock = DockStyle.Right;
            _historyTable.Width = 390;

            Panel leftDash = new Panel();
            leftDash.Dock = DockStyle.Fill;
            leftDash.Padding = new Padding(0, 0, 12, 0);

            TableLayoutPanel kpiGrid = new TableLayoutPanel();
            kpiGrid.Dock = DockStyle.Top;
            kpiGrid.Height = 72;
            kpiGrid.ColumnCount = 6;
            kpiGrid.RowCount = 1;
            kpiGrid.Margin = new Padding(0);
            for (int c = 0; c < 6; c++)
            {
                kpiGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 16.666f));
            }
            kpiGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            _kpiMedianVal = AddKpiCard(kpiGrid, 0, "中位数 (本组)", AccentGreen);
            _kpiMeanVal = AddKpiCard(kpiGrid, 1, "平均值 (本组)", TextPrimary);
            _kpiTrimmedVal = AddKpiCard(kpiGrid, 2, "去极值均值", TextPrimary);
            _kpiMinVal = AddKpiCard(kpiGrid, 3, "最快 (本组)", AccentBlue);
            _kpiStdDevVal = AddKpiCard(kpiGrid, 4, "标准差 (SD)", TextSecondary);
            _kpiFalseStartVal = AddKpiCard(kpiGrid, 5, "抢跑 (本组)", AccentAmber);

            _chartPanel = new TrialHistoryChart();
            _chartPanel.Dock = DockStyle.Fill;

            Panel chartWrapper = new Panel();
            chartWrapper.Dock = DockStyle.Fill;
            chartWrapper.Padding = new Padding(0, 6, 0, 0);
            chartWrapper.Controls.Add(_chartPanel);

            leftDash.Controls.Add(chartWrapper);
            leftDash.Controls.Add(kpiGrid);

            dashBody.Controls.Add(leftDash);
            dashBody.Controls.Add(_historyTable);

            // Add Fill control first, then Top control so WinForms docks Top before Fill
            _dashboardPanel.Controls.Add(dashBody);
            _dashboardPanel.Controls.Add(_telemetryLabel);

            // MainForm dock order: Fill first, then inner Top, then outer Top, then Bottom
            Controls.Add(_stimulusPanel);
            Controls.Add(_promptBar);
            Controls.Add(_topBar);
            Controls.Add(_dashboardPanel);

            ResumeLayout(true);
            UpdateTelemetryAndBaselineLabels();
        }

        private Label AddKpiCard(TableLayoutPanel grid, int col, string title, Color valueColor)
        {
            Panel card = new Panel();
            card.Dock = DockStyle.Fill;
            card.BackColor = BgCard;
            card.Margin = new Padding(col == 0 ? 0 : 4, 0, col == 5 ? 0 : 4, 0);
            card.Padding = new Padding(8, 6, 8, 6);

            Label lblTitle = new Label();
            lblTitle.Text = title;
            lblTitle.Dock = DockStyle.Top;
            lblTitle.Height = 18;
            lblTitle.ForeColor = TextSecondary;
            lblTitle.Font = new Font("Microsoft YaHei UI", 8.25f, FontStyle.Regular, GraphicsUnit.Point);

            Label lblValue = new Label();
            lblValue.Text = "--";
            lblValue.Dock = DockStyle.Fill;
            lblValue.ForeColor = valueColor;
            lblValue.Font = new Font("Consolas", 14.5f, FontStyle.Bold, GraphicsUnit.Point);
            lblValue.TextAlign = ContentAlignment.MiddleLeft;

            card.Controls.Add(lblValue);
            card.Controls.Add(lblTitle);
            grid.Controls.Add(card, col, 0);
            return lblValue;
        }

        private static Button CreateFlatButton(string text, int width, int height)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Width = width;
            btn.Height = height;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = BorderColor;
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(42, 49, 66);
            btn.BackColor = BgCard;
            btn.ForeColor = TextPrimary;
            btn.TabStop = false;
            btn.Cursor = Cursors.Hand;
            btn.Margin = new Padding(0, 3, 6, 0);
            btn.Font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Regular, GraphicsUnit.Point);
            return btn;
        }

        private static Panel CreateVerticalSpacer()
        {
            Panel p = new Panel();
            p.Width = 1;
            p.Height = 22;
            p.BackColor = BorderColor;
            p.Margin = new Padding(4, 8, 10, 0);
            return p;
        }

        private void DrawBottomBorder(object sender, PaintEventArgs e)
        {
            Control c = (Control)sender;
            using (Pen pen = new Pen(BorderColor, 1f))
            {
                e.Graphics.DrawLine(pen, 0, c.Height - 1, c.Width, c.Height - 1);
            }
        }

        private void DrawTopBorder(object sender, PaintEventArgs e)
        {
            Control c = (Control)sender;
            using (Pen pen = new Pen(BorderColor, 1f))
            {
                e.Graphics.DrawLine(pen, 0, 0, c.Width, 0);
            }
        }

        private void EnterKeyCaptureMode()
        {
            _engine.AbortActiveTrial(string.Empty);
            SyncScreenRects();
            _isCapturingKey = true;
            _keyCaptureButton.Text = "请按任意键盘键... (点击取消)";
            _keyCaptureButton.BackColor = Color.FromArgb(74, 44, 10);
            _keyCaptureButton.FlatAppearance.BorderColor = AccentAmber;
        }

        private void ExitKeyCaptureMode()
        {
            if (!_isCapturingKey)
            {
                return;
            }
            _isCapturingKey = false;
            RefreshUiFromSnapshot();
        }

        private void ToggleFullscreen()
        {
            if (!_isFullscreen)
            {
                _savedWindowState = WindowState;
                _savedBorderStyle = FormBorderStyle;
                _savedBounds = Bounds;

                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                Bounds = Screen.FromControl(this).Bounds;
                _dashboardPanel.Visible = false;
                _isFullscreen = true;
                _fullscreenButton.Text = "退出全屏";
            }
            else
            {
                FormBorderStyle = _savedBorderStyle;
                WindowState = _savedWindowState;
                if (_savedWindowState == FormWindowState.Normal)
                {
                    Bounds = _savedBounds;
                }
                _dashboardPanel.Visible = true;
                _isFullscreen = false;
                _fullscreenButton.Text = "全屏 F11";
            }
            SyncScreenRects();
        }

        private void OnExportCsvClick(object sender, EventArgs e)
        {
            ExitKeyCaptureMode();
            List<TrialRecord> trials = _engine.GetAllTrialsCopy();
            if (trials.Count == 0)
            {
                MessageBox.Show(this, "当前还没有已完成的测试记录可导出。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                _stimulusPanel.Focus();
                return;
            }

            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Filter = "CSV 文件 (*.csv)|*.csv";
                dlg.FileName = string.Format("ReactionSpeed_{0}.csv", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    try
                    {
                        _engine.ExportCsv(dlg.FileName);
                        MessageBox.Show(this, "导出成功（含全部模式历史与原始 QPC 时间戳）：\n" + dlg.FileName, "导出完成",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "导出失败：" + ex.Message, "错误",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
            _stimulusPanel.Focus();
        }

        private void RequestUiRefreshAsync()
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (!IsDisposed)
                    {
                        RefreshUiFromSnapshot();
                    }
                }));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void RefreshUiFromSnapshot()
        {
            VisualSnapshot snap;
            DashboardSnapshot dash;
            _engine.GetUiSnapshot(out snap, out dash);

            _stimulusPanel.UpdateSnapshot(snap);

            bool isGreenCritical = snap.State == EngineState.PresentingGreen ||
                                   snap.State == EngineState.StimulusGreen ||
                                   snap.State == EngineState.ResolvingPresent;
            if (isGreenCritical || dash == null)
            {
                if (snap.State == EngineState.WaitingRed)
                {
                    string redTargetName = (snap.Mode == TestMode.MouseDown || snap.Mode == TestMode.MouseUp)
                        ? RawInputParser.GetMouseButtonDisplayName(snap.MouseTarget)
                        : snap.KeyTarget.DisplayName;
                    if (snap.Mode == TestMode.MouseUp || snap.Mode == TestMode.KeyUp)
                    {
                        _promptLabel.Text = string.Format("红灯等待中：保持按住 [{0}] 不放，画面变绿的一瞬间立即松开！", redTargetName);
                    }
                    else
                    {
                        _promptLabel.Text = string.Format("红灯等待中：请保持专注，画面变绿的一瞬间立即按下 [{0}]！", redTargetName);
                    }
                    _promptLabel.ForeColor = Color.FromArgb(255, 195, 195);
                }
                return;
            }

            string targetName = (snap.Mode == TestMode.MouseDown || snap.Mode == TestMode.MouseUp)
                ? RawInputParser.GetMouseButtonDisplayName(snap.MouseTarget)
                : snap.KeyTarget.DisplayName;

            _promptLabel.ForeColor = Color.FromArgb(186, 198, 214);
            _promptLabel.Text = string.Format("当前分组：{0} · {1}  |  随机等待 1.8~4.8 秒，切勿预判抢跑",
                ReactionEngine.GetModeShortName(snap.Mode), targetName);

            // Update mode buttons
            for (int i = 0; i < 4; i++)
            {
                StyleToggleButton(_modeButtons[i], (int)snap.Mode == i);
            }

            // Update round buttons
            int[] roundCounts = new int[] { 5, 10, 20, 0 };
            for (int i = 0; i < 4; i++)
            {
                StyleToggleButton(_roundButtons[i], snap.TargetRounds == roundCounts[i]);
            }

            // Update baseline buttons
            StyleToggleButton(_baselineButtons[0], snap.Baseline == TimingBaseline.HardwarePresent);
            StyleToggleButton(_baselineButtons[1], snap.Baseline == TimingBaseline.RawDraw);

            // Toggle mouse vs keyboard target selector
            bool isMouseMode = snap.Mode == TestMode.MouseDown || snap.Mode == TestMode.MouseUp;
            _mouseTargetCombo.Visible = isMouseMode;
            _keyCaptureButton.Visible = !isMouseMode;

            if (isMouseMode)
            {
                _suppressComboEvents = true;
                int targetIdx = (int)snap.MouseTarget;
                if (targetIdx >= 0 && targetIdx < _mouseTargetCombo.Items.Count)
                {
                    _mouseTargetCombo.SelectedIndex = targetIdx;
                }
                _suppressComboEvents = false;
            }
            else if (!_isCapturingKey)
            {
                _keyCaptureButton.Text = string.Format("按键: {0} (点击重设)", snap.KeyTarget.DisplayName);
                _keyCaptureButton.BackColor = BgCard;
                _keyCaptureButton.FlatAppearance.BorderColor = BorderColor;
            }

            SyncScreenRects();

            // Update dashboard strictly for the active (Mode, TargetId, Baseline) view using single-lock snapshot
            SessionStats st = dash.Stats;
            _kpiMedianVal.Text = st.ValidCount > 0 ? string.Format("{0:F1} ms", st.MedianMs) : "--";
            _kpiMeanVal.Text = st.ValidCount > 0 ? string.Format("{0:F1} ms", st.MeanMs) : "--";
            _kpiTrimmedVal.Text = st.ValidCount > 0 ? string.Format("{0:F1} ms", st.TrimmedMeanMs) : "--";
            _kpiMinVal.Text = st.ValidCount > 0 ? string.Format("{0:F1} ms", st.MinMs) : "--";
            _kpiStdDevVal.Text = st.ValidCount >= 2 ? string.Format("{0:F1} ms", st.StdDevMs) : "--";
            _kpiFalseStartVal.Text = st.FalseStarts.ToString();

            _chartPanel.UpdateData(dash);
            _historyTable.UpdateData(dash);
            UpdateTelemetryAndBaselineLabels();
        }

        private static void StyleToggleButton(Button btn, bool active)
        {
            if (active)
            {
                btn.BackColor = Color.FromArgb(26, 56, 98);
                btn.ForeColor = Color.White;
                btn.FlatAppearance.BorderColor = AccentBlue;
            }
            else
            {
                btn.BackColor = BgCard;
                btn.ForeColor = TextPrimary;
                btn.FlatAppearance.BorderColor = BorderColor;
            }
        }

        private void UpdateTelemetryAndBaselineLabels()
        {
            if (_baselineButtons[0] != null)
            {
                _baselineButtons[0].Text = _stimulusPanel.IsUsingDxgi
                    ? "DXGI 呈帧同步"
                    : "桌面合成时间估计 (DWM)";
            }

            if (_telemetryLabel == null || _engine == null)
            {
                return;
            }
            double qpcMhz = _engine.QpcFrequency / 1000000.0;
            double qpcResUs = 1000000.0 / _engine.QpcFrequency;
            double hz = _engine.DetectedRefreshHz;
            double frameMs = _engine.DetectedFrameMs;

            string renderStr = _stimulusPanel.IsUsingDxgi
                ? "DXGI Flip-Model"
                : "GDI+DWM估计";

            string inputStr = _rawInputThread != null && _rawInputThread.IsRegistered
                ? "独立RawInput线程"
                : string.Format("RawInput异常({0})", _rawInputThread != null ? _rawInputThread.LastError : -1);

            string prio = "Normal";
            try
            {
                prio = Process.GetCurrentProcess().PriorityClass.ToString();
            }
            catch
            {
            }

            _telemetryLabel.Text = string.Format(
                "QPC {0:F2}MHz ({1:F3}µs) | {2:F2}Hz ({3:F2}ms) | 渲染: {4} | 输入: {5} | 优先级: {6}·1ms",
                qpcMhz, qpcResUs, hz, frameMs, renderStr, inputStr, prio);
        }

        private void OnDedicatedRawInput(RawInputEvent ev, bool cursorInsideStimulus)
        {
            if (_isCapturingKey)
            {
                if (!ev.IsMouse && ev.IsDown)
                {
                    string name = RawInputParser.ResolveKeyDisplayName(ev.VKey, ev.MakeCode, ev.IsE0);
                    KeyTarget target = new KeyTarget(ev.VKey, ev.MakeCode, ev.IsE0, name);
                    _isCapturingKey = false;
                    _engine.SetKeyTarget(target);
                    return;
                }
                if (ev.IsMouse && ev.IsDown)
                {
                    NativeMethods.POINT pt;
                    bool overCap = false;
                    if (NativeMethods.GetCursorPos(out pt))
                    {
                        lock (_captureRectLock)
                        {
                            overCap = _captureBtnScreenRect.Contains(pt.X, pt.Y);
                        }
                    }
                    if (!overCap)
                    {
                        _isCapturingKey = false;
                        RequestUiRefreshAsync();
                    }
                    return;
                }
                return;
            }

            _engine.HandleRawInput(ev, cursorInsideStimulus);
        }

        protected override void WndProc(ref Message m)
        {
            // Suppress Alt / F10 system menu modal loop so Alt keys work smoothly in reaction tests
            const int WM_SYSCOMMAND = 0x0112;
            const int SC_KEYMENU = 0xF100;
            if (m.Msg == WM_SYSCOMMAND && (((int)m.WParam) & 0xFFF0) == SC_KEYMENU)
            {
                return;
            }

            base.WndProc(ref m);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F11 && !_isCapturingKey && !_engine.IsInActiveTrialOrArming())
            {
                ToggleFullscreen();
                return true;
            }

            if (_mouseTargetCombo != null && _mouseTargetCombo.DroppedDown)
            {
                return base.ProcessCmdKey(ref msg, keyData);
            }

            // Prevent WinForms controls from capturing Space, Enter, Tab, Arrows, Alt
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Always forward to RawInputThread.Dispose() so retry after a prior shutdown timeout can finish cleanup
                _rawInputThread.Dispose();
                if (!_formResourcesDisposed)
                {
                    _formResourcesDisposed = true;
                    _engine.Dispose();
                    _stimulusPanel.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class TrialHistoryChart : Control
    {
        private DashboardSnapshot _dash;

        public TrialHistoryChart()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.Opaque |
                ControlStyles.ResizeRedraw,
                true);
            DoubleBuffered = true;
            TabStop = false;
        }

        public void UpdateData(DashboardSnapshot dash)
        {
            _dash = dash;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg = Color.FromArgb(20, 24, 33);
            Color border = Color.FromArgb(44, 51, 68);
            using (SolidBrush bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }
            using (Pen borderPen = new Pen(border, 1f))
            {
                g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
            }

            if (_dash == null || _dash.ViewTrials == null || _dash.ViewTrials.Count == 0)
            {
                using (Font f = new Font("Microsoft YaHei UI", 9f))
                using (Brush b = new SolidBrush(Color.FromArgb(115, 130, 150)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString("当前模式分组暂无有效记录，完成测试后将显示分布图", f, b, ClientRectangle, sf);
                }
                return;
            }

            List<TrialRecord> trials = _dash.ViewTrials;
            int maxBars = Math.Min(trials.Count, 30);
            int startIdx = trials.Count - maxBars;
            double maxVal = 250.0;

            for (int i = startIdx; i < trials.Count; i++)
            {
                double? ms;
                TrialValidity val;
                trials[i].Evaluate(_dash.Baseline, _dash.QpcFrequency, out ms, out val);
                if (val == TrialValidity.Valid && ms.HasValue && ms.Value > maxVal)
                {
                    maxVal = ms.Value;
                }
            }
            maxVal = Math.Ceiling(maxVal / 50.0) * 50.0;
            if (maxVal < 150.0) maxVal = 150.0;

            Rectangle plot = new Rectangle(46, 12, Math.Max(40, Width - 58), Math.Max(30, Height - 28));

            using (Pen gridPen = new Pen(Color.FromArgb(35, 42, 56), 1f))
            using (Font axisFont = new Font("Consolas", 7.5f))
            using (Brush axisBrush = new SolidBrush(Color.FromArgb(130, 145, 165)))
            {
                for (int step = 0; step <= 2; step++)
                {
                    float y = plot.Bottom - (plot.Height * step / 2f);
                    g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                    double tickVal = maxVal * step / 2.0;
                    g.DrawString(string.Format("{0:F0}", tickVal), axisFont, axisBrush, 4, y - 7);
                }
            }

            double medianMs = _dash.Stats.MedianMs;
            if (_dash.Stats.ValidCount > 0 && medianMs > 0)
            {
                float medY = (float)(plot.Bottom - Math.Min(1.0, medianMs / maxVal) * plot.Height);
                using (Pen medPen = new Pen(Color.FromArgb(160, 46, 204, 113), 1f))
                {
                    medPen.DashStyle = DashStyle.Dash;
                    g.DrawLine(medPen, plot.Left, medY, plot.Right, medY);
                }
            }

            float slotW = (float)plot.Width / maxBars;
            float barW = Math.Max(4f, Math.Min(26f, slotW * 0.68f));

            using (Font barFont = new Font("Consolas", 7.25f))
            using (Brush barTextBrush = new SolidBrush(Color.FromArgb(190, 205, 220)))
            {
                for (int i = 0; i < maxBars; i++)
                {
                    TrialRecord tr = trials[startIdx + i];
                    double? ms;
                    TrialValidity val;
                    tr.Evaluate(_dash.Baseline, _dash.QpcFrequency, out ms, out val);

                    float x = plot.Left + i * slotW + (slotW - barW) * 0.5f;

                    if (val != TrialValidity.Valid || !ms.HasValue)
                    {
                        float warnH = 6f;
                        float warnY = plot.Bottom - warnH;
                        using (SolidBrush wb = new SolidBrush(Color.FromArgb(180, 245, 158, 11)))
                        {
                            g.FillRectangle(wb, x, warnY, barW, warnH);
                        }
                        continue;
                    }

                    double ratio = Math.Max(0.03, Math.Min(1.0, ms.Value / maxVal));
                    float barH = (float)(ratio * plot.Height);
                    float y = plot.Bottom - barH;

                    Color barColor = tr.FrameDropped
                        ? Color.FromArgb(245, 158, 11)
                        : (ms.Value <= medianMs
                            ? Color.FromArgb(46, 204, 113)
                            : Color.FromArgb(56, 139, 253));

                    using (SolidBrush br = new SolidBrush(barColor))
                    {
                        g.FillRectangle(br, x, y, barW, barH);
                    }

                    if (maxBars <= 18)
                    {
                        string lbl = string.Format("{0:F0}", ms.Value);
                        SizeF sz = g.MeasureString(lbl, barFont);
                        g.DrawString(lbl, barFont, barTextBrush, x + (barW - sz.Width) * 0.5f, Math.Max(2f, y - 13f));
                    }
                }
            }
        }
    }

    internal sealed class TrialTablePanel : Control
    {
        private DashboardSnapshot _dash;

        public TrialTablePanel()
        {
            SetStyle(
                ControlStyles.UserPaint |
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.Opaque |
                ControlStyles.ResizeRedraw,
                true);
            DoubleBuffered = true;
            TabStop = false;
        }

        public void UpdateData(DashboardSnapshot dash)
        {
            _dash = dash;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg = Color.FromArgb(20, 24, 33);
            Color headerBg = Color.FromArgb(28, 33, 45);
            Color border = Color.FromArgb(44, 51, 68);

            using (SolidBrush bgBrush = new SolidBrush(bg))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }
            using (SolidBrush hdrBrush = new SolidBrush(headerBg))
            {
                g.FillRectangle(hdrBrush, 0, 0, Width, 26);
            }
            using (Pen borderPen = new Pen(border, 1f))
            {
                g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
                g.DrawLine(borderPen, 0, 26, Width, 26);
            }

            using (Font hdrFont = new Font("Microsoft YaHei UI", 8.25f, FontStyle.Bold))
            using (Brush hdrText = new SolidBrush(Color.FromArgb(148, 163, 184)))
            {
                g.DrawString("本组", hdrFont, hdrText, 8, 6);
                g.DrawString("基准耗时(ms)", hdrFont, hdrText, 56, 6);
                g.DrawString("绘制(ms)", hdrFont, hdrText, 178, 6);
                g.DrawString("Δ呈帧 / 状态", hdrFont, hdrText, 258, 6);
            }

            if (_dash == null || _dash.ViewTrials == null || _dash.ViewTrials.Count == 0)
            {
                using (Font emptyFont = new Font("Microsoft YaHei UI", 8.75f))
                using (Brush emptyBrush = new SolidBrush(Color.FromArgb(115, 130, 150)))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    Rectangle body = new Rectangle(0, 26, Width, Math.Max(20, Height - 26));
                    g.DrawString("当前分组暂无记录", emptyFont, emptyBrush, body, sf);
                }
                return;
            }

            List<TrialRecord> trials = _dash.ViewTrials;
            int rowHeight = 22;
            int maxRows = Math.Max(1, (Height - 30) / rowHeight);
            int startIdx = Math.Max(0, trials.Count - maxRows);

            using (Font rowFont = new Font("Consolas", 8.5f))
            using (Font statusFont = new Font("Microsoft YaHei UI", 8.0f))
            using (Brush subBrush = new SolidBrush(Color.FromArgb(148, 163, 184)))
            using (Brush warnBrush = new SolidBrush(Color.FromArgb(245, 158, 11)))
            using (Brush goodBrush = new SolidBrush(Color.FromArgb(110, 231, 183)))
            {
                int rowPos = 0;
                for (int i = trials.Count - 1; i >= startIdx; i--)
                {
                    TrialRecord tr = trials[i];
                    int y = 28 + rowPos * rowHeight;
                    if (rowPos % 2 == 1)
                    {
                        using (SolidBrush alt = new SolidBrush(Color.FromArgb(24, 29, 40)))
                        {
                            g.FillRectangle(alt, 1, y, Width - 2, rowHeight);
                        }
                    }

                    double? activeMs;
                    TrialValidity activeVal;
                    tr.Evaluate(_dash.Baseline, _dash.QpcFrequency, out activeMs, out activeVal);

                    double? drawMs;
                    TrialValidity drawVal;
                    tr.Evaluate(TimingBaseline.RawDraw, _dash.QpcFrequency, out drawMs, out drawVal);

                    double? d2p = tr.GetDrawToPresentMs(_dash.QpcFrequency);

                    g.DrawString(string.Format("#{0}", i + 1), rowFont, subBrush, 8, y + 3);

                    if (activeVal == TrialValidity.Valid && activeMs.HasValue)
                    {
                        g.DrawString(string.Format("{0:F2}", activeMs.Value), rowFont, tr.FrameDropped ? warnBrush : goodBrush, 56, y + 3);
                    }
                    else if (activeVal == TrialValidity.EarlyBeforeOrigin && activeMs.HasValue)
                    {
                        g.DrawString(string.Format("无效({0:F1})", activeMs.Value), statusFont, warnBrush, 56, y + 3);
                    }
                    else
                    {
                        g.DrawString("不可用", statusFont, warnBrush, 56, y + 3);
                    }

                    string drawStr = drawMs.HasValue ? string.Format("{0:F2}", drawMs.Value) : "不可用";
                    g.DrawString(drawStr, rowFont, subBrush, 178, y + 3);

                    string rightCol;
                    if (!d2p.HasValue)
                    {
                        rightCol = "呈帧不可用";
                    }
                    else if (tr.FrameDropped)
                    {
                        rightCol = string.Format("{0:F1}ms 掉帧", d2p.Value);
                    }
                    else
                    {
                        string tag = tr.PresentSource == PresentTimeSource.DxgiSyncQpc ? "DXGI" : "DWM";
                        rightCol = string.Format("{0:F1}ms {1}", d2p.Value, tag);
                    }
                    g.DrawString(rightCol, statusFont, (!d2p.HasValue || tr.FrameDropped) ? warnBrush : subBrush, 258, y + 3);

                    rowPos++;
                }
            }
        }
    }
}
