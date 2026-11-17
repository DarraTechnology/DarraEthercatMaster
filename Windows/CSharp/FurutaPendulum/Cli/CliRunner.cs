using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using FurutaPendulum.Control;

namespace FurutaPendulum.Cli
{
    /// <summary>
    /// CLI 无头模式入口。控制台挂接由 Program.cs 负责（EnsureCliConsole），此处不重复 AttachConsole。
    /// 只做：解析参数 → 调 PendulumEngine → 格式化输出 → 收尾退出码，不写控制算法、不写第二套安全判定。
    /// </summary>
    public static class CliRunner
    {
        /// <summary>CLI 入口。engine 可为 null（仅 --help / --version / log-path 可用）；不做隐式 connect。</summary>
        public static int Run(string[] args, FurutaPendulum.Control.PendulumEngine engine)
        {
            string[] cliArgs = StripModePrefix(args);

            ParseOutcome outcome;
            try
            {
                outcome = CliCommandParser.Parse(cliArgs);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("! error  invalid_arguments  " + ex.GetType().Name + ": " + ex.Message);
                return ExitCodes.InvalidArguments;
            }

            CliOptions options = outcome.Options;

            // --help / --version：只打文本就退，不要求 engine。
            if (options.Help)
            {
                Console.Out.WriteLine(CliCommandParser.BuildHelpText());
                return ExitCodes.Ok;
            }
            if (options.Version)
            {
                Console.Out.WriteLine(CliCommandParser.BuildVersionText());
                return ExitCodes.Ok;
            }

            if (!string.IsNullOrEmpty(outcome.Error))
            {
                WritePlainError("invalid_arguments", outcome.Error, "argument_validation");
                return outcome.ErrorCode;
            }

            DiagnosticLogWriter log = null;
            CliOutput output = null;
            CliSession session = null;
            IDisposable telemetrySampler = null;
            int exitCode = ExitCodes.Ok;

            try
            {
                log = new DiagnosticLogWriter(options.LogPath);
                output = new CliOutput(options, log);
                session = new CliSession(engine, output, options);

                if (engine == null)
                {
                    // 入口在 DENI 之前短路传 null：只允许不碰引擎的命令。
                    foreach (ParsedCommand command in outcome.Commands)
                    {
                        if (command.Name == "log-path" || command.Name == "help" || command.Name == "version")
                            continue;
                        output.ErrorLine("internal_error",
                            "控制层未初始化，命令 " + command.Name + " 需要 PendulumEngine（入口未提供）",
                            "internal_error", ExitCodes.General);
                        exitCode = ExitCodes.General;
                        return exitCode;
                    }
                    if (outcome.Commands.Count == 0)
                    {
                        output.ErrorLine("internal_error", "控制层未初始化，无头会话不可用（只有 --help / --version 可用）",
                            "internal_error", ExitCodes.General);
                        exitCode = ExitCodes.General;
                    }
                    else
                    {
                        exitCode = session.RunCommands(outcome.Commands);
                    }
                    return exitCode;
                }

                // Ctrl+C = 急停，不是退出。在跑任何命令之前挂上。
                ConsoleCancelEventHandler cancelHandler = (sender, e) =>
                {
                    e.Cancel = true;
                    session.OnCancelKeyPress();
                };
                EventHandler processExitHandler = (sender, e) => session.OnProcessExit();
                Console.CancelKeyPress += cancelHandler;
                AppDomain.CurrentDomain.ProcessExit += processExitHandler;
                try
                {
                    // 台架取证：环境变量给了 CSV 路径才启动只读采样线程（见 TelemetrySampler）。
                    telemetrySampler = TelemetrySampler.Start(engine, Environment.GetEnvironmentVariable(TelemetrySampler.EnvVarName));
                    session.Attach();
                    exitCode = RunSession(session, engine, output, options, outcome);
                }
                finally
                {
                    Console.CancelKeyPress -= cancelHandler;
                    AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
                }
            }
            catch (Exception ex)
            {
                if (output != null)
                    output.Error("internal_error", ex.GetType().Name + ": " + ex.Message, "cli_host", Truncate(ex.StackTrace));
                else
                    Console.Error.WriteLine("! error  internal_error  " + ex.GetType().Name + ": " + ex.Message);
                exitCode = ExitCodes.General;
            }
            finally
            {
                if (telemetrySampler != null)
                {
                    telemetrySampler.Dispose();
                    telemetrySampler = null;
                }
                if (session != null)
                {
                    int teardownCode = session.Teardown(false);
                    if (exitCode == ExitCodes.Ok && teardownCode != ExitCodes.Ok) exitCode = teardownCode;
                    session.Dispose();
                }
                if (output != null)
                {
                    output.WriteResultFile(exitCode, options.ResultPath);
                    if (log != null)
                        output.WriteLogRecord("session_end", "exitCode=" + exitCode.ToString(CultureInfo.InvariantCulture),
                            null, exitCode == ExitCodes.Ok, exitCode, exitCode == ExitCodes.Ok ? "ok" : "error");
                }
                if (log != null) log.Dispose();
            }
            return exitCode;
        }

