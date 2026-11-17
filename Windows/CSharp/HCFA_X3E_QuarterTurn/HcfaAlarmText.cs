using System;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 禾川 X3E 状态栏报警文案。只写手册已确认的码；未收录的码如实说未收录，不编造原因。
    /// 厂商码来自 0x2115:2A（ESI 名 Fault code），CiA 错误来自 0x603F。
    /// </summary>
    internal static class HcfaAlarmText
    {
        public static string Format(int vendor2115, ushort error603F, ushort status6041, string driveState)
        {
            // CiA402 6041 低 7 位：0x08=Fault，0x0F=FaultReaction。厂商码与 603F 分开读。
            bool fault = (status6041 & 0x4F) == 0x08;
            if (vendor2115 == 0 && error603F == 0 && !fault)
                return null;

            string why;
            switch (vendor2115)
            {
                case 40:
                    why = "Err.040 伺服 ON 指令无效（表6-1，可复位，不存记录）。";
                    break;
                case 77:
                    why = "Err.077 通讯中断/丢 SYNC（表6-1）。PC 重启而伺服未断电会残留。";
                    break;
                case 79:
                    why = "Err.079 使能时无控制模式（表6-1）。";
                    break;
                case 78:
                    if (IsLeftover078(vendor2115, status6041))
                    {
                        why = "Err.078 是残留显示码，Fault 位已清，复位清不掉，不拦使能。";
                        break;
                    }
                    why = "厂商故障 Err.078。手册未收录原因；若 6041 仍是 Fault 可复位一次，清不掉就不要反复点复位。";
                    break;
                case 87:
                    why = "厂商故障 Err.087（0x2115:2A=87）。手册未收录该码原因；请先点故障复位，不能使能或运行。";
                    break;
                case 0:
                    why = fault
                        ? "CiA402 Fault，厂商码为 0。"
                        : "CiA 错误码非零，厂商码为 0。";
                    break;
                default:
                    why = "厂商故障码 Err." + vendor2115.ToString("D3") +
                        "（0x2115:2A=" + vendor2115 + "）。手册未收录该码原因。";
                    break;
            }

            string code = vendor2115 != 0 ? vendor2115.ToString() : "Fault";
            if (IsLeftover078(vendor2115, status6041))
                return "报警 78：" + why +
                    " 6041=0x" + status6041.ToString("X4") + " " + (driveState ?? "") +
                    " 603F=0x" + error603F.ToString("X4") + "。";
            return "报警 " + code + "：" + why +
                " 6041=0x" + status6041.ToString("X4") + " " + (driveState ?? "") +
                " 603F=0x" + error603F.ToString("X4") +
                "。请点「故障复位」，不要点使能或运行。";
        }

        public static bool IsLeftover078(int vendor2115, ushort status6041)
        {
            // 厂商显示码还在、Fault 位已清：残留码，不拦使能，复位也清不掉。
            int al = status6041 & 0x4F;
            return vendor2115 == 78 && al != 0x08 && al != 0x0F;
        }

        public static bool IsBlockingFault(int vendor2115, ushort error603F, ushort status6041)
        {
            // 只拦 CiA402 Fault / FaultReaction。残留 0x7500、厂商 078 在 Fault 位清掉后不拦使能。
            int al = status6041 & 0x4F;
            if (al == 0x08 || al == 0x0F)
                return true;
            return false;
        }
    }
}
