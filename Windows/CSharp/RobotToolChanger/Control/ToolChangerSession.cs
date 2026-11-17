using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using DarraEtherCAT_Master;
using SlaveType = DarraEtherCAT_Master.DarraEtherCAT.Slave;

namespace RobotToolChanger.Control
{
    /// <summary>
    /// 工具快插会话：连接、槽位登记、热插拔监督、模块身份/配置、机器人安全联锁。
    ///
    /// 分层约定：
    ///   · UI 与 CLI 只调用本类，不直接调 SDK；
    ///   · 安全联锁唯一实现在 <see cref="SafetyInterlock"/>；
    ///   · 机器人运动唯一实现在 <see cref="RobotArmController"/>；
    ///   · 本类只做"读总线 → 判槽位 → 锁存安全 → 组织快照"。
    /// </summary>
    internal sealed class ToolChangerSession : IDisposable
    {
        private readonly ToolChangerConfig _config;
        private readonly DiagnosticLog _log;
        private readonly SafetyInterlock _safety = new SafetyInterlock();
        private readonly object _connectGate = new object();
        private readonly ConcurrentQueue<ushort> _offlineEvents = new ConcurrentQueue<ushort>();
        private readonly ConcurrentQueue<SlaveIdentityMismatchEventArgs> _identityMismatchEvents
            = new ConcurrentQueue<SlaveIdentityMismatchEventArgs>();
        private readonly ConcurrentQueue<string> _wkcShortageEvents = new ConcurrentQueue<string>();
        private readonly SlotState[] _slots;

        private DarraEtherCAT _master;
        private RobotArmController _arm;
        private Thread _supervisor;
        private volatile bool _stopSupervisor;
        private int _state = (int)EngineState.Disconnected;
        private SessionSnapshot _snapshot;
        private string _lastError = string.Empty;
        private string _resolvedNic = string.Empty;

        private int _configuredExpectedWkc;
        private int _lastExpectedSeen;
        private int _wkcDeficitStreak;
        private int _lastRescanCount = -1;
        private int _lastRescanResult;
        private DateTime _lastRescanTimeUtc = DateTime.MinValue;
        private bool _autoRescanEnabled;
        private int _autoRescanIntervalMs = 1000;
        private int _wkcProbeMode = -1;
        private ulong _cycleCount;
        private EcState _masterState = EcState.None;
        private EcState _aggregatedState = EcState.None;
        private bool _isRealOp;

        public event EventHandler<string> Diagnostic;
        public event EventHandler<EngineState> StateChanged;
        public event EventHandler<SafetyFault> Faulted;

        public ToolChangerSession(ToolChangerConfig config, string deniPath, string nicName, DiagnosticLog log)
        {
            if (config == null) throw new ArgumentNullException("config");
            _config = config;
            _log = log;
            _resolvedNic = nicName ?? string.Empty;
            _deniPath = deniPath ?? config.DeniPath ?? string.Empty;

            _slots = new SlotState[config.Slots.Count];
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = new SlotState();
                slot.Definition = config.Slots[i];
                _slots[i] = slot;
            }
            _snapshot = BuildSnapshot();
        }

        private string _deniPath;

        public EngineState State
        {
            get { return (EngineState)Volatile.Read(ref _state); }
        }

        public SafetyInterlock Safety { get { return _safety; } }

        public SessionSnapshot Snapshot
        {
            get { return Volatile.Read(ref _snapshot); }
        }

        public bool IsConnected
        {
            get
            {
                DarraEtherCAT m = _master;
                return m != null && !m.IsDisposed;
            }
        }

        // =====================================================================
        // 连接 / 断开
        // =====================================================================

        public bool Connect(out string error)
        {
            error = null;
            lock (_connectGate)
            {
                if (State != EngineState.Disconnected)
                {
                    error = "当前状态 " + State + "，请先断开再连接。";
                    return false;
                }
                SetState(EngineState.Connecting);
                Log("开始连接：DENI=" + _deniPath + "，网卡=" + (string.IsNullOrWhiteSpace(_resolvedNic) ? "按 DENI MAC 自动匹配" : _resolvedNic));

                DarraEtherCAT master = null;
                try
                {
                    if (string.IsNullOrWhiteSpace(_deniPath))
                    {
                        error = "未指定 DENI。请把 config.deni 放到 EtherCATRestore，或用 --deni / tool_changer.json 的 deni 字段指定。";
                        FailConnect(error);
                        return false;
                    }
                    if (!File.Exists(_deniPath))
                    {
                        error = "DENI 不存在：" + _deniPath;
                        FailConnect(error);
                        return false;
                    }

                    string nic = _resolvedNic;
                    if (string.IsNullOrWhiteSpace(nic))
                    {
                        if (!TryAutoResolveNic(out nic, out error))
                        {
                            FailConnect(error);
                            return false;
                        }
                        _resolvedNic = nic;
                    }

                    master = new DarraEtherCAT()
                        .SetENI(_deniPath)
                        .SetNetwork(nic)
                        .DisableAutoStartup();
                    DarraEtherCAT.BuildResult result = master.Build();
                    if (result == null || !result.Success)
                    {
                        error = "Build 失败：" + (result == null ? "无结果" : result.Message);
                        SafeClose(master);
                        FailConnect(error);
                        return false;
                    }
                    if (result.Master != null && !ReferenceEquals(result.Master, master))
                        master = result.Master;

                    _master = master;
                    Log(string.Format(CultureInfo.InvariantCulture,
                        "Build 成功：从站 {0} 个，总线周期 {1} ns。", master.SlaveCount, master.LoopCycle));

                    if (master.SlaveCount == 0)
                    {
                        error = "总线上没有扫到从站；本案例不会凭空造站。请检查供电/接线/DENI。";
                        SafeClose(master);
                        _master = null;
                        FailConnect(error);
                        return false;
                    }

                    ValidateConfiguredIndices();

                    // 自动重扫的登记门：AddGroup / IsOptional 会触发 SDK 重算并可能立即起表。
                    // 连接期先关掉，等 OP 且槽位登记完再按配置恢复。
                    try { master.Diagnostics.HotSwapAutoRescanEnabled = false; }
                    catch (Exception ex) { Log("连接期关闭自动重扫失败（继续）：" + ToolChangerConfig.Describe(ex)); }

                    if (!RegisterSlots(master, out error))
                    {
                        RemoveHotConnectGroups(master);
                        SafeClose(master);
                        _master = null;
                        FailConnect(error);
                        return false;
                    }

                    // 逐站真 WKC 探针（只读观测，模式 OFF 时零行为）。打开后才能证明"拔掉的模块 WKC 归零"。
                    try
                    {
                        bool ok = master.Diagnostics.SetWkcProbeMode(1);
                        _wkcProbeMode = master.Diagnostics.WkcProbeMode;
                        Log("逐站真 WKC 探针模式设为 1（PROBE_READ），返回=" + ok + "，实际模式=" + _wkcProbeMode);
                    }
                    catch (Exception ex)
                    {
                        Log("WKC 探针模式设置失败（只影响观测，不影响安全）：" + ToolChangerConfig.Describe(ex));
                    }

                    string stateError;
                    if (!master.SetState(EcState.PreOp, out stateError))
                    {
                        error = "切 PreOp 失败：" + (stateError ?? "无说明");
                        RemoveHotConnectGroups(master);
                        SafeClose(master);
                        _master = null;
                        FailConnect(error);
                        return false;
                    }
                    Log("总线已到 PreOp。热插拔分组状态：" + DescribeHotConnectGroups(master)
                        + "（组表在 Build 后登记，present/absent 匹配要等下一次重扫更新；"
                        + "缺席站不阻塞 OP 由组表在 SetState 时直接判定）");

                    if (!master.SetState(EcState.OP, out stateError))
                    {
                        error = "切 OP 失败：" + (stateError ?? "无说明");
                        RemoveHotConnectGroups(master);
                        SafeClose(master);
                        _master = null;
                        FailConnect(error);
                        return false;
                    }
                    Log("总线已到 OP，开始等待槽位与期望 WKC 建立……");

                    WaitForOpSettled(master, 3000);

                    _masterState = SafeMasterState(master);
                    _aggregatedState = SafeAggregatedState(master);
                    _isRealOp = SafeIsRealOp(master);
                    _configuredExpectedWkc = SafeExpectedWkc(master);
                    _lastExpectedSeen = _configuredExpectedWkc;
                    Log(string.Format(CultureInfo.InvariantCulture,
                        "OP 建立：master.State={0}，聚合态={1}，IsRealOp={2}，ExpectedWKC={3}，ActualWKC={4}。",
                        _masterState, _aggregatedState, _isRealOp, _configuredExpectedWkc, SafeActualWkc(master)));
                    if (_configuredExpectedWkc == 0)
                        Log("警告：期望 WKC 读数为 0（未建立/不可用），本案例把配置基线标为未知，不用 0 冒充。");

                    if (!CreateArmController(master, out error))
                    {
                        // 机器人不可用不阻止工具快插演示；但要把原因说清楚。
                        Log("机器人运动不可用：" + error);
                        error = null;
                    }

                    SubscribeEvents(master);

                    _autoRescanEnabled = _config.AutoRescan;
                    _autoRescanIntervalMs = _config.AutoRescanIntervalMs;
                    try
                    {
                        master.Diagnostics.HotSwapAutoRescanIntervalMs = _autoRescanIntervalMs;
                        master.Diagnostics.HotSwapAutoRescanEnabled = _autoRescanEnabled;
                        Log("自动重扫：" + (_autoRescanEnabled ? "开" : "关")
                            + "，周期=" + master.Diagnostics.HotSwapAutoRescanIntervalMs + "ms"
                            + "（仅登记过 optional / Hot-Connect 组时才真正起表；本案例已登记 Hot-Connect 组）");
                    }
                    catch (Exception ex)
                    {
                        Log("恢复自动重扫设置失败：" + ToolChangerConfig.Describe(ex));
                    }

                    _stopSupervisor = false;
                    _supervisor = new Thread(SupervisorLoop);
                    _supervisor.IsBackground = true;
                    _supervisor.Name = "RobotToolChanger.Supervisor";
                    _supervisor.Priority = ThreadPriority.Normal;
                    _supervisor.Start();

                    SetState(EngineState.Connected);
                    RefreshSnapshot();
                    Log("连接完成。");
                    return true;
                }
                catch (Exception ex)
                {
                    error = "连接异常：" + ToolChangerConfig.Describe(ex);
                    // 异常可能发生在机器人控制已启动之后：先撤 RT 命令许可、退订 PDO 周期回调、停管家线程，再关主站，
                    // 否则 Disconnect 会被 State=Disconnected 提前短路，留下孤儿线程和未退订的周期回调。
                    DisposeArm();
                    RemoveHotConnectGroups(master);
                    SafeClose(master);
                    _master = null;
                    FailConnect(error);
                    return false;
                }
            }
        }

