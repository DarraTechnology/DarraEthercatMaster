using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DarraEtherCAT_Master;
using static DarraEtherCAT_Master.LogCategory;

namespace STF_EC_CSP_PP
{
    // ==================== STF-EC 步进驱动器 PDO (CiA 402, Profile 402) ====================
    // 通用伺服启动参考 (CiA 402 / PDO / DENI, 本例为鸣志 STF-EC 多轴):
    // DENI: 不可手工编辑, 须主站 GUI 扫描真实从站后导出。轴数 = master.SlaveCount, 界面按扫描结果适配。
    //       本驱动默认 PDO 已含 CSP/PP 全部对象, 因此两种模式共用一份 DENI, 运行时切 0x6060 即可。
    // PDO:  Pack=1; 字段顺序必须与 DENI 条目逐字节一致, 不可调换。RxPDO 29 字节 (0x1600~0x1603),
    //       TxPDO 35 字节 (0x1A00~0x1A03)。注意 0x1A00 错误码在前、状态字在后。
    //       出厂默认 RxPDO 往往只有 11 字节, PreOp 必须经 CoE 把 0x1C12/0x1C13 重映成完整 4+4, 否则结构体对不上。
    // CiA402: 控制字 0x6040 走 0x06→0x07→0x0F, 故障复位 0x80; 连接后不自动使能; 未使能时目标=实际, 防跳变。
    //   CSP: 每个从站 ConfigureDC 启用 Sync0 (= master.LoopCycle, 本案例 DENI 导出件为 1ms), 0x6060 = 8
    //   PP : Free Run 同步 (SM2/SM3 SyncType = 0), 0x6060 = 1; 新设定点靠控制字 bit4, 不要套 CSP 时序。

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct STF_Output  // 29 字节 (RxPDO 0x1600+0x1601+0x1602+0x1603)
    {
        // 0x1600
        public ushort ControlWord;          // 0x6040:0  UINT
        public sbyte ModesOfOperation;      // 0x6060:0  SINT   (CSP=8 / PP=1)
        public int TargetPosition;          // 0x607A:0  DINT
        // 0x1601
        public uint ProfileVelocity;        // 0x6081:0  UDINT  (PP 轮廓速度)
        public uint ProfileAcceleration;    // 0x6083:0  UDINT
        public uint ProfileDeceleration;    // 0x6084:0  UDINT
        // 0x1602
        public int TargetVelocity;          // 0x60FF:0  DINT   (PV 模式用, 本例不使用)
        // 0x1603
        public uint PhysicalOutputs;        // 0x60FE:1  UDINT  (数字输出)
        public ushort TouchProbeFunction;   // 0x60B8:0  UINT
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct STF_Input  // 35 字节 (TxPDO 0x1A00+0x1A01+0x1A02+0x1A03)
    {
        // 0x1A00  (注意: STF-EC 此 PDO 错误码在前, 状态字在后)
        public ushort ErrorCode;                // 0x603F:0  UINT
        public ushort StatusWord;               // 0x6041:0  UINT
        public sbyte ModesOfOperationDisplay;   // 0x6061:0  SINT
        // 0x1A01
        public int PositionActualValue;         // 0x6064:0  DINT
        // 0x1A02
        public int VelocityActualValue;         // 0x606C:0  DINT
        // 0x1A03
        public uint DigitalInputs;              // 0x60FD:0  UDINT
        public ushort TouchProbeStatus;         // 0x60B9:0  UINT
        public int TouchProbe1PosValue;         // 0x60BA:0  DINT
        public int TouchProbe1NegValue;         // 0x60BB:0  DINT
        public int TouchProbe2PosValue;         // 0x60BC:0  DINT
        public int TouchProbe2NegValue;         // 0x60BD:0  DINT
    }

    /// <summary>
    /// 单个轴的控制状态 (UI 线程写控制变量, PDO 线程写快照, 互不阻塞)
    /// </summary>
    sealed class AxisController
    {
        public readonly int SlaveIndex;
        public readonly int PhysAddr;
        public AxisController(int idx, int physAddr) { SlaveIndex = idx; PhysAddr = physAddr; }

        // 控制 (UI 写, PDO 读)
        public volatile bool ServoEnabled;
        public volatile bool FaultReset;
        public volatile int DesiredPosition;
        public volatile bool TriggerMove;
        public volatile bool JogForward;
        public volatile bool JogReverse;
        public volatile int CachedCspStep = 10;
        public volatile int CachedPpVelocity = 10000;

        // 快照 (PDO 写, UI 读)
        public volatile ushort SnapStatusWord;
        public volatile int SnapActualPosition;
        public volatile int SnapTargetPosition;
        public volatile int SnapActualVelocity;
        public volatile ushort SnapErrorCode;
        public volatile string SnapDriveState = "---";

        // 通讯健康 (PDO 线程写, 50ms 状态线程读): 单轴故障不得中断其它轴的本拍输出
        public volatile bool LinkLost;        // 从站离线 (IsLost / 输入映像陈旧)
        public volatile bool PdoIoError;      // 本拍 PDO 读写异常

        // CPR = 输出轴每圈计数 (连接期 SDO 实读: 厂商 0x2604:00 优先, 否则 CiA402 0x608F × 0x6091 换算); -1 = 未知, 只显示原始计数
        public int CprCounts = -1;

        // CSP/PP 内部状态机 (仅 PDO 线程访问)
        public int CurrentTarget;
        public int PpState;
        public int MotionCycles;
    }

    /// <summary>
    /// STF-EC 多轴步进驱动器运动控制主窗体
    /// CSP (Mode=8) / PP (Mode=1) 共用同一 config.deni, 连接时统一切换。
    /// </summary>
    public partial class MainForm : Form
    {
        volatile DarraEtherCAT master;
        volatile bool isRunning = false;
        Thread _statusThread;
        bool isCSP = true;
        private CancellationTokenSource _connectCts;
        private bool _connecting;

        // 周期时间基准 = master.LoopCycle (单位 ns, 由 DENI 的 CycleTime 决定), 不写死 1ms。
        // UI 的「脉冲/秒」换算、DC Sync0 周期、PP 各阶段超时全部按它折算。
        volatile uint _cycleNs = 1000000;

        AxisController[] axes = new AxisController[0];
        int _selectedAxisIndex = 0;
        bool _loadingParam = false;

        // 异步日志
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private System.Windows.Forms.Timer _logFlushTimer;
        private const int LOG_MAX_TEXT = 50000;
        private const int LOG_QUEUE_CAP = 500;
        private int _processedLogCount;

        // 通讯健康监控 (仅 50ms 状态线程写): WKC 短缺只报警, 绝不下调期望值 / 不停 OP
        private bool[] _lostReported = new bool[0];
        private bool[] _ioErrReported = new bool[0];
        private int _wkcMissConsec;
        private bool _wkcAlarmActive;

        // CPR 不硬编码: 连接时逐轴 SDO 实读 0x2604:00 (Steps per Rev); 读不到才走 CiA402 0x608F × 0x6091 换算。
        // 读不到 = CPR 未知, 角度列显示原始计数并标注, 角度运动命令直接拒绝 — 绝不用猜值(旧 10000)折算真实轴。
        const uint DEFAULT_PROFILE_ACCEL = 500000; // PP 默认加/减速度 (脉冲/秒²)

        // 轴总览表列索引
        const int COL_SEL = 0, COL_AXIS = 1, COL_ADDR = 2, COL_STATE = 3, COL_SW = 4,
                  COL_ERR = 5, COL_ACTPOS = 6, COL_TGTPOS = 7, COL_VEL = 8, COL_REACHED = 9, COL_ENABLED = 10;

        public MainForm()
        {
            InitializeComponent();
            InitGrid();
            BindEvents();
            cboMode.SelectedIndex = 0;
            _logFlushTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _logFlushTimer.Tick += LogFlushTimer_Tick;
            _logFlushTimer.Start();
        }

        // ==================== 事件绑定 ====================

        void BindEvents()
        {
            btnConnect.Click += btnConnect_Click;
            btnDisconnect.Click += btnDisconnect_Click;
            cboMode.SelectedIndexChanged += (s, e) => UpdateParamUiForSelected();

            gridAxes.SelectionChanged += GridAxes_SelectionChanged;

            btnAllEnable.Click += (s, e) => ForEachTarget(a => a.ServoEnabled = true, "全部使能");
            btnAllDisable.Click += (s, e) => ForEachTarget(a => a.ServoEnabled = false, "全部去使能");
            btnAllFaultReset.Click += (s, e) => ForEachTarget(a => a.FaultReset = true, "全部故障复位");
            btnAllHome.Click += (s, e) => ForEachTarget(a => { a.DesiredPosition = 0; a.TriggerMove = true; }, "全部回零");
            btnAllEStop.Click += (s, e) => ForEachTarget(a => { a.ServoEnabled = false; a.JogForward = a.JogReverse = false; }, "全部急停");

            btnEnable.Click += (s, e) => WithSelected(a => { a.ServoEnabled = true; Log($"轴{a.SlaveIndex + 1} 使能"); });
            btnDisable.Click += (s, e) => WithSelected(a => { a.ServoEnabled = false; Log($"轴{a.SlaveIndex + 1} 去使能"); });
            btnFaultReset.Click += (s, e) => WithSelected(a => { a.FaultReset = true; Log($"轴{a.SlaveIndex + 1} 故障复位"); });
            btnHome.Click += (s, e) => WithSelected(a => { a.DesiredPosition = 0; a.TriggerMove = true; Log($"轴{a.SlaveIndex + 1} 回零"); });

            btnAbsMove.Click += (s, e) => WithSelected(a =>
            {
                if (!TryDegToPulses(a, (double)numTargetDeg.Value, out int pulses))
                {
                    Log($"轴{a.SlaveIndex + 1} CPR 未知 (0x2604:00 读不到, 0x608F × 0x6091 亦不可证) — 无法把角度换算成计数, 拒绝运动");
                    return;
                }
                a.DesiredPosition = pulses; a.TriggerMove = true;
                Log($"轴{a.SlaveIndex + 1} 绝对运动 {numTargetDeg.Value}° ({pulses} 计数)");
            });
            btnRelMove.Click += (s, e) => WithSelected(a =>
            {
                if (!TryDegToPulses(a, (double)numTargetDeg.Value, out int pulses))
                {
                    Log($"轴{a.SlaveIndex + 1} CPR 未知 (0x2604:00 读不到, 0x608F × 0x6091 亦不可证) — 无法把角度换算成计数, 拒绝运动");
                    return;
                }
                a.DesiredPosition = a.SnapActualPosition + pulses; a.TriggerMove = true;
                Log($"轴{a.SlaveIndex + 1} 相对运动 {numTargetDeg.Value}° ({pulses} 计数)");
            });

            btnJogForward.MouseDown += (s, e) => WithSelected(a => a.JogForward = true);
            btnJogForward.MouseUp += (s, e) => WithSelected(a => a.JogForward = false);
            btnJogReverse.MouseDown += (s, e) => WithSelected(a => a.JogReverse = true);
            btnJogReverse.MouseUp += (s, e) => WithSelected(a => a.JogReverse = false);

            numParam.ValueChanged += (s, e) =>
            {
                if (_loadingParam) return;
                WithSelected(a =>
                {
                    if (isCSP) a.CachedCspStep = Math.Max(1, (int)numParam.Value);
                    else a.CachedPpVelocity = Math.Max(1, (int)numParam.Value);
                });
                UpdateParamHint();
            };
        }

        // 角度 → 计数: 必须用该轴 SDO 实读的 CPR。CPR 未知则返回 false (调用方拒绝运动),
        // 绝不退回硬编码值 — 那是拿猜值折算后驱动真实轴。
        static bool TryDegToPulses(AxisController a, double deg, out int pulses)
        {
            pulses = 0;
            if (a == null || a.CprCounts <= 0) return false;
            pulses = (int)Math.Round(deg * a.CprCounts / 360.0);
            return true;
        }

        // 位置显示: CPR 已证 → 角度 + 原始计数; CPR 未知 → 只显示原始计数并标注, 不做换算。
        static string FormatPosition(int counts, int cpr)
            => cpr > 0
                ? $"{counts * 360.0 / cpr:F2}° ({counts})"
                : $"{counts} 计数 (CPR 未知)";

        // 物理地址读不到时显示「未知」, 不编造 0x1001+i。
        static string FormatAddr(int physAddr) => physAddr > 0 ? $"0x{physAddr:X4}" : "未知";

        AxisController Selected =>
            (axes.Length > 0 && _selectedAxisIndex >= 0 && _selectedAxisIndex < axes.Length)
                ? axes[_selectedAxisIndex] : null;

        void WithSelected(Action<AxisController> act)
        {
            var a = Selected;
            if (a != null) act(a);
        }

        void ForEachTarget(Action<AxisController> act, string logName)
        {
            var targets = GetTargetAxes();
            foreach (var a in targets) act(a);
            Log($"{logName}: {targets.Count} 轴");
        }

        // 勾选了「选」列的轴; 未勾选任何 = 全部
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
            AddTextCol("驱动状态", 150, true);                                            // 3
            AddTextCol("状态字", 70, true);                                               // 4
            AddTextCol("错误码", 70, true);                                               // 5
            AddTextCol("实际位置(°)", 130, true);                                         // 6
            AddTextCol("目标位置(°)", 130, true);                                         // 7
            AddTextCol("实际速度", 90, true);                                             // 8
            AddTextCol("到位", 48, true);                                                 // 9
            AddTextCol("使能", 48, true);                                                 // 10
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
                row.Cells[COL_ADDR].Value = FormatAddr(a.PhysAddr);
                row.Cells[COL_STATE].Value = "---";
            }
            if (gridAxes.Rows.Count > 0)
            {
                _selectedAxisIndex = 0;
                gridAxes.Rows[0].Selected = true;
            }
        }

