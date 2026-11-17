using System;
using System.Drawing;
using System.Windows.Forms;
using Panasonic_ConveyorSync.Ui;

namespace Panasonic_ConveyorSync
{
    /// <summary>
    /// 主界面布局（partial）：1280×900 固定稿。
    /// 左栏 200px 三张卡：操作 / 状态 / 运行日志；
    /// 右侧 3 列 × 3 行：轴总览（2×2）、物料跟踪（1×2）、传送带可视化、主轴源、报警诊断。
    /// 一行都不碰控制层：所有控件只由 MainForm / MainForm.Logic 的刷新方法喂值。
    /// </summary>
    public partial class MainForm : Form
    {
        private const int LEFT_RAIL_WIDTH = 206;

        private ToolTip _hints;

        // ---------------------------------------------------------------- 根布局

        private void BuildUi()
        {
            Text = "松下 A6 传送带主从同步 + 物料跟踪  by Darra EtherCAT SDK";
            BackColor = UiStyles.FormBack;
            Font = UiStyles.UiFont(UiStyles.SizeBody);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            _hints = new ToolTip();

            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(6, 6, 6, 6),
                BackColor = UiStyles.FormBack
            };
            root.AccessibleName = "rootLayout";
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LEFT_RAIL_WIDTH + 6f));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Controls.Add(root);

            root.Controls.Add(BuildLeftColumn(), 0, 0);
            root.Controls.Add(BuildCardGrid(), 1, 0);

            DpiLock.ApplyDesignSize(this);
        }

        // ---------------------------------------------------------------- 左栏

        private System.Windows.Forms.Control BuildLeftColumn()
        {
            TableLayoutPanel column = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Margin = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            column.AccessibleName = "leftColumn";
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 196f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 300f));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildStatusCard(), 0, 1);
            column.Controls.Add(BuildLogCard(), 0, 2);
            return column;
        }

        /// <summary>
        /// 「操作」卡片：连接 / 全部使能 / 全部急停 / 全部复位，2 列排布，同卡同宽 80×26。
        /// 全局按钮包在 grpGlobal 内，断线时整块禁用；连接/断开保持可用。
        /// </summary>
        private System.Windows.Forms.Control BuildOperationCard()
        {
            CardPanel card = UiStyles.MakeCard("操作", "cardOperation");

            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 4,
                Margin = new Padding(0),
                Padding = new Padding(2, 0, 2, 0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = "operationBody";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 50f));

            btnConnect = RailButton("连接", "btnConnect", true, 80);
            btnDisconnect = RailButton("断开", "btnDisconnect", false, 80);
            btnDisconnect.Enabled = false;
            _hints.SetToolTip(btnConnect, "连接总线：DENI 身份预检 → 进 OP。连接后不自动使能。");
            _hints.SetToolTip(btnDisconnect, "断开：停同步 → 断 EtherCAT → 释放界面状态。");
            body.Controls.Add(btnConnect, 0, 0);
            body.Controls.Add(btnDisconnect, 1, 0);

            TableLayoutPanel global = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            global.AccessibleName = "globalControls";
            global.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            global.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            global.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            global.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            grpGlobal = global;
            grpGlobal.Enabled = false;

            btnAllEnable = RailButton("全部使能", "btnAllEnable", false, 80);
            btnAllDisable = UiStyles.MakeDangerButton("全部急停", null, UiStyles.SizeBody);
            btnAllDisable.AccessibleName = "btnAllDisable";
            btnAllDisable.Dock = DockStyle.None;
            btnAllDisable.Anchor = AnchorStyles.None;
            btnAllDisable.Size = new Size(80, 26);
            btnAllDisable.Margin = new Padding(3, 3, 3, 3);
            btnAllFaultReset = RailButton("全部复位", "btnAllFaultReset", false, 80);
            _hints.SetToolTip(btnAllEnable, "全部使能：作用于勾选轴；未勾选 = 全部轴。");
            _hints.SetToolTip(btnAllDisable, "全部去使能（急停）：立即停同步 + 全轴松开，任何时候都可点。");
            _hints.SetToolTip(btnAllFaultReset, "全部故障复位：清勾选轴（未勾选 = 全部）的驱动故障锁存。");

            global.Controls.Add(btnAllEnable, 0, 0);
            global.Controls.Add(btnAllDisable, 1, 0);
            global.Controls.Add(btnAllFaultReset, 0, 1);
            body.Controls.Add(global, 0, 1);
            body.SetColumnSpan(global, 2);
            body.SetRowSpan(global, 2);

            Label hint = UiStyles.MakeHint(
                "报警闭锁时先「报警复位」。\r\n全局按钮作用于勾选轴，未勾选 = 全部轴。",
                UiStyles.SizeSmall);
            body.Controls.Add(hint, 0, 3);
            body.SetColumnSpan(hint, 2);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「状态」卡片：总线 / 轴数 / 模式 / 操作摘要，行高 22px。</summary>
        private System.Windows.Forms.Control BuildStatusCard()
        {
            CardPanel card = UiStyles.MakeCard("状态", "cardStatus");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 22, 22, 40, 0);
            body.AccessibleName = "statusBody";

            lblStatus = null;
            body.Controls.Add(UiStyles.MakeReadout("总线", 30, out lblStatus), 0, 0);
            lblStatus.AccessibleName = "lblStatus";
            lblStatus.Text = "未连接";
            lblStatus.ForeColor = Color.Gray;
            lblStatus.Font = UiStyles.MonoFont(UiStyles.SizeBody, FontStyle.Bold);

            lblAxisCount = null;
            body.Controls.Add(UiStyles.MakeReadout("轴数", 30, out lblAxisCount), 0, 1);
            lblAxisCount.AccessibleName = "lblAxisCount";
            lblAxisCount.Text = "-";
            lblAxisCount.ForeColor = Color.DimGray;
            lblAxisCount.Font = UiStyles.MonoFont(UiStyles.SizeBody, FontStyle.Bold);

            lblMode = new Label
            {
                Dock = DockStyle.Fill,
                Text = "模式: CSP 周期同步位置 (Mode=8) 主从同步",
                Font = UiStyles.UiFont(UiStyles.SizeSmall),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 2, 2, 2)
            };
            lblMode.AccessibleName = "lblMode";
            body.Controls.Add(lblMode, 0, 2);

            Label hint = UiStyles.MakeHint(
                "主从同步：从轴目标 = 基准 + 主轴位置 × 齿比 + 相位。\r\n" +
                "齿比 1:1 = 同步；齿比 ≠ 1 = 电子齿轮。\r\n" +
                "物料跟踪用 Touch Probe 捕获上升沿，再按飞行抓取窗口对齐。",
                UiStyles.SizeSmall);
            body.Controls.Add(hint, 0, 3);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「运行日志」卡片：等宽、不折行、可横向滚动。</summary>
        private System.Windows.Forms.Control BuildLogCard()
        {
            CardPanel card = UiStyles.MakeCard("运行日志", "cardLog");

            txtLog = new RichTextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                ForeColor = UiStyles.GroupText,
                Font = UiStyles.MonoFont(UiStyles.SizeBody),
                WordWrap = false,
                ScrollBars = RichTextBoxScrollBars.Both,
                DetectUrls = false,
                HideSelection = false,
                AccessibleName = "logBox"
            };
            card.Controls.Add(txtLog);
            return card;
        }

        // ---------------------------------------------------------------- 右侧卡片网格

        private System.Windows.Forms.Control BuildCardGrid()
        {
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 3,
                Margin = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            grid.AccessibleName = "cardGrid";
            for (int i = 0; i < 3; i++)
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
            for (int i = 0; i < 3; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 33.3333f));

            System.Windows.Forms.Control axesCard = BuildAxesCard();
            grid.Controls.Add(axesCard, 0, 0);
            grid.SetColumnSpan(axesCard, 2);
            grid.SetRowSpan(axesCard, 2);

            System.Windows.Forms.Control trackCard = BuildTrackCard();
            grid.Controls.Add(trackCard, 2, 0);
            grid.SetRowSpan(trackCard, 2);

            grid.Controls.Add(BuildConveyorCard(), 0, 2);
            grid.Controls.Add(BuildMasterCard(), 1, 2);
            grid.Controls.Add(BuildAlarmCard(), 2, 2);
            return grid;
        }

        /// <summary>「轴总览」卡片：11 列实时数据表，本质横向视图，占 2×2 格（卡片本身 ≈1.2:1）。</summary>
        private System.Windows.Forms.Control BuildAxesCard()
        {
            CardPanel card = UiStyles.MakeCard("轴总览（实时）", "cardAxes");

            gridAxes = new DataGridView
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                AccessibleName = "gridAxes",
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
                MultiSelect = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                GridColor = UiStyles.GridLine,
                RowTemplate = { Height = 22 }
            };
            StyleGrid(gridAxes);
            _hints.SetToolTip(gridAxes, "双击「齿比 / 相位」列可改；勾选「选」列指定全局操作目标，未勾选 = 全部；出问题的轴整行标红。");
            card.Controls.Add(gridAxes);
            return card;
        }

        /// <summary>「物料跟踪」卡片：物料队列 + 抓取设置，纵向长卡（1×2 格）。</summary>
        private System.Windows.Forms.Control BuildTrackCard()
        {
            CardPanel card = UiStyles.MakeCard("物料跟踪", "cardTrack");
            grpTrack = card;
            grpTrack.Enabled = false;

            TableLayoutPanel body = UiStyles.MakeFixedGrid(2, 0, 32, 46, 46, 46, 24);
            body.AccessibleName = "trackBody";

            gridProducts = new DataGridView
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 4),
                AccessibleName = "gridProducts",
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                MultiSelect = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                GridColor = UiStyles.GridLine,
                RowTemplate = { Height = 22 }
            };
            StyleGrid(gridProducts);
            body.Controls.Add(gridProducts, 0, 0);
            body.SetColumnSpan(gridProducts, 2);

            // 物料按钮：3 列固定 104px，按钮 98×26，同卡同宽同高。
            TableLayoutPanel productButtons = new TableLayoutPanel
            {
                ColumnCount = 3,
                RowCount = 1,
                Size = new Size(258, 32),
                Anchor = AnchorStyles.None,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            productButtons.AccessibleName = "productButtons";
            for (int i = 0; i < 3; i++)
                productButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            productButtons.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));

            btnInjectProduct = RailButton("注入物料", "btnInjectProduct", false, 80);
            btnArmProbe = RailButton("武装触发", "btnArmProbe", false, 80);
            btnClearProducts = RailButton("清空物料", "btnClearProducts", false, 80);
            _hints.SetToolTip(btnInjectProduct, "按当前主轴位置登记一件物料（连接后才生效）。");
            _hints.SetToolTip(btnArmProbe, "武装 Touch Probe probe1 上升沿捕获，等待光电触发。");
            _hints.SetToolTip(btnClearProducts, "清空物料队列与跟踪状态。");
            productButtons.Controls.Add(btnInjectProduct, 0, 0);
            productButtons.Controls.Add(btnArmProbe, 1, 0);
            productButtons.Controls.Add(btnClearProducts, 2, 0);
            body.Controls.Add(productButtons, 0, 1);
            body.SetColumnSpan(productButtons, 2);

            numZoneFrom = UiStyles.MakeNumber(180m, 0m, 100000m, 1);
            numZoneFrom.AccessibleName = "numZoneFrom";
            numZoneTo = UiStyles.MakeNumber(260m, 0m, 100000m, 1);
            numZoneTo.AccessibleName = "numZoneTo";
            _hints.SetToolTip(numZoneFrom, "抓取区起点（主轴角度 °）。进入该区间的物料高亮。");
            _hints.SetToolTip(numZoneTo, "抓取区终点（主轴角度 °）。");
            body.Controls.Add(UiStyles.MakeLabeledField("抓取区起 (°)", numZoneFrom), 0, 2);
            body.Controls.Add(UiStyles.MakeLabeledField("抓取区止 (°)", numZoneTo), 1, 2);

            cboPickAxis = UiStyles.MakeCombo(null, "cboPickAxis");
            cboCaptureSrc = UiStyles.MakeCombo(null, "cboCaptureSrc");
            cboCaptureSrc.Items.AddRange(new object[] { "Touch Probe (EXT1 锁存)", "数字输入 DI (0x60FD)" });
            cboCaptureSrc.SelectedIndex = 0;
            _hints.SetToolTip(cboPickAxis, "执行飞行抓取的轴；选「(无)」只跟踪不抓取。");
            _hints.SetToolTip(cboCaptureSrc, "光电接收方式：Touch Probe 硬件锁存，或 0x60FD 的普通数字输入位。");
            body.Controls.Add(UiStyles.MakeLabeledField("抓取轴", cboPickAxis), 0, 3);
            body.Controls.Add(UiStyles.MakeLabeledField("捕获源", cboCaptureSrc), 1, 3);

            body.Controls.Add(BuildDemoField(), 0, 4);
            numDiBit = UiStyles.MakeNumber(0m, 0m, 31m, 0);
            numDiBit.AccessibleName = "numDiBit";
            lblDiBit = null;
            body.Controls.Add(UiStyles.MakeLabeledField("DI 位 (0x60FD)", numDiBit, out lblDiBit), 1, 4);
            lblDiBit.AccessibleName = "lblDiBit";

            Label hint = UiStyles.MakeHint("黄色 = 抓取区；红色指针 = 抓取轴。", UiStyles.SizeSmall);
            body.Controls.Add(hint, 0, 5);
            body.SetColumnSpan(hint, 2);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>演示字段：复选框 + 来料间隔，同一行。</summary>
        private System.Windows.Forms.Control BuildDemoField()
        {
            TableLayoutPanel box = UiStyles.MakeGrid(1, 2);
            box.RowStyles[0] = new RowStyle(SizeType.Absolute, 15f);
            box.RowStyles[1] = new RowStyle(SizeType.Absolute, 28f);
            box.Margin = new Padding(4, 3, 4, 3);
            box.AccessibleName = "demoField";

            Label caption = UiStyles.FieldCaption("演示: 自动来料 / 间隔 (°)");
            caption.Margin = new Padding(0);
            box.Controls.Add(caption, 0, 0);

            TableLayoutPanel row = UiStyles.MakeGrid(2, 1);
            row.Margin = new Padding(0);
            row.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100f);
            row.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 56f);
            row.AccessibleName = "demoRow";

            chkDemo = new CheckBox
            {
                Dock = DockStyle.Fill,
                Text = "开",
                Font = UiStyles.UiFont(UiStyles.SizeBody),
                Margin = new Padding(0),
                UseMnemonic = false,
                AccessibleName = "chkDemo"
            };
            numDemoInterval = UiStyles.MakeNumber(90m, 5m, 3600m, 0);
            numDemoInterval.AccessibleName = "numDemoInterval";
            _hints.SetToolTip(numDemoInterval, "每隔多少主轴度自动来一件（模拟光电触发，无需真传感器）。");
            row.Controls.Add(chkDemo, 0, 0);
            row.Controls.Add(numDemoInterval, 1, 0);
            box.Controls.Add(row, 0, 1);
            return box;
        }

        /// <summary>「传送带可视化」卡片：横向画布装在 1.2:1 的合规卡片里，不压扁传送带。</summary>
        private System.Windows.Forms.Control BuildConveyorCard()
        {
            CardPanel card = UiStyles.MakeCard("传送带可视化", "cardConveyor");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 0, 22);
            body.AccessibleName = "conveyorBody";

            picConveyor = new PictureBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                BackColor = Color.White,
                TabStop = false,
                AccessibleName = "conveyorCanvas"
            };
            body.Controls.Add(picConveyor, 0, 0);

            Label legend = new Label
            {
                Dock = DockStyle.Fill,
                Text = "物料随主轴推进；黄色高亮 = 抓取区；红色指针 = 抓取轴",
                Font = UiStyles.UiFont(UiStyles.SizeSmall),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 0, 2, 0)
            };
            body.Controls.Add(legend, 0, 1);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「主轴源」卡片：虚拟/编码器主轴 + 速度 + 同步/点动按钮，按钮列 110×26。</summary>
        private System.Windows.Forms.Control BuildMasterCard()
        {
            CardPanel card = UiStyles.MakeCard("主轴源", "cardMaster");
            grpMaster = card;
            grpMaster.Enabled = false;

            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 5,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = "masterBody";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            rbVirtual = new RadioButton
            {
                Dock = DockStyle.Fill,
                Text = "虚拟主轴 (速度滑块推进)",
                Checked = true,
                Font = UiStyles.UiFont(UiStyles.SizeBody),
                Margin = new Padding(0),
                UseMnemonic = false,
                AccessibleName = "rbVirtual"
            };
            _hints.SetToolTip(rbVirtual, "虚拟主轴：按下方速度设定在界面内推进主轴位置。");
            body.Controls.Add(rbVirtual, 0, 0);

            TableLayoutPanel encoderRow = UiStyles.MakeGrid(2, 1);
            encoderRow.Margin = new Padding(0);
            encoderRow.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100f);
            encoderRow.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 108f);
            encoderRow.AccessibleName = "encoderRow";

            rbEncoder = new RadioButton
            {
                Dock = DockStyle.Fill,
                Text = "编码器主轴:",
                Font = UiStyles.UiFont(UiStyles.SizeBody),
                Margin = new Padding(0),
                UseMnemonic = false,
                AccessibleName = "rbEncoder"
            };
            _hints.SetToolTip(rbEncoder, "编码器主轴：以所选轴的实际位置作为主轴位置。");
            cboEncoderAxis = UiStyles.MakeCombo(null, "cboEncoderAxis");
            encoderRow.Controls.Add(rbEncoder, 0, 0);
            encoderRow.Controls.Add(cboEncoderAxis, 1, 0);
            body.Controls.Add(encoderRow, 0, 1);

            numMasterSpeed = UiStyles.MakeNumber(1000000m, 1m, 100000000m, 0);
            numMasterSpeed.ThousandsSeparator = true;
            numMasterSpeed.AccessibleName = "numMasterSpeed";
            _hints.SetToolTip(numMasterSpeed, "虚拟主轴速度（脉冲/秒）。编码器主轴模式下由实际位置决定，不可调。");
            body.Controls.Add(UiStyles.MakeLabeledField("速度 (脉冲/秒)", numMasterSpeed), 0, 2);

            lblMasterPos = new Label
            {
                Dock = DockStyle.Fill,
                Text = "主轴位置: -",
                Font = UiStyles.MonoFont(UiStyles.SizeBody, FontStyle.Bold),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 2, 2, 2)
            };
            lblMasterPos.AccessibleName = "lblMasterPos";
            body.Controls.Add(lblMasterPos, 0, 3);

            TableLayoutPanel masterButtons = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            masterButtons.AccessibleName = "masterButtons";
            masterButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 4; i++)
                masterButtons.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            masterButtons.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            btnSyncStart = RailButton("启动同步", "btnSyncStart", true, 80);
            btnSyncStop = RailButton("停止同步", "btnSyncStop", false, 80);
            btnMasterJogRev = RailButton("◀ 主轴-", "btnMasterJogRev", false, 80);
            btnMasterJogFwd = RailButton("主轴+ ▶", "btnMasterJogFwd", false, 80);
            _hints.SetToolTip(btnSyncStart, "启动主从同步：记录基准位置，从轴按齿比 + 相位跟随。");
            _hints.SetToolTip(btnSyncStop, "停止同步：冻结主轴推进，从轴保持当前目标。");
            _hints.SetToolTip(btnMasterJogRev, "按住主轴反向点动。");
            _hints.SetToolTip(btnMasterJogFwd, "按住主轴正向点动。");

            masterButtons.Controls.Add(btnSyncStart, 0, 0);
            masterButtons.Controls.Add(btnSyncStop, 0, 1);
            masterButtons.Controls.Add(btnMasterJogRev, 0, 2);
            masterButtons.Controls.Add(btnMasterJogFwd, 0, 3);
            body.Controls.Add(masterButtons, 1, 0);
            body.SetRowSpan(masterButtons, 5);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「报警 / 诊断」卡片：横幅 + 复位按钮 + 报警列表。</summary>
        private System.Windows.Forms.Control BuildAlarmCard()
        {
            CardPanel card = UiStyles.MakeCard("报警 / 诊断", "cardAlarms");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 94, 0);
            body.AccessibleName = "alarmBody";

            pnlAlarmBanner = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(238, 238, 238),
                BorderStyle = BorderStyle.None,
                Margin = new Padding(0, 0, 0, 6),
                Padding = new Padding(6, 2, 6, 2),
                AccessibleName = "pnlAlarmBanner"
            };
            TableLayoutPanel banner = UiStyles.MakeFixedGrid(1, 0, 22, 32);
            banner.AccessibleName = "alarmBannerBody";

            lblAlarmBanner = new Label
            {
                Dock = DockStyle.Fill,
                Text = "● 未连接",
                Font = UiStyles.UiFont(UiStyles.SizeBody, FontStyle.Bold),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            lblAlarmBanner.AccessibleName = "lblAlarmBanner";

            lblAlarmCount = new Label
            {
                Dock = DockStyle.Fill,
                Text = "激活:0  故障:0  历史:0",
                Font = UiStyles.UiFont(UiStyles.SizeSmall),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            lblAlarmCount.AccessibleName = "lblAlarmCount";

            btnAlarmAck = RailButton("报警复位", "btnAlarmAck", false, 80);
            btnAlarmAck.Enabled = false;
            _hints.SetToolTip(btnAlarmAck, "报警复位：清激活报警并解除组停闭锁；故障未消失会再次置位。");

            TableLayoutPanel ackRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            ackRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            ackRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            ackRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            ackRow.Controls.Add(btnAlarmAck, 0, 0);
            ackRow.AccessibleName = "alarmAckRow";

            banner.Controls.Add(lblAlarmBanner, 0, 0);
            banner.Controls.Add(lblAlarmCount, 0, 1);
            banner.Controls.Add(ackRow, 0, 2);
            pnlAlarmBanner.Controls.Add(banner);
            body.Controls.Add(pnlAlarmBanner, 0, 0);

            gridAlarms = new DataGridView
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                AccessibleName = "gridAlarms",
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                MultiSelect = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                GridColor = UiStyles.GridLine,
                RowTemplate = { Height = 22 }
            };
            StyleGrid(gridAlarms);
            body.Controls.Add(gridAlarms, 0, 1);

            card.Controls.Add(body);
            return card;
        }

        // ---------------------------------------------------------------- 小工具

        private Button RailButton(string text, string accessibleName, bool primary, int width)
        {
            Button button = primary
                ? UiStyles.MakePrimaryButton(text, null, UiStyles.SizeBody)
                : UiStyles.MakeButton(text, Color.Empty, null, Color.Empty, UiStyles.SizeBody);
            button.AccessibleName = accessibleName;
            button.Dock = DockStyle.None;
            button.Anchor = AnchorStyles.None;
            button.Size = new Size(width, 26);
            button.Margin = new Padding(3, 3, 3, 3);
            button.Padding = new Padding(0);
            return button;
        }

        /// <summary>表格统一观感：浅蓝表头、白底、细网格线，选中不抢色。</summary>
        private static void StyleGrid(DataGridView grid)
        {
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle.BackColor = UiStyles.TitleBlueSoft;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = UiStyles.GroupText;
            grid.ColumnHeadersDefaultCellStyle.Font = UiStyles.UiFont(UiStyles.SizeSmall, FontStyle.Bold);
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = UiStyles.TitleBlueSoft;
            grid.DefaultCellStyle.BackColor = Color.White;
            grid.DefaultCellStyle.ForeColor = UiStyles.ValueText;
            grid.DefaultCellStyle.Font = UiStyles.UiFont(UiStyles.SizeBody);
            grid.DefaultCellStyle.SelectionBackColor = UiStyles.TitleBlueSoft;
            grid.DefaultCellStyle.SelectionForeColor = UiStyles.ValueText;
            grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 252, 255);
        }
    }
}