        /// <summary>去掉入口模式前缀（--cli），并兼容直接传 --help / --version 的短路调用。</summary>
        private static string[] StripModePrefix(string[] args)
        {
            if (args == null || args.Length == 0) return new string[0];
            int start = 0;
            if (string.Equals(args[0], "--cli", StringComparison.Ordinal) ||
                string.Equals(args[0], "--gui", StringComparison.Ordinal))
                start = 1;
            var list = new List<string>(args.Length - start);
            for (int i = start; i < args.Length; i++) list.Add(args[i]);
            return list.ToArray();
        }

        private static int RunSession(CliSession session, FurutaPendulum.Control.PendulumEngine engine,
            CliOutput output, CliOptions options, ParseOutcome outcome)
        {
            // 启动期自动读默认参数文件的结局必须先落日志：整份拒载时用户改过的参数会悄悄回落
            // 控制层默认值，只有显式 --config 才看得到原因 —— 典型静默失败。放在 --config 之前，
            // 这样即使 --config 随后失败，这次自动读取的记录也不会丢。
            ReportStartupParamFile(output);

            // 启动配置：--config 指定的参数文件依次灌进三个结构体（走共享 ParamStore，不自写 JSON）。
            if (!string.IsNullOrWhiteSpace(options.ConfigPath))
            {
                CommandResult loaded = ApplyStartupConfig(session, engine, output, options.ConfigPath);
                if (!loaded.Ok) return loaded.Code;
            }

            // 机器标定：摆杆每转计数。它是标定量不是控制参数，不进 furuta_params.json。
            // 写入必须读回验证：控制层只在 Disconnected/Connected/Stopped 接受改写。
            if (options.PendulumCpr.HasValue && !session.ApplyPendulumCpr(options.PendulumCpr.Value, "startup"))
            {
                output.ErrorLine("state_rejected",
                    "摆杆每转计数写入被拒（当前 " + engine.State + "，控制层只在 Disconnected/Connected/Stopped 允许），值未变。",
                    "state_rejected", ExitCodes.StateRejected);
                return ExitCodes.StateRejected;
            }

            // 机器标定：摆臂每转计数 CPR_ARM（= 电机每转计数 × 减速比）。与摆杆同口径必须读回验证：
            // 控制层只在 Disconnected/Connected/Stopped 接受改写，写不进就如实报 state_rejected。
            if (options.ArmCpr.HasValue && !session.ApplyArmCpr(options.ArmCpr.Value, "startup"))
            {
                output.ErrorLine("state_rejected",
                    "摆臂每转计数写入被拒（当前 " + engine.State + "，控制层只在 Disconnected/Connected/Stopped 允许），值未变。",
                    "state_rejected", ExitCodes.StateRejected);
                return ExitCodes.StateRejected;
            }

            // 摆臂减速比只在构造控制层时生效（PendulumEngineOptions.ArmGearRatio，运行期没有改写口），
            // 这里只如实记一笔生效值，不做写入 —— 没有可写回验证的口，谎报"已写入"是不允许的。
            output.WriteLogRecord("arm_gear",
                "ArmGearRatio = " + CliSession.ArmGearText(session.ArmGearRatioValue()) +
                "（构造期生效，运行期不可改；不给 --arm-cpr 时 CPR_ARM = 0x2102 实读 × 此减速比）",
                "startup", true, 0, "ok");

            // 进 OP 方式同样只在构造控制层时生效，这里如实记一笔实际取值（不给旗标 = 默认 standard）。
            if (options.OpEntry.HasValue)
            {
                output.WriteLogRecord("op_entry",
                    "OpEntry = " + options.OpEntry.Value +
                    (options.OpEntry.Value == OpEntryMode.DirectFromPreOp
                        ? "（PreOp → OP 直连，不经显式 SafeOp；仅诊断用，非标准路径）"
                        : "（PreOp → SafeOp → OP 标准顺序）") +
                    "，构造期生效",
                    "startup", true, 0, "ok");
            }

            // 摆臂从站：只在 Connect 期生效，因此只在 Disconnected 可写。命令行口径是 1 基序号
            // （与 status 显示的 "Slave n" 一致），这里减 1 转 0 基下标再写。写入必须读回验证 ——
            // 写不进就如实报状态拒绝，不许宣称"已按指定从站连"。不给就保持 -1，交给控制层自动识别。
            if (options.ArmSlaveNumber.HasValue)
            {
                int armSlaveIndex = options.ArmSlaveNumber.Value - 1;
                if (!session.ApplyArmSlaveIndex(armSlaveIndex, "startup"))
                {
                    output.ErrorLine("state_rejected",
                        "摆臂从站下标写入被拒（当前 " + engine.State + "，只在 Disconnected 可改，它只在 Connect 期生效），值未变。",
                        "state_rejected", ExitCodes.StateRejected);
                    return ExitCodes.StateRejected;
                }
            }

            bool interactiveStdin = !Console.IsInputRedirected;

            // 一次性 / 序列
            if (outcome.Commands.Count > 0)
            {
                if (!interactiveStdin) session.StartMotionWatchdog(CliSession.DefaultMotionCapSeconds);
                int code = session.RunCommands(outcome.Commands);
                return FinishCode(session, code);
            }

            // 脚本文件
            if (!string.IsNullOrEmpty(options.ScriptPath))
            {
                List<string> lines = ReadLines(options.ScriptPath, output);
                if (lines == null) return ExitCodes.ConfigError;
                session.StartMotionWatchdog(CliSession.DefaultMotionCapSeconds);
                int code = session.RunScript(lines);
                return FinishCode(session, code);
            }

            // stdin 管道
            if (!interactiveStdin)
            {
                session.StartMotionWatchdog(CliSession.DefaultMotionCapSeconds);
                int code = session.RunScript(ReadStdinLines());
                return FinishCode(session, code);
            }

            // REPL
            int replCode = session.RunRepl();
            return FinishCode(session, replCode);
        }

