using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FurutaPendulum
{
    /// <summary>
    /// 与 PnS / HCFA DpiLock 同一口径：永远按 100%/96DPI 设计稿，禁止 Windows 150% 再放大。
    /// PerMonitorV2 清单只挡 DWM 糊图；运行期切 UNAWARE，字体用像素单位，窗体 AutoScale=None。
    /// </summary>
    internal static class DpiLock
    {
        public const int DesignWidth = 1280;
        public const int DesignHeight = 840;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        public static void Apply()
        {
            try
            {
                // -1 = DPI_AWARENESS_CONTEXT_UNAWARE。必须在出第一个窗体前调用。
                SetProcessDpiAwarenessContext(new IntPtr(-1));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("DPI 锁定失败: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        public static void ApplyDesignSize(Form form)
        {
            if (form == null)
                return;
            // 禁止 AutoScale：Windows 150% 会把 1280×840 设计稿再放大一次。
            form.AutoScaleMode = AutoScaleMode.None;
            form.AutoSize = false;
            FreezeToPixelFonts(form);
            Size locked = new Size(DesignWidth, DesignHeight);
            form.MinimumSize = locked;
            form.MaximumSize = locked;
            form.ClientSize = locked;
            EventHandler once = null;
            once = (s, e) =>
            {
                form.Shown -= once;
                // 字体只在构造期换算一次 (FreezeToPixelFonts 自身幂等)。
                // Shown 再换算会在窗口显示之后改字体, 正是"运行到一半字体变了"的来源。
                form.MinimumSize = locked;
                form.MaximumSize = locked;
                form.Size = locked;
            };
            form.Shown += once;
        }

        // 本项目有 FurutaPendulum.Control 命名空间，会遮蔽 System.Windows.Forms.Control，
        // 所以控件基类必须写全名，不能只写 Control。

        /// <summary>
        /// 已做过"点→像素"换算的控件。换算必须幂等: 外观字体可能保留数值、把单位改回 Point,
        /// 同一控件被换算第二次就会再乘一次 96/72 (实测 11pt→14.67→19.56, 字体越换越大)。
        /// </summary>
        private static readonly ConditionalWeakTable<System.Windows.Forms.Control, object> convertedFonts =
            new ConditionalWeakTable<System.Windows.Forms.Control, object>();

        private static readonly object convertedMark = new object();

        private static void FreezeToPixelFonts(System.Windows.Forms.Control root)
        {
            try
            {
                Font current = root.Font;
                if (current != null && !convertedFonts.TryGetValue(root, out _))
                {
                    convertedFonts.Add(root, convertedMark);
                    if (current.Unit != GraphicsUnit.Pixel)
                    {
                        // Point→像素按 96DPI。不按当前系统缩放，否则和 UNAWARE 打架。
                        float px = current.SizeInPoints * 96f / 72f;
                        if (px < 8f)
                            px = 12f;
                        root.Font = new Font(current.FontFamily, px, current.Style, GraphicsUnit.Pixel);

                        // 写完回读: 外观字体把像素数值当点数收下时 (单位被改回 Point),
                        // 用设计期点值写回, 否则控件会比设计稿大 33% (且下次换算再放大一次)。
                        Font applied = root.Font;
                        if (applied != null && applied.Unit != GraphicsUnit.Pixel)
                        {
                            root.Font = new Font(current.FontFamily, current.SizeInPoints, current.Style, GraphicsUnit.Point);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("DPI 字体像素化失败: " + root.Name + " " + ex.GetType().Name + ": " + ex.Message);
            }

            foreach (System.Windows.Forms.Control child in root.Controls)
                FreezeToPixelFonts(child);
        }
    }
}
