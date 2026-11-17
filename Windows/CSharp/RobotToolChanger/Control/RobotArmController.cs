using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using DarraEtherCAT_Master;
using SlaveType = DarraEtherCAT_Master.DarraEtherCAT.Slave;
using Cia402 = DarraEtherCAT_Master.CiA402Instance;

namespace RobotToolChanger.Control
{
    internal enum ArmEventKind
    {
        SlaveLost = 0,
        DriveFault = 1,
        FollowingError = 2,
        ModeRejected = 3,
        EnableLost = 4,
        CycleException = 5
    }

    internal sealed class ArmEvent
    {
        public ArmEventKind Kind;
        public int SlaveIndex;
        public string Detail;
        public DateTime Utc = DateTime.UtcNow;
    }

    /// <summary>
    /// 机器人轴（CiA402 CSP）。只用 SDK 的公开高层封装：
    ///   slave.CoE.CiA402 的 OperationMode / Enable / Controlword / Statusword /
    ///   TargetPosition / PositionActual / StateDrive / HasFault。
    ///
    /// 时间基准：运动环挂在 SDK 的 PDO 周期同步回调（<c>master.Events.ProcessDataCyclicSync</c>）上，
    /// 由总线周期驱动 —— 不是用户态定时器。轨迹相位 = 回调次数 × <c>master.LoopCycle</c>，
    /// 周期值只读自 SDK，本类不写死拍长。回调在 PDO 线程内直接执行（约束 &lt;100µs），
    /// 所以里面只做"读 PDO 内存 → 算目标 → 写 0x607A"；字符串、日志、SDO、文件 IO 全部
    /// 下放到 <c>HousekeepingLoop</c> 非实时线程。
    ///
    /// 关键安全行为（唯一实现，UI/CLI 共用）：
    ///   · 掉模块 → 会话调 <see cref="HoldPosition"/>：轨迹立即停，CSP 目标冻结在最后一拍目标，
    ///     伺服保持使能。不继续跑轨迹，也不贸然断电（带载六轴断电可能下坠）。
    ///   · 操作员急停 → <see cref="EmergencyStop"/>：QuickStop + DisableVoltage（真断电）。
    ///   · 跟随误差超限 → 产生事件，由会话锁存安全故障并调用 <see cref="EmergencyStop"/> 升级。
    ///
    /// 本类不碰工具槽位、不判模块身份，避免和控制层重复。
    /// </summary>
    internal sealed class RobotArmController : IDisposable
    {
        // ── 时序常量 ────────────────────────────────────────────────────────────
        // 运动本身（算目标 + 写 0x607A）由 SDK 的 PDO 周期同步回调逐总线周期推进，没有固定周期值。
        // 下面这些是"节流类"动作的**毫秒意图**，运行期一律折算成周期数
        //   N = ms × 1e6 / master.LoopCycle(ns)
        // 见 ApplyLoopCycle —— 周期值只来自 master.LoopCycle，本文件不写死任何拍长。
        private const int FollowingErrorConfirmMs = 30;     // 跟随误差去抖窗（原"连续 3 拍 @10ms"）
        private const int ModeRecheckMs = 250;              // 0x6061 未进 TxPDO 时的 SDO 复查间隔
        private const int DriveErrorCodeRecheckMs = 500;    // 0x603F 复查间隔（SDK 只提供 SDO 读）
        // 急停 QuickStop 序列的有界等待预算：0x0002 后等状态字进 QuickStopActive 最多 1 s。
        // 依据：本案例演示轨迹峰速 ~1257 counts/s（幅值 2000、0.1 Hz），常规 0x6085 斜坡远小于 1 s；
        // 预算必须有限，驱动器不响应时不能让急停路径卡死（与 Furuta StepControlledStop 同思路，预算是 1 s）。
        private const int QuickStopConfirmBudgetMs = 1000;
        private const int QuickStopPollMs = 10;
        // 非实时管家线程的唤醒粒度：只做遥测格式化 / SDO 复查 / 事件落库，不产生运动目标。
        private const int HousekeepingPeriodMs = 10;
        // RT → 非实时线程的故障环形队列（2 的幂）。满了就直接丢并计数，绝不阻塞 PDO 线程。
        private const int RtFaultRingCapacity = 64;
        // 非实时线程等 RT 退出"当拍步骤"的上限：RT 一步 <100µs，正常 0~1 个周期内必然退出。
        private const int ControlQuiesceTimeoutMs = 200;

        // RT 数值快照的位标志（不存字符串 —— 字符串格式化会分配堆内存，禁止出现在 PDO 线程）。
        private const int RtFlagHasActual = 1;
        private const int RtFlagEnabled = 2;
        private const int RtFlagFaulted = 4;
        private const int RtFlagActualReadFault = 8;
        // RtFaultRecord.Code 在 CycleException 下的子码：0x6064 实际位置读失败（区别于其它周期异常）。
        private const int RtCodeActualReadFault = 1;

        private enum RtAxisPhase
        {
            Idle = 0,         // 未 armed / 不可命令：只由管家线程刷遥测
            Trajectory = 1,   // 当拍按轨迹写了 0x607A
            Hold = 2,         // 当拍写了冻结目标
            Frozen = 3        // 被安全判据拦下：当拍没有写 0x607A
        }

        private sealed class Axis
        {
            public int SlaveIndex;
            public string Name;
            public SlaveType Slave;
            public Cia402 Cia;
            public string UnavailableReason;

            // 遥测缓存（只有控制线程写，快照线程读；用 _telemetryGate 保护）
            public string EcStateText = "未知";
            public bool IsLost;
            public string DriveStateText = "未知";
            public string ModeText = "未知";
            public string ActualText = "未知";
            public string TargetText = "未知";
            public string FollowingErrorText = "未知";
            public bool PdoReady;
            public bool Enabled;
            public bool Faulted;
            public string Detail = string.Empty;

            // ── RT（PDO 周期回调）与管家线程的共享面 ────────────────────────────
            // 下面这些布尔/整数都是"单字段原子读写"，RT 只读、管家线程只写（ModeMismatch 两边都会置位，
            // 是幂等闩锁）。RT 绝不读 slave.IsLost / slave.State：两者都是 native 调用，且无实测证据时
            // GetSlaveState 会现场刷一帧总线（config_startup.c:2131），放在 PDO 线程里等于周期内发帧。
            public volatile bool RtCanCommand;    // 管家线程判定：可写 0x607A（Cia≠null ∧ PDO 就绪 ∧ 未掉线 ∧ 干净 OP）
            public volatile bool PdoOffsetsResolved; // 控制字/目标位置/状态字/实际位置四个 PDO 偏移都已解析
            public volatile bool ModesDisplayInPdo;  // 0x6061 在 TxPDO → RT 可零总线开销逐周期复查
            public volatile bool ModeMismatch;       // 运行期模式丢失闩锁：只有 EnableAll 回读确认 CSP 才清
            public volatile bool ErrorCodeVeto;      // 0x603F 判据结论：读到非 0 或读失败 → 当拍禁止写目标
            public volatile int RtPhase;             // RtAxisPhase：管家线程据此组织遥测文案

            // RT 数值快照（PDO 线程写、管家线程读；不存字符串、不加锁）。
            // 单字段读写原子；跨字段最多差一个周期（1 ms 量级），遥测显示可以接受。
            public ushort RtStatusword;
            public int RtActual;
            public int RtTarget;
            public int RtFollowingError;
            public int RtFlags;

            // 运动状态（RT 写，控制序列在 QuiesceRt 之后写）
            public int Home;
            public int LastTarget;
            public int Actual;
            public int FollowingError;
            public bool HasActual;
            public bool HasTarget;
            public bool LostReported;
            // 0x6064 读失败事件只上报一次，避免逐周期刷事件队列/日志。
            public bool ActualReadFaultReported;
            // 状态字故障 / 使能丢失去抖：1 kHz 下故障持续时不能每拍都上报。
            public bool FaultReported;
            public bool EnableLostReported;
            public int RtFollowingErrorStreak;    // 只在 RT 线程改

            // 运行期安全复查状态（只在管家线程改）
            public long ModeRecheckAtCycle;       // 下次允许 SDO 复查 0x6061 的总线周期号
            public long ErrorCodeCheckAtCycle;    // 下次允许 SDO 复查 0x603F 的总线周期号
            public int ErrorCodeReadState;        // 0=未观测 1=可读 2=读失败哨兵 0xFFFF（不可用）
            public bool ErrorCodeReadFault;       // 最近一次读 0x603F 抛异常：不能证明无错，按故障禁止写目标
            public ushort ObservedErrorCode;      // 最近一次成功读到的 0x603F（0=无错误）
            public ushort LastReportedErrorCode;  // 已上报的 0x603F；只在码值跃变时再上报，防事件队列刷屏
            public string ModeTextCache = "未知";  // 0x6061 不在 TxPDO 时，遥测用最近一次 SDO 复查的结论（避免周期性 SDO）
        }

        private readonly ToolChangerConfig _config;
        private readonly SafetyInterlock _safety;
        private readonly Action<string> _log;
        private readonly object _ioGate = new object();
        private readonly object _telemetryGate = new object();
        private readonly ConcurrentQueue<ArmEvent> _events = new ConcurrentQueue<ArmEvent>();
        private readonly Axis[] _axes;

        private DarraEtherCAT _master;
        private Thread _thread;                     // 非实时管家线程（遥测/SDO 复查/事件落库）
        private ProcessDataCyclicSyncEventHandler _cycleHandler;   // 保留委托实例，Dispose 时对称退订
        private volatile bool _stop;
        private volatile bool _holdRequested;
        private volatile bool _estopRequested;
        private volatile bool _trajectoryRunning;
        private long _trajectoryStartCycle;         // 轨迹起点 = 总线周期号（不是墙钟）
        private int _rampCycles;                    // RampSeconds 折算出的周期数
        private int _followingErrorConfirmCycles;   // FollowingErrorConfirmMs 折算出的周期数
        private int _modeRecheckCycles;             // ModeRecheckMs 折算出的周期数
        private int _driveErrorCodeRecheckCycles;   // DriveErrorCodeRecheckMs 折算出的周期数
        private uint _loopCycleNs;                  // 唯一时间基准来源：master.LoopCycle
        private double _secondsPerCycle;            // = _loopCycleNs / 1e9
        private long _cycleCount;                   // PDO 回调每进一次 +1（RT 写、其他线程 Volatile 读）
        private int _rtInStep;                      // 1 = RT 正在当拍步骤内（0/1，非实时线程据此静默）
        private int _commandArmed;                  // 1 = 允许 RT 写 0x607A（控制序列期间必须为 0）
        private readonly RtFaultRecord[] _rtFaults = new RtFaultRecord[RtFaultRingCapacity];
        private int _rtFaultHead;                   // 只由 RT 写
        private int _rtFaultTail;                   // 只由管家线程写
        private long _rtFaultDropped;               // 环形队列满时的丢弃计数（RT 用 Interlocked 累加）
        private double _amplitude;
        private double _frequencyHz;
        private bool _disposed;
        private long _lastCycleEventTick;

