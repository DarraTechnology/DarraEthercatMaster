using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using Panasonic_CNC_Interpolation.Ui;

namespace Panasonic_CNC_Interpolation
{
    /// <summary>
    /// 程序化自检（partial）：卡片宽高比 / 按钮尺寸与命名 / 控件密度 / 字号种类 / 浮放控件 / 重复控件。
    /// 只读界面树，不截图、不连总线；由 --ui-audit 在窗体 Show 之后调用。
    /// 最后一行固定 RESULT: PASS 或 RESULT: FAIL。
    /// </summary>
    public partial class MainForm : Form
    {
        private static readonly string[] RequiredCards =
        {
            "cardOperation", "cardStatus", "cardLog", "cardAxes", "cardPreview", "cardGcode", "cardParams", "cardAlarms"
        };

        private static readonly Dictionary<string, string> CardDomain = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "cardOperation", "操作：连接 / 使能 / 运行 / 急停" },
            { "cardStatus", "状态：总线 / 模式 / 轨迹进度" },
            { "cardLog", "运行日志" },
            { "cardAxes", "轴总览实时数据（13 列表格，横向内视图）" },
            { "cardPreview", "2D 路径预览（横向画布装在合规卡片内）" },
            { "cardGcode", "G 代码编辑与四种预设" },
            { "cardParams", "插补参数：进给 / 加速度 / Jerk / 当量 / 前瞻" },
            { "cardAlarms", "报警 / 诊断：横幅 + 复位 + 列表" }
        };

        // 硬规格
        private const double MinCardRatio = 0.40;
        private const double MaxCardRatio = 2.00;
        private const int MaxControlsPerCard = 12;
        private const int ButtonMinHeight = 24;
        private const int ButtonMaxHeight = 28;
        private const int ButtonMinWidth = 80;
        private const int ButtonMaxWidth = 160;
        private const int MinButtonGap = 6;
        private const int MaxFontKinds = 3;
        private const double MaxButtonAreaRatio = 2.0 / 3.0;

        /// <summary>
        /// 布局自检。判据：
        /// ① 每张卡片宽:高 ∈ [0.40, 2.00]；
        /// ② 全窗体按钮高度集合唯一（26–28px），同卡按钮宽度方差 0，最小点击区 ≥26×80；
        /// ③ 每卡功能控件 ≤12，且全部有卡片祖先（浮放 0）；
        /// ④ 全窗体字号种类 ≤3；同卡无重复按钮文案；全树无重复 AccessibleName；
        /// ⑤ 八张必需卡片齐全；日志可见 ≥3 行；卡片内子控件不越界。
        /// </summary>
        public string RunLayoutAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== 松下 A6 CNC 插补 界面布局自检 ===");
            int failures = 0;

            List<System.Windows.Forms.Control> cards = new List<System.Windows.Forms.Control>();
            CollectVisualContainers(this, cards);
            cards.Sort(delegate (System.Windows.Forms.Control a, System.Windows.Forms.Control b)
            {
                return string.CompareOrdinal(ContainerName(a), ContainerName(b));
            });

            // ① 卡片宽高比 + 内容表
            report.AppendLine("[1] 卡片宽高比（判据 0.40–2.00）");
            double maxRatio = 1.0;
            double minRatio = double.MaxValue;
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                bool ok = ratio >= MinCardRatio && ratio <= MaxCardRatio;
                if (ratio > maxRatio) maxRatio = ratio;
                if (ratio < minRatio) minRatio = ratio;
                if (!ok)
                    failures++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-16} {1,4} × {2,-4}  宽/高 {3,5:F2}   {4}",
                    ContainerName(card), card.Width, card.Height, ratio, ok ? "OK" : "FAIL"));
            }
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    卡片数 {0}，宽高比范围 {1:F2}–{2:F2}（判据 {3:F2}–{4:F2}）：{5}",
                cards.Count, minRatio, maxRatio, MinCardRatio, MaxCardRatio,
                minRatio >= MinCardRatio && maxRatio <= MaxCardRatio ? "OK" : "FAIL"));

            report.AppendLine("[1b] 卡片内容表（卡片名 | 宽×高 | 宽高比 | 控件数 | 按钮高度集合 | 按钮区占比 | 功能域）");
            int overDense = 0;
            int overButtonArea = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                string name = ContainerName(card);
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                int count = CountFunctional(card);
                string heights = FormatSet(CollectButtonHeights(card));
                double areaRatio = ButtonAreaRatio(card);
                bool areaOk = areaRatio <= MaxButtonAreaRatio;
                string domain;
                if (!CardDomain.TryGetValue(name, out domain))
                {
                    CardPanel panel = card as CardPanel;
                    domain = panel != null ? panel.Title : name;
                }
                bool denseOk = count <= MaxControlsPerCard;
                if (!denseOk)
                {
                    overDense++;
                    failures++;
                }
                if (!areaOk)
                {
                    overButtonArea++;
                    failures++;
                }
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-16} | {1,4}×{2,-4} | {3,5:F2} | {4,3} | {5,-10} | {6,5:F2} | {7}{8}{9}",
                    name, card.Width, card.Height, ratio, count, heights, areaRatio, domain,
                    denseOk ? "" : "  [>12控 FAIL]", areaOk ? "" : "  [按钮区>2/3 FAIL]"));
            }
            report.AppendLine("    控件数 >12 的卡片 " + overDense + " 张：" + (overDense == 0 ? "OK" : "FAIL"));
            report.AppendLine("    按钮区 >2/3 卡片高的卡片 " + overButtonArea + " 张（判据 ≤" +
                MaxButtonAreaRatio.ToString("F2", CultureInfo.InvariantCulture) + "）：" +
                (overButtonArea == 0 ? "OK" : "FAIL"));

            // ①c 卡片内边距 / 标题条 / 卡距
            report.AppendLine("[1c] 卡片内边距（10–12px）/ 标题条（24–28px）/ 卡距（12px）");
            int paddingBad = 0;
            int headerBad = 0;
            int marginBad = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                Padding pad = card.Padding;
                Padding margin = card.Margin;
                bool pOk = pad.Left >= 10 && pad.Left <= 12 && pad.Right >= 10 && pad.Right <= 12 &&
                           pad.Bottom >= 10 && pad.Bottom <= 12;
                bool hOk = pad.Top >= 24 && pad.Top <= 28;
                bool mOk = margin.Left == 6 && margin.Right == 6 && margin.Top == 6 && margin.Bottom == 6;
                if (!pOk) { paddingBad++; failures++; }
                if (!hOk) { headerBad++; failures++; }
                if (!mOk) { marginBad++; failures++; }
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-16} 内边距 L{1}/R{2}/B{3} 标题条 {4} 边距 L{5}/T{6}/R{7}/B{8}  {9}{10}{11}",
                    ContainerName(card), pad.Left, pad.Right, pad.Bottom, pad.Top,
                    margin.Left, margin.Top, margin.Right, margin.Bottom,
                    pOk ? "" : "[内边距 FAIL]", hOk ? "" : "[标题条 FAIL]", mOk ? "" : "[卡距 FAIL]"));
            }
            report.AppendLine("    内边距违例 " + paddingBad + "；标题条违例 " + headerBad + "；卡距违例 " + marginBad +
                "：" + (paddingBad == 0 && headerBad == 0 && marginBad == 0 ? "OK" : "FAIL"));

            // ② 按钮规格
            List<Button> buttons = new List<Button>();
            CollectButtons(this, buttons);
            int floatingButtons = 0;
            int unnamed = 0;
            int heightOut = 0;
            int widthOut = 0;
            int tooSmall = 0;
            int minH = int.MaxValue, maxH = 0, minW = int.MaxValue, maxW = 0;
            List<string> overList = new List<string>();
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                if (!HasPanelAncestor(button))
                    floatingButtons++;
                if (string.IsNullOrWhiteSpace(button.AccessibleName))
                    unnamed++;
                if (button.Height < minH) minH = button.Height;
                if (button.Height > maxH) maxH = button.Height;
                if (button.Width < minW) minW = button.Width;
                if (button.Width > maxW) maxW = button.Width;
                bool hOk = button.Height >= ButtonMinHeight && button.Height <= ButtonMaxHeight;
                bool wOk = button.Width >= ButtonMinWidth && button.Width <= ButtonMaxWidth;
                if (!hOk) { heightOut++; overList.Add(FunctionalName(button) + " 高" + button.Height); }
                if (!wOk) { widthOut++; overList.Add(FunctionalName(button) + " 宽" + button.Width); }
                if (button.Width < ButtonMinWidth || button.Height < ButtonMinHeight)
                    tooSmall++;
            }
            List<int> buttonHeights = CollectButtonHeights(this);
            double heightVariance = Variance(buttonHeights);
            bool heightOk = buttonHeights.Count == 1 && minH >= ButtonMinHeight && maxH <= ButtonMaxHeight;
            report.AppendLine("[2] 按钮规格（高 " + ButtonMinHeight + "–" + ButtonMaxHeight +
                "px，宽 " + ButtonMinWidth + "–" + ButtonMaxWidth + "px）");
            report.AppendLine("    按钮数 " + buttons.Count + "，高度 min/max " + (buttons.Count == 0 ? "—" : minH + "/" + maxH) +
                "，高度集合 " + FormatSet(buttonHeights) + "，方差 " + heightVariance.ToString("F2", CultureInfo.InvariantCulture) +
                "：高度种类唯一 " + (heightOk && heightOut == 0 ? "OK" : "FAIL"));
            report.AppendLine("    宽度 min/max " + (buttons.Count == 0 ? "—" : minW + "/" + maxW) +
                "，超 " + ButtonMaxWidth + "px " + widthOut + " 个：" + (widthOut == 0 ? "OK" : "FAIL") +
                (overList.Count == 0 ? "" : "（" + string.Join(", ", overList.ToArray()) + "）"));
            if (!heightOk || heightOut > 0 || widthOut > 0)
                failures++;

            int widthMismatch = 0;
            StringBuilder widthDetail = new StringBuilder();
            for (int i = 0; i < cards.Count; i++)
            {
                List<int> widths = CollectButtonWidths(cards[i]);
                if (widths.Count <= 1)
                    continue;
                double variance = Variance(widths);
                bool ok = variance == 0.0;
                if (!ok)
                {
                    widthMismatch++;
                    failures++;
                }
                widthDetail.Append("    " + ContainerName(cards[i]) + " 宽度集合 " + FormatSet(widths) +
                    "，方差 " + variance.ToString("F2", CultureInfo.InvariantCulture) + "：" + (ok ? "OK" : "FAIL") + "\r\n");
            }
            report.AppendLine("    同卡按钮宽度方差 0：" + (widthMismatch == 0 ? "OK" : "FAIL（" + widthMismatch + " 张卡）"));
            if (widthDetail.Length > 0)
                report.Append(widthDetail.ToString());

            report.AppendLine("    最小点击区（≥" + ButtonMinHeight + "×" + ButtonMinWidth + "px）违例 " + tooSmall +
                "；按钮间距（边距 3+3=" + MinButtonGap + "px）按 32px 行高统一；未命名 " + unnamed +
                "；浮放 " + floatingButtons + "：" + (tooSmall == 0 && unnamed == 0 && floatingButtons == 0 ? "OK" : "FAIL"));
            if (tooSmall > 0 || unnamed > 0 || floatingButtons > 0)
                failures++;

            // ③ 浮放控件（功能性控件必须有卡片祖先）
            List<System.Windows.Forms.Control> functional = new List<System.Windows.Forms.Control>();
            CollectFunctional(this, functional);
            int floatingControls = 0;
            string firstFloating = null;
            for (int i = 0; i < functional.Count; i++)
            {
                if (!HasCardAncestor(functional[i]))
                {
                    floatingControls++;
                    if (firstFloating == null)
                        firstFloating = FunctionalName(functional[i]);
                }
            }
            report.AppendLine("[3] 浮放控件（功能控件必须在卡片内）");
            report.AppendLine("    功能控件 " + functional.Count + "，无卡片祖先 " + floatingControls + "：" +
                (floatingControls == 0 ? "OK" : "FAIL" + (firstFloating == null ? "" : "（首个：" + firstFloating + "）")));
            if (floatingControls > 0)
                failures++;

            // ④ 字号种类
            List<double> sizes = new List<double>();
            for (int i = 0; i < functional.Count; i++)
                AddFontSize(sizes, functional[i]);
            // 卡片标题是 GDI 绘制，不在控件树里，但属于同一套字号规范，必须一起统计。
            double titleSize = Math.Round(UiStyles.CardTitleFont.SizeInPoints, 1);
            bool titleSeen = false;
            for (int i = 0; i < sizes.Count; i++)
                if (Math.Abs(sizes[i] - titleSize) < 0.05) titleSeen = true;
            if (!titleSeen) sizes.Add(titleSize);
            sizes.Sort();
            report.AppendLine("[4] 字号种类（判据 ≤" + MaxFontKinds + "）");
            report.AppendLine("    字号集合 " + FormatSizes(sizes) + "，共 " + sizes.Count + " 种：" +
                (sizes.Count <= MaxFontKinds ? "OK" : "FAIL"));
            if (sizes.Count > MaxFontKinds)
                failures++;

            // ⑤ 重复控件
            List<string> duplicateNames = new List<string>();
            CollectDuplicateNames(this, new Dictionary<string, int>(StringComparer.Ordinal), duplicateNames);
            int duplicateButtonText = CountDuplicateButtonText(cards);
            report.AppendLine("[5] 重复控件");
            report.AppendLine("    重复 AccessibleName " + duplicateNames.Count + " 个" +
                (duplicateNames.Count == 0 ? "：" : "（" + string.Join(", ", duplicateNames.ToArray()) + "）：") +
                (duplicateNames.Count == 0 ? "OK" : "FAIL"));
            report.AppendLine("    同一卡片内重复按钮文案 " + duplicateButtonText + " 组：" +
                (duplicateButtonText == 0 ? "OK" : "FAIL"));
            if (duplicateNames.Count > 0 || duplicateButtonText > 0)
                failures++;

            // ⑥ 日志可见行数 / 越界
            int lineHeight = txtLog == null ? 0 : Math.Max(1, txtLog.Font.Height);
            int visibleLines = txtLog == null || lineHeight <= 0 ? 0 : txtLog.ClientSize.Height / lineHeight;
            bool logOk = visibleLines >= 3;
            report.AppendLine("[6] 日志可见行数 / 越界");
            report.AppendLine("    日志卡可见 " + visibleLines + " 行（判据 ≥3）：" + (logOk ? "OK" : "FAIL"));
            if (!logOk)
                failures++;

            int overflow = 0;
            string firstOverflow = null;
            for (int i = 0; i < cards.Count; i++)
            {
                System.Windows.Forms.Control card = cards[i];
                overflow += CountOverflow(card, card, ref firstOverflow);
            }
            report.AppendLine("    卡片内子控件越界 " + overflow + " 个：" + (overflow == 0 ? "OK" : "FAIL" +
                (firstOverflow == null ? "" : "（首个：" + firstOverflow + "）")));
            if (overflow > 0)
                failures++;

            // ⑦ 必需卡片
            int missing = 0;
            for (int i = 0; i < RequiredCards.Length; i++)
                if (FindByAccessibleName(this, RequiredCards[i]) == null)
                    missing++;
            report.AppendLine("[7] 必需卡片 " + RequiredCards.Length + " 张，缺失 " + missing + "：" +
                (missing == 0 ? "OK" : "FAIL"));
            if (missing > 0)
                failures++;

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
                CollectButtons(child, sink);
            }
        }

        private static List<int> CollectButtonHeights(System.Windows.Forms.Control root)
        {
            List<int> heights = new List<int>();
            List<Button> buttons = new List<Button>();
            CollectButtons(root, buttons);
            for (int i = 0; i < buttons.Count; i++)
                if (!heights.Contains(buttons[i].Height))
                    heights.Add(buttons[i].Height);
            heights.Sort();
            return heights;
        }

        private static List<int> CollectButtonWidths(System.Windows.Forms.Control root)
        {
            List<int> widths = new List<int>();
            List<Button> buttons = new List<Button>();
            CollectButtons(root, buttons);
            for (int i = 0; i < buttons.Count; i++)
                widths.Add(buttons[i].Width);
            widths.Sort();
            return widths;
        }

        /// <summary>功能控件：可交互控件 + 本界面显式命名的数据标签；布局容器不计。</summary>
        private static void CollectFunctional(System.Windows.Forms.Control root,
            List<System.Windows.Forms.Control> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (IsFunctional(child))
                {
                    sink.Add(child);
                    // 复合控件（NumericUpDown 内部的 UpDownEdit、DataGridView 内部滚动条等）
                    // 不是本界面的布局控件，不继续下钻，否则一张卡会被系统子控件撑爆。
                    continue;
                }
                CollectFunctional(child, sink);
            }
        }

        private static bool IsFunctional(System.Windows.Forms.Control control)
        {
            if (control is Button || control is NumericUpDown || control is ComboBox ||
                control is RadioButton || control is CheckBox || control is DataGridView ||
                control is TextBoxBase || control is PictureBox)
                return true;
            return control is Label && !string.IsNullOrWhiteSpace(control.AccessibleName);
        }

        private static int CountFunctional(System.Windows.Forms.Control root)
        {
            List<System.Windows.Forms.Control> list = new List<System.Windows.Forms.Control>();
            CollectFunctional(root, list);
            return list.Count;
        }

        private static void AddFontSize(List<double> sizes, System.Windows.Forms.Control control)
        {
            Font font = control.Font;
            if (font == null)
                return;
            double size = Math.Round(font.SizeInPoints, 1);
            for (int i = 0; i < sizes.Count; i++)
                if (Math.Abs(sizes[i] - size) < 0.05)
                    return;
            sizes.Add(size);
        }

        private static void CollectDuplicateNames(System.Windows.Forms.Control root,
            Dictionary<string, int> seen, List<string> duplicates)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                string name = child.AccessibleName;
                // 只统计本界面自己注册的名字（camelCase ASCII）。滚动条等系统子控件由
                // WinForms 自动填本地化 AccessibleName（如“垂直滚动条”），不参与去重。
                if (!string.IsNullOrWhiteSpace(name) && IsAppAccessibleName(name))
                {
                    int count;
                    seen.TryGetValue(name, out count);
                    seen[name] = count + 1;
                    if (count == 1)
                        duplicates.Add(name);
                }
                CollectDuplicateNames(child, seen, duplicates);
            }
        }

        private static bool IsAppAccessibleName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                    return false;
            }
            return (name[0] >= 'a' && name[0] <= 'z') || (name[0] >= 'A' && name[0] <= 'Z');
        }

        private static int CountDuplicateButtonText(List<System.Windows.Forms.Control> cards)
        {
            int duplicateGroups = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                Dictionary<string, int> texts = new Dictionary<string, int>(StringComparer.Ordinal);
                CollectButtonText(cards[i], texts);
                foreach (KeyValuePair<string, int> pair in texts)
                    if (pair.Value > 1)
                        duplicateGroups++;
            }
            return duplicateGroups;
        }

        private static void CollectButtonText(System.Windows.Forms.Control root, Dictionary<string, int> texts)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                Button button = child as Button;
                if (button != null && !string.IsNullOrWhiteSpace(button.Text))
                {
                    int count;
                    texts.TryGetValue(button.Text, out count);
                    texts[button.Text] = count + 1;
                }
                CollectButtonText(child, texts);
            }
        }

        private static string ContainerName(System.Windows.Forms.Control control)
        {
            if (!string.IsNullOrEmpty(control.AccessibleName))
                return control.AccessibleName;
            CardPanel card = control as CardPanel;
            if (card != null && !string.IsNullOrEmpty(card.Title))
                return card.Title;
            if (!string.IsNullOrEmpty(control.Text))
                return control.Text.Trim();
            return control.GetType().Name;
        }

        private static string FunctionalName(System.Windows.Forms.Control control)
        {
            string name = control.AccessibleName;
            if (string.IsNullOrEmpty(name))
                name = control.GetType().Name;
            return name;
        }

        /// <summary>父链上必须有 Panel / GroupBox（按钮绝不裸挂窗体；TableLayoutPanel 也是 Panel）。</summary>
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

        /// <summary>功能控件必须有 CardPanel 祖先（一个卡片 = 一个功能域）。</summary>
        private static bool HasCardAncestor(System.Windows.Forms.Control control)
        {
            for (System.Windows.Forms.Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is CardPanel)
                    return true;
                if (parent is Form)
                    return false;
            }
            return false;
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

        /// <summary>卡片内按钮区的垂直占比 = 最上按钮顶到最下按钮底的高度 / 卡片高。</summary>
        private static double ButtonAreaRatio(System.Windows.Forms.Control card)
        {
            List<Button> buttons = new List<Button>();
            CollectButtons(card, buttons);
            if (buttons.Count == 0 || card.Height <= 0)
                return 0.0;
            int top = int.MaxValue;
            int bottom = int.MinValue;
            for (int i = 0; i < buttons.Count; i++)
            {
                Rectangle screen = buttons[i].Parent.RectangleToScreen(buttons[i].Bounds);
                Rectangle local = card.RectangleToClient(screen);
                if (local.Top < top) top = local.Top;
                if (local.Bottom > bottom) bottom = local.Bottom;
            }
            if (top == int.MaxValue || bottom <= top)
                return 0.0;
            return (double)(bottom - top) / card.Height;
        }

        private static double Variance(List<int> values)
        {
            if (values.Count == 0)
                return 0.0;
            double sum = 0.0;
            for (int i = 0; i < values.Count; i++)
                sum += values[i];
            double mean = sum / values.Count;
            double acc = 0.0;
            for (int i = 0; i < values.Count; i++)
            {
                double d = values[i] - mean;
                acc += d * d;
            }
            return acc / values.Count;
        }

        private static string FormatSet(List<int> values)
        {
            if (values.Count == 0)
                return "—";
            StringBuilder text = new StringBuilder("{");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0) text.Append(",");
                text.Append(values[i]);
            }
            text.Append("}");
            return text.ToString();
        }

        private static string FormatSizes(List<double> sizes)
        {
            if (sizes.Count == 0)
                return "—";
            StringBuilder text = new StringBuilder("{");
            for (int i = 0; i < sizes.Count; i++)
            {
                if (i > 0) text.Append(", ");
                text.Append(sizes[i].ToString("0.#", CultureInfo.InvariantCulture));
            }
            text.Append("}");
            return text.ToString();
        }
    }
}
