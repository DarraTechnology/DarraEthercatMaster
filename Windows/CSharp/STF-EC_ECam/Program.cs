using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace STF_EC_ECam
{
    static class Program
    {
        /// <summary>
        /// 电子凸轮示例入口。运动 / 使能逻辑在 MainForm；本文件只做模式分流。
        /// 无参数 = 正常界面；--ui-audit = 只读界面树做布局自检（不连总线，输出 RESULT: PASS/FAIL）。
        /// </summary>
        [STAThread]
        static int Main(string[] args)
        {
            bool auditMode = HasFlag(args, "--ui-audit");
            if (auditMode)
                EnsureCliConsole();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (auditMode)
                return RunUiAudit();

            Application.Run(new MainForm());
            return 0;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            if (args == null)
                return false;
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>布局自检：把窗体真正显示并完成一次布局，再读界面树的实际宽高。</summary>
        private static int RunUiAudit()
        {
            try
            {
                using (MainForm form = new MainForm())
                {
                    form.CreateControl();
                    form.Show();
                    Application.DoEvents();
                    form.PerformLayout();
                    Application.DoEvents();

                    string report = form.RunLayoutAudit();
                    Console.WriteLine(report);
                    return report.TrimEnd().EndsWith("RESULT: PASS", StringComparison.Ordinal) ? 0 : 1;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("界面自检异常：" + ex.GetType().Name + ": " + ex.Message);
                Console.WriteLine(ex.StackTrace);
                Console.WriteLine("RESULT: FAIL（自检异常）");
                return 1;
            }
            finally
            {
                Console.Out.Flush();
            }
        }

        // =====================================================================
        // 控制台挂接：exe 是 WinExe，不挂控制台就没有 stdout，脚本抓不到自检输出。
        // =====================================================================

        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        private static void EnsureCliConsole()
        {
            try
            {
                // stdout 已被脚本重定向时不要再挂/开控制台：AllocConsole 会把标准句柄换掉，
                // 报告就写到新控制台而不是调用方的文件里。
                if (!Console.IsOutputRedirected)
                {
                    if (!AttachConsole(AttachParentProcess))
                        AllocConsole();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("控制台挂接失败: " + ex.GetType().Name + ": " + ex.Message);
            }
            try
            {
                StreamWriter stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                StreamWriter stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                Console.SetOut(stdout);
                Console.SetError(stderr);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("标准流初始化失败: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }
}