        public void Disconnect()
        {
            lock (_connectGate)
            {
                if (State == EngineState.Disconnected)
                {
                    // Connect 异常路径可能在状态已回到 Disconnected 后仍留下管家线程和未退订的 PDO 周期回调；
                    // 这里兜底释放，避免下一次 Connect 覆盖 _arm 时泄漏旧线程/旧订阅。
                    DisposeArm();
                    return;
                }
                SetState(EngineState.Disconnecting);
                Log("断开：停止监督与机器人运动……");

                _stopSupervisor = true;
                JoinSupervisor();

                DisposeArm();

                DarraEtherCAT master = _master;
                _master = null;
                if (master != null)
                {
                    // 先停自动重扫，避免移除组表时通知链把定时器又拉起来，和 Close 抢主站上下文。
                    try { master.Diagnostics.HotSwapAutoRescanEnabled = false; }
                    catch (Exception ex) { Log("断开时关闭自动重扫失败（继续）：" + ToolChangerConfig.Describe(ex)); }
                    RemoveHotConnectGroups(master);
                    UnsubscribeEvents(master);
                }
                SafeClose(master);

                _safety.ClearForDisconnect();
                _configuredExpectedWkc = 0;
                _lastExpectedSeen = 0;
                _wkcDeficitStreak = 0;
                _lastRescanCount = -1;
                _lastRescanResult = 0;
                _lastRescanTimeUtc = DateTime.MinValue;
                for (int i = 0; i < _slots.Length; i++)
                {
                    _slots[i].Ready = false;
                    _slots[i].Faulted = false;
                    _slots[i].Phase = SlotPhase.Unknown;
                    _slots[i].ProfileApplied = false;
                    _slots[i].LastReadyIdentity = new ModuleIdentity();
                    _slots[i].LastIdentitySeen = new ModuleIdentity();
                    _slots[i].IdentityStableCount = 0;
                    _slots[i].LossLatched = false;
                    _slots[i].EverSeen = false;
                }
                SetState(EngineState.Disconnected);
                RefreshSnapshot();
                Log("已断开。");
            }
        }

        private void FailConnect(string error)
        {
            _lastError = error ?? string.Empty;
            if (!string.IsNullOrEmpty(error)) Log("连接失败：" + error);
            SetState(EngineState.Disconnected);
            RefreshSnapshot();
        }

        /// <summary>
        /// 释放机器人控制（唯一实现）。Disconnect 与 Connect 异常路径都走这里：
        /// 先受控下线，再退订 PDO 周期回调并停管家线程，避免异常路径留下的线程在下次 Connect 后被覆盖成孤儿。
        /// </summary>
        private void DisposeArm()
        {
            RobotArmController arm = _arm;
            _arm = null;
            if (arm == null) return;
            // RobotArmController.Dispose 内部已是完整受控下线：撤 RT 命令许可 → 停轨迹 → DisableOperation
            // → DisableVoltage → 退订 PDO 周期回调 → 停管家线程。这里不再重复 StopAndDisable（会二次写控制字）。
            try { arm.Dispose(); }
            catch (Exception ex) { Log("释放机器人控制异常：" + ToolChangerConfig.Describe(ex)); }
        }

        private void ValidateConfiguredIndices()
        {
            var problems = new StringBuilder();
            foreach (SlotDefinition slot in _config.Slots)
            {
                if (slot.SlaveIndex > _master.SlaveCount)
                    problems.Append("槽位 ").Append(slot.SlotNumber).Append(" 的从站 ")
                        .Append(slot.SlaveIndex).Append(" 超出托管从站表 ").Append(_master.SlaveCount)
                        .Append("；该槽位将显示缺失（SDK 托管从站表在 Build 时建表，运行中新增的链尾站不会自动进入该表）。\n");
            }
            foreach (int arm in _config.ArmSlaves)
            {
                if (arm > _master.SlaveCount)
                    problems.Append("机器人轴从站 ").Append(arm).Append(" 超出托管从站表。\n");
            }
            if (problems.Length > 0) Log(problems.ToString().TrimEnd());
        }

        private bool RegisterSlots(DarraEtherCAT master, out string error)
        {
            error = null;
            foreach (SlotState slot in _slots)
            {
                SlotDefinition def = slot.Definition;
                bool scanned = def.SlaveIndex <= master.SlaveCount;

                // Hot-Connect 组表与"本次扫描有没有这个站"无关：组按 Alias 登记，
                // 缺席的槽位也必须登记，否则插入后该站不享受"可选站不阻塞 OP"语义。
                if (def.Registration == SlotRegistration.HotConnect)
                {
                    // 原生 Hot-Connect 组表按 master_index 静态保存，Close/Dispose 不会清表。
                    // 同一进程重连时直接 AddGroup 会因 group_id 已存在而返回 false，
                    // 误报"登记失败"导致 Connect 失败；先删同名旧组再登记，保证 Connect 幂等。
                    try { HotConnect.RemoveGroup((ushort)def.SlotNumber, master.MasterNumber); }
                    catch (Exception ex) { Log("槽位 " + def.SlotNumber + " 清理旧 Hot-Connect 组异常：" + ToolChangerConfig.Describe(ex)); }
                    bool added = HotConnect.AddGroup((ushort)def.SlotNumber, (ushort)def.Alias, 0, 0, master.MasterNumber);
                    Log(string.Format(CultureInfo.InvariantCulture,
                        "槽位 {0} 登记 Hot-Connect：group={0} alias=0x{1:X4} 从站={2}（本次扫描{3}）→ {4}。"
                        + "SDK 的组匹配发生在扫描期，本次 Build 已先扫描，is_present 诊断要等下一次重扫更新；"
                        + "后续 SetState 直接读组表，缺席站不阻塞 OP。",
                        def.SlotNumber, def.Alias, def.SlaveIndex,
                        scanned ? "在位" : "缺席", added ? "已登记" : "登记失败"));
                    if (!added)
                    {
                        error = "槽位 " + def.SlotNumber + " 的 Hot-Connect 组登记失败"
                            + "（检查 alias 是否非 0、组号是否重复；SDK 每组主站最多 32 个 Hot-Connect 组）。";
                        return false;
                    }
                    if (!scanned)
                        slot.SetPhase(SlotPhase.Absent, "Build 时未扫到该从站；Hot-Connect 组已登记，等插入后重扫");
                    continue;
                }

                if (!scanned)
                {
                    slot.SetPhase(SlotPhase.Absent, "Build 时未扫到该从站（托管从站表不重建）");
                    continue;
                }
                SlaveType slave = master.Slaves[def.SlaveIndex - 1];
                switch (def.Registration)
                {
                    case SlotRegistration.IsOptional:
                        try
                        {
                            slave.IsOptional = true;
                            Log("槽位 " + def.SlotNumber + " 置 slave.IsOptional=true（OP 前）。注意：可选站在期望 WKC 中恒贡献 0，"
                                + "拔掉后不会出现聚合 WKC 亏空；且 HotSwapRebuild 会跳过 capabilities.is_optional 槽位，"
                                + "换不同型号模块不会走原位重配置。详见 README。");
                        }
                        catch (Exception ex)
                        {
                            error = "槽位 " + def.SlotNumber + " 置 IsOptional 失败：" + ToolChangerConfig.Describe(ex);
                            return false;
                        }
                        break;
                    default:
                        Log("槽位 " + def.SlotNumber + " registration=none：不做可选登记（缺席会按必需站处理）。");
                        break;
                }
            }
            return true;
        }

        /// <summary>
        /// 断开时清掉本案例登记的 Hot-Connect 组：原生组表跨 master 生命周期保留，
        /// 不清理会在同一 master_index 重连时留下旧 alias，并占用有限的 32 个组槽。
        /// </summary>
        private void RemoveHotConnectGroups(DarraEtherCAT master)
        {
            if (master == null || master.IsDisposed) return;
            for (int i = 0; i < _config.Slots.Count; i++)
            {
                SlotDefinition def = _config.Slots[i];
                if (def.Registration != SlotRegistration.HotConnect) continue;
                try { HotConnect.RemoveGroup((ushort)def.SlotNumber, master.MasterNumber); }
                catch (Exception ex)
                {
                    Log("槽位 " + def.SlotNumber + " 移除 Hot-Connect 组异常：" + ToolChangerConfig.Describe(ex));
                }
            }
        }

        private bool CreateArmController(DarraEtherCAT master, out string error)
        {
            error = null;
            if (_config.ArmSlaves.Length == 0)
            {
                error = "配置里没有 armSlaves，机器人运动不可用（工具快插监控不受影响）。";
                return false;
            }
            var arm = new RobotArmController(_config, _safety, Log);
            _arm = arm;
            bool ok = arm.Configure(master, out error);
            if (!ok && string.IsNullOrEmpty(error)) error = "机器人轴不可用。";
            return ok;
        }

        // =====================================================================
        // 对外操作
        // =====================================================================

        public bool RescanNow(out int code, out string text)
        {
            code = -1;
            text = null;
            DarraEtherCAT master = _master;
            if (master == null || master.IsDisposed)
            {
                text = "主站未连接。";
                return false;
            }
            try
            {
                Log("手动重扫：调用 master.Diagnostics.HotSwapRebuild()……");
                code = master.Diagnostics.HotSwapRebuild();
                text = DescribeHotSwapResult(code);
                Log("手动重扫返回 " + code + "：" + text);
                try
                {
                    master.Diagnostics.RefreshTopology();
                    Log("拓扑视图已刷新（RefreshTopology）。");
                }
                catch (Exception ex)
                {
                    Log("RefreshTopology 失败：" + ToolChangerConfig.Describe(ex));
                }
                return code == 0;
            }
            catch (Exception ex)
            {
                text = "手动重扫异常：" + ToolChangerConfig.Describe(ex);
                Log(text);
                return false;
            }
        }

