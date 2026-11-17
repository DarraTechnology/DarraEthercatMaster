using System;
using System.Drawing;
using System.Windows.Forms;
using STF_EC_ECam.Ui;

namespace STF_EC_ECam
{
    /// <summary>
    /// 主界面布局（partial）：1280×900 固定稿。一个卡片 = 一个功能域。
    /// 左栏 200px 四张纵向卡片：操作（连接）/ 全局控制（使能与复位）/ 凸轮挂载 / 状态。
    /// 右侧 3 列 × 3 行：虚拟主轴 / 凸轮设置 / 曲线预览 / 轴总览（跨 2×2）/ 报警诊断 / 运行日志。
    /// 业务逻辑一行不动：本文件只负责控件树与尺寸，数值仍由 MainForm.cs 的刷新路径喂。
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

        // 左栏 · 全局控制（使能 / 复位）
        private CardPanel grpGlobal;
        private Button btnAllEnable;
        private Button btnAllDisable;
        private Button btnAllFaultReset;

        // 左栏 · 凸轮挂载（与全局控制同一使能门：未连接时一起禁用）
        private CardPanel cardMount;
        private Button btnAllEngage;
        private Button btnAllDisengage;

        // 左栏 · 状态
        private CardPanel cardStatus;
        private Label lblStatus;
        private Label lblAxisCount;
        private Label lblModeTitle;

        // 虚拟主轴
        private CardPanel grpMaster;
        private NumericUpDown numMasterRpm;
        private Button btnCamStart;
        private Button btnCamStop;
        private Button btnResetPhase;
        private Label lblMasterPhase;

        // 凸轮设置
        private CardPanel cardCam;
        private ComboBox cboCurve;
        private NumericUpDown numAmplitude;

        // 凸轮曲线预览
        private CardPanel cardPreview;
        private Panel pnlCamPreview;