        /// <summary>RT → 管家线程的故障记录：只带数值和异常引用，不带已格式化字符串（字符串格式化会分配堆）。</summary>
        private struct RtFaultRecord
        {
            public int Kind;          // ArmEventKind
            public int SlaveIndex;
            public int Code;          // 语义随 Kind：0x603F 错误码 / 跟随误差 / 观测到的模式
            public int Aux;           // 附加量（如跟随误差上限）
            public Exception Exception;   // CycleException 用：只存引用，不分配
        }

        public RobotArmController(ToolChangerConfig config, SafetyInterlock safety, Action<string> log)
        {
            if (config == null) throw new ArgumentNullException("config");
            if (safety == null) throw new ArgumentNullException("safety");
            _config = config;
            _safety = safety;
            _log = log ?? delegate { };
            _amplitude = config.AmplitudeCounts;
            _frequencyHz = config.FrequencyHz;
            _axes = new Axis[config.ArmSlaves.Length];
            for (int i = 0; i < _axes.Length; i++)
            {
                _axes[i] = new Axis();
                _axes[i].SlaveIndex = config.ArmSlaves[i];
                _axes[i].Name = "J" + (i + 1);
                // 复查时点要等 master.LoopCycle 已知才能折算成周期数，见 Configure / ApplyLoopCycle。
                _axes[i].ModeMismatch = false;
                _axes[i].ErrorCodeVeto = false;
            }
        }

        public bool HasAxes { get { return _axes.Length > 0; } }

        /// <summary>至少有一个轴具备 CSP 所需的 PDO 实时通道；false = 本机没有可用机器人轴。</summary>
        public bool AnyUsable
        {
            get
            {
                lock (_telemetryGate)
                {
                    for (int i = 0; i < _axes.Length; i++)
                        if (_axes[i].Slave != null && _axes[i].PdoReady) return true;
                    return false;
                }
            }
        }

        /// <summary>所有轴都具备 PDO 实时通道且已使能。</summary>
        public bool AllEnabled
        {
            get
            {
                lock (_telemetryGate)
                {
                    if (_axes.Length == 0) return false;
                    for (int i = 0; i < _axes.Length; i++)
                        if (!_axes[i].Enabled || _axes[i].Faulted) return false;
                    return true;
                }
            }
        }

        /// <summary>
        /// 连接总线后调用：绑定轴对象、初始化 PDO 偏移、判断是否具备 CSP 实时通道。
        /// 不使能、不发运动命令。失败只把轴标记为不可用并返回 false（不阻止工具快插演示）。
        /// </summary>
        public bool Configure(DarraEtherCAT master, out string error)
        {
            if (master == null) { error = "主站为空。"; return false; }
            UnsubscribeCycleCallback();
            _master = master;
            error = null;
            bool anyUsable = false;

            // 时间基准唯一来源 = master.LoopCycle（ENI 配置的 PDO 交换周期，未配置时 SDK 默认 1 ms）。
            // 这里只读一次并折算节流周期数；轨迹相位按"回调次数 × LoopCycle"推进，不读墙钟。
            try { _loopCycleNs = master.LoopCycle; }
            catch (Exception ex)
            {
                _loopCycleNs = 0;
                Log("读 master.LoopCycle 失败（时间基准不可用）：" + ToolChangerConfig.Describe(ex));
            }
            ApplyLoopCycle();
            Log(string.Format(CultureInfo.InvariantCulture,
                "运动环改由总线周期驱动：LoopCycle={0} ns；节流折算 跟随误差去抖={1} 拍、0x6061 复查={2} 拍、0x603F 复查={3} 拍。",
                _loopCycleNs, _followingErrorConfirmCycles, _modeRecheckCycles, _driveErrorCodeRecheckCycles));

            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                int idx = axis.SlaveIndex;
                if (idx < 1 || idx > master.SlaveCount)
                {
                    axis.UnavailableReason = "从站 " + idx + " 不在托管从站表（Build 时未扫到）";
                    SetTelemetry(axis, "未知", true, "不可用", "不可用", "未知", "未知", "未知", false, false, true, axis.UnavailableReason);
                    Log("[轴 " + axis.Name + "] " + axis.UnavailableReason);
                    continue;
                }
                axis.Slave = master.Slaves[idx - 1];
                try
                {
                    axis.Name = string.IsNullOrWhiteSpace(axis.Slave.Name) ? ("J" + (i + 1)) : axis.Slave.Name;
                    axis.Cia = axis.Slave.CoE == null ? null : axis.Slave.CoE.CiA402;
                }
                catch (Exception ex)
                {
                    axis.Cia = null;
                    axis.UnavailableReason = "探测 CiA402 失败：" + ToolChangerConfig.Describe(ex);
                }

                if (axis.Cia == null)
                {
                    if (string.IsNullOrEmpty(axis.UnavailableReason))
                        axis.UnavailableReason = "该从站不是 CiA402 驱动器（0x1000 设备档案不可读或不为 402）";
                    SetTelemetry(axis, "未知", false, "不可用", "不可用", "未知", "未知", "未知", false, false, true, axis.UnavailableReason);
                    Log("[轴 " + axis.Name + "] 从站 " + idx + " 不可用：" + axis.UnavailableReason);
                    continue;
                }

                // PDO 偏移解析：必须在 OP 下做；失败只是"暂时读不到"，不锁存成永久不可用。
                try { axis.Cia.InitializePdoOffsets(); }
                catch (Exception ex)
                {
                    axis.UnavailableReason = "PDO 偏移解析异常：" + ToolChangerConfig.Describe(ex);
                }

                bool pdoReady = SafeHasPdo(axis);
                if (!pdoReady)
                {
                    // 给一个短窗口再试一次（刚进 OP 时映射可能还没落地）。
                    for (int retry = 0; retry < 20 && !pdoReady; retry++)
                    {
                        Thread.Sleep(50);
                        try { axis.Cia.InitializePdoOffsets(); } catch (Exception) { }
                        pdoReady = SafeHasPdo(axis);
                    }
                }

                axis.PdoReady = pdoReady;
                if (!pdoReady)
                {
                    axis.PdoOffsetsResolved = false;
                    axis.ModesDisplayInPdo = false;
                    axis.UnavailableReason = "缺少 CSP 所需的 PDO 实时对象（控制字/目标位置/状态字/实际位置）";
                    Log("[轴 " + axis.Name + "] 从站 " + idx + " 不可用：" + axis.UnavailableReason);
                }
                else
                {
                    // 四件套偏移已解析 = RT 回调里读状态字/实际位置、写目标位置都是纯内存访问。
                    axis.PdoOffsetsResolved = true;
                    axis.ModesDisplayInPdo = SafeModesDisplayInPdo(axis);
                    axis.UnavailableReason = null;
                    anyUsable = true;
                }
                SetTelemetry(axis, axis.Slave.State.ToString(), axis.Slave.IsLost, "未使能", "未知",
                    "未知", "未知", "未知", pdoReady, false, false, axis.UnavailableReason ?? string.Empty);
            }

            // 复查时点按轴错峰：否则 6 轴会在同一拍串行做完 0x6061 / 0x603F 的 SDO 往返。
            for (int i = 0; i < _axes.Length; i++)
                SchedulePeriodicChecks(_axes[i], i, Volatile.Read(ref _cycleCount));

            // 运动环 = SDK 的 PDO 周期同步回调（在 PDO 线程内、与总线周期同拍执行）。
            SubscribeCycleCallback();

            if (_thread == null)
            {
                _thread = new Thread(HousekeepingLoop);
                _thread.IsBackground = true;
                _thread.Name = "RobotToolChanger.Housekeeping";
                _thread.Priority = ThreadPriority.Normal;
                _thread.Start();
            }

            error = anyUsable ? null : "没有可用的 CiA402 CSP 轴；工具快插监控仍可运行，但机器人运动不可用。";
            return anyUsable;
        }

        /// <summary>使能所有轴：CSP 模式 → Enable。返回 false 时不留下半使能状态。</summary>
        public bool EnableAll(out string error)
        {
            error = null;
            if (_master == null || _master.IsDisposed) { error = "主站未连接。"; return false; }
            string safetyReason;
            if (!_safety.EnsureMotionAllowed(out safetyReason)) { error = safetyReason; return false; }

            // 进入控制段：先撤掉 RT 的命令许可，再等 RT 退出"当拍步骤"，
            // 之后这里对 CiA402 状态机的每一步都不会被 PDO 线程的写目标打断。
            QuiesceRt();

            lock (_ioGate)
            {
                // 先确认所有轴可用，避免"前两轴使能成功、第三轴失败"的半状态。
                for (int i = 0; i < _axes.Length; i++)
                {
                    if (_axes[i].Cia == null || !_axes[i].PdoReady)
                    {
                        error = "轴 " + _axes[i].Name + " 不可用：" + (_axes[i].UnavailableReason ?? "PDO 未就绪");
                        return false;
                    }
                }

                for (int i = 0; i < _axes.Length; i++)
                {
                    Axis axis = _axes[i];
                    try
                    {
                        if (_estopRequested)
                        {
                            error = "使能过程中收到急停请求，已中止。";
                            DisableAllLocked(true);
                            return false;
                        }
                        if (axis.Slave.IsLost || !IsCleanOp(axis.Slave.State))
                        {
                            error = "轴 " + axis.Name + " 不在 OP（当前 " + axis.Slave.State + "），拒绝使能。";
                            DisableAllLocked(false);
                            return false;
                        }

                        axis.Cia.OperationMode = ModeCiA402.CSP;
                        bool modeOk = false;
                        for (int retry = 0; retry < 25; retry++)
                        {
                            if (_estopRequested) break;
                            if (axis.Cia.OperationMode == ModeCiA402.CSP) { modeOk = true; break; }
                            Thread.Sleep(20);
                        }
                        if (_estopRequested)
                        {
                            error = "使能过程中收到急停请求，已中止。";
                            DisableAllLocked(true);
                            return false;
                        }
                        if (!modeOk)
                        {
                            error = "轴 " + axis.Name + " 拒绝 CSP 模式（0x6061 实测 " + axis.Cia.OperationMode + "）。";
                            DisableAllLocked(false);
                            return false;
                        }

                        // 有界重试：软件急停无法打断 SDK 内部状态机，重试次数压到 3 次以缩短最坏等待。
                        if (!axis.Cia.Enable(3))
                        {
                            error = "轴 " + axis.Name + " 使能失败（状态 " + axis.Cia.StateDrive + "）。";
                            DisableAllLocked(false);
                            return false;
                        }

                        int actualPosition;
                        if (!TryReadActualPosition(axis, out actualPosition))
                        {
                            error = "轴 " + axis.Name + " 实际位置 0x6064 读失败（SDK 读失败哨兵）；"
                                + "拒绝在未知位置使能。";
                            DisableAllLocked(false);
                            return false;
                        }
                        axis.Actual = actualPosition;
                        axis.Home = axis.Actual;
                        axis.LastTarget = axis.Actual;
                        axis.HasActual = true;
                        axis.HasTarget = true;
                        axis.RtFollowingErrorStreak = 0;
                        // 使能序列刚刚写过 0x6060 并回读确认 CSP，这里清运行期模式复查的旧结论；
                        // 0x603F 已上报记录清零，重使能后仍报错会重新上报（安全判据不因重试被吞）。
                        axis.ModeMismatch = false;
                        axis.ErrorCodeVeto = false;
                        SchedulePeriodicChecks(axis, i, Volatile.Read(ref _cycleCount));
                        axis.ActualReadFaultReported = false;
                        axis.ObservedErrorCode = 0;
                        axis.LastReportedErrorCode = 0;
                        axis.ErrorCodeVeto = false;
                        axis.FaultReported = false;
                        axis.EnableLostReported = false;
                        axis.ModeTextCache = ModeCiA402.CSP.ToString();   // 刚刚回读确认过 CSP
                        SetTelemetry(axis, axis.Slave.State.ToString(), false, axis.Cia.StateDrive.ToString(),
                            axis.Cia.OperationMode.ToString(), axis.Actual.ToString(CultureInfo.InvariantCulture),
                            axis.LastTarget.ToString(CultureInfo.InvariantCulture), "0", true, true, false, string.Empty);
                    }
                    catch (Exception ex)
                    {
                        error = "轴 " + axis.Name + " 使能异常：" + ToolChangerConfig.Describe(ex);
                        DisableAllLocked(false);
                        return false;
                    }
                }
            }
            _holdRequested = true;   // 使能后默认保持位置，不自动跑轨迹
            _trajectoryRunning = false;
            ArmRt();                 // 使能完成才允许 PDO 线程写 0x607A
            Log("机器人轴已使能（CSP），当前保持位置。");
            return true;
        }