        public bool SetAutoRescan(bool enabled, int intervalMs, out string error)
        {
            error = null;
            DarraEtherCAT master = _master;
            if (master == null || master.IsDisposed) { error = "主站未连接。"; return false; }
            try
            {
                if (intervalMs > 0)
                    master.Diagnostics.HotSwapAutoRescanIntervalMs = intervalMs;
                master.Diagnostics.HotSwapAutoRescanEnabled = enabled;
                _autoRescanEnabled = master.Diagnostics.HotSwapAutoRescanEnabled;
                _autoRescanIntervalMs = master.Diagnostics.HotSwapAutoRescanIntervalMs;
                Log("自动重扫设置为 " + (_autoRescanEnabled ? "开" : "关") + "，周期=" + _autoRescanIntervalMs + "ms。");
                return true;
            }
            catch (Exception ex)
            {
                error = "设置自动重扫失败：" + ToolChangerConfig.Describe(ex);
                return false;
            }
        }

        public bool SetWkcProbeMode(int mode, out string error)
        {
            error = null;
            DarraEtherCAT master = _master;
            if (master == null || master.IsDisposed) { error = "主站未连接。"; return false; }
            if (mode != 0 && mode != 1) { error = "探针模式只支持 0（OFF）或 1（PROBE_READ）。"; return false; }
            try
            {
                bool ok = master.Diagnostics.SetWkcProbeMode(mode);
                _wkcProbeMode = master.Diagnostics.WkcProbeMode;
                Log("逐站真 WKC 探针模式设置为 " + mode + "，返回=" + ok + "，实际=" + _wkcProbeMode + "。");
                if (!ok) error = "SetWkcProbeMode 返回 false。";
                return ok;
            }
            catch (Exception ex)
            {
                error = "设置探针模式失败：" + ToolChangerConfig.Describe(ex);
                return false;
            }
        }

        public bool ArmEnable(out string error)
        {
            error = null;
            RobotArmController arm = _arm;
            if (arm == null) { error = "机器人控制未初始化（检查 armSlaves 配置与从站 CiA402 能力）。"; return false; }
            if (!arm.EnableAll(out error)) { Log("使能失败：" + error); return false; }
            RefreshSnapshot();
            return true;
        }

        public bool ArmStart(out string error)
        {
            error = null;
            RobotArmController arm = _arm;
            if (arm == null) { error = "机器人控制未初始化。"; return false; }

            // 全部槽位就绪才允许启动轨迹（README §安全策略）：轨迹是带着末端工具跑的，
            // 槽位没就绪 = 末端工具状态未知，不允许开跑。判定口径与 Tick()/Acknowledge() 同走
            // ComputeSlotsReady，不另写一份；Tick() 里的运行中兜底只是第二道网，不是放行依据。
            bool allReady;
            string slotProblem;
            ComputeSlotsReady(out allReady, out slotProblem);
            if (!allReady)
            {
                error = "工具槽位未全部就绪，拒绝启动轨迹：" + slotProblem;
                return false;
            }

            string problem;
            if (!arm.AllOperationEnabled(out problem))
            {
                error = "机器人轴未全部 OperationEnabled（" + problem + "）；请先 arm enable。";
                return false;
            }
            if (!arm.StartTrajectory(out error)) return false;
            SetState(EngineState.Running);
            RefreshSnapshot();
            return true;
        }

        /// <summary>
        /// 保持位置：CSP 目标冻结、伺服保持使能。reason 会写进安全日志，
        /// 让现场能看出"为什么停下"（操作员 / Ctrl+C / 关窗 / 安全事件），不统一写成一句话。
        /// </summary>
        public bool ArmHold(string reason, out string error)
        {
            error = null;
            RobotArmController arm = _arm;
            if (arm == null) { error = "机器人控制未初始化。"; return false; }
            arm.HoldPosition(string.IsNullOrWhiteSpace(reason) ? "操作员保持" : reason);
            if (State == EngineState.Running) SetState(EngineState.Ready);
            RefreshSnapshot();
            return true;
        }

        public bool EmergencyStop(string reason)
        {
            SafetyFault fault;
            bool latched = _safety.Latch(SafetyTrigger.EmergencyStop, "ESTOP",
                string.IsNullOrWhiteSpace(reason) ? "操作员急停" : reason, 0, 0, out fault);
            RobotArmController arm = _arm;
            if (arm != null) arm.EmergencyStop(reason);
            SetState(EngineState.Faulted);
            if (latched) RaiseFaulted(fault);
            Log("急停锁存：" + fault.ToText());
            RefreshSnapshot();
            return latched;
        }

        public bool Acknowledge(out string error)
        {
            error = null;
            bool allReady;
            string slotProblem;
            ComputeSlotsReady(out allReady, out slotProblem);
            bool armHealthy = true;
            string armProblem = null;
            RobotArmController arm = _arm;
            if (arm != null && arm.AnyUsable) armHealthy = arm.IsHealthy(out armProblem);
            else if (arm != null) Log("确认复位：未配置可用的机器人轴，本次按工具快插场景只校验槽位。");
            if (!_safety.TryAcknowledge(allReady, slotProblem, armHealthy, armProblem, out error))
            {
                Log("确认复位被拒：" + error);
                return false;
            }
            Log("安全锁存已确认清除。机器人仍保持位置；恢复轨迹请显式 arm start。");
            SetState(allReady ? EngineState.Ready : EngineState.Connected);
            RefreshSnapshot();
            return true;
        }

        public bool SetToolOutput(int slotNumber, string fieldName, string valueText, out string error)
        {
            error = null;
            SlotState slot = FindSlot(slotNumber);
            if (slot == null) { error = "没有槽位 " + slotNumber + "。"; return false; }
            if (!slot.Ready || slot.Profile == null)
            {
                error = "槽位 " + slotNumber + " 未就绪（" + slot.Phase + "），拒绝写工具输出。";
                return false;
            }
            if (slot.Definition.SlaveIndex > (_master == null ? 0 : _master.SlaveCount))
            {
                error = "槽位 " + slotNumber + " 的从站不在托管表。";
                return false;
            }
            PdoOutputField field = null;
            for (int i = 0; i < slot.Profile.Outputs.Count; i++)
            {
                if (string.Equals(slot.Profile.Outputs[i].Name, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    field = slot.Profile.Outputs[i];
                    break;
                }
            }
            if (field == null)
            {
                var names = new StringBuilder();
                for (int i = 0; i < slot.Profile.Outputs.Count; i++)
                {
                    if (names.Length > 0) names.Append(", ");
                    names.Append(slot.Profile.Outputs[i].Name);
                }
                error = "槽位 " + slotNumber + " 的模块 " + slot.Profile.Kind + " 没有输出字段 " + fieldName
                    + "（可用：" + (names.Length == 0 ? "无" : names.ToString()) + "）。";
                return false;
            }
            byte[] data;
            if (!ToolChangerConfig.TryEncodeInteger(valueText, field.Size, ToolChangerConfig.IsSignedType(field.TypeName), out data))
            {
                error = "值 " + valueText + " 无法编码为 " + field.TypeName + "。";
                return false;
            }
            SlaveType slave = _master.Slaves[slot.Definition.SlaveIndex - 1];
            try
            {
                // 掉线/非 OP 时一律不写：PDO 输出不能"先攒着等回线再执行"，
                // 工具动作（夹爪/真空/焊枪）必须只在实测在线的 OP 站上生效。
                // OP 基础态 + AL Error(0x10) 不能算"干净 OP"：OP+Error 的站不该被当作
                // 就绪槽位（否则工具输出/轨迹会放行一个总线报错的模块）。
                if (slave.IsLost || !IsCleanOp(slave.State))
                {
                    error = "槽位 " + slotNumber + " 的从站 " + slot.Definition.SlaveIndex
                        + " 不在 OP（IsLost=" + slave.IsLost + "，State=" + slave.State + "），拒绝写工具输出。";
                    return false;
                }
                if (field.Offset + field.Size > slave.Obytes)
                {
                    error = "字段偏移越界：offset=" + field.Offset + " size=" + field.Size + " Obytes=" + slave.Obytes;
                    return false;
                }
                bool ok = slave.PDO.TryWriteOutputBatch(new[] { new PdoOutputPatch(field.Offset, data) });
                if (!ok)
                {
                    error = "PDO 输出写入失败（TryWriteOutputBatch=false）。";
                    return false;
                }
                Log("槽位 " + slotNumber + " 写入输出 " + field.Name + "=" + valueText + "（offset=" + field.Offset + "）。");
                RefreshSnapshot();
                return true;
            }
            catch (Exception ex)
            {
                error = "写工具输出异常：" + ToolChangerConfig.Describe(ex);
                return false;
            }
        }

        // =====================================================================
        // 监督线程
        // =====================================================================

        private void SupervisorLoop()
        {
            int period = _config.SupervisorPeriodMs;
            while (!_stopSupervisor)
            {
                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    _lastError = "监督线程异常：" + ToolChangerConfig.Describe(ex);
                    Log(_lastError);
                }
                // 用较细的睡眠粒度保证断开时能及时退出。
                int slept = 0;
                while (slept < period && !_stopSupervisor)
                {
                    int chunk = Math.Min(50, period - slept);
                    Thread.Sleep(chunk);
                    slept += chunk;
                }
            }
        }