        void GridAxes_SelectionChanged(object sender, EventArgs e)
        {
            if (gridAxes.CurrentRow != null)
                _selectedAxisIndex = gridAxes.CurrentRow.Index;
            else if (gridAxes.SelectedRows.Count > 0)
                _selectedAxisIndex = gridAxes.SelectedRows[0].Index;
            UpdateParamUiForSelected();
        }

        void UpdateParamUiForSelected()
        {
            isCSP = cboMode.SelectedIndex == 0;
            var a = Selected;
            lblSelAxis.Text = a != null ? $"选定轴: 轴{a.SlaveIndex + 1} ({FormatAddr(a.PhysAddr)})" : "选定轴: -";

            _loadingParam = true;
            if (isCSP)
            {
                lblParam.Text = "CSP 步/周期:";
                numParam.Value = Clamp(a?.CachedCspStep ?? 10, numParam.Minimum, numParam.Maximum);
            }
            else
            {
                lblParam.Text = "PP 轮廓速度:";
                numParam.Value = Clamp(a?.CachedPpVelocity ?? 10000, numParam.Minimum, numParam.Maximum);
            }
            _loadingParam = false;
            UpdateParamHint();
        }

        static decimal Clamp(int v, decimal min, decimal max)
        {
            decimal d = v;
            if (d < min) d = min;
            if (d > max) d = max;
            return d;
        }

