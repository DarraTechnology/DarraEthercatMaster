using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DarraEtherCAT_Master;
using static DarraEtherCAT_Master.LogCategory;

namespace Darra_EtherCAT_Test
{
    // ==================== CSP 模式 PDO (RxPDO 0x1600 / TxPDO 0x1A00) ====================
    // 通用伺服启动参考 (CiA 402 / PDO / DENI, 本例为 FASTECH Ezi-SERVO2 单轴):
    // DENI: CSP 与 PP 的 PDO 分配不同, 必须各用一份 GUI 扫描真实从站后导出的 config.deni,
    //       不可手工编辑 (含 SHA-256 + 逐字节 PDO/FMMU 启动指令)。结构体字段顺序必须与 DENI 条目逐字节一致。
    // PDO:  Pack=1 顺序布局; CSP 输出 12 / 输入 22 字节。改映射必须同步改结构体, 否则过程映像错位。
    // CiA402: 控制字 0x6040 走 0x06 Shutdown → 0x07 Switch On → 0x0F Enable Operation; 故障复位 = bit7 上升沿且 bit2=1 (先 0x0006 再 0x0086), 禁止单独写 0x0080。
    //         连接后不自动使能; 未使能时目标位置必须等于实际位置, 否则一使能就跳变。
    // CSP 必须启用 DC Sync Event, 否则驱动器报 E-073 SynchronizationType Error。

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct CSP_Output  // 12 bytes
    {
        public ushort ControlWord;        // 0x6040:0  UINT
        public int TargetPosition;        // 0x607A:0  DINT
        public uint PhysicalOutputs;      // 0x60FE:1  UDINT
        public ushort TouchProbeFunction; // 0x60B8:0  UINT
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct CSP_Input  // 22 bytes
    {
        public ushort StatusWord;              // 0x6041:0  UINT
        public int PositionActualValue;        // 0x6064:0  DINT
        public uint DigitalInputs;             // 0x60FD:0  UDINT
        public ushort ErrorCode;               // 0x603F:0  UINT
        public ushort TouchProbeStatus;        // 0x60B9:0  UINT
        public int TouchProbe1PositiveValue;   // 0x60BA:0  DINT
        public int TouchProbe2PositiveValue;   // 0x60BC:0  DINT
    }

    // ==================== PP 模式 PDO (RxPDO 0x1601 / TxPDO 0x1A01) ====================
    // PP 易错点: 轨迹由驱动器内部生成, 同步必须 Free Run (SM2/SM3 SyncType=0), 不要开 DC Sync0。
    // 新设定点靠控制字 bit4 上升沿 (0x1F), 不要拿 CSP 的每周期写 0x607A 时序套到 PP。
    // 本模式单独一份 DENI (0x1601 / 0x1A01), 与 CSP 的 0x1600 / 0x1A00 不可混用。

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct PP_Output  // 11 bytes (手册默认 RxPDO 0x1601: CW+TP+PV+MO, 无 PhysicalOutputs)
    {
        public ushort ControlWord;       // 0x6040:0  UINT
        public int TargetPosition;       // 0x607A:0  DINT
        public uint ProfileVelocity;     // 0x6081:0  UDINT
        public sbyte ModesOfOperation;   // 0x6060:0  SINT
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct PP_Input  // 17 bytes
    {
        public ushort StatusWord;              // 0x6041:0  UINT
        public int PositionActualValue;        // 0x6064:0  DINT
        public int VelocityActualValue;        // 0x606C:0  DINT
        public uint DigitalInputs;             // 0x60FD:0  UDINT
        public ushort ErrorCode;               // 0x603F:0  UINT
        public sbyte ModesOfOperationDisplay;  // 0x6061:0  SINT
    }

    /// <summary>
    /// Ezi-SERVO2 运动控制主窗体
    /// CSP (周期同步位置) 和 PP (轮廓位置) 分开控制
    /// </summary>
    public partial class MainForm : Form
    {
        DarraEtherCAT master;
        volatile bool isRunning = false;
        bool isCSP = true;

        // PDO 周期回调跨周期状态 (原 _CSP/_PP 循环外的局部, 回调每拍独立调用须提升为字段才能跨周期保持)
        int _cspTarget;
        string _cspLastState = "";
        ushort _cspLastCW = 0xFFFF;
        int _cspPeriodicCount;
        int _ppState;
        int _ppMotionCycles;
        ushort _ppLastCW = 0xFFFF;
        string _ppLastState = "";
        bool _pdoFirstCycle;
        // 连接取消令牌 — Disconnect/FormClosing 时取消正在进行的连接
        private CancellationTokenSource _connectCts;

        // 异步日志系统: 避免高频 Invoke 卡死 UI
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private System.Windows.Forms.Timer _logFlushTimer;
        private const int LOG_MAX_TEXT = 50000;   // TextBox 最大字符数
        private const int LOG_QUEUE_CAP = 500;    // 队列上限, 超过丢弃
        private int _processedLogCount;            // DLL Logs 已处理的条目数

        const int SLAVE_IDX = 0;

        // 位置单位 (counts/转) 不硬编码 — 三级降级, 顺序固定, 逐级可观测 (级别/值/来源同时写日志与界面):
        //   第1级 实读:  CiA402 0x608F:01/:02 × 0x6091:01/:02 → 厂商 0x200C:00 Reference Resolution
        //               (Ezi-SERVO2 的 ESI 未声明 0x608F/0x6091, 正常走厂商对象; 0x2005 只做交叉核对)
        //   第2级 手动:  exe 同目录 ezi_axis.json 的 countsPerRev, 界面标 [手动配置]
        //   第3级 未知:  只显示原始 counts, 拒绝一切角度换算与角度运动, 提示填 ezi_axis.json 或改用 counts 运动
        // 任何一级都不写死 10000 之类的每转脉冲数兜底。
        volatile bool _countsPerRevKnown;
        double _countsPerRev;
        volatile string _cprLabel = "CPR 未知，角度运动已禁用";

        /// <summary>位置单位来源 — 与三级降级一一对应, 界面/日志必须写得出来源。</summary>
        enum CprSource
        {
            Unknown = 0,        // 第3级: 驱动器不提供, 也没有有效的手动配置
            ReadCiA402 = 1,     // 第1级: CiA402 0x608F × 0x6091
            ReadVendor = 2,     // 第1级: 厂商 0x200C Reference Resolution
            ManualConfig = 3,   // 第2级: ezi_axis.json countsPerRev
        }

        // 手动位置单位配置 (exe 同目录, 与 Ezi-SERVO2.pp.settings 同一放置方式)
        const string AXIS_CONFIG_FILE = "ezi_axis.json";
        const string AXIS_CONFIG_KEY = "countsPerRev";
        const double CPR_MIN = 1.0;
        const double CPR_MAX_EXCLUSIVE = 100000000.0;   // < 1e8

        // WKC 校验: 期望值 = SDK 配置期固定真值, 掉站时绝不 下调期望 去迁就劣化总线。
        // 单从站单组: 组号取从站实际归属 (0 = 未分配 → 1), 进 OP 后连续实测满 WKC 才算连接成功,
        // 运行中每 100 个总线周期 (1 ms × 100) 复校一次。
        const byte WKC_GROUP_FALLBACK = 1;
        const int WKC_CHECK_INTERVAL_CYCLES = 100;
        const int WKC_POST_OP_STABLE_POLLS = 10;
        const int WKC_POST_OP_TIMEOUT_MS = 1000;
        byte _wkcGroup = WKC_GROUP_FALLBACK;
        int _wkcCheckCounter;
        volatile bool _wkcFaultLatched;
        volatile bool _wkcRecoveryLogged;
        volatile ushort _snapWkcExpected;
        volatile ushort _snapWkcActual;

        // 掉线锁存 (PdoInputStaleException / PDO 输入映像不可用): 锁存期间控制字强制 0x0000,
        // 目标位置停止更新, 防止掉站后继续按最后一帧下发运动指令。
        volatile bool _slaveDataFaultLatched;

        // PP 硬件限位策略 (安全默认): 默认不写 0x2003, 保留驱动器硬件限位输入。
        // 显式开启方式 (缺省关闭, 二选一):
        //   1) 命令行参数 --disable-hardware-limits
        //   2) exe 同目录 Ezi-SERVO2.pp.settings 内写一行 DisableHardwareLimits=true
        const string PP_SETTINGS_FILE = "Ezi-SERVO2.pp.settings";
        const string ARG_DISABLE_HW_LIMITS = "--disable-hardware-limits";
        const string PP_HW_LIMIT_KEY = "DisableHardwareLimits";

        // 控制变量 (UI 写, PDO 线程读)
        volatile bool servoEnabled = false;
        volatile bool faultReset = false;
        // 故障复位两相位: 0=空闲, 1=已发低相位 0x0006, 下一拍发高相位 0x0086 形成 bit7 上升沿。
        volatile int _faultResetPhase;
        volatile int desiredPosition = 0;
        volatile bool triggerMove = false;
        volatile bool jogForward = false;
        volatile bool jogReverse = false;
        volatile int _cachedCSPStep = 10;         // numCSP_StepPerCycle 缓存 (UI写, PDO读)
        volatile int _cachedPPVelocity = 10000;   // numPP_ProfileVelocity 缓存 (UI写, PDO读)

        // 状态快照 (PDO 线程写, UI 读)
        volatile ushort snapStatusWord;
        volatile int snapActualPosition;
        volatile int snapTargetPosition;
        volatile int snapActualVelocity;
        volatile ushort snapErrorCode;
        volatile string snapDriveState = "---";

        public MainForm()
        {
            InitializeComponent();
            // 缓存控件初始值, 并订阅 ValueChanged 更新缓存 (避免 PDO 线程跨线程访问控件)
            _cachedCSPStep = (int)numCSP_StepPerCycle.Value;
            _cachedPPVelocity = (int)numPP_ProfileVelocity.Value;
            numPP_ProfileVelocity.ValueChanged += (s, ev) => _cachedPPVelocity = (int)numPP_ProfileVelocity.Value;
            _logFlushTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _logFlushTimer.Tick += LogFlushTimer_Tick;
            _logFlushTimer.Start();
        }

        // ==================== CiA 402 ====================
        // 状态字 0x6041 用掩码 0x6F (运行态) / 0x4F (故障态) 解析, 不要拿原始整数当状态。
        // 使能握手由 PDO 控制字驱动, 见上方 0x06→0x07→0x0F; 故障复位走 0x0006 (bit2=1) → 0x0086 (bit7 上升沿) 再重新握手。

        static string ParseDriveState(ushort sw)
        {
            if ((sw & 0x4F) == 0x00) return "NotReadyToSwitchOn";
            if ((sw & 0x4F) == 0x40) return "SwitchOnDisabled";
            if ((sw & 0x6F) == 0x21) return "ReadyToSwitchOn";
            if ((sw & 0x6F) == 0x23) return "SwitchedOn";
            if ((sw & 0x6F) == 0x27) return "OperationEnabled";
            if ((sw & 0x6F) == 0x07) return "QuickStopActive";
            if ((sw & 0x4F) == 0x0F) return "FaultReaction";
            if ((sw & 0x4F) == 0x08) return "Fault";
            return "Unknown";
        }

        static bool IsOperationEnabled(ushort sw) => (sw & 0x6F) == 0x27;
        static bool IsSwitchOnDisabled(ushort sw) => (sw & 0x4F) == 0x40;
        static bool IsReadyToSwitchOn(ushort sw) => (sw & 0x6F) == 0x21;
        static bool IsSwitchedOn(ushort sw) => (sw & 0x6F) == 0x23;
        static bool IsFault(ushort sw) => (sw & 0x4F) == 0x08;

        // ==================== 模式切换 ====================

        void cboMode_SelectedIndexChanged(object sender, EventArgs e)
        {
            // 两个面板始终可见, 仅切换哪个启用
            // 连接前: 都禁用; 连接后不可切换 (cboMode.Enabled=false)
        }

        // ==================== 速度换算 ====================

        void numCSP_StepPerCycle_ValueChanged(object sender, EventArgs e)
        {
            int val = (int)numCSP_StepPerCycle.Value;
            _cachedCSPStep = val;
            lblCSP_SpeedCalc.Text = $"步/周期 (= {val * 1000} 脉冲/秒) | {_cprLabel}";
        }

        // ==================== 安全策略: 位置单位 / 硬件限位 / WKC ====================

        /// <summary>角度换算是否可用 (CPR 由驱动器 SDO 实读得到, 或由 ezi_axis.json 手动给出)。</summary>
        bool HasCountsPerRev => _countsPerRevKnown && _countsPerRev > 0;

        /// <summary>来源文案 — 日志与界面共用同一份措辞, 不各写一套 (界面取短名, 完整证据在日志里)。</summary>
        static string CprSourceText(CprSource source)
        {
            switch (source)
            {
                case CprSource.ReadCiA402: return "实读·0x608F×0x6091";
                case CprSource.ReadVendor: return "实读·0x200C";
                case CprSource.ManualConfig: return "手动配置";
                default: return "未知";
            }
        }

        /// <summary>
        /// 位置单位状态唯一写入口: 值 / 是否可用 / 来源 / 界面文案一次落定,
        /// 避免连接、断开、按钮刷新各处各写一半导致状态不一致。
        /// </summary>
        void ApplyCprState(bool known, double countsPerRev, CprSource source)
        {
            _countsPerRev = known ? countsPerRev : 0;
            _countsPerRevKnown = known;
            _cprLabel = known
                ? $"位置单位 = {countsPerRev:F0} counts/转 [{CprSourceText(source)}]"
                : "CPR 未知，角度运动已禁用";
        }

        /// <summary>
        /// 角度 → counts。CPR 未知时返回 false 并给出原因, 调用方必须放弃角度运动 (只保留 counts 运动),
        /// 不允许用任何硬编码 / 猜测的每转脉冲数做换算。
        /// </summary>
        bool TryConvertDegreesToCounts(decimal degrees, string action, out int counts, out string error)
        {
            counts = 0;
            error = null;
            if (!HasCountsPerRev)
            {
                error = $"{action} 已禁用: CPR 未知 — 该驱动器不提供换算 (0x608F/0x6091、0x200C 均不可读), " +
                        $"且无有效手动配置; 请填写 {AXIS_CONFIG_FILE} 的 {AXIS_CONFIG_KEY}, 或改用 counts 运动 (点动 / 回零)";
                return false;
            }

            double raw = (double)degrees * _countsPerRev / 360.0;
            if (double.IsNaN(raw) || double.IsInfinity(raw) || raw > int.MaxValue || raw < int.MinValue)
            {
                error = $"{action} 超范围: {degrees}° = {raw:F0} counts 超出 int32";
                return false;
            }

            counts = (int)Math.Round(raw);
            return true;
        }

        /// <summary>
        /// 位置单位三级降级 (顺序固定, 每级都写日志 — 级别 / 值 / 来源不静默):
        ///   第1级 实读 CiA402 0x608F×0x6091 → 实读厂商 0x200C;
        ///   第2级 ezi_axis.json 手动配置;
        ///   第3级 未知 (只显示原始 counts, 角度运动禁用)。
        /// </summary>
        bool ResolveCountsPerRev(DarraEtherCAT.Slave slave, out double countsPerRev, out CprSource source, out string detail)
        {
            countsPerRev = 0;
            source = CprSource.Unknown;

            // ---- 第1级 (a): CiA402 位置编码器分辨率 × 电子齿轮比 ----
            if (TryReadCprFromCia402(slave, out double cia402Cpr, out string cia402Detail))
            {
                countsPerRev = cia402Cpr;
                source = CprSource.ReadCiA402;
                detail = cia402Detail;
                Log($"[位置单位] 第1级 实读·CiA402: {cia402Detail}");
                return true;
            }
            Log($"[位置单位] 第1级 CiA402 不可用: {cia402Detail}");

            // ---- 第1级 (b): 厂商对象 (排在 CiA402 之后) ----
            if (TryReadCprFromVendorObject(slave, out double vendorCpr, out string vendorDetail))
            {
                countsPerRev = vendorCpr;
                source = CprSource.ReadVendor;
                detail = vendorDetail;
                Log($"[位置单位] 第1级 实读·厂商: {vendorDetail}");
                return true;
            }
            Log($"[位置单位] 第1级 厂商对象不可用: {vendorDetail}");

            // ---- 第2级: 手动配置 ----
            if (TryReadCprFromConfig(out double configCpr, out string configDetail))
            {
                countsPerRev = configCpr;
                source = CprSource.ManualConfig;
                detail = configDetail;
                Log($"[位置单位] 第2级 [手动配置]: {configDetail}");
                return true;
            }
            Log($"[位置单位] 第2级 跳过: {configDetail}");

            // ---- 第3级: 未知 ----
            detail = $"CiA402 ({cia402Detail}); 厂商 0x200C ({vendorDetail}); 手动配置 ({configDetail})";
            Log($"[位置单位] 第3级 未知: {detail} — 只显示原始 counts, 角度运动已禁用; " +
                $"请填写 {AXIS_CONFIG_FILE} 的 {AXIS_CONFIG_KEY} 或改用 counts 运动");
            return false;
        }

        /// <summary>
        /// 第1级 (a): CiA402 counts/输出轴转 = (0x608F:01 / 0x608F:02) × (0x6091:01 / 0x6091:02)。
        /// 0x608F:01 = 编码器增量, 0x608F:02 = 电机转数 (Position encoder resolution);
        /// 0x6091:01 = 电机转数 (Gear ratio 分子), 0x6091:02 = 输出轴转数 (Gear ratio 分母)。
        /// 任一子项读不到 / 含 0 / 换算异常 → false (绝不静默用 1 兜底), detail 写明是哪个子项、什么 abort 码。
        /// </summary>
        bool TryReadCprFromCia402(DarraEtherCAT.Slave slave, out double countsPerRev, out string detail)
        {
            countsPerRev = 0;
            if (slave == null || slave.CoE == null)
            {
                detail = "CoE 不可用";
                return false;
            }

            string why;
            if (!TryReadSdoUnsigned(slave, 0x608F, 0x01, out uint increments, out why))
            {
                detail = $"0x608F:01 不可读 ({why})";
                return false;
            }
            if (!TryReadSdoUnsigned(slave, 0x608F, 0x02, out uint encoderRevolutions, out why))
            {
                detail = $"0x608F:02 不可读 ({why})";
                return false;
            }
            if (!TryReadSdoUnsigned(slave, 0x6091, 0x01, out uint motorRevolutions, out why))
            {
                detail = $"0x6091:01 不可读 ({why})";
                return false;
            }
            if (!TryReadSdoUnsigned(slave, 0x6091, 0x02, out uint shaftRevolutions, out why))
            {
                detail = $"0x6091:02 不可读 ({why})";
                return false;
            }

            if (!TryComputeCpr(increments, encoderRevolutions, motorRevolutions, shaftRevolutions, out double perOutRev))
            {
                detail = $"0x608F / 0x6091 含 0 或换算结果异常 (608F={increments}/{encoderRevolutions}, 6091={motorRevolutions}/{shaftRevolutions})";
                return false;
            }

            countsPerRev = perOutRev;
            detail = $"0x608F={increments}/{encoderRevolutions}, 0x6091={motorRevolutions}/{shaftRevolutions} → {perOutRev:F0} counts/转";
            return true;
        }

        /// <summary>
        /// 第1级 (b): 厂商对象 0x200C:00 "Reference Resolution" (UDINT, ro 之外可 rw, ESI 默认 10000;
        /// 见 其他依赖文件/ESI/FASTECH_Ezi-SERVO2_EtherCAT.xml)。它表示"参考单位/电机转"的计数,
        /// 而 0x607A 目标位置 / 0x6064 实际位置用的正是参考单位, 所以它本身就是位置换算要的 counts/转。
        /// 0x2005:00 "Encoder resolution" 是编码器侧分辨率, 参考分辨率被改过就与位置单位不等,
        /// 因此只做交叉核对并记日志, 不拿它顶替 CPR (拿它顶替等于假设电子齿轮为 1:1)。
        /// </summary>
        bool TryReadCprFromVendorObject(DarraEtherCAT.Slave slave, out double countsPerRev, out string detail)
        {
            countsPerRev = 0;
            if (slave == null || slave.CoE == null)
            {
                detail = "CoE 不可用";
                return false;
            }

            if (!TryReadSdoUnsigned(slave, 0x200C, 0x00, out uint referenceResolution, out string why))
            {
                detail = $"0x200C:00 Reference Resolution 不可读 ({why})";
                return false;
            }
            if (referenceResolution == 0 || referenceResolution >= CPR_MAX_EXCLUSIVE)
            {
                detail = $"0x200C:00 Reference Resolution 值非法 ({referenceResolution}, 要求 1 ~ 1e8 不含)";
                return false;
            }

            countsPerRev = referenceResolution;
            detail = $"0x200C:00 Reference Resolution = {referenceResolution} counts/转";

            // 交叉核对 (只记日志, 不参与判定)
            if (TryReadSdoUnsigned(slave, 0x2005, 0x00, out uint encoderResolution, out why))
            {
                detail += encoderResolution == referenceResolution
                    ? $"; 交叉核对 0x2005:00 编码器分辨率 = {encoderResolution} (一致)"
                    : $"; 交叉核对 0x2005:00 编码器分辨率 = {encoderResolution} (不一致, 以参考分辨率 0x200C 为准)";
            }
            else
            {
                detail += $"; 交叉核对 0x2005:00 不可读 ({why})";
            }
            return true;
        }

        /// <summary>
        /// 第2级: 手动位置单位。exe 同目录 ezi_axis.json 内 {"countsPerRev": 10000}。
        /// 文件不存在 / 未填 (null) / 不合法 → 这一级不成立, 调用方降到第3级;
        /// 绝不因为"文件存在"就把未校验的数字拿去换算。
        /// </summary>
        bool TryReadCprFromConfig(out double countsPerRev, out string detail)
        {
            countsPerRev = 0;
            string path = null;
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (string.IsNullOrEmpty(exeDir))
                {
                    detail = "无法确定 exe 目录";
                    return false;
                }

                path = Path.Combine(exeDir, AXIS_CONFIG_FILE);
                if (!File.Exists(path))
                {
                    detail = $"未找到 {path}";
                    return false;
                }

                if (!TryParseCountsPerRev(File.ReadAllText(path), out long parsed, out string why))
                {
                    detail = $"{path}: {why}";
                    return false;
                }
                if (parsed < CPR_MIN || parsed >= CPR_MAX_EXCLUSIVE)
                {
                    detail = $"{path} 的 {AXIS_CONFIG_KEY}={parsed} 超出合法范围 (整数, 1 ≤ 值 < 1e8)";
                    return false;
                }

                countsPerRev = parsed;
                detail = $"{AXIS_CONFIG_KEY} = {parsed} counts/转 (来源 {path})";
                return true;
            }
            catch (Exception ex)
            {
                detail = $"读取 {path ?? AXIS_CONFIG_FILE} 失败 ({ex.GetType().Name}: {ex.Message})";
                return false;
            }
        }

        /// <summary>
        /// 从 ezi_axis.json 文本里取 countsPerRev 的整数值 (不引第三方 JSON 依赖)。
        /// 找不到键 / 值为 null / 不是整数 → false 并给出原因, 调用方据此降到第3级。
        /// </summary>
        static bool TryParseCountsPerRev(string json, out long value, out string why)
        {
            value = 0;
            why = "";
            if (string.IsNullOrWhiteSpace(json))
            {
                why = "文件为空";
                return false;
            }

            int keyAt = json.IndexOf("\"" + AXIS_CONFIG_KEY + "\"", StringComparison.OrdinalIgnoreCase);
            if (keyAt < 0)
            {
                why = $"缺少 {AXIS_CONFIG_KEY} 键";
                return false;
            }

            int i = keyAt + AXIS_CONFIG_KEY.Length + 2;   // 跳过前后引号
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != ':')
            {
                why = $"{AXIS_CONFIG_KEY} 后缺少冒号";
                return false;
            }
            i++;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;

            int start = i;
            if (i < json.Length && (json[i] == '-' || json[i] == '+')) i++;
            int digitsAt = i;
            while (i < json.Length && json[i] >= '0' && json[i] <= '9') i++;
            if (i == digitsAt)
            {
                // 不是数字: 区分 "null (未填写)" 与 "格式非法", 让日志能直接看出该填什么
                int end = i;
                while (end < json.Length && char.IsLetter(json[end])) end++;
                string token = end > start ? json.Substring(start, Math.Min(end - start, 8)) : "";
                why = string.Equals(token, "null", StringComparison.OrdinalIgnoreCase)
                    ? $"{AXIS_CONFIG_KEY} 为 null (文件存在但未填写)"
                    : $"{AXIS_CONFIG_KEY} 的值不是整数 (\"{token}\")";
                return false;
            }
            if (i < json.Length && (json[i] == '.' || json[i] == 'e' || json[i] == 'E'))
            {
                why = $"{AXIS_CONFIG_KEY} 必须是整数";
                return false;
            }

            string number = json.Substring(start, i - start);
            if (!long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                why = $"{AXIS_CONFIG_KEY} 的值无法解析 (\"{number}\")";
                return false;
            }
            if (value <= 0)
            {
                why = $"{AXIS_CONFIG_KEY} 必须大于 0 (当前 {value})";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 读一个 UNSIGNED32 的 SDO 对象 (驱动器可能只回 1 / 2 / 4 字节)。
        /// 失败时 why 带上 SDO abort 码 (如 0x06020000 = 对象不存在), 用来区分
        /// "驱动器根本没有这个对象" 与 "邮箱/通信失败"; 失败绝不折算成 0 继续参与计算。
        /// </summary>
        static bool TryReadSdoUnsigned(DarraEtherCAT.Slave slave, ushort index, byte subIndex, out uint value, out string why)
        {
            value = 0;
            why = "";
            try
            {
                byte[] data = slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                if (!result.Ok || data == null)
                {
                    why = $"abort=0x{result.AbortCode:X8} wkc={result.Wkc}/{result.ExpectedWkc}";
                    return false;
                }

                if (data.Length == 1)
                    value = data[0];
                else if (data.Length == 2)
                    value = BitConverter.ToUInt16(data, 0);
                else if (data.Length == 4)
                    value = BitConverter.ToUInt32(data, 0);
                else
                {
                    why = $"数据长度非法 ({data.Length} 字节)";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                why = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// CiA402 counts/输出轴转 单一实现 (四个样例逐字一致):
        ///   counts/输出轴转 = (0x608F:01 / 0x608F:02) × (0x6091:01 / 0x6091:02)
        /// 0x608F:01 = 编码器增量, 0x608F:02 = 电机转数 (Position encoder resolution);
        /// 0x6091:01 = 电机转数 (Gear ratio 分子), 0x6091:02 = 输出轴转数 (Gear ratio 分母)。
        /// 分母为 0 / 结果不合理 = false (CPR 未知), 绝不静默用 1 兜底;
        /// 公式里的 Math.Max 只是除法字面防御, 分母 0 已在入口拒绝, 走不到。
        /// </summary>
        static bool TryComputeCpr(uint encIncrements, uint encRevolutions, uint gearNumerator, uint gearDenominator,
                                  out double countsPerOutputRev)
        {
            countsPerOutputRev = 0;
            if (encIncrements == 0 || encRevolutions == 0 || gearNumerator == 0 || gearDenominator == 0)
                return false;

            double perOutRev = ((double)encIncrements / Math.Max(encRevolutions, 1u)) * ((double)gearNumerator / Math.Max(gearDenominator, 1u));
            if (double.IsNaN(perOutRev) || double.IsInfinity(perOutRev) || perOutRev < 1 || perOutRev > 100000000)
                return false;

            countsPerOutputRev = perOutRev;
            return true;
        }

        /// <summary>
        /// PP 硬件限位策略: 只有用户显式要求时才写 0x2003=2 (忽略驱动器硬件限位)。
        /// 判据 = 命令行 --disable-hardware-limits, 或 exe 同目录 Ezi-SERVO2.pp.settings 内 DisableHardwareLimits=true。
        /// 文件缺失 / 解析失败 / 无法识别取值 → 一律按"不忽略"处理 (安全侧)。
        /// </summary>
        bool IsHardwareLimitDisableRequested()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], ARG_DISABLE_HW_LIMITS, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            string path = null;
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (string.IsNullOrEmpty(exeDir))
                    return false;
                path = Path.Combine(exeDir, PP_SETTINGS_FILE);
                if (!File.Exists(path))
                    return false;

                foreach (string rawLine in File.ReadAllLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (!string.Equals(key, PP_HW_LIMIT_KEY, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (bool.TryParse(value, out bool parsed))
                        return parsed;
                    if (value == "1") return true;
                    if (value == "0") return false;

                    Log($"[限位] {PP_SETTINGS_FILE} 内 {PP_HW_LIMIT_KEY} 取值无法识别 (\"{value}\"), 按安全默认保持硬件限位启用");
                    return false;
                }

                return false;
            }
            catch (Exception ex)
            {
                Log($"[限位] 读取 {path ?? PP_SETTINGS_FILE} 失败 ({ex.GetType().Name}: {ex.Message}), 按安全默认保持硬件限位启用");
                return false;
            }
        }

        /// <summary>
        /// SDO 写入并校验返回值: 任一失败即写 errorMsg (调用方中止连接)。
        /// 用于 0x1C32/0x1C33、0x10F1、0x2003、0x6081/0x6083/0x6084、0x6067、0x607A 等所有配置写入。
        /// </summary>
        bool WriteSdoRequired(
            DarraEtherCAT.Slave slave, string label,
            ushort index, byte subIndex, byte[] data, ref string errorMsg)
        {
            try
            {
                if (slave.CoE != null && slave.CoE.SDOWrite(index, subIndex, data))
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[SDO] {label} (0x{index:X4}:{subIndex:X2}) = {BitConverter.ToString(data)} 写入成功");
                    return true;
                }

                errorMsg = $"SDO 写入失败: {label} (0x{index:X4}:{subIndex:X2})，已中止连接";
            }
            catch (Exception ex)
            {
                errorMsg = $"SDO 写入异常: {label} (0x{index:X4}:{subIndex:X2}) {ex.GetType().Name}: {ex.Message}，已中止连接";
            }

            System.Diagnostics.Debug.WriteLine($"[SDO] {errorMsg}");
            return false;
        }

        /// <summary>
        /// 进 OP 后确认 WKC 实测满: expected = SDK 配置期固定真值 (不因劣化下调), actual = 总线实测。
        /// 连续 WKC_POST_OP_STABLE_POLLS 次 actual >= expected 才算通过; 超时未满 → errorMsg 并中止连接。
        /// </summary>
        bool WaitForFullWkcAfterOp(DarraEtherCAT m, CancellationToken ct, ref string errorMsg)
        {
            ushort expected = 0;
            ushort actual = 0;
            int stable = 0;
            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * WKC_POST_OP_TIMEOUT_MS / 1000);

            while (Stopwatch.GetTimestamp() < deadline)
            {
                if (ct.IsCancellationRequested)
                {
                    errorMsg = "已取消";
                    return false;
                }

                try
                {
                    expected = DarraEtherCAT.GetGroupExpectedWKC(m.MasterNumber, _wkcGroup);
                    actual = DarraEtherCAT.GetGroupActualWKC(m.MasterNumber, _wkcGroup);
                }
                catch (Exception ex)
                {
                    errorMsg = $"进 OP 后读取 WKC 失败: {ex.GetType().Name}: {ex.Message}";
                    return false;
                }

                _snapWkcExpected = expected;
                _snapWkcActual = actual;

                if (expected != 0 && actual >= expected)
                {
                    if (++stable >= WKC_POST_OP_STABLE_POLLS)
                        return true;
                }
                else
                {
                    stable = 0;
                }

                Thread.Sleep(20);
            }

            errorMsg = $"进 OP 后 WKC 未满: 期望 {expected} / 实际 {actual} (组 {_wkcGroup}, 连续达标 {stable}/{WKC_POST_OP_STABLE_POLLS})，已中止连接";
            return false;
        }

        /// <summary>本拍 WKC 是否满: expected 为固定真值, actual 如实读取; expected==0 视为组账不可用 (fail-closed)。</summary>
        bool IsWkcFull(DarraEtherCAT m, out ushort expected, out ushort actual)
        {
            expected = DarraEtherCAT.GetGroupExpectedWKC(m.MasterNumber, _wkcGroup);
            actual = DarraEtherCAT.GetGroupActualWKC(m.MasterNumber, _wkcGroup);
            return expected != 0 && actual >= expected;
        }

        /// <summary>锁存 WKC 不足: 记录期望/实际、停止运动 (控制字 0)、走已有状态栏报警。</summary>
        void LatchWkcFault(DarraEtherCAT m, ushort expected, ushort actual)
        {
            _snapWkcExpected = expected;
            _snapWkcActual = actual;

            if (!_wkcFaultLatched)
            {
                _wkcFaultLatched = true;
                DisableMotionOnFault();
                Log($"[WKC] 锁存: 期望 {expected} / 实际 {actual} — 从站响应不足, 控制字已强制 0x0000, 目标位置停止更新");
                System.Diagnostics.Debug.WriteLine($"[WKC] Latch expected={expected} actual={actual} group={_wkcGroup}");
            }

            ForceSafeControlWord(m);
        }

        /// <summary>锁存掉线: 输入过程映像已不可用 (掉站前最后一帧), 立即控制字 0 并停止更新目标位置。</summary>
        void LatchSlaveDataFault(DarraEtherCAT m, Exception ex)
        {
            if (!_slaveDataFaultLatched)
            {
                _slaveDataFaultLatched = true;
                DisableMotionOnFault();
                Log($"[掉线] 输入过程映像不可用 ({ex.GetType().Name}: {ex.Message}) — 控制字已强制 0x0000, 目标位置停止更新; " +
                    "恢复后按\"故障复位\"解除锁存");
                string stack = ex.StackTrace ?? "(无)";
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                System.Diagnostics.Debug.WriteLine($"[掉线] {ex.GetType().Name}: {ex.Message}\n{stack}");
            }

            ForceSafeControlWord(m);
        }

        /// <summary>通讯类故障一律去使能: 锁存解除后必须由操作员重新使能, 避免自动恢复运行。</summary>
        void DisableMotionOnFault()
        {
            servoEnabled = false;
            jogForward = false;
            jogReverse = false;
            triggerMove = false;
        }

        /// <summary>把 0x6040 控制字写成 0 (安全态)。输出过程映像是从站的影子帧, 掉站时仍然可写。</summary>
        void ForceSafeControlWord(DarraEtherCAT m)
        {
            try
            {
                if (isCSP)
                {
                    ref var output = ref m.Slaves[SLAVE_IDX].PDO.OutputsMapping<CSP_Output>();
                    output.ControlWord = 0;
                }
                else
                {
                    ref var output = ref m.Slaves[SLAVE_IDX].PDO.OutputsMapping<PP_Output>();
                    output.ControlWord = 0;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[安全] 写 0x6040=0 失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 故障复位时尝试解除通讯类锁存: 只有实测恢复 (从站在线 + 输入映像可用 + WKC 实测满) 才清,
        /// 任一不满足就保持锁存并把判据写进日志。
        /// </summary>
        void TryClearCommFaultLatches()
        {
            var m = master;
            if (m == null || (!_wkcFaultLatched && !_slaveDataFaultLatched))
                return;

            bool dataOk = false;
            bool wkcOk = false;
            ushort expected = 0;
            ushort actual = 0;

            try
            {
                dataOk = !m.Slaves[SLAVE_IDX].IsLost && m.Slaves[SLAVE_IDX].TryGetInputsPtr(out _, out _);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[故障复位] 从站在线判据异常: {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                wkcOk = IsWkcFull(m, out expected, out actual);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[故障复位] WKC 读取异常: {ex.GetType().Name}: {ex.Message}");
            }

            if (!dataOk || !wkcOk)
            {
                Log($"[故障复位] 锁存未解除: 从站在线/输入映像={dataOk}, WKC 期望 {expected} / 实际 {actual}");
                return;
            }

            _wkcFaultLatched = false;
            _wkcRecoveryLogged = false;
            _slaveDataFaultLatched = false;
            _wkcCheckCounter = 0;
            // 恢复后目标位置重新对齐当前实际位置, 避免解除瞬间跳到故障前的旧目标
            _cspTarget = snapActualPosition;
            desiredPosition = snapActualPosition;
            _ppState = 0;
            triggerMove = false;
            _pdoFirstCycle = true;
            Log($"[故障复位] 通讯锁存已解除 (WKC 期望 {expected} / 实际 {actual}), 需重新使能后运动");
        }

        // ==================== 连接 ====================

        // DENI 易错点: 按所选模式加载对应目录下 GUI 导出的 config.deni, 不可手工编辑。
        // 换现场拓扑须分别重新导出 CSP / PP 两份覆盖; 缺文件或 VID/PID/PDO 不符会进不了 OP。
        string GetDeniPath()
        {
            string mode = cboMode.SelectedIndex == 0 ? "CSP" : "PP";
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            return Path.Combine(exeDir, mode, "EtherCATRestore", "config.deni");
        }

        async void btnConnect_Click(object sender, EventArgs e)
        {
            isCSP = cboMode.SelectedIndex == 0;
            string deniPath = GetDeniPath();

            // 每次连接重建安全基线: 锁存清零, 位置单位按本次 SDO 实读结果重新确定 (不沿用上一次连接的 CPR)
            _wkcFaultLatched = false;
            _wkcRecoveryLogged = false;
            _slaveDataFaultLatched = false;
            _wkcCheckCounter = 0;
            _snapWkcExpected = 0;
            _snapWkcActual = 0;
            ApplyCprState(false, 0, CprSource.Unknown);
            _faultResetPhase = 0;

            if (!File.Exists(deniPath))
            {
                MessageBox.Show($"配置文件不存在: {deniPath}\n请确认编译输出目录包含导出代码", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 立即禁用连接按钮, 启用断开按钮 (允许用户在连接过程中取消)
            btnConnect.Enabled = false;
            btnDisconnect.Enabled = true;
            cboMode.Enabled = false;

            _connectCts = new CancellationTokenSource();
            var ct = _connectCts.Token;
            int ppProfileVelocity = (int)numPP_ProfileVelocity.Value;

            Log($"正在初始化主站 ({(isCSP ? "CSP" : "PP")} 模式)...");

            // 在后台线程执行所有耗时的 DLL 操作, 保持 UI 响应
            DarraEtherCAT newMaster = null;
            string errorMsg = null;
            bool success = await Task.Run<bool>(() =>
            {
                try
                {
                    // 构建主站
                    var buildResult = new DarraEtherCAT()
                        .SetENI(deniPath)
                        .EnableAutoStartup()
                        .Build();

                    if (!buildResult.Success)
                    {
                        errorMsg = $"主站初始化失败: {buildResult.Message}";
                        try { buildResult.Master?.Close(); } catch (Exception cex) { System.Diagnostics.Debug.WriteLine($"[Connect] 失败清理 Master.Close 异常: {cex.GetType().Name}: {cex.Message}"); }
                        return false;
                    }

                    newMaster = buildResult.Master;
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    // 状态转换: Init → PreOp → SafeOp → OP
                    if (!newMaster.SetState(EcState.PreOp)) { errorMsg = "PreOp 状态转换失败"; return false; }
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    var slave = newMaster.Slaves[SLAVE_IDX];

                    // 位置单位: 三级降级 (第1级 SDO 实读 CiA402 → 厂商 0x200C, 第2级 ezi_axis.json 手动配置,
                    // 第3级 未知)。Ezi-SERVO2 的 ESI 内没有 0x608F/0x6091, 实机上第1级走厂商 0x200C。
                    if (ResolveCountsPerRev(slave, out double countsPerRev, out CprSource cprSource, out string cprDetail))
                    {
                        ApplyCprState(true, countsPerRev, cprSource);
                        System.Diagnostics.Debug.WriteLine($"[CPR] {CprSourceText(cprSource)}: {cprDetail}");
                    }
                    else
                    {
                        ApplyCprState(false, 0, CprSource.Unknown);
                        System.Diagnostics.Debug.WriteLine($"[CPR] 未知: {cprDetail}");
                    }

                    if (isCSP)
                    {
                        // CSP 模式必须启用 DC Sync Event (手册 Section 4.4)
                        // 不启用 DC 则驱动器报 E-073 SynchronizationType Error
                        if (!slave.ConfigureDC(1000000)) // Sync0 = 1ms, 匹配 CycleTime
                        {
                            errorMsg = slave.HasDC
                                ? "CSP 模式 ConfigureDC(Sync0=1 ms) 失败，已中止连接"
                                : "从站不支持 DC，CSP 模式无法启用 DC Sync0 (驱动器会报 E-073)，已中止连接";
                            return false;
                        }
                        System.Diagnostics.Debug.WriteLine("[CSP] DC Sync0 已启用 (1ms)");

                        // 非 Offload 模式在 1ms 周期下容易丢帧, 需要提高容错
                        if (slave.CoE == null)
                        {
                            errorMsg = "驱动器 CoE (邮箱) 不可用，无法写入 CSP 同步参数 0x10F1，已中止连接";
                            return false;
                        }

                        // 0x10F1:02 Sync Error Counter Limit (默认12, +3/-1 → 连续丢4帧触发 7500h)
                        // 设为 uint16 最大值, 允许最大容忍
                        if (!WriteSdoRequired(slave, "SyncErrorCounterLimit",
                                0x10F1, 2, BitConverter.GetBytes((ushort)65535), ref errorMsg))
                            return false;
                        System.Diagnostics.Debug.WriteLine("[CSP] SyncErrorCounterLimit(0x10F1:02) = 65535");
                    }
                    else
                    {
                        // PP 模式: Free Run 同步 (不使用 DC Sync0)
                        // 驱动器使用内部定时器驱动轨迹生成器, 不依赖主站实时性
                        if (slave.CoE != null)
                        {
                            // Free Run 同步: SM2/SM3 SyncType = 0x0000
                            if (!WriteSdoRequired(slave, "SM2 SyncType",
                                    0x1C32, 1, BitConverter.GetBytes((ushort)0x0000), ref errorMsg))
                                return false;
                            if (!WriteSdoRequired(slave, "SM3 SyncType",
                                    0x1C33, 1, BitConverter.GetBytes((ushort)0x0000), ref errorMsg))
                                return false;

                            // 同步误差容限 (非实时主站)
                            if (!WriteSdoRequired(slave, "SyncErrorCounterLimit",
                                    0x10F1, 2, BitConverter.GetBytes((ushort)65535), ref errorMsg))
                                return false;

                            // 硬件限位: 默认保留驱动器硬件限位输入, 只有用户显式要求时才写 0x2003=2 (忽略)。
                            // 无物理限位开关时 0x60FD 可能误报激活导致 PP 拒绝运动 —— 这是要用户自己确认的现场条件,
                            // 不能由示例程序在台架/实机上无条件关闭硬件安全输入。
                            if (IsHardwareLimitDisableRequested())
                            {
                                if (!WriteSdoRequired(slave, "忽略硬件限位",
                                        0x2003, 0, new byte[] { 2 }, ref errorMsg))
                                    return false;
                                Log("[限位] 已禁用驱动器硬件限位，仅依赖软件限位 (0x2003=2)");
                                System.Diagnostics.Debug.WriteLine("[PP] 0x2003=2 已写入: 忽略硬件限位");
                            }
                            else
                            {
                                Log($"[限位] 驱动器硬件限位保持启用 (默认不写 0x2003)。如需禁用: 命令行 {ARG_DISABLE_HW_LIMITS}, " +
                                    $"或在 exe 同目录 {PP_SETTINGS_FILE} 内写 {PP_HW_LIMIT_KEY}=true");
                                System.Diagnostics.Debug.WriteLine("[PP] 0x2003 未写入: 硬件限位保持启用");
                            }

                            // 轮廓参数
                            if (!WriteSdoRequired(slave, "ProfileVelocity",
                                    0x6081, 0, BitConverter.GetBytes((uint)ppProfileVelocity), ref errorMsg))
                                return false;

                            // 加速度 / 减速度: 只在该对象可读且值为 0 时补默认值;
                            // 读失败 (SDO abort / 不支持) 时不臆造参数, 保留驱动器原值并留日志。
                            byte[] v6083 = slave.CoE.SDORead(0x6083, 0);
                            byte[] v6084 = slave.CoE.SDORead(0x6084, 0);
                            if (v6083 != null && v6083.Length >= 4)
                            {
                                if (BitConverter.ToUInt32(v6083, 0) == 0 &&
                                    !WriteSdoRequired(slave, "ProfileAcceleration",
                                        0x6083, 0, BitConverter.GetBytes((uint)500000), ref errorMsg))
                                    return false;
                            }
                            else
                            {
                                Log("[PP] 0x6083 读取失败: 不写加速度默认值, 保留驱动器原值");
                            }

                            if (v6084 != null && v6084.Length >= 4)
                            {
                                if (BitConverter.ToUInt32(v6084, 0) == 0 &&
                                    !WriteSdoRequired(slave, "ProfileDeceleration",
                                        0x6084, 0, BitConverter.GetBytes((uint)500000), ref errorMsg))
                                    return false;
                            }
                            else
                            {
                                Log("[PP] 0x6084 读取失败: 不写减速度默认值, 保留驱动器原值");
                            }

                            // 定位容差 (默认0=精确到达, 设为10留容差)
                            if (!WriteSdoRequired(slave, "PositionWindow",
                                    0x6067, 0, BitConverter.GetBytes((uint)10), ref errorMsg))
                                return false;

                            // 预写目标位置 = 当前位置 (读不到当前位置就不能预置, 否则可能预置成 0 造成使能跳变)
                            byte[] v6064 = slave.CoE.SDORead(0x6064, 0);
                            if (v6064 == null || v6064.Length < 4)
                            {
                                errorMsg = "读取当前位置 0x6064 失败，无法预置 PP 目标位置，已中止连接";
                                return false;
                            }
                            int curPos = BitConverter.ToInt32(v6064, 0);
                            if (!WriteSdoRequired(slave, "TargetPosition 预置",
                                    0x607A, 0, BitConverter.GetBytes(curPos), ref errorMsg))
                                return false;
                        }
                        else
                        {
                            errorMsg = "驱动器 CoE (邮箱) 不可用，无法写入 PP 同步 / 轮廓参数，已中止连接";
                            return false;
                        }
                    }

                    if (!newMaster.SetState(EcState.SafeOp)) { errorMsg = "SafeOp 状态转换失败"; return false; }
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    // PDO 初始化 (SafeOp 后, OP 前)
                    if (isCSP)
                    {
                        ref readonly var input = ref newMaster.Slaves[SLAVE_IDX].PDO.InputsMapping<CSP_Input>();
                        ref var output = ref newMaster.Slaves[SLAVE_IDX].PDO.OutputsMapping<CSP_Output>();
                        output.TargetPosition = input.PositionActualValue;
                    }
                    else
                    {
                        ref readonly var input = ref newMaster.Slaves[SLAVE_IDX].PDO.InputsMapping<PP_Input>();
                        ref var output = ref newMaster.Slaves[SLAVE_IDX].PDO.OutputsMapping<PP_Output>();
                        output.ModesOfOperation = 1;
                        output.TargetPosition = input.PositionActualValue;
                        output.ProfileVelocity = (uint)ppProfileVelocity;
                    }

                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    if (!newMaster.SetState(EcState.OP)) { errorMsg = "OP 状态转换失败"; return false; }

                    // 进 OP 后必须实测 WKC 满才允许说"已连接": expected 是 SDK 配置期固定真值,
                    // 从站掉线 / 少站时 actual 会低于 expected, 这里如实报错并中止, 绝不下调期望值。
                    _wkcGroup = newMaster.Slaves[SLAVE_IDX].Group;
                    if (_wkcGroup == 0)
                        _wkcGroup = WKC_GROUP_FALLBACK;
                    if (!WaitForFullWkcAfterOp(newMaster, ct, ref errorMsg))
                        return false;
                    Log($"[WKC] 进 OP 后 WKC 实测满: 期望 {_snapWkcExpected} / 实际 {_snapWkcActual} (组 {_wkcGroup})");

                    // PP: 设置 PDO 输出初始值
                    if (!isCSP)
                    {
                        ref var tOut = ref newMaster.Slaves[SLAVE_IDX].PDO.OutputsMapping<PP_Output>();
                        ref readonly var tIn = ref newMaster.Slaves[SLAVE_IDX].PDO.InputsMapping<PP_Input>();
                        tOut.ControlWord = 0;
                        tOut.ModesOfOperation = 1;
                        tOut.TargetPosition = tIn.PositionActualValue;
                        tOut.ProfileVelocity = (uint)ppProfileVelocity;
                        System.Diagnostics.Debug.WriteLine($"[PP] PDO输出初始化: TP={tOut.TargetPosition} PV={tOut.ProfileVelocity}");
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    errorMsg = ex.Message;
                    return false;
                }
            });

            // 回到 UI 线程
            if (!success || ct.IsCancellationRequested)
            {
                Log(errorMsg ?? "已取消");
                if (newMaster != null)
                {
                    // 后台清理, 不阻塞 UI
                    var cleanup = newMaster;
                    newMaster = null;
                    _ = Task.Run(() => { try { cleanup.Close(); } catch (Exception cex) { System.Diagnostics.Debug.WriteLine($"[Connect] 后台清理 cleanup.Close 异常: {cex.GetType().Name}: {cex.Message}"); } });
                }
                // 恢复 UI (仅当 Disconnect 没有先执行时)
                if (master == null)
                {
                    btnConnect.Enabled = true;
                    btnDisconnect.Enabled = false;
                    cboMode.Enabled = true;
                }
                return;
            }

            master = newMaster;
            desiredPosition = isCSP
                ? master.Slaves[SLAVE_IDX].PDO.InputsMapping<CSP_Input>().PositionActualValue
                : master.Slaves[SLAVE_IDX].PDO.InputsMapping<PP_Input>().PositionActualValue;

            RegisterEvents();
            DarraEtherCAT.Logs.SetFilter(LogCategory.Error, LogCategory.Warning, LogCategory.Message);
            _processedLogCount = DarraEtherCAT.Logs.Count; // SetFilter 之后取 Count, 避免过滤变化导致重复
            DarraEtherCAT.Logs.Updated += OnLogUpdated;

            isRunning = true;
            _pdoFirstCycle = true;
            master.Events.ProcessDataCyclicSync += OnPdoCycle;
            new Thread(StatusUpdateLoop) { IsBackground = true }.Start();

            grpCSP.Enabled = isCSP;
            grpPP.Enabled = !isCSP;
            lblStatus.Text = $"已连接 ({(isCSP ? "CSP" : "PP")})";
            lblStatus.ForeColor = System.Drawing.Color.Green;
            // 位置单位状态挂在已有的速度换算标签上 (不新增控件): CPR 未知时明确提示角度运动已禁用
            lblCSP_SpeedCalc.Text = $"步/周期 (= {(int)numCSP_StepPerCycle.Value * 1000} 脉冲/秒) | {_cprLabel}";

            Log("连接成功, 可以开始控制电机");
            Log(HasCountsPerRev
                ? $"[位置单位] 角度运动可用: {_cprLabel}"
                : $"[位置单位] CPR 未知，角度运动已禁用 (仅允许 counts 运动: 点动 / 回零); " +
                  $"请填写 {AXIS_CONFIG_FILE} 的 {AXIS_CONFIG_KEY} 或改用 counts 运动");
        }

        // ==================== 事件 ====================

        void RegisterEvents()
        {
            master.Events.StateChanged += (s, ev) =>
                Log($"[状态] 主站: {ev.OldState} -> {ev.NewState}");
            master.Events.SlaveStateChanged += (mi, si, os, ns) =>
                Log($"[状态] 从站{si}: {os} -> {ns}");
            master.Events.EmergencyEventDetailed += (s, e) =>
                Log($"[紧急] 从站{e.SlaveIndex} 错误码: 0x{e.ErrorCode:X4}");
            master.Events.SlaveOffline += (si) =>
                Log($"[离线] 从站{si} 已断开");
            master.Events.SlaveOnline += (si) =>
                Log($"[上线] 从站{si} 已恢复");
            master.Events.PDOFrameLoss += (mi, grp, con, tot) =>
                Log($"[丢帧] 组{grp} 连续: {con}, 累计: {tot}");
        }

        void OnLogUpdated()
        {
            try
            {
                var logs = DarraEtherCAT.Logs;
                int total = logs.Count;
                if (_processedLogCount > total)
                    _processedLogCount = 0; // 日志被清空/截断
                for (int i = _processedLogCount; i < total; i++)
                    Log($"[DLL] {logs[i]}");
                _processedLogCount = total;
            }
            catch (Exception ex)
            {
                // 日志回调本身不能再抛, 否则会污染调用方; 仅写 Debug 输出便于排查
                System.Diagnostics.Debug.WriteLine($"[OnLogUpdated] 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ==================== PDO 控制线程 ====================

        // PDO 周期回调: SDK 实时线程每个总线周期 (1ms) 调用一次, 替代原自旋线程
        // ⚠ 必须快返回 + 包 try/catch, 异常绝不能逃逸到 SDK 的 RT 线程
        void OnPdoCycle(ushort mi)
        {
            DarraEtherCAT m = master;
            if (m == null || !isRunning) return;

            try
            {
                RefreshWkcHealth(m);
                if (isCSP) CspCycle(m); else PpCycle(m);
            }
            catch (PdoInputStaleException ex)
            {
                // 掉站: 输入映像保留的是掉站前最后一帧, 不能当当前值用。
                // 锁存 + 0x6040=0 + UI 报警, 目标位置停止更新。
                LatchSlaveDataFault(m, ex);
            }
            catch (ObjectDisposedException ex)
            {
                // Close/Dispose 与回调的竞态: 属于正常关闭路径, 只留痕不报警
                System.Diagnostics.Debug.WriteLine($"[PDO] 周期回调遇到已释放对象: {ex.Message}");
            }
            catch (InvalidOperationException ex)
            {
                // "PDO 输入映像不可用" 等: 同样按通讯故障锁存, 绝不继续用旧帧驱动电机
                LatchSlaveDataFault(m, ex);
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? "(无)";
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                System.Diagnostics.Debug.WriteLine($"[PDO] 周期回调异常: {ex.GetType().Name}: {ex.Message}\n{stack}");
            }
        }

        /// <summary>
        /// 运行中 WKC 复校: 每 100 个总线周期 (≈100 ms) 读一次组账
        /// (expected = SDK 配置期固定真值 / actual = 总线实测, 期望值永不下调)。
        /// 不满 → 锁存 + 控制字 0 + UI 报警; 恢复后仍保持锁存, 由"故障复位"实测确认后解除。
        /// </summary>
        void RefreshWkcHealth(DarraEtherCAT m)
        {
            if (++_wkcCheckCounter < WKC_CHECK_INTERVAL_CYCLES)
                return;
            _wkcCheckCounter = 0;

            ushort expected;
            ushort actual;
            bool full;
            try
            {
                full = IsWkcFull(m, out expected, out actual);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WKC] 读取组账异常: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            _snapWkcExpected = expected;
            _snapWkcActual = actual;

            if (!full)
            {
                LatchWkcFault(m, expected, actual);
                return;
            }

            if (_wkcFaultLatched && !_wkcRecoveryLogged)
            {
                _wkcRecoveryLogged = true;
                Log($"[WKC] 已恢复 (期望 {expected} / 实际 {actual}); 锁存保持, 按\"故障复位\"解除");
            }
        }

        // CSP (周期同步位置) 单拍控制: 由 OnPdoCycle 每个总线周期 (1ms) 调用一次
        void CspCycle(DarraEtherCAT m)
        {
            // 通讯故障锁存期间: 0x6040 强制 0, 目标位置停止更新 (不把最后一个目标继续下发)。
            // 必须先于输入映射判断: 掉站时 InputsMapping 每拍都抛 PdoInputStaleException,
            // 拿异常当常态处理会在 1ms 实时线程上每周期抛/接一次异常。
            // 输出区是主站自己的影子帧, 从站离线仍可写 (见 SDK TryGetInputsPtr 注释)。
            if (_slaveDataFaultLatched || _wkcFaultLatched)
            {
                ForceSafeControlWord(m);
                return;
            }

            ref readonly var input = ref m.Slaves[SLAVE_IDX].PDO.InputsMapping<CSP_Input>();
            ref var output = ref m.Slaves[SLAVE_IDX].PDO.OutputsMapping<CSP_Output>();

            // 首拍初始化目标为当前实际位置
            if (_pdoFirstCycle) { _cspTarget = input.PositionActualValue; _pdoFirstCycle = false; }

            ushort sw = input.StatusWord;
            ushort cw = 0;
            string branch = "";

            // 故障复位 = bit7 上升沿且 bit2=1 (SDK CiA402: 禁止单独写 0x0080, bit2 低有效会顺带 QuickStop)。
            // 分两拍下发: 本拍低相位 0x0006, 下一拍高相位 0x0086, 形成 bit7 上升沿。
            if (faultReset) { cw = 0x0006; _faultResetPhase = 1; faultReset = false; branch = "FaultResetLow"; }
            else if (_faultResetPhase == 1) { cw = 0x0086; _faultResetPhase = 0; branch = "FaultResetHigh"; }
            else if (IsFault(sw)) { branch = "Fault"; }
            else if (!servoEnabled)
            {
                _cspTarget = input.PositionActualValue;
                desiredPosition = _cspTarget;
                branch = "Disabled";
            }
            else if ((sw & 0x4F) == 0x00)
            {
                // NotReadyToSwitchOn: 等待驱动器内部初始化完成 (自动转换到 SwitchOnDisabled)
                branch = "NotReadyToSwitchOn(等待)";
            }
            else if (IsSwitchOnDisabled(sw))
            {
                cw = 0x06;
                _cspTarget = input.PositionActualValue;
                desiredPosition = _cspTarget;
                branch = "SwitchOnDisabled->Shutdown";
            }
            else if (IsReadyToSwitchOn(sw))
            {
                cw = 0x07;
                _cspTarget = input.PositionActualValue;
                output.TargetPosition = _cspTarget;
                branch = "ReadyToSwitchOn->SwitchOn";
            }
            else if (IsSwitchedOn(sw))
            {
                _cspTarget = input.PositionActualValue;
                output.TargetPosition = _cspTarget;
                cw = 0x0F;
                branch = "SwitchedOn->EnableOp";
            }
            else if (IsOperationEnabled(sw))
            {
                int step = GetCSPStepPerCycle();

                // 点动
                if (jogForward) desiredPosition = _cspTarget + step;
                else if (jogReverse) desiredPosition = _cspTarget - step;

                // 位置插值
                int diff = desiredPosition - _cspTarget;
                if (Math.Abs(diff) > step)
                    _cspTarget += Math.Sign(diff) * step;
                else
                    _cspTarget = desiredPosition;

                output.TargetPosition = _cspTarget;
                cw = 0x0F;
                branch = "OpEnabled";
            }
            else { branch = $"Unknown(sw=0x{sw:X4})"; }

            output.ControlWord = cw;

            // 状态变化时输出
            string curState = ParseDriveState(sw);
            if (curState != _cspLastState || cw != _cspLastCW)
            {
                System.Diagnostics.Debug.WriteLine($"[CSP] 状态={curState} sw=0x{sw:X4} cw=0x{cw:X4} branch={branch} " +
                    $"actPos={input.PositionActualValue} targetPos={output.TargetPosition} err=0x{input.ErrorCode:X4}");
                _cspLastState = curState;
                _cspLastCW = cw;
            }

            // 每500ms输出一次周期状态
            if (++_cspPeriodicCount >= 500)
            {
                _cspPeriodicCount = 0;
                System.Diagnostics.Debug.WriteLine($"[CSP] 周期: 状态={curState} sw=0x{sw:X4} cw=0x{cw:X4} " +
                    $"actPos={input.PositionActualValue} targetPos={output.TargetPosition} desired={desiredPosition}");
            }

            UpdateSnapshot(sw, input.PositionActualValue, _cspTarget, 0, input.ErrorCode);
        }

        // PP (轮廓位置) 单拍控制: 由 OnPdoCycle 每个总线周期 (1ms) 调用一次
        void PpCycle(DarraEtherCAT m)
        {
            // 通讯故障锁存期间: 0x6040 强制 0, 目标位置 / 轮廓速度停止更新。
            // 同 CSP: 先判锁存再取输入映射, 避免掉站期间每拍抛 PdoInputStaleException。
            if (_slaveDataFaultLatched || _wkcFaultLatched)
            {
                ForceSafeControlWord(m);
                return;
            }

            ref readonly var input = ref m.Slaves[SLAVE_IDX].PDO.InputsMapping<PP_Input>();
            ref var output = ref m.Slaves[SLAVE_IDX].PDO.OutputsMapping<PP_Output>();

            // PP 状态机 (绝对模式, Free Run)
            // 0=Idle, 1=PrepareTarget, 2=NewSetpoint(bit4=1), 3=ClearBit4, 4=WaitTarget
            ushort sw = input.StatusWord;
            ushort cw = 0;
            int profVel = GetPPProfileVelocity();
            output.ProfileVelocity = (uint)profVel;
            output.ModesOfOperation = 1;

            // 故障复位同 CSP: 低相位 0x0006 → 高相位 0x0086 (bit7 上升沿 + bit2=1), 不写 0x0080。
            if (faultReset) { cw = 0x0006; _faultResetPhase = 1; _ppState = 0; faultReset = false; }
            else if (_faultResetPhase == 1) { cw = 0x0086; _faultResetPhase = 0; _ppState = 0; }
            else if (IsFault(sw)) { _ppState = 0; }
            else if (!servoEnabled) { _ppState = 0; }
            else if ((sw & 0x4F) == 0x00) { }
            else if (IsSwitchOnDisabled(sw)) { cw = 0x06; }
            else if (IsReadyToSwitchOn(sw)) { cw = 0x07; }
            else if (IsSwitchedOn(sw)) { cw = 0x0F; }
            else if (IsOperationEnabled(sw))
            {
                bool targetReached = (sw & 0x0400) != 0;
                bool setPointAck = (sw & 0x1000) != 0;

                // 点动
                if ((jogForward || jogReverse) && _ppState == 0 && targetReached)
                {
                    int jogStep = Math.Max(1, profVel / 10);
                    desiredPosition = input.PositionActualValue + (jogForward ? jogStep : -jogStep);
                    triggerMove = true;
                }

                switch (_ppState)
                {
                    case 0: // Idle
                        cw = 0x0F;
                        output.TargetPosition = input.PositionActualValue;
                        if (triggerMove)
                        {
                            output.TargetPosition = desiredPosition;
                            _ppState = 1;
                            _ppMotionCycles = 0;
                        }
                        break;

                    case 1: // PrepareTarget: 等待数周期确保 TP 到达驱动器
                        cw = 0x0F;
                        output.TargetPosition = desiredPosition;
                        if (++_ppMotionCycles >= 10) { _ppState = 2; _ppMotionCycles = 0; }
                        break;

                    case 2: // NewSetpoint: CW bit4=1, 等待 bit12=1
                        cw = 0x1F;
                        output.TargetPosition = desiredPosition;
                        _ppMotionCycles++;
                        if (setPointAck) { _ppState = 3; _ppMotionCycles = 0; }
                        else if (_ppMotionCycles >= 3000) { _ppState = 0; triggerMove = false; }
                        break;

                    case 3: // ClearBit4: 等待 bit12=0
                        cw = 0x0F;
                        _ppMotionCycles++;
                        if (!setPointAck) { _ppState = 4; _ppMotionCycles = 0; }
                        else if (_ppMotionCycles >= 500) { _ppState = 0; triggerMove = false; }
                        break;

                    case 4: // WaitTarget: 等待 bit10=1
                        cw = 0x0F;
                        _ppMotionCycles++;
                        if (targetReached) { _ppState = 0; triggerMove = false; }
                        break;

                    default: cw = 0x0F; break;
                }
            }

            output.ControlWord = cw;

            // 状态变化日志
            string curState = ParseDriveState(sw);
            if (curState != _ppLastState || cw != _ppLastCW)
            {
                System.Diagnostics.Debug.WriteLine($"[PP] {curState} sw=0x{sw:X4} cw=0x{cw:X4} " +
                    $"pos={input.PositionActualValue} target={output.TargetPosition} ppState={_ppState}");
                _ppLastState = curState;
                _ppLastCW = cw;
            }

            UpdateSnapshot(sw, input.PositionActualValue, desiredPosition, input.VelocityActualValue, input.ErrorCode);
        }

        void UpdateSnapshot(ushort sw, int pos, int target, int vel, ushort err)
        {
            snapStatusWord = sw;
            snapActualPosition = pos;
            snapTargetPosition = target;
            snapActualVelocity = vel;
            snapErrorCode = err;
            snapDriveState = ParseDriveState(sw);
        }

        // 读取缓存值, 不访问 UI 控件 (PDO 线程安全)
        int GetCSPStepPerCycle() => Math.Max(1, _cachedCSPStep);
        int GetPPProfileVelocity() => Math.Max(1, _cachedPPVelocity);

        // ==================== UI 刷新 ====================

        void StatusUpdateLoop()
        {
            while (isRunning)
            {
                try
                {
                    var state = snapDriveState;
                    var sw = snapStatusWord;
                    var pos = snapActualPosition;
                    var target = snapTargetPosition;
                    var vel = snapActualVelocity;
                    var err = snapErrorCode;
                    bool cprKnown = _countsPerRevKnown;
                    double countsPerRev = _countsPerRev;
                    double posDeg = cprKnown ? pos * 360.0 / countsPerRev : 0;
                    double targetDeg = cprKnown ? target * 360.0 / countsPerRev : 0;
                    bool reached = (sw & 0x0400) != 0;

                    // 报警走已有状态栏 / 日志路径 (不新增控件)
                    bool dataFault = _slaveDataFaultLatched;
                    bool wkcFault = _wkcFaultLatched;
                    ushort wkcExpected = _snapWkcExpected;
                    ushort wkcActual = _snapWkcActual;
                    string modeText = isCSP ? "CSP" : "PP";

                    Invoke(new Action(() =>
                    {
                        lblDriveState.Text = state + (reached ? " [到位]" : "");
                        lblStatusWord.Text = $"0x{sw:X4}";
                        // 掉线时快照不再刷新: 明确标出这是最后一帧, 不让冻结值冒充当前值
                        string posText = cprKnown
                            ? $"{posDeg:F2}\u00B0 ({pos})"
                            : $"{pos} counts (CPR 未知)";
                        if (dataFault)
                            posText += " [离线, 最后值]";
                        lblActualPosition.Text = posText;
                        lblTargetPositionDisplay.Text = cprKnown
                            ? $"{targetDeg:F2}\u00B0 ({target})"
                            : $"{target} counts (CPR 未知)";
                        lblActualVelocity.Text = $"{vel}";
                        lblErrorCode.Text = $"0x{err:X4}";

                        if (dataFault)
                        {
                            lblStatus.Text = "从站离线 — 已锁存, 控制字=0";
                            lblStatus.ForeColor = System.Drawing.Color.Red;
                        }
                        else if (wkcFault)
                        {
                            lblStatus.Text = $"WKC 不足 — 已锁存 (期望 {wkcExpected} / 实际 {wkcActual}), 控制字=0";
                            lblStatus.ForeColor = System.Drawing.Color.Red;
                        }
                        else
                        {
                            lblStatus.Text = $"已连接 ({modeText})";
                            lblStatus.ForeColor = System.Drawing.Color.Green;
                        }
                    }));
                }
                catch (ObjectDisposedException) { /* 表单已关闭, 正常退出路径 */ }
                catch (InvalidOperationException) { /* 句柄已销毁/未创建, 正常退出路径 */ }
                catch (Exception ex)
                {
                    // 未预期异常仅写 Debug, 避免后台线程崩溃影响 UI
                    System.Diagnostics.Debug.WriteLine($"[StatusUpdateLoop] 异常: {ex.GetType().Name}: {ex.Message}");
                }
                Thread.Sleep(50);
            }
        }

        // ==================== 运动控制 (共享事件) ====================

        void btnEnable_Click(object sender, EventArgs e)
        {
            // 通讯故障锁存期间不允许使能, 避免操作员以为已恢复 (周期内控制字仍被强制 0)
            if (_slaveDataFaultLatched || _wkcFaultLatched)
            {
                Log("通讯故障锁存中: 请先确认从站在线 / WKC 正常, 再按\"故障复位\"解除锁存");
                return;
            }

            servoEnabled = true;
            Log("使能中...");
            System.Diagnostics.Debug.WriteLine($"[UI] 使能 servoEnabled=true");
        }
        void btnDisable_Click(object sender, EventArgs e) { servoEnabled = false; Log("已去使能"); System.Diagnostics.Debug.WriteLine($"[UI] 去使能 servoEnabled=false"); }
        void btnFaultReset_Click(object sender, EventArgs e)
        {
            faultReset = true;
            Log("故障复位");
            System.Diagnostics.Debug.WriteLine($"[UI] 故障复位");
            // 通讯类锁存 (掉线 / WKC 不足) 只有实测恢复才清, 不因按下按钮就假装好了
            TryClearCommFaultLatches();
        }

        void btnAbsMove_Click(object sender, EventArgs e)
        {
            var num = isCSP ? numCSP_AbsPosition : numPP_AbsPosition;
            // CPR 未知时拒绝角度运动 (绝不用猜的每转脉冲数驱动电机); 点动 / 回零仍按 counts 可用
            if (!TryConvertDegreesToCounts(num.Value, "绝对运动", out int pulses, out string error))
            {
                Log(error);
                System.Diagnostics.Debug.WriteLine($"[UI] 绝对运动被拒绝: {error}");
                return;
            }

            desiredPosition = pulses;
            triggerMove = true;
            Log($"绝对运动: {num.Value}度 ({pulses} counts)");
            System.Diagnostics.Debug.WriteLine($"[UI] 绝对运动: desired={pulses} snapActPos={snapActualPosition}");
        }

        void btnRelMove_Click(object sender, EventArgs e)
        {
            var num = isCSP ? numCSP_RelDistance : numPP_RelDistance;
            // CPR 未知时拒绝角度运动 (绝不用猜的每转脉冲数驱动电机); 点动 / 回零仍按 counts 可用
            if (!TryConvertDegreesToCounts(num.Value, "相对运动", out int pulses, out string error))
            {
                Log(error);
                System.Diagnostics.Debug.WriteLine($"[UI] 相对运动被拒绝: {error}");
                return;
            }

            desiredPosition = snapActualPosition + pulses;
            triggerMove = true;
            Log($"相对运动: {num.Value}度 ({pulses} counts)");
            System.Diagnostics.Debug.WriteLine($"[UI] 相对运动: desired={desiredPosition} snapActPos={snapActualPosition} delta={pulses}");
        }

        void btnHome_Click(object sender, EventArgs e)
        {
            desiredPosition = 0;
            triggerMove = true;
            Log("回零");
            System.Diagnostics.Debug.WriteLine($"[UI] 回零: desired=0 snapActPos={snapActualPosition}");
        }

        void btnJogForward_MouseDown(object sender, MouseEventArgs e) { jogForward = true; }
        void btnJogForward_MouseUp(object sender, MouseEventArgs e) { jogForward = false; }
        void btnJogReverse_MouseDown(object sender, MouseEventArgs e) { jogReverse = true; }
        void btnJogReverse_MouseUp(object sender, MouseEventArgs e) { jogReverse = false; }

        // ==================== 断开 ====================

        void btnDisconnect_Click(object sender, EventArgs e) { Disconnect(); }

        void Disconnect()
        {
            Console.WriteLine("[Disconnect] 开始断开连接...");

            // 取消正在进行的连接操作 (CTS 可能已 Disposed, 忽略)
            try { _connectCts?.Cancel(); } catch (ObjectDisposedException) { /* CTS 已 Disposed, 正常 */ } catch (Exception ex) { Console.WriteLine($"[Disconnect] CTS Cancel 异常: {ex.GetType().Name}: {ex.Message}"); }

            servoEnabled = false;
            jogForward = false;
            jogReverse = false;
            triggerMove = false;
            faultReset = false;
            desiredPosition = 0;
            isRunning = false;

            // 断开即清锁存与位置单位基线: 下一次连接按新拓扑 / 新驱动参数重新 SDO 实读 CPR
            _wkcFaultLatched = false;
            _wkcRecoveryLogged = false;
            _slaveDataFaultLatched = false;
            _wkcCheckCounter = 0;
            _snapWkcExpected = 0;
            _snapWkcActual = 0;
            ApplyCprState(false, 0, CprSource.Unknown);
            _faultResetPhase = 0;

            // 退订 PDO 周期回调, 防 UAF (回调持有 master 引用)
            try { if (master != null) master.Events.ProcessDataCyclicSync -= OnPdoCycle; } catch { }

            // 取消事件订阅, 防止断开后继续触发
            try { DarraEtherCAT.Logs.Updated -= OnLogUpdated; } catch (Exception ex) { Console.WriteLine($"[Disconnect] 取消日志订阅异常: {ex.GetType().Name}: {ex.Message}"); }

            // 等待 PDO 控制线程退出循环 (循环周期 1ms, 等 20ms 足够)
            Thread.Sleep(20);

            // 先中断 DLL 层阻塞 (直接 P/Invoke, 不走 RunOnDllThread 队列)
            try { DarraEtherCAT.Abort(); } catch (Exception ex) { Console.WriteLine($"[Disconnect] Abort 异常: {ex.GetType().Name}: {ex.Message}"); }

            var m = master;
            master = null;

            if (m != null)
            {
                // 后台执行 Close, 不阻塞 UI 线程
                Console.WriteLine("[Disconnect] 后台关闭主站...");
                Task.Run(() =>
                {
                    try { m.Close(); }
                    catch (Exception ex) { Console.WriteLine($"[Disconnect] Close异常: {ex.Message}"); }
                    Console.WriteLine("[Disconnect] 主站关闭完成");
                });
            }

            btnConnect.Enabled = true;
            btnDisconnect.Enabled = false;
            cboMode.Enabled = true;
            grpCSP.Enabled = false;
            grpPP.Enabled = false;
            lblStatus.Text = "未连接";
            lblStatus.ForeColor = System.Drawing.Color.Gray;
            lblDriveState.Text = "---";
            lblStatusWord.Text = "0x0000";
            lblActualPosition.Text = "0.00\u00B0";
            lblTargetPositionDisplay.Text = "0.00\u00B0";
            lblActualVelocity.Text = "0";
            lblErrorCode.Text = "0x0000";
            lblCSP_SpeedCalc.Text = $"步/周期 (= {(int)numCSP_StepPerCycle.Value * 1000} 脉冲/秒) | {_cprLabel}";

            Log("已断开连接");
        }

        // ==================== 日志 ====================

        void Log(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            System.Diagnostics.Debug.WriteLine(line);
            if (_logQueue.Count < LOG_QUEUE_CAP)
                _logQueue.Enqueue(line);
        }

        void LogFlushTimer_Tick(object sender, EventArgs e)
        {
            if (_logQueue.IsEmpty) return;

            var sb = new StringBuilder();
            int count = 0;
            while (_logQueue.TryDequeue(out string line) && count < 50)
            {
                sb.AppendLine(line);
                count++;
            }
            if (sb.Length == 0) return;

            txtLog.AppendText(sb.ToString());

            // 超过上限时截断前半部分
            if (txtLog.TextLength > LOG_MAX_TEXT)
            {
                string text = txtLog.Text;
                int cutAt = text.IndexOf('\n', text.Length / 2);
                if (cutAt > 0)
                    txtLog.Text = text.Substring(cutAt + 1);
                txtLog.SelectionStart = txtLog.TextLength;
                txtLog.ScrollToCaret();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _logFlushTimer?.Stop();
            _logFlushTimer?.Dispose();

            // 取消进行中的连接 + 中断 DLL 阻塞 (FormClosing 阶段 CTS 可能已 Disposed)
            try { _connectCts?.Cancel(); } catch (ObjectDisposedException) { /* CTS 已 Disposed, 正常 */ } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] CTS Cancel 异常: {ex.GetType().Name}: {ex.Message}"); }
            try { DarraEtherCAT.Logs.Updated -= OnLogUpdated; } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] 取消日志订阅异常: {ex.GetType().Name}: {ex.Message}"); }

            isRunning = false;
            // 退订 PDO 周期回调, 防 UAF (回调持有 master 引用)
            try { if (master != null) master.Events.ProcessDataCyclicSync -= OnPdoCycle; } catch { }
            // 等待 PDO 控制线程退出, 防止 Close 释放内存后线程访问已释放的 IOmap
            Thread.Sleep(20);

            try { DarraEtherCAT.Abort(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] Abort 异常: {ex.GetType().Name}: {ex.Message}"); }

            var m = master;
            master = null;
            if (m != null)
            {
                // 同步关闭 (FormClosing 后进程退出, 必须等待)
                // AbortNetwork 已设置, Close 内部的操作会快速返回
                try { m.Close(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] m.Close 异常: {ex.GetType().Name}: {ex.Message}"); }
            }
            base.OnFormClosing(e);
        }
    }
}