        /// <summary>
        /// 启动演示轨迹。要求已使能、幅值已配置、行程限位已配置且包络在限位内、安全联锁未锁存。
        /// 唯一的运动启动入口，行程限位与模式复查都在这里收口（不另开旁路命令）。
        /// </summary>
        public bool StartTrajectory(out string error)
        {
            error = null;
            string safetyReason;
            if (!_safety.EnsureMotionAllowed(out safetyReason)) { error = safetyReason; return false; }
            if (_amplitude <= 0)
            {
                error = "amplitudeCounts=0：未配置运动幅值，拒绝启动轨迹（本案例不猜安全幅值）。";
                return false;
            }
            if (!_config.HasTravelLimits)
            {
                error = "未配置行程限位：tool_changer.json 需要为每个轴提供 minPositionCounts / maxPositionCounts"
                    + "（每轴一个值，单位=驱动位置单位）。本案例不会在未知机械行程下启动轨迹。";
                return false;
            }
            if (!AllEnabled)
            {
                error = "机器人轴未全部使能，先执行 arm enable。";
                return false;
            }
            if (_loopCycleNs == 0)
            {
                // 轨迹相位 = 回调次数 × LoopCycle。周期为 0 就没有时间基准，宁可拒绝启动，
                // 也不能退回"墙钟猜一个周期"—— 那等于把运动环重新变成用户态定时器。
                error = "master.LoopCycle = 0（总线周期未配置）：逐周期轨迹没有时间基准，拒绝启动。";
                return false;
            }

            // 进入控制段：撤掉 RT 命令许可并等它退出当拍步骤；无论成功失败都在 finally 里恢复。
            bool wasArmed = QuiesceRt();
            try
            {
                lock (_ioGate)
                {
                    for (int i = 0; i < _axes.Length; i++)
                    {
                        Axis axis = _axes[i];
                        if (axis.ModeMismatch)
                        {
                            // 上一次运行期复查已判到 0x6061 不是 CSP：必须重新 arm enable 让使能序列
                            // 重新写 0x6060 并回读确认，不能靠"这次说不定好了"直接开跑。
                            error = "轴 " + axis.Name + " 的运行期模式复查仍判到 0x6061 不是 CSP，先执行 arm enable 重新确认 CSP。";
                            return false;
                        }
                        if (axis.Cia == null || !axis.PdoReady)
                        {
                            error = "轴 " + axis.Name + " 不可用：" + (axis.UnavailableReason ?? "PDO 未就绪");
                            return false;
                        }
                    }

                    // 先读每轴实际位置（本次轨迹的 Home），校验包络后再落状态；校验不过不留半改状态。
                    var homes = new int[_axes.Length];
                    for (int i = 0; i < _axes.Length; i++)
                    {
                        int home;
                        if (!TryReadActualPosition(_axes[i], out home))
                        {
                            // 0x6064 读失败时 SDK 返回 -1 哨兵；拿它当 Home 会把行程包络校验和
                            // 后续目标位置全部建立在假值上，必须拒绝启动。
                            error = "轴 " + _axes[i].Name + " 实际位置 0x6064 读失败（SDK 读失败哨兵），"
                                + "拒绝在未知位置启动轨迹。";
                            return false;
                        }
                        homes[i] = home;
                    }

                    if (!TryCheckTravelEnvelope(homes, out error)) return false;

                    for (int i = 0; i < _axes.Length; i++)
                    {
                        Axis axis = _axes[i];
                        axis.Actual = homes[i];
                        axis.Home = homes[i];
                        axis.LastTarget = homes[i];
                        axis.HasActual = true;
                        axis.HasTarget = true;
                        axis.RtFollowingErrorStreak = 0;
                        axis.ActualReadFaultReported = false;
                    }
                    // 起点取"此刻的总线周期号"：RT 回调每进一次 +1，斜坡/相位全部按周期数推进。
                    _trajectoryStartCycle = Interlocked.Read(ref _cycleCount);
                    _rampCycles = MsToCycles(_config.RampSeconds * 1000.0);
                    _holdRequested = false;
                    _trajectoryRunning = true;
                }
                Log("机器人轨迹启动：幅值=" + _config.AmplitudeCounts.ToString(CultureInfo.InvariantCulture)
                    + " counts，频率=" + _config.FrequencyHz.ToString("0.###", CultureInfo.InvariantCulture)
                    + " Hz，斜坡=" + _config.RampSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s。"
                    + "行程限位已校验（每轴 home±amplitude 落在 [minPositionCounts, maxPositionCounts] 内）。");
                return true;
            }
            finally
            {
                // 失败路径也要恢复原来的命令许可：否则"arm start 被拒"会连带把保持位置的目标流停掉。
                if (wasArmed) ArmRt();
            }
        }

