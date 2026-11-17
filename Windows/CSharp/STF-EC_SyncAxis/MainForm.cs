using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DarraEtherCAT_Master;
using static DarraEtherCAT_Master.LogCategory;

namespace STF_EC_SyncAxis
{
    // ==================== 通用 CiA402 伺服同步轴 (按实际 PDO 映射动态寻址, 不假设固定字节数) ====================
    // 通用伺服启动参考 (CiA 402 / PDO / DENI; 本例支持 禾川 HCFA X3E / 合肥联达 FASTECH Ezi-SERVO2 / 鸣志 STF-EC):
    // DENI: 不可手工编辑, 须主站 GUI 扫描真实从站后导出。轴数 = master.SlaveCount。
    // 身份: 连接前按 Vendor/Product/Rev 精确匹配 DriveProfile 档案, 未知身份拒绝连接 (不使能任何运动)。
    // PDO:  布局权威 = ESI 默认映射 (部分厂商设备 OD 不写 PDO 结构); 每档案一张 PdoLayout 表 (HCFA 9/25B,
    //       Ezi 12/22B, STF 29/35B)。0x1C12/0x1C13 仅校验实际 PDO 分配是否与 ESI 一致并如实报告差异;
    //       设备无法提供映射结构时按 ESI 布局继续, 由过程映像字节数兜底校验。运行期用 CopyInputPdo/
    //       WriteOutputPdo 整帧字节访问 + ESI 偏移。必需对象缺任一即拒绝连接。每轴日志输出/输入字节数与关键偏移。
    // CiA402: 控制字 0x6040 走 0x06→0x07→0x0F, 故障复位 0x80; 连接后不自动使能; 未使能/等待/故障恒写 0x0006 (停机命令);
    //       受控停走 0x0002 斜坡 → QuickStopActive → 0x0000 Disable Voltage (QuickStopActive 下 0x0006 非法)。
    // 同步轴必须 CSP (0x6060=8) + DC Sync0: 每周期写 0x607A。0x6060 在 PDO 内则逐帧写 8,
    //       不在映射内 (如 Ezi CSP 映射) 则 PreOp 经 SDO 置 8 并读回验证。PP 是点到点, 不适合连续同步。
    // 周期: numCycleUs 可调 (默认 500us, 125..10000us), 连接前生效; master.LoopCycle = cycleNs
    //       且 DC Sync0 = cycleNs。虚拟主轴步进/点动/去抖/宽限/DC 阈值全部按 cycleNs 折算, 不写死 1ms。
    // 从轴目标 = Base + 虚拟主轴位置 × 齿比; 启动瞬间快照 Base 并清零主轴, 防跳变。
    // 齿比 1:1 = 各轴齐步; 齿比 ≠ 1 = 电子齿轮; 负齿比 = 反向等速。
    // 安全: 断开不是简单停命令 — 先请求全组去使能, 保持 PDO 回调写真实停机帧, 等状态字确认
    //       全部轴退出 OperationEnabled (有界等待) 后才退订/关闭。位置显示按 SDO 证据折算角度,
    //       CPR 无法证实时显示原始计数并标注 CPR 未知, 不再假设 10000。

    // ==================== 驱动身份档案 ====================
    // 档案 = 一等公民的身份契约: Vendor/Product 必须精确匹配, Rev 必须命中已知修订集 (规格值 + 有据可查的实测变体)。
    // 未知身份/修订必须拒绝连接并给出清晰消息, 绝不静默接受。

    sealed class DriveProfile
    {
        public string Name;                    // 档案名 (日志/错误消息用)
        public uint VendorId;
        public uint ProductId;
        public uint SpecRevision;              // 规格/文档标称修订
        public uint[] AcceptedRevisions;       // 允许的修订集 (含实测 SII 变体, 每项都要有证据注释)
        public string[] VendorCprObjects;      // 厂商 CPR 覆盖对象 (非 CiA402 标准对象), 形如 "0x2604:00", 依次尝试 SDO 读; 空 = 直接走 CiA402 换算
        public string CprNote;                 // CPR 证据说明 (日志用)
        public bool NeedsDcSmSyncPrep;         // 需要 PreOp 钉 0x1C32:01/0x1C33:01=2 (DC Sync0) 的档案
        public bool SkipManualDcConfig;        // 跳过手动 ConfigureDC — 过早武装 SYNC0 到进 OP 的空窗会撞同步错误看门狗 (见 Ezi 档注释)
        public bool ClearSyncErrOnReset;       // 故障复位(0x80)/使能边沿后 SDO 清 0x10F1:01 同步错误计数器 (写失败只记日志不中断)
        // roundSMOOTH1: 文档化平滑滤波对象 (仅 ESI/OD 明确 rw 的对象; 0=无)。速度前馈 0x606B 全系只读(Velocity Demand Value, Tx),
        // 无文档化前馈写入口 → 前馈不写, 残余抖动走文档化滤波对象最小非零启用 (语义/单位无文档, 取风险有界最小步)。
        public ushort SmoothingFilterIndex;
        public byte SmoothingFilterSub;
        public byte SmoothingFilterValue;
        public string SmoothingFilterNote;
        public PdoLayout EsiLayout;            // ESI 默认映射布局 (权威, 不依赖设备 OD 是否可读)
        public ushort[] ExpectedRxPdo;         // ESI 默认 RxPDO 分配 (0x1600..)
        public ushort[] ExpectedTxPdo;         // ESI 默认 TxPDO 分配 (0x1A00..)
    }

    static class DriveProfiles
    {
        // 禾川 HCFA X3E (伺服): 模式在 PDO 内; CPR 走 CiA402 换算 (0x608F:01/:02 × 0x6091:01/:02)。
        //   Rev 证据: 规格=1 (DENI 标 1); SII EEPROM 实读 RevId=0 (见 HCFA_X3E_QuarterTurn HCFA_REVISION 注释:
        //   "SII EEPROM 实读 RevId=0; DENI 写 1, SDO 0x1018:3 报 2 — 以 SII 为准"), 故接受 {1, 0} 并记日志。
        //   ESI 默认映射 (HCFA_X3E_QuarterTurn HilRunner 已验证): RxPDO 0x1600 = 6040/6060/607A/60B8 (9B),
        //   TxPDO 0x1A00 = 603F/6041/6064/6061/60B9/60BA/60F4/60FD/213F (25B)。
        static readonly DriveProfile HcfaX3E = new DriveProfile
        {
            Name = "禾川 HCFA X3E",
            VendorId = 0x000116C7,
            ProductId = 0x003E0402,
            SpecRevision = 1,
            AcceptedRevisions = new uint[] { 1, 0 },
            VendorCprObjects = new string[0],
            CprNote = "无厂商 CPR 覆盖对象, 走 CiA402 0x608F × 0x6091",
            NeedsDcSmSyncPrep = true,
            EsiLayout = new PdoLayout
            {
                OutBytes = 9, InBytes = 25,
                CwOff = 0, ModeOff = 2, TargetOff = 3,
                ErrOff = 0, SwOff = 2, ActOff = 4, ModeDispOff = 8,
            },
            ExpectedRxPdo = new ushort[] { 0x1600 },
            ExpectedTxPdo = new ushort[] { 0x1A00 },
        };

        // 合肥联达 FASTECH Ezi-SERVO2: CSP 映射不含 0x6060/0x6061 (模式走 SDO 置 8, 无模式显示)。
        //   CPR 走 CiA402 换算: (0x608F:01 / 0x608F:02) × (0x6091:01 / 0x6091:02)。
        //   0x608F:02 是「电机转数」(分母)、0x6091 是齿轮比 — 只拿 0x608F:01 当 CPR 会差 :02 与齿比两个因子。
        //   任一子项读不到 = 未知 (原始计数), 不猜厂商私有对象、不静默用 1 兜底。
        //   ESI 默认 CSP 映射 (Ezi-SERVO2_CSP_PP 已验证): RxPDO 0x1600 = 6040/607A/60FE:1/60B8 (12B),
        //   TxPDO 0x1A00 = 6041/6064/60FD/603F/60B9/60BA/60BC (22B)。
        //   DS402 同步错误看门狗: 0x10F1:01 计数 / 0x10F1:02 阈值 (出厂 4096, 无同步每周期 +3, 有同步 -1,
        //   约 1.37s 无同步即 latch 错误 0x7500)。手动 ConfigureDC 过早武装 SYNC0, 从武装到进 OP 的窗口一长
        //   就撞看门狗 → SwitchOn 时轴落 sw=0x0208 故障 (0x603F=0x7500)。故 Ezi 跳过手动 ConfigureDC,
        //   由 SetState(OP) 的 AutoStartup 武装 SYNC0 并把 0x10F1:02 置 65535 (TEST_SDK_CSharp 同型根因已实证)。
        static readonly DriveProfile EziServo2 = new DriveProfile
        {
            Name = "FASTECH Ezi-SERVO2",
            VendorId = 0x0FA00000,
            ProductId = 0x00001002,
            SpecRevision = 1,
            AcceptedRevisions = new uint[] { 1 },
            VendorCprObjects = new string[0],
            CprNote = "无厂商 CPR 覆盖对象, 走 CiA402 0x608F × 0x6091",
            NeedsDcSmSyncPrep = false,
            SkipManualDcConfig = true,
            ClearSyncErrOnReset = true,
            // roundSMOOTH1: Ezi 平滑滤波对象 = 0x200F Encoder Filter Time (ESI rw, 默认 0=关), 最小非零启用;
            // 速度前馈无文档化写入口 (0x606B 只读, ESI 无 0x60FF/0x6071), 不写未文档化对象。
            SmoothingFilterIndex = 0x200F,
            SmoothingFilterSub = 0x00,
            SmoothingFilterValue = 1,
            SmoothingFilterNote = "0x200F Encoder Filter Time (ESI rw 默认 0=关, 单位无文档, 最小非零启用+读回)",
            EsiLayout = new PdoLayout
            {
                OutBytes = 12, InBytes = 22,
                CwOff = 0, TargetOff = 2,
                ErrOff = 10, SwOff = 0, ActOff = 2,
            },
            ExpectedRxPdo = new ushort[] { 0x1600 },
            ExpectedTxPdo = new ushort[] { 0x1A00 },
        };

        // 鸣志 STF-EC (步进): 模式在 PDO 内; CPR 厂商对象 0x2604 (Steps per Rev, 本仓 DENI 实证) 优先, 读不到走 CiA402 0x608F × 0x6091 换算。
        //   ESI 默认映射 (本仓 DENI 实证): RxPDO 0x1600~0x1603 (29B), TxPDO 0x1A00~0x1A03 (35B)。
        static readonly DriveProfile StfEc = new DriveProfile
        {
            Name = "鸣志 STF-EC",
            VendorId = 0x00000168,
            ProductId = 0x00000002,
            SpecRevision = 1,
            AcceptedRevisions = new uint[] { 1 },
            VendorCprObjects = new string[] { "0x2604:00" },
            CprNote = "0x2604 Steps per Rev (厂商覆盖) / 否则 CiA402 0x608F × 0x6091",
            NeedsDcSmSyncPrep = false,
            EsiLayout = new PdoLayout
            {
                OutBytes = 29, InBytes = 35,
                CwOff = 0, ModeOff = 2, TargetOff = 3,
                ErrOff = 0, SwOff = 2, ActOff = 5, ModeDispOff = 4, VelOff = 9,
            },
            ExpectedRxPdo = new ushort[] { 0x1600, 0x1601, 0x1602, 0x1603 },
            ExpectedTxPdo = new ushort[] { 0x1A00, 0x1A01, 0x1A02, 0x1A03 },
        };

        public static readonly DriveProfile[] All = new DriveProfile[] { HcfaX3E, EziServo2, StfEc };

        // Vendor/Product 精确匹配档案; 找不到返回 null。Rev 是否命中由调用方用 AcceptedRevisions 判。
        public static DriveProfile MatchByVendorProduct(uint vendorId, uint productId)
        {
            foreach (var p in All)
                if (p.VendorId == vendorId && p.ProductId == productId)
                    return p;
            return null;
        }

        public static bool RevisionAccepted(DriveProfile p, uint rev)
        {
            foreach (var r in p.AcceptedRevisions)
                if (r == rev) return true;
            return false;
        }
    }

    // ==================== 每轴 PDO 映射布局 ====================
    // PreOp 从 0x1C12/0x1C13 实读分配 (0x1600+/0x1A00+) 条目 (32 位映射值 = 索引16 + 子索引8 + 位宽8),
    // 逐条累计位偏移 → 字节偏移。运行期只用偏移 + 整帧字节接口 (CopyInputPdo/WriteOutputPdo), 无固定结构体。