        private void Tick()
        {
            DarraEtherCAT master = _master;
            if (master == null || master.IsDisposed) return;

            DrainArmEvents();
            DrainSdkEvents();

            int[] probeActual = null, probeExpected = null, probeAge = null;
            try
            {
                probeActual = master.Diagnostics.SlaveWkcProbeActual;
                probeExpected = master.Diagnostics.SlaveWkcProbeExpected;
                probeAge = master.Diagnostics.SlaveWkcProbeAgeMs;
            }
            catch (Exception ex)
            {
                _lastError = "读逐站 WKC 探针失败：" + ToolChangerConfig.Describe(ex);
                Log(_lastError);
            }

            for (int i = 0; i < _slots.Length; i++)
            {
                try
                {
                    TickSlot(master, _slots[i], probeActual, probeExpected, probeAge);
                }
                catch (Exception ex)
                {
                    // 未知状态 = 不允许放行运动：必须清 Ready，否则 ComputeSlotsReady 仍可能判"全部就绪"。
                    _slots[i].Faulted = true;
                    _slots[i].Ready = false;
                    _slots[i].ProfileApplied = false;
                    _slots[i].Detail = "槽位监督异常：" + ToolChangerConfig.Describe(ex);
                    _lastError = _slots[i].Detail;
                    Log(_slots[i].Detail);
                }
            }

            _masterState = SafeMasterState(master);
            _aggregatedState = SafeAggregatedState(master);
            _isRealOp = SafeIsRealOp(master);
            _cycleCount = SafeCycleCount(master);
            TickWkc(master);
            TickRescanBookkeeping(master);

            bool allReady;
            string slotProblem;
            ComputeSlotsReady(out allReady, out slotProblem);

            if (_safety.IsLatched)
            {
                SetState(EngineState.Faulted);
            }
            else if (State == EngineState.Running)
            {
                if (!allReady)
                {
                    // 槽位在运行中进入配置/未就绪（尚未构成安全锁存时）也不允许继续跑轨迹。
                    RobotArmController arm = _arm;
                    if (arm != null) arm.HoldPosition("槽位未全部就绪：" + slotProblem);
                    SetState(EngineState.Connected);
                }
                else
                {
                    SetState(EngineState.Running);
                }
            }
            else
            {
                SetState(allReady ? EngineState.Ready : EngineState.Connected);
            }

            RefreshSnapshot();
        }

        private void TickSlot(DarraEtherCAT master, SlotState slot,
            int[] probeActual, int[] probeExpected, int[] probeAge)
        {
            SlotDefinition def = slot.Definition;
            if (def.SlaveIndex > master.SlaveCount)
            {
                slot.SetPhase(SlotPhase.Absent, def.Registration == SlotRegistration.HotConnect
                    ? "从站 " + def.SlaveIndex + " 超出本次扫描表（Hot-Connect 组已登记，插入后重扫接入）"
                    : "从站 " + def.SlaveIndex + " 超出托管从站表（Build 时未扫到）");
                slot.Ready = false;
                slot.Kind = "缺失";
                return;
            }

            SlaveType slave = master.Slaves[def.SlaveIndex - 1];
            slot.LastInputsText = "—";

            bool isLost;
            WcContribution wc;
            EcState state;
            EcALState alCode;
            uint ibytes, obytes;
            try
            {
                isLost = slave.IsLost;
                wc = slave.WcContributed;
                state = slave.State;
                alCode = slave.ErrorCode;
                ibytes = slave.Ibytes;
                obytes = slave.Obytes;
            }
            catch (Exception ex)
            {
                slot.Faulted = true;
                slot.Detail = "读从站状态失败：" + ToolChangerConfig.Describe(ex);
                _lastError = slot.Detail;
                return;
            }

            slot.LastIoText = "out " + obytes + " B / in " + ibytes + " B";

            int idx = def.SlaveIndex;
            int pa = (probeActual != null && idx < probeActual.Length) ? probeActual[idx] : -1;
            int pe = (probeExpected != null && idx < probeExpected.Length) ? probeExpected[idx] : -1;
            int page = (probeAge != null && idx < probeAge.Length) ? probeAge[idx] : -1;
            slot.LastProbeActual = pa;
            slot.LastProbeExpected = pe;
            slot.LastProbeAgeMs = page;
            slot.LastIsLost = isLost;
            slot.LastStateText = state.ToString();
            slot.LastAlText = "AL=" + alCode;
            slot.LastWcText = DescribeWcContribution(wc);

            bool op = IsCleanOp(state);
            bool contributed = wc == WcContribution.Contributed;
            bool probePositive = pe == 1 && pa >= 1;
            bool confirmedPresent = !isLost && (op || contributed || probePositive);
            bool strongAbsent = isLost || (!confirmedPresent && wc == WcContribution.NotContributed);

            if (!confirmedPresent)
            {
                slot.ConsecutiveAbsent++;
                slot.ConsecutivePresent = 0;
            }
            else
            {
                slot.ConsecutivePresent++;
                slot.ConsecutiveAbsent = 0;
            }

            if (!confirmedPresent)
            {
                slot.Ready = false;
                slot.ProfileApplied = false;
                string evidence = BuildLossEvidence(slave, isLost, wc, state, alCode, pa, pe, page);
                if (!slot.EverSeen)
                {
                    slot.SetPhase(SlotPhase.Absent, "未观测到在位（" + evidence + "）");
                    return;
                }
                slot.SetPhase(SlotPhase.Lost, evidence);
                if (strongAbsent || slot.ConsecutiveAbsent >= 2)
                {
                    if (!slot.LossLatched)
                    {
                        slot.LossLatched = true;
                        slot.RecoveryLogged = false;
                        slot.Faulted = true;
                        string detail = string.Format(CultureInfo.InvariantCulture,
                            "槽位 {0}（从站 {1}，alias 0x{2:X4}）模块丢失：{3}",
                            def.SlotNumber, def.SlaveIndex, def.Alias, evidence);
                        SafetyFault fault;
                        bool newly = _safety.Latch(SafetyTrigger.ModuleLost, "MODULE_LOST", detail,
                            def.SlotNumber, def.SlaveIndex, out fault);
                        Log(detail);
                        if (newly)
                        {
                            RaiseFaulted(fault);
                            RobotArmController arm = _arm;
                            if (arm != null) arm.HoldPosition(detail);
                        }
                    }
                }
                return;
            }

            // 在位：先稳定读身份，再谈配置/就绪。
            if (!op)
            {
                slot.SetPhase(SlotPhase.Present, "在位但未到 OP（State=" + state + "，AL=" + alCode + "）");
                slot.Ready = false;
                return;
            }

            ModuleIdentity identity;
            string identityError;
            if (!TryReadIdentity(slave, out identity, out identityError))
            {
                slot.SetPhase(SlotPhase.Present, "身份读取失败：" + identityError);
                slot.Ready = false;
                return;
            }
            if (identity.IsEmpty)
            {
                slot.SetPhase(SlotPhase.Present, "已到 OP 但身份全 0（元数据尚未建立，继续等待）");
                slot.Ready = false;
                return;
            }

            if (!identity.Equals(slot.LastIdentitySeen))
            {
                slot.LastIdentitySeen = identity;
                slot.IdentityStableCount = 1;
                slot.IdentityStableSinceUtc = DateTime.UtcNow;
                slot.UnknownLogged = false;
                slot.SetPhase(SlotPhase.Present, "读到身份：" + identity.ToShortText());
                slot.Ready = false;
                return;   // 下一拍再确认稳定性，避免读到换件瞬态
            }
            slot.IdentityStableCount++;
            if (slot.IdentityStableCount < 2
                || (DateTime.UtcNow - slot.IdentityStableSinceUtc).TotalMilliseconds < 100.0)
            {
                return;   // 身份尚未稳定
            }

            slot.EverSeen = true;
            slot.InstalledIdentity = identity;

            // Hot-Connect 槽位的身份包含 ESC Alias（0x0012）。若实测 Alias 与配置不符，
            // 站可能被 HotSwap 重定到别的槽位；按身份不符拒绝配置，不能只凭从站下标认槽位。
            if (def.Registration == SlotRegistration.HotConnect && identity.Alias != (ushort)def.Alias)
            {
                slot.Ready = false;
                slot.ProfileApplied = false;
                slot.SetPhase(SlotPhase.ConfigurationFailed,
                    "Alias 不符：配置 0x" + def.Alias.ToString("X4", CultureInfo.InvariantCulture)
                    + "，实测 0x" + identity.Alias.ToString("X4", CultureInfo.InvariantCulture));
                if (!slot.UnknownLogged)
                {
                    slot.UnknownLogged = true;
                    string detail = string.Format(CultureInfo.InvariantCulture,
                        "槽位 {0}（从站 {1}）Alias 不符：配置 0x{2:X4}，实测 0x{3:X4}。拒绝配置与运动。",
                        def.SlotNumber, def.SlaveIndex, def.Alias, identity.Alias);
                    SafetyFault aliasFault;
                    if (_safety.Latch(SafetyTrigger.ModuleMismatch, "HOTCONNECT_ALIAS_MISMATCH", detail,
                        def.SlotNumber, def.SlaveIndex, out aliasFault))
                    {
                        RaiseFaulted(aliasFault);
                        RobotArmController armAlias = _arm;
                        if (armAlias != null) armAlias.HoldPosition(detail);
                    }
                    Log(detail);
                }
                return;
            }

            if (slot.LossLatched && !slot.RecoveryLogged)
            {
                slot.RecoveryLogged = true;
                Log(string.Format(CultureInfo.InvariantCulture,
                    "槽位 {0} 重新观测到在位：{1}（安全锁存仍保留，待槽位就绪 + 操作员确认）。",
                    def.SlotNumber, identity.ToShortText()));
            }

            if (slot.Ready && slot.LastReadyIdentity.Equals(identity))
            {
                slot.LastInputsText = DecodeInputs(slot, slave);
                return;
            }

            bool firstAdoption = slot.LastReadyIdentity.IsEmpty;
            bool sameModule = !firstAdoption && identity.SameModule(slot.LastReadyIdentity);
            if (sameModule)
            {
                // 同一模块恢复：若掉线期间已把 ProfileApplied 清掉，重新下发一次 profile
                // （模块可能掉过电，SDO 参数未必保留）；下发失败则按配置失败锁存。
                if (slot.Profile != null && !slot.ProfileApplied)
                {
                    string reapplyError;
                    if (!ApplyProfile(slot, slave, slot.Profile, out reapplyError))
                    {
                        slot.Ready = false;
                        slot.ProfileApplied = false;
                        slot.Faulted = true;
                        slot.SetPhase(SlotPhase.ConfigurationFailed, reapplyError);
                        string detail = "槽位 " + def.SlotNumber + "（" + slot.Profile.Kind + "）恢复时重配失败：" + reapplyError;
                        SafetyFault reapplyFault;
                        if (_safety.Latch(SafetyTrigger.ModuleConfigFailed, "MODULE_CONFIG_FAILED", detail,
                            def.SlotNumber, def.SlaveIndex, out reapplyFault))
                        {
                            RaiseFaulted(reapplyFault);
                            RobotArmController armReapply = _arm;
                            if (armReapply != null) armReapply.HoldPosition(detail);
                        }
                        Log(detail);
                        return;
                    }
                    slot.ProfileApplied = true;
                }
                slot.Kind = slot.Profile == null ? "未知" : slot.Profile.Kind;
                slot.Ready = slot.Profile != null && slot.ProfileApplied;
                slot.Faulted = slot.Ready ? false : slot.Faulted;
                if (slot.Ready) slot.LastInputsText = DecodeInputs(slot, slave);
                slot.SetPhase(slot.Ready ? SlotPhase.Ready : SlotPhase.Present,
                    slot.Ready ? "同一模块已就绪" : "同一模块在位，等待配置");
                slot.LossLatched = false;
                return;
            }

            // 身份变化（首次上电 / 换模块）。先做 CoE 0x1018 交叉校验（能读就读，读不到按 SII 身份）。
            string crossNote;
            if (!CrossCheckIdentity(slave, identity, out crossNote))
            {
                slot.IdentityConflict = true;
                slot.Ready = false;
                slot.SetPhase(SlotPhase.ConfigurationFailed, crossNote);
                string detail = string.Format(CultureInfo.InvariantCulture,
                    "槽位 {0}（从站 {1}）身份冲突：SII={2}；CoE 0x1018={3}。拒绝配置与运动。",
                    def.SlotNumber, def.SlaveIndex, identity.ToShortText(), crossNote);
                SafetyFault fault;
                if (_safety.Latch(SafetyTrigger.ModuleMismatch, "IDENTITY_CONFLICT", detail,
                    def.SlotNumber, def.SlaveIndex, out fault))
                {
                    RaiseFaulted(fault);
                    RobotArmController armConflict = _arm;
                    if (armConflict != null) armConflict.HoldPosition(detail);
                }
                Log(detail);
                return;
            }
            slot.IdentityConflict = false;

            ModuleProfile profile = FindProfile(identity);
            if (profile == null)
            {
                slot.Profile = null;
                slot.Kind = "未知模块";
                slot.Ready = false;
                slot.SetPhase(SlotPhase.ConfigurationFailed,
                    "目录里没有匹配 VID/PID 的模块：0x" + identity.VendorId.ToString("X8")
                    + "/0x" + identity.ProductId.ToString("X8"));
                if (!slot.UnknownLogged)
                {
                    slot.UnknownLogged = true;
                    string detail = "槽位 " + def.SlotNumber + " 插入了未登记模块（"
                        + identity.ToShortText() + "）；请在 tool_changer.json 增加该模块的 profile。";
                    Log(detail);
                    if (!firstAdoption)
                    {
                        SafetyFault fault;
                        if (_safety.Latch(SafetyTrigger.ModuleMismatch, "UNKNOWN_MODULE", detail,
                            def.SlotNumber, def.SlaveIndex, out fault))
                        {
                            RaiseFaulted(fault);
                            RobotArmController armUnknown = _arm;
                            if (armUnknown != null) armUnknown.HoldPosition(detail);
                        }
                    }
                }
                return;
            }

            slot.Kind = profile.Kind;
            slot.Profile = profile;
            slot.SetPhase(SlotPhase.Configuring, "匹配到模块 " + profile.Kind + "，校验 PDO 字节数 / 应用 profile……");

            string applyError;
            if (!ApplyProfile(slot, slave, profile, out applyError))
            {
                slot.Ready = false;
                slot.ProfileApplied = false;
                slot.Faulted = true;
                slot.SetPhase(SlotPhase.ConfigurationFailed, applyError);
                string detail = "槽位 " + def.SlotNumber + "（" + profile.Kind + "）配置失败：" + applyError;
                SafetyFault fault;
                if (_safety.Latch(SafetyTrigger.ModuleConfigFailed, "MODULE_CONFIG_FAILED", detail,
                    def.SlotNumber, def.SlaveIndex, out fault))
                {
                    RaiseFaulted(fault);
                    RobotArmController armCfg = _arm;
                    if (armCfg != null) armCfg.HoldPosition(detail);
                }
                Log(detail);
                return;
            }

            slot.ProfileApplied = true;
            slot.AppliedIdentity = identity;
            slot.Ready = true;
            slot.Faulted = false;
            slot.LossLatched = false;
            slot.LastReadyIdentity = identity;
            slot.LastInputsText = DecodeInputs(slot, slave);
            slot.SetPhase(SlotPhase.Ready, "模块 " + profile.Kind + " 已就绪（"
                + (identity.SerialReadable ? "SN 0x" + identity.Serial.ToString("X8") : "SN 不可读") + "）");
            Log("槽位 " + def.SlotNumber + " 模块就绪：" + profile.Kind + "，" + identity.ToShortText());

            if (!firstAdoption)
            {
                string detail = string.Format(CultureInfo.InvariantCulture,
                    "槽位 {0} 模块已更换/重新配置：{1}（旧 {2} → 新 {3}）。机器人保持位置，确认后可恢复轨迹。",
                    def.SlotNumber, profile.Kind,
                    slot.LastReadyIdentity.IsEmpty ? "无" : slot.LastReadyIdentity.ToShortText(),
                    identity.ToShortText());
                SafetyFault fault;
                if (_safety.Latch(SafetyTrigger.ModuleMismatch, "MODULE_REPLACED", detail,
                    def.SlotNumber, def.SlaveIndex, out fault))
                {
                    RaiseFaulted(fault);
                    RobotArmController armReplace = _arm;
                    if (armReplace != null) armReplace.HoldPosition(detail);
                }
                Log(detail);
            }
        }

