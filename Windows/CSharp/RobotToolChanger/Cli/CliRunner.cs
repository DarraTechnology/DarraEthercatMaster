using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using RobotToolChanger.Control;

namespace RobotToolChanger.Cli
{
    /// <summary>
    /// 命令行执行器。只做：解命令 → 调 ToolChangerSession → 渲染结果 → 给退出码。
    /// 不写第二套安全判定：能不能动只有 SafetyInterlock 说了算，这里只把它的结论翻译成退出码。
    /// </summary>
    internal sealed class CliRunner
    {
        private const int WatchIntervalMs = 500;

        private readonly ToolChangerSession _session;
        private readonly CliOutput _output;
        private readonly DiagnosticLog _log;
        private volatile bool _cancel;

        public CliRunner(ToolChangerSession session, CliOutput output, DiagnosticLog log)
        {
            if (session == null) throw new ArgumentNullException("session");
            if (output == null) throw new ArgumentNullException("output");
            _session = session;
            _output = output;
            _log = log;
        }

        /// <summary>Ctrl+C：置取消位，让 watch / REPL 自己退出，收尾由 Program 统一做。</summary>
        public void OnCancelKeyPress()
        {
            _cancel = true;
        }

        public bool CancelRequested { get { return _cancel; } }

        // =====================================================================
        // 执行入口
        // =====================================================================

        public int RunOneShot(string[] tokens)
        {
            return UnwrapQuit(ExecuteLine(tokens));
        }

        public int RunScript(IEnumerable<string> lines)
        {
            int code = ExitCodes.Ok;
            foreach (string raw in lines)
            {
                if (_cancel) return ExitCodes.Cancelled;
                string line = (raw ?? string.Empty).Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                code = ExecuteLine(Split(line));
                if (code == ExitCodes.Quit) return ExitCodes.Ok;   // 脚本里遇到 quit = 提前收尾，不算失败
                if (code != ExitCodes.Ok) return code;
            }
            return code;
        }

        public int RunRepl()
        {
            _output.Line("RobotToolChanger 交互模式。输入 help 看命令，quit 退出，Ctrl+C 安全收尾。");
            int code = ExitCodes.Ok;
            while (!_cancel)
            {
                _output.Line(string.Empty);
                Console.Out.Write("toolchanger> ");
                string line = Console.ReadLine();
                if (line == null) break;
                line = line.Trim();
                if (line.Length == 0) continue;
                code = ExecuteLine(Split(line));
                if (code == ExitCodes.Quit) return ExitCodes.Ok;
            }
            return _cancel ? ExitCodes.Cancelled : code;
        }

        /// <summary>Quit 是会话内部哨兵，落到进程退出码一律是 0。</summary>
        private static int UnwrapQuit(int code)
        {
            return code == ExitCodes.Quit ? ExitCodes.Ok : code;
        }

        private int ExecuteLine(string[] tokens)
        {
            if (tokens == null || tokens.Length == 0) return ExitCodes.Ok;
            string command = tokens[0].ToLowerInvariant();
            try
            {
                switch (command)
                {
                    case "help": return CmdHelp();
                    case "version": return CmdVersion();
                    case "log-path": return CmdLogPath();
                    case "status": return CmdStatus();
                    case "slots": return CmdSlots();
                    case "axes": return CmdAxes();
                    case "connect": return CmdConnect();
                    case "disconnect": return CmdDisconnect();
                    case "rescan": return CmdRescan();
                    case "auto-rescan": return CmdAutoRescan(tokens);
                    case "arm": return CmdArm(tokens);
                    case "estop": return CmdEstop(tokens);
                    case "ack": return CmdAck();
                    case "out": return CmdOut(tokens);
                    case "watch": return CmdWatch(tokens);
                    case "quit":
                    case "exit": return ExitCodes.Quit;
                    default:
                        _output.Error("unknown_command", "未知命令 " + tokens[0] + "。输入 help 查看命令表。",
                            ExitCodes.InvalidArguments);
                        return ExitCodes.InvalidArguments;
                }
            }
            catch (Exception ex)
            {
                _output.Error("internal_error", ToolChangerConfig.Describe(ex), ExitCodes.General);
                return ExitCodes.General;
            }
        }

