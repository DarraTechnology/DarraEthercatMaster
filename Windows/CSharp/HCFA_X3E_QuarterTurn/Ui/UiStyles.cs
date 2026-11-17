using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace HCFA_X3E_QuarterTurn.Ui
{
    /// <summary>
    /// 界面配色、字体与控件工厂。按钮、卡片、字段框、读数格统一从这里出，改样式只改这一处。
    /// 浅底风格：底 #F5F8FC、主色 DodgerBlue，报警红、离线灰。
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
        public static readonly Color OkGreen = Color.ForestGreen;
        public static readonly Color WarnOrange = Color.FromArgb(230, 126, 34);
        public static readonly Color PanelBack = Color.White;
        public static readonly Color GridLine = Color.FromArgb(227, 233, 239);
        public static readonly Color FieldBorder = Color.FromArgb(206, 216, 228);
        public static readonly Color HoverBack = Color.FromArgb(236, 245, 255);

        /// <summary>卡片标题字体：9.5pt 半粗。GDI 绘制，不走控件 Font，避免被 DpiLock 二次换算。</summary>
        public static readonly Font CardTitleFont = new Font("Segoe UI Semibold", 9.5f);

        /// <summary>界面字体。点值按 96DPI 设计稿给，像素换算交给 DpiLock。</summary>
        public static Font UiFont(float size)
        {
            return new Font("Segoe UI", size);
        }

        public static Font UiFont(float size, FontStyle style)
        {
            return new Font("Segoe UI", size, style);
        }

        /// <summary>等宽数值字体：数字 / 十六进制按位对齐。</summary>
        public static Font MonoFont(float size, FontStyle style)
        {
            return new Font("Consolas", size, style);
        }

        /// <summary>日志框字体：等宽，方便对齐时间戳与数值。</summary>
        public static Font LogFont()
        {
            return new Font("Consolas", 9f);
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
        public static Button MakeButton(string text, Color back, EventHandler handler, Color fore, float fontSize)
        {
            Button button = new Button
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(3, 2, 3, 2),
                Padding = new Padding(0),
                Text = text,
                Font = UiFont(fontSize),
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                TextAlign = ContentAlignment.MiddleCenter,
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

        /// <summary>字段小标签：9pt 灰、单行、不贴边。</summary>
        public static Label FieldCaption(string text)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text,
                Font = UiFont(9f),
                ForeColor = CaptionText,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0),
                Padding = new Padding(1, 0, 0, 0)
            };
        }

        /// <summary>上行小标签 + 下行编辑器的两行式字段框。</summary>
        public static System.Windows.Forms.Control MakeLabeledField(string caption, System.Windows.Forms.Control editor)
        {
            TableLayoutPanel box = MakeGrid(1, 2);
            box.RowStyles[0] = new RowStyle(SizeType.Absolute, 16f);
            box.RowStyles[1] = new RowStyle(SizeType.Absolute, 26f);
            box.Margin = new Padding(6, 4, 6, 4);

            Label label = FieldCaption(caption);
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Padding = new Padding(0, 0, 0, 2);
            label.Margin = new Padding(0);

            editor.Dock = DockStyle.Fill;
            editor.Margin = new Padding(0);
            editor.MaximumSize = new Size(4096, 26);
            box.Controls.Add(label, 0, 0);
            box.Controls.Add(editor, 0, 1);
            return box;
        }

        /// <summary>单行读数格：左灰说明字 + 右等宽值（状态卡用）。</summary>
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
                Font = UiFont(9f),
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
                Font = MonoFont(9f, FontStyle.Bold),
                ForeColor = ValueText,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                AutoEllipsis = true,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            cell.Controls.Add(captionLabel, 0, 0);
            cell.Controls.Add(value, 1, 0);
            return cell;
        }

        /// <summary>数值框。整数位宽由调用方给范围，小数位按参数精度定。</summary>
        public static NumericUpDown MakeNumber(decimal value, decimal min, decimal max, int decimals, string accessibleName)
        {
            return new NumericUpDown
            {
                Dock = DockStyle.Fill,
                Minimum = min,
                Maximum = max,
                Value = value,
                DecimalPlaces = decimals,
                ThousandsSeparator = true,
                TextAlign = HorizontalAlignment.Right,
                Font = MonoFont(9f, FontStyle.Regular),
                BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0),
                AccessibleName = accessibleName
            };
        }

        /// <summary>说明 / 提示小字：8pt 灰、可换行、左上对齐。</summary>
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
                Margin = new Padding(4, 2, 4, 2)
            };
        }
    }
}
