using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace STF_EC_SyncAxis.Ui
{
    /// <summary>
    /// 界面配色、字体、尺寸与控件工厂。按钮、卡片、字段行、读数行统一从这里出，改样式只改这一处。
    /// 配色沿用本仓 ETH 案例浅底风格：底 #F5F8FC、主色 DodgerBlue、报警红只给故障与急停。
    /// 字号只有三档：8.5（说明）/ 9（正文与按钮）/ 11（数值与卡片标题），全窗体不出现第四种字号。
    /// </summary>
    internal static class UiStyles
    {
        // ---- 配色 ----
        public static readonly Color FormBack = Color.FromArgb(245, 248, 252);
        public static readonly Color TitleBlue = Color.FromArgb(30, 144, 255);
        public static readonly Color TitleBlueSoft = Color.FromArgb(234, 244, 255);
        public static readonly Color GroupText = Color.FromArgb(50, 60, 72);
        public static readonly Color CaptionText = Color.FromArgb(104, 114, 126);
        public static readonly Color ValueText = Color.FromArgb(20, 24, 30);
        public static readonly Color StatusText = Color.FromArgb(20, 70, 140);
        public static readonly Color StatusBack = Color.FromArgb(235, 244, 255);
        public static readonly Color AlarmText = Color.Firebrick;
        public static readonly Color AlarmBack = Color.FromArgb(255, 236, 236);
        public static readonly Color PanelBack = Color.White;
        public static readonly Color GridLine = Color.FromArgb(227, 233, 239);
        public static readonly Color FieldBorder = Color.FromArgb(206, 216, 228);
        public static readonly Color AlarmColor = Color.FromArgb(217, 83, 79);
        public static readonly Color OfflineGray = Color.FromArgb(176, 184, 192);
        public static readonly Color OkGreen = Color.ForestGreen;
        public static readonly Color WarnOrange = Color.FromArgb(230, 126, 34);
        public static readonly Color HoverBack = Color.FromArgb(236, 245, 255);

        // ---- 字号三档 ----
        public const float FontCaption = 8.5f;
        public const float FontBody = 9f;
        public const float FontValue = 11f;

        // ---- 间距与行高 ----
        public const int RowHeight = 22;          // 纯文本行（标签左 / 数值右）
        public const int FieldRowHeight = 30;     // 编辑行（数值框 / 下拉框）
        public const int ButtonHeight = 26;       // 按钮实际高度（规格 24–28）
        public const int ButtonRowHeight = 32;    // 按钮行 = 26 + 上下各 3 间距
        public const int ButtonMinWidth = 80;     // 最小点击区宽（规格 ≥80）
        public const int ButtonMaxWidth = 160;    // 按钮最大宽度（规格 ≤160）
        public const int ButtonTextPadding = 16;  // 按钮宽 = 最长文字 + 16
        public const int CardGap = 12;            // 卡距
        public const int CardPadding = 12;        // 卡片左右内边距

        /// <summary>卡片标题字体：11pt 半粗，由 CardPanel 用 GDI 直接绘制（与数值同档）。</summary>
        public static readonly Font CardTitleFont = new Font("Segoe UI Semibold", FontValue);

        public static Font UiFont(float size)
        {
            return new Font("Segoe UI", size);
        }

        public static Font UiFont(float size, FontStyle style)
        {
            return new Font("Segoe UI", size, style);
        }

        /// <summary>日志框字体：等宽 8.5pt，与说明同档。</summary>
        public static Font LogFont()
        {
            return new Font("Consolas", FontCaption);
        }

        /// <summary>等宽数值字体：数字 / 十六进制按位对齐。</summary>
        public static Font MonoFont(float size)
        {
            return new Font("Consolas", size);
        }

        public static Font MonoFont(float size, FontStyle style)
        {
            return new Font("Consolas", size, style);
        }

        // ---------------------------------------------------------------- 卡片与网格

        /// <summary>统一卡片容器（白底圆角 + 主色标题条）。accessibleName 供布局自检与 AI 注入定位。</summary>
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

        /// <summary>固定行高的布局网格：行高由调用方给，传 0 的行用百分比吸收余量。</summary>
        public static TableLayoutPanel MakeFixedGrid(int columns, params int[] rowHeights)
        {
            TableLayoutPanel grid = MakeGrid(columns, rowHeights == null ? 0 : rowHeights.Length);
            if (rowHeights == null)
                return grid;
            int flexible = 0;
            for (int i = 0; i < rowHeights.Length; i++)
                if (rowHeights[i] <= 0) flexible++;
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

        /// <summary>按钮。back 传 Color.Empty 表示白底描边；主操作传 TitleBlue/白字。</summary>
        public static Button MakeButton(string text, Color back, EventHandler handler, Color fore)
        {
            return MakeButton(text, back, handler, fore, FontBody);
        }

        /// <summary>
        /// 按钮（指定字号）。统一 Flat 描边、悬停浅蓝、按下深一档。
        /// 高度由按钮行（ButtonRowHeight=32）与上下各 3px 外边距决定，全窗体固定 26px。
        /// </summary>
        public static Button MakeButton(string text, Color back, EventHandler handler, Color fore, float fontSize)
        {
            Button button = new Button
            {
                // 按钮不允许被容器拉满：宽度 = 文字 + 16（封顶 160），高度固定 26，锚在行内左侧居中。
                Dock = DockStyle.None,
                Anchor = AnchorStyles.Left,
                Height = ButtonHeight,
                Margin = new Padding(3),
                Padding = new Padding(0),
                Text = text,
                Font = UiFont(fontSize),
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand,
                TabStop = true,
                AutoEllipsis = false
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
            button.Width = FitButtonWidth(text, button.Font);
            if (handler != null)
                button.Click += handler;
            return button;
        }

        /// <summary>按钮宽 = 文字宽 + 16，夹在 [80, 160]。文案放不下就缩短文案，不加宽按钮。</summary>
        public static int FitButtonWidth(string text, Font font)
        {
            int measured = TextRenderer.MeasureText(text ?? string.Empty, font).Width + ButtonTextPadding;
            if (measured < ButtonMinWidth) measured = ButtonMinWidth;
            if (measured > ButtonMaxWidth) measured = ButtonMaxWidth;
            return measured;
        }

        /// <summary>同一卡片内的按钮统一尺寸：同宽（取最长文字）同高（26px）。</summary>
        public static void SizeButtons(params Button[] buttons)
        {
            if (buttons == null || buttons.Length == 0)
                return;
            int width = 0;
            for (int i = 0; i < buttons.Length; i++)
            {
                if (buttons[i] == null)
                    continue;
                int candidate = FitButtonWidth(buttons[i].Text, buttons[i].Font);
                if (candidate > width)
                    width = candidate;
            }
            if (width < ButtonMinWidth) width = ButtonMinWidth;
            for (int i = 0; i < buttons.Length; i++)
            {
                Button button = buttons[i];
                if (button == null)
                    continue;
                button.Dock = DockStyle.None;
                button.Anchor = AnchorStyles.Left;
                button.Width = width;
                button.Height = ButtonHeight;
            }
        }

        /// <summary>主操作按钮：DodgerBlue 实底白字。</summary>
        public static Button MakePrimaryButton(string text, EventHandler handler)
        {
            return MakeButton(text, TitleBlue, handler, Color.White, FontBody);
        }

        /// <summary>危险按钮：报警红实底白字（急停 / 全部去使能）。</summary>
        public static Button MakeDangerButton(string text, EventHandler handler)
        {
            return MakeButton(text, AlarmColor, handler, Color.White, FontBody);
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

        /// <summary>编辑行：左标签（左对齐）+ 右编辑器，整行高 30px，标签不截断。</summary>
        public static System.Windows.Forms.Control MakeFieldRow(string caption, System.Windows.Forms.Control editor)
        {
            TableLayoutPanel row = MakeGrid(2, 1);
            row.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, 132f);
            row.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100f);
            row.Margin = new Padding(3, 2, 3, 2);

            Label label = FieldCaption(caption);
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Margin = new Padding(1, 0, 4, 0);

            editor.Dock = DockStyle.Fill;
            editor.Margin = new Padding(0, 1, 0, 1);
            editor.MaximumSize = new Size(4096, 23);
            row.Controls.Add(label, 0, 0);
            row.Controls.Add(editor, 1, 0);
            return row;
        }

        /// <summary>字段小标签：8.5pt 灰、单行、不贴边。</summary>
        public static Label FieldCaption(string text)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text,
                Font = UiFont(FontCaption),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(1, 0, 0, 0)
            };
        }

        /// <summary>数值框。整数位宽由调用方给范围，小数位按参数精度定。</summary>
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
                Font = MonoFont(FontBody),
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0)
            };
        }

        /// <summary>读数行（指定标签列宽）：左灰标签 + 右等宽数值，整行高 22px。</summary>
        public static TableLayoutPanel MakeReadout(string caption, int captionWidth, out Label value)
        {
            TableLayoutPanel row = MakeGrid(2, 1);
            row.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, captionWidth);
            row.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100f);
            row.Margin = new Padding(2, 0, 2, 0);

            Label captionLabel = FieldCaption(caption);
            captionLabel.TextAlign = ContentAlignment.MiddleLeft;
            captionLabel.Margin = new Padding(1, 0, 2, 0);

            value = new Label
            {
                Dock = DockStyle.Fill,
                Text = "—",
                Font = MonoFont(FontValue, FontStyle.Bold),
                ForeColor = ValueText,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(0, 0, 1, 0)
            };
            row.Controls.Add(captionLabel, 0, 0);
            row.Controls.Add(value, 1, 0);
            return row;
        }

        /// <summary>说明 / 提示小字：8.5pt 灰、可换行、左上对齐。</summary>
        public static Label MakeHint(string text)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text ?? string.Empty,
                Font = UiFont(FontCaption),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.TopLeft,
                UseMnemonic = false,
                AutoSize = false,
                AutoEllipsis = false,
                BackColor = Color.Transparent,
                Margin = new Padding(3, 2, 3, 0)
            };
        }
    }
}