        /// <summary>
        /// 行程限位门：逐轴校验 Home ± Amplitude 是否落在 [minPositionCounts, maxPositionCounts] 内。
        /// 越界或未配置限位一律拒绝启动 —— 不夹取到限位、不猜安全幅值（夹取会掩盖配置错误，
        /// 现场看到的是"机器在限位上磨"，而不是"配置错了"）。
        /// 用 long 计算：Home ± Amplitude 在 int 边界会溢出，溢出后的值可能把越界判成合法。
        /// </summary>
        private bool TryCheckTravelEnvelope(int[] homes, out string error)
        {
            error = null;
            if (!_config.HasTravelLimits)
            {
                error = "未配置行程限位：tool_changer.json 需要为每个轴提供 minPositionCounts / maxPositionCounts"
                    + "（每轴一个值，单位=驱动位置单位）。本案例不会在未知机械行程下启动轨迹。";
                return false;
            }
            if (homes == null || homes.Length != _axes.Length)
            {
                error = "行程校验输入与轴数量不一致（内部错误）。";
                return false;
            }

            long amplitude = _config.AmplitudeCounts;
            for (int i = 0; i < _axes.Length; i++)
            {
                long min = _config.MinPositionCounts[i];
                long max = _config.MaxPositionCounts[i];
                long home = homes[i];
                long low = home - amplitude;
                long high = home + amplitude;
                if (low < min || high > max)
                {
                    error = string.Format(CultureInfo.InvariantCulture,
                        "轴 {0}（从站 {1}）目标包络 [{2}..{3}] 超出行程限位 [{4}..{5}]："
                        + "home={6}，amplitudeCounts={7}。拒绝启动轨迹；请把机器人移到行程内，或按机械图纸修正 minPositionCounts / maxPositionCounts。",
                        _axes[i].Name, _axes[i].SlaveIndex, low, high, min, max, home, amplitude);
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 保持位置：轨迹立即停，CSP 目标冻结在最后一拍目标，伺服保持使能。
        /// 由会话在模块丢失/身份不符/跟随误差等安全事件时调用。
        /// </summary>
        public void HoldPosition(string reason)
        {
            bool wasRunning = _trajectoryRunning;
            _trajectoryRunning = false;
            _holdRequested = true;
            if (wasRunning)
                Log("机器人保持位置（原因：" + reason + "）：轨迹已停，CSP 目标冻结，伺服保持使能。");
        }

        /// <summary>
        /// 急停：0x0002 QuickStop → 有界等待状态字进 QuickStopActive（或驱动器直接断使能/报故障）
        /// → 0x0000 DisableVoltage。立即执行（不排队等下一拍），因为本方法可能在操作员按钮线程调用，
        /// 安全动作不允许被调度延迟；但序列内部的等待有硬预算，不会卡死。
        /// </summary>
        public void EmergencyStop(string reason)
        {
            _trajectoryRunning = false;
            _holdRequested = true;
            _estopRequested = true;
            // 先撤 RT 命令许可再动控制字：PDO 线程不再写 0x607A 之后，QuickStop 序列才不会被目标淹没。
            QuiesceRt();
            lock (_ioGate)
            {
                DisableAllLocked(true);
                _estopRequested = false;
            }
            Log("机器人急停（" + reason + "）：已执行 QuickStop → 有界等待 → DisableVoltage 序列。");
        }

        /// <summary>受控下线：停轨迹 → DisableOperation（撤转矩）→ 短暂等待 → DisableVoltage。</summary>
        public void StopAndDisable()
        {
            _trajectoryRunning = false;
            _holdRequested = true;
            QuiesceRt();
            lock (_ioGate)
            {
                for (int i = 0; i < _axes.Length; i++)
                {
                    Axis axis = _axes[i];
                    if (axis.Cia == null) continue;
                    try { axis.Cia.DisableOperation(); }
                    catch (Exception ex) { Log("[轴 " + axis.Name + "] DisableOperation 异常：" + ToolChangerConfig.Describe(ex)); }
                }
                Thread.Sleep(50);
                for (int i = 0; i < _axes.Length; i++)
                {
                    Axis axis = _axes[i];
                    if (axis.Cia == null) continue;
                    try { axis.Cia.Disable(); }
                    catch (Exception ex) { Log("[轴 " + axis.Name + "] DisableVoltage 异常：" + ToolChangerConfig.Describe(ex)); }
                }
                for (int i = 0; i < _axes.Length; i++)
                {
                    SetTelemetry(_axes[i], _axes[i].Slave == null ? "未知" : _axes[i].Slave.State.ToString(),
                        _axes[i].Slave != null && _axes[i].Slave.IsLost, "已禁用", "未知",
                        FormatActual(_axes[i].Actual), SafeInt(_axes[i].LastTarget), SafeInt(_axes[i].FollowingError),
                        _axes[i].PdoReady, false, false, "已受控下线");
                }
            }
        }

        private void DisableAllLocked(bool emergency)
        {
            // 撤销 RT 的命令许可：撤使能/断压期间 PDO 线程不得再写 0x607A。
            Volatile.Write(ref _commandArmed, 0);
            if (emergency)
            {
                QuickStopThenDisableLocked();
                return;
            }

            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (axis.Cia == null) continue;
                try
                {
                    axis.Cia.DisableOperation();
                    SetTelemetry(axis, axis.Slave == null ? "未知" : axis.Slave.State.ToString(),
                        axis.Slave != null && axis.Slave.IsLost, axis.Cia.StateDrive.ToString(),
                        SafeMode(axis), FormatActual(axis.Actual), SafeInt(axis.LastTarget), SafeInt(axis.FollowingError),
                        axis.PdoReady, false, false, "已禁用运行");
                }
                catch (Exception ex)
                {
                    Log("[轴 " + axis.Name + "] 禁用异常：" + ToolChangerConfig.Describe(ex));
                }
            }
        }

        /// <summary>
        /// 急停序列（全类唯一实现）：0x0002 QuickStop → 有界等待状态字进 QuickStopActive → 0x0000 DisableVoltage。
        ///
        /// 为什么必须分两拍：原实现把 0x0002 与 0x0000 背靠背写在同一次调用里，驱动在下一个控制字更新周期
        /// 只看到最终值 0x0000（Disable Voltage 立即断压），QuickStop 的 0x6085 减速斜坡从未生效 ——
        /// 带载六轴直接断压可能下坠/撞击。现在先送 0x0002 并等驱动真的进入 QuickStopActive，再断压。
        ///
        /// 事实边界（不粉饰）：若驱动器把 QuickStop 功能配置成"立即断使能"（0x605A=1/2），
        /// 状态字会直接落到 Switch On Disabled(0x40) 或 Not Ready(0x00)，根本不存在 QuickStopActive 中间态。
        /// 这时等待立即结束，实际等价于"立即 DisableVoltage，无斜坡"；日志按实测轴数如实记录。
        /// 等待有界（QuickStopConfirmBudgetMs），驱动器不响应也不会卡死急停路径。
        /// </summary>
        private void QuickStopThenDisableLocked()
        {
            var participants = new List<Axis>(_axes.Length);
            var participantIndexes = new List<int>(_axes.Length);
            int ciaCount = 0;
            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (axis.Cia == null) continue;
                ciaCount++;
                try
                {
                    axis.Cia.QuickStop();
                    participants.Add(axis);
                    participantIndexes.Add(i);
                }
                catch (Exception ex)
                {
                    // QuickStop 下发失败也必须继续走收尾：这条轴仍要收到 DisableVoltage，
                    // 不能因为 0x0002 写失败就把它留在使能态。
                    Log("[轴 " + axis.Name + "] QuickStop 下发异常：" + ToolChangerConfig.Describe(ex));
                }
            }

            int waitedMs = 0;
            while (participants.Count > 0 && waitedMs < QuickStopConfirmBudgetMs && !_stop)
            {
                bool pending = false;
                for (int i = 0; i < participants.Count; i++)
                {
                    ushort status;
                    // 状态字读不到 = 无法观测这一轴，不再等它（否则一个坏轴会吃掉整个等待预算）。
                    if (!TryReadStatusword(participants[i], out status)) continue;
                    if (!IsQuickStopSettled(status)) pending = true;
                }
                if (!pending) break;
                Thread.Sleep(QuickStopPollMs);
                waitedMs += QuickStopPollMs;
            }

            int confirmed = 0, direct = 0, unknown = 0;
            var details = new string[_axes.Length];
            for (int i = 0; i < participants.Count; i++)
            {
                int axisIndex = participantIndexes[i];
                ushort status;
                if (!TryReadStatusword(participants[i], out status))
                {
                    unknown++;
                    details[axisIndex] = "急停：QuickStop 已下发，状态字不可读（未观测），已转 DisableVoltage";
                    continue;
                }
                // 运行态用 0x6F（bit5 QuickStop 参与 QSA 判定），故障态用 0x4F
                // （bit5 与 SwitchOnDisabled / NotReady 无关）——与 CiA402 状态字掩码一致。
                ushort run = (ushort)(status & 0x006F);
                ushort faultBase = (ushort)(status & 0x004F);
                if (run == 0x0007)
                {
                    confirmed++;
                    details[axisIndex] = "急停：确认 QuickStopActive 后 DisableVoltage（斜坡生效）";
                }
                else if (faultBase == 0x0040 || faultBase == 0x0000 || (status & Cia402.SW_FAULT) != 0)
                {
                    direct++;
                    details[axisIndex] = "急停：驱动器无 QuickStopActive 中间态（已自行断使能/报故障），立即 DisableVoltage，无斜坡";
                }
                else
                {
                    unknown++;
                    details[axisIndex] = "急停：等待 QuickStopActive 超时（状态字 0x"
                        + status.ToString("X4", CultureInfo.InvariantCulture) + "），立即 DisableVoltage，无斜坡";
                }
            }

            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (axis.Cia == null) continue;
                // 收尾必须覆盖每一条有 CiA402 的轴（含 QuickStop 下发失败的那些），
                // 否则 0x0002 写失败的轴会留在使能态 —— 那是急停最不能接受的结果。
                string detail = details[i] ?? "急停：QuickStop 下发异常，直接 DisableVoltage（无斜坡）";
                try
                {
                    axis.Cia.Disable();
                    SetTelemetry(axis, axis.Slave == null ? "未知" : axis.Slave.State.ToString(),
                        axis.Slave != null && axis.Slave.IsLost, axis.Cia.StateDrive.ToString(),
                        SafeMode(axis), FormatActual(axis.Actual), SafeInt(axis.LastTarget), SafeInt(axis.FollowingError),
                        axis.PdoReady, false, false, detail);
                }
                catch (Exception ex)
                {
                    Log("[轴 " + axis.Name + "] 急停收尾 DisableVoltage 异常：" + ToolChangerConfig.Describe(ex));
                }
            }

            if (ciaCount > 0)
            {
                Log(string.Format(CultureInfo.InvariantCulture,
                    "急停序列：0x0002 已下发 {0} 轴（下发失败 {1} 轴）；确认 QuickStopActive {2} 轴，"
                    + "驱动器直接断使能/已故障 {3} 轴，未确认 {4} 轴；等待 {5} ms（预算 {6} ms）；"
                    + "随后 {7} 轴全部 0x0000 DisableVoltage。",
                    participants.Count, ciaCount - participants.Count, confirmed, direct, unknown,
                    waitedMs, QuickStopConfirmBudgetMs, ciaCount));
            }
        }

        /// <summary>
        /// QuickStop 序列的"可以收尾"判据：驱动已进 QuickStopActive(0x07)，
        /// 或已自行落到 Switch On Disabled(0x40)/Not Ready(0x00)（QuickStop 配置为直接断使能），
        /// 或已报故障 —— 这三种情况下再等也不会有斜坡，继续等只是拖长急停。
        /// </summary>
        private static bool IsQuickStopSettled(ushort status)
        {
            ushort run = (ushort)(status & 0x006F);
            if (run == 0x0007) return true;                       // Quick Stop Active
            // SwitchOnDisabled / NotReady 用 0x4F 掩码：bit5 (QuickStop) 不参与这两个状态，
            // 典型 SwitchOnDisabled 是 0x0060；用 0x6F 会把它误判成"尚未落定"，白等满 1 s 预算。
            ushort faultBase = (ushort)(status & 0x004F);
            if (faultBase == 0x0040) return true;                 // Switch On Disabled
            if (faultBase == 0x0000) return true;                 // Not Ready To Switch On
            if ((status & Cia402.SW_FAULT) != 0) return true;     // Fault / Fault Reaction Active
            return false;
        }

        private static bool TryReadStatusword(Axis axis, out ushort status)
        {
            status = 0;
            try { status = axis.Cia.Statusword; return true; }
            catch (Exception) { return false; }
        }

        // ===== PDO 线程专用读取 =====
        // 只在"四件套 PDO 偏移已解析"时调用 → 纯内存读，零总线开销、零分配。
        // 不满足就返回 false（当拍不写目标），绝不回退到 SDO。

        private static bool TryReadStatuswordRt(Axis axis, out ushort status)
        {
            status = 0;
            if (axis.Cia == null || !axis.PdoOffsetsResolved) return false;
            try { status = axis.Cia.Statusword; return true; }
            catch (Exception) { return false; }
        }

