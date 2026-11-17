using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using DarraEtherCAT_Master;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 连接期从 PreOp 升到 OP 的状态推进方式。默认 <see cref="Standard"/>（PreOp → SafeOp → OP），
    /// 与 EtherCAT 标准顺序一致。
    /// <para>
    /// 历史注记：2.13.7 曾有一个确定性缺陷 —— SafeOp 成功后 SDK 的 PDO 运行库把内核
    /// PD_OFFLOAD 武装，内核 piggyback 提交侧按旧判据扣光独立邮箱帧，OP 确认环读不到
    /// ALSTAT（全 0xFFFF），6.5 s 失败后再等 10 s。那 10 s 是 <b>SDK 自己的有界等待窗</b>
    /// （<c>OP_DEMOTE_GRACE_WAIT_MS</c>），不是驱动 grace。该缺陷已于 <b>2.13.9 修复
    /// （commit 20c6de1f）</b>，经过 SafeOp 的路径不再需要绕开。
    /// </para>
    /// <para>
    /// <see cref="DirectFromPreOp"/> 保留为<b>显式诊断开关</b>（<c>--op-entry direct</c>）：
    /// 只用于实测两条路径的差异，不是默认值、也不代表产品需要它。2.13.11 起 SDK 在
    /// <c>SetState(OP)</c> 内部固定先到 SafeOp 再推 OP（<c>RunOpSequenceWithSafeOpLrwBoundary</c>），
    /// <c>direct</c> 只剩"调用者不在 SafeOp 停留"这点差别。
    /// </para>
    /// </summary>
    public enum OpEntryMode
    {
        /// <summary>PreOp → SafeOp → OP（EtherCAT 标准顺序，PDO 映射在 SafeOp 后校验）。</summary>
        Standard = 0,

        /// <summary>PreOp → OP 直连，不经显式 SafeOp；过程映像字节数改在进 OP 后校验。</summary>
        DirectFromPreOp = 1,
    }

    /// <summary>
    /// 引擎入口参数。DENI 是唯一配置真相，不猜网卡、不猜映射、不猜标定。
    /// </summary>
    public sealed class PendulumEngineOptions
    {
        /// <summary>DENI 配置文件路径（现场 GUI 扫描导出的 .deni）。</summary>
        public string DeniPath;

        /// <summary>网卡接口名。必须与 DENI 里的 MAC 唯一对上，对不上就拒连。</summary>
        public string NicName;

        /// <summary>总线周期 [ns]，默认 500µs = 2000 Hz。实际以 DENI 里的周期为准。</summary>
        public uint CycleNs = 500000;

        /// <summary>
        /// 台架出厂默认的摆杆每转计数：600 线编码器 × 4（AB 四倍频）= <b>2400 count/rev</b>。
        /// 现场实测口径（GC1602 CH1，DINT32）：自然下垂 ≈ 0，倒立 ≈ 1200（= 半圈）。
        /// 旧的 600 是 GC1502 脉冲计数口径（不乘 4），用在 GC1602 上会让角度偏 4 倍。
        /// </summary>
        public const double DefaultPendulumCountsPerRev = 2400.0;

        /// <summary>
        /// 摆杆编码器每转计数 CPR_PENDULUM = 线数 × 4（AB 四倍频）× 传动比。
        /// 默认 2400（600 线 × 4，GC1602 台架实测口径）；显式给 0 = 未标定，此时拒绝起摆。不猜。
        /// <para>1 count = 0.15°；保持位 ±1200 count = ±180° 直立。</para>
        /// </summary>
        public double PendulumCountsPerRev = DefaultPendulumCountsPerRev;

        /// <summary>
        /// true = 启动命令行显式给了 <c>--pendulum-cpr</c>（含显式 0）。此时参数文件里的
        /// <c>calibration.pendulum_cpr</c> 不覆盖它；false = 用参数文件恢复，没有再退回默认 2400。
        /// </summary>
        public bool PendulumCountsPerRevExplicit;

        /// <summary>
        /// 摆臂每转计数 CPR_ARM（电机每转计数 P × 减速比）。**权威值 = 驱动器 0x2102 实读的
        /// 电机单圈脉冲数 P × <see cref="ArmGearRatio"/>**：细分是驱动器自己的硬件事实，改过细分
        /// 参数文件就过时了。本字段只在 0x2102 读不到时兜底；两者都没有 = 未标定，拒绝运动，不猜。
        /// 与 <see cref="PendulumCountsPerRev"/> 的"0 = 未标定拒动"语义一致。
        /// <para>
        /// EC1 全系没有 0x608F（PPR 读不到，手册 §5.3「手册未见」），所以这个值只能来自现场标定或
        /// 0x2102 × 减速比；0x608F 只在机型有这个对象时做交叉校验。
        /// </para>
        /// </summary>
        public int ArmCountsPerRev = 0;

        /// <summary>
        /// 摆臂减速比 = 电机转数 / 摆臂转数（无减速 = 1.0）。
        /// 0x2102 实读的电机单圈脉冲数要乘它才能得到摆臂每转计数 CPR_ARM；
        /// 位置换算（0x6064 → φ）与速度换算（0x606C 的 Pulse/s → φ̇ rad/s）都用这一个 CPR_ARM，必须 &gt; 0。
        /// </summary>
        public double ArmGearRatio = 1.0;

        /// <summary>
        /// 摆臂步进从站在 master.Slaves[] 里的 0 基下标。
        /// -1 = 自动（唯一的"非 GCAN 且支持 CSP"的 CiA402 从站）；
        /// 值越界、或自动识别出多个候选时一律拒绝连接并列出候选，不猜。
        /// 只在 Connect 期生效，连接后改一律拒（引擎的 ArmSlaveIndex 属性同此约束）。
        /// </summary>
        public int ArmSlaveIndex = -1;

        /// <summary>
        /// 进 OP 的状态推进方式。默认 <see cref="OpEntryMode.Standard"/>（PreOp → SafeOp → OP）。
        /// <see cref="OpEntryMode.DirectFromPreOp"/> 只作显式诊断开关（<c>--op-entry direct</c>）：
        /// 2.13.7 的 SafeOp 缺陷已于 2.13.9 修复（commit 20c6de1f），不需要靠它绕开。
        /// </summary>
        public OpEntryMode OpEntry = OpEntryMode.Standard;
    }

    /// <summary>
    /// 旋转倒立摆控制层。整个工程里唯一碰 EtherCAT SDK 的地方。
    /// 前端（WinForms UI / CLI 无头）只调本类的公开方法、读遥测快照、订阅事件，不碰 DarraEtherCAT_Master。
    /// </summary>
    public sealed class PendulumEngine : IDisposable
    {
        // ==================== 起始位置 = 坐标 0（home 不再是锁存角）====================

        /// <summary>
        /// 摆臂起始位置（home）的坐标值 [rad]，**坐标系定义下恒为 0**。
        /// 使能成功时自动把 0x6064 基准建在当时位置上（使能即归零），所以"起始位置"永远就是坐标 0，
        /// 不是运行中锁存的任意角。电机在所有阶段都往这个 0 锚（回中让路给平衡的优先级不变，只是目标锚恒为 0）。
        /// </summary>
        public const double ArmHomeRad = 0.0;

        /// <summary>平衡段摆臂基准往起始位置 0 滑动的最大角速度 [rad/s]。回中让路给平衡，绝不为回中牺牲平衡。</summary>
        public const double HomeReturnMaxRadPerSec = 0.3;

        /// <summary>θ 贴直立时回中基准的提速上限 [rad/s]。仍然有限速，绝不跳变。</summary>
        public const double HomeReturnFastRadPerSec = 0.6;

        /// <summary>|wrapPi(θ-π)| 小于它就认为"贴直立"，回中允许提速 [rad]。</summary>
        public const double HomeReturnFastThetaRad = 0.1;

        /// <summary>
        /// 失去控制权的确认拍数（0.10 s @ 2 kHz）。三个条件同时成立才计数：
        /// ① 外环加速度指令顶在 AccMax（accSat）；② 参考速度被 ArmRateMax 钳死、或参考角顶住软限位；
        /// ③ 摆杆偏离 |ψ| 自计数起点仍在增长。离线细扫（模型 H，φ∈±1.8 rad，ArmRateMax=6）里
        /// ψ0 ≤ 0.14 rad 的可恢复初值这条**一次都不成立**（最长连续 0 拍），
        /// ψ0 ≥ 0.15 rad 的失控初值全部 ≥ 200 拍 —— 因此它只在真失去控制权时命中。
        /// </summary>
        private const int BalanceAuthorityLostTripCycles = 200;

        /// <summary>确认失控所需的 |ψ| 最小增量 [rad]：小于它说明摆杆在往回走或只是抖，不判故障。</summary>
        private const double BalanceAuthorityLostGrowthRad = 0.01;

        /// <summary>
        /// 受控停 QuickStop 路径的确认预算 [s]：0x0002 后等 QuickStopActive 的有界等待，
        /// 到点仍没停稳也照走 0x0000 收尾，绝不卡死在中间态。
        /// </summary>
        public const double StopConfirmBudgetSeconds = 2.0;

        /// <summary>手动点动（JogStart）的摆臂目标推进速度 [rad/s]。远低于 ω_arm 限速，点动按住即动、松开即停。</summary>
        public const double JogSpeedRadPerSec = 1.0;

        /// <summary>
        /// 受控停收尾后 S11 状态字证据的抑制拍数：0x0000 发出后驱动可能还挂 1~2 拍 QuickStopActive，
        /// 那是我们自己送进去的，不能当硬接线急停误报。0x60FD bit23 数字输入证据全程不受影响。
        /// </summary>
        private const int StopFinishGraceCycles = 40;

        // ==================== 命令字（契约 §3.3C）====================

        private const int CmdNone = 0;
        private const int CmdEnable = 1;
        private const int CmdDisable = 2;
        private const int CmdSwingUp = 3;
        private const int CmdBalance = 4;
        private const int CmdStop = 5;
        private const int CmdEStop = 6;
        private const int CmdSetGains = 7;
        private const int CmdSetSwingUpParams = 8;
        private const int CmdZeroPendulum = 9;
        private const int CmdZeroArm = 10;
        private const int CmdReleaseCapture = 11;
        private const int CmdCancelRelease = 12;

        // ==================== 使能子流程 ====================

        private const int PhaseIdle = 0;
        private const int PhaseNoMotionGate = 1;
        private const int PhaseDriveEnable = 2;

        /// <summary>无运动门连续多少个新鲜 PDO 周期才放行使能（照 HCFA 第一阶段）。</summary>
        private const int EnableGateCycles = 100;
        // 故障复位是上升沿。只发 1 拍 0x80 再回到 0x0000，从站采不到，故障位就清不掉。
        // 高电平保持 20 拍，低电平 10 拍，形成下一次上升沿。1 ms 周期下大约 30 ms 一次。
        private const int FaultResetHighCycles = 20;
        private const int FaultResetLowCycles = 10;

        /// <summary>无运动门允许的位置漂移 [count]。超出就是"位置一漂"，保持去使能。</summary>
        private const int EnableGateDriftCounts = 4;

        /// <summary>无运动门诊断日志节流 [s]。1 ms 周期下每拍一行会刷屏，按 100 ms 限频。</summary>
        private const double EnableGateLogIntervalSeconds = 0.1;

        /// <summary>整个使能子流程的期限 [s]。驱动一直不进 Operation Enabled 就收手，不挂着。</summary>
        private const double EnableTimeoutSeconds = 5.0;

        /// <summary>
        /// 进入平衡后外环积分的启用延迟 [s]。切换那一拍先关积分，等参考轨迹稳定下来再开，
        /// 免得把切换瞬间的误差累积与饱和状态直接带进平衡。
        /// </summary>
        private const double BalanceIntegralDelaySeconds = 0.30;

        /// <summary>急停带外去使能后，等待驱动器退出 Operation Enabled 的回读上限 [s]。</summary>
        private const double EStopConfirmSeconds = 0.1;

        /// <summary>带外去使能回读确认的轮询间隔 [ms]。</summary>
        private const int EStopConfirmPollMs = 2;

        /// <summary>使能完成后要自动接起摆的标记。</summary>
        private const int PendingMotionSwingUp = 1;

        /// <summary>使能完成后要自动进「整圈捕获」等待的标记。</summary>
        private const int PendingMotionReleaseWait = 2;

        // ==================== 反馈可信度声明 ====================

        /// <summary>
        /// 摆臂反馈是不是实测值。**EC1 系列 = false 侧，恒 true：0x6064 是开环估计值。**
        /// 依据：手册 0x2100 说明栏原文「本产品只支持开环，需改此参数无效」、全书无"编码器"、
        /// 电机侧只有 A+/A-/B+/B- 四线。所以 0x6064 是驱动器内部指令位置的积分估计，
        /// **丢步 / 堵转 / 越障都静默不可见**，不能当真实机械角的唯一依据；
        /// 软限位判据也是 0x6064，真实角一旦发散软限位同样失效，**不能当安全边界**。
        /// 丢步的唯一线索是 0x603F = 0x8401 位置超差（不可清除），由 S4 兜住。
        /// </summary>
        public const bool ArmFeedbackIsEstimate = true;

        /// <summary>0x60FD bit23（急停输入）在运动态里恒 0 多久就提示一次"急停端子未配置" [s]。</summary>
        private const int ArmEStopHintAfterSeconds = 30;

        // ==================== 生命周期与总线 ====================

        private readonly PendulumEngineOptions _options;
        private readonly object _lifecycleGate = new object();
        private BusSession _bus;
        private ControlThread _control;
        private bool _disposed;

        private double _dtSec = CycleConstants.CycleSeconds;
        private readonly double _stopwatchToUs = 1000000.0 / Stopwatch.Frequency;
        private long _sessionStartTicks;

        // ==================== 标定 ====================

        private double _countsPerRevPendulum;

        // 摆臂每转计数 [count/rev]。权威 = 0x2102 实读 P × ArmGearRatio；显式 ArmCountsPerRev 只在读不到时兜底。
        // 用 double 是因为减速比可以不是整数，P × ratio 会带小数。
        private double _countsPerRevArm;

        // 0x60FD bit23 急停输入的观察窗：这个位恒 0 就提示"急停端子未配置"（急停功能码 8 默认未启用）。
        private bool _armEStopBitSeen;
        private long _armEStopWatchStartTicks;
        private bool _armEStopHintRaised;

        // ==================== 参数双缓冲（慢线程写影子，周期线程拍首顶换）====================
        // 两层语义，别混：
        //   *_Shadow = 配置真相（最近一次被 Set* 接受的那整组值）。慢线程（CLI / UI / 保存 / 诊断）只读这一份，
        //               所以「设完立刻读回 / 落盘」永远拿到用户最后设的值，与是否连着总线、周期线程有没有跑无关。
        //   *_Active = 控制拍上的生效副本（私有）。只由周期线程在拍首 SwapIfDirty 顶换，绝不对外暴露，
        //               避免读到顶换到一半的中间态，也保证慢线程的读不会干扰控制拍。

        private readonly object _paramGate = new object();
        private PidGains _pidShadow;
        private global::FurutaPendulum.Control.SwingUpParams _swingShadow;
        private SafetyLimits _limitsShadow;
        private int _paramVersion;
        private int _paramDirty;
        private bool _legacyGainsNoticeRaised;
        private PidGains _pidActive;
        private global::FurutaPendulum.Control.SwingUpParams _swingActive;
        private SafetyLimits _limitsActive;
        private double _feedbackAlpha = 0.8;

        // ==================== 命令口 ====================

        private int _pendingCommand;
        private int _eStopRequested;

        // ==================== 状态与故障 ====================

        private int _state;
        private int _faultCode;
        private int _eStopLatch;
        private Exception _callbackException;

        // ==================== 周期独占状态 ====================

        private readonly PidController _pidTheta = new PidController();
        private readonly PidController _pidPhi = new PidController();
        private readonly SwingUpController _swing = new SwingUpController();
        private readonly SafetyInterlock _interlock = new SafetyInterlock();

        // 整圈捕获状态机（仅周期线程推进）与在线辨识器（周期线程喂样本，UI 线程取快照算）。
        private readonly CaptureSession _capture = new CaptureSession();
        private readonly SystemIdentifier _identifier = new SystemIdentifier();

        // 摆杆编码器存活判据：CH1 计数最近一次变化的时刻。捕获前置门用它拒绝「编码器冻结还在录」。
        // 只在周期线程写，UI 线程只读时刻做年龄判断。
        private uint _pendulumRawPrev;
        private long _pendulumLastChangeTicks;
        private bool _pendulumLivenessPrimed;

        // 点动目标被软限位钳住时的日志节流时刻（只在真越界时写，2 s 一条）。
        private long _jogLimitLogTicks;

        // 起摆诊断节流时刻（起摆中 1 s 一条：能量 / 目标 / 泵幅 / ψ / ω）。只进日志，不参与控制。
        private long _swingLogTicks;

        private double _thetaPrev;
        private double _omegaFilt;
        private double _phiPrev;
        private double _phiDotFilt;
        private bool _feedbackPrimed;

        /// <summary>上一拍看到的摆臂每转计数。变了（使能时实读 0x2102 定标）= 本拍重置 φ 微分基准。</summary>
        private double _cycleArmCprSeen;

        /// <summary>「摆臂未标定」诊断只报一次（1 = 已报），避免未标定的每个周期刷屏。</summary>
        private int _armUncalibratedReported;

        /// <summary>「摆杆未标定」诊断只报一次（1 = 已报）。与摆臂同一口径，避免刷屏。</summary>
        private int _pendulumUncalibratedReported;

        // 摆杆计数零点的 32 位原值。GC1502 是 UDINT 无符号（会绕回 0xFFFFFFFF→0），
        // GC1602 是 DINT 有符号，两者都按 32 位位型存，θ 差分统一走 (uint)(now - zero)。
        private uint _countZeroRaw;
        private int _phiZeroCount;

        // 用户指定的摆臂零点（原始 0x6064 计数）。Set=1 时首次使能不再拿当前位置覆盖它，
        // 这样「设置 0 点」跨重启仍然有效；Set=0 保持原语义（首次使能把当前位置锁成 φ=0）。
        private int _armZeroOverride;
        private int _armZeroOverrideSet;

        // 起始位置（home）不再是锁存角：坐标系定义下恒为 0，见 ArmHomeRad。所有回中 / 收尾目标一律锚这个 0。
        private double _phiTargetPrev;
        private bool _phiTargetPrimed;
        private int _lastTargetCount;
        private bool _lastTargetValid;
        private double _glideBase;
        private double _phiRef;

        // 平衡外环的参考角速度 [rad/s]：aCmd 的第一次积分结果，钳 ±ArmRateMax。
        private double _phiDotRef;

        // "失去控制权"判据的累计状态（仅周期线程读写）。参考速度被钳死 / 参考角顶到软限位之后，
        // 摆臂对摆杆的加速度输入变成 0；此时外环仍顶在 AccMax 且 |ψ| 还在增长 = 已经压不回来。
        // 判定在 RunControlLaw 里做，切安全态在控制律分派处做（那里才能把 0x6040 写成 0x0000）。
        private int _balanceAuthorityLostCycles;
        private double _balanceAuthorityLostPsiStart;
        private bool _balanceAuthorityLostTripped;

        // 进入平衡后经过的时间 [s]：外环积分延迟到 BalanceIntegralDelaySeconds 后才启用。
        private double _balanceEnterSec;

        private int _enablePhase;
        private int _enableGateTicks;
        private int _enableGateAnchor;
        private bool _enableGateArmed;
        // 无运动门诊断用：上一拍位置（0x606C 不可用时的位置差分兜底）与 100 ms 日志节流起点。
        private int _enableGatePrevPos;
        private bool _enableGatePrevPosValid;
        private long _enableGateLastLogTicks;
        private long _enableTimeoutTicks;
        private int _pendingMotion;
        private int _faultResetTicks;

        // 受控停 QuickStop 路径状态（仅周期线程推进）：0=无 1=发 0x0002 等 QuickStopActive 2=收尾 0x0000。
        private int _stopPhase;
        private int _stopGraceCycles;
        private bool _balanceRequest;

        // 故障收尾写 0x6040=0 失败（从站掉线 / 过程映像不可用）的"本会话已报过一次"闸，
        // 防掉线期间每拍都在 2 kHz 热路径上拼字符串、刷诊断队列。
        private int _disableVoltageWriteFailureReported;
        private long _stopPhaseCyclesLeft;
        private int _zeroPulsePhase;

        // 零点是否已在本会话建立过。使能成功不再无条件重建零点：急停后摆杆停在任意角度，
        // 若每次使能都把它当垂位，θ 参考、起摆能量式、切换判据全部错位。连接时清、归零落定时置位。
        private bool _zeroEstablished;

        // 手动置零同时要建立摆臂零点：请求那一拍记下 0x6064，等摆杆锁零点那一拍一起落定，
        // 保证两路零点取的是同一拍的计数（分两拍取会让 φ 基准带上这两拍的摆臂位移）。
        private int _zeroArmCount;
        private bool _zeroArmCountPending;

        // 手动点动方向：-1 / 0 / +1。UI MouseDown 置方向、MouseUp 清零（松开即停），周期线程只读。
        private int _jogDirection;

        private long _sequence;
        private int _saturatedCycles;

        // ---- 一总线周期一步：控制律的推进节拍只能跟内核周期序号走，不能跟"新过程映像"通知次数走 ----
        // 内核每完成一拍把 PdoResponseReady 置位（用户态读后清零）。部分拓扑下同一份 PdIn 会被重复
        // 置位两次（主/副两口各自发布），ControlThread 的主等待 + 补拍各消费一次，于是每个 1 ms 总线
        // 周期里 ExecuteCycle 被调两次。而 dt 取的是 DENI 周期（1 ms）——每调一次推一步，控制相位就是
        // 墙钟的 2 倍：30 s 超时 15 s 触发，死点抖速被顶成 2 倍频（离摆杆固有频率更远，甩不起来）。
        // 判据用内核周期序号（每周期 +1）：序号没前进 = 还是同一份过程映像，本拍直接返回。
        private ulong _lastStepCycle;
        private bool _stepCycleValid;
        private long _duplicateCycleSkips;
        private int _duplicateCycleReported;
        private int _cycleSequenceReadFailed;

        // ==================== 遥测与事件 ====================

        private readonly TelemetrySlot _slot = new TelemetrySlot();
        private readonly TelemetryRing _ring = new TelemetryRing();
        private readonly EngineEventQueue _events = new EngineEventQueue();
        private readonly TimingDiagnostics _jitterStats = new TimingDiagnostics(8192, 3.0);
        private readonly TimingDiagnostics _computeStats = new TimingDiagnostics(8192, 3.0);
        private long _lastTickTimestamp;
        private bool _lastTickValid;
        private long _telemetryBeatTicks;
        private long _lastDiagTicks;
        private PendulumTelemetry _lastSnapshot;

        // ==================== 总线统计 ====================

        private ushort _lastActualWkc;
        private ushort _lastExpectedWkc;

        /// <summary>
        /// 构造一个引擎。参数为空直接抛，不猜默认路径。
        /// </summary>
        public PendulumEngine(PendulumEngineOptions options)
        {
            if (options == null) throw new ArgumentNullException("options");
            _options = options;

            _pidShadow = PidGains.CreateDefault();
            _swingShadow = global::FurutaPendulum.Control.SwingUpParams.CreateDefault();
            _limitsShadow = SafetyLimits.CreateDefault();
            _pidActive = _pidShadow;
            _swingActive = _swingShadow;
            _limitsActive = _limitsShadow;
            _countsPerRevPendulum = options.PendulumCountsPerRev;

            _pidTheta.Configure(_pidActive, _dtSec, false);
            _pidPhi.Configure(_pidActive, _dtSec, true);
            RefreshFeedbackAlpha();
        }

        // ==================== 生命周期 ====================

        /// <summary>
        /// 本次启动生效的 DENI 路径（构造时给定，只读）。前端保存调参文件时拿它做整定溯源记录，
        /// 只记录不切换：换 DENI 仍要换文件后重新 Connect，本属性不参与任何配置。
        /// </summary>
        public string DeniPath
        {
            get { return _options.DeniPath; }
        }

        /// <summary>
        /// 连总线。DENI 身份只读预检 → Build → PreOp 映射与字节数自检 → SafeOp。
        /// 止于 SafeOp，不进 OP、不发使能序列。慢操作，请在 Task/工作线程里调。
        /// </summary>
        public void Connect()
        {
            ThrowIfDisposed();
            lock (_lifecycleGate)
            {
                if (State != EngineState.Disconnected)
                {
                    RaiseDiagnostic("已经连着了，先 Disconnect 再 Connect。");
                    return;
                }

                BusSession bus = new BusSession();
                bus.DiagnosticSink = RaiseDiagnostic;
                string error;
                FaultCode failureCode;
                if (!bus.Open(_options, out error, out failureCode))
                {
                    bus.Dispose();
                    RaiseFaultNow(failureCode, error);
                    return;
                }

                _bus = bus;
                _dtSec = bus.CycleNs / 1000000000.0;
                if (_dtSec <= 0) _dtSec = CycleConstants.CycleSeconds;
                _pidTheta.Configure(_pidActive, _dtSec, false);
                _pidPhi.Configure(_pidActive, _dtSec, true);
                RefreshFeedbackAlpha();

                _sessionStartTicks = Stopwatch.GetTimestamp();
                _lastTickValid = false;
                _telemetryBeatTicks = Stopwatch.GetTimestamp();
                _lastDiagTicks = 0;
                _interlock.ResetCounters();
                _swing.Reset();
                _capture.ResetSession();
                ResetPendulumLiveness();
                // 新连接的摆动 / 泵能量样本从零开始；捕获历史（含启动导入的持久化记录）不清。
                _identifier.ResetSession();
                _pidTheta.Reset();
                _pidPhi.Reset();
                _feedbackPrimed = false;
                _cycleArmCprSeen = 0;
                Interlocked.Exchange(ref _armUncalibratedReported, 0);
                Interlocked.Exchange(ref _pendulumUncalibratedReported, 0);
                _phiTargetPrimed = false;
                _lastTargetValid = false;
                // 新会话 = 零点未建立：下一次使能成功时才重新建立，会话内重复使能不再动零点。
                _zeroEstablished = false;
                _zeroArmCountPending = false;
                _zeroPulsePhase = 0;
                _enablePhase = PhaseIdle;
                _pendingMotion = 0;
                _stopPhase = 0;
                _stopPhaseCyclesLeft = 0;
                _stopGraceCycles = 0;
                Volatile.Write(ref _jogDirection, 0);
                _saturatedCycles = 0;
                _sequence = 0;
                // 新会话的内核周期序号从 0 起算，判重基准必须一起清，否则会拿上一次会话的序号误判重复。
                _stepCycleValid = false;
                Interlocked.Exchange(ref _duplicateCycleSkips, 0L);
                Volatile.Write(ref _duplicateCycleReported, 0);
                Volatile.Write(ref _cycleSequenceReadFailed, 0);
                Volatile.Write(ref _eStopRequested, 0);
                Volatile.Write(ref _faultCode, (int)FaultCode.None);
                Volatile.Write(ref _disableVoltageWriteFailureReported, 0);

                _control = new ControlThread(this, bus.MasterNumber, (uint)bus.CycleNs, "FurutaPendulum.Control");
                try
                {
                    _control.Start();
                }
                catch (Exception ex)
                {
                    _control = null;
                    bus.Dispose();
                    _bus = null;
                    RaiseFaultNow(FaultCode.ConfigInvalid, "周期执行器启动失败：" + DiagText.Describe(ex));
                    return;
                }

                SetState(EngineState.Connected);
                RaiseDiagnostic(string.Format(
                    "总线已连到 {0}。周期 {1} ns，从站 {2} 台，网卡 {3}。",
                    bus.CurrentState, bus.CycleNs, bus.SlaveCount, ResolvedNicName));
            }
        }

        /// <summary>
        /// 断总线。固定 teardown 顺序，总期限 20 s（0x6040=0 上限 7 s）。幂等。
        /// </summary>
        public void Disconnect()
        {
            if (_disposed) return;
            lock (_lifecycleGate)
            {
                ControlThread control = _control;
                _control = null;
                if (control != null)
                {
                    control.RequestStop();
                    long until = Environment.TickCount + 3000;
                    while (!control.IsDrained && Environment.TickCount < until) Thread.Sleep(10);
                    control.ReleaseAfterDrain();
                    Exception first = control.FirstFault;
                    if (first != null)
                    {
                        RaiseDiagnostic("周期执行器带故障退出：" + DiagText.Describe(first));
                    }
                }

                BusSession bus = _bus;
                _bus = null;
                if (bus != null)
                {
                    string error;
                    bus.Teardown(out error);
                    bus.Dispose();
                    if (!string.IsNullOrEmpty(error))
                    {
                        RaiseFaultNow(FaultCode.TeardownTimeout, error);
                    }
                }

                _enablePhase = PhaseIdle;
                _pendingMotion = 0;
                _stopPhase = 0;
                _stopPhaseCyclesLeft = 0;
                _stopGraceCycles = 0;
                Volatile.Write(ref _jogDirection, 0);
                // 本次会话的摆臂定标结论随会话作废：下次使能 / 起摆重新实读 0x2102 定标。
                // 不清的话 ResolvedArmCountsPerRev 会把上一次连接的定标值报成本次的实值。
                _countsPerRevArm = 0;
                _capture.ResetSession();
                ResetPendulumLiveness();
                SetState(EngineState.Disconnected);
                RaiseDiagnostic("总线已断开。");
            }
        }

        public bool IsBusInOp
        {
            get
            {
                BusSession bus = _bus;
                return bus != null && bus.IsBusInOp;
            }
        }

        public string BusStateName
        {
            get
            {
                BusSession bus = _bus;
                return bus == null ? "None" : bus.CurrentState.ToString();
            }
        }

        /// <summary>
        /// 本次连接实际采用的进 OP 方式。未连接时返回构造参数的取值（= 下次连接会用的方式）。
        /// 默认是 <see cref="OpEntryMode.Standard"/>；<see cref="OpEntryMode.DirectFromPreOp"/>
        /// 是<b>仅诊断用的非标准路径</b>。2.13.7 的 SafeOp 缺陷已于 2.13.9 修复（commit 20c6de1f）。
        /// 界面上仍需常显方式标记，别让人把诊断模式当成默认路径。
        /// </summary>
        public OpEntryMode OpEntryMode
        {
            get
            {
                BusSession bus = _bus;
                return bus == null ? _options.OpEntry : bus.OpEntry;
            }
        }

        /// <summary>
        /// 进 OP 方式的一行中文标注（界面 / 日志 / CLI 共用同一口径，避免各处措辞不一致）。
        /// </summary>
        public string OpEntryText
        {
            get
            {
                return OpEntryMode == OpEntryMode.DirectFromPreOp
                    ? "直连模式（仅诊断用，非标准路径）"
                    : "标准模式（PreOp → SafeOp → OP）";
            }
        }

        /// <summary>SDO 直读 GC1502 四路计数/频率，供起摆诊断与 PDO 对照。</summary>
        public bool TryReadGcanCounterSnapshot(out uint[] values, out string error)
        {
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen)
            {
                values = null;
                error = "总线未连接。";
                return false;
            }
            return bus.TryReadGcanCounterSnapshot(out values, out error);
        }

        /// <summary>= Disconnect()，幂等。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                Disconnect();
            }
            catch (Exception ex)
            {
                RaiseDiagnostic("Dispose 时断开出错：" + DiagText.Describe(ex));
            }
        }

        // ==================== 使能 ====================

        /// <summary>
        /// 进 OP 并走 CiA402 分步 0x06→0x07→0x0F。分步与无运动门都在周期里跑，
        /// 本方法只做慢操作（状态转换 + 摆臂标定定标与 0x8402 自检），不阻塞周期线程。
        /// </summary>
        public void Enable()
        {
            ThrowIfDisposed();
            EngineState state = State;
            if (state != EngineState.Connected && state != EngineState.Stopped)
            {
                RaiseDiagnostic(string.Format("当前状态 {0} 不能使能，只有 Connected / Stopped 可以。", state));
                return;
            }
            if (IsEStopLatched)
            {
                RaiseDiagnostic("急停锁存未清，先 Stop() 复位再使能。");
                return;
            }
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen)
            {
                RaiseDiagnostic("总线未连接，不能使能。");
                return;
            }

            // 运动前先把标定事实读回来定标 + 自检（0x2102 / 0x2003 / 0x608F），禁止猜每转脉冲。
            if (!RefreshArmCalibration(bus)) return;

            string error;
            if (!bus.IsBusInOp && !bus.TransitionTo(EcState.OP, out error))
            {
                RaiseFaultNow(FaultCode.EtherCatState, error);
                return;
            }

            _pendingMotion = 0;
            Interlocked.Exchange(ref _pendingCommand, CmdEnable);
            RaiseDiagnostic("已请求使能：进 OP 后先过无运动门，再走 0x06→0x07→0x0F。");
        }

        /// <summary>退到 SafeOp，保留总线。想彻底断开用 Disconnect()。</summary>
        public void Disable()
        {
            ThrowIfDisposed();
            if (State == EngineState.Disconnected)
            {
                RaiseDiagnostic("本来就断着，不用 Disable。");
                return;
            }

            Interlocked.Exchange(ref _pendingCommand, CmdDisable);
            // 等周期线程把 0x6040 清掉并把状态收到 Connected，再由慢线程退 SafeOp。
            long until = Environment.TickCount + 1000;
            while (State != EngineState.Connected && Environment.TickCount < until) Thread.Sleep(5);

            BusSession bus = _bus;
            if (bus != null && bus.IsOpen)
            {
                // 直连（诊断）模式从不经过 SafeOp：Disable 也不回退 SafeOp，总线保持 OP。
                // 标准模式按标准语义回退 SafeOp。去使能只需要清 0x6040（周期线程已做）。
                if (bus.OpEntry == OpEntryMode.DirectFromPreOp)
                {
                    RaiseDiagnostic("已去使能，总线保持 OP（直连诊断模式不回退 SafeOp）。");
                }
                else
                {
                    string error;
                    if (!bus.TransitionTo(EcState.SafeOp, out error))
                    {
                        RaiseDiagnostic("退 SafeOp 失败：" + error);
                    }
                    RaiseDiagnostic("已退回 SafeOp，总线保留。");
                }
            }
        }

        // ==================== 运动 ====================

        /// <summary>能量起摆。只有 Enabled / Stopped 能进 Swinging。Stopped 会先重新使能再自动接起摆。</summary>
        public void SwingUp()
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _jogDirection) != 0)
            {
                RaiseDiagnostic("手动点动中不能起摆（手动与启动互斥），先松开手动按钮。");
                return;
            }
            if (_stopPhase != 0)
            {
                RaiseDiagnostic("受控停进行中不能起摆，等停完再启动。");
                return;
            }
            if (_capture.IsWaiting || _capture.IsCapturing)
            {
                RaiseDiagnostic("整圈捕获进行中，先取消等待 / 结束捕获再起摆。");
                return;
            }
            EngineState state = State;
            if (state != EngineState.Enabled && state != EngineState.Stopped)
            {
                RaiseDiagnostic(string.Format("当前状态 {0} 不能起摆，只有 Enabled / Stopped 可以。", state));
                return;
            }
            if (IsEStopLatched)
            {
                RaiseDiagnostic("急停锁存未清，先 Stop() 复位再起摆。");
                return;
            }
            if (_countsPerRevPendulum <= 0)
            {
                RaiseDiagnostic("摆杆每转计数 CPR_PENDULUM 未标定（≤0），拒绝起摆。先在 PendulumEngineOptions.PendulumCountsPerRev 里给线数×4×传动比。");
                return;
            }
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen)
            {
                RaiseDiagnostic("总线未连接，不能起摆。");
                return;
            }
            if (!RefreshArmCalibration(bus)) return;

            string limitReason;
            if (!CheckSoftLimitBeforeMotion("起摆", out limitReason)) return;

            Interlocked.Exchange(ref _pendingCommand, CmdSwingUp);
            RaiseDiagnostic("已请求起摆：能量法 + 摆臂回中阻尼 + 往复泵。");
        }

        /// <summary>
        /// 请求切平衡。只在 Swinging 且切换判据已连续满足 N_c 拍时生效（人工抢接）；
        /// 在 Balancing 里则把控制器状态重置为平衡组。Stopped / Fault 一律拒绝，必须重新 SwingUp()。
        /// </summary>
        public void Balance()
        {
            ThrowIfDisposed();
            EngineState state = State;
            if (state != EngineState.Swinging && state != EngineState.Balancing)
            {
                RaiseDiagnostic(string.Format(
                    "当前状态 {0} 不能进平衡。急停/故障后摆杆早已偏离直立，直接进平衡会猛甩摆臂，必须重新 SwingUp()。", state));
                return;
            }
            string limitReason;
            if (!CheckSoftLimitBeforeMotion("切平衡", out limitReason)) return;
            Interlocked.Exchange(ref _pendingCommand, CmdBalance);
        }

        // ==================== 整圈捕获 ====================

        /// <summary>
        /// 「捕获」按钮：整圈捕获。已使能时进入等待抬升（摆臂目标钉在当前 0x6064，不主动驱动）：
        /// 摆杆从自然下垂 0° 起记零点参考 → 人把摆杆抬到顶部 180° → 释放 → 摆杆朝抬升方向转满一整圈
        /// （释放方向累计 360°）才算有效；「左侧来、左侧回」（方向反转 / 没绕满）判失效并写清原因。
        /// 释放后**不进平衡**：摆臂继续不动，摆杆自由摆完一整圈，数据全部落到记录里。
        /// 已在等待 / 记录中再点一次 = 取消（记录中取消会落一条「用户取消」记录）；其余状态拒绝并说明原因。
        /// </summary>
        public void ReleaseCapture()
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _jogDirection) != 0)
            {
                RaiseDiagnostic("手动点动中不能进入整圈捕获，先松开手动按钮。");
                return;
            }
            if (_stopPhase != 0)
            {
                RaiseDiagnostic("受控停进行中不能进入整圈捕获，等停完再试。");
                return;
            }
            if (IsEStopLatched)
            {
                RaiseDiagnostic("急停锁存未清，整圈捕获被拒绝：先「故障复位 / 停止」再使能。");
                return;
            }
            if (_capture.IsWaiting || _capture.IsCapturing)
            {
                Interlocked.Exchange(ref _pendingCommand, CmdCancelRelease);
                RaiseDiagnostic("已请求取消整圈捕获。");
                return;
            }
            EngineState state = State;
            if (state != EngineState.Enabled && state != EngineState.Stopped)
            {
                RaiseDiagnostic(string.Format(
                    "当前状态 {0} 不能进入整圈捕获：先「使能」（Stopped 会自动重新使能）。", state));
                return;
            }
            if (_countsPerRevPendulum <= 0)
            {
                RaiseDiagnostic("摆杆每转计数未标定（≤0），无法判定 θ，整圈捕获被拒。先设「摆杆每转计数」。");
                return;
            }
            string limitReason;
            if (!CheckSoftLimitBeforeMotion("整圈捕获", out limitReason)) return;
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen)
            {
                RaiseDiagnostic("总线未连接，不能进入整圈捕获。");
                return;
            }

            // ---- 整圈捕获的前置门（不满足就明确拒绝，绝不录一堆常数）----
            // 判据刻意分两层，不混在一起：
            //   ① 读数**有没有效**（有快照 / θ 有限 / 换算没到乱码量级）—— 无效才拒绝；
            //   ② 读数**当前动没动** —— 不作拒绝条件。用户流程就是「摆杆垂下静止 → 点捕获 → 抬起摆臂」，
            //      点捕获那一刻静止是正常的；「该动的时候没动」由 CaptureSession 在抬升段判
            //      （摆臂在走 且 CH1 计数严格不变），记录段另有独立的 1.5 s 冻结判据。
            PendulumTelemetry telemetry;
            if (!TryReadTelemetry(out telemetry) || telemetry.Sequence == 0)
            {
                RaiseDiagnostic("没有可用的遥测快照（周期还没跑起来），整圈捕获被拒：等状态行刷新后再点。");
                return;
            }
            double startTheta = telemetry.ThetaRad;
            double feedbackAge = PendulumFeedbackAgeSeconds;
            string unusableReason;
            if (!IsPendulumReadingUsable(telemetry, out unusableReason))
            {
                RaiseDiagnostic(string.Format(
                    "摆杆读数无效（原始计数 {0}），整圈捕获被拒：{1}。" +
                    "检查编码器接线 / GC1602 计数通道后再点「捕获」。",
                    telemetry.PendulumCount, unusableReason));
                return;
            }
            if (feedbackAge > PendulumStaticNoticeSeconds)
            {
                // 静止本身不是错误：明确告诉操作员"现在可以点"，以及真正该查线的是下一步。
                string staticFor = ControlMath.IsFinite(feedbackAge)
                    ? string.Format("摆杆当前静止 {0:F1} s", feedbackAge)
                    : "摆杆当前静止（本次连接后 CH1 计数从未变化）";
                RaiseDiagnostic(string.Format(
                    "{0}（CH1 原始计数 {1}）：这是正常的起步状态，捕获可以开始。" +
                    "抬起摆臂后若计数仍无变化，才会判定编码器无响应。",
                    staticFor, telemetry.PendulumCount));
            }
            double startDeviationDeg = Math.Abs(ControlMath.WrapPi(startTheta)) * (180.0 / Math.PI);
            if (startDeviationDeg > CaptureStartMaxDeviationDeg)
            {
                RaiseDiagnostic(string.Format(
                    "整圈捕获要从自然下垂位（θ = 0°）开始：当前 θ = {0:F1}°，已偏离下垂位超过 {1:F0}°。" +
                    "先把摆杆放回自然下垂并静止，再点「捕获」。",
                    startTheta * (180.0 / Math.PI), CaptureStartMaxDeviationDeg));
                return;
            }
            double startOmega = telemetry.OmegaRadPerSec;
            if (Math.Abs(startOmega) > CaptureStartMaxOmegaRadPerSec)
            {
                RaiseDiagnostic(string.Format(
                    "摆杆还在摆动（ω = {0:F2} rad/s），整圈捕获被拒：先让它自然下垂静止（|ω| ≤ {1:F1} rad/s），再点「捕获」。",
                    startOmega, CaptureStartMaxOmegaRadPerSec));
                return;
            }

            Interlocked.Exchange(ref _pendingCommand, CmdReleaseCapture);
            RaiseDiagnostic(string.Format(
                "已请求整圈捕获：从当前 θ = {0:F1}° 记零点参考，摆臂保持不动。" +
                "请把摆杆抬到顶部（180°，±8° 会提示已上膛）后释放；摆杆要朝抬升方向转满一整圈才算有效，" +
                "「左侧来、左侧回」（方向反转 / 没绕满）会判失效并写清原因。",
                startTheta * (180.0 / Math.PI)));
        }

        /// <summary>正在等待释放（摆臂保持不动，等人松手）。</summary>
        public bool IsReleaseWaitActive
        {
            get { return _capture.IsWaiting; }
        }

        /// <summary>捕获尝试进行中（整圈记录中，摆臂保持不动）。</summary>
        public bool IsCaptureAttemptActive
        {
            get { return _capture.IsCapturing; }
        }

        /// <summary>捕获已在顶部窗口稳定住（可以松手了）。</summary>
        public bool IsCaptureArmed
        {
            get { return _capture.IsArmed; }
        }

        /// <summary>本次整圈捕获相对释放点的有符号累计角 [deg]（按释放方向为正）。</summary>
        public double CaptureSweepDeg
        {
            get { return _capture.SweepDeg; }
        }

        /// <summary>本次整圈捕获在释放方向上的最大累计角 [deg]（≥360 = 绕满一圈）。</summary>
        public double CaptureMaxSweepDeg
        {
            get { return _capture.MaxSweepDeg; }
        }

        /// <summary>整圈捕获已记下的关键点数。</summary>
        public int CaptureKeyPointCount
        {
            get { return _capture.KeyPointCount; }
        }

        /// <summary>整圈捕获的失效原因（进行中 / 有效 = null）。</summary>
        public string CaptureInvalidReason
        {
            get { return _capture.InvalidReason; }
        }

        /// <summary>摆杆 CH1 计数距最近一次变化的秒数；从未见过变化 = <see cref="double.PositiveInfinity"/>。</summary>
        public double PendulumFeedbackAgeSeconds
        {
            get
            {
                long ticks = Volatile.Read(ref _pendulumLastChangeTicks);
                if (ticks == 0) return double.PositiveInfinity;
                double age = (Stopwatch.GetTimestamp() - ticks) / (double)Stopwatch.Frequency;
                return age < 0 ? 0 : age;
            }
        }

        /// <summary>
        /// 摆杆读数是否有效（信号有效性）：有真实遥测快照、不是未连接态、θ 有限、累计圈数没到乱码量级。
        /// <b>不再要求「最近 0.5 s 变化过」</b> —— 用户流程是「摆杆自然下垂静止 → 点捕获 → 抬起摆臂」，
        /// 点捕获那一刻静止是正常状态。是否「该动的时候动了」由 <see cref="CaptureSession"/> 在抬升段判：
        /// 摆臂在走（行程达到阈值）而 CH1 计数严格不变连续 1.5 s，才判编码器无响应。
        /// </summary>
        public bool IsPendulumFeedbackLive
        {
            get
            {
                if (State == EngineState.Disconnected) return false;
                PendulumTelemetry snapshot;
                if (!TryReadTelemetry(out snapshot) || snapshot.Sequence == 0) return false;
                string reason;
                return IsPendulumReadingUsable(snapshot, out reason);
            }
        }

        /// <summary>
        /// 点「捕获」时「摆杆当前静止」的提示阈值 [s]：超过它仍<b>允许</b>开始，只在诊断 / 日志里说明。
        /// 量级依据：人从点按钮到开始抬摆臂通常 &lt;2 s；2 s 足够区分「静止起步」和「操作员还没动」，
        /// 又不会把正常起步当故障。真正的失效判据不在这里，而在抬升段「摆臂动了、计数不动」。
        /// </summary>
        public const double PendulumStaticNoticeSeconds = 2.0;

        /// <summary>
        /// 捕获起点允许的最大累计角 [rad]（1000 圈）。θ 是**未折返的绝对角**（从使能零点累计，跨圈不归一）：
        /// 一次整圈捕获就 +360°，所以不能拿 |θ| &gt; 200° 这种单圈界去拒 —— 那会误拒第 2 次及以后的捕获。
        /// 1000 圈只用于抓「计数换算乱码」（32 位计数乱跳是几十万圈量级），远大于任何真实使用。
        /// </summary>
        private const double MaxPlausibleAccumulatedAngleRad = 1000.0 * 2.0 * Math.PI;

        /// <summary>捕获起点允许偏离自然下垂位的上限 [deg]：再大就不在「从 0 开始」的流程里。</summary>
        private const double CaptureStartMaxDeviationDeg = 90.0;

        /// <summary>捕获起点允许的摆杆角速度上限 [rad/s]：还在摆动就等它停。</summary>
        private const double CaptureStartMaxOmegaRadPerSec = 0.5;

        /// <summary>
        /// 读数是否可用 —— 只判信号本身（有限 / 量级可解释），<b>与当前是否在动无关</b>。
        /// 返回 false 时 <paramref name="reason"/> 给出可直接给操作员看的原因。
        /// </summary>
        private static bool IsPendulumReadingUsable(PendulumTelemetry snapshot, out string reason)
        {
            reason = null;
            if (!ControlMath.IsFinite(snapshot.ThetaRad))
            {
                reason = "θ 不是有限数（计数换算异常）";
                return false;
            }
            if (Math.Abs(snapshot.ThetaRad) > MaxPlausibleAccumulatedAngleRad)
            {
                reason = string.Format("累计角 |θ| = {0:F0}° 超出可解释范围（疑似计数换算乱码）",
                    Math.Abs(snapshot.ThetaRad) * (180.0 / Math.PI));
                return false;
            }
            return true;
        }

        /// <summary>周期线程调用：跟踪摆杆原始计数最近一次变化的时刻。</summary>
        private void UpdatePendulumLiveness(long nowTicks, uint pendulumRaw)
        {
            if (!_pendulumLivenessPrimed)
            {
                _pendulumLivenessPrimed = true;
                _pendulumRawPrev = pendulumRaw;
                Volatile.Write(ref _pendulumLastChangeTicks, nowTicks);
                return;
            }
            if (pendulumRaw != _pendulumRawPrev)
            {
                _pendulumRawPrev = pendulumRaw;
                Volatile.Write(ref _pendulumLastChangeTicks, nowTicks);
            }
        }

        /// <summary>连接 / 断开时清空存活判据，避免跨会话拿旧时刻当「刚变化过」。</summary>
        private void ResetPendulumLiveness()
        {
            _pendulumLivenessPrimed = false;
            _pendulumRawPrev = 0;
            Volatile.Write(ref _pendulumLastChangeTicks, 0);
        }

        /// <summary>
        /// 按当前样本做一次系统辨识（自然频率 / 阻尼 / 偏置 / 可捕获角速度上限 / 泵参数 / k_e 初值）。
        /// 纯计算，不改任何参数；是否应用由调用方（UI / CLI）决定。样本不足时 Sufficient=false，绝不编数。
        /// </summary>
        public IdentificationResult IdentifyNow()
        {
            ThrowIfDisposed();
            // 用「用户当前请求的参数」（影子）而不是周期顶换后的 active：断开时也按界面值算 k_e / 目标能量。
            return _identifier.Identify(_limitsShadow, _swingShadow);
        }

        /// <summary>取最近 20 条捕获记录（按时间先后，最新在最后）。</summary>
        public CaptureRecord[] CaptureRecordsSnapshot()
        {
            return _identifier.SnapshotCaptures();
        }

        /// <summary>导入持久化的捕获记录（启动自动载入时调用；整体替换内存历史）。</summary>
        public void ImportCaptureRecords(System.Collections.Generic.IEnumerable<CaptureRecord> records)
        {
            _identifier.ImportCaptures(records);
        }

        /// <summary>
        /// 受控停（QuickStop 路径）：0x0002 Quick Stop 按 0x6085 急停减速度斜坡减速 → 确认 QuickStopActive →
        /// 0x0000 去使能 → Stopped。不直接断力矩（断力矩 = 负载自由滑行），等待有界（2 s），
        /// 超时 / 故障 / 本就未使能直接收尾，不卡死在中间态。
        /// 同时是故障复位动作：清 EStopLatch。清之前只读复检 S11，硬接线急停没松开就保持 Fault 并拒绝。
        /// </summary>
        public void Stop()
        {
            ThrowIfDisposed();
            if (State == EngineState.Disconnected)
            {
                RaiseDiagnostic("总线没连，没什么可停。");
                return;
            }
            Interlocked.Exchange(ref _eStopRequested, 0);
            Interlocked.Exchange(ref _pendingCommand, CmdStop);
            RaiseDiagnostic("已请求受控停。");
        }

        /// <summary>
        /// 任意态立即把 0x6040 清成 0x0000（Disable Voltage）→ Fault，并置 EStopLatch。
        /// 插队到所有命令前面。软件急停只是清 0x6040，不替代硬接线急停 / STO / 限位。
        /// <para>
        /// 硬路径不排队：除了置请求位，**调用线程还会直接带外写过程映像**。
        /// 周期线程卡在控制律 / 总线里时，请求位可能永远没人消费，带外这一笔照样下发到驱动器。
        /// </para>
        /// </summary>
        public void EmergencyStop()
        {
            ThrowIfDisposed();
            // 先立请求位：周期线程正常时会在下一拍再写一遍安全输出，并收口它私有的使能子流程状态。
            Volatile.Write(ref _eStopRequested, 1);
            Interlocked.Exchange(ref _pendingCommand, CmdEStop);
            Volatile.Write(ref _eStopLatch, 1);

            string error;
            int holdCount;
            if (!TryWriteDisableOutOfBand(out holdCount, out error))
            {
                RaiseDiagnostic("急停：请求位已置，但带外写 0x6040=0 未成功（" +
                    (string.IsNullOrEmpty(error) ? "总线会话不可写" : error) +
                    "），只能等周期线程消费请求位。");
                return;
            }
            if (!string.IsNullOrEmpty(error))
            {
                RaiseDiagnostic("急停：已带外写 0x6040=0（目标钉在 " + holdCount + "），但" + error);
                return;
            }
            RaiseDiagnostic("急停已下发：调用线程已带外写 0x6040=0，目标钉在 " + holdCount + "，回读确认驱动器已退出 Operation Enabled。");
        }

        /// <summary>
        /// 带外去使能：在调用线程直接写过程映像，写序为
        /// ① 0x607A 目标钉到实测位置 → ② 0x6060 = CSP → ③ 0x6040 = 0x0000（Disable Voltage），
        /// 最后回读状态字确认驱动器真的退出了 Operation Enabled。
        /// <para>
        /// 先钉目标再断使能：中途若被总线取走一帧，最坏也只是"目标=实测位置 + 旧使能"，不会产生运动。
        /// 读不到实测位置时沿用上一拍已确认的目标，绝不写 0 制造位置跳变。
        /// </para>
        /// </summary>
        /// <param name="holdCount">目标被钉住的计数值。</param>
        /// <param name="error">失败 / 未确认的原因；全部正常时为 null。</param>
        /// <returns>false = 没有可写的会话或写不进去；true = 已写入过程映像。</returns>
        private bool TryWriteDisableOutOfBand(out int holdCount, out string error)
        {
            holdCount = 0;
            error = null;
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen) return false;

            try
            {
                ref readonly StepperTxPdo input = ref bus.StepperInput();
                holdCount = input.ActualPosition;
            }
            catch (Exception ex)
            {
                holdCount = _lastTargetValid ? _lastTargetCount : 0;
                error = "读实测位置失败（沿用上一拍目标 " + holdCount + "）：" + DiagText.Describe(ex);
            }

            try
            {
                ref StepperRxPdo output = ref bus.StepperOutput();
                output.TargetPosition = holdCount;
                output.ModesOfOperation = CiA402.ModeCsp;
                output.ControlWord = CiA402.CwDisableVoltage;
            }
            catch (Exception ex)
            {
                error = "写 0x6040=0 失败：" + DiagText.Describe(ex);
                return false;
            }

            _lastTargetCount = holdCount;
            _lastTargetValid = true;

            // 回读确认：判据取驱动器状态字，不看我们自己刚写的输出映像
            //（周期线程还活着时会照常消费急停请求再写一遍，输出映像的写入时序不能当唯一证据）。
            long startTicks = Stopwatch.GetTimestamp();
            long deadline = startTicks + (long)(EStopConfirmSeconds * Stopwatch.Frequency);
            while (true)
            {
                try
                {
                    ref readonly StepperTxPdo input = ref bus.StepperInput();
                    if (!CiA402.IsOperationEnabled(input.StatusWord)) return true;
                }
                catch (Exception ex)
                {
                    error = "回读状态字失败：" + DiagText.Describe(ex);
                    return true;
                }

                if (Stopwatch.GetTimestamp() >= deadline)
                {
                    error = string.Format("{0:F0} ms 内驱动器状态字仍显示 Operation Enabled。",
                        EStopConfirmSeconds * 1000.0);
                    return true;
                }
                Thread.Sleep(EStopConfirmPollMs);
            }
        }

        // ==================== 手动点动 ====================

        /// <summary>点动中（JogStart 后、JogStop 前）。UI 用它做「手动中禁启动」互斥。</summary>
        public bool IsJogActive
        {
            get { return Volatile.Read(ref _jogDirection) != 0; }
        }

        /// <summary>
        /// 受控停序列进行中（QuickStop 路径 0x0002→0x0000 未走完），含收尾后驱动尚挂快停态的短暂余量。
        /// UI / CLI 用它挡并发操作、免把自己送的 QuickStopActive 误读成硬急停。
        /// </summary>
        public bool IsControlledStopActive
        {
            get { return Volatile.Read(ref _stopPhase) != 0 || Volatile.Read(ref _stopGraceCycles) > 0; }
        }

        /// <summary>
        /// 手动点动开始：摆臂目标按 <see cref="JogSpeedRadPerSec"/> 朝 direction（-1 左 / +1 右）推进，
        /// 受 φ 软限位与每拍增量护栏管。按住即动、松开即停（<see cref="JogStop"/>）。
        /// 只在 Enabled（Ready）态有效：未使能、自动运行（起摆 / 平衡）、受控停 / 急停锁存中一律拒绝并报原因。
        /// **点动不改写软限位、也不因软限位中止**：目标越界只在控制环里钳到限位内 + 记一条日志（节流 2 s）。
        /// </summary>
        public void JogStart(int direction)
        {
            string reason;
            TryJogStart(direction, out reason);
        }

        /// <summary>
        /// 同 <see cref="JogStart"/>，但把拒绝原因带出来给前端显示（前端不该只看到一个泛化的「引擎侧拒绝」）。
        /// 返回 false = 未激活点动，<paramref name="reason"/> 是可读原因（同时已发诊断）。
        /// </summary>
        public bool TryJogStart(int direction, out string reason)
        {
            ThrowIfDisposed();
            if (direction != -1 && direction != 1)
                return RejectMotion("点动方向只能是 -1（左）或 +1（右），收到 " + direction + "。", out reason);
            if (_stopPhase != 0)
                return RejectMotion("受控停进行中，点动被拒。", out reason);
            if (IsEStopLatched)
                return RejectMotion("急停锁存未清，点动被拒：先「停止」复位再使能。", out reason);
            if (_capture.IsWaiting)
                return RejectMotion("整圈捕获等待中点动被拒：摆臂要保持不动，先取消等待。", out reason);
            if (_capture.IsCapturing)
                return RejectMotion("整圈捕获记录中点动被拒：摆臂要保持不动，先结束捕获。", out reason);
            EngineState state = State;
            if (state != EngineState.Enabled)
            {
                return RejectMotion(string.Format(
                    "点动只在已使能（Ready）态有效，当前 {0}，点动无效。先「使能」再点动。", state), out reason);
            }

            // 点动不设置软限位、也不因软限位中止：限位是用户显式配置的参数，不是点动的副产品。
            // 目标越界由控制环钳到限位内并记日志（见 RunControlLaw 的点动分支），点动本身照常有效。
            // 只有「限位本身不合法」才拒绝 —— 那不是限位语义，是配置错误（钳位区间都构造不出来）。
            SafetyLimits limits = SnapshotRequestedLimits();
            if (!ControlMath.IsFinite(limits.PhiMinRad) || !ControlMath.IsFinite(limits.PhiMaxRad) ||
                !(limits.PhiMinRad < limits.PhiMaxRad))
            {
                return RejectMotion("软限位不合法（不是有限数或下限 ≥ 上限），点动被拒：先修正「设备限制参数」。", out reason);
            }

            Volatile.Write(ref _jogDirection, direction);
            reason = null;
            return true;
        }

        /// <summary>拒绝一次运动入口：发诊断并返回 false，原因经 out 交给前端。</summary>
        private bool RejectMotion(string message, out string reason)
        {
            reason = message;
            RaiseDiagnostic(message);
            return false;
        }

        /// <summary>
        /// 用户当前请求的软限位快照（影子缓冲，加锁读；控制环下一拍就按它顶换）。
        /// 公开的 <see cref="SafetyLimits"/> 也走这里 —— 内外读同一份真相，不出现两个口径。
        /// </summary>
        private SafetyLimits SnapshotRequestedLimits()
        {
            lock (_paramGate)
            {
                return _limitsShadow;
            }
        }

        /// <summary>
        /// 自动运动（起摆 / 平衡 / 整圈捕获）的软限位前置校验。软限位在这里**不再中止流程**：
        /// 回中目标是起始位 0°，若 0° 不在 [下限, 上限] 内，控制环每拍本来就会把目标钳到最近的边界，
        /// 所以这里只记一条错误日志（如实记录越界事实）并放行，绝不因为限位把整个起摆 / 平衡拒掉。
        /// 唯一仍然拒绝的是「限位本身不合法」（NaN / 下限 ≥ 上限）—— 那不是限位语义，是配置错误，
        /// 钳位区间都构造不出来，必须先把参数改对。
        /// </summary>
        private bool CheckSoftLimitBeforeMotion(string action, out string reason)
        {
            SafetyLimits limits = SnapshotRequestedLimits();
            if (!ControlMath.IsFinite(limits.PhiMinRad) || !ControlMath.IsFinite(limits.PhiMaxRad) ||
                !(limits.PhiMinRad < limits.PhiMaxRad))
            {
                return RejectMotion("软限位不合法（不是有限数或下限 ≥ 上限），" + action + "被拒：先修正「设备限制参数」。", out reason);
            }
            if (ArmHomeRad < limits.PhiMinRad || ArmHomeRad > limits.PhiMaxRad)
            {
                double clampedHome = ControlMath.Clamp(ArmHomeRad, limits.PhiMinRad, limits.PhiMaxRad);
                RaiseDiagnostic(string.Format(
                    "[LIMIT] {0}：起始位 0° 不在软限位 [{1:F1}°, {2:F1}°] 内，按限位钳位放行（回中目标钳到 {3:F1}°），" +
                    "流程不中止。要恢复真回中请把软限位改成包含 0° 的区间。",
                    action, limits.PhiMinRad * 180.0 / Math.PI, limits.PhiMaxRad * 180.0 / Math.PI,
                    clampedHome * 180.0 / Math.PI));
            }
            reason = null;
            return true;
        }

        /// <summary>点动松开：目标冻结在当前位置（松开即停），摆臂保持不回中、不跳变。</summary>
        public void JogStop()
        {
            Volatile.Write(ref _jogDirection, 0);
        }

        // ==================== 参数 ====================

        /// <summary>写平衡级联增益的影子缓冲并自增 Generation，下一拍顶换，热生效。</summary>
        public void SetBalancePid(PidGains gains)
        {
            string reason;
            if (!gains.IsValid(out reason))
            {
                RaiseDiagnostic("平衡增益不合法，未写入：" + reason);
                return;
            }
            // 旧版参数文件里没有加速度律字段（读出来全 0）：按内置默认补齐，
            // 绝不能让 Ka=0 进控制律 —— 那比不稳还糟，外环会完全没有摆杆反馈。
            bool substituted = ApplyBalanceLawDefaults(ref gains);
            lock (_paramGate)
            {
                gains.Generation = _pidShadow.Generation + 1;
                Interlocked.Increment(ref _paramVersion);
                _pidShadow = gains;
                Interlocked.Increment(ref _paramVersion);
            }
            Volatile.Write(ref _paramDirty, 1);
            Interlocked.Exchange(ref _pendingCommand, CmdSetGains);
            RaiseDiagnostic(string.Format(
                "平衡增益已排队：Ka={0} Kad={1} Kai={2} Kφ={3} Kφ̇={4} AccMax={5:F0} ArmRateMax={6:F2} " +
                "| 内环 KpPhi={7} KiPhi={8} KdPhi={9} gen={10}",
                ControlMath.Gain(gains.Ka), ControlMath.Gain(gains.Kad), ControlMath.Gain(gains.Kai),
                ControlMath.Gain(gains.KPhi), ControlMath.Gain(gains.KPhiDot),
                gains.AccMax, gains.ArmRateMax,
                ControlMath.Gain(gains.KpPhi), ControlMath.Gain(gains.KiPhi), ControlMath.Gain(gains.KdPhi),
                gains.Generation));
            NoticeLegacyGainsIfNeeded(substituted, false);
        }

        /// <summary>写起摆参数的影子缓冲并自增 Generation，下一拍顶换。</summary>
        public void SetSwingUpParams(global::FurutaPendulum.Control.SwingUpParams p)
        {
            string reason;
            if (!p.IsValid(out reason))
            {
                RaiseDiagnostic("起摆参数不合法，未写入：" + reason);
                return;
            }
            lock (_paramGate)
            {
                p.Generation = _swingShadow.Generation + 1;
                Interlocked.Increment(ref _paramVersion);
                _swingShadow = p;
                Interlocked.Increment(ref _paramVersion);
            }
            Volatile.Write(ref _paramDirty, 1);
            Interlocked.Exchange(ref _pendingCommand, CmdSetSwingUpParams);
            RaiseDiagnostic(string.Format(
                "起摆参数已排队：Ke={0} AMax={1:F3} KPhi={2} KPhiDot={3} 泵幅={4:F3}rad/s² 泵频={5:F2}Hz gen={6}",
                ControlMath.Gain(p.Ke), p.AMax, ControlMath.Gain(p.KPhi), ControlMath.Gain(p.KPhiDot),
                p.PumpAmplitude, p.PumpFrequencyHz, p.Generation));
        }

        /// <summary>写安全阈值的影子缓冲并自增 Generation，下一拍顶换。</summary>
        public void SetSafetyLimits(SafetyLimits s)
        {
            string reason;
            if (!s.IsValid(out reason))
            {
                RaiseDiagnostic("安全阈值不合法，未写入：" + reason);
                return;
            }
            lock (_paramGate)
            {
                s.Generation = _limitsShadow.Generation + 1;
                Interlocked.Increment(ref _paramVersion);
                _limitsShadow = s;
                Interlocked.Increment(ref _paramVersion);
            }
            Volatile.Write(ref _paramDirty, 1);
            RaiseDiagnostic(string.Format(
                "安全阈值已排队：θ_trip={0:F3} θ_lost={1:F3} φ_err={2:F3} φ∈[{3:F2},{4:F2}] ω_arm={5:F2} gen={6}",
                s.ThetaTripRad, s.ThetaLostRad, s.PhiErrMaxRad, s.PhiMinRad, s.PhiMaxRad,
                s.OmegaArmMaxRadPerSec, s.Generation));
        }

        /// <summary>
        /// 当前配置的平衡级联增益（最近一次被 <see cref="SetBalancePid"/> 接受的那整组值）。
        /// 参数唯一真相源：CLI / UI / 保存 / 诊断读到的永远是用户最后设的值，
        /// 不因「周期线程还没顶换」「当前 Disconnected 没有周期线程」而读回默认值。
        /// 控制拍上真正生效的是私有的 <see cref="_pidActive"/>，只在周期线程拍首顶换。
        /// </summary>
        public PidGains BalancePid
        {
            // 结构体拷贝不是原子操作：与 SetBalancePid 的写入共用 _paramGate，避免读到半新半旧的一组值。
            get { lock (_paramGate) { return _pidShadow; } }
        }

        /// <summary>
        /// 当前配置的起摆参数（最近一次被 <see cref="SetSwingUpParams"/> 接受的那整组值）。
        /// 与控制拍上的生效副本 <see cref="_swingActive"/> 分离，理由同 <see cref="BalancePid"/>。
        /// </summary>
        public global::FurutaPendulum.Control.SwingUpParams SwingUpParams
        {
            get { lock (_paramGate) { return _swingShadow; } }
        }

        /// <summary>
        /// 当前配置的安全阈值（最近一次被 <see cref="SetSafetyLimits"/> 接受的那整组值）。
        /// 与控制拍上的生效副本 <see cref="_limitsActive"/> 分离，理由同 <see cref="BalancePid"/>。
        /// </summary>
        public SafetyLimits SafetyLimits
        {
            get { return SnapshotRequestedLimits(); }
        }

        /// <summary>
        /// 摆杆编码器每转计数 CPR_PENDULUM（线数 × 4 × 传动比）。现场标定值，0 = 未标定。
        /// 只允许在 Disconnected / Connected / Stopped 改：θ 靠它把计数换成角度，运行中改会让 θ 在一拍内跳变。
        /// 运行态写入直接拒绝并报诊断，值保持原样（读回旧值即可判定没生效）。
        /// </summary>
        public double PendulumCountsPerRev
        {
            get { return _countsPerRevPendulum; }
            set
            {
                EngineState state = State;
                if (state != EngineState.Disconnected && state != EngineState.Connected && state != EngineState.Stopped)
                {
                    RaiseDiagnostic(string.Format(
                        "摆杆每转计数只在 Disconnected / Connected / Stopped 可改，当前 {0}，写入被拒，仍是 {1}。",
                        state, _countsPerRevPendulum));
                    return;
                }
                _countsPerRevPendulum = value;
                RaiseDiagnostic(string.Format("摆杆每转计数已设为 {0}（线数 × 4 × 传动比）。", value));
            }
        }

        /// <summary>
        /// 启动命令行是否显式给了摆杆每转计数（含显式 0）。true = 参数文件的
        /// <c>calibration.pendulum_cpr</c> 不覆盖它；false = 参数文件值优先于默认 2400。
        /// </summary>
        public bool PendulumCountsPerRevExplicit
        {
            get { return _options.PendulumCountsPerRevExplicit; }
        }

        /// <summary>
        /// 摆臂减速比 = 电机转数 / 摆臂转数（构造期定值，运行期没有改写口）。
        /// 前端保存参数文件时把它记进 <c>calibration.arm_gear_ratio</c>，下次启动由入口恢复。
        /// </summary>
        public double ArmGearRatio
        {
            get { return _options.ArmGearRatio; }
        }

        /// <summary>
        /// 摆臂每转计数 CPR_ARM（电机每转计数 P × 减速比），摆臂标定的**权威值**。
        /// 0 = 未标定（此时若 0x2102 × ArmGearRatio 也推不出就拒绝运动，不猜）；给值就以它为准。
        /// 与 <see cref="PendulumCountsPerRev"/> 语义完全对称：只允许在 Disconnected / Connected / Stopped 改，
        /// 因为 φ 靠它把计数换成角度，运行中改会让 φ 在一拍内跳变。运行态写入直接拒绝并报诊断，值保持原样。
        /// <para>
        /// CLI 的 `--arm-cpr` 旗标已接线（写到这里，写完读回验证）；实值看
        /// <see cref="ResolvedArmCountsPerRev"/>。
        /// </para>
        /// </summary>
        public int ArmCountsPerRev
        {
            get { return _options.ArmCountsPerRev; }
            set
            {
                EngineState state = State;
                if (state != EngineState.Disconnected && state != EngineState.Connected && state != EngineState.Stopped)
                {
                    RaiseDiagnostic(string.Format(
                        "摆臂每转计数只在 Disconnected / Connected / Stopped 可改，当前 {0}，写入被拒，仍是 {1}。",
                        state, _options.ArmCountsPerRev));
                    return;
                }
                _options.ArmCountsPerRev = value;
                RaiseDiagnostic(string.Format(
                    "摆臂每转计数已设为 {0}（电机每转计数 × 减速比），下次使能 / 起摆时定标并自检。", value));
            }
        }

        /// <summary>
        /// 摆臂步进从站的 0 基下标（连接前的请求值，与 PendulumEngineOptions.ArmSlaveIndex 同源）。
        /// -1 = 自动识别。它只在 Connect 期生效：**只允许在 Disconnected 改**，
        /// 其余状态一律拒写并保持原值（读回旧值即可判定没生效）。
        /// </summary>
        public int ArmSlaveIndex
        {
            get { return _options.ArmSlaveIndex; }
            set
            {
                if (State != EngineState.Disconnected)
                {
                    RaiseDiagnostic(string.Format(
                        "摆臂从站下标只在 Disconnected 可改（它只在 Connect 期生效），当前 {0}，写入被拒，仍是 {1}。",
                        State, _options.ArmSlaveIndex));
                    return;
                }
                _options.ArmSlaveIndex = value;
                RaiseDiagnostic(string.Format(
                    "摆臂从站下标已设为 {0}（0 基，-1 = 自动识别），下次 Connect 生效。", value));
            }
        }

        /// <summary>
        /// 连接后实际选中的摆臂步进从站 0 基下标。未连接 = -1。
        /// 自动识别时它不等于请求值（请求值是 -1），前端展示用它，不要拿 ArmSlaveIndex 当结果。
        /// </summary>
        public int ResolvedArmSlaveIndex
        {
            get
            {
                BusSession bus = _bus;
                return bus == null ? -1 : bus.ArmSlaveIndex;
            }
        }

        /// <summary>
        /// 连接后实际用的网卡接口名（显式给名的匹配结果 / 空 NicName 的自动匹配结果）。未连接 = 空。
        /// 自动匹配时它不等于请求值（请求值是空串），前端展示与诊断用它，不要拿 NicName 当结果。
        /// </summary>
        public string ResolvedNicName
        {
            get
            {
                BusSession bus = _bus;
                return bus == null || bus.NicName == null ? string.Empty : bus.NicName;
            }
        }

        /// <summary>
        /// 摆臂标定的实值 CPR_ARM（电机每转计数 × 减速比）。已定标返回定标值：0x2102 实读 P ×
        /// 减速比的推导结果，或 0x2102 读不到时用的显式 <see cref="ArmCountsPerRev"/>
        /// （使能 / 起摆时 <c>RefreshArmCalibration</c> 定标落下来的那个数）；未定标返回 0。
        /// 前端展示与诊断用它，不要拿 <see cref="ArmCountsPerRev"/> 当结果 —— 那只是兜底请求值。
        /// </summary>
        public int ResolvedArmCountsPerRev
        {
            get
            {
                double resolved = _countsPerRevArm;
                if (resolved > 0) return (int)Math.Round(resolved, MidpointRounding.AwayFromZero);
                int explicitCpr = _options.ArmCountsPerRev;
                return explicitCpr > 0 ? explicitCpr : 0;
            }
        }

        /// <summary>
        /// 摆杆计数的置零基准（原始 32 位计数）。θ = (raw − 本值) × 2π / CPR_PENDULUM。
        /// 只读展示用：使能自动归零或「摆杆置零」后这里就是当时的原始计数。未连接时是上一次的值。
        /// </summary>
        public int PendulumZeroRawCount
        {
            get { return unchecked((int)Volatile.Read(ref _countZeroRaw)); }
        }

        /// <summary>
        /// 摆臂 0x6064 的零点计数（φ = 0 对应的原始位置）。使能自动归零或「摆臂设起点」时写入。
        /// 只读展示用，不参与任何控制判据。
        /// </summary>
        public int ArmZeroCount
        {
            get { return Volatile.Read(ref _phiZeroCount); }
        }

        /// <summary>
        /// 摆臂零点是否已被用户明确设定（<see cref="SetArmZeroCount"/> 或 <see cref="ZeroArm"/>）。
        /// true = 以后首次使能沿用这个零点；false = 首次使能仍把当前位置锁成 φ=0。
        /// </summary>
        public bool ArmZeroCountSet
        {
            get { return Volatile.Read(ref _armZeroOverrideSet) != 0; }
        }

        // ==================== 状态与遥测 ====================

        /// <summary>状态机当前状态。</summary>
        public EngineState State
        {
            get { return (EngineState)Volatile.Read(ref _state); }
        }

        /// <summary>急停锁存位。置位后 enable / swingup / balance 一律拒绝，只有 Stop() 能清。</summary>
        public bool IsEStopLatched
        {
            get { return Volatile.Read(ref _eStopLatch) != 0; }
        }

        /// <summary>
        /// 硬接线急停 / STO 是否已动作（S11 的只读证据，取自 0x6041 的 Quick Stop 位）。
        /// Stop() 清锁存前会先复检它，没松开就保持 Fault 并拒绝；前端也可以拿它做提示。
        /// </summary>
        public bool EmergencyStopInputActive
        {
            get
            {
                PendulumTelemetry t;
                return TryReadTelemetry(out t) && CiA402.IsSafetyStopAsserted(t.StatusWord);
            }
        }

        /// <summary>seqlock 最新快照。读不到就返回最近一次成功的快照。</summary>
        public PendulumTelemetry Telemetry
        {
            get
            {
                PendulumTelemetry t;
                return _slot.TryRead(out t) ? t : default(PendulumTelemetry);
            }
        }

        /// <summary>读一次 seqlock 快照。正在写时返回 false，本帧跳过，不阻塞。</summary>
        public bool TryReadTelemetry(out PendulumTelemetry snapshot)
        {
            return _slot.TryRead(out snapshot);
        }

        /// <summary>界面自检读取真实命令槽，不用第二套动作记录器证明按钮已接线。</summary>
        internal int PendingCommandForAudit
        {
            get { return Volatile.Read(ref _pendingCommand); }
        }

        /// <summary>
        /// --ui-audit 专用状态注入：仍写真实状态字段与遥测 seqlock，MainForm 的按钮矩阵和 Click
        /// 走生产同一路径。没有总线时不会创建控制线程，也不会产生任何 PDO / 电机输出。
        /// </summary>
        internal void InjectUiAuditState(EngineState state, int armRaw, bool liveTelemetry, bool estopLatched)
        {
            Volatile.Write(ref _state, (int)state);
            Volatile.Write(ref _eStopLatch, estopLatched ? 1 : 0);
            Volatile.Write(ref _faultCode, (int)(state == EngineState.Fault ? FaultCode.UserStop : FaultCode.None));
            Volatile.Write(ref _pendingCommand, CmdNone);
            Volatile.Write(ref _stopPhase, 0);
            Volatile.Write(ref _stopGraceCycles, 0);
            Volatile.Write(ref _jogDirection, 0);
            _enablePhase = PhaseIdle;
            _capture.ResetSession();

            PendulumTelemetry t = new PendulumTelemetry();
            t.Sequence = 1;
            t.TimestampTicks = liveTelemetry ? Stopwatch.GetTimestamp() : 0;
            t.EngineState = state;
            t.ArmPositionCount = armRaw;
            t.ArmTargetCount = armRaw;
            t.ModesDisplay = CiA402.ModeCsp;
            t.ActualWkc = 4;
            t.ExpectedWkc = 4;
            t.ArmSlaveInOp = true;
            t.GcanSlaveInOp = true;
            t.OwnedSlavesResponding = true;
            t.EStopLatch = estopLatched;
            t.FaultCode = state == EngineState.Fault ? FaultCode.UserStop : FaultCode.None;
            _slot.Write(t);
        }

        /// <summary>从遥测环里批取历史样本，返回实取条数。画曲线用，落后太多就丢并计数。</summary>
        public int ReadTelemetryBatch(PendulumTelemetry[] dst, int max)
        {
            return _ring.TryReadBatch(dst, max);
        }

        /// <summary>
        /// 总线级状态快照（主站状态 / 真 OP / 链路与两口 / RTcnt / 从站在线数）。
        /// 只读控制层缓存的状态与诊断，<b>不发帧、不写 PDO</b>，UI 线程按 10–20 Hz 调用安全。
        /// 未连接返回 false，前端显示"—"而不是 0。
        /// </summary>
        public bool TryReadBusStatus(out BusStatusSnapshot status)
        {
            BusSession bus = _bus;
            if (bus == null)
            {
                status = default(BusStatusSnapshot);
                return false;
            }
            bool ok = bus.TryReadBusStatus(out status);
            // 周期序号由控制线程侧持有（内核 CycleCount），随同一份快照给出，UI 不必再读一遍诊断对象。
            ControlThread control = _control;
            status.PdoCycleCountKnown = control != null;
            status.PdoCycleCount = control == null ? 0L : control.CycleCount;
            return ok;
        }

        /// <summary>抖动 / WKC / 丢帧等统计。拿不到的项用 NativeXxxValid=false 表示"不可用"。</summary>
        public EngineDiagnostics Diagnostics
        {
            get
            {
                EngineDiagnostics d = new EngineDiagnostics();
                TimingSnapshot snap;
                if (_jitterStats.TryRead(out snap)) d.CycleJitterUs = snap;
                if (_computeStats.TryRead(out snap)) d.ThetaLoopUs = snap;
                ControlThread control = _control;
                d.CycleCount = control == null ? 0 : control.CycleCount;
                BusSession bus = _bus;
                long cycleNs = bus == null ? (long)CycleConstants.DefaultCycleNs : bus.CycleNs;
                d.BusCycleHz = (uint)(1000000000.0 / cycleNs);
                if (bus != null)
                {
                    double avg, max, round, load;
                    if (bus.TryReadBusTiming(out avg, out max, out round, out load))
                    {
                        d.BusAvgJitterUs = avg;
                        d.BusMaxJitterUs = max;
                        d.BusRoundtripUs = round;
                        d.BusLoadPercent = load;
                        d.NativeTimingValid = true;
                    }
                    ushort actual, expected;
                    if (bus.TryReadWkc(out actual, out expected))
                    {
                        d.ActualWkc = actual;
                        d.ExpectedWkc = expected;
                        d.NativeWkcValid = true;
                        int deficit = (int)expected - (int)actual;
                        d.WcDeficit = deficit > 0 ? deficit : 0;
                    }
                    d.PdoFrameLossTotal = bus.PdoFrameLossTotal;
                    d.PdoFrameLossConsecutive = bus.PdoFrameLossConsecutive;
                }
                else
                {
                    d.ActualWkc = _lastActualWkc;
                    d.ExpectedWkc = _lastExpectedWkc;
                }
                // 多从站拓扑：自有两台下标 + 旁观从站状态一览（只读只展示，不参与安全判据）。
                d.SlaveCount = bus == null ? 0 : bus.SlaveCount;
                d.ArmSlaveIndex = bus == null ? -1 : bus.ArmSlaveIndex;
                d.GcanSlaveIndex = bus == null ? -1 : bus.GcanSlaveIndex;
                d.CounterSlice = bus == null ? GcanSliceKind.Unknown : bus.CounterSlice;
                d.ObserverSlaveSummary = bus == null ? string.Empty : bus.BuildObserverSummary();
                d.DroppedTelemetryPackets = _ring.Dropped;
                return d;
            }
        }

        /// <summary>
        /// 取出状态迁移 / 故障 / 诊断并 raise。由 UI 的 200ms 定时器或 CLI 主循环调用。
        /// 事件不在周期线程里同步调前端，前端抛异常也不会回灌周期线程。
        /// </summary>
        public void PumpEvents()
        {
            if (_disposed) return;

            // S9 的另一半：worker 自己带故障退出时在这里判。
            ControlThread control = _control;
            if (control != null && control.FirstFault != null)
            {
                Interlocked.CompareExchange(ref _callbackException, control.FirstFault, null);
                LatchFault(FaultCode.CallbackException);
            }

            // S10 的另一半：周期线程整体停摆（心跳超 200 ms）。
            BusSession bus = _bus;
            if (bus != null && bus.IsOpen)
            {
                // 旁观从站掉站 / 掉出 OP / 掉 WKC 只报诊断事件，不触发 Fault（内部 1 Hz 节流）。
                bus.ScanObserverSlaves();

                EngineState state = State;
                bool shouldRun = state == EngineState.Connected || state == EngineState.Enabled ||
                                 state == EngineState.Swinging || state == EngineState.Balancing;
                long beat = Interlocked.Read(ref _telemetryBeatTicks);
                if (shouldRun && beat != 0 &&
                    Stopwatch.GetTimestamp() - beat > Stopwatch.Frequency / 5)
                {
                    LatchFault(FaultCode.TimingInvalid);
                }
            }

            EngineEvent item;
            while (_events.TryDequeue(out item))
            {
                if (item.Kind == EngineEventKind.StateChanged)
                {
                    RaiseStateChanged(item.FromState, item.ToState);
                }
                else if (item.Kind == EngineEventKind.Faulted)
                {
                    FaultInfo fault = item.Fault;
                    fault.Detail = FormatFaultDetail(fault);
                    // 现场日志必须有故障码：故障码枚举名 + 触发条件单独打一行（字符串只在慢路径拼）。
                    RaiseDiagnostic(FormatSafetyFaultLine(fault));
                    RaiseFaulted(fault);
                }
                else if (item.Kind == EngineEventKind.Diagnostic)
                {
                    RaiseDiagnostic(item.Text);
                }
                else if (item.Kind == EngineEventKind.CaptureCompleted)
                {
                    // 捕获记录：CAPTURE 行在这里拼（慢路径），周期线程只传结构体。
                    RaiseDiagnostic(FormatCaptureLine(item.Capture));
                    RaiseCaptureCompleted(item.Capture);
                }
            }

            // 周期回调异常要在事件里如实带上堆栈前 500 字。
            Exception pending = Interlocked.Exchange(ref _callbackException, null);
            if (pending != null)
            {
                RaiseDiagnostic("周期回调异常：" + DiagText.Describe(pending));
            }
        }

        // ==================== 零点 ====================

        /// <summary>
        /// 闭环是否在跑：已使能 / 起摆 / 平衡，或使能子流程还没走完。
        /// 这几个状态下改零点（换算基准）会让 θ、φ 与所有已锚定的位置指令同时跳变 ±当前角，
        /// 所以重标定入口一律先要求去使能。
        /// </summary>
        private bool IsClosedLoopRunning()
        {
            EngineState state = State;
            return state == EngineState.Enabled || state == EngineState.Swinging ||
                   state == EngineState.Balancing || _enablePhase != PhaseIdle;
        }

        /// <summary>
        /// 摆杆计数清零（**重标定**手段，使能成功时已自动做过一次）。
        /// 摆杆必须停在自然下垂位：θ 零点 = 垂位，平衡点 θ_eq = π 的物理约定就靠它。
        /// GC1602：发 Reset Counter CH1 一拍后清 0，再把当前计数锁成零点（有硬件复位命令）。
        /// GC1502：没有 RxPDO / 复位命令，只做软件置零 = 当前计数锁成零点（count_zero 软件基准），不发任何命令。
        /// </summary>
        public void ZeroPendulum()
        {
            ThrowIfDisposed();
            if (State == EngineState.Disconnected)
            {
                RaiseDiagnostic("总线没连，不能清摆杆计数。");
                return;
            }
            // 闭环运行中改换算基准，θ 会整体跳变、所有已锚定的目标同时错位，必须先去使能再置零。
            if (IsClosedLoopRunning())
            {
                RaiseDiagnostic("闭环运行中不能重标定零点：请先「停止」去使能，再重新置零。");
                return;
            }
            if (_capture.IsWaiting || _capture.IsCapturing)
            {
                RaiseDiagnostic("整圈捕获进行中不能重标定摆杆零点（θ 会跳变、累计角失效）：先取消捕获。");
                return;
            }
            Interlocked.Exchange(ref _pendingCommand, CmdZeroPendulum);
            RaiseDiagnostic("已请求重标定摆杆零点（摆杆须在自然下垂位，同时把摆臂当前位置锁成 φ=0）。");
        }

        /// <summary>
        /// 摆臂重标定（使能成功时已自动做过一次）：把当前 0x6064 锁成 φ_zero_count，
        /// 此后 φ 读数从 0 起算。**不设 home**——起始位置恒等于坐标 0（<see cref="ArmHomeRad"/>），
        /// 回中 / 收尾目标也恒为 0，不存在"当前角被锁成 home"这回事。
        /// </summary>
        public void ZeroArm()
        {
            ThrowIfDisposed();
            if (State == EngineState.Disconnected)
            {
                RaiseDiagnostic("总线没连，不能清摆臂零点。");
                return;
            }
            // 同摆杆零点：闭环运行中改 φ 基准会让位置指令整体跳变。
            if (IsClosedLoopRunning())
            {
                RaiseDiagnostic("闭环运行中不能重标定零点：请先「停止」去使能，再重新置零。");
                return;
            }
            if (_capture.IsWaiting || _capture.IsCapturing)
            {
                RaiseDiagnostic("整圈捕获进行中不能重标定摆臂零点（φ 会跳变，捕获期间摆臂必须保持不动）：先取消捕获。");
                return;
            }
            Interlocked.Exchange(ref _pendingCommand, CmdZeroArm);
            RaiseDiagnostic("已请求重标定摆臂零点（当前位置 = 坐标 0 = 起始位置）。");
        }

        /// <summary>
        /// 直接指定摆臂零点（原始 0x6064 计数，不做角度换算）。用于界面「设置 0 点」手输 / 立即捕获，
        /// 以及启动时从参数文件恢复。与 <see cref="ZeroArm"/>（下一拍取当前位置）互补：本方法立刻改
        /// <see cref="ArmZeroCount"/> 并记下「用户已设定」，此后首次使能也沿用它，不再被当前位置覆盖。
        /// <para>
        /// 闭环运行中（Enabled / Swinging / Balancing / 使能流程中）拒写：φ 基准一变，位置指令会整体跳变。
        /// 拒写时保持旧值，读回 <see cref="ArmZeroCount"/> 即可判定没生效。
        /// </para>
        /// </summary>
        public void SetArmZeroCount(int rawCount)
        {
            ThrowIfDisposed();
            if (IsClosedLoopRunning())
            {
                RaiseDiagnostic("闭环运行中不能改摆臂零点：请先「停止」去使能，再设置 0 点。写入被拒。");
                return;
            }
            if (_capture.IsWaiting || _capture.IsCapturing)
            {
                RaiseDiagnostic("整圈捕获进行中不能改摆臂零点（φ 会跳变）：先取消捕获。写入被拒。");
                return;
            }
            Volatile.Write(ref _armZeroOverride, rawCount);
            Volatile.Write(ref _armZeroOverrideSet, 1);
            _phiZeroCount = rawCount;
            _phiPrev = 0;
            _phiDotFilt = 0;
            _phiTargetPrimed = false;
            _lastTargetValid = false;
            _glideBase = ArmHomeRad;
            _phiRef = ArmHomeRad;
            RaiseDiagnostic("摆臂零点已设为 raw=" + rawCount + "（原始 0x6064 计数；后续首次使能沿用此零点）。");
        }

        /// <summary>
        /// 直接指定摆臂每转计数 CPR_ARM（现场实测值，仅允许停机态写）。
        /// 立刻用于 counts→φ 与界面的度换算；下次使能 / 起摆仍走 <see cref="RefreshArmCalibration"/>，
        /// 以驱动器 0x2102 实读值复核（实读优先，不一致会在诊断里写明差多少）。
        /// </summary>
        public void SetArmCountsPerRev(int countsPerRev)
        {
            ThrowIfDisposed();
            if (IsClosedLoopRunning())
            {
                RaiseDiagnostic("闭环运行中不能改摆臂每转计数：请先「停止」去使能。写入被拒。");
                return;
            }
            if (countsPerRev <= 0)
            {
                RaiseDiagnostic("摆臂每转计数必须是 >0 的整数，收到 " + countsPerRev + "。写入被拒。");
                return;
            }
            _options.ArmCountsPerRev = countsPerRev;
            // 立刻生效：φ = (0x6064 − 零点) × 2π / CPR_ARM 与控制层速度换算都用它。
            // 使能 / 起摆时 RefreshArmCalibration 会按 0x2102 实读复核并覆盖（硬件事实优先）。
            _countsPerRevArm = countsPerRev;
            RaiseDiagnostic("摆臂每转计数已设为 " + countsPerRev + "（现场实测一圈；下次使能用 0x2102 复核）。");
        }

        /// <summary>
        /// 摆杆计数归零推进一拍，返回本拍要写进 GCAN 输出区的复位位（只有 GC1602 非零）。
        /// <para>
        /// <b>GC1602</b>（AB 正交，有复位命令）：先把 0x7000:1 Reset Counter CH1 置 1 打一拍，
        /// 下一拍把复位后的计数锁成零点（<c>_countZeroRaw</c>）。
        /// </para>
        /// <para>
        /// <b>GC1502</b>（脉冲计数，无 RxPDO / 无复位命令）：当场把当前计数锁成零点（软件置零），不发任何命令。
        /// </para>
        /// 使能完成的自动归零与手动 <see cref="ZeroPendulum()"/> 走同一条路径（<c>_zeroPulsePhase = 2</c> 排队）。
        /// </summary>
        internal ushort StepPendulumZero(GcanSliceKind slice, uint pendulumRaw, bool hardwareResetReachable)
        {
            if (_zeroPulsePhase <= 0) return 0;
            if (slice == GcanSliceKind.Gc1602Counter && hardwareResetReachable && _zeroPulsePhase == 2)
            {
                _zeroPulsePhase = 1;
                return 0x0001;
            }
            _zeroPulsePhase = 0;
            _countZeroRaw = pendulumRaw;
            _thetaPrev = 0;
            _omegaFilt = 0;
            // 手动置零带下来的摆臂零点：与摆杆零点在同一拍落定。
            // 分两拍取会让 φ 基准带上这两拍之间的摆臂位移，两点也就不再互为同一姿态的基准。
            if (_zeroArmCountPending)
            {
                _zeroArmCountPending = false;
                _phiZeroCount = _zeroArmCount;
                // 与 CmdZeroArm 同一口径：这两路归零同时把摆臂零点记成「用户设定」，保存参数时可落盘。
                Volatile.Write(ref _armZeroOverride, _zeroArmCount);
                Volatile.Write(ref _armZeroOverrideSet, 1);
                _phiPrev = 0;
                _phiDotFilt = 0;
                _phiTargetPrimed = false;
                _lastTargetValid = false;
                _glideBase = ArmHomeRad;
                _phiRef = ArmHomeRad;
            }
            // 本会话零点已建立：之后的使能成功不再重建（见 RunEnableSequence）。
            _zeroEstablished = true;
            EnqueueDiagnostic(slice == GcanSliceKind.Gc1602Counter
                ? (hardwareResetReachable
                    ? "摆杆计数已清零（GC1602 复位命令），θ=0 对应自然下垂位。"
                    : "摆杆计数已软件置零（GC1602 输出方向未配置，硬件复位不可达；当前计数锁成零点），θ=0 对应自然下垂位。")
                : "摆杆计数已软件置零（GC1502 无复位命令，当前计数锁成零点），θ=0 对应自然下垂位。");
            return 0;
        }

        // ==================== 周期路径（ControlThread 调用，热路径）====================

        internal void ExecuteCycle()
        {
            try
            {
                ExecuteCycleCore();
            }
            catch (PdoInputStaleException ex)
            {
                // IsLost 还来不及闩上的窗口里，过程映像也可能被判 stale（掉站前最后一帧）。
                // 按从站状态故障收口：根因如实记 EtherCatState，不让陈旧帧进控制律。
                Interlocked.CompareExchange(ref _callbackException, ex, null);
                try
                {
                    EmergencyStopInternal(FaultCode.EtherCatState);
                }
                catch (Exception inner)
                {
                    Interlocked.CompareExchange(ref _callbackException, inner, null);
                    Volatile.Write(ref _state, (int)EngineState.Fault);
                    Volatile.Write(ref _faultCode, (int)FaultCode.EtherCatState);
                }
            }
            catch (Exception ex)
            {
                // S9：周期回调抛异常。锁存异常对象（不在此处拼字符串），立刻进安全态。
                Interlocked.CompareExchange(ref _callbackException, ex, null);
                try
                {
                    EmergencyStopInternal(FaultCode.CallbackException);
                }
                catch (Exception inner)
                {
                    // 周期线程的最后兜底：再抛就逃进内核回调栈了，只能锁一个状态字出去。
                    Interlocked.CompareExchange(ref _callbackException, inner, null);
                    Volatile.Write(ref _state, (int)EngineState.Fault);
                    Volatile.Write(ref _faultCode, (int)FaultCode.CallbackException);
                }
            }
        }

        /// <summary>
        /// 内核已完成的 PDO 周期序号（每个总线周期 +1）。读不到返回 0 = 本拍无法判重（照常推进），
        /// 绝不因为读序号失败停控制律；失败只在第一次记一条诊断。
        /// </summary>
        private ulong ReadBusCycleSequence()
        {
            ControlThread control = _control;
            if (control == null) return 0;

            try
            {
                long count = control.CycleCount;
                return count > 0 ? (ulong)count : 0UL;
            }
            catch (Exception ex)
            {
                // 周期路径不能把异常抛出去：ExecuteCycle 会把它锁成 CallbackException 急停。
                if (Interlocked.Exchange(ref _cycleSequenceReadFailed, 1) == 0)
                    EnqueueDiagnostic("读内核周期序号失败，本会话按「不判重」继续跑：" + DiagText.Describe(ex));
                return 0;
            }
        }

        private void ExecuteCycleCore()
        {
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen) return;

            // 一个总线周期只推进一次控制律（判据 = 内核周期序号，见 _lastStepCycle 处的说明）。
            // 序号没前进 = 还是同一份过程映像：本拍不读输入、不推进积分器、不写 0x607A / 0x6040、
            // 不出遥测。dt 取的是 DENI 周期，只有"一次调用 = 一个总线周期"这个前提成立，时基才对。
            ulong busCycle = ReadBusCycleSequence();
            if (busCycle != 0)
            {
                if (_stepCycleValid && busCycle == _lastStepCycle)
                {
                    Interlocked.Increment(ref _duplicateCycleSkips);
                    if (Interlocked.Exchange(ref _duplicateCycleReported, 1) == 0)
                    {
                        EnqueueDiagnostic(
                            "内核同一周期重复通知（同一份 PdIn 被置位两次）：本拍按重复丢弃，不推进控制律。" +
                            "控制节拍只跟内核周期序号走（每周期 +1），不再按通知次数走。");
                    }
                    return;
                }
                _lastStepCycle = busCycle;
                _stepCycleValid = true;
            }

            // 掉线守卫：先问 SDK 在线真值，再碰过程映像。任一台自有从站掉线时
            // InputsMapping / InputsSliceMapping 会抛 PdoInputStaleException（交出掉站前最后一帧），
            // 这里直接锁故障并停写目标，绝不用陈旧帧跑控制律。
            if (bus.ArmSlaveLost || bus.GcanSlaveLost)
            {
                EmergencyStopInternal(FaultCode.EtherCatState);
                return;
            }

            long t0 = Stopwatch.GetTimestamp();

            // ---- 1. 读输入 ----
            ref readonly StepperTxPdo stepperIn = ref bus.StepperInput();
            // 摆杆计数一律按 32 位位型取：GC1502 是 UDINT（会绕回 0xFFFFFFFF→0），GC1602 是 DINT。
            uint pendulumRaw = bus.PendulumCountRaw();
            uint pendulumFreqHz = bus.PendulumFreqHz();
            // 第 2 路计数/频率：同一份映射内存，本拍一次性取走（只展示，不进控制律）。
            uint pendulumRawCh2 = bus.PendulumCountCh2Raw();
            uint pendulumFreq2Hz = bus.PendulumFreqCh2Hz();
            int pendulumCount = unchecked((int)pendulumRaw);
            UpdatePendulumLiveness(t0, pendulumRaw);
            int armPos = stepperIn.ActualPosition;
            ushort statusWord = stepperIn.StatusWord;
            ushort driveError = stepperIn.ErrorCode;
            sbyte modeDisplay = stepperIn.ModesDisplay;
            uint armDigitalInputs = stepperIn.DigitalInputs;

            // ---- 2. 解码 θ / ω / φ / φ̇ ----
            // 单位换算只在这一处做（rad 单点）：φ = 2π × Pulse / CPR_ARM，CPR_ARM = 电机每转 P × 减速比。
            bool pendulumCalibrated = _countsPerRevPendulum > 0;
            // 未标定时**不给假值**：旧版回落 1.0，等于把编码器计数直接当弧度报出去
            // （遥测里看着像「摆杆在疯转」，实际只是没标定）。与摆臂未标定同一口径：
            // θ / ω 如实写 NaN，并打一条 INFO。
            double cprPendulum = pendulumCalibrated ? _countsPerRevPendulum : double.NaN;
            // 32 位回绕差分：无符号减法再转有符号，越过 0xFFFFFFFF→0 的过零也拿得到正确的小差值。
            int pendulumDelta = ControlMath.CountDelta(pendulumRaw, _countZeroRaw);
            double theta = pendulumCalibrated ? pendulumDelta * ControlMath.TwoPi / cprPendulum : double.NaN;
            if (!pendulumCalibrated && Interlocked.Exchange(ref _pendulumUncalibratedReported, 1) == 0)
            {
                EnqueueDiagnostic(
                    "摆杆未标定（CPR_PENDULUM = 0）：遥测 / CSV 里的 theta_rad / omega_rad_s 本段如实写 nan，" +
                    "不用假每转计数凑一个看起来正常的错值。用 --pendulum-cpr <线数×4×传动比> 给值后再起摆。");
            }            // 频率计交叉校验：GC1502 的 FreqCh1 [Hz] 换算成 rad/s。只进遥测/诊断，绝不进控制律。
            double omegaFromFreq = pendulumCalibrated ? pendulumFreqHz * ControlMath.TwoPi / cprPendulum : double.NaN;
            bool freqCrossCheckValid = bus.CounterSlice == GcanSliceKind.Gc1502Counter &&
                                       _countsPerRevPendulum > 0;
            // 未标定时**不猜**每转计数：旧版拿 1.0 兜底，把 arm_pos_count = −8334 算成
            // φ = −52364.07 rad（真值 −5.235 rad）—— 遥测里看着像「机器疯了」，实际只是没标定。
            // 现在未标定就把 φ / φ̇ 如实给 NaN（CSV 写 nan），并在诊断里明确标「摆臂未标定」。
            // 标定值一旦变（使能时实读 0x2102 定标），本拍重置 φ 的微分基准，避免 φ 跳变把 φ̇ 打飞。
            bool armCalibrated = _countsPerRevArm > 0;
            bool armCprChanged = _cycleArmCprSeen != _countsPerRevArm;
            _cycleArmCprSeen = _countsPerRevArm;
            double phi = armCalibrated
                ? (armPos - _phiZeroCount) * ControlMath.TwoPi / _countsPerRevArm
                : double.NaN;
            if (!armCalibrated && Interlocked.Exchange(ref _armUncalibratedReported, 1) == 0)
            {
                EnqueueDiagnostic(
                    "摆臂未标定（CPR_ARM = 0）：遥测 / CSV 里的 phi_rad / phi_dot_rad_s 本段如实写 nan，" +
                    "不用假每转计数凑一个看起来正常的错值。使能 / 起摆时会实读 0x2102 定标。");
            }
            double omega = 0;
            double phiDot = armCalibrated ? 0.0 : double.NaN;
            if (_feedbackPrimed)
            {
                // 微分由编码器差分 + 同一个一阶低通，不引入第二个滤波器。dt 固定，不按墙钟。
                double omegaRaw = (theta - _thetaPrev) / _dtSec;
                if (ControlMath.IsFinite(omegaRaw))
                    omega = _omegaFilt * _feedbackAlpha + omegaRaw * (1 - _feedbackAlpha);
                else
                    omega = _omegaFilt;

                if (armCalibrated && !armCprChanged)
                {
                    double phiDotRaw = (phi - _phiPrev) / _dtSec;
                    if (ControlMath.IsFinite(phiDotRaw))
                        phiDot = _phiDotFilt * _feedbackAlpha + phiDotRaw * (1 - _feedbackAlpha);
                    else
                        phiDot = _phiDotFilt;
                }
            }
            else
            {
                _feedbackPrimed = true;
            }
            _thetaPrev = theta;
            // 未标定 / 刚换标定：φ 的微分基准直接对齐当前拍，下一拍起才是真微分。
            _phiPrev = armCalibrated ? phi : 0.0;
            _omegaFilt = omega;
            // 未标定：对外（遥测 / 控制律 / 安全判据）如实给 NaN，与 φ / φ̇ 未标定同一口径；
            // 但滤波器内部仍保留有限值，标定恢复后 ω 立刻可用，不会被 NaN 永久污染。
            if (!pendulumCalibrated) omega = double.NaN;
            _phiDotFilt = ControlMath.IsFinite(phiDot) ? phiDot : 0.0;

            double thetaFromUpright = ControlMath.WrapPi(theta - Math.PI);

            // ---- 3. 拍首：参数顶换 + 命令消费 ----
            SwapIfDirty();
            if (_stopGraceCycles > 0) _stopGraceCycles--;
            bool estopRequested = Volatile.Read(ref _eStopRequested) != 0;
            int command = Interlocked.Exchange(ref _pendingCommand, CmdNone);
            if (estopRequested || command == CmdEStop)
            {
                EmergencyStopInternal(FaultCode.None);
                command = CmdNone;
            }
            else if (command != CmdNone)
            {
                ApplyCommand(command, theta, thetaFromUpright, omega, phi, armPos, pendulumCount);
            }

            // ---- 4. WKC 如实读取（expected 固定，只比较不下调）----
            ushort actualWkc, expectedWkc;
            if (bus.TryReadWkc(out actualWkc, out expectedWkc))
            {
                _lastActualWkc = actualWkc;
                _lastExpectedWkc = expectedWkc;
            }

            // ---- 5. 安全联锁 S1..S13 ----
            EngineState state = State;
            SafetyInputs safety = new SafetyInputs();
            safety.State = state;
            safety.ThetaFromUprightRad = thetaFromUpright;
            safety.OmegaRadPerSec = omega;
            safety.PhiRad = phi;
            safety.PhiTargetRad = _phiTargetPrimed ? _phiTargetPrev : phi;
            safety.PhiHomeRad = ArmHomeRad;
            safety.StatusWord = statusWord;
            safety.ErrorCode = driveError;
            // ---- 4b. 自有两台（GCAN + 摆臂）的健康度。旁观从站不进安全判据，只进遥测与诊断。----
            bool armInOp, gcanInOp, ownedResponding;
            bus.ReadOwnedSlaveHealth(out armInOp, out gcanInOp, out ownedResponding);

            safety.OwnedSlavesResponding = ownedResponding;
            safety.OwnedSlavesInOp = armInOp && gcanInOp;
            safety.PdoFrameLossConsecutive = bus.PdoFrameLossConsecutive;
            safety.TelemetryWriteStalled = false;
            // S11 证据一：0x6041 状态字（掉 Quick Stop Active / 自称使能却把 bit5 拉低）。
            safety.EStopInputActive = CiA402.IsSafetyStopAsserted(statusWord);
            // S11 证据二：0x60FD bit23 急停输入（17B TxPDO 才拿得到）。状态字判不了"驱动已去使能时急停仍闭合"，这条补那个盲区。
            safety.ArmEStopInputActive = CiA402.IsDigitalEStopAsserted(armDigitalInputs);
            safety.ModesDisplay = modeDisplay;
            safety.CallbackFault = _callbackException != null;
            safety.EnableSequenceActive = _enablePhase != PhaseIdle;
            safety.ControlledStopActive = _stopPhase != 0;
            safety.OwnQuickStopRecent = _stopPhase != 0 || _stopGraceCycles > 0;
            safety.SwingUpElapsedSec = _swing.PhaseSec;
            safety.SwingUpTimeoutSec = _swingActive.TimeoutMs / 1000.0;

            FaultCode interlockCode;
            if (_interlock.Evaluate(safety, _limitsActive, out interlockCode))
            {
                EmergencyStopInternal(interlockCode);
                state = State;
            }

            // ---- 5b. 整圈捕获推进（等待抬升 → 释放 → 累计一整圈）----
            // 放在控制律分派之前：释放那拍起就按整圈判据记录，不浪费一拍。
            // 摆臂全程钉在进入捕获时的位置，控制律在 Enabled 分支里保持，不因捕获切换状态机。
            // 软限位命中（实测摆臂越界）先停安全态，下面的分派看到 Fault 会写 0x0000。
            if (_capture.IsWaiting || _capture.IsCapturing)
            {
                if (state != EngineState.Enabled || _stopPhase != 0)
                {
                    // 故障 / 停止 / 断开：记录中的尝试先落盘（失效原因如实写），等待态直接作废。
                    FinishCaptureAttempt(t0);
                    _capture.ResetSession();
                }
                else
                {
                    CaptureEvent captureEvent = _capture.Step(
                        t0, theta, omega, phi, phiDot, pendulumCount, armPos, _limitsActive);
                    if (captureEvent == CaptureEvent.SoftLimitTrip)
                    {
                        EmergencyStopInternal(FaultCode.SoftLimit);
                        state = State;
                        FinishCaptureAttempt(t0);
                        _capture.ResetSession();
                    }
                    else if (captureEvent == CaptureEvent.Armed)
                    {
                        EnqueueDiagnostic("整圈捕获：摆杆已在顶部窗口稳定（上膛），现在松手就开始计一整圈。");
                    }
                    else if (captureEvent == CaptureEvent.Released)
                    {
                        EnqueueDiagnostic(string.Format(
                            "整圈捕获：检测到释放（θ={0:F1}°，ω={1:F2} rad/s，抬升方向 {2}）。" +
                            "开始按累计角记录，朝这个方向转满 360° 才算有效。",
                            _capture.ReleaseThetaDeg, _capture.ReleaseOmegaRadPerSec,
                            _capture.LiftSign > 0 ? "正" : "反"));
                    }
                    else if (captureEvent == CaptureEvent.Completed)
                    {
                        FinishCaptureAttempt(t0);
                    }
                    else if (captureEvent == CaptureEvent.Invalidated)
                    {
                        // 失效原因由 FinishCaptureAttempt → 落记录 + 一条诊断，不在这里重复拼。
                        FinishCaptureAttempt(t0);
                    }
                    else if (captureEvent == CaptureEvent.LiftTimeout)
                    {
                        EnqueueDiagnostic(
                            "整圈捕获：120 s 内没检测到释放（摆杆没抬到顶部 180°），已退回普通待机。");
                    }
                    else if (captureEvent == CaptureEvent.LiftNotReachedTop)
                    {
                        EnqueueDiagnostic(string.Format(
                            "整圈捕获：这次抬升最高只到 {0:F0}°（离顶部 180° 还差），已回落；继续等待，" +
                            "请把摆杆抬到顶部附近再松手。", _capture.MaxLiftDeg));
                    }
                }
            }

            // ---- 5c. 在线辨识样本（自由摆动：Enabled；泵能量：Swinging 且泵幅 > 0）----
            _identifier.AddSample(t0, theta, omega, state == EngineState.Enabled);

            // ---- 6. 受控停（QuickStop 路径）+ 控制律 + 使能序列 ----
            ushort controlWord = CiA402.CwDisableVoltage;
            int targetCount = armPos;
            bool saturated = false;

            if (_stopPhase != 0)
            {
                // 受控停 QuickStop 路径：0x0002 斜坡 → 确认 QuickStopActive → 0x0000 收尾，全程目标=实际。
                controlWord = StepControlledStop(statusWord);
                targetCount = armPos;
            }
            else if (state == EngineState.Fault || state == EngineState.Disconnected ||
                (state == EngineState.Stopped && _enablePhase == PhaseIdle))
            {
                // 安全态：断使能，目标钉在实际位置上，绝不跳变。
                // Stopped 只有在没有使能子流程在跑时才短路（契约 §2.2 的 0x6040=0）。
                // StartEnable() 从 Stopped 发起后状态仍是 Stopped，这一支若先吃掉，
                // RunEnableSequence 一拍都跑不到，0x6040 会一直钉在 0x0000（现场 6.5 s 后 GUI 超时，sw 恒 0x0250）。
                controlWord = CiA402.CwDisableVoltage;
                targetCount = armPos;
            }
            else if (_enablePhase == PhaseNoMotionGate || _enablePhase == PhaseDriveEnable)
            {
                targetCount = armPos;
                controlWord = RunEnableSequence(statusWord, driveError, modeDisplay, armPos,
                    stepperIn.ActualVelocity, theta, pendulumCount, ref targetCount);
            }
            else if (state == EngineState.Connected)
            {
                // SafeOp 里没有运动门，保持断电 + 目标=实际。
                controlWord = CiA402.CwDisableVoltage;
                targetCount = armPos;
            }
            else
            {
                // Enabled / Swinging / Balancing：跑控制律。
                controlWord = CiA402.CwEnableOperation;
                targetCount = RunControlLaw(
                    state, thetaFromUpright, omega, phi, phiDot,
                    armPos, ref saturated);
                if (_balanceAuthorityLostTripped)
                {
                    // 参考被钳死 + 指令仍饱和 + |ψ| 还在增长 = 摆臂失去对摆杆的控制权。
                    // 这是真实故障（离线细扫：ψ0 ≥ 0.15 rad 全部落进这个状态），如实切安全态，
                    // 绝不靠"参考冻结"或继续顶饱和把它糊过去。
                    _balanceAuthorityLostTripped = false;
                    _balanceAuthorityLostCycles = 0;
                    EnqueueDiagnostic(string.Format(
                        "平衡失控：参考已顶到限幅（φ̇_ref={0:F2} rad/s，φ_ref={1:F3} rad），" +
                        "外环加速度指令仍在 ±{2:F0} rad/s² 饱和，而 |ψ| 从 {3:F3} 增到 {4:F3} rad —— " +
                        "摆臂已无法再给摆杆加速度。按平衡失稳切安全态。",
                        _phiDotRef, _phiRef, _pidActive.AccMax,
                        _balanceAuthorityLostPsiStart, Math.Abs(thetaFromUpright)));
                    EmergencyStopInternal(FaultCode.BalanceLost);
                    state = State;
                    controlWord = CiA402.CwDisableVoltage;
                    targetCount = armPos;
                }
            }

            // 起摆中的泵能量样本：辨识「能量注入速率 G」用。泵幅 0（关泵）时没有样本，不编数。
            if (state == EngineState.Swinging && _stopPhase == 0 && _swingActive.PumpAmplitude > 0)
                _identifier.AddPumpSample(t0, _swing.EnergyJ, _swingActive.PumpAmplitude);

            // 摆杆计数清零：GC1602 有复位命令（置 1 一拍，下一拍清 0 并锁零点），GC1502 只能软件置零。
            // 两型各自的语义都在 StepPendulumZero 里，使能完成的自动归零与手动 ZeroPendulum() 同一条路径。
            // 输出方向被按设备真实能力压成 0（无 RxPDO 映射）时，硬件复位不可达，只能软件置零并如实记日志。
            ushort gcanResetBits = StepPendulumZero(bus.CounterSlice, pendulumRaw, bus.GcanOutputsMapped);

            // ---- 7. 拍内算完即写 ----
            ref StepperRxPdo stepperOut = ref bus.StepperOutput();
            stepperOut.ControlWord = controlWord;
            stepperOut.ModesOfOperation = CiA402.ModeCsp;
            stepperOut.TargetPosition = targetCount;
            // GCAN 输出区：GC2008 的 8 路 DO 是别人的通道，恒写 0 不驱动；GC1602 的复位位按上面算的写。
            bus.WriteGcanOutputs(gcanResetBits);
            _lastTargetCount = targetCount;
            _lastTargetValid = true;

            // ---- 8. 统计与遥测 ----
            long t1 = Stopwatch.GetTimestamp();
            long periodTicks = _lastTickValid ? t0 - _lastTickTimestamp : 0;
            _lastTickTimestamp = t0;
            _lastTickValid = true;
            long computeTicks = t1 - t0;

            if (periodTicks > 0)
            {
                double periodUs = periodTicks * _stopwatchToUs;
                double nominalUs = _dtSec * 1000000.0;
                _jitterStats.Add(t0, Math.Abs(periodUs - nominalUs), _sessionStartTicks);
            }
            _computeStats.Add(t0, computeTicks * _stopwatchToUs, _sessionStartTicks);

            _saturatedCycles = saturated ? _saturatedCycles + 1 : 0;

            PendulumTelemetry t = new PendulumTelemetry();
            t.Sequence = ++_sequence;
            t.TimestampTicks = t0;
            t.EngineState = State;
            t.ThetaRad = theta;
            t.ThetaFromUprightRad = thetaFromUpright;
            t.OmegaRadPerSec = omega;
            t.PhiRad = phi;
            t.PhiDotRadPerSec = phiDot;
            t.PhiRefRad = _phiRef;
            t.PhiTargetRad = _phiTargetPrimed ? _phiTargetPrev : phi;
            // 起始位置（home）恒为坐标 0，偏差就是 φ 本身；两个字段保留是给 UI / CLI 显示兼容。
            t.PhiHomeRad = ArmHomeRad;
            t.PhiDevFromHomeRad = phi;
            t.PendulumCount = pendulumCount;
            t.ArmPositionCount = armPos;
            t.ArmTargetCount = targetCount;
            t.ControlThetaOut = _pidTheta.LastOutput;
            t.ControlPhiOut = _pidPhi.LastOutput;
            t.PtermTheta = _pidTheta.Pterm;
            t.ItermTheta = _pidTheta.Iterm;
            t.DtermTheta = _pidTheta.Dterm;
            t.PtermPhi = _pidPhi.Pterm;
            t.ItermPhi = _pidPhi.Iterm;
            t.DtermPhi = _pidPhi.Dterm;
            t.EnergyJ = _swing.EnergyJ;
            t.EnergyTargetJ = _swing.EnergyTargetJ;
            t.EnergyDeltaJ = _swing.EnergyDeltaJ;
            t.SwingUpPhase = _swing.PhaseSec;
            t.SwitchCountdown = _swing.SwitchCountdown;
            t.ReleaseWaitActive = _capture.IsWaiting;
            t.ReleaseArmed = _capture.IsArmed;
            t.CaptureActive = _capture.IsCapturing;
            t.CaptureReleaseThetaDeg = _capture.ReleaseThetaDeg;
            t.CaptureReleaseOmegaRadPerSec = _capture.ReleaseOmegaRadPerSec;
            t.CaptureMaxDeviationDeg = _capture.MaxDeviationDeg;
            t.CaptureHoldSeconds = _capture.RecordingSeconds;
            t.CaptureSweepDeg = _capture.SweepDeg;
            t.CaptureMaxSweepDeg = _capture.MaxSweepDeg;
            t.CaptureKeyPoints = _capture.KeyPointCount;
            t.PendulumFeedbackAgeSeconds = PendulumFeedbackAgeSeconds;
            t.ControlWord = controlWord;
            t.StatusWord = statusWord;
            t.DriveErrorCode = driveError;
            t.ModesDisplay = modeDisplay;
            // 0x606C 单位 = Pulse/s（实机口径，见 ControlMath 的换算注释），rad/s 换算只在 ControlMath 这一处做；
            // 每转位置单位取标定链裁出的 CPR_ARM（0x2102 实读 × 减速比，或 0x608F × 0x6091），未标定时如实给 0。
            // 只进遥测 / 交叉校验，不进控制律。
            t.ArmVelocityPulsePerSec = stepperIn.ActualVelocity;
            t.ArmVelocityFromDriveRadPerSec =
                ControlMath.ArmRadPerSecFromDrivePulsePerSec(stepperIn.ActualVelocity, _countsPerRevArm);
            t.ArmDigitalInputs = armDigitalInputs;
            t.ArmEStopInputActive = CiA402.IsDigitalEStopAsserted(armDigitalInputs);
            t.ArmFeedbackIsEstimate = ArmFeedbackIsEstimate;
            t.FollowingErrorCount = targetCount - armPos;
            t.ActualWkc = _lastActualWkc;
            t.ExpectedWkc = _lastExpectedWkc;
            t.ArmSlaveInOp = armInOp;
            t.GcanSlaveInOp = gcanInOp;
            t.OwnedSlavesResponding = ownedResponding;
            t.OmegaFromFreqRadPerSec = omegaFromFreq;
            t.FreqCrossCheckValid = freqCrossCheckValid;
            t.PendulumFreqCh1Hz = pendulumFreqHz;
            t.PendulumCountCh2 = pendulumRawCh2;
            t.PendulumFreqCh2Hz = pendulumFreq2Hz;
            t.CycleDeltaTicks = periodTicks;
            t.ComputeTicks = computeTicks;
            t.FaultCode = (FaultCode)Volatile.Read(ref _faultCode);
            t.EStopLatch = Volatile.Read(ref _eStopLatch) != 0;
            t.IsSaturated = saturated;
            t.SaturatedCycles = _saturatedCycles;

            _slot.Write(t);
            _lastSnapshot = t;
            _ring.Write(t);
            Volatile.Write(ref _telemetryBeatTicks, Stopwatch.GetTimestamp());

            // S10 的周期侧证据：seqlock 写完必须落回偶数版本，奇数就是这次写没落地（写停）。
            // 环满不算写停——那只说明读侧落后，按 §3.3 丢样本 + 计数即可。
            if ((_slot.Version & 1) != 0)
            {
                EmergencyStopInternal(FaultCode.TimingInvalid);
            }

            // 1 Hz 诊断节流。周期路径里只有这一处允许拼字符串。
            if (_lastDiagTicks == 0) _lastDiagTicks = t0;
            if (t0 - _lastDiagTicks >= Stopwatch.Frequency)
            {
                _lastDiagTicks = t0;
                EnqueueDiagnostic(string.Format(
                    "beat seq={0} state={1} θ={2:F3} φ={3:F3} φhome={4:F3} cw=0x{5:X4} sw=0x{6:X4} wkc={7}/{8} bus={9} own[arm={10},gcan={11},resp={12}] ωf={13:F3} evDrop={14} 跟随主站={15} 远程={16} 0x60FD=0x{17:X8} 急停输入={18} φ̇驱动={19:F3} dupSkip={20}",
                    t.Sequence, t.EngineState, t.ThetaRad, t.PhiRad, t.PhiHomeRad,
                    t.ControlWord, t.StatusWord, t.ActualWkc, t.ExpectedWkc,
                    bus.IsBusInOp ? "OP" : bus.CurrentState.ToString(),
                    armInOp, gcanInOp, ownedResponding,
                    t.FreqCrossCheckValid ? t.OmegaFromFreqRadPerSec : 0,
                    _events.Dropped,
                    CiA402.IsFollowingMaster(statusWord), CiA402.IsRemote(statusWord),
                    armDigitalInputs, t.ArmEStopInputActive, t.ArmVelocityFromDriveRadPerSec,
                    Interlocked.Read(ref _duplicateCycleSkips)));

                // 0x60FD bit23 急停输入的观察窗：跑起来一段时间仍恒 0，多半是急停端子没配
                //（0x2702 功能码 8 默认未启用，X0/X1/X2 被负限位/正限位/原点占着）。
                // 这是提示不是判据：位恒 0 分不清"没配"和"没按"，只能提示现场去核。
                bool driving = t.EngineState == EngineState.Enabled ||
                               t.EngineState == EngineState.Swinging ||
                               t.EngineState == EngineState.Balancing;
                if (driving)
                {
                    if (_armEStopWatchStartTicks == 0) _armEStopWatchStartTicks = t0;
                    if (t.ArmEStopInputActive) _armEStopBitSeen = true;
                    if (!_armEStopHintRaised && !_armEStopBitSeen &&
                        t0 - _armEStopWatchStartTicks > ArmEStopHintAfterSeconds * Stopwatch.Frequency)
                    {
                        _armEStopHintRaised = true;
                        EnqueueDiagnostic(
                            "0x60FD bit23（急停输入）从起动到现在恒为 0：急停端子多半没配置——把 0x2702 的某路输入设成功能码 8 " +
                            "（默认 X0=负限位 4 / X1=正限位 2 / X2=原点 1，要急停得牺牲一路）。" +
                            "该链路响应 ≥10 ms（输入脉宽 >10 ms + 0x2703 滤波默认 1000µs），只能当 10 ms 级保护，" +
                            "不能当 1 ms 级保护用；真正的硬线保护不经过驱动器。");
                    }
                }
            }
        }

        // ==================== 控制律 ====================

        /// <summary>
        /// 点动目标被软限位钳住的日志（节流 2 s）。软限位在这里只钳位、不中止：
        /// 目标照常下发（下面的统一 Clamp 钳到边界），只把越界事实如实记一条，
        /// 操作者能看到「为什么按住不动了」，而点动 / 起摆 / 平衡流程都不会被限位打断。
        /// </summary>
        private void LogJogLimitClamp(double rawTarget)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            if (_jogLimitLogTicks != 0 &&
                nowTicks - _jogLimitLogTicks < (long)(2.0 * Stopwatch.Frequency))
                return;
            _jogLimitLogTicks = nowTicks;
            double clamped = ControlMath.Clamp(rawTarget, _limitsActive.PhiMinRad, _limitsActive.PhiMaxRad);
            EnqueueDiagnostic(string.Format(
                "[LIMIT] 点动目标 {0:F1}° 超出软限位 [{1:F1}°, {2:F1}°]，已钳到 {3:F1}°（只钳位，不中止点动）。",
                rawTarget * 180.0 / Math.PI,
                _limitsActive.PhiMinRad * 180.0 / Math.PI,
                _limitsActive.PhiMaxRad * 180.0 / Math.PI,
                clamped * 180.0 / Math.PI));
        }

        /// <summary>
        /// 起摆开始前把系统辨识的固有频率回灌到泵频，并**如实写清来源**。
        /// <para>
        /// 规则：辨识样本充分（<see cref="IdentificationResult.Sufficient"/>）且 f_n 落在合理区间 ⇒
        /// 用实测值覆盖 <see cref="SwingUpParams.PumpFrequencyHz"/>；
        /// 否则保留配置值，并明确打一条「使用默认 ω_n（未辨识）」。
        /// </para>
        /// <para>
        /// 为什么必须回灌：参数文件里的 <c>natural_freq_hz</c> 只在「真的辨识过」时才非 0。
        /// 旧版全仓没有任何一处把辨识结果与 <see cref="SwingUpParams.PumpFrequencyHz"/> 比对或同步，
        /// 于是「辨识过但是没人用」和「从来没辨识」在日志里长得一模一样 —— 现场无法判断泵频到底是不是这台机器的。
        /// 只在起摆开始时算一次（一次辨识 + 一条日志），不进周期热路径。
        /// </para>
        /// </summary>
        private void ApplyIdentifiedPumpFrequency()
        {
            IdentificationResult id = _identifier.Identify(_limitsActive, _swingActive);
            bool identified = id.Sufficient &&
                              ControlMath.IsFinite(id.NaturalFreqHz) &&
                              id.NaturalFreqHz > 0.05 && id.NaturalFreqHz < 20.0;
            if (identified)
            {
                SwingUpParams p = _swingActive;
                p.PumpFrequencyHz = id.NaturalFreqHz;
                _swingActive = p;
                EnqueueDiagnostic(string.Format(CultureInfo.InvariantCulture,
                    "[SWING] 泵频 = 系统辨识实测 ω_n={0:F4} Hz（ζ={1:F4}，置信度 {2:F2}，半周期样本 {3} 个）：已覆盖配置值。"
                    + "注：能量注入项本身不依赖这个频率，它是给可选的往复泵用的；这条日志的作用是证明「这台机器的固有频率真被量过」。",
                    id.NaturalFreqHz, id.DampingZeta, id.Confidence, id.HalfPeriodSamples));
            }
            else
            {
                EnqueueDiagnostic(string.Format(CultureInfo.InvariantCulture,
                    "[SWING] 使用默认 ω_n={0:F4} Hz（未辨识：{1}）。要拿到实测值，先让摆杆自由摆动 ≥2 s（至少 3 个整周期）"
                    + "再起摆，辨识器才攒得够半周期样本。",
                    _swingActive.PumpFrequencyHz,
                    string.IsNullOrEmpty(id.InsufficientReason) ? "辨识样本不充分" : id.InsufficientReason));
            }
        }

        /// <summary>
        /// 起摆开始时自述一遍能量模型：J_eq / mgl、折算出的 ω_n 与等效摆长、目标能量、泵与增益。
        /// 现场换摆杆后第一眼就能看出「这组参数还是不是这台机器的」——等效摆长与实测自由摆动频率
        /// 对不上就是没标定；两项必须成对给（比值决定 ω_n，只改一项等于把能量尺度算错）。
        /// </summary>
        private void LogSwingUpModel()
        {
            double jEq = _limitsActive.JEq;
            double mgl = _limitsActive.Mgl;
            double omegaN = jEq > 0 && mgl > 0 ? Math.Sqrt(mgl / jEq) : double.NaN;
            double lengthM = ControlMath.IsFinite(omegaN) && omegaN > 0 ? 9.81 / (omegaN * omegaN) : double.NaN;
            double target = 2.0 * mgl * (1.0 + _swingActive.TargetEnergyGain);
            EnqueueDiagnostic(string.Format(
                CultureInfo.InvariantCulture,
                "[SWING] 起摆开始：J_eq={0:G6} kg·m²、mgl={1:G6} N·m ⇒ ω_n=√(mgl/J_eq)={2:F4} rad/s" +
                "（等效摆长 l=g/ω_n²={3:F4} m）；目标能量 E*=2·mgl·(1+ε)={4:F3} J；泵幅={5:F2} rad/s² @ {6:F4} Hz；" +
                "Ke={7:F3} rad/s²/J；AMax={8:F2} rad/s²。J_eq / mgl / 等效摆长须按实际摆杆标定" +
                "（按 J_eq=m·l²、mgl=m·g·l 成对给）。",
                jEq, mgl, omegaN, lengthM, target,
                _swingActive.PumpAmplitude, _swingActive.PumpFrequencyHz, _swingActive.Ke, _swingActive.AMax));

            // 耦合 r/l：能量法本身不读它，但**注入的绝对量级**正比于 m·l·r。
            // 现场「爬到某个幅值就上不去」到底是权限不够还是摩擦吃掉，只有这个数能算清，
            // 所以起摆开始时必须如实报出「用的是哪个值、来源是什么」——不许拿默认值冒充实测。
            double radiusRatio = _limitsActive.RadiusRatio;
            if (ControlMath.IsFinite(radiusRatio) && radiusRatio > 0)
            {
                double mlr = radiusRatio * mgl / 9.81;          // m·l·r = (r/l)·(mgl/g)
                double perHalfCycle = 2.0 * mlr * _swingActive.AMax;   // θt=90° 时半个周期的最大注入
                EnqueueDiagnostic(string.Format(
                    CultureInfo.InvariantCulture,
                    "[SWING] 耦合 r/l={0:F4}（来源：参数文件 limits.radius_ratio，机构实测值）⇒ m·l·r={1:G4} kg·m²；"
                    + "u_E 顶到 AMax={2:F1} rad/s² 时，摆幅 90° 处每半个周期最多注入 ΔE≈{3:F3} J。"
                    + "若实测爬升率明显低于这个数，差额就是摩擦 / 摆臂阻尼吃掉的（不是权限不够）。",
                    radiusRatio, mlr, _swingActive.AMax, perHalfCycle));
            }
            else
            {
                EnqueueDiagnostic(
                    "[SWING] 耦合 r/l 未标定（参数文件 limits.radius_ratio=0）：能量注入的绝对量级算不出来，"
                    + "只能用 [SWING] 的实测能量曲线看爬升率。标定方法：量出臂轴到摆轴的距离 r [m]，"
                    + "除以等效摆长 l=g/ω_n²（上面那条日志里的 l），把比值写进 furuta_params.json 的 limits.radius_ratio。"
                    + "不要用「拟合值」：臂加速度只能由 2400 count/转的编码器二次差分得到，量化噪声会把斜率压小一个量级。");
            }
        }

        private int RunControlLaw(
            EngineState state,
            double thetaFromUpright,
            double omega,
            double phi,
            double phiDot,
            int armPos,
            ref bool saturated)
        {
            double phiTarget;
            if (state == EngineState.Swinging)
            {
                bool ready = _swing.Step(
                    thetaFromUpright + Math.PI, omega, phi, phiDot,
                    _limitsActive, _swingActive, _dtSec, out phiTarget);
                _phiRef = phiTarget;

                // 起摆诊断（1 s 一条，按 500µs 周期路径「诊断只在 1 Hz 节流里做」的规矩）：
                // 现场排查「起摆超时」只看这一条。
                // **φ̈ 两项分开打，都是本拍真实施加的量，不是配置值**：
                //   φ̈_能量 = 能量项（已含软相位门与近直立淡出）；
                //   φ̈_泵   = 往复泵本拍实际分到的加速度，泵关闭 / 被 |ω| 门关掉时是 0.00。
                // 旧版这里打的是 _swingActive.PumpAmplitude（配置值），泵根本没参与也显示 2.00，
                // 排障时被误读成「泵在工作」—— 现在只认实际量。
                // 只进日志，不参与控制。
                long swingNow = Stopwatch.GetTimestamp();
                if (_swingLogTicks == 0 ||
                    swingNow - _swingLogTicks >= Stopwatch.Frequency)
                {
                    _swingLogTicks = swingNow;
                    EnqueueDiagnostic(string.Format(
                        CultureInfo.InvariantCulture,
                        "[SWING] t={0:F2}s 分支={1} 能量E={2:F3}J 目标={3:F3}J 差={4:F3}J "
                        + "φ̈能量={5:F2} φ̈泵={6:F2} rad/s² ψ={7:F3}rad ω={8:F2}rad/s ω_est={9:F2} φ={10:F3}→{11:F3}rad",
                        _swing.PhaseSec, _swing.BootstrapActive ? "起动" : "能量法",
                        _swing.EnergyJ, _swing.EnergyTargetJ, _swing.EnergyDeltaJ,
                        _swing.EnergyAccelRadPerSec2, _swing.PumpAccelRadPerSec2,
                        thetaFromUpright, omega, _swing.OmegaEstRadPerSec, phi, phiTarget));
                }

                bool manual = _balanceRequest;
                _balanceRequest = false;
                if (ready)
                {
                    EnterBalancing(thetaFromUpright, phi);
                }
                else if (manual)
                {
                    EnqueueDiagnostic("切换判据还没连续满足，暂不切平衡。");
                }
            }
            else if (state == EngineState.Enabled)
            {
                // 待机 + 手动点动：点动按住时目标按 JogSpeedRadPerSec 推进（受软限位与增量护栏管），
                // 松开即停 = 目标冻结在当前值（未点动过时就是起始位置 0）。不追实际角——
                // 被外力挪开仍锚在显式目标上，绝不用"目标=实际"把任意角续成新起点。
                // 软限位只做目标钳位（下面的统一 Clamp），点动本身不会因限位被拒、也不会改写限位参数。
                // 整圈捕获（等待抬升 / 记录中）期间：目标钉在进入捕获时的 φ（StartReleaseWait 已 prime），
                // 不响应点动 —— 记录期间摆臂一动，整圈数据就不可比。
                int jog = Volatile.Read(ref _jogDirection);
                if (_capture.IsWaiting || _capture.IsCapturing)
                {
                    phiTarget = _phiTargetPrimed ? _phiTargetPrev : phi;
                }
                else if (jog != 0)
                {
                    double from = _phiTargetPrimed ? _phiTargetPrev : phi;
                    double rawTarget = from + jog * JogSpeedRadPerSec * _dtSec;
                    if (rawTarget > _limitsActive.PhiMaxRad || rawTarget < _limitsActive.PhiMinRad)
                        LogJogLimitClamp(rawTarget);
                    phiTarget = rawTarget;
                }
                else
                {
                    phiTarget = _phiTargetPrimed ? _phiTargetPrev : ArmHomeRad;
                }
                _glideBase = phiTarget;
                _phiRef = phiTarget;
            }
            else if (state == EngineState.Balancing)
            {
                // 摆臂基准 glide_base 从切换点起步，按限速向起始位置 0 软滑，绝不跳变。
                double rate = Math.Abs(thetaFromUpright) < HomeReturnFastThetaRad
                    ? HomeReturnFastRadPerSec
                    : HomeReturnMaxRadPerSec;
                _glideBase = ControlMath.Slew(ArmHomeRad, _glideBase, rate * _dtSec);
                _glideBase = ControlMath.Clamp(_glideBase, _limitsActive.PhiMinRad, _limitsActive.PhiMaxRad);

                // 外环：摆杆误差 → 摆臂角加速度。
                //
                // 推导：摆杆只被摆臂的角加速度驱动，ψ̈ = (g/l)·ψ + (r/l)·φ̈。
                // 若把 ψ 经 PID 映射成摆臂**位置** φ = K·ψ（旧律），代入得
                // ψ̈·(1 − (r/l)K) = (g/l)·ψ —— 常数项恒正，任何正增益都稳不住。
                // 正确做法是反馈到**加速度**：
                //   aCmd = −Sign·(Ka·ψ + Kad·ψ̇ + 积分) + Sign·(Kφ·(φ−φ_base) + Kφ̇·φ̇)
                // 取 Sign=+1、忽略摆臂两项时 ψ̈ = (g/l)·ψ − Ka·ψ，要稳定必须 Ka > g/l。
                // _pidTheta 的 P/D 项对 pv=ψ 恰好给出 −(Ka·ψ + Kad·ψ̇)，符号正好对上。
                //
                // 摆臂两项取**正号**（cart-pole 型）：摆臂偏了顺着偏差加速，靠摆杆回摆把它带回中位。
                // 写成负号（当回中弹簧）会让闭环常数项变负，任何 Kφ>0 都不稳；
                // 也不能加"把参考角泄漏回基准"的项 —— 那等价于 Kφ 取负。
                // 摆臂两项必须用**实测** φ/φ̇：拿参考量做同样的正反馈会让参考积分器自己发散。
                double iTermBefore = _pidTheta.Iterm;
                double uTheta = _pidTheta.Step(0.0, thetaFromUpright, _dtSec);
                double aArm = _pidActive.KPhi * (phi - _glideBase) + _pidActive.KPhiDot * phiDot;
                double sign = _pidActive.Sign < 0 ? -1.0 : 1.0;
                double aCmd = sign * (uTheta + aArm);
                if (!ControlMath.IsFinite(aCmd)) aCmd = 0;

                double accMax = _pidActive.AccMax > 0 && ControlMath.IsFinite(_pidActive.AccMax)
                    ? _pidActive.AccMax
                    : PidGains.CreateAccelerationLawDefaults().AccMax;
                bool accSat = false;
                if (aCmd > accMax) { aCmd = accMax; accSat = true; }
                else if (aCmd < -accMax) { aCmd = -accMax; accSat = true; }

                // 饱和时不许继续往钳位同方向累加积分，反向允许 —— 退出饱和时积分才能自己卸掉。
                // 这里按**合并后**（叠了摆臂项）的实际钳位判，本环自己的 OutMin/OutMax 看不到这一层。
                if (accSat && _pidActive.Kai != 0)
                {
                    double dAcc = sign * (_pidTheta.Iterm - iTermBefore);
                    if ((aCmd >= accMax && dAcc > 0) || (aCmd <= -accMax && dAcc < 0))
                        _pidTheta.RollbackIntegral();
                }

                // 两次积分生成参考轨迹：先速度（钳 ±ArmRateMax）、后位置（钳软限位）。
                // 撞限位时把朝外的参考速度清零，否则参考会贴着限位继续积压。
                double armRateMax = _pidActive.ArmRateMax > 0 && ControlMath.IsFinite(_pidActive.ArmRateMax)
                    ? _pidActive.ArmRateMax
                    : PidGains.CreateAccelerationLawDefaults().ArmRateMax;
                double phiDotWanted = _phiDotRef + aCmd * _dtSec;
                // 这一拍外环仍在往钳位同方向要加速度，但参考速度已经顶死 = 该加速度实现不了。
                // 摆臂此时只能匀速，给摆杆的加速度输入是 0；单看钳位本身看不出"控制权正在流失"。
                bool rateAuthorityLost = Math.Abs(phiDotWanted) > armRateMax && phiDotWanted * aCmd > 0.0;
                _phiDotRef = ControlMath.Clamp(phiDotWanted, -armRateMax, armRateMax);
                double phiNext = _phiRef + _phiDotRef * _dtSec;
                bool positionAuthorityLost;
                if (phiNext > _limitsActive.PhiMaxRad)
                {
                    positionAuthorityLost = _phiDotRef > 0;
                    phiNext = _limitsActive.PhiMaxRad;
                    if (_phiDotRef > 0) _phiDotRef = 0;
                }
                else if (phiNext < _limitsActive.PhiMinRad)
                {
                    positionAuthorityLost = _phiDotRef < 0;
                    phiNext = _limitsActive.PhiMinRad;
                    if (_phiDotRef < 0) _phiDotRef = 0;
                }
                else
                {
                    positionAuthorityLost = false;
                }
                _phiRef = phiNext;

                // 失去控制权的如实判定：指令饱和 + 参考被钳死 + |ψ| 还在长 = 摆臂已经没法把摆杆推回来。
                // 这是**真实故障**，不在这里硬撑：标志交给控制律分派处切 Fault（那里才能把 0x6040 写成 0）。
                // 不做"参考冻结"之类的伪抗饱和 —— 参考一冻结，内环会把摆臂往回拉，反而给出与需求反向的
                // 加速度，离线对比里失控更快（峰值 |ψ| 从 1e35 量级涨到 1e38 量级）。
                if (accSat && (rateAuthorityLost || positionAuthorityLost))
                {
                    double psiAbs = Math.Abs(thetaFromUpright);
                    if (_balanceAuthorityLostCycles == 0)
                        _balanceAuthorityLostPsiStart = psiAbs;
                    _balanceAuthorityLostCycles++;
                    if (_balanceAuthorityLostCycles >= BalanceAuthorityLostTripCycles &&
                        psiAbs > _balanceAuthorityLostPsiStart + BalanceAuthorityLostGrowthRad)
                        _balanceAuthorityLostTripped = true;
                }
                else
                {
                    _balanceAuthorityLostCycles = 0;
                }

                // 内环只补参考轨迹与实测摆臂角之间的跟踪残差。
                double uPhi = _pidPhi.Step(_phiRef, phi, _dtSec);

                // 合并后再钳一次：内环修正可能把指令重新推出软限位，必须在下面的限速之前收回来。
                phiTarget = ControlMath.Clamp(_phiRef + uPhi, _limitsActive.PhiMinRad, _limitsActive.PhiMaxRad);
                saturated = accSat || _pidPhi.LastSaturated;

                // 外环积分延迟：进入平衡满 BalanceIntegralDelaySeconds 后才启用，
                // 避免切换瞬间把上一段的积分残量与饱和一起带进来。
                _balanceEnterSec += _dtSec;
                if (!_pidTheta.IntegralEnabled && _balanceEnterSec >= BalanceIntegralDelaySeconds)
                    _pidTheta.IntegralEnabled = true;
            }

            else
            {
                // 兜底：Stopped / Fault / Disconnected 已经在分派那层拦住，走到这里就保持不动。
                phiTarget = phi;
                _phiRef = phi;
            }

            // 摆臂软限位 + slew 阶跃护栏，堵死"目标阶跃过大 → 驱动报 0x7500"。
            // 驱动侧的 0x8403「PWM 周期内脉冲增量过大」也是同一件事，被这条护栏天然防住
            //（手册给的处理措施就是"降低加速度"，这里等价于 ω_arm_max·dt 的每拍增量上限）。
            phiTarget = ControlMath.Clamp(phiTarget, _limitsActive.PhiMinRad, _limitsActive.PhiMaxRad);
            if (!_phiTargetPrimed)
            {
                _phiTargetPrimed = true;
                _phiTargetPrev = phiTarget;
            }
            double maxStep = _limitsActive.OmegaArmMaxRadPerSec * _dtSec;
            phiTarget = ControlMath.Slew(phiTarget, _phiTargetPrev, maxStep);
            _phiTargetPrev = phiTarget;

            if (_countsPerRevArm <= 0) return armPos;

            double counts = _phiZeroCount + phiTarget * _countsPerRevArm / ControlMath.TwoPi;
            long target = (long)Math.Round(counts, MidpointRounding.AwayFromZero);
            if (target > int.MaxValue) target = int.MaxValue;
            if (target < int.MinValue) target = int.MinValue;

            // 每拍目标增量护栏：相对上一拍最多走 ω_arm_max·dt 对应的脉冲数。
            long maxCountStep = (long)Math.Ceiling(
                _limitsActive.OmegaArmMaxRadPerSec * _dtSec * _countsPerRevArm / ControlMath.TwoPi);
            if (maxCountStep < 1) maxCountStep = 1;
            long baseline = _lastTargetValid ? _lastTargetCount : armPos;
            long delta = target - baseline;
            if (delta > maxCountStep) target = baseline + maxCountStep;
            else if (delta < -maxCountStep) target = baseline - maxCountStep;
            return (int)target;
        }

        /// <summary>
        /// 受控停 QuickStop 路径状态机（仅周期线程调用），返回本拍控制字。
        /// 0x0002 Quick Stop 按 0x6085 急停减速度斜坡减速 → 确认 QuickStopActive（0x6F == 0x07）→ 0x0000 去使能。
        /// 等待有界（StopConfirmBudgetSeconds，2 s）：超时 / 故障 / 未就绪直接收尾，绝不卡死在中间态。
        /// 全程目标钉在实际位置上。离开 QuickStopActive 只允许 0x0000（Disable Voltage）或 0x000F
        /// （Enable Operation）——0x0006 Shutdown 不是该态的合法迁移，绝不拿它收尾。
        /// 收尾那拍照发 0x0000，下一拍起仍由 Stopped 常态分支发 0x0000。
        /// </summary>
        private ushort StepControlledStop(ushort statusWord)
        {
            if (_stopPhase == 1)
            {
                if (CiA402.IsQuickStopActive(statusWord))
                {
                    _stopPhase = 2;
                }
                else if (CiA402.IsFault(statusWord) || (statusWord & CiA402.SwMaskFault) == 0x00)
                {
                    // 故障 / Not Ready To Switch On：斜坡无从谈起，直接收尾。
                    _stopPhase = 2;
                }
                else if (--_stopPhaseCyclesLeft <= 0)
                {
                    _stopPhase = 2;
                    EnqueueDiagnostic(string.Format(
                        "受控停等待 QuickStopActive 超时（{0:F0} s），收尾 0x0000 去使能。状态字=0x{1:X4}。",
                        StopConfirmBudgetSeconds, statusWord));
                }
                else
                {
                    return CiA402.CwQuickStop;
                }
            }

            // 收尾：0x0000 去使能（QuickStopActive 的合法出口），回 Stopped；本拍照发 0x0000，下一拍起常态 0x0000。
            _stopPhase = 0;
            _stopPhaseCyclesLeft = 0;
            FinishStop();
            EnqueueDiagnostic("受控停完成：QuickStopActive 路径走完，0x0000 去使能，回 Stopped。");
            return CiA402.CwDisableVoltage;
        }

        /// <summary>受控停 / 直接收尾共用的落位：清锁存、清控制器状态、回 Stopped。</summary>
        private void FinishStop()
        {
            // 停止 / 收尾时若有正在记录的整圈捕获，先落一条记录再清状态（不漏账）。
            FinishCaptureAttempt(Stopwatch.GetTimestamp());
            _enablePhase = PhaseIdle;
            _pendingMotion = 0;
            Volatile.Write(ref _jogDirection, 0);
            // 收尾后驱动可能还挂 1~2 拍 QuickStopActive（我们自己送进去的），给 S11 一段抑制余量。
            // 只随时间衰减（周期线程每拍 -1），任何路径都不许提前清零——清零会让残余快停态被误读成硬急停。
            _stopGraceCycles = StopFinishGraceCycles;
            _swing.Reset();
            _pidTheta.Reset();
            _pidPhi.Reset();
            // 平衡失控判据的累计随停机清零：下次进平衡重新数，不继承上一段。
            _balanceAuthorityLostCycles = 0;
            _balanceAuthorityLostTripped = false;
            Volatile.Write(ref _eStopLatch, 0);
            Volatile.Write(ref _faultCode, (int)FaultCode.None);
            SetState(EngineState.Stopped);
        }

        /// <summary>
        /// 整圈捕获收尾：取记录 → 进辨识历史 → 入队 CaptureCompleted（字符串在 PumpEvents 慢路径拼）。
        /// 失效记录同时写一条带原因的诊断（有效不写，避免刷屏）。没有可落盘的记录时幂等返回 false。
        /// 仅周期线程调用。
        /// </summary>
        private bool FinishCaptureAttempt(long nowTicks)
        {
            CaptureRecord record;
            if (!_capture.EndAttempt(nowTicks, false, out record))
                return false;
            _identifier.AddCapture(record);
            EngineEvent captureEvent = new EngineEvent();
            captureEvent.Kind = EngineEventKind.CaptureCompleted;
            captureEvent.Capture = record;
            _events.Enqueue(captureEvent);
            if (!record.Valid && !string.IsNullOrEmpty(record.InvalidReason))
                EnqueueDiagnostic("整圈捕获无效：" + record.InvalidReason);
            return true;
        }

        private void EnterBalancing(double thetaFromUpright, double phi)
        {
            EnterBalancing(thetaFromUpright, phi,
                "切换判据连续满足，已进平衡。摆臂基准从切换点起步向起始位置 0 软滑（回中让路给平衡）。");
        }

        private void EnterBalancing(double thetaFromUpright, double phi, string reason)
        {
            // bumpless：PID 状态预置，摆臂基准从当前 φ 起步（只是斜坡起点，不是 home——
            // 起始位置恒为坐标 0，接下来按限速向 0 软滑），绝不跳变。
            _pidTheta.Reset();
            _pidTheta.Seed(thetaFromUpright, _omegaFilt);
            _pidPhi.Reset();
            _pidPhi.Seed(phi, _phiDotFilt);
            _glideBase = phi;
            _phiRef = phi;
            // 参考轨迹预置成 (当前 φ, 当前 φ̇)：进入那一拍不会凭空产生加速度。
            _phiDotRef = ControlMath.IsFinite(_phiDotFilt) ? _phiDotFilt : 0;
            _balanceEnterSec = 0;
            // 外环积分先关，延迟到 BalanceIntegralDelaySeconds 后由控制律自己打开。
            _pidTheta.IntegralEnabled = false;
            // 失去控制权判据从零开始数，别把上一段平衡（或起摆）的累计带进来。
            _balanceAuthorityLostCycles = 0;
            _balanceAuthorityLostTripped = false;
            _phiTargetPrimed = false;
            _swing.Reset();
            _interlock.ResetCounters();
            SetState(EngineState.Balancing);
            EnqueueDiagnostic(reason);
        }

        // ==================== 使能序列 ====================

        private ushort RunEnableSequence(ushort statusWord, ushort driveError, sbyte modeDisplay, int armPos,
            int armVelocityPulsePerSec, double theta, int pendulumCount, ref int targetCount)
        {
            targetCount = armPos;

            if (_enableTimeoutTicks > 0 && Stopwatch.GetTimestamp() - _enableTimeoutTicks >
                (long)(EnableTimeoutSeconds * Stopwatch.Frequency))
            {
                // 超时也要有话说：把门里实测的位置 / 漂移 / 速度 / 拍数全打出来，现场不用猜卡在哪。
                bool timedOutInGate = _enablePhase == PhaseNoMotionGate;
                int timeoutDrift = armPos - _enableGateAnchor;
                if (timeoutDrift < 0) timeoutDrift = -timeoutDrift;
                double timeoutSpeed = EnableGateSpeedCountsPerSec(armPos, armVelocityPulsePerSec);
                _enablePhase = PhaseIdle;
                _enableGateArmed = false;
                _pendingMotion = 0;
                SetState(EngineState.Connected);
                EnqueueDiagnostic(string.Format(
                    "使能子流程超时，驱动一直没进 Operation Enabled，保持去使能。状态字=0x{0:X4}，错误码=0x{1:X4}；" +
                    "实测 位置={2} 漂移={3}（阈值 {4}） 速度={5:F0} counts/s（0x606C={6} Pulse/s） ticks={7}/{8}，超时阶段={9}。",
                    statusWord, driveError, armPos, timeoutDrift, EnableGateDriftCounts,
                    timeoutSpeed, armVelocityPulsePerSec, _enableGateTicks, EnableGateCycles,
                    timedOutInGate ? "无运动门" : "CiA402"));
                return CiA402.CwDisableVoltage;
            }

            if (_enablePhase == PhaseNoMotionGate)
            {
                long gateNowTicks = Stopwatch.GetTimestamp();
                if (!_enableGateArmed)
                {
                    _enableGateArmed = true;
                    _enableGateTicks = 0;
                    _enableGateAnchor = armPos;
                    _enableGatePrevPos = armPos;
                    _enableGatePrevPosValid = false;
                    _enableGateLastLogTicks = gateNowTicks;
                }
                _enableGateTicks++;
                int drift = armPos - _enableGateAnchor;
                if (drift < 0) drift = -drift;
                // 位置差分速度是同一拍的独立证据（0x606C 按 Pulse/s 换算，应与 0x6064 的计数差分同量级；两路对照看）。
                double diffSpeed = _enableGatePrevPosValid ? (armPos - _enableGatePrevPos) / _dtSec : 0;
                double speed = EnableGateSpeedCountsPerSec(armPos, armVelocityPulsePerSec);
                _enableGatePrevPos = armPos;
                _enableGatePrevPosValid = true;

                // 100 ms 限频：现场能直接看出卡在哪（位置 / 漂移 / 速度 / 拍数）。
                if (gateNowTicks - _enableGateLastLogTicks >=
                    (long)(EnableGateLogIntervalSeconds * Stopwatch.Frequency))
                {
                    _enableGateLastLogTicks = gateNowTicks;
                    EnqueueDiagnostic(string.Format(
                        "无运动门: 位置={0} 漂移={1}（阈值 {2}） 速度={3:F0} counts/s（0x606C={4} Pulse/s） 位置差分速度={5:F0} counts/s ticks={6}/{7}",
                        armPos, drift, EnableGateDriftCounts, speed, armVelocityPulsePerSec, diffSpeed,
                        _enableGateTicks, EnableGateCycles));
                }

                if (drift > EnableGateDriftCounts)
                {
                    // 位置一漂就保持去使能，不硬上。
                    _enablePhase = PhaseIdle;
                    _enableGateArmed = false;
                    _pendingMotion = 0;
                    SetState(EngineState.Connected);
                    EnqueueDiagnostic(string.Format(
                        "无运动门失败：去使能期间摆臂漂了 {0} counts（允许 {1}），速度 {2:F0} counts/s（0x606C={3} Pulse/s），位置差分速度 {4:F0} counts/s，位置 {5}，ticks {6}/{7}，保持去使能。",
                        drift, EnableGateDriftCounts, speed, armVelocityPulsePerSec, diffSpeed, armPos,
                        _enableGateTicks, EnableGateCycles));
                    return CiA402.CwDisableVoltage;
                }
                if (_enableGateTicks >= EnableGateCycles)
                {
                    _enablePhase = PhaseDriveEnable;
                    _enableGateArmed = false;
                    EnqueueDiagnostic(string.Format(
                        "无运动门通过：位置={0} 漂移={1} 速度={2:F0} counts/s（0x606C={3} Pulse/s） 位置差分速度={4:F0} counts/s ticks={5}/{6}，开始 CiA402 使能序列 0x06→0x07→0x0F。",
                        armPos, drift, speed, armVelocityPulsePerSec, diffSpeed, _enableGateTicks, EnableGateCycles));
                }
                return CiA402.CwDisableVoltage;
            }

            // PhaseDriveEnable：按状态字一步步走，绝不一次写 0x0F。
            if (CiA402.IsFault(statusWord))
            {
                if (_faultResetTicks == 0)
                {
                    EnqueueDiagnostic(string.Format(
                        "驱动在故障态，按上升沿重复发故障复位。状态字=0x{0:X4}，错误码=0x{1:X4}。",
                        statusWord, driveError));
                }
                int period = FaultResetHighCycles + FaultResetLowCycles;
                int cycle = _faultResetTicks % period;
                _faultResetTicks++;
                if (cycle < FaultResetHighCycles)
                    return CiA402.CwFaultReset;
                return CiA402.CwDisableVoltage;
            }
            if (_faultResetTicks != 0)
            {
                _faultResetTicks = 0;
                _enableTimeoutTicks = Stopwatch.GetTimestamp();
                EnqueueDiagnostic(string.Format(
                    "故障位已清，重新计使能时限。状态字=0x{0:X4}。", statusWord));
            }

            if (CiA402.IsSwitchOnDisabled(statusWord)) return CiA402.CwShutdown;
            if (CiA402.IsReadyToSwitchOn(statusWord)) return CiA402.CwSwitchOn;
            if (CiA402.IsSwitchedOn(statusWord)) return CiA402.CwEnableOperation;
            if (CiA402.IsOperationEnabled(statusWord))
            {
                // 0x6061 回读必须 == 8（CSP）才允许进运动（04 §5E-6）：模式掉了就停 PLC、去使能、报差异，
                // 绝不降级 PP/PV 凑合跑。0x6060 每周期都写 8，回读对不上说明驱动器根本没进 CSP。
                if (modeDisplay != CiA402.ModeCsp)
                {
                    _enablePhase = PhaseIdle;
                    _enableGateArmed = false;
                    _pendingMotion = 0;
                    SetState(EngineState.Connected);
                    EnqueueDiagnostic(string.Format(
                        "0x6061 回读 = {0}，不是 CSP（{1}），拒绝完成使能并已去使能。请查驱动器运行模式与 ESI InitCmd（PS 迁移写 0x6060=08）。",
                        modeDisplay, CiA402.ModeCsp));
                    return CiA402.CwDisableVoltage;
                }
                _enablePhase = PhaseIdle;
                _interlock.ResetCounters();
                _swing.Reset();
                _capture.ResetSession();
                _pidTheta.Reset();
                _pidPhi.Reset();
                // 使能成功：只在**本会话第一次**使能时建立零点（两路基准同时归零，起始位置 ≡ 坐标 0）：
                // 摆杆走 ZeroPendulum() 同一条路径（GC1602 硬件复位位两拍 / GC1502 软件锁零点），
                // 摆臂把 0x6064 基准建在当前位置上。
                // 同一会话里再次使能（急停 / 停止后重新上电）**不再重建**：急停后摆杆停在任意角度，
                // 若每次都把当前位置定义成垂位，θ 参考、起摆能量式、切换判据全部错位。
                // GC1602 的硬件复位脉冲也一并跳过——否则 raw 被硬件清零而基准没跟着改，两者错配。
                if (!_zeroEstablished)
                {
                    // 用户用「设置 0 点」明确指定过零点就沿用它（跨重启有效）；没设过才把当前位置锁成 φ=0。
                    _phiZeroCount = Volatile.Read(ref _armZeroOverrideSet) != 0
                        ? Volatile.Read(ref _armZeroOverride)
                        : armPos;
                    _zeroPulsePhase = 2;
                    _phiPrev = 0;
                    _phiDotFilt = 0;
                    _phiTargetPrimed = false;
                    _glideBase = ArmHomeRad;
                    _phiRef = ArmHomeRad;
                    bool zeroFromUser = Volatile.Read(ref _armZeroOverrideSet) != 0;
                    EnqueueDiagnostic(zeroFromUser
                        ? string.Format(
                            "使能完成，本会话首次使能建立零点：θ=0（摆杆计数基准）+ φ=0（用户设定的 0x6064 零点 raw={0}）。" +
                            "当前 0x6064={1}，φ 按零点换算。", Volatile.Read(ref _armZeroOverride), armPos)
                        : "使能完成，本会话首次使能已自动归零：θ=0（摆杆计数基准）+ φ=0（0x6064 基准），起始位置 = 坐标 0。" +
                          "摆杆零点应落在自然下垂位、摆臂应落在期望起始位——这两点软件无法验证，" +
                          "使能时摆杆没有自然下垂就请以摆杆自然下垂姿态重新使能，或用 zero 重标定。");
                }
                else
                {
                    // 零点沿用本会话已建立的基准：只重置指令锚点，不动换算基准。
                    double phiDeg = _countsPerRevArm > 0
                        ? (armPos - _phiZeroCount) * ControlMath.TwoPi / _countsPerRevArm * 180.0 / Math.PI
                        : double.NaN;
                    _phiTargetPrimed = false;
                    _lastTargetValid = false;
                    _glideBase = ArmHomeRad;
                    _phiRef = ArmHomeRad;
                    EnqueueDiagnostic(string.Format(
                        "使能完成：沿用本会话已建立的零点（θ/φ 基准未重建），当前 φ={0}、θ={1:F3} rad。" +
                        "摆杆若不在自然下垂位，请先「停止」再用 zero 重标定。",
                        ControlMath.IsFinite(phiDeg)
                            ? phiDeg.ToString("F2", CultureInfo.InvariantCulture) + "°"
                            : "n/a",
                        theta));
                }
                if (_pendingMotion == PendingMotionSwingUp)
                {
                    _pendingMotion = 0;
                    SetState(EngineState.Swinging);
                    ApplyIdentifiedPumpFrequency();
                    _swing.Begin(_swingActive);
                    _swingLogTicks = 0;
                    LogSwingUpModel();
                    EnqueueDiagnostic("使能完成，直接进起摆（全自动能量泵，从垂位甩到保持位，不需要人工扶摆）。");
                }
                else if (_pendingMotion == PendingMotionReleaseWait)
                {
                    _pendingMotion = 0;
                    SetState(EngineState.Enabled);
                    EnqueueDiagnostic("使能完成，直接进入整圈捕获等待（摆臂保持起始位置 0）。");
                    StartReleaseWait(Stopwatch.GetTimestamp(), theta, pendulumCount, ArmHomeRad);
                }
                else
                {
                    SetState(EngineState.Enabled);
                    EnqueueDiagnostic("使能完成，摆臂目标恒为起始位置 0，等待起摆指令。");
                }
                return CiA402.CwEnableOperation;
            }

            // Not Ready To Switch On：等驱动自己初始化完，不硬发命令字。
            return CiA402.CwDisableVoltage;
        }

        /// <summary>
        /// 无运动门诊断用的摆臂速度 [count/s]。0x606C 本身就是 Pulse/s = 驱动位置单位/秒，与 0x6064 的计数
        /// **同一口径**（CPR 只负责把计数换成角度，不改变计数单位），所以标定链给出每转位置单位后直接就是 counts/s：
        /// 经 <see cref="ControlMath.ArmRadPerSecFromDrivePulsePerSec"/> 折成 rad/s 再乘回来只是为了把换算链写在明处。
        /// 未标定时退回位置差分 / 固定周期 dt。只进日志，不参与放行判据。
        /// </summary>
        private double EnableGateSpeedCountsPerSec(int armPos, int armVelocityPulsePerSec)
        {
            if (_countsPerRevArm > 0)
            {
                double radPerSec = ControlMath.ArmRadPerSecFromDrivePulsePerSec(armVelocityPulsePerSec, _countsPerRevArm);
                return radPerSec * _countsPerRevArm / ControlMath.TwoPi;
            }
            if (_enableGatePrevPosValid) return (armPos - _enableGatePrevPos) / _dtSec;
            return 0;
        }

        // ==================== 命令应用 ====================

        private void ApplyCommand(
            int command, double theta, double thetaFromUpright, double omega,
            double phi, int armPos, int pendulumCount)
        {
            EngineState state = State;
            switch (command)
            {
                case CmdEnable:
                    if (IsEStopLatched)
                    {
                        EnqueueDiagnostic("急停锁存未清，使能被拒绝。");
                        return;
                    }
                    if (state != EngineState.Connected && state != EngineState.Stopped) return;
                    _pendingMotion = 0;
                    StartEnable();
                    return;

                case CmdSwingUp:
                    if (IsEStopLatched)
                    {
                        EnqueueDiagnostic("急停锁存未清，起摆被拒绝。");
                        return;
                    }
                    if (state == EngineState.Enabled)
                    {
                        ApplyIdentifiedPumpFrequency();
                        _swing.Begin(_swingActive);
                        _interlock.ResetCounters();
                        _phiTargetPrimed = false;
                        SetState(EngineState.Swinging);
                        _swingLogTicks = 0;
                        LogSwingUpModel();
                        EnqueueDiagnostic("开始起摆（能量泵全自动，从垂位甩到保持位，不需要人工扶摆 / 助力）。");
                        return;
                    }
                    if (state == EngineState.Stopped)
                    {
                        // Stopped 里 0x6040 已经清零，必须先重新使能，再自动接起摆。
                        _pendingMotion = PendingMotionSwingUp;
                        StartEnable();
                        return;
                    }
                    EnqueueDiagnostic("当前状态不能起摆。");
                    return;

                case CmdBalance:
                    if (state == EngineState.Swinging)
                    {
                        // 人工抢接只置请求位，判据统一在控制律里一拍判一次。
                        // 在这里再调一次 _swing.Step 会让起摆积分器一拍推进两遍。
                        _balanceRequest = true;
                        return;
                    }
                    if (state == EngineState.Balancing)
                    {
                        _pidTheta.Reset();
                        _pidTheta.Seed(thetaFromUpright, _omegaFilt);
                        _pidPhi.Reset();
                        _pidPhi.Seed(phi, _phiDotFilt);
                        EnqueueDiagnostic("平衡控制器状态已重置为平衡组。");
                        return;
                    }
                    EnqueueDiagnostic("当前状态不能进平衡，必须重新 SwingUp()。");
                    return;

                case CmdReleaseCapture:
                    if (IsEStopLatched)
                    {
                        EnqueueDiagnostic("急停锁存未清，整圈捕获被拒绝。");
                        return;
                    }
                    if (state == EngineState.Enabled)
                    {
                        StartReleaseWait(Stopwatch.GetTimestamp(), theta, pendulumCount, phi);
                        return;
                    }
                    if (state == EngineState.Stopped)
                    {
                        // Stopped 里 0x6040 已清零：先重新使能，使能完成后自动进等待释放。
                        _pendingMotion = PendingMotionReleaseWait;
                        StartEnable();
                        return;
                    }
                    EnqueueDiagnostic("当前状态不能进入整圈捕获，先使能到 Ready。");
                    return;

                case CmdCancelRelease:
                    if (_capture.IsCapturing)
                    {
                        CaptureRecord canceled;
                        if (_capture.EndAttempt(Stopwatch.GetTimestamp(), true, out canceled))
                        {
                            _identifier.AddCapture(canceled);
                            EngineEvent canceledEvent = new EngineEvent();
                            canceledEvent.Kind = EngineEventKind.CaptureCompleted;
                            canceledEvent.Capture = canceled;
                            _events.Enqueue(canceledEvent);
                            EnqueueDiagnostic("整圈捕获已取消，本次记录已按「用户取消」落盘。");
                        }
                    }
                    else
                    {
                        _capture.ResetSession();
                        if (state == EngineState.Enabled)
                            EnqueueDiagnostic("整圈捕获等待已取消，摆臂保持当前位置。");
                    }
                    return;

                case CmdStop:
                    HandleStopCommand(phi);
                    return;

                case CmdZeroPendulum:
                    // 手动置零同时建立摆杆 + 摆臂两个零点：先记下本拍 0x6064，
                    // 等摆杆锁零点那一拍一起落定（见 StepPendulumZero）。
                    _zeroArmCount = armPos;
                    _zeroArmCountPending = true;
                    _zeroPulsePhase = 2;
                    return;

                case CmdZeroArm:
                    // 重标定：把当前 0x6064 锁成 φ_zero_count，φ 从 0 起算。不设 home（起始位置恒为坐标 0）。
                    _phiZeroCount = armPos;
                    // 同步记成「用户设定的零点」：界面保存参数时能把它写进文件，下次启动勿被首次使能覆盖。
                    Volatile.Write(ref _armZeroOverride, armPos);
                    Volatile.Write(ref _armZeroOverrideSet, 1);
                    _phiPrev = 0;
                    _phiDotFilt = 0;
                    _phiTargetPrimed = false;
                    _lastTargetValid = false;
                    _glideBase = ArmHomeRad;
                    _phiRef = ArmHomeRad;
                    EnqueueDiagnostic("摆臂零点已重标定：当前位置 = 坐标 0 = 起始位置（home 恒为 0，不锁存任意角）。");
                    return;

                case CmdDisable:
                    _enablePhase = PhaseIdle;
                    _pendingMotion = 0;
                    _stopPhase = 0;
                    _stopPhaseCyclesLeft = 0;
                    Volatile.Write(ref _jogDirection, 0);
                    FinishCaptureAttempt(Stopwatch.GetTimestamp());
                    _capture.ResetSession();
                    _swing.Reset();
                    SetState(EngineState.Connected);
                    return;

                case CmdSetGains:
                case CmdSetSwingUpParams:
                    // 参数走 generation 双缓冲，每拍首都会顶换，命令字只是契约里的唤醒位。
                    return;
            }
        }

        private void StartEnable()
        {
            _enablePhase = PhaseNoMotionGate;
            _enableGateArmed = false;
            _enableGatePrevPos = 0;
            _enableGatePrevPosValid = false;
            _enableGateLastLogTicks = 0;
            _faultResetTicks = 0;
            Volatile.Write(ref _jogDirection, 0);
            _stopPhase = 0;
            _stopPhaseCyclesLeft = 0;
            _enableTimeoutTicks = Stopwatch.GetTimestamp();
            // 起始位置恒为 0，不再锁存当前角当 home。零点在使能完成那拍才建（见 RunEnableSequence）。
            _glideBase = ArmHomeRad;
            _phiRef = ArmHomeRad;
            _phiTargetPrimed = false;
            _lastTargetValid = false;
            _interlock.ResetCounters();
            _swing.Reset();
            EnqueueDiagnostic("使能序列启动：先过无运动门。");
        }

        /// <summary>
        /// <summary>
        /// 进入整圈捕获的等待抬升段：摆臂目标钉在当前 0x6064（phi 是当拍摆臂角），保持使能、不主动驱动。
        /// 等待期间由 <see cref="CaptureSession"/> 逐拍判顶部上膛 / 释放；释放后**不进平衡**，
        /// 摆臂继续不动，摆杆自由摆完一整圈（有效/失效都落记录）。
        /// </summary>
        private void StartReleaseWait(long nowTicks, double theta, int pendulumCount, double phi)
        {
            _pendingMotion = 0;
            Volatile.Write(ref _jogDirection, 0);
            _pidTheta.Reset();
            _pidPhi.Reset();
            // 目标钉在当前值：primed=true + 目标=当前 φ，下一拍 RunControlLaw 不再回 0；
            // _lastTargetValid=false 让每拍增量护栏以实际位置为基线，避免把「已经在当前位置」误判成阶跃。
            _phiTargetPrimed = true;
            _phiTargetPrev = phi;
            _glideBase = phi;
            _phiRef = phi;
            _lastTargetValid = false;
            _interlock.ResetCounters();
            _capture.Begin(nowTicks, theta, pendulumCount);
            if (phi < _limitsActive.PhiMinRad || phi > _limitsActive.PhiMaxRad)
            {
                EnqueueDiagnostic(string.Format(
                    "[LIMIT] 整圈捕获：摆臂当前 φ={0:F1}° 在软限位 [{1:F1}°, {2:F1}°] 外，" +
                    "捕获期间目标会被钳到限位边界（这是钳位，不是中止）。确认机械安全后再抬摆杆。",
                    phi * 180.0 / Math.PI,
                    _limitsActive.PhiMinRad * 180.0 / Math.PI,
                    _limitsActive.PhiMaxRad * 180.0 / Math.PI));
            }
            EnqueueDiagnostic(string.Format(
                "整圈捕获：进入等待抬升，摆臂目标钉在当前 φ={0:F3} rad（不主动驱动）。" +
                "请把摆杆抬到顶部 180°（±8° 会提示上膛）后释放；摆杆要朝抬升方向转满一整圈才算有效。",
                phi));
        }

        private void HandleStopCommand(double phi)
        {
            EngineState state = State;

            // 清锁存前先只读复检 S11：硬接线急停没松开就保持 Fault 并拒绝。
            // 两条证据都要看（0x6041 状态字 + 0x60FD bit23 急停输入）：只看状态字会漏掉
            // "驱动已去使能、急停端子仍闭合"那一类，清锁存就等于把仍在动作的急停放过去了。
            BusSession bus = _bus;
            if (bus != null && bus.IsOpen)
            {
                ref readonly StepperTxPdo input = ref bus.StepperInput();
                // 自己的受控停会把驱动送进 QuickStopActive（与急停/STO 的表现同形），
                // 所以受控停窗口（含收尾余量）里状态字那条证据不判，只留 0x60FD bit23 数字输入那条。
                bool statusEvidence = _stopPhase == 0 && _stopGraceCycles == 0 &&
                                      CiA402.IsSafetyStopAsserted(input.StatusWord);
                bool inputEvidence = CiA402.IsDigitalEStopAsserted(input.DigitalInputs);
                if (statusEvidence || inputEvidence)
                {
                    Volatile.Write(ref _eStopLatch, 1);
                    if (state != EngineState.Fault)
                    {
                        EmergencyStopInternal(FaultCode.EStopInput);
                    }
                    EnqueueDiagnostic(string.Format(
                        "硬接线急停 / STO 还闭合着（证据：0x6041 状态字={0}，0x60FD bit23 急停输入={1}），Stop() 被拒绝，保持 Fault。",
                        statusEvidence ? "命中" : "未命中",
                        inputEvidence ? "已动作" : "未动作"));
                    return;
                }
            }

            if (state == EngineState.Enabled || state == EngineState.Swinging || state == EngineState.Balancing)
            {
                // 受控停 QuickStop 路径：0x0002 斜坡 → 确认 QuickStopActive → 0x0000 收尾。
                // 已经在受控停就别把预算拉回去，不然连敲 Stop 能把停机无限续期。
                Volatile.Write(ref _jogDirection, 0);
                if (_capture.IsWaiting)
                    _capture.ResetSession();   // 等待态没有记录，停止时直接作废；捕获中留给 FinishStop 落记录
                if (_stopPhase == 0)
                {
                    _stopPhase = 1;
                    _stopPhaseCyclesLeft = (long)(StopConfirmBudgetSeconds / _dtSec);
                    if (_stopPhaseCyclesLeft < 2) _stopPhaseCyclesLeft = 2;
                    EnqueueDiagnostic("受控停：0x0002 Quick Stop 按 0x6085 急停减速度斜坡减速 → 确认 QuickStopActive → 0x0000 去使能。");
                }
                return;
            }

            // Fault / Stopped / Connected：直接收尾，清锁存。
            _stopPhase = 0;
            _stopPhaseCyclesLeft = 0;
            FinishStop();
            EnqueueDiagnostic("已停，急停锁存已清，可以重新「使能」。");
        }

        // ==================== 故障 ====================

        private void EmergencyStopInternal(FaultCode code)
        {
            // 立即断使能。这里不拼字符串，故障详情在 PumpEvents 里格式化。
            FaultCode reported = code == FaultCode.None ? FaultCode.UserStop : code;
            WriteDisableVoltage();

            Volatile.Write(ref _eStopRequested, 0);
            _enablePhase = PhaseIdle;
            _pendingMotion = 0;
            _stopPhase = 0;
            _stopPhaseCyclesLeft = 0;
            Volatile.Write(ref _jogDirection, 0);
            // 整圈捕获：记录中的尝试先落记录（失效原因如实写），等待态直接作废。
            FinishCaptureAttempt(Stopwatch.GetTimestamp());
            _capture.ResetSession();
            // 只有急停类故障才锁存，普通联锁故障由 Stop() 正常复位。
            if (reported == FaultCode.EStopInput || reported == FaultCode.UserStop)
            {
                Volatile.Write(ref _eStopLatch, 1);
            }

            EngineState from = State;
            if (from == EngineState.Fault)
            {
                // 已经在 Fault：控制字每照照写，但故障码以第一条为准，不再刷事件（联锁每拍都会再判）。
                return;
            }
            Volatile.Write(ref _faultCode, (int)reported);
            SetState(EngineState.Fault);
            EnqueueFault(reported, from);
        }

        /// <summary>把 0x6040 写成 0x0000 并把目标钉在实际位置上。故障与停机都走这一条。</summary>
        private void WriteDisableVoltage()
        {
            BusSession bus = _bus;
            if (bus == null || !bus.IsOpen) return;
            try
            {
                ref readonly StepperTxPdo inPdo = ref bus.StepperInput();
                ref StepperRxPdo outPdo = ref bus.StepperOutput();
                // 写序：先钉目标、再确认模式、最后断使能。中途若被总线取走一帧，
                // 最坏只是"目标=实测位置 + 旧使能"，不会产生运动；反过来写就会留一段位置阶跃。
                outPdo.TargetPosition = inPdo.ActualPosition;
                outPdo.ModesOfOperation = CiA402.ModeCsp;
                outPdo.ControlWord = CiA402.CwDisableVoltage;
                _lastTargetCount = inPdo.ActualPosition;
                _lastTargetValid = true;
            }
            catch (Exception ex)
            {
                // 摆臂从站掉线 / 过程映像不可用：写不进去就如实留痕，绝不用陈旧帧冒充实际位置；
                // 也不能让故障收尾路径自己再抛一次，那会把真正的根因埋掉。
                // 掉线期间这条路径每拍都会失败，只报第一次，别在 2 kHz 上刷诊断队列。
                if (Interlocked.Exchange(ref _disableVoltageWriteFailureReported, 1) == 0)
                    EnqueueDiagnostic("故障收尾写 0x6040=0 失败（过程映像不可用）：" + DiagText.Describe(ex));
            }
        }

        private void LatchFault(FaultCode code)
        {
            if (State == EngineState.Fault) return;
            // 周期线程可能已经停摆，没人再写 0x6040，这里由慢线程补一次断使能。
            WriteDisableVoltage();
            Volatile.Write(ref _faultCode, (int)code);
            if (code == FaultCode.EStopInput) Volatile.Write(ref _eStopLatch, 1);
            EngineState from = State;
            SetState(EngineState.Fault);
            EnqueueFault(code, from);
        }

        // ==================== 事件与状态 ====================

        private void SetState(EngineState next)
        {
            EngineState prev = (EngineState)Interlocked.Exchange(ref _state, (int)next);
            if (prev == next) return;
            EngineEvent e = new EngineEvent();
            e.Kind = EngineEventKind.StateChanged;
            e.FromState = prev;
            e.ToState = next;
            _events.Enqueue(e);
        }

        private void EnqueueFault(FaultCode code, EngineState fromState)
        {
            PendulumTelemetry t;
            if (!_slot.TryRead(out t)) t = _lastSnapshot;
            FaultInfo f = new FaultInfo();
            f.Code = code;
            f.FromState = fromState;
            f.TimestampTicks = Stopwatch.GetTimestamp();
            f.ThetaRad = t.ThetaRad;
            f.OmegaRadPerSec = t.OmegaRadPerSec;
            f.PhiRad = t.PhiRad;
            f.StatusWord = t.StatusWord;
            f.ErrorCode = t.DriveErrorCode;
            f.ActualWkc = t.ActualWkc;
            f.ExpectedWkc = t.ExpectedWkc;
            f.Detail = null;
            EngineEvent e = new EngineEvent();
            e.Kind = EngineEventKind.Faulted;
            e.FromState = fromState;
            e.ToState = EngineState.Fault;
            e.Fault = f;
            _events.Enqueue(e);
        }

        private void EnqueueDiagnostic(string text)
        {
            if (text == null) return;
            EngineEvent e = new EngineEvent();
            e.Kind = EngineEventKind.Diagnostic;
            e.Text = text;
            _events.Enqueue(e);
        }

        /// <summary>
        /// 周期线程的诊断出口：只入队，由 PumpEvents 统一出队 raise，
        /// 不在周期线程上同步回调前端（前端订阅方可能做落盘 / 排队，属于慢路径）。
        /// </summary>
        internal void ReportCycleDiagnostic(string text)
        {
            EnqueueDiagnostic(text);
        }

        private void RaiseStateChanged(EngineState fromState, EngineState toState)
        {
            EventHandler<EngineState> handler = StateChanged;
            if (handler == null) return;
            try { handler(this, toState); }
            catch (Exception ex)
            {
                RaiseDiagnostic("StateChanged 订阅方抛异常：" + DiagText.Describe(ex));
            }
        }

        private void RaiseFaulted(FaultInfo fault)
        {
            EventHandler<FaultInfo> handler = Faulted;
            if (handler == null) return;
            try { handler(this, fault); }
            catch (Exception ex)
            {
                RaiseDiagnostic("Faulted 订阅方抛异常：" + DiagText.Describe(ex));
            }
        }

        private void RaiseDiagnostic(string text)
        {
            EventHandler<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(this, text); }
            catch (Exception ex)
            {
                // 诊断订阅方抛异常绝不能回灌调用方，所以不再走 RaiseDiagnostic。
                // 但也不空吞：写到 Debug 输出，调试器里看得到。
                System.Diagnostics.Debug.WriteLine("诊断订阅方抛异常：" + DiagText.Describe(ex));
            }
        }

        private void RaiseCaptureCompleted(CaptureRecord record)
        {
            EventHandler<CaptureRecord> handler = CaptureCompleted;
            if (handler == null) return;
            try { handler(this, record); }
            catch (Exception ex)
            {
                RaiseDiagnostic("CaptureCompleted 订阅方抛异常：" + DiagText.Describe(ex));
            }
        }

        private void RaiseFaultNow(FaultCode code, string detail)
        {
            Volatile.Write(ref _faultCode, (int)code);
            // 状态机跟故障码必须一致，否则前端按 FaultInfo 映射退出码时会自相矛盾。
            if (State != EngineState.Disconnected) SetState(EngineState.Fault);
            FaultInfo f = new FaultInfo();
            f.Code = code;
            f.FromState = State;
            f.TimestampTicks = Stopwatch.GetTimestamp();
            f.Detail = detail;
            RaiseFaulted(f);
            if (!string.IsNullOrEmpty(detail)) RaiseDiagnostic(detail);
        }

        private static string FormatFaultDetail(FaultInfo f)
        {
            return string.Format(
                "FaultCode={0} 从 {1} 进 Fault：θ={2:F4} rad，θ-π={3:F4} rad，ω={4:F3} rad/s，φ={5:F4} rad，0x6041=0x{6:X4}，0x603F=0x{7:X4}，WKC={8}/{9}",
                f.Code, f.FromState, f.ThetaRad,
                ControlMath.WrapPi(f.ThetaRad - Math.PI),
                f.OmegaRadPerSec, f.PhiRad,
                f.StatusWord, f.ErrorCode, f.ActualWkc, f.ExpectedWkc);
        }

        /// <summary>
        /// 一次整圈捕获的日志行。字段顺序固定，现场按 CAPTURE 检索；数值缺失写 n/a，不写 0 冒充。
        /// 失效记录必带 reason（用户能在日志里看到「左侧来、左侧回 / 累计多少度」这种证据）。
        /// </summary>
        private static string FormatCaptureLine(CaptureRecord record)
        {
            string reason = string.IsNullOrEmpty(record.InvalidReason) ? "-" : record.InvalidReason;
            return string.Format(CultureInfo.InvariantCulture,
                "CAPTURE valid={0} release={1}deg omega={2}rad/s lift={3}s rev={4}s sweep={5}/{6}deg " +
                "maxOmega={7}rad/s keypoints={8} reason={9}",
                record.Valid ? "yes" : "no",
                FormatCaptureNumber(record.ReleaseThetaDeg, "F1"),
                FormatCaptureNumber(record.ReleaseOmegaRadPerSec, "F3"),
                FormatCaptureNumber(record.LiftSeconds, "F2"),
                FormatCaptureNumber(record.RevolutionSeconds, "F2"),
                FormatCaptureNumber(record.SweepDeg, "F1"),
                FormatCaptureNumber(record.MaxSweepDeg, "F1"),
                FormatCaptureNumber(record.MaxOmegaRadPerSec, "F3"),
                record.KeyPointCount.ToString(CultureInfo.InvariantCulture),
                reason);
        }

        /// <summary>捕获日志里的数值：非有限数写 n/a，不写 0 冒充。</summary>
        private static string FormatCaptureNumber(double value, string format)
        {
            if (!ControlMath.IsFinite(value)) return "n/a";
            return value.ToString(format, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// [SAFETY] 现场日志行：故障码枚举名 + 触发条件。只在慢路径（PumpEvents）拼字符串。
        /// 带运动量与驱动状态，现场看日志就能定位是哪一条联锁、当时的总线状态如何。
        /// </summary>
        private string FormatSafetyFaultLine(FaultInfo f)
        {
            return string.Format(
                "[SAFETY] FAULT: code={0} 触发: state={1}, θ={2:F4} rad, θ-π={3:F4} rad, ω={4:F3} rad/s, φ={5:F4} rad, 0x6041=0x{6:X4}, 0x603F=0x{7:X4}, WKC={8}/{9}",
                f.Code, f.FromState, f.ThetaRad, ControlMath.WrapPi(f.ThetaRad - Math.PI),
                f.OmegaRadPerSec, f.PhiRad, f.StatusWord, f.ErrorCode, f.ActualWkc, f.ExpectedWkc);
        }

        // ==================== 参数顶换与标定 ====================

        private void SwapIfDirty()
        {
            if (Volatile.Read(ref _paramDirty) == 0) return;
            int v1 = Volatile.Read(ref _paramVersion);
            if ((v1 & 1) != 0) return;
            PidGains pid = _pidShadow;
            global::FurutaPendulum.Control.SwingUpParams swing = _swingShadow;
            SafetyLimits limits = _limitsShadow;
            Thread.MemoryBarrier();
            int v2 = Volatile.Read(ref _paramVersion);
            if (v1 != v2) return;

            // default(SafetyLimits) 之类的全零限位会让软限位区间塌成 [0,0]，把摆臂锁死在 0°。
            // 入口处已校验过，这里再兜一道：无效就沿用上一组有效限位，绝不把臂锁死。
            string limitReason;
            if (!limits.IsValid(out limitReason))
            {
                limits = _limitsActive;
                EnqueueDiagnostic("安全阈值不合法，沿用上一组有效值：" + limitReason);
            }

            // 旧版参数文件的加速度律增益全是 0：按内置默认补齐，保证控制律永远不会拿 Ka=0 跑。
            bool substituted = ApplyBalanceLawDefaults(ref pid);

            _pidActive = pid;
            _swingActive = swing;
            _limitsActive = limits;
            _pidTheta.Configure(pid, _dtSec, false);
            _pidPhi.Configure(pid, _dtSec, true);
            RefreshFeedbackAlpha();
            NoticeLegacyGainsIfNeeded(substituted, true);
            // 用 CAS 清 dirty。快照（上面读到 v2）之后、这条 CAS 之前若又落了新参数，
            // 这一次 CAS 会连带把它一起清掉 —— 所以清完再核一次版本：变了就把 dirty 重新立起来，
            // 下一拍按新影子再顶换一次，绝不吞更新（慢线程不重试也不会漏）。
            Interlocked.CompareExchange(ref _paramDirty, 0, 1);
            if (Volatile.Read(ref _paramVersion) != v2) Volatile.Write(ref _paramDirty, 1);
        }

        private void RefreshFeedbackAlpha()
        {
            // ω 与 φ̇ 用跟 PID 微分同一个一阶低通：α = TdLp / (TdLp + dt)，不引入第二个滤波器。
            double tdSec = _pidActive.TdLpMs > 0 ? _pidActive.TdLpMs * 0.001 : 0;
            _feedbackAlpha = tdSec > 0 ? tdSec / (tdSec + _dtSec) : 0;
        }

        /// <summary>
        /// 旧版参数文件（位置映射律）没有加速度律字段，读出来全是 0；另有越界项也在这里回落。
        /// 规则本身只有一份 —— <see cref="PidGains.ResolveAccelerationLaw"/>，加载与运行期共用。
        /// 返回 true = 发生过替换，调用方据此提示用户按新律重新整定。
        /// </summary>
        private static bool ApplyBalanceLawDefaults(ref PidGains g)
        {
            return g.ResolveAccelerationLaw();
        }

        /// <summary>
        /// 旧版增益被替换时的现场提示。每个会话只提示一次，免得每次改参数都刷一遍。
        /// fromCycleThread=true 时只入队（周期线程不得同步调前端回调）。
        /// </summary>
        private void NoticeLegacyGainsIfNeeded(bool substituted, bool fromCycleThread)
        {
            if (!substituted || _legacyGainsNoticeRaised) return;
            _legacyGainsNoticeRaised = true;
            string text =
                "检测到旧版「摆臂位置映射律」增益（kp / ki / kd）：它与当前加速度反馈律量纲不同、" +
                "没有正确换算关系，已改用默认 Ka=500 / Kad=55 / Kφ=4 / Kφ̇=4，旧 kp/kd 不再参与控制。" +
                "请在 PID 参数卡里按新律重新整定。";
            if (fromCycleThread) EnqueueDiagnostic(text);
            else RaiseDiagnostic(text);
        }

        /// <summary>
        /// 摆臂标定裁决（纯函数，可自检）：拿实读事实 + 显式标定 + 减速比算出权威 CPR_ARM，并做三道自检。
        /// 返回 false = 拒绝运动 / 拒进 CSP，reason 写清是哪一条、两边各是多少；true 时 source 说明 CPR_ARM 是怎么来的。
        /// <list type="number">
        /// <item>权威标定 = 0x2102 实读 P × <see cref="PendulumEngineOptions.ArmGearRatio"/>：细分是驱动器自己的
        /// 硬件事实，参数文件里的显式值可能已经过时。0x2102 读不到才用显式
        /// <see cref="PendulumEngineOptions.ArmCountsPerRev"/> 兜底；两者都没有就拒绝运动。
        /// 显式值与实读推导值不一致时按**实读值**走，并把差异写进 source —— 现场日志看得见，不静默覆盖。</item>
        /// <item>0x608F / 0x6091：EC1 全系没有这两个对象（手册 §5.3「手册未见」），读不到就按 0x2102 走；
        /// 能读到的机型在 0x2102 也读不到时用 0x608F:01 × (0x6091:01 ÷ 0x6091:02) 定标（驱动器自己的
        /// 位置单位/摆臂转）。0x2102 读得到时 0x608F:01 只做交叉校验，不一致拒动并报差异。</item>
        /// <item>0x8402 根因① 单圈脉冲数不对应（手册 6.3 章原文）：电机侧每转计数必须等于 0x2102 实读值，不等就拒进 CSP 报差异；
        /// 0x2102 读不到（按 OD 或显式值定标）就跳过这条自检并如实说明。</item>
        /// <item>0x8402 根因② 同步周期越窗：SYNC0 周期必须落在 0x2003:01..:02（EC1 = 1000~4000µs），越窗拒进 CSP 报差异；
        /// 0x2003 读不到 = 自检做不了，同样拒进 CSP，不静默放行。</item>
        /// </list>
        /// </summary>
        internal static bool ResolveArmCalibration(
            ArmDriveFacts facts,
            int explicitCountsPerRev,
            double gearRatio,
            uint sync0CycleNs,
            out double armCountsPerRev,
            out string source,
            out string reason)
        {
            armCountsPerRev = 0;
            source = null;
            reason = null;

            if (!(gearRatio > 0) || !ControlMath.IsFinite(gearRatio))
            {
                reason = string.Format("ArmGearRatio={0} 不合法（必须是 >0 的有限数），无法定标，拒绝运动。", gearRatio);
                return false;
            }

            double p = facts.MotorCountsPerRev;
            double odCpr = facts.OdCountsPerArmRev;
            double armCpr;
            bool cprFromOd = false;
            if (p > 0)
            {
                // 0x2102 实读优先：它才是驱动器当前细分的真实值。显式值只在读不到时兜底，
                // 否则参数文件里一个陈旧的数（例如 2400）会静默盖住实读的 10000，位置换算差 4 倍。
                armCpr = p * gearRatio;
                source = string.Format("0x2102 实读 P={0} × 减速比 {1}", p, gearRatio);
                if (explicitCountsPerRev > 0 && Math.Abs(explicitCountsPerRev - armCpr) > 0.5)
                {
                    source += string.Format(
                        "（注意：显式 ArmCountsPerRev={0} 与实读推导值 {1} 不一致，已按实读值；" +
                        "请把参数文件里的标定改成 {1}，否则界面上显示的数会与实跑不符）",
                        explicitCountsPerRev, armCpr);
                }
            }
            else if (odCpr > 0)
            {
                // 没有 0x2102 的机型：按驱动器自己的 0x608F:01 × (0x6091:01 ÷ 0x6091:02) 定标。
                // 0x6064 / 0x606C 用的就是这套位置单位，所以它同时是位置与速度换算的分母。
                armCpr = odCpr;
                cprFromOd = true;
                source = string.Format(
                    "0x2102 读不到，按 OD 定标 0x608F:01={0} × (0x6091:01 {1} ÷ 0x6091:02 {2}) = {3}",
                    facts.PprFromOd, facts.GearMotorRevs, facts.GearFeedRevs, armCpr);
                if (explicitCountsPerRev > 0 && Math.Abs(explicitCountsPerRev - armCpr) > 0.5)
                {
                    source += string.Format(
                        "（注意：显式 ArmCountsPerRev={0} 与 OD 推导值 {1} 不一致，已按 OD 实读值）",
                        explicitCountsPerRev, armCpr);
                }
            }
            else if (explicitCountsPerRev > 0)
            {
                armCpr = explicitCountsPerRev;
                source = string.Format("0x2102 读不到，使用显式 ArmCountsPerRev={0}", explicitCountsPerRev);
            }
            else
            {
                reason = string.Format(
                    "摆臂每转计数未标定：0x2102 实读拿不到电机单圈脉冲数，0x608F / 0x6091 也没有，且未给显式 ArmCountsPerRev，" +
                    "推导不出 CPR_ARM，拒绝运动。{0}",
                    facts.Notes ?? string.Empty);
                return false;
            }
            if (!(armCpr > 0) || !ControlMath.IsFinite(armCpr))
            {
                reason = string.Format("摆臂每转计数算出来是 {0}，不合法，拒绝运动。", armCpr);
                return false;
            }

            double motorCpr = armCpr / gearRatio;

            // 0x8402 根因①：驱动器细分与主站的单圈脉冲数不对应（手册 6.3 章原文写死的根因）。
            if (p > 0)
            {
                double diffP = motorCpr - p;
                if (Math.Abs(diffP) > 0.5)
                {
                    reason = string.Format(
                        "拒绝进 CSP：单圈脉冲数不对应（0x8402 根因①）。主站电机侧每转 {0}，驱动器 0x2102 实读 P={1}，差 {2}。" +
                        "把 ArmCountsPerRev / ArmGearRatio 与驱动器细分对上再试。",
                        motorCpr, p, diffP);
                    return false;
                }
            }
            else if (cprFromOd)
            {
                // 按 OD 定标时 gearRatio 已含在 0x6091 里，不再参与推导；这条自检没有 0x2102 可比，如实说明跳过。
                source += "；0x2102 读不到，单圈脉冲数自检（0x8402 根因①）跳过";
            }
            else if (explicitCountsPerRev > 0)
            {
                // 0x2102 读不到但显式标定给了值：照显式值走，如实说明这条自检跳过了，不假装校验过。
                source += "；0x2102 读不到，单圈脉冲数自检（0x8402 根因①）跳过";
            }

            // 0x8402 根因②：主站同步周期不在驱动器允许窗口内。
            int sync0Us = (int)(sync0CycleNs / 1000u);
            int minUs = facts.MinSyncCycleUs;
            int maxUs = facts.MaxSyncCycleUs;
            if (minUs <= 0 || maxUs <= 0)
            {
                reason = string.Format(
                    "拒绝进 CSP：0x2003 同步周期窗口读不到（自检做不了，不静默放行）。本机 SYNC0={0}µs。{1}",
                    sync0Us, facts.Notes ?? string.Empty);
                return false;
            }
            if (sync0Us < minUs || sync0Us > maxUs)
            {
                reason = string.Format(
                    "拒绝进 CSP：同步周期越窗（0x8402 根因②）。本机 SYNC0={0}µs，驱动器 0x2003:01..:02 = {1}~{2}µs。",
                    sync0Us, minUs, maxUs);
                return false;
            }

            // 0x608F 交叉校验：EC1 读不到就跳过照常走（这是常态），读到了就必须一致。
            // 按 OD 定标时（cprFromOd）0x608F:01 本身就是标定的来源，再比一次是同义反复，跳过。
            if (facts.PprReadable && !cprFromOd)
            {
                double ppr = facts.PprFromOd;
                double diff = ppr - motorCpr;
                if (Math.Abs(diff) > 0.5)
                {
                    reason = string.Format(
                        "拒绝运动：0x608F:01 与标定不一致。OD 实读 {0}，标定电机侧每转 {1}（CPR_ARM={2} ÷ 减速比 {3}），差 {4}。",
                        ppr, motorCpr, armCpr, gearRatio, diff);
                    return false;
                }
            }

            armCountsPerRev = armCpr;
            return true;
        }

        /// <summary>
        /// 运动前的摆臂标定定标 + 0x8402 初始化自检（04 §D2 / 05 §12E-2）。
        /// 裁决全在 <see cref="ResolveArmCalibration"/>（纯函数，可自检），这里只负责实读事实 + 把结论落到状态与诊断。
        /// </summary>
        private bool RefreshArmCalibration(BusSession bus)
        {
            ArmDriveFacts facts;
            string error;
            if (!bus.TryReadArmDriveFacts(out facts, out error))
            {
                RaiseDiagnostic("摆臂标定事实读不到，禁止运动：" + error);
                return false;
            }

            double armCpr;
            string source;
            string reason;
            if (!ResolveArmCalibration(
                    facts, _options.ArmCountsPerRev, _options.ArmGearRatio, BusSession.ArmSync0CycleNs,
                    out armCpr, out source, out reason))
            {
                RaiseDiagnostic(reason);
                return false;
            }

            _countsPerRevArm = armCpr;
            int sync0Us = (int)(BusSession.ArmSync0CycleNs / 1000u);
            RaiseDiagnostic(string.Format(
                "摆臂标定定标完成：CPR_ARM={0}（{1}），电机侧每转={2}，0x2102={3}，0x2003 窗口={4}~{5}µs，SYNC0={6}µs，0x608F={7}。",
                armCpr, source, armCpr / (_options.ArmGearRatio > 0 ? _options.ArmGearRatio : 1.0),
                facts.MotorCountsPerRev > 0 ? facts.MotorCountsPerRev.ToString() : "读不到",
                facts.MinSyncCycleUs, facts.MaxSyncCycleUs, sync0Us,
                facts.PprReadable ? facts.PprFromOd.ToString() : "机型无此对象（EC1 全系，跳过交叉校验）"));
            return true;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException("PendulumEngine");
        }

        /// <summary>状态迁移。在 PumpEvents 里 raise，不在周期线程同步调前端。</summary>
        public event EventHandler<EngineState> StateChanged;

        /// <summary>任何安全联锁命中、驱动故障、反馈失效、丢使能都会抛这里。</summary>
        public event EventHandler<FaultInfo> Faulted;

        /// <summary>诊断行。控制层不自建日志文件，前端决定写哪。</summary>
        public event EventHandler<string> Diagnostic;

        /// <summary>一次整圈捕获结束。UI 用它落盘捕获记录并触发辨识。</summary>
        public event EventHandler<CaptureRecord> CaptureCompleted;
    }
}