        // 轴总览
        private CardPanel cardOverview;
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
            Text = "STF-EC 电子凸轮  by Darra EtherCAT SDK";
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
                RowCount = 5,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            column.Name = "leftColumn";
            column.AccessibleName = "leftColumn";
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 210f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 190f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 150f));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildGlobalCard(), 0, 1);
            column.Controls.Add(BuildMountCard(), 0, 2);
            column.Controls.Add(BuildStatusCard(), 0, 3);

            Label note = UiStyles.MakeHint("连接后凸轮控制才可用 · 报警闭锁先复位");
            note.Name = "lblRailNote";
            note.Margin = new Padding(8, 2, 4, 0);
            column.Controls.Add(note, 0, 4);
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

            Label hint = UiStyles.MakeHint("连接读取 EtherCATRestore\\config.deni 并把从站带进 OP。");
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

        /// <summary>「凸轮挂载」卡片：把选中轴挂上 / 脱开凸轮（功能域：跟随）。</summary>
        private System.Windows.Forms.Control BuildMountCard()
        {
            cardMount = UiStyles.MakeCard("凸轮挂载", "cardMount");
            cardMount.Padding = new Padding(10, 28, 10, 10);
            cardMount.Enabled = false;

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "mountBody";

            btnAllEngage = MakeCardButton("全部挂载", "btnAllEngage", true);
            btnAllDisengage = MakeCardButton("全部脱开", "btnAllDisengage", false);
            UiStyles.SizeButtons(btnAllEngage, btnAllDisengage);

            body.Controls.Add(btnAllEngage, 0, 0);
            body.Controls.Add(btnAllDisengage, 0, 1);

            Label hint = UiStyles.MakeHint("挂载 = 该轴跟随凸轮；脱开 = 保持当前位置。");
            hint.Name = "lblMountHint";
            body.Controls.Add(hint, 0, 2);

            cardMount.Controls.Add(body);

            // 与「全局控制」同一使能门：MainForm.cs 只切 grpGlobal.Enabled，这里同步镜像，
            // 避免未连接时挂载按钮可点而全局按钮灰着的两套状态。
            grpGlobal.EnabledChanged += delegate { cardMount.Enabled = grpGlobal.Enabled; };
            return cardMount;
        }

        /// <summary>「状态」卡片：总线 / 轴数 / 模式（功能域：会话状态）。</summary>
        private System.Windows.Forms.Control BuildStatusCard()
        {
            cardStatus = UiStyles.MakeCard("状态", "cardStatus");
            cardStatus.Padding = new Padding(10, 28, 10, 10);
            // 窗口拉高时状态卡不再跟着无限变窄：最高 440px，宽高比不低于 0.44。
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
            body.Controls.Add(UiStyles.MakeReadout("模式", 44, out lblModeTitle), 0, 2);
            lblModeTitle.Name = "lblModeTitle";
            lblModeTitle.AccessibleName = "lblModeTitle";
            lblModeTitle.Text = "CSP (8)";

            Label hint = UiStyles.MakeHint(
                "模式 = CSP 周期同步位置，从站目标位置每周期下发一次。\r\n" +
                "凸轮启动后主轴相位持续推进；停止后各轴保持当前位置，不丢使能。\r\n" +
                "报警闭锁时凸轮启动 / 使能 / 挂载都会被拦下，先做报警复位。");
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
            grid.Controls.Add(BuildCamCard(), 1, 0);
            grid.Controls.Add(BuildPreviewCard(), 2, 0);

            System.Windows.Forms.Control overview = BuildOverviewCard();
            grid.Controls.Add(overview, 0, 1);
            grid.SetColumnSpan(overview, 2);
            grid.SetRowSpan(overview, 2);

            grid.Controls.Add(BuildAlarmCard(), 2, 1);
            grid.Controls.Add(BuildLogCard(), 2, 2);
            return grid;
        }

        /// <summary>「虚拟主轴」卡片：相位读数 + 转速 + 启动 / 停止 / 相位归零（功能域：主轴运行）。</summary>
        private System.Windows.Forms.Control BuildMasterCard()
        {
            grpMaster = UiStyles.MakeCard("虚拟主轴", "cardMaster");
            grpMaster.Enabled = false;

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.RowHeight, UiStyles.FieldRowHeight,
                UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, UiStyles.ButtonRowHeight, 0);
            body.Name = "masterBody";

            body.Controls.Add(UiStyles.MakeReadout("主轴相位", 76, out lblMasterPhase), 0, 0);
            lblMasterPhase.Name = "lblMasterPhase";
            lblMasterPhase.AccessibleName = "lblMasterPhase";

            numMasterRpm = UiStyles.MakeNumber(60m, 1m, 6000m, 0);
            numMasterRpm.Name = "numMasterRpm";
            numMasterRpm.AccessibleName = "numMasterRpm";
            body.Controls.Add(UiStyles.MakeFieldRow("主轴转速 (RPM)", numMasterRpm), 0, 1);

            btnCamStart = MakeCardButton("启动凸轮", "btnCamStart", true);
            btnCamStop = MakeCardButton("停止", "btnCamStop", false);
            btnResetPhase = MakeCardButton("相位归零", "btnResetPhase", false);
            UiStyles.SizeButtons(btnCamStart, btnCamStop, btnResetPhase);
            body.Controls.Add(btnCamStart, 0, 2);
            body.Controls.Add(btnCamStop, 0, 3);
            body.Controls.Add(btnResetPhase, 0, 4);

            Label hint = UiStyles.MakeHint("启动后从轴按曲线跟随主轴；停止保持当前位置，不丢使能。\r\n相位归零把主轴相位压回 0° 并重新快照各轴起点。");
            hint.Name = "lblMasterHint";
            body.Controls.Add(hint, 0, 5);

            grpMaster.Controls.Add(body);
            return grpMaster;
        }

        /// <summary>「凸轮设置」卡片：曲线类型 + 行程（功能域：凸轮参数）。</summary>
        private System.Windows.Forms.Control BuildCamCard()
        {
            cardCam = UiStyles.MakeCard("凸轮设置", "cardCam");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1,
                UiStyles.FieldRowHeight, UiStyles.FieldRowHeight, 0);
            body.Name = "camBody";

            cboCurve = new ComboBox
            {
                Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = UiStyles.UiFont(UiStyles.FontBody),
                Margin = new Padding(0),
                Name = "cboCurve",
                AccessibleName = "cboCurve"
            };
            cboCurve.Items.AddRange(new object[] { "正弦 Sine", "摆线 Cycloidal", "直线/电子齿轮" });
            body.Controls.Add(UiStyles.MakeFieldRow("曲线类型", cboCurve), 0, 0);

            numAmplitude = UiStyles.MakeNumber(10000m, 0m, 10000000m, 0);
            numAmplitude.Name = "numAmplitude";
            numAmplitude.AccessibleName = "numAmplitude";
            numAmplitude.ThousandsSeparator = true;
            body.Controls.Add(UiStyles.MakeFieldRow("行程 (脉冲)", numAmplitude), 0, 1);

            Label hint = UiStyles.MakeHint(
                "正弦 = 平滑往复；摆线 = 升-停-降；直线 = 电子齿轮线性斜坡。\r\n" +
                "改曲线或行程后各轴重新过 grace，不会误报跟随误差。");
            hint.Name = "lblCamHint";
            body.Controls.Add(hint, 0, 2);

            cardCam.Controls.Add(body);
            return cardCam;
        }

        /// <summary>
        /// 「凸轮曲线预览」卡片：曲线本身是横轴（主轴相位 0→360°）的时间序列，保留横向量；
        /// 外面用一张纵向卡片装它，卡片本身宽高比仍在 0.4–2.0 合规范围内。
        /// </summary>
        private System.Windows.Forms.Control BuildPreviewCard()
        {
            cardPreview = UiStyles.MakeCard("凸轮曲线预览", "cardPreview");
            cardPreview.Padding = new Padding(8, 28, 8, 8);

            pnlCamPreview = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Name = "pnlCamPreview",
                AccessibleName = "pnlCamPreview"
            };
            cardPreview.Controls.Add(pnlCamPreview);
            return cardPreview;
        }

        /// <summary>「轴总览」卡片：跨 2 列 2 行的近方形卡片，10 列表格有足够横向空间。</summary>
        private System.Windows.Forms.Control BuildOverviewCard()
        {
            cardOverview = UiStyles.MakeCard("轴总览（勾选「选」列指定全局操作目标）", "cardOverview");
            cardOverview.Padding = new Padding(10, 28, 10, 10);

            gridAxes = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                EditMode = DataGridViewEditMode.EditOnEnter,
                MultiSelect = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                Font = UiStyles.UiFont(UiStyles.FontCaption),
                Name = "gridAxes",
                AccessibleName = "gridAxes"
            };
            cardOverview.Controls.Add(gridAxes);
            return cardOverview;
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

        /// <summary>「运行日志」卡片：等宽 8.5pt，按级别逐行写入由 MainForm.cs 的日志队列驱动。</summary>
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