        private static bool TryReadActualRt(Axis axis, out int actual)
        {
            actual = 0;
            if (axis.Cia == null || !axis.PdoOffsetsResolved) return false;
            try
            {
                int value = axis.Cia.PositionActual;
                if (Cia402.IsReadFailSentinel(value)) return false;
                actual = value;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// RT 侧"这一拍写 0x607A 会真的走 PDO 吗" —— 判据与 SDK 内部逐字同源：
        /// <c>CiA402.WriteTargetPosition</c> 用 <c>IsOperationalState(_slave.State)</c> 决定走 PDO 还是
        /// SDO（CiA402.cs:1367-1380）。非 OP 时它回退成 **SDO 邮箱写**，那是一次阻塞事务，
        /// 绝不能出现在 PDO 线程上 —— 所以每拍在这里先读一次从站状态，非 OP 就整拍不写。
        ///
        /// 代价：每轴每周期一次 <c>slave.State</c> 薄读。OP 稳态下 GetSlaveState 走
        /// "ALIVE + g_inOP + state 已填 → 直接读缓存"分支（config_startup.c:2128-2133），不发帧。
        /// 用它再加 setter 内部那一次（无法从 SDK 外部省掉，见交付说明的 SDK 缺口）。
        /// </summary>
        private static bool RtSlaveIsOperational(Axis axis)
        {
            if (axis.Slave == null) return false;
            try { return BaseState(axis.Slave.State) == EcState.OP; }
            catch (Exception) { return false; }
        }

        // =====================================================================
        // 运动环 = SDK 的 PDO 周期同步回调（在 PDO 线程内、与总线周期同拍执行）
        // =====================================================================

        /// <summary>
        /// 订阅 SDK 的 PDO 周期同步回调。回调在 PDO 线程内直接执行
        /// （native utils.c:3641「同步回调: 直接在 PDO 线程内调用」，约束 &lt;100µs）。
        /// 订阅本身是热路径开关：只有首个显式订阅才把托管 dispatcher 挂上（Events.cs:1137）。
        /// </summary>
        private void SubscribeCycleCallback()
        {
            DarraEtherCAT master = _master;
            if (master == null || master.IsDisposed) return;
            if (_cycleHandler != null) return;
            ProcessDataCyclicSyncEventHandler handler = OnProcessDataCycle;
            try
            {
                master.Events.ProcessDataCyclicSync += handler;
                _cycleHandler = handler;
                Log("已订阅 PDO 周期同步回调：轨迹/保持目标由总线周期驱动。");
            }
            catch (Exception ex)
            {
                Log("订阅 PDO 周期回调失败（运动环不可用）：" + ToolChangerConfig.Describe(ex));
            }
        }

        private void UnsubscribeCycleCallback()
        {
            ProcessDataCyclicSyncEventHandler handler = _cycleHandler;
            _cycleHandler = null;
            if (handler == null) return;
            try
            {
                DarraEtherCAT master = _master;
                if (master != null && !master.IsDisposed)
                    master.Events.ProcessDataCyclicSync -= handler;
            }
            catch (Exception ex)
            {
                Log("退订 PDO 周期回调失败（忽略）：" + ToolChangerConfig.Describe(ex));
            }
        }

        /// <summary>
        /// PDO 周期同步回调 —— 运行在 PDO 线程，SDK 约束单次 &lt;100µs（utils.c:3645）。
        ///
        /// 这里**只做**：读 PDO 内存快照 → 算目标 → 写 0x607A。
        /// 严禁出现：堆分配 / 字符串格式化 / 文件 IO / 日志 / SDO / 锁 / 任何可能阻塞的调用
        /// （串行化动作见 HousekeepingLoop、RefreshAxisObservationsLocked）。
        /// </summary>
        private void OnProcessDataCycle(ushort masterIndex)
        {
            // 周期计数 = 轨迹的唯一时间基准（相位 = 周期数 × LoopCycle）。
            Interlocked.Increment(ref _cycleCount);
            if (Volatile.Read(ref _commandArmed) == 0) return;
            if (_estopRequested) return;
            if (Volatile.Read(ref _rtInStep) != 0) return;   // 防御：同一线程不应重入

            Volatile.Write(ref _rtInStep, 1);
            try
            {
                if (_trajectoryRunning) StepTrajectoryRt();
                else if (_holdRequested) StepHoldRt();
            }
            catch (Exception ex)
            {
                // 异常对象是抛出方分配的；这里只把引用塞进环形队列，不格式化、不写日志。
                PushRtFault(ArmEventKind.CycleException, 0, 0, 0, ex);
            }
            finally
            {
                Volatile.Write(ref _rtInStep, 0);
            }
        }

        /// <summary>
        /// 非实时线程进入控制段：先撤 RT 的命令许可，再等 RT 退出"当拍步骤"。
        /// RT 永不阻塞；这里等的是一个 &lt;100µs 的窗口。返回进入前的许可状态，收尾时按原状态恢复。
        /// </summary>
        private bool QuiesceRt()
        {
            bool wasArmed = Volatile.Read(ref _commandArmed) != 0;
            Volatile.Write(ref _commandArmed, 0);
            var spin = new SpinWait();
            var clock = Stopwatch.StartNew();
            while (Volatile.Read(ref _rtInStep) != 0)
            {
                if (clock.ElapsedMilliseconds > ControlQuiesceTimeoutMs)
                {
                    // 极端情况（RT 被调试器/挂起线程占住）：如实记录后继续，不能把急停挡住。
                    Log("等待 PDO 周期步骤退出超过 " + ControlQuiesceTimeoutMs
                        + " ms（RT 线程可能被挂起）；继续执行控制序列。");
                    break;
                }
                spin.SpinOnce();
            }
            return wasArmed;
        }

        private void ArmRt()
        {
            Volatile.Write(ref _commandArmed, 1);
        }

        /// <summary>毫秒 → 总线周期数：唯一换算入口，分母恒为 <see cref="_loopCycleNs"/>（= master.LoopCycle）。</summary>
        private int MsToCycles(double ms)
        {
            if (ms <= 0 || _loopCycleNs == 0) return 0;
            double cycles = ms * 1000000.0 / _loopCycleNs;
            if (cycles >= int.MaxValue) return int.MaxValue;
            int rounded = (int)Math.Round(cycles);
            return rounded < 1 ? 1 : rounded;
        }

        /// <summary>
        /// 用 master.LoopCycle 折算全部节流周期数。默认 LoopCycle = 1,000,000 ns（1 ms）时：
        /// 跟随误差去抖 30 拍、0x6061 复查 250 拍、0x603F 复查 500 拍；
        /// 若 LoopCycle = 250,000 ns，则变成 120 / 1000 / 2000 拍 —— 墙钟间隔不变，逐周期动作更密。
        /// </summary>
        private void ApplyLoopCycle()
        {
            _secondsPerCycle = _loopCycleNs > 0 ? _loopCycleNs / 1e9 : 0.0;
            _followingErrorConfirmCycles = Math.Max(1, MsToCycles(FollowingErrorConfirmMs));
            _modeRecheckCycles = Math.Max(1, MsToCycles(ModeRecheckMs));
            _driveErrorCodeRecheckCycles = Math.Max(1, MsToCycles(DriveErrorCodeRecheckMs));
            _rampCycles = MsToCycles(_config.RampSeconds * 1000.0);
        }

        /// <summary>给一条轴排下一次 SDO 复查的时点（总线周期号 + 按下标错峰，防同拍串行读 6 轴）。</summary>
        private void SchedulePeriodicChecks(Axis axis, int axisIndex, long fromCycle)
        {
            axis.ModeRecheckAtCycle = fromCycle + StaggerOffset(axisIndex, _modeRecheckCycles, _axes.Length);
            axis.ErrorCodeCheckAtCycle = fromCycle + StaggerOffset(axisIndex, _driveErrorCodeRecheckCycles, _axes.Length);
        }

        private static bool SafeModesDisplayInPdo(Axis axis)
        {
            try { return axis.Cia != null && axis.Cia.HasPdoModesDisplay; }
            catch (Exception) { return false; }
        }

        // =====================================================================
        // 管家线程（非实时）—— 遥测 / SDO 复查 / 事件落库
        // =====================================================================

        /// <summary>
        /// 非实时管家线程：所有"会阻塞或会分配"的动作都收敛在这里。
        /// 节流动作（0x6061 / 0x603F 的 SDO 往返）按**总线周期计数**计时，周期数由
        /// master.LoopCycle 折算（<see cref="MsToCycles"/>），本线程不重新定义拍长。
        /// </summary>
        private void HousekeepingLoop()
        {
            while (!_stop)
            {
                try
                {
                    if (_master == null || _master.IsDisposed) { Thread.Sleep(50); continue; }
                    if (_estopRequested)
                    {
                        lock (_ioGate) { DisableAllLocked(true); _estopRequested = false; }
                    }

                    lock (_ioGate)
                    {
                        DrainRtFaultsLocked();
                        RefreshAxisObservationsLocked();
                        RunPeriodicSdoChecksLocked();
                    }
                }
                catch (Exception ex)
                {
                    // 管家线程异常限频 1s 上报，避免持续故障把事件队列打爆。
                    long now = Environment.TickCount;
                    if (now - _lastCycleEventTick >= 1000)
                    {
                        _lastCycleEventTick = now;
                        _events.Enqueue(new ArmEvent
                        {
                            Kind = ArmEventKind.CycleException,
                            SlaveIndex = 0,
                            Detail = ToolChangerConfig.Describe(ex)
                        });
                    }
                }
                Thread.Sleep(HousekeepingPeriodMs);
            }
        }

        /// <summary>
        /// 采集每轴观测值（仅此一处读 native）+ 刷新 RT 门 + 刷新遥测字符串。
        /// slave.IsLost / slave.State 都是 native 调用，且无实测证据时 GetSlaveState 会现场
        /// 刷一帧总线（config_startup.c:2131）—— 绝不能出现在 PDO 线程里。
        /// 粒度 = 管家线程周期（10 ms），与改造前运动线程的掉线检测粒度一致。
        /// </summary>
        private void RefreshAxisObservationsLocked()
        {
            bool armed = Volatile.Read(ref _commandArmed) != 0;
            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (axis.Slave == null) continue;

                bool lost;
                bool livenessReadable = TryReadIsLost(axis, out lost);
                bool alive = livenessReadable && CheckAxisLiveness(axis, lost);

                EcState ecState = EcState.None;
                try { ecState = axis.Slave.State; }
                catch (Exception ex)
                {
                    EnqueueFault(axis, ArmEventKind.CycleException, "读从站状态失败：" + ex.GetType().Name);
                }

                // RT 门：Cia 在 ∧ PDO 四件套已解析 ∧ 实测未掉线 ∧ 干净 OP。
                bool canCommand = axis.Cia != null && axis.PdoReady && axis.PdoOffsetsResolved
                    && alive && IsCleanOp(ecState);
                axis.RtCanCommand = canCommand;

                // 遥测字符串（RT 只留数值，格式化在这里）。
                int phase = axis.RtPhase;
                bool hasActual = (axis.RtFlags & RtFlagHasActual) != 0;
                bool enabled = (axis.RtFlags & RtFlagEnabled) != 0;
                bool faulted = (axis.RtFlags & RtFlagFaulted) != 0;
                bool actualReadFault = (axis.RtFlags & RtFlagActualReadFault) != 0;

                SetTelemetry(axis,
                    ecState.ToString(), lost,
                    axis.Cia == null ? "未知" : SafeDriveState(axis),
                    TelemetryModeText(axis),
                    hasActual ? FormatActual(axis.RtActual) : "未知",
                    axis.HasTarget ? SafeInt(axis.LastTarget) : "未使能",
                    hasActual ? axis.RtFollowingError.ToString(CultureInfo.InvariantCulture) : "未知",
                    axis.PdoReady, enabled, faulted,
                    BuildAxisDetail(axis, armed, canCommand, phase, hasActual, actualReadFault));
            }
        }

        /// <summary>把 RT 数值快照 + RT 门翻译成一句现场可读的说明（空 = 保留上一条）。</summary>
        private string BuildAxisDetail(Axis axis, bool armed, bool canCommand, int phase, bool hasActual,
            bool actualReadFault)
        {
            if (!armed || !canCommand) return axis.UnavailableReason ?? "未使能";
            if (phase == (int)RtAxisPhase.Frozen)
            {
                if (axis.ModeMismatch) return "运行期模式不是 CSP：目标已冻结，等待 arm enable 重新确认";
                if (axis.ErrorCodeVeto) return "0x603F 判据命中（读到错误码或读失败）：目标已冻结";
                if (actualReadFault) return "0x6064 实际位置不可读，目标已冻结";
                return "安全判据拦截：目标已冻结";
            }
            if (phase == (int)RtAxisPhase.Hold)
                return hasActual ? "保持位置" : "保持位置：0x6064 实际位置不可读（不计算跟随误差）";
            return string.Empty;   // 轨迹正常推进：不改写上一条说明
        }

        /// <summary>
        /// 0x6061 / 0x603F 的 SDO 复查。两者都必须走这里（非实时线程）：
        ///   · 0x6061 已映射进 TxPDO 时由 RT 逐周期零开销复查，这里只处理"未映射"的 SDO 回退；
        ///   · 0x603F 在 SDK 里固定是 SDO 读，永远只在这里做。
        /// 触发条件 = 总线周期号达到排程点，排程间隔由 MsToCycles 按 master.LoopCycle 折算。
        /// 若 PDO 回调停摆（周期号不前进）则复查自然暂停 —— 此时也没有任何目标在被下发。
        /// </summary>
        private void RunPeriodicSdoChecksLocked()
        {
            // 未 armed = 没有目标在写，复查没有意义（改造前这些检查也只跟在运动拍里）。
            if (Volatile.Read(ref _commandArmed) == 0) return;
            long cycle = Volatile.Read(ref _cycleCount);
            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (axis.Cia == null || !axis.PdoReady) continue;
                // 只在"可命令"的轴上复查，与改造前 CanCommand 之后才复查的语义一致。
                if (!axis.RtCanCommand) continue;

                if (!axis.ModesDisplayInPdo && cycle >= axis.ModeRecheckAtCycle)
                {
                    axis.ModeRecheckAtCycle = cycle + _modeRecheckCycles;
                    CheckModeViaSdoLocked(axis);
                }

                if (cycle >= axis.ErrorCodeCheckAtCycle)
                {
                    axis.ErrorCodeCheckAtCycle = cycle + _driveErrorCodeRecheckCycles;
                    CheckDriveErrorCodeLocked(axis);
                }
            }
        }

