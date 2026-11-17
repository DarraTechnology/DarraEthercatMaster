using System;
using System.Collections.Generic;
using System.Text;
using DarraEtherCAT_Master;

namespace RobotToolChanger.Cli
{
    /// <summary>
    /// 命令行解析。分两段：模式 + 全局开关在前，第一枚非开关 token 之后整段交给命令层
    /// （命令自己带 --slot / --field 这类取值开关，这里不再二次解释）。
    ///
    /// 未知开关一律报参数错（退出码 2），不猜、不忽略：脚本里拼错开关若被静默吞掉，
    /// 会让人以为"命令跑过了"，那是最危险的一类假绿。
    /// </summary>
    internal sealed class CliArguments
    {
        public bool Help;
        public bool Version;
        public bool GuiMode;
        public bool CliMode;
        public bool Json;
        public string ConfigPath;
        public string DeniPath;
        public string NicName;
        public string LogPath;
        public string ScriptPath;
        public readonly List<string> CommandTokens = new List<string>();

        public static bool TryParse(string[] args, out CliArguments parsed, out string error)
        {
            parsed = new CliArguments();
            error = null;
            if (args == null || args.Length == 0)
            {
                parsed.GuiMode = true;   // 无参数 = 图形界面（与 FurutaPendulum 同口径）
                return true;
            }

            int i = 0;
            if (TokenEquals(args[0], "--cli")) { parsed.CliMode = true; i = 1; }
            else if (TokenEquals(args[0], "--gui")) { parsed.GuiMode = true; i = 1; }

            for (; i < args.Length; i++)
            {
                string token = args[i];
                if (TokenEquals(token, "-h")) { parsed.Help = true; continue; }
                if (!token.StartsWith("--", StringComparison.Ordinal)) break;   // 命令起点

                if (TokenEquals(token, "--help")) { parsed.Help = true; continue; }
                if (TokenEquals(token, "--version")) { parsed.Version = true; continue; }
                if (TokenEquals(token, "--json")) { parsed.Json = true; continue; }

                string value;
                if (TokenEquals(token, "--config") || TokenEquals(token, "--deni") ||
                    TokenEquals(token, "--nic") || TokenEquals(token, "--log") ||
                    TokenEquals(token, "--script"))
                {
                    if (!TryTakeValue(args, ref i, token, out value, out error))
                    {
                        parsed = null;
                        return false;
                    }
                    if (TokenEquals(token, "--config")) parsed.ConfigPath = value;
                    else if (TokenEquals(token, "--deni")) parsed.DeniPath = value;
                    else if (TokenEquals(token, "--nic")) parsed.NicName = value;
                    else if (TokenEquals(token, "--log")) parsed.LogPath = value;
                    else parsed.ScriptPath = value;
                    continue;
                }

                parsed = null;
                error = "未知开关 " + token + "。用 --help 查看全部开关与退出码。";
                return false;
            }

            for (; i < args.Length; i++) parsed.CommandTokens.Add(args[i]);

            // --help / --version 不需要指定模式：打完文本就退，没有 config.deni 也能问用法。
            if (parsed.Help || parsed.Version) return true;

            if (!parsed.GuiMode && !parsed.CliMode)
            {
                parsed = null;
                error = "请用 --cli（命令行）或 --gui（图形界面）指定模式。不带模式的开关会被当成误输入。";
                return false;
            }
            return true;
        }

        /// <summary>模式前缀（--cli / --gui）从命令行里剥掉，命令层只看到命令 token。</summary>
        public string[] CommandTokensWithoutMode()
        {
            return CommandTokens.ToArray();
        }

        private static bool TryTakeValue(string[] args, ref int index, string option,
            out string value, out string error)
        {
            value = null;
            error = null;
            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                error = "开关 " + option + " 缺少值。";
                return false;
            }
            value = args[index + 1];
            index++;
            return true;
        }

        private static bool TokenEquals(string token, string expected)
        {
            return string.Equals(token, expected, StringComparison.Ordinal);
        }

        // =====================================================================
        // 帮助 / 版本文本
        // =====================================================================

