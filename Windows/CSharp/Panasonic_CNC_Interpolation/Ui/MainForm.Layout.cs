using System;
using System.Drawing;
using System.Windows.Forms;
using Panasonic_CNC_Interpolation.Ui;

namespace Panasonic_CNC_Interpolation
{
    /// <summary>
    /// 主界面布局（partial）：1280×900 固定稿。
    /// 左栏 200px 三张卡：操作 / 状态 / 运行日志；
    /// 右侧 3 列 × 2 行：轴总览（跨两列）/ 2D 路径预览 / G 代码 / 插补参数 / 报警诊断。
    /// 一行都不碰控制层：所有控件只由 MainForm 的刷新方法喂值，按钮事件仍由 BindEvents 绑定。
    /// </summary>
    public partial class MainForm : Form
    {
        private const int LEFT_RAIL_WIDTH = 206;

        private ToolTip _hints;

        // ---------------------------------------------------------------- 根布局

        private void BuildUi()
        {
            Text = "松下 A6 CNC 多轴轨迹插补  by Darra EtherCAT SDK";
            BackColor = UiStyles.FormBack;
            Font = UiStyles.UiFont(9f);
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
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 260f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, 300f));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildStatusCard(), 0, 1);
            column.Controls.Add(BuildLogCard(), 0, 2);
            return column;
        }

        /// <summary>
        /// 「操作」卡片：9 个操作按钮按 2 列排布，同卡同宽（80px）× 同高（26px），绝不裸挂窗体。
        /// 运动按钮另包一层 grpControl，断线时只禁用运动段，连接/断开仍可点。
        /// 按钮区只占卡片高度的 2/3 以内，剩余空间放操作提示。
        /// </summary>
        private System.Windows.Forms.Control BuildOperationCard()
        {
            CardPanel card = UiStyles.MakeCard("操作", "cardOperation");

            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 6,
                Margin = new Padding(0),
                Padding = new Padding(2, 0, 2, 0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = "operationBody";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            for (int i = 0; i < 5; i++)
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 50f));

            // 0 连接 / 断开
            btnConnect = RailButton("连接", "btnConnect", true, 80);
            btnDisconnect = RailButton("断开", "btnDisconnect", false, 80);
            btnDisconnect.Enabled = false;
            _hints.SetToolTip(btnConnect, "连接总线：DENI 身份预检 → 进 OP。连接后不自动使能。");
            _hints.SetToolTip(btnDisconnect, "断开：停轨迹 → 断 EtherCAT → 释放界面状态。");
            body.Controls.Add(btnConnect, 0, 0);
            body.Controls.Add(btnDisconnect, 1, 0);

            // 1–4 运动控制（断开时整块禁用，连接/断开仍可用）
            TableLayoutPanel motion = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 4,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            motion.AccessibleName = "motionControls";
            motion.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            motion.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            for (int i = 0; i < 4; i++)
                motion.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            grpControl = motion;

            btnEnable = RailButton("使能", "btnEnable", true, 80);
            btnFaultReset = RailButton("故障复位", "btnFaultReset", false, 80);
            btnSetOrigin = RailButton("设原点", "btnSetOrigin", false, 80);
            btnRun = RailButton("运行", "btnRun", true, 80);
            btnPause = RailButton("暂停", "btnPause", false, 80);
            btnStop = RailButton("停止", "btnStop", false, 80);
            btnDisable = UiStyles.MakeDangerButton("急停", null, UiStyles.SizeBody);
            btnDisable.AccessibleName = "btnDisable";
            btnDisable.Dock = DockStyle.None;
            btnDisable.Anchor = AnchorStyles.None;
            btnDisable.Size = new Size(80, 26);
            btnDisable.Margin = new Padding(3, 3, 3, 3);

            _hints.SetToolTip(btnEnable, "使能所有已分配 X/Y/Z 轴；未连接时先连接。");
            _hints.SetToolTip(btnFaultReset, "故障复位：清所有轴的驱动故障锁存。");
            _hints.SetToolTip(btnSetOrigin, "设原点：把当前实际位置记为程序坐标 0。");
            _hints.SetToolTip(btnRun, "运行：按 G 代码规划速度剖面并开始 CSP 插补。");
            _hints.SetToolTip(btnPause, "暂停：冻结弧长推进，位置保持当前点。");
            _hints.SetToolTip(btnStop, "停止：终止轨迹推进，位置保持在当前点。");
            _hints.SetToolTip(btnDisable, "急停（去使能）：立即停轨迹 + 全轴松开，任何时候都可点。");

            motion.Controls.Add(btnEnable, 0, 0);
            motion.Controls.Add(btnFaultReset, 1, 0);
            motion.Controls.Add(btnSetOrigin, 0, 1);
            motion.Controls.Add(btnRun, 1, 1);
            motion.Controls.Add(btnPause, 0, 2);
            motion.Controls.Add(btnStop, 1, 2);
            motion.Controls.Add(btnDisable, 0, 3);
            motion.Enabled = false;

            body.Controls.Add(motion, 0, 1);
            body.SetColumnSpan(motion, 2);
            body.SetRowSpan(motion, 4);

            Label hint = UiStyles.MakeHint(
                "急停随时可点。\r\n运行前先在「插补参数」确认进给、加速度与软限位。",
                UiStyles.SizeSmall);
            hint.AccessibleName = "lblOperationHint";
            body.Controls.Add(hint, 0, 5);
            body.SetColumnSpan(hint, 2);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「状态」卡片：总线 / 轴数 / 模式 / 轨迹进度，行高统一 22px，数值右对齐等宽。</summary>
        private System.Windows.Forms.Control BuildStatusCard()
        {
            CardPanel card = UiStyles.MakeCard("状态", "cardStatus");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 22, 22, 40, 54, 0);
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
                Text = "模式: CSP 多轴轨迹插补 (Mode=8) — G01/G02/G03",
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

            lblProgress = new Label
            {
                Dock = DockStyle.Fill,
                Text = "段: - / -    完成: -    进给: -",
                Font = UiStyles.MonoFont(UiStyles.SizeBody, FontStyle.Bold),
                ForeColor = Color.DimGray,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 2, 2, 2)
            };
            lblProgress.AccessibleName = "lblProgress";
            body.Controls.Add(lblProgress, 0, 3);

            Label hint = UiStyles.MakeHint(
                "报警未复位时运行与使能会被闭锁。\r\n" +
                "蓝=编程路径，红=刀位点；报警详情见「报警 / 诊断」卡。",
                UiStyles.SizeSmall);
            hint.AccessibleName = "lblStatusHint";
            body.Controls.Add(hint, 0, 4);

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
                RowCount = 2,
                Margin = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            grid.AccessibleName = "cardGrid";
            for (int i = 0; i < 3; i++)
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3333f));
            for (int i = 0; i < 2; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));

            System.Windows.Forms.Control axesCard = BuildAxesCard();
            grid.Controls.Add(axesCard, 0, 0);
            grid.SetColumnSpan(axesCard, 2);
            grid.Controls.Add(BuildPreviewCard(), 2, 0);
            grid.Controls.Add(BuildGcodeCard(), 0, 1);
            grid.Controls.Add(BuildParamsCard(), 1, 1);
            grid.Controls.Add(BuildAlarmCard(), 2, 1);
            return grid;
        }

        /// <summary>「轴总览」卡片：13 列实时数据表，本质是横向视图，占两列宽（卡片本身仍 ≈1.7:1）。</summary>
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
                EditMode = DataGridViewEditMode.EditOnEnter,
                MultiSelect = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                GridColor = UiStyles.GridLine
            };
            StyleGrid(gridAxes);
            gridAxes.RowTemplate.Height = 22;
            _hints.SetToolTip(gridAxes, "双击「角色」列指定 X/Y/Z 或禁用；行程与最大速度列可直接编辑；出问题的轴整行标红。");

            card.Controls.Add(gridAxes);
            return card;
        }

        /// <summary>「2D 路径预览」卡片：内部画布随卡片比例缩放，不压扁轨迹。</summary>
        private System.Windows.Forms.Control BuildPreviewCard()
        {
            CardPanel card = UiStyles.MakeCard("2D 路径预览", "cardPreview");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 0, 22);
            body.AccessibleName = "previewBody";

            pnlPreview = UiStyles.MakeDoubleBufferedPanel();
            pnlPreview.Dock = DockStyle.Fill;
            pnlPreview.Margin = new Padding(0);
            pnlPreview.BackColor = Color.White;
            pnlPreview.AccessibleName = "previewCanvas";
            body.Controls.Add(pnlPreview, 0, 0);

            Label legend = new Label
            {
                Dock = DockStyle.Fill,
                Text = "蓝 编程路径   红 刀位点   绿 原点",
                Font = UiStyles.UiFont(UiStyles.SizeSmall),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 0, 2, 0)
            };
            legend.AccessibleName = "lblPreviewLegend";
            body.Controls.Add(legend, 0, 1);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>「G 代码」卡片：编辑器 + 四个预设，按钮全部在卡片内。</summary>
        private System.Windows.Forms.Control BuildGcodeCard()
        {
            CardPanel card = UiStyles.MakeCard("G 代码（X/Y/Z · mm）", "cardGcode");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 0, 64);
            body.AccessibleName = "gcodeBody";

            txtGcode = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Multiline = true,
                Name = "txtGcode",
                AccessibleName = "txtGcode",
                ScrollBars = ScrollBars.Vertical,
                WordWrap = false,
                Font = UiStyles.MonoFont(UiStyles.SizeBody),
                BorderStyle = BorderStyle.FixedSingle
            };
            _hints.SetToolTip(txtGcode, "G00/G01 X Y Z F；G02/G03 X Y I J F；进给单位 mm/min，坐标单位 mm。");
            body.Controls.Add(txtGcode, 0, 0);

            TableLayoutPanel presets = new TableLayoutPanel
            {
                ColumnCount = 2,
                RowCount = 2,
                Size = new Size(172, 64),
                Anchor = AnchorStyles.None,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            presets.AccessibleName = "gcodePresets";
            presets.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            presets.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86f));
            presets.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            presets.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            btnPresetRect = RailButton("矩形", "btnPresetRect", false, 80);
            btnPresetCircle = RailButton("圆", "btnPresetCircle", false, 80);
            btnPresetRoundRect = RailButton("圆角矩形", "btnPresetRoundRect", false, 80);
            btnPresetStar = RailButton("五角星", "btnPresetStar", false, 80);
            _hints.SetToolTip(btnPresetRect, "填入矩形走刀 G 代码（G01 直线四段）。");
            _hints.SetToolTip(btnPresetCircle, "填入整圆 G 代码（G02/G03 圆弧）。");
            _hints.SetToolTip(btnPresetRoundRect, "填入圆角矩形 G 代码（直线 + 圆弧）。");
            _hints.SetToolTip(btnPresetStar, "填入五角星 G 代码（连续直线段）。");
            presets.Controls.Add(btnPresetRect, 0, 0);
            presets.Controls.Add(btnPresetCircle, 1, 0);
            presets.Controls.Add(btnPresetRoundRect, 0, 1);
            presets.Controls.Add(btnPresetStar, 1, 1);
            body.Controls.Add(presets, 0, 1);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>
        /// 「插补参数」卡片：进给 / 加速度 / Jerk / 脉冲当量 / 前瞻拐角偏差 + 速度剖面。
        /// 范围与小数位与控制器一致；脉冲当量框只做驱动器实读回显（0 = 未知，拒绝 mm 运行）。
        /// </summary>
        private System.Windows.Forms.Control BuildParamsCard()
        {
            CardPanel card = UiStyles.MakeCard("插补参数", "cardParams");

            TableLayoutPanel grid = UiStyles.MakeFixedGrid(2, 66, 66, 66, 0);
            grid.AccessibleName = "paramsGrid";

            numFeed = UiStyles.MakeNumber(3000m, 1m, 200000m, 0);
            numFeed.ThousandsSeparator = true;
            numFeed.AccessibleName = "numFeed";
            _hints.SetToolTip(numFeed, "进给 F (mm/min)：沿合成路径弧长的目标速度，受加速度与拐角衔接限制。");

            numAccel = UiStyles.MakeNumber(500m, 1m, 1000000m, 0);
            numAccel.ThousandsSeparator = true;
            numAccel.AccessibleName = "numAccel";
            _hints.SetToolTip(numAccel, "最大加速度 (mm/s²)：梯形 / S 曲线规划的上限。");

            numJerk = UiStyles.MakeNumber(5000m, 1m, 100000000m, 0);
            numJerk.ThousandsSeparator = true;
            numJerk.AccessibleName = "numJerk";
            _hints.SetToolTip(numJerk, "Jerk (mm/s³)：仅 S 曲线模式使用，限制加速度变化率。");

            // 脉冲当量只做显示: 连接时按 CiA402 实读 0x608F/0x6091/0x6092 换算回填 (只读)。
            // 手填值仅在勾选 [手动覆盖] 时才生效, 且只补实读失败的轴 — 默认不覆盖。
            numPulsesPerMm = UiStyles.MakeNumber(0m, 0m, 10000000m, 3);
            numPulsesPerMm.ThousandsSeparator = true;
            numPulsesPerMm.ReadOnly = true;
            numPulsesPerMm.AccessibleName = "numPulsesPerMm";
            _hints.SetToolTip(numPulsesPerMm, "脉冲 / mm：连接时由驱动器 CiA402 实读 0x608F/0x6091/0x6092 换算回填（只读）。0 = 未知，此时拒绝 mm 运行。");

            chkManualPulses = new CheckBox
            {
                Text = "手动覆盖",
                Dock = DockStyle.Fill,
                Font = UiStyles.UiFont(UiStyles.SizeBody),
                Margin = new Padding(0),
                UseMnemonic = false,
                AccessibleName = "chkManualPulses"
            };
            _hints.SetToolTip(chkManualPulses, "手动覆盖脉冲当量（默认关闭）：勾选后手填值只用于实读失败的轴，界面与日志标注 [手动覆盖]；实读成功时仍以实读值为准。");

            numJunctionDev = UiStyles.MakeNumber(0.005m, 0.001m, 10m, 3);
            numJunctionDev.Increment = 0.001m;
            numJunctionDev.AccessibleName = "numJunctionDev";
            _hints.SetToolTip(numJunctionDev, "前瞻拐角偏差 δ (mm)：GRBL 衔接速度的容差，越小拐角越慢。");

            grid.Controls.Add(UiStyles.MakeLabeledField("进给 F (mm/min)", numFeed), 0, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("最大加速度 (mm/s²)", numAccel), 1, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("Jerk (mm/s³, S 曲线)", numJerk), 0, 1);

            // 脉冲当量框 + [手动覆盖] 勾选同一格: 默认只读回显, 勾选后才允许手填。
            TableLayoutPanel pulseBox = UiStyles.MakeGrid(2, 1);
            pulseBox.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100f);
            pulseBox.ColumnStyles[1] = new ColumnStyle(SizeType.Absolute, 84f);
            pulseBox.AccessibleName = "pulseField";
            pulseBox.Controls.Add(numPulsesPerMm, 0, 0);
            pulseBox.Controls.Add(chkManualPulses, 1, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("脉冲 / mm (实读)", pulseBox), 1, 1);

            grid.Controls.Add(UiStyles.MakeLabeledField("前瞻拐角偏差 δ (mm)", numJunctionDev), 0, 2);
            grid.Controls.Add(BuildProfileField(), 1, 2);

            Label hint = UiStyles.MakeHint(
                "速度剖面影响拐角衔接与机械冲击；脉冲当量由驱动器 0x608F / 0x6091 / 0x6092 实读换算，界面只做回显。\r\n" +
                "Jerk 仅 S 曲线模式生效；前瞻拐角偏差越小，拐角衔接越慢。",
                UiStyles.SizeSmall);
            hint.AccessibleName = "lblParamsHint";
            grid.Controls.Add(hint, 0, 3);
            grid.SetColumnSpan(hint, 2);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>速度剖面：上行小标签 + 两个单选，与字段框同高。</summary>
        private System.Windows.Forms.Control BuildProfileField()
        {
            TableLayoutPanel box = UiStyles.MakeGrid(1, 2);
            box.RowStyles[0] = new RowStyle(SizeType.Absolute, 15f);
            box.RowStyles[1] = new RowStyle(SizeType.Percent, 100f);
            box.Margin = new Padding(4, 3, 4, 3);
            box.AccessibleName = "profileField";

            Label label = UiStyles.FieldCaption("速度剖面");
            label.Margin = new Padding(0);
            box.Controls.Add(label, 0, 0);

            TableLayoutPanel radios = UiStyles.MakeGrid(2, 1);
            radios.Margin = new Padding(0);
            radios.AccessibleName = "profileRadios";

            rbTrapezoid = new RadioButton
            {
                Dock = DockStyle.Fill,
                Text = "梯形",
                Checked = true,
                Font = UiStyles.UiFont(UiStyles.SizeBody),
                Margin = new Padding(0),
                UseMnemonic = false,
                AccessibleName = "rbTrapezoid"
            };
            rbSCurve = new RadioButton
            {
                Dock = DockStyle.Fill,
                Text = "S 曲线",
                Font = UiStyles.UiFont(UiStyles.SizeBody),
                Margin = new Padding(0),
                UseMnemonic = false,
                AccessibleName = "rbSCurve"
            };
            radios.Controls.Add(rbTrapezoid, 0, 0);
            radios.Controls.Add(rbSCurve, 1, 0);
            box.Controls.Add(radios, 0, 1);
            return box;
        }

        /// <summary>「报警 / 诊断」卡片：横幅 + 复位按钮 + 实时报警列表，报警域集中在一张卡。</summary>
        private System.Windows.Forms.Control BuildAlarmCard()
        {
            CardPanel card = UiStyles.MakeCard("报警 / 诊断", "cardAlarms");

            TableLayoutPanel body = UiStyles.MakeFixedGrid(1, 94, 0);
            body.AccessibleName = "alarmBody";

            // 报警横幅：底色由 RefreshAlarmUI 按级别切换，这里只搭容器。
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

            banner.Controls.Add(lblAlarmBanner, 0, 0);
            banner.Controls.Add(lblAlarmCount, 0, 1);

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
