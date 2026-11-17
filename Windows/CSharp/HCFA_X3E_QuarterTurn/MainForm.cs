using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DarraEtherCAT_Master;
using HCFA_X3E_QuarterTurn.Ui;

namespace HCFA_X3E_QuarterTurn
{
    // 主站→驱动 RxPDO。字段顺序必须与 DENI 映射一致，换机型时按实机 ESI 重排，勿臆测。
    // CiA 402：0x6040 按 Shutdown→SwitchOn→EnableOperation 分步写，禁止一次写成 0x0F。
    // 0x607A 目标位置相对 0x6064 实际位置阶跃过大，驱动常报 0x7500。
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct HcfaRxPdo
    {
        public ushort ControlWord;       // 0x6040 控制字
        public sbyte Mode;               // 0x6060 模式（本例 CSP=8）
        public int TargetPosition;       // 0x607A 目标位置
        public ushort TouchProbeFunction;// 0x60B8
    }

    // 驱动→主站 TxPDO。使能看 0x6041，到位看 0x6064 对 0x607A。
    // 急停/STO 走硬接线安全回路，软件写 6040=0 不能替代。
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct HcfaTxPdo
    {
        public ushort ErrorCode;             // 0x603F 错误码（运行中 0x7500 多为目标更新过快）
        public ushort StatusWord;            // 0x6041 状态字
        public int ActualPosition;            // 0x6064 实际位置
        public sbyte ModeDisplay;             // 0x6061
        public ushort TouchProbeStatus;       // 0x60B9
        public int TouchProbePosition1;       // 0x60BA
        public int FollowingError;            // 0x60F4
        public uint DigitalInputs;             // 0x60FD
        public ushort ManufacturerStatus;     // 0x213F
    }

    // 开源伺服启动参考（禾川 X3E 为样例机型）：连接只到 SafeOp，使能才进 OP + CiA 402 分步，开始测试才推 607A。
    // 换机时 DENI / VID / PID / PDO 布局必须与实机一致。
    // 界面布局在 Ui/MainForm.Layout.cs，布局自检在 Ui/MainForm.Audit.cs（本文件只留控制流程）。
    internal sealed partial class MainForm : Form
    {
        private const int SLAVE_INDEX = 0;
        private const uint HCFA_VENDOR_ID = 0x000116C7;
        private const uint HCFA_PRODUCT_ID = 0x003E0402;
        private const uint HCFA_REVISION = 0; /* SII EEPROM 实读 RevId=0; DENI 写 1, SDO 0x1018:3 报 2 — 以 SII 为准 */
        // 本例默认型号。顶栏只写这个，换机时 DENI/VID/PID/PDO 必须一起换。
        private const string DefaultModelName = "禾川 X3E";
        // 默认 2000 Hz = 500 µs。1 ms 上本机型 cyclic WKC 会是 0，进不了 OP。
        private const int DENI_CYCLE_NS = 500000;
        private const int MIN_CYCLE_NS = 125000;
        private const double MANAGED_NOTIFICATION_REFERENCE_US = DENI_CYCLE_NS / 1000.0;
        private const int MOVE_NOTIFICATION_STEPS = 1000;
        private const int SEGMENTS_PER_TURN = 4;
        private const int QUARTER_TURN_POSITION_TOLERANCE_PULSES = 10;
        private const int QUARTER_TURN_MAX_STABLE_DELTA_PULSES = 5;
        private const int QUARTER_TURN_STABLE_GENERATIONS = 100;
        private const int QUARTER_TURN_SETTLE_TIMEOUT_MS = 10000;
        private const int ENABLE_NO_MOTION_GATE_CYCLES = 100;
        private const int ENABLE_CYCLE_MAX_GAP_MS = 100;
        private const int DS402_STAGE_TIMEOUT_MS = 5000;
        private const int START_HEALTHY_NOTIFICATIONS = 40;
        private const int UI_REFRESH_INTERVAL_MS = 1000;
        private const int HEALTH_SAMPLE_MAX_AGE_MS = 2000;
        private const int UI_LOG_QUEUE_LIMIT = 2000;
        private const int UI_LOG_BATCH_LIMIT = 50;
        private const int UI_LOG_VISIBLE_LINE_LIMIT = 2000;
        private const int UI_LOG_LINE_LIMIT = 2048;
        private const int UI_LOG_TEXT_LIMIT = 40000;   // 日志框字符上限；过大则每次裁剪会卡住界面
        private const int UI_LOG_TEXT_TARGET = 20000;
        private const int CALLBACK_DRAIN_TIMEOUT_MS = 5000;
        private const int DS402_TRACE_CAPACITY = 64;
        private const string UI_LOG_TRUNCATION_SUFFIX = "...[UI truncated]";

        private enum ControlPhase
        {
            Disabled,
            Ready,
            StartWarmup,
            StartPrepared,
            Running,
            DisableVoltage
        }

        private enum SafetyReason
        {
            None,
            UserSafeStop,
            PdoFrameLoss,
            SlaveOffline,
            EtherCatState,
            IdentityMismatch,
            DriveFault,
            ModeMismatch,
            CallbackException,
            TimingInvalid,
            WkcInvalid,
            DiagnosticsStale,
            NoMotionViolation,
            PositionClosureFailed,
            StopSequenceTimeout,
            TeardownTimeout
        }

        private enum CompletionReason
        {
            None,
            QuarterTurnCompleted
        }

        private sealed class GuiDiagnosticSnapshot
        {
            public readonly long TimestampTicks;
            public readonly EcState MasterState;
            public readonly EcState SlaveState;
            public readonly string MasterStateText;
            public readonly string SlaveStateText;
            public readonly string LinkText;
            public readonly ushort ActualWkc;
            public readonly ushort ExpectedWkc;
            public readonly bool TransportHealthy;
            public readonly string NativeText;
            public readonly string Error;
            // 下列字段来自总线实时诊断，直接绑指标标签。
            public readonly string SlaveStatusText;   // slave.Status —— 含 Error 位的完整从站态 (与基础 AL 态区分, 掉 OP 时显故障)
            public readonly string AlStatusText;       // slave.AlStatusCode —— 未进 OP / 掉 OP 原因码
            public readonly string IdentityText;       // VID/PID —— 确认禾川 X3E
            public readonly string RevisionText;       // REV + 型号确认
            public readonly bool NativeTimingValid;    // 内核 WDK 抖动/周期数据是否可用 (不可用则显示"不可用"而非 0)
            public readonly uint BusCycleHz;
            public readonly double BusAvgJitterUs;
            public readonly double BusMaxJitterUs;
            public readonly double BusRoundtripUs;
            public readonly double BusLoadPercent;
            public readonly ulong CycleCount;
            public readonly bool NativeWkcValid;       // 驱动原生 WKC 镜像是否可用
            public readonly int WcDeficit;
            public readonly int VendorFault2115;
            public readonly string AggregatedStateText;
            public readonly uint SdkErrorCount;
            public readonly string DiagHint;

            public GuiDiagnosticSnapshot(long timestampTicks, EcState masterState, EcState slaveState,
                string masterStateText, string slaveStateText, string linkText, ushort actualWkc,
                ushort expectedWkc, bool transportHealthy, string nativeText, string error,
                string slaveStatusText, string alStatusText, string identityText,
                string revisionText, bool nativeTimingValid, uint busCycleHz, double busAvgJitterUs,
                double busMaxJitterUs, double busRoundtripUs, double busLoadPercent, ulong cycleCount,
                bool nativeWkcValid, int wcDeficit, int vendorFault2115, string aggregatedStateText,
                uint sdkErrorCount, string diagHint)
            {
                TimestampTicks = timestampTicks;
                MasterState = masterState;
                SlaveState = slaveState;
                MasterStateText = masterStateText;
                SlaveStateText = slaveStateText;
                LinkText = linkText;
                ActualWkc = actualWkc;
                ExpectedWkc = expectedWkc;
                TransportHealthy = transportHealthy;
                NativeText = nativeText;
                Error = error;
                SlaveStatusText = slaveStatusText;
                AlStatusText = alStatusText;
                IdentityText = identityText;
                RevisionText = revisionText;
                NativeTimingValid = nativeTimingValid;
                BusCycleHz = busCycleHz;
                BusAvgJitterUs = busAvgJitterUs;
                BusMaxJitterUs = busMaxJitterUs;
                BusRoundtripUs = busRoundtripUs;
                BusLoadPercent = busLoadPercent;
                CycleCount = cycleCount;
                NativeWkcValid = nativeWkcValid;
                WcDeficit = wcDeficit;
                VendorFault2115 = vendorFault2115;
                AggregatedStateText = aggregatedStateText ?? "—";
                SdkErrorCount = sdkErrorCount;
                DiagHint = diagHint ?? "—";
            }
        }

        // 左侧绑定 SDK 诊断 + CiA402 / 厂商故障，1 秒刷新。
        private const int ETH_METRIC_COUNT = 14;
        private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private readonly Label[] _valueLabels = new Label[ETH_METRIC_COUNT];
        private readonly TimingDiagnostics _jitterWindow = new TimingDiagnostics(32768, 3.0);
        private readonly TimingDiagnostics _holdWindow = new TimingDiagnostics(32768, 3.0);
        private readonly SpscCompletionQueue _completionQueue = new SpscCompletionQueue(256);
        private readonly DiagnosticLogWriter _fileLog = new DiagnosticLogWriter();
        private readonly WindowsDpcSampler _windowsDpc = new WindowsDpcSampler();
        private readonly byte[] _cycleInputPdoBuffer = new byte[25];
        private readonly byte[] _cycleOutputPdoBuffer = new byte[9];
        private readonly EtherCatTeardownOwner<DarraEtherCAT>
            _teardownOwner =
                new EtherCatTeardownOwner<DarraEtherCAT>();
        private readonly ushort[] _ds402TraceControlWords = new ushort[DS402_TRACE_CAPACITY];
        private readonly ushort[] _ds402TraceStatusWords = new ushort[DS402_TRACE_CAPACITY];
        private readonly ushort[] _ds402TraceErrorCodes = new ushort[DS402_TRACE_CAPACITY];
        private readonly sbyte[] _ds402TraceModes = new sbyte[DS402_TRACE_CAPACITY];
        private readonly long[] _ds402TraceTimestamps = new long[DS402_TRACE_CAPACITY];
        private readonly System.Windows.Forms.Timer _uiTimer;
        private TextBox _logBox;
        private readonly Label _statusLabel;
        private readonly HilRunOptions _startupOptions;
        private string _lastStatusText;
        private int _connectBusy;
        private int _enableBusy;
        private int _requireOperational;
        private int _autoConnectStarted;
        private int _autoExitArmed;
        private int _vendorFault2115;
        private int _vendorFaultReadLogged;
        private int _diag10F3Logged;
        private NumericUpDown _pprBox;
        private NumericUpDown _errorThresholdBox;
        private NumericUpDown _maxDriftBox;
        private Button _connectButton;
        private Button _enableButton;
        private Button _startButton;
        private Button _resetButton;
        private Label _connectProgress;
        private Label _resetProgress;
        private Label _enableProgress;
        private Label _runProgress;
        private GuiRemoteHost _remoteHost;
        private bool _cpuIsolationOk;
        private volatile uint _liveCycleHz;
        private volatile int _liveJitterUs;
        private uint _configuredCycleNs = DENI_CYCLE_NS;
        private int _cycleAlarmStreak;
        private int _cycleOkStreak;
        private int _cycleAlarmLatched;

        private DarraEtherCAT _master;
        private PdoConsistentReader _pdoCycleReader;
        private readonly object _pdoWorkerGate =
            new object();
        private CyclePdoWorker _pdoCycleWorker;
        private CancellationTokenSource _connectCts;
        private volatile bool _callbackActive;
        private volatile bool _enableRequested;
        private volatile bool _motionRequested;
        private volatile bool _faultResetRequested;
        private volatile bool _sessionActive;
        private volatile int _ppr = 131072;
        private volatile int _errorThreshold = 20;
        private volatile int _maxDriftTurns = 10;

        private long _managedNotificationCount;
        private long _connectTimestamp; // 连接成功时刻，供界面显示连接时长（未运动也计时）
        private long _lastCycleTimestamp;
        private double _holdCurrentError;
        private long _sessionStartTimestamp;
        private long _sessionEndTimestamp;
        private int _controlPhase;
        private int _safetyLatch;
        private int _safetyReason;
        private int _pendingEventReason;
        private int _startRequestToken;
        private int _startTokenSeed;
        private int _startPreparedToken;
        private int _startCommitToken;
        private int _startRunningToken;
        private int _startHealthyCycles;
        private int _faultGeneration;
        private int _faultResetResult;
        // 故障复位 6040=0x80 上升沿重触发计数器（PDO 周期计数，见 OnPdo 复位块）
        private int _faultResetEdgeCounter;
        // 软件解锁：PDO 模式覆盖（0=不覆盖走 CSP 8；切模式试验时临时写 1/PP）。
        private int _pdoModeOverride;
        private int _autoConnectAttempt;
        private string _lastDs402Fail;
        private int _driveFaultDiagnosticQueued;
        private int _ds402TraceWriteSequence;
        private int _ds402TracePublishedSequence;
        private int _ds402TraceReadSequence;
        private int _ds402LastControlWord = -1;
        private int _ds402LastStatusWord = -1;
        private int _failSafeWriteFailed;
        private int _failSafeAbortStarted;
        private int _identityGateLocked;
        private int _teardownBlocked;
        private int _normalStopRequested;
        private int _normalStopAcknowledged;
        private int _completionReason;
        private int _completionReported;
        private int _callbackInFlight;
        private int _pdoCallbackGate;
        private int _pdoCallbackActive;
        private int _pdoWorkerStarted;
        private EventHandler<StateChangedEventArgs>
            _masterStateChangedHandler;
        private SlaveStateChangeEventHandler
            _slaveStateChangedHandler;
        private EventHandler<EmergencyEventDetailedEventArgs>
            _emergencyHandler;
        private SlaveOfflineEventHandler
            _slaveOfflineHandler;
        private SlaveOnlineEventHandler
            _slaveOnlineHandler;
        private EventHandler<SlaveIdentityMismatchEventArgs>
            _identityMismatchHandler;
        private PDOFrameLossEventHandler
            _pdoFrameLossHandler;
        private int _safetyEventsRegistered;
        private int _eventCallbacksEnabled;
        private int _eventCallbacksInFlight;
        private int _pdoIoReady;
        private long _quarterTurnTargetWriteGeneration;
        private long _quarterTurnPreviousSampleGeneration;
        private int _quarterTurnPreviousActualPosition;
        private int _quarterTurnStableGenerationCount;
        private long _quarterTurnSettleDeadline;
        private long _quarterTurnClosurePdoGeneration;
        private int _quarterTurnClosureActualPosition;
        private int _quarterTurnClosureTargetPosition;
        private long _enableLastCycleTimestamp;
        private int _enableHealthyCycles;
        private int _enableGateOrigin;
        private int _enableGateOriginSet;
        private int _requestedControlCommand;
        private HcfaRxPdo _lastPublishedRx;
        private int _lastPublishedRxValid;
        private int _opHandoffQuiet;
        private int _enableCommandGenerationSeed;
        private int _enableCommandGeneration;
        private int _enableCommandAcknowledgedGeneration;
        private long _enableCommandAcknowledgedPdoGeneration;
        private long _lastConsumedPdoGeneration;
        private long _livePdoGeneration;
        private long _emergencyEventCount;
        private int _lastEmergencyCode;
        private int _lastEmergencyRegister;
        private long _healthTimestamp;
        private int _healthGate;
        private int _transportHealthGate;
        private ushort _healthWkcActual;
        private ushort _healthWkcExpected;
        private int _healthDcDifferenceNs;
        private long _managedMergeEstimate;
        private long _managedLateNotifications;
        private int _consecutiveManagedLate;
        private int _maxConsecutiveManagedLate;
        private long _segmentStartTimestamp;
        private long _circleStartTimestamp;
        private int _turnStart;
        private long _lastCheckpointTimestamp;
        private TimingSnapshot _lastGoodJitter;
        private TimingSnapshot _lastGoodHold;
        private double _loggedJitterPeak;
        private double _loggedHoldPeak;
        private bool _fileLogErrorReported;
        private int _queuedUiLogLines;
        private long _droppedUiLogLines;
        private readonly SemaphoreSlim _disconnectGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _resetGate = new SemaphoreSlim(1, 1);
        private bool _closeApproved;
        private CancellationTokenSource _diagnosticSamplerCancellation;
        private Thread _diagnosticSamplerThread;
        private GuiDiagnosticSnapshot _diagnosticSnapshot;

        private int _origin;
        private int _guiMotionLastActual;
        private long _guiMotionLastMoveTicks;
        private PdoQuarterStep.Stepper _guiMotionStepper;
        private int _segmentStart;
        private int _segmentTarget;
        private int _segmentNotificationStep;
        private int _segmentNumber;
        private int _turnNumber;
        private int _direction = 1;
        private int _target;
        private int _holdMin;
        private int _holdMax;
        private long _holdStartTimestamp;
        private long _arrivalTimestamp;
        private long _frameLossTotal;
        private int _frameLossConsecutive;
        private Exception _callbackException;
        private Exception _callbackFailSafeException;
        private int _callbackExceptionMasterIndex;

        private volatile ushort _statusWord;
        private volatile ushort _errorCode;
        private volatile int _actualPosition;
        private volatile int _followingError;
        private volatile int _modeDisplay;
        private volatile int _lastTarget;
        private volatile int _holdPeakToPeak;
        private volatile int _arrivalUs;
        private volatile int _completedSegment;
        private volatile int _completedTurn;
        private volatile int _standardPhaseError;
        private volatile int _segmentDirection;
        private volatile bool _dcInSync;
        private DateTime _runStartedAt;

        public MainForm()
            : this(null)
        {
        }

        public MainForm(HilRunOptions startupOptions)
        {
            _startupOptions = startupOptions;
            _masterStateChangedHandler =
                OnGuiMasterStateChanged;
            _slaveStateChangedHandler =
                OnGuiSlaveStateChanged;
            _emergencyHandler = OnGuiEmergency;
            _slaveOfflineHandler = OnGuiSlaveOffline;
            _slaveOnlineHandler = OnGuiSlaveOnline;
            _identityMismatchHandler =
                OnGuiIdentityMismatch;
            _pdoFrameLossHandler =
                OnGuiPdoFrameLoss;
            bool sampleGui = startupOptions != null && startupOptions.SampleGui;
            bool startupIdentityVerified = sampleGui ||
                (startupOptions != null &&
                startupOptions.VerifiedBinaryIdentity != null &&
                startupOptions.VerifiedMachineIdentity != null);
            if (!sampleGui && startupIdentityVerified)
                _windowsDpc.Configure(startupOptions.VerifiedMachineIdentity);
            Volatile.Write(ref _identityGateLocked, startupIdentityVerified ? 0 : 1);
            EnsureDesktopFriendlyPriority();
            Text = DefaultModelTitle();
            Font = new Font("Segoe UI", 9f);
            BackColor = UiStyles.FormBack;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ShowIcon = false;
            Width = 1280;
            Height = 840;
            MinimumSize = new Size(1180, 760);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;

            BuildRootGrid(out _statusLabel);
            DpiLock.ApplyDesignSize(this);

            _uiTimer = new System.Windows.Forms.Timer { Interval = UI_REFRESH_INTERVAL_MS };
            _uiTimer.Tick += UiTimerTick;
            _uiTimer.Start();
            SetUiConnected(false);
            if (!startupIdentityVerified)
            {
                SetStatus("未找到启动配置。把现场 .deni 放到 EtherCATRestore 后重新打开。", Color.Firebrick);
                Log("未找到 DENI。连接 / 使能 / 开始 都不会猜网卡。");
            }
            else
            {
                SetStatus("① 连接（SafeOp）→ ② 使能（06→07→0F 进 OP）→ ③ 开始（250ms 1/4 圈，停 100ms）。");
                Log("默认型号 " + DefaultModelName + "，周期 " + FormatDefaultCycle() +
                    "。连接只到 SafeOp；点使能才进 OP；点开始才写 607A。");
            }
            Log("日志目录：" + _fileLog.DirectoryPath);
            if (startupIdentityVerified && !sampleGui)
            {
                Log("启动身份：" + FormatIdentitySummary(
                    startupOptions.VerifiedBinaryIdentity,
                    startupOptions.VerifiedMachineIdentity));
                string affinityEvidence;
                if (CpuIsolationBinding.TryApplyToCurrentProcess(out affinityEvidence))
                {
                    _cpuIsolationOk = true;
                    Log("CPU 亲和：" + affinityEvidence);
                }
                else
                {
                    _cpuIsolationOk = false;
                    Log("CPU 隔离未生效，仍允许运行。抖动会变大。" + affinityEvidence);
                }
                EnsureDesktopFriendlyPriority();
            }
            if (startupOptions != null && startupOptions.AutoConnect)
            {
                Shown += (s, ev) => BeginInvoke(new Action(RunAutoConnectOnce));
                Log("自动连接已启用：窗口显示后自己点「连接」，不弹 MessageBox。");
            }
            Shown += (s, ev) => StartGuiRemoteHost();
            FormClosed += (s, ev) =>
            {
                GuiRemoteHost host = _remoteHost;
                _remoteHost = null;
                try { host?.Dispose(); }
                catch (Exception ex) { Log("遥控口关闭：" + ex.GetType().Name + " " + ex.Message); }
            };
        }

        private void EnsureDesktopFriendlyPriority()
        {
            try
            {
                using (Process currentProcess = Process.GetCurrentProcess())
                {
                    ProcessPriorityClass requested = currentProcess.SessionId != 0
                        ? ProcessPriorityClass.BelowNormal
                        : ProcessPriorityClass.Normal;
                    currentProcess.PriorityClass = requested;
                    ProcessPriorityClass actual = currentProcess.PriorityClass;
                    Log("GUI 进程优先级：requested=" + requested + " actual=" + actual +
                        " session=" + currentProcess.SessionId);
                }
            }
            catch (Exception ex)
            {
                string failure = FormatException("EnsureNormalProcessPriority", "requested=Normal", ex);
                try { Log(failure); }
                catch (Exception logEx)
                {
                    Trace.WriteLine(failure + " | " + FormatException("EnsureNormalProcessPriority.Log", "fallback=Trace", logEx));
                }
            }
        }

        private void StartGuiRemoteHost()
        {
            if (_remoteHost != null)
                return;
            try
            {
                _remoteHost = new GuiRemoteHost(ExecuteRemoteCommand);
                Log("遥控口 127.0.0.1:" + GuiRemoteHost.Port +
                    " 命令=PING/STATUS/CONNECT/DISCONNECT/RESET/ENABLE/DISABLE/START/STOP");
            }
            catch (Exception ex)
            {
                Log("遥控口启动失败：" + ex.GetType().Name + " " + ex.Message);
            }
        }

        private string ExecuteRemoteCommand(string raw)
        {
            string cmd = (raw ?? string.Empty).Trim().ToUpperInvariant();
            if (cmd == "PING" || cmd == "STATUS")
                return BuildRemoteStatus(cmd);
            if (IsDisposed || !IsHandleCreated)
                return "FAIL no-ui";
            string result = null;
            Exception error = null;
            using (var done = new ManualResetEventSlim(false))
            {
                BeginInvoke(new Action(() =>
                {
                    try { result = ExecuteRemoteCommandOnUi(cmd); }
                    catch (Exception ex) { error = ex; }
                    finally { done.Set(); }
                }));
                if (!done.Wait(30000))
                    return "FAIL ui-timeout";
            }
            if (error != null)
                return "FAIL " + error.GetType().Name + " " +
                    (error.Message ?? "").Replace('\r', ' ').Replace('\n', ' ');
            return result ?? "FAIL no-result";
        }

        private string ExecuteRemoteCommandOnUi(string cmd)
        {
            switch (cmd)
            {
                case "CONNECT":
                    if (_master != null)
                        return BuildRemoteStatus("OK already-connected");
                    ConnectClicked(_connectButton, EventArgs.Empty);
                    return BuildRemoteStatus("OK connect-issued");
                case "DISCONNECT":
                    if (_master == null)
                        return BuildRemoteStatus("OK already-disconnected");
                    _ = DisconnectAsync(false);
                    return BuildRemoteStatus("OK disconnect-issued");
                case "RESET":
                    ResetClicked(_resetButton, EventArgs.Empty);
                    return BuildRemoteStatus("OK reset-issued");
                case "ENABLE":
                    if (_master == null)
                        return "FAIL not-connected";
                    if (IsOperationEnabled(_statusWord))
                        return BuildRemoteStatus("OK already-enabled");
                    _ = EnableNoMotionAsync();
                    return BuildRemoteStatus("OK enable-issued");
                case "DISABLE":
                    BeginSafeStop("远程去使能");
                    return BuildRemoteStatus("OK disable-issued");
                case "START":
                    if (_master == null)
                        return "FAIL not-connected";
                    if (!IsOperationEnabled(_statusWord) || !_enableRequested)
                        return "FAIL not-enabled";
                    if (_sessionActive)
                        return BuildRemoteStatus("OK already-running");
                    StartMotionKeepEnable();
                    return BuildRemoteStatus("OK start-issued " + PdoQuarterStep.Stamp);
                case "STOP":
                    BeginSafeStop("远程停止");
                    return BuildRemoteStatus("OK stop-issued");
                default:
                    return "FAIL unknown " + cmd;
            }
        }

        private string BuildRemoteStatus(string prefix)
        {
            return string.Format(
                "{0} connected={1} enabled={2} running={3} sw=0x{4:X4} err=0x{5:X4} pos={6} target={7} mode={8} qtr={9} moveMs={10} dwellMs={11} cycleHz={12} jitterUs={13} iso={14}",
                prefix,
                _master != null ? 1 : 0,
                IsOperationEnabled(_statusWord) ? 1 : 0,
                _sessionActive ? 1 : 0,
                _statusWord,
                _errorCode,
                _actualPosition,
                _target,
                _modeDisplay,
                PdoQuarterStep.Stamp,
                PdoQuarterStep.MoveMs,
                PdoQuarterStep.DwellMs,
                Volatile.Read(ref _liveCycleHz),
                Volatile.Read(ref _liveJitterUs),
                _cpuIsolationOk ? 1 : 0);
        }

        private bool IsAutoConnectMode
        {
            get { return _startupOptions != null && _startupOptions.AutoConnect; }
        }

        private bool IsAutoTestMode
        {
            get { return _startupOptions != null && _startupOptions.AutoTest; }
        }

