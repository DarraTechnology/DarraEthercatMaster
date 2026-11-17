using System;
using System.Drawing;
using System.Windows.Forms;

namespace STF_EC_CSP_PP
{
    /// <summary>
    /// 主界面布局（partial）：1280×840 固定稿，左栏「操作」/「全局控制」/「状态」三张卡，
    /// 右侧「实时数据·轴总览」占两列两行，右列上下为「选定轴控制」与「运行日志」。
    /// 一个卡片一个功能域；按钮统一高 26、按文字宽度紧凑排列、全部在卡片内。
    /// 只碰界面：业务逻辑仍在 MainForm.cs，控件名称与事件接线保持不变。
    /// </summary>
    public partial class MainForm : Form
    {
        private const int DESIGN_WIDTH = 1280;
        private const int DESIGN_HEIGHT = 840;
        private const int LEFT_CARD_WIDTH = 220;
        // 根列宽 = 卡片宽 + 卡片左右外边距 12 + 与右区的间隙 6。
        private const int LEFT_COLUMN_WIDTH = LEFT_CARD_WIDTH + 18;
        private const int CARD_GAP = 6;

        private void BuildUi()
        {
            SuspendLayout();

            AutoScaleMode = AutoScaleMode.None;
            Font = UiStyles.UiFont(8.5f);
            BackColor = UiStyles.FormBack;
            ClientSize = new Size(DESIGN_WIDTH, DESIGN_HEIGHT);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Text = "STF-EC 多轴步进  by Darra EtherCAT SDK";

            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(12, 12, 12, 12),
                BackColor = UiStyles.FormBack
            };
            root.AccessibleName = "rootLayout";
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LEFT_COLUMN_WIDTH));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            Controls.Add(root);

            root.Controls.Add(BuildLeftColumn(), 0, 0);
            root.Controls.Add(BuildCardGrid(), 1, 0);

            // 全窗体统一按钮宽度（取最长文案），保证跨卡片同列对齐。
            UiStyles.UniformButtonWidths(this);

            ResumeLayout(true);
        }

        // ---------------------------------------------------------------- 左栏

        private System.Windows.Forms.Control BuildLeftColumn()
        {
            TableLayoutPanel column = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Margin = new Padding(0, 0, CARD_GAP, 0),
                BackColor = UiStyles.FormBack
            };
            column.AccessibleName = "leftColumn";
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 281f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 281f));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildGlobalCard(), 0, 1);
            column.Controls.Add(BuildStatusCard(), 0, 2);
            return column;
        }

        /// <summary>「操作」卡片：运行模式与连接 / 断开。</summary>
        private System.Windows.Forms.Control BuildOperationCard()
        {
            CardPanel card = UiStyles.MakeCard("操作", "operationRail");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 56, 34, 0);
            body.AccessibleName = "operationBody";

            cboMode = Named(UiStyles.MakeCombo(new[]
            {
                "CSP 周期同步位置 (Mode=8)",
                "PP  轮廓位置 (Mode=1)"
            }, -1), "cmbMode");
            body.Controls.Add(UiStyles.MakeLabeledField("运行模式", cboMode), 0, 0);

            btnConnect = RailButton("连接", "btnConnect", true);
            btnDisconnect = RailButton("断开", "btnDisconnect", false);
            btnDisconnect.Enabled = false;
            body.Controls.Add(UiStyles.MakeButtonRow(btnConnect, btnDisconnect), 0, 1);

            body.Controls.Add(UiStyles.MakeHint(
                "连接后模式锁定。CSP 启用 DC Sync0（1 ms），PP 走 Free Run。", 8.5f), 0, 2);

            card.Controls.Add(body);
            UiStyles.UniformButtonWidths(card);
            return card;
        }

        /// <summary>「全局控制」卡片：5 个按钮分两列，作用于勾选轴（未勾选 = 全部）。</summary>
        private System.Windows.Forms.Control BuildGlobalCard()
        {
            CardPanel card = UiStyles.MakeCard("全局控制", "cardGlobal");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 34, 34, 34, 0);
            body.AccessibleName = "globalBody";

            btnAllEnable = RailButton("全部使能", "btnAllEnable", true);
            btnAllDisable = RailButton("全部停止", "btnAllDisable", false);
            btnAllFaultReset = RailButton("全部复位", "btnAllFaultReset", false);
            btnAllHome = RailButton("全部回零", "btnAllHome", false);
            btnAllEStop = RailDangerButton("全部急停", "btnAllEStop");

            body.Controls.Add(UiStyles.MakeButtonRow(btnAllEnable, btnAllDisable), 0, 0);
            body.Controls.Add(UiStyles.MakeButtonRow(btnAllFaultReset, btnAllHome), 0, 1);
            body.Controls.Add(UiStyles.MakeButtonRow(btnAllEStop), 0, 2);

            body.Controls.Add(UiStyles.MakeHint(
                "作用于勾选「选」列的轴；未勾选任何轴 = 全部轴。", 8.5f), 0, 3);

            card.Controls.Add(body);
            UiStyles.UniformButtonWidths(card);
            card.Enabled = false;
            grpGlobal = card;
            return card;
        }

        /// <summary>「状态」卡片：连接状态、轴数、选定轴与同步方式。</summary>
        private System.Windows.Forms.Control BuildStatusCard()
        {
            CardPanel card = UiStyles.MakeCard("状态", "statusPanel");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 22, 22, 44, 0);
            body.AccessibleName = "statusBody";

            body.Controls.Add(UiStyles.MakeReadout("连接状态", 56, out lblStatus), 0, 0);
            Named(lblStatus, "lblStatus");
            lblStatus.Text = "未连接";

            body.Controls.Add(UiStyles.MakeReadout("轴数", 56, out lblAxisCount), 0, 1);
            Named(lblAxisCount, "lblAxisCount");
            lblAxisCount.Text = "轴数: -";

            body.Controls.Add(UiStyles.MakeStat("选定轴", out lblSelAxis), 0, 2);
            Named(lblSelAxis, "lblSelAxis");
            lblSelAxis.Text = "选定轴: -";

            body.Controls.Add(UiStyles.MakeHint(
                "CSP：DC Sync0 1 ms · PP：Free Run\r\n" +
                "选中总览行 = 选定轴；勾选「选」列指定全局作用轴。", 8.5f), 0, 3);

            card.Controls.Add(body);
            return card;
        }

        // ---------------------------------------------------------------- 右侧

        private System.Windows.Forms.Control BuildCardGrid()
        {
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 2,
                Margin = new Padding(CARD_GAP, 0, 0, 0),
                BackColor = UiStyles.FormBack
            };
            grid.AccessibleName = "cardGrid";
            for (int i = 0; i < 3; i++)
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
            for (int i = 0; i < 2; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));

            System.Windows.Forms.Control overview = BuildOverviewCard();
            grid.Controls.Add(overview, 0, 0);
            grid.SetColumnSpan(overview, 2);
            grid.SetRowSpan(overview, 2);

            grid.Controls.Add(BuildAxisCard(), 2, 0);
            grid.Controls.Add(BuildLogCard(), 2, 1);
            return grid;
        }

        /// <summary>「实时数据 · 轴总览」卡片：多轴状态表，纵向铺满右区两行。</summary>
        private System.Windows.Forms.Control BuildOverviewCard()
        {
            CardPanel card = UiStyles.MakeCard("实时数据 · 轴总览", "cardOverview");

            gridAxes = new DataGridView
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Name = "gridAxes",
                AccessibleName = "gridAxes",
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                EditMode = DataGridViewEditMode.EditOnEnter,
                AutoGenerateColumns = false,
                BackgroundColor = UiStyles.PanelBack,
                BorderStyle = BorderStyle.None,
                GridColor = UiStyles.GridLine,
                Font = UiStyles.UiFont(8.5f),
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                EnableHeadersVisualStyles = false
            };
            gridAxes.ColumnHeadersDefaultCellStyle.BackColor = UiStyles.TitleBlueSoft;
            gridAxes.ColumnHeadersDefaultCellStyle.ForeColor = UiStyles.GroupText;
            gridAxes.ColumnHeadersDefaultCellStyle.Font = UiStyles.UiFont(8.5f, FontStyle.Bold);
            gridAxes.DefaultCellStyle.SelectionBackColor = UiStyles.TitleBlueSoft;
            gridAxes.DefaultCellStyle.SelectionForeColor = UiStyles.ValueText;
            gridAxes.DefaultCellStyle.Font = UiStyles.UiFont(8.5f);
            gridAxes.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(248, 250, 253);

            card.Controls.Add(gridAxes);
            grpOverview = card;
            return card;
        }

        /// <summary>「选定轴控制」卡片：定位值 + 使能 / 复位 / 点动 / 绝对相对运动，8 个按钮分 4 行两列。</summary>
        private System.Windows.Forms.Control BuildAxisCard()
        {
            CardPanel card = UiStyles.MakeCard("选定轴控制", "cardAxis");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 56, 34, 34, 34, 34, 56, 0);
            body.AccessibleName = "axisBody";

            numTargetDeg = Named(UiStyles.MakeNumber(90m, -1000000m, 1000000m, 1), "numTargetDeg");
            body.Controls.Add(UiStyles.MakeLabeledField("定位 (°)", numTargetDeg), 0, 0);

            btnEnable = RailButton("使能", "btnEnable", true);
            btnDisable = RailButton("去使能", "btnDisable", false);
            body.Controls.Add(UiStyles.MakeButtonRow(btnEnable, btnDisable), 0, 1);

            btnFaultReset = RailButton("故障复位", "btnFaultReset", false);
            btnHome = RailButton("回零", "btnHome", false);
            body.Controls.Add(UiStyles.MakeButtonRow(btnFaultReset, btnHome), 0, 2);

            btnJogReverse = RailButton("◀ 反转", "btnJogReverse", false);
            btnJogForward = RailButton("正转 ▶", "btnJogForward", false);
            body.Controls.Add(UiStyles.MakeButtonRow(btnJogReverse, btnJogForward), 0, 3);

            btnAbsMove = RailButton("绝对运行", "btnAbsMove", false);
            btnRelMove = RailButton("相对运行", "btnRelMove", false);
            body.Controls.Add(UiStyles.MakeButtonRow(btnAbsMove, btnRelMove), 0, 4);

            body.Controls.Add(MakeParameterField(), 0, 5);
            lblParamHint = Named(UiStyles.MakeHint("= 10000 脉冲/秒 (按总线周期插值)", 8.5f), "lblParamHint");
            body.Controls.Add(lblParamHint, 0, 6);

            card.Controls.Add(body);
            UiStyles.UniformButtonWidths(card);
            card.Enabled = false;
            grpAxis = card;
            return card;
        }

        /// <summary>参数输入格：标题文字随模式切换（lblParam），下方是数值框。</summary>
        private System.Windows.Forms.Control MakeParameterField()
        {
            TableLayoutPanel box = UiStyles.MakeGrid(1, 2);
            box.RowStyles[0] = new RowStyle(SizeType.Absolute, 22f);
            box.RowStyles[1] = new RowStyle(SizeType.Absolute, 28f);
            box.Margin = new Padding(4, 3, 4, 3);

            lblParam = Named(UiStyles.FieldCaption("CSP 步/周期:"), "lblParam");
            lblParam.Margin = new Padding(0);

            numParam = Named(UiStyles.MakeNumber(10m, 1m, 10000000m), "numParam");
            numParam.Margin = new Padding(0);
            numParam.MaximumSize = new Size(4096, 28);

            box.Controls.Add(lblParam, 0, 0);
            box.Controls.Add(numParam, 0, 1);
            return box;
        }

        /// <summary>「运行日志」卡片：等宽日志框。</summary>
        private System.Windows.Forms.Control BuildLogCard()
        {
            CardPanel card = UiStyles.MakeCard("运行日志", "cardLog");
            txtLog = UiStyles.MakeLogBox("logBox");
            txtLog.Name = "logBox";
            card.Controls.Add(txtLog);
            grpLog = card;
            return card;
        }

        // ---------------------------------------------------------------- 控件工厂

        /// <summary>卡片按钮：主操作蓝底，次操作白底描边；宽度由卡片统一计算。</summary>
        private static Button RailButton(string text, string accessibleName, bool primary)
        {
            Button button = primary
                ? UiStyles.MakePrimaryButton(text, null, 8.5f)
                : UiStyles.MakeButton(text, Color.Empty, null, Color.Empty, 8.5f);
            button.AccessibleName = accessibleName;
            button.Name = accessibleName;
            return button;
        }

        private static Button RailDangerButton(string text, string accessibleName)
        {
            Button button = UiStyles.MakeDangerButton(text, null, 8.5f);
            button.AccessibleName = accessibleName;
            button.Name = accessibleName;
            return button;
        }

        /// <summary>控件命名：Name + AccessibleName 同名，供 AI 注入与自检定位。</summary>
        private static T Named<T>(T control, string name) where T : System.Windows.Forms.Control
        {
            control.Name = name;
            control.AccessibleName = name;
            return control;
        }
    }
}