        // =====================================================================
        // RT → 非实时线程的故障环形队列（无分配、无锁，满了就丢）
        // =====================================================================

        /// <summary>
        /// RT 投递一条故障记录。SPSC：RT 只写 head，管家线程只写 tail。
        /// 队列满 = 管家线程处理不过来，丢弃并计数，绝不阻塞 PDO 线程。
        /// </summary>
        private void PushRtFault(ArmEventKind kind, int slaveIndex, int code, int aux, Exception ex)
        {
            int head = _rtFaultHead;
            int next = (head + 1) & (RtFaultRingCapacity - 1);
            if (next == Volatile.Read(ref _rtFaultTail))
            {
                Interlocked.Increment(ref _rtFaultDropped);
                return;
            }
            _rtFaults[head].Kind = (int)kind;
            _rtFaults[head].SlaveIndex = slaveIndex;
            _rtFaults[head].Code = code;
            _rtFaults[head].Aux = aux;
            _rtFaults[head].Exception = ex;
            Volatile.Write(ref _rtFaultHead, next);
        }

        private void DrainRtFaultsLocked()
        {
            long dropped = Interlocked.Exchange(ref _rtFaultDropped, 0);
            if (dropped != 0)
                Log("PDO 周期故障队列满，已丢弃 " + dropped + " 条记录（管家线程处理不过来）。");

            int tail = _rtFaultTail;
            while (tail != Volatile.Read(ref _rtFaultHead))
            {
                RtFaultRecord rec = _rtFaults[tail];
                tail = (tail + 1) & (RtFaultRingCapacity - 1);
                Volatile.Write(ref _rtFaultTail, tail);
                EmitRtFault(rec);
            }
        }

        /// <summary>把 RT 的紧凑记录翻译成 ArmEvent + 日志（字符串在这里才被创建）。</summary>
        private void EmitRtFault(RtFaultRecord rec)
        {
            try
            {
                ArmEventKind kind = (ArmEventKind)rec.Kind;
                Axis axis = FindAxis(rec.SlaveIndex);
                bool freezesMotion = false;
                string detail;
                switch (kind)
                {
                    case ArmEventKind.DriveFault:
                        freezesMotion = true;
                        detail = rec.Code == 0
                            ? "状态字 bit3=Fault，状态=" + SafeDriveState(axis)
                            : "0x603F 错误码 0x" + rec.Code.ToString("X4", CultureInfo.InvariantCulture)
                                + "（状态字未进 Fault）";
                        break;
                    case ArmEventKind.FollowingError:
                        detail = "跟随误差 " + rec.Code + " 超过上限 " + rec.Aux + "（连续 "
                            + _followingErrorConfirmCycles + " 拍）";
                        break;
                    case ArmEventKind.ModeRejected:
                        freezesMotion = true;
                        detail = rec.Exception != null
                            ? "运行期读 0x6061 异常：" + ToolChangerConfig.Describe(rec.Exception)
                            : (rec.Code == int.MinValue
                                ? "运行期读 0x6061 异常（未带上下文）"
                                : "运行期 0x6061 回读 " + (ModeCiA402)rec.Code + "（期望 CSP/8），模式已丢失");
                        break;
                    case ArmEventKind.CycleException:
                        if (rec.Code == RtCodeActualReadFault)
                        {
                            freezesMotion = true;
                            detail = "0x6064 实际位置读失败（SDK 读失败哨兵），目标位置已冻结";
                        }
                        else
                        {
                            detail = rec.Exception != null
                                ? ToolChangerConfig.Describe(rec.Exception)
                                : kind.ToString();
                        }
                        break;
                    case ArmEventKind.EnableLost:
                        detail = "运行中丢失 OperationEnabled，状态=" + SafeDriveState(axis);
                        break;
                    default:
                        detail = rec.Exception != null
                            ? ToolChangerConfig.Describe(rec.Exception)
                            : kind.ToString();
                        break;
                }
                _events.Enqueue(new ArmEvent { Kind = kind, SlaveIndex = rec.SlaveIndex, Detail = detail });
                // 与改造前 HoldPosition 的日志一致：RT 里只冻结、不写日志，说明在这里补上。
                if (freezesMotion)
                    Log("机器人保持位置（原因：" + detail + "）：轨迹已停，CSP 目标冻结，伺服保持使能。");
            }
            catch (Exception ex)
            {
                Log("翻译 PDO 周期故障记录异常：" + ToolChangerConfig.Describe(ex));
            }
        }

        private Axis FindAxis(int slaveIndex)
        {
            for (int i = 0; i < _axes.Length; i++)
                if (_axes[i].SlaveIndex == slaveIndex) return _axes[i];
            return null;
        }

        private static string SafeDriveState(Axis axis)
        {
            try { return axis == null || axis.Cia == null ? "未知" : axis.Cia.StateDrive.ToString(); }
            catch (Exception) { return "未知"; }
        }


