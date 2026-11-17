using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FurutaPendulum.Ui
{
    /// <summary>
    /// 杆角度图：单表盘自绘。6 点钟 = 自然下垂 0°，12 点钟 = 倒立 180°，
    /// 指针指向杆的实际方位；顶部绿弧 = 倒立目标带。
    /// 杆 CH1 计数冻结（无有效读数）时状态行直接写明，不把冻结值当实时值展示。
    /// 只负责画，姿态由 MainForm 按控制层遥测喂进来；不碰 SDK、不碰控制层类型。
    /// 角度换算：θ = 杆编码器 count × 360 / 每转计数（默认 2400 count/圈，1200 count = 180°）。
    /// 全部 GDI+ 抗锯齿绘制，不用任何默认控件拼。
    /// </summary>
    internal sealed class PendulumDialView : Panel
    {
        private const double UprightDeg = 180.0;
        private const double UprightBandHalfDeg = 8.0;   // 顶部倒立目标带半宽（±8°）

        private static readonly Font AngleFont = new Font("Consolas", 17f, FontStyle.Bold);
        private static readonly Font CaptionFont = new Font("Segoe UI", 8.5f);
        private static readonly Font SmallFont = new Font("Consolas", 8.5f);
        private static readonly Font TickFont = new Font("Segoe UI", 8.5f);

        /// <summary>表盘自绘用到的字号（界面自检统计「全窗体字号种类」时并入）。</summary>
        internal static float[] RenderedFontSizes()
        {
            return new[] { AngleFont.Size, CaptionFont.Size, SmallFont.Size, TickFont.Size };
        }

        private double _thetaDeg;
        private double _countsPerRev = 2400.0;
        private int _wrappedCounts;
        private bool _connected;
        private bool _alarm;
        private bool _hasData;
        private bool _feedbackLive = true;
        private double _feedbackAgeSeconds;

        public PendulumDialView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = UiStyles.PanelBack;
            AccessibleName = "viewPendulumDial";
        }

        /// <summary>喂一帧姿态。thetaDeg 是未卷绕的真实摆角（0 = 下垂，180 = 倒立）；counts 为 ±半圈内计数。</summary>
        public void SetPose(double thetaDeg, int wrappedCounts, double countsPerRev,
            bool connected, bool alarm, bool hasData)
        {
            _thetaDeg = thetaDeg;
            _wrappedCounts = wrappedCounts;
            _countsPerRev = countsPerRev > 0 && !double.IsNaN(countsPerRev) && !double.IsInfinity(countsPerRev)
                ? countsPerRev
                : 0.0;
            _connected = connected;
            _alarm = alarm;
            _hasData = hasData;
        }

        /// <summary>
        /// 喂一帧杆读数存活状态：false = CH1 计数已冻结。
        /// 冻结时状态行写「杆读数无效」，指针转警示色，避免把最后一帧当成实时值。
        /// </summary>
        public void SetFeedbackLive(bool live, double ageSeconds)
        {
            _feedbackLive = live;
            _feedbackAgeSeconds = ageSeconds;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(UiStyles.PanelBack);

            float w = ClientSize.Width;
            float h = ClientSize.Height;
            if (w < 80f || h < 80f)
                return;

            float cx = w * 0.5f;
            float cy = h * 0.42f;
            float r = Math.Min(w * 0.40f, h * 0.33f);
            if (r < 28f)
                return;

            Color needleColor = !_connected
                ? UiStyles.OfflineGray
                : (_alarm ? UiStyles.AlarmColor : (_feedbackLive ? UiStyles.ThetaColor : UiStyles.WarnOrange));
            Color ringColor = _alarm ? UiStyles.AlarmColor : UiStyles.GridLine;

            DrawDialFace(g, cx, cy, r, ringColor);
            DrawTargetBand(g, cx, cy, r);
            DrawTicks(g, cx, cy, r);
            DrawTargetMark(g, cx, cy, r);
            DrawNeedle(g, cx, cy, r, Wrap360(_thetaDeg), needleColor);
            DrawReadout(g, w, h, r);
        }

        /// <summary>表盘底：外圈 + 内侧浅底。外圈颜色随报警变红。</summary>
        private static void DrawDialFace(Graphics g, float cx, float cy, float r, Color ringColor)
        {
            using (SolidBrush face = new SolidBrush(Color.FromArgb(251, 253, 255)))
                g.FillEllipse(face, cx - r + 2f, cy - r + 2f, 2f * r - 4f, 2f * r - 4f);
            using (Pen outer = new Pen(ringColor, 1.6f))
                g.DrawEllipse(outer, cx - r, cy - r, 2f * r, 2f * r);
            using (Pen inner = new Pen(UiStyles.GridLine, 1f))
                g.DrawEllipse(inner, cx - r * 0.86f, cy - r * 0.86f, 2f * r * 0.86f, 2f * r * 0.86f);
        }

        /// <summary>目标带：顶部 180° 的倒立目标短弧 + ±8° 浅绿带。</summary>
        private static void DrawTargetBand(Graphics g, float cx, float cy, float r)
        {
            float ringR = r * 0.94f;
            RectangleF ring = new RectangleF(cx - ringR, cy - ringR, 2f * ringR, 2f * ringR);
            float band = Math.Max(6f, r * 0.07f);

            // GDI+ 角度以 3 点钟为 0°、顺时针为正；本表盘 0° 在 6 点钟，换算 = 90° − 显示角。
            float bandStart = (float)(90.0 - (UprightDeg + UprightBandHalfDeg));
            using (Pen capture = new Pen(Color.FromArgb(70, UiStyles.OkGreen), band))
            {
                capture.StartCap = LineCap.Flat;
                capture.EndCap = LineCap.Flat;
                g.DrawArc(capture, ring, bandStart, (float)(2.0 * UprightBandHalfDeg));
            }

            using (Pen target = new Pen(UiStyles.OkGreen, Math.Max(2.5f, r * 0.02f)))
            {
                target.StartCap = LineCap.Round;
                target.EndCap = LineCap.Round;
                g.DrawArc(target, ring, (float)(90.0 - (UprightDeg + 1.0)), 2f);
            }
        }

        /// <summary>刻度：每 30° 短、每 90° 长；底「下垂 0°」、顶「倒立 180°」、左右 90° / 270°。</summary>
        private static void DrawTicks(Graphics g, float cx, float cy, float r)
        {
            using (Pen minor = new Pen(Color.FromArgb(200, 210, 222), 1f))
            using (Pen major = new Pen(UiStyles.ZeroLine, 1.6f))
            {
                for (int deg = 0; deg < 360; deg += 30)
                {
                    bool isMajor = deg % 90 == 0;
                    double a = deg * Math.PI / 180.0;
                    float sx = (float)Math.Sin(a);
                    float sy = (float)Math.Cos(a);
                    float outer = r * 0.985f;
                    float len = isMajor ? r * 0.10f : r * 0.05f;
                    g.DrawLine(isMajor ? major : minor,
                        cx + sx * (outer - len), cy + sy * (outer - len),
                        cx + sx * outer, cy + sy * outer);
                }
            }

            DrawTickLabel(g, cx, cy, r, 0.0, "下垂 0°");
            DrawTickLabel(g, cx, cy, r, 90.0, "90°");
            DrawTickLabel(g, cx, cy, r, 180.0, "倒立 180°");
            DrawTickLabel(g, cx, cy, r, 270.0, "270°");
        }

        private static void DrawTickLabel(Graphics g, float cx, float cy, float r, double deg, string text)
        {
            double a = deg * Math.PI / 180.0;
            float sx = (float)Math.Sin(a);
            float sy = (float)Math.Cos(a);
            SizeF size = TextRenderer.MeasureText(text, TickFont);
            // 文字沿切向让开指针：0°/180° 横向偏一点，90°/270° 纵向偏一点。
            float dx = 0f;
            float dy = 0f;
            if (deg == 0.0) dx = -24f;
            else if (deg == 180.0) dx = 24f;
            else if (deg == 90.0) dy = -12f;
            else if (deg == 270.0) dy = 12f;
            float x = cx + sx * (r * 0.78f) - size.Width * 0.5f + dx;
            float y = cy + sy * (r * 0.78f) - size.Height * 0.5f + dy;
            TextRenderer.DrawText(g, text, TickFont, new Point((int)Math.Round(x), (int)Math.Round(y)),
                UiStyles.CaptionText, TextFormatFlags.NoPadding);
        }

        /// <summary>180° 倒立目标位标记：顶部向内的绿色小三角。</summary>
        private static void DrawTargetMark(Graphics g, float cx, float cy, float r)
        {
            float y = cy - r;
            using (SolidBrush brush = new SolidBrush(UiStyles.OkGreen))
            {
                PointF[] triangle =
                {
                    new PointF(cx, y + 8f),
                    new PointF(cx - 5f, y - 1f),
                    new PointF(cx + 5f, y - 1f)
                };
                g.FillPolygon(brush, triangle);
            }
        }

        /// <summary>指针：圆心到半径 0.78，圆头，针尖小圆点；中心轴白底描边。</summary>
        private static void DrawNeedle(Graphics g, float cx, float cy, float r, double angleDeg, Color color)
        {
            double a = angleDeg * Math.PI / 180.0;
            float sx = (float)Math.Sin(a);
            float sy = (float)Math.Cos(a);
            float tipX = cx + sx * (r * 0.78f);
            float tipY = cy + sy * (r * 0.78f);

            using (Pen needle = new Pen(color, 3.2f))
            {
                needle.StartCap = LineCap.Round;
                needle.EndCap = LineCap.Round;
                g.DrawLine(needle, cx, cy, tipX, tipY);
            }
            using (SolidBrush tip = new SolidBrush(color))
                g.FillEllipse(tip, tipX - 3.5f, tipY - 3.5f, 7f, 7f);
            using (SolidBrush hub = new SolidBrush(UiStyles.PanelBack))
                g.FillEllipse(hub, cx - 6f, cy - 6f, 12f, 12f);
            using (Pen hubPen = new Pen(UiStyles.ZeroLine, 1.5f))
                g.DrawEllipse(hubPen, cx - 6f, cy - 6f, 12f, 12f);
        }

        /// <summary>圆下方读数：θ 大字、±半圈 count / 每转计数小字、下垂/倒立方位说明。</summary>
        private void DrawReadout(Graphics g, float w, float h, float r)
        {
            float top = Math.Min(h - 64f, (float)(h * 0.42 + r + 8f));
            if (top < 0f)
                top = h * 0.8f;

            string angleText = _hasData
                ? Wrap360(_thetaDeg).ToString("0.0") + "°"
                : (_connected ? "—" : "未连接");
            Color angleColor = !_hasData
                ? UiStyles.OfflineGray
                : (_alarm ? UiStyles.AlarmColor : UiStyles.ThetaLargeColor);
            using (SolidBrush brush = new SolidBrush(angleColor))
            {
                SizeF size = g.MeasureString(angleText, AngleFont);
                g.DrawString(angleText, AngleFont, brush, (w - size.Width) * 0.5f, top);
            }

            string countsText;
            if (!_hasData)
            {
                countsText = "—";
            }
            else if (_countsPerRev <= 0.0)
            {
                countsText = "每圈计数未标定";
            }
            else
            {
                countsText = string.Format("{0:N0} / {1:N0} counts（半圈 {2:N0} = 180°）",
                    _wrappedCounts, _countsPerRev, _countsPerRev * 0.5);
            }
            using (SolidBrush brush = new SolidBrush(UiStyles.CaptionText))
            {
                SizeF size = g.MeasureString(countsText, SmallFont);
                g.DrawString(countsText, SmallFont, brush, (w - size.Width) * 0.5f, top + AngleFont.Height + 2f);
            }

            string stateText;
            Color stateColor;
            if (!_connected)
            {
                stateText = "未连接";
                stateColor = UiStyles.OfflineGray;
            }
            else if (!_hasData)
            {
                stateText = "无遥测";
                stateColor = UiStyles.OfflineGray;
            }
            else if (_alarm)
            {
                stateText = "故障 / 急停锁存";
                stateColor = UiStyles.AlarmColor;
            }
            else if (!_feedbackLive)
            {
                stateText = "杆读数无效 · CH1 " + FormatFeedbackAge(_feedbackAgeSeconds);
                stateColor = UiStyles.WarnOrange;
            }
            else
            {
                stateText = "下垂 0° · 倒立 180°";
                stateColor = UiStyles.CaptionText;
            }
            using (SolidBrush brush = new SolidBrush(stateColor))
            {
                SizeF size = g.MeasureString(stateText, CaptionFont);
                g.DrawString(stateText, CaptionFont, brush, (w - size.Width) * 0.5f,
                    top + AngleFont.Height + SmallFont.Height + 6f);
            }
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>杆计数多久没变化（∞ = 从未变化）。全程序唯一实现，主界面无有效读数提示也调用它。</summary>
        internal static string FormatFeedbackAge(double ageSeconds)
        {
            if (!IsFinite(ageSeconds))
                return "从未变化";
            return ageSeconds.ToString("F1") + " s 未变化";
        }

        /// <summary>角度收拢到 [0,360)：0 = 6 点钟（下垂）、180 = 12 点钟（倒立）。</summary>
        private static double Wrap360(double deg)
        {
            if (!IsFinite(deg))
                return 0.0;
            deg = deg % 360.0;
            if (deg < 0.0)
                deg += 360.0;
            return deg;
        }
    }
}
