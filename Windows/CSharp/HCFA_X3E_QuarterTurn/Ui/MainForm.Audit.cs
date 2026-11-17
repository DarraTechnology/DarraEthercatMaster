using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using HCFA_X3E_QuarterTurn.Ui;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 程序化界面自检（partial）：按钮尺寸统一 / 卡片宽高比 / 卡片内容项 / 字号种类 / 浮放控件 / 重复控件。
    /// 只读界面树与内存模型，不需要总线、不需要 DENI，不截图；最后一行固定 RESULT: PASS 或 RESULT: FAIL。
    /// </summary>
    internal sealed partial class MainForm : Form
    {
        private static readonly string[] RequiredCardNames =
        {
            "operationRail", "statusPanel", "cardBusData", "cardDriveData", "cardConfig", "cardLog"
        };

        private static readonly string[] RequiredUniqueNames =
        {
            "btnConnect", "btnEnable", "btnStart", "btnReset",
            "numPpr", "numErrorThreshold", "numMaxDrift", "logBox",
            "lblStatusMessage", "lblStepConnect", "lblStepEnable", "lblStepRun", "lblStepReset",
            "lblMetricBus", "lblMetricSlaveAl", "lblMetricLink", "lblMetricWkc",
            "lblMetricCycle", "lblMetricJitter", "lblMetricErrorCount", "lblMetricCycleCount",
            "lblMetricDriveStatus", "lblMetricErrorCode", "lblMetricVendorFault", "lblMetricDiag10F3",
            "lblMetricActualPosition", "lblMetricMode",
            "operationRail", "statusPanel", "cardBusData", "cardDriveData", "cardConfig", "cardLog"
        };

        // 卡片功能域：报告里按可访问名给出，一个卡片只描述一个域。
        private static string CardDomain(string accessibleName)
        {
            switch (accessibleName)
            {
                case "operationRail": return "操作（连接 / 使能 / 开始 / 故障复位）";
                case "statusPanel": return "当前状态（流程进度 + 状态消息）";
                case "cardBusData": return "总线数据（主站 / 链路 / WKC / 周期）";
                case "cardDriveData": return "驱动数据（CiA402 状态 / 错误 / 位置）";
                case "cardConfig": return "运行参数（PPR / 误差阈值 / 漂移 / 节拍）";
                case "cardLog": return "运行日志";
                default: return "—";
            }
        }

        /// <summary>
        /// 布局自检。判据：
        /// ① 视觉容器宽/高 ≤2.0（不能是横向长条）；
        /// ② 卡片宽高比 ∈ [0.4, 2.0]（既不能横条也不能细长条）；
        /// ③ 按钮高度 24–28、宽度 ≤160、同卡同宽同高、最小点击区 ≥80×24、按钮区 ≤2/3、不拉伸/不全宽/不半宽；
        /// ④ 每个卡片内容项 ≤12；内容行高 22、标签左对齐、数值右对齐且等宽；
        /// ⑤ 全窗体字号种类 ≤3；
        /// ⑥ 同一语义的控件只出现一次（可访问名 / 按钮文案 / 指标名唯一）；
        /// ⑦ 交互控件全部在卡片内（浮放 = 0）；
        /// ⑧ 状态 / 数据 / 日志分区各一张卡片，日志可见 ≥3 行。
        /// </summary>
        public string RunLayoutAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== HCFA X3E 界面布局自检 ===");
            int failures = 0;

            List<System.Windows.Forms.Control> containers = new List<System.Windows.Forms.Control>();
            CollectVisualContainers(this, containers);
            containers.Sort(delegate (System.Windows.Forms.Control a, System.Windows.Forms.Control b)
            {
                return string.CompareOrdinal(ContainerName(a), ContainerName(b));
            });
            List<CardPanel> cards = new List<CardPanel>();
            CollectCards(this, cards);
            cards.Sort(delegate (CardPanel a, CardPanel b)
            {
                return string.CompareOrdinal(a.AccessibleName, b.AccessibleName);
            });
            List<Button> buttons = new List<Button>();
            CollectButtons(this, buttons);

            // ① 视觉容器宽/高：横向长条不合规（纵向卡片不受限）。
            report.AppendLine("[1] 视觉容器宽/高（必须 ≤2.0；纵向不受限）");
            double maxWidthHeight = 0.0;
            for (int i = 0; i < containers.Count; i++)
            {
                System.Windows.Forms.Control container = containers[i];
                int w = container.Width;
                int h = container.Height;
                double ratio = h > 0 ? (double)w / h : 0.0;
                bool ok = w > 0 && h > 0 && w <= h * 2;
                if (ratio > maxWidthHeight)
                    maxWidthHeight = ratio;
                if (!ok)
                    failures++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-18} {1,-6} {2,4} × {3,-4}  宽/高 {4,5:F2}   {5}",
                    ContainerName(container), ContainerKind(container), w, h, ratio,
                    ok ? "OK" : "FAIL"));
            }
            report.AppendLine("    视觉容器 " + containers.Count + " 个，最大宽/高 " +
                maxWidthHeight.ToString("F2", CultureInfo.InvariantCulture) + "（上限 2.00）");
            List<System.Windows.Forms.Control> structural = new List<System.Windows.Forms.Control>();
            CollectStructuralGrids(this, structural);
            report.AppendLine("    透明布局网格 " + structural.Count + " 个（只排布不渲染，不按面板计）");

            // ② 卡片宽高比 [0.4, 2.0]。
            report.AppendLine("[2] 卡片宽高比（必须在 0.4–2.0；横条或细长条都不合规）");
            for (int i = 0; i < cards.Count; i++)
            {
                CardPanel card = cards[i];
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                bool ok = card.Width > 0 && card.Height > 0 && ratio >= 0.4 && ratio <= 2.0;
                if (!ok)
                    failures++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-14}「{1}」 {2,4} × {3,-4}  宽/高 {4,5:F2}   {5}",
                    card.AccessibleName, card.Title, card.Width, card.Height, ratio, ok ? "OK" : "FAIL"));
            }

            // ②b 卡片外边距（间距 12）、标题条 24–28、内边距 10–12、根布局四周 12。
            bool cardChromeOk = cards.Count > 0;
            int headerHeight = -1;
            for (int i = 0; i < cards.Count; i++)
            {
                CardPanel card = cards[i];
                if (card.Margin.Left != 6 || card.Margin.Right != 6 ||
                    card.Margin.Top != 6 || card.Margin.Bottom != 6)
                    cardChromeOk = false;
                if (card.Padding.Left < 10 || card.Padding.Left > 12 ||
                    card.Padding.Right < 10 || card.Padding.Right > 12 ||
                    card.Padding.Bottom < 10 || card.Padding.Bottom > 12)
                    cardChromeOk = false;
                if (card.Padding.Top < 24 || card.Padding.Top > 28)
                    cardChromeOk = false;
                if (headerHeight < 0)
                    headerHeight = card.Padding.Top;
            }
            TableLayoutPanel rootPanel = FindByAccessibleName(this, "rootLayout") as TableLayoutPanel;
            bool rootMarginOk = rootPanel != null &&
                rootPanel.Padding.Left == 12 && rootPanel.Padding.Top == 12 &&
                rootPanel.Padding.Right == 12 && rootPanel.Padding.Bottom == 12;
            report.AppendLine("    卡片外边距 6（卡间距 12）、标题条 " + headerHeight +
                "（判据 24–28）、左右/下内边距 10–12、根布局四周 12：" +
                (cardChromeOk && rootMarginOk ? "OK" : "FAIL"));
            if (!cardChromeOk || !rootMarginOk)
                failures++;

            // ③ 按钮尺寸：上限 28×160、同卡同宽同高、按钮区 ≤2/3、不拉伸 / 不全宽 / 不半宽 / 不 Dock 拉伸。
            report.AppendLine("[3] 按钮尺寸（高度 24–28、宽度 ≤160、同卡同宽、按钮区 ≤2/3、浮放 0）");
            List<int> heights = new List<int>();
            List<int> widths = new List<int>();
            int floating = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (!button.Visible)
                    continue;
                heights.Add(button.Height);
                widths.Add(button.Width);
                CardPanel card = FindCardAncestor(button);
                if (card == null)
                    floating++;
            }
            double heightVariance = Variance(heights);
            report.AppendLine("    按钮 " + heights.Count + " 个，高度集合 " + SetText(heights) +
                " px（min " + (heights.Count == 0 ? "—" : MinOf(heights).ToString()) +
                " / max " + (heights.Count == 0 ? "—" : MaxOf(heights).ToString()) +
                "），方差 " + heightVariance.ToString("F2", CultureInfo.InvariantCulture) + "：" +
                (heightVariance == 0.0 ? "OK" : "FAIL"));
            if (heightVariance != 0.0)
                failures++;

            int heightViolations = 0;
            for (int i = 0; i < heights.Count; i++)
                if (heights[i] < 24 || heights[i] > 28)
                    heightViolations++;
            report.AppendLine("    高度上下限 24–28 px，超限 " + heightViolations + " 个" +
                (heights.Count == 0 ? "" : "，最大 " + MaxOf(heights) + " px") + "：" +
                (heightViolations == 0 ? "OK" : "FAIL"));
            if (heightViolations > 0)
                failures++;

            int widthViolations = 0;
            for (int i = 0; i < widths.Count; i++)
                if (widths[i] > 160)
                    widthViolations++;
            report.AppendLine("    宽度上限 160 px，超限 " + widthViolations + " 个，最大 " +
                (widths.Count == 0 ? "—" : MaxOf(widths).ToString()) + " px：" +
                (widthViolations == 0 ? "OK" : "FAIL"));
            if (widthViolations > 0)
                failures++;

            Dictionary<CardPanel, List<int>> cardWidths = new Dictionary<CardPanel, List<int>>();
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (!button.Visible)
                    continue;
                CardPanel card = FindCardAncestor(button);
                if (card == null)
                    continue;
                List<int> list;
                if (!cardWidths.TryGetValue(card, out list))
                {
                    list = new List<int>();
                    cardWidths[card] = list;
                }
                list.Add(button.Width);
            }
            bool allSameWidth = true;
            foreach (KeyValuePair<CardPanel, List<int>> pair in cardWidths)
            {
                double variance = Variance(pair.Value);
                bool ok = variance == 0.0;
                if (!ok)
                    allSameWidth = false;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    卡片「{0}」按钮宽度集合 {1} px，方差 {2:F2}：{3}",
                    pair.Key.Title, SetText(pair.Value), variance, ok ? "OK" : "FAIL"));
            }
            if (!allSameWidth)
                failures++;

            int minWidth = widths.Count == 0 ? 0 : MinOf(widths);
            int minHeight = heights.Count == 0 ? 0 : MinOf(heights);
            bool clickAreaOk = widths.Count > 0 && minWidth >= 80 && minHeight >= 24;
            report.AppendLine("    最小点击区 " + minWidth + " × " + minHeight +
                " px（判据 ≥80×24）：" + (clickAreaOk ? "OK" : "FAIL"));
            if (!clickAreaOk)
                failures++;

            report.AppendLine("    浮放按钮（父链无卡片）" + floating + " 个（必须 0）：" +
                (floating == 0 ? "OK" : "FAIL"));
            if (floating > 0)
                failures++;

            // ③b 不拉伸 / 不全宽 / 不半宽 / 不 Dock 或左右 Anchor 拉伸。
            report.AppendLine("    按钮宽度对照（实际 / 文本量测 / 所需 = 文本+32 / 差值）");
            int stretched = 0;
            int fullWidth = 0;
            int halfWidth = 0;
            int dockAnchored = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (!button.Visible)
                    continue;
                CardPanel card = FindCardAncestor(button);
                if (card == null)
                    continue;
                int measured = TextRenderer.MeasureText(button.Text, button.Font).Width;
                int required = measured + BUTTON_SIDE_PADDING * 2;
                int diff = button.Width - required;
                int contentWidth = card.ClientSize.Width - card.Padding.Horizontal;
                bool stretchOk = diff <= 40;
                bool full = contentWidth > 0 && button.Width >= contentWidth * 0.9;
                bool half = contentWidth > 0 &&
                    button.Width >= contentWidth * 0.45 && button.Width <= contentWidth * 0.55;
                bool dock = button.Dock != DockStyle.None;
                bool anchorLeftRight =
                    (button.Anchor & (AnchorStyles.Left | AnchorStyles.Right)) ==
                    (AnchorStyles.Left | AnchorStyles.Right);
                if (!stretchOk) stretched++;
                if (full) fullWidth++;
                if (half) halfWidth++;
                if (dock || anchorLeftRight) dockAnchored++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "      {0,-10}「{1}」 实际 {2}×{3} | 文本 {4} | 所需 {5} | 差 {6} | 卡内容宽 {7} | 拉伸{8} 全宽{9} 半宽{10} Dock/Anchor{11}",
                    button.AccessibleName, button.Text, button.Width, button.Height,
                    measured, required, diff, contentWidth,
                    stretchOk ? "否" : "是", full ? "是" : "否", half ? "是" : "否",
                    (dock || anchorLeftRight) ? "是" : "否"));
            }
            report.AppendLine("    拉伸（实际-所需 >40px）" + stretched + " 个；全宽（≥90% 卡内容宽）" +
                fullWidth + " 个；半宽（45–55% 卡内容宽）" + halfWidth + " 个；Dock/左右 Anchor " +
                dockAnchored + " 个：" +
                (stretched == 0 && fullWidth == 0 && halfWidth == 0 && dockAnchored == 0 ? "OK" : "FAIL"));
            if (stretched > 0 || fullWidth > 0 || halfWidth > 0 || dockAnchored > 0)
                failures++;

            // ③c 按钮区总高 / 卡片内容高 ≤2/3；按钮间距 ≥6；左右内边距 ≥8。
            report.AppendLine("    按钮区总高 / 卡片内容高（判据 ≤2/3）");
            bool areaOk = true;
            int minGap = int.MaxValue;
            int minInset = int.MaxValue;
            foreach (KeyValuePair<CardPanel, List<int>> pair in cardWidths)
            {
                CardPanel card = pair.Key;
                List<Button> cardButtons = new List<Button>();
                for (int i = 0; i < buttons.Count; i++)
                {
                    if (buttons[i].Visible && ReferenceEquals(FindCardAncestor(buttons[i]), card))
                        cardButtons.Add(buttons[i]);
                }
                int top = int.MaxValue;
                int bottom = int.MinValue;
                for (int i = 0; i < cardButtons.Count; i++)
                {
                    Button button = cardButtons[i];
                    Point local = card.PointToClient(button.PointToScreen(Point.Empty));
                    if (local.Y < top) top = local.Y;
                    if (local.Y + button.Height > bottom) bottom = local.Y + button.Height;
                    int leftInset = local.X;
                    int rightInset = card.ClientSize.Width - (local.X + button.Width);
                    int inset = Math.Min(leftInset, rightInset);
                    if (inset < minInset) minInset = inset;
                }
                cardButtons.Sort(delegate (Button a, Button b)
                {
                    return card.PointToClient(a.PointToScreen(Point.Empty)).Y
                        .CompareTo(card.PointToClient(b.PointToScreen(Point.Empty)).Y);
                });
                for (int i = 1; i < cardButtons.Count; i++)
                {
                    Button previous = cardButtons[i - 1];
                    Button current = cardButtons[i];
                    int previousBottom = card.PointToClient(previous.PointToScreen(Point.Empty)).Y + previous.Height;
                    int currentTop = card.PointToClient(current.PointToScreen(Point.Empty)).Y;
                    int gap = currentTop - previousBottom;
                    if (gap < minGap) minGap = gap;
                }
                int contentHeight = card.ClientSize.Height - card.Padding.Vertical;
                int areaHeight = bottom > top ? bottom - top : 0;
                double ratio = contentHeight > 0 ? (double)areaHeight / contentHeight : 0.0;
                bool ok = ratio <= (2.0 / 3.0) + 0.0001;
                if (!ok) areaOk = false;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "      「{0}」 {1} / {2} = {3:F2}：{4}",
                    card.Title, areaHeight, contentHeight, ratio, ok ? "OK" : "FAIL"));
            }
            bool gapOk = minGap == int.MaxValue || minGap >= 6;
            bool insetOk = minInset == int.MaxValue || minInset >= 8;
            report.AppendLine("    按钮最小垂直间距 " + (minGap == int.MaxValue ? "—" : minGap.ToString()) +
                " px（判据 ≥6），最小左右内边距 " + (minInset == int.MaxValue ? "—" : minInset.ToString()) +
                " px（判据 ≥8）：" + (gapOk && insetOk ? "OK" : "FAIL"));
            if (!areaOk || !gapOk || !insetOk)
                failures++;

            // ④ 卡片内容项 ≤12。
            report.AppendLine("[4] 卡片内容项（卡片内容容器直接子项，必须 ≤12）");
            for (int i = 0; i < cards.Count; i++)
            {
                CardPanel card = cards[i];
                int items = CountCardItems(card);
                bool ok = items <= 12;
                if (!ok)
                    failures++;
                report.AppendLine("    " + card.AccessibleName + "「" + card.Title + "」内容项 " +
                    items + "：" + (ok ? "OK" : "FAIL（需拆卡）"));
            }

            // ④b 内容行高 22 + 对齐 + 等宽。
            report.AppendLine("[4b] 内容行高与对齐（行高 22；标签左对齐、数值右对齐、等宽）");
            List<System.Windows.Forms.Control> contentRows = new List<System.Windows.Forms.Control>();
            CollectByPrefix(this, "metricRow", contentRows);
            string[] statusCells =
            {
                "lblStepConnectCell", "lblStepEnableCell", "lblStepRunCell", "lblStepResetCell"
            };
            for (int i = 0; i < statusCells.Length; i++)
            {
                System.Windows.Forms.Control cell = FindByAccessibleName(this, statusCells[i]);
                if (cell != null)
                    contentRows.Add(cell);
            }
            List<int> rowHeights = new List<int>();
            int alignViolations = 0;
            for (int i = 0; i < contentRows.Count; i++)
            {
                System.Windows.Forms.Control row = contentRows[i];
                rowHeights.Add(row.Height);
                if (row.Controls.Count < 2)
                {
                    alignViolations++;
                    continue;
                }
                Label caption = row.Controls[0] as Label;
                Label value = row.Controls[1] as Label;
                bool captionOk = caption != null && caption.TextAlign == ContentAlignment.MiddleLeft;
                bool valueOk = value != null && value.TextAlign == ContentAlignment.MiddleRight;
                bool monoOk = value != null &&
                    string.Equals(value.Font.FontFamily.Name, "Consolas", StringComparison.OrdinalIgnoreCase);
                if (!captionOk || !valueOk || !monoOk)
                    alignViolations++;
            }
            bool rowHeightOk = rowHeights.Count > 0;
            for (int i = 0; i < rowHeights.Count; i++)
                if (rowHeights[i] != CONTENT_ROW_HEIGHT)
                    rowHeightOk = false;
            report.AppendLine("    内容行 " + contentRows.Count + " 行，行高集合 " + SetText(rowHeights) +
                " px（判据 22）：" + (rowHeightOk ? "OK" : "FAIL"));
            if (!rowHeightOk)
                failures++;
            report.AppendLine("    对齐 / 等宽违例 " + alignViolations + " 行（标签左、数值右 + Consolas）：" +
                (alignViolations == 0 ? "OK" : "FAIL"));
            if (alignViolations > 0)
                failures++;

            // ⑤ 字号种类 ≤3。
            report.AppendLine("[5] 全窗体字号种类（必须 ≤3）");
            SortedSet<string> fontSizes = new SortedSet<string>(StringComparer.Ordinal);
            CollectFontSizes(this, fontSizes);
            fontSizes.Add(UiStyles.CardTitleFont.SizeInPoints.ToString("F1", CultureInfo.InvariantCulture) + "pt");
            StringBuilder fontList = new StringBuilder();
            foreach (string size in fontSizes)
            {
                if (fontList.Length > 0)
                    fontList.Append(" / ");
                fontList.Append(size);
            }
            bool fontOk = fontSizes.Count <= 3;
            if (!fontOk)
                failures++;
            report.AppendLine("    字号 " + fontSizes.Count + " 种：" + fontList +
                "（判据 ≤3）：" + (fontOk ? "OK" : "FAIL"));

            // ⑥ 重复控件：可访问名唯一、可见按钮文案唯一、指标 14 项唯一。
            report.AppendLine("[6] 重复控件（同一语义只出现一次）");
            Dictionary<string, int> nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            CollectAccessibleNames(this, nameCounts);
            int duplicateNames = 0;
            foreach (KeyValuePair<string, int> pair in nameCounts)
            {
                if (pair.Value > 1)
                {
                    duplicateNames++;
                    report.AppendLine("    可访问名重复 " + pair.Key + " ×" + pair.Value + "：FAIL");
                }
            }
            report.AppendLine("    可访问名 " + nameCounts.Count + " 个，重复 " + duplicateNames + " 个："
                + (duplicateNames == 0 ? "OK" : "FAIL"));
            if (duplicateNames > 0)
                failures++;

            Dictionary<string, int> buttonTexts = new Dictionary<string, int>(StringComparer.Ordinal);
            int duplicateButtonTexts = 0;
            int stateNamedButtons = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (!button.Visible)
                    continue;
                string text = button.Text ?? string.Empty;
                if (text.Length == 0)
                    continue;
                if (!buttonTexts.ContainsKey(text))
                    buttonTexts[text] = 0;
                buttonTexts[text]++;
                if (string.Equals(text, "断开", StringComparison.Ordinal) ||
                    string.Equals(text, "去使能", StringComparison.Ordinal) ||
                    string.Equals(text, "停止", StringComparison.Ordinal))
                    stateNamedButtons++;
            }
            foreach (KeyValuePair<string, int> pair in buttonTexts)
            {
                if (pair.Value > 1)
                {
                    duplicateButtonTexts++;
                    report.AppendLine("    可见按钮文案重复「" + pair.Key + "」×" + pair.Value + "：FAIL");
                }
            }
            report.AppendLine("    可见按钮文案 " + buttonTexts.Count + " 种，重复 " + duplicateButtonTexts +
                " 种；独立「断开 / 去使能 / 停止」按钮 " + stateNamedButtons +
                " 个（这些是按钮状态文案，不再单设控件）：" +
                (duplicateButtonTexts == 0 && stateNamedButtons == 0 ? "OK" : "FAIL"));
            if (duplicateButtonTexts > 0 || stateNamedButtons > 0)
                failures++;

            int metricNull = 0;
            Dictionary<string, int> metricNames = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < MetricNames.Length; i++)
            {
                if (!metricNames.ContainsKey(MetricNames[i]))
                    metricNames[MetricNames[i]] = 0;
                metricNames[MetricNames[i]]++;
                if (_valueLabels[i] == null)
                    metricNull++;
            }
            int duplicateMetrics = 0;
            foreach (KeyValuePair<string, int> pair in metricNames)
                if (pair.Value > 1)
                    duplicateMetrics++;
            bool metricsOk = MetricNames.Length == 14 && metricNames.Count == 14 && metricNull == 0 &&
                duplicateMetrics == 0;
            report.AppendLine("    实时数据指标 " + MetricNames.Length + " 项，唯一名称 " + metricNames.Count +
                " 个，空标签 " + metricNull + " 个，重名 " + duplicateMetrics + " 个：" +
                (metricsOk ? "OK" : "FAIL"));
            if (!metricsOk)
                failures++;

            int missingNames = 0;
            for (int i = 0; i < RequiredUniqueNames.Length; i++)
            {
                int count;
                if (!nameCounts.TryGetValue(RequiredUniqueNames[i], out count) || count != 1)
                {
                    missingNames++;
                    report.AppendLine("    " + RequiredUniqueNames[i] + " 应恰好 1 个，实际 " +
                        count + " 个：FAIL");
                }
            }
            report.AppendLine("    关键控件点名 " + RequiredUniqueNames.Length + " 个，缺失 / 重复 " +
                missingNames + " 个：" + (missingNames == 0 ? "OK" : "FAIL"));
            if (missingNames > 0)
                failures++;

            // ⑦ 交互控件浮放 = 0。
            report.AppendLine("[7] 交互控件（按钮 / 输入框 / 复选框）浮放（必须 0）");
            List<System.Windows.Forms.Control> interactive = new List<System.Windows.Forms.Control>();
            CollectInteractive(this, interactive);
            int floatingInteractive = 0;
            for (int i = 0; i < interactive.Count; i++)
            {
                System.Windows.Forms.Control control = interactive[i];
                if (FindCardAncestor(control) == null)
                {
                    floatingInteractive++;
                    report.AppendLine("    " + (control.AccessibleName ?? control.GetType().Name) +
                        "（" + control.GetType().Name + "）不在任何卡片内：FAIL");
                }
            }
            report.AppendLine("    交互控件 " + interactive.Count + " 个，浮放 " + floatingInteractive +
                " 个：" + (floatingInteractive == 0 ? "OK" : "FAIL"));
            if (floatingInteractive > 0)
                failures++;

            // ⑧ 分区卡片 + 日志行数。
            report.AppendLine("[8] 分区卡片（状态 / 数据 / 日志）与日志可见行数");
            for (int i = 0; i < RequiredCardNames.Length; i++)
            {
                System.Windows.Forms.Control card = FindByAccessibleName(this, RequiredCardNames[i]);
                bool ok = card != null && card.Width > 0 && card.Height > 0 && card.Controls.Count > 0;
                if (!ok)
                    failures++;
                report.AppendLine("    " + RequiredCardNames[i] + " " + (card == null ? "缺失" :
                    card.Width + " × " + card.Height + "，内容项 " + CountCardItems((CardPanel)card)) +
                    "：" + (ok ? "OK" : "FAIL"));
            }
            int lineHeight = _logBox == null ? 0 : Math.Max(1, _logBox.Font.Height);
            int visibleLines = _logBox == null || lineHeight <= 0 ? 0 : _logBox.ClientSize.Height / lineHeight;
            bool logOk = visibleLines >= 3;
            report.AppendLine("    日志可见 " + visibleLines + " 行（判据 ≥3）：" + (logOk ? "OK" : "FAIL"));
            if (!logOk)
                failures++;

            // ⑨ 卡片总表（报告直接引用）。
            report.AppendLine("[9] 卡片总表");
            report.AppendLine("    卡片名 | 宽×高 | 宽高比 | 控件数 | 按钮高度集合 | 功能域");
            for (int i = 0; i < cards.Count; i++)
            {
                CardPanel card = cards[i];
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                List<int> cardButtonHeights = new List<int>();
                for (int j = 0; j < buttons.Count; j++)
                {
                    if (!buttons[j].Visible)
                        continue;
                    if (ReferenceEquals(FindCardAncestor(buttons[j]), card))
                        cardButtonHeights.Add(buttons[j].Height);
                }
                report.AppendLine("    " + card.AccessibleName + " | " + card.Width + "×" + card.Height +
                    " | " + ratio.ToString("F2", CultureInfo.InvariantCulture) +
                    " | " + CountCardItems(card) +
                    " | " + (cardButtonHeights.Count == 0 ? "—" : SetText(cardButtonHeights)) +
                    " | " + CardDomain(card.AccessibleName));
            }

            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        // ---------------------------------------------------------------- 收集器

        /// <summary>视觉容器 = 卡片 + 分组框 + 不透明面板；透明布局网格只排布、不渲染成面板。</summary>
        private static void CollectVisualContainers(System.Windows.Forms.Control root,
            List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child is GroupBox)
                    sink.Add(child);
                else if (child is Panel && child.BackColor.A != 0)
                    sink.Add(child);
                CollectVisualContainers(child, sink);
            }
        }

        private static void CollectStructuralGrids(System.Windows.Forms.Control root,
            List<System.Windows.Forms.Control> structural)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child is Panel && child.BackColor.A == 0)
                    structural.Add(child);
                CollectStructuralGrids(child, structural);
            }
        }

        private static void CollectCards(System.Windows.Forms.Control root, List<CardPanel> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                CardPanel card = child as CardPanel;
                if (card != null)
                    sink.Add(card);
                CollectCards(child, sink);
            }
        }

        private static void CollectButtons(System.Windows.Forms.Control root, List<Button> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                Button button = child as Button;
                if (button != null)
                    sink.Add(button);
                CollectButtons(child, sink);
            }
        }

        private static void CollectByPrefix(System.Windows.Forms.Control root, string prefix,
            List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (!string.IsNullOrEmpty(child.AccessibleName) &&
                    child.AccessibleName.StartsWith(prefix, StringComparison.Ordinal))
                    sink.Add(child);
                CollectByPrefix(child, prefix, sink);
            }
        }

        private static void CollectAccessibleNames(System.Windows.Forms.Control root,
            Dictionary<string, int> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                string name = child.AccessibleName;
                if (!string.IsNullOrEmpty(name))
                {
                    if (!sink.ContainsKey(name))
                        sink[name] = 0;
                    sink[name]++;
                }
                CollectAccessibleNames(child, sink);
            }
        }

        private static void CollectFontSizes(System.Windows.Forms.Control root, SortedSet<string> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                sink.Add(child.Font.SizeInPoints.ToString("F1", CultureInfo.InvariantCulture) + "pt");
                CollectFontSizes(child, sink);
            }
        }

        private static void CollectInteractive(System.Windows.Forms.Control root,
            List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child is Button || child is NumericUpDown || child is TextBox ||
                    child is ComboBox || child is CheckBox)
                    sink.Add(child);
                CollectInteractive(child, sink);
            }
        }

        private static string ContainerName(System.Windows.Forms.Control control)
        {
            if (!string.IsNullOrEmpty(control.AccessibleName))
                return control.AccessibleName;
            if (!string.IsNullOrEmpty(control.Text))
                return control.Text.Trim();
            return control.GetType().Name;
        }

        private static string ContainerKind(System.Windows.Forms.Control control)
        {
            if (control is CardPanel)
                return "卡片";
            if (control is GroupBox)
                return "分组框";
            return "面板";
        }

        /// <summary>卡片内容项 = 卡片内容容器（唯一子控件）的直接子项；单编辑框卡片记 1 项。</summary>
        private static int CountCardItems(CardPanel card)
        {
            if (card == null)
                return 0;
            if (card.Controls.Count != 1)
                return card.Controls.Count;
            System.Windows.Forms.Control content = card.Controls[0];
            if (content is TableLayoutPanel)
                return content.Controls.Count;
            return 1;
        }

        /// <summary>父链上最近的卡片容器；返回 null 表示控件浮放。</summary>
        private static CardPanel FindCardAncestor(System.Windows.Forms.Control control)
        {
            for (System.Windows.Forms.Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                CardPanel card = parent as CardPanel;
                if (card != null)
                    return card;
            }
            return null;
        }

        private static System.Windows.Forms.Control FindByAccessibleName(System.Windows.Forms.Control root, string name)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (string.Equals(child.AccessibleName, name, StringComparison.Ordinal))
                    return child;
                System.Windows.Forms.Control found = FindByAccessibleName(child, name);
                if (found != null)
                    return found;
            }
            return null;
        }

        private static double Variance(List<int> values)
        {
            if (values == null || values.Count == 0)
                return 0.0;
            double mean = 0.0;
            for (int i = 0; i < values.Count; i++)
                mean += values[i];
            mean /= values.Count;
            double sum = 0.0;
            for (int i = 0; i < values.Count; i++)
            {
                double delta = values[i] - mean;
                sum += delta * delta;
            }
            return sum / values.Count;
        }

        private static int MinOf(List<int> values)
        {
            int min = int.MaxValue;
            for (int i = 0; i < values.Count; i++)
                if (values[i] < min)
                    min = values[i];
            return min;
        }

        private static int MaxOf(List<int> values)
        {
            int max = int.MinValue;
            for (int i = 0; i < values.Count; i++)
                if (values[i] > max)
                    max = values[i];
            return max;
        }

        private static string SetText(List<int> values)
        {
            List<int> distinct = new List<int>();
            for (int i = 0; i < values.Count; i++)
                if (!distinct.Contains(values[i]))
                    distinct.Add(values[i]);
            distinct.Sort();
            StringBuilder text = new StringBuilder("{");
            for (int i = 0; i < distinct.Count; i++)
            {
                if (i > 0)
                    text.Append(", ");
                text.Append(distinct[i]);
            }
            text.Append("}");
            return text.ToString();
        }
    }
}