        private bool ApplyProfile(SlotState slot, SlaveType slave, ModuleProfile profile, out string error)
        {
            error = null;
            try
            {
                // 1. 过程映像字节数校验。PDO 分配以 DENI 为准，本案例不在运行中重写 0x1C12/0x1C13。
                if (profile.ExpectedInputBytes > 0 && slave.Ibytes != (uint)profile.ExpectedInputBytes)
                {
                    error = string.Format(CultureInfo.InvariantCulture,
                        "输入过程映像 {0} B ≠ profile 期望 {1} B（DENI 未覆盖该模块或 ESI 不匹配）。",
                        slave.Ibytes, profile.ExpectedInputBytes);
                    return false;
                }
                if (profile.ExpectedOutputBytes > 0 && slave.Obytes != (uint)profile.ExpectedOutputBytes)
                {
                    error = string.Format(CultureInfo.InvariantCulture,
                        "输出过程映像 {0} B ≠ profile 期望 {1} B（DENI 未覆盖该模块或 ESI 不匹配）。",
                        slave.Obytes, profile.ExpectedOutputBytes);
                    return false;
                }

                for (int i = 0; i < profile.Outputs.Count; i++)
                {
                    PdoOutputField f = profile.Outputs[i];
                    if (f.Offset + f.Size > slave.Obytes)
                    {
                        error = "输出字段 " + f.Name + " 偏移越界（offset=" + f.Offset + " size=" + f.Size
                            + " Obytes=" + slave.Obytes + "）。";
                        return false;
                    }
                }

                // 2. profile 里的 SDO 配置（应用参数，不是 PDO 分配）。逐条如实记录返回码。
                for (int i = 0; i < profile.SdoWrites.Count; i++)
                {
                    SdoWrite w = profile.SdoWrites[i];
                    string desc = string.IsNullOrEmpty(w.Description) ? ("0x" + w.Index.ToString("X4") + ":" + w.SubIndex) : w.Description;
                    if (slave.CoE == null)
                    {
                        string msg = "模块声明了 SDO 配置 " + desc + "，但该从站无 CoE。";
                        if (w.Required) { error = msg; return false; }
                        Log("槽位 " + slot.Definition.SlotNumber + " 警告：" + msg);
                        continue;
                    }
                    SdoWriteResult wr;
                    bool ok;
                    try
                    {
                        ok = slave.CoE.SDOWrite(w.Index, w.SubIndex, w.Data, out wr, false);
                    }
                    catch (Exception ex)
                    {
                        string msg = "SDO 写 " + desc + " 异常：" + ToolChangerConfig.Describe(ex);
                        if (w.Required) { error = msg; return false; }
                        Log("槽位 " + slot.Definition.SlotNumber + " 警告：" + msg);
                        continue;
                    }
                    if (!ok)
                    {
                        string msg = "SDO 写 " + desc + " 失败：" + wr;
                        if (w.Required) { error = msg; return false; }
                        Log("槽位 " + slot.Definition.SlotNumber + " 警告（非必需）：" + msg);
                        continue;
                    }
                    Log("槽位 " + slot.Definition.SlotNumber + " SDO 写成功：" + desc + "，数据=" + ToHex(w.Data));

                    // 读回校验只作证据：对象可能只写 / 不在 OD，读不到不算写失败。
                    try
                    {
                        SdoReadResult rr;
                        byte[] back = slave.CoE.SDORead(w.Index, w.SubIndex, out rr, false);
                        if (rr.Ok && back != null)
                        {
                            bool same = back.Length == w.Data.Length;
                            if (same)
                            {
                                for (int k = 0; k < back.Length; k++)
                                    if (back[k] != w.Data[k]) { same = false; break; }
                            }
                            if (!same)
                                Log("槽位 " + slot.Definition.SlotNumber + " 警告：SDO " + desc
                                    + " 读回不一致（写 " + ToHex(w.Data) + "，读 " + ToHex(back) + "）。");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("槽位 " + slot.Definition.SlotNumber + " 提示：SDO " + desc
                            + " 读回不可用（写已成功）：" + ex.GetType().Name);
                    }
                }

                // 3. 安全输出：新模块先进入 profile 定义的安全态。
                if (profile.Outputs.Count > 0)
                {
                    var patches = new List<PdoOutputPatch>();
                    for (int i = 0; i < profile.Outputs.Count; i++)
                    {
                        PdoOutputField f = profile.Outputs[i];
                        patches.Add(new PdoOutputPatch(f.Offset, f.SafeValue));
                    }
                    bool ok = slave.PDO.TryWriteOutputBatch(patches);
                    if (!ok)
                    {
                        error = "安全输出写入失败（TryWriteOutputBatch=false）。";
                        return false;
                    }
                    Log("槽位 " + slot.Definition.SlotNumber + " 已写入 " + patches.Count + " 个安全输出。");
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "应用模块 profile 异常：" + ToolChangerConfig.Describe(ex);
                return false;
            }
        }

        private void TickWkc(DarraEtherCAT master)
        {
            int actual = SafeActualWkc(master);
            int expected = SafeExpectedWkc(master);
            int previousExpected = _lastExpectedSeen;
            _lastExpectedSeen = expected;

            if (_configuredExpectedWkc > 0 && expected > 0 && expected != previousExpected)
            {
                if (expected < _configuredExpectedWkc)
                {
                    // 这是 HotSwapRebuild 的"显式重定基线"语义，不是本案例下调基线。
                    // 日志只记值变化，让现场能审计。
                    Log("SDK 期望 WKC 由 " + previousExpected + " 变为 " + expected
                        + "（HotSwapRebuild 拓扑重定基线）。本案例的配置基线仍固定为 "
                        + _configuredExpectedWkc + "，不跟随下调。");
                }
                else
                {
                    Log("SDK 期望 WKC 由 " + previousExpected + " 变为 " + expected + "（拓扑/模块恢复）。");
                }
            }

            // actual 是 ushort 真值：0 是合法读数（所有站都不贡献 / 接收路径没上来），
            // 不能因为 ">0" 把最严重的 0 WKC 排除在亏空判据之外。
            if (_configuredExpectedWkc > 0 && actual < _configuredExpectedWkc)
            {
                _wkcDeficitStreak++;
                // 用 >=3 而不是 ==3：操作员确认复位后若根因仍在，下一拍照样重新锁存；
                // 已锁存期间不重复 Latch / 不重复刷日志。
                if (_wkcDeficitStreak >= 3 && !_safety.IsLatched)
                {
                    string detail = string.Format(CultureInfo.InvariantCulture,
                        "聚合 WKC 实测 {0} < 配置基线 {1}（差额 {2}）。按 R1：不下调期望、不停 OP；"
                        + "报警并要求检查掉站/接收路径（0 站可达不等于链路断）。",
                        actual, _configuredExpectedWkc, _configuredExpectedWkc - actual);
                    SafetyFault fault;
                    if (_safety.Latch(SafetyTrigger.WkcDeficit, "WKC_DEFICIT", detail, 0, 0, out fault))
                    {
                        RaiseFaulted(fault);
                        RobotArmController arm = _arm;
                        if (arm != null) arm.HoldPosition(detail);
                    }
                    Log(detail);
                }
            }
            else
            {
                _wkcDeficitStreak = 0;
            }
        }

        private void TickRescanBookkeeping(DarraEtherCAT master)
        {
            int count;
            int result;
            DateTime time;
            try
            {
                count = master.Diagnostics.HotSwapRescanCount;
                result = master.Diagnostics.LastHotSwapRescanResult;
                time = master.Diagnostics.LastHotSwapRescanTime;
                _wkcProbeMode = master.Diagnostics.WkcProbeMode;
            }
            catch (Exception ex)
            {
                _lastError = "读热插拔重扫记账失败：" + ToolChangerConfig.Describe(ex);
                return;
            }

            if (count != _lastRescanCount)
            {
                if (_lastRescanCount >= 0 && count > _lastRescanCount)
                {
                    Log(string.Format(CultureInfo.InvariantCulture,
                        "热插拔重扫完成：轮次 {0} → {1}，结果 {2}（{3}），时刻 {4}。",
                        _lastRescanCount, count, result, DescribeHotSwapResult(result),
                        SnapshotText.UtcToLocal(time)));
                }
                _lastRescanCount = count;
                _lastRescanResult = result;
                _lastRescanTimeUtc = time;
            }
            else if (result != _lastRescanResult)
            {
                _lastRescanResult = result;
                Log("热插拔重扫结果码变化：" + result + "（" + DescribeHotSwapResult(result) + "）。");
            }
        }

        private void DrainArmEvents()
        {
            RobotArmController arm = _arm;
            if (arm == null) return;
            ArmEvent evt;
            while (arm.TryTakeEvent(out evt))
            {
                string detail = "[轴 " + evt.SlaveIndex + "] " + evt.Detail;
                switch (evt.Kind)
                {
                    case ArmEventKind.SlaveLost:
                        LatchArm(SafetyTrigger.ArmLost, "ARM_SLAVE_LOST", detail, evt.SlaveIndex, true);
                        break;
                    case ArmEventKind.DriveFault:
                        LatchArm(SafetyTrigger.ArmDriveFault, "ARM_DRIVE_FAULT", detail, evt.SlaveIndex, true);
                        break;
                    case ArmEventKind.FollowingError:
                        LatchArm(SafetyTrigger.FollowingError, "ARM_FOLLOWING_ERROR", detail, evt.SlaveIndex, false);
                        break;
                    case ArmEventKind.ModeRejected:
                        LatchArm(SafetyTrigger.ArmDriveFault, "ARM_MODE_REJECTED", detail, evt.SlaveIndex, true);
                        break;
                    case ArmEventKind.EnableLost:
                        LatchArm(SafetyTrigger.ArmDriveFault, "ARM_ENABLE_LOST", detail, evt.SlaveIndex, true);
                        break;
                    default:
                        _lastError = detail;
                        Log("机器人控制事件：" + detail);
                        break;
                }
            }
        }

        private void LatchArm(SafetyTrigger trigger, string code, string detail, int slaveIndex, bool hold)
        {
            SafetyFault fault;
            bool newly = _safety.Latch(trigger, code, detail, 0, slaveIndex, out fault);
            Log("机器人安全事件：" + detail);
            if (!newly) return;
            RaiseFaulted(fault);
            RobotArmController arm = _arm;
            if (arm == null) return;
            if (trigger == SafetyTrigger.FollowingError)
                arm.EmergencyStop(detail);   // 跟随误差超限 → 升级急停，不继续追目标
            else if (hold)
                arm.HoldPosition(detail);
        }

        private void DrainSdkEvents()
        {
            ushort offlineSlave;
            while (_offlineEvents.TryDequeue(out offlineSlave))
                Log("SDK 事件：从站 " + offlineSlave + " 离线（槽位监督将按实测证据锁存安全动作）。");

            SlaveIdentityMismatchEventArgs mismatch;
            while (_identityMismatchEvents.TryDequeue(out mismatch))
            {
                string detail = string.Format(CultureInfo.InvariantCulture,
                    "SDK 身份不符事件：从站 {0} 期望 VID=0x{1:X8} PID=0x{2:X8} REV=0x{3:X8}，"
                    + "实测 VID=0x{4:X8} PID=0x{5:X8} REV=0x{6:X8}。",
                    mismatch.SlaveIndex, mismatch.ExpectedVendor, mismatch.ExpectedProduct,
                    mismatch.ExpectedRevision, mismatch.ActualVendor, mismatch.ActualProduct,
                    mismatch.ActualRevision);
                SafetyFault fault;
                if (_safety.Latch(SafetyTrigger.ModuleMismatch, "SDK_IDENTITY_MISMATCH", detail, 0,
                    mismatch.SlaveIndex, out fault))
                {
                    RaiseFaulted(fault);
                    RobotArmController arm = _arm;
                    if (arm != null) arm.HoldPosition(detail);
                }
                Log(detail);
            }

            string wkc;
            while (_wkcShortageEvents.TryDequeue(out wkc))
                Log("SDK 事件：" + wkc);
        }

        private void ComputeSlotsReady(out bool allReady, out string problem)
        {
            problem = null;
            var notReady = new StringBuilder();
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Ready) continue;
                if (notReady.Length > 0) notReady.Append("；");
                notReady.Append("槽位 ").Append(_slots[i].Definition.SlotNumber)
                    .Append("（").Append(SlotSnapshot.Describe(_slots[i].Phase)).Append("）");
            }
            allReady = notReady.Length == 0;
            if (!allReady) problem = notReady.ToString();
        }