        public static string BuildHelpText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("机器人末端工具快换 RobotToolChanger —— EtherCAT 开源案例");
            sb.AppendLine();
            sb.AppendLine("用法:");
            sb.AppendLine("  RobotToolChanger                     图形界面（默认）");
            sb.AppendLine("  RobotToolChanger --gui               图形界面");
            sb.AppendLine("  RobotToolChanger --cli <命令>        命令行执行一条命令（多条命令用 --script 或交互模式）");
            sb.AppendLine("  RobotToolChanger --cli               命令行交互（REPL，Ctrl+C = 安全收尾）");
            sb.AppendLine();
            sb.AppendLine("全局开关:");
            sb.AppendLine("  --config <path>   工具快换配置 JSON（默认 exe 同级 tool_changer.json）");
            sb.AppendLine("  --deni <path>     GUI 导出的 config.deni（覆盖配置里的 deni 字段）");
            sb.AppendLine("  --nic <name>      网卡名/描述（留空 = 按 DENI Source MAC 自动匹配）");
            sb.AppendLine("  --log <path>      诊断日志路径（默认 %LocalAppData%\\DarraEtherCAT\\RobotToolChanger\\logs）");
            sb.AppendLine("  --script <path>   从脚本文件逐行执行命令");
            sb.AppendLine("  --json            机器可读 JSON 输出");
            sb.AppendLine("  --help, -h        本帮助；--version  版本");
            sb.AppendLine();
            sb.AppendLine("命令:");
            sb.AppendLine("  status                       状态 + WKC + 槽位 + 轴一次快照");
            sb.AppendLine("  slots                        工具槽位明细（身份 / phase / PDO / 逐站 WKC 探针）");
            sb.AppendLine("  axes                         机器人轴 J1..Jn 明细（CSP 实际值/目标值/跟随误差）");
            sb.AppendLine("  connect                      建总线并进 OP，登记工具槽位，起监督线程");
            sb.AppendLine("  disconnect                   停轨迹 → 受控下线 → 断开");
            sb.AppendLine("  rescan                       手动增量重建（HotSwapRebuild）+ 拓扑刷新");
            sb.AppendLine("  auto-rescan --on|--off [--interval <ms>]   插站自动重扫开关与周期");
            sb.AppendLine("  arm enable                   使能全部机器人轴（CSP，使能后保持位置）");
            sb.AppendLine("  arm start                    启动演示轨迹（要求全部槽位就绪 + 联锁未锁存）");
            sb.AppendLine("  arm hold                     保持位置：轨迹停，CSP 目标冻结，伺服保持使能");
            sb.AppendLine("  estop [--reason <文本>]      急停：0x0002 QuickStop → 有界等待 QuickStopActive → 0x0000 DisableVoltage（真断电）");
            sb.AppendLine("  ack                          操作员确认复位（槽位全部就绪 + 轴健康才放行）");
            sb.AppendLine("  out --slot <n> --field <名> --value <值>   写一个工具输出字段");
            sb.AppendLine("  watch [--seconds <n>]        周期打印快照，Ctrl+C 停");
            sb.AppendLine("  log-path                     打印诊断日志路径");
            sb.AppendLine("  quit                         安全收尾并退出");
            sb.AppendLine();
            sb.AppendLine("退出码:");
            sb.AppendLine("  0    成功；--help / --version 也算成功");
            sb.AppendLine("  1    未分类运行期异常");
            sb.AppendLine("  2    命令行参数错：未知开关 / 开关缺值 / 值不合法 / 未知命令");
            sb.AppendLine("  3    配置缺失：找不到 tool_changer.json 或 --config 指定的文件");
            sb.AppendLine("  4    配置里出现本案例不认识的键（拼错的键名不会被静默忽略）");
            sb.AppendLine("  5    配置内容非法：JSON 解析失败 / format 不符 / 槽位·从站·alias 重复 / 字段越界");
            sb.AppendLine("  6    连接或命令执行失败");
            sb.AppendLine("  7    安全联锁锁存，动作被拒绝");
            sb.AppendLine("  8    当前状态不允许该动作");
            sb.AppendLine("  130  Ctrl+C 中断");
            sb.AppendLine();
            sb.AppendLine("注意:");
            sb.AppendLine("  · 全部工具槽位就绪之前不允许启动轨迹；模块丢失/身份不符/配置失败/WKC 亏空会锁存安全联锁。");
            sb.AppendLine("  · 软件联锁不替代 STO / 急停硬件回路。");
            sb.AppendLine("  · 机器人轴必须是 CiA402 驱动器；工具模块 PDO 字节数与配置 modules[] 声明一致。");
            return sb.ToString();
        }

        public static string BuildVersionText()
        {
            return "RobotToolChanger " + typeof(CliArguments).Assembly.GetName().Version.ToString()
                + "（net472 x64 / Darra.EtherCAT.Master " + PackageVersionText() + "）";
        }

        private static string PackageVersionText()
        {
            // 直接读已加载的 SDK 程序集版本，而不是按本案例 csproj 的 <Version> 推导：
            // 两者一旦漂移（例如 PackageReference 已升、<Version> 未跟），--version 必须报告真值。
            try
            {
                return typeof(DarraEtherCAT).Assembly.GetName().Version.ToString(3);
            }
            catch (Exception)
            {
                return typeof(CliArguments).Assembly.GetName().Version.ToString(3);
            }
        }
    }
}
