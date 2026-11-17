using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace STF_EC_CSP_PP
{
    /// <summary>
    /// 界面配色、字体与控件工厂。卡片、按钮、字段框、读数格统一从这里出，改样式只改这一处。
    /// 规格：按钮高 26、宽 80–160（按文字+24）、间距 8；内容行高 22；字号只保留 8.5 / 10 两种。
    /// 配色沿用本仓 ETH 案例浅底风格：底 #F5F8FC、主色 DodgerBlue、报警红、离线灰。
    /// </summary>
    internal static class UiStyles
    {
        // ---- 统一尺寸 ----
        public const int ButtonHeight = 26;
        public const int MinButtonWidth = 80;
        public const int MaxButtonWidth = 160;
        public const int ButtonGap = 8;
        public const int RowHeight = 22;

        // ---- 配色 ----
        public static readonly Color FormBack = Color.FromArgb(245, 248, 252);
        public static readonly Color TitleBlue = Color.FromArgb(30, 144, 255);
        public static readonly Color TitleBlueSoft = Color.FromArgb(234, 244, 255);
        public static readonly Color GroupText = Color.FromArgb(50, 60, 72);
        public static readonly Color CaptionText = Color.FromArgb(104, 114, 126);
        public static readonly Color ValueText = Color.FromArgb(20, 24, 30);
        public static readonly Color PanelBack = Color.White;
        public static readonly Color GridLine = Color.FromArgb(227, 233, 239);
        public static readonly Color FieldBorder = Color.FromArgb(206, 216, 228);
        public static readonly Color HoverBack = Color.FromArgb(236, 245, 255);
        public static readonly Color OfflineGray = Color.FromArgb(176, 184, 192);
        public static readonly Color AlarmColor = Color.FromArgb(217, 83, 79);

        /// <summary>卡片标题字体：10pt 半粗，GDI 绘制，不随控件字体缩放。</summary>
        public static readonly Font CardTitleFont = new Font("Segoe UI Semibold", 10f);

        /// <summary>界面字体（字号只允许 8.5 / 10 两种）。</summary>
        public static Font UiFont(float size)
        {
            return new Font("Segoe UI", size);
        }

        public static Font UiFont(float size, FontStyle style)
        {
            return new Font("Segoe UI", size, style);
        }

        /// <summary>日志字体：等宽，方便对齐时间戳与数值。</summary>
        public static Font LogFont()
        {
            return new Font("Consolas", 8.5f);
        }

        /// <summary>等宽数值字体。数值统一 10pt 粗体，说明文字 8.5pt。</summary>
        public static Font MonoFont(float size)
        {
            return new Font("Consolas", size);
        }

        public static Font MonoFont(float size, FontStyle style)
        {
            return new Font("Consolas", size, style);
        }

        // ---------------------------------------------------------------- 卡片与网格

        /// <summary>统一卡片容器。accessibleName 供布局自检与 AI 注入定位。</summary>
        public static CardPanel MakeCard(string title, string accessibleName)
        {
            return new CardPanel(title, accessibleName);
        }

        /// <summary>布局网格：透明底、零边距，不参与视觉容器统计。</summary>
        public static TableLayoutPanel MakeGrid(int columns, int rows)
        {
            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = columns,
                RowCount = rows,
                Margin = new Padding(0),
                Padding = new Padding(0),
                BackColor = Color.Transparent,
                CellBorderStyle = TableLayoutPanelCellBorderStyle.None
            };
            for (int i = 0; i < columns; i++)
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
            for (int i = 0; i < rows; i++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows));
            return grid;
        }

        /// <summary>固定行高网格：行高由调用方给，传 0 的行按百分比吸收余量。</summary>
        public static TableLayoutPanel MakeFixedGrid(int columns, params int[] rowHeights)
        {
            TableLayoutPanel grid = MakeGrid(columns, rowHeights == null ? 0 : rowHeights.Length);
            if (rowHeights == null)
                return grid;
            int flexible = 0;
            for (int i = 0; i < rowHeights.Length; i++)
                if (rowHeights[i] <= 0)
                    flexible++;
            for (int i = 0; i < rowHeights.Length; i++)
            {
                grid.RowStyles[i] = rowHeights[i] > 0
                    ? new RowStyle(SizeType.Absolute, rowHeights[i])
                    : new RowStyle(SizeType.Percent, flexible > 0 ? 100f / flexible : 100f);
            }
            return grid;
        }

        /// <summary>圆角矩形路径（卡片用）。</summary>
        public static GraphicsPath RoundRect(Rectangle bounds, int radius)
        {
            int d = Math.Max(1, radius * 2);
            GraphicsPath path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, d, d, 180f, 90f);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270f, 90f);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0f, 90f);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        // ---------------------------------------------------------------- 按钮

        public static Button MakeButton(string text, Color back, EventHandler handler, Color fore)
        {
            return MakeButton(text, back, handler, fore, 8.5f);
        }

        /// <summary>按钮：高度固定 26，统一 Flat 描边；宽度按文字 + 24px 计算，绝不 Dock 填充。</summary>
        public static Button MakeButton(string text, Color back, EventHandler handler, Color fore, float fontSize)
        {
            Button button = new Button
            {
                Dock = DockStyle.None,
                Margin = new Padding(0),
                Padding = new Padding(0),
                Height = ButtonHeight,
                Text = text,
                Font = UiFont(fontSize),
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TextAlign = ContentAlignment.MiddleCenter,
                AutoEllipsis = true,
                Cursor = Cursors.Hand,
                TabStop = true
            };
            button.FlatAppearance.BorderSize = 1;
            if (back == Color.Empty)
            {
                button.BackColor = PanelBack;
                button.ForeColor = fore == Color.Empty ? GroupText : fore;
                button.FlatAppearance.BorderColor = FieldBorder;
                button.FlatAppearance.MouseOverBackColor = HoverBack;
                button.FlatAppearance.MouseDownBackColor = TitleBlueSoft;
            }
            else
            {
                button.BackColor = back;
                button.ForeColor = fore == Color.Empty ? Color.White : fore;
                button.FlatAppearance.BorderColor = back;
                button.FlatAppearance.MouseOverBackColor = Darken(back, 0.08f);
                button.FlatAppearance.MouseDownBackColor = Darken(back, 0.16f);
            }
            if (handler != null)
                button.Click += handler;
            return button;
        }

        /// <summary>主操作按钮：DodgerBlue 实底白字。</summary>
        public static Button MakePrimaryButton(string text, EventHandler handler, float fontSize)
        {
            return MakeButton(text, TitleBlue, handler, Color.White, fontSize);
        }

        /// <summary>危险按钮：报警红实底白字（全局急停）。</summary>
        public static Button MakeDangerButton(string text, EventHandler handler, float fontSize)
        {
            return MakeButton(text, AlarmColor, handler, Color.White, fontSize);
        }

        /// <summary>按钮行：按文字宽度紧凑排列，居中留白，不用 Percent 列给按钮分宽度。</summary>
        public static System.Windows.Forms.Control MakeButtonRow(params System.Windows.Forms.Control[] buttons)
        {
            return new ButtonStrip(buttons);
        }

        /// <summary>
        /// 统一一张卡片内所有按钮的宽度：取该卡最长文字 + 24px，夹在 [80, 160]。
        /// 卡片变宽时按钮宽度不变，按钮组居中，右侧留白。
        /// </summary>
        public static void UniformButtonWidths(System.Windows.Forms.Control card)
        {
            List<ButtonStrip> strips = new List<ButtonStrip>();
            CollectStrips(card, strips);
            if (strips.Count == 0)
                return;
            int preferred = MinButtonWidth;
            for (int i = 0; i < strips.Count; i++)
            {
                int stripPreferred = strips[i].PreferredWidth();
                if (stripPreferred > preferred)
                    preferred = stripPreferred;
            }
            if (preferred > MaxButtonWidth)
                preferred = MaxButtonWidth;
            for (int i = 0; i < strips.Count; i++)
            {
                strips[i].ForcedWidth = preferred;
                strips[i].PerformLayout();
            }
        }

        private static void CollectStrips(System.Windows.Forms.Control root, List<ButtonStrip> sink)
        {
            foreach (System.Windows.Forms.Control child in root.Controls)
            {
                ButtonStrip strip = child as ButtonStrip;
                if (strip != null)
                {
                    sink.Add(strip);
                    continue;
                }
                if (!(child is NumericUpDown || child is ComboBox || child is TextBoxBase ||
                      child is DataGridView || child is Button || child is Label))
                    CollectStrips(child, sink);
            }
        }

        private sealed class ButtonStrip : Panel
        {
            private readonly System.Windows.Forms.Control[] _items;

            public ButtonStrip(System.Windows.Forms.Control[] items)
            {
                _items = items ?? new System.Windows.Forms.Control[0];
                Dock = DockStyle.Fill;
                Margin = new Padding(0);
                Padding = new Padding(0);
                BackColor = Color.Transparent;
                foreach (System.Windows.Forms.Control item in _items)
                {
                    item.Dock = DockStyle.None;
                    Controls.Add(item);
                }
            }

            /// <summary>卡片级统一宽度；0 = 按本行最长文字自动计算。</summary>
            public int ForcedWidth { get; set; }

            public int PreferredWidth()
            {
                int preferred = MinButtonWidth;
                for (int i = 0; i < _items.Length; i++)
                {
                    Button button = _items[i] as Button;
                    if (button == null)
                        continue;
                    int textWidth = TextRenderer.MeasureText(button.Text ?? string.Empty, button.Font,
                        new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding).Width;
                    if (textWidth + 24 > preferred)
                        preferred = textWidth + 24;
                }
                return Math.Min(preferred, MaxButtonWidth);
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                int count = _items.Length;
                if (count == 0)
                    return;

                int preferred = ForcedWidth > 0 ? ForcedWidth : PreferredWidth();
                int usable = Math.Max(0, ClientSize.Width - ButtonGap * (count - 1));
                int width = Math.Min(usable / count, preferred);
                if (width < MinButtonWidth)
                    width = MinButtonWidth;

                int height = Math.Min(ButtonHeight, ClientSize.Height);
                if (height <= 0)
                    height = ButtonHeight;
                int top = (ClientSize.Height - height) / 2;
                int total = width * count + ButtonGap * (count - 1);
                int x = Math.Max(0, (ClientSize.Width - total) / 2);
                for (int i = 0; i < count; i++)
                {
                    _items[i].SetBounds(x, top, width, height);
                    x += width + ButtonGap;
                }
            }
        }

        private static Color Darken(Color color, float amount)
        {
            int r = (int)Math.Round(color.R * (1.0 - amount));
            int g = (int)Math.Round(color.G * (1.0 - amount));
            int b = (int)Math.Round(color.B * (1.0 - amount));
            return Color.FromArgb(color.A, ClampToByte(r), ClampToByte(g), ClampToByte(b));
        }

        private static int ClampToByte(int value)
        {
            if (value < 0) return 0;
            if (value > 255) return 255;
            return value;
        }

        // ---------------------------------------------------------------- 字段与读数

        /// <summary>上行 22px 小标签 + 下行 28px 编辑器的两行式字段框。</summary>
        public static System.Windows.Forms.Control MakeLabeledField(string caption, System.Windows.Forms.Control editor)
        {
            TableLayoutPanel box = MakeGrid(1, 2);
            box.RowStyles[0] = new RowStyle(SizeType.Absolute, RowHeight);
            box.RowStyles[1] = new RowStyle(SizeType.Absolute, 28f);
            box.Margin = new Padding(4, 3, 4, 3);

            Label label = FieldCaption(caption);
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Padding = new Padding(0, 0, 0, 2);
            label.Margin = new Padding(0);

            editor.Dock = DockStyle.Fill;
            editor.Margin = new Padding(0);
            editor.MaximumSize = new Size(4096, 28);
            box.Controls.Add(label, 0, 0);
            box.Controls.Add(editor, 0, 1);
            return box;
        }

        /// <summary>字段小标签：8.5pt 灰、单行、左对齐。</summary>
        public static Label FieldCaption(string text)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text,
                Font = UiFont(8.5f),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(1, 0, 0, 0)
            };
        }

        /// <summary>数值框。数值右对齐、等宽 10pt。</summary>
        public static NumericUpDown MakeNumber(decimal value, decimal min, decimal max)
        {
            return MakeNumber(value, min, max, 0);
        }

        public static NumericUpDown MakeNumber(decimal value, decimal min, decimal max, int decimals)
        {
            return new NumericUpDown
            {
                Dock = DockStyle.Fill,
                Minimum = min,
                Maximum = max,
                Value = value,
                DecimalPlaces = decimals,
                ThousandsSeparator = false,
                TextAlign = HorizontalAlignment.Right,
                Font = MonoFont(10f),
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0)
            };
        }

        /// <summary>下拉框：只读列表、统一字体与边距。</summary>
        public static ComboBox MakeCombo(string[] items, int selectedIndex)
        {
            ComboBox box = new ComboBox
            {
                Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = UiFont(8.5f),
                Margin = new Padding(0),
                IntegralHeight = false,
                MaxDropDownItems = 8
            };
            if (items != null)
                box.Items.AddRange(items);
            if (selectedIndex >= 0 && selectedIndex < box.Items.Count)
                box.SelectedIndex = selectedIndex;
            return box;
        }

        /// <summary>两行式读数格：上行 22px 灰标签、下行 22px 等宽粗值（右对齐）。</summary>
        public static TableLayoutPanel MakeStat(string caption, out Label value)
        {
            TableLayoutPanel cell = MakeGrid(1, 2);
            cell.Margin = new Padding(2, 0, 2, 0);
            cell.RowStyles[0] = new RowStyle(SizeType.Absolute, RowHeight);
            cell.RowStyles[1] = new RowStyle(SizeType.Absolute, RowHeight);

            Label captionLabel = FieldCaption(caption);
            captionLabel.TextAlign = ContentAlignment.MiddleLeft;
            captionLabel.Margin = new Padding(1, 0, 0, 0);

            value = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = MonoFont(10f, FontStyle.Bold),
                ForeColor = ValueText,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(0, 0, 2, 0)
            };
            cell.Controls.Add(captionLabel, 0, 0);
            cell.Controls.Add(value, 0, 1);
            return cell;
        }

        /// <summary>单行读数格：左灰标签、右等宽值（右对齐），整行高 22。</summary>
        public static TableLayoutPanel MakeReadout(string caption, int captionWidth, out Label value)
        {
            TableLayoutPanel cell = MakeGrid(2, 1);
            cell.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, captionWidth);
            cell.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100f);
            cell.Margin = new Padding(0);

            Label captionLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = caption,
                Font = UiFont(8.5f),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(1, 0, 0, 0)
            };
            value = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = MonoFont(10f, FontStyle.Bold),
                ForeColor = ValueText,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(0, 0, 2, 0)
            };
            cell.Controls.Add(captionLabel, 0, 0);
            cell.Controls.Add(value, 1, 0);
            return cell;
        }

        /// <summary>只读的等宽说明文本（换算结果、单位）。</summary>
        public static Label MakeMonoLabel(string text, float size)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text ?? string.Empty,
                Font = MonoFont(size),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 0, 0, 0)
            };
        }

        /// <summary>说明 / 提示小字：8.5pt 灰、可换行、左上对齐。</summary>
        public static Label MakeHint(string text, float size)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text ?? string.Empty,
                Font = UiFont(size),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = false,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 1, 3, 1)
            };
        }

        /// <summary>日志框：无边框、等宽、横向不折行。</summary>
        public static RichTextBox MakeLogBox(string accessibleName)
        {
            return new RichTextBox
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.White,
                ForeColor = GroupText,
                Font = LogFont(),
                WordWrap = false,
                ScrollBars = RichTextBoxScrollBars.Both,
                DetectUrls = false,
                HideSelection = false,
                AccessibleName = accessibleName
            };
        }
    }
}