        void UpdateParamHint()
        {
            uint cycleNs = _cycleNs == 0 ? 1000000u : _cycleNs;
            if (isCSP)
                lblParamHint.Text = $"= {Math.Round((int)numParam.Value * 1000000000.0 / cycleNs):F0} 脉冲/秒 ({cycleNs / 1000000.0:F3}ms 周期插值步长)";
            else
                lblParamHint.Text = "脉冲/秒 (PP 轮廓速度 0x6081)";
        }

        // 周期数 ← 毫秒: 一律由 master.LoopCycle 换算, 不写死「1 拍 = 1ms」。
        int CyclesFor(int ms)
        {
            uint cycleNs = _cycleNs == 0 ? 1000000u : _cycleNs;
            int cycles = (int)Math.Round(ms * 1000000.0 / cycleNs);
            return cycles < 1 ? 1 : cycles;
        }

        // ==================== CiA 402 ====================
        // 状态字 0x6041 用掩码 0x6F (运行态) / 0x4F (故障态) 解析, 不要拿原始整数当状态。
        // SwitchOnDisabled 例外: 必须用 0x4F (要求 bit6=1 且 bit0..3=0; bit5 在该态是 don't-care —
        //   部分驱动回 0x0060 (bit5 QuickStop 置位), 用 0x6F 会判成 Unknown → 不握手 / 安全停误判)。
        // 使能握手由 PDO 控制字驱动 (0x06→0x07→0x0F); 故障态先 0x80 再重新握手。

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

        // ==================== 连接 ====================

