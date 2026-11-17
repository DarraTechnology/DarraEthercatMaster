using System;
using System.Drawing;
using System.Windows.Forms;
using STF_EC_SyncAxis.Ui;

namespace STF_EC_SyncAxis
{
    /// <summary>
    /// 主界面布局（partial）：1280×900 固定稿。一个卡片 = 一个功能域。
    /// 左栏 200px 三张纵向卡片：操作（连接）/ 全局控制（使能与复位）/ 状态。
    /// 右侧 3 列 × 3 行：虚拟主轴 / 主轴点动与位置 / 报警诊断 / 轴总览（跨 2×2）/ 运行日志（纵向跨 2 行）。
    /// 业务逻辑一行不动：本文件只负责控件树与尺寸，数值仍由 MainForm.cs / Telemetry.cs 的刷新路径喂。
    /// 尺寸口径：按钮高 26px（全窗体一致）、纯文本行 22px、编辑行 30px、卡距 12px。
    /// </summary>
    public partial class MainForm : Form
    {
        private const int LEFT_RAIL_WIDTH = 204;   // 200 卡片 + 4 余量，卡片实宽 192

        // ---------------------------------------------------------------- 控件字段

        // 左栏 · 操作
        private CardPanel cardOperation;
        private Button btnConnect;
        private Button btnDisconnect;

        // 左栏 · 全局控制
        private CardPanel grpGlobal;
        private Button btnAllEnable;
        private Button btnAllDisable;
        private Button btnAllFaultReset;

        // 左栏 · 状态
        private CardPanel cardStatus;
        private Label lblStatus;
        private Label lblAxisCount;
        private Label lblMode;

        // 虚拟主轴
        private CardPanel grpMaster;
        private NumericUpDown numMasterSpeed;
        private NumericUpDown numCycleUs;
        private Button btnSyncStart;
        private Button btnSyncStop;

        // 主轴点动 / 位置
        private CardPanel cardJog;
        private Button btnMasterJogRev;
        private Button btnMasterJogFwd;
        private Label lblMasterPos;
        private Label lblRealizedCycle;

        // 轴总览
        private CardPanel grpOverview;
        private DataGridView gridAxes;

        // 报警 / 诊断
        private CardPanel cardAlarm;
        private Panel pnlAlarmBanner;
        private Label lblAlarmBanner;
        private Label lblAlarmCount;
        private Button btnAlarmAck;
        private DataGridView gridAlarms;

        // 运行日志
        private CardPanel cardLog;
        private TextBox txtLog;

        // ---------------------------------------------------------------- 根布局

