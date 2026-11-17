using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace RobotToolChanger.Ui
{
    /// <summary>
    /// 程序化界面自检（partial）：卡片表 / 宽高比 / 按钮高度与宽度上下限 / 同卡按钮同宽同高 /
    /// 按钮区占比 / 最小点击区与文字截断 / 每卡控件数 / 浮放控件 / 字号种类 / 重名 / 日志 / 越界。
    /// 只读界面树，不需要截图、不连总线；由 --ui-audit 在窗体 Show 之后调用。
    /// 最后一行固定 RESULT: PASS 或 RESULT: FAIL。
    /// </summary>
    internal sealed partial class MainForm : Form
    {
        /// <summary>每张卡片的功能域（一个卡片只放一个功能域，报告里逐卡列出）。</summary>
        private static readonly Dictionary<string, string> CardDomains = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "cardConnection", "总线会话：连接 / 断开 / 重扫" },
            { "cardToolChange", "换刀动作：使能 / 轨迹 / 保持 / 复位" },
            { "cardSafety", "急停（独立卡片，任何时候可点）" },
            { "cardDiagnostics", "总线诊断：自动重扫 / WKC 探针" },
            { "cardSession", "会话参数（只读）" },
            { "cardSlots", "工具槽位表" },
            { "cardAxes", "机器人轴表" },
            { "cardState", "状态 / 安全联锁 / WKC" },
            { "cardLog", "诊断日志" }
        };

        // 按钮硬规格
        private const int ButtonHeightMin = 24;
        private const int ButtonHeightMax = 28;
        private const int ButtonWidthMin = 80;
        private const int ButtonWidthMax = 160;
        private const int MaxControlsPerCard = 12;
        private const int MaxFontKinds = 3;

        /// <summary>
        /// 布局自检。判据：
        /// ① 卡片宽高比 ∈ [0.4, 2.0]；② 按钮高度单一值且 ∈ [24,28]；③ 同卡按钮同宽同高；
        /// ④ 点击区 ≥24×80、文字不截断、左右内边距 ≥8；⑤ 按钮宽 ≤160；
        /// ⑥ 每卡控件 ≤12；⑦ 每卡按钮区总高 / 内容高 ≤ 2/3；⑧ 浮放控件 = 0；
        /// ⑨ 字号种类 ≤3；⑩ 重名 = 0；⑪ 日志可见 ≥3 行；⑫ 卡片内不越界。
        /// </summary>
        public string RunLayoutAudit()
        {
            StringBuilder report = new StringBuilder();
            int failures = 0;

            List<System.Windows.Forms.Control> cards = CollectVisualContainers(this);
            List<Button> buttons = new List<Button>();
            CollectButtons(this, buttons);

            // [0] 卡片表
            report.AppendLine("=== 机器人末端工具快换 界面布局自检 ===");
            report.AppendLine("[0] 卡片表（宽×高 / 宽高比 / 控件数 / 按钮尺寸 / 按钮区占比 / 功能域）");
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    {0,-14} {1,9} {2,7} {3,6} {4,9} {5,7}  {6}", "卡片", "宽×高", "宽/高", "控件", "按钮高×宽", "按钮区", "功能域"));
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                string domain;
                CardDomains.TryGetValue(ContainerName(card), out domain);
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-14} {1,9} {2,7:F2} {3,6} {4,9} {5,7:F2}  {6}",
                    ContainerName(card), card.Width + "×" + card.Height, ratio,
                    CountContentControls(card), ButtonSizeText(card), ButtonAreaRatio(card), domain ?? "—"));
            }

            // [0b] 按钮分组表
            report.AppendLine("[0b] 按钮分组表（每卡一个功能域；同卡按钮同宽同高，宽 ≤160）");
            for (int i = 0; i < cards.Count; i++)
            {
                List<Button> cardButtons = new List<Button>();
                CollectButtons(cards[i], cardButtons);
                string domain;
                CardDomains.TryGetValue(ContainerName(cards[i]), out domain);
                StringBuilder line = new StringBuilder();
                line.Append("    ").Append(ContainerName(cards[i])).Append("（").Append(domain ?? "—").Append("）：");
                if (cardButtons.Count == 0)
                {
                    line.Append("无按钮");
                }
                else
                {
                    for (int b = 0; b < cardButtons.Count; b++)
                    {
                        if (b > 0) line.Append("；");
                        line.Append(cardButtons[b].Text).Append(" ")
                            .Append(cardButtons[b].Width).Append("×").Append(cardButtons[b].Height);
                    }
                }
                report.AppendLine(line.ToString());
            }

            // [1] 卡片宽高比
            report.AppendLine("[1] 卡片宽高比（判据 0.40–2.00）");
            double maxRatio = 0.0;
            string maxRatioName = "—";
            int ratioBad = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                bool ok = ratio >= 0.4 && ratio <= 2.0;
                if (!ok) { ratioBad++; failures++; }
                if (ratio > maxRatio) { maxRatio = ratio; maxRatioName = ContainerName(card); }
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-14} {1,4} × {2,-4}  宽/高 {3:F2}   {4}",
                    ContainerName(card), card.Width, card.Height, ratio, ok ? "OK" : "FAIL"));
            }
            report.AppendLine("    卡片数 " + cards.Count + "，越界 " + ratioBad +
                "，最大宽高比 " + maxRatio.ToString("F2", CultureInfo.InvariantCulture) +
                "（" + maxRatioName + "）：" + (ratioBad == 0 ? "OK" : "FAIL"));

            // [2] 按钮高度上下限 + 一致性
            SortedSet<int> heights = new SortedSet<int>();
            for (int i = 0; i < buttons.Count; i++)
                heights.Add(buttons[i].Height);
            int minHeight = int.MaxValue, maxHeight = 0;
            foreach (int h in heights) { if (h < minHeight) minHeight = h; if (h > maxHeight) maxHeight = h; }
            bool heightBad = buttons.Count == 0 || heights.Count != 1 ||
                             minHeight < ButtonHeightMin || maxHeight > ButtonHeightMax;
            report.AppendLine("[2] 按钮高度（判据：全窗体单一值且 ∈ [24,28]）");
            report.AppendLine("    按钮数 " + buttons.Count + "，高度 min/max " +
                (buttons.Count == 0 ? "—" : minHeight + "/" + maxHeight) +
                "，集合 {" + JoinInts(heights) + "}，方差 " +
                VarianceOfHeights(buttons).ToString("F3", CultureInfo.InvariantCulture) +
                "：" + (heightBad ? "FAIL" : "OK"));
            if (heightBad)
            {
                failures++;
                report.AppendLine("    超限清单：" + DescribeButtons(buttons, delegate(Button b)
                {
                    return b.Height < ButtonHeightMin || b.Height > ButtonHeightMax;
                }, "高度"));
            }

            // [3] 同卡按钮同宽同高
            report.AppendLine("[3] 同卡按钮同宽同高");
            int sizeBadCards = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                List<Button> cardButtons = new List<Button>();
                CollectButtons(cards[i], cardButtons);
                if (cardButtons.Count <= 1)
                    continue;
                int wMin = int.MaxValue, wMax = 0, hMin = int.MaxValue, hMax = 0;
                for (int b = 0; b < cardButtons.Count; b++)
                {
                    if (cardButtons[b].Width < wMin) wMin = cardButtons[b].Width;
                    if (cardButtons[b].Width > wMax) wMax = cardButtons[b].Width;
                    if (cardButtons[b].Height < hMin) hMin = cardButtons[b].Height;
                    if (cardButtons[b].Height > hMax) hMax = cardButtons[b].Height;
                }
                bool ok = wMin == wMax && hMin == hMax;
                if (!ok) { sizeBadCards++; failures++; }
                report.AppendLine("    " + ContainerName(cards[i]) + " 按钮 " + cardButtons.Count +
                    " 宽 " + wMin + (wMin == wMax ? "" : "–" + wMax) +
                    " 高 " + hMin + (hMin == hMax ? "" : "–" + hMax) + "：" + (ok ? "OK" : "FAIL"));
            }
            report.AppendLine("    尺寸不一致卡片 " + sizeBadCards + "：" + (sizeBadCards == 0 ? "OK" : "FAIL"));

            // [4] 最小点击区 / 文字截断 / 左右内边距
            int tooSmall = 0, textClipped = 0, edgeBad = 0;
            string firstSmall = null, firstClipped = null, firstEdge = null;
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (button.Width < ButtonWidthMin || button.Height < ButtonHeightMin)
                {
                    tooSmall++;
                    if (firstSmall == null)
                        firstSmall = (button.AccessibleName ?? button.Text) + " " + button.Width + "×" + button.Height;
                }
                int textWidth = TextRenderer.MeasureText(button.Text, button.Font).Width;
                if (textWidth > button.ClientSize.Width - 8)
                {
                    textClipped++;
                    if (firstClipped == null)
                        firstClipped = (button.AccessibleName ?? button.Text) + " 文本 " + textWidth +
                            "px > 可用 " + (button.ClientSize.Width - 8) + "px";
                }
                System.Windows.Forms.Control card = FindOwnerCard(button);
                if (card != null)
                {
                    Rectangle local = card.RectangleToClient(button.Parent.RectangleToScreen(button.Bounds));
                    if (local.Left < 8 || card.ClientSize.Width - local.Right < 8)
                    {
                        edgeBad++;
                        if (firstEdge == null)
                            firstEdge = (button.AccessibleName ?? button.Text) + " 左 " + local.Left +
                                " 右 " + (card.ClientSize.Width - local.Right);
                    }
                }
            }
            report.AppendLine("[4] 最小点击区 / 文字不截断 / 左右内边距 ≥8px");
            report.AppendLine("    点击区 <24×80 的按钮 " + tooSmall + (firstSmall == null ? "" : "（首个：" + firstSmall + "）") +
                "：" + (tooSmall == 0 ? "OK" : "FAIL"));
            report.AppendLine("    文字可能截断的按钮 " + textClipped + (firstClipped == null ? "" : "（首个：" + firstClipped + "）") +
                "：" + (textClipped == 0 ? "OK" : "FAIL"));
            report.AppendLine("    距卡片左右 <8px 的按钮 " + edgeBad + (firstEdge == null ? "" : "（首个：" + firstEdge + "）") +
                "：" + (edgeBad == 0 ? "OK" : "FAIL"));
            if (tooSmall > 0) failures++;
            if (textClipped > 0) failures++;
            if (edgeBad > 0) failures++;

            // [5] 按钮宽度上限
            int widthMin = int.MaxValue, widthMax = 0;
            int tooWide = 0;
            string firstWide = null;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (buttons[i].Width < widthMin) widthMin = buttons[i].Width;
                if (buttons[i].Width > widthMax) widthMax = buttons[i].Width;
                if (buttons[i].Width > ButtonWidthMax)
                {
                    tooWide++;
                    if (firstWide == null)
                        firstWide = (buttons[i].AccessibleName ?? buttons[i].Text) + " " + buttons[i].Width + "px";
                }
            }
            report.AppendLine("[5] 按钮宽度（判据 min ≥80、max ≤160）");
            report.AppendLine("    按钮宽度 min/max " + (buttons.Count == 0 ? "—" : widthMin + "/" + widthMax) +
                "，超限 " + tooWide + (firstWide == null ? "" : "（首个：" + firstWide + "）") +
                "：" + (tooWide == 0 && widthMin >= ButtonWidthMin ? "OK" : "FAIL"));
            if (tooWide > 0 || (buttons.Count > 0 && widthMin < ButtonWidthMin))
                failures++;

            // [6] 每卡按钮区总高 / 内容高
            report.AppendLine("[6] 每卡按钮区总高 / 内容高（判据 ≤0.667，按钮不许填满卡片）");
            int areaBad = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                double area = ButtonAreaRatio(cards[i]);
                if (area <= 0.0)
                    continue;
                bool ok = area <= 2.0 / 3.0 + 1e-9;
                if (!ok) { areaBad++; failures++; }
                report.AppendLine("    " + ContainerName(cards[i]) + " 占比 " +
                    area.ToString("F2", CultureInfo.InvariantCulture) + "：" + (ok ? "OK" : "FAIL"));
            }
            report.AppendLine("    超 2/3 的卡片 " + areaBad + "：" + (areaBad == 0 ? "OK" : "FAIL"));

            // [7] 每卡控件数
            report.AppendLine("[7] 每卡控件数（判据 ≤" + MaxControlsPerCard + "）");
            int cardTooMany = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                int count = CountContentControls(cards[i]);
                bool ok = count <= MaxControlsPerCard;
                if (!ok) { cardTooMany++; failures++; }
                report.AppendLine("    " + ContainerName(cards[i]) + " 控件 " + count + "：" + (ok ? "OK" : "FAIL"));
            }
            report.AppendLine("    超限卡片 " + cardTooMany + "：" + (cardTooMany == 0 ? "OK" : "FAIL"));

            // [8] 浮放控件
            List<System.Windows.Forms.Control> all = new List<System.Windows.Forms.Control>();
            CollectAll(this, all);
            int floating = 0;
            string firstFloating = null;
            for (int i = 0; i < all.Count; i++)
            {
                System.Windows.Forms.Control control = all[i];
                if (control is TableLayoutPanel)
                    continue;   // 根布局网格是窗体的合法根容器
                if (!HasPanelAncestor(control))
                {
                    floating++;
                    if (firstFloating == null)
                        firstFloating = (control.AccessibleName ?? control.Name ?? control.GetType().Name);
                }
            }
            report.AppendLine("[8] 浮放控件（父链无 Panel/GroupBox）");
            report.AppendLine("    浮放 " + floating + (firstFloating == null ? "" : "（首个：" + firstFloating + "）") +
                "：" + (floating == 0 ? "OK" : "FAIL"));
            if (floating > 0)
                failures++;

            // [9] 字号种类
            SortedSet<float> sizes = new SortedSet<float>();
            sizes.Add(UiStyles.CardTitleFont.SizeInPoints);
            for (int i = 0; i < all.Count; i++)
                sizes.Add(all[i].Font.SizeInPoints);
            List<string> sizeList = new List<string>();
            foreach (float size in sizes)
                sizeList.Add(size.ToString("0.#", CultureInfo.InvariantCulture));
            bool fontOk = sizes.Count <= MaxFontKinds;
            report.AppendLine("[9] 字号种类（判据 ≤" + MaxFontKinds + "）");
            report.AppendLine("    字号 {" + string.Join(", ", sizeList.ToArray()) + "} 共 " + sizes.Count + " 种：" +
                (fontOk ? "OK" : "FAIL"));
            if (!fontOk)
                failures++;

            // [10] 重复控件名
            int dupCount;
            string dupDetail;
            CountDuplicateControls(all, out dupCount, out dupDetail);
            report.AppendLine("[10] 重复控件名（Name / AccessibleName）");
            report.AppendLine("    重名 " + dupCount + " 处" + (dupDetail == null ? "" : "（" + dupDetail + "）") +
                "：" + (dupCount == 0 ? "OK" : "FAIL"));
            if (dupCount > 0)
                failures++;

            // [11] 日志可见行数
            int lineHeight = _logBox == null ? 0 : Math.Max(1, _logBox.Font.Height);
            int visibleLines = _logBox == null || lineHeight <= 0 ? 0 : _logBox.ClientSize.Height / lineHeight;
            bool logOk = visibleLines >= 3;
            report.AppendLine("[11] 日志卡可见行数");
            report.AppendLine("    日志可见 " + visibleLines + " 行（判据 ≥3）：" + (logOk ? "OK" : "FAIL"));
            if (!logOk)
                failures++;

            // [12] 卡片内子控件越界
            int overflow = 0;
            string firstOverflow = null;
            for (int i = 0; i < cards.Count; i++)
                overflow += CountOverflow(cards[i], cards[i], ref firstOverflow);
            report.AppendLine("[12] 卡片内子控件越界");
            report.AppendLine("    越界 " + overflow + " 个：" + (overflow == 0 ? "OK" : "FAIL" +
                (firstOverflow == null ? "" : "（首个：" + firstOverflow + "）")));
            if (overflow > 0)
                failures++;

            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        // ---------------------------------------------------------------- 收集与度量

        /// <summary>视觉容器 = CardPanel（统一圆角卡片）+ 其它 GroupBox；匿名布局网格不算容器。</summary>
        private static List<System.Windows.Forms.Control> CollectVisualContainers(System.Windows.Forms.Control root)
        {
            List<System.Windows.Forms.Control> sink = new List<System.Windows.Forms.Control>();
            CollectVisualContainers(root, sink);
            sink.Sort(delegate(System.Windows.Forms.Control a, System.Windows.Forms.Control b)
            {
                return string.CompareOrdinal(ContainerName(a), ContainerName(b));
            });
            return sink;
        }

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
                CollectButtons(child, sink);
            }
        }

        /// <summary>
        /// 收集本工程自己命名的控件。DataGridView / TextBox / NumericUpDown / ComboBox 的内部子控件
        /// （滚动条、编辑框）用系统默认字体与名字，不属于本工程的命名空间，递归时不进入它们。
        /// </summary>
        private static void CollectAll(System.Windows.Forms.Control root, List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                sink.Add(child);
                if (child is DataGridView || child is TextBoxBase || child is NumericUpDown || child is ComboBox)
                    continue;
                CollectAll(child, sink);
            }
        }

        /// <summary>卡片里的内容控件数（标签 / 按钮 / 编辑器 / 表格 / 面板；纯布局网格不计）。</summary>
        private static int CountContentControls(System.Windows.Forms.Control card)
        {
            int count = 0;
            foreach (System.Windows.Forms.Control child in card.Controls)
                count += CountContent(child);
            return count;
        }

        private static int CountContent(System.Windows.Forms.Control control)
        {
            // 布局网格与普通 Panel 只是排版容器，继续往里数；没有子控件的 Panel 是内容画布（如曲线预览），算 1 个。
            // 卡片（CardPanel）是独立视觉单元，不并入父卡。
            if (control is TableLayoutPanel || (control is Panel && !(control is CardPanel)))
            {
                if (control.Controls.Count == 0)
                    return 1;
                int nested = 0;
                foreach (System.Windows.Forms.Control child in control.Controls)
                    nested += CountContent(child);
                return nested;
            }
            return 1;
        }

        /// <summary>按钮区的垂直包络高 / 卡片内容高（内容高 = 卡片高 − 标题条 − 上下内边距）。</summary>
        private static double ButtonAreaRatio(System.Windows.Forms.Control card)
        {
            List<Button> buttons = new List<Button>();
            CollectButtons(card, buttons);
            if (buttons.Count == 0)
                return 0.0;
            int top = int.MaxValue, bottom = int.MinValue;
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (button.Parent == null)
                    continue;
                Rectangle local = card.RectangleToClient(button.Parent.RectangleToScreen(button.Bounds));
                if (local.Top < top) top = local.Top;
                if (local.Bottom > bottom) bottom = local.Bottom;
            }
            int pressHeight = card.ClientSize.Height - card.Padding.Top - card.Padding.Bottom;
            if (pressHeight <= 0 || bottom <= top)
                return 0.0;
            return (double)(bottom - top) / pressHeight;
        }

        private static string ButtonSizeText(System.Windows.Forms.Control card)
        {
            List<Button> buttons = new List<Button>();
            CollectButtons(card, buttons);
            if (buttons.Count == 0)
                return "—";
            int wMin = int.MaxValue, wMax = 0, hMin = int.MaxValue, hMax = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (buttons[i].Width < wMin) wMin = buttons[i].Width;
                if (buttons[i].Width > wMax) wMax = buttons[i].Width;
                if (buttons[i].Height < hMin) hMin = buttons[i].Height;
                if (buttons[i].Height > hMax) hMax = buttons[i].Height;
            }
            string h = hMin == hMax ? hMin.ToString(CultureInfo.InvariantCulture) : hMin + "–" + hMax;
            string w = wMin == wMax ? wMin.ToString(CultureInfo.InvariantCulture) : wMin + "–" + wMax;
            return h + "×" + w;
        }

        private delegate bool ButtonPredicate(Button button);

        private static string DescribeButtons(List<Button> buttons, ButtonPredicate predicate, string label)
        {
            StringBuilder text = new StringBuilder();
            int count = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (!predicate(buttons[i]))
                    continue;
                if (count > 0)
                    text.Append("；");
                text.Append(buttons[i].AccessibleName ?? buttons[i].Text).Append(" ")
                    .Append(label).Append("=").Append(buttons[i].Height);
                count++;
            }
            return count == 0 ? "无" : text.ToString();
        }

        private static System.Windows.Forms.Control FindOwnerCard(System.Windows.Forms.Control control)
        {
            for (System.Windows.Forms.Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is CardPanel || parent is GroupBox)
                    return parent;
            }
            return null;
        }

        private static string JoinInts(SortedSet<int> values)
        {
            List<string> parts = new List<string>();
            foreach (int value in values)
                parts.Add(value.ToString(CultureInfo.InvariantCulture));
            return string.Join(",", parts.ToArray());
        }

        /// <summary>按钮高度的总体方差（按实际按钮逐个算，不是按去重集合算）。</summary>
        private static double VarianceOfHeights(List<Button> buttons)
        {
            if (buttons.Count <= 1)
                return 0.0;
            double mean = 0.0;
            for (int i = 0; i < buttons.Count; i++)
                mean += buttons[i].Height;
            mean /= buttons.Count;
            double sum = 0.0;
            for (int i = 0; i < buttons.Count; i++)
                sum += (buttons[i].Height - mean) * (buttons[i].Height - mean);
            return sum / buttons.Count;
        }

        private static string ContainerName(System.Windows.Forms.Control control)
        {
            if (!string.IsNullOrEmpty(control.AccessibleName))
                return control.AccessibleName;
            if (!string.IsNullOrEmpty(control.Text))
                return control.Text.Trim();
            return control.GetType().Name;
        }

        /// <summary>父链上必须有 Panel / GroupBox（控件绝不裸挂窗体；TableLayoutPanel 也是 Panel）。</summary>
        private static bool HasPanelAncestor(System.Windows.Forms.Control control)
        {
            for (System.Windows.Forms.Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is Form)
                    return false;
                if (parent is Panel || parent is GroupBox)
                    return true;
            }
            return false;
        }

        /// <summary>统计重复的 Name 与 AccessibleName（空名不算重名）。</summary>
        private static void CountDuplicateControls(List<System.Windows.Forms.Control> all, out int count, out string detail)
        {
            Dictionary<string, int> names = new Dictionary<string, int>(StringComparer.Ordinal);
            Dictionary<string, int> accessible = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < all.Count; i++)
            {
                string name = all[i].Name;
                if (!string.IsNullOrEmpty(name))
                {
                    int seen;
                    names.TryGetValue(name, out seen);
                    names[name] = seen + 1;
                }
                string accessibleName = all[i].AccessibleName;
                if (!string.IsNullOrEmpty(accessibleName))
                {
                    int seen;
                    accessible.TryGetValue(accessibleName, out seen);
                    accessible[accessibleName] = seen + 1;
                }
            }

            count = 0;
            StringBuilder first = new StringBuilder();
            foreach (KeyValuePair<string, int> pair in names)
            {
                if (pair.Value <= 1)
                    continue;
                count += pair.Value - 1;
                if (first.Length == 0)
                    first.Append("Name ").Append(pair.Key).Append(" ×").Append(pair.Value);
            }
            foreach (KeyValuePair<string, int> pair in accessible)
            {
                if (pair.Value <= 1)
                    continue;
                count += pair.Value - 1;
                if (first.Length == 0)
                    first.Append("AccessibleName ").Append(pair.Key).Append(" ×").Append(pair.Value);
            }
            detail = first.Length == 0 ? null : first.ToString();
        }

        /// <summary>递归统计超出卡片可视区的后代控件（坐标先换算到卡片客户区）。</summary>
        private static int CountOverflow(System.Windows.Forms.Control card, System.Windows.Forms.Control root,
            ref string firstOverflow)
        {
            int count = 0;
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child.Visible && child.Parent != null)
                {
                    Rectangle screen = child.Parent.RectangleToScreen(child.Bounds);
                    Rectangle local = card.RectangleToClient(screen);
                    if (local.Left < -2 || local.Top < -2 ||
                        local.Right > card.ClientSize.Width + 2 || local.Bottom > card.ClientSize.Height + 2)
                    {
                        count++;
                        if (firstOverflow == null)
                            firstOverflow = (child.AccessibleName ?? child.GetType().Name) + " " + local;
                    }
                }
                count += CountOverflow(card, child, ref firstOverflow);
            }
            return count;
        }
    }
}