        // =====================================================================
        // 查询类
        // =====================================================================

        private int CmdHelp()
        {
            _output.Line(CliArguments.BuildHelpText());
            return ExitCodes.Ok;
        }

        private int CmdVersion()
        {
            _output.Line(CliArguments.BuildVersionText());
            return ExitCodes.Ok;
        }

        private int CmdLogPath()
        {
            string path = _log == null ? "（未启用诊断日志）" : _log.CurrentFilePath;
            _output.Ok("诊断日志 " + path);
            return ExitCodes.Ok;
        }

        private int CmdStatus()
        {
            _output.RenderSummary(_session.Snapshot);
            return ExitCodes.Ok;
        }

        private int CmdSlots()
        {
            _output.RenderSlots(_session.Snapshot);
            return ExitCodes.Ok;
        }

        private int CmdAxes()
        {
            _output.RenderAxes(_session.Snapshot);
            return ExitCodes.Ok;
        }

        // =====================================================================
        // 总线类
        // =====================================================================

        private int CmdConnect()
        {
            string error;
            if (!_session.Connect(out error))
            {
                _output.Error("connect_failed", error, ExitCodes.RunFailed);
                return ExitCodes.RunFailed;
            }
            _output.Ok("连接完成：" + _session.Snapshot.StateText);
            return ExitCodes.Ok;
        }

        private int CmdDisconnect()
        {
            _session.Disconnect();
            _output.Ok("已断开（轨迹已停、机器人轴已受控下线）。");
            return ExitCodes.Ok;
        }

        private int CmdRescan()
        {
            int code;
            string text;
            if (!_session.RescanNow(out code, out text))
            {
                _output.Error("rescan_failed", text, ExitCodes.RunFailed);
                return ExitCodes.RunFailed;
            }
            _output.Ok("重扫完成：" + text);
            return ExitCodes.Ok;
        }

