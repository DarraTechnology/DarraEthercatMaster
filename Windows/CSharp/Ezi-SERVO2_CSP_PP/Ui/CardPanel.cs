using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Darra_EtherCAT_Test
{
    /// <summary>
    /// 统一卡片容器：白底、8px 圆角、1px 浅灰边框、左上角主色短竖条 + 10pt 半粗标题。
    /// 规格：标题条 26px，内容内边距 10px，卡片外边距 6px（相邻卡间距 12px）。
    /// 所有按钮、字段、读数、日志都放在卡片内，界面上不存在裸挂控件的横条。
    /// </summary>
    internal sealed class CardPanel : Panel
    {
        private const int Radius = 8;
        private const int HeaderHeight = 26;

        private readonly string _title;

        public CardPanel(string title, string accessibleName)
        {
            _title = title ?? string.Empty;

            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Dock = DockStyle.Fill;
            BackColor = UiStyles.PanelBack;
            Name = accessibleName;
            AccessibleName = accessibleName;
            AccessibleRole = AccessibleRole.Grouping;
            Padding = new Padding(10, HeaderHeight, 10, 10);
            Margin = new Padding(6, 6, 6, 6);
        }

        /// <summary>卡片标题（布局自检与 AI 注入按它认卡片）。</summary>
        public string Title
        {
            get { return _title; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // 先铺页面底色，再画圆角卡片：四角露出的就是页面底色，圆角才看得出来。
            g.Clear(UiStyles.FormBack);
            Rectangle bounds = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            using (GraphicsPath path = UiStyles.RoundRect(bounds, Radius))
            {
                using (SolidBrush fill = new SolidBrush(UiStyles.PanelBack))
                    g.FillPath(fill, path);
                using (Pen border = new Pen(UiStyles.GridLine, 1f))
                    g.DrawPath(border, path);
            }

            // 标题左侧主色竖条 + 标题文字；卡片被禁用时标题转灰，和子控件状态一致。
            Color accent = Enabled ? UiStyles.TitleBlue : UiStyles.OfflineGray;
            Color titleColor = Enabled ? UiStyles.GroupText : UiStyles.CaptionText;
            using (SolidBrush brush = new SolidBrush(accent))
                g.FillRectangle(brush, new Rectangle(11, 7, 3, 12));
            TextRenderer.DrawText(g, _title, UiStyles.CardTitleFont,
                new Rectangle(20, 4, Math.Max(1, Width - 32), 18),
                titleColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            base.OnPaint(e);
        }
    }
}
