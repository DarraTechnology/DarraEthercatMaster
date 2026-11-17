using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using FurutaPendulum.Control;

namespace FurutaPendulum.Ui
{
    /// <summary>
    /// 程序化自检（partial）：布局 / 界面契约 / 按钮矩阵 / 参数 / 按钮动作五套。只读界面树与内存数据，
    /// 不需要截图、不连总线；由 Program 的 --ui-audit 在窗体 Show 之后调用。
    /// 每套最后一行固定 RESULT: PASS 或 RESULT: FAIL。
    /// </summary>
    public sealed partial class MainForm : Form
    {
        private static readonly string[] CardNames =
        {
            "operationConnect", "operationManual", "operationRun", "operationParams", "statusPanel",
            "cardStepLive", "cardPdo", "cardCurrent", "cardLog",
            "cardDial", "cardAngle", "cardPid", "cardDevice"
        };

        /// <summary>
        /// 布局与参数自检。判据：
        /// ⓪ 主视野两页签默认停在「实时」；「参数与换算」默认收起，审计切过去后控件仍可读且尺寸非零；
        /// ① 每个视觉容器（13 块 CardPanel）宽:高、高:宽都 ≤2.0；每张卡片宽高比在 0.4–2.0；
        /// ② 每个按钮的父链上有 Panel / GroupBox（绝不裸挂窗体），按钮高 24–28px、宽 ≤160；
        /// ③ 每转计数 = 200 × 细分数 的双向联动成立；
        /// ④ PID 参数只出现在 cardPid（numPid*），设备参数卡与 PID 卡零交叉字段；
        /// ⑤ 日志可见 ≥3 行、左栏 200–220px、卡片内子控件不越界。
        /// </summary>
        public string RunLayoutAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== Furuta 界面布局自检 ===");
            int failures = 0;

            // ⓪ 主视野页签：「参数与换算」是默认收起的次级视图，先切过去把折叠内容读一遍再切回，
            //    这样折叠既不影响审计读到控件，也能证明「一键展开即可查参数」。
            report.AppendLine("[0] 主视野页签（实时 / 参数与换算）");
            if (!AuditMainTabs(report))
                failures++;