        private static int FinishCode(CliSession session, int code)
        {
            if (session.CancelRequested) return ExitCodes.Cancelled;
            if (session.MotionCapHit && code == ExitCodes.Ok) return ExitCodes.Ok;
            if (code != ExitCodes.Ok) return code;
            return session.SessionExitCode;
        }

        /// <summary>
        /// 把「本次启动读默认参数文件」的结局写进会话日志（成功也留一条，便于与状态行对照）。
        /// 整份拒载 / 部分段回退用 Warn/Error 级别并往 stderr 打一行；只落日志与状态行，不弹窗
        /// （项目铁律：不做「操作失败」这类弹窗噪声）。没读过（例如显式给了 --arm-gear）就不写。
        /// </summary>
        private static void ReportStartupParamFile(CliOutput output)
        {
            ParamStore.ParamFileLoadReport report = ParamStore.LastDefaultFileLoad;
            if (report == null)
                return;

            string message;
            bool trouble;
            string errorCode;
            switch (report.Outcome)
            {
                case ParamStore.ParamFileLoadOutcome.Loaded:
                    trouble = !string.IsNullOrEmpty(report.Note);
                    // 「读到」不等于「用上」：这次自动读取只恢复构造期摆臂标定，别让人以为 PID 也生效了。
                    message = "默认参数文件已读取（启动自动读取只恢复摆臂标定：减速比 / 摆臂每转计数；PID / 起摆 / 安全阈值走 --config 显式载入）：" +
                              report.Path + (trouble ? "；部分段已回退：" + report.Note : string.Empty);
                    errorCode = trouble ? "param_file_partial_fallback" : "ok";
                    break;
                case ParamStore.ParamFileLoadOutcome.Missing:
                    // 首次运行没有参数文件是正常态：留一条记录，但不按故障级别刷屏。
                    trouble = false;
                    message = "默认参数文件不存在（首次运行），按控制层默认值启动：" + report.Path;
                    errorCode = "param_file_missing";
                    break;
                default:
                    trouble = true;
                    message = "默认参数文件整份拒载，已回落控制层默认值：" + report.Error;
                    errorCode = "param_file_rejected";
                    break;
            }

            output.WriteLogRecord("param_load", message, "startup", !trouble, 0, errorCode);
            if (trouble)
                output.Warn("! warning  参数文件：" + message);
        }