        // =====================================================================
        // 身份 / 模块目录
        // =====================================================================

        private ModuleProfile FindProfile(ModuleIdentity identity)
        {
            for (int i = 0; i < _config.Modules.Count; i++)
            {
                if (_config.Modules[i].Matches(identity)) return _config.Modules[i];
            }
            return null;
        }

        private static bool TryReadIdentity(SlaveType slave, out ModuleIdentity identity, out string error)
        {
            identity = new ModuleIdentity();
            error = null;
            try
            {
                identity.VendorId = slave.VendorId;
                identity.ProductId = slave.ProductId;
                identity.Revision = slave.RevId;
                identity.Serial = slave.SerialNumber;
                identity.Alias = slave.AliasAddress;
                return true;
            }
            catch (Exception ex)
            {
                error = ToolChangerConfig.Describe(ex);
                return false;
            }
        }

        /// <summary>
        /// CoE 0x1018 交叉校验（Identity 对象，ETG.1000.6）。能读就读；对象不存在/读取失败
        /// 只记提示，按 SII 身份继续（很多模块不实现完整 0x1018，这不是错误）。
        /// 但一旦读到且与 SII 不符，就是硬冲突：拒绝配置，绝不同时相信两套身份。
        /// </summary>
        private bool CrossCheckIdentity(SlaveType slave, ModuleIdentity native, out string note)
        {
            note = null;
            if (slave.CoE == null)
            {
                note = "从站无 CoE，无法读 0x1018；按 SII 身份继续。";
                return true;
            }
            try
            {
                uint vid, pid, rev, serial;
                bool okV = TryReadSdoU32(slave, 0x1018, 1, out vid);
                bool okP = TryReadSdoU32(slave, 0x1018, 2, out pid);
                bool okR = TryReadSdoU32(slave, 0x1018, 3, out rev);
                bool okS = TryReadSdoU32(slave, 0x1018, 4, out serial);
                if (!okV && !okP && !okR && !okS)
                {
                    note = "0x1018 不可读（对象不存在/邮箱不可用）；按 SII 身份继续。";
                    return true;
                }
                if (okV && vid != native.VendorId)
                {
                    note = "VID SII=0x" + native.VendorId.ToString("X8") + " CoE=0x" + vid.ToString("X8");
                    return false;
                }
                if (okP && pid != native.ProductId)
                {
                    note = "PID SII=0x" + native.ProductId.ToString("X8") + " CoE=0x" + pid.ToString("X8");
                    return false;
                }
                if (okR && rev != native.Revision)
                {
                    note = "REV SII=0x" + native.Revision.ToString("X8") + " CoE=0x" + rev.ToString("X8");
                    return false;
                }
                if (okS && serial != 0u && native.Serial != 0u && serial != native.Serial)
                {
                    note = "SN SII=0x" + native.Serial.ToString("X8") + " CoE=0x" + serial.ToString("X8");
                    return false;
                }
                note = "0x1018 与 SII 身份一致。";
                return true;
            }
            catch (Exception ex)
            {
                note = "0x1018 交叉校验异常（按 SII 继续）：" + ex.GetType().Name + ": " + ex.Message;
                return true;
            }
        }

