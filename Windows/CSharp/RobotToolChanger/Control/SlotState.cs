using System;
using System.Collections.Generic;
using System.Globalization;

namespace RobotToolChanger.Control
{
    /// <summary>
    /// 引擎对外状态。UI 与 CLI 只读这一个状态，不各自拼判据。
    /// </summary>
    public enum EngineState
    {
        Disconnected = 0,
        Connecting = 1,
        /// <summary>总线已到 OP，但工具槽位尚未全部就绪 / 机器人未使能。</summary>
        Connected = 2,
        /// <summary>槽位就绪、机器人可接受指令。</summary>
        Ready = 3,
        /// <summary>机器人轨迹正在跑。</summary>
        Running = 4,
        /// <summary>安全联锁已锁存（模块丢失 / 身份不符 / 驱动故障 / 急停等）。</summary>
        Faulted = 5,
        Disconnecting = 6
    }

    /// <summary>安全联锁触发原因。只有一套判定，UI 与 CLI 都读同一份结果。</summary>
    public enum SafetyTrigger
    {
        None = 0,
        ModuleLost,
        ModuleMismatch,
        ModuleConfigFailed,
        ArmLost,
        ArmDriveFault,
        FollowingError,
        WkcDeficit,
        EmergencyStop,
        OperatorHold
    }

    /// <summary>槽位生命周期。只是展示状态，安全动作由 SafetyInterlock 决定。</summary>
    public enum SlotPhase
    {
        Unknown = 0,
        /// <summary>槽位没有可用从站对象（Build 时未扫到 / 超出托管从站表）。</summary>
        Absent = 1,
        /// <summary>在位，正在读身份 / 应用配置。</summary>
        Present = 2,
        Configuring = 3,
        Ready = 4,
        /// <summary>曾经就绪，现在实测掉线。</summary>
        Lost = 5,
        /// <summary>身份读到了，但目录里没有匹配型号 / PDO 字节数不符 / SDO 配置失败。</summary>
        ConfigurationFailed = 6
    }

    /// <summary>一次安全锁存的完整证据（槽位、原因、时刻）。</summary>
    public sealed class SafetyFault
    {
        public SafetyTrigger Trigger { get; private set; }
        public string Code { get; private set; }
        public string Detail { get; private set; }
        public int SlotNumber { get; private set; }
        public int SlaveIndex { get; private set; }
        public DateTime TimestampUtc { get; private set; }

        public SafetyFault(SafetyTrigger trigger, string code, string detail, int slotNumber, int slaveIndex)
        {
            Trigger = trigger;
            Code = code ?? string.Empty;
            Detail = detail ?? string.Empty;
            SlotNumber = slotNumber;
            SlaveIndex = slaveIndex;
            TimestampUtc = DateTime.UtcNow;
        }

        public string ToText()
        {
            string where = SlotNumber > 0
                ? "槽位 " + SlotNumber + "（从站 " + SlaveIndex + "）"
                : (SlaveIndex > 0 ? "从站 " + SlaveIndex : "系统");
            return string.Format(CultureInfo.InvariantCulture,
                "{0} 于 {1:yyyy-MM-dd HH:mm:ss.fff}：{2}（{3}）",
                where, TimestampUtc.ToLocalTime(), Detail, Code);
        }
    }

    /// <summary>槽位快照（一次采集的不可变副本，UI/CLI 不直接碰 SDK）。</summary>
    public sealed class SlotSnapshot
    {
        public int SlotNumber { get; internal set; }
        public int SlaveIndex { get; internal set; }
        public int Alias { get; internal set; }
        public string RegistrationText { get; internal set; }
        public string Kind { get; internal set; }
        public string IdentityText { get; internal set; }
        public string StateText { get; internal set; }
        public string AlStatusText { get; internal set; }
        public bool IsLost { get; internal set; }
        public string WcText { get; internal set; }
        public string ProbeText { get; internal set; }
        public string IoBytesText { get; internal set; }
        public string InputsText { get; internal set; }
        public SlotPhase Phase { get; internal set; }
        public bool Ready { get; internal set; }
        public bool Faulted { get; internal set; }
        public string Detail { get; internal set; }
        public string LastChangeLocal { get; internal set; }

        public string PhaseText { get { return Describe(Phase); } }

        internal static string Describe(SlotPhase phase)
        {
            switch (phase)
            {
                case SlotPhase.Absent: return "缺失";
                case SlotPhase.Present: return "在位·待配置";
                case SlotPhase.Configuring: return "配置中";
                case SlotPhase.Ready: return "就绪";
                case SlotPhase.Lost: return "已掉线";
                case SlotPhase.ConfigurationFailed: return "配置失败";
                default: return "未知";
            }
        }
    }