        /// <summary>
        /// 轨迹拍（PDO 线程）：相位 = 周期数 × master.LoopCycle，与总线同拍推进，不读墙钟。
        /// 只读 PDO 内存、只做算术、只写 0x607A。安全结论由管家线程预置在
        /// RtCanCommand / ModeMismatch / ErrorCodeVeto 上，这里只消费，不做任何阻塞动作。
        /// </summary>
        private void StepTrajectoryRt()
        {
            // 起点/当前都是"PDO 回调次数"，周期值只来自 master.LoopCycle。
            long elapsedCycles = Interlocked.Read(ref _cycleCount) - Interlocked.Read(ref _trajectoryStartCycle);
            if (elapsedCycles < 0) elapsedCycles = 0;
            double t = elapsedCycles * _secondsPerCycle;

            double ramp = 1.0;
            if (_rampCycles > 0)
            {
                double x = Math.Min(1.0, (double)elapsedCycles / _rampCycles);
                ramp = x * x * (3.0 - 2.0 * x);   // smoothstep：起停无位置阶跃
            }

            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (!axis.RtCanCommand)
                {
                    axis.RtPhase = (int)RtAxisPhase.Idle;
                    continue;
                }

                // 运行期 CSP 复查：0x6061 一旦不是 CSP，本拍起就不许再写 0x607A。
                if (RtModeFrozen(axis))
                {
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    continue;
                }

                // 非 OP 时 CiA402.TargetPosition 会回退成阻塞 SDO 写 —— 本拍直接不写。
                if (!RtSlaveIsOperational(axis))
                {
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    continue;
                }

                ushort status;
                if (!TryReadStatuswordRt(axis, out status))
                {
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    continue;
                }
                bool fault = (status & Cia402.SW_FAULT) != 0;
                bool enabled = (status & Cia402.SW_OPERATION_ENABLED) != 0;

                if (fault)
                {
                    axis.RtStatusword = status;
                    axis.RtFlags = RtFlagFaulted | (enabled ? RtFlagEnabled : 0);
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    ReportFaultOnceRt(axis);
                    _trajectoryRunning = false;
                    _holdRequested = true;
                    continue;
                }

                if (axis.ErrorCodeVeto)
                {
                    // 0x603F 的 SDO 判定在管家线程，这里只消费结论：命中即冻结、不再写目标。
                    axis.RtStatusword = status;
                    axis.RtFlags = RtFlagFaulted | (enabled ? RtFlagEnabled : 0);
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    _trajectoryRunning = false;
                    _holdRequested = true;
                    continue;
                }

                int actual;
                if (!TryReadActualRt(axis, out actual))
                {
                    // 0x6064 读失败：本拍不写 0x607A（保持上一拍目标），不把 -1 哨兵当位置。
                    if (!axis.ActualReadFaultReported)
                    {
                        axis.ActualReadFaultReported = true;
                        PushRtFault(ArmEventKind.CycleException, axis.SlaveIndex, RtCodeActualReadFault, 0, null);
                    }
                    axis.RtStatusword = status;
                    axis.RtFlags = RtFlagActualReadFault | (enabled ? RtFlagEnabled : 0);
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    _trajectoryRunning = false;
                    _holdRequested = true;
                    continue;
                }
                axis.ActualReadFaultReported = false;

                double phase = i * (Math.PI / 3.0);
                double wave = Math.Sin(2.0 * Math.PI * _frequencyHz * t + phase);
                double offset = _amplitude * ramp * wave;
                // 频率/幅值来自配置；极端频率会让 sin 参数溢出成 NaN/Inf。
                // 先在 ±amplitude 内钳位，保证目标永远落在 StartTrajectory 已校验的行程包络内。
                if (double.IsNaN(offset)) offset = 0.0;
                else if (double.IsPositiveInfinity(offset)) offset = _amplitude;
                else if (double.IsNegativeInfinity(offset)) offset = -_amplitude;
                else if (offset > _amplitude) offset = _amplitude;
                else if (offset < -_amplitude) offset = -_amplitude;
                int target = axis.Home + (int)Math.Round(offset);

                // 唯一输出写。CiA402.TargetPosition 在"非 OP"时回退成 SDO 邮箱写
                // （CiA402.cs:1365-1380）—— 那绝不能出现在 PDO 线程上。本拍前面的
                // RtSlaveIsOperational 读的就是 setter 内部用来分流的同一个 _slave.State，
                // 把它挡在 SDO 分支之前。仍留的窗口 = 两次读之间状态翻转（纳秒级），
                // 由这里的 try/catch 兜住并锁存；SDK 若提供"只写 PDO、绝不回退 SDO"的出口应改用它。
                try { axis.Cia.TargetPosition = target; }
                catch (Exception ex)
                {
                    // 写失败 = 本拍没有目标。锁存冻结，不让异常拍继续刷事件。
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    if (!axis.ActualReadFaultReported)
                    {
                        axis.ActualReadFaultReported = true;
                        PushRtFault(ArmEventKind.CycleException, axis.SlaveIndex, 0, 0, ex);
                    }
                    _trajectoryRunning = false;
                    _holdRequested = true;
                    continue;
                }
                axis.LastTarget = target;
                axis.HasTarget = true;
                axis.Actual = actual;
                axis.HasActual = true;
                axis.FollowingError = SafeFollowingError(target, actual);
                axis.RtStatusword = status;
                axis.RtActual = actual;
                axis.RtTarget = target;
                axis.RtFollowingError = axis.FollowingError;
                axis.RtFlags = RtFlagHasActual | (enabled ? RtFlagEnabled : 0);
                axis.RtPhase = (int)RtAxisPhase.Trajectory;
                axis.FaultReported = false;

                if (!enabled) ReportEnableLostOnceRt(axis);
                else axis.EnableLostReported = false;
                CheckFollowingErrorRt(axis);
            }
        }

        /// <summary>
        /// 保持拍（PDO 线程）：把冻结目标续写到 0x607A，让 CSP 始终有目标流。
        /// 与轨迹拍同一套门：RtCanCommand → 模式 → 状态字 → 0x603F 结论。
        /// </summary>
        private void StepHoldRt()
        {
            for (int i = 0; i < _axes.Length; i++)
            {
                Axis axis = _axes[i];
                if (!axis.RtCanCommand)
                {
                    axis.RtPhase = (int)RtAxisPhase.Idle;
                    continue;
                }

                // 模式复查同样适用于保持：0x6061 不是 CSP 时写 0x607A 在别的模式下含义完全不同。
                if (RtModeFrozen(axis))
                {
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    continue;
                }

                // 非 OP 时 CiA402.TargetPosition 会回退成阻塞 SDO 写 —— 本拍直接不写。
                if (!RtSlaveIsOperational(axis))
                {
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    continue;
                }

                ushort status;
                if (!TryReadStatuswordRt(axis, out status))
                {
                    axis.RtPhase = (int)RtAxisPhase.Frozen;
                    continue;
                }
                bool fault = (status & Cia402.SW_FAULT) != 0;
                bool enabled = (status & Cia402.SW_OPERATION_ENABLED) != 0;
                bool driveFault = fault || axis.ErrorCodeVeto;

                // 先判故障再决定写不写目标：带故障的驱动不该再收目标位置。
                if (!driveFault && axis.HasTarget)
                {
                    try { axis.Cia.TargetPosition = axis.LastTarget; }
                    catch (Exception)
                    {
                        axis.RtPhase = (int)RtAxisPhase.Frozen;
                        continue;
                    }
                }

                int actual;
                bool actualOk = TryReadActualRt(axis, out actual);
                if (actualOk)
                {
                    axis.Actual = actual;
                    axis.HasActual = true;
                    axis.FollowingError = SafeFollowingError(axis.LastTarget, actual);
                }
                else
                {
                    axis.HasActual = false;
                    axis.FollowingError = 0;
                }

                axis.RtStatusword = status;
                axis.RtActual = actualOk ? actual : 0;
                axis.RtTarget = axis.HasTarget ? axis.LastTarget : 0;
                axis.RtFollowingError = axis.FollowingError;
                axis.RtFlags = (actualOk ? RtFlagHasActual : 0)
                    | (enabled ? RtFlagEnabled : 0)
                    | (driveFault ? RtFlagFaulted : 0);
                axis.RtPhase = driveFault ? (int)RtAxisPhase.Frozen : (int)RtAxisPhase.Hold;

                if (fault)
                {
                    ReportFaultOnceRt(axis);
                    continue;   // 驱动自己故障时不再写控制字，交由会话锁存并升级急停
                }
                axis.FaultReported = false;
                if (axis.ErrorCodeVeto) continue;   // 0x603F 已在管家线程按码值跃变上报
                if (!enabled) ReportEnableLostOnceRt(axis);
                else axis.EnableLostReported = false;
                CheckFollowingErrorRt(axis);
            }
        }
        /// <summary>
        /// 运行期 CSP 模式复查（RT 侧）：返回 true = 当前不是 CSP（或已锁存模式丢失），本拍禁止写 0x607A。
        ///
        /// 复查节拍（N 的来源全部是 master.LoopCycle，见 <see cref="ApplyLoopCycle"/>）：
        ///   · 0x6061 映射进 TxPDO 时读值零总线开销 → 每个总线周期复查（本方法）；
        ///   · 未映射时读一次就是一次 SDO 邮箱往返 → 交给管家线程按 N 拍节流
        ///     （<see cref="CheckModeViaSdoLocked"/>，N = ModeRecheckMs × 1e6 / LoopCycle），
        ///     两次复查之间沿用上次结论（不会"检查间隙偷偷写几拍"）。
        ///
        /// 锁存语义：判到不是 CSP 后置 ModeMismatch，**只能由 EnableAll 在重新回读确认 CSP 后清除**。
        /// 不在运行中"模式回来了就自动恢复写目标"——模式丢失期间驱动可能已被别的模式带着动过，
        /// 恢复写冻结目标会造成位置回跳；恢复唯一路径 = arm enable（重新确认 CSP + 当前位置为新 Home）→ arm start。
        /// </summary>
        private bool RtModeFrozen(Axis axis)
        {
            if (axis.Cia == null) return true;
            if (axis.ModeMismatch) return true;          // 已锁存：直到 arm enable 重新确认 CSP 前都不写目标
            if (!axis.ModesDisplayInPdo) return false;   // 未映射：结论由管家线程的 SDO 复查维护

            ModeCiA402 mode;
            try
            {
                mode = axis.Cia.OperationMode;           // PDO 已映射 = 纯内存读
            }
            catch (Exception ex)
            {
                // 已映射却读抛异常 = 不能证明还在 CSP → fail closed。
                LatchModeMismatchRt(axis, int.MinValue, ex);
                return true;
            }

            if (mode != ModeCiA402.CSP)
            {
                LatchModeMismatchRt(axis, (int)mode, null);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 模式丢失的统一处置（RT 侧）：同步置闩锁 + 就地冻结轨迹，再把诊断投给管家线程。
        /// 就地冻结是必须的：轨迹相位按周期推进，不冻结会让模式恢复后的第一个目标跳到当前相位（阶跃）。
        /// </summary>
        private void LatchModeMismatchRt(Axis axis, int observedMode, Exception ex)
        {
            if (axis.ModeMismatch) return;
            axis.ModeMismatch = true;
            _trajectoryRunning = false;
            _holdRequested = true;
            PushRtFault(ArmEventKind.ModeRejected, axis.SlaveIndex, observedMode, 0, ex);
        }

        /// <summary>
        /// 0x6061 的 SDO 复查（管家线程，非实时）。只在"未映射进 TxPDO"时使用。
        /// 读异常同样 fail closed（不能证明还在 CSP）。
        /// </summary>
        private void CheckModeViaSdoLocked(Axis axis)
        {
            if (axis.ModeMismatch) return;
            ModeCiA402 mode;
            try
            {
                mode = axis.Cia.OperationMode;
            }
            catch (Exception ex)
            {
                TripModeRejected(axis, "运行期读 0x6061 异常：" + ToolChangerConfig.Describe(ex));
                return;
            }
            axis.ModeTextCache = mode.ToString();
            if (mode != ModeCiA402.CSP)
                TripModeRejected(axis, "运行期 0x6061 回读 " + mode + "（期望 CSP/8），模式已丢失");
        }

        /// <summary>
        /// 遥测用的模式文本：0x6061 在 TxPDO 时直读（零总线开销）；不在 PDO 时用管家线程最近一次
        /// SDO 复查的结论 —— 否则每 10 ms 一次的遥测刷新会变成每秒 100 次邮箱往返。
        /// </summary>
        private string TelemetryModeText(Axis axis)
        {
            if (axis.Cia == null) return "未知";
            if (axis.ModesDisplayInPdo)
            {
                try { return axis.Cia.OperationMode.ToString(); }
                catch (Exception) { return axis.ModeTextCache; }
            }
            return axis.ModeTextCache;
        }

        /// <summary>
        /// 模式丢失的统一处置：只在跃变时上报一次事件（会话把它转成安全联锁），并就地 HoldPosition。
        /// 就地冻结是必须的：轨迹时间基准按墙钟推进，若不冻结，模式恢复后的第一个目标会跳到当前相位
        /// （位置阶跃）；冻结后恢复只能走 arm enable + arm start（StartTrajectory 重新以实际位置为 Home）。
        /// </summary>
        private void TripModeRejected(Axis axis, string detail)
        {
            if (axis.ModeMismatch) return;
            axis.ModeMismatch = true;
            EnqueueFault(axis, ArmEventKind.ModeRejected, detail);
            HoldPosition(detail);
        }

        /// <summary>
        /// 运行期 0x603F 判据（管家线程，非实时）：读到非 0 错误码或读异常 → ErrorCodeVeto=true，
        /// RT 当拍起不再写 0x607A。
        ///
        /// 取值域语义（与 native CiA402_GetErrorCode 合同一致）：
        ///   · 0x0000 = 真实"无错误"；
        ///   · 0xFFFF = SDK 读失败哨兵，不是合法错误码 —— 读失败既不当作"有错"（否则不支持 0x603F 的
        ///     驱动器会被误判成永久故障），也不当作"无错"：按"该轴不使用本判据"处理，日志里如实说明一次；
        ///     驱动故障仍由状态字 bit3 / 使能丢失判据覆盖；
        ///   · 其余非 0 = 驱动器错误码，锁存 DriveFault 并把原值带进诊断（0x7500 通讯错误 / 0x8611 位置超差等）。
        ///
        /// 读取固定是 SDO 往返，所以只在这里做（绝不上 PDO 线程）。间隔 = 管家线程按
        /// DriveErrorCodeRecheckMs × 1e6 / master.LoopCycle 折算出的周期数，并按下标错峰；
        /// 两次复查之间沿用上次结论（ErrorCodeVeto 保持不变），事件只在码值跃变时上报。
        /// </summary>
        private void CheckDriveErrorCodeLocked(Axis axis)
        {
            if (axis.Cia == null)
            {
                axis.ErrorCodeVeto = false;
                return;
            }

            ushort raw;
            try
            {
                raw = axis.Cia.ErrorCode;
            }
            catch (Exception ex)
            {
                // 读不到 = 不能证明无错：fail closed，RT 立即停写目标。
                axis.ErrorCodeReadFault = true;
                axis.ErrorCodeVeto = true;
                EnqueueFault(axis, ArmEventKind.CycleException, "运行期读 0x603F 异常：" + ToolChangerConfig.Describe(ex));
                return;
            }

            if (Cia402.IsReadFailSentinel(raw))
            {
                axis.ErrorCodeReadFault = false;
                if (axis.ErrorCodeReadState != 2)
                {
                    axis.ErrorCodeReadState = 2;
                    Log("[轴 " + axis.Name + "] 0x603F 读失败（哨兵 0xFFFF）：该轴不使用 0x603F 判据，"
                        + "驱动故障仍由状态字 bit3 / 使能丢失判据覆盖。");
                }
                axis.ObservedErrorCode = 0;
                axis.LastReportedErrorCode = 0;
                axis.ErrorCodeVeto = false;
                return;
            }

            axis.ErrorCodeReadFault = false;
            if (axis.ErrorCodeReadState != 1)
            {
                axis.ErrorCodeReadState = 1;
                Log("[轴 " + axis.Name + "] 0x603F 可读，已纳入 DriveFault 判据（0x0000=无错误）。");
            }

            axis.ObservedErrorCode = raw;
            axis.ErrorCodeVeto = raw != 0;

            if (raw == 0)
            {
                axis.LastReportedErrorCode = 0;
                return;
            }

            if (raw != axis.LastReportedErrorCode)
            {
                axis.LastReportedErrorCode = raw;
                EnqueueFault(axis, ArmEventKind.DriveFault,
                    "0x603F 错误码 0x" + raw.ToString("X4", CultureInfo.InvariantCulture) + "（0x0000=无错误）");
            }
        }

        /// <summary>按轴下标把首次复查错峰到周期内的不同拍（避免同一拍串行读多轴 SDO 堵住轨迹更新）。</summary>
        private static int StaggerOffset(int axisIndex, int periodCycles, int axisCount)
        {
            if (periodCycles <= 1 || axisCount <= 1) return periodCycles;
            int offset = (axisIndex * periodCycles) / axisCount;
            return offset <= 0 ? 1 : offset;
        }

        /// <summary>
        /// 跟随误差判据（RT 侧，纯算术）。连续 N 拍超限才上报，N = FollowingErrorConfirmMs 折算出的
        /// 总线周期数（见 <see cref="ApplyLoopCycle"/>）—— 改造前是"连续 3 拍 @10 ms"，等价 30 ms 去抖。
        /// 上报走无分配环形队列，字符串格式化在管家线程。
        /// </summary>
        private void CheckFollowingErrorRt(Axis axis)
        {
            int limit = _config.FollowingErrorLimitCounts;
            // long 取绝对值：跟随误差饱和到 int.MinValue 时 Math.Abs(int) 会抛 OverflowException。
            if (Math.Abs((long)axis.FollowingError) > limit)
            {
                axis.RtFollowingErrorStreak++;
                if (axis.RtFollowingErrorStreak >= _followingErrorConfirmCycles)
                {
                    PushRtFault(ArmEventKind.FollowingError, axis.SlaveIndex, axis.FollowingError, limit, null);
                    axis.RtFollowingErrorStreak = 0;
                }
            }
            else
            {
                axis.RtFollowingErrorStreak = 0;
            }
        }

        /// <summary>
        /// 状态字故障去抖：1 kHz 下不能每拍都上报（改造前每 10 ms 报一次，会话锁存后重复上报无意义）。
        /// </summary>
        private void ReportFaultOnceRt(Axis axis)
        {
            if (axis.FaultReported) return;
            axis.FaultReported = true;
            PushRtFault(ArmEventKind.DriveFault, axis.SlaveIndex, 0, 0, null);
        }

        private void ReportEnableLostOnceRt(Axis axis)
        {
            if (axis.EnableLostReported) return;
            axis.EnableLostReported = true;
            PushRtFault(ArmEventKind.EnableLost, axis.SlaveIndex, 0, 0, null);
        }

        /// <summary>
        /// 读实测离线标志（管家线程）。native SlaveLiveness 在无实测证据时可能现场刷一帧总线，
        /// 所以只能在非实时线程调用。返回 false = 读失败（按"不能证明在线"处理）。
        /// </summary>
        private bool TryReadIsLost(Axis axis, out bool lost)
        {
            lost = false;
            if (axis.Slave == null) return true;
            try { lost = axis.Slave.IsLost; return true; }
            catch (Exception ex)
            {
                if (!axis.LostReported)
                {
                    axis.LostReported = true;
                    EnqueueFault(axis, ArmEventKind.CycleException, "读 IsLost 失败：" + ex.GetType().Name);
                }
                return false;
            }
        }

        /// <summary>
        /// 掉线检测（管家线程）。掉线只上报一次（LostReported 去抖），
        /// 由会话锁存 ARM_SLAVE_LOST 并调用 HoldPosition；本方法不自行改安全状态。
        /// </summary>
        private bool CheckAxisLiveness(Axis axis, bool lost)
        {
            if (axis.Slave == null) return true;
            if (lost)
            {
                lock (_telemetryGate)
                {
                    axis.IsLost = true;
                    axis.EcStateText = "IsLost";
                    if (string.IsNullOrEmpty(axis.Detail)) axis.Detail = "实测离线";
                }
                if (!axis.LostReported)
                {
                    axis.LostReported = true;
                    EnqueueFault(axis, ArmEventKind.SlaveLost, "IsLost=true（实测离线）");
                }
                return false;
            }
            axis.LostReported = false;
            return true;
        }

        private void EnqueueFault(Axis axis, ArmEventKind kind, string detail)
        {
            _events.Enqueue(new ArmEvent { Kind = kind, SlaveIndex = axis.SlaveIndex, Detail = detail });
        }

        /// <summary>会话每拍取走机器人控制上报的事件（不在 PDO 线程里回调，避免锁反转）。</summary>
        public bool TryTakeEvent(out ArmEvent evt)
        {
            return _events.TryDequeue(out evt);
        }

        public AxisSnapshot[] CaptureAxes()
        {
            lock (_telemetryGate)
            {
                var result = new AxisSnapshot[_axes.Length];
                for (int i = 0; i < _axes.Length; i++)
                {
                    Axis axis = _axes[i];
                    result[i] = new AxisSnapshot
                    {
                        SlaveIndex = axis.SlaveIndex,
                        Name = axis.Name,
                        EcStateText = axis.EcStateText,
                        IsLost = axis.IsLost,
                        DriveStateText = axis.DriveStateText,
                        ModeText = axis.ModeText,
                        ActualText = axis.ActualText,
                        TargetText = axis.TargetText,
                        FollowingErrorText = axis.FollowingErrorText,
                        PdoReady = axis.PdoReady,
                        Enabled = axis.Enabled,
                        Faulted = axis.Faulted,
                        Detail = axis.Detail
                    };
                }
                return result;
            }
        }

        /// <summary>机器人轴是否健康到可以确认复位（不掉线、无驱动故障、PDO 通道在）。</summary>
        public bool IsHealthy(out string problem)
        {
            problem = null;
            if (_axes.Length == 0) { problem = "未配置机器人轴。"; return false; }
            lock (_telemetryGate)
            {
                for (int i = 0; i < _axes.Length; i++)
                {
                    Axis axis = _axes[i];
                    if (axis.Slave == null) { problem = "轴 " + axis.Name + " 无托管从站对象。"; return false; }
                    if (axis.IsLost) { problem = "轴 " + axis.Name + " 实测掉线。"; return false; }
                    if (axis.Faulted) { problem = "轴 " + axis.Name + " 驱动故障（" + axis.DriveStateText + "）。"; return false; }
                    if (!axis.PdoReady) { problem = "轴 " + axis.Name + " 无 PDO 实时通道。"; return false; }
                }
            }
            return true;
        }

        /// <summary>所有轴当前是否处于 OperationEnabled（用于"能启动轨迹吗"的判断）。</summary>
        public bool AllOperationEnabled(out string problem)
        {
            problem = null;
            lock (_telemetryGate)
            {
                for (int i = 0; i < _axes.Length; i++)
                {
                    if (!_axes[i].Enabled || _axes[i].Faulted)
                    {
                        problem = "轴 " + _axes[i].Name + " 状态=" + _axes[i].DriveStateText;
                        return false;
                    }
                }
            }
            return _axes.Length > 0;
        }

        private bool SafeHasPdo(Axis axis)
        {
            try
            {
                return axis.Cia.HasPdoControlword
                    && axis.Cia.HasPdoTargetPosition
                    && axis.Cia.HasPdoStatusword
                    && axis.Cia.HasPdoPositionActual;
            }
            catch (Exception ex)
            {
                axis.UnavailableReason = "PDO 能力查询异常：" + ToolChangerConfig.Describe(ex);
                return false;
            }
        }

        private static string SafeMode(Axis axis)
        {
            try { return axis.Cia == null ? "未知" : axis.Cia.OperationMode.ToString(); }
            catch (Exception) { return "未知"; }
        }

        private static string SafeInt(int value)
        {
            return value == int.MinValue ? "未知" : value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 读取 0x6064 实际位置。SDK 读失败返回 <see cref="CiA402.IsReadFailSentinel(int)"/> 的
        /// <c>-1</c> 哨兵（不是合法位置的"特殊值"），必须显式判别；否则会把读失败当位置消费，
        /// 进而把 Home / 跟随误差算成一个假值。读不到返回 false，由调用方 fail closed。
        /// </summary>
        private static bool TryReadActualPosition(Axis axis, out int position)
        {
            position = 0;
            if (axis == null || axis.Cia == null) return false;
            try
            {
                int value = axis.Cia.PositionActual;
                if (Cia402.IsReadFailSentinel(value)) return false;
                position = value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>实际位置显示：读失败哨兵显示"未知"，不把 -1 当真实位置。</summary>
        private static string FormatActual(int value)
        {
            return Cia402.IsReadFailSentinel(value) ? "未知" : value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>目标−实际（long 计算后饱和到 int），避免极端位置下溢出把跟随误差算成假值。</summary>
        private static int SafeFollowingError(int target, int actual)
        {
            long diff = (long)target - actual;
            if (diff > int.MaxValue) return int.MaxValue;
            if (diff < int.MinValue) return int.MinValue;
            return (int)diff;
        }

        private static EcState BaseState(EcState state)
        {
            return (EcState)((byte)state & 0x0F);
        }

        /// <summary>干净 OP = 基础态 OP 且 AL Status 的 Error 位(0x10)未置位。</summary>
        private static bool IsCleanOp(EcState state)
        {
            return BaseState(state) == EcState.OP && ((byte)state & 0x10) == 0;
        }

        private void SetTelemetry(Axis axis, string ecState, bool isLost, string driveState, string mode,
            string actual, string target, string followingError, bool pdoReady, bool enabled, bool faulted,
            string detail)
        {
            lock (_telemetryGate)
            {
                axis.EcStateText = ecState ?? "未知";
                axis.IsLost = isLost;
                axis.DriveStateText = driveState ?? "未知";
                axis.ModeText = mode ?? "未知";
                axis.ActualText = actual ?? "未知";
                axis.TargetText = target ?? "未知";
                axis.FollowingErrorText = followingError ?? "未知";
                axis.PdoReady = pdoReady;
                axis.Enabled = enabled;
                axis.Faulted = faulted;
                if (!string.IsNullOrEmpty(detail)) axis.Detail = detail;
            }
        }

        private void Log(string message)
        {
            try { _log("[机器人] " + message); }
            catch (Exception) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stop = true;
            _trajectoryRunning = false;
            _holdRequested = true;
            // 先撤 RT 命令许可并退订周期回调：之后 PDO 线程一次都不会再进本类。
            Volatile.Write(ref _commandArmed, 0);
            try
            {
                if (_master != null && !_master.IsDisposed)
                {
                    // 释放路径也必须走完整受控下线（撤转矩 → DisableVoltage），
                    // 不能只 DisableOperation 把伺服留在通电的 SwitchedOn 态。
                    StopAndDisable();
                }
            }
            catch (Exception ex)
            {
                Log("释放时禁轴异常：" + ToolChangerConfig.Describe(ex));
            }
            UnsubscribeCycleCallback();
            try
            {
                if (_thread != null && _thread.IsAlive)
                    _thread.Join(1000);
            }
            catch (Exception ex)
            {
                Log("等待管家线程退出异常：" + ToolChangerConfig.Describe(ex));
            }
        }
    }
}