        private void BuildLayout()
        {
            Text = "STF-EC 同步轴/电子齿轮  by Darra EtherCAT SDK";
            AutoScaleMode = AutoScaleMode.None;
            Font = UiStyles.UiFont(UiStyles.FontBody);
            BackColor = UiStyles.FormBack;
            ClientSize = new Size(1280, 900);
            MinimumSize = new Size(1180, 860);
            StartPosition = FormStartPosition.CenterScreen;

            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(UiStyles.CardGap / 2, UiStyles.CardGap / 2,
                    UiStyles.CardGap / 2, UiStyles.CardGap / 2),
                BackColor = UiStyles.FormBack
            };
            root.Name = "rootLayout";
            root.AccessibleName = "rootLayout";
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LEFT_RAIL_WIDTH));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Controls.Add(root);

            root.Controls.Add(BuildLeftColumn(), 0, 0);
            root.Controls.Add(BuildCardGrid(), 1, 0);
        }

        // ---------------------------------------------------------------- 左栏

        private System.Windows.Forms.Control BuildLeftColumn()
        {
            TableLayoutPanel column = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            column.Name = "leftColumn";
            column.AccessibleName = "leftColumn";
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 210f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 190f));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildGlobalCard(), 0, 1);
            column.Controls.Add(BuildStatusCard(), 0, 2);

            Label note = UiStyles.MakeHint("连接后同步控制才可用 · 报警闭锁先复位");
            note.Name = "lblRailNote";
            note.Margin = new Padding(8, 2, 4, 0);
            column.Controls.Add(note, 0, 3);
            return column;
        }

        /// <summary>「操作」卡片：连接 / 断开（功能域：会话）。</summary>
        private System.Windows.Forms.Control BuildOperationCard()
        {
            cardOperation = UiStyles.MakeCard("操作", "cardOperation");
            cardOperation.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "operationBody";

            btnConnect = MakeCardButton("连接", "btnConnect", true);
            btnDisconnect = MakeCardButton("断开", "btnDisconnect", false);
            btnDisconnect.Enabled = false;
            UiStyles.SizeButtons(btnConnect, btnDisconnect);

            body.Controls.Add(btnConnect, 0, 0);
            body.Controls.Add(btnDisconnect, 0, 1);

            Label hint = UiStyles.MakeHint("连接读取 EtherCATRestore\\config.deni；同步周期连接前可调。");
            hint.Name = "lblOperationHint";
            body.Controls.Add(hint, 0, 2);

            cardOperation.Controls.Add(body);
            return cardOperation;
        }

        /// <summary>「全局控制」卡片：使能与故障复位（功能域：伺服使能）。</summary>
        private System.Windows.Forms.Control BuildGlobalCard()
        {
            grpGlobal = UiStyles.MakeCard("全局控制", "cardGlobal");
            grpGlobal.Padding = new Padding(10, 28, 10, 10);
            grpGlobal.Enabled = false;

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "globalBody";

            btnAllEnable = MakeCardButton("全部使能", "btnAllEnable", true);
            btnAllDisable = UiStyles.MakeDangerButton("全部去使能(急停)", null);
            btnAllDisable.Name = "btnAllDisable";
            btnAllDisable.AccessibleName = "btnAllDisable";
            btnAllFaultReset = MakeCardButton("全部故障复位", "btnAllFaultReset", false);
            UiStyles.SizeButtons(btnAllEnable, btnAllDisable, btnAllFaultReset);

            body.Controls.Add(btnAllEnable, 0, 0);
            body.Controls.Add(btnAllDisable, 0, 1);
            body.Controls.Add(btnAllFaultReset, 0, 2);

            Label hint = UiStyles.MakeHint("作用于勾选轴；未勾选 = 全部轴。");
            hint.Name = "lblGlobalHint";
            body.Controls.Add(hint, 0, 3);

            grpGlobal.Controls.Add(body);
            return grpGlobal;
        }

        /// <summary>「状态」卡片：总线 / 轴数 / 模式（功能域：会话状态）。</summary>
        private System.Windows.Forms.Control BuildStatusCard()
        {
            cardStatus = UiStyles.MakeCard("状态", "cardStatus");
            cardStatus.Padding = new Padding(10, 28, 10, 10);
            // 窗口拉高时状态卡不再跟着无限变窄：最高 440px，宽高比不低于 0.43。
            cardStatus.MaximumSize = new Size(0, 440);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.RowHeight, UiStyles.RowHeight, UiStyles.RowHeight, 0);
            body.Name = "statusBody";

            body.Controls.Add(UiStyles.MakeReadout("总线", 44, out lblStatus), 0, 0);
            lblStatus.Name = "lblStatus";
            lblStatus.AccessibleName = "lblStatus";
            body.Controls.Add(UiStyles.MakeReadout("轴数", 44, out lblAxisCount), 0, 1);
            lblAxisCount.Name = "lblAxisCount";
            lblAxisCount.AccessibleName = "lblAxisCount";
            body.Controls.Add(UiStyles.MakeReadout("模式", 44, out lblMode), 0, 2);
            lblMode.Name = "lblMode";
            lblMode.AccessibleName = "lblMode";
            lblMode.Text = "CSP (8)";

            Label hint = UiStyles.MakeHint(
                "模式 = CSP 周期同步位置，从站目标位置每周期下发一次。\r\n" +
                "齿比 1:1 = 同一数据点同时映射；齿比 ≠1 = 电子齿轮，从轴目标 = 主轴位移 × 齿比。\r\n" +
                "同步周期在连接前可调（125–10000 µs），连接后锁定；实现周期偏离配置 >1% 会标红。");
            hint.Name = "lblStatusHint";
            body.Controls.Add(hint, 0, 3);

            cardStatus.Controls.Add(body);
            return cardStatus;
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
                Padding = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            grid.Name = "cardGrid";
            grid.AccessibleName = "cardGrid";
            for (int i = 0; i < 3; i++)
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
            for (int i = 0; i < 3; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 33.3333f));

            grid.Controls.Add(BuildMasterCard(), 0, 0);
            grid.Controls.Add(BuildJogCard(), 1, 0);
            grid.Controls.Add(BuildAlarmCard(), 2, 0);

            System.Windows.Forms.Control overview = BuildOverviewCard();
            grid.Controls.Add(overview, 0, 1);
            grid.SetColumnSpan(overview, 2);
            grid.SetRowSpan(overview, 2);

            System.Windows.Forms.Control log = BuildLogCard();
            grid.Controls.Add(log, 2, 1);
            grid.SetRowSpan(log, 2);
            return grid;
        }

        /// <summary>「虚拟主轴」卡片：速度 / 同步周期 + 启动同步 / 停止（功能域：同步运行）。</summary>
        private System.Windows.Forms.Control BuildMasterCard()
        {
            grpMaster = UiStyles.MakeCard("虚拟主轴", "cardMaster");
            grpMaster.Enabled = false;

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.FieldRowHeight, UiStyles.FieldRowHeight,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "masterBody";

            numMasterSpeed = UiStyles.MakeNumber(10000m, 1m, 10000000m, 0);
            numMasterSpeed.Name = "numMasterSpeed";
            numMasterSpeed.AccessibleName = "numMasterSpeed";
            numMasterSpeed.ThousandsSeparator = true;
            body.Controls.Add(UiStyles.MakeFieldRow("主轴速度 (脉冲/秒)", numMasterSpeed), 0, 0);

            numCycleUs = UiStyles.MakeNumber(500m, 125m, 10000m, 0);
            numCycleUs.Name = "numCycleUs";
            numCycleUs.AccessibleName = "numCycleUs";
            numCycleUs.Increment = 25m;
            body.Controls.Add(UiStyles.MakeFieldRow("同步周期 (µs)", numCycleUs), 0, 1);

            btnSyncStart = MakeCardButton("启动同步", "btnSyncStart", true);
            btnSyncStop = MakeCardButton("停止", "btnSyncStop", false);
            UiStyles.SizeButtons(btnSyncStart, btnSyncStop);
            body.Controls.Add(btnSyncStart, 0, 2);
            body.Controls.Add(btnSyncStop, 0, 3);

            Label hint = UiStyles.MakeHint("启动后从轴按齿比跟随主轴；停止保持当前位置，不丢使能。");
            hint.Name = "lblMasterHint";
            body.Controls.Add(hint, 0, 4);

            grpMaster.Controls.Add(body);
            return grpMaster;
        }

        /// <summary>「主轴点动与位置」卡片：主轴位置 / 实现周期 + 按住点动（功能域：主轴手动）。</summary>
        private System.Windows.Forms.Control BuildJogCard()
        {
            cardJog = UiStyles.MakeCard("主轴点动与位置", "cardJog");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.RowHeight, UiStyles.RowHeight,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "jogBody";

            lblMasterPos = new Label
            {
                Dock = DockStyle.Fill,
                Text = "主轴位置: -",
                Font = UiStyles.MonoFont(UiStyles.FontValue, FontStyle.Bold),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 0, 3, 0),
                Name = "lblMasterPos",
                AccessibleName = "lblMasterPos"
            };
            body.Controls.Add(lblMasterPos, 0, 0);

            lblRealizedCycle = new Label
            {
                Dock = DockStyle.Fill,
                Text = "实现周期: -",
                Font = UiStyles.MonoFont(UiStyles.FontValue, FontStyle.Bold),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 0, 3, 0),
                Name = "lblRealizedCycle",
                AccessibleName = "lblRealizedCycle"
            };
            body.Controls.Add(lblRealizedCycle, 0, 1);

            btnMasterJogRev = MakeCardButton("◀ 主轴-", "btnMasterJogRev", false);
            btnMasterJogFwd = MakeCardButton("主轴+ ▶", "btnMasterJogFwd", false);
            UiStyles.SizeButtons(btnMasterJogRev, btnMasterJogFwd);
            body.Controls.Add(btnMasterJogRev, 0, 2);
            body.Controls.Add(btnMasterJogFwd, 0, 3);

            Label hint = UiStyles.MakeHint("按住朝对应方向推主轴，松开即停；报警闭锁期间不响应。");
            hint.Name = "lblJogHint";
            body.Controls.Add(hint, 0, 4);

            cardJog.Controls.Add(body);
            return cardJog;
        }

        /// <summary>「轴总览」卡片：跨 2 列 2 行的近方形卡片，10 列表格有足够横向空间。</summary>
        private System.Windows.Forms.Control BuildOverviewCard()
        {
            grpOverview = UiStyles.MakeCard("轴总览（双击「齿比」列可改）", "cardOverview");
            grpOverview.Padding = new Padding(10, 28, 10, 10);

            gridAxes = new DataGridView
            {
                Dock = DockStyle.Fill,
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
                Font = UiStyles.UiFont(UiStyles.FontCaption),
                Name = "gridAxes",
                AccessibleName = "gridAxes"
            };
            grpOverview.Controls.Add(gridAxes);
            return grpOverview;
        }

        /// <summary>「报警 / 诊断」卡片：横幅 + 报警列表 + 复位按钮（功能域：报警）。</summary>
        private System.Windows.Forms.Control BuildAlarmCard()
        {
            cardAlarm = UiStyles.MakeCard("报警 / 诊断", "cardAlarm");
            cardAlarm.Padding = new Padding(10, 28, 10, 10);

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 58, 0);
            body.Name = "alarmBody";

            pnlAlarmBanner = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(2, 0, 2, 4),
                BackColor = Color.FromArgb(238, 238, 238),
                BorderStyle = BorderStyle.FixedSingle,
                Name = "pnlAlarmBanner",
                AccessibleName = "pnlAlarmBanner"
            };

            TableLayoutPanel banner = UiStyles.MakeFixedGrid(1, 22, UiStyles.ButtonRowHeight);
            banner.Margin = new Padding(2, 1, 2, 1);

            lblAlarmBanner = new Label
            {
                Dock = DockStyle.Fill,
                Text = "● 未连接",
                Font = UiStyles.UiFont(UiStyles.FontBody, FontStyle.Bold),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(4, 0, 2, 0),
                Name = "lblAlarmBanner",
                AccessibleName = "lblAlarmBanner"
            };
            banner.Controls.Add(lblAlarmBanner, 0, 0);

            TableLayoutPanel bannerRow = UiStyles.MakeGrid(2, 1);
            bannerRow.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100f);
            bannerRow.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 92f);

            lblAlarmCount = new Label
            {
                Dock = DockStyle.Fill,
                Text = "激活:0  故障:0  历史:0",
                Font = UiStyles.UiFont(UiStyles.FontCaption),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 0, 2, 0),
                Name = "lblAlarmCount",
                AccessibleName = "lblAlarmCount"
            };
            bannerRow.Controls.Add(lblAlarmCount, 0, 0);

            btnAlarmAck = MakeCardButton("报警复位", "btnAlarmAck", false);
            btnAlarmAck.Enabled = false;
            bannerRow.Controls.Add(btnAlarmAck, 1, 0);

            banner.Controls.Add(bannerRow, 0, 1);
            pnlAlarmBanner.Controls.Add(banner);
            body.Controls.Add(pnlAlarmBanner, 0, 0);

            gridAlarms = new DataGridView
            {
                Dock = DockStyle.Fill,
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
                Font = UiStyles.UiFont(UiStyles.FontCaption),
                Name = "gridAlarms",
                AccessibleName = "gridAlarms"
            };
            body.Controls.Add(gridAlarms, 0, 1);

            cardAlarm.Controls.Add(body);
            return cardAlarm;
        }

        /// <summary>「运行日志」卡片：纵向跨 2 行的高卡片，日志行长看得全。</summary>
        private System.Windows.Forms.Control BuildLogCard()
        {
            cardLog = UiStyles.MakeCard("运行日志", "cardLog");
            cardLog.Padding = new Padding(10, 28, 10, 10);

            txtLog = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                ForeColor = UiStyles.GroupText,
                Font = UiStyles.LogFont(),
                Name = "txtLog",
                AccessibleName = "logBox"
            };
            cardLog.Controls.Add(txtLog);
            return cardLog;
        }

        // ---------------------------------------------------------------- 小工具

        /// <summary>卡片按钮：高度全窗体固定 26px（按钮行 32 − 上下各 3），同卡内宽度一致。</summary>
        private static Button MakeCardButton(string text, string accessibleName, bool primary)
        {
            Button button = primary
                ? UiStyles.MakePrimaryButton(text, null)
                : UiStyles.MakeButton(text, Color.Empty, null, Color.Empty);
            button.AccessibleName = accessibleName;
            button.Name = accessibleName;
            return button;
        }
    }
}
