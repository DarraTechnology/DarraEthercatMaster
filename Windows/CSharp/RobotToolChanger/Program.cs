using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using RobotToolChanger.Cli;
using RobotToolChanger.Control;

namespace RobotToolChanger
{
    /// <summary>
    /// 机器人末端工具快换开源案例启动入口。
    /// 本文件只做引导：参数解析 → 配置定位与形状校验 → 组装会话 → UI / CLI 分流 → Ctrl+C 安全收尾。
    /// 工具快换状态机与安全联锁在 RobotToolChanger.Control，界面在 .Ui，命令行在 .Cli。
    ///
    /// 安全收尾的含义：Ctrl+C 不是"直接退进程"，而是先冻结 CSP 目标（保持位置），再由会话 Dispose
    /// 走受控下线（DisableOperation → DisableVoltage）并断总线；这样不会出现"中途退进程留下使能的伺服"。
    /// </summary>
    internal static class Program
    {
        [STAThread]
        internal static int Main(string[] args)
        {
            // --ui-audit 先于 CLI 解析短路：CLI 把未知开关当参数错（退出码 2），
            // 而自检只读界面树，不需要总线、不需要真实配置（样例配置即可）。
            if (HasFlag(args, "--ui-audit"))
                return RunUiAudit(args);

            CliArguments parsed;
            string argumentError;
            if (!CliArguments.TryParse(args, out parsed, out argumentError))
            {
                EnsureCliConsole();
                WritePlainError("invalid_arguments", argumentError);
                return ExitCodes.InvalidArguments;
            }

            // --help / --version 必须在配置定位之前短路：没有 tool_changer.json 也要能问用法。
            bool wantsHelp = parsed.Help || parsed.Version;
            if (wantsHelp || parsed.CliMode)
                EnsureCliConsole();
            if (parsed.Help)
            {
                Console.Out.WriteLine(CliArguments.BuildHelpText());
                return ExitCodes.Ok;
            }
            if (parsed.Version)
            {
                Console.Out.WriteLine(CliArguments.BuildVersionText());
                return ExitCodes.Ok;
            }

            InstallStartupExceptionHandlers();

            // ---- 配置定位 ----
            string configPath;
            string locateError;
            if (!TryResolveConfigPath(parsed.ConfigPath, out configPath, out locateError))
                return FailStartup(parsed.GuiMode, "config_missing", locateError, ExitCodes.ConfigMissing);

            // ---- 形状校验：不认识的键必须拒载 ----
            string shapeError;
            bool unknownKey;
            if (!ConfigShape.TryValidate(configPath, out shapeError, out unknownKey))
            {
                return FailStartup(parsed.GuiMode, unknownKey ? "config_unknown_key" : "config_invalid",
                    shapeError, unknownKey ? ExitCodes.ConfigUnknownKey : ExitCodes.ConfigInvalid);
            }

            // ---- 语义校验：ToolChangerConfig 一次性整体校验，任一项不合法整体拒载 ----
            ToolChangerConfig config;
            string configError;
            if (!ToolChangerConfig.TryLoad(configPath, out config, out configError))
                return FailStartup(parsed.GuiMode, "config_invalid", configError, ExitCodes.ConfigInvalid);

            // --deni 是覆盖入口：不给就用配置里的 deni（相对配置文件目录解析，已在 TryLoad 里做完）。
            string deniOverride = string.IsNullOrWhiteSpace(parsed.DeniPath) ? null : Path.GetFullPath(parsed.DeniPath);
            string nicOverride = string.IsNullOrWhiteSpace(parsed.NicName) ? null : parsed.NicName.Trim();

            using (var log = new DiagnosticLog(parsed.LogPath))
            using (var session = new ToolChangerSession(config, deniOverride, nicOverride, log))
            {
                CliRunner runner = null;
                var output = new CliOutput(parsed.Json);

                // Ctrl+C：先冻结 CSP 目标（保持位置），再让命令循环退出，最终由 using 走受控下线。
                ConsoleCancelEventHandler cancelHandler = (sender, e) =>
                {
                    e.Cancel = true;
                    try
                    {
                        string holdError;
                        session.ArmHold("Ctrl+C 安全收尾", out holdError);
                    }
                    catch (Exception ex) { Debug.WriteLine("Ctrl+C 保持位置失败: " + ex.GetType().Name + ": " + ex.Message); }
                    if (runner != null) runner.OnCancelKeyPress();
                };
                Console.CancelKeyPress += cancelHandler;
                try
                {
                    if (parsed.GuiMode)
                    {
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        Application.Run(new Ui.MainForm(session));
                        return ExitCodes.Ok;
                    }

                    runner = new CliRunner(session, output, log);
                    if (parsed.CommandTokens.Count > 0)
                        return runner.RunOneShot(parsed.CommandTokens.ToArray());

                    if (!string.IsNullOrEmpty(parsed.ScriptPath))
                    {
                        string[] lines = ReadScript(parsed.ScriptPath, output);
                        if (lines == null) return ExitCodes.ConfigInvalid;
                        return runner.RunScript(lines);
                    }

                    return runner.RunRepl();
                }
                finally
                {
                    Console.CancelKeyPress -= cancelHandler;
                    // session / log 由 using 释放：Disconnect 会停轨迹、受控下线、断总线。
                }
            }
        }