            // ① 视觉容器宽高比
            List<System.Windows.Forms.Control> containers = new List<System.Windows.Forms.Control>();
            CollectVisualContainers(this, containers);
            containers.Sort(delegate (System.Windows.Forms.Control a, System.Windows.Forms.Control b)
            {
                return string.CompareOrdinal(ContainerName(a), ContainerName(b));
            });
            report.AppendLine("[1] 视觉容器宽高比（宽:高 与 高:宽 都必须 ≤2.0）");
            for (int i = 0; i < containers.Count; i++)
            {
                System.Windows.Forms.Control container = containers[i];
                int w = container.Width;
                int h = container.Height;
                bool ok = w > 0 && h > 0 && w <= h * 2 && h <= w * 2;
                double ratio = h > 0 ? (double)w / h : 0.0;
                double worst = ratio > 1.0 ? ratio : (ratio > 0.0 ? 1.0 / ratio : 0.0);
                if (!ok)
                    failures++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-20} {1,4} × {2,-4}  宽/高 {3,5:F2}  最大 {4,5:F2}   {5}",
                    ContainerName(container), w, h, ratio, worst, ok ? "OK" : "FAIL"));
            }
            report.AppendLine("    容器数 " + containers.Count);

            // ①b 每张卡片的宽高比（规格 0.4–2.0，宽/高；最坏方向单独打印）
            report.AppendLine("[1b] 每张卡片宽高比（规格 0.4–2.0，宽/高）");
            for (int i = 0; i < CardNames.Length; i++)
            {
                CardPanel card = FindByAccessibleName(this, CardNames[i]) as CardPanel;
                if (card == null)
                {
                    report.AppendLine("    " + CardNames[i] + " 未找到：FAIL");
                    failures++;
                    continue;
                }
                double ratio = card.Height > 0 ? (double)card.Width / card.Height : 0.0;
                double worst = ratio > 1.0 ? ratio : (ratio > 0.0 ? 1.0 / ratio : 0.0);
                bool ok = ratio >= 0.4 && ratio <= 2.0 && card.Controls.Count > 0;
                if (!ok)
                    failures++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-18} {1,4} × {2,-4}  宽/高 {3:F3}  最坏 {4:F3}  子控件 {5}  {6}",
                    CardNames[i], card.Width, card.Height, ratio, worst, card.Controls.Count, ok ? "OK" : "FAIL"));
            }

            // ② 按钮：高度集合 / 宽度 / 最小点击区（数值断言，不靠目测）
            List<Button> buttons = new List<Button>();
            CollectButtons(this, buttons);
            List<CardPanel> cards = new List<CardPanel>();
            CollectCards(this, cards);

            int buttonMinHeight = int.MaxValue;
            int buttonMaxHeight = 0;
            int buttonMinWidth = int.MaxValue;
            int buttonMaxWidth = 0;
            HashSet<int> heightKinds = new HashSet<int>();
            double heightSum = 0.0;
            double heightSumSq = 0.0;
            for (int i = 0; i < buttons.Count; i++)
            {
                Button button = buttons[i];
                heightKinds.Add(button.Height);
                heightSum += button.Height;
                heightSumSq += (double)button.Height * button.Height;
                if (button.Height < buttonMinHeight) buttonMinHeight = button.Height;
                if (button.Height > buttonMaxHeight) buttonMaxHeight = button.Height;
                if (button.Width < buttonMinWidth) buttonMinWidth = button.Width;
                if (button.Width > buttonMaxWidth) buttonMaxWidth = button.Width;
            }
            double heightMean = buttons.Count > 0 ? heightSum / buttons.Count : 0.0;
            double heightVariance = buttons.Count > 0
                ? Math.Max(0.0, heightSumSq / buttons.Count - heightMean * heightMean)
                : 0.0;
            bool heightOk = buttons.Count > 0 && heightKinds.Count == 1 &&
                            buttonMinHeight >= 24 && buttonMaxHeight <= 28 && heightVariance < 1e-9;
            bool clickOk = buttons.Count > 0 && buttonMinHeight >= 24 && buttonMinWidth >= 80;
            bool widthCapOk = buttonMaxWidth <= 160;
            report.AppendLine("[2] 按钮：高 24–28 / 宽 ≤160 / 点击区 ≥80×24");
            report.AppendLine("    按钮数 " + buttons.Count + "；高度 min/max = " + buttonMinHeight + "/" +
                buttonMaxHeight + " px（种类 " + heightKinds.Count + "，方差 " +
                heightVariance.ToString("F3") + "）；宽度 min/max = " + buttonMinWidth + "/" +
                buttonMaxWidth + " px");
            report.AppendLine("    高度集合方差=0 " + (heightVariance < 1e-9) + "；最小点击区 " +
                buttonMinWidth + "×" + buttonMinHeight + " px；宽度上限 ≤160 " + widthCapOk + "：" +
                (heightOk && clickOk && widthCapOk ? "OK" : "FAIL"));
            if (!(heightOk && clickOk && widthCapOk))
                failures++;

            // ②b 每卡：同宽 / 间距 ≥6 / 按钮区占比 ≤2/3 / 内边距 10–12 / 卡距 12
            report.AppendLine("[2b] 每卡按钮宽度一致性 / 间距 / 按钮区占比 / 内边距 / 卡距");
            for (int c = 0; c < cards.Count; c++)
            {
                CardPanel card = cards[c];
                List<Button> cardButtons = new List<Button>();
                for (int b = 0; b < buttons.Count; b++)
                {
                    if (ReferenceEquals(FindCardAncestor(buttons[b]), card))
                        cardButtons.Add(buttons[b]);
                }

                int contentHeight = Math.Max(1, card.ClientSize.Height - CardPanel.HeaderHeight - CardPanel.Pad);
                string widthsText = "无按钮";
                bool sameWidth = true;
                int minGap = int.MaxValue;
                double areaRatio = 0.0;
                if (cardButtons.Count > 0)
                {
                    HashSet<int> widthKinds = new HashSet<int>();
                    int minW = int.MaxValue;
                    int maxW = 0;
                    double wSum = 0.0;
                    double wSumSq = 0.0;
                    int top = int.MaxValue;
                    int bottom = int.MinValue;
                    List<Rectangle> rects = new List<Rectangle>(cardButtons.Count);
                    for (int b = 0; b < cardButtons.Count; b++)
                    {
                        Button button = cardButtons[b];
                        widthKinds.Add(button.Width);
                        wSum += button.Width;
                        wSumSq += (double)button.Width * button.Width;
                        if (button.Width < minW) minW = button.Width;
                        if (button.Width > maxW) maxW = button.Width;
                        Rectangle rect = CardRect(card, button);
                        rects.Add(rect);
                        if (rect.Top < top) top = rect.Top;
                        if (rect.Bottom > bottom) bottom = rect.Bottom;
                    }
                    double meanW = wSum / cardButtons.Count;
                    double varW = Math.Max(0.0, wSumSq / cardButtons.Count - meanW * meanW);
                    sameWidth = widthKinds.Count == 1 && varW < 1e-9;
                    widthsText = minW + "–" + maxW + " px（种类 " + widthKinds.Count +
                                 "，方差 " + varW.ToString("F2") + "）";
                    areaRatio = (bottom - top) / (double)contentHeight;

                    for (int a = 0; a < rects.Count; a++)
                    {
                        for (int b = a + 1; b < rects.Count; b++)
                        {
                            Rectangle ra = rects[a];
                            Rectangle rb = rects[b];
                            if (ra.Right <= rb.Left || rb.Right <= ra.Left)
                            {
                                int gap = Math.Max(ra.Left - rb.Right, rb.Left - ra.Right);
                                if (gap >= 0 && gap < minGap) minGap = gap;
                            }
                            if (ra.Bottom <= rb.Top || rb.Bottom <= ra.Top)
                            {
                                int gap = Math.Max(ra.Top - rb.Bottom, rb.Top - ra.Bottom);
                                if (gap >= 0 && gap < minGap) minGap = gap;
                            }
                        }
                    }
                }
                bool padOk = card.Padding.Left >= 10 && card.Padding.Left <= 12 &&
                             card.Padding.Right >= 10 && card.Padding.Right <= 12 &&
                             card.Padding.Bottom >= 10 && card.Padding.Bottom <= 12;
                bool gapOk = card.Margin.Left == CardPanel.Gap && card.Margin.Right == CardPanel.Gap &&
                             card.Margin.Top == CardPanel.Gap && card.Margin.Bottom == CardPanel.Gap;
                bool spacingOk = minGap == int.MaxValue || minGap >= 6;
                bool areaOk = areaRatio <= (2.0 / 3.0) + 1e-9;
                bool cardOk = sameWidth && spacingOk && areaOk && padOk && gapOk;
                if (!cardOk)
                    failures++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "    {0,-18} 按钮 {1,2} 个  宽度 {2}  最小间距 {3} px  按钮区 {4:P1} / 内容高 {5} px  内边距 {6}  卡距 {7}  {8}",
                    ContainerName(card), cardButtons.Count, widthsText,
                    minGap == int.MaxValue ? -1 : minGap, areaRatio, contentHeight,
                    padOk ? "OK" : "FAIL", gapOk ? "OK" : "FAIL", cardOk ? "OK" : "FAIL"));
            }

            // ②c 每卡交互控件数（按钮 + 数字输入；规格 ≤12）
            report.AppendLine("[2c] 每卡交互控件数（按钮 + 数字输入，规格 ≤12）");
            for (int c = 0; c < cards.Count; c++)
            {
                CardPanel card = cards[c];
                int buttonsInCard = 0;
                int numericsInCard = 0;
                CountInteractive(card, ref buttonsInCard, ref numericsInCard);
                int interactive = buttonsInCard + numericsInCard;
                int total = CountDescendants(card);
                bool ok = interactive <= 12;
                if (!ok)
                    failures++;
                report.AppendLine("    " + ContainerName(card) + " 按钮 " + buttonsInCard +
                    " + 数字输入 " + numericsInCard + " = " + interactive +
                    "（子控件总数 " + total + "）：" + (ok ? "OK" : "FAIL（>12）"));
            }

            // ②d 字号种类（控件字体 + 卡片标题 + 表盘自绘；规格 ≤3）
            report.AppendLine("[2d] 全窗体字号种类（规格 ≤3）");
            HashSet<float> fontSizes = new HashSet<float>();
            CollectTextFontSizes(this, fontSizes);
            fontSizes.Add(UiStyles.CardTitleFont.Size);
            float[] dialSizes = PendulumDialView.RenderedFontSizes();
            for (int i = 0; i < dialSizes.Length; i++)
                fontSizes.Add(dialSizes[i]);
            List<float> sortedSizes = new List<float>(fontSizes);
            sortedSizes.Sort();
            string sizeText = "";
            for (int i = 0; i < sortedSizes.Count; i++)
                sizeText += (i == 0 ? "" : " / ") + sortedSizes[i].ToString("0.#");
            bool fontOk = sortedSizes.Count <= 3;
            report.AppendLine("    字号集合：" + sizeText + "（种类 " + sortedSizes.Count + "）：" +
                (fontOk ? "OK" : "FAIL（>3）"));
            if (!fontOk)
                failures++;

            // ②e 浮放控件（按钮 / 数字输入必须有 Panel 或 GroupBox 祖先；规格 0）
            report.AppendLine("[2e] 浮放控件数（规格 0）");
            int floating = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                if (!HasPanelAncestor(buttons[i]))
                    floating++;
            }
            List<NumericUpDown> numerics = new List<NumericUpDown>();
            CollectNumeric(this, numerics);
            for (int i = 0; i < numerics.Count; i++)
            {
                if (!HasPanelAncestor(numerics[i]))
                    floating++;
            }
            report.AppendLine("    按钮 " + buttons.Count + " + 数字输入 " + numerics.Count +
                "，浮放 " + floating + " 个：" + (floating == 0 ? "OK" : "FAIL"));
            if (floating > 0)
                failures++;

            // ③ 细分数 ↔ 每转计数联动
            report.AppendLine("[3] 每转计数 = 200 × 细分数 联动");
            bool defaultOk = MOTOR_FULL_STEPS_PER_REV * DEFAULT_ARM_MICRO_STEPS == 10000m;
            report.AppendLine("    默认：200 × 50 = " + (MOTOR_FULL_STEPS_PER_REV * DEFAULT_ARM_MICRO_STEPS) +
                "（期望 10000）：" + (defaultOk ? "OK" : "FAIL"));
            if (!defaultOk)
                failures++;

            bool linkageOk = false;
            decimal microBackup = _microStepBox.Value;
            decimal countsBackup = _armCprConvBox.Value;
            try
            {
                _microStepBox.Value = 32m;
                decimal fromMicro = _armCprConvBox.Value;
                _armCprConvBox.Value = 12800m;
                decimal fromCounts = _microStepBox.Value;
                linkageOk = fromMicro == 6400m && fromCounts == 64m;
                report.AppendLine("    细分 32 → 每转计数 " + fromMicro + "（期望 6400）；" +
                    "每转计数 12800 → 细分 " + fromCounts + "（期望 64）：" + (linkageOk ? "OK" : "FAIL"));
            }
            catch (Exception ex)
            {
                report.AppendLine("    联动测试异常：" + ex.GetType().Name + " " + ex.Message + "：FAIL");
            }
            finally
            {
                _suppressParamEvents = true;
                _suppressConvEvents = true;
                try
                {
                    _microStepBox.Value = microBackup;
                    _armCprConvBox.Value = countsBackup;
                }
                finally
                {
                    _suppressConvEvents = false;
                    _suppressParamEvents = false;
                }
                UpdateStepCountsLabel();
                RefreshLimitCountFields();
            }
            if (!linkageOk)
                failures++;

            // ④ PID 唯一性 / 两块参数零交叉
            report.AppendLine("[4] PID 参数只在一个卡片 / 参数块零交叉");
            List<NumericUpDown> pidBoxes = new List<NumericUpDown>();
            CollectNumeric(this, pidBoxes);
            int pidCount = 0;
            int pidOutside = 0;
            System.Windows.Forms.Control pidCard = FindByAccessibleName(this, "cardPid");
            System.Windows.Forms.Control deviceCard = FindByAccessibleName(this, "cardDevice");
            for (int i = 0; i < pidBoxes.Count; i++)
            {
                string name = pidBoxes[i].AccessibleName ?? "";
                if (name.StartsWith("numPid", StringComparison.Ordinal))
                {
                    pidCount++;
                    if (pidCard == null || !IsDescendant(pidBoxes[i], pidCard))
                        pidOutside++;
                }
            }
            bool pidOk = pidCount == 3 && pidOutside == 0 && pidCard != null;
            report.AppendLine("    平衡 PID 输入框 " + pidCount + " 个（期望 3：numPidKp/Ki/Kd），卡外 " +
                pidOutside + " 个：" + (pidOk ? "OK" : "FAIL"));
            if (!pidOk)
                failures++;

            bool crossPid = deviceCard != null && ContainsNamePrefix(deviceCard, "numPid");
            bool crossDevice = pidCard != null && (ContainsNamePrefix(pidCard, "numArmCountsPerRev") ||
                ContainsNamePrefix(pidCard, "numLimit") || ContainsNamePrefix(pidCard, "numMicroSteps") ||
                ContainsNamePrefix(pidCard, "numPendulumCpr"));
            report.AppendLine("    PID 卡含设备字段 " + crossDevice + "；设备卡含 PID 字段 " + crossPid +
                "：" + (!crossDevice && !crossPid ? "OK" : "FAIL"));
            if (crossDevice || crossPid)
                failures++;

            // ⑤ 日志 / 左栏 / 越界
            int lineHeight = _logBox == null ? 0 : Math.Max(1, _logBox.Font.Height);
            int visibleLines = _logBox == null || lineHeight <= 0 ? 0 : _logBox.ClientSize.Height / lineHeight;
            bool logOk = visibleLines >= 3;
            report.AppendLine("[5] 日志可见行数 / 左栏宽度 / 越界");
            report.AppendLine("    日志卡可见 " + visibleLines + " 行（判据 ≥3）：" + (logOk ? "OK" : "FAIL"));
            if (!logOk)
                failures++;

            System.Windows.Forms.Control rail = FindByAccessibleName(this, "leftColumn");
            int railWidth = rail == null ? -1 : rail.Width;
            bool railOk = railWidth >= 200 && railWidth <= 220;
            report.AppendLine("    左栏宽度 " + railWidth + " px（判据 200–220）：" + (railOk ? "OK" : "FAIL"));
            if (!railOk)
                failures++;

            int overflow = 0;
            string firstOverflow = null;
            for (int i = 0; i < containers.Count; i++)
            {
                System.Windows.Forms.Control card = containers[i];
                overflow += CountOverflow(card, card, ref firstOverflow);
            }
            report.AppendLine("    卡片内子控件越界 " + overflow + " 个：" + (overflow == 0 ? "OK" : "FAIL" +
                (firstOverflow == null ? "" : "（首个：" + firstOverflow + "）")));
            if (overflow > 0)
                failures++;

            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        /// <summary>
        /// 主视野页签自检：页数 2 / 默认停在「实时」；切到「参数与换算」后角度、PID、换算与限位控件
        /// 全部可读且尺寸非零；切回「实时」后步进实时 11 个读数逐项打印（控件名 + 文案 + 当前文本）。
        /// </summary>
        private bool AuditMainTabs(StringBuilder report)
        {
            TabControl tabs = FindByAccessibleName(this, "mainTabs") as TabControl;
            if (tabs == null || tabs.TabPages.Count != 2)
            {
                report.AppendLine("    mainTabs 未找到或页数 ≠ 2：FAIL");
                return false;
            }

            bool ok = true;
            string selectedName = tabs.SelectedIndex >= 0 ? tabs.TabPages[tabs.SelectedIndex].Text : "无";
            bool defaultOk = tabs.SelectedIndex == 0;
            report.AppendLine("    页签 " + tabs.TabPages[0].Text + " / " + tabs.TabPages[1].Text +
                "；默认选中「" + selectedName + "」（要求「" + tabs.TabPages[0].Text + "」）：" +
                (defaultOk ? "OK" : "FAIL"));
            ok &= defaultOk;

            // 折叠态 = 「参数与换算」页未选中。审计先切过去读，读完切回实时页。
            SwitchMainTab(tabs, 1);
            string[] paramsControls =
            {
                "lblTheta", "lblOmega", "lblNearUpright", "lblPendulumCount", "lblPendulumCountCh2",
                "lblPendulumFreqCh1", "numPidKp", "numPendulumCpr", "numArmCountsPerRev",
                "numLimitMinCounts", "btnSetArmZero", "btnPidTuning"
            };
            int readable = 0;
            for (int i = 0; i < paramsControls.Length; i++)
            {
                System.Windows.Forms.Control control = FindByAccessibleName(this, paramsControls[i]);
                if (control != null && control.Width > 0 && control.Height > 0)
                    readable++;
            }
            bool paramsOk = readable == paramsControls.Length;
            report.AppendLine("    「" + tabs.TabPages[1].Text + "」页控件可读 " + readable + " / " +
                paramsControls.Length + "（含角度读数 / PID / 换算 / 限位，折叠态切过去即可读）：" +
                (paramsOk ? "OK" : "FAIL"));
            ok &= paramsOk;

            SwitchMainTab(tabs, 0);
            string[] realtimeControls =
            {
                "lblPdoTargetPosition", "lblPdoActualPosition", "lblFollowError", "lblStepVelocity",
                "lblStepTorque", "lblPdoStatusWord", "lblPdoErrorCode", "lblStepEnable", "lblPdoMode",
                "lblStepFeedback", "lblStepSlave"
            };
            report.AppendLine("    「" + tabs.TabPages[0].Text + "」页步进实时读数清单（控件名「文案」= 当前文本）");
            int liveOk = 0;
            for (int i = 0; i < realtimeControls.Length; i++)
            {
                System.Windows.Forms.Control control = FindByAccessibleName(this, realtimeControls[i]);
                bool present = control != null && control.Width > 0 && control.Height > 0;
                if (present) liveOk++;
                report.AppendLine("      " + ControlDump(realtimeControls[i], control) +
                    (present ? "" : "（缺失 / 零尺寸）"));
            }
            bool liveOkAll = liveOk == realtimeControls.Length;
            report.AppendLine("    步进实时读数可读 " + liveOk + " / " + realtimeControls.Length + "：" +
                (liveOkAll ? "OK" : "FAIL"));
            ok &= liveOkAll;

            // 读数绑定自检：注入一帧 live 遥测跑一次生产刷新，确认读数真的从遥测字段取值，
            // 而不是「控件在、值永远 —」。检查完立即恢复未连接，后续自检各自准备状态。
            string actualPos = "—";
            string targetPos = "—";
            string modeText = "—";
            string slaveText = "—";
            string feedbackText = "—";
            string torqueText = "—";
            try
            {
                _engine.InjectUiAuditState(EngineState.Enabled, 12345, true, false);
                Application.DoEvents();
                PendulumTelemetry injected;
                bool injectedLive = TryReadTelemetry(out injected);
                RefreshCards(_engine.State, injectedLive, injected);
                actualPos = _pdoActualPosLabel.Text;
                targetPos = _pdoTargetPosLabel.Text;
                modeText = _pdoModeLabel.Text;
                slaveText = _stepSlaveLabel.Text;
                feedbackText = _stepFeedbackLabel.Text;
                torqueText = _stepTorqueLabel.Text;
            }
            catch (Exception ex)
            {
                report.AppendLine("    读数绑定注入异常：" + ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                _engine.InjectUiAuditState(EngineState.Disconnected, 0, false, false);
                RefreshCards(EngineState.Disconnected, false, default(PendulumTelemetry));
            }

            bool bindingOk = ContainsNumber(actualPos, 12345) && ContainsNumber(targetPos, 12345) &&
                             modeText.IndexOf("CSP", StringComparison.Ordinal) >= 0 &&
                             string.Equals(slaveText, "OP", StringComparison.Ordinal) &&
                             string.Equals(feedbackText, "实测", StringComparison.Ordinal) &&
                             string.Equals(torqueText, "未映射", StringComparison.Ordinal);
            report.AppendLine("    读数绑定（注入 live 快照 12345 counts 后）：实际位置=" + actualPos +
                " · 目标位置=" + targetPos + " · 模式=" + modeText + " · 从站=" + slaveText +
                " · 反馈=" + feedbackText + " · 力矩=" + torqueText + "：" + (bindingOk ? "OK" : "FAIL"));
            ok &= bindingOk;
            return ok;
        }

        /// <summary>文本里是否含指定整数（忽略千分位 / 小数点分隔符，避免受区域设置影响）。</summary>
        private static bool ContainsNumber(string text, int value)
        {
            if (string.IsNullOrEmpty(text))
                return false;
            string digits = text.Replace(",", "").Replace(".", "").Replace(" ", "");
            return digits.IndexOf(value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) >= 0;
        }

        /// <summary>审计用页签切换：切页后强制布局一次，保证折叠页里的控件已拿到真实尺寸。</summary>
        private static void SwitchMainTab(TabControl tabs, int index)
        {
            tabs.SelectedIndex = index;
            tabs.PerformLayout();
            if (index >= 0 && index < tabs.TabPages.Count)
                tabs.TabPages[index].PerformLayout();
            Application.DoEvents();
        }

        /// <summary>读数格打印：「控件名「文案」= 当前文本」；文案取自同格左侧的说明标签。</summary>
        private static string ControlDump(string accessibleName, System.Windows.Forms.Control control)
        {
            if (control == null)
                return accessibleName + " 缺失";
            string caption = "";
            if (control.Parent != null && control.Parent.Controls.Count >= 2)
            {
                Label first = control.Parent.Controls[0] as Label;
                if (first != null && !ReferenceEquals(first, control))
                    caption = first.Text;
            }
            string text = control.Text;
            return accessibleName + "「" + caption + "」= " + (string.IsNullOrEmpty(text) ? "（空）" : text);
        }

        /// <summary>
        /// 界面契约自检（收紧）：按钮清单 / 所属卡片 / 单杆措辞。
        /// 判据：
        /// ① 必需按钮各出现且仅出现一次；已删按钮（平衡 / 系统辨识 / 测量流程 / 整圈捕获）不存在；
        /// ② 起摆卡 = 起摆 + 急停，参数卡 = 保存 / 载入 / 恢复默认，PID 卡有「PID 调参…」，设备卡 = 四项标定；
        /// ③ 按钮与标签文本不得出现「摆臂」「摆杆」「整圈捕获」「系统辨识」「测量流程」及操作顺序类备注。
        /// 比旧版「整圈捕获文案」判据更严：旧判据只查一段已删除功能的文案，本判据查整套交付界面。
        /// </summary>
        public string RunContractAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== Furuta 界面契约自检 ===");
            int failures = 0;

            string[] required = ButtonNames;
            string[] removed = { "btnBalance", "btnIdentify", "btnMeasure", "btnReleaseCapture" };
            report.AppendLine("[1] 按钮清单（必需 18 个各一次；已删 4 个 0 次）");
            for (int i = 0; i < required.Length; i++)
            {
                int count = CountByAccessibleName(this, required[i]);
                bool ok = count == 1;
                if (!ok) failures++;
                report.AppendLine("    " + required[i] + " × " + count + "：" + (ok ? "OK" : "FAIL"));
            }
            for (int i = 0; i < removed.Length; i++)
            {
                int count = CountByAccessibleName(this, removed[i]);
                bool ok = count == 0;
                if (!ok) failures++;
                report.AppendLine("    " + removed[i] + " × " + count + "（必须 0）：" + (ok ? "OK" : "FAIL"));
            }

            report.AppendLine("[2] 按钮所属卡片");
            bool placementOk =
                CheckButtonCard("btnSwingUp", "operationRun") &&
                CheckButtonCard("btnEStop", "operationConnect") &&
                CheckButtonCard("btnSaveParams", "operationParams") &&
                CheckButtonCard("btnLoadParams", "operationParams") &&
                CheckButtonCard("btnRestoreDefaults", "operationParams") &&
                CheckButtonCard("btnPidTuning", "cardPid") &&
                CheckButtonCard("btnSetArmZero", "cardDevice") &&
                CheckButtonCard("btnSetLeftLimit", "cardDevice") &&
                CheckButtonCard("btnSetRightLimit", "cardDevice") &&
                CheckButtonCard("btnArmCalibrate", "cardDevice");
            if (!placementOk) failures++;
            report.AppendLine("    起摆 / 参数 / PID / 设备卡内按钮位置：" + (placementOk ? "OK" : "FAIL"));

            bool countsOk =
                CountButtonsInCard("operationConnect") == 6 &&
                CountButtonsInCard("operationRun") == 1 &&
                CountButtonsInCard("operationParams") == 3 &&
                CountButtonsInCard("cardPid") == 1 &&
                CountButtonsInCard("cardDevice") == 4;
            if (!countsOk) failures++;
            report.AppendLine("    连接卡 6（含急停）/ 起摆卡 1 / 参数卡 3 / PID 卡 1 / 设备卡 4：" + (countsOk ? "OK" : "FAIL"));

            // 急停必须永远置顶：它得是左栏里 y 坐标最小的那张卡，且高于「停止」按钮。
            System.Windows.Forms.Control estop = FindByAccessibleName(this, "btnEStop");
            System.Windows.Forms.Control stopBtn = FindByAccessibleName(this, "btnStop");
            bool estopOnTop = estop != null && stopBtn != null &&
                              estop.PointToScreen(Point.Empty).Y < stopBtn.PointToScreen(Point.Empty).Y;
            if (!estopOnTop) failures++;
            report.AppendLine("    急停位于停止之上：" + (estopOnTop ? "OK" : "FAIL"));

            report.AppendLine("[3] 可见文本措辞（单杆 + 无操作顺序备注）");
            string[] banned =
            {
                "摆臂", "摆杆", "整圈捕获", "系统辨识", "测量流程",
                "先连接再使能", "按住才动", "松开即停", "急停随时可点",
                "未连接：按钮需要实时", "改零点 / 标定需先停止", "确认无误点",
                "手动把摆臂转满一圈", "点「系统辨识」", "点「整圈捕获」"
            };
            List<Button> buttons = new List<Button>();
            CollectButtons(this, buttons);
            List<Label> labels = new List<Label>();
            CollectLabels(this, labels);
            int hits = 0;
            for (int i = 0; i < buttons.Count; i++)
                hits += ScanBanned(buttons[i].Text, banned, "按钮 " + buttons[i].AccessibleName, report);
            for (int i = 0; i < labels.Count; i++)
                hits += ScanBanned(labels[i].Text, banned, "标签 " + labels[i].AccessibleName, report);
            if (hits > 0) failures++;
            report.AppendLine("    命中 " + hits + " 条：" + (hits == 0 ? "OK" : "FAIL"));

            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        /// <summary>18 按钮 × 七态矩阵；期望表独立写在审计侧，避免拿生产判据自己证明自己。</summary>
        public string RunButtonMatrixAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== Furuta 按钮状态矩阵自检 ===");
            EngineState[] states =
            {
                EngineState.Disconnected, EngineState.Connected, EngineState.Enabled,
                EngineState.Swinging, EngineState.Balancing, EngineState.Stopped, EngineState.Fault
            };
            int failures = 0;
            report.AppendLine("状态顺序：未连接 / 已连接 / 已使能 / 起摆 / 平衡 / 已停 / 故障（1=可用，0=禁用）");
            for (int b = 0; b < ButtonNames.Length; b++)
            {
                string name = ButtonNames[b];
                string actual = "";
                string expected = "";
                for (int i = 0; i < states.Length; i++)
                {
                    UiButtonStateSnapshot s = new UiButtonStateSnapshot();
                    s.State = states[i];
                    s.LiveArm = true;
                    s.EStopLatch = states[i] == EngineState.Fault;
                    s.CalibrationStage = ARM_CAL_IDLE;
                    bool a = IsButtonEnabledForAudit(name, s);
                    bool e = ExpectedButtonEnabled(name, states[i]);
                    actual += a ? "1" : "0";
                    expected += e ? "1" : "0";
                    if (a != e) failures++;
                }
                bool ok = actual == expected;
                report.AppendLine("    " + name + " 实际 " + actual + " 期望 " + expected + "：" +
                    (ok ? "OK" : "FAIL"));
            }

            // 实时计数是采集的数据前提，不是使能前提；未连接仍允许离线手输（输入框单独判）。
            UiButtonStateSnapshot noLive = new UiButtonStateSnapshot();
            noLive.State = EngineState.Connected;
            noLive.LiveArm = false;
            noLive.CalibrationStage = ARM_CAL_IDLE;
            string[] captureButtons = { "btnSetArmZero", "btnSetLeftLimit", "btnSetRightLimit", "btnArmCalibrate" };
            for (int i = 0; i < captureButtons.Length; i++)
            {
                bool enabled = IsButtonEnabledForAudit(captureButtons[i], noLive);
                if (enabled) failures++;
                report.AppendLine("    无新鲜计数 " + captureButtons[i] + "=" + enabled + "（期望 False）");
            }
            noLive.CalibrationStage = ARM_CAL_ARMED;
            bool continueCalibration = IsButtonEnabledForAudit("btnArmCalibrate", noLive);
            if (!continueCalibration) failures++;
            report.AppendLine("    标定已置位后允许结束（即使瞬时无新帧）：" + continueCalibration);

            UiButtonStateSnapshot busyFault = new UiButtonStateSnapshot();
            busyFault.State = EngineState.Fault;
            busyFault.LiveArm = true;
            busyFault.Busy = true;
            busyFault.EStopLatch = true;
            bool stopSafety = IsButtonEnabledForAudit("btnStop", busyFault);
            bool estopSafety = IsButtonEnabledForAudit("btnEStop", busyFault);
            if (!stopSafety || !estopSafety) failures++;
            report.AppendLine("    故障 + 操作忙：停止=" + stopSafety + " 急停=" + estopSafety + "（两者必须 True）");

            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        private static bool ExpectedButtonEnabled(string name, EngineState state)
        {
            bool connected = state != EngineState.Disconnected;
            bool idle = state == EngineState.Disconnected || state == EngineState.Connected ||
                        state == EngineState.Stopped;
            bool calibrationIdle = state == EngineState.Connected || state == EngineState.Stopped;
            switch (name)
            {
                case "btnConnect": return state == EngineState.Disconnected;
                case "btnDisconnect": return connected;
                case "btnEnable": return idle;
                case "btnStop": return connected;
                case "btnReset": return state == EngineState.Fault;
                case "btnJogLeft":
                case "btnJogRight": return state == EngineState.Enabled;
                case "btnZeroPendulum": return calibrationIdle;
                case "btnSwingUp": return state == EngineState.Enabled || state == EngineState.Stopped;
                case "btnEStop":
                case "btnSaveParams":
                case "btnPidTuning": return true;
                case "btnLoadParams":
                case "btnRestoreDefaults": return idle;
                case "btnSetArmZero":
                case "btnArmCalibrate": return calibrationIdle;
                case "btnSetLeftLimit":
                case "btnSetRightLimit": return connected;
                default: return false;
            }
        }

        private bool CheckButtonCard(string buttonName, string cardName)
        {
            System.Windows.Forms.Control button = FindByAccessibleName(this, buttonName);
            if (button == null)
                return false;
            CardPanel card = FindCardAncestor(button);
            return card != null && string.Equals(card.AccessibleName, cardName, StringComparison.Ordinal);
        }

        private int CountButtonsInCard(string cardName)
        {
            System.Windows.Forms.Control card = FindByAccessibleName(this, cardName);
            if (card == null)
                return -1;
            return CountButtonsOnly(card);
        }

        private static int CountButtonsOnly(System.Windows.Forms.Control root)
        {
            int count = 0;
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                Button button = child as Button;
                if (button != null)
                    count++;
                count += CountButtonsOnly(child);
            }
            return count;
        }

        private static int CountByAccessibleName(System.Windows.Forms.Control root, string name)
        {
            int count = 0;
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (string.Equals(child.AccessibleName, name, StringComparison.Ordinal))
                    count++;
                count += CountByAccessibleName(child, name);
            }
            return count;
        }

        private static int ScanBanned(string text, string[] banned, string owner, StringBuilder report)
        {
            if (string.IsNullOrEmpty(text))
                return 0;
            int hits = 0;
            for (int i = 0; i < banned.Length; i++)
            {
                if (text.IndexOf(banned[i], StringComparison.Ordinal) >= 0)
                {
                    hits++;
                    report.AppendLine("    命中「" + banned[i] + "」：" + owner + " —— " +
                        text.Replace("\r\n", " / "));
                }
            }
            return hits;
        }

        private static void CollectLabels(System.Windows.Forms.Control root, List<Label> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                Label label = child as Label;
                if (label != null)
                    sink.Add(label);
                CollectLabels(child, sink);
            }
        }

        /// <summary>
        /// 18 按钮动作审计：真实 PerformClick / MouseDown → 生产 Click → 真实引擎或参数文件。
        /// 无 DENI / 无控制线程，因此不会产生 PDO 或电机运动；运动按钮只验证其真实入口与安全拒绝。
        /// </summary>
        public string RunButtonActionAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== Furuta 按钮动作自检（无总线，不输出运动）===");
            int failures = 0;
            bool uiWasRunning = _uiTimer != null && _uiTimer.Enabled;
            bool dialWasRunning = _dialTimer != null && _dialTimer.Enabled;
            TabControl mainTabs = FindByAccessibleName(this, "mainTabs") as TabControl;
            int previousTab = mainTabs == null ? -1 : mainTabs.SelectedIndex;
            if (_uiTimer != null) _uiTimer.Stop();
            if (_dialTimer != null) _dialTimer.Stop();
            try
            {
                // 「参数与换算」页默认收起。PerformClick 只对「可选中」控件生效（祖先必须可见），
                // 所以点 PID 调参 / 设零点 / 左右限位 / 一圈标定之前先把该页展开，结束后切回原页签。
                if (mainTabs != null) SwitchMainTab(mainTabs, 1);
                PrepareButtonAction(EngineState.Disconnected, 0, true, false);
                AuditCheck(ClickButton("btnConnect") && WaitButtonAudit(delegate
                {
                    FlushLogs();
                    return Volatile.Read(ref _opBusy) == 0 &&
                        _logBox.Text.IndexOf("DeniPath 为空", StringComparison.Ordinal) >= 0;
                }, 3000), "btnConnect", "真实 Connect 入口在缺 DENI 时如实失败", report, ref failures);

                PrepareButtonAction(EngineState.Connected, 0, true, false);
                AuditCheck(ClickButton("btnDisconnect") && WaitButtonAudit(delegate { return _engine.State == EngineState.Disconnected; }, 3000),
                    "btnDisconnect", "真实 Disconnect 回到未连接", report, ref failures);

                PrepareButtonAction(EngineState.Disconnected, 0, true, false);
                AuditCheck(ClickButton("btnEnable") && WaitButtonAudit(delegate
                {
                    FlushLogs();
                    return Volatile.Read(ref _opBusy) == 0 &&
                        _logBox.Text.IndexOf("DeniPath 为空", StringComparison.Ordinal) >= 0;
                }, 3000), "btnEnable", "未连接使能先走真实 Connect，缺 DENI 不假装成功", report, ref failures);

                PrepareButtonAction(EngineState.Stopped, 0, true, false);
                AuditCheck(ClickButton("btnStop") && WaitButtonAudit(delegate { return _engine.PendingCommandForAudit == 5; }, 2000),
                    "btnStop", "故障矩阵保留停止；真实 Click 下发 CmdStop", report, ref failures);

                PrepareButtonAction(EngineState.Fault, 0, true, true);
                AuditCheck(ClickButton("btnReset") && WaitButtonAudit(delegate { return _engine.PendingCommandForAudit == 5; }, 2000),
                    "btnReset", "复位复用真实 Stop 安全路径", report, ref failures);

                PrepareButtonAction(EngineState.Enabled, 0, true, false);
                RaiseJog(_jogLeftButton, true);
                bool leftHeld = _engine.IsJogActive && _jogHeldDirection == -1;
                RaiseJog(_jogLeftButton, false);
                AuditCheck(leftHeld && !_engine.IsJogActive && _jogHeldDirection == 0,
                    "btnJogLeft", "MouseDown 开始、MouseUp 停止", report, ref failures);

                PrepareButtonAction(EngineState.Enabled, 0, true, false);
                RaiseJog(_jogRightButton, true);
                bool rightHeld = _engine.IsJogActive && _jogHeldDirection == 1;
                RaiseJog(_jogRightButton, false);
                AuditCheck(rightHeld && !_engine.IsJogActive && _jogHeldDirection == 0,
                    "btnJogRight", "MouseDown 开始、MouseUp 停止", report, ref failures);

                PrepareButtonAction(EngineState.Stopped, 0, true, false);
                AuditCheck(ClickButton("btnZeroPendulum") && WaitButtonAudit(delegate { return _engine.PendingCommandForAudit == 9; }, 2000),
                    "btnZeroPendulum", "停止后真实下发 CmdZeroPendulum", report, ref failures);

                PrepareButtonAction(EngineState.Stopped, 0, true, false);
                AuditCheck(ClickButton("btnSwingUp") && WaitButtonAudit(delegate
                {
                    FlushLogs();
                    return _logBox.Text.IndexOf("动作=SwingUp(起摆)", StringComparison.Ordinal) >= 0 &&
                        _logBox.Text.IndexOf("总线不在 OP", StringComparison.Ordinal) >= 0;
                }, 2000), "btnSwingUp", "真实起摆门在无 OP 时拒绝且不输出运动", report, ref failures);

                PrepareButtonAction(EngineState.Enabled, 0, true, false);
                AuditCheck(ClickButton("btnEStop") && WaitButtonAudit(delegate
                {
                    return _engine.IsEStopLatched && _engine.PendingCommandForAudit == 6;
                }, 2000), "btnEStop", "真实急停锁存 + CmdEStop", report, ref failures);

                PrepareButtonAction(EngineState.Disconnected, 0, true, false);
                AuditCheck(ClickButton("btnSaveParams") && WaitButtonAudit(delegate
                {
                    return File.Exists(ParamStore.DefaultPath) && _paramSavedLabel.Text.IndexOf("参数已保存", StringComparison.Ordinal) >= 0;
                }, 2000), "btnSaveParams", "真实参数文件落盘", report, ref failures);

                PrepareButtonAction(EngineState.Disconnected, 0, true, false);
                AuditCheck(ClickButton("btnLoadParams") && WaitButtonAudit(delegate
                {
                    FlushLogs();
                    return _logBox.Text.IndexOf("参数已载入并应用", StringComparison.Ordinal) >= 0;
                }, 3000), "btnLoadParams", "真实参数文件读回并应用", report, ref failures);

                PrepareButtonAction(EngineState.Disconnected, 0, true, false);
                PidGains changedPid = _pidShadow;
                changedPid.Ka = DefaultGains.Ka + 123.0;
                _pidShadow = changedPid;
                AuditCheck(ClickButton("btnRestoreDefaults") && WaitButtonAudit(delegate
                {
                    return Math.Abs(_pidShadow.Ka - DefaultGains.Ka) < 1e-9 && Volatile.Read(ref _opBusy) == 0;
                }, 3000), "btnRestoreDefaults", "真实恢复默认 PID", report, ref failures);

                PrepareButtonAction(EngineState.Disconnected, 0, true, false);
                bool dialogSeen = false;
                System.Windows.Forms.Timer closeDialog = new System.Windows.Forms.Timer();
                closeDialog.Interval = 100;
                closeDialog.Tick += delegate
                {
                    foreach (Form open in Application.OpenForms)
                    {
                        PidTuningDialog dialog = open as PidTuningDialog;
                        if (dialog == null) continue;
                        dialogSeen = true;
                        dialog.Close();
                    }
                };
                closeDialog.Start();
                bool pidClicked = ClickButton("btnPidTuning");
                closeDialog.Stop();
                closeDialog.Dispose();
                AuditCheck(pidClicked && dialogSeen, "btnPidTuning", "真实打开内环调参对话框", report, ref failures);

                PrepareButtonAction(EngineState.Connected, 1234, true, false);
                _engine.SetArmZeroCount(0);
                AuditCheck(ClickButton("btnSetArmZero") && _engine.ArmZeroCount == 1234 && AuditPersistedZero(1234),
                    "btnSetArmZero", "当前 raw 立即设零点并持久化", report, ref failures);

                PrepareButtonAction(EngineState.Connected, -1000, true, false);
                _engine.SetArmZeroCount(0);
                double expectedMin = CountsToPhiRad(-1000);
                AuditCheck(ClickButton("btnSetLeftLimit") && Math.Abs(_limitsShadow.PhiMinRad - expectedMin) < 1e-9 &&
                    AuditPersistedLimits(true, expectedMin), "btnSetLeftLimit", "当前 raw 写左限位并持久化", report, ref failures);

                PrepareButtonAction(EngineState.Connected, 1000, true, false);
                _engine.SetArmZeroCount(0);
                double expectedMax = CountsToPhiRad(1000);
                AuditCheck(ClickButton("btnSetRightLimit") && Math.Abs(_limitsShadow.PhiMaxRad - expectedMax) < 1e-9 &&
                    AuditPersistedLimits(false, expectedMax), "btnSetRightLimit", "当前 raw 写右限位并持久化", report, ref failures);

                PrepareButtonAction(EngineState.Connected, 1000, true, false);
                bool calStarted = ClickButton("btnArmCalibrate") && _armCalibrationStage == ARM_CAL_ARMED;
                _engine.InjectUiAuditState(EngineState.Connected, 11000, true, false);
                RefreshButtons();
                bool calMeasured = ClickButton("btnArmCalibrate") && _armCalibrationStage == ARM_CAL_PENDING &&
                                   _armCalibrationMeasuredCounts == 10000;
                bool calCommitted = ClickButton("btnArmCalibrate") && _armCalibrationStage == ARM_CAL_IDLE &&
                                    _engine.ArmCountsPerRev == 10000 && AuditPersistedArmCpr(10000);
                AuditCheck(calStarted && calMeasured && calCommitted, "btnArmCalibrate",
                    "开始→结束计算→确认写入→持久化", report, ref failures);
            }
            catch (Exception ex)
            {
                failures++;
                report.AppendLine("    动作审计异常：" + ex.GetType().Name + " " + ex.Message);
                report.AppendLine(ex.StackTrace);
            }
            finally
            {
                if (_uiTimer != null && uiWasRunning) _uiTimer.Start();
                if (_dialTimer != null && dialWasRunning) _dialTimer.Start();
                if (mainTabs != null && previousTab >= 0) SwitchMainTab(mainTabs, previousTab);
            }
            report.AppendLine(failures == 0 ? "RESULT: PASS" : "RESULT: FAIL（" + failures + " 项）");
            return report.ToString();
        }

        private void PrepareButtonAction(EngineState state, int raw, bool live, bool estop)
        {
            WaitButtonAudit(delegate { return Volatile.Read(ref _opBusy) == 0; }, 3000);
            Interlocked.Exchange(ref _opBusy, 0);
            _opLabel = null;
            _jogHeldDirection = 0;
            _armCalibrationStage = ARM_CAL_IDLE;
            _armCalibrationMeasuredCounts = 0;
            _lastEStopLatch = estop;
            _engine.InjectUiAuditState(state, raw, live, estop);
            RefreshButtons();
            Application.DoEvents();
        }

        private bool ClickButton(string name)
        {
            Button button = FindByAccessibleName(this, name) as Button;
            if (button == null || !button.Enabled) return false;
            button.PerformClick();
            Application.DoEvents();
            return true;
        }

        private static bool WaitButtonAudit(Func<bool> predicate, int timeoutMs)
        {
            long until = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < until)
            {
                if (predicate()) return true;
                Application.DoEvents();
                Thread.Sleep(10);
            }
            return predicate();
        }

        private static void RaiseJog(Button button, bool down)
        {
            MouseEventArgs args = new MouseEventArgs(MouseButtons.Left, 1, 5, 5, 0);
            MethodInfo method = typeof(Button).GetMethod(down ? "OnMouseDown" : "OnMouseUp",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException("Button", down ? "OnMouseDown" : "OnMouseUp");
            method.Invoke(button, new object[] { args });
        }

        private static void AuditCheck(bool ok, string name, string action, StringBuilder report, ref int failures)
        {
            if (!ok) failures++;
            report.AppendLine("    " + name + " " + action + "：" + (ok ? "OK" : "FAIL"));
        }

        private bool AuditPersistedZero(int expected)
        {
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            PersistedExtras extras;
            string deni, note, error;
            return ParamStore.TryLoad(ParamStore.DefaultPath, null, out pid, out swing, out limits,
                out extras, out deni, out note, out error) && extras != null && extras.Calibration != null &&
                extras.Calibration.HasArmZeroCount && extras.Calibration.ArmZeroCount == expected;
        }

        private bool AuditPersistedLimits(bool minimum, double expected)
        {
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            PersistedExtras extras;
            string deni, note, error;
            if (!ParamStore.TryLoad(ParamStore.DefaultPath, null, out pid, out swing, out limits,
                    out extras, out deni, out note, out error)) return false;
            double actual = minimum ? limits.PhiMinRad : limits.PhiMaxRad;
            return Math.Abs(actual - expected) < 1e-9;
        }

        private bool AuditPersistedArmCpr(int expected)
        {
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            PersistedExtras extras;
            string deni, note, error;
            return ParamStore.TryLoad(ParamStore.DefaultPath, null, out pid, out swing, out limits,
                out extras, out deni, out note, out error) && extras != null && extras.Calibration != null &&
                extras.Calibration.ArmCountsPerRev == expected;
        }

        /// <summary>
        /// 参数自测审计（替代已删除的测量向导自检）：用合成自由摆动样本跑引擎同一套辨识算法，
        /// 校验 f_n ≈ 1.0 Hz；再把结果按 ParamStore 写进临时文件并读回逐字段比对；
        /// 最后按起摆结束时自动应用的生产路径验证泵参数换算与校验。不依赖任何向导窗口。
        /// </summary>
        public string RunParameterAudit()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("=== Furuta 参数自测审计 ===");
            int failures = 0;

            // [1] 合成自由摆动样本 → SystemIdentifier（与 PendulumEngine 同源）
            report.AppendLine("[1] 合成自由摆动样本 → f_n / ζ（1 kHz，30 s，f_n=1.0 Hz，ζ=0.05）");
            const int count = 30000;
            long[] ticks = new long[count];
            double[] theta = new double[count];
            double[] omega = new double[count];
            double fn = 1.0;
            double zeta = 0.05;
            double amplitude = 0.6;
            double wn = 2.0 * Math.PI * fn;
            double wd = wn * Math.Sqrt(1.0 - zeta * zeta);
            long step = Math.Max(1L, Stopwatch.Frequency / 1000L);
            for (int i = 0; i < count; i++)
            {
                double t = i / 1000.0;
                double decay = amplitude * Math.Exp(-zeta * wn * t);
                ticks[i] = i * step;
                theta[i] = decay * Math.Sin(wd * t);
                omega[i] = decay * (wd * Math.Cos(wd * t) - zeta * wn * Math.Sin(wd * t));
            }
            SystemIdentifier identifier = new SystemIdentifier();
            for (int i = 0; i < count; i++)
                identifier.AddSample(ticks[i], theta[i], omega[i], true);
            IdentificationResult result = identifier.Identify(_limitsShadow, _swingShadow);
            bool sufficient = result.Sufficient;
            double errPercent = sufficient ? Math.Abs(result.NaturalFreqHz - fn) / fn * 100.0 : 999.0;
            bool fnOk = sufficient && errPercent <= 10.0;
            if (!fnOk) failures++;
            report.AppendLine("    " + (result.Line ?? "(no line)"));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "    f_n 误差 {0:F2}%（判据 ≤10%）：{1}", errPercent, fnOk ? "OK" : "FAIL"));

            string tempPath = Path.Combine(Path.GetTempPath(),
                "furuta_param_audit_" + Guid.NewGuid().ToString("N") + ".json");
            string error = null;
            try
            {
                // [2] ParamStore 保存 / 读回逐字段
                report.AppendLine("[2] ParamStore 保存 / 读回逐字段");
                PersistedExtras extras = BuildPersistedExtras();
                extras.Identify = IdentifyParameters.From(result);
                bool saved = ParamStore.Save(tempPath, _pidShadow, _swingShadow, _limitsShadow,
                    _engine.DeniPath, extras, out error);
                bool contentOk = false;
                if (saved && File.Exists(tempPath))
                {
                    string content = File.ReadAllText(tempPath);
                    contentOk = content.IndexOf("\"identify\"", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                content.IndexOf("\"calibration\"", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                content.IndexOf("\"soft_limits\"", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                content.IndexOf("\"arm_gear_ratio\"", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                if (!saved || !contentOk) failures++;
                report.AppendLine("    ParamStore.Save " + (saved ? "OK" : "FAIL：" + error));
                report.AppendLine("    JSON 含 identify/calibration/soft_limits/arm_gear_ratio：" + (contentOk ? "OK" : "FAIL"));

                PidGains loadedPid = PidGains.CreateDefault();
                SwingUpParams loadedSwing = SwingUpParams.CreateDefault();
                SafetyLimits loadedLimits = SafetyLimits.CreateDefault();
                PersistedExtras loadedExtras = null;
                string loadedDeni = null;
                string loadedNote = null;
                string loadError = null;
                bool loaded = saved && ParamStore.TryLoad(tempPath, null, out loadedPid, out loadedSwing,
                    out loadedLimits, out loadedExtras, out loadedDeni, out loadedNote, out loadError);
                bool roundTripOk = false;
                string roundTripDetail = null;
                if (!loaded)
                {
                    roundTripDetail = "读回失败：" + (saved ? loadError : "保存未成功");
                }
                else
                {
                    PumpParameters pumpNow = PumpParameters.From(_swingShadow);
                    PumpParameters pumpBack = PumpParameters.From(loadedSwing);
                    double pendulumCpr = extras.Calibration == null ? 0 : extras.Calibration.PendulumCpr;
                    double pendulumCprBack = loadedExtras.Calibration == null ? 0 : loadedExtras.Calibration.PendulumCpr;
                    int armCpr = extras.Calibration == null ? 0 : extras.Calibration.ArmCountsPerRev;
                    int armCprBack = loadedExtras.Calibration == null ? 0 : loadedExtras.Calibration.ArmCountsPerRev;
                    double gear = extras.Calibration == null ? 0 : extras.Calibration.ArmGearRatio;
                    double gearBack = loadedExtras.Calibration == null ? 0 : loadedExtras.Calibration.ArmGearRatio;
                    int captures = extras.Captures == null ? 0 : extras.Captures.Count;
                    int capturesBack = loadedExtras.Captures == null ? 0 : loadedExtras.Captures.Count;
                    bool pidOk = Math.Abs(loadedPid.Ka - _pidShadow.Ka) < 1e-9 &&
                                 Math.Abs(loadedPid.Kad - _pidShadow.Kad) < 1e-9 &&
                                 Math.Abs(loadedPid.Kai - _pidShadow.Kai) < 1e-9 &&
                                 Math.Abs(loadedPid.KPhi - _pidShadow.KPhi) < 1e-9 &&
                                 Math.Abs(loadedPid.KPhiDot - _pidShadow.KPhiDot) < 1e-9 &&
                                 Math.Abs(loadedPid.AccMax - _pidShadow.AccMax) < 1e-9 &&
                                 Math.Abs(loadedPid.ArmRateMax - _pidShadow.ArmRateMax) < 1e-9 &&
                                 Math.Abs(loadedPid.Sign - _pidShadow.Sign) < 1e-9;
                    bool pumpOk = Math.Abs(pumpBack.Ke - pumpNow.Ke) < 1e-9 &&
                                  Math.Abs(pumpBack.PumpAmpDeg - pumpNow.PumpAmpDeg) < 1e-6 &&
                                  Math.Abs(pumpBack.PumpHz - pumpNow.PumpHz) < 1e-9 &&
                                  Math.Abs(pumpBack.PhaseOffsetDeg - pumpNow.PhaseOffsetDeg) < 1e-6;
                    bool limitsOk = Math.Abs(loadedLimits.PhiMinRad - _limitsShadow.PhiMinRad) < 1e-9 &&
                                    Math.Abs(loadedLimits.PhiMaxRad - _limitsShadow.PhiMaxRad) < 1e-9;
                    bool calibrationOk = Math.Abs(pendulumCprBack - pendulumCpr) < 1e-9 &&
                                         armCprBack == armCpr && Math.Abs(gearBack - gear) < 1e-9;
                    bool capturesOk = capturesBack == captures;
                    bool identifyOk = loadedExtras != null && loadedExtras.Identify != null &&
                                      loadedExtras.Identify.HasResult &&
                                      Math.Abs(loadedExtras.Identify.NaturalFreqHz - result.NaturalFreqHz) < 1e-6;
                    roundTripOk = pidOk && pumpOk && limitsOk && calibrationOk && capturesOk && identifyOk;
                    roundTripDetail = string.Format(CultureInfo.InvariantCulture,
                        "pid={0} pump={1} limits={2} calibration(pendulumCpr={3},armCpr={4},gear={5:0.###})={6} captures({7})={8} identify={9}",
                        pidOk, pumpOk, limitsOk, pendulumCprBack, armCprBack, gearBack, calibrationOk,
                        capturesBack, capturesOk, identifyOk);
                }
                if (!roundTripOk) failures++;
                report.AppendLine("[2b] 读回逐字段：" + (roundTripOk ? "OK" : "FAIL"));
                report.AppendLine("    " + roundTripDetail);

                // [3] 起摆结束时自动应用的生产换算路径（PumpParameters.ApplyTo + SwingUpParams.IsValid）
                report.AppendLine("[3] 泵参数换算 / 校验（起摆结束后的自动应用路径）");
                PumpParameters pump = PumpParameters.From(_swingShadow);
                if (IsFinitePositive(result.PumpHz))
                    pump.PumpHz = result.PumpHz;
                if (!double.IsNaN(result.PumpAmpDeg) && !double.IsInfinity(result.PumpAmpDeg) &&
                    result.PumpAmpDeg >= 0)
                {
                    pump.PumpAmpDeg = Math.Min(result.PumpAmpDeg, 180.0);
                }
                if (IsFinitePositive(result.Ke))
                    pump.Ke = result.Ke;
                string reason;
                bool pumpValid = pump.IsValid(out reason);
                SwingUpParams candidate = _swingShadow;
                pump.ApplyTo(ref candidate);
                bool swingValid = pumpValid && candidate.IsValid(out reason);
                PumpParameters pumpBack2 = PumpParameters.From(candidate);
                bool valuesOk = pumpValid && swingValid &&
                                Math.Abs(pumpBack2.PumpHz - pump.PumpHz) < 1e-9 &&
                                Math.Abs(pumpBack2.PumpAmpDeg - pump.PumpAmpDeg) < 1e-6 &&
                                Math.Abs(pumpBack2.Ke - pump.Ke) < 1e-9;
                if (!valuesOk) failures++;
                report.AppendLine("    泵参数合法 " + pumpValid + "；换算后控制层参数合法 " + swingValid +
                    "；往返一致 " + valuesOk + "：" + (valuesOk ? "OK" : "FAIL"));
                report.AppendLine("    " + (pumpValid
                    ? "泵频=" + pump.PumpHz.ToString("F3", CultureInfo.InvariantCulture) + " Hz，泵幅=" +
                      pump.PumpAmpDeg.ToString("F2", CultureInfo.InvariantCulture) + "°，k_e=" + UiStyles.Gain(pump.Ke)
                    : reason));
            }
            catch (Exception ex)
            {
                failures++;
                report.AppendLine("    自检异常：" + ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("参数自测审计临时文件删除失败：" + ex.GetType().Name + " " + ex.Message);
                }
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
                CollectButtons(child, sink);
            }
        }

        private static void CollectNumeric(System.Windows.Forms.Control root, List<NumericUpDown> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                NumericUpDown box = child as NumericUpDown;
                if (box != null)
                    sink.Add(box);
                CollectNumeric(child, sink);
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

        private static bool IsDescendant(System.Windows.Forms.Control child, System.Windows.Forms.Control ancestor)
        {
            for (System.Windows.Forms.Control parent = child.Parent; parent != null; parent = parent.Parent)
            {
                if (ReferenceEquals(parent, ancestor))
                    return true;
            }
            return false;
        }

        private static bool ContainsNamePrefix(System.Windows.Forms.Control root, string prefix)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (!string.IsNullOrEmpty(child.AccessibleName) &&
                    child.AccessibleName.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
                if (ContainsNamePrefix(child, prefix))
                    return true;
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
                        {
                            firstOverflow = (child.AccessibleName ?? child.GetType().Name) + " " + local;
                        }
                    }
                }
                count += CountOverflow(card, child, ref firstOverflow);
            }
            return count;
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

        /// <summary>控件在卡片客户区里的矩形（跨多层 TableLayoutPanel 取真实位置）。</summary>
        private static Rectangle CardRect(System.Windows.Forms.Control card, System.Windows.Forms.Control child)
        {
            return card.RectangleToClient(child.Parent.RectangleToScreen(child.Bounds));
        }

        private static void CountInteractive(System.Windows.Forms.Control root, ref int buttons, ref int numerics)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child is Button)
                    buttons++;
                else if (child is NumericUpDown)
                    numerics++;
                CountInteractive(child, ref buttons, ref numerics);
            }
        }

        private static int CountDescendants(System.Windows.Forms.Control root)
        {
            int count = 0;
            foreach (System.Windows.Forms.Control child in root.Controls)
                count += 1 + CountDescendants(child);
            return count;
        }

        /// <summary>统计会渲染文字的控件字号（容器继承的默认字体不算）。</summary>
        private static void CollectTextFontSizes(System.Windows.Forms.Control root, HashSet<float> sizes)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                if (child is Label || child is Button || child is NumericUpDown || child is RichTextBox)
                    sizes.Add(child.Font.Size);
                CollectTextFontSizes(child, sizes);
            }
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
    }
}
