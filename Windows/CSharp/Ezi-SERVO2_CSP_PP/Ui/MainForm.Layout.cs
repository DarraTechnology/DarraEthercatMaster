using System;
using System.Drawing;
using System.Windows.Forms;

namespace Darra_EtherCAT_Test
{
    /// <summary>
    /// 主界面布局（partial）：1280×840 固定稿，左栏 210px「操作」+「状态」两块，
    /// 右侧 3 列 × 2 行：CSP 控制 / PP 控制 / 实时数据 / 运行日志（跨两列）/ 说明。
    /// 一个卡片一个功能域；按钮全部在卡片内、统一高 26、同卡等宽。
    /// 只碰界面：业务逻辑仍在 MainForm.cs，控件名称与事件接线保持不变。
    /// </summary>
    public partial class MainForm : Form
    {
        private const int DESIGN_WIDTH = 1280;
        private const int DESIGN_HEIGHT = 840;
        private const int LEFT_CARD_WIDTH = 220;
        // 根列宽 = 卡片宽 + 卡片左右外边距 12 + 与右区的间隙 6。
        private const int LEFT_COLUMN_WIDTH = LEFT_CARD_WIDTH + 18;
        private const int LEFT_CARD_HEIGHT = 384;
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
            Text = "Ezi-SERVO2  by Darra EtherCAT SDK";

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
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, LEFT_CARD_HEIGHT));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, LEFT_CARD_HEIGHT));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildStatusCard(), 0, 1);

            Label note = new Label
            {
                Dock = DockStyle.Fill,
                Text = "连接后模式锁定 · 断开后可切换",
                Font = UiStyles.UiFont(8.5f),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(8, 2, 4, 0)
            };
            note.AccessibleName = "lblRailNote";
            column.Controls.Add(note, 0, 2);
            return column;
        }

        /// <summary>「操作」卡片：运行模式、连接 / 断开、连接状态与位置换算。按钮全部在卡内。</summary>
        private System.Windows.Forms.Control BuildOperationCard()
        {
            CardPanel card = UiStyles.MakeCard("操作", "operationRail");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 56, 34, 22, 22, 0);
            body.AccessibleName = "operationBody";

            cboMode = Named(UiStyles.MakeCombo(new[]
            {
                "CSP (周期同步位置)",
                "PP (轮廓位置)"
            }, 0), "cmbMode");
            cboMode.SelectedIndexChanged += cboMode_SelectedIndexChanged;
            body.Controls.Add(UiStyles.MakeLabeledField("运行模式", cboMode), 0, 0);

            btnConnect = RailButton("连接", "btnConnect", true, btnConnect_Click);
            btnDisconnect = RailButton("断开", "btnDisconnect", false, btnDisconnect_Click);
            btnDisconnect.Enabled = false;
            body.Controls.Add(UiStyles.MakeButtonRow(btnConnect, btnDisconnect), 0, 1);

            body.Controls.Add(UiStyles.MakeReadout("连接状态", 58, out lblStatus), 0, 2);
            lblStatus.Name = "lblStatus";
            lblStatus.AccessibleName = "lblStatus";
            lblStatus.Text = "未连接";
            lblStatus.ForeColor = Color.Gray;

            TableLayoutPanel conversionCell = UiStyles.MakeReadout("位置换算", 58, out Label conversionValue);
            conversionValue.Text = "连接时 SDO 实读";
            conversionValue.Font = UiStyles.UiFont(8.5f, FontStyle.Bold);
            body.Controls.Add(conversionCell, 0, 3);

            body.Controls.Add(UiStyles.MakeHint(
                "连接前请确认输出目录内 CSP / PP 各有一份 GUI 导出的 config.deni。", 8.5f), 0, 4);
            card.Controls.Add(body);
            UiStyles.UniformButtonWidths(card);
            return card;
        }

        /// <summary>「状态」卡片：驱动状态、状态字、错误码。</summary>
        private System.Windows.Forms.Control BuildStatusCard()
        {
            CardPanel card = UiStyles.MakeCard("状态", "statusPanel");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 44, 22, 22, 0);
            body.AccessibleName = "statusBody";

            body.Controls.Add(UiStyles.MakeStat("驱动状态", out lblDriveState), 0, 0);
            Named(lblDriveState, "lblDriveState");
            lblDriveState.Font = UiStyles.MonoFont(10f, FontStyle.Bold);
            lblDriveState.Text = "---";

            body.Controls.Add(UiStyles.MakeReadout("状态字", 46, out lblStatusWord), 0, 1);
            Named(lblStatusWord, "lblStatusWord");
            lblStatusWord.Text = "0x0000";
            body.Controls.Add(UiStyles.MakeReadout("错误码", 46, out lblErrorCode), 0, 2);
            Named(lblErrorCode, "lblErrorCode");
            lblErrorCode.Text = "0x0000";
            lblErrorCode.ForeColor = UiStyles.AlarmText;

            body.Controls.Add(UiStyles.MakeHint(
                "状态字按 CiA 402 掩码 0x6F / 0x4F 解析，bit10 为到位。\r\n" +
                "驱动状态为 OperationEnabled 时才能运动。", 8.5f), 0, 3);

            card.Controls.Add(body);
            grpStatus = card;
            return card;
        }

        // ---------------------------------------------------------------- 右侧卡片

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

            grid.Controls.Add(BuildCspCard(), 0, 0);
            grid.Controls.Add(BuildPpCard(), 1, 0);
            grid.Controls.Add(BuildLiveCard(), 2, 0);

            System.Windows.Forms.Control logCard = BuildLogCard();
            grid.Controls.Add(logCard, 0, 1);
            grid.SetColumnSpan(logCard, 2);
            grid.Controls.Add(BuildHelpCard(), 2, 1);
            return grid;
        }

        /// <summary>「CSP 控制」卡片：8 个动作按钮分 4 行两列，同卡等宽。</summary>
        private System.Windows.Forms.Control BuildCspCard()
        {
            CardPanel card = UiStyles.MakeCard("CSP 控制", "cardCsp");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(2, 56, 22, 56, 34, 34, 34, 34, 0);
            body.AccessibleName = "cspBody";

            numCSP_StepPerCycle = Named(UiStyles.MakeNumber(10m, 1m, 99999m), "numCspStepPerCycle");
            numCSP_StepPerCycle.ValueChanged += numCSP_StepPerCycle_ValueChanged;
            System.Windows.Forms.Control speedField = UiStyles.MakeLabeledField("插值速度 (步/周期)", numCSP_StepPerCycle);
            body.Controls.Add(speedField, 0, 0);
            body.SetColumnSpan(speedField, 2);

            lblCSP_SpeedCalc = Named(UiStyles.MakeMonoLabel("步/周期 (= 10000 脉冲/秒)", 8.5f), "lblCspSpeedCalc");
            body.Controls.Add(lblCSP_SpeedCalc, 0, 1);
            body.SetColumnSpan(lblCSP_SpeedCalc, 2);

            numCSP_AbsPosition = Named(UiStyles.MakeNumber(360m, -999999m, 999999m, 1), "numCspAbsPosition");
            numCSP_RelDistance = Named(UiStyles.MakeNumber(90m, -999999m, 999999m, 1), "numCspRelDistance");
            body.Controls.Add(UiStyles.MakeLabeledField("绝对位置 (°)", numCSP_AbsPosition), 0, 2);
            body.Controls.Add(UiStyles.MakeLabeledField("相对距离 (°)", numCSP_RelDistance), 1, 2);

            btnCSP_Enable = RailButton("使能", "btnCspEnable", true, btnEnable_Click);
            btnCSP_Disable = RailButton("去使能", "btnCspDisable", false, btnDisable_Click);
            System.Windows.Forms.Control enableRow = UiStyles.MakeButtonRow(btnCSP_Enable, btnCSP_Disable);
            body.Controls.Add(enableRow, 0, 3);
            body.SetColumnSpan(enableRow, 2);

            btnCSP_AbsMove = RailButton("绝对运行", "btnCspAbsMove", false, btnAbsMove_Click);
            btnCSP_RelMove = RailButton("相对运行", "btnCspRelMove", false, btnRelMove_Click);
            System.Windows.Forms.Control moveRow = UiStyles.MakeButtonRow(btnCSP_AbsMove, btnCSP_RelMove);
            body.Controls.Add(moveRow, 0, 4);
            body.SetColumnSpan(moveRow, 2);

            btnCSP_FaultReset = RailButton("故障复位", "btnCspFaultReset", false, btnFaultReset_Click);
            btnCSP_Home = RailButton("回零", "btnCspHome", false, btnHome_Click);
            System.Windows.Forms.Control resetRow = UiStyles.MakeButtonRow(btnCSP_FaultReset, btnCSP_Home);
            body.Controls.Add(resetRow, 0, 5);
            body.SetColumnSpan(resetRow, 2);

            btnCSP_JogReverse = RailButton("◀ 点动", "btnCspJogReverse", false, null);
            btnCSP_JogForward = RailButton("点动 ▶", "btnCspJogForward", false, null);
            btnCSP_JogReverse.MouseDown += btnJogReverse_MouseDown;
            btnCSP_JogReverse.MouseUp += btnJogReverse_MouseUp;
            btnCSP_JogForward.MouseDown += btnJogForward_MouseDown;
            btnCSP_JogForward.MouseUp += btnJogForward_MouseUp;
            System.Windows.Forms.Control jogRow = UiStyles.MakeButtonRow(btnCSP_JogReverse, btnCSP_JogForward);
            body.Controls.Add(jogRow, 0, 6);
            body.SetColumnSpan(jogRow, 2);

            Label hint = UiStyles.MakeHint(
                "未使能时目标位置跟随实际位置，避免使能跳变；点动按住生效。", 8.5f);
            body.Controls.Add(hint, 0, 7);
            body.SetColumnSpan(hint, 2);

            card.Controls.Add(body);
            UiStyles.UniformButtonWidths(card);
            card.Enabled = false;
            grpCSP = card;
            return card;
        }

        /// <summary>「PP 控制」卡片：与 CSP 同一套动作，参数换成轮廓速度。</summary>
        private System.Windows.Forms.Control BuildPpCard()
        {
            CardPanel card = UiStyles.MakeCard("PP 控制", "cardPp");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(2, 56, 56, 34, 34, 34, 34, 0);
            body.AccessibleName = "ppBody";

            btnPP_Enable = RailButton("使能", "btnPpEnable", true, btnEnable_Click);
            btnPP_Disable = RailButton("去使能", "btnPpDisable", false, btnDisable_Click);
            System.Windows.Forms.Control enableRow = UiStyles.MakeButtonRow(btnPP_Enable, btnPP_Disable);
            body.Controls.Add(enableRow, 0, 2);
            body.SetColumnSpan(enableRow, 2);

            numPP_ProfileVelocity = Named(UiStyles.MakeNumber(10000m, 1m, 9999999m), "numPpProfileVelocity");
            Label objectLabel = UiStyles.MakeMonoLabel("0x6081", 8.5f);
            body.Controls.Add(UiStyles.MakeLabeledField("轮廓速度 (脉冲/秒)", numPP_ProfileVelocity), 0, 0);
            body.Controls.Add(UiStyles.MakeLabeledField("对象", objectLabel), 1, 0);

            numPP_AbsPosition = Named(UiStyles.MakeNumber(360m, -999999m, 999999m, 1), "numPpAbsPosition");
            numPP_RelDistance = Named(UiStyles.MakeNumber(90m, -999999m, 999999m, 1), "numPpRelDistance");
            body.Controls.Add(UiStyles.MakeLabeledField("绝对位置 (°)", numPP_AbsPosition), 0, 1);
            body.Controls.Add(UiStyles.MakeLabeledField("相对距离 (°)", numPP_RelDistance), 1, 1);

            btnPP_AbsMove = RailButton("绝对运行", "btnPpAbsMove", false, btnAbsMove_Click);
            btnPP_RelMove = RailButton("相对运行", "btnPpRelMove", false, btnRelMove_Click);
            System.Windows.Forms.Control moveRow = UiStyles.MakeButtonRow(btnPP_AbsMove, btnPP_RelMove);
            body.Controls.Add(moveRow, 0, 3);
            body.SetColumnSpan(moveRow, 2);

            btnPP_FaultReset = RailButton("故障复位", "btnPpFaultReset", false, btnFaultReset_Click);
            btnPP_Home = RailButton("回零", "btnPpHome", false, btnHome_Click);
            System.Windows.Forms.Control resetRow = UiStyles.MakeButtonRow(btnPP_FaultReset, btnPP_Home);
            body.Controls.Add(resetRow, 0, 4);
            body.SetColumnSpan(resetRow, 2);

            btnPP_JogReverse = RailButton("◀ 点动", "btnPpJogReverse", false, null);
            btnPP_JogForward = RailButton("点动 ▶", "btnPpJogForward", false, null);
            btnPP_JogReverse.MouseDown += btnJogReverse_MouseDown;
            btnPP_JogReverse.MouseUp += btnJogReverse_MouseUp;
            btnPP_JogForward.MouseDown += btnJogForward_MouseDown;
            btnPP_JogForward.MouseUp += btnJogForward_MouseUp;
            System.Windows.Forms.Control jogRow = UiStyles.MakeButtonRow(btnPP_JogReverse, btnPP_JogForward);
            body.Controls.Add(jogRow, 0, 5);
            body.SetColumnSpan(jogRow, 2);

            Label hint = UiStyles.MakeHint(
                "PP 新设定点靠控制字 bit4 上升沿；驱动器内部生成轨迹。", 8.5f);
            body.Controls.Add(hint, 0, 6);
            body.SetColumnSpan(hint, 2);

            card.Controls.Add(body);
            UiStyles.UniformButtonWidths(card);
            card.Enabled = false;
            grpPP = card;
            return card;
        }

        /// <summary>「实时数据」卡片：实际 / 目标位置与速度，位置换算说明。</summary>
        private System.Windows.Forms.Control BuildLiveCard()
        {
            CardPanel card = UiStyles.MakeCard("实时数据", "cardLive");
            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 44, 44, 44, 22, 0);
            body.AccessibleName = "liveBody";

            body.Controls.Add(UiStyles.MakeStat("实际位置 (° / counts)", out lblActualPosition), 0, 0);
            Named(lblActualPosition, "lblActualPosition");
            lblActualPosition.Text = "0.00°";
            body.Controls.Add(UiStyles.MakeStat("目标位置 (° / counts)", out lblTargetPositionDisplay), 0, 1);
            Named(lblTargetPositionDisplay, "lblTargetPositionDisplay");
            lblTargetPositionDisplay.Text = "0.00°";
            body.Controls.Add(UiStyles.MakeStat("实际速度 (0x606C)", out lblActualVelocity), 0, 2);
            Named(lblActualVelocity, "lblActualVelocity");
            lblActualVelocity.Text = "0";

            Label conversion = UiStyles.MakeMonoLabel("counts/转 由 0x608F / 0x6091 实读", 8.5f);
            conversion.AccessibleName = "lblLiveConversion";
            body.Controls.Add(conversion, 0, 3);

            body.Controls.Add(UiStyles.MakeHint(
                "数值来自 PDO 周期快照，界面每 50 ms 刷新一次。\r\n" +
                "CSP 下速度为位置插值，驱动器反馈速度按 0 显示。", 8.5f), 0, 4);

            card.Controls.Add(body);
            return card;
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

        /// <summary>「说明」卡片：两种模式的同步方式与换算口径，全部来自本案例实际配置。</summary>
        private System.Windows.Forms.Control BuildHelpCard()
        {
            CardPanel card = UiStyles.MakeCard("说明", "cardHelp");
            card.Controls.Add(UiStyles.MakeHint(
                "CSP：周期同步位置，Mode=8，须启用 DC Sync0（1 ms）。\r\n\r\n" +
                "PP：轮廓位置，Mode=1，走 Free Run 同步；新设定点靠控制字 bit4 上升沿。\r\n\r\n" +
                "两种模式的 PDO 映射不同，DENI 各用一份，不可混用。\r\n\r\n" +
                "位置换算：counts/转 由 0x608F / 0x6091 实读；读不到即禁用角度运动。", 8.5f));
            return card;
        }

        // ---------------------------------------------------------------- 控件工厂

        /// <summary>卡片按钮：主操作蓝底，次操作白底描边；宽度由按钮行统一等分。</summary>
        private static Button RailButton(string text, string accessibleName, bool primary, EventHandler handler)
        {
            Button button = primary
                ? UiStyles.MakePrimaryButton(text, handler, 8.5f)
                : UiStyles.MakeButton(text, Color.Empty, handler, Color.Empty, 8.5f);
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
