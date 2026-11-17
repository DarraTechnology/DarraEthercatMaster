using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Panasonic_CNC_Interpolation
{
    static class Program
    {
        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        /// <summary>
        /// 伺服启动示例入口。运动 / 使能逻辑在 MainForm。
        /// --ui-audit：只读界面树做布局自检（不连总线、不需要 DENI），供开发与测试机复跑。
        /// </summary>
        [STAThread]
        static int Main(string[] args)
        {
            DpiLock.Apply();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (ContainsFlag(args, "--ui-audit"))
            {
                EnsureCliConsole();
                return RunUiAudit();
            }

            Application.Run(new MainForm());
            return 0;
        }

        private static bool ContainsFlag(string[] args, string flag)
        {
            if (args == null)
                return false;
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>exe 是 WinExe，不挂控制台就没有 stdout，管道重定向也抓不到。</summary>
        private static void EnsureCliConsole()
        {
            try
            {
                if (!AttachConsole(AttachParentProcess))
                    AllocConsole();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("CLI 控制台挂接失败: " + ex.GetType().Name + ": " + ex.Message);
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
                Debug.WriteLine("CLI 标准流初始化失败: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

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

                    string layout = form.RunLayoutAudit();
                    Console.WriteLine(layout);
                    bool pass = layout.IndexOf("RESULT: PASS", StringComparison.Ordinal) >= 0;
                    Console.WriteLine(pass ? "AUDIT RESULT: PASS" : "AUDIT RESULT: FAIL");
                    return pass ? 0 : 1;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("AUDIT RESULT: FAIL（" + ex.GetType().Name + ": " + ex.Message + "）");
                Console.Error.WriteLine(ex.StackTrace);
                return 1;
            }
        }
    }
}