        private void RunAutoConnectOnce()
        {
            if (Interlocked.CompareExchange(ref _autoConnectStarted, 1, 0) != 0)
                return;
            Log(IsAutoTestMode
                ? "自动测试：先点「连接」（只到 SafeOp），再点「使能」，再点「开始测试」。"
                : "自动连接：无人值守调用「连接」。");
            ConnectClicked(_connectButton, EventArgs.Empty);
        }

        private async Task RunAutoTestAfterConnect()
        {
            try
            {
                long pdoDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 8;
                long gen0 = Volatile.Read(ref _livePdoGeneration);
                while (Stopwatch.GetTimestamp() < pdoDeadline)
                {
                    long gen = Volatile.Read(ref _livePdoGeneration);
                    if (Volatile.Read(ref _pdoIoReady) != 0 && gen > gen0 && gen > 0)
                        break;
                    await Task.Delay(50).ConfigureAwait(true);
                }
                Log(string.Format(
                    "自动测试：PDO 已转 generation={0} 6041=0x{1:X4} {2} 603F=0x{3:X4}，按按钮顺序复位。",
                    Volatile.Read(ref _livePdoGeneration), _statusWord,
                    ParseDriveState(_statusWord), _errorCode));
                await Task.Delay(800).ConfigureAwait(true);
                string block = DescribeEnableBlock();
                if (block != null && IsFaultOrFaultReaction(_statusWord))
                {
                    Log("自动测试：点一次「故障复位」。 " + block);
                    await ResetSafetyAsync().ConfigureAwait(true);
                    await Task.Delay(200).ConfigureAwait(true);
                    block = DescribeEnableBlock();
                }
                else if (block != null)
                {
                    Log("自动测试：不是 CiA402 Fault，跳过反复复位。 " + block);
                    block = null;
                }
                if (block != null)
                {
                    FinishAutoConnect("FAIL", "使能前仍被拦：" + block);
                    return;
                }
                await Task.Delay(3000).ConfigureAwait(true);
                Log(string.Format(
                    "自动测试：点「使能」（这时才进 OP）。6041=0x{0:X4} {1} 603F=0x{2:X4}",
                    _statusWord, ParseDriveState(_statusWord), _errorCode));
                Task enableTask = EnableNoMotionAsync();
                Task enableTimeout = Task.Delay(25000);
                if (await Task.WhenAny(enableTask, enableTimeout).ConfigureAwait(true) != enableTask)
                {
                    FinishAutoConnect("FAIL",
                        "使能超时 25s 6041=0x" + _statusWord.ToString("X4") +
                        " 错误=0x" + _errorCode.ToString("X4") +
                        " 模式=" + _modeDisplay);
                    return;
                }
                await enableTask.ConfigureAwait(true);
                if (_master == null)
                {
                    FinishAutoConnect("FAIL", "使能后主站已拆。6041=0x" + _statusWord.ToString("X4"));
                    return;
                }
                {
                    byte al = (byte)((byte)_master.Slaves[SLAVE_INDEX].State & 0x0F);
                    if (al != (byte)EcState.OP || !IsOperationEnabled(_statusWord))
                    {
                        FinishAutoConnect("FAIL",
                            "使能后未到 OP+OperationEnabled AL=0x" + al.ToString("X2") +
                            " 6041=0x" + _statusWord.ToString("X4") +
                            " 错误=0x" + _errorCode.ToString("X4") +
                            " 模式=" + _modeDisplay +
                            (_lastDs402Fail != null ? " " + _lastDs402Fail : ""));
                        return;
                    }
                }
                {
                    int opStreak = 0;
                    long opWait = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                    while (Stopwatch.GetTimestamp() < opWait)
                    {
                        byte al = (_master != null && _master.SlaveCount > SLAVE_INDEX)
                            ? (byte)((byte)_master.Slaves[SLAVE_INDEX].State & 0x0F) : (byte)0;
                        if (al == (byte)EcState.OP && IsOperationEnabled(_statusWord))
                            opStreak++;
                        else
                            opStreak = 0;
                        if (opStreak >= 10)
                            break;
                        await Task.Delay(20).ConfigureAwait(true);
                    }
                    if (opStreak < 10)
                    {
                        FinishAutoConnect("FAIL",
                            "使能未稳住 6041=0x" + _statusWord.ToString("X4") +
                            " 错误=0x" + _errorCode.ToString("X4"));
                        return;
                    }
                }
                long healthDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                while (Volatile.Read(ref _healthGate) == 0 && Stopwatch.GetTimestamp() < healthDeadline)
                    await Task.Delay(50).ConfigureAwait(true);
                Log(string.Format(
                    "自动测试：开始 QTR（保持 6040=0x0F，不走 40 拍握手）。6041=0x{0:X4} 6061={1} healthGate={2}",
                    _statusWord, _modeDisplay, Volatile.Read(ref _healthGate)));
                StartMotionKeepEnable();
                int seconds = (_startupOptions != null && _startupOptions.MotionSoakSeconds > 0)
                    ? _startupOptions.MotionSoakSeconds : 20;
                int posBefore = _actualPosition;
                await Task.Delay(seconds * 1000).ConfigureAwait(true);
                int posAfter = _actualPosition;
                int moved = posAfter - posBefore;
                if (moved < 0) moved = -moved;
                if (_master == null || !IsOperationEnabled(_statusWord))
                {
                    FinishAutoConnect("FAIL",
                        "运动中主站丢失或掉使能 6041=0x" + _statusWord.ToString("X4") +
                        " 位置=" + posAfter + " 开始位置=" + posBefore);
                    return;
                }
                if (moved < 256)
                {
                    FinishAutoConnect("FAIL",
                        "使能保持但电机未动 6041=0x" + _statusWord.ToString("X4") +
                        " 位置=" + posAfter + " 开始位置=" + posBefore +
                        " origin=" + _origin + " target=" + _target +
                        " motion=" + _motionRequested + " 6040=0x" +
                        Volatile.Read(ref _requestedControlCommand).ToString("X4"));
                    return;
                }
                FinishAutoConnect("OK",
                    PdoQuarterStep.Stamp + " " + seconds + "s 6041=0x" + _statusWord.ToString("X4") +
                    " 错误=0x" + _errorCode.ToString("X4") + " 位置=" + posAfter +
                    " 开始位置=" + posBefore + " 位移=" + moved);
                BeginSafeStop("自动测试 " + seconds + "s 到时");
            }
            catch (Exception ex)
            {
                Log(FormatException("RunAutoTestAfterConnect", "auto-test", ex));
                FinishAutoConnect("FAIL", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void ShowUiError(string text, string caption)
        {
            Log((caption ?? "错误") + ": " + text);
            SetStatus((caption ?? "错误") + ": " + text, Color.Firebrick);
            if (IsAutoConnectMode)
            {
                FinishAutoConnect("FAIL", (caption ?? "") + ": " + text);
                return;
            }
            MessageBox.Show(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void FinishAutoConnect(string status, string detail)
        {
            if (!IsAutoConnectMode)
                return;
            string body = DateTime.Now.ToString("s") + " " + (status ?? "") + "\r\n" + (detail ?? "") + "\r\n";
            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "auto_connect_result.txt"), body);
            }
            catch (Exception ex)
            {
                Log("FinishAutoConnect exe 目录落盘失败: " + ex.GetType().Name + " " + ex.Message);
            }
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "hcfa_auto_connect_result.txt"), body);
            }
            catch (Exception ex)
            {
                Log("FinishAutoConnect temp 落盘失败: " + ex.GetType().Name + " " + ex.Message);
            }
            try
            {
                if (_fileLog != null && !string.IsNullOrEmpty(_fileLog.DirectoryPath))
                    File.WriteAllText(Path.Combine(_fileLog.DirectoryPath, "auto_connect_result.txt"), body);
            }
            catch (Exception ex)
            {
                Log("FinishAutoConnect 日志目录落盘失败: " + ex.GetType().Name + " " + ex.Message);
            }
            Program.WriteAutoConnectResultFile(status, detail);
            if (IsAutoTestMode && Process.GetCurrentProcess().SessionId != 0)
            {
                Log("自动测试结束，GUI 保持打开，请手动确认使能/运行。");
                return;
            }
            if (Interlocked.CompareExchange(ref _autoExitArmed, 1, 0) != 0)
                return;
            // 仅 --auto-connect（无 auto-test）：session 0 无消息泵，Timer 不 Tick，必须 Exit 释放驱动。
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Thread.Sleep(1500); }
                catch (Exception ex) { Log("FinishAutoConnect 退出等待: " + ex.GetType().Name + " " + ex.Message); }
                Environment.Exit(0);
            });
        }

        private async void EnableClicked(object sender, EventArgs e)
        {
            if (_master != null && IsOperationEnabled(_statusWord))
            {
                BeginSafeStop("用户去使能");
                return;
            }
            string block = DescribeEnableBlock();
            if (block != null)
            {
                SetStatus("使能被拒：" + block, Color.Firebrick);
                Log("使能被拒：" + block);
                RefreshStepProgress();
                return;
            }
            Log(string.Format("使能请求：6041=0x{0:X4} {1} 错误=0x{2:X4} 模式={3} 位置={4}",
                _statusWord, ParseDriveState(_statusWord), _errorCode, _modeDisplay, _actualPosition));
            await EnableNoMotionAsync();
        }

        private async void ConnectClicked(object sender, EventArgs e)
        {
            if (_master != null)
            {
                await DisconnectAsync(false);
                return;
            }
            if (_startupOptions == null || !IsIdentityGateReady())
            {
                ShowUiError(
                    _startupOptions != null && _startupOptions.SampleGui
                        ? "启动配置丢失，请关掉窗口重新打开。"
                        : "请把现场导出的 .deni 放到 EtherCATRestore 后再点连接。不要手改 DENI，也不要用 ESI 冒充。",
                    "无法连接");
                return;
            }
            bool sampleHasDeni = _startupOptions.SampleGui &&
                !string.IsNullOrWhiteSpace(_startupOptions.ConfigPath) &&
                File.Exists(_startupOptions.ConfigPath);
            if (!_startupOptions.SampleGui &&
                (string.IsNullOrWhiteSpace(_startupOptions.ConfigPath) ||
                 !File.Exists(_startupOptions.ConfigPath)))
            {
                ShowUiError(
                    "还没有 DENI。用主站 GUI 扫描实机后导出 .deni，放到本程序 EtherCATRestore 目录。",
                    "无法连接");
                return;
            }
            if (Marshal.SizeOf(typeof(HcfaRxPdo)) != 9 || Marshal.SizeOf(typeof(HcfaTxPdo)) != 25)
            {
                ShowUiError("PDO 结构体尺寸自检失败，拒绝连接。", "安全检查");
                return;
            }

            _connectButton.Enabled = false;
            Volatile.Write(ref _connectBusy, 1);
            _connectCts = new CancellationTokenSource();
            CancellationToken token = _connectCts.Token;
            DarraEtherCAT candidate = null;
            string failure = null;
            string identityLockReason = null;
            SetStatus(_startupOptions.SampleGui
                ? (sampleHasDeni
                    ? "正在连接：选网卡 → SetENI+SetNetwork → Build → SafeOp…"
                    : "正在连接：选网卡 → SetNetwork 扫描 → Build → SafeOp…")
                : "正在连接：校验身份与 DENI…");

            bool ok = await Task.Run(() =>
            {
                string guiDeniPath = null;
                var total = Stopwatch.StartNew();
                try
                {
                    HilMachineIdentityEvidence currentIdentity;
                    string identityCode;
                    string identityStage;
                    string identityError;
                    if (!_startupOptions.SampleGui)
                    {
                        if (!HilRunner.TryReverifyMachineIdentityPreflight(
                            _startupOptions,
                            out currentIdentity,
                            out identityCode,
                            out identityStage,
                            out identityError))
                        {
                            identityLockReason = "连接前身份复验失败 code=" + identityCode +
                                " stage=" + identityStage + " error=" + identityError;
                            failure = identityLockReason;
                            return false;
                        }
                        Log("连接前身份复验通过：" + FormatIdentitySummary(
                            _startupOptions.VerifiedBinaryIdentity, currentIdentity) +
                            " 耗时=" + total.ElapsedMilliseconds + "ms");
                    }
                    SetStatus("正在连接：选择网卡…");
                    string deniNicName;
                    string deniError;
                    // 快扫行的 BoundProtocol = 已绑定 DarraRT_Eth 协议（只读，等价于原快速绑定查询）。
                    bool sampleBound = false;
                    if (_startupOptions.SampleGui)
                    {
                        if (sampleHasDeni)
                            guiDeniPath = Path.GetFullPath(_startupOptions.ConfigPath);
                        SetStatus("正在连接：快速扫描全部物理口…");
                        System.Collections.Generic.List<DarraEtherCAT.NetworkAdapterInfo> nets;
                        try
                        {
                            // 选卡清单一次给全（含物理判据 EtherCatCapable）：按 EtherCatCapable 过滤，
                            // 与旧的两步枚举 + 物理过滤同一判据、行为等价。
                            // includeSlaveCount:true = 顺带活扫每口从站数（原 GetNetworkInfo(true,true) 语义）。
                            nets = new System.Collections.Generic.List<DarraEtherCAT.NetworkAdapterInfo>(
                                DarraEtherCAT.GetNetworkAdapters(includeSlaveCount: true));
                            nets.RemoveAll(n => n == null || !n.EtherCatCapable);
                        }
                        catch (Exception ex)
                        {
                            failure = "快速扫描失败: " + ex.GetType().Name + " " + ex.Message;
                            return false;
                        }
                        DarraEtherCAT.NetworkAdapterInfo hit = null;
                        DarraEtherCAT.NetworkAdapterInfo usbOther = null;
                        for (int ni = 0; ni < nets.Count; ni++)
                        {
                            string blob = ((nets[ni].Name ?? "") + " " + (nets[ni].Description ?? "")).ToLowerInvariant();
                            bool usb = blob.IndexOf("usb") >= 0;
                            bool asix = blob.IndexOf("asix") >= 0;
                            Log("快扫 " + nets[ni].Name + " slaves=" + nets[ni].SlaveCount +
                                " " + nets[ni].LinkStatus + " " + nets[ni].Mac + " " + nets[ni].Description);
                            if (usb && !asix && usbOther == null)
                                usbOther = nets[ni];
                            if (hit == null && nets[ni].SlaveCount == 1)
                                hit = nets[ni];
                        }
                        if (hit == null)
                            hit = usbOther;
                        if (hit == null)
                        {
                            failure = "快扫没有从站数=1 的口，也没有另一张 USB 网卡。";
                            return false;
                        }
                        deniNicName = hit.Name;
                        sampleBound = hit.BoundProtocol;
                        deniError = (hit.SlaveCount == 1
                            ? "快扫选中从站数=1 的第一张口 "
                            : "快扫无 SlaveCount=1，改用另一张 USB 网卡 ") +
                            hit.Name + " " + hit.Mac + " slaves=" + hit.SlaveCount;
                        Log("普通流程 " + deniError +
                            (sampleHasDeni ? " DENI=" + Path.GetFileName(guiDeniPath) : " 无 DENI"));
                        // 快扫会留下 temp owner/quarantine；Build 生命周期已自动收口临时扫描 owner
                        // 并复位扫描中止标志，外部不再手工收口。
                        Log("快扫结束，临时 owner 由随后的 Build 生命周期自动收口。");
                    }
                    else if (!TryResolveGuiDeni(
                        _startupOptions.ConfigPath,
                        _startupOptions.DcSync0,
                        out guiDeniPath,
                        out deniNicName,
                        out deniError))
                    {
                        failure = "DENI 校验失败：" + deniError;
                        return false;
                    }
                    Log(string.Format("开始连接：网卡[{0}] {1} → Build → SafeOp（不进 OP）。",
                        deniNicName ?? "?",
                        string.IsNullOrEmpty(guiDeniPath) ? "无 DENI，普通扫描" : Path.GetFileName(guiDeniPath)));
                    SetStatus("正在连接：创建主站（" + (deniNicName ?? "?") + "）…");
                    // 绑定状态只读判定：已绑 = 快连；未绑则交 SetNetwork 由 SDK 自动完成选卡/绑定。
                    bool fastOk = sampleBound;
                    if (!fastOk)
                        Log("未检测到已绑定协议，继续 SetNetwork 由 SDK 自动绑定 " + deniNicName);
                    else
                        Log("已绑定 " + deniNicName);
                    var buildWatch = Stopwatch.StartNew();
                    DarraEtherCAT builder;
                    if (sampleHasDeni || !_startupOptions.SampleGui)
                    {
                        builder = new DarraEtherCAT()
                            .SetENI(guiDeniPath)
                            .SetNetwork(deniNicName)
                            .DisableAutoStartup();
                    }
                    else
                    {
                        builder = new DarraEtherCAT()
                            .SetNetwork(deniNicName)
                            .DisableAutoStartup();
                    }
                    var result = builder.Build();
                    buildWatch.Stop();
                    Log("Build " + (result.Success ? "成功" : "失败") +
                        " 耗时=" + buildWatch.ElapsedMilliseconds + "ms " + (result.Message ?? ""));
                    Log("连接阶段耗时=" + total.ElapsedMilliseconds + "ms");
                    if (result.Master != null)
                    {
                        int scanned = result.Master.SlaveCount;
                        int slaveListCount = result.Master.Slaves == null ? 0 : result.Master.Slaves.Count;
                        int unused = 0;
                        // Slaves 是 0 基 List<Slave>（SlaveCount=Slaves.Count，SLAVE_INDEX=0），
                        // 必须按 0..scanned-1 遍历；旧 1..scanned 会跳过从站 0 且在 Slaves[scanned] 越界。
                        for (int si = 0; si < scanned; si++)
                        {
                            if (si >= slaveListCount)
                            {
                                Log("诊断：optional 遍历越界跳过 si=" + si + " 集合大小=" + slaveListCount + " 扫描数=" + scanned);
                                continue;
                            }
                            try
                            {
                                if (result.Master.Slaves[si].IsOptional) unused++;
                            }
                            catch (Exception ex)
                            {
                                string stack = ex.StackTrace ?? "";
                                if (stack.Length > 500) stack = stack.Substring(0, 500);
                                Log("诊断：读从站 optional 失败 si=" + si + " 集合大小=" + slaveListCount + " 扫描数=" + scanned +
                                    " " + ex.GetType().Name + " " + ex.Message + " stack=" + stack);
                            }
                        }
                        Log(string.Format(
                            "诊断：DENI 声明=1 线上扫描={0} 未用/optional={1}。第一次连接不要求整条线完整；缺站立即失败，多站不挡。本工具不写自动重连。残留 0x7500 不拦使能。",
                            scanned, unused));
                    }
                    candidate = result.Master;
                    if (candidate != null)
                    {
                        _master = candidate;
                        _pdoCycleReader =
                            new PdoConsistentReader(
                                candidate.MasterNumber);
                        if (!_teardownOwner.BindSession(
                                candidate,
                                _pdoCycleReader,
                                _cycleInputPdoBuffer,
                                _cycleOutputPdoBuffer,
                                () => Volatile.Read(
                                    ref _pdoIoReady)))
                        {
                            failure =
                                "共享 teardown owner 无法绑定 Build 返回的 master。";
                            return false;
                        }
                    }
                    if (!result.Success) { failure = "Build 失败：" + result.Message; candidate = result.Master; return false; }
                    candidate = result.Master;
                    if (candidate == null)
                    {
                        failure =
                            "Build 未返回 master owner。";
                        return false;
                    }
                    if (!ReferenceEquals(
                            _teardownOwner.BoundOwner,
                            candidate) &&
                        !_teardownOwner.BindSession(
                            candidate,
                            _pdoCycleReader,
                            _cycleInputPdoBuffer,
                            _cycleOutputPdoBuffer,
                            () => Volatile.Read(
                                ref _pdoIoReady)))
                    {
                        failure =
                            "共享 teardown owner 无法绑定本轮 master/context/PDO 缓冲。";
                        return false;
                    }
                    // 本例默认 2000 Hz。无 DENI 时 LoopCycle 可能是 0，先写成默认再校验。
                    candidate.LoopCycle = (uint)DENI_CYCLE_NS;
                    if (candidate.LoopCycle < (uint)MIN_CYCLE_NS)
                    {
                        failure = "LoopCycle=" + candidate.LoopCycle +
                            "ns 低于下限 125000ns（125µs），拒绝进入运动链路";
                        return false;
                    }
                    if (candidate.LoopCycle != (uint)DENI_CYCLE_NS)
                    {
                        failure = "默认型号 " + DefaultModelName + " 必须是 " + FormatDefaultCycle() +
                            "，LoopCycle 实际=" + candidate.LoopCycle + "ns。";
                        return false;
                    }
                    _configuredCycleNs = candidate.LoopCycle;
                    Log("周期设定 " + DefaultModelName + " LoopCycle=" + candidate.LoopCycle +
                        "ns（" + FormatDefaultCycle() + "）。");
                    token.ThrowIfCancellationRequested();
                    SetStatus("正在连接：进入 PreOp…");
                    {
                        int scanned = candidate.SlaveCount;
                        int slaveListCount = candidate.Slaves == null ? 0 : candidate.Slaves.Count;
                        int mandatory = 0;
                        // Slaves 是 0 基 List<Slave>，必须按 0..scanned-1 遍历（同上一处 optional 统计）。
                        for (int si = 0; si < scanned; si++)
                        {
                            if (si >= slaveListCount)
                            {
                                Log("诊断：optional 遍历越界跳过 si=" + si + " 集合大小=" + slaveListCount + " 扫描数=" + scanned);
                                mandatory++;
                                continue;
                            }
                            try
                            {
                                if (!candidate.Slaves[si].IsOptional) mandatory++;
                            }
                            catch (Exception ex)
                            {
                                string stack = ex.StackTrace ?? "";
                                if (stack.Length > 500) stack = stack.Substring(0, 500);
                                Log("诊断：读从站 optional 失败 si=" + si + " 集合大小=" + slaveListCount + " 扫描数=" + scanned +
                                    " " + ex.GetType().Name + " " + ex.Message + " stack=" + stack);
                                mandatory++;
                            }
                        }
                        if (mandatory != 1)
                        {
                            failure = scanned == 0
                                ? "线上没有从站。检查网线、从站供电和刚才选的网卡。"
                                : "需要恰好 1 台从站，mandatory=" + mandatory + " scanned=" + scanned;
                            return false;
                        }
                        if (scanned > 1)
                            Log("诊断：线上多 " + (scanned - 1) + " 台未用从站，已 optional，不进 WKC/状态等待。");
                    }
                    string stateError;
                    if (!HilRunner.TransitionState(candidate, SLAVE_INDEX, EcState.PreOp,
                        value => Log("状态切换：" + value), out stateError))
                    { failure = "进入 PreOp 失败：" + stateError; return false; }

                    var slave = candidate.Slaves[SLAVE_INDEX];
                    if (slave.VendorId != HCFA_VENDOR_ID || slave.ProductId != HCFA_PRODUCT_ID || slave.RevId != HCFA_REVISION)
                    {
                        failure = string.Format("从站身份不符：实际 VID=0x{0:X8} PID=0x{1:X8} REV=0x{2:X8}；期望 0x{3:X8}/0x{4:X8}/0x{5:X8}",
                            slave.VendorId, slave.ProductId, slave.RevId, HCFA_VENDOR_ID, HCFA_PRODUCT_ID, HCFA_REVISION);
                        return false;
                    }
                    Log("从站身份确认：禾川 X3E VID/PID/REV 匹配。");
                    if (_startupOptions == null || !_startupOptions.DcSync0)
                    {
                        failure = "GUI 必须走 DC SYNC0，拒绝 FreeRun。";
                        return false;
                    }
                    SetStatus("正在连接：PreOp 武装 DC SYNC0…");
                    string dcPrepError;
                    uint armCycleNs = _configuredCycleNs;
                    if (armCycleNs < (uint)MIN_CYCLE_NS)
                        armCycleNs = (uint)DENI_CYCLE_NS;
                    if (candidate.LoopCycle != armCycleNs)
                        candidate.LoopCycle = armCycleNs;
                    if (!HilRunner.TryPrepareHcfaDcSync0PreOp(
                        slave,
                        text => Log("DC SYNC0: " + text),
                        out dcPrepError,
                        armCycleNs))
                    {
                        failure = "DC SYNC0 PreOp 武装失败：" + dcPrepError;
                        return false;
                    }
                    // 连接只进 SafeOp，禁止跳过 SafeOp 直接 OP。使能路径才 SetState(OP)。
                    SetStatus("正在连接：进入 SafeOp…");
                    if (!HilRunner.TransitionState(candidate, SLAVE_INDEX, EcState.SafeOp,
                        value => Log("状态切换：" + value), out stateError))
                    { failure = "进入 SafeOp 失败：" + stateError; return false; }
                    if (slave.OutputsByteCount != 9 || slave.InputsByteCount != 25)
                    {
                        failure = string.Format("PDO 实测尺寸不符：输出={0}B 输入={1}B，要求 9B/25B", slave.OutputsByteCount, slave.InputsByteCount);
                        return false;
                    }
                    string cspError;
                    if (!HilRunner.TryArmHcfaCspAfterSafeOp(
                        slave,
                        text => Log("CSP: " + text),
                        out cspError,
                        armCycleNs))
                    {
                        failure = "SafeOp 后 CSP 武装失败：" + cspError;
                        return false;
                    }
                    HcfaTxPdo input;
                    HcfaRxPdo output;
                    if (!TryCopyInputPdo(slave, out input) ||
                        !TryCopyOutputPdo(slave, out output))
                    {
                        failure = "SafeOp 安全 PDO copy 未返回精确 25B/9B generation 快照，拒绝连接。";
                        return false;
                    }
                    output.ControlWord = 0x06;
                    output.Mode = 8;
                    output.TargetPosition = input.ActualPosition;
                    if (!TryWriteOutputPdo(slave, ref output))
                    {
                        failure = "SafeOp WriteOutputPdo 未确认完整 9B 安全 RxPDO。";
                        return false;
                    }
                    Volatile.Write(ref _pdoIoReady, 1);
                    try { candidate.Diagnostics.Enabled = true; }
                    catch (Exception ex)
                    {
                        Log(FormatException("Diagnostics.Enabled", "connect-safeop", ex));
                    }
                    token.ThrowIfCancellationRequested();
                    Log("连接停在 SafeOp，不进 OP。请确认 6041/603F/2115 后再点故障复位或使能。");
                    return true;
                }
                catch (OperationCanceledException) { failure = "连接已取消"; return false; }
                catch (Exception ex) { failure = FormatException("ConnectWorker", "deni=" + guiDeniPath, ex); return false; }
            });

            try
            {
            if (!ok || token.IsCancellationRequested)
            {
                if (!string.IsNullOrEmpty(identityLockReason))
                    LockIdentityGate(identityLockReason);
                Log(failure ?? "连接失败");
                SetStatus("连接失败：" + (failure ?? "已取消"), Color.Firebrick);
                if (candidate != null)
                {
                    bool disposed =
                        await ExecuteGuiTeardownAsync(
                            candidate,
                            "ConnectFailureCleanup")
                            .ConfigureAwait(true);
                    if (!disposed)
                    {
                        SetUiConnected(true);
                        SetStatus("连接失败且清理未完成。请点「断开」再试。", Color.Firebrick);
                        Log("连接失败 cleanup 未完成精确 Dispose；共享 owner 保留 master/context/25B/9B/gate/task，可点击“断开”由同 owner 重试。");
                        FinishAutoConnect("FAIL", failure ?? "连接失败");
                        return;
                    }
                }
                _master = null;
                if (_master == null) SetUiConnected(false);
                if (IsAutoTestMode && _autoConnectAttempt < 2 &&
                    string.IsNullOrEmpty(identityLockReason))
                {
                    _autoConnectAttempt++;
                    Log("自动测试：连接失败，再点「连接」第 " + (_autoConnectAttempt + 1) + " 次。 " +
                        (failure ?? ""));
                    await Task.Delay(3000).ConfigureAwait(true);
                    ConnectClicked(_connectButton, EventArgs.Empty);
                    return;
                }
                FinishAutoConnect("FAIL", failure ?? "连接失败");
                return;
            }

            Interlocked.Exchange(ref _failSafeWriteFailed, 0);
            Interlocked.Exchange(ref _failSafeAbortStarted, 0);
            HcfaTxPdo initialInput;
            if (!TryCopyInputPdo(candidate.Slaves[SLAVE_INDEX], out initialInput))
            {
                LatchSafety(SafetyReason.DiagnosticsStale);
                await ExecuteGuiTeardownAsync(
                    candidate,
                    "ConnectHandoffFailure")
                    .ConfigureAwait(true);
                SetStatus("连接交接失败：读不到从站位置。请点「断开」再试。", Color.Firebrick);
                Log("连接交接前 CopyInputPdo 失败；已进入共享 teardown owner，失败时保留同一 owner 并禁止使能。");
                return;
            }
            ResetRunState(initialInput);
            await ApplyEncoderResolutionAsync(candidate).ConfigureAwait(true);
            _windowsDpc.Reset();
            candidate.Diagnostics.Reset();
            RegisterEvents(candidate);
            _callbackActive = true;
            Volatile.Write(ref _pdoCallbackGate, 1);
            EnsureGuiPdoWorker(
                candidate,
                OnPdoCycle,
                "HCFA-X3E-GUI-PDO");
            StartDiagnosticSampler(candidate);
            Volatile.Write(ref _connectTimestamp, Stopwatch.GetTimestamp());
            Volatile.Write(ref _teardownBlocked, 0);
            Volatile.Write(ref _requireOperational, 0);
            Volatile.Write(ref _vendorFault2115, 0);
            SetUiConnected(true);
            string connectAlarm = HcfaAlarmText.Format(0, initialInput.ErrorCode, initialInput.StatusWord,
                ParseDriveState(initialInput.StatusWord));
            if (connectAlarm != null)
                SetStatus("已连接 SafeOp。" + connectAlarm, Color.Firebrick);
            else
                SetStatus(string.Format("已连接 SafeOp，未进 OP。确认状态后点故障复位或使能。位置={0}  状态={1}",
                    initialInput.ActualPosition, ParseDriveState(initialInput.StatusWord)));
            Log(string.Format("连接成功（SafeOp）：VID=0x{0:X8} PID=0x{1:X8} REV={2}，PDO=9/25B，周期={3:F0}µs，PPR={4}。未进 OP。",
                HCFA_VENDOR_ID, HCFA_PRODUCT_ID, HCFA_REVISION, _configuredCycleNs / 1000.0, _ppr));
            if (IsAutoTestMode)
            {
                Log("自动测试：SafeOp 已接通，接着故障复位 / 使能 / 开始测试。");
                BeginInvoke(new Action(() => { _ = RunAutoTestAfterConnect(); }));
            }
            else
            {
                FinishAutoConnect("OK", "SafeOp");
            }
            }
            finally
            {
                Volatile.Write(ref _connectBusy, 0);
            }
        }

        private void RegisterEvents(DarraEtherCAT candidate)
        {
            if (candidate == null)
                throw new ArgumentNullException(
                    nameof(candidate));
            Volatile.Write(
                ref _eventCallbacksEnabled,
                1);
            Volatile.Write(
                ref _safetyEventsRegistered,
                1);
            try
            {
                candidate.Events.StateChanged +=
                    _masterStateChangedHandler;
                candidate.Events.SlaveStateChanged +=
                    _slaveStateChangedHandler;
                candidate.Events.EmergencyEventDetailed +=
                    _emergencyHandler;
                candidate.Events.SlaveOffline +=
                    _slaveOfflineHandler;
                candidate.Events.SlaveOnline +=
                    _slaveOnlineHandler;
                candidate.Events.SlaveIdentityMismatch +=
                    _identityMismatchHandler;
                candidate.Events.PDOFrameLoss +=
                    _pdoFrameLossHandler;
            }
            catch
            {
                UnregisterEvents(candidate);
                throw;
            }
        }

        private void UnregisterEvents(
            DarraEtherCAT candidate)
        {
            Volatile.Write(
                ref _eventCallbacksEnabled,
                0);
            if (candidate == null ||
                Interlocked.Exchange(
                    ref _safetyEventsRegistered,
                    0) == 0)
                return;
            candidate.Events.StateChanged -=
                _masterStateChangedHandler;
            candidate.Events.SlaveStateChanged -=
                _slaveStateChangedHandler;
            candidate.Events.EmergencyEventDetailed -=
                _emergencyHandler;
            candidate.Events.SlaveOffline -=
                _slaveOfflineHandler;
            candidate.Events.SlaveOnline -=
                _slaveOnlineHandler;
            candidate.Events.SlaveIdentityMismatch -=
                _identityMismatchHandler;
            candidate.Events.PDOFrameLoss -=
                _pdoFrameLossHandler;
        }

        private void OnGuiMasterStateChanged(
            object sender,
            StateChangedEventArgs e)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(
                        ref _eventCallbacksEnabled) != 0 &&
                    !IsBusStateAcceptable(e.NewState))
                    LatchSafety(
                        SafetyReason.EtherCatState);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void OnGuiSlaveStateChanged(
            ushort masterIndex,
            ushort slaveIndex,
            EcState oldState,
            EcState newState)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(
                        ref _eventCallbacksEnabled) != 0 &&
                    slaveIndex == 1 &&
                    !IsBusStateAcceptable(newState))
                    LatchSafety(
                        SafetyReason.EtherCatState);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void OnGuiEmergency(
            object sender,
            EmergencyEventDetailedEventArgs e)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (e == null ||
                    Volatile.Read(
                        ref _eventCallbacksEnabled) == 0)
                    return;
                Interlocked.Increment(
                    ref _emergencyEventCount);
                Volatile.Write(
                    ref _lastEmergencyCode,
                    e.ErrorCode);
                Volatile.Write(
                    ref _lastEmergencyRegister,
                    e.ErrorReg);
                LatchSafety(
                    SafetyReason.DriveFault);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void OnGuiSlaveOffline(
            ushort slaveIndex)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(
                        ref _eventCallbacksEnabled) != 0 &&
                    slaveIndex == 1)
                    LatchSafety(
                        SafetyReason.SlaveOffline);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void OnGuiSlaveOnline(
            ushort slaveIndex)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(
                        ref _eventCallbacksEnabled) != 0 &&
                    slaveIndex == 1)
                    Interlocked.Exchange(
                        ref _pendingEventReason,
                        (int)SafetyReason.SlaveOffline);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void OnGuiIdentityMismatch(
            object sender,
            SlaveIdentityMismatchEventArgs e)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(
                        ref _eventCallbacksEnabled) != 0)
                    LatchSafety(
                        SafetyReason.IdentityMismatch);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void OnGuiPdoFrameLoss(
            ushort masterIndex,
            byte group,
            uint consecutive,
            uint total)
        {
            Interlocked.Increment(
                ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(
                        ref _eventCallbacksEnabled) == 0)
                    return;
                Interlocked.Exchange(
                    ref _frameLossTotal,
                    (long)total);
                _frameLossConsecutive =
                    (int)consecutive;
                if (group == 1 && total != 0)
                    LatchSafety(
                        SafetyReason.PdoFrameLoss);
            }
            finally
            {
                Interlocked.Decrement(
                    ref _eventCallbacksInFlight);
            }
        }

        private void StartMotionKeepEnable()
        {
            if (_master == null || !_enableRequested || !IsOperationEnabled(_statusWord))
            {
                Log("自动测试开始被拒：未使能。6041=0x" + _statusWord.ToString("X4"));
                return;
            }
            long now = Stopwatch.GetTimestamp();
            RebaseForStart(_actualPosition, now);
            Volatile.Write(ref _sessionStartTimestamp, now);
            Volatile.Write(ref _startRequestToken, 0);
            Volatile.Write(ref _startPreparedToken, 0);
            Volatile.Write(ref _startCommitToken, 0);
            Volatile.Write(ref _startRunningToken, 0);
            _sessionActive = true;
            _motionRequested = true;
            // CSP (6061=8) 下 6040 保持 0x000F (Enable Operation)。
            // bit4 (0x0010) 只在 Profile Position 模式是 "new setpoint"；CSP 里无定义，
            // 禾川 X3E 实测连续写 0x001F 会让驱动在运动中报 0x7500 (CiA 通讯类)。
            // 保持 0x000F，目标更新全靠 0x607A 每周期写入。
            Volatile.Write(ref _requestedControlCommand, 0x0F);
            Thread.MemoryBarrier();
            Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.Running);
            Log(string.Format(
                "自动测试：已直接进入 QTR。origin={0} 6040=0x{1:X4} 6041=0x{2:X4}",
                _actualPosition, Volatile.Read(ref _requestedControlCommand), _statusWord));
        }

        private async void StartClicked(object sender, EventArgs e)
        {
            if (!IsIdentityGateReady() || Volatile.Read(ref _teardownBlocked) != 0)
            {
                ShowUiError("身份门或 teardown 安全门未通过，禁止运动。", "安全检查");
                return;
            }
            if (_master == null) { ShowUiError("请先连接。", "提示"); return; }
            string startBlock = DescribeEnableBlock();
            if (startBlock != null)
            {
                SetStatus("开始被拒：" + startBlock, Color.Firebrick);
                ShowUiError(startBlock, "故障未复位");
                return;
            }
            if (_sessionActive)
            {
                BeginSafeStop("用户停止");
                return;
            }
            if (Volatile.Read(ref _normalStopRequested) != 0)
            {
                ShowUiError("上一段的 6040=0 写后 SwitchOnDisabled 尚未确认完成。", "安全检查");
                return;
            }
            if (!_enableRequested || !IsOperationEnabled(_statusWord)) { ShowUiError("请先使能并等待 OperationEnabled。", "提示"); return; }
            if (!IsStartHealthValid()) { ShowUiError("主/从站 OP、链路、WKC、原生 WDK 诊断、CiA402、Mode8 或错误码不满足，拒绝运动。DC=NOT_REQUIRED，不参与健康门。", "安全检查"); return; }
            int ppr = _ppr;
            int quarterTurnPulses;
            if (!TryComputeQuarterTurnDelta(ppr, out quarterTurnPulses))
            {
                ShowUiError("PPR 必须大于 0 且可被 4 整除，才能形成精确 90° 目标。当前 PPR=" +
                    ppr + "。", "安全检查");
                Log("PPR_CONTRACT_REJECTED：PPR=" + ppr +
                    "，要求 PPR>0 且 PPR%4==0；未发出运动 token。");
                return;
            }
            if (!ConfirmQuarterTurnSafety())
            {
                Log("用户未完成急停/STO/限位与行程/现场清场/PPR 与电子齿轮/正方向六项确认，未发出运动 token。");
                return;
            }
            _motionRequested = false;
            int token = Interlocked.Increment(ref _startTokenSeed);
            _startHealthyCycles = 0;
            Volatile.Write(ref _startPreparedToken, 0);
            Volatile.Write(ref _startCommitToken, 0);
            Volatile.Write(ref _startRunningToken, 0);
            Volatile.Write(ref _startRequestToken, token);
            Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.StartWarmup);
            _startButton.Enabled = false;
            Log("开始握手：先连续保持 40 个唯一 PDO generation；每代同源验证主/从站 OP、链路、满 WKC 与驱动状态，DC=NOT_REQUIRED。");
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
            while (Volatile.Read(ref _startPreparedToken) != token && Stopwatch.GetTimestamp() < deadline)
            {
                await Task.Delay(10);
                if (!IsStartHealthValid()) break;
            }
            if (Volatile.Read(ref _startPreparedToken) != token)
            {
                Log("开始握手失败/超时，保持 6040=0x0F，不拆使能。");
                return;
            }
            // prepare ack 后 PDO 尚未写统计，由 UI 线程安全清空大环；托管通知回调不执行 Clear。
            _jitterWindow.Reset();
            _holdWindow.Reset();
            Volatile.Write(ref _startCommitToken, token);
            Log("开始 commit 已发出；回调将以最新 actual 重建标准点，不续跑旧半段。");
            deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            while (Volatile.Read(ref _startRunningToken) != token && Stopwatch.GetTimestamp() < deadline) await Task.Delay(5);
            if (Volatile.Read(ref _startRunningToken) != token)
            {
                Log("开始 running ack 超时，保持 6040=0x0F，不拆使能。");
                return;
            }
            long runningElapsedTicks = Math.Max(0, Stopwatch.GetTimestamp() - Volatile.Read(ref _sessionStartTimestamp));
            _runStartedAt = DateTime.Now - TimeSpan.FromSeconds(runningElapsedTicks / (double)Stopwatch.Frequency);
            Log("开始成功：PDO 已确认 running token。");
        }

        // 开始运动前必须确认现场急停与硬接线 STO 可用。软件「停止」只写 6040=0，不能替代安全回路。
        private bool ConfirmQuarterTurnSafety()
        {
            if (IsAutoTestMode)
            {
                Log("无人值守自动测试：已要求开始测试，跳过六项确认对话框。");
                return true;
            }
            int ppr = _ppr;
            int quarterTurnPulses;
            if (!TryComputeQuarterTurnDelta(ppr, out quarterTurnPulses))
                return false;
            using (var dialog = new Form
            {
                Text = "开始 90° 前人工安全确认",
                Width = 650,
                Height = 400,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                FormBorderStyle = FormBorderStyle.FixedDialog
            })
            {
                var layout = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    Padding = new Padding(16),
                    ColumnCount = 1,
                    RowCount = 9
                };
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
                for (int i = 0; i < 6; i++)
                    layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
                layout.Controls.Add(new Label
                {
                    Dock = DockStyle.Fill,
                    Text = "开始后每 " + PdoQuarterStep.MoveMs + "ms 正向走 1/4 圈（PPR/4=" +
                        quarterTurnPulses + " pulse），再停 " + PdoQuarterStep.DwellMs +
                        "ms，一直重复；点停止才 6040=0。",
                    ForeColor = Color.DarkRed,
                    TextAlign = ContentAlignment.MiddleLeft
                }, 0, 0);
                var checks = new[]
                {
                    new CheckBox { Dock = DockStyle.Fill, Text = "现场急停可立即触达并已验证可用" },
                    new CheckBox { Dock = DockStyle.Fill, Text = "硬接线 STO / 安全回路已接通并可用" },
                    new CheckBox { Dock = DockStyle.Fill, Text = "正/负限位与机械可用行程已逐项确认" },
                    new CheckBox { Dock = DockStyle.Fill, Text = "电机为空载，人员与工具已离开运动范围" },
                    new CheckBox { Dock = DockStyle.Fill, Text = "已核对 PPR=" + ppr + " 与电子齿轮比，不是估算值" },
                    new CheckBox { Dock = DockStyle.Fill, Text = "已确认正方向与本次 +90° 目标方向安全" }
                };
                for (int i = 0; i < checks.Length; i++)
                    layout.Controls.Add(checks[i], 0, i + 1);
                var buttons = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.RightToLeft
                };
                var confirm = new Button
                {
                    Text = "六项已确认，开始",
                    Width = 160,
                    Enabled = false,
                    DialogResult = DialogResult.OK
                };
                var cancel = new Button
                {
                    Text = "取消",
                    Width = 100,
                    DialogResult = DialogResult.Cancel
                };
                EventHandler refresh = (sender, eventArgs) =>
                {
                    bool allChecked = true;
                    for (int i = 0; i < checks.Length; i++)
                        allChecked &= checks[i].Checked;
                    confirm.Enabled = allChecked;
                };
                for (int i = 0; i < checks.Length; i++)
                    checks[i].CheckedChanged += refresh;
                buttons.Controls.Add(confirm);
                buttons.Controls.Add(cancel);
                layout.Controls.Add(buttons, 0, 8);
                dialog.Controls.Add(layout);
                dialog.AcceptButton = confirm;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog(this) == DialogResult.OK;
            }
        }

        private void ResetClicked(object sender, EventArgs e)
        {
            _ = ResetSafetyAsync();
        }

        private void BeginSafeStop(string reason)
        {
            LatchSafety(SafetyReason.UserSafeStop);
            Log(reason + "：请求 0x6040=0，并等待写后 SwitchOnDisabled generation。");
        }

        private static bool TryCopyInputPdo(
            DarraEtherCAT.Slave slave,
            out HcfaTxPdo value)
        {
            Span<byte> frame = stackalloc byte[25];
            return TryCopyInputPdo(slave, frame, out value);
        }

        private static bool TryCopyInputPdo(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            out HcfaTxPdo value)
        {
            PdoIoStatus status = slave.CopyInputPdo(
                frame, out int copied, out int required);
            if (status != PdoIoStatus.Success || copied != frame.Length ||
                required != frame.Length)
            {
                value = default(HcfaTxPdo);
                return false;
            }
            value = MemoryMarshal.Read<HcfaTxPdo>(frame);
            return true;
        }

        private static bool TryCopyOutputPdo(
            DarraEtherCAT.Slave slave,
            out HcfaRxPdo value)
        {
            Span<byte> frame = stackalloc byte[9];
            return TryCopyOutputPdo(slave, frame, out value);
        }

        private static bool TryCopyOutputPdo(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            out HcfaRxPdo value)
        {
            PdoIoStatus status = slave.CopyOutputPdo(
                frame, out int copied, out int required);
            if (status != PdoIoStatus.Success || copied != frame.Length ||
                required != frame.Length)
            {
                value = default(HcfaRxPdo);
                return false;
            }
            value = MemoryMarshal.Read<HcfaRxPdo>(frame);
            return true;
        }

        private static bool TryWriteOutputPdo(
            DarraEtherCAT.Slave slave,
            ref HcfaRxPdo value)
        {
            Span<byte> frame = stackalloc byte[9];
            return TryWriteOutputPdo(slave, frame, ref value);
        }

        private static bool TryWriteOutputPdo(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            ref HcfaRxPdo value)
        {
            MemoryMarshal.Write(frame, ref value);
            PdoIoStatus status = slave.WriteOutputPdo(
                frame, out int written, out int required);
            return status == PdoIoStatus.Success &&
                written == frame.Length && required == frame.Length;
        }

        private void EnsureGuiPdoWorker(
            DarraEtherCAT owner,
            Action<ushort> cycleAction,
            string threadName)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            lock (_pdoWorkerGate)
            {
                CyclePdoWorker existing =
                    _pdoCycleWorker;
                if (existing != null &&
                    !existing.IsDrained)
                {
                    if (!ReferenceEquals(
                            existing.OwnerIdentity,
                            owner) ||
                        existing.MasterIndex !=
                            owner.MasterNumber)
                        throw new InvalidOperationException(
                            "活动 PDO worker 属于另一 master generation。");
                    Volatile.Write(
                        ref _pdoWorkerStarted,
                        1);
                    return;
                }
                if (existing != null &&
                    !existing.ReleaseAfterDrain())
                    throw new InvalidOperationException(
                        "旧 PDO worker 已排空但无法精确释放。");

                CyclePdoWorker worker =
                    CyclePdoWorker.StartNew(
                        owner,
                        cycleAction,
                        OnGuiPdoWorkerFault,
                        threadName);
                _pdoCycleWorker = worker;
                Volatile.Write(
                    ref _pdoWorkerStarted,
                    1);
            }
        }

        private void OnGuiPdoWorkerFault(
            Exception exception)
        {
            LatchSafety(
                SafetyReason.CallbackException);
            DarraEtherCAT owner = _master;
            Volatile.Write(
                ref _callbackExceptionMasterIndex,
                owner != null
                    ? owner.MasterNumber
                    : 0);
            Interlocked.CompareExchange(
                ref _callbackException,
                exception,
                null);
            _teardownOwner.RequestStop();
        }

        private void RequestGuiPdoWorkerStop()
        {
            CyclePdoWorker worker =
                Volatile.Read(
                    ref _pdoCycleWorker);
            worker?.RequestStop();
        }

        private bool IsGuiPdoWorkerDrained()
        {
            CyclePdoWorker worker =
                Volatile.Read(
                    ref _pdoCycleWorker);
            return worker == null ||
                worker.IsDrained;
        }

        private bool ReleaseGuiPdoWorkerAfterDrain()
        {
            lock (_pdoWorkerGate)
            {
                CyclePdoWorker worker =
                    _pdoCycleWorker;
                if (worker == null)
                {
                    Volatile.Write(
                        ref _pdoWorkerStarted,
                        0);
                    return true;
                }
                if (!worker.ReleaseAfterDrain())
                    return false;
                _pdoCycleWorker = null;
                Volatile.Write(
                    ref _pdoWorkerStarted,
                    0);
                return true;
            }
        }

        private void OnPdoCycle(ushort masterIndex)
        {
            Interlocked.Increment(ref _callbackInFlight);
            if (Volatile.Read(ref _pdoCallbackGate) == 0)
            {
                Interlocked.Decrement(ref _callbackInFlight);
                return;
            }
            Interlocked.Increment(ref _pdoCallbackActive);
            try
            {
                if (Volatile.Read(ref _pdoCallbackGate) == 0) return;
                DarraEtherCAT m = _master;
                if (!_callbackActive || m == null) return;
                PdoConsistentReader cycleReader = _pdoCycleReader;
                if (cycleReader == null ||
                    Volatile.Read(ref _pdoIoReady) == 0) return;
                DarraEtherCAT.Slave liveSlave = m.Slaves[SLAVE_INDEX];
                ulong generationBefore = cycleReader.CycleCount;
                Thread.MemoryBarrier();
                HcfaTxPdo inputSnapshot;
                HcfaRxPdo output;
                bool inputCopied = TryCopyInputPdo(
                    liveSlave, _cycleInputPdoBuffer, out inputSnapshot);
                bool outputCopied = TryCopyOutputPdo(
                    liveSlave, _cycleOutputPdoBuffer, out output);
                if (!inputCopied || !outputCopied)
                {
                    ResetLivePdoAuthorization();
                    if (Volatile.Read(ref _requireOperational) == 0)
                        return;
                    if (_enableRequested)
                    {
                        if (outputCopied)
                        {
                            output.ControlWord =
                                (ushort)Volatile.Read(ref _requestedControlCommand);
                            output.Mode = 8;
                            output.TargetPosition = _actualPosition;
                            TryWriteOutputPdo(
                                liveSlave, _cycleOutputPdoBuffer, ref output);
                        }
                        return;
                    }
                    Interlocked.Exchange(ref _failSafeWriteFailed, 1);
                    LatchSafety(SafetyReason.WkcInvalid);
                    _teardownOwner.RequestStop();
                    if (outputCopied)
                    {
                        output.ControlWord =
                            _teardownOwner
                                .CurrentStopControlWord;
                        output.Mode = 8;
                        output.TargetPosition = _actualPosition;
                        TryWriteOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output);
                    }
                    return;
                }
                int pendingFaultResetResult = 0;
                int pendingEnableGeneration = 0;
                long pendingEnablePdoGeneration = 0;
                EtherCatStopCycleDecision
                    pendingStopDecision =
                        default(EtherCatStopCycleDecision);
                bool hasPendingStopDecision = false;
                bool pendingQuarterTurnTargetWrite = false;
                long pendingQuarterTurnTargetPdoGeneration = 0;
                int pendingQuarterTurnActualPosition = 0;
                long pendingQuarterTurnSettleDeadline = 0;
                long generation = 0;
                try
                {
                EcState masterState = m.State;
                EcState slaveState = liveSlave.State;
                EcLinkState linkState = m.LinkState;
                ushort expectedWkc = DarraEtherCAT.GetGroupExpectedWKC(m.MasterNumber, 1);
                ushort actualWkc = DarraEtherCAT.GetGroupActualWKC(m.MasterNumber, 1);
                if (Volatile.Read(ref _faultResetRequested))
                {
                    ushort resetSw = inputSnapshot.StatusWord;
                    _statusWord = resetSw;
                    _errorCode = inputSnapshot.ErrorCode;
                    _actualPosition = inputSnapshot.ActualPosition;
                    _followingError = inputSnapshot.FollowingError;
                    _modeDisplay = inputSnapshot.ModeDisplay;
                    int modeOverride = Volatile.Read(ref _pdoModeOverride);
                    output.Mode = (sbyte)(modeOverride != 0 ? modeOverride : 8);
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    _target = inputSnapshot.ActualPosition;
                    bool inFault = IsFaultOrFaultReaction(resetSw);
                    byte al = (byte)((byte)slaveState & 0x0F);
                    bool pdoLive = al == (byte)EcState.SafeOp || al == (byte)EcState.OP;
                    if (inFault && pdoLive)
                    {
                        // CiA402 6040 bit7 (Fault Reset) 必须是上升沿 0→0x80。
                        // 低相位绝不能用 0x0000（CSP 下会再打 0x7500 锁存），用 Shutdown 0x0006；
                        // 高相位用 0x0086（bit7 + Shutdown 位），纯 0x0080 的 bit2 低有效会顺带按住 QuickStop。
                        // 每 ~200ms（400 拍 @2000Hz）翻转一次，重造上升沿。
                        _faultResetEdgeCounter++;
                        output.ControlWord = ((_faultResetEdgeCounter / 400) % 2 == 0)
                            ? (ushort)0x0086 : (ushort)0x0006;
                        pendingFaultResetResult = 1;
                    }
                    else if (!inFault)
                    {
                        output.ControlWord = 0x0006;
                        pendingFaultResetResult = 2;
                    }
                    else
                    {
                        output.ControlWord = 0x0006;
                        pendingFaultResetResult = 0;
                    }
                    RecordDs402Transition(
                        output.ControlWord, resetSw, inputSnapshot.ErrorCode, inputSnapshot.ModeDisplay);
                    return;
                }
                Thread.MemoryBarrier();
                ulong generationAfter = cycleReader.CycleCount;
                generation = unchecked((long)generationAfter);
                long previousGeneration = Interlocked.Read(ref _lastConsumedPdoGeneration);
                bool generationFresh = generationBefore != 0 && generationBefore == generationAfter &&
                    generation > previousGeneration;
                bool requireOp = Volatile.Read(ref _requireOperational) != 0;
                bool transportHealthy = generationFresh && masterIndex == m.MasterNumber &&
                    IsBusStateAcceptable(masterState) && IsBusStateAcceptable(slaveState) &&
                    HilRunner.IsOperationalLinkState(linkState) &&
                    (!requireOp || (expectedWkc != 0 && actualWkc == expectedWkc));
                if (!transportHealthy)
                {
                    if (!requireOp || _enableRequested || _faultResetRequested ||
                        Volatile.Read(ref _enableBusy) != 0)
                    {
                        _statusWord = inputSnapshot.StatusWord;
                        _errorCode = inputSnapshot.ErrorCode;
                        _actualPosition = inputSnapshot.ActualPosition;
                        _followingError = inputSnapshot.FollowingError;
                        _modeDisplay = inputSnapshot.ModeDisplay;
                        output.ControlWord = _enableRequested
                            ? (ushort)Volatile.Read(ref _requestedControlCommand)
                            : (ushort)0x06;
                        output.Mode = 8;
                        if (_motionRequested || _sessionActive)
                        {
                            // 总线不健康时冻结上一拍目标，禁止再按相位推进 0x607A（Next 是增量式，恢复后不补跳）。
                            output.TargetPosition = _target;
                        }
                        else
                            output.TargetPosition = inputSnapshot.ActualPosition;
                        return;
                    }
                    ResetLivePdoAuthorization();
                    _teardownOwner.RequestStop();
                    output.ControlWord =
                        _teardownOwner
                            .CurrentStopControlWord;
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    Thread.MemoryBarrier();
                    bool authorizationActive = _enableRequested || _motionRequested || _sessionActive ||
                        Volatile.Read(ref _startRequestToken) != 0 ||
                        Volatile.Read(ref _normalStopRequested) != 0;
                    if (authorizationActive)
                    {
                        SafetyReason reason = !IsBusStateAcceptable(masterState) ||
                            !IsBusStateAcceptable(slaveState) ||
                            !HilRunner.IsOperationalLinkState(linkState)
                            ? SafetyReason.EtherCatState
                            : SafetyReason.WkcInvalid;
                        LatchSafety(reason);
                    }
                    return;
                }

                Interlocked.Exchange(ref _lastConsumedPdoGeneration, generation);
                Volatile.Write(ref _livePdoGeneration, generation);
                long now = Stopwatch.GetTimestamp();
                Volatile.Write(ref _healthTimestamp, now);
                Volatile.Write(ref _transportHealthGate, 1);
                _healthWkcActual = actualWkc;
                _healthWkcExpected = expectedWkc;
                if (_lastCycleTimestamp != 0)
                {
                    double intervalUs = (now - _lastCycleTimestamp) * 1000000.0 / Stopwatch.Frequency;
                    if (intervalUs > GetManagedNotificationLateUs())
                    {
                        Interlocked.Increment(ref _managedLateNotifications);
                        _consecutiveManagedLate++;
                        if (_consecutiveManagedLate > _maxConsecutiveManagedLate)
                            _maxConsecutiveManagedLate = _consecutiveManagedLate;
                    }
                    else
                        _consecutiveManagedLate = 0;
                }
                _lastCycleTimestamp = now;
                Interlocked.Increment(ref _managedNotificationCount);
                ushort sw = inputSnapshot.StatusWord;
                _statusWord = sw;
                _errorCode = inputSnapshot.ErrorCode;
                _actualPosition = inputSnapshot.ActualPosition;
                _followingError = inputSnapshot.FollowingError;
                _modeDisplay = inputSnapshot.ModeDisplay;
                Volatile.Write(ref _healthGate,
                    !IsFault(sw) && inputSnapshot.ErrorCode == 0 &&
                    inputSnapshot.ModeDisplay == 8 ? 1 : 0);
                output.Mode = 8;
                UpdateEnableNoMotionGate(inputSnapshot, now);

                if (Volatile.Read(ref _safetyLatch) != 0)
                {
                    SafetyReason latched = (SafetyReason)Volatile.Read(ref _safetyReason);
                    if (_enableRequested &&
                        latched != SafetyReason.UserSafeStop)
                    {
                        output.ControlWord =
                            (ushort)Volatile.Read(ref _requestedControlCommand);
                        output.Mode = 8;
                        output.TargetPosition = inputSnapshot.ActualPosition;
                        if (!IsOperationEnabled(sw))
                            _target = inputSnapshot.ActualPosition;
                    }
                    else
                    {
                        output.TargetPosition = inputSnapshot.ActualPosition;
                        _target = inputSnapshot.ActualPosition;
                        pendingStopDecision =
                            ApplySharedStopDecision(
                            sw,
                            inputSnapshot.ErrorCode,
                            inputSnapshot.ModeDisplay,
                            generation,
                            now,
                            ref output);
                        hasPendingStopDecision = true;
                        return;
                    }
                }

                if (requireOp && !_enableRequested &&
                    (IsFault(sw) || inputSnapshot.ErrorCode != 0) &&
                    !IsLeftoverCommunicationFault())
                {
                    LatchSafety(SafetyReason.DriveFault);
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    _target = inputSnapshot.ActualPosition;
                    pendingStopDecision =
                        ApplySharedStopDecision(
                        sw,
                        inputSnapshot.ErrorCode,
                        inputSnapshot.ModeDisplay,
                        generation,
                        now,
                        ref output);
                    hasPendingStopDecision = true;
                    return;
                }

                if (Volatile.Read(ref _normalStopRequested) != 0)
                {
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    _target = inputSnapshot.ActualPosition;
                    pendingStopDecision =
                        ApplySharedStopDecision(
                        sw,
                        inputSnapshot.ErrorCode,
                        inputSnapshot.ModeDisplay,
                        generation,
                        now,
                        ref output);
                    hasPendingStopDecision = true;
                    return;
                }

                ushort command = _enableRequested
                    ? (ushort)Volatile.Read(ref _requestedControlCommand)
                    : (ushort)0x06;
                output.ControlWord = command;
                int enableGeneration = Volatile.Read(ref _enableCommandGeneration);
                if (_enableRequested && enableGeneration != 0 &&
                    command == (ushort)Volatile.Read(ref _requestedControlCommand))
                {
                    pendingEnableGeneration = enableGeneration;
                    pendingEnablePdoGeneration = generation;
                }
                RecordDs402Transition(command, sw, inputSnapshot.ErrorCode, inputSnapshot.ModeDisplay);
                // PDO 周期回调禁止打日志/文件 IO，否则周期抖动变大。CiA 402 态由界面标签展示。
                if (!IsOperationEnabled(sw))
                {
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    _target = inputSnapshot.ActualPosition;
                    return;
                }

                if (inputSnapshot.ModeDisplay != 8)
                {
                    output.Mode = 8;
                    if (_motionRequested || _sessionActive)
                    {
                        AdvanceTrajectory(
                            inputSnapshot.ActualPosition, now, generation);
                        output.TargetPosition = _target;
                        _lastTarget = _target;
                        return;
                    }
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    _target = inputSnapshot.ActualPosition;
                    return;
                }

                int requestToken = Volatile.Read(ref _startRequestToken);
                if (requestToken != 0 && Volatile.Read(ref _startPreparedToken) != requestToken)
                {
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    _target = inputSnapshot.ActualPosition;
                    if (Volatile.Read(ref _healthGate) != 0)
                    {
                        if (++_startHealthyCycles >= START_HEALTHY_NOTIFICATIONS)
                        {
                            Volatile.Write(ref _startPreparedToken, requestToken);
                            Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.StartPrepared);
                        }
                    }
                    else _startHealthyCycles = 0;
                    return;
                }

                if (requestToken != 0 && Volatile.Read(ref _startCommitToken) == requestToken && !_sessionActive)
                {
                    // commit 必须再次取最新 actual，此处统一重建轨迹、标准点、段/圈状态。
                    RebaseForStart(inputSnapshot.ActualPosition, now);
                    _sessionActive = true;
                    _motionRequested = true;
                    Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.Running);
                    Volatile.Write(ref _startRunningToken, requestToken);
                    // commit 只消费一次，防止停机/复位后旧 token 自动复跑。
                    Volatile.Write(ref _startCommitToken, 0);
                    Volatile.Write(ref _startRequestToken, 0);
                }

                if (!_motionRequested)
                {
                    output.TargetPosition = _target;
                    return;
                }

                // CLR 托管通知的延迟/合并估计只用于诊断，绝不写安全闩、切换 Disable Voltage、
                // 清除使能请求或改变轨迹推进决策；真实安全动作仅由驱动故障和总线健康门触发。
                pendingQuarterTurnTargetWrite = AdvanceTrajectory(
                    inputSnapshot.ActualPosition, now, generation);
                if (pendingQuarterTurnTargetWrite)
                {
                    pendingQuarterTurnTargetPdoGeneration = generation;
                    pendingQuarterTurnActualPosition =
                        inputSnapshot.ActualPosition;
                    pendingQuarterTurnSettleDeadline =
                        CreateAbsoluteDeadlineAt(
                            now,
                            QUARTER_TURN_SETTLE_TIMEOUT_MS,
                            Stopwatch.Frequency);
                }
                output.TargetPosition = _target;
                _lastTarget = _target;
                }
                finally
                {
                    if (_enableRequested && !Volatile.Read(ref _faultResetRequested))
                    {
                        ushort hold = (ushort)Volatile.Read(ref _requestedControlCommand);
                        if (hold != 0)
                            output.ControlWord = hold;
                    }
                    bool samePublished =
                        Volatile.Read(ref _requireOperational) == 0 &&
                        !_enableRequested &&
                        !Volatile.Read(ref _faultResetRequested) &&
                        Volatile.Read(ref _lastPublishedRxValid) != 0 &&
                        output.ControlWord == _lastPublishedRx.ControlWord &&
                        output.Mode == _lastPublishedRx.Mode &&
                        output.TargetPosition == _lastPublishedRx.TargetPosition &&
                        output.TouchProbeFunction == _lastPublishedRx.TouchProbeFunction;
                    bool outputWritten;
                    if (samePublished)
                        outputWritten = true;
                    else
                    {
                        outputWritten = TryWriteOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output);
                        if (outputWritten)
                        {
                            _lastPublishedRx = output;
                            Volatile.Write(ref _lastPublishedRxValid, 1);
                        }
                    }
                    if (!outputWritten)
                    {
                        ResetLivePdoAuthorization();
                        if (Volatile.Read(ref _requireOperational) != 0 &&
                            !_enableRequested && !_faultResetRequested)
                        {
                            Interlocked.Exchange(ref _failSafeWriteFailed, 1);
                            LatchSafety(SafetyReason.WkcInvalid);
                        }
                    }
                    else
                    {
                        if (pendingFaultResetResult != 0)
                        {
                            Thread.MemoryBarrier();
                            Volatile.Write(
                                ref _faultResetResult,
                                pendingFaultResetResult);
                            if (pendingFaultResetResult == 2)
                                Volatile.Write(ref _faultResetRequested, false);
                        }
                        if (pendingEnableGeneration != 0)
                        {
                            Thread.MemoryBarrier();
                            Volatile.Write(
                                ref _enableCommandAcknowledgedGeneration,
                                pendingEnableGeneration);
                            Volatile.Write(
                                ref _enableCommandAcknowledgedPdoGeneration,
                                pendingEnablePdoGeneration);
                        }
                        if (hasPendingStopDecision)
                            _teardownOwner
                                .ConfirmStopWrite(
                                    pendingStopDecision,
                                    generation);
                        if (pendingQuarterTurnTargetWrite &&
                            Volatile.Read(ref _safetyLatch) == 0 &&
                            Volatile.Read(ref _quarterTurnTargetWriteGeneration) == 0)
                        {
                            Volatile.Write(
                                ref _quarterTurnPreviousActualPosition,
                                pendingQuarterTurnActualPosition);
                            Volatile.Write(
                                ref _quarterTurnPreviousSampleGeneration,
                                pendingQuarterTurnTargetPdoGeneration);
                            Volatile.Write(
                                ref _quarterTurnStableGenerationCount,
                                0);
                            Volatile.Write(
                                ref _quarterTurnSettleDeadline,
                                pendingQuarterTurnSettleDeadline);
                            Thread.MemoryBarrier();
                            Volatile.Write(
                                ref _quarterTurnTargetWriteGeneration,
                                pendingQuarterTurnTargetPdoGeneration);
                        }
                        if (_teardownOwner.StopAcknowledged &&
                            _teardownOwner.StopEvidenceComplete &&
                            (SafetyReason)Volatile.Read(ref _safetyReason) == SafetyReason.UserSafeStop)
                        {
                            _enableRequested = false;
                            Interlocked.Exchange(
                                ref _controlPhase,
                                (int)ControlPhase.Disabled);
                            if (Volatile.Read(ref _normalStopRequested) != 0)
                            {
                                Volatile.Write(ref _normalStopRequested, 0);
                                Volatile.Write(ref _normalStopAcknowledged, 1);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // catch 的第一个动作是原子闩锁；二次尝试写入安全 PDO。
                LatchSafety(SafetyReason.CallbackException);
                Volatile.Write(ref _callbackExceptionMasterIndex, masterIndex);
                Interlocked.CompareExchange(ref _callbackException, ex, null);
                try
                {
                    DarraEtherCAT m = _master;
                    if (m != null && Volatile.Read(ref _pdoIoReady) != 0)
                    {
                        DarraEtherCAT.Slave slave = m.Slaves[SLAVE_INDEX];
                        HcfaTxPdo input;
                        HcfaRxPdo output;
                        if (TryCopyInputPdo(slave, out input) &&
                            TryCopyOutputPdo(slave, out output))
                        {
                            output.TargetPosition = input.ActualPosition;
                            _teardownOwner.RequestStop();
                            output.ControlWord =
                                _teardownOwner
                                    .CurrentStopControlWord;
                            output.Mode = 8;
                            if (!TryWriteOutputPdo(slave, ref output))
                                Interlocked.Exchange(
                                    ref _failSafeWriteFailed, 1);
                        }
                        else
                            Interlocked.Exchange(ref _failSafeWriteFailed, 1);
                    }
                }
                catch (Exception failSafeEx)
                {
                    Interlocked.CompareExchange(ref _callbackFailSafeException, failSafeEx, null);
                    Interlocked.Exchange(ref _failSafeWriteFailed, 1);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _pdoCallbackActive);
                Interlocked.Decrement(ref _callbackInFlight);
            }
        }

        private void RecordDs402Transition(ushort controlWord, ushort statusWord, ushort errorCode, sbyte mode)
        {
            // PDO 热路径只写预分配标量环；日志格式化由 UI 线程完成。
            if (_ds402LastControlWord == controlWord && _ds402LastStatusWord == statusWord)
                return;
            _ds402LastControlWord = controlWord;
            _ds402LastStatusWord = statusWord;
            int sequence = ++_ds402TraceWriteSequence;
            int slot = sequence % DS402_TRACE_CAPACITY;
            _ds402TraceControlWords[slot] = controlWord;
            _ds402TraceStatusWords[slot] = statusWord;
            _ds402TraceErrorCodes[slot] = errorCode;
            _ds402TraceModes[slot] = mode;
            _ds402TraceTimestamps[slot] = Stopwatch.GetTimestamp();
            Thread.MemoryBarrier();
            Volatile.Write(ref _ds402TracePublishedSequence, sequence);
        }

        private void OnFailureCleanupPdoCycle(ushort masterIndex)
        {
            Interlocked.Increment(ref _callbackInFlight);
            try
            {
                if (Volatile.Read(ref _pdoIoReady) == 0)
                    return;
                DarraEtherCAT owner =
                    _teardownOwner.BoundOwner;
                if (owner == null || owner.MasterNumber != masterIndex) return;
                PdoConsistentReader cycleReader =
                    _teardownOwner.ContextOwner as
                        PdoConsistentReader;
                if (cycleReader == null) return;
                DarraEtherCAT.Slave slave = owner.Slaves[SLAVE_INDEX];
                ulong generationBefore =
                    cycleReader.CycleCount;
                Thread.MemoryBarrier();
                HcfaTxPdo input;
                HcfaRxPdo output;
                if (!TryCopyInputPdo(
                        slave,
                        _cycleInputPdoBuffer,
                        out input) ||
                    !TryCopyOutputPdo(
                        slave,
                        _cycleOutputPdoBuffer,
                        out output))
                {
                    _teardownOwner.RequestStop();
                    return;
                }
                Thread.MemoryBarrier();
                ulong generationAfter =
                    cycleReader.CycleCount;
                if (generationBefore == 0 ||
                    generationBefore != generationAfter)
                    return;
                long generation =
                    unchecked((long)generationAfter);
                EtherCatStopCycleDecision decision =
                    _teardownOwner.EvaluateStop(
                        input.StatusWord,
                        generation,
                        Stopwatch.GetTimestamp());
                output.ControlWord =
                    decision.ControlWord;
                output.Mode = 8;
                output.TargetPosition = input.ActualPosition;
                if (TryWriteOutputPdo(
                        slave,
                        _cycleOutputPdoBuffer,
                        ref output))
                    _teardownOwner.ConfirmStopWrite(
                        decision,
                        generation);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _callbackException, ex, null);
            }
            finally
            {
                Interlocked.Decrement(ref _callbackInFlight);
            }
        }

        private EtherCatStopCycleDecision
            ApplySharedStopDecision(
            ushort statusWord,
            ushort errorCode,
            sbyte modeDisplay,
            long pdoGeneration,
            long now,
            ref HcfaRxPdo output)
        {
            if (!_teardownOwner.RequestStop())
                Interlocked.Exchange(
                    ref _completionReason,
                    (int)CompletionReason.None);
            EtherCatStopCycleDecision decision =
                _teardownOwner.EvaluateStop(
                    statusWord,
                    pdoGeneration,
                    now);
            output.ControlWord =
                decision.ControlWord;
            Interlocked.Exchange(
                ref _controlPhase,
                (int)ControlPhase.DisableVoltage);
            RecordDs402Transition(
                output.ControlWord,
                statusWord,
                errorCode,
                modeDisplay);
            return decision;
        }

        private void ResetQuarterTurnClosureEvidence()
        {
            Volatile.Write(
                ref _quarterTurnTargetWriteGeneration,
                0);
            Volatile.Write(
                ref _quarterTurnPreviousSampleGeneration,
                0);
            Volatile.Write(
                ref _quarterTurnPreviousActualPosition,
                0);
            Volatile.Write(
                ref _quarterTurnStableGenerationCount,
                0);
            Volatile.Write(ref _quarterTurnSettleDeadline, 0);
            Volatile.Write(ref _quarterTurnClosurePdoGeneration, 0);
            Volatile.Write(
                ref _quarterTurnClosureActualPosition,
                0);
            Volatile.Write(
                ref _quarterTurnClosureTargetPosition,
                0);
        }

        private bool IsQuarterTurnClosureEvidenceComplete()
        {
            int ppr = _ppr;
            int expectedDelta;
            if (!TryComputeQuarterTurnDelta(
                    ppr, out expectedDelta))
                return false;
            int target =
                Volatile.Read(
                    ref _quarterTurnClosureTargetPosition);
            int actual =
                Volatile.Read(
                    ref _quarterTurnClosureActualPosition);
            long targetWrite =
                Volatile.Read(
                    ref _quarterTurnTargetWriteGeneration);
            long closureGeneration =
                Volatile.Read(
                    ref _quarterTurnClosurePdoGeneration);
            return IsQuarterTurnClosureEvidenceComplete(
                _origin,
                expectedDelta,
                target,
                actual,
                targetWrite,
                closureGeneration,
                Volatile.Read(
                    ref _quarterTurnStableGenerationCount));
        }

        private static bool IsQuarterTurnClosureEvidenceComplete(
            int origin,
            int expectedDelta,
            int target,
            int actual,
            long targetWriteGeneration,
            long closureGeneration,
            int stableGenerationCount)
        {
            return (long)target ==
                    (long)origin + expectedDelta &&
                closureGeneration > targetWriteGeneration &&
                targetWriteGeneration > 0 &&
                stableGenerationCount >=
                    QUARTER_TURN_STABLE_GENERATIONS &&
                Math.Abs((long)actual - target) <=
                    QUARTER_TURN_POSITION_TOLERANCE_PULSES;
        }

        private static bool TryComputeQuarterTurnDelta(
            int ppr,
            out int quarterTurnPulses)
        {
            quarterTurnPulses = 0;
            if (ppr <= 0 || ppr % SEGMENTS_PER_TURN != 0)
                return false;
            quarterTurnPulses = ppr / SEGMENTS_PER_TURN;
            return quarterTurnPulses > 0;
        }

        private static int EvaluateQuarterTurnStableGeneration(
            int actual,
            int target,
            long generation,
            long previousGeneration,
            int previousActual,
            int priorStableGenerations)
        {
            bool consecutive =
                generation > 0 &&
                previousGeneration > 0 &&
                generation == previousGeneration + 1;
            long positionError = Math.Abs((long)actual - target);
            long generationDelta =
                Math.Abs((long)actual - previousActual);
            if (!consecutive ||
                positionError >
                    QUARTER_TURN_POSITION_TOLERANCE_PULSES ||
                generationDelta >
                    QUARTER_TURN_MAX_STABLE_DELTA_PULSES)
                return 0;
            return priorStableGenerations == int.MaxValue
                ? int.MaxValue
                : priorStableGenerations + 1;
        }

        // CSP：每周期把 0x607A 写成节拍器给出的目标，用 0x6064 核对。不要把阶跃改快，过快会 0x7500。
        private bool AdvanceTrajectory(
            int actual,
            long now,
            long pdoGeneration)
        {
            int ppr = _ppr;
            int quarter;
            if (!TryComputeQuarterTurnDelta(ppr, out quarter))
            {
                LatchSafety(SafetyReason.PositionClosureFailed);
                return false;
            }
            bool inMove;
            long which;
            int commanded = PdoQuarterStep.Next(
                ref _guiMotionStepper,
                _origin,
                quarter,
                now,
                Stopwatch.Frequency,
                out inMove,
                out which);
            long envelopeLow =
                (long)_origin - (long)_maxDriftTurns * ppr;
            long envelopeHigh =
                (long)_origin +
                ((long)_maxDriftTurns + which + 2L) * ppr;
            if (commanded < envelopeLow || commanded > envelopeHigh)
            {
                LatchSafety(SafetyReason.TimingInvalid);
                return false;
            }
            _direction = 1;
            _segmentNumber = which > int.MaxValue ? int.MaxValue : (int)which;
            _segmentTarget = commanded;
            _target = commanded;
            _holdCurrentError = Math.Abs((long)actual - commanded);
            if (Math.Abs((long)actual - _guiMotionLastActual) > 32)
            {
                _guiMotionLastActual = actual;
                _guiMotionLastMoveTicks = now;
            }
            return false;
        }

        private void RequestQuarterTurnCompletion(int actual, long now)
        {
            if (Volatile.Read(ref _safetyLatch) != 0) return;
            if (Interlocked.CompareExchange(
                    ref _completionReason,
                    (int)CompletionReason.QuarterTurnCompleted,
                    (int)CompletionReason.None) != (int)CompletionReason.None)
                return;
            _target = actual;
            _lastTarget = actual;
            Volatile.Write(ref _sessionEndTimestamp, now);
            _motionRequested = false;
            _sessionActive = false;
            InvalidateStartHandshake();
        }

        private void FreezeCompletedSegment(int actual, long now, int ppr)
        {
            _segmentNotificationStep = 0;
            _segmentStart = _segmentTarget;
            _target = _segmentTarget;
            _segmentNumber++;
            _completedSegment = _segmentNumber;
            _holdPeakToPeak = (_holdMin == int.MaxValue || _holdMax == int.MinValue) ? 0 : _holdMax - _holdMin;
            _arrivalUs = _arrivalTimestamp == 0 || _holdStartTimestamp == 0
                ? -1
                : (int)Math.Min(int.MaxValue, TicksToUs(_arrivalTimestamp - _holdStartTimestamp));
            long segmentActualUs = TicksToUs(now - _segmentStartTimestamp);
            TimingSnapshot jitterSnapshot;
            TimingSnapshot holdSnapshot;
            _jitterWindow.TryRead(out jitterSnapshot);
            _holdWindow.TryRead(out holdSnapshot);
            CompletionSnapshot completion = default(CompletionSnapshot);
            completion.Segment = _segmentNumber;
            completion.Turn = _turnNumber;
            completion.Direction = _direction;
            completion.Target = _segmentTarget;
            completion.Actual = actual;
            completion.Error = actual - _segmentTarget;
            completion.HoldPeakToPeak = _holdPeakToPeak;
            completion.ArrivalUs = _arrivalUs;
            completion.SegmentActualUs = segmentActualUs;
            completion.SegmentDeviationUs = segmentActualUs - 500000;
            completion.JitterMaximumUs = jitterSnapshot.Maximum;
            completion.HoldMaximumPulse = holdSnapshot.Maximum;
            completion.MissedCycles = Interlocked.Read(ref _managedMergeEstimate);
            completion.LateCycles = Interlocked.Read(ref _managedLateNotifications);
            completion.DcDifferenceNs = Volatile.Read(ref _healthDcDifferenceNs);
            completion.WkcActual = _healthWkcActual;
            completion.WkcExpected = _healthWkcExpected;
            completion.FrameLoss = Interlocked.Read(ref _frameLossTotal);
            if ((_segmentNumber % SEGMENTS_PER_TURN) == 0)
            {
                _turnNumber++;
                _completedTurn = _turnNumber;
                _standardPhaseError = (int)((long)actual - ((long)_turnStart + (long)_direction * ppr));
                completion.Turn = _turnNumber;
                completion.CircleActualUs = TicksToUs(now - _circleStartTimestamp);
                completion.CircleDeviationUs = completion.CircleActualUs - 2000000;
            }
            _completionQueue.TryEnqueue(ref completion);
        }

        private static long TicksToUs(long ticks) { return ticks * 1000000L / Stopwatch.Frequency; }

        private static int NormalizePhase(long value, int ppr)
        {
            long phase = value % ppr;
            if (phase > ppr / 2) phase -= ppr;
            if (phase < -ppr / 2) phase += ppr;
            return (int)phase;
        }

        private void LatchSafety(SafetyReason reason)
        {
            if (reason != SafetyReason.UserSafeStop && _enableRequested)
            {
                Log("使能保持中忽略安全闩：" + reason);
                return;
            }
            long now = Stopwatch.GetTimestamp();
            // 任一安全故障都使此前累计的 100/40 周期授权失效，恢复后必须从新 PDO 世代重新建立证据。
            ResetLivePdoAuthorization();
            // 第一个根因永不被后续派生故障覆盖，便于事后追溯。
            Interlocked.Increment(ref _faultGeneration);
            int previous = Interlocked.CompareExchange(ref _safetyLatch, 1, 0);
            if (previous == 0)
            {
                if (_sessionActive) Volatile.Write(ref _sessionEndTimestamp, now);
                Interlocked.Exchange(ref _safetyReason, (int)reason);
                InvalidateStartHandshake();
            }
            _motionRequested = false;
            _sessionActive = false;
            _enableRequested = false;
            Volatile.Write(ref _normalStopRequested, 0);
            Volatile.Write(ref _normalStopAcknowledged, 0);
            Interlocked.Exchange(ref _completionReason, (int)CompletionReason.None);
            Volatile.Write(ref _completionReported, 0);
            _teardownOwner.RequestStop();
        }

        private void InvalidateStartHandshake()
        {
            Volatile.Write(ref _startRequestToken, 0);
            Volatile.Write(ref _startPreparedToken, 0);
            Volatile.Write(ref _startCommitToken, 0);
            Volatile.Write(ref _startRunningToken, 0);
            _startHealthyCycles = 0;
        }

        private void ResetLivePdoAuthorization()
        {
            Volatile.Write(ref _transportHealthGate, 0);
            Volatile.Write(ref _healthGate, 0);
            Volatile.Write(ref _healthTimestamp, 0);
            Volatile.Write(ref _livePdoGeneration, 0);
            Volatile.Write(ref _enableHealthyCycles, 0);
            Volatile.Write(ref _enableGateOriginSet, 0);
            Volatile.Write(ref _enableCommandAcknowledgedPdoGeneration, 0);
            _startHealthyCycles = 0;
        }

        private bool IsBusStateAcceptable(EcState state)
        {
            byte raw = (byte)state;
            if ((raw & (byte)EcState.Error) != 0)
                return false;
            byte al = (byte)(raw & 0x0F);
            if (Volatile.Read(ref _requireOperational) != 0)
                return al == (byte)EcState.OP;
            return al == (byte)EcState.PreOp || al == (byte)EcState.SafeOp || al == (byte)EcState.OP;
        }

        private bool IsTransportHealthValid()
        {
            long timestamp = Volatile.Read(ref _healthTimestamp);
            long age = Stopwatch.GetTimestamp() - timestamp;
            long maxAge = Stopwatch.Frequency * ENABLE_CYCLE_MAX_GAP_MS / 1000;
            return _master != null && timestamp != 0 && Volatile.Read(ref _transportHealthGate) != 0 &&
                Volatile.Read(ref _livePdoGeneration) > 0 && age >= 0 && age <= maxAge;
        }

        private bool IsSnapshotExactSafeOp()
        {
            GuiDiagnosticSnapshot snapshot = Volatile.Read(ref _diagnosticSnapshot);
            if (snapshot == null || snapshot.MasterState != EcState.SafeOp ||
                snapshot.SlaveState != EcState.SafeOp)
                return false;
            long age = Stopwatch.GetTimestamp() - snapshot.TimestampTicks;
            return age >= 0 && age <= Stopwatch.Frequency * HEALTH_SAMPLE_MAX_AGE_MS / 1000;
        }

        // DENI 必须与实机一致（网卡、从站映射、周期、PDO 布局）。错文件会出现尺寸不符、进不了 SafeOp 或 0x7500。
        private static bool TryResolveGuiDeni(
            string configuredPath,
            bool allowDcEnabled,
            out string path,
            out string nicName,
            out string error)
        {
            path = configuredPath;
            nicName = null;
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    error = "缺少已预检的 DENI 配置文件 " + (path ?? "<null>");
                    return false;
                }
                DeniFacts facts = HilRunner.ParseDeniStrict(path, allowDcEnabled);
                HilRunner.VerifyDeniContract(facts, allowDcEnabled);
                DarraEtherCAT.NetworkInfo verifiedNic;
                string nicEvidence;
                if (!HilRunner.TryVerifyDeniNicBinding(facts, null, out verifiedNic, out nicEvidence))
                {
                    error = "DENI 指定的网卡在本机找不到：" + nicEvidence;
                    return false;
                }
                nicName = facts.InterfaceName;
                path = Path.GetFullPath(path);
                return true;
            }
            catch (Exception ex)
            {
                error = FormatException("TryResolveGuiDeni", "path=" + path, ex);
                return false;
            }
        }

        /// <summary>
        /// 开源演示选网卡：先按 DENI 里的 MAC 柔性匹配，对不上就用当前已连接的物理网口。
        /// 不要求友好名、GUID 与 DENI 一致（重装驱动后这两项常变）。
        /// </summary>
        private static bool TryListSampleNics(
            string deniPath,
            System.Collections.Generic.List<string> nicNames,
            out string evidence)
        {
            nicNames.Clear();
            evidence = "";
            var hints = new System.Collections.Generic.List<string>();
            try
            {
                if (!string.IsNullOrWhiteSpace(deniPath) && File.Exists(deniPath))
                {
                    string text = File.ReadAllText(deniPath, Encoding.UTF8);
                    CollectMacHints(text, hints);
                    if (hints.Count == 0)
                    {
                        text = File.ReadAllText(deniPath, Encoding.Unicode);
                        CollectMacHints(text, hints);
                    }
                }
            }
            catch (Exception ex)
            {
                evidence = "读 DENI MAC 失败，改用本机全部物理网口: " + ex.Message;
            }

            NetworkInterface[] nics;
            try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (Exception ex)
            {
                evidence = "枚举网卡失败: " + ex.Message;
                return false;
            }

            var macHits = new System.Collections.Generic.List<NetworkInterface>();
            var ups = new System.Collections.Generic.List<NetworkInterface>();
            var rest = new System.Collections.Generic.List<NetworkInterface>();
            foreach (NetworkInterface nic in nics)
            {
                if (!IsSamplePhysicalEthernet(nic))
                    continue;
                string mac = NormalizeMac(nic.GetPhysicalAddress().ToString());
                bool hit = false;
                if (mac.Length == 12)
                {
                    foreach (string hint in hints)
                    {
                        if (string.Equals(mac, hint, StringComparison.OrdinalIgnoreCase))
                        {
                            macHits.Add(nic);
                            hit = true;
                            break;
                        }
                    }
                }
                if (hit)
                    continue;
                if (nic.OperationalStatus == OperationalStatus.Up)
                    ups.Add(nic);
                else
                    rest.Add(nic);
            }

            var ordered = new System.Collections.Generic.List<NetworkInterface>();
            ordered.AddRange(macHits);
            ordered.AddRange(ups);
            ordered.AddRange(rest);
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var log = new System.Text.StringBuilder();
            foreach (NetworkInterface nic in ordered)
            {
                string guid = (nic.Id ?? "").Trim('{', '}');
                if (string.IsNullOrWhiteSpace(guid))
                    continue;
                string pcap = "\\Device\\NPF_{" + guid + "}";
                if (!seen.Add(pcap))
                    continue;
                nicNames.Add(pcap);
                if (log.Length > 0)
                    log.Append(" | ");
                log.Append(nic.Name).Append(' ').Append(nic.GetPhysicalAddress())
                    .Append(' ').Append(nic.OperationalStatus);
            }
            if (nicNames.Count == 0)
            {
                evidence = "本机没有可用的物理以太网卡。";
                return false;
            }
            evidence = "候选 " + nicNames.Count + " 张: " + log;
            return true;
        }

        static void CollectMacHints(string text, System.Collections.Generic.List<string> hints)
        {
            if (string.IsNullOrEmpty(text))
                return;
            AddHint(hints, ExtractXmlText(text, "InterfaceMAC"));
            AddHint(hints, ExtractXmlText(text, "Source"));
        }

        static void AddHint(System.Collections.Generic.List<string> hints, string raw)
        {
            string mac = NormalizeMac(raw);
            if (mac.Length == 12 && !hints.Contains(mac))
                hints.Add(mac);
        }

        static string ExtractXmlText(string xml, string tag)
        {
            string needle = tag + ">";
            int i = xml.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (i < 0)
                return "";
            int lt = xml.LastIndexOf('<', i);
            if (lt < 0)
                return "";
            int start = i + needle.Length;
            int end = xml.IndexOf('<', start);
            if (end <= start)
                return "";
            return xml.Substring(start, end - start).Trim();
        }

        static bool IsSamplePhysicalEthernet(NetworkInterface nic)
        {
            if (nic == null || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                return false;
            if (nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet)
                return false;
            string n = (nic.Name ?? "") + " " + (nic.Description ?? "");
            if (n.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("TAP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("WLAN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Wi-Fi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Wireless", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Mihomo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                n.IndexOf("Hyper-V", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return true;
        }

        private static string NormalizeMac(string value)
        {
            return (value ?? string.Empty).Replace(":", string.Empty).Replace("-", string.Empty)
                .Replace(".", string.Empty).Trim().ToUpperInvariant();
        }

        private void CaptureDriveDiagnostics(DarraEtherCAT.Slave slave, string stage)
        {
            Log(string.Format(
                "CaptureDriveDiagnostics stage={0} EMCY count={1} code=0x{2:X4} register=0x{3:X2}",
                stage, Interlocked.Read(ref _emergencyEventCount),
                Volatile.Read(ref _lastEmergencyCode), Volatile.Read(ref _lastEmergencyRegister)));
            if (slave == null)
            {
                Log("CaptureDriveDiagnostics stage=" + stage + " slave=<null>");
                return;
            }
            if (slave.CoE == null)
            {
                Log("CaptureDriveDiagnostics stage=" + stage + " slave.CoE=<null>");
                return;
            }

            byte[] historyCountData;
            Log(ReadSdoDiagnostic(slave, 0x603F, 0x00, stage, out _));
            Log(ReadSdoDiagnostic(slave, 0x1001, 0x00, stage, out _));
            Log(ReadSdoDiagnostic(slave, 0x60FD, 0x00, stage, out _));
            Log(ReadSdoDiagnostic(slave, 0x6079, 0x00, stage, out _));
            Log(ReadSdoDiagnostic(slave, 0x1003, 0x00, stage, out historyCountData));

            int historyCount = historyCountData != null && historyCountData.Length > 0
                ? Math.Min((int)historyCountData[0], 8)
                : 0;
            for (byte subIndex = 1; subIndex <= historyCount; subIndex++)
                Log(ReadSdoDiagnostic(slave, 0x1003, subIndex, stage, out _));

            Log("CaptureDriveDiagnostics stage=" + stage +
                " 0x1003 为空也不能否定 Err.040；该错误可能不写入历史。");
            CaptureHcfaEnablePreflight(
                slave,
                stage + ".AuxiliaryEvidence");
        }

        private HcfaEnablePreflightResult
            CaptureHcfaEnablePreflight(
                DarraEtherCAT.Slave slave,
                string stage,
                ushort allowedDs402Status = 0)
        {
            HcfaEnablePreflightResult result =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        new HcfaSlaveReadOnlyObjectSource(
                            slave),
                        stage,
                        allowedDs402Status);
            foreach (string line
                in result.EvidenceLines)
                Log("HCFA_ENABLE_PREFLIGHT " +
                    line);
            Log(
                "HCFA_ENABLE_PREFLIGHT_RESULT " +
                result.Summary +
                " isErr040=" +
                result.IsErr040 +
                " legacyMutation=" +
                result.LegacyConfigurationSuspected +
                " failure=" +
                (result.Passed
                    ? "<none>"
                    : result.Failure));
            return result;
        }

        private async Task<HcfaEnablePreflightResult>
            CaptureHcfaEnablePreflightAsync(
                string stage,
                ushort allowedDs402Status)
        {
            DarraEtherCAT master =
                _master;
            if (master == null)
                throw new InvalidOperationException(
                    "HCFA 使能预检时 master=<null>。");
            HcfaEnablePreflightResult result =
                null;
            await Task.Run(() =>
                HilRunner.ExecuteUnderMasterSdkGate(
                    () =>
                    {
                        if (!ReferenceEquals(
                                master,
                                _master) ||
                            master.SlaveCount <=
                                SLAVE_INDEX)
                            throw new InvalidOperationException(
                                "HCFA 使能预检期间 master/slave owner 已变化。");
                        result =
                            CaptureHcfaEnablePreflight(
                                master.Slaves[
                                    SLAVE_INDEX],
                                stage,
                                allowedDs402Status);
                    }));
            if (result == null)
                throw new InvalidOperationException(
                    "HCFA 使能预检未返回结果。");
            return result;
        }

        private async Task<bool>
            RequireHcfaEnablePreflightBeforeCommandAsync(
                ushort command)
        {
            HcfaEnablePreflightResult result =
                await CaptureHcfaEnablePreflightAsync(
                    "Gui.Before6040_0x" +
                    command.ToString("X4"),
                    command == 0x0F
                        ? (ushort)0x0023
                        : (ushort)0);
            if (result.Passed)
                return true;
            await FailGuiDs402StageAsync(
                "HcfaEnablePreflight",
                command,
                result.Failure);
            ShowUiError(
                result.Failure,
                result.IsErr040
                    ? "HCFA Err.040 使能冲突"
                    : "HCFA 只读使能预检阻断");
            return false;
        }

        private static string ReadSdoDiagnostic(DarraEtherCAT.Slave slave, ushort index, byte subIndex,
            string stage, out byte[] data)
        {
            data = null;
            try
            {
                slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                data = result.Data;
                return string.Format(
                    "CaptureDriveDiagnostics stage={0} object=0x{1:X4}:{2:X2} ok={3} abort=0x{4:X8} wkc={5}/{6} data={7}",
                    stage, index, subIndex, result.Ok, result.AbortCode, result.Wkc, result.ExpectedWkc,
                    result.Data == null ? "<null>" : BitConverter.ToString(result.Data).Replace("-", string.Empty));
            }
            catch (Exception ex)
            {
                return FormatException("ReadSdoDiagnostic",
                    string.Format("stage={0} object=0x{1:X4}:{2:X2}", stage, index, subIndex), ex);
            }
        }

        private void UpdateEnableNoMotionGate(HcfaTxPdo input, long now)
        {
            long previous = Interlocked.Exchange(ref _enableLastCycleTimestamp, now);
            bool cycleFresh = previous != 0 && now >= previous &&
                now - previous <= Stopwatch.Frequency * ENABLE_CYCLE_MAX_GAP_MS / 1000;
            bool instantHealthy = Volatile.Read(ref _safetyLatch) == 0 &&
                !IsFault(input.StatusWord) &&
                input.ErrorCode == 0;

            if (_enableRequested)
            {
                // 使能/保持 0x0F 时编码器跳几个脉冲是正常的（合闸扭矩）。
                // 10 脉冲门会在 0x0F 刚上去就把 6040 写成 0，随后租约饿死 → SM WD 掉 OP。
                // 点「开始测试」后由轨迹/到位门负责，绝不能用使能原点把 QTR 拆掉。
                return;
            }

            if (!cycleFresh || !instantHealthy || !IsPreEnableDs402State(input.StatusWord))
            {
                Volatile.Write(ref _enableGateOriginSet, 0);
                Volatile.Write(ref _enableHealthyCycles, 0);
                return;
            }

            if (Volatile.Read(ref _enableGateOriginSet) == 0 ||
                input.ActualPosition != Volatile.Read(ref _enableGateOrigin))
            {
                Volatile.Write(ref _enableGateOrigin, input.ActualPosition);
                Volatile.Write(ref _enableGateOriginSet, 1);
                Volatile.Write(ref _enableHealthyCycles, 1);
                return;
            }

            int healthyCycles = Volatile.Read(ref _enableHealthyCycles);
            if (healthyCycles < ENABLE_NO_MOTION_GATE_CYCLES)
                Volatile.Write(ref _enableHealthyCycles, healthyCycles + 1);
        }

        // 仅使能路径调用。连接阶段必须已停在 SafeOp；禁止连接时直接进 OP。
        private async Task<bool> EnsureOperationalAsync()
        {
            if (Volatile.Read(ref _requireOperational) != 0)
                return true;
            DarraEtherCAT m = _master;
            if (m == null)
            {
                SetStatus("进 OP 失败：未连接。", Color.Firebrick);
                return false;
            }
            string error = null;
            bool ok = false;
            SetStatus("正在进入 OP…");
            Log("EnsureOperational: 调用 SetState(OP)");
            await Task.Run(() =>
            {
                ok = HilRunner.TransitionState(m, SLAVE_INDEX, EcState.OP,
                    text => Log("OP: " + text), out error);
            }).ConfigureAwait(true);
            if (!ok)
            {
                SetStatus("进 OP 失败：" + (error ?? "SetState"), Color.Firebrick);
                Log("进 OP 失败：" + (error ?? "SetState"));
                return false;
            }
            long wkcDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
            ushort expectedWkc = 0;
            ushort actualWkc = 0;
            int wkcStable = 0;
            while (Stopwatch.GetTimestamp() < wkcDeadline)
            {
                expectedWkc = DarraEtherCAT.GetGroupExpectedWKC(m.MasterNumber, 1);
                actualWkc = DarraEtherCAT.GetGroupActualWKC(m.MasterNumber, 1);
                if (expectedWkc != 0 && actualWkc == expectedWkc)
                {
                    wkcStable++;
                    if (wkcStable >= 10)
                        break;
                }
                else
                    wkcStable = 0;
                await Task.Delay(20).ConfigureAwait(true);
            }
            if (expectedWkc == 0 || actualWkc != expectedWkc || wkcStable < 10)
            {
                SetStatus("进 OP 后 WKC 未满：actual=" + actualWkc + " expected=" + expectedWkc, Color.Firebrick);
                Log("进 OP 后 WKC 未满，不打开总线门。actual=" + actualWkc + " expected=" + expectedWkc +
                    " stable=" + wkcStable);
                return false;
            }
            long dcDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;
            ushort dcActive = 0;
            bool inSync = false;
            ushort refClock = 0;
            string lastDcEvidence = "no-sample";
            while (Stopwatch.GetTimestamp() < dcDeadline)
            {
                try
                {
                    DarraEtherCAT.Slave opSlave = m.Slaves[SLAVE_INDEX];
                    dcActive = opSlave.DCActive;
                    int dcDiffNs;
                    bool dcMeasured;
                    string dcEvidence;
                    inSync = HilRunner.MeasureDcInSync(m, SLAVE_INDEX, 1000,
                        out dcDiffNs, out dcMeasured, out dcEvidence);
                    lastDcEvidence = dcEvidence;
                    refClock = m.ReferenceClockSlaveIndex;
                }
                catch (Exception ex)
                {
                    Log("DC 授权门采样失败：" + ex.GetType().Name + " " + ex.Message);
                }
                if (dcActive == 0x0300 && inSync && refClock != 0)
                    break;
                await Task.Delay(20).ConfigureAwait(true);
            }
            Log(string.Format(
                "DC 授权门：DCActive=0x{0:X4} inSync={1} refClock={2} WKC={3}/{4} {5}",
                dcActive, inSync ? 1 : 0, refClock, actualWkc, expectedWkc, lastDcEvidence));
            if (dcActive != 0x0300 || !inSync || refClock == 0)
            {
                SetStatus(string.Format(
                    "进 OP 后 DC SYNC0 未就绪：DCActive=0x{0:X4} inSync={1} refClock={2}",
                    dcActive, inSync ? 1 : 0, refClock), Color.Firebrick);
                Log("进 OP 后 DC SYNC0 未就绪，不打开总线门。要求 DCActive=0x0300 + inSync + 参考钟。");
                return false;
            }
            _dcInSync = inSync;
            Volatile.Write(ref _requireOperational, 1);
            Log("已进 OP。WKC=" + actualWkc + "/" + expectedWkc +
                " DCActive=0x0300。此后总线门要求 OP + 满 WKC + DC SYNC0。");
            return true;
        }

        // CiA 402 使能：先 SafeOp→OP（6040 保持 0x06 Shutdown），再 0x06 Shutdown → 0x07 Switch On → 0x0F Enable Operation。
        // 禁止跳过 SafeOp，禁止一次写 0x0F。使能完成前 607A 跟随 6064，不要推轨迹。
        private async Task EnableNoMotionAsync()
        {
            string block = DescribeEnableBlock();
            if (block != null)
            {
                Log("使能被拒：" + block);
                SetStatus("使能被拒：" + block, Color.Firebrick);
                return;
            }
            _enableButton.Enabled = false;
            Volatile.Write(ref _enableBusy, 1);
            int lockedPosition = Volatile.Read(ref _enableGateOriginSet) != 0
                ? Volatile.Read(ref _enableGateOrigin)
                : _actualPosition;
            Volatile.Write(ref _enableGateOrigin, lockedPosition);
            Volatile.Write(ref _enableGateOriginSet, 1);
            try
            {
                _enableRequested = true;
                // CSP 下禁止写 0x0000/0x001F：首拍直接给 Shutdown 0x06，后续 06→07→0F。
                Volatile.Write(ref _requestedControlCommand, 0x06);
                Thread.MemoryBarrier();
                Log("使能：先 SetState(OP)，SafeOp/进 OP 首拍保持 6040=0x06 Shutdown。");
                if (_master != null)
                {
                    uint wantNs = _configuredCycleNs < (uint)MIN_CYCLE_NS
                        ? (uint)DENI_CYCLE_NS
                        : _configuredCycleNs;
                    if (_master.LoopCycle != wantNs)
                    {
                        _master.LoopCycle = wantNs;
                        Log("使能前 LoopCycle=" + _master.LoopCycle + "ns（禁止 1ms）。");
                    }
                }
                if (!await EnsureOperationalAsync().ConfigureAwait(true))
                    return;
                Volatile.Write(ref _requestedControlCommand, 0x06);
                Thread.MemoryBarrier();
                block = DescribeEnableBlock();
                // 残留通讯故障 (0x7500/0xFF00/0xFF4D) 会让 DescribeEnableBlock 返回 null，
                // 但 6041 仍是 Fault —— 必须走故障复位，不能因 block==null 跳过 ResetSafetyAsync。
                if (IsFaultOrFaultReaction(_statusWord))
                {
                    Log("进 OP 后仍有 Fault，走故障复位。 " +
                        (block ?? ("残留通讯故障 603F=0x" + _errorCode.ToString("X4"))));
                    await ResetSafetyAsync().ConfigureAwait(true);
                    // ResetSafetyAsync 会清 _enableRequested，这里重新武装使能请求。
                    _enableRequested = true;
                    Volatile.Write(ref _requestedControlCommand, 0x06);
                    Thread.MemoryBarrier();
                    block = DescribeEnableBlock();
                    if (IsFaultOrFaultReaction(_statusWord))
                    {
                        string alarm = HcfaAlarmText.Format(
                            Volatile.Read(ref _vendorFault2115), _errorCode, _statusWord,
                            ParseDriveState(_statusWord));
                        SetStatus("故障复位后仍有 Fault，使能中止：" + (alarm ?? ""), Color.Firebrick);
                        Log("复位后仍 Fault，中止使能：6041=0x" + _statusWord.ToString("X4") +
                            " 603F=0x" + _errorCode.ToString("X4"));
                        return;
                    }
                }
                if (block != null)
                {
                    SetStatus("进 OP 后仍有报警，使能中止：" + block, Color.Firebrick);
                    return;
                }
                SetStatus("正在使能：6040=0x06 Shutdown…");
                _enableRequested = true;
                if (!await AwaitGuiDs402StageAsync(0x06, 0x004F, 0x0021, lockedPosition))
                    return;
                SetStatus("正在使能：6040=0x07 Switch On…");
                if (!await AwaitGuiDs402StageAsync(0x07, 0x006F, 0x0023, lockedPosition))
                    return;
                SetStatus("正在使能：6040=0x0F Enable Operation…");
                if (!await AwaitGuiDs402StageAsync(0x0F, 0x006F, 0x0027, lockedPosition))
                    return;
                Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.Ready);
                SetStatus(string.Format("已使能。点「开始测试」。位置={0}  6041=0x{1:X4}",
                    lockedPosition, _statusWord));
                Log(string.Format(
                    "使能完成：6041=0x{0:X4} 错误=0x{1:X4} 模式={2} 锁定位置={3}",
                    _statusWord, _errorCode, _modeDisplay, lockedPosition));
            }
            catch (Exception ex)
            {
                await FailGuiDs402StageAsync("EnableNoMotion", 0, ex.Message);
                SetStatus("使能失败：" + ex.Message, Color.Firebrick);
                Log(FormatException("EnableNoMotionAsync", "lockedPosition=" + lockedPosition, ex));
            }
            finally
            {
                Volatile.Write(ref _enableBusy, 0);
                SetUiConnected(_master != null);
            }
        }

        private async Task<bool> AwaitGuiDs402StageAsync(
            ushort command,
            ushort mask,
            ushort expected,
            int lockedPosition)
        {
            long deadline = Stopwatch.GetTimestamp() +
                Stopwatch.Frequency * DS402_STAGE_TIMEOUT_MS / 1000;
            int generation = Interlocked.Increment(ref _enableCommandGenerationSeed);
            Volatile.Write(ref _requestedControlCommand, command);
            Thread.MemoryBarrier();
            Volatile.Write(ref _enableCommandGeneration, generation);
            Log(string.Format(
                "DS402 阶段请求：requested6040=0x{0:X4} generation={1} actual6041=0x{2:X4} error603F=0x{3:X4} mode6061={4}",
                command, generation, _statusWord, _errorCode, _modeDisplay));
            long lastLog = 0;
            int reachedStreak = 0;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                bool written = Volatile.Read(ref _enableCommandAcknowledgedGeneration) == generation;
                if (written && Ds402Reached(command, mask, expected, _statusWord))
                {
                    reachedStreak++;
                    int need = command == 0x0F ? 20 : 3;
                    if (reachedStreak >= need)
                    {
                        Log(string.Format(
                            "DS402 阶段完成：requested6040=0x{0:X4} actual6041=0x{1:X4} streak={2}",
                            command, _statusWord, reachedStreak));
                        return true;
                    }
                }
                else
                    reachedStreak = 0;
                long now = Stopwatch.GetTimestamp();
                if (now - lastLog >= Stopwatch.Frequency / 2)
                {
                    lastLog = now;
                    Log(string.Format(
                        "DS402 等待：6040=0x{0:X4} 6041=0x{1:X4} 603F=0x{2:X4} 6061={3}",
                        command, _statusWord, _errorCode, _modeDisplay));
                }
                string healthFailure = GetEnableStageHealthFailure(lockedPosition, command);
                if (healthFailure != null)
                    return await FailGuiDs402StageAsync("StatusTransition", command, healthFailure);
                await Task.Delay(10).ConfigureAwait(true);
            }
            return await FailGuiDs402StageAsync("StatusTransition", command,
                string.Format("5s deadline；actual6041=0x{0:X4} expected=0x{1:X4}/mask=0x{2:X4}",
                    _statusWord, expected, mask));
        }

        private void TryPushEnableControlWord(ushort command)
        {
            DarraEtherCAT m = _master;
            if (m == null || m.SlaveCount <= SLAVE_INDEX)
                return;
            DarraEtherCAT.Slave slave = m.Slaves[SLAVE_INDEX];
            HcfaTxPdo input;
            HcfaRxPdo output;
            if (!TryCopyInputPdo(slave, out input) || !TryCopyOutputPdo(slave, out output))
                return;
            _statusWord = input.StatusWord;
            _errorCode = input.ErrorCode;
            _actualPosition = input.ActualPosition;
            _modeDisplay = input.ModeDisplay;
            Volatile.Write(ref _healthGate,
                !IsFault(input.StatusWord) && input.ErrorCode == 0 &&
                input.ModeDisplay == 8 ? 1 : 0);
            output.ControlWord = command;
            output.Mode = 8;
            output.TargetPosition = input.ActualPosition;
            TryWriteOutputPdo(slave, ref output);
        }

        private static bool Ds402Reached(ushort command, ushort mask, ushort expected, ushort statusWord)
        {
            int st = statusWord & 0x006F;
            if (command == 0x06)
                return st == 0x21 || st == 0x31 || st == 0x23 || st == 0x33 || st == 0x27 || st == 0x37;
            if (command == 0x07)
                return st == 0x23 || st == 0x33 || st == 0x27 || st == 0x37;
            if (command == 0x0F)
                return st == 0x27 || st == 0x37;
            return (statusWord & mask) == expected;
        }

        private string GetEnableStageHealthFailure(int lockedPosition, ushort command)
        {
            if (Volatile.Read(ref _safetyLatch) != 0 && command != 0x06 && command != 0x07 && command != 0x0F)
                return "安全闩：" + (SafetyReason)Volatile.Read(ref _safetyReason);
            int vendor = Volatile.Read(ref _vendorFault2115);
            if (HcfaAlarmText.IsBlockingFault(vendor, _errorCode, _statusWord))
                return HcfaAlarmText.Format(vendor, _errorCode, _statusWord, ParseDriveState(_statusWord))
                    ?? "驱动有报警，请先点「故障复位」。";
            return null;
        }

        private async Task<bool> FailGuiDs402StageAsync(string stage, ushort command, string reason)
        {
            // 失败也继续按最后一档 6040 周期写。写成 0 会 Disable Voltage，
            // 再叠加 write-on-change 跳写 → 内核 PdOut 租约 500ms 饿死 → SM WD 掉 OP。
            _lastDs402Fail = "stage=" + stage + " 6040=0x" + command.ToString("X4") +
                " 6041=0x" + _statusWord.ToString("X4") + " " + (reason ?? "");
            SetStatus("使能失败：" + reason, Color.Firebrick);
            Log(string.Format(
                "DS402 阶段失败：stage={0} requested6040=0x{1:X4} actual6041=0x{2:X4} error603F=0x{3:X4} mode6061={4} reason={5} EMCY={6}/0x{7:X4}/0x{8:X2}",
                stage, command, _statusWord, _errorCode, _modeDisplay, reason,
                Interlocked.Read(ref _emergencyEventCount), Volatile.Read(ref _lastEmergencyCode),
                Volatile.Read(ref _lastEmergencyRegister)));
            DarraEtherCAT master = _master;
            byte al = 0;
            if (master != null && master.SlaveCount > SLAVE_INDEX)
                al = (byte)((byte)master.Slaves[SLAVE_INDEX].State & 0x0F);
            if (al == (byte)EcState.OP || Volatile.Read(ref _requireOperational) != 0 ||
                Volatile.Read(ref _pdoIoReady) != 0)
            {
                Log("DS402 失败不在 PDO 运行时做 SDO 诊断，避免占单写者门/拖死 LRW。");
                await Task.CompletedTask;
                return false;
            }
            return false;
        }

        private bool IsEnableHealthValid()
        {
            return DescribeEnableBlock() == null;
        }

        private string DescribeEnableBlock()
        {
            if (!IsIdentityGateReady())
                return "还不能使能：先把现场 .deni 放到 EtherCATRestore，再点连接。";
            if (_master == null || Volatile.Read(ref _connectTimestamp) == 0)
                return "尚未连接成功。";
            if (Volatile.Read(ref _teardownBlocked) != 0)
                return "上一次断开未完成，请先点「断开」。";
            if (Volatile.Read(ref _safetyLatch) != 0)
                return "安全闩已锁存：" + (SafetyReason)Volatile.Read(ref _safetyReason);
            int vendor = Volatile.Read(ref _vendorFault2115);
            // SafeOp 且 WKC=0 时 PDO 里的 0x7500 可能是上一次 OP 残留，进 OP 前不拦使能，进 OP 后再看 6041。
            // 运行中新出现的 0x7500 多为 607A 目标更新过快，不是残留。
            if (HcfaAlarmText.IsBlockingFault(vendor, _errorCode, _statusWord) &&
                !IsLeftoverCommunicationFault())
                return HcfaAlarmText.Format(vendor, _errorCode, _statusWord, ParseDriveState(_statusWord))
                    ?? "驱动有报警，请先点「故障复位」。";
            return null;
        }

        private bool IsLeftoverCommunicationFault()
        {
            int code = _errorCode;
            if (code != 0x7500 && code != 0xFF00 && code != 0xFF4D)
                return false;
            if (Volatile.Read(ref _requireOperational) == 0 && !_enableRequested)
                return true;
            int al = _statusWord & 0x004F;
            return al == 0x0008 || al == 0x000F;
        }

        private bool IsStartHealthValid()
        {
            return IsEnableHealthValid() && Volatile.Read(ref _healthGate) != 0 && IsOperationEnabled(_statusWord);
        }

        private static bool IsPreEnableDs402State(ushort statusWord)
        {
            return IsSwitchOnDisabled(statusWord) ||
                (statusWord & 0x006F) == 0x0021 ||
                (statusWord & 0x006F) == 0x0023;
        }

        private static bool IsSessionTransientSafetyReason(SafetyReason reason)
        {
            return reason == SafetyReason.UserSafeStop || reason == SafetyReason.TimingInvalid ||
                reason == SafetyReason.CallbackException || reason == SafetyReason.DiagnosticsStale;
        }

        private void RebaseForStart(int actualPosition, long now)
        {
            _origin = actualPosition;
            _turnStart = actualPosition;
            _segmentStart = actualPosition;
            _segmentTarget = actualPosition;
            _target = actualPosition;
            _lastTarget = actualPosition;
            _segmentNotificationStep = 0;
            _segmentNumber = 0;
            _turnNumber = 0;
            _completedSegment = 0;
            _completedTurn = 0;
            _standardPhaseError = 0;
            _sessionStartTimestamp = now;
            _sessionEndTimestamp = 0;
            _segmentStartTimestamp = now;
            _circleStartTimestamp = now;
            _lastCheckpointTimestamp = now;
            _guiMotionLastActual = actualPosition;
            _guiMotionLastMoveTicks = now;
            _guiMotionStepper = new PdoQuarterStep.Stepper();
            Volatile.Write(ref _normalStopRequested, 0);
            Volatile.Write(ref _normalStopAcknowledged, 0);
            _teardownOwner.ResetStopForControl();
            ResetQuarterTurnClosureEvidence();
            Interlocked.Exchange(ref _completionReason, (int)CompletionReason.None);
            Volatile.Write(ref _completionReported, 0);
            ResetManagedNotificationBaseline(now);
            _loggedJitterPeak = 0;
            _loggedHoldPeak = 0;
        }

        private void ResetManagedNotificationBaseline(long timestamp)
        {
            _lastCycleTimestamp = timestamp;
            Interlocked.Exchange(ref _managedMergeEstimate, 0);
            Interlocked.Exchange(ref _managedLateNotifications, 0);
            _consecutiveManagedLate = 0;
            _maxConsecutiveManagedLate = 0;
        }

        // 托管通知迟到门限 = 1.5 个已配置周期；低于下限时按 MIN_CYCLE_NS 计。
        // 125µs→187.5µs，500µs→750µs，1ms→1500µs。禁止写死 1.5ms。
        private double GetManagedNotificationLateUs()
        {
            uint cycleNs = _configuredCycleNs < (uint)MIN_CYCLE_NS
                ? (uint)MIN_CYCLE_NS
                : _configuredCycleNs;
            return cycleNs / 1000.0 * 1.5;
        }

        private async Task ResetSafetyAsync()
        {
            if (!await _resetGate.WaitAsync(CALLBACK_DRAIN_TIMEOUT_MS))
            {
                Log("Reset gate 等待超时；保持安全闩锁。timeoutMs=" +
                    CALLBACK_DRAIN_TIMEOUT_MS);
                return;
            }
            try
            {
                _motionRequested = false;
                _sessionActive = false;
                _enableRequested = false;
                InvalidateStartHandshake();
                DarraEtherCAT m = _master;
                if (m == null || m.SlaveCount <= SLAVE_INDEX)
                {
                    Log("复位被拒绝：未连接。");
                    SetStatus("故障复位失败：未连接。", Color.Firebrick);
                    return;
                }
                int vendorBefore = Volatile.Read(ref _vendorFault2115);
                if (!IsFaultOrFaultReaction(_statusWord))
                {
                    Log(string.Format(
                        "故障复位跳过：当前不是 CiA402 Fault。6041=0x{0:X4} 603F=0x{1:X4} 厂商={2}。Err.078 显示码复位清不掉，不写 0x80。",
                        _statusWord, _errorCode, vendorBefore));
                    SetStatus(vendorBefore == 78
                        ? "Err.078 是残留显示，Fault 已清，不必再点复位。"
                        : "当前没有 CiA402 Fault，不必复位。");
                    SetUiConnected(true);
                    return;
                }

                Log(string.Format(
                    "故障复位开始：6041=0x{0:X4} {1} 603F=0x{2:X4} 厂商={3}",
                    _statusWord, ParseDriveState(_statusWord), _errorCode,
                    Volatile.Read(ref _vendorFault2115)));
                Interlocked.Exchange(ref _faultResetResult, 0);
                Volatile.Write(ref _faultResetRequested, true);
                SetStatus("正在故障复位：PDO 6040=0x80…");
                Log("故障复位：与点击相同，当前态持续写 6040=0x80 直到 Fault 位清掉，不为此进 OP。");
                bool pulsed = await WaitFaultResetProgressAsync(3000, false).ConfigureAwait(true);
                if (!pulsed)
                {
                    Log("故障复位：3s 内 PDO 未写出 0x80。6041=0x" +
                        _statusWord.ToString("X4") + " 603F=0x" + _errorCode.ToString("X4") +
                        " pulse=" + Volatile.Read(ref _faultResetResult));
                }
                bool cleared = await WaitFaultResetProgressAsync(8000, true).ConfigureAwait(true);
                Volatile.Write(ref _faultResetRequested, false);

                // PDO 0x80 边沿清不掉的锁存故障 (0x7500 等)：走软件解锁回退。
                if (!cleared || IsFaultOrFaultReaction(_statusWord))
                {
                    Log("软件解锁回退启动：6041=0x" + _statusWord.ToString("X4") +
                        " 603F=0x" + _errorCode.ToString("X4"));
                    cleared = await TrySoftwareUnlockFaultAsync().ConfigureAwait(true);
                }

                int vendorAfter = Volatile.Read(ref _vendorFault2115);
                string alarm = HcfaAlarmText.Format(vendorAfter, _errorCode, _statusWord,
                    ParseDriveState(_statusWord));
                if (!cleared || IsFaultOrFaultReaction(_statusWord))
                {
                    SetStatus("故障复位后仍有 Fault。" + (alarm ?? ""), Color.Firebrick);
                    Log("复位后仍阻塞：" + (alarm ?? ("6041=0x" + _statusWord.ToString("X4") +
                        " 603F=0x" + _errorCode.ToString("X4"))));
                    SetUiConnected(_master != null);
                    return;
                }
                if (Volatile.Read(ref _safetyLatch) != 0)
                {
                    if (Interlocked.CompareExchange(ref _safetyLatch, 0, 1) != 1)
                    {
                        SetUiConnected(_master != null);
                        return;
                    }
                    Thread.MemoryBarrier();
                }
                _teardownOwner.ResetStopForControl();
                Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.Disabled);
                SetUiConnected(_master != null);
                SetStatus("故障已复位。确认状态后可点使能。");
                Log(string.Format(
                    "故障复位完成：6041=0x{0:X4} {1} 603F=0x{2:X4} 厂商={3} pulse={4}",
                    _statusWord, ParseDriveState(_statusWord), _errorCode, vendorAfter,
                    Volatile.Read(ref _faultResetResult)));
            }
            finally { _resetGate.Release(); }
        }

        private async Task<bool> WaitFaultResetProgressAsync(int timeoutMs, bool waitCleared)
        {
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * timeoutMs / 1000L;
            long lastLog = 0;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                int pulse = Volatile.Read(ref _faultResetResult);
                bool fault = IsFaultOrFaultReaction(_statusWord);
                if (waitCleared)
                {
                    if (pulse == 2 || !fault)
                        return true;
                }
                else if (pulse == 1 || pulse == 2)
                    return true;
                long now = Stopwatch.GetTimestamp();
                if (now - lastLog >= Stopwatch.Frequency / 2)
                {
                    lastLog = now;
                    Log(string.Format(
                        "故障复位等待：cleared={0} pulse={1} 6041=0x{2:X4} 603F=0x{3:X4}",
                        waitCleared, pulse, _statusWord, _errorCode));
                }
                await Task.Delay(50).ConfigureAwait(true);
            }
            if (waitCleared)
                return !IsFaultOrFaultReaction(_statusWord);
            return Volatile.Read(ref _faultResetResult) > 0;
        }

        /// <summary>
        /// 软件解锁锁存故障 (0x7500/0xFF00/0xFF4D)：PDO 0x80 边沿无效后的回退序列。
        /// 1) 厂商 Fault reset 对象 0x2114:02 写 0→1 上升沿 (ESI DT2114:02)；
        /// 2) 单拍干净 0x0086 上升沿再回 0x0006（留足时间，不打 0x0000/0x001F）；
        /// 3) 切模式 0x6060=1 (PP) 再回 8 (CSP)，复位后再看 6041。
        /// 全部失败则返回 false，日志明示需伺服断电重上电。
        /// </summary>
        private async Task<bool> TrySoftwareUnlockFaultAsync()
        {
            DarraEtherCAT m = _master;
            if (m == null || m.SlaveCount <= SLAVE_INDEX)
                return false;
            DarraEtherCAT.Slave slave = m.Slaves[SLAVE_INDEX];

            // 1) 厂商 0x2114:02 Fault reset 上升沿。
            string step1 = TrySdoWriteUnlock(slave, 0x2114, 0x02, 0u, "2114:02=0");
            string step2 = TrySdoWriteUnlock(slave, 0x2114, 0x02, 1u, "2114:02=1 (Fault reset)");
            Log("软件解锁#1 厂商 Fault reset 0x2114:02：" + step1 + " | " + step2);
            await Task.Delay(300).ConfigureAwait(true);
            if (!IsFaultOrFaultReaction(_statusWord))
            {
                Log("软件解锁#1 生效：6041=0x" + _statusWord.ToString("X4"));
                return true;
            }

            // 2) 单拍干净 0x0086 上升沿再回 0x0006（CSP 下绝不写 0x0000/0x001F）。
            Volatile.Write(ref _faultResetRequested, true);
            Volatile.Write(ref _faultResetResult, 0);
            await Task.Delay(250).ConfigureAwait(true);   // 低相位 0x0006 驻留
            Volatile.Write(ref _faultResetRequested, false);
            await Task.Delay(250).ConfigureAwait(true);
            Log("软件解锁#2 0x0086/0x0006 单沿：6041=0x" + _statusWord.ToString("X4") +
                " 603F=0x" + _errorCode.ToString("X4"));
            if (!IsFaultOrFaultReaction(_statusWord))
            {
                Log("软件解锁#2 生效：6041=0x" + _statusWord.ToString("X4"));
                return true;
            }

            // 3) 切模式 8 (CSP) → 1 (PP) → 8 (CSP)。6060 走 PDO（每拍都写），
            //    不走 SDO —— 周期写会覆盖 SDO 值，PDO 覆盖才真正落在 6060 上。
            //    期间保持 _faultResetRequested，让 OnPdo 走复位块（该块尊重 _pdoModeOverride）。
            Volatile.Write(ref _faultResetRequested, true);
            Volatile.Write(ref _pdoModeOverride, 1);
            await Task.Delay(300).ConfigureAwait(true);
            string step3 = "6060=1 via PDO override";
            Volatile.Write(ref _pdoModeOverride, 0);   // 回 CSP 8
            await Task.Delay(300).ConfigureAwait(true);
            Volatile.Write(ref _faultResetRequested, false);
            Log("软件解锁#3 模式切换：" + step3 + " | 6060=8 (CSP)");
            if (!IsFaultOrFaultReaction(_statusWord))
            {
                Log("软件解锁#3 生效：6041=0x" + _statusWord.ToString("X4") +
                    " mode6061=" + _modeDisplay);
                return true;
            }

            Log("软件解锁全部无效：6041=0x" + _statusWord.ToString("X4") +
                " 603F=0x" + _errorCode.ToString("X4") +
                " 厂商=" + Volatile.Read(ref _vendorFault2115) +
                "。0x2114:02 / 0x0086 单沿 / 6060 模式切换均清不掉，需伺服断电重上电。");
            SetStatus("软件解锁失败：需伺服断电重上电。", Color.Firebrick);
            return false;
        }

        private string TrySdoWriteUnlock(DarraEtherCAT.Slave slave, ushort index, byte subIndex,
            uint value, string tag)
        {
            try
            {
                slave.CoE.SDOWrite(
                    index, subIndex, BitConverter.GetBytes(value), out SdoWriteResult result, false);
                return string.Format(
                    "{0}: ok={1} abort=0x{2:X8} wkc={3}/{4}",
                    tag, result.Ok, result.AbortCode, result.Wkc, result.ExpectedWkc);
            }
            catch (Exception ex)
            {
                return FormatException("TrySdoWriteUnlock", tag, ex);
            }
        }

        private void StartDiagnosticSampler(DarraEtherCAT master)
        {
            if (master == null) throw new ArgumentNullException(nameof(master));
            if (_diagnosticSamplerThread != null)
                throw new InvalidOperationException("GUI native 诊断采样器已在运行。");
            var cancellation = new CancellationTokenSource();
            var thread = new Thread(() => DiagnosticSamplerLoop(master, cancellation.Token))
            {
                IsBackground = true,
                Name = "HCFA-GUI-NativeDiagnostics",
                Priority = ThreadPriority.BelowNormal
            };
            _diagnosticSamplerCancellation = cancellation;
            _diagnosticSamplerThread = thread;
            thread.Start();
        }

        private void DiagnosticSamplerLoop(DarraEtherCAT master, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (Volatile.Read(ref _enableBusy) != 0 ||
                    Volatile.Read(ref _connectBusy) != 0)
                {
                    if (token.WaitHandle.WaitOne(UI_REFRESH_INTERVAL_MS)) break;
                    continue;
                }
                GuiDiagnosticSnapshot snapshot;
                try
                {
                    snapshot = CaptureGuiDiagnosticSnapshot(master);
                }
                catch (Exception ex)
                {
                    snapshot = new GuiDiagnosticSnapshot(Stopwatch.GetTimestamp(), 0, 0, "—", "—",
                        "—", 0, 0, false, "诊断采样异常，PDO 实时值仍在左侧指标。", FormatException(
                            "DiagnosticSamplerLoop", "single-background-sampler", ex),
                        "—", "—", "—", "—",
                        false, 0u, 0.0, 0.0, 0.0, 0.0, 0UL, false, 0, 0, "—", 0u, "—");
                }
                Volatile.Write(ref _diagnosticSnapshot, snapshot);
                EvaluateCycleAlarm(snapshot);
                if (token.WaitHandle.WaitOne(UI_REFRESH_INTERVAL_MS)) break;
            }
        }

        private void EvaluateCycleAlarm(GuiDiagnosticSnapshot snap)
        {
            if (snap == null || Volatile.Read(ref _requireOperational) == 0)
                return;
            uint cycleNs = _configuredCycleNs;
            if (cycleNs < (uint)MIN_CYCLE_NS)
                cycleNs = (uint)MIN_CYCLE_NS;
            double expectedHz = 1000000000.0 / cycleNs;
            double cycleUs = cycleNs / 1000.0;
            uint hz = snap.BusCycleHz;
            double jitter = snap.BusMaxJitterUs;
            double hzLo = expectedHz * 0.80;
            double hzHi = expectedHz * 1.20;
            double jitterLim = cycleUs * 0.25;
            if (jitterLim < 20.0)
                jitterLim = 20.0;
            bool badHz = hz != 0 && (hz < hzLo || hz > hzHi);
            bool badJitter = jitter > jitterLim;
            bool bad = badHz || badJitter;
            if (bad)
            {
                _cycleOkStreak = 0;
                _cycleAlarmStreak++;
                if (_cycleAlarmStreak >= 3 && Interlocked.CompareExchange(ref _cycleAlarmLatched, 1, 0) == 0)
                {
                    string msg = string.Format(
                        "周期异常：测得 {0} Hz（设定 {1:F0} Hz / {2:F0}µs），抖动 max={3:F1}µs（门限 {4:F0}µs），隔离={5}。看 PDOFrameLoss / DCSyncLost 事件与日志。",
                        hz, expectedHz, cycleUs, jitter, jitterLim, _cpuIsolationOk ? "生效" : "未生效");
                    Log(msg);
                    try
                    {
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(new Action(() => SetStatus(msg, Color.Firebrick)));
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
            else if (hz != 0)
            {
                _cycleAlarmStreak = 0;
                _cycleOkStreak++;
                if (_cycleOkStreak >= 3 && Interlocked.Exchange(ref _cycleAlarmLatched, 0) == 1)
                    Log(string.Format("周期恢复：测得 {0} Hz（设定 {1:F0} Hz），抖动 max={2:F1}µs",
                        hz, expectedHz, jitter));
            }
        }

        private GuiDiagnosticSnapshot CaptureGuiDiagnosticSnapshot(DarraEtherCAT master)
        {
            GuiDiagnosticSnapshot result = null;
            // 只读采样不得占单写者门。占门 + SDO 会把 Enable/SetState(OP) 卡死 5s。
            {
                var slave = master.Slaves[SLAVE_INDEX];
                EcState masterState = master.State;
                EcState slaveState = slave.State;
                EcLinkState linkState = master.LinkState;
                ushort expected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
                ushort actual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
                PDOFrameLossStats loss = master.Diagnostics.PDO.GetFrameLossStats(1);
                Interlocked.Exchange(ref _frameLossTotal, loss.TotalLost);
                _frameLossConsecutive = (int)loss.ConsecutiveLost;

                var native = master.Diagnostics.GetSnapshot();
                var text = new StringBuilder();
                text.AppendLine(string.Format("可用性: WDK={0} JitterInstr={1} Timing={2} Required={3}",
                    native.HasWdkDiagnostics, native.HasJitterInstrumentation, native.HasTimingData,
                    native.HasRequiredRuntimeData));
                if (native.HasWdkDiagnostics && native.HasJitterInstrumentation && native.HasTimingData)
                {
                    text.AppendLine(string.Format("内核总线周期: {0}Hz  avg/max jitter={1:F3}/{2:F3}µs  RTT={3:F3}µs  load={4:F2}%",
                        native.BusCycleHz, native.BusAvgJitterUs, native.BusMaxJitterUs,
                        native.BusRoundtripUs, native.BusLoadPercent));
                    text.AppendLine(string.Format("内核总线计数: cycle={0:N0}", native.CycleCount));
                }
                else
                {
                    text.AppendLine("内核周期：采集中（已连接，PDO 实时值有效）");
                }
                text.AppendLine(native.HasWkcMirrorData
                    ? string.Format("驱动原生 WKC: actual={0} expected={1} deficit={2}",
                        native.WkcActual, native.WkcExpected, native.WcDeficit)
                    : "驱动 WKC：采集中");
                text.AppendLine("主站DC: NOT_REQUIRED（不读取 IsInSync）");
                text.AppendLine("从站DC窗口: NOT_REQUIRED");
                text.Append("缺失数据: ").Append(native.MissingDataSummary);
                bool transportHealthy = IsBusStateAcceptable(masterState) &&
                    IsBusStateAcceptable(slaveState) && HilRunner.IsOperationalLinkState(linkState) &&
                    (Volatile.Read(ref _requireOperational) == 0 ||
                    (expected != 0 && actual == expected &&
                    native.HasRequiredRuntimeData));
                // 采集从站态 / AL 原因码 / 身份。薄读失败不得拖垮整张诊断快照。
                bool nativeTimingValid = native.HasWdkDiagnostics && native.HasJitterInstrumentation && native.HasTimingData;
                string slaveStatusText, alStatusText, identityText, revisionText;
                try
                {
                    slaveStatusText = slave.Status.ToString();
                    alStatusText = slave.AlStatusCode.ToString();
                    identityText = string.Format("0x{0:X8} / 0x{1:X8}", slave.VendorId, slave.ProductId);
                    bool isHcfa = slave.VendorId == HCFA_VENDOR_ID && slave.ProductId == HCFA_PRODUCT_ID;
                    revisionText = string.Format("REV{0} ({1})", slave.RevId, isHcfa ? "HCFA X3E ✓" : "非目标从站!");
                }
                catch (Exception ex)
                {
                    slaveStatusText = alStatusText = identityText = revisionText = "读取失败";
                    text.AppendLine().Append("从站身份/AL 读取异常: ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
                }
                int vendorFault = Volatile.Read(ref _vendorFault2115);
                string aggregatedText = "—";
                uint sdkErrorCount = native.ErrorCount;
                string diagHint = "—";
                try { aggregatedText = master.AggregatedState.ToString(); }
                catch (Exception ex)
                {
                    aggregatedText = "读取失败";
                    text.AppendLine().Append("AggregatedState 异常: ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
                }
                if (Volatile.Read(ref _pdoIoReady) == 0)
                {
                    try
                    {
                        slave.CoE.SDORead(0x2115, 0x2A, out SdoReadResult vendorRead, false);
                        if (vendorRead.Ok && vendorRead.AbortCode == 0 && vendorRead.Data != null &&
                            vendorRead.Data.Length >= 2)
                        {
                            vendorFault = BitConverter.ToUInt16(vendorRead.Data, 0);
                            Volatile.Write(ref _vendorFault2115, vendorFault);
                        }
                        else if (Interlocked.CompareExchange(ref _vendorFaultReadLogged, 1, 0) == 0)
                        {
                            Log("0x2115:2A 读取失败：" + vendorRead);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (Interlocked.CompareExchange(ref _vendorFaultReadLogged, 1, 0) == 0)
                            Log(FormatException("SDO 0x2115:2A", "sampler", ex));
                    }
                    try
                    {
                        diagHint = slave.CoE.PollDiagnostic() == DiagnosticPollResult.HasNew ? "有新 0x10F3" : "无新 0x10F3";
                    }
                    catch (Exception ex)
                    {
                        diagHint = "10F3 不可用";
                        if (Interlocked.CompareExchange(ref _diag10F3Logged, 1, 0) == 0)
                            Log(FormatException("PollDiagnostic", "sampler", ex));
                    }
                }
                result = new GuiDiagnosticSnapshot(Stopwatch.GetTimestamp(), masterState, slaveState,
                    masterState.ToString(), slaveState.ToString(), linkState.ToString(), actual, expected,
                    transportHealthy, text.ToString(), null,
                    slaveStatusText, alStatusText, identityText, revisionText,
                    nativeTimingValid, native.BusCycleHz, native.BusAvgJitterUs, native.BusMaxJitterUs,
                    native.BusRoundtripUs, native.BusLoadPercent, native.CycleCount,
                    native.HasWkcMirrorData, native.WcDeficit, vendorFault, aggregatedText,
                    sdkErrorCount, diagHint);
            }
            if (result == null) throw new InvalidOperationException("GUI native 诊断采样未产生快照。");
            return result;
        }

        private async Task<bool> StopDiagnosticSamplerAsync(
            DarraEtherCAT master,
            long absoluteDeadline)
        {
            CancellationTokenSource cancellation = _diagnosticSamplerCancellation;
            Thread thread = _diagnosticSamplerThread;
            if (thread == null) return true;
            try { cancellation?.Cancel(); }
            catch (Exception ex) { Log(FormatException("StopDiagnosticSampler.Cancel", "master=" + (master != null), ex)); }
            bool stopped =
                await _teardownOwner.WaitForConditionAsync(
                    () => !thread.IsAlive,
                    absoluteDeadline);
            if (!stopped)
            {
                Volatile.Write(ref _teardownBlocked, 1);
                LatchSafety(SafetyReason.TeardownTimeout);
                Log("诊断采样器未在统一绝对截止前停止：保留 master/native/PDO I/O gate，不进入 PDO teardown。");
                return false;
            }
            thread.Join(0);
            cancellation?.Dispose();
            _diagnosticSamplerCancellation = null;
            _diagnosticSamplerThread = null;
            return true;
        }

        private void DrainDs402Trace()
        {
            int published = Volatile.Read(ref _ds402TracePublishedSequence);
            int first = _ds402TraceReadSequence + 1;
            if (published < first)
                return;
            if (_sessionActive || _motionRequested)
            {
                _ds402TraceReadSequence = published;
                return;
            }
            if (published - first + 1 > DS402_TRACE_CAPACITY)
            {
                int dropped = published - first + 1 - DS402_TRACE_CAPACITY;
                first = published - DS402_TRACE_CAPACITY + 1;
                Log("DS402 轨迹环已覆盖 " + dropped + " 条旧记录；保留最新状态。");
            }
            for (int sequence = first; sequence <= published; sequence++)
            {
                int slot = sequence % DS402_TRACE_CAPACITY;
                Log(string.Format(
                    "DS402 阶段#{0}: actual6040=0x{1:X4} actual6041=0x{2:X4} state={3} error603F=0x{4:X4} mode6061={5} timestamp={6}",
                    sequence, _ds402TraceControlWords[slot], _ds402TraceStatusWords[slot],
                    ParseDriveState(_ds402TraceStatusWords[slot]), _ds402TraceErrorCodes[slot],
                    _ds402TraceModes[slot], _ds402TraceTimestamps[slot]));
            }
            _ds402TraceReadSequence = published;
        }

        private void QueueDriveFaultDiagnostics()
        {
            if (IsLeftoverCommunicationFault())
                return;
            if (Interlocked.CompareExchange(ref _driveFaultDiagnosticQueued, 1, 0) != 0)
                return;
            DarraEtherCAT master = _master;
            if (master == null) return;
            if (Volatile.Read(ref _enableBusy) != 0 || _enableRequested)
                return;
            Task.Run(() =>
            {
                try
                {
                    HilRunner.ExecuteUnderMasterSdkGate(() =>
                    {
                        if (!ReferenceEquals(master, _master) || master.SlaveCount <= SLAVE_INDEX)
                            return;
                        CaptureDriveDiagnostics(master.Slaves[SLAVE_INDEX], "UiTimerTick.DriveFault");
                    });
                }
                catch (Exception ex)
                {
                    Log(FormatException("QueueDriveFaultDiagnostics",
                        "status=0x" + _statusWord.ToString("X4") + " error=0x" + _errorCode.ToString("X4"), ex));
                }
            });
        }

        private void UiTimerTick(object sender, EventArgs e)
        {
            if (Volatile.Read(ref _failSafeWriteFailed) != 0 && Interlocked.CompareExchange(ref _failSafeAbortStarted, 1, 0) == 0)
            {
                Exception failSafeEx = Interlocked.Exchange(ref _callbackFailSafeException, null);
                Log("回调安全 PDO 二次写入失败，UI 已启动受控 Disconnect/Abort 兜底。" +
                    (failSafeEx == null ? string.Empty : " " + FormatException("OnPdoCycle.FailSafe", "fallback", failSafeEx)));
                _ = DisconnectAsync(false);
            }
            DrainDs402Trace();
            FlushLogs();
            DarraEtherCAT m = _master;
            string masterState = "—", slaveState = "—", link = "—", wkc = "—";
            bool dc = m != null;
            int dcDifferenceNs = 0;
            GuiDiagnosticSnapshot diagnostic = Volatile.Read(ref _diagnosticSnapshot);
            if (m != null && diagnostic != null)
            {
                masterState = diagnostic.MasterStateText;
                slaveState = diagnostic.SlaveStateText;
                link = diagnostic.LinkText;
                _healthWkcActual = diagnostic.ActualWkc;
                _healthWkcExpected = diagnostic.ExpectedWkc;
                wkc = diagnostic.ExpectedWkc == 0 ? "采集中" :
                    diagnostic.ActualWkc + " / " + diagnostic.ExpectedWkc;
            }
            if (Volatile.Read(ref _connectBusy) == 0 && Volatile.Read(ref _enableBusy) == 0)
                RefreshIdleStatus();
            RefreshStepProgress();
            if (!_fileLog.IsHealthy && !_fileLogErrorReported)
            {
                _fileLogErrorReported = true;
                Log("文件日志异常：dropped=" + _fileLog.DroppedCount + " error=" + (_fileLog.LastError ?? "未知"));
            }
            else if (_fileLog.IsHealthy && _fileLogErrorReported)
            {
                _fileLogErrorReported = false;
                Log("文件日志写入已恢复；历史 dropped=" + _fileLog.DroppedCount);
            }
            _dcInSync = dc;
            _healthDcDifferenceNs = dcDifferenceNs;
            // 诊断快照只负责显示；使能和运动授权只由 PDO 回调内同一 generation 的实时门更新。

            TimingSnapshot fresh;
            if (_jitterWindow.TryRead(out fresh)) _lastGoodJitter = fresh;
            TimingSnapshot jitterView = _lastGoodJitter;
            if (_holdWindow.TryRead(out fresh)) _lastGoodHold = fresh;
            TimingSnapshot holdView = _lastGoodHold;
            // 抖动窗口峰值只写日志，不绑指标面板。面板只显示总线实时字段。
            double lifetimeMax = jitterView.LifetimeMaximum;
            double holdLifetimeMax = holdView.LifetimeMaximum;
            long sessionStart = Volatile.Read(ref _sessionStartTimestamp);
            long sessionEnd = _sessionActive ? Stopwatch.GetTimestamp() : Volatile.Read(ref _sessionEndTimestamp);
            TimeSpan elapsed = sessionStart == 0 || sessionEnd < sessionStart ? TimeSpan.Zero :
                TimeSpan.FromSeconds((sessionEnd - sessionStart) / (double)Stopwatch.Frequency);
            // 指标顺序与 MainForm.Layout.cs 的 MetricNames 对应；健康字段着色，其余脏检查赋值。
            bool slaveOpHealthy = diagnostic != null && IsBusStateAcceptable(diagnostic.SlaveState);
            bool wkcKnown = diagnostic != null && diagnostic.ExpectedWkc > 0;
            bool wkcFull = wkcKnown && diagnostic.ActualWkc == diagnostic.ExpectedWkc;
            bool leftoverFault = IsLeftoverCommunicationFault();
            bool driveConnected = m != null;
            int vendorFault = diagnostic != null ? diagnostic.VendorFault2115 : Volatile.Read(ref _vendorFault2115);
            bool leftover078 = HcfaAlarmText.IsLeftover078(vendorFault, _statusWord);
            bool blocking = driveConnected && HcfaAlarmText.IsBlockingFault(vendorFault, _errorCode, _statusWord);
            bool driveFault = driveConnected && IsFault(_statusWord);
            bool driveError = driveConnected && _errorCode != 0;
            if (driveFault || driveError || vendorFault != 0)
            {
                if (!HcfaAlarmText.IsLeftover078(vendorFault, _statusWord) &&
                    !IsLeftoverCommunicationFault())
                    QueueDriveFaultDiagnostics();
            }
            else
                Volatile.Write(ref _driveFaultDiagnosticQueued, 0);
            Color neutral = SystemColors.ControlText;
            uint cycleHz = 0;
            double avgJitter = 0;
            double maxJitter = 0;
            ulong cycleCount = 0;
            bool timingValid = diagnostic != null && diagnostic.NativeTimingValid;
            if (timingValid)
            {
                cycleHz = diagnostic.BusCycleHz;
                avgJitter = diagnostic.BusAvgJitterUs;
                maxJitter = diagnostic.BusMaxJitterUs;
                cycleCount = diagnostic.CycleCount;
            }
            Volatile.Write(ref _liveCycleHz, cycleHz);
            Volatile.Write(ref _liveJitterUs, (int)Math.Round(maxJitter));
            uint cfgNs = _configuredCycleNs < (uint)MIN_CYCLE_NS ? (uint)MIN_CYCLE_NS : _configuredCycleNs;
            double expectHz = 1000000000.0 / cfgNs;
            string cycleText = cycleHz != 0
                ? cycleHz.ToString() + " Hz"
                : string.Format("{0:F0}µs 设定", cfgNs / 1000.0);
            string jitterText = timingValid
                ? string.Format("{0:F1}/{1:F1} µs", avgJitter, maxJitter)
                : "采集中";
            if (!_cpuIsolationOk)
                jitterText += " 隔离未生效";
            string errCnt = diagnostic == null ? "—" : diagnostic.SdkErrorCount.ToString();
            string cycles = cycleCount != 0 ? cycleCount.ToString("N0") : (diagnostic == null ? "—" : diagnostic.CycleCount.ToString("N0"));
            string vendorText = vendorFault == 0 ? "0" : "Err." + vendorFault.ToString("D3");
            string diag10 = diagnostic == null ? "—" : diagnostic.DiagHint;
            string busText = diagnostic == null ? masterState : diagnostic.AggregatedStateText + " / " + masterState;
            SetLabel(_valueLabels[0], busText);
            SetLabelColored(_valueLabels[1], slaveState, diagnostic == null ? neutral : (slaveOpHealthy ? HealthOkColor : HealthBadColor));
            SetLabelColored(_valueLabels[2], link, diagnostic == null ? neutral :
                (string.Equals(link, "Connected", StringComparison.OrdinalIgnoreCase) ? HealthOkColor : HealthBadColor));
            SetLabelColored(_valueLabels[3], wkc, !wkcKnown ? neutral : (wkcFull ? HealthOkColor : HealthBadColor));
            SetLabelColored(_valueLabels[4], cycleText,
                cycleHz == 0 ? neutral :
                (cycleHz >= expectHz * 0.80 && cycleHz <= expectHz * 1.20 ? HealthOkColor : HealthBadColor));
            SetLabel(_valueLabels[5], jitterText);
            SetLabel(_valueLabels[6], errCnt);
            SetLabel(_valueLabels[7], cycles);
            SetLabelColored(_valueLabels[8], driveConnected ? string.Format("0x{0:X4} {1}", _statusWord, ParseDriveState(_statusWord)) : "—",
                !driveConnected ? neutral : (driveFault ? HealthBadColor : (IsOperationEnabled(_statusWord) ? HealthOkColor : neutral)));
            SetLabelColored(_valueLabels[9], driveConnected ? string.Format("0x{0:X4}", _errorCode) : "—",
                !driveConnected ? neutral : (leftoverFault || driveError ? HealthBadColor : HealthOkColor));
            SetLabelColored(_valueLabels[10], vendorText,
                vendorFault == 0 || leftover078 ? HealthOkColor : HealthBadColor);
            SetLabel(_valueLabels[11], diag10);
            SetLabel(_valueLabels[12], driveConnected ? _actualPosition.ToString() : "—");
            SetLabel(_valueLabels[13], driveConnected ? _modeDisplay.ToString() : "—");
            if (driveConnected && Volatile.Read(ref _connectBusy) == 0 && Volatile.Read(ref _enableBusy) == 0)
                SetUiConnected(true);
            if (lifetimeMax > _loggedJitterPeak)
            {
                _loggedJitterPeak = lifetimeMax;
                Log(string.Format("新全程峰值：托管通知间隔偏差={0:F3}µs（不代表内核总线抖动）", lifetimeMax));
            }
            if (holdLifetimeMax > _loggedHoldPeak)
            {
                _loggedHoldPeak = holdLifetimeMax;
                Log(string.Format("新全程峰值：保持位置误差={0:F3}pulse", holdLifetimeMax));
            }
            _startButton.Enabled = m != null && !_sessionActive &&
                IsIdentityGateReady() &&
                Volatile.Read(ref _teardownBlocked) == 0 &&
                Volatile.Read(ref _normalStopRequested) == 0;

            CompletionSnapshot completion;
            while (_completionQueue.TryDequeue(out completion))
            {
                Log(string.Format("段冻结 #{0} dir={1} target={2} actual={3} error={4} holdP-P={5} arrivalWall={6}µs wallDuration={7}µs idealPlanDev={8:+#;-#;0}µs managedIntervalDevMax={9:F2}µs holdMax={10:F2}pulse managedMerge/late={11}/{12} DCdiff={13}ns WKC={14}/{15} loss={16}",
                    completion.Segment, completion.Direction >= 0 ? "+" : "-", completion.Target, completion.Actual, completion.Error,
                    completion.HoldPeakToPeak, completion.ArrivalUs, completion.SegmentActualUs, completion.SegmentDeviationUs,
                    completion.JitterMaximumUs, completion.HoldMaximumPulse, completion.MissedCycles, completion.LateCycles,
                    completion.DcDifferenceNs, completion.WkcActual, completion.WkcExpected, completion.FrameLoss));
                if (completion.CircleActualUs != 0)
                    Log(string.Format("圈冻结 #{0} duration={1}µs dev={2:+#;-#;0}µs standardPhaseError={3}pulse", completion.Turn,
                        completion.CircleActualUs, completion.CircleDeviationUs, completion.Error));
            }
            if (Interlocked.Exchange(ref _normalStopAcknowledged, 0) != 0)
            {
                CompletionReason completionReason =
                    (CompletionReason)Volatile.Read(ref _completionReason);
                if (completionReason == CompletionReason.QuarterTurnCompleted &&
                    Volatile.Read(ref _safetyLatch) == 0 &&
                    IsQuarterTurnClosureEvidenceComplete() &&
                    _teardownOwner.StopEvidenceComplete &&
                    Interlocked.CompareExchange(ref _completionReported, 1, 0) == 0)
                    Log("QUARTER_TURN_COMPLETED：实际位置在 ±10 pulse 内且相邻 generation 位移≤5 pulse 连续 100 代；0x02/0x00 均经 request→write→后续 status generation 独立确认。");
                else
                    Log("90° 正常完成确认被后发安全故障覆盖；仅报告故障，不生成成功结论。");
            }
            long nowTick = Stopwatch.GetTimestamp();
            if (_sessionActive && nowTick - _lastCheckpointTimestamp >= Stopwatch.Frequency * 60)
            {
                _lastCheckpointTimestamp = nowTick;
                Log(string.Format("60s checkpoint runtime={0} managedIntervalDevMax={1:F2}µs holdLifetimeMax={2:F2}pulse managedMerge/late={3}/{4} WKC={5} 6041=0x{6:X4} 603F=0x{7:X4} 6064={8}",
                    elapsed, lifetimeMax, holdLifetimeMax, Interlocked.Read(ref _managedMergeEstimate),
                    Interlocked.Read(ref _managedLateNotifications), wkc, _statusWord, _errorCode, _actualPosition));
            }
            int pending = Interlocked.Exchange(ref _pendingEventReason, 0);
            if (pending != 0) Log("SDK 事件：" + (SafetyReason)pending);
            Exception callbackException = Interlocked.Exchange(ref _callbackException, null);
            if (callbackException != null)
                Log("控制回调安全停机：" + FormatException("OnPdoCycle",
                    "masterIndex=" + Volatile.Read(ref _callbackExceptionMasterIndex), callbackException));
        }

        private void ResetRunState(HcfaTxPdo input)
        {
            int actualPosition = input.ActualPosition;
            Volatile.Write(ref _lastPublishedRxValid, 0);
            _origin = actualPosition;
            _turnStart = actualPosition;
            _segmentStart = actualPosition;
            _segmentTarget = actualPosition;
            _target = actualPosition;
            _lastTarget = actualPosition;
            _segmentNotificationStep = 0;
            _segmentNumber = 0;
            _turnNumber = 0;
            _completedSegment = 0;
            _completedTurn = 0;
            _standardPhaseError = 0;
            _holdMin = int.MaxValue;
            _holdMax = int.MinValue;
            _holdPeakToPeak = 0;
            _holdCurrentError = 0;
            _holdStartTimestamp = 0;
            _guiMotionStepper = new PdoQuarterStep.Stepper();
            _arrivalTimestamp = 0;
            _arrivalUs = -1;
            _sessionStartTimestamp = 0;
            _sessionEndTimestamp = 0;
            _segmentStartTimestamp = 0;
            _circleStartTimestamp = 0;
            _lastCheckpointTimestamp = 0;
            _runStartedAt = default(DateTime);
            Interlocked.Exchange(ref _managedNotificationCount, 0);
            ResetManagedNotificationBaseline(0);
            _jitterWindow.Reset();
            _holdWindow.Reset();
            _lastGoodJitter = default(TimingSnapshot);
            _lastGoodHold = default(TimingSnapshot);
            _loggedJitterPeak = 0;
            _loggedHoldPeak = 0;

            _statusWord = input.StatusWord;
            _errorCode = input.ErrorCode;
            _actualPosition = input.ActualPosition;
            _followingError = input.FollowingError;
            _modeDisplay = input.ModeDisplay;
            _dcInSync = false;
            _healthWkcActual = 0;
            _healthWkcExpected = 0;
            _healthDcDifferenceNs = 0;
            Interlocked.Exchange(ref _frameLossTotal, 0);
            _frameLossConsecutive = 0;
            Volatile.Write(ref _healthGate, 0);
            Volatile.Write(ref _transportHealthGate, 0);
            Volatile.Write(ref _healthTimestamp, 0);
            Volatile.Write(ref _pdoCallbackGate, 0);
            Volatile.Write(ref _pdoWorkerStarted, 0);
            Volatile.Write(ref _pdoCallbackActive, 0);
            Volatile.Write(ref _safetyEventsRegistered, 0);
            Volatile.Write(ref _eventCallbacksEnabled, 0);
            Volatile.Write(ref _eventCallbacksInFlight, 0);

            _enableRequested = false;
            Volatile.Write(ref _enableBusy, 0);
            Volatile.Write(ref _enableLastCycleTimestamp, 0);
            Volatile.Write(ref _enableHealthyCycles, 0);
            Volatile.Write(ref _enableGateOrigin, input.ActualPosition);
            Volatile.Write(ref _enableGateOriginSet, 0);
            // CSP 下闲置值也用 Shutdown 0x06，绝不 0x0000/0x001F。
            Volatile.Write(ref _requestedControlCommand, 0x06);
            Volatile.Write(ref _enableCommandGenerationSeed, 0);
            Volatile.Write(ref _enableCommandGeneration, 0);
            Volatile.Write(ref _enableCommandAcknowledgedGeneration, 0);
            Volatile.Write(ref _enableCommandAcknowledgedPdoGeneration, 0);
            Volatile.Write(ref _lastConsumedPdoGeneration, 0);
            Volatile.Write(ref _livePdoGeneration, 0);
            Interlocked.Exchange(ref _emergencyEventCount, 0);
            Volatile.Write(ref _lastEmergencyCode, 0);
            Volatile.Write(ref _lastEmergencyRegister, 0);
            _motionRequested = false;
            _faultResetRequested = false;
            Volatile.Write(ref _driveFaultDiagnosticQueued, 0);
            _ds402TraceWriteSequence = 0;
            Volatile.Write(ref _ds402TracePublishedSequence, 0);
            _ds402TraceReadSequence = 0;
            _ds402LastControlWord = -1;
            _ds402LastStatusWord = -1;
            _sessionActive = false;
            Volatile.Write(ref _normalStopRequested, 0);
            Volatile.Write(ref _normalStopAcknowledged, 0);
            _teardownOwner.ResetStopForControl();
            ResetQuarterTurnClosureEvidence();
            Interlocked.Exchange(ref _completionReason, (int)CompletionReason.None);
            Volatile.Write(ref _completionReported, 0);
            InvalidateStartHandshake();
            Interlocked.Exchange(ref _pendingEventReason, 0);
            Interlocked.Exchange(ref _callbackException, null);
            Interlocked.Exchange(ref _callbackFailSafeException, null);
            CompletionSnapshot staleCompletion;
            while (_completionQueue.TryDequeue(out staleCompletion)) { }

            bool driveFaultNow = IsFault(input.StatusWord) || input.ErrorCode != 0;
            int latchValue = Volatile.Read(ref _safetyLatch);
            SafetyReason previousReason = latchValue == 0
                ? SafetyReason.None
                : (SafetyReason)Volatile.Read(ref _safetyReason);
            // SafeOp 首包 0x7500 常是上一次 OP 残留，进 OP 前不锁安全闩。
            if (driveFaultNow && !IsLeftoverCommunicationFault())
            {
                Interlocked.Exchange(ref _safetyLatch, 0);
                Interlocked.Exchange(ref _safetyReason, (int)SafetyReason.None);
                LatchSafety(SafetyReason.DriveFault);
            }
            else if (latchValue == 0 || IsSessionTransientSafetyReason(previousReason))
            {
                Interlocked.Exchange(ref _safetyLatch, 0);
                Interlocked.Exchange(ref _safetyReason, (int)SafetyReason.None);
                Interlocked.Exchange(ref _controlPhase, (int)ControlPhase.Disabled);
            }
        }

        private async Task DisconnectAsync(bool closing)
        {
            if (!_disconnectGate.Wait(0))
            {
                Log("Disconnect 被拒绝：共享 teardown owner 已有同一会话操作在执行。");
                return;
            }
            try
            {
                try { _connectCts?.Cancel(); }
                catch (Exception ex) { Log(FormatException("Disconnect.Cancel", "closing=" + closing, ex)); }
                DarraEtherCAT m = _master;
                if (m == null) return;
                Volatile.Write(ref _requireOperational, 0);
                Volatile.Write(ref _vendorFault2115, 0);
                if (!await ExecuteGuiTeardownAsync(
                        m,
                        "Disconnect")
                        .ConfigureAwait(true))
                {
                    SetUiConnected(true);
                    SetStatus("断开未完成，请再点一次「断开」。", Color.Firebrick);
                    return;
                }
                SetUiConnected(false);
                SetStatus("已断开。点「连接」重新启动总线。");
                Log("共享 teardown owner 已完成 6040=0→SafeOp→PreOp→INIT 回读→callback drain→Abort→Close→Dispose。");
            }
            finally { _disconnectGate.Release(); }
        }

        private void ClosePdoIoGate()
        {
            Volatile.Write(ref _pdoIoReady, 0);
            Thread.MemoryBarrier();
        }

        private async Task<bool> ExecuteGuiTeardownAsync(
            DarraEtherCAT candidate,
            string source)
        {
            if (candidate == null) return true;
            if (!ReferenceEquals(
                    _teardownOwner.BoundOwner,
                    candidate))
            {
                if (_teardownOwner.BoundOwner != null)
                {
                    RetainGuiTeardownFailure(
                        candidate,
                        new EtherCatTeardownResult(
                            EtherCatTeardownStatus.OwnerConflict,
                            _teardownOwner.Stage,
                            source + ".Bind",
                            null));
                    return false;
                }
                if (_pdoCycleReader == null)
                    _pdoCycleReader =
                        new PdoConsistentReader(
                            candidate.MasterNumber);
                if (!_teardownOwner.BindSession(
                        candidate,
                        _pdoCycleReader,
                        _cycleInputPdoBuffer,
                        _cycleOutputPdoBuffer,
                        () => Volatile.Read(
                            ref _pdoIoReady)))
                {
                    RetainGuiTeardownFailure(
                        candidate,
                        new EtherCatTeardownResult(
                            EtherCatTeardownStatus
                                .EvidenceRejected,
                            _teardownOwner.Stage,
                            source + ".Bind",
                            null));
                    return false;
                }
            }

            bool pdoOwned =
                Volatile.Read(ref _pdoIoReady) != 0;
            bool pdoWorkerStarted =
                Volatile.Read(
                    ref _pdoWorkerStarted) != 0;
            if (!pdoOwned && pdoWorkerStarted)
            {
                RetainGuiTeardownFailure(
                    candidate,
                    new EtherCatTeardownResult(
                        EtherCatTeardownStatus
                            .EvidenceRejected,
                        _teardownOwner.Stage,
                        source +
                            ".PdoOwnership",
                        null));
                return false;
            }
            int safeOpConfirmed = 0;
            int preOpConfirmed = 0;
            int initConfirmed = 0;
            int closeConfirmed = 0;
            int disposeConfirmed = 0;
            var callbacks =
                new EtherCatTeardownCallbacks<DarraEtherCAT>
                {
                    PrepareAsync = async deadline =>
                    {
                        LatchSafety(
                            SafetyReason.UserSafeStop);
                        try { _connectCts?.Cancel(); }
                        catch (Exception ex)
                        {
                            Log(FormatException(
                                source + ".Cancel",
                                "teardown",
                                ex));
                        }
                        return await StopDiagnosticSamplerAsync(
                            candidate,
                            deadline).ConfigureAwait(false);
                    },
                    EnsureStopCallback = value =>
                    {
                        if (!pdoOwned) return;
                        CyclePdoWorker worker =
                            Volatile.Read(
                                ref _pdoCycleWorker);
                        if (worker != null &&
                            !worker.IsDrained)
                            return;
                        EnsureGuiPdoWorker(
                            value,
                            OnFailureCleanupPdoCycle,
                            "HCFA-X3E-GUI-SAFE-PDO");
                    },
                    SetSafeOp = value =>
                    {
                        TransitionGuiTeardownState(
                            value,
                            EcState.SafeOp,
                            source);
                        Volatile.Write(
                            ref safeOpConfirmed,
                            1);
                    },
                    IsSafeOp = value =>
                        Volatile.Read(
                            ref safeOpConfirmed) != 0,
                    SetPreOp = value =>
                    {
                        TransitionGuiTeardownState(
                            value,
                            EcState.PreOp,
                            source);
                        Volatile.Write(
                            ref preOpConfirmed,
                            1);
                    },
                    IsPreOp = value =>
                        Volatile.Read(
                            ref preOpConfirmed) != 0,
                    UnsubscribeCallbacks = value =>
                    {
                        _callbackActive = false;
                        Volatile.Write(
                            ref _pdoCallbackGate,
                            0);
                        Thread.MemoryBarrier();
                        RequestGuiPdoWorkerStop();
                        HilRunner.ExecuteUnderMasterSdkGate(
                            () =>
                            {
                                UnregisterEvents(value);
                            });
                    },
                    CallbacksDrained = () =>
                        IsGuiPdoWorkerDrained() &&
                        Volatile.Read(
                            ref _pdoCallbackActive) == 0 &&
                        Volatile.Read(
                            ref _callbackInFlight) == 0 &&
                        Volatile.Read(
                            ref _eventCallbacksInFlight) == 0,
                    SetInit = value =>
                    {
                        TransitionGuiTeardownState(
                            value,
                            EcState.Init,
                            source);
                        Volatile.Write(
                            ref initConfirmed,
                            1);
                    },
                    IsInit = value =>
                        Volatile.Read(
                            ref initConfirmed) != 0,
                    Abort = value =>
                        HilRunner.ExecuteUnderMasterSdkGate(
                            DarraEtherCAT.Abort),
                    Close = value =>
                    {
                        HilRunner.ExecuteUnderMasterSdkGate(
                            value.Close);
                        Volatile.Write(
                            ref closeConfirmed,
                            1);
                    },
                    IsClosed = value =>
                        Volatile.Read(
                            ref closeConfirmed) != 0,
                    Dispose = value =>
                    {
                        HilRunner.ExecuteUnderMasterSdkGate(
                            value.Dispose);
                        Volatile.Write(
                            ref disposeConfirmed,
                            1);
                    },
                    IsDisposed = value =>
                        Volatile.Read(
                            ref disposeConfirmed) != 0
                };

            EtherCatTeardownResult result =
                await _teardownOwner.ExecuteAsync(
                    candidate,
                    pdoOwned,
                    callbacks).ConfigureAwait(false);
            bool workerReleased =
                result.Status ==
                    EtherCatTeardownStatus.Completed &&
                ReleaseGuiPdoWorkerAfterDrain();
            if (result.Status !=
                    EtherCatTeardownStatus.Completed ||
                !_teardownOwner.DisposeComplete ||
                !workerReleased ||
                !_teardownOwner.ReleaseAfterDispose(
                    candidate))
            {
                RetainGuiTeardownFailure(
                    candidate,
                    result);
                return false;
            }

            ClosePdoIoGate();
            if (ReferenceEquals(_master, candidate))
                _master = null;
            _pdoCycleReader = null;
            Volatile.Write(ref _teardownBlocked, 0);
            return true;
        }

        private void TransitionGuiTeardownState(
            DarraEtherCAT candidate,
            EcState target,
            string source)
        {
            string error;
            if (!HilRunner.TransitionState(
                candidate,
                SLAVE_INDEX,
                target,
                value => Log(
                    source + "." + target +
                    ": " + value),
                out error))
                throw new InvalidOperationException(
                    "SetState " + target +
                    " 失败：" +
                    (error ?? "UNKNOWN"));
        }

        private void RetainGuiTeardownFailure(
            DarraEtherCAT candidate,
            EtherCatTeardownResult result)
        {
            Volatile.Write(ref _teardownBlocked, 1);
            if (result != null &&
                result.Status ==
                    EtherCatTeardownStatus.TimedOut)
                LatchSafety(
                    SafetyReason.TeardownTimeout);
            if (result != null &&
                result.Exception != null)
                Log(FormatException(
                    result.OperationName ??
                        "GuiTeardown",
                    "共享 teardown owner",
                    result.Exception));
            Log(
                "GUI teardown fail-closed；stage=" +
                (result == null
                    ? _teardownOwner.Stage
                    : result.Stage) +
                " status=" +
                (result == null
                    ? EtherCatTeardownStatus.Failed
                    : result.Status) +
                " masterRetained=" +
                ReferenceEquals(
                    _teardownOwner.BoundOwner,
                    candidate) +
                " contextRetained=" +
                (_teardownOwner.ContextOwner != null) +
                " inputBytes=" +
                (_teardownOwner.InputPdoBuffer == null
                    ? 0
                    : _teardownOwner.InputPdoBuffer.Length) +
                " outputBytes=" +
                (_teardownOwner.OutputPdoBuffer == null
                    ? 0
                    : _teardownOwner.OutputPdoBuffer.Length) +
                " pdoGate=" +
                _teardownOwner.PdoIoGate +
                " trackedTask=" +
                (_teardownOwner.RetainedTask != null) +
                " trackedOperation=" +
                (_teardownOwner.RetainedOperationName ??
                    "none"));
        }

        private void SetUiConnected(bool connected)
        {
            if (!connected) Volatile.Write(ref _connectTimestamp, 0); // 断开时清零连接时长
            bool identityReady = IsIdentityGateReady();
            bool teardownReady = Volatile.Read(ref _teardownBlocked) == 0;
            _connectButton.Enabled = identityReady && (connected || teardownReady);
            _connectButton.Text = connected ? "断开" : "① 连接";
            bool faulted = connected && HcfaAlarmText.IsBlockingFault(
                Volatile.Read(ref _vendorFault2115), _errorCode, _statusWord);
            bool op = connected && IsOperationEnabled(_statusWord);
            _resetButton.Enabled = connected && identityReady && teardownReady;
            _enableButton.Enabled = connected && identityReady && teardownReady && (op || !faulted);
            _enableButton.Text = op ? "去使能" : "② 使能";
            _startButton.Enabled = connected && identityReady && teardownReady &&
                (_sessionActive || (op && !faulted));
            _startButton.Text = _sessionActive ? "停止" : "③ 开始";
            _pprBox.Enabled = !connected;
            _maxDriftBox.Enabled = !connected;
            RefreshStepProgress();
        }

        private void RefreshStepProgress()
        {
            if (_connectProgress == null)
                return;
            bool connected = _master != null && Volatile.Read(ref _connectTimestamp) != 0;
            bool faulted = connected && HcfaAlarmText.IsBlockingFault(
                Volatile.Read(ref _vendorFault2115), _errorCode, _statusWord);
            bool op = connected && IsOperationEnabled(_statusWord);
            bool running = _sessionActive;
            _connectProgress.Text = connected ? "(SafeOp)" : "(未连接)";
            _resetProgress.Text = !connected ? "(—)" : faulted ? "(待复位)" : "(就绪)";
            _enableProgress.Text = !connected ? "(未进 OP)" : op ? "(OP 已使能)" : "(SafeOp，未进 OP)";
            _runProgress.Text = running ? "(运行中)" : "(未运行)";
        }

        private void SetStatus(string text, Color? color = null)
        {
            if (_statusLabel == null || string.IsNullOrEmpty(text))
                return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => SetStatus(text, color))); }
                catch (ObjectDisposedException) { }
                return;
            }
            if (string.Equals(_lastStatusText, text, StringComparison.Ordinal) &&
                color == null)
                return;
            _lastStatusText = text;
            _statusLabel.Text = text;
            _statusLabel.ForeColor = color ?? UiStyles.StatusText;
            _statusLabel.BackColor = color == UiStyles.AlarmText ? UiStyles.AlarmBack : UiStyles.StatusBack;
        }

        private void RefreshIdleStatus()
        {
            if (!IsIdentityGateReady())
            {
                SetStatus("把现场 .deni 放到 EtherCATRestore 后重新打开，再点「连接」。", Color.Firebrick);
                return;
            }
            if (_master == null || Volatile.Read(ref _connectTimestamp) == 0)
            {
                SetStatus("① 未连接。点「连接」进 SafeOp（此时电机不应转）。");
                return;
            }
            int vendor = Volatile.Read(ref _vendorFault2115);
            string alarm = HcfaAlarmText.Format(vendor, _errorCode, _statusWord, ParseDriveState(_statusWord));
            bool leftover078 = HcfaAlarmText.IsLeftover078(vendor, _statusWord);
            if (Volatile.Read(ref _safetyLatch) != 0)
            {
                SetStatus("已锁存：" + (SafetyReason)Volatile.Read(ref _safetyReason) + "。" +
                    (alarm ?? "请点「故障复位」或「断开」。"), Color.Firebrick);
                return;
            }
            if (alarm != null && !leftover078)
            {
                SetStatus("已连接 SafeOp。" + alarm, Color.Firebrick);
                return;
            }
            if (_sessionActive)
            {
                SetStatus(string.Format("测试运行中。位置={0}  6041=0x{1:X4}  {2}",
                    _actualPosition, _statusWord, ParseDriveState(_statusWord)));
                return;
            }
            if (_enableRequested && IsOperationEnabled(_statusWord))
            {
                SetStatus(string.Format("已使能。点「开始测试」。位置={0}", _actualPosition));
                return;
            }
            if (_enableRequested)
            {
                SetStatus(string.Format("使能未完成。6041=0x{0:X4}  {1}  可再点「使能」。",
                    _statusWord, ParseDriveState(_statusWord)), Color.DarkOrange);
                return;
            }
            string bus = Volatile.Read(ref _requireOperational) != 0 ? "OP" : "SafeOp，未进 OP";
            SetStatus(string.Format("已连接 {0}。确认无报警后点「使能」。位置={1}  6041=0x{2:X4}  {3}",
                bus, _actualPosition, _statusWord, ParseDriveState(_statusWord)));
        }

        private static long CreateAbsoluteDeadline(int timeoutMilliseconds)
        {
            return CreateAbsoluteDeadlineAt(
                Stopwatch.GetTimestamp(),
                timeoutMilliseconds,
                Stopwatch.Frequency);
        }

        private static long CreateAbsoluteDeadlineAt(
            long now,
            int timeoutMilliseconds,
            long frequency)
        {
            if (timeoutMilliseconds <= 0 || frequency <= 0)
                throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            long delta = checked(
                frequency * timeoutMilliseconds / 1000);
            return checked(now + Math.Max(1, delta));
        }

        private static bool IsDeadlineExpired(long absoluteDeadline)
        {
            return IsDeadlineExpiredAt(
                Stopwatch.GetTimestamp(), absoluteDeadline);
        }

        private static bool IsDeadlineExpiredAt(long now, long absoluteDeadline)
        {
            return now >= absoluteDeadline;
        }

        internal static async Task<bool>
            WaitForConditionUntilAbsoluteDeadlineAsync(
                Func<bool> condition,
                long absoluteDeadline,
                long timestampFrequency,
                Func<long> timestampReader,
                Func<int, Task> delayAsync)
        {
            if (condition == null)
                throw new ArgumentNullException(nameof(condition));
            if (timestampReader == null)
                throw new ArgumentNullException(nameof(timestampReader));
            if (delayAsync == null)
                throw new ArgumentNullException(nameof(delayAsync));
            if (timestampFrequency <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(timestampFrequency));
            while (!condition())
            {
                long now = timestampReader();
                if (now >= absoluteDeadline)
                    return false;
                long remainingTicks =
                    absoluteDeadline - now;
                long delayTicks = Math.Min(
                    remainingTicks,
                    Math.Max(1L, timestampFrequency / 1000));
                int delayMilliseconds = (int)Math.Max(
                    1L,
                    Math.Min(
                        int.MaxValue,
                        (delayTicks * 1000L +
                         timestampFrequency - 1L) /
                        timestampFrequency));
                await delayAsync(delayMilliseconds)
                    .ConfigureAwait(false);
            }
            return true;
        }

        internal static Task<bool>
            WaitForConditionUntilAbsoluteDeadlineAsync(
                Func<bool> condition,
                long absoluteDeadline)
        {
            return WaitForConditionUntilAbsoluteDeadlineAsync(
                condition,
                absoluteDeadline,
                Stopwatch.Frequency,
                Stopwatch.GetTimestamp,
                milliseconds => Task.Delay(milliseconds));
        }

        internal static Task<bool>
            WaitForTaskUntilAbsoluteDeadlineAsync(
                Task task,
                long absoluteDeadline)
        {
            return WaitForTaskUntilAbsoluteDeadlineAsync(
                task,
                absoluteDeadline,
                Stopwatch.Frequency,
                Stopwatch.GetTimestamp,
                milliseconds => Task.Delay(milliseconds));
        }

        internal static Task<bool>
            WaitForTaskUntilAbsoluteDeadlineAsync(
                Task task,
                long absoluteDeadline,
                long timestampFrequency,
                Func<long> timestampReader,
                Func<int, Task> delayAsync)
        {
            if (task == null)
                return Task.FromResult(true);
            return WaitForConditionUntilAbsoluteDeadlineAsync(
                () => task.IsCompleted,
                absoluteDeadline,
                timestampFrequency,
                timestampReader,
                delayAsync);
        }

        /// <summary>不创建窗口、不访问 SDK/驱动/网卡的四分之一圈闭环正负夹具。</summary>
        internal static async Task RunSafetyContractTestsAsync()
        {
            int quarterTurn;
            if (!TryComputeQuarterTurnDelta(4000, out quarterTurn) ||
                quarterTurn != 1000 ||
                TryComputeQuarterTurnDelta(3999, out quarterTurn) ||
                TryComputeQuarterTurnDelta(0, out quarterTurn))
                throw new InvalidOperationException(
                    "quarter-turn PPR divisibility contract failed");

            const int target = 2500;
            if (EvaluateQuarterTurnStableGeneration(
                    target + 11,
                    target,
                    101,
                    100,
                    target,
                    0) != 0)
                throw new InvalidOperationException(
                    "out-of-tolerance position was accepted");
            if (EvaluateQuarterTurnStableGeneration(
                    target,
                    target,
                    101,
                    100,
                    target - 6,
                    0) != 0)
                throw new InvalidOperationException(
                    "unsafe per-generation velocity was accepted");
            int stable = 0;
            long previousGeneration = 100;
            int previousActual = target;
            for (long generation = 101;
                generation <= 200;
                generation++)
            {
                stable = EvaluateQuarterTurnStableGeneration(
                    target,
                    target,
                    generation,
                    previousGeneration,
                    previousActual,
                    stable);
                previousGeneration = generation;
                previousActual = target;
            }
            if (stable != QUARTER_TURN_STABLE_GENERATIONS ||
                !IsQuarterTurnClosureEvidenceComplete(
                    0,
                    target,
                    target,
                    target,
                    100,
                    200,
                    stable) ||
                IsQuarterTurnClosureEvidenceComplete(
                    0,
                    target,
                    target,
                    target + 11,
                    100,
                    200,
                    stable) ||
                IsQuarterTurnClosureEvidenceComplete(
                    0,
                    target,
                    target - 1,
                    target - 1,
                    100,
                    200,
                    stable))
                throw new InvalidOperationException(
                    "quarter-turn actual-position closure contract failed");

            // 此处只验证四分之一圈位置闭环的数学合同；teardown 路径由共享 owner 覆盖。
            await Task.CompletedTask.ConfigureAwait(false);
        }

        private static string FormatDefaultCycle()
        {
            return (1000000000 / DENI_CYCLE_NS).ToString() + " Hz（" +
                (DENI_CYCLE_NS / 1000).ToString() + " µs）";
        }

        private static string DefaultModelTitle()
        {
            return "默认型号：" + DefaultModelName + "    " + FormatDefaultCycle();
        }

        private bool IsIdentityGateReady()
        {
            if (Volatile.Read(ref _identityGateLocked) != 0 || _startupOptions == null)
                return false;
            if (_startupOptions.SampleGui)
                return true;
            return _startupOptions.VerifiedBinaryIdentity != null &&
                _startupOptions.VerifiedMachineIdentity != null;
        }

        private void LockIdentityGate(string reason)
        {
            Interlocked.Exchange(ref _identityGateLocked, 1);
            Text = "禾川 X3E 伺服测试 [身份未通过]";
            SetUiConnected(_master != null);
            SetStatus("身份已锁定：" + reason, Color.Firebrick);
            Log("IDENTITY_GATE_LOCKED：" + reason);
        }

        private void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fffffff") + "] " + message;
            // 界面日志走队列 + 文件。不要在这里 Trace.WriteLine，挂调试器时会拖死界面。
            string uiLine = line.Length <= UI_LOG_LINE_LIMIT
                ? line
                : line.Substring(0, UI_LOG_LINE_LIMIT - UI_LOG_TRUNCATION_SUFFIX.Length) + UI_LOG_TRUNCATION_SUFFIX;
            if (Interlocked.Increment(ref _queuedUiLogLines) <= UI_LOG_QUEUE_LIMIT)
            {
                _logQueue.Enqueue(uiLine);
            }
            else
            {
                Interlocked.Decrement(ref _queuedUiLogLines);
                Interlocked.Increment(ref _droppedUiLogLines);
            }
            _fileLog.Write(line);
        }

        private void FlushLogs()
        {
            if (_logQueue.IsEmpty) return; // 空队列早退
            var buffer = new StringBuilder();
            int count = 0;
            string line;
            while (count < UI_LOG_BATCH_LIMIT && _logQueue.TryDequeue(out line))
            {
                Interlocked.Decrement(ref _queuedUiLogLines);
                buffer.AppendLine(line);
                count++;
            }
            if (buffer.Length == 0) return;
            string appendText = buffer.ToString();
            int currentLength = _logBox.TextLength;
            int requiredRemoval = currentLength + appendText.Length - UI_LOG_TEXT_LIMIT;
            if (requiredRemoval > 0 && currentLength > 0)
            {
                int targetRemoval = Math.Max(requiredRemoval, currentLength - UI_LOG_TEXT_TARGET);
                targetRemoval = Math.Min(currentLength, targetRemoval);
                int lineIndex = _logBox.GetLineFromCharIndex(Math.Max(0, targetRemoval - 1));
                int cut = _logBox.GetFirstCharIndexFromLine(lineIndex + 1);
                if (cut <= 0 || cut > currentLength) cut = targetRemoval;
                _logBox.Select(0, cut);
                _logBox.SelectedText = string.Empty;
            }
            _logBox.AppendText(appendText);
            // 按字符预算裁剪即可，不要读 TextBox.Lines（会整缓冲 split，卡住界面）。
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        // 文本未变则不赋值，避免无谓重绘。
        private static void SetLabel(Label label, string text)
        {
            if (!string.Equals(label.Text, text, StringComparison.Ordinal)) label.Text = text;
        }

        // 健康字段着色：绿=正常，红=异常。文本与颜色都不变则不重绘。
        private static readonly Color HealthOkColor = UiStyles.OkGreen;
        private static readonly Color HealthBadColor = UiStyles.AlarmText;
        private static void SetLabelColored(Label label, string text, Color color)
        {
            if (!string.Equals(label.Text, text, StringComparison.Ordinal)) label.Text = text;
            if (label.ForeColor != color) label.ForeColor = color;
        }

        private static ushort DriveCommand(ushort statusWord, bool enable)
        {
            // 未请求使能时保持 Disable Voltage。急停/STO 是硬接线，本函数只产生 6040，不能当安全回路。
            if (!enable) return 0x00;
            // CiA 402：Shutdown(0x06) → SwitchOn(0x07) → EnableOperation(0x0F)，禁止跳步一次写 0x0F。
            // SwitchOnDisabled 用 0x4F 掩码（bit5 QuickStop 不影响该态）。预检只读厂商对象，不改端子极性/限位。
            if ((statusWord & 0x4F) == 0x40) return 0x06; // SwitchOnDisabled → Shutdown
            if ((statusWord & 0x6F) == 0x21) return 0x07; // ReadyToSwitchOn → SwitchOn
            if ((statusWord & 0x6F) == 0x23) return 0x0F; // SwitchedOn → EnableOperation
            if (IsOperationEnabled(statusWord)) return 0x0F;
            return 0;
        }

        private static bool IsFault(ushort statusWord) { return (statusWord & 0x4F) == 0x08; }
        private static bool IsFaultOrFaultReaction(ushort statusWord)
        {
            int al = statusWord & 0x4F;
            return al == 0x08 || al == 0x0F;
        }
        private static bool IsOperationEnabled(ushort statusWord) { return (statusWord & 0x6F) == 0x27; }
        private static bool IsSwitchOnDisabled(ushort statusWord) { return (statusWord & 0x4F) == 0x40; } // 掩码 0x4F：bit5 QuickStop 不参与该态

        private static string ParseDriveState(ushort sw)
        {
            if ((sw & 0x4F) == 0x00) return "NotReady";
            if ((sw & 0x4F) == 0x40) return "SwitchOnDisabled"; // 掩码 0x4F：bit5 无关
            if ((sw & 0x6F) == 0x21) return "ReadyToSwitchOn";
            if ((sw & 0x6F) == 0x23) return "SwitchedOn";
            if ((sw & 0x6F) == 0x27) return "OperationEnabled";
            if ((sw & 0x6F) == 0x07) return "QuickStopActive";
            if ((sw & 0x4F) == 0x0F) return "FaultReaction";
            if ((sw & 0x4F) == 0x08) return "Fault";
            return "Unknown";
        }

        /// <summary>
        /// 连接成功（SafeOp）后按 SDO 实读 0x608F:01 校正 PPR。
        /// 读不到就明确沿用操作员确认的 PPR，不猜硬件值；SDO 走 master SDK 门串行。
        /// </summary>
        private async Task ApplyEncoderResolutionAsync(DarraEtherCAT master)
        {
            if (master == null || master.SlaveCount <= SLAVE_INDEX)
            {
                Log("编码器分辨率 0x608F:01 未读取：master/从站不可用，沿用 PPR=" + _ppr);
                return;
            }
            int ppr = 0;
            string readError = null;
            await Task.Run(() =>
            {
                try
                {
                    HilRunner.ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT.Slave slave = master.Slaves[SLAVE_INDEX];
                        slave.CoE.SDORead(0x608F, 0x01, out SdoReadResult result, false);
                        if (!result.Ok || result.Data == null || result.Data.Length < 4)
                        {
                            readError = "SDO 未返回有效数据";
                            return;
                        }
                        ppr = BitConverter.ToInt32(result.Data, 0);
                    });
                }
                catch (Exception ex)
                {
                    readError = ex.GetType().Name + ": " + ex.Message;
                }
            }).ConfigureAwait(true);
            if (ppr <= 0)
            {
                Log("编码器分辨率 0x608F:01 未读到（" + (readError ?? "值无效") +
                    "），沿用操作员确认的 PPR=" + _ppr);
                return;
            }
            _ppr = ppr;
            _pprBox.Value = Math.Min(_pprBox.Maximum, Math.Max(_pprBox.Minimum, ppr));
            Log("编码器分辨率 0x608F:01=" + ppr + "（PPR 已按实读校正）");
        }

        private static string FormatIdentitySummary(
            RuntimeBinaryIdentity binary, HilMachineIdentityEvidence machine)
        {
            string core = binary != null ? ShortSha(binary.CoreSha256) : "?";
            string drv = machine != null ? ShortSha(machine.DriverSha256) : "?";
            string nic = machine != null ? (machine.DeniInterfaceName ?? "?") : "?";
            string live = machine != null && machine.ReservedCpuReservationLive ? "LIVE" : "未生效";
            return "Core " + core + " 驱动 " + drv + " 网卡 " + nic + " 隔离 " + live;
        }

        private static string ShortSha(string sha)
        {
            if (string.IsNullOrEmpty(sha) || sha.Length < 8)
                return sha ?? "?";
            return sha.Substring(0, 8);
        }

        private static string FormatException(string method, string context, Exception ex)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(method).Append(" context=").Append(context);
            Exception cur = ex;
            int depth = 0;
            while (cur != null && depth < 8)
            {
                string stack = cur.StackTrace ?? "<no stack>";
                if (stack.Length > 800) stack = stack.Substring(0, 800);
                sb.Append(" | ").Append(cur.GetType().Name).Append(": ").Append(cur.Message)
                    .Append("; stack=").Append(stack);
                cur = cur.InnerException;
                depth++;
            }
            return sb.ToString();
        }

        protected override async void OnFormClosing(FormClosingEventArgs e)
        {
            if (_closeApproved) { base.OnFormClosing(e); return; }
            e.Cancel = true;
            Enabled = false;
            await DisconnectAsync(true);
            if (_master != null)
            {
                Enabled = true;
                Log("应用关闭被拒绝：共享 teardown owner 尚未确认精确 Dispose；保留 master/context/PDO gate/task/owner，可再次关闭触发同 owner 有界重试。");
                return;
            }
            Log("应用关闭：日志队列准备 flush。");
            FlushLogs();
            _uiTimer.Stop();
            _uiTimer.Dispose();
            _windowsDpc.Dispose();
            _fileLog.Dispose();
            _closeApproved = true;
            BeginInvoke((Action)Close);
        }
    }
}
