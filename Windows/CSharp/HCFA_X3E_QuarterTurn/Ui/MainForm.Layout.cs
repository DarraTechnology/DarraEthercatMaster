using System;
using System.Drawing;
using System.Windows.Forms;
using HCFA_X3E_QuarterTurn.Ui;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 主界面布局（partial）：1280×840 固定稿，左栏 248px（卡片 236）「操作」+「当前状态」两张竖卡，
    /// 右侧 2 列 × 2 行四张卡：「总线数据」「驱动数据」「运行参数」「运行日志」。
    /// 一个卡片只放一个功能域；一行控制逻辑都不碰，控件只由 MainForm 的刷新方法喂值。
    /// </summary>
    internal sealed partial class MainForm : Form
    {
        private const int LEFT_RAIL_WIDTH = 248;
        private const int OPERATION_CARD_HEIGHT = 262;  // 248px 列宽 → 236×250 卡片，按钮区占比 ≤2/3
        private const int BUTTON_ROW_HEIGHT = 34;       // 行高 34 - 上下间距 6 = 按钮高 28
        private const int BUTTON_HEIGHT = 28;
        private const int BUTTON_SIDE_PADDING = 16;     // 文本左右各 16 → 列宽 = 文本 + 32
        private const int BUTTON_MIN_WIDTH = 80;
        private const int BUTTON_MAX_WIDTH = 160;
        private const int CONTENT_ROW_HEIGHT = 22;      // 内容卡统一行高
        private const int BUS_METRIC_COUNT = 8;         // 指标 0–7：总线侧

        // 指标名称与顺序 = 刷新代码里 _valueLabels[0..13] 的下标，改顺序必须同步改刷新侧。
        private static readonly string[] MetricNames =
        {
            "总线", "从站 AL",
            "链路", "WKC",
            "周期", "抖动",
            "错误计数", "周期计数",
            "驱动 6041", "错误 603F",
            "厂商故障", "诊断 10F3",
            "位置 6064", "模式 6061"
        };

        // 每个指标值的可访问名：供布局自检去重与 AI 注入按名取值，一控件一名。
        private static readonly string[] MetricAccessibleNames =
        {
            "lblMetricBus", "lblMetricSlaveAl",
            "lblMetricLink", "lblMetricWkc",
            "lblMetricCycle", "lblMetricJitter",
            "lblMetricErrorCount", "lblMetricCycleCount",
            "lblMetricDriveStatus", "lblMetricErrorCode",
            "lblMetricVendorFault", "lblMetricDiag10F3",
            "lblMetricActualPosition", "lblMetricMode"
        };

        // ---------------------------------------------------------------- 根布局

        /// <summary>
        /// 根布局：四周外边距 12px，卡片之间 12px（卡片自身外边距 6+6）。
        /// 窗口顶部不放横向按钮条，所有按钮都在左栏「操作」卡片里（布局自检按父链判定）。
        /// </summary>
        private void BuildRootGrid(out Label statusLabel)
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

            root.Controls.Add(BuildLeftColumn(out statusLabel), 0, 0);
            root.Controls.Add(BuildCardGrid(), 1, 0);
        }

        // ---------------------------------------------------------------- 左栏

        private System.Windows.Forms.Control BuildLeftColumn(out Label statusLabel)
        {
            TableLayoutPanel column = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            column.AccessibleName = "leftColumn";
            column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            column.RowStyles.Add(new RowStyle(SizeType.Absolute, OPERATION_CARD_HEIGHT));
            column.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            column.Controls.Add(BuildOperationCard(), 0, 0);
            column.Controls.Add(BuildStatusCard(out statusLabel), 0, 1);
            return column;
        }

        /// <summary>
        /// 「操作」卡片：连接 / 使能 / 开始 / 故障复位四个按钮竖向排成一列（不排横向长条）。
        /// 按钮宽度按最长文案量出来（文本 + 左右各 16px，封顶 160），不随卡片拉伸，右侧留白。
        /// </summary>
        private System.Windows.Forms.Control BuildOperationCard()
        {
            CardPanel card = UiStyles.MakeCard("操作", "operationRail");
            card.Padding = new Padding(10, 26, 10, 10);

            int buttonWidth = MeasureButtonWidth("① 连接", "② 使能", "③ 开始", "故障复位");
            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 6,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = "operationBody";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, buttonWidth));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));   // 按钮右侧留白
            for (int i = 0; i < 4; i++)
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, BUTTON_ROW_HEIGHT));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));   // 流程提示，固定 9pt 两行
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // 余量留白

            _connectButton = MakeRailButton("① 连接", "btnConnect", ConnectClicked, true, buttonWidth);
            _enableButton = MakeRailButton("② 使能", "btnEnable", EnableClicked, true, buttonWidth);
            _startButton = MakeRailButton("③ 开始", "btnStart", StartClicked, true, buttonWidth);
            _resetButton = MakeRailButton("故障复位", "btnReset", ResetClicked, false, buttonWidth);
            body.Controls.Add(_connectButton, 0, 0);
            body.Controls.Add(_enableButton, 0, 1);
            body.Controls.Add(_startButton, 0, 2);
            body.Controls.Add(_resetButton, 0, 3);

            Label note = new Label
            {
                Dock = DockStyle.Fill,
                Text = "连接只到 SafeOp · 使能才进 OP · 开始才写 607A",
                Font = UiStyles.UiFont(9f),
                ForeColor = UiStyles.CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = false,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 3, 4, 0)
            };
            note.AccessibleName = "lblFlowNote";
            body.Controls.Add(note, 0, 4);
            body.SetColumnSpan(note, 2);

            card.Controls.Add(body);
            return card;
        }

        /// <summary>按钮列宽 = 最长文案量测宽 + 左右各 16px，夹在 [80, 160] 之间。</summary>
        private static int MeasureButtonWidth(params string[] texts)
        {
            Font font = UiStyles.UiFont(9f);
            int maxText = 0;
            for (int i = 0; i < texts.Length; i++)
            {
                int width = TextRenderer.MeasureText(texts[i], font).Width;
                if (width > maxText)
                    maxText = width;
            }
            int width2 = maxText + BUTTON_SIDE_PADDING * 2;
            if (width2 < BUTTON_MIN_WIDTH)
                width2 = BUTTON_MIN_WIDTH;
            if (width2 > BUTTON_MAX_WIDTH)
                width2 = BUTTON_MAX_WIDTH;
            return width2;
        }

        /// <summary>左栏按钮：固定尺寸 28 高；不 Dock、不左右 Anchor，宽度不随卡片拉伸。</summary>
        private static Button MakeRailButton(string text, string accessibleName, EventHandler handler, bool primary,
            int width)
        {
            Button button = primary
                ? UiStyles.MakePrimaryButton(text, handler, 9f)
                : UiStyles.MakeButton(text, Color.Empty, handler, Color.Empty, 9f);
            button.AccessibleName = accessibleName;
            button.Dock = DockStyle.None;
            button.Size = new Size(width, BUTTON_HEIGHT);
            button.Margin = new Padding(0, 3, 0, 3);
            button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            return button;
        }

        /// <summary>
        /// 「当前状态」卡片：连接 / 使能 / 运行 / 复位四个流程读数（行高 22）+ 状态消息。
        /// 实时数值在右栏数据卡，这里只管流程状态，两个分区不重复。
        /// </summary>
        private System.Windows.Forms.Control BuildStatusCard(out Label statusLabel)
        {
            CardPanel card = UiStyles.MakeCard("当前状态", "statusPanel");
            card.Padding = new Padding(10, 26, 10, 10);

            TableLayoutPanel body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            body.AccessibleName = "statusBody";
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 4; i++)
                body.RowStyles.Add(new RowStyle(SizeType.Absolute, CONTENT_ROW_HEIGHT));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 10f));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            body.Controls.Add(MakeStatusReadout("连接", "lblStepConnect", out _connectProgress), 0, 0);
            body.Controls.Add(MakeStatusReadout("使能", "lblStepEnable", out _enableProgress), 0, 1);
            body.Controls.Add(MakeStatusReadout("运行", "lblStepRun", out _runProgress), 0, 2);
            body.Controls.Add(MakeStatusReadout("复位", "lblStepReset", out _resetProgress), 0, 3);

            statusLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = UiStyles.UiFont(9f),
                ForeColor = UiStyles.StatusText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                BackColor = UiStyles.StatusBack,
                Margin = new Padding(2, 4, 2, 2),
                Padding = new Padding(6, 5, 6, 5)
            };
            statusLabel.AccessibleName = "lblStatusMessage";
            body.Controls.Add(statusLabel, 0, 5);

            card.Controls.Add(body);
            return card;
        }

        private static System.Windows.Forms.Control MakeStatusReadout(string caption, string accessibleName, out Label value)
        {
            System.Windows.Forms.Control cell = UiStyles.MakeReadout(caption, 34, out value);
            cell.AccessibleName = accessibleName + "Cell";
            value.AccessibleName = accessibleName;
            return cell;
        }

        // ---------------------------------------------------------------- 右侧卡片

        /// <summary>
        /// 右侧 2×2：左上「总线数据」、右上「驱动数据」、左下「运行参数」、右下「运行日志」。
        /// 按使用频率从左上到右下排：先看总线，再看驱动，参数与日志靠后。
        /// </summary>
        private System.Windows.Forms.Control BuildCardGrid()
        {
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                Margin = new Padding(0),
                BackColor = UiStyles.FormBack
            };
            grid.AccessibleName = "cardGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 45f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 55f));

            grid.Controls.Add(BuildMetricCard("总线数据", "cardBusData", "busMetricGrid", 0, BUS_METRIC_COUNT), 0, 0);
            grid.Controls.Add(BuildMetricCard("驱动数据", "cardDriveData", "driveMetricGrid",
                BUS_METRIC_COUNT, MetricNames.Length - BUS_METRIC_COUNT), 1, 0);
            grid.Controls.Add(BuildConfigCard(), 0, 1);
            grid.Controls.Add(BuildLogCard(), 1, 1);
            return grid;
        }

        /// <summary>数据卡：每个指标一行（行高 22），标签左对齐、数值右对齐等宽；一个指标只出现一次。</summary>
        private System.Windows.Forms.Control BuildMetricCard(string title, string accessibleName, string gridName,
            int startIndex, int count)
        {
            CardPanel card = UiStyles.MakeCard(title, accessibleName);
            card.Padding = new Padding(10, 26, 10, 10);

            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = count + 1,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = gridName;
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < count; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, CONTENT_ROW_HEIGHT));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // 余量留白，行高保持 22
            for (int i = 0; i < count; i++)
                grid.Controls.Add(MakeMetricRow(startIndex + i), 0, i);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>指标行：左 9pt 灰标签 + 右 9pt 等宽粗值（右对齐）。</summary>
        private TableLayoutPanel MakeMetricRow(int index)
        {
            TableLayoutPanel row = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            row.AccessibleName = "metricRow" + index;
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96f));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            Label caption = UiStyles.FieldCaption(MetricNames[index]);
            _valueLabels[index] = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = UiStyles.MonoFont(9f, FontStyle.Bold),
                ForeColor = UiStyles.ValueText,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(0, 0, 2, 0),
                AccessibleName = MetricAccessibleNames[index]
            };
            row.Controls.Add(caption, 0, 0);
            row.Controls.Add(_valueLabels[index], 1, 0);
            return row;
        }

        /// <summary>「运行参数」卡片：PPR / 位置误差阈值 / 最大漂移圈数 / 节拍 + 一行说明。</summary>
        private System.Windows.Forms.Control BuildConfigCard()
        {
            CardPanel card = UiStyles.MakeCard("运行参数", "cardConfig");

            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 3,
                Margin = new Padding(0),
                BackColor = Color.Transparent
            };
            grid.AccessibleName = "configGrid";
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 76f));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 76f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

            _pprBox = UiStyles.MakeNumber(131072, 1, 100000000, 0, "numPpr");
            _errorThresholdBox = UiStyles.MakeNumber(20, 1, 1000000, 0, "numErrorThreshold");
            _maxDriftBox = UiStyles.MakeNumber(10, 1, 1000, 0, "numMaxDrift");
            _pprBox.ValueChanged += (s, e) => _ppr = Decimal.ToInt32(_pprBox.Value);
            _errorThresholdBox.ValueChanged += (s, e) => _errorThreshold = Decimal.ToInt32(_errorThresholdBox.Value);
            _maxDriftBox.ValueChanged += (s, e) => _maxDriftTurns = Decimal.ToInt32(_maxDriftBox.Value);

            // 节拍已按实机验证。改快 607A 更新（缩短转/停时间或加大阶跃）容易报 0x7500。
            Label beat = new Label
            {
                Dock = DockStyle.Fill,
                Text = PdoQuarterStep.Stamp + "  " + PdoQuarterStep.MoveMs + "ms 转 1/4，停 " +
                    PdoQuarterStep.DwellMs + "ms",
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = UiStyles.TitleBlue,
                Font = UiStyles.UiFont(9f),
                AutoEllipsis = false,
                UseMnemonic = false,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            beat.AccessibleName = "lblBeat";

            grid.Controls.Add(UiStyles.MakeLabeledField("脉冲 / 圈（PPR）", _pprBox), 0, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("位置误差阈值（脉冲）", _errorThresholdBox), 1, 0);
            grid.Controls.Add(UiStyles.MakeLabeledField("最大漂移圈数（±）", _maxDriftBox), 0, 1);
            grid.Controls.Add(UiStyles.MakeLabeledField("节拍", beat), 1, 1);

            Label hint = UiStyles.MakeHint(
                "PPR 与最大漂移在连接后锁定；阶跃过大易触发 0x7500。",
                9f);
            hint.AccessibleName = "lblConfigHint";
            grid.Controls.Add(hint, 0, 2);
            grid.SetColumnSpan(hint, 2);

            card.Controls.Add(grid);
            return card;
        }

        /// <summary>「运行日志」卡片：圆角卡片内嵌等宽日志框，纵向滚动。</summary>
        private System.Windows.Forms.Control BuildLogCard()
        {
            CardPanel card = UiStyles.MakeCard("运行日志", "cardLog");
            card.Padding = new Padding(10, 26, 10, 10);
            _logBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                Font = UiStyles.LogFont(),
                BackColor = Color.White,
                AccessibleName = "logBox"
            };
            card.Controls.Add(_logBox);
            return card;
        }
    }
}
