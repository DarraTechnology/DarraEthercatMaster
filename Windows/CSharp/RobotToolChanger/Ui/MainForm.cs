using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using RobotToolChanger.Control;

namespace RobotToolChanger.Ui
{
    /// <summary>
    /// 机器人末端工具快换主界面：一个卡片一个功能域。
    /// 左栏 200px 五张纵向卡片（连接与总线 / 换刀流程 / 安全 / 总线诊断 / 会话信息），
    /// 右侧 2 列 × 3 行（工具槽位表 / 机器人轴表各跨 2 行，状态与日志在底部）。
    ///
    /// 只做显示与命令下发。判据（槽位是否就绪、能不能动、何时锁存）全在 ToolChangerSession /
    /// SafetyInterlock / RobotArmController，本窗体不重新判一遍 —— UI 与 CLI 读同一份快照。
    /// 安全语义在界面上必须一眼可见：联锁锁存时状态卡的安全行转红并写明根因，急停单独一张「安全」卡。
    /// </summary>
    internal sealed partial class MainForm : Form
    {
        private const string WindowTitle = "机器人末端工具快换 · EtherCAT 开源案例";
        private const int UiRefreshIntervalMs = 200;
        private const int UiLogLimit = 2000;
        private const int UiLogTextLimit = 40000;
        private const int LeftRailWidth = 204;

        private readonly ToolChangerSession _session;
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();

        // 状态卡读数
        private Label _stateLabel;
        private Label _safetyLabel;
        private Label _wkcLabel;
        private Label _faultLabel;

        // 会话信息卡读数
        private Label _nicLabel;
        private Label _slaveCountLabel;
        private Label _pathHint;

        private ListView _slotGrid;
        private ListView _axisGrid;
        private TextBox _logBox;
        private Timer _uiTimer;

        private Button _connectButton;
        private Button _disconnectButton;
        private Button _rescanButton;
        private Button _enableButton;
        private Button _startButton;
        private Button _holdButton;
        private Button _ackButton;
        private Button _estopButton;
        private Button _autoRescanOnButton;
        private Button _autoRescanOffButton;
        private Button _wkcProbeButton;

        public MainForm(ToolChangerSession session)
        {
            if (session == null) throw new ArgumentNullException("session");
            _session = session;

            BuildLayout();
            // 诊断日志走控制层事件；订阅方只入队，UI 刷在自己的节拍上取，不阻塞监督线程。
            _session.Diagnostic += OnDiagnostic;
            _session.Faulted += OnFaulted;

            _uiTimer = new Timer { Interval = UiRefreshIntervalMs };
            _uiTimer.Tick += (sender, e) => RefreshFromSnapshot();
            _uiTimer.Start();

            FormClosing += (sender, e) =>
            {
                // 关窗 = 操作员离开：先把 CSP 目标冻结（保持位置），完整下线由入口的 using 收尾。
                try
                {
                    string holdError;
                    _session.ArmHold("界面关闭", out holdError);
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("关窗保持位置失败: " + ex.GetType().Name + ": " + ex.Message); }
            };
            FormClosed += (sender, e) =>
            {
                _session.Diagnostic -= OnDiagnostic;
                _session.Faulted -= OnFaulted;
            };

            RefreshFromSnapshot();
        }

        // =====================================================================
        // 布局
        // =====================================================================

        private void BuildLayout()
        {
            Text = WindowTitle;
            BackColor = UiStyles.FormBack;
            Font = UiStyles.UiFont(UiStyles.FontBody);
            AutoScaleMode = AutoScaleMode.None;
            MinimumSize = new Size(1180, 860);
            ClientSize = new Size(1280, 900);
            StartPosition = FormStartPosition.CenterScreen;

            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(UiStyles.CardGap / 2),
                BackColor = UiStyles.FormBack,
                Name = "rootLayout",
                AccessibleName = "rootLayout"
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LeftRailWidth));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Controls.Add(root);

