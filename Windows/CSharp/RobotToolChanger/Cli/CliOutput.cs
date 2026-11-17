using System;
using System.Globalization;
using System.Text;
using RobotToolChanger.Control;

namespace RobotToolChanger.Cli
{
    /// <summary>
    /// CLI 输出。人读模式打对齐表格，--json 打单行 JSON 信封，两种模式都必须如实报错。
    /// 只做格式化：判据在控制层，本类不拼"能不能动"的结论。
    /// </summary>
    internal sealed class CliOutput
    {
        private readonly bool _json;

        public CliOutput(bool json)
        {
            _json = json;
        }

        public bool JsonMode { get { return _json; } }

        public void Line(string text)
        {
            if (_json) return;
            Console.Out.WriteLine(text ?? string.Empty);
        }

        public void Warn(string text)
        {
            if (_json) return;
            Console.Error.WriteLine("! warn  " + (text ?? string.Empty));
        }

        /// <summary>错误行：人读模式打 stderr，JSON 模式打 stdout 信封，脚本两种都能抓。</summary>
        public void Error(string code, string message, int exitCode)
        {
            if (_json)
                Console.Out.WriteLine(Envelope("error", message, code, exitCode));
            else
                Console.Error.WriteLine("! error  " + code + "  " + message);
        }

        public void Ok(string text)
        {
            if (_json)
                Console.Out.WriteLine(Envelope("ok", text, "ok", ExitCodes.Ok));
            else
                Console.Out.WriteLine(text ?? string.Empty);
        }

        // =====================================================================
        // 快照渲染（CLI 专用；UI 走表格控件，不复用这份文本）
        // =====================================================================

        public void RenderSummary(SessionSnapshot snap)
        {
            if (snap == null) return;
            if (_json)
            {
                Console.Out.WriteLine(Envelope("snapshot",
                    snap.StateText + " / " + snap.SafetyText, "snapshot", ExitCodes.Ok));
                return;
            }
            Line("状态        " + snap.StateText);
            Line("安全联锁    " + snap.SafetyText);
            Line("总线        master=" + snap.MasterStateText + " 聚合=" + snap.AggregatedStateText
                + " 真OP=" + (snap.IsRealOp ? "是" : "否") + " 周期数=" + snap.CycleCountText);
            Line("WKC         " + snap.WkcText);
            Line("WKC 基线    " + snap.WkcBaselineText);
            Line("从站        " + snap.SlaveCount.ToString(CultureInfo.InvariantCulture)
                + " 个，总线周期 " + snap.LoopCycleText);
            Line("配置        " + snap.ConfigPath);
            Line("DENI        " + snap.DeniPath + (string.IsNullOrEmpty(snap.NicName) ? string.Empty : ("  网卡=" + snap.NicName)));
            Line("重扫        累计 " + snap.RescanCount.ToString(CultureInfo.InvariantCulture)
                + " 次，最近 " + snap.LastRescanResultText + "，" + snap.LastRescanTimeLocal
                + "；自动重扫=" + (snap.AutoRescanEnabled ? "开" : "关") + "/" + snap.AutoRescanIntervalMs + "ms");
            if (!string.IsNullOrEmpty(snap.LastError)) Line("最近错误    " + snap.LastError);
        }

        public void RenderSlots(SessionSnapshot snap)
        {
            if (snap == null || snap.Slots == null) return;
            if (_json)
            {
                Console.Out.WriteLine(Envelope("slots", "槽位 " + snap.Slots.Length + " 个", "slots", ExitCodes.Ok));
                return;
            }
            Line("槽位  从站  alias   登记       模块        阶段        就绪  PDO           逐站探针");
            Line("----  ----  ------  ---------  ----------  ----------  ----  ------------  ------------------------------");
            foreach (SlotSnapshot s in snap.Slots)
            {
                Line(Pad(s.SlotNumber.ToString(CultureInfo.InvariantCulture), 6)
                    + Pad(s.SlaveIndex.ToString(CultureInfo.InvariantCulture), 6)
                    + Pad("0x" + s.Alias.ToString("X4", CultureInfo.InvariantCulture), 8)
                    + Pad(s.RegistrationText, 11)
                    + Pad(s.Kind, 12)
                    + Pad(s.PhaseText, 12)
                    + Pad(s.Ready ? "就绪" : "否", 6)
                    + Pad(s.IoBytesText, 14)
                    + s.ProbeText);
                Line("      身份 " + s.IdentityText);
                Line("      状态 " + s.StateText + " / " + s.AlStatusText
                    + (s.IsLost ? " / 实测掉线" : string.Empty) + " / WKC " + s.WcText);
                Line("      输入 " + s.InputsText);
                if (!string.IsNullOrEmpty(s.Detail)) Line("      说明 " + s.Detail);
            }
        }

        public void RenderAxes(SessionSnapshot snap)
        {
            if (snap == null || snap.Axes == null) return;
            if (_json)
            {
                Console.Out.WriteLine(Envelope("axes", "轴 " + snap.Axes.Length + " 个", "axes", ExitCodes.Ok));
                return;
            }
            if (snap.Axes.Length == 0)
            {
                // 轴对象在 connect 之后才建立；没连接就说"没配置 armSlaves"是没根据的断言。
                Line(snap.State == EngineState.Disconnected || snap.State == EngineState.Connecting
                    ? "尚未连接：机器人轴在 connect 之后才建立。"
                    : "没有可用的 CiA402 CSP 轴：检查 armSlaves 配置与从站的 CiA402 能力。");
                return;
            }
            Line("轴    从站  总线状态   驱动状态     模式   实际值        目标值        跟随误差");
            Line("----  ----  ---------  -----------  -----  ------------  ------------  ------------");
            foreach (AxisSnapshot a in snap.Axes)
            {
                Line(Pad(a.Name, 6)
                    + Pad(a.SlaveIndex.ToString(CultureInfo.InvariantCulture), 6)
                    + Pad(a.IsLost ? "IsLost" : a.EcStateText, 11)
                    + Pad(a.DriveStateText, 13)
                    + Pad(a.ModeText, 7)
                    + Pad(a.ActualText, 14)
                    + Pad(a.TargetText, 14)
                    + a.FollowingErrorText);
                if (!string.IsNullOrEmpty(a.Detail)) Line("      " + a.Detail);
            }
        }

        // =====================================================================
        // 文本工具
        // =====================================================================

        private static string Pad(string text, int width)
        {
            string s = text ?? string.Empty;
            // 中文按显示宽度补对齐：一个汉字算两列，否则表格会歪。
            int display = 0;
            for (int i = 0; i < s.Length; i++)
                display += s[i] > 0x2E80 ? 2 : 1;
            if (display >= width) return s + " ";
            return s.PadRight(width - (display - s.Length));
        }

        private static string Envelope(string kind, string message, string code, int exitCode)
        {
            return "{\"kind\":\"" + Escape(kind) + "\",\"code\":\"" + Escape(code)
                + "\",\"message\":\"" + Escape(message) + "\",\"exitCode\":"
                + exitCode.ToString(CultureInfo.InvariantCulture) + "}";
        }

        private static string Escape(string text)
        {
            var sb = new StringBuilder();
            foreach (char c in text ?? string.Empty)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