        private int CmdAutoRescan(string[] tokens)
        {
            string error;
            Dictionary<string, string> values;
            HashSet<string> switches;
            if (!TryParseOptions(tokens, 1, new[] { "interval" }, new[] { "on", "off" },
                out values, out switches, out error))
            {
                _output.Error("invalid_arguments", error, ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }
            if (switches.Contains("on") == switches.Contains("off"))
            {
                _output.Error("invalid_arguments", "auto-rescan 必须给 --on 或 --off 之一。",
                    ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }

            int interval = 0;
            string intervalText;
            if (values.TryGetValue("interval", out intervalText))
            {
                if (!int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out interval)
                    || interval < 100 || interval > 60000)
                {
                    _output.Error("invalid_arguments", "--interval 必须是 100..60000 的整数毫秒，收到 \"" + intervalText + "\"。",
                        ExitCodes.InvalidArguments);
                    return ExitCodes.InvalidArguments;
                }
            }

            if (!_session.SetAutoRescan(switches.Contains("on"), interval, out error))
            {
                _output.Error("auto_rescan_failed", error, ExitCodes.RunFailed);
                return ExitCodes.RunFailed;
            }
            _output.Ok("自动重扫已设为 " + (switches.Contains("on") ? "开" : "关")
                + (interval > 0 ? ("，周期 " + interval.ToString(CultureInfo.InvariantCulture) + "ms") : string.Empty) + "。");
            return ExitCodes.Ok;
        }

        // =====================================================================
        // 机器人类
        // =====================================================================

        /// <summary>arm &lt;enable|start|hold&gt;。README §安全策略里写的就是这套语法。</summary>
        private int CmdArm(string[] tokens)
        {
            if (tokens.Length < 2)
            {
                _output.Error("invalid_arguments", "arm 需要子命令：arm enable / arm start / arm hold。",
                    ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }
            string sub = tokens[1].ToLowerInvariant();
            string error;
            switch (sub)
            {
                case "enable":
                case "en":
                    if (!_session.ArmEnable(out error))
                        return MotionRejected(error);
                    _output.Ok("机器人轴已使能（CSP），当前保持位置。");
                    return ExitCodes.Ok;

                case "start":
                case "run":
                    if (!_session.ArmStart(out error))
                        return MotionRejected(error);
                    _output.Ok("轨迹已启动。模块丢失 / 身份不符 / 跟随误差超限都会锁存联锁并保持位置。");
                    return ExitCodes.Ok;

                case "hold":
                case "pause":
                    if (!_session.ArmHold("操作员命令行保持", out error))
                        return MotionRejected(error);
                    _output.Ok("已保持位置：CSP 目标冻结在最后一拍，伺服保持使能。");
                    return ExitCodes.Ok;

                default:
                    _output.Error("invalid_arguments", "未知 arm 子命令 " + tokens[1] + "（可用 enable / start / hold）。",
                        ExitCodes.InvalidArguments);
                    return ExitCodes.InvalidArguments;
            }
        }

        private int CmdEstop(string[] tokens)
        {
            string error;
            Dictionary<string, string> values;
            HashSet<string> switches;
            if (!TryParseOptions(tokens, 1, new[] { "reason" }, new string[0],
                out values, out switches, out error))
            {
                _output.Error("invalid_arguments", error, ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }
            string reason;
            if (!values.TryGetValue("reason", out reason)) reason = "操作员命令行急停";

            bool newly = _session.EmergencyStop(reason);
            _output.Ok("急停已下发：0x0002 QuickStop → 有界等待 QuickStopActive（≤1 s）→ 0x0000 DisableVoltage。"
                + (newly ? "联锁已锁存，需 ack 确认复位。" : "此前已锁存，原始根因保留。"));
            return ExitCodes.Ok;
        }

        private int CmdAck()
        {
            string error;
            if (!_session.Acknowledge(out error))
                return MotionRejected(error);
            _output.Ok("安全锁存已确认清除。机器人仍保持位置；恢复轨迹请执行 arm start。");
            return ExitCodes.Ok;
        }

        private int CmdOut(string[] tokens)
        {
            string error;
            Dictionary<string, string> values;
            HashSet<string> switches;
            if (!TryParseOptions(tokens, 1, new string[0], new string[0], out values, out switches, out error))
            {
                _output.Error("invalid_arguments", error, ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }
            string slotText, field, value;
            if (!values.TryGetValue("slot", out slotText) ||
                !values.TryGetValue("field", out field) ||
                !values.TryGetValue("value", out value))
            {
                _output.Error("invalid_arguments", "out 需要 --slot <槽位号> --field <字段名> --value <值>。",
                    ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }
            int slot;
            if (!int.TryParse(slotText, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot) || slot <= 0)
            {
                _output.Error("invalid_arguments", "--slot 必须是正整数槽位号，收到 \"" + slotText + "\"。",
                    ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }

            if (!_session.SetToolOutput(slot, field, value, out error))
            {
                _output.Error("output_failed", error, ExitCodes.RunFailed);
                return ExitCodes.RunFailed;
            }
            _output.Ok("槽位 " + slot.ToString(CultureInfo.InvariantCulture) + " 已写 " + field + "=" + value + "。");
            return ExitCodes.Ok;
        }

        private int CmdWatch(string[] tokens)
        {
            string error;
            Dictionary<string, string> values;
            HashSet<string> switches;
            if (!TryParseOptions(tokens, 1, new[] { "seconds" }, new string[0],
                out values, out switches, out error))
            {
                _output.Error("invalid_arguments", error, ExitCodes.InvalidArguments);
                return ExitCodes.InvalidArguments;
            }

            int seconds = 0;   // 0 = 一直看到 Ctrl+C
            string secondsText;
            if (values.TryGetValue("seconds", out secondsText))
            {
                if (!int.TryParse(secondsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds)
                    || seconds <= 0)
                {
                    _output.Error("invalid_arguments", "--seconds 必须是正整数秒，收到 \"" + secondsText + "\"。",
                        ExitCodes.InvalidArguments);
                    return ExitCodes.InvalidArguments;
                }
            }

            DateTime stopAt = seconds > 0
                ? DateTime.UtcNow.AddSeconds(seconds)
                : DateTime.MaxValue;
            while (!_cancel && DateTime.UtcNow < stopAt)
            {
                SessionSnapshot snap = _session.Snapshot;
                _output.Line("---- " + snap.TimestampLocal.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    + "  " + snap.StateText + "  " + snap.SafetyText);
                _output.RenderSummary(snap);
                if (snap.FaultLatched) _output.Warn("联锁锁存：" + snap.FaultText);
                Thread.Sleep(WatchIntervalMs);
            }
            return _cancel ? ExitCodes.Cancelled : ExitCodes.Ok;
        }

        /// <summary>
        /// 运动类命令被拒时的退出码：联锁锁存 = 7，其余（未连接 / 未使能 / 槽位未就绪 / 幅值未配）= 8。
        /// 判据只读 SafetyInterlock 的状态，不靠解析错误文本。
        /// </summary>
        private int MotionRejected(string error)
        {
            bool latched = _session.Safety.IsLatched;
            int code = latched ? ExitCodes.Interlock : ExitCodes.StateRejected;
            _output.Error(latched ? "interlock" : "state_rejected", error ?? "动作被拒绝。", code);
            return code;
        }

        // =====================================================================
        // 参数工具
        // =====================================================================

        /// <summary>
        /// 命令自己的开关解析。valueFlags 要值、boolFlags 不要值；出现不认识的开关一律报参数错，
        /// 不静默忽略（静默吞掉拼错的开关 = 假绿）。
        /// </summary>
        private static bool TryParseOptions(string[] tokens, int start,
            string[] valueFlags, string[] boolFlags,
            out Dictionary<string, string> values, out HashSet<string> switches, out string error)
        {
            values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            error = null;

            for (int i = start; i < tokens.Length; i++)
            {
                string token = tokens[i];
                if (!token.StartsWith("--", StringComparison.Ordinal))
                {
                    error = "多余的参数 \"" + token + "\"（命令的取值一律用 --开关 值 传入）。";
                    return false;
                }
                string name = token.Substring(2);

                if (Contains(boolFlags, name))
                {
                    if (!switches.Add(name))
                    {
                        error = "开关 --" + name + " 重复。";
                        return false;
                    }
                    continue;
                }
                if (Contains(valueFlags, name))
                {
                    if (values.ContainsKey(name))
                    {
                        error = "开关 --" + name + " 重复。";
                        return false;
                    }
                    if (i + 1 >= tokens.Length || tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        error = "开关 --" + name + " 缺少值。";
                        return false;
                    }
                    values.Add(name, tokens[i + 1]);
                    i++;
                    continue;
                }

                error = "未知开关 --" + name + "。输入 help 查看该命令的可用开关。";
                return false;
            }
            return true;
        }

        private static bool Contains(string[] set, string name)
        {
            if (set == null) return false;
            for (int i = 0; i < set.Length; i++)
                if (string.Equals(set[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>按空白切一行命令，保留引号内的空格（急停原因这类文本会带空格）。</summary>
        private static string[] Split(string line)
        {
            var list = new List<string>();
            var sb = new StringBuilder();
            bool quoted = false;
            foreach (char c in line)
            {
                if (c == '"') { quoted = !quoted; continue; }
                if (!quoted && char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0) { list.Add(sb.ToString()); sb.Length = 0; }
                    continue;
                }
                sb.Append(c);
            }
            if (sb.Length > 0) list.Add(sb.ToString());
            return list.ToArray();
        }
    }
}
