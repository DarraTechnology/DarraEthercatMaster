using System;
using System.Drawing;
using System.Windows.Forms;
using FurutaPendulum.Control;

namespace FurutaPendulum.Ui
{
    /// <summary>
    /// 主界面布局（partial）：1280 宽固定稿，左栏 210px（四张操作卡 + 状态）。
    /// 右侧两个页签：「实时」（默认）＝ 步进实时 / 总线与采样 / 当前状态 / 运行日志；
    /// 「参数与换算」＝ 杆角度表盘 / 角度读数 / PID 参数 / 设备参数·软限位与标定（默认收起，一键展开）。
    /// 一行代码都不碰控制层：所有控件只由 MainForm 的刷新方法喂值。
    /// </summary>
    public sealed partial class MainForm : Form
    {
        private const int LEFT_RAIL_WIDTH = 210;

        // 卡片外边距 6px（相邻卡之间 12px）、按钮高度 26px、行距 6px，全部由设计规格钉死。
        private const int BUTTON_ROW_HEIGHT = 32;   // 26px 按钮 + 上下各 3px 间距

        // ---------------------------------------------------------------- 根布局

        private void BuildRoot()
        {
            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(12, 12, 12, 12),
                BackColor = UiStyles.FormBack
            };
            root.AccessibleName = "rootLayout";
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LEFT_RAIL_WIDTH));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Controls.Add(root);

            root.Controls.Add(BuildLeftColumn(), 0, 0);
            root.Controls.Add(BuildMainTabs(), 1, 0);
        }

        // ---------------------------------------------------------------- 左栏

        private System.Windows.Forms.Control BuildLeftColumn()
        {
            TableLayoutPanel column = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Margin = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            column.AccessibleName = "leftColumn";
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            // 四张操作卡按功能域自上而下，剩余高度全部给「状态」卡。
            // 高度按按钮行数 + 卡片内边距定（按钮区不超过内容高 2/3），不把剩余空间平均分给按钮。
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 200f));   // 连接与使能（3 行，含急停）
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 174f));   // 手动（2 行）
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 164f));   // 起摆（1 行）
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 188f));   // 参数（2 行）
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // 状态

            column.Controls.Add(BuildConnectCard(), 0, 0);
            column.Controls.Add(BuildManualCard(), 0, 1);
            column.Controls.Add(BuildRunCard(), 0, 2);
            column.Controls.Add(BuildParamsCard(), 0, 3);
            column.Controls.Add(BuildStatusPanel(), 0, 4);
            return column;
        }

        /// <summary>
        /// 四张操作卡，一卡一个功能域：连接与使能 / 手动 / 起摆 / 参数。
        /// 每张卡固定两列，按钮 26px 高、同卡同宽；按钮区不超过卡片内容高 2/3。
        /// </summary>
        private System.Windows.Forms.Control BuildConnectCard()
        {
            // 急停放在这张卡的第一格：与连接类按钮同区、位置最靠上，不单独占一张卡。
            _estopButton = UiStyles.MakeDangerButton("急停", EStopClicked, 10f);
            _estopButton.AccessibleName = "btnEStop";
            _estopButton.Name = "btnEStop";
            _estopButton.Margin = new Padding(3, 3, 3, 3);
            _hints.SetToolTip(_estopButton, "立即安全态：u=0、断使能、报警锁存。");

            _connectButton = MakeRailButton("连接", "btnConnect", ConnectClicked, true);
            _disconnectButton = MakeRailButton("断开", "btnDisconnect", DisconnectClicked, false);

            _enableButton = MakeRailButton("使能", "btnEnable", EnableClicked, true);
            _stopButton = MakeRailButton("停止", "btnStop", StopClicked, false);
            _resetButton = MakeRailButton("复位", "btnReset", ResetClicked, false);

            return BuildOperationCard("连接与使能", "operationConnect", 3, null,
                _estopButton, _connectButton, _disconnectButton, _enableButton, _stopButton, _resetButton);
        }

        private System.Windows.Forms.Control BuildManualCard()
        {
            _jogLeftButton = MakeRailButton("◀ 点动", "btnJogLeft", null, false);
            _jogRightButton = MakeRailButton("点动 ▶", "btnJogRight", null, false);
            JogButtonEvents(_jogLeftButton, -1);
            JogButtonEvents(_jogRightButton, 1);

            _zeroPendulumButton = MakeRailButton("角度置零", "btnZeroPendulum", ZeroPendulumClicked, false);

            return BuildOperationCard("手动", "operationManual", 2, null,
                _jogLeftButton, _jogRightButton, _zeroPendulumButton);
        }

        private System.Windows.Forms.Control BuildRunCard()
        {
            _swingButton = MakeRailButton("起摆", "btnSwingUp", StartClicked, true);

            return BuildOperationCard("起摆", "operationRun", 1, null, _swingButton);
        }

        private System.Windows.Forms.Control BuildParamsCard()
        {
            _saveParamsButton = MakeRailButton("保存参数", "btnSaveParams", SaveParamsClicked, false);
            _loadParamsButton = MakeRailButton("载入参数", "btnLoadParams", LoadParamsClicked, false);
            _restoreDefaultsButton = MakeRailButton("恢复默认", "btnRestoreDefaults", RestoreDefaultsClicked, false);

            return BuildOperationCard("参数", "operationParams", 2, null,
                _saveParamsButton, _loadParamsButton, _restoreDefaultsButton);
        }

        /// <summary>
        /// 操作卡统一骨架：两列等宽、行高 32（26px 按钮 + 6px 间距），最后一行放说明 / 摘要。
        /// 按钮绝不跨列（同卡同宽），也不纵向 Dock 撑满（卡片高度由行数决定）。
        /// </summary>
        private System.Windows.Forms.Control BuildOperationCard(string title, string accessibleName,
            int rows, System.Windows.Forms.Control footer, params Button[] buttons)
        {
            CardPanel card = UiStyles.MakeCard(title, accessibleName);
            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = rows + 1,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = accessibleName + "Body";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            for (int i = 0; i < rows; i++)
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, BUTTON_ROW_HEIGHT));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            for (int i = 0; i < buttons.Length; i++)
                body.Controls.Add(buttons[i], i % 2, i / 2);
            if (footer != null)
            {
                body.Controls.Add(footer, 0, rows);
                body.SetColumnSpan(footer, 2);
            }
            card.Controls.Add(body);
            return card;
        }

        /// <summary>统一左栏按钮：主操作蓝底、次操作白底描边，高 26px、字号 8.5pt，同卡等宽。</summary>
        private Button MakeRailButton(string text, string accessibleName, EventHandler handler, bool primary)
        {
            Button button = primary
                ? UiStyles.MakePrimaryButton(text, handler, 8.5f)
                : UiStyles.MakeButton(text, Color.Empty, handler, Color.Empty, 8.5f);
            button.AccessibleName = accessibleName;
            button.Name = accessibleName; // UIA AutomationId 固定为 btnXxx，不暴露瞬时 HWND。
            button.Margin = new Padding(3, 3, 3, 3);
            button.Padding = new Padding(0);
            // 右栏卡片比左栏宽，按钮仍按布局规格封顶 160 px（宽高比自检只认 ≤160）。
            button.MaximumSize = new Size(160, 0);
            return button;
        }

        /// <summary>
        /// 「状态」卡片：总线 / 引擎 / 运行 / 参数四行 + 状态消息。
        /// 读数行统一 22px（标签左、数值右、等宽）。
        /// </summary>
        private System.Windows.Forms.Control BuildStatusPanel()
        {
            CardPanel card = UiStyles.MakeCard("状态", "statusPanel");

            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = "statusBody";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 4; i++)
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            body.Controls.Add(MakeLeftReadout("总线", out _statusConnLabel), 0, 0);
            _statusConnLabel.AccessibleName = "lblStatusConnection";
            body.Controls.Add(MakeLeftReadout("引擎", out _statusStateLabel), 0, 1);
            _statusStateLabel.AccessibleName = "lblStatusEngine";
            _statusStateLabel.Name = "lblStatusEngine";
            body.Controls.Add(MakeLeftReadout("运行", out _statusUptimeLabel), 0, 2);
            _statusUptimeLabel.AccessibleName = "lblStatusUptime";
            body.Controls.Add(MakeLeftReadout("参数", out _paramSavedLabel), 0, 3);
            _paramSavedLabel.AccessibleName = "lblStatusParamSaved";
            _paramSavedLabel.Font = UiStyles.UiFont(8.5f, FontStyle.Bold);

            _statusMessageLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = UiStyles.UiFont(8.5f),
                ForeColor = UiStyles.StatusText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 3, 3, 3)
            };
            _statusMessageLabel.AccessibleName = "lblStatusMessage";
            _statusMessageLabel.Name = "lblStatusMessage";
            body.Controls.Add(_statusMessageLabel, 0, 4);

            card.Controls.Add(body);
            return card;
        }

        private static System.Windows.Forms.Control MakeLeftReadout(string caption, out Label value)
        {
            return UiStyles.MakeReadout(caption, 34, out value);
        }

        // ---------------------------------------------------------------- 右侧主视野（两个页签）

        /// <summary>
        /// 主视野两个页签。「实时」常驻主视野：步进实时 / 总线与采样 / 当前状态 / 运行日志；
        /// 「参数与换算」收换算系数、角度读数、PID 与限位标定（默认不选中 = 收起，一键切过去即可查）。
        /// </summary>
        private System.Windows.Forms.Control BuildMainTabs()
        {
            TabControl tabs = new TabControl
            {
                Dock = DockStyle.Fill,
                Font = UiStyles.UiFont(8.5f),
                AccessibleName = "mainTabs",
                Name = "mainTabs",
                Padding = new Point(14, 4)
            };

            TabPage realtime = MakeTabPage("实时", "tabRealtime");
            realtime.Controls.Add(BuildCardGrid("realtimeGrid",
                BuildStepLiveCard(), BuildPdoCard(), BuildCurrentStateCard(), BuildLogCard()));

            TabPage parameters = MakeTabPage("参数与换算", "tabParams");
            parameters.Controls.Add(BuildCardGrid("paramsGrid",
                BuildDialCard(), BuildAngleCard(), BuildPidCard(), BuildDeviceCard()));

            tabs.TabPages.Add(realtime);
            tabs.TabPages.Add(parameters);
            tabs.SelectedIndex = 0;   // 默认停在实时页 = 参数与换算收起
            return tabs;
        }

        private static TabPage MakeTabPage(string title, string accessibleName)
        {
            return new TabPage(title)
            {
                AccessibleName = accessibleName,
                Name = accessibleName,
                BackColor = UiStyles.FormBack,
                UseVisualStyleBackColor = false,
                Padding = new Padding(0)
            };
        }

        /// <summary>右侧 2×2 等分卡片网格：四张卡同尺寸，宽/高比落在布局自检 0.4–2.0 内。</summary>
        private static TableLayoutPanel BuildCardGrid(string accessibleName,
            System.Windows.Forms.Control topLeft, System.Windows.Forms.Control topRight,
            System.Windows.Forms.Control bottomLeft, System.Windows.Forms.Control bottomRight)
        {
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            grid.AccessibleName = accessibleName;
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            grid.Controls.Add(topLeft, 0, 0);
            grid.Controls.Add(topRight, 1, 0);
            grid.Controls.Add(bottomLeft, 0, 1);
            grid.Controls.Add(bottomRight, 1, 1);
            return grid;
        }

        /// <summary>
        /// 卡片 步进实时（主视野左上，默认可见）：目标 / 实际 / 偏差 / 速度 / 电流 / 状态字 / 错误码 / 使能 /
        /// 模式 / 反馈性质 / 从站。全部直接取 PDO 过程映像字段，不做角度反算；
        /// 没映射进 PDO 的量如实写「未映射」，不拿 0 冒充真值。
        /// </summary>
        private System.Windows.Forms.Control BuildStepLiveCard()
        {
            CardPanel card = UiStyles.MakeCard("步进实时", "cardStepLive");
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 12,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "stepLiveGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 11; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            grid.Controls.Add(UiStyles.MakeStat("目标位置 0x607A (counts)", out _pdoTargetPosLabel), 0, 0);
            _pdoTargetPosLabel.AccessibleName = "lblPdoTargetPosition";
            grid.Controls.Add(UiStyles.MakeStat("实际位置 0x6064 (counts)", out _pdoActualPosLabel), 0, 1);
            _pdoActualPosLabel.AccessibleName = "lblPdoActualPosition";
            grid.Controls.Add(UiStyles.MakeStat("位置偏差 (counts)", out _followErrorLabel), 0, 2);
            _followErrorLabel.AccessibleName = "lblFollowError";
            grid.Controls.Add(UiStyles.MakeStat("实际速度 0x606C (counts/s)", out _stepVelocityLabel), 0, 3);
            _stepVelocityLabel.AccessibleName = "lblStepVelocity";
            grid.Controls.Add(UiStyles.MakeStat("电流 / 力矩 0x6077", out _stepTorqueLabel), 0, 4);
            _stepTorqueLabel.AccessibleName = "lblStepTorque";
            grid.Controls.Add(UiStyles.MakeStat("状态字 0x6041 (hex)", out _pdoStatusWordLabel), 0, 5);
            _pdoStatusWordLabel.AccessibleName = "lblPdoStatusWord";
            grid.Controls.Add(UiStyles.MakeStat("错误码 0x603F (hex)", out _pdoErrorCodeLabel), 0, 6);
            _pdoErrorCodeLabel.AccessibleName = "lblPdoErrorCode";
            grid.Controls.Add(UiStyles.MakeStat("使能状态", out _stepEnableLabel), 0, 7);
            _stepEnableLabel.AccessibleName = "lblStepEnable";
            grid.Controls.Add(UiStyles.MakeStat("运行模式 0x6061", out _pdoModeLabel), 0, 8);
            _pdoModeLabel.AccessibleName = "lblPdoMode";
            grid.Controls.Add(UiStyles.MakeStat("位置反馈", out _stepFeedbackLabel), 0, 9);
            _stepFeedbackLabel.AccessibleName = "lblStepFeedback";
            grid.Controls.Add(UiStyles.MakeStat("步进从站", out _stepSlaveLabel), 0, 10);
            _stepSlaveLabel.AccessibleName = "lblStepSlave";

            Label hint = UiStyles.MakeHint(
                "位置偏差 = 目标 − 实际；0x6077 未映射进 PDO，电流/力矩无真值；0x606C 为幅值口径（不带符号）。", 8.5f);
            hint.AccessibleName = "lblStepLiveHint";
            hint.Name = "lblStepLiveHint";
            grid.Controls.Add(hint, 0, 11);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>
        /// 卡片 当前状态（主视野，原始计数口径）：关节绝对位置 / 相对零点 / 软限位。
        /// 角度类读数与换算系数不留在主视野，统一收进「参数与换算」页。
        /// </summary>
        private System.Windows.Forms.Control BuildCurrentStateCard()
        {
            CardPanel card = UiStyles.MakeCard("当前状态（counts）", "cardCurrent");
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "currentGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 3; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            grid.Controls.Add(UiStyles.MakeStat("关节位置 (counts)", out _armPositionLabel), 0, 0);
            _armPositionLabel.AccessibleName = "lblArmPosition";
            grid.Controls.Add(UiStyles.MakeStat("相对零点 (counts)", out _armOffsetLabel), 0, 1);
            _armOffsetLabel.AccessibleName = "lblArmOffset";
            grid.Controls.Add(UiStyles.MakeStat("软限位", out _armLimitStateLabel), 0, 2);
            _armLimitStateLabel.AccessibleName = "lblArmLimitState";

            Label hint = UiStyles.MakeHint("角度读数、换算系数、PID 与限位标定都在「参数与换算」页。", 8.5f);
            hint.AccessibleName = "lblCurrentHint";
            hint.Name = "lblCurrentHint";
            grid.Controls.Add(hint, 0, 3);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>
        /// 卡片 总线与采样：WKC / PDO 周期 / 从站在线 / 主站实测状态 / 链路 / 端口 / RT 周期 / 采样时刻。
        /// 全部取主站实测快照与遥测，总线量不再和步进量混在一张卡里。
        /// </summary>
        private System.Windows.Forms.Control BuildPdoCard()
        {
            CardPanel card = UiStyles.MakeCard("总线与采样", "cardPdo");
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 9,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "pdoGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 8; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            grid.Controls.Add(UiStyles.MakeStat("WKC 实际 / 期望", out _busWkcLabel), 0, 0);
            _busWkcLabel.AccessibleName = "lblBusWkc";
            grid.Controls.Add(UiStyles.MakeStat("PDO 周期计数", out _busCycleCountLabel), 0, 1);
            _busCycleCountLabel.AccessibleName = "lblBusCycleCount";
            grid.Controls.Add(UiStyles.MakeStat("从站在线", out _busSlavesLabel), 0, 2);
            _busSlavesLabel.AccessibleName = "lblBusSlaves";
            grid.Controls.Add(UiStyles.MakeStat("主站状态", out _busMasterLabel), 0, 3);
            _busMasterLabel.AccessibleName = "lblBusMaster";
            grid.Controls.Add(UiStyles.MakeStat("链路状态", out _busLinkLabel), 0, 4);
            _busLinkLabel.AccessibleName = "lblBusLink";
            grid.Controls.Add(UiStyles.MakeStat("端口 主 / 副", out _busPortLabel), 0, 5);
            _busPortLabel.AccessibleName = "lblBusPort";
            grid.Controls.Add(UiStyles.MakeStat("RT 周期", out _busRtLabel), 0, 6);
            _busRtLabel.AccessibleName = "lblBusRt";
            grid.Controls.Add(UiStyles.MakeStat("采样时刻", out _sampleTimeLabel), 0, 7);
            _sampleTimeLabel.AccessibleName = "lblSampleTime";

            Label hint = UiStyles.MakeHint(
                "主站状态 / 链路 / 端口取主站实测快照，不按引擎状态猜；采样陈旧 >1 s 标橙。", 8.5f);
            hint.AccessibleName = "lblBusHint";
            hint.Name = "lblBusHint";
            grid.Controls.Add(hint, 0, 8);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>卡片 杆角度图（参数与换算页）：单表盘（6 点钟下垂 0°、12 点钟倒立 180°，顶部绿弧 = 倒立目标）。</summary>
        private System.Windows.Forms.Control BuildDialCard()
        {
            CardPanel card = UiStyles.MakeCard("杆角度", "cardDial");
            _pendulumDial = new PendulumDialView { Dock = DockStyle.Fill, Margin = new Padding(0) };
            card.Controls.Add(_pendulumDial);
            return card;
        }

        /// <summary>
        /// 卡片 角度读数（参数与换算页）：θ / θ̇ / 接近倒立 / CH1·CH2 原始计数 / CH1 频率。
        /// 角度类显示只在这一页出现，不占主视野。
        /// </summary>
        private System.Windows.Forms.Control BuildAngleCard()
        {
            CardPanel card = UiStyles.MakeCard("角度读数", "cardAngle");
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 7,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "angleGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 6; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            grid.Controls.Add(UiStyles.MakeStat("杆角 θ (°)", out _thetaLabel), 0, 0);
            _thetaLabel.AccessibleName = "lblTheta";
            grid.Controls.Add(UiStyles.MakeStat("杆角速度 θ̇ (°/s)", out _omegaLabel), 0, 1);
            _omegaLabel.AccessibleName = "lblOmega";
            grid.Controls.Add(UiStyles.MakeStat("接近倒立", out _nearUprightLabel), 0, 2);
            _nearUprightLabel.AccessibleName = "lblNearUpright";
            grid.Controls.Add(UiStyles.MakeStat("CH1 原始计数", out _pendulumCountLabel), 0, 3);
            _pendulumCountLabel.AccessibleName = "lblPendulumCount";
            grid.Controls.Add(UiStyles.MakeStat("CH2 原始计数", out _pendulumCountCh2Label), 0, 4);
            _pendulumCountCh2Label.AccessibleName = "lblPendulumCountCh2";
            grid.Controls.Add(UiStyles.MakeStat("CH1 频率 (Hz)", out _pendulumFreqLabel), 0, 5);
            _pendulumFreqLabel.AccessibleName = "lblPendulumFreqCh1";

            Label hint = UiStyles.MakeHint(
                "CH1/CH2 是 GCAN 计数切片原值，不换算；频率计只有 GC1502 提供，GC1602 如实显示未提供。", 8.5f);
            hint.AccessibleName = "lblAngleHint";
            hint.Name = "lblAngleHint";
            grid.Controls.Add(hint, 0, 6);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>
        /// 卡片④ PID 参数：外环 Ka / Kad / Kai + 能量泵 k_e / 幅度 / 频率 / 相位 + 内环调参入口。
        /// 外环与泵参数直接编辑；内环 Kpφ / Kiφ / Kdφ 点本卡「PID 调参…」编辑。
        /// </summary>
        private System.Windows.Forms.Control BuildPidCard()
        {
            CardPanel card = UiStyles.MakeCard("PID 参数", "cardPid");
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 6,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "pidGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            for (int i = 0; i < 4; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 58f));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            PumpParameters defaultPump = PumpParameters.CreateDefault();
            PidGains defaultGains = PidGains.CreateDefault();

            // 增益框统一 5 位小数（与内环调参对话框、CLI 增益表一致）：Ka=500.00000 / Kad=55.00000 /
            // Kai=0.00000 / k_e=1.00000。3 位以下会把 0.0009 显示成 0.001，SetNumber 回填时还会按
            // DecimalPlaces 取整，用户改同卡其它字段就把取整值写回控制层。
            _kpBox = UiStyles.MakeNumber((decimal)defaultGains.Ka, 0m, 100000m, 5);
            _kpBox.AccessibleName = "numPidKp";
            _kiBox = UiStyles.MakeNumber((decimal)defaultGains.Kad, 0m, 100000m, 5);
            _kiBox.AccessibleName = "numPidKi";
            _kdBox = UiStyles.MakeNumber((decimal)defaultGains.Kai, 0m, 100000m, 5);
            _kdBox.AccessibleName = "numPidKd";
            _keBox = UiStyles.MakeNumber((decimal)defaultPump.Ke, 0.001m, 1000m, 5);
            _keBox.AccessibleName = "numPumpKe";
            _pumpAmpBox = UiStyles.MakeNumber((decimal)defaultPump.PumpAmpDeg, 0m, 180m, 1);
            _pumpAmpBox.AccessibleName = "numPumpAmp";
            _pumpFreqBox = UiStyles.MakeNumber((decimal)defaultPump.PumpHz, 0.1m, 10m, 2);
            _pumpFreqBox.AccessibleName = "numPumpFreq";
            _pumpPhaseBox = UiStyles.MakeNumber((decimal)defaultPump.PhaseOffsetDeg, 0m, 360m, 1);
            _pumpPhaseBox.AccessibleName = "numPumpPhase";

            _kpBox.ValueChanged += PidParamChanged;
            _kiBox.ValueChanged += PidParamChanged;
            _kdBox.ValueChanged += PidParamChanged;
            _keBox.ValueChanged += PumpParamChanged;
            _pumpAmpBox.ValueChanged += PumpParamChanged;
            _pumpFreqBox.ValueChanged += PumpParamChanged;
            _pumpPhaseBox.ValueChanged += PumpParamChanged;

            _hints.SetToolTip(_kpBox, "Ka 必须大于 g/l ≈ 196.2，否则维持不住倒立。");

            grid.Controls.Add(UiStyles.MakeLabeledField("Ka 杆角", _kpBox), 0, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("Kad 杆角速度", _kiBox), 1, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("Kai 杆角积分", _kdBox), 0, 1);
            grid.Controls.Add(UiStyles.MakeLabeledField("泵增益 k_e", _keBox), 1, 1);
            grid.Controls.Add(UiStyles.MakeLabeledField("泵幅度 (°)", _pumpAmpBox), 0, 2);
            grid.Controls.Add(UiStyles.MakeLabeledField("泵频 (Hz)", _pumpFreqBox), 1, 2);
            grid.Controls.Add(UiStyles.MakeLabeledField("相位偏移 (°)", _pumpPhaseBox), 0, 3);

            _pumpStatusLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "已下发 —",
                Font = UiStyles.UiFont(8.5f),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = Color.Transparent,
                Margin = new Padding(4, 20, 4, 2)
            };
            _pumpStatusLabel.AccessibleName = "lblPumpStatus";
            grid.Controls.Add(_pumpStatusLabel, 1, 3);

            _pidDialogButton = MakeRailButton("PID 调参…", "btnPidTuning", PidTuningClicked, false);
            grid.Controls.Add(_pidDialogButton, 0, 4);

            Label hint = UiStyles.MakeHint("", 8.5f);
            hint.AccessibleName = "lblPidHint";
            grid.Controls.Add(hint, 0, 5);
            grid.SetColumnSpan(hint, 2);
            card.Controls.Add(grid);
            return card;
        }

        /// <summary>
        /// 卡片⑤ 设备参数 / 软限位与标定：设备换算（杆每圈 / 细分 / 每圈计数）+ 四项原始计数操作
        /// （设置 0 点、设置左右软限位、一圈标定）。软限位只由用户在这张卡里手动采集。
        /// 全卡唯一口径 = 原始 0x6064 计数；度 / 圈只在控制层内部用，不在这里显示。
        /// </summary>
        private System.Windows.Forms.Control BuildDeviceCard()
        {
            CardPanel card = UiStyles.MakeCard("设备参数 / 软限位", "cardDevice");
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 8,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "deviceGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 58f));   // 杆编码器 / 细分
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 58f));   // 每圈计数 / 步进换算
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, BUTTON_ROW_HEIGHT));   // 0 点
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, BUTTON_ROW_HEIGHT));   // 左软限位
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, BUTTON_ROW_HEIGHT));   // 右软限位
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, BUTTON_ROW_HEIGHT));   // 一圈标定
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));                 // 当前 0x6064
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));                 // 状态 + 安全阈值

            _armCprConvBox = UiStyles.MakeNumber(DEFAULT_ARM_COUNTS_PER_REV, 1m, 100000000m, 0);
            _armCprConvBox.AccessibleName = "numArmCountsPerRev";
            _armCprConvBox.ValueChanged += ArmCprConvChanged;

            _pendulumCprBox = UiStyles.MakeNumber(2400m, 0m, 10000000m, 3);
            _pendulumCprBox.AccessibleName = "numPendulumCpr";
            _pendulumCprBox.ValueChanged += PendulumCprChanged;

            _microStepBox = UiStyles.MakeNumber(DEFAULT_ARM_MICRO_STEPS, 1m, 2000m, 0);
            _microStepBox.AccessibleName = "numMicroSteps";
            _microStepBox.ValueChanged += MicroStepChanged;

            _stepCountsLabel = UiStyles.MakeMonoLabel("200 × 50 = 10,000 counts/圈", 10f);
            _stepCountsLabel.AccessibleName = "lblStepCountsPerRev";

            // ---- 标定与软限位：左列按钮取当前 0x6064，右列原始计数框可直接手输 ----
            _setArmZeroButton = MakeRailButton("设置 0 点", "btnSetArmZero", SetArmZeroClicked, true);

            _setLeftLimitButton = MakeRailButton("设置左限位", "btnSetLeftLimit", SetLeftLimitClicked, false);
            _setRightLimitButton = MakeRailButton("设置右限位", "btnSetRightLimit", SetRightLimitClicked, false);

            _armZeroCountBox = UiStyles.MakeNumber(0m, int.MinValue, int.MaxValue, 0);
            _armZeroCountBox.AccessibleName = "numArmZeroCount";
            _armZeroCountBox.Margin = new Padding(0, 4, 0, 4);
            _armZeroCountBox.ValueChanged += ArmZeroCountChanged;

            _limitMinCountsBox = UiStyles.MakeNumber(0m, int.MinValue, int.MaxValue, 0);
            _limitMinCountsBox.AccessibleName = "numLimitMinCounts";
            _limitMinCountsBox.Margin = new Padding(0, 4, 0, 4);
            _limitMinCountsBox.ValueChanged += LimitCountsChanged;

            _limitMaxCountsBox = UiStyles.MakeNumber(0m, int.MinValue, int.MaxValue, 0);
            _limitMaxCountsBox.AccessibleName = "numLimitMaxCounts";
            _limitMaxCountsBox.Margin = new Padding(0, 4, 0, 4);
            _limitMaxCountsBox.ValueChanged += LimitCountsChanged;

            _armCalibrateButton = MakeRailButton("一圈标定", "btnArmCalibrate", ArmCalibrateClicked, false);

            _armCalibrateCountLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = UiStyles.MonoFont(10f, FontStyle.Bold),
                ForeColor = UiStyles.ValueText,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 0, 6, 0)
            };
            _armCalibrateCountLabel.AccessibleName = "lblArmCalibrateCount";

            grid.Controls.Add(UiStyles.MakeLabeledField("杆编码器 (counts/圈)", _pendulumCprBox), 0, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("细分（200 步/圈）", _microStepBox), 1, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("每圈计数", _armCprConvBox), 0, 1);
            grid.Controls.Add(UiStyles.MakeLabeledField("步进一圈换算", _stepCountsLabel), 1, 1);
            grid.Controls.Add(_setArmZeroButton, 0, 2);
            grid.Controls.Add(_armZeroCountBox, 1, 2);
            grid.Controls.Add(_setLeftLimitButton, 0, 3);
            grid.Controls.Add(_limitMinCountsBox, 1, 3);
            grid.Controls.Add(_setRightLimitButton, 0, 4);
            grid.Controls.Add(_limitMaxCountsBox, 1, 4);
            grid.Controls.Add(_armCalibrateButton, 0, 5);
            grid.Controls.Add(_armCalibrateCountLabel, 1, 5);

            grid.Controls.Add(UiStyles.MakeReadout("当前 0x6064", 66, out _limitCurrentLabel), 0, 6);
            _limitCurrentLabel.AccessibleName = "lblLimitCurrent";
            _limitCurrentLabel.Name = "lblLimitCurrent";
            grid.SetColumnSpan(grid.GetControlFromPosition(0, 6), 2);

            TableLayoutPanel footer = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0, 2, 0, 0),
                BackColor = Color.Transparent
            };
            footer.AccessibleName = "deviceFooter";
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));
            footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            _calibrationHintLabel = UiStyles.MakeHint("", 8.5f);
            _calibrationHintLabel.AccessibleName = "lblCalibrationHint";
            _calibrationHintLabel.Name = "lblCalibrationHint";
            footer.Controls.Add(_calibrationHintLabel, 0, 0);

            _safetyLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "安全阈值 —",
                Font = UiStyles.UiFont(8.5f),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 2, 3, 0)
            };
            _safetyLabel.AccessibleName = "lblSafetySummary";
            footer.Controls.Add(_safetyLabel, 0, 1);

            grid.Controls.Add(footer, 0, 7);
            grid.SetColumnSpan(footer, 2);
            card.Controls.Add(grid);
            return card;
        }

        /// <summary>卡片⑥ 运行日志：圆角卡片内嵌 RichTextBox，横向滚动不折行，按级别逐行着色。</summary>
        private System.Windows.Forms.Control BuildLogCard()
        {
            CardPanel card = UiStyles.MakeCard("运行日志", "cardLog");
            _logBox = new RichTextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                ForeColor = UiStyles.GroupText,
                Font = UiStyles.MonoFont(10f),
                WordWrap = false,
                ScrollBars = RichTextBoxScrollBars.Both,
                DetectUrls = false,
                HideSelection = false,
                AccessibleName = "logBox"
            };
            card.Controls.Add(_logBox);
            return card;
        }
    }
}