        // =====================================================================
        // 界面自检（--ui-audit）
        // =====================================================================

        private static bool HasFlag(string[] args, string flag)
        {
            if (args == null)
                return false;
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// 只读界面树做布局自检：用真实配置（缺省回退样例配置）组装一个**不连接总线**的会话，
        /// 把窗体显示并完成一次布局，再读实际宽高。输出最后一行 RESULT: PASS/FAIL，退出码 0/1。
        /// </summary>
        private static int RunUiAudit(string[] args)
        {
            EnsureCliConsole();
            try
            {
                string configError;
                string configPath = ResolveAuditConfigPath(args, out configError);
                if (configPath == null)
                {
                    Console.WriteLine("自检配置不可用：" + configError);
                    Console.WriteLine("RESULT: FAIL（无可用配置）");
                    return ExitCodes.ConfigMissing;
                }

                ToolChangerConfig config;
                string loadError;
                if (!ToolChangerConfig.TryLoad(configPath, out config, out loadError))
                {
                    Console.WriteLine("自检配置加载失败：" + loadError);
                    Console.WriteLine("RESULT: FAIL（配置非法）");
                    return ExitCodes.ConfigInvalid;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (var log = new DiagnosticLog(null))
                using (var session = new ToolChangerSession(config, null, null, log))
                using (var form = new Ui.MainForm(session))
                {
                    form.CreateControl();
                    form.Show();
                    Application.DoEvents();
                    form.PerformLayout();
                    Application.DoEvents();

                    string report = form.RunLayoutAudit();
                    Console.WriteLine(report);
                    return report.TrimEnd().EndsWith("RESULT: PASS", StringComparison.Ordinal) ? ExitCodes.Ok : ExitCodes.General;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("界面自检异常：" + ToolChangerConfig.Describe(ex));
                Console.WriteLine("RESULT: FAIL（自检异常）");
                return ExitCodes.General;
            }
            finally
            {
                Console.Out.Flush();
            }
        }

        /// <summary>自检配置：--config 指定优先，其次 exe 同级 tool_changer.json，最后回退样例配置。</summary>
        private static string ResolveAuditConfigPath(string[] args, out string error)
        {
            error = null;
            string explicitPath = null;
            if (args != null)
            {
                for (int i = 0; i + 1 < args.Length; i++)
                {
                    if (string.Equals(args[i], "--config", StringComparison.Ordinal))
                    {
                        explicitPath = args[i + 1];
                        break;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                error = File.Exists(explicitPath) ? null : ("--config 指定的文件不存在：" + explicitPath);
                return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
            }

            string defaultPath = ToolChangerConfig.DefaultPath;
            if (File.Exists(defaultPath))
                return defaultPath;

            string samplePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? string.Empty,
                ToolChangerConfig.SampleFileName);
            if (File.Exists(samplePath))
            {
                error = "未找到 " + ToolChangerConfig.DefaultFileName + "，自检使用样例配置 " +
                    ToolChangerConfig.SampleFileName + "（占位身份，不连接总线）。";
                return samplePath;
            }

            error = "既没有 " + defaultPath + " 也没有 " + samplePath + "。";
            return null;
        }

        // =====================================================================
        // 配置定位
        // =====================================================================

        /// <summary>
        /// 配置路径：--config 优先，否则 exe 同级 tool_changer.json。
        /// <b>不</b>自动退到 tool_changer.sample.json —— 样例里是占位身份与占位 VID/PID，
        /// 拿它连真机会把陌生模块当成已登记型号放行，工具快换场景绝不允许。
        /// </summary>
        private static bool TryResolveConfigPath(string explicitPath, out string path, out string error)
        {
            path = null;
            error = null;
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                try { path = Path.GetFullPath(explicitPath); }
                catch (Exception ex)
                {
                    error = "--config 路径非法：" + explicitPath + "（" + ex.GetType().Name + ": " + ex.Message + "）";
                    return false;
                }
            }
            else
            {
                path = ToolChangerConfig.DefaultPath;
            }

            if (File.Exists(path)) return true;

            error = "配置文件不存在：" + path
                + "\n请把同目录的 " + ToolChangerConfig.SampleFileName + " 复制为 "
                + ToolChangerConfig.DefaultFileName + " 后按现场填写（槽位映射、模块 VID/PID、PDO 字节数）。"
                + "\n注意：直接用样例连真机是不安全的，样例里是占位身份。";
            return false;
        }

        private static string[] ReadScript(string scriptPath, CliOutput output)
        {
            try
            {
                string full = Path.GetFullPath(scriptPath);
                if (!File.Exists(full))
                {
                    output.Error("config_invalid", "脚本文件不存在：" + full, ExitCodes.ConfigInvalid);
                    return null;
                }
                return File.ReadAllLines(full, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                output.Error("config_invalid", "脚本文件读失败：" + ex.GetType().Name + ": " + ex.Message,
                    ExitCodes.ConfigInvalid);
                return null;
            }
        }

        // =====================================================================
        // 启动期异常与错误输出
        // =====================================================================

        private static void InstallStartupExceptionHandlers()
        {
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            }
            catch (InvalidOperationException ex)
            {
                Debug.WriteLine("未处理异常模式设置失败: " + ex.GetType().Name + ": " + ex.Message);
            }
            Application.ThreadException += (sender, e) =>
            {
                Exception ex = e != null ? e.Exception : null;
                WritePlainError("ui_thread_exception", ToolChangerConfig.Describe(ex));
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                Exception ex = e != null ? e.ExceptionObject as Exception : null;
                WritePlainError("unhandled_exception", ToolChangerConfig.Describe(ex));
            };
        }

        private static void WritePlainError(string code, string message)
        {
            try { Console.Error.WriteLine("! error  " + code + "  " + (message ?? string.Empty)); }
            catch (Exception ex) { Debug.WriteLine("stderr 写失败: " + ex.GetType().Name + ": " + ex.Message); }
        }

        /// <summary>
        /// 启动失败收口：CLI 靠 stderr + 退出码，GUI 必须弹窗说明原因 —— 双击启动失败绝不静默闪退，
        /// 现场看不到"为什么起不来"比"起不来"更危险。
        /// </summary>
        private static int FailStartup(bool guiMode, string code, string message, int exitCode)
        {
            WritePlainError(code, message);
            if (!guiMode) return exitCode;
            try
            {
                MessageBox.Show(message ?? string.Empty, "机器人末端工具快换 · 启动失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("启动错误弹窗失败: " + ex.GetType().Name + ": " + ex.Message);
            }
            return exitCode;
        }

        // =====================================================================
        // 控制台挂接
        // =====================================================================

        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        /// <summary>
        /// exe 是 WinExe，不挂控制台就没有 stdout，管道/脚本也抓不到输出。
        /// 已在控制台里启动时挂父控制台（不弹新窗），否则自己分配一个。
        /// </summary>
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
                var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                Console.SetOut(stdout);
                Console.SetError(stderr);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("CLI 标准流初始化失败: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }
}