    /// <summary>机器人轴快照（CiA402）。</summary>
    public sealed class AxisSnapshot
    {
        public int SlaveIndex { get; internal set; }
        public string Name { get; internal set; }
        public string EcStateText { get; internal set; }
        public bool IsLost { get; internal set; }
        public string DriveStateText { get; internal set; }
        public string ModeText { get; internal set; }
        public string ActualText { get; internal set; }
        public string TargetText { get; internal set; }
        public string FollowingErrorText { get; internal set; }
        public bool PdoReady { get; internal set; }
        public bool Enabled { get; internal set; }
        public bool Faulted { get; internal set; }
        public string Detail { get; internal set; }
    }

    /// <summary>
    /// 一拍完整快照。所有字段都来自 SDK 实读或控制层状态机；
    /// 读不到的字段统一写"未知/不可读"，绝不用 0 冒充。
    /// </summary>
    public sealed class SessionSnapshot
    {
        public DateTime TimestampLocal { get; internal set; }
        public EngineState State { get; internal set; }
        public string StateText { get; internal set; }
        public string SafetyText { get; internal set; }
        public bool FaultLatched { get; internal set; }
        public string FaultText { get; internal set; }
        public string FaultTimeLocal { get; internal set; }

        public string MasterStateText { get; internal set; }
        public string AggregatedStateText { get; internal set; }
        public bool IsRealOp { get; internal set; }
        public string CycleCountText { get; internal set; }

        public int WkcActual { get; internal set; }
        public int WkcExpected { get; internal set; }
        public int WkcBaseline { get; internal set; }
        public int WkcDeficitVsBaseline { get; internal set; }
        public bool WkcKnown { get; internal set; }
        public string WkcText { get; internal set; }
        public string WkcBaselineText { get; internal set; }

        public int RescanCount { get; internal set; }
        public int LastRescanResult { get; internal set; }
        public string LastRescanResultText { get; internal set; }
        public string LastRescanTimeLocal { get; internal set; }
        public bool AutoRescanEnabled { get; internal set; }
        public int AutoRescanIntervalMs { get; internal set; }
        public int WkcProbeMode { get; internal set; }

        public string ConfigPath { get; internal set; }
        public string DeniPath { get; internal set; }
        public string NicName { get; internal set; }
        public int SlaveCount { get; internal set; }
        public string LoopCycleText { get; internal set; }
        public string LastError { get; internal set; }

        public SlotSnapshot[] Slots { get; internal set; }
        public AxisSnapshot[] Axes { get; internal set; }

        internal SessionSnapshot()
        {
            Slots = new SlotSnapshot[0];
            Axes = new AxisSnapshot[0];
        }

        public SlotSnapshot FindSlot(int slotNumber)
        {
            for (int i = 0; i < Slots.Length; i++)
                if (Slots[i].SlotNumber == slotNumber) return Slots[i];
            return null;
        }

        /// <summary>
        /// 全部工具槽位就绪。README §安全策略承诺"全部槽位就绪后机器人才允许启动轨迹"，
        /// UI/CLI 的按钮可用性只读这一位；真正的放行判据仍在 ToolChangerSession.ArmStart。
        /// </summary>
        public bool AllSlotsReady
        {
            get
            {
                for (int i = 0; i < Slots.Length; i++)
                    if (!Slots[i].Ready) return false;
                return true;
            }
        }
    }

    /// <summary>控制层内部的可变槽位状态；只在控制线程里写。</summary>
    internal sealed class SlotState
    {
        public SlotDefinition Definition;
        public SlotPhase Phase = SlotPhase.Unknown;
        public string Kind = "未配置";
        public ModuleProfile Profile;
        public ModuleIdentity InstalledIdentity;
        public ModuleIdentity LastReadyIdentity;
        public ModuleIdentity LastIdentitySeen;
        public int IdentityStableCount;
        public DateTime IdentityStableSinceUtc = DateTime.MinValue;
        public bool ProfileApplied;
        public ModuleIdentity AppliedIdentity;
        public bool IdentityConflict;
        public bool Ready;
        public bool Faulted;
        public string Detail = string.Empty;
        public DateTime LastChangeUtc = DateTime.UtcNow;
        public bool EverSeen;
        public bool LossLatched;
        public bool RecoveryLogged;
        public bool UnknownLogged;
        public int LastProbeActual = -1;
        public int LastProbeExpected = -1;
        public int LastProbeAgeMs = -1;
        public string LastWcText = "未知";
        public string LastAlText = "未知";
        public string LastStateText = "未知";
        public string LastIoText = "—";
        public string LastInputsText = "—";
        public bool LastIsLost;
        public int ConsecutivePresent;
        public int ConsecutiveAbsent;

        public void SetPhase(SlotPhase phase, string detail)
        {
            if (Phase != phase)
            {
                Phase = phase;
                LastChangeUtc = DateTime.UtcNow;
            }
            if (!string.IsNullOrEmpty(detail)) Detail = detail;
        }
    }

    internal static class SnapshotText
    {
        public static string UtcToLocal(DateTime utc)
        {
            if (utc == DateTime.MinValue) return "未发生";
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        }
    }
}
