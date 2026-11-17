using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace Darra_EtherCAT_Test
{
    static class Program
    {
        /// <summary>
        /// 入口：正常启动界面；带 --ui-audit 时只在后台搭好布局、跑程序化自检并打印报告。
        /// </summary>
        [STAThread]
        static int Main(string[] args)
        {
            bool audit = false;
            if (args != null)
                for (int i = 0; i < args.Length; i++)
                    if (string.Equals(args[i], "--ui-audit", StringComparison.OrdinalIgnoreCase))
                        audit = true;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (!audit)
            {
                Application.Run(new MainForm());
                return 0;
            }

            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[ui-audit] 设置控制台编码失败：" + ex.GetType().Name + ": " + ex.Message);
            }

            MainForm form = new MainForm();
            try
            {
                // 放到屏幕外，既完成真实布局，又不闪窗。
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-4000, -4000);
                form.Show();
                Application.DoEvents();
                form.PerformLayout();
                Application.DoEvents();

                string report = form.RunUiAudit();
                // 重定向到文件 / 管道时固定 UTF-8，交互式控制台仍按系统代码页输出。
                if (Console.IsOutputRedirected)
                {
                    using (StreamWriter writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
                    {
                        writer.AutoFlush = true;
                        writer.WriteLine(report);
                    }
                }
                else
                {
                    Console.WriteLine(report);
                }
                return report.IndexOf("RESULT: PASS", StringComparison.Ordinal) >= 0 ? 0 : 1;
            }
            finally
            {
                form.Close();
                form.Dispose();
            }
        }
    }
}