    sealed class PdoLayout
    {
        public int OutBytes;                   // 输出 (RxPDO) 映射总字节
        public int InBytes;                    // 输入 (TxPDO) 映射总字节
        public int CwOff = -1;                 // 0x6040 控制字 UINT16 (输出, 必需)
        public int TargetOff = -1;             // 0x607A 目标位置 DINT32 (输出, 必需)
        public int ModeOff = -1;               // 0x6060 模式 SINT8 (输出, 可缺 — 缺则 PreOp 走 SDO 置 8)
        public int SwOff = -1;                 // 0x6041 状态字 UINT16 (输入, 必需)
        public int ActOff = -1;                // 0x6064 实际位置 DINT32 (输入, 必需)
        public int ErrOff = -1;                // 0x603F 错误码 UINT16 (输入, 可选诊断)
        public int ModeDispOff = -1;           // 0x6061 模式显示 SINT8 (输入, 可选诊断)
        public int VelOff = -1;                // 0x606C 实际速度 DINT32 (输入, 可选诊断)

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append($"输出 {OutBytes}B [控制字@{CwOff} 目标位置@{TargetOff}");
            if (ModeOff >= 0) sb.Append($" 模式@{ModeOff}");
            sb.Append($"] 输入 {InBytes}B [状态字@{SwOff} 实际位置@{ActOff}");
            if (ErrOff >= 0) sb.Append($" 错误码@{ErrOff}");
            if (ModeDispOff >= 0) sb.Append($" 模式显示@{ModeDispOff}");
            if (VelOff >= 0) sb.Append($" 实际速度@{VelOff}");
            sb.Append("]");
            return sb.ToString();
        }
    }

    // ==================== PDO 字节缓冲小端读写 (EtherCAT 过程映像 = 小端) ====================

    static class PdoCodec
    {
        public static ushort ReadU16(byte[] b, int off) => (ushort)(b[off] | (b[off + 1] << 8));
        public static int ReadI32(byte[] b, int off)
            => b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24);
        public static sbyte ReadI8(byte[] b, int off) => unchecked((sbyte)b[off]);

        public static void WriteU16(byte[] b, int off, ushort v)
        { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); }
        public static void WriteI32(byte[] b, int off, int v)
        { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24); }
        public static void WriteI8(byte[] b, int off, sbyte v) { b[off] = unchecked((byte)v); }
    }

    // ==================== 报警 ====================
    enum AlarmSeverity { Fault = 0, Warning = 1, Info = 2 }   // 颜色 Firebrick / DarkOrange / DimGray

    enum AlarmType
    {
        跟随误差, 掉OP, 驱动故障, AL状态, DC失步,
        掉站, 链路断, 主站掉OP, 紧急码, 丢帧, WKC短缺, 身份不符, PDO读写, 目标饱和, 模式不符,
        位置突变   // roundEZIREC1: sw 故障位/0x6064 位置突变隔离 (Ezi 故障恢复缺陷)
    }

    sealed class AlarmEntry
    {
        public DateTime Time;
        public int AxisNo;            // ≥0 轴号(显示+1); -1 主站/全局
        public AlarmSeverity Sev;
        public AlarmType Type;
        public string Message;
        public bool Active;           // latch: 条件消失置 false 但保留(灰显)
        public string Key;            // 去重键 = "轴|类型"
    }

    /// <summary>
    /// 线程安全报警管理器。多生产者(事件回调线程 / PDO 线程经闩) + 单消费者(UI 50ms)。
    /// 生产侧只入队/置闩不碰 UI; 消费侧统一在 UI 线程 Drain + 呈现。
    /// </summary>
    sealed class AlarmManager
    {
        readonly object _lock = new object();
        readonly Dictionary<string, AlarmEntry> _active = new Dictionary<string, AlarmEntry>();
        readonly List<AlarmEntry> _history = new List<AlarmEntry>();
        readonly ConcurrentQueue<Action> _pending = new ConcurrentQueue<Action>();  // 事件回调线程→消费侧
        const int HISTORY_CAP = 500;
        public volatile bool Dirty;

        static string MakeKey(int axis, AlarmType t) => axis + "|" + t;

        // 任意线程可调; 事件回调线程建议走 Enqueue
        public void Raise(int axis, AlarmType type, AlarmSeverity sev, string msg)
        {
            lock (_lock)
            {
                string key = MakeKey(axis, type);
                if (_active.TryGetValue(key, out var e))
                {
                    if (!e.Active) { e.Active = true; e.Time = DateTime.Now; Dirty = true; }
                    if (e.Message != msg) { e.Message = msg; Dirty = true; }
                    return;
                }
                var n = new AlarmEntry { Time = DateTime.Now, AxisNo = axis, Sev = sev, Type = type, Message = msg, Active = true, Key = key };
                _active[key] = n;
                _history.Insert(0, n);
                if (_history.Count > HISTORY_CAP) _history.RemoveAt(_history.Count - 1);
                Dirty = true;
            }
        }

        public void Clear(int axis, AlarmType type)
        {
            lock (_lock)
            {
                string key = MakeKey(axis, type);
                if (_active.TryGetValue(key, out var e)) { e.Active = false; _active.Remove(key); Dirty = true; }
            }
        }

        public void Enqueue(Action a) => _pending.Enqueue(a);          // 事件回调线程用
        public void DrainPending()
        {
            while (_pending.TryDequeue(out var a))
            {
                try { a(); }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AlarmManager.DrainPending] {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        public void Snapshot(out int activeCount, out int activeFaults, out AlarmSeverity worst, out string topMsg)
        {
            lock (_lock)
            {
                activeCount = _active.Count; activeFaults = 0; worst = AlarmSeverity.Info; topMsg = null;
                var bestSev = AlarmSeverity.Info;
                foreach (var e in _active.Values)
                {
                    if (e.Sev == AlarmSeverity.Fault) activeFaults++;
                    if (e.Sev < worst) worst = e.Sev;            // Fault=0 最高
                    if (topMsg == null || e.Sev < bestSev)       // 取最高严重度的一条作横幅文字
                    {
                        bestSev = e.Sev;
                        topMsg = $"{(e.AxisNo < 0 ? "主站" : "轴" + (e.AxisNo + 1))} {e.Type}: {e.Message}";
                    }
                }
            }
        }

        public bool HasActiveFault() { lock (_lock) { foreach (var e in _active.Values) if (e.Sev == AlarmSeverity.Fault) return true; return false; } }
        public int HistoryCount() { lock (_lock) { return _history.Count; } }
        // 原子版: 锁内一次性 判Dirty+清Dirty+取快照, 消除"Dirty=false 在锁外"与生产者插入的竞争。
        public List<AlarmEntry> BuildRowsIfDirty() { lock (_lock) { if (!Dirty) return null; Dirty = false; return new List<AlarmEntry>(_history); } }

        // 仅当无激活故障才物理清掉已恢复历史; 返回是否清成功
        public bool AckAndPurge()
        {
            lock (_lock)
            {
                if (HasActiveFaultNoLock()) return false;
                _history.RemoveAll(e => !e.Active);
                Dirty = true;
                return true;
            }
        }
        bool HasActiveFaultNoLock() { foreach (var e in _active.Values) if (e.Sev == AlarmSeverity.Fault) return true; return false; }

        public void Reset() { lock (_lock) { _active.Clear(); _history.Clear(); while (_pending.TryDequeue(out _)) { } Dirty = true; } }

        // 报警复位: 清掉所有激活闩(含纯事件型如身份不符/主站掉OP, 它们无周期 Clear 来源) + 清理已恢复历史。
        // 仍存在的"轮询类"故障(掉站/AL/链路/跟随误差)会被下个 50ms DetectAlarms 重新升起并重新组停 = 不能 ack 掉活故障。
        public void ClearAllActiveAndPurge()
        {
            lock (_lock)
            {
                foreach (var e in _active.Values) e.Active = false;
                _active.Clear();
                _history.RemoveAll(e => !e.Active);
                Dirty = true;
            }
        }
    }

    /// <summary>
    /// 单个轴的控制状态 (UI 线程写控制变量, PDO 线程写快照, 互不阻塞)
    /// 同步轴扩展: Ratio (电子齿比) + Base (启动同步时实际位置基准)。
    /// 布局/档案: 连接期写一次, 之后只读; PDO 字节缓冲仅 PDO 线程访问。
    /// </summary>
    sealed class AxisController
    {
        public readonly int SlaveIndex;
        public readonly int PhysAddr;
        public AxisController(int idx, int physAddr) { SlaveIndex = idx; PhysAddr = physAddr; }

        // 身份档案 + PDO 布局 (连接期写, 之后只读)
        public DriveProfile Profile;
        public PdoLayout Layout;
        public int CprCounts = -1;          // 输出轴每圈计数 (SDO 证据: 厂商 0x2604:00 或 CiA402 0x608F × 0x6091); -1 = 未知 → 显示原始计数
        public bool ModeInPdo;              // 0x6060 在输出映射内 → 逐帧写 8; 否则 PreOp 已 SDO 置 8

        // PDO 帧缓冲 (长度 = 实测映射字节数; 仅 PDO 线程读写)
        public byte[] InBuf;
        public byte[] OutBuf;

        // 控制 (UI 写, PDO 读)
        public volatile bool ServoEnabled;
        public volatile bool FaultReset;

        // 0x10F1:01 清零闩 (PDO 线程置: 故障复位 0x80 / 使能边沿; 50ms 线程消费做 SDO — 先清闩再写, 防覆盖并发新请求)
        public volatile bool SyncErrClearPending;

        // B9 受控停 (急停去使能): UI/组停/断开置请求, PDO 状态机走 0x0002 Quick Stop (按 0x6085 斜坡减速)
        // → sw 确认 QuickStopActive → 0x0000 Disable Voltage 回 SwitchOnDisabled; 不直接断力矩 (断力矩 = 负载自由滑行)。
        // QuickStopActive 下 0x0006 不是合法迁移 (会卡在该态), 收尾必须 0x0000。
        public volatile bool QuickStopRequest;
        public int QuickStopPhase;           // 0=无 1=发 0x0002 等 QuickStopActive 2=收尾 0x0000 (仅 PDO 线程)
        public int QuickStopCyclesLeft;      // 受控停有界等待剩余周期 (仅 PDO 线程)

        // 同步轴扩展
        public double Ratio = 1.0;      // 电子齿比 (UI 写, PDO 读; double 无法 volatile, 改齿比是低频整量写, 足够安全)
        public double PendingRatio = 1.0;
        public volatile bool RatioChangePending;
        public volatile bool RatioRejectPending;   // B12 齿比变更被拒 (重定基超 int32): PDO 置, 50ms 消费侧报错+回写显示
        public long Base;                // 启动同步时的实际位置基准 (PDO 线程写/读)

        // 快照 (PDO 写, UI 读)
        public volatile ushort SnapStatusWord;
        public volatile int SnapActualPosition;
        public volatile int SnapTargetPosition;
        public volatile int SnapActualVelocity;
        public volatile ushort SnapErrorCode;
        public volatile string SnapDriveState = "---";

        // CSP 内部状态 (仅 PDO 线程访问)
        public int CurrentTarget;
        public long DesiredTarget;
        public long PrevTarget;
        public bool LastServoEnabled;
        public volatile bool AlarmTargetSat;
        public volatile bool AlarmModeMismatch;

        // —— 同步监控 / grace (PDO 线程拥有写) ——
        public long SyncStartCycle;             // 本轴 grace 起算周期; 0=未就绪
        public volatile bool GraceResetPending; // UI 改齿比/启动同步 → 下周期重置 grace
        public volatile bool SyncEligible;      // 过 grace 且就绪, 可判跟随误差
        public bool WasEligible;                // 曾真正就绪(掉OP 边沿判定用; 仅 PDO 线程)
        public int FollowErrConsec;             // 跟随误差连续超限计数 (仅 PDO 线程)
        public long SnapFollowError;            // 最近跟随误差(带符号, 50ms UI 读)
        public int FollowErrLimit = 5000;       // 每轴跟随误差阈值(脉冲), 默认 5000

        // —— 异常闩 (PDO 线程置, 50ms 消费侧据边沿 Raise/Clear) ——
        public volatile bool AlarmFollowError;
        public volatile bool AlarmDropEnable;
        public volatile bool AlarmFault;
        public volatile bool AlarmPdoIo;        // PDO 整帧读/写连续失败闩
        public int PdoIoErrors;                 // PDO 连续失败计数 (仅 PDO 线程)

        // —— roundEZIREC1: 故障/位置突变隔离 (Ezi 故障恢复缺陷: 0x6064 冻结/跳变后实际值不可信, 恢复不重定基 → 跳变全进跟随误差) ——
        public bool PosJumpLatch;               // 隔离闩 (仅 PDO 线程): sw 故障位(bit3)或位置突变置位; 恢复重定基后清
        public volatile bool AlarmPosJump;      // 隔离报警闩 (50ms 消费侧 Raise/Clear, 走报警闩→组停路径)
        public bool HasLastActPos;              // LastActPos 基线是否有效 (仅 PDO 线程; 输入帧失败/首拍重建基线)
        public int LastActPos;                  // 上一可信拍 0x6064 实际位置 (仅 PDO 线程; 突变检测基准)
        public long PosJumpMag;                 // 触发闩的位置跳变量 (仅 PDO 线程写; 恢复日志/报警文案读)
        public ushort PosJumpSw;                // 触发闩时状态字 (仅 PDO 线程; 恢复日志故障定位)
        public ushort PosJumpErrCode;           // 触发闩时 0x603F 错误码 (仅 PDO 线程; 恢复日志故障定位)
        public long BaseBeforeReanchor;         // 重定基前 Base (仅 PDO 线程; 恢复日志)
    }

    // B14 实时回调延迟日志事件: PDO 回调内只构造结构化事件入队 (无字符串拼接/无 IO),
    // 字符串格式化与落盘全在 50ms 消费线程 (StatusUpdateLoop) 出队时做。
    enum PdoLogKind { None = 0, CycleDevStart, CycleDevEnd, CycleDevPersist, CbOverBudget, ControlledStopTimeout, PdoException, PosJumpLatch, PosJumpRecovery }

    struct PdoLogItem
    {
        public PdoLogKind Kind;
        public int Axis;        // 0-based 轴下标 (ControlledStopTimeout / PosJump* 用)
        public long Cycle;      // 事件发生时 PDO 周期号 (异常诊断用)
        public long Count;      // 事件累计计数 (异常累计 / 超预算累计, 保 emit 时值; PosJump* = 位置跳变量)
        public double Value;    // 数值载荷 (ns: 实现周期 EMA / 回调耗时)
        public Exception Ex;    // 异常引用 (PdoException 用; 只传引用不格式化)
        public long Value2;     // 第二数值载荷 (PosJumpRecovery = 重定基前 Base)
        public long Value3;     // 第三数值载荷 (PosJumpRecovery = 重定基后 Base)
        public ushort Code;     // 0x603F 错误码载荷 (PosJump* 故障定位用)
        public ushort Sw;       // 0x6041 状态字载荷 (PosJump* 故障定位用)
    }

    /// <summary>
    /// CiA402 同步轴 / 电子齿轮主窗体 (HCFA X3E / Ezi-SERVO2 / STF-EC 通用)。
    /// 永远 CSP (Mode=8)。虚拟主轴位置每周期推进, 各轴按齿比跟随 = 凸轮的 1:N 直线特例。
    /// </summary>
    public partial class MainForm : Form
    {
        DarraEtherCAT master;
        volatile bool isRunning = false;
        private CancellationTokenSource _connectCts;
        Thread _statusThread;                   // UI 刷新线程引用: 断开/关闭前先 Join 再 Close, 防 native UAF
        bool _consumerAlive;                    // 状态刷新线程存活标志 (单消费者环前提: 重连前旧线程必须已退出; 读写走 Volatile)

        volatile AxisController[] axes = new AxisController[0];   // 引用字段 volatile: 后台线程读引用快照的可见性保证

        // 虚拟主轴 (PDO 线程拥有; UI 线程通过下面几个标志/字段交互)
        long _masterPos = 0;                    // 虚拟主轴位置 (脉冲), PDO 线程读写
        volatile bool _syncRunning = false;     // 是否自动同步推进
        double _masterUnitsPerCycle;            // 主轴每周期推进量 (脉冲, 小数; = 速度脉冲/秒 × cycleNs/1e9)
        double _jogUnitsPerCycle;               // 点动每周期推进量 (脉冲, 小数; = JOG_MASTER_PPS × cycleNs/1e9)
        double _maxMasterUnitsPerCycle;         // roundEZIREC1: 主轴每周期最大推进量 (脉冲; = numMasterSpeed 上限 × cycleNs/1e9, 位置突变物理阈值基准)
        double _masterFrac;                     // 目标小数余量 (roundMTBASE1: 由时间基 desired 直接算出, PDO 线程独占)
        double _masterUnitsPerSec;              // roundMTBASE1: 主轴速率 (脉冲/秒, 时间基推进用; RecalcCycleUnits 刷新)
        long _masterAnchorQpc;                  // roundMTBASE1: 同步时间锚 t0 (QPC 计数; 启动同步/恢复重置, 0=未锚定)
        double _syncBaseUnits;                  // roundMTBASE1: t0 前已累计同步脉冲 (速率变更折叠用)
        double _syncUnits;                      // roundMTBASE1: 同步段目标脉冲 (小数; 停同步时冻结)
        double _jogUnits;                       // roundMTBASE1: 点动累计脉冲 (小数; 按住逐回调累加, 语义不变)
        double _appliedUnitsPerSec;             // roundMTBASE1: 已应用速率 (变更检测→折叠重锚, 防新速率回算整段)
        volatile bool _resyncRequested = false; // 请求重新快照 Base + 主轴清零 (启动同步时)
        volatile int _jogMasterDir = 0;         // 主轴手动点动方向: +1 / -1 / 0

        // 异步日志
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private System.Windows.Forms.Timer _logFlushTimer;
        private const int LOG_MAX_TEXT = 50000;
        private const int LOG_QUEUE_CAP = 500;
        private int _processedLogCount;
        private readonly object _logProcLock = new object();   // OnLogUpdated 可能并发触发 → 串行化 _processedLogCount

        // 周期与折算参数 (连接时按 numCycleUs 折算; 一切周期相关逻辑不再写死 1ms)
        uint _cycleNs = 500000;                 // 本会话周期 (ns), 连接时从 numCycleUs 折算
        int _feConsecN;                         // 跟随误差去抖周期数 (≈50ms 折算)
        int _graceCycles;                       // 启动同步/改齿比/刚使能后宽限周期数 (≈200ms 折算)
        int _dcFaultThresholdNs;                // DC 偏差故障阈值 (半周期)
        const long GRACE_NS = 200000000;        // 宽限目标 200ms
        const long FE_DEBOUNCE_NS = 50000000;   // 跟随误差去抖目标 50ms
        const int JOG_MASTER_PPS = 20000;       // 主轴手动点动速度 (脉冲/秒; 原 20 脉冲/周期@1ms)
        int _jogPps = JOG_MASTER_PPS;           // 实际点动速度 (可被 --jog-pps=N 覆盖, 默认不变)
        const int CYCLE_US_DEFAULT = 500;       // 默认周期 500us
        const int CYCLE_US_MIN = 125;
        const int CYCLE_US_MAX = 10000;
        const int SAFE_STOP_WAIT_MS = 500;      // 断开安全停有界等待上限
        const int PDO_IO_ERR_N = 10;            // PDO 整帧读/写连续失败报警阈值
        const double RATIO_ABS_MAX = 1000000.0; // B12 齿比允许范围 ±1e6; NaN/Infinity/0/越界一律拒改
        // roundEZIREC1: 位置突变阈值 = 期望最大轴速 × 周期 × 10 (物理可能上界), 带绝对下限防 Ratio≈0/速度 0 时退化为 0 误触发。
        const double POS_JUMP_MARGIN = 10.0;    // 物理可能阈值余量倍数
        const long POS_JUMP_FLOOR = 1_000_000;  // 突变阈值绝对下限 (计数/拍): 远超任何真实机构速度 (≈2e9 计数/秒 @500us), 仍远小于实测 1.4e7 跳变

        // 轴总览表列索引
        const int COL_SEL = 0, COL_AXIS = 1, COL_ADDR = 2, COL_RATIO = 3, COL_STATE = 4, COL_SW = 5,
                  COL_ACTPOS = 6, COL_TGTPOS = 7, COL_VEL = 8, COL_ENABLED = 9;

        // ==================== 报警字段 ====================
        readonly AlarmManager alarmMgr = new AlarmManager();
        long _pdoCycle = 0;                     // PDO 单调周期计数 (grace 计时基准, net472 不用 TickCount64)
        long _pdoExCount = 0;                   // B10 PDO 回调异常累计 (仅 PDO 线程; 首次+每100次限流记错)

        // B13 实现周期 / B14 回调耗时: 逐拍浮点 EMA 与 Environment.TickCount 限流已全部移出实时回调。
        // 回调只把原始入口/出口时间戳写入预分配无锁环 (PublishCycleSample), 统计/告警在 50ms 消费线程 (DrainCycleSamples)。
        // 下面三个 volatile 快照仍供 UI 与遥测线程读取。
        volatile int _cycleEmaNsShow;           // UI/遥测快照: 实现周期 EMA (ns)
        volatile int _cbEmaNsShow;              // UI/遥测快照: 回调耗时 EMA (ns)
        volatile int _cbPeakNsShow;             // UI/遥测快照: 回调耗时峰值 (ns, 本会话峰值)
        const long CB_BUDGET_NS = 100_000;      // 回调耗时预算 100µs (超预算 = 拍被合并丢弃的元凶之一; 判定在消费线程)

        // B15 实时拍采样环: 单生产者 (PDO 回调) / 单消费者 (StatusUpdateLoop)。回调内只写预分配槽位 +
        // 一次 Volatile.Write, 不 new / 不 lock / 不做任何 IO; 环满丢新样本并计数, 绝不阻塞实时拍。
        struct CycleSample { public long EntryTs; public long ExitTs; }
        const int CYCLE_RING_CAPACITY = 8192;   // 2 的幂: 2kHz 下约 4s 余量
        const int CYCLE_RING_MASK = CYCLE_RING_CAPACITY - 1;
        readonly CycleSample[] _cycleRing = new CycleSample[CYCLE_RING_CAPACITY];
        long _cycleRingWrite;                   // 仅 PDO 回调写
        long _cycleRingRead;                    // 仅 50ms 消费线程写
        long _cycleRingDropped;                 // 环满丢弃样本数 (原子自增)

        // 消费侧统计状态 (仅 StatusUpdateLoop 读写; 不参与实时回调)
        long _cyclePrevTs;                      // 上一拍入口时间戳 (相邻差 = 实现周期)
        double _cycleEmaNs;                     // 实现周期 EMA (ns)
        bool _cycleDevActive;                   // 当前是否偏离配置 >1%
        int _cycleDevLogTick;                   // 偏离日志限流 (Environment.TickCount)
        double _cbEmaNs;                        // 回调耗时 EMA (ns)
        long _cbOverCount;                      // 超预算累计
        int _cbOverLogTick;                     // 超预算日志限流 (Environment.TickCount)
        long _cycleRingDroppedSeen;             // 已上报的丢样计数 (消费线程)

        // B14 实时回调延迟日志环: 单生产者 (PDO 回调) / 单消费者 (StatusUpdateLoop), 预分配零分配。
        // 回调内只写槽位 + Volatile.Write; 字符串格式化/落盘全在消费线程 (HandlePdoLogEvent)。
        const int PDO_LOG_CAPACITY = 256;       // 2 的幂; 仅异常/报警边沿写入
        const int PDO_LOG_MASK = PDO_LOG_CAPACITY - 1;
        readonly PdoLogItem[] _pdoLogRing = new PdoLogItem[PDO_LOG_CAPACITY];
        long _pdoLogWrite;                      // 仅 PDO 回调写
        long _pdoLogRead;                       // 仅 50ms 消费线程写
        long _pdoLogDropped;                    // 环满丢弃日志条数 (原子自增)
        long _pdoLogDroppedSeen;                // 已上报的丢日志计数 (消费线程)
        volatile bool _groupStopLatched = false; // 组停闭锁: 拦截 启动同步/全部使能, 需报警复位解锁

        // 报警表列索引
        const int ACOL_TIME = 0, ACOL_AXIS = 1, ACOL_SEV = 2, ACOL_TYPE = 3, ACOL_MSG = 4, ACOL_STATE = 5;

        // 报警阈值 / 防误报参数 (丢帧/看门狗是帧/事件计数, 不随周期折算)
        const int PDO_LOSS_FAULT = 5;   // 连续丢帧故障阈值
        const uint WKC_MISS_WARN = 1;   // 占位(WKC 短缺即 Warning, 持续靠 GetGroupDiag 升级)
        int _wkcMissConsec = 0;         // WKC 连续失配计数 (仅 50ms 线程)

        // A2 DC 报警清除保守门槛 (消费端): IsInSync 对参考钟是合成 TRUE 且无新鲜度 (native 三态接口未就绪),
        // 清报警须 IsInSync=TRUE 持续 ≥500ms, 期间一次不健康即重新计时; 清除时记一条日志。
        const long DC_CLEAR_SUSTAIN_TICKS = 500L * 10000;   // 500ms (DateTime.Now.Ticks 单位 100ns)
        long[] _dcInSyncSince;              // 每轴 IsInSync 持续起点 (0=未起算; 仅 50ms 线程)
        bool[] _dcAlarmActive;              // 每轴 DC失步 报警是否激活 (仅 50ms 线程)

        public MainForm()
        {
            InitializeComponent();
            InitGrid();
            InitAlarmGrid();
            BindEvents();
            _logFlushTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _logFlushTimer.Tick += LogFlushTimer_Tick;
            _logFlushTimer.Start();
            ParseJogOption();  // 仅 --jog-pps=N 覆盖点动速度, 默认保持官方 20000
            InitTelemetry();   // 仅 --telemetry 启用, 默认无行为变化
        }

        /// <summary>测试/现场可选的慢速点动覆盖: --jog-pps=N (1..1000000), 不改变默认行为。</summary>
        void ParseJogOption()
        {
            const string prefix = "--jog-pps=";
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    int v;
                    if (int.TryParse(a.Substring(prefix.Length), out v) && v >= 1 && v <= 1000000)
                    {
                        _jogPps = v;
                        Log("点动速度覆盖: " + v + " 脉冲/秒");
                    }
                    else
                    {
                        Log("忽略非法 --jog-pps: " + a);
                    }
                }
            }
        }

        // ==================== 事件绑定 ====================

        void BindEvents()
        {
            btnConnect.Click += btnConnect_Click;
            btnDisconnect.Click += btnDisconnect_Click;

            gridAxes.CellEndEdit += GridAxes_CellEndEdit;

            // 虚拟主轴 (步进按周期折算, 见 RecalcCycleUnits)
            numMasterSpeed.ValueChanged += (s, e) => RecalcCycleUnits();
            btnSyncStart.Click += btnSyncStart_Click;
            btnSyncStop.Click += btnSyncStop_Click;
            btnMasterJogFwd.MouseDown += (s, e) => { if (!_groupStopLatched) _jogMasterDir = 1; };   // 闭锁期禁止推主轴, 防解锁后大跳变
            btnMasterJogFwd.MouseUp += (s, e) => _jogMasterDir = 0;
            btnMasterJogRev.MouseDown += (s, e) => { if (!_groupStopLatched) _jogMasterDir = -1; };
            btnMasterJogRev.MouseUp += (s, e) => _jogMasterDir = 0;

            // 周期编辑 (连接前可调, 连接中锁定; 下次连接生效)
            numCycleUs.ValueChanged += (s, e) => Log($"同步周期 = {numCycleUs.Value}us (下次连接生效)");

            // 全局控制 (作用于勾选轴; 未勾选 = 全部)
            btnAllEnable.Click += (s, e) =>
            {
                if (_groupStopLatched) { Log("报警闭锁中, 请先 [报警复位]"); return; }
                ForEachTarget(a => a.ServoEnabled = true, "全部使能");
            };
            // 急停去使能永远可用: 连接期间不受组停闭锁/报警影响, 绝不禁用 (安全出口)。
            // 急停去使能 (B9): 统一走受控停 (0x0002 按 0x6085 斜坡减速 → QuickStopActive → 0x0000 Disable Voltage),
            // 不直接断力矩 (断力矩 = 负载自由滑行)。同时停同步: 恢复后须重新 [启动同步] (含使能/DC 复核门)。
            btnAllDisable.Click += (s, e) =>
            {
                _syncRunning = false;
                _jogMasterDir = 0;
                ForEachTarget(RequestControlledStop, "全部去使能(急停)");
            };
            btnAllDisable.Enabled = true;
            btnAllFaultReset.Click += (s, e) => ForEachTarget(a => a.FaultReset = true, "全部故障复位");

            // 报警复位
            btnAlarmAck.Click += btnAlarmAck_Click;
        }

        // 周期/速度折算: 主轴与点动的每周期推进量、去抖/宽限周期数、DC 阈值 全部由 cycleNs 推导。
        void RecalcCycleUnits()
        {
            uint cycleNs = _cycleNs;
            _masterUnitsPerCycle = (double)numMasterSpeed.Value * cycleNs / 1e9;
            _masterUnitsPerSec = (double)numMasterSpeed.Value;   // roundMTBASE1: 时间基速率 (脉冲/秒)
            _maxMasterUnitsPerCycle = (double)numMasterSpeed.Maximum * cycleNs / 1e9;   // roundEZIREC1: 突变阈值基准 (UI 可达最大速度)
            _jogUnitsPerCycle = _jogPps * (double)cycleNs / 1e9;
            _feConsecN = Math.Max(1, (int)(FE_DEBOUNCE_NS / cycleNs));
            _graceCycles = Math.Max(1, (int)(GRACE_NS / cycleNs));
            _dcFaultThresholdNs = (int)(cycleNs / 2);
        }

        // ==================== 目标轴选择 (勾选「选」列; 未勾选 = 全部) ====================

        void ForEachTarget(Action<AxisController> act, string logName)
        {
            var targets = GetTargetAxes();
            foreach (var a in targets) act(a);
            Log($"{logName}: {targets.Count} 轴");
        }

        List<AxisController> GetTargetAxes()
        {
            var list = new List<AxisController>();
            for (int i = 0; i < axes.Length && i < gridAxes.Rows.Count; i++)
            {
                var cell = gridAxes.Rows[i].Cells[COL_SEL].Value;
                if (cell is bool b && b) list.Add(axes[i]);
            }
            if (list.Count == 0) list.AddRange(axes); // 未勾选 = 全部
            return list;
        }

        // ==================== 总览表 ====================

        void InitGrid()
        {
            gridAxes.AutoGenerateColumns = false;
            gridAxes.Columns.Clear();

            var chk = new DataGridViewCheckBoxColumn { HeaderText = "选", Width = 36, Name = "colSel" };
            gridAxes.Columns.Add(chk);                                                    // 0
            AddTextCol("轴", 44, true);                                                   // 1
            AddTextCol("地址", 64, true);                                                 // 2
            AddTextCol("齿比", 70, false);                                                // 3  可编辑
            AddTextCol("驱动状态", 150, true);                                            // 4
            AddTextCol("状态字", 70, true);                                               // 5
            AddTextCol("实际位置", 150, true);                                            // 6  (CPR 已知折算角度, 未知显示原始计数)
            AddTextCol("目标位置", 150, true);                                            // 7
            AddTextCol("实际速度", 90, true);                                             // 8
            AddTextCol("使能", 52, true);                                                 // 9
        }

        void AddTextCol(string header, int width, bool readOnly)
        {
            gridAxes.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = header,
                Width = width,
                ReadOnly = readOnly,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        }

        void BuildAxisRows()
        {
            gridAxes.Rows.Clear();
            foreach (var a in axes)
            {
                int r = gridAxes.Rows.Add();
                var row = gridAxes.Rows[r];
                row.Cells[COL_SEL].Value = false;
                row.Cells[COL_AXIS].Value = (a.SlaveIndex + 1).ToString();
                row.Cells[COL_ADDR].Value = $"0x{a.PhysAddr:X4}";
                row.Cells[COL_RATIO].Value = a.Ratio.ToString("F3", CultureInfo.InvariantCulture);
                row.Cells[COL_STATE].Value = "---";
            }
        }

        // 解析「齿比」单元格 → AxisController.Ratio
        void GridAxes_CellEndEdit(object sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex != COL_RATIO || e.RowIndex < 0 || e.RowIndex >= axes.Length) return;
            var row = gridAxes.Rows[e.RowIndex];
            var a = axes[e.RowIndex];
            string text = Convert.ToString(row.Cells[COL_RATIO].Value);
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double ratio)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out ratio))
            {
                // B12: 入口拒绝 NaN/Infinity/0/越界 — NaN 会让 (long)NaN 目标钉死且 Math.Abs(NaN)>ε 恒假, 静默停转
                if (double.IsNaN(ratio) || double.IsInfinity(ratio))
                {
                    Log($"轴{a.SlaveIndex + 1} 齿比 \"{text}\" 无效: 必须是有限数值 (NaN/Infinity 不接受), 保持 {a.Ratio:F3}");
                }
                else if (ratio == 0.0)
                {
                    Log($"轴{a.SlaveIndex + 1} 齿比不能为 0, 保持 {a.Ratio:F3}");
                }
                else if (Math.Abs(ratio) > RATIO_ABS_MAX)
                {
                    Log($"轴{a.SlaveIndex + 1} 齿比 {ratio:F3} 超出允许范围 ±{RATIO_ABS_MAX:F0}, 保持 {a.Ratio:F3}");
                }
                else
                {
                    a.PendingRatio = ratio;
                    a.RatioChangePending = true;     // PDO 线程在周期边界应用, 保证 bumpless 不跳变
                    a.GraceResetPending = true;      // 改齿比后实际要重新追目标, grace 内不判跟随误差
                    a.AlarmFollowError = false;
                    Log($"轴{a.SlaveIndex + 1} 齿比申请 = {ratio:F3} (下周期无跳变生效)");
                }
            }
            else
            {
                Log($"轴{a.SlaveIndex + 1} 齿比输入无效, 保持 {a.Ratio:F3}");
            }
            // 规范化回写, 保持显示一致
            row.Cells[COL_RATIO].Value = (a.RatioChangePending ? a.PendingRatio : a.Ratio).ToString("F3", CultureInfo.InvariantCulture);
        }

        // 位置显示: CPR 有 SDO 证据才折算角度; 否则原始计数 + CPR未知 (不假设 10000)。
        static string FormatPosition(int raw, int cprCounts)
        {
            return cprCounts > 0
                ? $"{raw * 360.0 / cprCounts:F2}° ({raw})"
                : $"{raw} (CPR未知)";
        }

        // ==================== 虚拟主轴 ====================

        void btnSyncStart_Click(object sender, EventArgs e)
        {
            if (_groupStopLatched) { Log("报警闭锁中, 请先 [报警复位]"); return; }
            if (numMasterSpeed.Value <= 0) { Log("主轴速度必须大于 0, 不能启动同步"); return; }

            // B13 启动门: 全部轴 sw=OperationEnabled 且 DC 可接受才准启动 (修"未使能就启动同步")。
            // 急停/组停会一并停同步 (见 btnAllDisable/GroupStop), 恢复后必须重新 [启动同步] = 重新过本门复核 DC。
            var arr0 = axes;
            if (arr0.Length == 0) { Log("未连接, 不能启动同步"); return; }
            var m0 = master;
            for (int i = 0; i < arr0.Length; i++)
            {
                var a0 = arr0[i];
                ushort sw0 = a0.SnapStatusWord;
                if (!IsOperationEnabled(sw0))
                {
                    Log($"启动同步被拒: 轴{i + 1} 未处于 OperationEnabled (sw=0x{sw0:X4}, {ParseDriveState(sw0)}), 请先 [全部使能] 再启动");
                    return;
                }
                if (m0 == null) continue;
                try
                {
                    var slave0 = m0.Slaves[a0.SlaveIndex];
                    if (!slave0.HasDC) continue;              // 无 DC 能力: 连接时已如实告警, 不在此拦
                    var dc0 = slave0.Diagnostics.DC;
                    int? diff0 = dc0.SyncTimeDifference;
                    bool dcOk = dc0.IsInSync && (!diff0.HasValue || Math.Abs(diff0.Value) <= _dcFaultThresholdNs);
                    if (!dcOk)
                    {
                        Log($"启动同步被拒: 轴{i + 1} DC 未就绪 (IsInSync={dc0.IsInSync}, 偏差 {(diff0.HasValue ? diff0.Value.ToString() : "?")}ns, 阈值 {_dcFaultThresholdNs}ns), DC 收敛后重试");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Log($"启动同步被拒: 轴{i + 1} DC 状态读取异常 {ex.GetType().Name}: {ex.Message}");
                    return;
                }
            }

            RecalcCycleUnits();
            foreach (var a in axes) a.GraceResetPending = true;   // 启动瞬间不判跟随误差 (实际正在追目标)
            _resyncRequested = true;   // PDO 线程下个周期重新快照各轴 Base + 主轴清零
            _syncRunning = true;
            Log($"启动同步: 主轴速度 {numMasterSpeed.Value} 脉冲/秒 (每周期约 {_masterUnitsPerCycle:F3} 脉冲 @ {_cycleNs / 1000}us)");
        }

        void btnSyncStop_Click(object sender, EventArgs e)
        {
            _syncRunning = false;
            Log("停止同步 (各轴保持当前位置)");
        }

        // ==================== CiA 402 ====================
        // 状态字 0x6041 用掩码 0x6F (运行态) / 0x4F (故障态) 解析, 不要拿原始整数当状态。
        // SwitchOnDisabled 例外: 必须用 0x4F (要求 bit6=1 且 bit0..3=0; bit5 在该态是 don't-care —
        //   部分驱动回 0x0060 (bit5 QuickStop 置位), 用 0x6F 会判成 Unknown → 不握手 / 安全停误判)。
        // 使能握手由 PDO 控制字驱动 (0x06→0x07→0x0F); 故障态先 0x80 再重新握手。
        // 未使能/等待/故障等常态非使能分支统一写 0x0006 (真实停机命令), 绝不一处写 0x0000 另一处声称 0x06;
        // 受控停/组停的收尾例外: QuickStopActive 只接受 0x0000 Disable Voltage (0x0006 会卡住不去使能)。
        // 未使能时目标=实际, 防跳变。

        static string ParseDriveState(ushort sw)
        {
            if ((sw & 0x4F) == 0x00) return "NotReadyToSwitchOn";
            if ((sw & 0x4F) == 0x40) return "SwitchOnDisabled";   // bit6=1 / bit0..3=0, bit5 不参与
            if ((sw & 0x6F) == 0x21) return "ReadyToSwitchOn";
            if ((sw & 0x6F) == 0x23) return "SwitchedOn";
            if ((sw & 0x6F) == 0x27) return "OperationEnabled";
            if ((sw & 0x6F) == 0x07) return "QuickStopActive";
            if ((sw & 0x4F) == 0x0F) return "FaultReaction";
            if ((sw & 0x4F) == 0x08) return "Fault";
            return "Unknown";
        }

        static bool IsOperationEnabled(ushort sw) => (sw & 0x6F) == 0x27;
        static bool IsSwitchOnDisabled(ushort sw) => (sw & 0x4F) == 0x40;   // bit5 = don't-care, 见上
        static bool IsReadyToSwitchOn(ushort sw) => (sw & 0x6F) == 0x21;
        static bool IsSwitchedOn(ushort sw) => (sw & 0x6F) == 0x23;
        static bool IsFault(ushort sw) => (sw & 0x4F) == 0x08;

        // 干净 OP = 基础态(低4位)==OP 且无 Error 位(0x10)。掉出 OP 含 OP→SafeOp 与 OP→OP+Error(0x18)。
        static bool IsCleanOP(EcState s) => ((int)s & 0x0F) == (int)EcState.OP && ((int)s & 0x10) == 0;

        // ==================== DENI 路径 ====================

        // DENI 易错点: 必须是 GUI 扫描真实从站后导出的 config.deni, 不可手工编辑。
        // 换现场拓扑重新导出覆盖即可, 轴数会自动适配; 身份/PDO 映射不符会拒绝连接。
        string GetDeniPath()
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            return Path.Combine(exeDir, "EtherCATRestore", "config.deni");
        }

        // ==================== CoE SDO 助手 (所有写必查 SdoWriteResult, 所有读必查 SdoReadResult) ====================

        static bool TrySdoReadU32(DarraEtherCAT.Slave slave, ushort index, byte sub, out uint value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, sub, out SdoReadResult r, false);
                if (!r.Ok || r.AbortCode != 0 || r.Wkc <= 0 || r.Data == null ||
                    (r.Data.Length != 1 && r.Data.Length != 2 && r.Data.Length != 4))
                    return false;
                if (r.Data.Length == 1) value = r.Data[0];
                else if (r.Data.Length == 2) value = BitConverter.ToUInt16(r.Data, 0);
                else value = BitConverter.ToUInt32(r.Data, 0);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SDOReadU32] 0x{index:X4}:{sub:X2} {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        static bool TrySdoReadI8(DarraEtherCAT.Slave slave, ushort index, byte sub, out sbyte value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, sub, out SdoReadResult r, false);
                if (!r.Ok || r.AbortCode != 0 || r.Wkc <= 0 || r.Data == null || r.Data.Length < 1)
                    return false;
                value = unchecked((sbyte)r.Data[0]);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SDOReadI8] 0x{index:X4}:{sub:X2} {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // 写 UINT16: 先 2 字节, 失败再按 1 字节 (与 HilRunner 同策略, 兼容把 SM 参数按 UINT8 实现的驱动)。
        static bool TrySdoWriteU16(DarraEtherCAT.Slave slave, ushort index, byte sub, ushort value, out string err)
        {
            err = null;
            try
            {
                slave.CoE.SDOWrite(index, sub, BitConverter.GetBytes(value), out SdoWriteResult r, false);
                if (r.Ok) return true;
                slave.CoE.SDOWrite(index, sub, new byte[] { (byte)value }, out r, false);
                if (r.Ok) return true;
                err = $"SDO 0x{index:X4}:{sub:X2} 写失败 abort=0x{r.AbortCode:X8} wkc={r.Wkc}";
                return false;
            }
            catch (Exception ex) { err = $"SDO 0x{index:X4}:{sub:X2} 写异常 {ex.GetType().Name}: {ex.Message}"; return false; }
        }

        static bool TrySdoWriteI8(DarraEtherCAT.Slave slave, ushort index, byte sub, sbyte value, out string err)
        {
            err = null;
            try
            {
                slave.CoE.SDOWrite(index, sub, new byte[] { unchecked((byte)value) }, out SdoWriteResult r, false);
                if (r.Ok) return true;
                err = $"SDO 0x{index:X4}:{sub:X2} 写失败 abort=0x{r.AbortCode:X8} wkc={r.Wkc}";
                return false;
            }
            catch (Exception ex) { err = $"SDO 0x{index:X4}:{sub:X2} 写异常 {ex.GetType().Name}: {ex.Message}"; return false; }
        }

        // ==================== PDO 分配校验 (0x1C12/0x1C13 只用于校验实际配置, 不用于推导布局) ====================
        // ESI 默认映射是布局权威 (部分厂商设备 OD 不写 PDO 结构); 0x1C12/0x1C13 仅校验实际分配是否与 ESI 一致。
        // 设备无法提供映射结构时 (SDO 读不到) 不视为失败, 仅记录并继续 — 过程映像字节数是最后一道闸门。

        static bool VerifyPdoAssignment(DarraEtherCAT.Slave slave, DriveProfile profile, int axisNo, Action<string> log, out string error)
        {
            error = null;
            // 校验 RxPDO 分配 (0x1C12) — 可读则比对 ESI 期望, 读不到则跳过 (设备 OD 可能不含映射结构)
            if (!VerifySideAssignment(slave, 0x1C12, profile.ExpectedRxPdo, axisNo, "RxPDO", log, out error)) return false;
            if (!VerifySideAssignment(slave, 0x1C13, profile.ExpectedTxPdo, axisNo, "TxPDO", log, out error)) return false;
            return true;
        }

        static bool VerifySideAssignment(DarraEtherCAT.Slave slave, ushort assignIndex, ushort[] expected, int axisNo,
            string sideName, Action<string> log, out string error)
        {
            error = null;
            uint count;
            if (!TrySdoReadU32(slave, assignIndex, 0, out count))
            {
                // 设备 OD 未提供映射结构 — 不是失败, ESI 布局仍为准 (厂商可能不写 PDO 结构到设备)
                log($"轴{axisNo + 1} {sideName} 0x{assignIndex:X4}:00 读不到 (设备 OD 可能不含映射结构) — 按 ESI 默认布局继续, 由过程映像字节数校验");
                return true;
            }
            if (count != expected.Length)
            {
                error = $"轴{axisNo + 1} {sideName} 分配数量不符: 0x{assignIndex:X4}:00={count}, ESI 期望 {expected.Length} — 实际 PDO 配置与 ESI 不一致, 拒绝连接";
                return false;
            }
            for (int i = 0; i < expected.Length; i++)
            {
                uint actual;
                if (!TrySdoReadU32(slave, assignIndex, (byte)(i + 1), out actual))
                {
                    log($"轴{axisNo + 1} {sideName} 0x{assignIndex:X4}:{i + 1:X2} 读不到 — 跳过该项校验");
                    continue;
                }
                if ((ushort)actual != expected[i])
                {
                    error = $"轴{axisNo + 1} {sideName} 分配条目[{i + 1}]不符: 实际 0x{actual:X4}, ESI 期望 0x{expected[i]:X4} — 实际 PDO 配置与 ESI 不一致, 拒绝连接";
                    return false;
                }
            }
            log($"轴{axisNo + 1} {sideName} 0x{assignIndex:X4} 分配与 ESI 一致 ({count} 项)");
            return true;
        }

        // ==================== CPR 证据解析 (SDO 实读, 读不出 = 未知, 绝不假设 10000) ====================

        // CPR 解析 (SDO 实读, 读不出 = 未知, 绝不假设 10000):
        //   1) 电机侧每转计数 — 厂商覆盖对象 (如 STF-EC 0x2604:00 Steps per Rev) 按既定优先级覆盖 CiA402 0x608F:01/:02;
        //   2) 齿轮比 0x6091:01/:02 (电机转数 / 输出轴转数) 必读;
        //   3) counts/输出轴转 = (电机侧每转计数 / 1) × (0x6091:01 / 0x6091:02)。
        // 任一必需子项读失败 / 分母为 0 / 值不合理 = CPR 未知 (-1), 不静默用 1 兜底。
        static int ResolveCpr(DarraEtherCAT.Slave slave, DriveProfile profile, int axisNo, Action<string> log)
        {
            // 电机侧每转计数: 厂商覆盖对象优先 (既定优先级), 否则 CiA402 0x608F:01/:02
            uint encIncrements = 0, encRevolutions = 0;
            bool haveMotorPerRev = false;

            foreach (var probe in profile.VendorCprObjects)
            {
                string[] parts = probe.Split(':');
                ushort idx = ushort.Parse(parts[0].Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                byte sub = byte.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                uint val;
                if (TrySdoReadU32(slave, idx, sub, out val) && val > 0 && val <= 1000000000)
                {
                    encIncrements = val;
                    encRevolutions = 1;
                    haveMotorPerRev = true;
                    log($"轴{axisNo + 1} CPR 证据: {probe} = {val} (厂商覆盖电机侧每转计数)");
                    break;
                }
                log($"轴{axisNo + 1} CPR 证据: {probe} 读不到或值非法 (val={val}), 改走 CiA402 0x608F:01/:02");
            }

            if (!haveMotorPerRev &&
                (!TrySdoReadU32(slave, 0x608F, 0x01, out encIncrements) ||
                 !TrySdoReadU32(slave, 0x608F, 0x02, out encRevolutions)))
            {
                log($"轴{axisNo + 1} CPR 未知 ({profile.CprNote}; 0x608F:01/:02 亦不可证) — 位置显示原始计数, 不假设每圈计数");
                return -1;
            }

            // 齿轮比 0x6091:01/:02 必读 — 读失败 / 分母 0 = 未知, 不静默按 1:1
            uint gearNumerator, gearDenominator;
            if (!TrySdoReadU32(slave, 0x6091, 0x01, out gearNumerator) ||
                !TrySdoReadU32(slave, 0x6091, 0x02, out gearDenominator) ||
                !TryComputeCpr(encIncrements, encRevolutions, gearNumerator, gearDenominator, out double countsPerOutputRev))
            {
                log($"轴{axisNo + 1} CPR 未知: 0x6091:01/:02 读不到, 或 0x608F:02 / 0x6091:02 为 0, 或换算结果不合理 — 位置显示原始计数");
                return -1;
            }

            int cpr = (int)Math.Round(countsPerOutputRev);
            log($"轴{axisNo + 1} CPR 证据: 电机侧={encIncrements}/{encRevolutions}, 0x6091={gearNumerator}/{gearDenominator} → {cpr} 计数/圈");
            return cpr;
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

        // ==================== HCFA DC Sync0 预备 (PreOp 钉 0x1C32:01/0x1C33:01=2, 读回验证) ====================
        // 依据 HCFA_X3E_QuarterTurn/HilRunner.TryPrepareHcfaDcSync0PreOp 已验证序列。
        // 60C2/6060 不在此处写 (HCFA 在 PreOp 写会被 BWR 清 SM; 本例 6060 在 PDO 内逐帧写)。

        bool PrepareHcfaDcSync0(DarraEtherCAT.Slave slave, int axisNo, out string error)
        {
            error = null;
            const uint DcSynchron = 2;
            uint sm2, sm3;
            bool have2 = TrySdoReadU32(slave, 0x1C32, 0x01, out sm2);
            bool have3 = TrySdoReadU32(slave, 0x1C33, 0x01, out sm3);
            Log($"轴{axisNo + 1} DC预备: 0x1C32:01={(have2 ? sm2.ToString() : "unread")} 0x1C33:01={(have3 ? sm3.ToString() : "unread")}");
            if (!have2 || sm2 != DcSynchron)
            {
                string err;
                if (!TrySdoWriteU16(slave, 0x1C32, 0x01, (ushort)DcSynchron, out err)) { error = $"轴{axisNo + 1} {err}"; return false; }
            }
            if (!have3 || sm3 != DcSynchron)
            {
                string err;
                if (!TrySdoWriteU16(slave, 0x1C33, 0x01, (ushort)DcSynchron, out err)) { error = $"轴{axisNo + 1} {err}"; return false; }
            }
            have2 = TrySdoReadU32(slave, 0x1C32, 0x01, out sm2);
            have3 = TrySdoReadU32(slave, 0x1C33, 0x01, out sm3);
            Log($"轴{axisNo + 1} DC预备读回: 0x1C32:01={(have2 ? sm2.ToString() : "unread")} 0x1C33:01={(have3 ? sm3.ToString() : "unread")}");
            if (!have2 || sm2 != DcSynchron || !have3 || sm3 != DcSynchron)
            {
                error = $"轴{axisNo + 1} DC Sync0 读回不符: 0x1C32:01/0x1C33:01 必须=2, 实际 {(have2 ? sm2.ToString() : "unread")}/{(have3 ? sm3.ToString() : "unread")}";
                return false;
            }
            return true;
        }

        // ==================== 连接 ====================

        async void btnConnect_Click(object sender, EventArgs e)
        {
            string deniPath = GetDeniPath();

            if (!File.Exists(deniPath))
            {
                MessageBox.Show($"配置文件不存在: {deniPath}\n请用主站 GUI 扫描真实从站, 导出 config.deni 放到该目录\n(详见 README.md)", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // 单消费者环前提: 上一会话的状态刷新线程必须已退出 (它可能正阻塞在 SDO 调用里, Join 曾超时)
            if (Volatile.Read(ref _consumerAlive))
            {
                Log("上一会话状态刷新线程尚未退出 (可能仍阻塞在 SDO 调用), 请稍后重试; 若持续出现请重启应用");
                MessageBox.Show("上一会话状态刷新线程尚未退出, 请稍后重试; 若持续出现请重启应用", "请稍候",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // 周期: 连接前折算成 cycleNs, 之后一切周期相关逻辑以它为准
            int cycleUs = (int)numCycleUs.Value;
            if (cycleUs <= 0) cycleUs = CYCLE_US_DEFAULT;
            if (cycleUs < CYCLE_US_MIN) cycleUs = CYCLE_US_MIN;
            if (cycleUs > CYCLE_US_MAX) cycleUs = CYCLE_US_MAX;
            uint cycleNs = (uint)cycleUs * 1000u;
            _cycleNs = cycleNs;
            RecalcCycleUnits();

            btnConnect.Enabled = false;
            btnDisconnect.Enabled = true;
            numCycleUs.Enabled = false;

            _connectCts = new CancellationTokenSource();
            var ct = _connectCts.Token;

            Log($"正在初始化主站 (CSP 同步轴模式, 周期 {cycleUs}us)...");

            DarraEtherCAT newMaster = null;
            string errorMsg = null;
            int slaveCount = 0;
            DriveProfile[] profiles = null;
            PdoLayout[] layouts = null;
            int[] cprs = null;
            bool[] modeInPdo = null;
            byte[][] inBufs = null;
            byte[][] outBufs = null;
            int[] initTargets = null;

            bool success = await Task.Run(() =>
            {
                try
                {
                    var buildResult = new DarraEtherCAT()
                        .SetENI(deniPath)
                        .EnableAutoStartup()
                        .Build();

                    if (!buildResult.Success)
                    {
                        errorMsg = $"主站初始化失败: {buildResult.Message}";
                        try { buildResult.Master?.Close(); } catch (Exception cex) { System.Diagnostics.Debug.WriteLine($"[Connect] 清理异常: {cex.Message}"); }
                        return false;
                    }

                    newMaster = buildResult.Master;
                    slaveCount = newMaster.SlaveCount;
                    if (slaveCount <= 0) { errorMsg = "未扫描到任何从站"; return false; }
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    // 周期: 任何状态转换前先设 LoopCycle 并读回验证 (与 HCFA_X3E_QuarterTurn 同口径)
                    newMaster.LoopCycle = cycleNs;
                    if (newMaster.LoopCycle != cycleNs)
                    {
                        errorMsg = $"LoopCycle 设定失败: 请求 {cycleNs}ns, 读回 {newMaster.LoopCycle}ns — 拒绝进入运动链路";
                        return false;
                    }
                    Log($"同步周期设定: LoopCycle = {cycleNs}ns ({cycleUs}us)");

                    if (!newMaster.SetState(EcState.PreOp)) { errorMsg = "PreOp 失败"; return false; }
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    profiles = new DriveProfile[slaveCount];
                    layouts = new PdoLayout[slaveCount];
                    cprs = new int[slaveCount];
                    modeInPdo = new bool[slaveCount];

                    // 逐轴 PreOp: 身份档案 → PDO 映射发现 → CSP 模式 → DC 预备/配置 → CPR 证据
                    for (int i = 0; i < slaveCount; i++)
                    {
                        if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }
                        var slave = newMaster.Slaves[i];

                        // ① 身份档案精确匹配 (Vendor/Product/Rev 三级, 未命中拒绝连接且无运动)
                        uint vid = slave.VendorId, pid = slave.ProductId, rev = slave.RevId;
                        var profile = DriveProfiles.MatchByVendorProduct(vid, pid);
                        if (profile == null)
                        {
                            errorMsg = $"轴{i + 1} 身份不符: VID=0x{vid:X8} PID=0x{pid:X8} REV=0x{rev:X8} 不匹配任何已知驱动档案 (禾川 HCFA X3E / FASTECH Ezi-SERVO2 / 鸣志 STF-EC)。拒绝连接, 不输出任何运动命令。";
                            return false;
                        }
                        if (!DriveProfiles.RevisionAccepted(profile, rev))
                        {
                            var known = new StringBuilder();
                            foreach (var r in profile.AcceptedRevisions) known.Append($"0x{r:X} ");
                            errorMsg = $"轴{i + 1} 修订号不符: {profile.Name} REV=0x{rev:X8}, 已知修订 [{known.ToString().Trim()}]。拒绝连接, 不输出任何运动命令。";
                            return false;
                        }
                        profiles[i] = profile;
                        Log($"轴{i + 1} 身份确认: {profile.Name} VID=0x{vid:X8} PID=0x{pid:X8} REV=0x{rev:X8}" +
                            (rev != profile.SpecRevision ? $" (REV 实测 {rev} ≠ 规格 {profile.SpecRevision}, 按已知实测变体接受)" : ""));

                        // ② PDO 布局权威 = ESI 默认映射 (设备 OD 可能不含映射结构); 0x1C12/0x1C13 仅校验实际分配
                        string err;
                        if (!VerifyPdoAssignment(slave, profile, i, Log, out err)) { errorMsg = err; return false; }
                        PdoLayout layout = profile.EsiLayout;
                        layouts[i] = layout;
                        modeInPdo[i] = layout.ModeOff >= 0;
                        Log($"轴{i + 1} PDO 布局 (ESI 默认): {layout.Describe()}");
                        Log($"轴{i + 1} PDO 尺寸: 输出 {layout.OutBytes}B 输入 {layout.InBytes}B; " +
                            $"偏移 控制字@{layout.CwOff} 目标位置@{layout.TargetOff} 状态字@{layout.SwOff} 实际位置@{layout.ActOff}" +
                            (layout.ModeOff >= 0 ? $" 模式@{layout.ModeOff}" : " 模式不在映射内") +
                            (layout.ErrOff >= 0 ? $" 错误码@{layout.ErrOff}" : " 错误码不在映射内"));

                        // ③ CSP 模式: 0x6060 在映射内 → 运行期逐帧写 8; 不在映射内 (如 Ezi CSP 映射) → PreOp SDO 置 8 读回
                        if (layout.ModeOff < 0)
                        {
                            if (!TrySdoWriteI8(slave, 0x6060, 0x00, 8, out err)) { errorMsg = $"轴{i + 1} CSP 模式设定失败: {err}"; return false; }
                            sbyte mode;
                            if (!TrySdoReadI8(slave, 0x6060, 0x00, out mode) || mode != 8)
                            { errorMsg = $"轴{i + 1} 0x6060 读回 ≠ 8 (实际 {mode}), CSP 模式未生效"; return false; }
                            Log($"轴{i + 1} 0x6060 不在 PDO 映射内, 已经 SDO 置 CSP=8 并读回验证");
                        }

                        // ④ HCFA DC Sync0 预备 (0x1C32:01/0x1C33:01=2, checked + 读回)
                        if (profile.NeedsDcSmSyncPrep && !PrepareHcfaDcSync0(slave, i, out err)) { errorMsg = err; return false; }

                        // ⑤ DC Sync0 = cycleNs (DC 能力从站必须配置成功; 无 DC 如实告警)
                        if (slave.HasDC)
                        {
                            if (profile.SkipManualDcConfig)
                            {
                                // Ezi 跳过手动 ConfigureDC: 过早武装 SYNC0 到进 OP 的空窗会撞 0x10F1 同步错误看门狗 (0x7500),
                                // 由 SetState(OP) 的 AutoStartup 武装 SYNC0 + 0x10F1:02=65535。
                                Log($"轴{i + 1} Ezi 跳过手动 ConfigureDC, 由 AutoStartup 武装 SYNC0 + 0x10F1:02=65535");
                            }
                            else if (!slave.ConfigureDC(cycleNs))
                            { errorMsg = $"轴{i + 1} ConfigureDC({cycleNs}ns) 返回失败 — CSP 同步依赖 DC Sync0, 拒绝连接"; return false; }
                            else
                            {
                                Log($"轴{i + 1} DC Sync0 = {cycleNs}ns 已配置");
                            }
                        }
                        else
                        {
                            Log($"轴{i + 1} 警告: 该从站无 DC 能力, 未配置 Sync0 (CSP 退化为 SM 事件同步, 同步精度下降)");
                        }

                        // ⑥ CPR 证据 (SDO 实读; 读不出 = 未知, 显示原始计数)
                        cprs[i] = ResolveCpr(slave, profile, i, Log);

                        // ⑦ roundSMOOTH1: 文档化平滑滤波启用 (仅档案声明的对象; 失败只记日志不拒连 — 降级现状仅位置输出)
                        if (profile.SmoothingFilterIndex != 0)
                        {
                            Log($"轴{i + 1} 速度前馈核对: 0x606B=Velocity Demand Value 只读(Tx), ESI 无 0x60FF/0x6071 — 无文档化前馈写入口, 保持仅位置输出 (不写未文档化对象)");
                            bool haveFilt = TrySdoReadU32(slave, profile.SmoothingFilterIndex, profile.SmoothingFilterSub, out uint filtBefore);
                            Log($"轴{i + 1} 平滑滤波核对: {profile.SmoothingFilterNote}; 当前值 {(haveFilt ? filtBefore.ToString() : "读不到")}");
                            if (!haveFilt)
                                Log($"轴{i + 1} 平滑滤波对象读不到 — 不盲写, 降级现状仅位置输出");
                            else if (filtBefore == 0)
                            {
                                if (TrySdoWriteI8(slave, profile.SmoothingFilterIndex, profile.SmoothingFilterSub, unchecked((sbyte)profile.SmoothingFilterValue), out string filtErr))
                                {
                                    TrySdoReadU32(slave, profile.SmoothingFilterIndex, profile.SmoothingFilterSub, out uint filtAfter);
                                    Log($"轴{i + 1} 平滑滤波已启用: 0x{profile.SmoothingFilterIndex:X4}:{profile.SmoothingFilterSub:X2} = {filtAfter} (写后读回)");
                                }
                                else
                                    Log($"轴{i + 1} 平滑滤波启用失败 ({filtErr}) — 降级现状仅位置输出, 不拒运行");
                            }
                            else
                                Log($"轴{i + 1} 平滑滤波已被现场设为 {filtBefore}, 非出厂默认 0 — 不覆盖现有调参");
                        }
                    }

                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }
                    if (!newMaster.SetState(EcState.SafeOp)) { errorMsg = "SafeOp 失败"; return false; }

                    // 尺寸自检 (映射推算 vs 过程映像实测) + 建帧缓冲 + 初始安全帧 (cw=0x0006, 目标=实际)
                    inBufs = new byte[slaveCount][];
                    outBufs = new byte[slaveCount][];
                    initTargets = new int[slaveCount];
                    for (int i = 0; i < slaveCount; i++)
                    {
                        var slave = newMaster.Slaves[i];
                        var layout = layouts[i];
                        if (slave.OutputsByteCount != layout.OutBytes || slave.InputsByteCount != layout.InBytes)
                        {
                            errorMsg = $"轴{i + 1} PDO 尺寸不符: 过程映像 输出{slave.OutputsByteCount}/输入{slave.InputsByteCount} 字节, " +
                                       $"映射推算 输出{layout.OutBytes}/输入{layout.InBytes} 字节 — DENI 与从站实际映射不一致, 请重新导出 config.deni";
                            return false;
                        }

                        // 模式 SDO 复核: 有驱动在 PreOp 写 0x6060 会被 BWR 清掉 (HCFA 实证), SafeOp 后读回不等于 8 就重写
                        if (!modeInPdo[i])
                        {
                            sbyte mode;
                            if (!TrySdoReadI8(slave, 0x6060, 0x00, out mode) || mode != 8)
                            {
                                string err;
                                if (!TrySdoWriteI8(slave, 0x6060, 0x00, 8, out err)) { errorMsg = $"轴{i + 1} SafeOp 后 CSP 模式重写失败: {err}"; return false; }
                                Log($"轴{i + 1} 0x6060 SafeOp 后复核为 {mode}, 已重写 8");
                            }
                        }

                        var inBuf = new byte[layout.InBytes];
                        var outBuf = new byte[layout.OutBytes];

                        // 输出影子预载: 保留映射内非接管对象的现值, 只接管 控制字/目标位置/模式
                        int copied, required;
                        var pre = new byte[layout.OutBytes];
                        var st = slave.CopyOutputPdo(pre, out copied, out required);
                        if (st == PdoIoStatus.Success && copied == layout.OutBytes)
                            Buffer.BlockCopy(pre, 0, outBuf, 0, layout.OutBytes);

                        st = slave.CopyInputPdo(inBuf, out copied, out required);
                        if (st != PdoIoStatus.Success || copied != layout.InBytes)
                        { errorMsg = $"轴{i + 1} SafeOp 后 CopyInputPdo 未返回精确 {layout.InBytes}B 快照 (status={st}, copied={copied})"; return false; }

                        int act = PdoCodec.ReadI32(inBuf, layout.ActOff);
                        PdoCodec.WriteU16(outBuf, layout.CwOff, 0x0006);          // 真实停机命令, 不写 0x0000
                        if (layout.ModeOff >= 0) PdoCodec.WriteI8(outBuf, layout.ModeOff, 8);
                        PdoCodec.WriteI32(outBuf, layout.TargetOff, act);          // 目标 = 实际, 防跳变
                        initTargets[i] = act;

                        st = slave.WriteOutputPdo(outBuf, out copied, out required);
                        if (st != PdoIoStatus.Success || copied != layout.OutBytes)
                        { errorMsg = $"轴{i + 1} SafeOp 安全帧写入未确认 (status={st}, written={copied}/{layout.OutBytes})"; return false; }

                        inBufs[i] = inBuf;
                        outBufs[i] = outBuf;
                    }

                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }
                    if (!newMaster.SetState(EcState.OP)) { errorMsg = "OP 失败"; return false; }

                    // OP 后再发一帧安全帧 (保持未使能: cw=0x0006 + 目标=实际); 连接绝不自动使能
                    for (int i = 0; i < slaveCount; i++)
                    {
                        var slave = newMaster.Slaves[i];
                        var layout = layouts[i];
                        int copied, required;
                        var st = slave.CopyInputPdo(inBufs[i], out copied, out required);
                        if (st != PdoIoStatus.Success || copied != layout.InBytes)
                        { errorMsg = $"轴{i + 1} OP 后 CopyInputPdo 失败 (status={st})"; return false; }
                        int act = PdoCodec.ReadI32(inBufs[i], layout.ActOff);
                        PdoCodec.WriteU16(outBufs[i], layout.CwOff, 0x0006);
                        if (layout.ModeOff >= 0) PdoCodec.WriteI8(outBufs[i], layout.ModeOff, 8);
                        PdoCodec.WriteI32(outBufs[i], layout.TargetOff, act);
                        initTargets[i] = act;
                        st = slave.WriteOutputPdo(outBufs[i], out copied, out required);
                        if (st != PdoIoStatus.Success || copied != layout.OutBytes)
                        { errorMsg = $"轴{i + 1} OP 后安全帧写入未确认 (status={st})"; return false; }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    errorMsg = ex.Message;
                    return false;
                }
            });

            if (!success || ct.IsCancellationRequested)
            {
                Log(errorMsg ?? "已取消");
                if (newMaster != null)
                {
                    var cleanup = newMaster;
                    newMaster = null;
                    _ = Task.Run(() => { try { cleanup.Close(); } catch (Exception cex) { System.Diagnostics.Debug.WriteLine($"[Connect] 后台清理异常: {cex.Message}"); } });
                }
                if (master == null)
                {
                    btnConnect.Enabled = true;
                    btnDisconnect.Enabled = false;
                    numCycleUs.Enabled = true;
                }
                return;
            }

            master = newMaster;

            // 建轴对象 (布局/档案/缓冲由连接任务产出, 这里一次性交接)
            var list = new List<AxisController>();
            for (int i = 0; i < slaveCount; i++)
            {
                int physAddr;
                try { physAddr = master.Slaves[i].ConfigAddr; } catch { physAddr = 0x1001 + i; }
                var a = new AxisController(i, physAddr);
                a.Profile = profiles[i];
                a.Layout = layouts[i];
                a.CprCounts = cprs[i];
                a.ModeInPdo = modeInPdo[i];
                a.InBuf = inBufs[i];
                a.OutBuf = outBufs[i];
                a.CurrentTarget = initTargets[i];
                a.DesiredTarget = initTargets[i];
                a.PrevTarget = initTargets[i];
                a.Base = initTargets[i];
                list.Add(a);
            }
            axes = list.ToArray();

            // 报警复位 (新会话清空历史 + 解锁)
            alarmMgr.Reset();
            _groupStopLatched = false;
            _wkcMissConsec = 0;

            // 虚拟主轴复位
            _masterPos = 0;
            _masterFrac = 0;
            _syncUnits = 0; _jogUnits = 0; _syncBaseUnits = 0; _masterAnchorQpc = 0; _appliedUnitsPerSec = 0;   // roundMTBASE1 时间基复位
            _syncRunning = false;
            _jogMasterDir = 0;
            _resyncRequested = false;
            ResetPdoTelemetry();   // B13/B14/B15: 实时拍统计与环形缓冲复位 (连接前回调未订阅、消费线程未启动, 无并发)
            RecalcCycleUnits();

            BuildAxisRows();

            RegisterEvents();
            DarraEtherCAT.Logs.SetFilter(LogCategory.Error, LogCategory.Warning, LogCategory.Message);
            _processedLogCount = DarraEtherCAT.Logs.Count;
            DarraEtherCAT.Logs.Updated += OnLogUpdated;

            isRunning = true;
            master.Events.ProcessDataCyclicSync += OnPdoCycle;   // 实时控制挂 PDO 周期回调, 随总线周期触发 (不再用 Thread.Sleep 自旋线程)
            _statusThread = new Thread(StatusUpdateLoop) { IsBackground = true };
            // 先占存活位再 Start: 旧线程若在 Join(500) 内未被调度, 重连闸门也不会误放第二个消费者
            Volatile.Write(ref _consumerAlive, true);
            try { _statusThread.Start(); }
            catch { Volatile.Write(ref _consumerAlive, false); throw; }

            grpMaster.Enabled = true;
            grpGlobal.Enabled = true;
            btnAllDisable.Enabled = true;                        // 急停去使能永远可用 (含组停闭锁期)
            lblStatus.Text = $"已连接 (CSP 同步轴 {cycleUs}us)";
            lblStatus.ForeColor = Color.Green;
            lblAxisCount.Text = $"轴数: {axes.Length}";
            Log($"连接成功 — {axes.Length} 轴, 先 [全部使能], 再 [启动同步] (连接后未使能, 目标=实际)");
        }

        // ==================== 事件 ====================

        void RegisterEvents()
        {
            // ⚠ SDK 事件的 slaveIndex 是 1-based (SOEM ec_slave[0]=主站, 从站 1..N); 我们的 axes[] 是 0-based。
            //   每个 per-slave 事件必须 ax = si - 1 + 边界保护, 否则报警键与 50ms 轮询(0-based)对不上 → latch 永不清。
            //   日志显示用 si 本身即为 1-based 轴号 (= ax+1), 不再 +1。

            // 主站掉 OP → 全网失控, 组停
            master.Events.StateChanged += (s, ev) =>
            {
                Log($"[状态] 主站: {ev.OldState} -> {ev.NewState}");
                if (IsCleanOP(ev.OldState) && !IsCleanOP(ev.NewState))
                {
                    alarmMgr.Enqueue(() => alarmMgr.Raise(-1, AlarmType.主站掉OP, AlarmSeverity.Fault, $"{ev.OldState}→{ev.NewState}"));
                    GroupStop(-1, "主站掉出 OP");
                }
            };
            // 从站掉出 OP (含 OP→SafeOp / OP→OP+Error)
            master.Events.SlaveStateChanged += (mi, si, os, ns) =>
            {
                Log($"[状态] 轴{si}: {os} -> {ns}");
                int ax = si - 1; if (ax < 0 || ax >= axes.Length) return;
                if (IsCleanOP(os) && !IsCleanOP(ns))
                {
                    alarmMgr.Enqueue(() => alarmMgr.Raise(ax, AlarmType.掉OP, AlarmSeverity.Fault, $"{os}→{ns}"));
                    GroupStop(ax, $"轴{si} 掉出 OP ({ns})");
                }
            };
            // Emergency: 错误寄存器 bit4(通讯错误)/bit5(厂商) = 故障, 否则警告
            master.Events.EmergencyEventDetailed += (s, e) =>
            {
                ushort si = e.SlaveIndex; ushort code = e.ErrorCode; ushort reg = e.ErrorReg;
                Log($"[紧急] 轴{si} 错误码: 0x{code:X4} reg=0x{reg:X2}");
                int ax = si - 1; if (ax < 0 || ax >= axes.Length) return;
                var sev = (reg & 0x30) != 0 ? AlarmSeverity.Fault : AlarmSeverity.Warning;
                alarmMgr.Enqueue(() => alarmMgr.Raise(ax, AlarmType.紧急码, sev, $"紧急码 0x{code:X4} reg=0x{reg:X2}"));
                if (sev == AlarmSeverity.Fault) GroupStop(ax, $"轴{si} 紧急事件 0x{code:X4}");
            };
            // 从站掉线
            master.Events.SlaveOffline += (si) =>
            {
                Log($"[离线] 轴{si} 已断开");
                int ax = si - 1; if (ax < 0 || ax >= axes.Length) return;
                alarmMgr.Enqueue(() => alarmMgr.Raise(ax, AlarmType.掉站, AlarmSeverity.Fault, "从站离线"));
                GroupStop(ax, $"轴{si} 掉站");
            };
            // 从站上线: 仅清离线报警, 禁止自动重使能 (需人工故障复位+使能)
            master.Events.SlaveOnline += (si) =>
            {
                Log($"[上线] 轴{si} 已恢复 (需人工 [全部故障复位]+[全部使能])");
                int ax = si - 1; if (ax < 0 || ax >= axes.Length) return;
                alarmMgr.Enqueue(() => alarmMgr.Clear(ax, AlarmType.掉站));
            };
            // PDO 丢帧 (全局): 连续 ≥ 阈值 = 故障
            master.Events.PDOFrameLoss += (mi, grp, con, tot) =>
            {
                Log($"[丢帧] 组{grp} 连续: {con}, 累计: {tot}");
                var sev = con >= PDO_LOSS_FAULT ? AlarmSeverity.Fault : AlarmSeverity.Warning;
                alarmMgr.Enqueue(() => alarmMgr.Raise(-1, AlarmType.丢帧, sev, $"连续{con} 累计{tot}"));
                if (sev == AlarmSeverity.Fault) GroupStop(-1, $"PDO 连续丢帧 {con}");
            };
            // DC 同步丢失 / 端口链路 / 冗余: 仅 Log。
            //   DC失步 / 链路断 报警由 50ms 轮询 (dc.IsInSync / dc.SyncTimeDifference / PrimaryLinkBroken / master.LinkState) 单一权威管理,
            //   避免"事件 Raise + 轮询 Clear"抢同一去重键导致状态抖动/漏报。
            master.Events.DCSyncLost += (mi, si, diffNs) => { Interlocked.Increment(ref _telSyncLostCount); Log($"[DC] 轴{si} 同步丢失 偏差 {diffNs}ns"); };
            master.Events.RedundancyModeChanged += (mi, oldMode, newMode) => Log($"[冗余] 模式 {oldMode} → {newMode}");
            master.Events.SlavePortLinkChanged += (mi, si, port, isUp) => Log($"[链路] 轴{si} 端口{port} {(isUp ? "Up" : "Down")}");
            // 从站身份不符 (接错型号; 全局 -1, 纯事件型 → [报警复位] 清)
            master.Events.SlaveIdentityMismatch += (s, args) =>
            {
                Log("[身份] 从站身份不符 (接错型号?)");
                alarmMgr.Enqueue(() => alarmMgr.Raise(-1, AlarmType.身份不符, AlarmSeverity.Fault, "从站身份不符(接错型号?)"));
                GroupStop(-1, "从站身份不符");
            };
        }

        // 组停: 同步运动一旦某轴 Fault, 继续动其它轴会撕裂机构 → 停主轴 + 全组受控停 + 闭锁。
        // 可从 事件回调线程 / UI 线程 调用 (只写 volatile 标志, 不碰 UI)。
        // B9: 去使能统一走受控停 (0x0002 斜坡 → QuickStopActive → 0x0000 Disable Voltage), 目标钳到实际位置。
        void GroupStop(int triggerAxis, string reason)
        {
            _syncRunning = false;
            _jogMasterDir = 0;
            var arr = axes;
            foreach (var a in arr) RequestControlledStop(a);
            _groupStopLatched = true;
            Log($"⛔ 组停: {reason} (已停主轴并全组受控停去使能, 闭锁中 — 排除后 [报警复位] 解锁)");
        }

        // 报警复位: 全轴无故障才清 latch + 物理清已恢复历史
        void btnAlarmAck_Click(object sender, EventArgs e)
        {
            // 先挡掉"活的驱动故障"(最常见): 状态字 Fault / 0x603F 错误码 → 提示先做 [全部故障复位]。
            foreach (var a in axes)
                if (IsFault(a.SnapStatusWord) || a.SnapErrorCode != 0)
                { Log("仍有轴处于驱动故障态, 请先 [全部故障复位] 再 [报警复位]"); return; }

            // 清所有激活闩(含纯事件型: 身份不符/主站掉OP/丢帧/紧急码 — 它们无周期 Clear 来源) + 解锁。
            // 若仍有"轮询类"活故障(掉站/AL/链路/跟随误差), 下个 50ms 周期会自动重新报警并重新组停 → 不能 ack 掉活故障。
            alarmMgr.ClearAllActiveAndPurge();
            _groupStopLatched = false;
            Log("报警已复位 (若故障源未排除将自动重新报警并组停)");
        }

        void OnLogUpdated()
        {
            try
            {
                lock (_logProcLock)
                {
                    var logs = DarraEtherCAT.Logs;
                    int total = logs.Count;
                    if (_processedLogCount > total) _processedLogCount = 0;
                    for (int i = _processedLogCount; i < total; i++)
                        Log($"[DLL] {logs[i]}");
                    _processedLogCount = total;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[OnLogUpdated] 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ==================== PDO 控制回调 (虚拟主轴推进 + 各轴按齿比跟随, 随总线周期触发) ====================
        // 运行期字节访问: CopyInputPdo 整帧读 → 偏移取字段 → StepSync 写影子缓冲 → WriteOutputPdo 整帧写。
        // 任一步 PDO IO 连续失败 → 置 PDO读写 闩 (50ms 消费侧报警), 不吞失败。

        // 实时回调壳: 只取入口/出口时间戳 → 控制核心 → 发布一拍原始样本。
        // 周期/耗时 EMA、偏离判定、限流日志全部在 50ms 消费线程 (DrainCycleSamples), 回调内零浮点统计/零分配。
        void OnPdoCycle(ushort mi)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            OnPdoCycleCore(mi);
            PublishCycleSample(t0, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        // ==================== 实时拍采样 / 延迟日志环 (回调 → 50ms 消费线程) ====================
        // 模式与 测试项目/TEST_DeniReconnect 的 Runtime/TraceRing 同口径: 生产者只写预分配槽位 + Volatile.Write,
        // 环满丢新并计数 (绝不阻塞实时拍); 折算/格式化/落盘/告警决策全在消费线程。

        /// <summary>回调尾部发布一拍原始时间戳 (入口/出口 QPC); 周期与回调耗时统计交给消费线程。</summary>
        void PublishCycleSample(long entryTs, long exitTs)
        {
            long w = _cycleRingWrite;
            if (w - Volatile.Read(ref _cycleRingRead) >= CYCLE_RING_CAPACITY)
            {
                Interlocked.Increment(ref _cycleRingDropped);   // 满: 丢新样本, 不阻塞实时拍
                return;
            }
            int i = (int)(w & CYCLE_RING_MASK);
            _cycleRing[i].EntryTs = entryTs;
            _cycleRing[i].ExitTs = exitTs;
            Volatile.Write(ref _cycleRingWrite, w + 1);
        }

        /// <summary>消费线程: 逐样本折算实现周期/回调耗时 EMA、偏离告警与超预算日志 (阈值与限流同原逐拍实现)。</summary>
        void DrainCycleSamples()
        {
            double freq = System.Diagnostics.Stopwatch.Frequency;
            int nowTick = Environment.TickCount;
            long dropped = Volatile.Read(ref _cycleRingDropped);
            if (dropped != _cycleRingDroppedSeen)
            {
                _cycleRingDroppedSeen = dropped;
                DiagLog($"[OnPdoCycle] 实时拍采样环满, 已丢弃 {dropped} 个样本 (消费线程停摆)");
            }

            while (true)
            {
                long r = _cycleRingRead;
                if (r == Volatile.Read(ref _cycleRingWrite)) break;
                CycleSample s = _cycleRing[(int)(r & CYCLE_RING_MASK)];
                Volatile.Write(ref _cycleRingRead, r + 1);

                // 回调耗时 EMA + 峰值 + 超预算限流日志 (原 B14 逻辑, 口径不变)
                double cbNs = (s.ExitTs - s.EntryTs) * 1_000_000_000.0 / freq;
                if (cbNs > 0 && cbNs < 1e9)
                {
                    _cbEmaNs += (cbNs - _cbEmaNs) / 16.0;
                    _cbEmaNsShow = (int)_cbEmaNs;
                    if ((int)cbNs > _cbPeakNsShow) _cbPeakNsShow = (int)cbNs;
                    if (cbNs > CB_BUDGET_NS)
                    {
                        _cbOverCount++;
                        if (unchecked(nowTick - _cbOverLogTick) >= 1000)   // 超预算日志限流 1s, 不刷屏
                        {
                            _cbOverLogTick = nowTick;
                            HandlePdoLogEvent(new PdoLogItem { Kind = PdoLogKind.CbOverBudget, Cycle = Volatile.Read(ref _pdoCycle), Count = _cbOverCount, Value = cbNs });
                        }
                    }
                }

                // 实现周期 EMA + 偏离配置 >1% 边沿/持续日志 (原 B13 逻辑, 阈值不变)
                long ts = s.EntryTs;
                if (_cyclePrevTs != 0)
                {
                    double dtNs = (ts - _cyclePrevTs) * 1_000_000_000.0 / freq;
                    if (dtNs > 0 && dtNs < 1e9)                    // 丢拍长间隔不污染 EMA
                    {
                        _cycleEmaNs += (dtNs - _cycleEmaNs) / 16.0;
                        _cycleEmaNsShow = (int)_cycleEmaNs;
                        bool over = Math.Abs(_cycleEmaNs - _cycleNs) / _cycleNs > 0.01;
                        if (over != _cycleDevActive)
                        {
                            _cycleDevActive = over;
                            _cycleDevLogTick = nowTick;
                            HandlePdoLogEvent(new PdoLogItem { Kind = over ? PdoLogKind.CycleDevStart : PdoLogKind.CycleDevEnd, Value = _cycleEmaNs });
                        }
                        else if (over && unchecked(nowTick - _cycleDevLogTick) >= 5000)
                        {
                            _cycleDevLogTick = nowTick;
                            HandlePdoLogEvent(new PdoLogItem { Kind = PdoLogKind.CycleDevPersist, Value = _cycleEmaNs });
                        }
                    }
                }
                _cyclePrevTs = ts;
            }
        }

        /// <summary>实时回调 → 消费线程的延迟日志: 只写预分配槽位, 无分配/无锁; 满则丢新并计数。</summary>
        void PdoLogEnqueue(PdoLogItem item)
        {
            long w = _pdoLogWrite;
            if (w - Volatile.Read(ref _pdoLogRead) >= PDO_LOG_CAPACITY)
            {
                Interlocked.Increment(ref _pdoLogDropped);   // 满: 丢本条, 绝不阻塞实时拍
                return;
            }
            _pdoLogRing[(int)(w & PDO_LOG_MASK)] = item;
            Volatile.Write(ref _pdoLogWrite, w + 1);
        }

        bool PdoLogTryDequeue(out PdoLogItem item)
        {
            long r = _pdoLogRead;
            if (r == Volatile.Read(ref _pdoLogWrite)) { item = default(PdoLogItem); return false; }
            int idx = (int)(r & PDO_LOG_MASK);
            item = _pdoLogRing[idx];
            _pdoLogRing[idx] = default(PdoLogItem);   // 清槽位: 不滞留异常引用/堆栈, 防跨会话扎根
            Volatile.Write(ref _pdoLogRead, r + 1);
            return true;
        }

        /// <summary>消费线程: 落地实时回调投递的结构化日志; 环满丢弃如实上报, 绝不静默。</summary>
        void DrainPdoLogs()
        {
            long dropped = Volatile.Read(ref _pdoLogDropped);
            if (dropped != _pdoLogDroppedSeen)
            {
                _pdoLogDroppedSeen = dropped;
                DiagLog($"[OnPdoCycle] 回调日志环满, 已丢弃 {dropped} 条 (消费线程停摆?)");
            }
            while (PdoLogTryDequeue(out PdoLogItem evt))
                HandlePdoLogEvent(evt);
        }

        /// <summary>连接前复位实时拍统计与环形缓冲 (此时回调未订阅、消费线程未启动, 无并发)。</summary>
        void ResetPdoTelemetry()
        {
            _cyclePrevTs = 0; _cycleEmaNs = 0; _cycleEmaNsShow = 0; _cycleDevActive = false; _cycleDevLogTick = 0;
            _cbEmaNs = 0; _cbEmaNsShow = 0; _cbPeakNsShow = 0; _cbOverCount = 0; _cbOverLogTick = 0;
            _cycleRingRead = 0; _cycleRingWrite = 0; _cycleRingDropped = 0; _cycleRingDroppedSeen = 0;
            _pdoLogRead = 0; _pdoLogWrite = 0; _pdoLogDropped = 0; _pdoLogDroppedSeen = 0;
            Array.Clear(_pdoLogRing, 0, _pdoLogRing.Length);   // 清上一会话残留 (含异常引用)
        }

        /// <summary>日志事件落地 (仅在消费线程): 字符串格式化/日志入队/诊断落盘全部发生在这里, 不在实时回调。</summary>
        void HandlePdoLogEvent(PdoLogItem evt)
        {
            switch (evt.Kind)
            {
                case PdoLogKind.CycleDevStart:
                    Log($"实现周期 {evt.Value / 1000:F1}µs 偏离配置 {_cycleNs / 1000}µs 超 1% (主站调度抖动或上位机过载)");
                    break;
                case PdoLogKind.CycleDevEnd:
                    Log($"实现周期已回到 {evt.Value / 1000:F1}µs (配置 {_cycleNs / 1000}µs)");
                    break;
                case PdoLogKind.CycleDevPersist:
                    Log($"实现周期持续偏离: {evt.Value / 1000:F1}µs vs 配置 {_cycleNs / 1000}µs (>1%)");
                    break;
                case PdoLogKind.CbOverBudget:
                    Log($"PDO 回调耗时 {evt.Value / 1000:F1}µs 超 {CB_BUDGET_NS / 1000}µs 预算 (累计 {evt.Count} 次) — 检查回调内是否混入非实时杂务");
                    break;
                case PdoLogKind.ControlledStopTimeout:
                    Log($"轴{evt.Axis + 1} 受控停等待 QuickStopActive 超时 (2s), 收尾 0x0000 Disable Voltage");
                    break;
                case PdoLogKind.PosJumpLatch:   // roundEZIREC1
                    Log($"轴{evt.Axis + 1} 位置突变/故障隔离: 跳变 {evt.Count} 计数, sw=0x{evt.Sw:X4} (0x603F=0x{evt.Code:X4}) — 已受控停, 跳变值拒计入跟随误差");
                    break;
                case PdoLogKind.PosJumpRecovery:   // roundEZIREC1
                    Log($"轴{evt.Axis + 1} 故障恢复重定基: 触发 sw=0x{evt.Sw:X4} (0x603F=0x{evt.Code:X4}), 位置跳变 {evt.Count} 计数, Base {evt.Value2} → {evt.Value3} (目标已重置, 跳变值未计入跟随误差)");
                    break;
                case PdoLogKind.PdoException:
                    {
                        string stk = evt.Ex.StackTrace ?? "";
                        if (stk.Length > 500) stk = stk.Substring(0, 500);
                        DiagLog($"[OnPdoCycle] 异常中断当拍输出 (累计 {evt.Count} 次, PDO 周期 #{evt.Cycle}) {evt.Ex.GetType().Name}: {evt.Ex.Message} | {stk}");
                        Log($"PDO 控制回调异常 x{evt.Count} ({evt.Ex.GetType().Name}: {evt.Ex.Message}) — 当拍输出中断, 详情见 logs 诊断文件");
                        break;
                    }
            }
        }

        void OnPdoCycleCore(ushort mi)
        {
            // 实时回调只保留: 虚拟主轴时间基算术 + 各轴 PDO 整帧读写/状态机 + 快照发布。
            // 实现周期/回调耗时统计与日志决策已移到消费线程 (DrainCycleSamples), 这里不再做浮点 EMA/限流/格式化。
            try
            {
                var m = master;
                if (m == null || !isRunning) return;

                {
                    var arr = axes;
                    Interlocked.Increment(ref _pdoCycle);

                    // ① 启动同步时重新快照各轴 Base + 主轴清零 (PDO 线程内完成, 保证原子)
                    // roundMTBASE1: 清零同时锚定时间基 t0 (启动/恢复均经此块 → t0 恢复时重置)
                    if (_resyncRequested)
                    {
                        _resyncRequested = false;
                        _masterPos = 0;
                        _masterFrac = 0;
                        _syncUnits = 0;
                        _jogUnits = 0;
                        _syncBaseUnits = 0;
                        _appliedUnitsPerSec = _masterUnitsPerSec;
                        _masterAnchorQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                        for (int i = 0; i < arr.Length; i++)
                        {
                            int raw = PdoCodec.ReadI32(arr[i].InBuf, arr[i].Layout.ActOff);
                            arr[i].Base = raw;
                            arr[i].CurrentTarget = raw;
                            arr[i].GraceResetPending = true;
                        }
                    }

                    // ② 推进虚拟主轴 (roundMTBASE1 时间基: 同步段 = 速率 × (now − t0) 幂等重算,
                    //    丢拍追赶补跑的回调算出同一时刻目标 → 双步变单步滞后且不丢步;
                    //    点动段按住逐回调累加 (手动态语义不变)。小数全精度保留, 写目标时才截断)
                    long nowQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (_syncRunning)
                    {
                        if (_masterAnchorQpc == 0) { _masterAnchorQpc = nowQpc; _appliedUnitsPerSec = _masterUnitsPerSec; }   // 停→走边沿: 恢复时重锚 t0
                        else if (_appliedUnitsPerSec != _masterUnitsPerSec)
                        {
                            _syncBaseUnits += _appliedUnitsPerSec * (nowQpc - _masterAnchorQpc) / System.Diagnostics.Stopwatch.Frequency;   // 速率变更: 已走时间按旧速率折叠, 新速率只向后生效
                            _masterAnchorQpc = nowQpc;
                            _appliedUnitsPerSec = _masterUnitsPerSec;
                        }
                        _syncUnits = _syncBaseUnits + _appliedUnitsPerSec * (nowQpc - _masterAnchorQpc) / System.Diagnostics.Stopwatch.Frequency;
                    }
                    else if (_masterAnchorQpc != 0)
                    {
                        _syncBaseUnits = _syncUnits;   // 走→停边沿: 已推进量定格, 不随时间增长
                        _masterAnchorQpc = 0;
                    }
                    int jog = _jogMasterDir;
                    if (jog != 0) _jogUnits += jog * _jogUnitsPerCycle;
                    double desired = _syncUnits + _jogUnits;
                    _masterPos = (long)Math.Floor(desired);
                    _masterFrac = desired - _masterPos;
                    long masterPos = _masterPos;

                    // ③ 各轴按 Base + masterPos * Ratio 跟随
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var a = arr[i];
                        var layout = a.Layout;
                        var slave = m.Slaves[a.SlaveIndex];

                        // 读输入帧 (整帧快照)
                        int copied, required;
                        var st = slave.CopyInputPdo(a.InBuf, out copied, out required);
                        if (st != PdoIoStatus.Success || copied != layout.InBytes)
                        {
                            // 输入帧不可信 (B11 去抖): 单次瞬态不停组 — 去抖窗内 (与跟随误差同款 50ms/_feConsecN)
                            // 重发上一拍有效输出帧 (输出保持); 连续失败满窗才改发停机命令 0x0006, 不再带旧目标运动。
                            a.HasLastActPos = false;   // roundEZIREC1: 帧失败打断"相邻拍"连续性 → 下一好帧重建基线, 防丢帧爆发后跨多拍差值误判位置突变
                            if (++a.PdoIoErrors >= _feConsecN)
                            {
                                PdoCodec.WriteU16(a.OutBuf, layout.CwOff, 0x0006);
                                if (layout.ModeOff >= 0) PdoCodec.WriteI8(a.OutBuf, layout.ModeOff, 8);
                            }
                            slave.WriteOutputPdo(a.OutBuf, out copied, out required);
                            if (a.PdoIoErrors >= PDO_IO_ERR_N) a.AlarmPdoIo = true;
                            continue;
                        }

                        ushort sw = PdoCodec.ReadU16(a.InBuf, layout.SwOff);
                        int actPos = PdoCodec.ReadI32(a.InBuf, layout.ActOff);

                        StepSync(a, masterPos, sw, actPos);

                        st = slave.WriteOutputPdo(a.OutBuf, out copied, out required);
                        if (st != PdoIoStatus.Success || copied != layout.OutBytes)
                        {
                            if (++a.PdoIoErrors >= PDO_IO_ERR_N) a.AlarmPdoIo = true;
                        }
                        else if (a.PdoIoErrors != 0)
                        {
                            a.PdoIoErrors = 0;
                            a.AlarmPdoIo = false;
                        }

                        a.SnapStatusWord = sw;
                        a.SnapActualPosition = actPos;
                        a.SnapActualVelocity = layout.VelOff >= 0 ? PdoCodec.ReadI32(a.InBuf, layout.VelOff) : 0;
                        a.SnapErrorCode = layout.ErrOff >= 0 ? PdoCodec.ReadU16(a.InBuf, layout.ErrOff) : (ushort)0;
                        // 状态名是纯显示派生值: 不在实时回调格式化, 消费线程按 SnapStatusWord 解析 (StatusUpdateLoop)

                        // 模式显示监控 (D9): 0x6061 在映射内则逐帧核对 CSP=8, 不符立即闩 (50ms 组停)
                        if (layout.ModeDispOff >= 0)
                        {
                            sbyte modeDisp = PdoCodec.ReadI8(a.InBuf, layout.ModeDispOff);
                            a.AlarmModeMismatch = modeDisp != 8;
                        }

                        // —— 报警检测 (PDO 热路径: 只置 volatile 闩, 不锁/不碰 UI; 决策与呈现在 50ms 消费侧) ——
                        long fe = (long)actPos - a.DesiredTarget;   // 跟随误差 = 实际 - 本周期下发目标 (long, 防溢出)
                        // roundEZIREC1: 隔离期内 0x6064 冻结/跳变值不可信 → 拒计入跟随误差快照 (保持最后可信值)
                        if (!a.PosJumpLatch) a.SnapFollowError = fe;
                        // roundEZIREC1: 隔离期内不进稳态 (SyncStartCycle/FollowErrConsec 全复位, 不判跟随误差)
                        bool eligibleNow = a.ServoEnabled && IsOperationEnabled(sw) && Math.Abs(a.Ratio) > double.Epsilon && !a.FaultReset && !a.PosJumpLatch;
                        if (!eligibleNow) { a.SyncStartCycle = 0; a.FollowErrConsec = 0; }
                        else if (a.SyncStartCycle == 0 || a.GraceResetPending) { a.SyncStartCycle = _pdoCycle; a.GraceResetPending = false; a.FollowErrConsec = 0; }
                        bool pastGrace = eligibleNow && a.SyncStartCycle != 0 && (_pdoCycle - a.SyncStartCycle) >= _graceCycles;
                        a.SyncEligible = pastGrace;
                        if (pastGrace) a.WasEligible = true;

                        // 跟随误差阈值随速度自适应: CSP 下实际天然滞后目标 ~一个周期增量(=masterStep×Ratio),
                        // 高速/大齿比时固定 5000 会误报 → 阈值 = 静态值 + 4×|本周期目标增量| (long 防溢出)。
                        long cmdDelta = a.DesiredTarget - a.PrevTarget;
                        a.PrevTarget = a.DesiredTarget;
                        long effLimit = a.FollowErrLimit + 4L * Math.Abs(cmdDelta);

                        // A 跟随误差 (过 grace 才判, 连续超限去抖 — 去抖周期数按 cycleNs 折算)
                        if (pastGrace)
                        {
                            if (Math.Abs(fe) > effLimit) { if (++a.FollowErrConsec >= _feConsecN) a.AlarmFollowError = true; }
                            else { a.FollowErrConsec = 0; a.AlarmFollowError = false; }
                        }
                        else a.AlarmFollowError = false;

                        // B 驱动故障 / 同步中掉 OP (PDO 内零拷贝量, 即时)
                        a.AlarmFault = IsFault(sw) || a.SnapErrorCode != 0;
                        // 掉OP 仅在"用户仍要它使能 且 非故障复位中"才判, 否则用户主动去使能/故障复位会误报。
                        a.AlarmDropEnable = a.WasEligible && !IsOperationEnabled(sw) && a.ServoEnabled && !a.FaultReset;

                        // 去使能 / 故障复位 → 复位本轴同步监控 (防 latch 残留 + 防故障复位误报掉OP)
                        if (!a.ServoEnabled || a.FaultReset) { a.WasEligible = false; a.AlarmFollowError = false; a.AlarmDropEnable = false; a.FollowErrConsec = 0; }
                    }

                }
            }
            catch (Exception ex)
            {
                // B10: 异常中断当拍输出 → 限流记错 (首次 + 每 100 次一条, 不刷屏), 详情落诊断文件, 绝不静默吞
                // B15: 回调内只做原子计数 + 预分配环入队 (异常引用 + emit 时计数/周期号), 格式化/落盘在消费线程
                long exCount = Interlocked.Increment(ref _pdoExCount);
                if (exCount == 1 || exCount % 100 == 0)
                    PdoLogEnqueue(new PdoLogItem { Kind = PdoLogKind.PdoException, Cycle = _pdoCycle, Count = exCount, Ex = ex });
            }
        }

        // roundEZIREC1: 重定基统一语义 (同一功能同一处理): 锚点瞬时 目标==实际, 与启动时 Base=actual-at-start 同义。
        // 直接 Base=actPos 在 masterPos≠0 时会把基值错位 masterPos×Ratio (目标基值错位 → 恢复即跳进跟随误差),
        // 一律用使能边沿 D2 同款反推。
        static void ReanchorBaseBumpless(AxisController a, long masterPos, int actPos)
        {
            a.Base = actPos - (long)Math.Round(masterPos * a.Ratio);
        }

        // CSP 同步轴: CiA402 使能握手 (0x06→0x07→0x0F), 使能后按齿比跟随虚拟主轴。
        // 未使能 / 等待 / 故障中, 一律下发 0x0006 (真实停机命令) 且目标位置恒等于当前实际位置 (无跳变)。
        // 组停/急停先去 StepControlledStop (0x0002 → 0x0000), 收尾后 ServoEnabled=false 才落到这里的常态停机分支。
        // 模式 0x6060 在 PDO 内则逐帧写 8 (不在映射内时已在 PreOp 经 SDO 置 8)。
        void StepSync(AxisController a, long masterPos, ushort sw, int actPos)
        {
            var layout = a.Layout;
            if (layout.ModeOff >= 0) PdoCodec.WriteI8(a.OutBuf, layout.ModeOff, 8);
            ushort cw = 0x0006;                      // 默认/停机命令: 非使能分支统一真实 CiA402 shutdown, 不写 0x0000

            // —— roundEZIREC1: 故障/位置突变 检测→隔离→恢复重定基 (Ezi 故障恢复缺陷: 0x6064 冻结在开机值后跳回实时值,
            //    恢复路径直接拿跳变后实际值当基值 → 跳变全进跟随误差。检测判据: sw 故障位 bit3 (0x0008)
            //    或 相邻可信拍 0x6064 差值超物理可能阈值 = 期望最大轴速×周期×10 (带绝对下限)。) ——
            if (a.HasLastActPos)
            {
                long jump = (long)actPos - a.LastActPos;
                double maxStep = (_maxMasterUnitsPerCycle + _jogUnitsPerCycle) * Math.Abs(a.Ratio) * POS_JUMP_MARGIN;
                long jumpLimit = maxStep >= POS_JUMP_FLOOR ? (long)maxStep : POS_JUMP_FLOOR;
                bool faultBit = (sw & 0x0008) != 0;
                if (faultBit || Math.Abs(jump) > jumpLimit)
                {
                    if (!a.PosJumpLatch)
                    {
                        // 首次触发: 立即停用该轴输出 (走已有受控停路径) + 置报警闩 (50ms 消费侧 RaiseFault→组停闭锁)
                        a.PosJumpLatch = true;
                        a.AlarmPosJump = true;
                        a.PosJumpMag = jump;
                        a.PosJumpSw = sw;
                        a.PosJumpErrCode = layout.ErrOff >= 0 ? PdoCodec.ReadU16(a.InBuf, layout.ErrOff) : (ushort)0;
                        RequestControlledStop(a);
                        PdoLogEnqueue(new PdoLogItem { Kind = PdoLogKind.PosJumpLatch, Axis = a.SlaveIndex, Cycle = _pdoCycle, Count = jump, Code = a.PosJumpErrCode, Sw = sw });
                    }
                    else if (Math.Abs(jump) > jumpLimit)
                    {
                        a.PosJumpMag = jump;   // 已隔离中的再跳变: 只更新量级 (恢复日志如实报), 不逐拍入队防刷屏
                    }
                }
            }
            a.LastActPos = actPos;
            a.HasLastActPos = true;

            // 恢复: sw 回到可使能态 → 必须重定 Base + 重置目标, 不许沿用故障前 Base。
            // 语义与启动时 Base=actual-at-start / 使能边沿 D2 一致: 锚点瞬时目标==实际 (masterPos 非零时反推补偿)。
            // 恢复拍自身已过上面突变检测 (否则会被重新闩), 即"恢复后首个可信实际值"。
            if (a.PosJumpLatch &&
                (IsSwitchOnDisabled(sw) || IsReadyToSwitchOn(sw) || IsSwitchedOn(sw) || IsOperationEnabled(sw)))
            {
                a.BaseBeforeReanchor = a.Base;
                ReanchorBaseBumpless(a, masterPos, actPos);
                a.CurrentTarget = actPos;
                a.DesiredTarget = actPos;
                a.PrevTarget = actPos;
                a.GraceResetPending = true;   // 恢复后重过宽限: 跳变残值不进稳态/跟随误差
                a.PosJumpLatch = false;
                a.AlarmPosJump = false;
                PdoLogEnqueue(new PdoLogItem
                {
                    Kind = PdoLogKind.PosJumpRecovery, Axis = a.SlaveIndex, Cycle = _pdoCycle,
                    Count = a.PosJumpMag, Value2 = a.BaseBeforeReanchor, Value3 = a.Base,
                    Code = a.PosJumpErrCode, Sw = a.PosJumpSw
                });
            }

            // 使能边沿 bumpless: 进入使能握手前把 Base 快照到当前实际, 防止目标跳变 (D2)
            bool enabledNow = a.ServoEnabled && !a.FaultReset;
            if (enabledNow && !a.LastServoEnabled)
            {
                a.Base = actPos - (long)Math.Round(masterPos * a.Ratio);
                a.CurrentTarget = actPos;
                a.DesiredTarget = actPos;
                a.PrevTarget = actPos;
                a.GraceResetPending = true;
                if (a.Profile.ClearSyncErrOnReset) a.SyncErrClearPending = true;   // 使能边沿: 保守清 0x10F1:01
            }
            a.LastServoEnabled = enabledNow;

            // 齿比变化 bumpless: 在周期边界用当前目标反推 Base, 目标不跳变 (D6)
            // B12: 重定基超 int32 范围 → 拒改 (保持原齿比) 并置闩报错, 不许静默跳过
            if (a.RatioChangePending)
            {
                a.RatioChangePending = false;
                long baseFromTarget = a.DesiredTarget - (long)Math.Round(masterPos * a.PendingRatio);
                if (baseFromTarget < int.MinValue || baseFromTarget > int.MaxValue)
                {
                    a.RatioRejectPending = true;   // 50ms 消费侧报错 + 回写显示
                }
                else
                {
                    a.Ratio = a.PendingRatio;
                    a.Base = baseFromTarget;
                    a.GraceResetPending = true;
                }
            }

            long desired = a.Base + (long)Math.Round(masterPos * a.Ratio);
            if (desired < int.MinValue || desired > int.MaxValue)
            {
                a.AlarmTargetSat = true;
                desired = desired < int.MinValue ? int.MinValue : int.MaxValue;
            }
            else a.AlarmTargetSat = false;
            a.DesiredTarget = desired;

            if (a.FaultReset)
            {
                cw = 0x80; a.FaultReset = false; a.CurrentTarget = actPos; a.DesiredTarget = actPos;
                // 复位脉冲(0x80)只清 Fault 位: 计数器本体 0x10F1:01 顶在上限会复位完立刻再报 → 一并请求清 0
                if (a.Profile.ClearSyncErrOnReset) a.SyncErrClearPending = true;
            }
            else if (a.QuickStopRequest || a.QuickStopPhase != 0)
            {
                // B9 受控停: 0x0002 Quick Stop 按 0x6085 斜坡减速 → QuickStopActive → 0x0000 Disable Voltage, 全程目标=实际
                cw = StepControlledStop(a, sw);
                a.CurrentTarget = actPos; a.DesiredTarget = actPos; ReanchorBaseBumpless(a, masterPos, actPos);   // roundEZIREC1: 防 masterPos≠0 基值错位
            }
            else if (IsFault(sw)) { /* 故障态等 [全部故障复位] 0x80; 停机命令照发 */ a.CurrentTarget = actPos; a.DesiredTarget = actPos; }
            else if (!a.ServoEnabled) { a.CurrentTarget = actPos; a.DesiredTarget = actPos; ReanchorBaseBumpless(a, masterPos, actPos); }   // roundEZIREC1
            else if ((sw & 0x4F) == 0x00) { /* NotReadyToSwitchOn: 等待, 停机命令照发 */ a.CurrentTarget = actPos; a.DesiredTarget = actPos; }
            else if (IsSwitchOnDisabled(sw)) { cw = 0x06; a.CurrentTarget = actPos; a.DesiredTarget = actPos; ReanchorBaseBumpless(a, masterPos, actPos); }   // roundEZIREC1
            else if (IsReadyToSwitchOn(sw)) { cw = 0x07; a.CurrentTarget = actPos; a.DesiredTarget = actPos; }
            else if (IsSwitchedOn(sw)) { cw = 0x0F; a.CurrentTarget = actPos; a.DesiredTarget = actPos; }
            else if (IsOperationEnabled(sw))
            {
                // 同步轴核心: 目标 = 基准 + 主轴位置 × 齿比 (long 计算, 饱和报警 D3)。
                // 齿比 1:1 → 各轴目标增量一致 (同一数据点同时映射); 齿比 ≠ 1 → 电子齿轮; 负齿比 → 反向。
                a.CurrentTarget = (int)desired;
                cw = 0x0F;
            }

            PdoCodec.WriteU16(a.OutBuf, layout.CwOff, cw);
            PdoCodec.WriteI32(a.OutBuf, layout.TargetOff, a.CurrentTarget);
            a.SnapTargetPosition = a.CurrentTarget;
        }

        // B9 受控停请求 — 全部去使能(急停)/组停/断开/关窗唯一停机入口 (同一功能同一处理):
        // 不直接写 cw/断力矩, 由 PDO 状态机 StepControlledStop 走 0x0002 斜坡 → 0x0000 Disable Voltage。
        static void RequestControlledStop(AxisController a)
        {
            a.QuickStopRequest = true;
        }

        // B9 受控停状态机 (仅 PDO 线程): 返回本拍控制字。
        // 0x0002 Quick Stop 按 0x6085 斜坡减速 → sw 确认 QuickStopActive → 0x0000 Disable Voltage 回 SwitchOnDisabled。
        // 收尾不能用 0x0006: DS402 在 QuickStopActive 只接受 0x0F (回 OperationEnabled) 或 0x0000 (Disable Voltage),
        // 发 0x0006 驱动会停在 QuickStopActive, 后续 SafeStopConfirm 必然等到超时。
        // 等待有界 (2s), 超时/故障/本就未使能直接收尾, 不许卡死在中间态。
        ushort StepControlledStop(AxisController a, ushort sw)
        {
            if (a.QuickStopPhase == 0)
            {
                a.QuickStopRequest = false;                 // 消费请求
                if (IsOperationEnabled(sw))
                {
                    a.QuickStopPhase = 1;
                    a.QuickStopCyclesLeft = Math.Max(2, (int)(2_000_000_000L / _cycleNs)); // 2s 有界等待
                }
                else a.QuickStopPhase = 2;                  // 未使能/握手/故障: 无需斜坡, 直接收尾
            }
            if (a.QuickStopPhase == 1)
            {
                if ((sw & 0x6F) == 0x07) a.QuickStopPhase = 2;                 // QuickStopActive: 斜坡已停
                else if (IsFault(sw) || (sw & 0x4F) == 0x00) a.QuickStopPhase = 2; // 故障/未就绪: 直接收尾
                else if (--a.QuickStopCyclesLeft <= 0)
                {
                    a.QuickStopPhase = 2;
                    // B14: 超时日志入延迟环 (回调内不做字符串拼接), 文案在 50ms 消费线程格式化
                    PdoLogEnqueue(new PdoLogItem { Kind = PdoLogKind.ControlledStopTimeout, Axis = a.SlaveIndex });
                }
                else return 0x0002;
            }
            a.ServoEnabled = false;                          // 收尾: 去使能; 后续常态停机分支发 0x0006 (SwitchOnDisabled→ReadyToSwitchOn, 仍无力矩)
            a.QuickStopPhase = 0;
            return 0x0000;                                   // 合法迁移: QuickStopActive --Disable Voltage--> SwitchOnDisabled
        }

        // ==================== UI 刷新 ====================

        void StatusUpdateLoop()
        {
            try { StatusUpdateLoopCore(); }
            finally { Volatile.Write(ref _consumerAlive, false); }   // 退出即清存活标志: 重连闸门依赖它保证单消费者
        }

        void StatusUpdateLoopCore()
        {
            while (isRunning)
            {
                try
                {
                    var arr = axes;
                    var m = master;

                    // B15 实时拍采样与延迟日志: 先于阻塞性 SDO/诊断轮询落地, 防一次 SDO 卡顿让遥测停更并撑爆环
                    DrainCycleSamples();
                    DrainPdoLogs();

                    // —— 报警决策 (后台线程; alarmMgr 内部加锁线程安全; 不碰 UI) ——
                    alarmMgr.DrainPending();                 // 落地事件回调队列
                    DetectAlarms(arr, m);                    // PDO 闩 + SDK 属性轮询 + WKC/链路
                    ServiceSyncErrCounterClears(arr, m);     // 0x10F1:01 清零 (PDO 置闩, 本线程 SDO, 不进实时回调)
                    ServiceRatioRejects(arr);                // B12 齿比变更被拒: 报错 + 回写显示

                    // 状态名是显示派生值: 按快照状态字在本线程解析 (原在实时回调内逐轴格式化, 已移出)
                    for (int i = 0; i < arr.Length; i++)
                        arr[i].SnapDriveState = ParseDriveState(arr[i].SnapStatusWord);

                    long masterPos = _masterPos;
                    bool sync = _syncRunning;
                    // BeginInvoke(异步) 而非 Invoke(同步): 否则断开时 UI 线程 Join 本线程会与本线程的同步 Invoke 互等死锁。
                    BeginInvoke(new Action(() =>
                    {
                        // 虚拟主轴无物理编码器, 按原始计数显示 (不假设每圈脉冲数)
                        lblMasterPos.Text = $"主轴位置: {masterPos} 计数" + (sync ? "  ● 同步中" : "");
                        lblMasterPos.ForeColor = sync ? Color.SeaGreen : Color.DimGray;

                        // B13 实现周期显示: 偏离配置 >1% 标橙; B14 附回调耗时 EMA/峰值, 超 100µs 预算标橙
                        int rns = _cycleEmaNsShow;
                        int cbE = _cbEmaNsShow;
                        int cbP = _cbPeakNsShow;
                        lblRealizedCycle.Text = rns > 0
                            ? $"实现周期: {rns / 1000.0:F1}µs (配置 {_cycleNs / 1000}µs) | 回调: {cbE / 1000.0:F1}µs 峰值 {cbP / 1000.0:F1}µs"
                            : "实现周期: -";
                        lblRealizedCycle.ForeColor = (rns > 0 && Math.Abs((double)rns - _cycleNs) > _cycleNs * 0.01) || cbE > CB_BUDGET_NS
                            ? Color.DarkOrange : Color.DimGray;

                        for (int i = 0; i < arr.Length && i < gridAxes.Rows.Count; i++)
                        {
                            var a = arr[i];
                            ushort sw = a.SnapStatusWord;
                            var row = gridAxes.Rows[i];
                            row.Cells[COL_STATE].Value = a.SnapDriveState;
                            row.Cells[COL_SW].Value = $"0x{sw:X4}";
                            row.Cells[COL_ACTPOS].Value = FormatPosition(a.SnapActualPosition, a.CprCounts);
                            row.Cells[COL_TGTPOS].Value = FormatPosition(a.SnapTargetPosition, a.CprCounts);
                            row.Cells[COL_VEL].Value = a.SnapActualVelocity.ToString();
                            row.Cells[COL_ENABLED].Value = a.ServoEnabled ? "ON" : "off";

                            var stateCell = row.Cells[COL_STATE];
                            if (IsFault(sw) || a.SnapErrorCode != 0) stateCell.Style.ForeColor = Color.Firebrick;
                            else if (IsOperationEnabled(sw)) stateCell.Style.ForeColor = Color.SeaGreen;
                            else stateCell.Style.ForeColor = Color.DimGray;

                            // 出问题的轴整行淡红; 正常复位白底
                            bool bad = IsFault(sw) || a.SnapErrorCode != 0 || a.AlarmFollowError || a.AlarmDropEnable || a.AlarmPdoIo;
                            row.DefaultCellStyle.BackColor = bad ? Color.FromArgb(252, 235, 235) : Color.White;
                        }

                        RefreshAlarmUI();
                    }));
                }
                catch (ObjectDisposedException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StatusUpdateLoop] ObjectDisposedException: {ex.Message}");
                }
                catch (InvalidOperationException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StatusUpdateLoop] InvalidOperationException: {ex.Message}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StatusUpdateLoop] 异常: {ex.GetType().Name}: {ex.Message}");
                }
                Thread.Sleep(50);
            }
        }

        // 后台线程: 据 PDO 闩 + SDK 属性轮询 升/降报警 (alarmMgr 线程安全)
        void DetectAlarms(AxisController[] arr, DarraEtherCAT m)
        {
            if (_dcInSyncSince == null || _dcInSyncSince.Length != arr.Length)
            { _dcInSyncSince = new long[arr.Length]; _dcAlarmActive = new bool[arr.Length]; }
            for (int i = 0; i < arr.Length; i++)
            {
                var a = arr[i];
                // —— 来自 PDO 热路径的闩 (同步类) ——
                if (a.AlarmFollowError) RaiseFault(i, AlarmType.跟随误差, $"跟随误差 {a.SnapFollowError} 脉冲 > 限值 {a.FollowErrLimit}");
                else alarmMgr.Clear(i, AlarmType.跟随误差);
                if (a.AlarmDropEnable) RaiseFault(i, AlarmType.掉OP, "同步运行中掉出 OperationEnabled");
                else alarmMgr.Clear(i, AlarmType.掉OP);
                if (a.AlarmFault) RaiseFault(i, AlarmType.驱动故障, $"状态字Fault 或 错误码 0x{a.SnapErrorCode:X4}");
                else alarmMgr.Clear(i, AlarmType.驱动故障);
                if (a.AlarmPdoIo) RaiseFault(i, AlarmType.PDO读写, $"PDO 整帧读/写连续失败 ≥{PDO_IO_ERR_N} 次");
                else alarmMgr.Clear(i, AlarmType.PDO读写);
                if (a.AlarmTargetSat) RaiseFault(i, AlarmType.目标饱和, $"目标位置超出 int32 范围, 已钳位");
                else alarmMgr.Clear(i, AlarmType.目标饱和);
                if (a.AlarmModeMismatch) RaiseFault(i, AlarmType.模式不符, "ModesOfOperationDisplay ≠ 8 (CSP)");
                else alarmMgr.Clear(i, AlarmType.模式不符);
                // roundEZIREC1: 位置突变/故障隔离报警 (走报警闩→RaiseFault→组停路径; 隔离中保持报警, 恢复重定基后清)
                if (a.AlarmPosJump) RaiseFault(i, AlarmType.位置突变, $"位置突变/故障隔离中 (跳变 {a.PosJumpMag} 计数, sw=0x{a.PosJumpSw:X4} 0x603F=0x{a.PosJumpErrCode:X4}) — 跳变值已拒计入跟随误差");
                else alarmMgr.Clear(i, AlarmType.位置突变);

                // —— SDK 托管属性轮询 (50ms 安全) ——
                if (m == null) continue;
                try
                {
                    var slave = m.Slaves[a.SlaveIndex];
                    if (slave.IsLost || slave.State != EcState.OP) RaiseFault(i, AlarmType.掉站, $"State={slave.State} IsLost={slave.IsLost}");
                    else alarmMgr.Clear(i, AlarmType.掉站);

                    var al = slave.ErrorCode;                 // EcALState
                    if (al != EcALState.NoError) alarmMgr.Raise(i, AlarmType.AL状态, AlarmSeverity.Fault, $"AL: {al}");
                    else alarmMgr.Clear(i, AlarmType.AL状态);

                    if (slave.PrimaryLinkBroken) alarmMgr.Raise(i, AlarmType.链路断, AlarmSeverity.Fault, "主链路断开");
                    else if (slave.SecondaryLinkBroken) alarmMgr.Raise(i, AlarmType.链路断, AlarmSeverity.Warning, "副链路断开");
                    else alarmMgr.Clear(i, AlarmType.链路断);

                    // DC: 偏差超过半周期 (随周期折算) = 故障组停; 仅未锁 = 警告 (启动过程正常)。
                    // A2 消费端保守门槛: IsInSync 对参考钟是合成 TRUE 且无新鲜度 (native 三态接口未就绪),
                    // 清报警须 IsInSync=TRUE 且持续 ≥500ms 才生效, 期间一次不健康即重新计时; 清除记一条日志。
                    var dc = slave.Diagnostics.DC;
                    int? diff = dc.SyncTimeDifference;
                    if (diff.HasValue && Math.Abs(diff.Value) > _dcFaultThresholdNs)
                    {
                        _dcInSyncSince[i] = 0;
                        _dcAlarmActive[i] = true;
                        RaiseFault(i, AlarmType.DC失步, $"DC偏差 {diff.Value}ns > 阈值 {_dcFaultThresholdNs}ns (半周期)");
                    }
                    else if (!dc.IsInSync)
                    {
                        _dcInSyncSince[i] = 0;
                        _dcAlarmActive[i] = true;
                        alarmMgr.Raise(i, AlarmType.DC失步, AlarmSeverity.Warning, $"DC未同步 偏差 {(diff.HasValue ? diff.Value.ToString() : "?")}ns");
                    }
                    else
                    {
                        long nowT = DateTime.Now.Ticks;
                        if (_dcInSyncSince[i] == 0) _dcInSyncSince[i] = nowT;
                        if (nowT - _dcInSyncSince[i] >= DC_CLEAR_SUSTAIN_TICKS)
                        {
                            if (_dcAlarmActive[i])
                            {
                                _dcAlarmActive[i] = false;
                                Log($"轴{i + 1} DC失步 报警清除 (IsInSync 持续 ≥500ms 且偏差在阈内)");
                            }
                            alarmMgr.Clear(i, AlarmType.DC失步);
                        }
                        // 持续窗未满: 保持现状, 不清不升 (防合成 TRUE 立即清报警)
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[DetectAlarms] 轴{i + 1} 轮询异常: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // —— 主站级: 链路 + WKC (单次, 不分轴) ——
            if (m == null) return;
            try
            {
                var ls = m.LinkState;
                if (ls == EcLinkState.Disconnected) RaiseFault(-1, AlarmType.链路断, "主站链路断开");
                else if (ls == EcLinkState.PrimaryOnly || ls == EcLinkState.SecondaryOnly) alarmMgr.Raise(-1, AlarmType.链路断, AlarmSeverity.Warning, $"链路降级 {ls}");
                else alarmMgr.Clear(-1, AlarmType.链路断);

                // SDK: GetGroup*WKC(masterIndex, group) 是 static。masterIndex 须用实例的 MasterNumber(≥1, 0 是保留),
                // group 用 1(默认组; 0 被 native 拒)。exp 拿不到(返 0)时下面 exp>0 守卫自动静默, 不误报。
                ushort exp = DarraEtherCAT.GetGroupExpectedWKC(m.MasterNumber, 1);
                ushort act = DarraEtherCAT.GetGroupActualWKC(m.MasterNumber, 1);
                if (exp > 0 && act < exp)
                {
                    // WKC 易错点: 实测 < 期望 = 有从站没响应。报警并由 slave.IsLost 逐轴定位;
                    // 不要停 OP、不要改期望 WKC、不要去使能还在响应的轴。WKC=0 也不等于线缆断了。
                    _wkcMissConsec++;
                    var sev = _wkcMissConsec >= PDO_LOSS_FAULT ? AlarmSeverity.Fault : AlarmSeverity.Warning;
                    alarmMgr.Raise(-1, AlarmType.WKC短缺, sev, $"实测WKC {act} < 期望 {exp} (连续{_wkcMissConsec})");
                }
                else { _wkcMissConsec = 0; alarmMgr.Clear(-1, AlarmType.WKC短缺); }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DetectAlarms] 主站轮询异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 0x10F1:01 同步错误计数器清零 (Ezi 0x7500 latch 保守清除):
        // PDO 线程在故障复位脉冲(0x80)/使能边沿后置 SyncErrClearPending 闩, 本 50ms 线程消费做 SDO 写 0。
        // 先清闩再写: 防写期间并发新请求被覆盖丢失。写失败只记日志不中断 — 不是所有驱动都实现该对象 (abort 属正常能力差异)。
        void ServiceSyncErrCounterClears(AxisController[] arr, DarraEtherCAT m)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                var a = arr[i];
                if (!a.SyncErrClearPending) continue;
                a.SyncErrClearPending = false;
                if (m == null) continue;
                try
                {
                    var slave = m.Slaves[a.SlaveIndex];
                    string err;
                    if (TrySdoWriteU16(slave, 0x10F1, 0x01, 0, out err))
                        Log($"轴{i + 1} 同步错误计数器 0x10F1:01 已清 0 (0x7500 latch 防复位后再报)");
                    else
                        Log($"轴{i + 1} 同步错误计数器 0x10F1:01 清零未成功 ({err}) — 该驱动可能未实现此对象, 只记日志不中断");
                }
                catch (Exception ex)
                {
                    string stk = ex.StackTrace ?? "";
                    if (stk.Length > 500) stk = stk.Substring(0, 500);
                    Log($"轴{i + 1} 清 0x10F1:01 异常 {ex.GetType().Name}: {ex.Message} | {stk} — 只记日志不中断");
                }
            }
        }

        // B12 齿比变更被拒消费 (PDO 置闩, 50ms 线程): 报错 + 表格显示回写为生效齿比, 不许静默跳过
        void ServiceRatioRejects(AxisController[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                var a = arr[i];
                if (!a.RatioRejectPending) continue;
                a.RatioRejectPending = false;
                Log($"轴{i + 1} 齿比变更被拒绝: 重定基超出 int32 范围, 保持原齿比 {a.Ratio:F3} (请调整齿比或主轴位置后重试)");
                int rowIdx = i;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (rowIdx < gridAxes.Rows.Count)
                            gridAxes.Rows[rowIdx].Cells[COL_RATIO].Value = a.Ratio.ToString("F3", CultureInfo.InvariantCulture);
                    }));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ServiceRatioRejects] 回写显示失败: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // 升故障级报警 + (首次)触发组停闭锁
        void RaiseFault(int axis, AlarmType type, string msg)
        {
            alarmMgr.Raise(axis, type, AlarmSeverity.Fault, msg);
            if (!_groupStopLatched) GroupStop(axis, $"{(axis < 0 ? "主站" : "轴" + (axis + 1))} {type}");
        }

        // ==================== 报警 UI ====================

        void InitAlarmGrid()
        {
            gridAlarms.AutoGenerateColumns = false;
            gridAlarms.Columns.Clear();
            AddAlarmCol("时间", 64);
            AddAlarmCol("轴", 44);
            AddAlarmCol("严重度", 60);
            AddAlarmCol("类型", 96);
            var msg = new DataGridViewTextBoxColumn { HeaderText = "消息", ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill };
            gridAlarms.Columns.Add(msg);
            AddAlarmCol("状态", 64);
        }

        void AddAlarmCol(string header, int width)
        {
            gridAlarms.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = header, Width = width, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        // UI 线程 (Invoke 内) 调用: 刷新横幅 + 报警列表
        void RefreshAlarmUI()
        {
            alarmMgr.Snapshot(out int active, out int faults, out _, out string top);
            int hist = alarmMgr.HistoryCount();

            if (active == 0)
            {
                pnlAlarmBanner.BackColor = Color.FromArgb(223, 240, 216);
                lblAlarmBanner.ForeColor = Color.SeaGreen;
                lblAlarmBanner.Text = "● 无报警 — 系统正常";
            }
            else
            {
                bool fault = faults > 0;
                pnlAlarmBanner.BackColor = fault ? Color.FromArgb(248, 215, 218) : Color.FromArgb(255, 243, 205);
                lblAlarmBanner.ForeColor = fault ? Color.Firebrick : Color.DarkOrange;
                lblAlarmBanner.Text = (fault ? "⛔ 报警(故障): " : "▲ 报警(警告): ") + (top ?? "");
            }
            lblAlarmCount.Text = $"激活:{active}  故障:{faults}  历史:{hist}";
            btnAlarmAck.Enabled = (active > 0 || hist > 0);
            btnAllDisable.Enabled = true;    // 急停去使能任何时刻可用 (含组停闭锁/报警期)

            var rows = alarmMgr.BuildRowsIfDirty();
            if (rows == null) return;
            gridAlarms.Rows.Clear();
            foreach (var en in rows)
            {
                int r = gridAlarms.Rows.Add();
                var row = gridAlarms.Rows[r];
                row.Cells[ACOL_TIME].Value = en.Time.ToString("HH:mm:ss");
                row.Cells[ACOL_AXIS].Value = en.AxisNo < 0 ? "主站" : (en.AxisNo + 1).ToString();
                row.Cells[ACOL_SEV].Value = en.Sev == AlarmSeverity.Fault ? "故障" : en.Sev == AlarmSeverity.Warning ? "警告" : "信息";
                row.Cells[ACOL_TYPE].Value = en.Type.ToString();
                row.Cells[ACOL_MSG].Value = en.Message;
                row.Cells[ACOL_STATE].Value = en.Active ? "激活" : "已恢复";
                if (en.Active && en.Sev == AlarmSeverity.Fault) { row.DefaultCellStyle.BackColor = Color.FromArgb(248, 215, 218); row.DefaultCellStyle.ForeColor = Color.Firebrick; }
                else if (en.Active && en.Sev == AlarmSeverity.Warning) { row.DefaultCellStyle.BackColor = Color.FromArgb(255, 243, 205); row.DefaultCellStyle.ForeColor = Color.DarkOrange; }
                else row.DefaultCellStyle.ForeColor = Color.Silver;
            }
        }

        // ==================== 断开 (安全停机优先) ====================

        void btnDisconnect_Click(object sender, EventArgs e) { Disconnect(); }

        // 先 Join UI 刷新线程再 Close: 防止 DetectAlarms/StatusUpdateLoop 正访问 m.Slaves[...] 时 native 被释放 → UAF/AV。
        // PDO 控制回调 OnPdoCycle 走 SDK 实时线程, 在安全停确认后才退订 (见 Disconnect/OnFormClosing)。
        // StatusUpdateLoop 用 BeginInvoke(异步)刷 UI, 故 UI 线程 Join 它不会与其 Invoke 互等死锁。
        void JoinWorkers()
        {
            var t2 = _statusThread;
            _statusThread = null;
            try { t2?.Join(500); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[JoinWorkers] {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 安全停机确认: 断开不是简单停命令 — 全组请求去使能后, PDO 回调保持存活继续逐帧下发
        // 受控停帧 (0x0002 斜坡 → QuickStopActive → 0x0000 Disable Voltage), 有界等待状态字确认全部轴
        // 退出使能 (SwitchOnDisabled / ReadyToSwitchOn / Fault / NotReady 均为功率级关断态),
        // 再补发一帧最终 disable PDO 并确认写入成功, 之后才允许退订/关闭。
        bool SafeStopConfirm()
        {
            var arr = axes;
            if (arr.Length == 0) return true;
            Log("安全停机: 下发 CiA402 受控停命令 (0x0002 斜坡 → 0x0000 Disable Voltage), 等待各轴退出使能...");
            int waited = 0;
            while (waited < SAFE_STOP_WAIT_MS)
            {
                bool anyUnsafe = false;
                foreach (var a in arr)
                {
                    ushort sw = a.SnapStatusWord;
                    // 安全判据 = 功率级关断 (无力矩)。SwitchOnDisabled 与 ReadyToSwitchOn 都满足:
                    // 收尾 0x0000 把轴送回 SwitchOnDisabled, 紧随其后的常态停机命令 0x0006 会合法迁到
                    // ReadyToSwitchOn (仍功率级关断) — 若不接受它, 等待必然拖到 2s 超时。
                    // SwitchedOn / OperationEnabled / QuickStopActive 仍有功率级, 不在接受集内。
                    if (!(IsSwitchOnDisabled(sw) || IsReadyToSwitchOn(sw) || IsFault(sw) || (sw & 0x4F) == 0x00))
                    { anyUnsafe = true; break; }
                }
                if (!anyUnsafe)
                {
                    Log($"安全停机: 已确认全部轴退出使能 ({waited}ms)");
                    break;
                }
                Thread.Sleep(10);
                waited += 10;
            }
            if (waited >= SAFE_STOP_WAIT_MS)
                Log($"安全停机: 等待超时 ({SAFE_STOP_WAIT_MS}ms), 仍有轴未退出使能 — 仍补发最终 disable 帧");

            // 最终 disable PDO: 必须确认一帧成功写入, 才允许关闭通道 (D4)。
            // 用 0x0000 Disable Voltage (QuickStopActive 下唯一合法的去使能迁移), 让轴停在 SwitchOnDisabled。
            bool allFinalWriteOk = true;
            foreach (var a in arr)
            {
                var layout = a.Layout;
                try
                {
                    PdoCodec.WriteU16(a.OutBuf, layout.CwOff, 0x0000);
                    if (layout.ModeOff >= 0) PdoCodec.WriteI8(a.OutBuf, layout.ModeOff, 8);
                    PdoCodec.WriteI32(a.OutBuf, layout.TargetOff, a.SnapActualPosition);
                    int copied = 0, required = 0;
                    var st = master != null ? master.Slaves[a.SlaveIndex].WriteOutputPdo(a.OutBuf, out copied, out required) : PdoIoStatus.Failed;
                    if (st != PdoIoStatus.Success || copied != layout.OutBytes)
                    {
                        allFinalWriteOk = false;
                        Log($"安全停机: 轴{a.SlaveIndex + 1} 最终 disable PDO 写入未确认 (status={st}, written={copied}/{layout.OutBytes})");
                    }
                }
                catch (Exception ex)
                {
                    allFinalWriteOk = false;
                    Log($"安全停机: 轴{a.SlaveIndex + 1} 最终 disable PDO 异常 {ex.GetType().Name}: {ex.Message}");
                }
            }
            return allFinalWriteOk;
        }

        void Disconnect()
        {
            try { _connectCts?.Cancel(); }
            catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"[Disconnect] CTS 已释放: {ex.Message}"); }
            catch (Exception ex) { Console.WriteLine($"[Disconnect] CTS Cancel 异常: {ex.Message}"); }

            _syncRunning = false;
            _jogMasterDir = 0;
            foreach (var a in axes) { RequestControlledStop(a); a.FaultReset = false; }

            // 安全停机在退订前: PDO 回调此刻仍存活, 逐帧写停机命令直到状态字确认 (有界)
            bool safeStopped;
            try { safeStopped = SafeStopConfirm(); }
            catch (Exception ex)
            {
                safeStopped = false;
                Console.WriteLine($"[Disconnect] 安全停机异常: {ex.Message}");
            }
            if (!safeStopped)
            {
                Log("断开中止: 最终 disable PDO 未确认写入, 保持连接以便重试 (安全优先)");
                return;
            }

            isRunning = false;
            try { if (master != null) master.Events.ProcessDataCyclicSync -= OnPdoCycle; }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Disconnect] 退订 PDO 回调异常: {ex.Message}"); }

            try { DarraEtherCAT.Logs.Updated -= OnLogUpdated; } catch (Exception ex) { Console.WriteLine($"[Disconnect] 取消日志订阅异常: {ex.Message}"); }

            JoinWorkers();
            try { DarraEtherCAT.Abort(); } catch (Exception ex) { Console.WriteLine($"[Disconnect] Abort 异常: {ex.Message}"); }

            var m = master;
            master = null;
            if (m != null)
            {
                Task.Run(() =>
                {
                    try { m.Close(); } catch (Exception ex) { Console.WriteLine($"[Disconnect] Close异常: {ex.Message}"); }
                });
            }

            axes = new AxisController[0];
            gridAxes.Rows.Clear();

            btnConnect.Enabled = true;
            btnDisconnect.Enabled = false;
            numCycleUs.Enabled = true;
            grpMaster.Enabled = false;
            grpGlobal.Enabled = false;
            lblStatus.Text = "未连接";
            lblStatus.ForeColor = Color.Gray;
            lblAxisCount.Text = "轴数: -";
            lblMasterPos.Text = "主轴位置: -";
            lblMasterPos.ForeColor = Color.DimGray;
            lblRealizedCycle.Text = "实现周期: -";
            lblRealizedCycle.ForeColor = Color.DimGray;

            _groupStopLatched = false;
            pnlAlarmBanner.BackColor = Color.FromArgb(238, 238, 238);
            lblAlarmBanner.ForeColor = Color.DimGray;
            lblAlarmBanner.Text = "● 未连接";
            lblAlarmCount.Text = "激活:0  故障:0  历史:0";
            btnAlarmAck.Enabled = false;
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

        // B10 诊断文件日志: 带时间戳落 exe 同目录 logs/diag_yyyyMMdd.log; 文件不可写时退化 Trace 输出, 不吞
        static readonly object _diagLogLock = new object();

        static void DiagLog(string message)
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
            System.Diagnostics.Trace.WriteLine(line);
            try
            {
                lock (_diagLogLock)
                {
                    string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(Path.Combine(dir, $"diag_{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DiagLog] 写诊断文件失败: {ex.GetType().Name}: {ex.Message}");
            }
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

            if (txtLog.TextLength > LOG_MAX_TEXT)
            {
                string text = txtLog.Text;
                int cutAt = text.IndexOf('\n', text.Length / 2);
                if (cutAt > 0) txtLog.Text = text.Substring(cutAt + 1);
                txtLog.SelectionStart = txtLog.TextLength;
                txtLog.ScrollToCaret();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            StopTelemetry();   // 先停遥测, 避免关闭过程中读已释放的主站
            _logFlushTimer?.Stop();
            _logFlushTimer?.Dispose();

            try { _connectCts?.Cancel(); }
            catch (ObjectDisposedException ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] CTS 已释放: {ex.Message}"); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] CTS Cancel 异常: {ex.Message}"); }
            try { DarraEtherCAT.Logs.Updated -= OnLogUpdated; } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] 取消日志订阅异常: {ex.Message}"); }

            // 与 Disconnect 同一条安全路径: 先请求全组去使能, 保持 PDO 回调写停机帧直到确认退出 OperationEnabled (有界)
            _syncRunning = false;
            _jogMasterDir = 0;
            foreach (var a in axes) { RequestControlledStop(a); a.FaultReset = false; }
            try { SafeStopConfirm(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] 安全停机异常: {ex.Message}"); }

            isRunning = false;
            try { if (master != null) master.Events.ProcessDataCyclicSync -= OnPdoCycle; }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] 退订 PDO 回调异常: {ex.Message}"); }
            JoinWorkers();
            try { DarraEtherCAT.Abort(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] Abort 异常: {ex.Message}"); }

            var m = master;
            master = null;
            if (m != null)
            {
                try { m.Close(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] m.Close 异常: {ex.Message}"); }
            }
            base.OnFormClosing(e);
        }
    }
}