            root.Controls.Add(BuildLeftRail(), 0, 0);
            root.Controls.Add(BuildContentGrid(), 1, 0);
        }

        private System.Windows.Forms.Control BuildLeftRail()
        {
            TableLayoutPanel rail = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = UiStyles.FormBack,
                Name = "leftColumn",
                AccessibleName = "leftColumn"
            };
            rail.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            rail.RowStyles.Add(new RowStyle(SizeType.Absolute, 190f));   // 连接与总线
            rail.RowStyles.Add(new RowStyle(SizeType.Absolute, 246f));   // 换刀流程（4 按钮，按钮区留余量）
            rail.RowStyles.Add(new RowStyle(SizeType.Absolute, 126f));   // 安全
            rail.RowStyles.Add(new RowStyle(SizeType.Absolute, 190f));   // 总线诊断
            rail.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // 会话信息（吸收余量）

            rail.Controls.Add(BuildConnectionCard(), 0, 0);
            rail.Controls.Add(BuildToolChangeCard(), 0, 1);
            rail.Controls.Add(BuildSafetyCard(), 0, 2);
            rail.Controls.Add(BuildDiagnosticsCard(), 0, 3);
            rail.Controls.Add(BuildSessionCard(), 0, 4);
            return rail;
        }

        /// <summary>「连接与总线」卡片：连接 / 断开 / 重扫（功能域：总线会话）。</summary>
        private System.Windows.Forms.Control BuildConnectionCard()
        {
            CardPanel card = UiStyles.MakeCard("连接与总线", "cardConnection");
            card.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "connectionBody";

            _connectButton = UiStyles.MakePrimaryButton("连接", null);
            _disconnectButton = UiStyles.MakeButton("断开", Color.Empty, null, Color.Empty);
            _rescanButton = UiStyles.MakeButton("重扫", Color.Empty, null, Color.Empty);
            NameButton(_connectButton, "btnConnect");
            NameButton(_disconnectButton, "btnDisconnect");
            NameButton(_rescanButton, "btnRescan");
            UiStyles.SizeButtons(_connectButton, _disconnectButton, _rescanButton);

            _connectButton.Click += (sender, e) => Guard(() =>
            {
                string error;
                if (!_session.Connect(out error)) ShowError("连接失败", error);
            });
            _disconnectButton.Click += (sender, e) => Guard(() => _session.Disconnect());
            _rescanButton.Click += (sender, e) => Guard(() =>
            {
                int code;
                string text;
                if (!_session.RescanNow(out code, out text)) ShowError("重扫失败", text);
            });

            body.Controls.Add(_connectButton, 0, 0);
            body.Controls.Add(_disconnectButton, 0, 1);
            body.Controls.Add(_rescanButton, 0, 2);

            Label hint = UiStyles.MakeHint("连接进 OP 并登记槽位；重扫 = 手动增量重建。");
            hint.Name = "lblConnectionHint";
            body.Controls.Add(hint, 0, 3);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「换刀流程」卡片：使能 / 启动轨迹 / 保持位置 / 确认复位（功能域：换刀动作）。</summary>
        private System.Windows.Forms.Control BuildToolChangeCard()
        {
            CardPanel card = UiStyles.MakeCard("换刀流程", "cardToolChange");
            card.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "toolChangeBody";

            _enableButton = UiStyles.MakePrimaryButton("使能轴", null);
            _startButton = UiStyles.MakePrimaryButton("启动轨迹", null);
            _holdButton = UiStyles.MakeButton("保持位置", Color.Empty, null, Color.Empty);
            _ackButton = UiStyles.MakeButton("确认复位", Color.Empty, null, Color.Empty);
            NameButton(_enableButton, "btnEnable");
            NameButton(_startButton, "btnStart");
            NameButton(_holdButton, "btnHold");
            NameButton(_ackButton, "btnAck");
            UiStyles.SizeButtons(_enableButton, _startButton, _holdButton, _ackButton);

            _enableButton.Click += (sender, e) => Guard(() =>
            {
                string error;
                if (!_session.ArmEnable(out error)) ShowError("使能失败", error);
            });
            _startButton.Click += (sender, e) => Guard(() =>
            {
                string error;
                if (!_session.ArmStart(out error)) ShowError("启动轨迹被拒", error);
            });
            _holdButton.Click += (sender, e) => Guard(() =>
            {
                string error;
                if (!_session.ArmHold("操作员面板保持", out error)) ShowError("保持位置失败", error);
            });
            _ackButton.Click += (sender, e) => Guard(() =>
            {
                string error;
                if (!_session.Acknowledge(out error)) ShowError("确认复位被拒", error);
            });

            body.Controls.Add(_enableButton, 0, 0);
            body.Controls.Add(_startButton, 0, 1);
            body.Controls.Add(_holdButton, 0, 2);
            body.Controls.Add(_ackButton, 0, 3);

            Label hint = UiStyles.MakeHint("全部槽位就绪才能启动轨迹；锁存时保持位置，确认复位后再显式启动。");
            hint.Name = "lblToolChangeHint";
            body.Controls.Add(hint, 0, 4);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「安全」卡片：急停单独一张卡（功能域：急停），永远可点、不弹确认。</summary>
        private System.Windows.Forms.Control BuildSafetyCard()
        {
            CardPanel card = new CardPanel("安全", "cardSafety", UiStyles.AlarmColor);
            card.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, UiStyles.ButtonRowHeight, 0);
            body.Name = "safetyBody";

            _estopButton = UiStyles.MakeDangerButton("急停", null);
            NameButton(_estopButton, "btnEStop");
            // 急停单独处理：它必须立即执行，不走任何"先确认"的路径。
            _estopButton.Click += (sender, e) => Guard(() => _session.EmergencyStop("操作员面板急停"));
            body.Controls.Add(_estopButton, 0, 0);

            Label hint = UiStyles.MakeHint("QuickStop + 断电，任何时候可点。");
            hint.Name = "lblSafetyHint";
            body.Controls.Add(hint, 0, 1);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「总线诊断」卡片：自动重扫开关 + 逐站 WKC 探针（功能域：总线诊断）。</summary>
        private System.Windows.Forms.Control BuildDiagnosticsCard()
        {
            CardPanel card = UiStyles.MakeCard("总线诊断", "cardDiagnostics");
            card.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "diagnosticsBody";

            _autoRescanOnButton = UiStyles.MakeButton("自动重扫 开", Color.Empty, null, Color.Empty);
            _autoRescanOffButton = UiStyles.MakeButton("自动重扫 关", Color.Empty, null, Color.Empty);
            _wkcProbeButton = UiStyles.MakeButton("WKC 探针", Color.Empty, null, Color.Empty);
            NameButton(_autoRescanOnButton, "btnAutoRescanOn");
            NameButton(_autoRescanOffButton, "btnAutoRescanOff");
            NameButton(_wkcProbeButton, "btnWkcProbe");
            UiStyles.SizeButtons(_autoRescanOnButton, _autoRescanOffButton, _wkcProbeButton);

            _autoRescanOnButton.Click += (sender, e) => Guard(() => SetAutoRescan(true));
            _autoRescanOffButton.Click += (sender, e) => Guard(() => SetAutoRescan(false));
            _wkcProbeButton.Click += (sender, e) => Guard(() =>
            {
                string error;
                if (!_session.SetWkcProbeMode(1, out error)) ShowError("WKC 探针设置失败", error);
            });

            body.Controls.Add(_autoRescanOnButton, 0, 0);
            body.Controls.Add(_autoRescanOffButton, 0, 1);
            body.Controls.Add(_wkcProbeButton, 0, 2);

            Label hint = UiStyles.MakeHint("自动重扫用于插站热插拔；WKC 探针只观测，不改期望值。");
            hint.Name = "lblDiagnosticsHint";
            body.Controls.Add(hint, 0, 3);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「会话信息」卡片：配置 / DENI / 网卡 / 从站数（功能域：会话参数，只读）。</summary>
        private System.Windows.Forms.Control BuildSessionCard()
        {
            CardPanel card = UiStyles.MakeCard("会话信息", "cardSession");
            card.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.RowHeight, UiStyles.RowHeight, 0);
            body.Name = "sessionBody";

            body.Controls.Add(UiStyles.MakeReadout("网卡", 44, out _nicLabel), 0, 0);
            NameLabel(_nicLabel, "lblNicName");
            body.Controls.Add(UiStyles.MakeReadout("从站", 44, out _slaveCountLabel), 0, 1);
            NameLabel(_slaveCountLabel, "lblSlaveCount");

            // 周期与两条路径放在 8.5pt 提示行：192px 宽的卡片塞不下整条绝对路径，硬塞会被截断。
            _pathHint = UiStyles.MakeHint("tool_changer.json\r\n周期 — · DENI —");
            _pathHint.Name = "lblPaths";
            _pathHint.AccessibleName = "lblPaths";
            body.Controls.Add(_pathHint, 0, 2);

            card.Controls.Add(body);
            return card;
        }

        // ---------------------------------------------------------------- 右侧内容

        private System.Windows.Forms.Control BuildContentGrid()
        {
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 3,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = UiStyles.FormBack,
                Name = "cardGrid",
                AccessibleName = "cardGrid"
            };
            for (int i = 0; i < 2; i++)
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            for (int i = 0; i < 3; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 33.3333f));

            System.Windows.Forms.Control slots = BuildSlotCard();
            grid.Controls.Add(slots, 0, 0);
            grid.SetRowSpan(slots, 2);

            System.Windows.Forms.Control axes = BuildAxisCard();
            grid.Controls.Add(axes, 1, 0);
            grid.SetRowSpan(axes, 2);

            grid.Controls.Add(BuildStateCard(), 0, 2);
            grid.Controls.Add(BuildLogCard(), 1, 2);
            return grid;
        }

        /// <summary>「工具槽位」卡片：每槽位一个可插拔模块，身份 / 阶段 / PDO / 逐站探针。</summary>
        private System.Windows.Forms.Control BuildSlotCard()
        {
            CardPanel card = UiStyles.MakeCard("工具槽位（每槽位 = 一个可插拔 EtherCAT 模块）", "cardSlots");
            card.Padding = new Padding(10, 28, 10, 10);

            _slotGrid = UiStyles.MakeGrid(
                new[] { "槽位", "从站", "模块", "阶段", "身份", "PDO", "探针", "说明" },
                new[] { 40, 40, 62, 58, 104, 46, 56, 132 });
            _slotGrid.Name = "slotGrid";
            _slotGrid.AccessibleName = "slotGrid";
            card.Controls.Add(_slotGrid);
            return card;
        }

        /// <summary>「机器人轴」卡片：CiA402 CSP 实际值 / 目标值 / 跟随误差。</summary>
        private System.Windows.Forms.Control BuildAxisCard()
        {
            CardPanel card = UiStyles.MakeCard("机器人轴（CiA402 CSP）", "cardAxes");
            card.Padding = new Padding(10, 28, 10, 10);

            _axisGrid = UiStyles.MakeGrid(
                new[] { "轴", "从站", "总线", "驱动", "模式", "实际值", "目标值", "跟随误差" },
                new[] { 36, 40, 56, 88, 40, 78, 78, 80 });
            _axisGrid.Name = "axisGrid";
            _axisGrid.AccessibleName = "axisGrid";
            card.Controls.Add(_axisGrid);
            return card;
        }

        /// <summary>「状态 / 安全联锁」卡片：状态、联锁、WKC 三行读数 + 锁存根因。</summary>
        private System.Windows.Forms.Control BuildStateCard()
        {
            CardPanel card = UiStyles.MakeCard("状态 / 安全联锁", "cardState");
            card.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.RowHeight, UiStyles.RowHeight, UiStyles.RowHeight, 46, 0);
            body.Name = "stateBody";

            body.Controls.Add(UiStyles.MakeReadout("状态", 96, out _stateLabel), 0, 0);
            NameLabel(_stateLabel, "lblState");
            body.Controls.Add(UiStyles.MakeReadout("安全联锁", 96, out _safetyLabel), 0, 1);
            NameLabel(_safetyLabel, "lblSafety");
            body.Controls.Add(UiStyles.MakeReadout("WKC", 96, out _wkcLabel), 0, 2);
            NameLabel(_wkcLabel, "lblWkc");

            _faultLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "无锁存",
                Font = UiStyles.UiFont(UiStyles.FontCaption),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 2, 3, 0),
                Name = "lblFaultText",
                AccessibleName = "lblFaultText"
            };
            body.Controls.Add(_faultLabel, 0, 3);

            Label hint = UiStyles.MakeHint("联锁锁存时轨迹停、CSP 目标冻结、伺服保持使能；确认复位后再显式启动。");
            hint.Name = "lblStateHint";
            body.Controls.Add(hint, 0, 4);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「诊断日志」卡片：控制层事件入队，UI 按自己的节拍取。</summary>
        private System.Windows.Forms.Control BuildLogCard()
        {
            CardPanel card = UiStyles.MakeCard("诊断日志", "cardLog");
            card.Padding = new Padding(10, 28, 10, 10);

            _logBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                BorderStyle = BorderStyle.None,
                Font = UiStyles.LogFont(),
                BackColor = Color.White,
                ForeColor = UiStyles.ValueText,
                Name = "logBox",
                AccessibleName = "logBox"
            };
            card.Controls.Add(_logBox);
            return card;
        }

        private static void NameButton(Button button, string name)
        {
            button.Name = name;
            button.AccessibleName = name;
        }

        private static void NameLabel(Label label, string name)
        {
            label.Name = name;
            label.AccessibleName = name;
        }

        // =====================================================================
        // 刷新
        // =====================================================================

        private void RefreshFromSnapshot()
        {
            SessionSnapshot snap = _session.Snapshot;
            if (snap == null || IsDisposed) return;

            UiStyles.SetLabel(_stateLabel, snap.StateText);
            UiStyles.SetLabel(_safetyLabel, snap.FaultLatched ? "已锁存：" + snap.FaultText : snap.SafetyText);
            UiStyles.SetLabel(_wkcLabel, snap.WkcText);

            // 联锁锁存 = 红字 + 根因；未锁存 = 常规色。颜色本身就是安全信号，不做成可关闭的"调试信息"。
            bool latched = snap.FaultLatched;
            _safetyLabel.ForeColor = latched ? UiStyles.AlarmText : UiStyles.ValueText;
            _faultLabel.ForeColor = latched ? UiStyles.AlarmText : UiStyles.CaptionText;
            UiStyles.SetLabel(_faultLabel, latched
                ? ("锁存于 " + (snap.FaultTimeLocal ?? "—") + "：" + (snap.FaultText ?? "—"))
                : "无锁存");

            // 全部槽位就绪才允许启动轨迹：门槛挂在按钮可用性上，不让人点了才知道被拒。
            _startButton.Enabled = snap.AllSlotsReady && !latched;
            _startButton.BackColor = _startButton.Enabled ? UiStyles.TitleBlue : UiStyles.OfflineGray;
            _startButton.FlatAppearance.BorderColor = _startButton.BackColor;

            UiStyles.SetLabel(_nicLabel, string.IsNullOrEmpty(snap.NicName) ? "按 DENI 匹配" : snap.NicName);
            UiStyles.SetLabel(_slaveCountLabel, snap.SlaveCount.ToString(CultureInfo.InvariantCulture) + " 个");
            UiStyles.SetLabel(_pathHint,
                LeafName(snap.ConfigPath) + "\r\n周期 " + (snap.LoopCycleText ?? "—") +
                " · DENI " + LeafName(snap.DeniPath));

            RefreshSlotGrid(snap);
            RefreshAxisGrid(snap);
            DrainLogQueue();
        }

        /// <summary>路径读数只显示文件名，避免把整条绝对路径塞进 192px 的卡片。</summary>
        private static string LeafName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "—";
            try
            {
                string leaf = System.IO.Path.GetFileName(path);
                return string.IsNullOrEmpty(leaf) ? path : leaf;
            }
            catch (ArgumentException)
            {
                return path;
            }
        }

        private void RefreshSlotGrid(SessionSnapshot snap)
        {
            SlotSnapshot[] slots = snap.Slots ?? new SlotSnapshot[0];
            _slotGrid.BeginUpdate();
            try
            {
                if (_slotGrid.Items.Count != slots.Length) _slotGrid.Items.Clear();
                for (int i = 0; i < slots.Length; i++)
                {
                    SlotSnapshot s = slots[i];
                    string[] cells =
                    {
                        s.SlotNumber.ToString(CultureInfo.InvariantCulture),
                        s.SlaveIndex.ToString(CultureInfo.InvariantCulture),
                        s.Kind,
                        s.PhaseText,
                        s.IdentityText,
                        s.IoBytesText,
                        s.ProbeText,
                        s.Detail
                    };
                    ListViewItem item;
                    if (i < _slotGrid.Items.Count)
                    {
                        item = _slotGrid.Items[i];
                        for (int c = 0; c < cells.Length; c++) item.SubItems[c].Text = cells[c] ?? string.Empty;
                    }
                    else
                    {
                        item = new ListViewItem(cells);
                        _slotGrid.Items.Add(item);
                    }
                    item.ForeColor = s.Faulted ? UiStyles.AlarmText
                        : (s.Ready ? UiStyles.OkGreen : UiStyles.ValueText);
                }
            }
            finally
            {
                _slotGrid.EndUpdate();
            }
        }

        private void RefreshAxisGrid(SessionSnapshot snap)
        {
            AxisSnapshot[] axes = snap.Axes ?? new AxisSnapshot[0];
            _axisGrid.BeginUpdate();
            try
            {
                if (_axisGrid.Items.Count != axes.Length) _axisGrid.Items.Clear();
                for (int i = 0; i < axes.Length; i++)
                {
                    AxisSnapshot a = axes[i];
                    string[] cells =
                    {
                        a.Name,
                        a.SlaveIndex.ToString(CultureInfo.InvariantCulture),
                        a.IsLost ? "IsLost" : a.EcStateText,
                        a.DriveStateText,
                        a.ModeText,
                        a.ActualText,
                        a.TargetText,
                        a.FollowingErrorText
                    };
                    ListViewItem item;
                    if (i < _axisGrid.Items.Count)
                    {
                        item = _axisGrid.Items[i];
                        for (int c = 0; c < cells.Length; c++) item.SubItems[c].Text = cells[c] ?? string.Empty;
                    }
                    else
                    {
                        item = new ListViewItem(cells);
                        _axisGrid.Items.Add(item);
                    }
                    item.ForeColor = a.Faulted || a.IsLost ? UiStyles.AlarmText
                        : (a.Enabled ? UiStyles.OkGreen : UiStyles.OfflineGray);
                }
            }
            finally
            {
                _axisGrid.EndUpdate();
            }
        }

        // =====================================================================
        // 日志与事件
        // =====================================================================

        private void OnDiagnostic(object sender, string line)
        {
            // 只入队：控制层事件在监督线程上抛，直接碰控件会跨线程抛异常。
            if (line == null) return;
            _logQueue.Enqueue(line);
            while (_logQueue.Count > UiLogLimit)
            {
                string dropped;
                _logQueue.TryDequeue(out dropped);
            }
        }

        private void OnFaulted(object sender, SafetyFault fault)
        {
            if (fault != null) _logQueue.Enqueue("[安全] " + fault.ToText());
        }

        private void DrainLogQueue()
        {
            string line;
            int batch = 0;
            while (batch < 50 && _logQueue.TryDequeue(out line))
            {
                _logBox.AppendText(line + Environment.NewLine);
                batch++;
            }
            if (batch == 0) return;
            if (_logBox.TextLength > UiLogTextLimit)
                _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - UiLogTextLimit);
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        // =====================================================================
        // 命令包装
        // =====================================================================

        private void SetAutoRescan(bool enabled)
        {
            string error;
            int interval = _session.Snapshot == null ? 1000 : _session.Snapshot.AutoRescanIntervalMs;
            if (!_session.SetAutoRescan(enabled, interval, out error))
                ShowError("自动重扫设置失败", error);
        }

        /// <summary>命令统一包一层：任何异常都要留日志并弹给操作员，不能静默吞。</summary>
        private void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                string detail = ex.GetType().Name + ": " + ex.Message;
                _logQueue.Enqueue("[界面异常] " + detail);
                ShowError("操作失败", detail);
            }
            finally
            {
                RefreshFromSnapshot();
            }
        }

        private void ShowError(string title, string message)
        {
            MessageBox.Show(this, message ?? string.Empty, title ?? WindowTitle,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