        private static bool TryReadSdoU32(SlaveType slave, ushort index, byte sub, out uint value)
        {
            value = 0;
            try
            {
                SdoReadResult detail;
                byte[] data = slave.CoE.SDORead(index, sub, out detail, false);
                if (!detail.Ok || data == null || data.Length < 4) return false;
                value = (uint)(data[0] | (data[1] << 8) | (data[2] << 16) | (data[3] << 24));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // =====================================================================
        // 快照
        // =====================================================================

        private void RefreshSnapshot()
        {
            Volatile.Write(ref _snapshot, BuildSnapshot());
        }

        private SessionSnapshot BuildSnapshot()
        {
            var snap = new SessionSnapshot();
            snap.TimestampLocal = DateTime.Now;
            snap.State = State;
            snap.StateText = DescribeEngineState(State);
            snap.SafetyText = _safety.Describe();
            SafetyFault fault = _safety.CurrentFault;
            snap.FaultLatched = fault != null;
            snap.FaultText = fault == null ? "无" : fault.ToText();
            snap.FaultTimeLocal = fault == null ? "—" : SnapshotText.UtcToLocal(fault.TimestampUtc);

            snap.MasterStateText = _masterState.ToString();
            snap.AggregatedStateText = _aggregatedState.ToString();
            snap.IsRealOp = _isRealOp;
            snap.CycleCountText = _cycleCount.ToString(CultureInfo.InvariantCulture);

            DarraEtherCAT master = _master;
            int actual = SafeActualWkc(master);
            int expected = SafeExpectedWkc(master);
            snap.WkcActual = actual;
            snap.WkcExpected = expected;
            snap.WkcBaseline = _configuredExpectedWkc;
            snap.WkcKnown = master != null && expected > 0;
            snap.WkcDeficitVsBaseline = (_configuredExpectedWkc > 0 && actual < _configuredExpectedWkc)
                ? _configuredExpectedWkc - actual : 0;
            snap.WkcText = !snap.WkcKnown
                ? "实测 " + actual + " / 期望 未知"
                : "实测 " + actual + " / 期望 " + expected + "（差额 " + (expected - actual) + "）";
            snap.WkcBaselineText = _configuredExpectedWkc == 0
                ? "配置基线未知（期望 WKC 读数为 0）"
                : string.Format(CultureInfo.InvariantCulture,
                    "配置基线 {0}（永不自动下调）；SDK 当前期望 {1}；相对基线差额 {2}",
                    _configuredExpectedWkc, expected, _configuredExpectedWkc - actual);

            snap.RescanCount = _lastRescanCount < 0 ? 0 : _lastRescanCount;
            snap.LastRescanResult = _lastRescanResult;
            snap.LastRescanResultText = DescribeHotSwapResult(_lastRescanResult);
            snap.LastRescanTimeLocal = SnapshotText.UtcToLocal(_lastRescanTimeUtc);
            snap.AutoRescanEnabled = _autoRescanEnabled;
            snap.AutoRescanIntervalMs = _autoRescanIntervalMs;
            snap.WkcProbeMode = _wkcProbeMode;

            snap.ConfigPath = _config.SourcePath ?? string.Empty;
            snap.DeniPath = _deniPath ?? string.Empty;
            snap.NicName = _resolvedNic ?? string.Empty;
            snap.SlaveCount = master == null ? 0 : SafeSlaveCount(master);
            snap.LoopCycleText = SafeLoopCycleText(master);
            snap.LastError = _lastError ?? string.Empty;

            var slots = new SlotSnapshot[_slots.Length];
            for (int i = 0; i < _slots.Length; i++)
            {
                SlotState s = _slots[i];
                slots[i] = new SlotSnapshot
                {
                    SlotNumber = s.Definition.SlotNumber,
                    SlaveIndex = s.Definition.SlaveIndex,
                    Alias = s.Definition.Alias,
                    RegistrationText = DescribeRegistration(s.Definition.Registration),
                    Kind = s.Kind ?? "未配置",
                    IdentityText = s.InstalledIdentity.IsEmpty ? "身份未读到" : s.InstalledIdentity.ToShortText(),
                    StateText = s.LastStateText,
                    AlStatusText = s.LastAlText,
                    IsLost = s.LastIsLost,
                    WcText = s.LastWcText,
                    ProbeText = DescribeProbe(s.LastProbeActual, s.LastProbeExpected, s.LastProbeAgeMs),
                    IoBytesText = s.LastIoText,
                    InputsText = s.LastInputsText,
                    Phase = s.Phase,
                    Ready = s.Ready,
                    Faulted = s.Faulted,
                    Detail = s.Detail ?? string.Empty,
                    LastChangeLocal = SnapshotText.UtcToLocal(s.LastChangeUtc)
                };
            }
            snap.Slots = slots;

            RobotArmController arm = _arm;
            snap.Axes = arm == null ? new AxisSnapshot[0] : arm.CaptureAxes();
            return snap;
        }

        private static string DecodeInputs(SlotState slot, SlaveType slave)
        {
            if (slot.Profile == null || slot.Profile.Inputs.Count == 0) return "—";
            try
            {
                // 掉线期间输入映像保留的是掉站前最后一帧，不能当当前值显示。
                // SDK 快照入口也会以 Stale 状态拒绝；这里先按 IsLost 明说原因。
                if (slave.IsLost) return "从站离线（输入快照陈旧，不读取）";
                byte[] data = slave.PDO.Inputs;
                var sb = new StringBuilder();
                for (int i = 0; i < slot.Profile.Inputs.Count; i++)
                {
                    if (sb.Length > 0) sb.Append(", ");
                    PdoField f = slot.Profile.Inputs[i];
                    sb.Append(f.Name).Append('=').Append(ToolChangerConfig.DecodeField(data, f));
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "读失败：" + ex.GetType().Name + "：" + ex.Message;
            }
        }

        private static string DescribeWcContribution(WcContribution wc)
        {
            switch (wc)
            {
                case WcContribution.Contributed: return "已贡献";
                case WcContribution.NotContributed: return "未贡献";
                default: return "未知";
            }
        }

        // =====================================================================
        // 连接辅助
        // =====================================================================

        private bool TryAutoResolveNic(out string nicName, out string error)
        {
            nicName = null;
            error = null;
            string deniMac;
            if (!TryReadDeniSourceMac(_deniPath, out deniMac))
            {
                error = "读 DENI 的 Master/Info/Source MAC 失败；请用 --nic 显式指定网卡。";
                return false;
            }

            var candidates = new List<DarraEtherCAT.NetworkAdapterInfo>();
            try
            {
                foreach (DarraEtherCAT.NetworkAdapterInfo nic in DarraEtherCAT.GetNetworkAdapters(false))
                    if (nic != null && nic.EtherCatCapable) candidates.Add(nic);
            }
            catch (Exception ex)
            {
                error = "枚举物理网卡失败：" + ToolChangerConfig.Describe(ex);
                return false;
            }

            string chosen = null;
            int hits = 0;
            var list = new StringBuilder();
            var seenMac = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string normalizedDeni = NormalizeMac(deniMac);
            foreach (DarraEtherCAT.NetworkAdapterInfo nic in candidates)
            {
                string mac = NormalizeMac(nic.Mac);
                if (mac.Length == 12 && !seenMac.Add(mac)) continue;
                if (list.Length > 0) list.Append("；");
                list.Append(string.IsNullOrEmpty(nic.Description) ? nic.Name : nic.Description)
                    .Append("（MAC=").Append(mac.Length == 12 ? FormatMac(mac) : "拿不到")
                    .Append(nic.BoundProtocol ? "，已绑 EtherCAT" : "，未绑 EtherCAT").Append("）");
                if (mac.Length == 12 && string.Equals(mac, normalizedDeni, StringComparison.OrdinalIgnoreCase))
                {
                    hits++;
                    chosen = string.IsNullOrWhiteSpace(nic.Description) ? nic.Name : nic.Description;
                }
            }

            if (normalizedDeni.Length != 12)
            {
                error = "DENI Source MAC 不是 6 字节 MAC；拒绝猜网卡。请用 --nic 显式指定。";
                return false;
            }
            if (hits == 1 && !string.IsNullOrWhiteSpace(chosen))
            {
                nicName = chosen;
                Log("网卡自动匹配：DENI Source " + FormatMac(normalizedDeni) + " → " + chosen);
                return true;
            }
            if (hits == 0)
                error = "DENI Source MAC " + FormatMac(normalizedDeni) + " 在本机无对应物理网卡。本机实况：" + list;
            else
                error = "DENI Source MAC " + FormatMac(normalizedDeni) + " 命中 " + hits
                    + " 张网卡，不唯一；请用 --nic 显式指定。本机实况：" + list;
            return false;
        }

        private static bool TryReadDeniSourceMac(string deniPath, out string mac)
        {
            mac = null;
            try
            {
                string text;
                byte[] raw = File.ReadAllBytes(deniPath);
                if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                    text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
                else if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                    text = Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
                else
                    text = Encoding.UTF8.GetString(raw);

                int idx = text.IndexOf("<Source>", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return false;
                idx += "<Source>".Length;
                int end = text.IndexOf("</Source>", idx, StringComparison.OrdinalIgnoreCase);
                if (end < 0) return false;
                mac = text.Substring(idx, end - idx).Trim();
                return NormalizeMac(mac).Length == 12;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string NormalizeMac(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                    sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static string FormatMac(string mac)
        {
            if (mac == null || mac.Length != 12) return mac ?? string.Empty;
            var sb = new StringBuilder(17);
            for (int i = 0; i < 12; i += 2)
            {
                if (i > 0) sb.Append(':');
                sb.Append(mac, i, 2);
            }
            return sb.ToString();
        }

        private void WaitForOpSettled(DarraEtherCAT master, int timeoutMs)
        {
            int waited = 0;
            while (waited < timeoutMs)
            {
                try
                {
                    if (BaseState(master.State) == EcState.OP && master.Diagnostics.ExpectedWKC > 0) return;
                }
                catch (Exception) { }
                Thread.Sleep(100);
                waited += 100;
            }
        }

        private void SubscribeEvents(DarraEtherCAT master)
        {
            master.Events.SlaveOffline += OnSlaveOffline;
            master.Events.SlaveIdentityMismatch += OnSlaveIdentityMismatch;
            master.Events.WkcShortageOccurred += OnWkcShortage;
        }

        private void UnsubscribeEvents(DarraEtherCAT master)
        {
            try { master.Events.SlaveOffline -= OnSlaveOffline; } catch (Exception) { }
            try { master.Events.SlaveIdentityMismatch -= OnSlaveIdentityMismatch; } catch (Exception) { }
            try { master.Events.WkcShortageOccurred -= OnWkcShortage; } catch (Exception) { }
        }

        private void OnSlaveOffline(ushort slaveIndex)
        {
            _offlineEvents.Enqueue(slaveIndex);
        }

        private void OnSlaveIdentityMismatch(object sender, SlaveIdentityMismatchEventArgs e)
        {
            if (e != null) _identityMismatchEvents.Enqueue(e);
        }

        private void OnWkcShortage(object sender, WkcShortageEventArgs e)
        {
            if (e == null) return;
            _wkcShortageEvents.Enqueue("WKC 短缺：组 " + e.Group + "，实测 " + e.ActualWkc + " < 期望 " + e.ExpectedWkc);
        }

        private void JoinSupervisor()
        {
            Thread t = _supervisor;
            _supervisor = null;
            if (t == null) return;
            try { if (t.IsAlive) t.Join(2000); }
            catch (Exception ex) { Log("等待监督线程退出异常：" + ToolChangerConfig.Describe(ex)); }
        }

        private static void SafeClose(DarraEtherCAT master)
        {
            if (master == null) return;
            try { master.Close(); }
            catch (Exception) { }
            try { if (!master.IsDisposed) master.Dispose(); }
            catch (Exception) { }
        }

        private void SetState(EngineState state)
        {
            int next = (int)state;
            int prev = Interlocked.Exchange(ref _state, next);
            if (prev == next) return;
            EventHandler<EngineState> handler = StateChanged;
            if (handler != null)
            {
                try { handler(this, state); }
                catch (Exception ex) { Log("StateChanged 订阅方异常：" + ToolChangerConfig.Describe(ex)); }
            }
        }

        private void RaiseFaulted(SafetyFault fault)
        {
            EventHandler<SafetyFault> handler = Faulted;
            if (handler == null) return;
            try { handler(this, fault); }
            catch (Exception ex) { Log("Faulted 订阅方异常：" + ToolChangerConfig.Describe(ex)); }
        }

        private void Log(string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + " [" + Thread.CurrentThread.Name + "] " + message;
            try { if (_log != null) _log.Write(line); } catch (Exception) { }
            EventHandler<string> handler = Diagnostic;
            if (handler != null)
            {
                try { handler(this, line); }
                catch (Exception) { }
            }
        }

        // =====================================================================
        // 静态文本/安全读
        // =====================================================================

        private static EcState BaseState(EcState state)
        {
            return (EcState)((byte)state & 0x0F);
        }

        /// <summary>干净 OP = 基础态 OP 且 AL Status 的 Error 位(0x10)未置位。</summary>
        private static bool IsCleanOp(EcState state)
        {
            return BaseState(state) == EcState.OP && ((byte)state & 0x10) == 0;
        }

        private static int SafeSlaveCount(DarraEtherCAT master)
        {
            try { return master.SlaveCount; } catch (Exception) { return 0; }
        }

        private static string SafeLoopCycleText(DarraEtherCAT master)
        {
            try { return master == null ? "—" : (master.LoopCycle + " ns"); }
            catch (Exception) { return "读失败"; }
        }

        private static EcState SafeMasterState(DarraEtherCAT master)
        {
            try { return master.State; } catch (Exception) { return EcState.None; }
        }

        private static EcState SafeAggregatedState(DarraEtherCAT master)
        {
            try { return master.AggregatedState; } catch (Exception) { return EcState.None; }
        }

        private static bool SafeIsRealOp(DarraEtherCAT master)
        {
            try { return master.IsRealOp; } catch (Exception) { return false; }
        }

        private static ulong SafeCycleCount(DarraEtherCAT master)
        {
            try { return master.Diagnostics.CycleCount; } catch (Exception) { return 0; }
        }

        private static int SafeActualWkc(DarraEtherCAT master)
        {
            try { return master == null ? 0 : master.Diagnostics.WKC; } catch (Exception) { return 0; }
        }

        private static int SafeExpectedWkc(DarraEtherCAT master)
        {
            try { return master == null ? 0 : master.Diagnostics.ExpectedWKC; } catch (Exception) { return 0; }
        }

        private static string DescribeEngineState(EngineState state)
        {
            switch (state)
            {
                case EngineState.Disconnected: return "未连接";
                case EngineState.Connecting: return "连接中";
                case EngineState.Connected: return "已连接（等待槽位就绪）";
                case EngineState.Ready: return "就绪";
                case EngineState.Running: return "机器人运行中";
                case EngineState.Faulted: return "安全故障锁存";
                case EngineState.Disconnecting: return "断开中";
                default: return "未知";
            }
        }

        private static string DescribeRegistration(SlotRegistration registration)
        {
            switch (registration)
            {
                case SlotRegistration.HotConnect: return "HotConnect";
                case SlotRegistration.IsOptional: return "IsOptional";
                default: return "无";
            }
        }

        private static string DescribeProbe(int actual, int expected, int ageMs)
        {
            string a = actual == -1 ? "无样本(-1)"
                : (actual == -2 ? "已发无回声(-2)" : actual.ToString(CultureInfo.InvariantCulture));
            string e = expected == 1 ? "1(可探)" : (expected == -1 ? "不可探(-1)" : expected.ToString(CultureInfo.InvariantCulture));
            string age = ageMs < 0 ? "从未采样" : (ageMs + "ms");
            return "WKC " + a + " / 期望 " + e + " / 新鲜度 " + age;
        }

        private static string BuildLossEvidence(SlaveType slave, bool isLost, WcContribution wc,
            EcState state, EcALState al, int probeActual, int probeExpected, int probeAgeMs)
        {
            string wcText;
            switch (wc)
            {
                case WcContribution.Contributed: wcText = "已贡献"; break;
                case WcContribution.NotContributed: wcText = "未贡献"; break;
                default: wcText = "未知"; break;
            }
            return string.Format(CultureInfo.InvariantCulture,
                "IsLost={0}，WcContributed={1}，State={2}，AL={3}，逐站探针={4}（期望 {5}，新鲜度 {6}ms）",
                isLost, wcText, state, al,
                probeActual == -1 ? "无样本" : (probeActual == -2 ? "已发无回声" : probeActual.ToString()),
                probeExpected, probeAgeMs);
        }

        private static string DescribeHotConnectGroups(DarraEtherCAT master)
        {
            try
            {
                var groups = HotConnect.Enumerate(master.MasterNumber);
                if (groups == null || groups.Count == 0) return "无已登记组";
                var sb = new StringBuilder();
                for (int i = 0; i < groups.Count; i++)
                {
                    if (i > 0) sb.Append("；");
                    sb.Append("group=").Append(groups[i].GroupId)
                      .Append(" alias=0x").Append(groups[i].AliasAddress.ToString("X4"))
                      .Append(" status=").Append(groups[i].Status)
                      .Append(" idx=").Append(groups[i].DetectedSlaveIndex);
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                return "读 HotConnect 组失败：" + ex.GetType().Name + ": " + ex.Message;
            }
        }

        internal static string DescribeHotSwapResult(int code)
        {
            switch (code)
            {
                case 0: return "重建完成";
                case -20: return "另一轮重建进行中（BUSY）";
                case -21: return "重扫 0 站可达（R0：不归因链路断，查接收/驱动）";
                case -22: return "重配 SDO 被从站 abort";
                case -23: return "有站在场但未到 OP（看 AL Status Code）";
                case -24: return "状态转换超时";
                case -25: return "资源耗尽（超从站上限/无空闲组/闸门拒绝/缓冲容量）";
                case -26: return "历史屏蔽码（旧版内核）";
                case -1: return "主站索引非法";
                case -6: return "主站未初始化";
                default: return "未知结果码 " + code;
            }
        }

        private static string ToHex(byte[] data)
        {
            if (data == null || data.Length == 0) return "（空）";
            var sb = new StringBuilder(data.Length * 3);
            for (int i = 0; i < data.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private SlotState FindSlot(int slotNumber)
        {
            for (int i = 0; i < _slots.Length; i++)
                if (_slots[i].Definition.SlotNumber == slotNumber) return _slots[i];
            return null;
        }

        public void Dispose()
        {
            try { Disconnect(); }
            catch (Exception) { }
        }
    }
}
