using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace Darra_EtherCAT_Test
{
    /// <summary>
    /// 程序化布局自检（partial）：按钮尺寸上下限、同卡等宽、拉伸 / 全宽 / 半宽、Dock·Anchor、
    /// 按钮区占比、卡片宽高比、每卡功能控件数、字号种类与浮放控件。
    /// 只读界面树，不需要截图、不连总线；最后一行固定 RESULT: PASS 或 RESULT: FAIL。
    /// </summary>
    public partial class MainForm : Form
    {
        private const int BUTTON_MIN_HEIGHT = 24;
        private const int BUTTON_MAX_HEIGHT = 28;
        private const int BUTTON_MIN_WIDTH = 80;
        private const int BUTTON_MAX_WIDTH = 160;
        private const int BUTTON_TEXT_PADDING = 12;

        /// <summary>
        /// 布局自检。硬规格：
        /// ① 按钮高 24–28px 且全窗体方差 0；宽 80–160px；同卡内宽度方差 0；
        /// ② 按钮不拉伸（实际宽 − 文本宽 − 2×12px ≤40）、不全宽（<卡片内容宽×0.9）、
        ///    不半宽（不在内容宽 45%–55%）；Dock=None 且 Anchor 不含 Left|Right；
        /// ③ 每卡按钮区总高 / 卡片内容高 ≤2/3；
        /// ④ 卡片宽高比 ∈ [0.4, 2.0]，每卡功能控件 ≤12；字号 ≤3 种；浮放控件 0。
        /// </summary>
        public string RunUiAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== Ezi-SERVO2 界面布局自检 ===");
            int failures = 0;

            List<System.Windows.Forms.Control> cards = new List<System.Windows.Forms.Control>();
            CollectVisualContainers(this, cards);
            cards.Sort(delegate (System.Windows.Forms.Control a, System.Windows.Forms.Control b)
            {
                return string.CompareOrdinal(ContainerName(a), ContainerName(b));
            });

            List<Button> allButtons = new List<Button>();
            CollectButtons(this, allButtons);

            // [1] 卡片规格表
            report.AppendLine("[1] 卡片规格表");
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    {0,-14} {1,-11} {2,6} {3,6}  {4,-10} {5}",
                "卡片名", "宽×高", "宽高比", "控件数", "按钮高度", "功能域"));
            double ratioMin = double.MaxValue;
            double ratioMax = 0.0;
            string ratioMinName = "—";
            string ratioMaxName = "—";
            int maxControls = 0;
            string maxControlsName = "—";
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                int w = card.Width;
                int h = card.Height;
                double ratio = h > 0 ? (double)w / h : 0.0;
                int controls = CountFunctionalControls(card);
                string name = ContainerName(card);
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-14} {1,-11} {2,6:F2} {3,6}  {4,-10} {5}",
                    name, w + "×" + h, ratio, controls, ButtonHeightsOf(card), CardDomain(name)));
                if (ratio < ratioMin) { ratioMin = ratio; ratioMinName = name; }
                if (ratio > ratioMax) { ratioMax = ratio; ratioMaxName = name; }
                if (controls > maxControls) { maxControls = controls; maxControlsName = name; }
            }
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    卡片数 {0}；宽高比范围 {1:F2}（{2}）– {3:F2}（{4}）；控件数上限 {5}（{6}）",
                cards.Count, ratioMin == double.MaxValue ? 0.0 : ratioMin, ratioMinName,
                ratioMax, ratioMaxName, maxControls, maxControlsName));
            if (cards.Count == 0)
                failures++;

            // [2] 按钮高度上下限 + 方差
            report.AppendLine("[2] 按钮高度（24–28px，全窗体一致）");
            List<int> heights = new List<int>();
            for (int i = 0; i < allButtons.Count; i++)
                heights.Add(allButtons[i].Height);
            double heightVariance = Variance(heights);
            bool heightOk = allButtons.Count > 0 && heightVariance <= 1e-9 &&
                            MinOf(heights) >= BUTTON_MIN_HEIGHT && MaxOf(heights) <= BUTTON_MAX_HEIGHT;
            List<Button> heightViolations = new List<Button>();
            for (int i = 0; i < allButtons.Count; i++)
                if (allButtons[i].Height < BUTTON_MIN_HEIGHT || allButtons[i].Height > BUTTON_MAX_HEIGHT)
                    heightViolations.Add(allButtons[i]);
            if (!heightOk)
                failures++;
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    按钮数 {0}，高度集合 {1}，min {2} / max {3} px，方差 {4:F2}：" +
                "{5}；超限 {6} 个{7}",
                allButtons.Count, DistinctValues(heights),
                allButtons.Count == 0 ? 0 : MinOf(heights),
                allButtons.Count == 0 ? 0 : MaxOf(heights), heightVariance,
                heightOk ? "OK" : "FAIL", heightViolations.Count,
                NamesOf(heightViolations)));

            // [3] 按钮宽度上下限 + 同卡方差
            report.AppendLine("[3] 按钮宽度（80–160px，同卡内方差 0）");
            List<int> widths = new List<int>();
            for (int i = 0; i < allButtons.Count; i++)
                widths.Add(allButtons[i].Width);
            List<Button> widthViolations = new List<Button>();
            for (int i = 0; i < allButtons.Count; i++)
                if (allButtons[i].Width < BUTTON_MIN_WIDTH || allButtons[i].Width > BUTTON_MAX_WIDTH)
                    widthViolations.Add(allButtons[i]);
            bool widthOk = allButtons.Count > 0 && widthViolations.Count == 0;
            if (!widthOk)
                failures++;
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    宽度集合 {0}，min {1} / max {2} px：{3}；超限 {4} 个{5}",
                DistinctValues(widths),
                allButtons.Count == 0 ? 0 : MinOf(widths),
                allButtons.Count == 0 ? 0 : MaxOf(widths),
                widthOk ? "OK" : "FAIL", widthViolations.Count, NamesOf(widthViolations)));

            report.AppendLine("    同卡内宽度方差：");
            int widthVarianceFailures = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                List<Button> cardButtons = new List<Button>();
                CollectButtons(cards[i], cardButtons);
                if (cardButtons.Count == 0)
                    continue;
                List<int> cardWidths = new List<int>();
                for (int j = 0; j < cardButtons.Count; j++)
                    cardWidths.Add(cardButtons[j].Width);
                double variance = Variance(cardWidths);
                bool ok = variance <= 1e-9;
                if (!ok) { widthVarianceFailures++; failures++; }
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "      {0,-14} 按钮 {1,2} 个，宽度集合 {2,-8} 方差 {3:F2}  {4}",
                    ContainerName(cards[i]), cardButtons.Count, DistinctValues(cardWidths), variance,
                    ok ? "OK" : "FAIL"));
            }
            if (widthVarianceFailures == 0)
                report.AppendLine("      全部卡片按钮宽度方差 0：OK");

            // [4] 最小点击区 / 文字容纳
            report.AppendLine("[4] 最小点击区（≥24×80px）与文字容纳");
            int minButtonWidth = int.MaxValue;
            int minButtonHeight = int.MaxValue;
            int clipped = 0;
            string clippedSample = null;
            for (int i = 0; i < allButtons.Count; i++)
            {
                Button button = allButtons[i];
                if (button.Width < minButtonWidth) minButtonWidth = button.Width;
                if (button.Height < minButtonHeight) minButtonHeight = button.Height;
                int textWidth = TextWidth(button);
                if (textWidth + 10 > button.Width)
                {
                    clipped++;
                    if (clippedSample == null)
                        clippedSample = (button.Name ?? button.Text) + "（文字 " + textWidth + "px / 按钮 " + button.Width + "px）";
                }
            }
            bool clickOk = allButtons.Count > 0 && minButtonWidth >= BUTTON_MIN_WIDTH &&
                           minButtonHeight >= BUTTON_MIN_HEIGHT && clipped == 0;
            if (!clickOk)
                failures++;
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    最小点击区 {0}×{1}px；文字放不下 {2} 个{3}：{4}",
                allButtons.Count == 0 ? 0 : minButtonWidth,
                allButtons.Count == 0 ? 0 : minButtonHeight,
                clipped, clippedSample == null ? "" : "（首个 " + clippedSample + "）",
                clickOk ? "OK" : "FAIL"));

            // [5] 拉伸 / 全宽 / 半宽 / Dock·Anchor
            report.AppendLine("[5] 按钮几何禁令（四条，违规必须为 0）");
            List<Button> stretched = new List<Button>();
            List<Button> fullWidth = new List<Button>();
            List<Button> halfWidth = new List<Button>();
            List<Button> dockAnchor = new List<Button>();
            double maxStretch = 0.0;
            string maxStretchName = "—";
            double maxFullRatio = 0.0;
            string maxFullName = "—";
            double closestHalf = 0.0;
            string closestHalfName = "—";
            for (int i = 0; i < allButtons.Count; i++)
            {
                Button button = allButtons[i];
                System.Windows.Forms.Control card = FindCardAncestor(button);
                int contentWidth = card == null ? 0 : CardContentWidth(card);

                int required = TextWidth(button) + BUTTON_TEXT_PADDING * 2;
                int stretch = button.Width - required;
                if (stretch > maxStretch) { maxStretch = stretch; maxStretchName = ButtonName(button); }
                if (stretch > 40)
                    stretched.Add(button);

                if (contentWidth > 0)
                {
                    double fullRatio = (double)button.Width / contentWidth;
                    if (fullRatio > maxFullRatio) { maxFullRatio = fullRatio; maxFullName = ButtonName(button); }
                    if (fullRatio >= 0.9)
                        fullWidth.Add(button);

                    double halfLow = contentWidth * 0.45;
                    double halfHigh = contentWidth * 0.55;
                    if (button.Width >= halfLow && button.Width <= halfHigh)
                        halfWidth.Add(button);
                    double middle = (halfLow + halfHigh) / 2.0;
                    double distance = Math.Abs(button.Width - middle);
                    if (closestHalf == 0.0 || distance < closestHalf)
                    {
                        closestHalf = distance;
                        closestHalfName = ButtonName(button) + "（" + button.Width + "/" + contentWidth + "）";
                    }
                }

                bool anchorSides = (button.Anchor & (AnchorStyles.Left | AnchorStyles.Right)) ==
                                   (AnchorStyles.Left | AnchorStyles.Right);
                if (button.Dock != DockStyle.None || anchorSides)
                    dockAnchor.Add(button);
            }
            if (stretched.Count > 0 || fullWidth.Count > 0 || halfWidth.Count > 0 || dockAnchor.Count > 0)
                failures++;
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    拉伸检测（实际宽−文本宽−2×{0}px >40）：违规 {1} 个，最大差值 {2}px（{3}）{4}",
                BUTTON_TEXT_PADDING, stretched.Count, maxStretch, maxStretchName, NamesOf(stretched)));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    全宽检测（≥卡片内容宽×0.9）：违规 {1} 个，最大占比 {0:F2}（{2}）{3}",
                maxFullRatio, fullWidth.Count, maxFullName, NamesOf(fullWidth)));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    半宽检测（内容宽 45%–55%）：违规 {0} 个，最接近半宽 {1}px 偏差（{2}）{3}",
                halfWidth.Count, closestHalf, closestHalfName, NamesOf(halfWidth)));
            report.AppendLine("    Dock/Anchor 检测（Dock≠None 或 Anchor 含 Left|Right）：违规 " +
                dockAnchor.Count + " 个" + NamesOf(dockAnchor));

            // [6] 每卡按钮区总高占比
            report.AppendLine("[6] 按钮区占比（首按钮顶→末按钮底 / 卡片内容高，≤2/3）");
            int areaFailures = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                List<Button> cardButtons = new List<Button>();
                CollectButtons(card, cardButtons);
                int contentHeight = CardContentHeight(card);
                double ratio = 0.0;
                int areaHeight = 0;
                if (cardButtons.Count > 0)
                {
                    int minTop = int.MaxValue;
                    int maxBottom = int.MinValue;
                    for (int j = 0; j < cardButtons.Count; j++)
                    {
                        Rectangle local = card.RectangleToClient(
                            cardButtons[j].Parent.RectangleToScreen(cardButtons[j].Bounds));
                        if (local.Top < minTop) minTop = local.Top;
                        if (local.Bottom > maxBottom) maxBottom = local.Bottom;
                    }
                    areaHeight = Math.Max(0, maxBottom - minTop);
                    ratio = contentHeight > 0 ? (double)areaHeight / contentHeight : 0.0;
                }
                bool ok = ratio <= 2.0 / 3.0 + 1e-9;
                if (!ok) { areaFailures++; failures++; }
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-14} 按钮区 {1,3}px / 内容高 {2,3}px = {3:F3}  {4}",
                    ContainerName(card), areaHeight, contentHeight, ratio, ok ? "OK" : "FAIL（>2/3）"));
            }
            if (areaFailures == 0)
                report.AppendLine("    超限 0 张：OK");

            // [7] 卡片宽高比
            report.AppendLine("[7] 卡片宽高比（[0.4, 2.0]）");
            int ratioFailures = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                int w = cards[i].Width;
                int h = cards[i].Height;
                double ratio = h > 0 ? (double)w / h : 0.0;
                bool ok = ratio >= 0.4 && ratio <= 2.0;
                if (!ok) { ratioFailures++; failures++; }
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-14} {1,4} × {2,-4} 宽/高 {3:F2}  {4}",
                    ContainerName(cards[i]), w, h, ratio, ok ? "OK" : "FAIL（越界）"));
            }
            if (ratioFailures == 0)
                report.AppendLine("    越界 0 张：OK");

            // [8] 每卡功能控件数
            report.AppendLine("[8] 每卡功能控件数（≤12）");
            report.AppendLine("    口径：可交互控件（按钮 / 输入 / 下拉 / 日志 / 表格）+ 具名动态读数");
            int controlFailures = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                int count = CountFunctionalControls(cards[i]);
                bool ok = count <= 12;
                if (!ok) { controlFailures++; failures++; }
                report.AppendLine("    " + ContainerName(cards[i]) + " " + count + " 个" +
                    (ok ? "：OK" : "：FAIL（>12，需拆卡）"));
            }
            if (controlFailures == 0)
                report.AppendLine("    超限 0 张：OK");

            // [9] 字号种类
            report.AppendLine("[9] 字号种类（≤3）");
            SortedSet<double> fontSizes = new SortedSet<double>();
            List<System.Windows.Forms.Control> allControls = new List<System.Windows.Forms.Control>();
            CollectAll(this, allControls);
            for (int i = 0; i < allControls.Count; i++)
                fontSizes.Add(Math.Round(allControls[i].Font.Size, 1));
            fontSizes.Add(Math.Round(UiStyles.CardTitleFont.Size, 1));
            bool fontOk = fontSizes.Count <= 3;
            if (!fontOk)
                failures++;
            report.AppendLine("    字号种类 " + fontSizes.Count + "：" + JoinDoubles(fontSizes) +
                "：" + (fontOk ? "OK" : "FAIL"));

            // [10] 浮放控件
            report.AppendLine("[10] 浮放控件（必须在卡片内）");
            int floating = 0;
            string floatingSample = null;
            for (int i = 0; i < allControls.Count; i++)
            {
                if (!IsInteractive(allControls[i]))
                    continue;
                if (HasCardAncestor(allControls[i]))
                    continue;
                floating++;
                if (floatingSample == null)
                    floatingSample = ContainerName(allControls[i]);
            }
            if (floating > 0)
                failures++;
            report.AppendLine("    浮放 " + floating + " 个" +
                (floatingSample == null ? "" : "（首个 " + floatingSample + "）") +
                "：" + (floating == 0 ? "OK" : "FAIL"));

            // [11] 重复控件
            report.AppendLine("[11] 重复控件（Name / AccessibleName 唯一性）");
            int duplicateNames = CountDuplicates(allControls, true, report, "Name");
            int duplicateAccessible = CountDuplicates(allControls, false, report, "AccessibleName");
            report.AppendLine("    Name 重复 " + duplicateNames + " 组，AccessibleName 重复 " +
                duplicateAccessible + " 组：" + (duplicateNames == 0 && duplicateAccessible == 0 ? "OK" : "FAIL"));
            if (duplicateNames > 0 || duplicateAccessible > 0)
                failures++;

            // [12] 必需卡片
            report.AppendLine("[12] 必需卡片（状态 / 实时数据 / 运行日志）");
            string[] requiredCards = { "statusPanel", "cardLive", "cardLog" };
            for (int i = 0; i < requiredCards.Length; i++)
            {
                System.Windows.Forms.Control card = FindByAccessibleName(this, requiredCards[i]);
                bool ok = card != null && card.Controls.Count > 0;
                if (!ok)
                    failures++;
                report.AppendLine("    " + requiredCards[i] + " " +
                    (card == null ? "缺失 FAIL" : card.Width + " × " + card.Height +
                     "，子控件 " + card.Controls.Count + (ok ? " OK" : " FAIL")));
            }

            // [13] 日志可见行数
            int lineHeight = txtLog == null ? 0 : Math.Max(1, txtLog.Font.Height);
            int visibleLines = txtLog == null || lineHeight <= 0 ? 0 : txtLog.ClientSize.Height / lineHeight;
            bool logOk = visibleLines >= 3;
            if (!logOk)
                failures++;
            report.AppendLine("[13] 日志可见行数：" + visibleLines + "（判据 ≥3）：" + (logOk ? "OK" : "FAIL"));

            // [14] 按钮宽度对照
            report.AppendLine("[14] 按钮宽度对照（实际 / MeasureText 所需 / 差值）");
            report.AppendLine("    " + string.Format(CultureInfo.InvariantCulture,
                "{0,-20} {1,6} {2,10} {3,6}", "按钮", "实际", "所需(文字+24)", "差值"));
            for (int i = 0; i < allButtons.Count; i++)
            {
                Button button = allButtons[i];
                int textWidth = TextWidth(button);
                int required = textWidth + BUTTON_TEXT_PADDING * 2;
                report.AppendLine("    " + string.Format(CultureInfo.InvariantCulture,
                    "{0,-20} {1,6} {2,10} {3,6}", ButtonName(button), button.Width, required,
                    button.Width - required));
            }

            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        // ---------------------------------------------------------------- 收集器

        /// <summary>视觉容器 = CardPanel（统一圆角卡片）+ 其它 GroupBox；匿名布局网格不算容器。</summary>
        private static void CollectVisualContainers(System.Windows.Forms.Control root,
            List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child is CardPanel || child is GroupBox)
                    sink.Add(child);
                CollectVisualContainers(child, sink);
            }
        }

        private static void CollectButtons(System.Windows.Forms.Control root, List<Button> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                Button button = child as Button;
                if (button != null)
                    sink.Add(button);
                if (!IsComposite(child))
                    CollectButtons(child, sink);
            }
        }

        private static void CollectAll(System.Windows.Forms.Control root,
            List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                sink.Add(child);
                if (!IsComposite(child))
                    CollectAll(child, sink);
            }
        }

        /// <summary>复合控件（数值框 / 下拉 / 表格 / 文本框 / 标签）自带内部子控件，不再下钻。</summary>
        private static bool IsComposite(System.Windows.Forms.Control control)
        {
            return control is NumericUpDown || control is ComboBox ||
                   control is TextBoxBase || control is DataGridView ||
                   control is Button || control is Label;
        }

        private static bool IsInteractive(System.Windows.Forms.Control control)
        {
            return control is Button || control is ComboBox || control is NumericUpDown ||
                   control is TextBoxBase || control is DataGridView ||
                   control is CheckBox || control is RadioButton;
        }

        private static int CountFunctionalControls(System.Windows.Forms.Control card)
        {
            int count = 0;
            foreach (System.Windows.Forms.Control child in card.Controls)
                count += CountOne(child);
            return count;
        }

        private static int CountOne(System.Windows.Forms.Control control)
        {
            int count = 0;
            if (IsInteractive(control))
                count++;
            else
            {
                Label label = control as Label;
                if (label != null && !string.IsNullOrEmpty(label.Name))
                    count++;
            }
            if (!IsComposite(control))
            {
                foreach (System.Windows.Forms.Control child in control.Controls)
                    count += CountOne(child);
            }
            return count;
        }

        private static string ButtonHeightsOf(System.Windows.Forms.Control card)
        {
            List<Button> buttons = new List<Button>();
            CollectButtons(card, buttons);
            if (buttons.Count == 0)
                return "—";
            List<int> values = new List<int>();
            for (int i = 0; i < buttons.Count; i++)
                values.Add(buttons[i].Height);
            return "{" + JoinInts(DistinctInts(values)) + "}";
        }

        private static int CountDuplicates(List<System.Windows.Forms.Control> controls, bool byName,
            StringBuilder report, string label)
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < controls.Count; i++)
            {
                string key = byName ? controls[i].Name : controls[i].AccessibleName;
                if (string.IsNullOrEmpty(key))
                    continue;
                int count;
                counts.TryGetValue(key, out count);
                counts[key] = count + 1;
            }

            int duplicates = 0;
            foreach (KeyValuePair<string, int> pair in counts)
            {
                if (pair.Value <= 1)
                    continue;
                duplicates++;
                report.AppendLine("    重复 " + label + "：" + pair.Key + " × " + pair.Value);
            }
            return duplicates;
        }

        private static string ContainerName(System.Windows.Forms.Control control)
        {
            if (!string.IsNullOrEmpty(control.AccessibleName))
                return control.AccessibleName;
            if (!string.IsNullOrEmpty(control.Text))
                return control.Text.Trim();
            return control.GetType().Name;
        }

        private static string ButtonName(Button button)
        {
            if (!string.IsNullOrEmpty(button.Name))
                return button.Name;
            return string.IsNullOrEmpty(button.Text) ? button.GetType().Name : button.Text;
        }

        private static string NamesOf(List<Button> buttons)
        {
            if (buttons.Count == 0)
                return "";
            StringBuilder builder = new StringBuilder("（");
            for (int i = 0; i < buttons.Count && i < 4; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.Append(ButtonName(buttons[i]));
            }
            if (buttons.Count > 4)
                builder.Append(" …");
            builder.Append("）");
            return builder.ToString();
        }

        private static string CardDomain(string name)
        {
            switch (name)
            {
                case "operationRail": return "连接与模式选择";
                case "statusPanel": return "总线 / 驱动状态";
                case "cardCsp": return "CSP 模式运动控制";
                case "cardPp": return "PP 模式运动控制";
                case "cardLive": return "实时数据";
                case "cardLog": return "运行日志";
                case "cardHelp": return "同步方式与换算说明";
                default: return "—";
            }
        }

        /// <summary>父链上必须有卡片容器（界面控件不裸挂窗体）。</summary>
        private static bool HasCardAncestor(System.Windows.Forms.Control control)
        {
            return FindCardAncestor(control) != null;
        }

        private static System.Windows.Forms.Control FindCardAncestor(System.Windows.Forms.Control control)
        {
            for (System.Windows.Forms.Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is Form)
                    return null;
                if (parent is CardPanel)
                    return parent;
            }
            return null;
        }

        private static int CardContentWidth(System.Windows.Forms.Control card)
        {
            return Math.Max(0, card.ClientSize.Width - card.Padding.Left - card.Padding.Right);
        }

        private static int CardContentHeight(System.Windows.Forms.Control card)
        {
            return Math.Max(0, card.ClientSize.Height - card.Padding.Top - card.Padding.Bottom);
        }

        private static int TextWidth(Button button)
        {
            return TextRenderer.MeasureText(button.Text ?? string.Empty, button.Font,
                new System.Drawing.Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding).Width;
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

        // ---------------------------------------------------------------- 统计

        private static double Variance(List<int> values)
        {
            if (values == null || values.Count == 0)
                return 0.0;
            double sum = 0.0;
            for (int i = 0; i < values.Count; i++)
                sum += values[i];
            double mean = sum / values.Count;
            double squared = 0.0;
            for (int i = 0; i < values.Count; i++)
            {
                double diff = values[i] - mean;
                squared += diff * diff;
            }
            return squared / values.Count;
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

        private static List<int> DistinctInts(List<int> values)
        {
            List<int> result = new List<int>();
            for (int i = 0; i < values.Count; i++)
                if (!result.Contains(values[i]))
                    result.Add(values[i]);
            result.Sort();
            return result;
        }

        private static string DistinctValues(List<int> values)
        {
            return "{" + JoinInts(DistinctInts(values)) + "}";
        }

        private static string JoinInts(List<int> values)
        {
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.Append(values[i]);
            }
            return builder.ToString();
        }

        private static string JoinDoubles(SortedSet<double> values)
        {
            StringBuilder builder = new StringBuilder();
            bool first = true;
            foreach (double value in values)
            {
                if (!first) builder.Append(", ");
                builder.Append(value.ToString("0.#", CultureInfo.InvariantCulture));
                first = false;
            }
            return builder.ToString();
        }
    }
}