        // DENI 易错点: 必须是 GUI 扫描真实从站后导出的 config.deni, 不可手工编辑。
        // 换现场拓扑重新导出覆盖即可, 轴数会自动适配; 缺文件或 VID/PID/PDO 不符会进不了 OP。
        string GetDeniPath()
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            return Path.Combine(exeDir, "EtherCATRestore", "config.deni");
        }

        // ==================== CoE SDO 助手 (所有写必查 SdoWriteResult) ====================
        // 3 参 SDOWrite 把 abort/wkc 丢掉, 写失败会被"看起来配好了"掩盖 (PDO 重映/同步参数尤其致命)。
        // 逐条校验并把 abort 码打进日志; 是否中止连接由调用方按该对象的重要性决定。
        bool TrySdoWrite(DarraEtherCAT.Slave slave, ushort index, byte sub, byte[] data, string what)
        {
            try
            {
                slave.CoE.SDOWrite(index, sub, data, out SdoWriteResult r, false);
                if (r.Ok) return true;
                Log($"{what} 失败: SDO 0x{index:X4}:{sub:X2} abort=0x{r.AbortCode:X8} wkc={r.Wkc}/{r.ExpectedWkc}");
                return false;
            }
            catch (Exception ex)
            {
                Log($"{what} 异常: SDO 0x{index:X4}:{sub:X2} {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // CPR 证据 (SDO 实读, 单一实现):
        //   1) 电机侧每转计数 — 厂商 0x2604:00 Steps per Rev 按既定优先级覆盖 CiA402 0x608F:01/:02;
        //   2) 齿轮比 0x6091:01/:02 (电机转数 / 输出轴转数) 必读;
        //   3) counts/输出轴转 = (电机侧每转计数 / 1) × (0x6091:01 / 0x6091:02)。
        // 任一必需子项读失败 / 分母为 0 / 值不合理 = CPR 未知 (-1): 界面只显示原始计数, 角度运动命令被拒绝,
        // 不用默认值猜测、不静默用 1 兜底。
        bool TryReadCpr(DarraEtherCAT.Slave slave, int axisNo, out int cpr)
        {
            cpr = -1;
            if (slave.CoE == null)
            {
                Log($"轴{axisNo + 1} CPR 未知: 无 CoE 邮箱 — 位置显示原始计数, 不做角度换算");
                return false;
            }

            // 1) 电机侧每转计数 (既定优先级): 厂商 0x2604:00 → 否则 CiA402 0x608F:01/:02
            uint encIncrements, encRevolutions;
            if (TryReadCprObject(slave, 0x2604, 0x00, axisNo, out uint vendorSteps))
            {
                encIncrements = vendorSteps;
                encRevolutions = 1;
                Log($"轴{axisNo + 1} CPR 证据: 0x2604:00 = {vendorSteps} (厂商 Steps per Rev, 覆盖电机侧每转计数)");
            }
            else if (TryReadCprObject(slave, 0x608F, 0x01, axisNo, out encIncrements) &&
                     TryReadCprObject(slave, 0x608F, 0x02, axisNo, out encRevolutions))
            {
                Log($"轴{axisNo + 1} CPR 证据: 0x608F={encIncrements}/{encRevolutions} (编码器增量 / 电机转数)");
            }
            else
            {
                Log($"轴{axisNo + 1} CPR 未知 (0x2604:00 读不到, 0x608F:01/:02 亦不可证) — 位置显示原始计数, 角度运动命令被拒绝");
                return false;
            }

            // 2) 齿轮比 0x6091:01/:02 必读 — 读失败 / 分母 0 = 未知, 不静默按 1:1
            if (!TryReadCprObject(slave, 0x6091, 0x01, axisNo, out uint gearNumerator) ||
                !TryReadCprObject(slave, 0x6091, 0x02, axisNo, out uint gearDenominator) ||
                !TryComputeCpr(encIncrements, encRevolutions, gearNumerator, gearDenominator, out double countsPerOutputRev))
            {
                Log($"轴{axisNo + 1} CPR 未知: 0x6091:01/:02 读不到, 或 0x608F:02 / 0x6091:02 为 0, 或换算结果不合理 — 位置显示原始计数, 角度运动命令被拒绝");
                return false;
            }

            cpr = (int)Math.Round(countsPerOutputRev);
            Log($"轴{axisNo + 1} CPR 证据: 电机侧={encIncrements}/{encRevolutions}, 0x6091={gearNumerator}/{gearDenominator} → {cpr} 计数/圈");
            return true;
        }

        // 读单个 CPR 子项 (UNSIGNED32; 设备可能回 1/2/4 字节)。读失败 / abort / wkc<=0 / 值非法 = false + 日志。
        bool TryReadCprObject(DarraEtherCAT.Slave slave, ushort index, byte sub, int axisNo, out uint value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, sub, out SdoReadResult r, false);
                if (!r.Ok || r.AbortCode != 0 || r.Wkc <= 0 || r.Data == null)
                {
                    Log($"轴{axisNo + 1} CPR 证据 0x{index:X4}:{sub:X2} 读失败 (abort=0x{r.AbortCode:X8} wkc={r.Wkc}/{r.ExpectedWkc})");
                    return false;
                }
                if (r.Data.Length == 1) value = r.Data[0];
                else if (r.Data.Length == 2) value = BitConverter.ToUInt16(r.Data, 0);
                else if (r.Data.Length == 4) value = BitConverter.ToUInt32(r.Data, 0);
                else
                {
                    Log($"轴{axisNo + 1} CPR 证据 0x{index:X4}:{sub:X2} 长度非法 ({r.Data.Length} 字节)");
                    return false;
                }
                if (value == 0 || value > 1000000000)
                {
                    Log($"轴{axisNo + 1} CPR 证据 0x{index:X4}:{sub:X2} 值非法 ({value})");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Log($"轴{axisNo + 1} CPR 证据 0x{index:X4}:{sub:X2} 异常 {ex.GetType().Name}: {ex.Message}");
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

        async void btnConnect_Click(object sender, EventArgs e)
        {
            // 连接过程可被「断开」取消 (按钮保持可用); 但正在连接时不允许再起一次 Build,
            // 否则两次 Build 会抢同一张网卡/同一个 native 主站槽位。
            if (_connecting) return;

            isCSP = cboMode.SelectedIndex == 0;
            string deniPath = GetDeniPath();

            if (!File.Exists(deniPath))
            {
                MessageBox.Show($"配置文件不存在: {deniPath}\n请用主站 GUI 扫描 STF-EC 从站, 导出 config.deni 放到该目录\n(详见 README.md)", "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            _connecting = true;
            btnConnect.Enabled = false;
            btnDisconnect.Enabled = true;
            cboMode.Enabled = false;

            _connectCts = new CancellationTokenSource();
            var ct = _connectCts.Token;
            bool csp = isCSP;

            Log($"正在初始化主站 ({(csp ? "CSP" : "PP")} 模式)...");

            DarraEtherCAT newMaster = null;
            string errorMsg = null;
            int slaveCount = 0;
            int[] cprs = null;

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

                    // 周期时间基准: 一律读 master.LoopCycle (uint ns), 不假设 1ms。
                    //   本案例 DENI 导出件的 deni:CycleTime = 1000000ns; 换成别的周期时下面全部随之换算。
                    uint cycleNs = newMaster.LoopCycle;
                    if (cycleNs == 0)
                    {
                        cycleNs = 1000000;
                        Log("警告: master.LoopCycle 回读为 0, 按 1000000ns (1ms) 兜底 — 请核对 DENI 的 CycleTime");
                    }
                    _cycleNs = cycleNs;
                    Log($"总线周期: LoopCycle = {cycleNs}ns ({cycleNs / 1000000.0:F3}ms)");

                    if (!newMaster.SetState(EcState.PreOp)) { errorMsg = "PreOp 失败"; return false; }
                    // PreOp 后主站已按 DENI 应用周期: 再读一次作为最终真值 (Build 阶段可能还没落到 native)。
                    uint appliedNs = newMaster.LoopCycle;
                    if (appliedNs != 0 && appliedNs != cycleNs)
                    {
                        cycleNs = appliedNs;
                        _cycleNs = appliedNs;
                        Log($"总线周期以 PreOp 后回读为准: {appliedNs}ns ({appliedNs / 1000000.0:F3}ms)");
                    }
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    cprs = new int[slaveCount];

                    // 逐轴配置同步方式 + 启动参数
                    for (int i = 0; i < slaveCount; i++)
                    {
                        var slave = newMaster.Slaves[i];

                        // ① PDO 易错点: 经 CoE 把 0x1C12/0x1C13 重映成 DENI 的完整 4+4 (输出 29 / 输入 35)。
                        //    不少 CiA 402 驱动出厂默认 RxPDO 短于 ESI 完整映射, 不重映就和 Pack=1 结构体对不上。
                        //    一次性初始化 (PreOp 写, SM2 此时未激活), 不进控制循环。
                        //    每条写都查 SdoWriteResult: 静默丢弃返回值 = 映射没重上却以为配好了。
                        if (slave.CoE != null)
                        {
                            int remapFails = 0;
                            if (!TrySdoWrite(slave, 0x1C12, 0, new byte[] { 0 }, $"轴{i + 1} PDO 重映 0x1C12:00=0")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C12, 1, BitConverter.GetBytes((ushort)0x1600), $"轴{i + 1} PDO 重映 0x1C12:01=0x1600")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C12, 2, BitConverter.GetBytes((ushort)0x1601), $"轴{i + 1} PDO 重映 0x1C12:02=0x1601")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C12, 3, BitConverter.GetBytes((ushort)0x1602), $"轴{i + 1} PDO 重映 0x1C12:03=0x1602")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C12, 4, BitConverter.GetBytes((ushort)0x1603), $"轴{i + 1} PDO 重映 0x1C12:04=0x1603")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C12, 0, new byte[] { 4 }, $"轴{i + 1} PDO 重映 0x1C12:00=4")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C13, 0, new byte[] { 0 }, $"轴{i + 1} PDO 重映 0x1C13:00=0")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C13, 1, BitConverter.GetBytes((ushort)0x1A00), $"轴{i + 1} PDO 重映 0x1C13:01=0x1A00")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C13, 2, BitConverter.GetBytes((ushort)0x1A01), $"轴{i + 1} PDO 重映 0x1C13:02=0x1A01")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C13, 3, BitConverter.GetBytes((ushort)0x1A02), $"轴{i + 1} PDO 重映 0x1C13:03=0x1A02")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C13, 4, BitConverter.GetBytes((ushort)0x1A03), $"轴{i + 1} PDO 重映 0x1C13:04=0x1A03")) remapFails++;
                            if (!TrySdoWrite(slave, 0x1C13, 0, new byte[] { 4 }, $"轴{i + 1} PDO 重映 0x1C13:00=4")) remapFails++;
                            if (remapFails == 0)
                                Log($"轴{i + 1} PDO 重映 0x1C12/0x1C13 = 4+4 (29/35) 完成");
                            else
                                Log($"轴{i + 1} PDO 重映有 {remapFails} 条 SDO 写失败 — 驱动可能保持默认映射; 下方 PDO 尺寸自检会硬性核对, 不符即中止连接");
                        }

                        if (csp)
                        {
                            // CSP 多轴同拍 = DC Sync0。ConfigureDC 失败必须中止连接: 继续跑就是各轴不同步。
                            if (slave.HasDC)
                            {
                                if (!slave.ConfigureDC(cycleNs))   // Sync0 = 总线周期 (参数单位 ns)
                                {
                                    errorMsg = $"轴{i + 1} ConfigureDC({cycleNs}ns) 返回失败 — CSP 依赖 DC Sync0 同拍, 拒绝连接";
                                    return false;
                                }
                                Log($"轴{i + 1} DC Sync0 = {cycleNs}ns 已配置");
                            }
                            else
                            {
                                Log($"轴{i + 1} 警告: 从站无 DC 能力, 未配置 Sync0 — CSP 退化为 SM 事件同步, 多轴同拍精度下降");
                            }
                            if (slave.CoE != null &&
                                !TrySdoWrite(slave, 0x10F1, 2, BitConverter.GetBytes((ushort)65535), $"轴{i + 1} 0x10F1:02 同步误差容限"))
                                Log($"轴{i + 1} 0x10F1:02 写失败 — 该对象属容限调优, 只记日志不中止连接");
                        }
                        else if (slave.CoE != null)
                        {
                            // 仅一次性同步配置 (属于初始化, 不是控制): PP 走 Free Run + 放宽同步误差容限。
                            // 运动控制量 (目标位置 0x607A / 轮廓速度 0x6081 / 加减速 0x6083·0x6084) 已在 RxPDO 里,
                            // 由 PDO 每周期下发即可, 不要再对同一对象走 SDO, 以免和过程映像打架。
                            int cfgFails = 0;
                            if (!TrySdoWrite(slave, 0x1C32, 1, BitConverter.GetBytes((ushort)0x0000), $"轴{i + 1} 0x1C32:01 SM2 Free Run")) cfgFails++;
                            if (!TrySdoWrite(slave, 0x1C33, 1, BitConverter.GetBytes((ushort)0x0000), $"轴{i + 1} 0x1C33:01 SM3 Free Run")) cfgFails++;
                            if (!TrySdoWrite(slave, 0x10F1, 2, BitConverter.GetBytes((ushort)65535), $"轴{i + 1} 0x10F1:02 同步误差容限")) cfgFails++;
                            if (cfgFails > 0)
                                Log($"轴{i + 1} PP 同步参数有 {cfgFails} 条写失败 — 该从站可能仍按 DC 同步, 请在总览表确认无同步错误");
                        }

                        // ② CPR 证据: 0x2604 Steps per Rev (厂商, 优先) 或 CiA402 0x608F × 0x6091。读不到 = 未知, 不做角度换算。
                        TryReadCpr(slave, i, out int cpr);
                        cprs[i] = cpr;
                    }

                    if (!newMaster.SetState(EcState.SafeOp)) { errorMsg = "SafeOp 失败"; return false; }
                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }

                    // PDO 尺寸自检: 用驱动实际进程映像字节数核对结构体, 避免 SDK 抛模糊的"结构体大小无效"
                    int expOut = Marshal.SizeOf<STF_Output>();   // 29 (RxPDO)
                    int expIn = Marshal.SizeOf<STF_Input>();     // 35 (TxPDO)
                    for (int i = 0; i < slaveCount; i++)
                    {
                        int realOut = newMaster.Slaves[i].OutputsByteCount;
                        int realIn = newMaster.Slaves[i].InputsByteCount;
                        Log($"轴{i + 1} PDO 实测: 输出={realOut}B 输入={realIn}B (结构体 输出={expOut}/输入={expIn})");
                        if (realOut != expOut || realIn != expIn)
                        {
                            errorMsg = $"轴{i + 1} PDO 尺寸不符: 驱动实际 输出{realOut}/输入{realIn} 字节, 结构体 输出{expOut}/输入{expIn}。" +
                                       "驱动当前 PDO 映射 ≠ config.deni —— 需按驱动实际映射改 STF_Output/STF_Input, 或让 config.deni 经 CoE 真正重映 0x1C12/0x1600。";
                            return false;
                        }
                    }

                    // 逐轴 PDO 初始化 (SafeOp 后, OP 前)
                    for (int i = 0; i < slaveCount; i++)
                    {
                        ref readonly var input = ref newMaster.Slaves[i].PDO.InputsMapping<STF_Input>();
                        ref var output = ref newMaster.Slaves[i].PDO.OutputsMapping<STF_Output>();
                        output.ModesOfOperation = (sbyte)(csp ? 8 : 1);
                        output.TargetPosition = input.PositionActualValue;
                        if (!csp)
                        {
                            output.ProfileVelocity = 10000;
                            output.ProfileAcceleration = DEFAULT_PROFILE_ACCEL;
                            output.ProfileDeceleration = DEFAULT_PROFILE_ACCEL;
                        }
                    }

                    if (ct.IsCancellationRequested) { errorMsg = "已取消"; return false; }
                    if (!newMaster.SetState(EcState.OP)) { errorMsg = "OP 失败"; return false; }

                    for (int i = 0; i < slaveCount; i++)
                    {
                        ref var tOut = ref newMaster.Slaves[i].PDO.OutputsMapping<STF_Output>();
                        ref readonly var tIn = ref newMaster.Slaves[i].PDO.InputsMapping<STF_Input>();
                        tOut.ControlWord = 0;
                        tOut.ModesOfOperation = (sbyte)(csp ? 8 : 1);
                        tOut.TargetPosition = tIn.PositionActualValue;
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
                    cboMode.Enabled = true;
                }
                _connecting = false;
                return;
            }

            master = newMaster;

            // 建轴对象
            var list = new List<AxisController>();
            for (int i = 0; i < slaveCount; i++)
            {
                // 物理地址只用于界面显示; 读不到就如实标「未知」, 不按 0x1001+i 编一个假地址。
                int physAddr = 0;
                try { physAddr = master.Slaves[i].ConfigAddr; }
                catch (Exception ex) { Log($"轴{i + 1} 读物理地址失败 ({ex.GetType().Name}: {ex.Message}) — 地址列显示未知"); }
                var a = new AxisController(i, physAddr);
                a.CprCounts = cprs[i];
                // 单轴读初始位置失败 (恰好掉站 → 输入映像陈旧) 不得中断连接: 该轴留 0 并由 50ms 监控报警
                try { a.DesiredPosition = master.Slaves[i].PDO.InputsMapping<STF_Input>().PositionActualValue; }
                catch (Exception ex) { Log($"轴{i + 1} 初始位置读取失败 ({ex.GetType().Name}: {ex.Message}) — 该轴按 0 起算, 请检查是否已掉站"); }
                a.CurrentTarget = a.DesiredPosition;
                list.Add(a);
            }
            axes = list.ToArray();
            BuildAxisRows();
            UpdateParamUiForSelected();

            RegisterEvents();
            DarraEtherCAT.Logs.SetFilter(LogCategory.Error, LogCategory.Warning, LogCategory.Message);
            _processedLogCount = DarraEtherCAT.Logs.Count;
            DarraEtherCAT.Logs.Updated += OnLogUpdated;

            isRunning = true;
            master.Events.ProcessDataCyclicSync += OnPdoCycle;   // 实时控制挂 PDO 周期回调, 随总线周期触发 (不再用 Thread.Sleep 自旋线程)
            _statusThread = new Thread(StatusUpdateLoop) { IsBackground = true };
            _statusThread.Start();

            grpGlobal.Enabled = true;
            grpAxis.Enabled = true;
            lblStatus.Text = $"已连接 ({(isCSP ? "CSP" : "PP")})";
            lblStatus.ForeColor = Color.Green;
            lblAxisCount.Text = $"轴数: {axes.Length}";
            _connecting = false;
            Log($"连接成功 — {axes.Length} 轴 STF-EC, 可以开始控制");
        }

        // ==================== 事件 ====================

        void RegisterEvents()
        {
            // 注: SDK 事件 slaveIndex 为 1-based (SOEM ec_slave[0]=主站, 从站 1..N), 即已是轴号, 不再 +1。
            master.Events.StateChanged += (s, ev) => Log($"[状态] 主站: {ev.OldState} -> {ev.NewState}");
            master.Events.SlaveStateChanged += (mi, si, os, ns) => Log($"[状态] {(si == 0 ? "主站" : $"轴{si}")}: {os} -> {ns}");
            master.Events.EmergencyEventDetailed += (s, e) => Log($"[紧急] 轴{e.SlaveIndex} 错误码: 0x{e.ErrorCode:X4}");
            master.Events.SlaveOffline += (si) => Log($"[离线] 轴{si} 已断开");
            master.Events.SlaveOnline += (si) => Log($"[上线] 轴{si} 已恢复");
            master.Events.PDOFrameLoss += (mi, grp, con, tot) => Log($"[丢帧] 组{grp} 连续: {con}, 累计: {tot}");
        }

        void OnLogUpdated()
        {
            try
            {
                var logs = DarraEtherCAT.Logs;
                int total = logs.Count;
                if (_processedLogCount > total) _processedLogCount = 0;
                for (int i = _processedLogCount; i < total; i++)
                    Log($"[DLL] {logs[i]}");
                _processedLogCount = total;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[OnLogUpdated] 异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ==================== PDO 控制线程 (遍历全部轴) ====================

        void OnPdoCycle(ushort mi)
        {
            var m = master;
            if (m == null || !isRunning) return;
            bool csp = isCSP;

            var arr = axes;
            for (int i = 0; i < arr.Length; i++)
            {
                // 逐轴隔离: 单轴掉线/映像异常只停该轴本拍输出, 绝不让一个轴的异常中断整拍、拖停其它轴。
                var a = arr[i];
                try
                {
                    var slave = m.Slaves[a.SlaveIndex];

                    // 掉线预判: 掉站期间 I 区保留的是掉站前最后一帧, InputsMapping 会抛 PdoInputStaleException。
                    // 先判 IsLost → 不拿陈旧输入算控制字, 并强制去使能; 恢复后不自动重使能, 需人工确认。
                    if (slave.IsLost)
                    {
                        if (!a.LinkLost)
                        {
                            a.LinkLost = true;
                            a.ServoEnabled = false;
                            a.JogForward = a.JogReverse = false;
                            a.TriggerMove = false;
                        }
                        continue;
                    }

                    ref readonly var input = ref slave.PDO.InputsMapping<STF_Input>();
                    ref var output = ref slave.PDO.OutputsMapping<STF_Output>();
                    if (csp) StepCsp(a, in input, ref output);
                    else StepPp(a, in input, ref output);

                    a.SnapStatusWord = input.StatusWord;
                    a.SnapActualPosition = input.PositionActualValue;
                    a.SnapActualVelocity = input.VelocityActualValue;
                    a.SnapErrorCode = input.ErrorCode;
                    a.SnapDriveState = ParseDriveState(input.StatusWord);
                    a.LinkLost = false;
                    a.PdoIoError = false;
                }
                catch (Exception ex)
                {
                    // 只影响本轴: 置通讯异常闩供 50ms 线程汇总报警, 其它轴本拍照常下发。
                    // 读写异常 = 本拍输入不可信 (含 PdoInputStaleException): 立刻撤销使能/点动/运动请求,
                    //   并停止本轴输出 — 恢复后按「需人工重新使能」处理, 不拿掉线前的目标自动续跑。
                    a.PdoIoError = true;
                    a.ServoEnabled = false;
                    a.JogForward = a.JogReverse = false;
                    a.TriggerMove = false;
                    System.Diagnostics.Debug.WriteLine($"[PDO] 轴{a.SlaveIndex + 1} 本拍读写异常: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        void StepCsp(AxisController a, in STF_Input input, ref STF_Output output)
        {
            output.ModesOfOperation = 8;
            ushort sw = input.StatusWord;
            ushort cw = 0;

            if (a.FaultReset) { cw = 0x80; a.FaultReset = false; }
            else if (IsFault(sw)) { }
            else if (!a.ServoEnabled) { a.CurrentTarget = input.PositionActualValue; a.DesiredPosition = a.CurrentTarget; output.TargetPosition = a.CurrentTarget; }
            else if ((sw & 0x4F) == 0x00) { /* NotReadyToSwitchOn: 等待 */ }
            else if (IsSwitchOnDisabled(sw)) { cw = 0x06; a.CurrentTarget = input.PositionActualValue; a.DesiredPosition = a.CurrentTarget; }
            else if (IsReadyToSwitchOn(sw)) { cw = 0x07; a.CurrentTarget = input.PositionActualValue; output.TargetPosition = a.CurrentTarget; }
            else if (IsSwitchedOn(sw)) { cw = 0x0F; a.CurrentTarget = input.PositionActualValue; output.TargetPosition = a.CurrentTarget; }
            else if (IsOperationEnabled(sw))
            {
                int step = Math.Max(1, a.CachedCspStep);
                if (a.JogForward) a.DesiredPosition = a.CurrentTarget + step;
                else if (a.JogReverse) a.DesiredPosition = a.CurrentTarget - step;

                int diff = a.DesiredPosition - a.CurrentTarget;
                if (Math.Abs(diff) > step) a.CurrentTarget += Math.Sign(diff) * step;
                else a.CurrentTarget = a.DesiredPosition;

                output.TargetPosition = a.CurrentTarget;
                cw = 0x0F;
            }
            output.ControlWord = cw;
            a.SnapTargetPosition = a.CurrentTarget;
        }

        void StepPp(AxisController a, in STF_Input input, ref STF_Output output)
        {
            ushort sw = input.StatusWord;
            ushort cw = 0;
            int profVel = Math.Max(1, a.CachedPpVelocity);
            output.ProfileVelocity = (uint)profVel;
            output.ProfileAcceleration = DEFAULT_PROFILE_ACCEL;
            output.ProfileDeceleration = DEFAULT_PROFILE_ACCEL;
            output.ModesOfOperation = 1;

            if (a.FaultReset) { cw = 0x80; a.PpState = 0; a.FaultReset = false; }
            else if (IsFault(sw)) { a.PpState = 0; }
            else if (!a.ServoEnabled) { a.PpState = 0; output.TargetPosition = input.PositionActualValue; }
            else if ((sw & 0x4F) == 0x00) { }
            else if (IsSwitchOnDisabled(sw)) { cw = 0x06; }
            else if (IsReadyToSwitchOn(sw)) { cw = 0x07; }
            else if (IsSwitchedOn(sw)) { cw = 0x0F; }
            else if (IsOperationEnabled(sw))
            {
                bool targetReached = (sw & 0x0400) != 0;
                bool setPointAck = (sw & 0x1000) != 0;

                if ((a.JogForward || a.JogReverse) && a.PpState == 0 && targetReached)
                {
                    int jogStep = Math.Max(1, profVel / 10);
                    a.DesiredPosition = input.PositionActualValue + (a.JogForward ? jogStep : -jogStep);
                    a.TriggerMove = true;
                }

                switch (a.PpState)
                {
                    case 0:
                        cw = 0x0F;
                        output.TargetPosition = input.PositionActualValue;
                        if (a.TriggerMove) { output.TargetPosition = a.DesiredPosition; a.PpState = 1; a.MotionCycles = 0; }
                        break;
                    case 1:
                        cw = 0x0F; output.TargetPosition = a.DesiredPosition;
                        if (++a.MotionCycles >= CyclesFor(10)) { a.PpState = 2; a.MotionCycles = 0; }
                        break;
                    case 2:
                        cw = 0x1F; output.TargetPosition = a.DesiredPosition; a.MotionCycles++;
                        if (setPointAck) { a.PpState = 3; a.MotionCycles = 0; }
                        else if (a.MotionCycles >= CyclesFor(3000))
                        {
                            a.PpState = 0; a.TriggerMove = false;
                            Log($"[超时] 轴{a.SlaveIndex + 1} PP 等待设定点应答 (bit12) 超过 3000ms — 已撤销本次运动请求");
                        }
                        break;
                    case 3:
                        cw = 0x0F; a.MotionCycles++;
                        if (!setPointAck) { a.PpState = 4; a.MotionCycles = 0; }
                        else if (a.MotionCycles >= CyclesFor(500))
                        {
                            a.PpState = 0; a.TriggerMove = false;
                            Log($"[超时] 轴{a.SlaveIndex + 1} PP 设定点应答 (bit12) 未释放超过 500ms — 已撤销本次运动请求");
                        }
                        break;
                    case 4:
                        cw = 0x0F; a.MotionCycles++;
                        if (targetReached) { a.PpState = 0; a.TriggerMove = false; }
                        break;
                    default: cw = 0x0F; break;
                }
            }
            output.ControlWord = cw;
            a.SnapTargetPosition = a.DesiredPosition;
        }

        // ==================== UI 刷新 ====================

        void StatusUpdateLoop()
        {
            while (isRunning)
            {
                try
                {
                    var arr = axes;
                    MonitorCommHealth(arr);
                    BeginInvoke(new Action(() =>
                    {
                        for (int i = 0; i < arr.Length && i < gridAxes.Rows.Count; i++)
                        {
                            var a = arr[i];
                            ushort sw = a.SnapStatusWord;
                            bool reached = (sw & 0x0400) != 0;
                            var row = gridAxes.Rows[i];
                            row.Cells[COL_STATE].Value = a.LinkLost ? "掉站(离线)"
                                : a.PdoIoError ? "PDO读写异常"
                                : (a.SnapDriveState + (reached ? " [到位]" : ""));
                            row.Cells[COL_SW].Value = $"0x{sw:X4}";
                            row.Cells[COL_ERR].Value = $"0x{a.SnapErrorCode:X4}";
                            row.Cells[COL_ACTPOS].Value = FormatPosition(a.SnapActualPosition, a.CprCounts);
                            row.Cells[COL_TGTPOS].Value = FormatPosition(a.SnapTargetPosition, a.CprCounts);
                            row.Cells[COL_VEL].Value = a.SnapActualVelocity.ToString();
                            row.Cells[COL_REACHED].Value = reached ? "✓" : "";
                            row.Cells[COL_ENABLED].Value = a.ServoEnabled ? "ON" : "off";

                            var stateCell = row.Cells[COL_STATE];
                            if (a.LinkLost || a.PdoIoError || IsFault(sw) || a.SnapErrorCode != 0) stateCell.Style.ForeColor = Color.Firebrick;
                            else if (IsOperationEnabled(sw)) stateCell.Style.ForeColor = Color.SeaGreen;
                            else stateCell.Style.ForeColor = Color.DimGray;

                            // 掉站 / PDO 读写异常: 整行淡红, 与"驱动故障"区分靠状态列文字
                            bool bad = a.LinkLost || a.PdoIoError || IsFault(sw) || a.SnapErrorCode != 0;
                            row.DefaultCellStyle.BackColor = bad ? Color.FromArgb(252, 235, 235) : Color.White;
                        }
                    }));
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[StatusUpdateLoop] 异常: {ex.GetType().Name}: {ex.Message}");
                }
                Thread.Sleep(50);
            }
        }

        // 通讯健康监控 (50ms 线程):
        // ① 掉站/恢复只在边沿记一条日志 (PDO 线程只置闩, 不在这里之外的线程拼字符串);
        // ② WKC 实测 < 期望 = 有从站没响应 — 只报警 + 由 IsLost 逐轴定位, 绝不下调期望 WKC、不停 OP。
        void MonitorCommHealth(AxisController[] arr)
        {
            if (_lostReported.Length != arr.Length) { _lostReported = new bool[arr.Length]; _ioErrReported = new bool[arr.Length]; }
            for (int i = 0; i < arr.Length; i++)
            {
                bool lost = arr[i].LinkLost;
                if (lost != _lostReported[i])
                {
                    _lostReported[i] = lost;
                    if (lost) Log($"[报警] 轴{arr[i].SlaveIndex + 1} 离线 — 已停止该轴输出并强制去使能, 其它轴继续; 恢复后需人工重新使能");
                    else Log($"[恢复] 轴{arr[i].SlaveIndex + 1} 重新在线 — 保持去使能, 请人工确认后 [故障复位]/[使能]");
                }

                // PDO 读写异常 (输入映像陈旧/不可用) 同样要可见, 不能只写 Debug 输出
                bool ioErr = arr[i].PdoIoError;
                if (ioErr != _ioErrReported[i])
                {
                    _ioErrReported[i] = ioErr;
                    if (ioErr) Log($"[报警] 轴{arr[i].SlaveIndex + 1} PDO 读写异常 (输入映像陈旧/不可用) — 已停止该轴输出并强制去使能, 其它轴继续; 恢复后需人工重新使能");
                    else Log($"[恢复] 轴{arr[i].SlaveIndex + 1} PDO 读写恢复正常");
                }
            }

            var m = master;
            if (m == null) return;
            try
            {
                // SDK: GetGroup*WKC(masterIndex, group) 是 static; masterIndex 用实例 MasterNumber (≥1), group=1。
                ushort exp = DarraEtherCAT.GetGroupExpectedWKC(m.MasterNumber, 1);
                ushort act = DarraEtherCAT.GetGroupActualWKC(m.MasterNumber, 1);
                if (exp > 0 && act < exp)
                {
                    _wkcMissConsec++;
                    if (!_wkcAlarmActive)
                    {
                        _wkcAlarmActive = true;
                        Log($"[报警] WKC 实测 {act} < 期望 {exp} — 有从站未响应; 期望值不下调 (WKC=0 也不等于线缆断), 请按掉站轴定位");
                    }
                    else if (_wkcMissConsec % 100 == 0)   // 持续短缺每 ~5s 提醒一次, 不刷屏
                        Log($"[报警] WKC 仍短缺: 实测 {act} / 期望 {exp} (连续 {_wkcMissConsec} 次采样)");
                }
                else if (_wkcAlarmActive)
                {
                    _wkcAlarmActive = false;
                    _wkcMissConsec = 0;
                    Log($"[恢复] WKC 恢复正常: 实测 {act} / 期望 {exp}");
                }
                else _wkcMissConsec = 0;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MonitorCommHealth] WKC 读取异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ==================== 断开 ====================

        void btnDisconnect_Click(object sender, EventArgs e) { Disconnect(); }

        // 硬 join 两个工作线程 (PDO + 状态), 各最多等 500ms。StatusUpdateLoop 已改 BeginInvoke,
        // 故 UI 线程在此 join 不会与其 marshal 形成死锁; join 后再 Close 可消除 native 指针 use-after-free。
        void JoinWorkers()
        {
            try { _statusThread?.Join(500); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[JoinWorkers] Status join 异常: {ex.Message}"); }
            _statusThread = null;
        }

        void Disconnect()
        {
            try { _connectCts?.Cancel(); } catch (ObjectDisposedException) { } catch (Exception ex) { Console.WriteLine($"[Disconnect] CTS Cancel 异常: {ex.Message}"); }

            foreach (var a in axes) { a.ServoEnabled = false; a.JogForward = a.JogReverse = false; a.TriggerMove = false; }
            isRunning = false;
            try { if (master != null) master.Events.ProcessDataCyclicSync -= OnPdoCycle; }   // 退订 PDO 周期回调, 防 master 释放后回调仍访问 Slaves 导致 native UAF
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Disconnect] 退订 PDO 周期回调异常: {ex.GetType().Name}: {ex.Message}"); }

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
            _lostReported = new bool[0];
            _ioErrReported = new bool[0];
            _wkcMissConsec = 0;
            _wkcAlarmActive = false;

            btnConnect.Enabled = true;
            btnDisconnect.Enabled = false;
            cboMode.Enabled = true;
            grpGlobal.Enabled = false;
            grpAxis.Enabled = false;
            lblStatus.Text = "未连接";
            lblStatus.ForeColor = Color.Gray;
            lblAxisCount.Text = "轴数: -";
            lblSelAxis.Text = "选定轴: -";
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
            _logFlushTimer?.Stop();
            _logFlushTimer?.Dispose();

            try { _connectCts?.Cancel(); } catch (ObjectDisposedException) { } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] CTS Cancel 异常: {ex.Message}"); }
            try { DarraEtherCAT.Logs.Updated -= OnLogUpdated; } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] 取消日志订阅异常: {ex.Message}"); }

            isRunning = false;
            try { if (master != null) master.Events.ProcessDataCyclicSync -= OnPdoCycle; }   // 退订 PDO 周期回调, 防 master 释放后回调仍访问 Slaves 导致 native UAF
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[OnFormClosing] 退订 PDO 周期回调异常: {ex.GetType().Name}: {ex.Message}"); }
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
