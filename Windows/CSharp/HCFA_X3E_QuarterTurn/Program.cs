using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 通用伺服启动入口。无参数 / --gui 进 WinForms；--hil-auto 为可选验收；
    /// --hil-export-deni 无头导出 DENI。轨迹 250ms / 100ms 不在本文件。
    /// </summary>
    internal static class Program
    {
        private const int HEARTBEAT_INTERVAL_MS = 250;
        private const int ARGUMENT_ERROR_EXIT_CODE = 2;
        private const int ACTIVATION_ERROR_EXIT_CODE = 3;

        [STAThread]
        internal static int Main(string[] args)
        {
            DpiLock.Apply();
            InstallStartupExceptionHandlers();
            Thread.CurrentThread.Priority = ThreadPriority.Normal;

            // --ui-audit：只读界面树做程序化自检，不需要总线 / DENI，供开发与测试机复跑。
            if (args != null && args.Length == 1 &&
                string.Equals(args[0], "--ui-audit", StringComparison.Ordinal))
            {
                EnsureCliConsole();
                return RunUiAudit();
            }
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal;
                if (Process.GetCurrentProcess().PriorityClass != ProcessPriorityClass.Normal)
                {
                    WriteStructuredError("priority_verification_failed", "进程优先级未保持为 Normal。", "startup", null);
                    return ShowGuiStartupFailureAndRunLocked(
                        "priority_verification_failed",
                        "startup",
                        "进程优先级未保持为 Normal。",
                        args);
                }
            }
            catch (Exception ex)
            {
                WriteStructuredError("priority_setup_failed", ex.GetType().Name, "startup", ex);
                return ShowGuiStartupFailureAndRunLocked(
                    "priority_setup_failed",
                    "startup",
                    ex.GetType().Name + ": " + ex.Message,
                    args);
            }

            if (args != null && args.Length == 1 &&
                (string.Equals(args[0], "--auto-connect", StringComparison.Ordinal) ||
                 string.Equals(args[0], "--auto-test", StringComparison.Ordinal)))
            {
                HilRunOptions autoOptions;
                string autoError;
                if (!TryLoadSampleGuiOptions(out autoOptions, out autoError) ||
                    string.IsNullOrWhiteSpace(autoOptions.ConfigPath))
                {
                    WriteAutoConnectResultFile("FAIL", autoError ?? "未找到现场 DENI");
                    return ARGUMENT_ERROR_EXIT_CODE;
                }
                autoOptions.AutoConnect = true;
                autoOptions.AutoTest = string.Equals(args[0], "--auto-test", StringComparison.Ordinal);
                if (autoOptions.AutoTest && autoOptions.MotionSoakSeconds <= 0)
                    autoOptions.MotionSoakSeconds = 20; /* 250ms 转 1/4 再停 100ms，350ms/拍，1.4s/圈；20s ≈ 14 圈 */
                return RunGui(autoOptions);
            }

            if (args == null || args.Length == 0)
            {
                HilRunOptions sampleOptions;
                string sampleError;
                TryLoadSampleGuiOptions(out sampleOptions, out sampleError);
                return RunGui(sampleOptions);
            }

            // --gui 纯 WinForms，不弹控制台。仅 --hil-auto / --hil-export-deni 挂控制台。
            if (string.Equals(args[0], "--hil-export-deni", StringComparison.Ordinal) ||
                string.Equals(args[0], "--hil-auto", StringComparison.Ordinal))
                EnsureCliConsole();

            // 无头导出：独立参数与运行路径，不改变 --gui / --hil-auto / 无参数 GUI。
            if (string.Equals(args[0], "--hil-export-deni", StringComparison.Ordinal))
                return RunHilExportDeni(args);

            bool guiMode = string.Equals(args[0], "--gui", StringComparison.Ordinal);
            bool hilMode = string.Equals(args[0], "--hil-auto", StringComparison.Ordinal);
            HilRunOptions options = null;
            string error = null;
            if ((!guiMode && !hilMode) ||
                !TryParseRunArguments(args, hilMode, out options, out error))
            {
                if (string.IsNullOrWhiteSpace(error))
                    error = "仅支持无参数 GUI、--gui、--hil-auto 或 --ui-audit。";
                WriteStructuredError("invalid_arguments", error, "argument_validation", null);
                return ARGUMENT_ERROR_EXIT_CODE;
            }

            WriteRunConfiguration(options, guiMode ? "gui" : "hil-auto");
            if (guiMode)
                return options.SampleGui ? RunGui(options) : RunBoundGui(options);
            return RunHilAfterPreflight(options);
        }

        private static int RunBoundGui(HilRunOptions options)
        {
            if (!HilRunner.TryInitializeMachineIdentityPreflight(
                options,
                out HilMachineIdentityEvidence machineIdentity,
                out string preflightCode,
                out string preflightStage,
                out string preflightError))
            {
                WriteStructuredError(preflightCode, preflightError, preflightStage, null);
                WriteStartupCrashLog(preflightCode, preflightStage, preflightError);
                if (options != null && options.AutoConnect)
                {
                    WriteAutoConnectResultFile("FAIL",
                        "preflight code=" + (preflightCode ?? string.Empty) +
                        " stage=" + (preflightStage ?? string.Empty) + " " +
                        (preflightError ?? string.Empty));
                    return ARGUMENT_ERROR_EXIT_CODE;
                }
                ShowStartupError(
                    "HCFA 身份预检失败",
                    "双击不会再静默退出。预检未通过，窗口按只读锁定打开。\r\n\r\n" +
                    "code: " + (preflightCode ?? string.Empty) + "\r\n" +
                    "stage: " + (preflightStage ?? string.Empty) + "\r\n" +
                    (preflightError ?? string.Empty));
                return RunGui(null);
            }
            Debug.WriteLine(machineIdentity.ToStructuredJson("preflight_passed"));
            return RunGui(options);
        }

        private static int RunHilAfterPreflight(HilRunOptions options)
        {
            if (!HilRunner.TryInitializeMachineIdentityPreflight(
                options,
                out HilMachineIdentityEvidence machineIdentity,
                out string preflightCode,
                out string preflightStage,
                out string preflightError))
            {
                WriteStructuredError(preflightCode, preflightError, preflightStage, null);
                return ARGUMENT_ERROR_EXIT_CODE;
            }
            Console.Out.WriteLine(machineIdentity.ToStructuredJson("preflight_passed"));
            return RunHil(options);
        }

        private static int RunGui(HilRunOptions options)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(options));
            return 0;
        }

        /// <summary>
        /// 程序化界面自检（无总线 / 无 DENI）：构造主窗体 → 跑布局自检 → 打印报告。
        /// 只读界面树和内存数据，不截图；退出码 0 = 自检 PASS。
        /// </summary>
        private static int RunUiAudit()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var form = new MainForm())
                {
                    // 不显示窗口也要把句柄与布局跑起来，才能拿到卡片的真实宽高。
                    form.CreateControl();
                    form.Show();
                    Application.DoEvents();
                    form.PerformLayout();
                    Application.DoEvents();

                    string report = form.RunLayoutAudit();
                    Console.WriteLine(report);
                    bool pass = report.IndexOf("RESULT: PASS", StringComparison.Ordinal) >= 0;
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

        private static int RunHil(HilRunOptions options)
        {
            if (options.ActivateSdk &&
                !SdkAutoActivation.TryActivateExplicitTestEnvironment(true, out _))
            {
                WriteStructuredError("sdk_activation_failed", "SDK 显式激活失败。", "sdk_activation", null);
                return ACTIVATION_ERROR_EXIT_CODE;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            long heartbeat = 0;
            int exitCode = 1;
            Exception workerException = null;
            using (var hilCancellation =
                new CancellationTokenSource())
            using (var completed =
                new ManualResetEventSlim(false))
            using (var heartbeatTimer = new System.Windows.Forms.Timer { Interval = HEARTBEAT_INTERVAL_MS })
            {
                ConsoleCancelEventHandler cancelHandler =
                    (sender, eventArgs) =>
                    {
                        eventArgs.Cancel = true;
                        try
                        {
                            hilCancellation.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // HIL owner 已完成 teardown。
                        }
                    };
                Console.CancelKeyPress += cancelHandler;
                heartbeatTimer.Tick += (sender, eventArgs) => Interlocked.Increment(ref heartbeat);

                var worker = new Thread(() =>
                {
                    try
                    {
                        exitCode = HilRunner.Run(
                            options,
                            () => Interlocked.Read(
                                ref heartbeat),
                            hilCancellation.Token);
                    }
                    catch (Exception ex)
                    {
                        workerException = ex;
                    }
                    finally
                    {
                        completed.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "HCFA-X3E-HIL",
                    Priority = ThreadPriority.Normal
                };

                heartbeatTimer.Tick += (sender, eventArgs) =>
                {
                    if (completed.IsSet)
                        Application.ExitThread();
                };

                try
                {
                    heartbeatTimer.Start();
                    worker.Start();
                    Application.Run(
                        new ApplicationContext());
                    heartbeatTimer.Stop();
                    worker.Join();
                }
                finally
                {
                    Console.CancelKeyPress -=
                        cancelHandler;
                }
            }

            if (workerException != null)
            {
                WriteStructuredError(
                    "hil_unhandled_exception",
                    workerException.GetType().Name + ": " + workerException.Message,
                    "hil_execution configPath=" + options.ConfigPath +
                    " soakSeconds=" + options.SoakSeconds.ToString(CultureInfo.InvariantCulture) +
                    " enableNoMotion=" + options.EnableNoMotion.ToString().ToLowerInvariant() +
                    " quarterTurn=" + options.QuarterTurn.ToString().ToLowerInvariant() +
                    " activateSdk=" + options.ActivateSdk.ToString().ToLowerInvariant(),
                    workerException);
                return 1;
            }

            return exitCode;
        }

        /// <summary>
        /// --hil-export-deni 无头导出：无 WinForms 消息泵，用 Timer 做 heartbeat
        ///（与 --hil-auto 同语义）。退出码：0 成功，1 失败，130 取消，2 参数错误，3 激活失败。
        /// </summary>
        private static int RunHilExportDeni(string[] args)
        {
            HilRunOptions options;
            string outputPath;
            string error;
            if (!TryParseExportRunArguments(args, out options, out outputPath, out error))
            {
                WriteStructuredError("invalid_arguments", error, "argument_validation", null);
                return ARGUMENT_ERROR_EXIT_CODE;
            }

            WriteExportConfiguration(options, outputPath);
            if (!HilRunner.TryInitializeMachineIdentityPreflight(
                options,
                out HilMachineIdentityEvidence machineIdentity,
                out string preflightCode,
                out string preflightStage,
                out string preflightError))
            {
                WriteStructuredError(preflightCode, preflightError, preflightStage, null);
                return ARGUMENT_ERROR_EXIT_CODE;
            }
            Console.Out.WriteLine(machineIdentity.ToStructuredJson("preflight_passed"));

            if (options.ActivateSdk &&
                !SdkAutoActivation.TryActivateExplicitTestEnvironment(true, out _))
            {
                WriteStructuredError("sdk_activation_failed", "SDK 显式激活失败。", "sdk_activation", null);
                return ACTIVATION_ERROR_EXIT_CODE;
            }

            long heartbeat = 0;
            int exitCode = 1;
            Exception workerException = null;
            using (var cancellation = new CancellationTokenSource())
            using (var completed = new ManualResetEventSlim(false))
            using (var heartbeatTimer = new System.Threading.Timer(
                _ => Interlocked.Increment(ref heartbeat), null, Timeout.Infinite, Timeout.Infinite))
            {
                ConsoleCancelEventHandler cancelHandler =
                    (sender, eventArgs) =>
                    {
                        eventArgs.Cancel = true;
                        try
                        {
                            cancellation.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // 导出 owner 已完成 teardown。
                        }
                    };
                Console.CancelKeyPress += cancelHandler;
                heartbeatTimer.Change(HEARTBEAT_INTERVAL_MS, HEARTBEAT_INTERVAL_MS);

                var worker = new Thread(() =>
                {
                    try
                    {
                        exitCode = HilRunner.RunDeniExport(
                            options,
                            outputPath,
                            () => Interlocked.Read(ref heartbeat),
                            cancellation.Token);
                    }
                    catch (Exception ex)
                    {
                        workerException = ex;
                    }
                    finally
                    {
                        completed.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "HCFA-X3E-DENI-EXPORT",
                    Priority = ThreadPriority.Normal
                };
                worker.Start();

                try
                {
                    worker.Join();
                }
                finally
                {
                    Console.CancelKeyPress -= cancelHandler;
                    heartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
                }
            }

            if (workerException != null)
            {
                WriteStructuredError(
                    "hil_export_unhandled_exception",
                    workerException.GetType().Name + ": " + workerException.Message,
                    "hil_export configPath=" + options.ConfigPath +
                    " outputPath=" + outputPath,
                    workerException);
                Console.Error.WriteLine("DENI 导出失败 (未处理异常): " +
                    workerException.GetType().Name + ": " + workerException.Message);
                return 1;
            }

            return exitCode;
        }

        /// <summary>
        /// --hil-export-deni 参数：--config 必填（以该 .deni 为模板，按主站实读校正）；
        /// --out 可选，默认 &lt;config 文件名&gt;.exported。soak / 使能 / 运动参数不适用。
        /// </summary>
        private static bool TryParseExportRunArguments(
            string[] args,
            out HilRunOptions options,
            out string outputPath,
            out string error)
        {
            options = null;
            outputPath = null;
            error = string.Empty;
            const string expectedMode = "--hil-export-deni";
            if (!string.Equals(args[0], expectedMode, StringComparison.Ordinal))
            {
                error = "启动模式必须精确为 " + expectedMode + "。";
                return false;
            }

            string configPath = null;
            string nicName = null;
            string outPath = null;
            bool activateSdk = false;
            string expectedCoreSha256 = null;
            string expectedDriverSha256 = null;

            for (int index = 1; index < args.Length; index++)
            {
                string argument = args[index];
                switch (argument)
                {
                    case "--config":
                        if (!TryReadSingleValue(args, ref index, argument, ref configPath, out error))
                            return false;
                        break;
                    case "--nic":
                        if (!TryReadSingleValue(args, ref index, argument, ref nicName, out error))
                            return false;
                        break;
                    case "--out":
                        if (!TryReadSingleValue(args, ref index, argument, ref outPath, out error))
                            return false;
                        break;
                    case "--activate-sdk":
                        if (activateSdk)
                        {
                            error = "参数 --activate-sdk 不得重复。";
                            return false;
                        }

                        activateSdk = true;
                        break;
                    case "--expected-core-sha256":
                        if (!TryReadSingleValue(args, ref index, argument, ref expectedCoreSha256, out error))
                            return false;
                        if (!RuntimeBinaryIdentity.TryNormalizeSha256(expectedCoreSha256, out string normalizedCoreSha256))
                        {
                            error = "--expected-core-sha256 必须是精确的 64 位十六进制 SHA256。";
                            return false;
                        }
                        expectedCoreSha256 = normalizedCoreSha256;
                        break;
                    case "--expected-driver-sha256":
                        if (!TryReadSingleValue(args, ref index, argument, ref expectedDriverSha256, out error))
                            return false;
                        if (!RuntimeBinaryIdentity.TryNormalizeSha256(expectedDriverSha256, out string normalizedDriverSha256))
                        {
                            error = "--expected-driver-sha256 必须是精确的 64 位十六进制 SHA256。";
                            return false;
                        }
                        expectedDriverSha256 = normalizedDriverSha256;
                        break;
                    case "--soak-seconds":
                        error = "--soak-seconds 不适用于 --hil-export-deni (导出模式不做 soak)。";
                        return false;
                    case "--enable-no-motion":
                        error = "--enable-no-motion 不适用于 --hil-export-deni (导出模式不使能电机)。";
                        return false;
                    case "--quarter-turn":
                        error = "--quarter-turn 不适用于 --hil-export-deni (导出模式不运动)。";
                        return false;
                    default:
                        error = "未知 " + expectedMode + " 参数: " + argument;
                        return false;
                }
            }

            if (string.IsNullOrWhiteSpace(configPath))
            {
                error = expectedMode + " 必须提供 --config <path>；导出以该已验收 config.deni 为模板并从主站实读状态校正。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedCoreSha256))
            {
                error = expectedMode + " 必须提供 --expected-core-sha256 <SHA256>，禁止运行未绑定 Core 的导出。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedDriverSha256))
            {
                error = expectedMode + " 必须提供 --expected-driver-sha256 <SHA256>，禁止运行未绑定 ETH driver 的导出。";
                return false;
            }

            try
            {
                configPath = Path.GetFullPath(configPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                       ex is PathTooLongException)
            {
                error = "--config 路径无效: " + ex.Message;
                return false;
            }

            if (!File.Exists(configPath))
            {
                error = "--config 文件不存在: " + configPath;
                return false;
            }

            if (!string.Equals(Path.GetExtension(configPath), ".deni", StringComparison.OrdinalIgnoreCase))
            {
                error = "--config 必须指向 .deni 文件。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(outPath))
            {
                outputPath = Path.Combine(Path.GetDirectoryName(configPath), Path.GetFileName(configPath) + ".exported");
            }
            else
            {
                try
                {
                    outputPath = Path.GetFullPath(outPath);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                           ex is PathTooLongException)
                {
                    error = "--out 路径无效: " + ex.Message;
                    return false;
                }

                if (string.Equals(configPath, outputPath, StringComparison.OrdinalIgnoreCase))
                {
                    error = "--out 不得指向 --config 源文件本身；导出绝不覆盖配置真相源。";
                    return false;
                }
            }

            options = new HilRunOptions
            {
                ConfigPath = configPath,
                NicName = nicName,
                SoakSeconds = 1200,
                EnableNoMotion = false,
                ActivateSdk = activateSdk,
                ExpectedCoreSha256 = expectedCoreSha256,
                ExpectedDriverSha256 = expectedDriverSha256
            };
            return true;
        }

        private static void WriteExportConfiguration(HilRunOptions options, string outputPath)
        {
            Console.Out.WriteLine(
                "{\"status\":\"starting\",\"mode\":\"hil-export-deni\"" +
                ",\"configPath\":\"" + EscapeJson(options.ConfigPath) +
                "\",\"outputPath\":\"" + EscapeJson(outputPath) +
                "\",\"nicProofOnly\":" + (!string.IsNullOrWhiteSpace(options.NicName)).ToString().ToLowerInvariant() +
                ",\"activateSdk\":" + options.ActivateSdk.ToString().ToLowerInvariant() +
                ",\"expectedCoreSha256\":\"" + EscapeJson(options.ExpectedCoreSha256) +
                "\",\"expectedDriverSha256\":\"" + EscapeJson(options.ExpectedDriverSha256) + "\"}");
        }

        private static bool TryParseRunArguments(
            string[] args,
            bool hilMode,
            out HilRunOptions options,
            out string error)
        {
            options = null;
            error = string.Empty;
            string expectedMode = hilMode ? "--hil-auto" : "--gui";
            if (!string.Equals(args[0], expectedMode, StringComparison.Ordinal))
            {
                error = "启动模式必须精确为 " + expectedMode + "。";
                return false;
            }

            string configPath = null;
            string nicName = null;
            int? soakSeconds = 1200;
            bool soakSpecified = false;
            bool enableNoMotion = false;
            bool quarterTurn = false;
            bool activateSdk = false;
            bool dcSync0 = false;
            bool motionSoak = false;
            int? motionSoakSeconds = null;
            string expectedCoreSha256 = null;
            string expectedDriverSha256 = null;

            for (int index = 1; index < args.Length; index++)
            {
                string argument = args[index];
                switch (argument)
                {
                    case "--config":
                        if (!TryReadSingleValue(args, ref index, argument, ref configPath, out error))
                            return false;
                        break;
                    case "--nic":
                        if (!TryReadSingleValue(args, ref index, argument, ref nicName, out error))
                            return false;
                        break;
                    case "--soak-seconds":
                        if (!hilMode)
                        {
                            error = "--soak-seconds 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (soakSpecified)
                        {
                            error = "参数 --soak-seconds 不得重复。";
                            return false;
                        }
                        string soakText = null;
                        if (!TryReadSingleValue(args, ref index, argument, ref soakText, out error))
                            return false;
                        if (!int.TryParse(soakText, NumberStyles.None, CultureInfo.InvariantCulture,
                                out int parsedSoakSeconds) || parsedSoakSeconds <= 0)
                        {
                            error = "--soak-seconds 必须是大于 0 的十进制整数。";
                            return false;
                        }

                        if (parsedSoakSeconds < 1200)
                        {
                            error = "--soak-seconds 最小值为 1200。";
                            return false;
                        }
                        soakSeconds = parsedSoakSeconds;
                        soakSpecified = true;
                        break;
                    case "--enable-no-motion":
                        if (!hilMode)
                        {
                            error = "--enable-no-motion 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (enableNoMotion)
                        {
                            error = "参数 --enable-no-motion 不得重复。";
                            return false;
                        }

                        enableNoMotion = true;
                        break;
                    case "--quarter-turn":
                        if (!hilMode)
                        {
                            error = "--quarter-turn 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (quarterTurn)
                        {
                            error = "参数 --quarter-turn 不得重复。";
                            return false;
                        }

                        quarterTurn = true;
                        break;
                    case "--dc-sync0":
                        // 显式 DC：DcSynchron + SYNC0，周期取 DENI CycleTime，不写死。
                        if (!hilMode)
                        {
                            error = "--dc-sync0 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (dcSync0)
                        {
                            error = "参数 --dc-sync0 不得重复。";
                            return false;
                        }

                        dcSync0 = true;
                        break;
                    case "--motion-soak":
                        if (!hilMode)
                        {
                            error = "--motion-soak 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (motionSoak)
                        {
                            error = "参数 --motion-soak 不得重复。";
                            return false;
                        }

                        motionSoak = true;
                        break;
                    case "--motion-soak-seconds":
                        if (!hilMode)
                        {
                            error = "--motion-soak-seconds 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (motionSoakSeconds.HasValue)
                        {
                            error = "参数 --motion-soak-seconds 不得重复。";
                            return false;
                        }
                        string motionSoakText = null;
                        if (!TryReadSingleValue(args, ref index, argument, ref motionSoakText, out error))
                            return false;
                        if (!int.TryParse(motionSoakText, NumberStyles.None, CultureInfo.InvariantCulture,
                                out int parsedMotionSoakSeconds) || parsedMotionSoakSeconds <= 0)
                        {
                            error = "--motion-soak-seconds 必须是大于 0 的十进制整数。";
                            return false;
                        }
                        motionSoakSeconds = parsedMotionSoakSeconds;
                        break;
                    case "--activate-sdk":
                        if (!hilMode)
                        {
                            error = "--activate-sdk 仅允许用于 --hil-auto。";
                            return false;
                        }
                        if (activateSdk)
                        {
                            error = "参数 --activate-sdk 不得重复。";
                            return false;
                        }

                        activateSdk = true;
                        break;
                    case "--expected-core-sha256":
                        if (!TryReadSingleValue(args, ref index, argument, ref expectedCoreSha256, out error))
                            return false;
                        if (!RuntimeBinaryIdentity.TryNormalizeSha256(expectedCoreSha256, out string normalizedCoreSha256))
                        {
                            error = "--expected-core-sha256 必须是精确的 64 位十六进制 SHA256。";
                            return false;
                        }
                        expectedCoreSha256 = normalizedCoreSha256;
                        break;
                    case "--expected-driver-sha256":
                        if (!TryReadSingleValue(args, ref index, argument, ref expectedDriverSha256, out error))
                            return false;
                        if (!RuntimeBinaryIdentity.TryNormalizeSha256(expectedDriverSha256, out string normalizedDriverSha256))
                        {
                            error = "--expected-driver-sha256 必须是精确的 64 位十六进制 SHA256。";
                            return false;
                        }
                        expectedDriverSha256 = normalizedDriverSha256;
                        break;
                    default:
                        error = "未知 " + expectedMode + " 参数: " + argument;
                        return false;
                }
            }

            if (string.IsNullOrWhiteSpace(configPath))
            {
                if (hilMode)
                {
                    error = "HIL 模式必须提供 --config <path>；网卡来自 DENI，--nic 仅用于只读 exact name+MAC 身份证明，不改变 SDK 构建路径。";
                    return false;
                }
            }

            bool hasCoreSha = !string.IsNullOrWhiteSpace(expectedCoreSha256);
            bool hasDriverSha = !string.IsNullOrWhiteSpace(expectedDriverSha256);
            if (hilMode)
            {
                if (!hasCoreSha)
                {
                    error = expectedMode + " 必须提供 --expected-core-sha256 <SHA256>，禁止运行未绑定 Core 的测试。";
                    return false;
                }
                if (!hasDriverSha)
                {
                    error = expectedMode + " 必须提供 --expected-driver-sha256 <SHA256>，禁止运行未绑定 ETH driver 的测试。";
                    return false;
                }
            }
            else if (hasCoreSha != hasDriverSha)
            {
                error = "--gui 要么两个 SHA 都不带（开源演示），要么 Core 与驱动 SHA 成对提供。不要只给其中一个。";
                return false;
            }

            if (quarterTurn && enableNoMotion)
            {
                error = "--quarter-turn 与 --enable-no-motion 互斥。";
                return false;
            }

            if (motionSoak && enableNoMotion)
            {
                error = "--motion-soak 与 --enable-no-motion 互斥。";
                return false;
            }

            if (quarterTurn && soakSpecified)
            {
                error = "--quarter-turn 与 --soak-seconds 互斥。";
                return false;
            }

            if (motionSoak && soakSpecified)
            {
                error = "--motion-soak 与 --soak-seconds 互斥；持续运动用 --motion-soak-seconds。";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(configPath))
            {
                try
                {
                    configPath = Path.GetFullPath(configPath);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                           ex is PathTooLongException)
                {
                    error = "--config 路径无效: " + ex.Message;
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(configPath))
            {
                if (!File.Exists(configPath))
                {
                    error = "--config 文件不存在: " + configPath;
                    return false;
                }

                if (!string.Equals(Path.GetExtension(configPath), ".deni", StringComparison.OrdinalIgnoreCase))
                {
                    error = "--config 必须指向 .deni 文件。";
                    return false;
                }
            }

            options = new HilRunOptions
            {
                ConfigPath = configPath,
                NicName = nicName,
                SoakSeconds = soakSeconds.Value,
                EnableNoMotion = enableNoMotion,
                QuarterTurn = quarterTurn,
                ActivateSdk = activateSdk,
                DcSync0 = dcSync0,
                MotionSoak = motionSoak || motionSoakSeconds.HasValue,
                MotionSoakSeconds = motionSoakSeconds ?? 120,
                ExpectedCoreSha256 = expectedCoreSha256,
                ExpectedDriverSha256 = expectedDriverSha256,
                SampleGui = !hilMode && !hasCoreSha
            };
            if (options.MotionSoak)
            {
                options.QuarterTurn = true;
                options.EnableNoMotion = false;
            }
            return true;
        }

        private static bool TryReadSingleValue(
            string[] args,
            ref int index,
            string optionName,
            ref string value,
            out string error)
        {
            if (value != null)
            {
                error = "参数 " + optionName + " 不得重复。";
                return false;
            }

            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                error = "参数 " + optionName + " 缺少值。";
                return false;
            }

            value = args[++index];
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// 无参数双击：只找现场 DENI，不读两份 .sha256。
        /// 找不到 DENI 也打开可操作窗，点连接时再提示放文件。
        /// </summary>
        private static bool TryLoadSampleGuiOptions(out HilRunOptions options, out string error)
        {
            error = string.Empty;
            options = new HilRunOptions { SampleGui = true };
            string baseDir;
            try
            {
                baseDir = AppDomain.CurrentDomain.BaseDirectory;
            }
            catch (Exception ex)
            {
                error = "无法解析程序目录: " + ex.Message;
                return false;
            }

            string deniPath;
            if (!TryFindUniqueDeni(baseDir, out deniPath, out error))
                return true;

            bool dcEnabled;
            string dcError;
            if (TryReadDeniDistributedClocksEnabled(deniPath, out dcEnabled, out dcError))
                options.DcSync0 = dcEnabled;

            options.ConfigPath = deniPath;
            error = string.Empty;
            return true;
        }

        private static bool TryFindUniqueDeni(string baseDir, out string deniPath, out string error)
        {
            deniPath = null;
            error = string.Empty;
            var found = new System.Collections.Generic.List<string>();
            string restore = Path.Combine(baseDir, "EtherCATRestore");
            if (Directory.Exists(restore))
            {
                foreach (string path in Directory.GetFiles(restore, "*.deni"))
                    found.Add(path);
            }
            if (found.Count == 0 && Directory.Exists(baseDir))
            {
                foreach (string path in Directory.GetFiles(baseDir, "*.deni"))
                    found.Add(path);
            }
            if (found.Count == 0)
            {
                error = "exe 旁 EtherCATRestore 或程序目录没有 .deni。";
                return false;
            }
            if (found.Count > 1)
            {
                string dcPreferred = null;
                int dcCount = 0;
                foreach (string path in found)
                {
                    if (string.Equals(Path.GetFileName(path), "config.dc.deni",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        dcPreferred = path;
                        dcCount++;
                    }
                }
                if (dcCount != 1)
                {
                    error = "找到多个 .deni，拒绝猜测。请只留 config.dc.deni（DC SYNC0）或单一 .deni。";
                    return false;
                }
                deniPath = Path.GetFullPath(dcPreferred);
                return true;
            }
            deniPath = Path.GetFullPath(found[0]);
            return true;
        }

        /// <summary>
        /// GUI 走 DC SYNC0。不覆盖原始 config.deni；缺 DC 副本时从 FreeRun 源生成 config.dc.deni。
        /// </summary>
        private static bool TryEnsureGuiDcDeni(string baseDir, ref string deniPath, out string error)
        {
            error = string.Empty;
            bool dcEnabled;
            string dcError;
            if (!TryReadDeniDistributedClocksEnabled(deniPath, out dcEnabled, out dcError))
            {
                error = dcError;
                return false;
            }
            if (dcEnabled)
                return true;

            string restore = Path.Combine(baseDir, "EtherCATRestore");
            string dcPath = Path.Combine(restore, "config.dc.deni");
            if (string.Equals(Path.GetFileName(deniPath), "config.dc.deni",
                StringComparison.OrdinalIgnoreCase))
            {
                error = "GUI 必须走 DC SYNC0，config.dc.deni 仍是 DistributedClocks disabled。";
                return false;
            }
            if (File.Exists(dcPath))
            {
                deniPath = Path.GetFullPath(dcPath);
                return true;
            }
            if (!Directory.Exists(restore))
            {
                error = "缺少 EtherCATRestore，无法生成 config.dc.deni。";
                return false;
            }
            if (!TryMaterializeDcDeni(deniPath, dcPath, out error))
                return false;
            deniPath = Path.GetFullPath(dcPath);
            return true;
        }

        // DC SYNC0 周期下限 125µs；抄 MasterConfig CycleTime，禁止写死 1ms。
        private const int MinDcCycleTimeNs = 125000;

        private static bool TryMaterializeDcDeni(string sourcePath, string dcPath, out string error)
        {
            error = string.Empty;
            try
            {
                string text = File.ReadAllText(sourcePath, new UTF8Encoding(true));
                if (text.Length > 0 && text[0] == '﻿')
                    text = text.Substring(1);

                int cycleTimeNs;
                if (!TryParseMasterCycleTimeNs(text, out cycleTimeNs, out error))
                    return false;
                if (cycleTimeNs < MinDcCycleTimeNs)
                {
                    error = "MasterConfig CycleTime 最短 125000ns，实际=" +
                        cycleTimeNs.ToString(CultureInfo.InvariantCulture) + "。";
                    return false;
                }

                string cycleText = cycleTimeNs.ToString(CultureInfo.InvariantCulture);
                text = text.Replace("DistributedClocks enabled=\"false\"",
                    "DistributedClocks enabled=\"true\"");
                text = text.Replace("DcCycleTime unit=\"ns\">0<",
                    "DcCycleTime unit=\"ns\">" + cycleText + "<");
                text = text.Replace("<CycleTime0>0</CycleTime0>",
                    "<CycleTime0>" + cycleText + "</CycleTime0>");
                text = text.Replace("<ns0:Sync0CycleNs>0</ns0:Sync0CycleNs>",
                    "<ns0:Sync0CycleNs>" + cycleText + "</ns0:Sync0CycleNs>");
                if (text.IndexOf("DistributedClocks enabled=\"true\"", StringComparison.Ordinal) < 0 ||
                    text.IndexOf("DcCycleTime unit=\"ns\">" + cycleText + "<", StringComparison.Ordinal) < 0 ||
                    text.IndexOf("<CycleTime0>" + cycleText + "</CycleTime0>", StringComparison.Ordinal) < 0 ||
                    text.IndexOf("<ns0:Sync0CycleNs>" + cycleText + "</ns0:Sync0CycleNs>", StringComparison.Ordinal) < 0)
                {
                    error = "无法从 FreeRun DENI 生成 DC SYNC0 副本（缺 DistributedClocks/DcCycleTime/CycleTime0/Sync0CycleNs，CycleTime=" +
                        cycleText + "）。";
                    return false;
                }
                File.WriteAllText(dcPath, text, new UTF8Encoding(true));
                return true;
            }
            catch (Exception ex)
            {
                error = "生成 config.dc.deni 失败: " + ex.GetType().Name + " " + ex.Message;
                return false;
            }
        }

        // 只认 MasterConfig 里 unit=ns 的 CycleTime，排除 DcCycleTime。
        private static bool TryParseMasterCycleTimeNs(string text, out int cycleTimeNs, out string error)
        {
            cycleTimeNs = 0;
            error = string.Empty;
            int masterIdx = text.IndexOf("MasterConfig", StringComparison.Ordinal);
            if (masterIdx < 0)
            {
                error = "DENI 缺少 MasterConfig，无法解析 CycleTime。";
                return false;
            }
            const string cycleMarker = "CycleTime unit=\"ns\">";
            int cycleIdx = -1;
            int searchFrom = masterIdx;
            while (searchFrom < text.Length)
            {
                int idx = text.IndexOf(cycleMarker, searchFrom, StringComparison.Ordinal);
                if (idx < 0)
                    break;
                if (idx >= 2 && text[idx - 2] == 'D' && text[idx - 1] == 'c')
                {
                    searchFrom = idx + cycleMarker.Length;
                    continue;
                }
                cycleIdx = idx;
                break;
            }
            if (cycleIdx < 0)
            {
                error = "MasterConfig 缺少 CycleTime unit=ns，实际=(缺失)。";
                return false;
            }
            int valueStart = cycleIdx + cycleMarker.Length;
            int valueEnd = text.IndexOf('<', valueStart);
            string rawCycle = (valueEnd <= valueStart)
                ? string.Empty
                : text.Substring(valueStart, valueEnd - valueStart).Trim();
            if (!int.TryParse(rawCycle, NumberStyles.None, CultureInfo.InvariantCulture, out cycleTimeNs) ||
                cycleTimeNs <= 0)
            {
                error = "MasterConfig CycleTime 不是十进制正整数，实际=" + rawCycle + "。";
                cycleTimeNs = 0;
                return false;
            }
            return true;
        }

        private static bool TryReadSha256Sidecar(string path, out string sha256, out string error)
        {
            sha256 = null;
            error = string.Empty;
            if (!File.Exists(path))
            {
                error = "缺少身份 sidecar: " + path;
                return false;
            }
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                error = "读取 " + path + " 失败: " + ex.Message;
                return false;
            }
            if (text == null)
                text = string.Empty;
            int newline = text.IndexOfAny(new[] { '\r', '\n' });
            if (newline >= 0)
                text = text.Substring(0, newline);
            text = text.Trim();
            if (!RuntimeBinaryIdentity.TryNormalizeSha256(text, out sha256))
            {
                error = path + " 不是精确 64 位十六进制 SHA256。";
                return false;
            }
            return true;
        }

        private static void InstallStartupExceptionHandlers()
        {
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            }
            catch (InvalidOperationException)
            {
            }
            Application.ThreadException += (sender, e) =>
            {
                Exception ex = e != null ? e.Exception : null;
                WriteStartupCrashLog(
                    "ui_thread_exception",
                    "startup",
                    ex == null ? "ThreadException" : ex.GetType().Name + ": " + ex.Message);
                ShowStartupError(
                    "HCFA 界面异常",
                    ex == null ? "ThreadException" : ex.GetType().Name + ": " + ex.Message);
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                Exception ex = e != null ? e.ExceptionObject as Exception : null;
                WriteStartupCrashLog(
                    "unhandled_exception",
                    "startup",
                    ex == null ? "UnhandledException" : ex.GetType().Name + ": " + ex.Message);
            };
        }

        private static bool IsGuiLaunch(string[] args)
        {
            return args == null || args.Length == 0 ||
                string.Equals(args[0], "--gui", StringComparison.Ordinal);
        }

        private static int ShowGuiStartupFailureAndRunLocked(
            string code,
            string stage,
            string error,
            string[] args)
        {
            WriteStartupCrashLog(code, stage, error);
            if (!IsGuiLaunch(args))
                return 1;
            ShowStartupError(
                "HCFA 启动失败",
                "code: " + (code ?? string.Empty) + "\r\nstage: " + (stage ?? string.Empty) + "\r\n" +
                (error ?? string.Empty));
            return RunGui(null);
        }

        private static void ShowStartupError(string title, string body)
        {
            try
            {
                MessageBox.Show(
                    body ?? string.Empty,
                    title ?? "HCFA",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("启动错误弹窗失败: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        internal static void WriteAutoConnectResultFile(string status, string detail)
        {
            string body = DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + " " +
                (status ?? "") + "\r\n" + (detail ?? "") + "\r\n";
            try
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                File.WriteAllText(Path.Combine(exeDir, "auto_connect_result.txt"), body);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("auto_connect exe 目录落盘失败: " + ex.GetType().Name);
            }
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "hcfa_auto_connect_result.txt"), body);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("auto_connect temp 落盘失败: " + ex.GetType().Name);
            }
        }

        private static void WriteStartupCrashLog(string code, string stage, string error)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DarraEtherCAT",
                    "HCFA_X3E_QuarterTurn",
                    "logs");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "startup_last_error.txt");
                File.WriteAllText(
                    path,
                    DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + "\r\n" +
                    "code=" + (code ?? string.Empty) + "\r\n" +
                    "stage=" + (stage ?? string.Empty) + "\r\n" +
                    (error ?? string.Empty) + "\r\n");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("启动错误落盘失败: " + ex.GetType().Name);
            }
        }

        private static bool TryReadDeniDistributedClocksEnabled(
            string deniPath,
            out bool enabled,
            out string error)
        {
            enabled = false;
            error = string.Empty;
            string text;
            try
            {
                text = File.ReadAllText(deniPath);
            }
            catch (Exception ex)
            {
                error = "读取 DENI 失败: " + ex.Message;
                return false;
            }
            if (string.IsNullOrEmpty(text))
            {
                error = "DENI 为空: " + deniPath;
                return false;
            }

            const string marker = "DistributedClocks";
            int index = text.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
            {
                error = "DENI 缺少 DistributedClocks。";
                return false;
            }
            int end = text.IndexOf('>', index);
            if (end < 0)
                end = Math.Min(text.Length, index + 96);
            string slice = text.Substring(index, end - index);
            if (slice.IndexOf("enabled=\"true\"", StringComparison.Ordinal) >= 0)
            {
                enabled = true;
                return true;
            }
            if (slice.IndexOf("enabled=\"false\"", StringComparison.Ordinal) >= 0)
            {
                enabled = false;
                return true;
            }
            error = "DENI DistributedClocks enabled 不是 true/false。";
            return false;
        }

        private static void WriteStructuredError(string code, string message, string stage, Exception exception)
        {
            string stackTrace = exception?.StackTrace ?? string.Empty;
            if (stackTrace.Length > 500)
                stackTrace = stackTrace.Substring(0, 500);
            string json =
                "{\"status\":\"error\",\"code\":\"" + EscapeJson(code) +
                "\",\"message\":\"" + EscapeJson(message) +
                "\",\"stage\":\"" + EscapeJson(stage) +
                "\",\"stack\":\"" + EscapeJson(stackTrace) + "\"}";
            Console.Error.WriteLine(json);
            try
            {
                File.WriteAllText(@"C:\Temp\hcfa-struct-error.json", json, Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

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
            ConfigureConsoleStreams();
        }

        private static void ConfigureConsoleStreams()
        {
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

        private static void WriteRunConfiguration(HilRunOptions options, string mode)
        {
            Console.Out.WriteLine(
                "{\"status\":\"starting\",\"mode\":\"" + EscapeJson(mode) +
                "\",\"configPath\":\"" + EscapeJson(options.ConfigPath) +
                "\",\"soakSeconds\":" + options.SoakSeconds.ToString(CultureInfo.InvariantCulture) +
                ",\"enableNoMotion\":" + options.EnableNoMotion.ToString().ToLowerInvariant() +
                ",\"quarterTurn\":" + options.QuarterTurn.ToString().ToLowerInvariant() +
                ",\"activateSdk\":" + options.ActivateSdk.ToString().ToLowerInvariant() +
                ",\"nicProofOnly\":" + (!string.IsNullOrWhiteSpace(options.NicName)).ToString().ToLowerInvariant() +
                ",\"expectedCoreSha256\":\"" + EscapeJson(options.ExpectedCoreSha256) +
                "\",\"expectedDriverSha256\":\"" + EscapeJson(options.ExpectedDriverSha256) + "\"}");
        }

        private static string EscapeJson(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }
    }
}