        private static CommandResult ApplyStartupConfig(CliSession session,
            FurutaPendulum.Control.PendulumEngine engine, CliOutput output, string path)
        {
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            string error;
            if (!ParamStore.TryLoad(path, out pid, out swing, out limits, out error))
            {
                output.ErrorLine("config_invalid", "--config 读取失败：" + error, "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }
            string reason;
            if (!pid.IsValid(out reason) || !swing.IsValid(out reason) || !limits.IsValid(out reason))
            {
                output.ErrorLine("config_invalid", "--config 字段不合法，整体未生效：" + reason, "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }
            engine.SetBalancePid(pid);
            engine.SetSwingUpParams(swing);
            engine.SetSafetyLimits(limits);
            output.WriteLogRecord("config_loaded", "path=" + path +
                "  ka=" + pid.Ka.ToString(CultureInfo.InvariantCulture) +
                "  kad=" + pid.Kad.ToString(CultureInfo.InvariantCulture) +
                "  kai=" + pid.Kai.ToString(CultureInfo.InvariantCulture) +
                "  历史kp=" + pid.Kp.ToString(CultureInfo.InvariantCulture),
                null, true, 0, "ok");
            return CommandResult.Success();
        }

        private static List<string> ReadLines(string path, CliOutput output)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (!File.Exists(full))
                {
                    output.ErrorLine("config_invalid", "脚本文件不存在：" + full, "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                    return null;
                }
                return new List<string>(File.ReadAllLines(full));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                output.ErrorLine("config_invalid", "脚本文件读失败：" + ex.GetType().Name + ": " + ex.Message,
                    "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return null;
            }
        }

        private static IEnumerable<string> ReadStdinLines()
        {
            string line;
            while ((line = Console.ReadLine()) != null) yield return line;
        }

        private static void WritePlainError(string code, string message, string stage)
        {
            Console.Error.WriteLine("{\"ts\":\"" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) +
                "\",\"kind\":\"error\",\"msg\":" + JsonEnvelope.Quote(message) +
                ",\"status\":\"error\",\"code\":" + JsonEnvelope.Quote(code) +
                ",\"message\":" + JsonEnvelope.Quote(message) +
                ",\"stage\":" + JsonEnvelope.Quote(stage) + ",\"stack\":\"\"}");
        }

        private static string Truncate(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Length <= 500 ? text : text.Substring(0, 500);
        }
    }
}
