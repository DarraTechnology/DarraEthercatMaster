using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FurutaPendulum.Cli;
using FurutaPendulum.Control;

namespace FurutaPendulum.Ui
{
    /// <summary>
    /// 旋转倒立摆 Furuta 开源案例主界面：左栏 200px 操作 / 状态，右侧 3 列 × 2 行六张卡片。
    /// 六卡固定为：当前状态 / PDO 实时数据 / 杆角度 / PID 参数 / 设备参数·软限位与标定 / 运行日志。
    /// 只做显示与命令下发，控制算法、安全联锁、SDK 全在 PendulumEngine；本窗体不碰 SDK。
    /// 布局在 MainForm.Layout.cs，刷新与日志在 MainForm.Refresh.cs，自检在 MainForm.Audit.cs。
    /// </summary>
    public sealed partial class MainForm : Form
    {
        private const string WindowTitle = "旋转倒立摆 Furuta · 单杆";

        private const int UI_REFRESH_INTERVAL_MS = 33;        // ≈30Hz：日志 / 按钮使能 / 状态
        private const int DIAL_REFRESH_INTERVAL_MS = 20;      // ≈50Hz：杆角度表盘（控制层 1kHz 遥测，UI 只取最新帧）
        private const int SLOW_REFRESH_INTERVAL_MS = 500;     // 慢列节拍
        private const int CARD_REFRESH_INTERVAL_MS = 66;      // ≈15Hz：卡片数值刷新
        private const int PARAM_APPLY_DEBOUNCE_MS = 250;      // 参数输入去抖
        private const double CAPTURE_WINDOW_DEG = 6.0;        // 自动进平衡的切换窗口（|θ−180°| < 6°）
        private const double NEAR_UPRIGHT_DEG = 15.0;         // 「接近倒立」判据（用户指定 15°）
        private const int LIVE_ARM_FRESH_MS = 500;            // 0x6064 快照超过这个年龄就不算「正在跑」

        // 设备换算：42 步进 1.8°/步 → 200 整步/圈；一圈计数 = 200 × 细分（默认 50 → 10000）。
        private const decimal MOTOR_FULL_STEPS_PER_REV = 200m;
        private const decimal DEFAULT_ARM_MICRO_STEPS = 50m;
        private const decimal DEFAULT_ARM_COUNTS_PER_REV = MOTOR_FULL_STEPS_PER_REV * DEFAULT_ARM_MICRO_STEPS;

        // 一圈标定：单按钮三态（空闲 → 已置位 → 待确认写入）。
        private const int ARM_CAL_IDLE = 0;
        private const int ARM_CAL_ARMED = 1;
        private const int ARM_CAL_PENDING = 2;

        private const int UI_LOG_QUEUE_LIMIT = 2000;
        private const int UI_LOG_BATCH_LIMIT = 50;
        private const int UI_LOG_TEXT_LIMIT = 40000;
        private const int UI_LOG_TEXT_TARGET = 20000;
        private const int UI_LOG_LINE_LIMIT = 2048;
        private const string UI_LOG_TRUNCATION_SUFFIX = "...[已截断]";
        private const int UI_LOG_ERROR_LIMIT = 5;

        // 被拒日志的拒绝原因分类（固定四类，现场按词检索；字面量不要改）。
        private const string REJECT_NOT_ENABLED = "未使能";
        private const string REJECT_NOT_CALIBRATED = "未标定";
        private const string REJECT_INTERLOCK = "联锁";
        private const string REJECT_OTHER = "其它";

        private static readonly PidGains DefaultGains = PidGains.CreateDefault();
        private static readonly SwingUpParams DefaultSwing = SwingUpParams.CreateDefault();

        private enum LogLevel
        {
            Info = 0,
            Warn = 1,
            Error = 2
        }

        private struct LogEntry
        {
            public string Text;
            public LogLevel Level;
        }

        private readonly PendulumEngine _engine;
        private readonly ConcurrentQueue<LogEntry> _logQueue = new ConcurrentQueue<LogEntry>();
        private DiagnosticLogWriter _fileLog;

        // ---- 左栏「操作」----
        private Button _connectButton;
        private Button _disconnectButton;
        private Button _enableButton;
        private Button _stopButton;
        private Button _resetButton;
        private Button _jogLeftButton;
        private Button _jogRightButton;
        private Button _zeroPendulumButton;
        private Button _swingButton;
        private Button _estopButton;
        private Button _saveParamsButton;
        private Button _loadParamsButton;
        private Button _pidDialogButton;
        private Button _restoreDefaultsButton;

        // ---- 主视野页签：实时（默认可见）/ 参数与换算（默认收起，一键展开）----
        // 页签本体由 BuildMainTabs 建好后交给根布局，审计按 AccessibleName「mainTabs」定位，不留字段。

        // ---- 卡片① 步进实时（主视野常驻，全部取 PDO 过程映像字段）----
        private Label _pdoTargetPosLabel;
        private Label _pdoActualPosLabel;
        private Label _followErrorLabel;
        private Label _stepVelocityLabel;
        private Label _stepTorqueLabel;
        private Label _pdoStatusWordLabel;
        private Label _pdoErrorCodeLabel;
        private Label _stepEnableLabel;
        private Label _pdoModeLabel;
        private Label _stepFeedbackLabel;
        private Label _stepSlaveLabel;

        // ---- 卡片② 当前状态（关节位置 / 零点 / 软限位，全部原始计数）----
        private Label _armPositionLabel;
        private Label _armOffsetLabel;
        private Label _armLimitStateLabel;

        // ---- 卡片③ 总线与采样 ----
        private Label _busWkcLabel;
        private Label _busCycleCountLabel;
        private Label _busSlavesLabel;
        private Label _busMasterLabel;
        private Label _busLinkLabel;
        private Label _busPortLabel;
        private Label _busRtLabel;
        private Label _sampleTimeLabel;

        // ---- 卡片④ 杆角度图 / 卡片⑤ 角度读数（都在「参数与换算」页）----
        private PendulumDialView _pendulumDial;
        private Label _thetaLabel;
        private Label _omegaLabel;
        private Label _nearUprightLabel;
        private Label _pendulumCountLabel;
        private Label _pendulumCountCh2Label;
        private Label _pendulumFreqLabel;

        // ---- 卡片④ PID 参数 ----
        // 控件名沿用历史 _kpBox/_kiBox/_kdBox；它们绑定加速度反馈律的 Ka / Kad / Kai（见 ApplyPidParams）。
        private NumericUpDown _kpBox;
        private NumericUpDown _kiBox;
        private NumericUpDown _kdBox;
        private NumericUpDown _keBox;
        private NumericUpDown _pumpAmpBox;
        private NumericUpDown _pumpFreqBox;
        private NumericUpDown _pumpPhaseBox;
        private Label _pumpStatusLabel;

        // ---- 卡片⑤ 设备参数 / 限位与标定 ----
        private NumericUpDown _armCprConvBox;
        private NumericUpDown _pendulumCprBox;
        private NumericUpDown _microStepBox;
        private Label _limitCurrentLabel;
        private Label _stepCountsLabel;
        private Label _safetyLabel;
        private bool _suppressConvEvents;

        // ---- 卡片⑤ 标定与限位（原始计数）----
        // 原始计数是这一卡唯一的输入口径：按钮取当前 0x6064，旁边数字框可直接手输。
        // 零点只是坐标原点；左右限位按绝对物理计数保存（改零点不搬限位）。
        private Button _setArmZeroButton;
        private NumericUpDown _armZeroCountBox;
        private Button _setLeftLimitButton;
        private Button _setRightLimitButton;
        private NumericUpDown _limitMinCountsBox;
        private NumericUpDown _limitMaxCountsBox;
        private Button _armCalibrateButton;
        private Label _armCalibrateCountLabel;
        private Label _calibrationHintLabel;
        private bool _suppressCalibrationEvents;
        private bool _armZeroDirty;
        private bool _limitCountsDirty;
        // 一圈标定会话：转一圈前后各采一次 0x6064，用带符号差值算一圈计数。
        private int _armCalibrationStage = ARM_CAL_IDLE;
        private int _armCalibrationStartRaw;
        private int _armCalibrationLastRaw;
        private bool _armCalibrationLastRawValid;
        private int _armCalibrationMeasuredCounts;

        // ---- 卡片⑥ 运行日志 ----
        private RichTextBox _logBox;

        // ---- 左栏「状态」----
        private Label _statusConnLabel;
        private Label _statusStateLabel;
        private Label _statusUptimeLabel;
        private Label _paramSavedLabel;
        private Label _statusMessageLabel;

        private System.Windows.Forms.Timer _uiTimer;
        private System.Windows.Forms.Timer _dialTimer;
        private System.Windows.Forms.Timer _paramApplyTimer;
        private ToolTip _hints;

        // ---- 参数影子 ----
        private PidGains _pidShadow;
        private Label _pidHintLabel;
        private string _pidHintBaseText;
        private SwingUpParams _swingShadow;
        private SafetyLimits _limitsShadow;
        private bool _suppressParamEvents;
        private bool _pumpDirty;
        private bool _pidDirty;
        private bool _cprDirty;

        // ---- 持久化 ----
        private PersistedExtras _persistedExtras;
        private int _persistedArmCountsPerRev;
        private double _lastAppliedIdentifyKe;
        private bool _savingParams;

        // ---- 运行态 ----
        private int _opBusy;
        private string _opLabel;
        private int _jogHeldDirection;
        private int _queuedUiLogLines;
        private long _droppedUiLogLines;
        private int _tickErrors;
        private int _readErrors;
        private long _lastSlowTicks;
        private long _lastCardTicks;
        private long _sessionStartTicks;
        private bool _sessionActive;
        private double _lastThetaDeg;
        private double _lastThetaAbsDeg;
        private double _lastOmegaDegPerSec;
        private double _lastUPercent;
        private bool _lastEStopLatch;
        private bool _captureLogged;
        private double _uFullScaleRad = 0.35;
        private string _lastStatusText;
        private EngineState _lastEngineState = EngineState.Disconnected;

        public MainForm(PendulumEngine engine)
        {
            if (engine == null)
                throw new ArgumentNullException("engine");
            _engine = engine;

            _fileLog = CreateFileLog();

            Text = WindowTitle;
            AutoScaleMode = AutoScaleMode.None;
            AutoSize = false;
            BackColor = UiStyles.FormBack;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ShowIcon = false;
            MinimumSize = new Size(1280, 1150);
            MaximumSize = new Size(1920, 1500);
            ClientSize = new Size(1280, 1150);

            _hints = new ToolTip();
            BuildRoot();
            LoadInitialState();
            AutoLoadParams();
            RefreshSafetyText();
            RefreshUFullScale();
            RefreshButtons();

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = UI_REFRESH_INTERVAL_MS;
            _uiTimer.Tick += OnUiTimerTick;
            _uiTimer.Start();

            // 表盘单独 50Hz：只读最新遥测快照 + 重绘一个小面板，不跟卡片 15Hz 节流。
            _dialTimer = new System.Windows.Forms.Timer();
            _dialTimer.Interval = DIAL_REFRESH_INTERVAL_MS;
            _dialTimer.Tick += OnDialTimerTick;
            _dialTimer.Start();

            _paramApplyTimer = new System.Windows.Forms.Timer();
            _paramApplyTimer.Interval = PARAM_APPLY_DEBOUNCE_MS;
            _paramApplyTimer.Tick += OnParamApplyTick;
            _paramApplyTimer.Stop();

            AttachParamCommitHandlers();

            _engine.StateChanged += OnEngineStateChanged;
            _engine.Faulted += OnEngineFaulted;
            _engine.Diagnostic += OnEngineDiagnostic;
            FormClosing += OnFormClosing;

            SetStatus("未连接。");
            Log("[系统] 界面就绪。");
            Log("[系统] 布局：左栏四张操作卡 + 状态；右侧「实时」页（步进实时 / 总线与采样 / 当前状态 / 日志）＋「参数与换算」页（杆角度 / PID 参数 / 设备参数·软限位与标定，默认收起）。");
            if (_fileLog != null && !string.IsNullOrEmpty(_fileLog.CurrentFilePath))
                Log("[系统] 日志落盘：" + _fileLog.CurrentFilePath);
            else
                Log("[系统] 日志落盘通道未建立（目录不可写），本次只有界面日志。");
        }

        // ================================================================ 按钮事件

        private void ConnectClicked(object sender, EventArgs e)
        {
            RunOp("连接", delegate
            {
                _engine.Connect();
                // 总线状态如实取自实测：直连进 OP 模式下连接完成即已在 OP（未使能）。
                Log("连接完成：" + _engine.BusStateName + "（未使能）。进 OP 方式：" + _engine.OpEntryText + "。" + DescribeBus() + "。");
            });
        }

        private void EnableClicked(object sender, EventArgs e)
        {
            RunOp("使能", null, delegate
            {
                if (_engine.State == EngineState.Disconnected)
                {
                    _engine.Connect();
                    Log("连接完成：" + _engine.BusStateName + "（未使能）。进 OP 方式：" + _engine.OpEntryText + "。" + DescribeBus() + "。");
                }
                _engine.Enable();
                EngineState reached = WaitForState(EngineState.Enabled, 6500);
                if (reached == EngineState.Enabled)
                {
                    Log("使能完成：进 OP，CiA402 06→07→0F，θ/φ 已自动归零。" + DescribeDrive());
                    SetStatus("已使能（就绪）。");
                }
                else
                {
                    FaultCode code = CurrentFaultCode();
                    LogReject("Enable(使能)", ClassifyEngineReject(code),
                        "使能未完成（" + FormatState(reached, _lastEStopLatch) + "）：" + DescribeDrive() + "，可重试", code);
                    SetStatus("使能未完成：" + DescribeDrive() + "，可重试。", Color.Firebrick);
                }
            });
        }

        private void StartClicked(object sender, EventArgs e)
        {
            string reason;
            string category;
            if (!TryPassStartGate(out reason, out category))
            {
                FaultCode? code = category == REJECT_INTERLOCK ? CurrentFaultCode() : (FaultCode?)null;
                LogReject("SwingUp(起摆)", category, reason, code);
                SetStatus("起摆被拒：" + reason, UiStyles.AlarmColor);
                return;
            }
            double amp = _swingShadow.PumpAmplitude;
            double hz = _swingShadow.PumpFrequencyHz;
            RunOp("起摆", "已受理", delegate
            {
                _engine.SwingUp();
                // Stopped 会先自动重新使能再接起摆，等待窗口必须覆盖完整使能子流程。
                EngineState reached = WaitForState(EngineState.Swinging, 6500);
                if (reached == EngineState.Swinging || reached == EngineState.Balancing)
                {
                    Log("[起摆] 泵已投入（泵加速度幅值 " + amp.ToString("F2") + " rad/s²，泵频 " + hz.ToString("F2") +
                        " Hz），切换判据满足后自动切入平衡。");
                }
                else
                {
                    FaultCode code = CurrentFaultCode();
                    LogReject("SwingUp(起摆)", ClassifyEngineReject(code),
                        "未进入起摆（" + FormatState(reached, _lastEStopLatch) + "）：" + DescribeDrive() + "，可重试", code);
                    SetStatus("起摆未完成：" + DescribeDrive() + "，可重试。", UiStyles.AlarmColor);
                }
            });
        }

        private bool TryPassStartGate(out string reason, out string category)
        {
            if (_jogHeldDirection != 0)
            {
                category = REJECT_INTERLOCK;
                reason = "手动点动中（手动与启动互斥），松开手动按钮再启动。";
                return false;
            }
            if (_engine.IsControlledStopActive)
            {
                category = REJECT_INTERLOCK;
                reason = "受控停进行中，等停完再启动。";
                return false;
            }
            EngineState state = _engine.State;
            if (state != EngineState.Enabled && state != EngineState.Stopped)
            {
                category = REJECT_NOT_ENABLED;
                reason = "不在已使能（就绪）/ 已停态，当前 " + FormatState(state, _lastEStopLatch) + "。先「使能」。";
                return false;
            }
            if (_engine.PendulumCountsPerRev <= 0)
            {
                category = REJECT_NOT_CALIBRATED;
                reason = "杆每转计数未标定（≤0），起摆会被拒。先在「设备参数 / 软限位」填杆每转计数。";
                return false;
            }
            if (!_engine.IsBusInOp)
            {
                category = REJECT_INTERLOCK;
                reason = "总线不在 OP（当前 " + _engine.BusStateName + "）。";
                return false;
            }
            PendulumTelemetry t;
            if (!_engine.TryReadTelemetry(out t))
            {
                category = REJECT_OTHER;
                reason = "遥测快照读不到，总线状态不可判定。";
                return false;
            }
            if (!t.OwnedSlavesResponding)
            {
                category = REJECT_INTERLOCK;
                reason = "自有从站（GCAN + 步进驱动）未在响应，WKC " + t.ActualWkc + "/" + t.ExpectedWkc + "。";
                return false;
            }
            if (!t.ArmSlaveInOp || !t.GcanSlaveInOp)
            {
                category = REJECT_INTERLOCK;
                reason = "自有从站不在 OP（步进=" + t.ArmSlaveInOp + "，GCAN=" + t.GcanSlaveInOp + "）。";
                return false;
            }
            if (t.ExpectedWkc == 0 || t.ActualWkc != t.ExpectedWkc)
            {
                category = REJECT_INTERLOCK;
                reason = "WKC 不满（" + t.ActualWkc + "/" + t.ExpectedWkc + "）。";
                return false;
            }
            reason = null;
            category = null;
            return true;
        }

        private void JogButtonEvents(Button button, int direction)
        {
            button.MouseDown += delegate { JogHeld(direction); };
            button.MouseUp += delegate { JogReleased(); };
            button.MouseLeave += delegate { JogReleased(); };
        }

        private void JogHeld(int direction)
        {
            _jogHeldDirection = direction;
            RefreshButtons();
            EngineState state = _engine.State;
            if (state != EngineState.Enabled)
            {
                string text = "点动无效：只在已使能（就绪）态可点动，当前 " + FormatState(state, _lastEStopLatch) + "。";
                LogReject("Jog(手动点动)", REJECT_NOT_ENABLED,
                    "只在已使能（就绪）态可点动，当前 " + FormatState(state, _lastEStopLatch), null);
                SetStatus(text, Color.Firebrick);
                return;
            }
            string rejectReason;
            if (_engine.TryJogStart(direction, out rejectReason) && _engine.IsJogActive)
            {
                Log(direction < 0 ? "手动点动 ◀（-φ）中，松开即停。" : "手动点动 ▶（+φ）中，松开即停。");
                SetStatus(direction < 0 ? "手动点动 ◀（-φ）中，松开即停。" : "手动点动 ▶（+φ）中，松开即停。");
                return;
            }
            FaultCode code = CurrentFaultCode();
            LogReject("Jog(手动点动)", ClassifyEngineReject(code),
                rejectReason ?? "JogStart 后点动未激活（引擎侧门拒绝）", code);
            SetStatus("点动被拒：" + (rejectReason ?? "引擎侧门拒绝，见日志。"), UiStyles.WarnOrange);
        }

        private void JogReleased()
        {
            if (_jogHeldDirection == 0)
                return;
            _jogHeldDirection = 0;
            _engine.JogStop();
            RefreshButtons();
            if (_engine.State == EngineState.Enabled && !_engine.IsControlledStopActive)
            {
                Log("手动点动已松开：关节保持在当前位置。");
                SetStatus("手动点动已松开。");
            }
        }

        private EngineState WaitForState(EngineState target, int timeoutMs)
        {
            long until = Environment.TickCount + timeoutMs;
            while (true)
            {
                EngineState now = _engine.State;
                if (now == target || now == EngineState.Fault || now == EngineState.Disconnected)
                    return now;
                if (Environment.TickCount >= until)
                    return now;
                Thread.Sleep(50);
            }
        }

        private string DescribeDrive()        {
            PendulumTelemetry t;
            if (!_engine.TryReadTelemetry(out t))
                return "状态字 / 错误码不可用";
            return "状态字 0x" + t.StatusWord.ToString("X4") + "，错误码 0x" + t.DriveErrorCode.ToString("X4");
        }

        private void StopClicked(object sender, EventArgs e)
        {
            // 停止是安全方向：不走普通操作互斥锁，故障或另一项慢操作进行中也能下发。
            Log("[操作] 停止 开始");
            SetStatus("停止执行中…界面不阻塞，随时可急停。");
            Task.Run(delegate
            {
                try
                {
                    _engine.Stop();
                    EngineState reached = WaitForState(EngineState.Stopped, 5000);
                    if (reached == EngineState.Stopped)
                        Log("停止完成：受控停（QuickStop 路径）走完，已去使能。");
                    else
                    {
                        Log("停止未落 Stopped（" + FormatState(reached, _lastEStopLatch) + "）：" + DescribeDrive());
                        SetStatus("停止未完成：" + DescribeDrive(), Color.Firebrick);
                    }
                }
                catch (Exception ex)
                {
                    Log(LogLevel.Error, "[操作] 停止 失败：" + DescribeException(ex) +
                        (string.IsNullOrEmpty(ex.StackTrace) ? "" : "  " + FirstLines(ex.StackTrace, 3)));
                    SetStatus("停止失败：" + ex.Message, UiStyles.AlarmColor);
                }
                finally
                {
                    RequestButtonsRefresh();
                }
            });
        }

        private void EStopClicked(object sender, EventArgs e)
        {
            Log("[急停] 请求立即安全态：θ " + _lastThetaAbsDeg.ToString("F1") + "°，u " + _lastUPercent.ToString("F1") +
                "%，u=0、步进断使能");
            SetStatus("急停已下发：带外写 0x6040=0。确认机械安全后「复位」或「断开」。", Color.Firebrick);
            PendulumEngine engine = _engine;
            Task.Run(delegate
            {
                try
                {
                    engine.EmergencyStop();
                    Log("[急停] 已下发：0x6040=0 断使能（成败见引擎诊断行）。");
                }
                catch (Exception ex)
                {
                    Log("[急停] 下发异常：" + DescribeException(ex));
                }
            });
        }

        private void ResetClicked(object sender, EventArgs e)
        {
            RunOp("故障复位", "已受理", delegate
            {
                _engine.Stop();
                Log("[复位] 受控停进行中，清锁存后回到已停（已去使能）。");
                SetStatus("故障复位已受理：受控停进行中，等状态回到「已停」再确认机械安全、重新「使能」。");
            });
        }

        private void DisconnectClicked(object sender, EventArgs e)
        {
            RunOp("断开", delegate
            {
                _engine.Disconnect();
                Log("断开完成：停 PDO/计数采集 → 断 EtherCAT → 关计数通道。");
            });
        }

        private string DescribeBus()
        {
            try
            {
                EngineDiagnostics diag = _engine.Diagnostics;
                string cycle = diag.NativeTimingValid && diag.BusCycleHz > 0
                    ? (1000.0 / diag.BusCycleHz).ToString("F2") + " ms（" + diag.BusCycleHz.ToString("F0") + " Hz）"
                    : "不可用";
                return "WKC " + diag.ActualWkc + "/" + diag.ExpectedWkc + "，周期 " + cycle;
            }
            catch (Exception ex)
            {
                return "总线诊断读取失败：" + DescribeException(ex);
            }
        }

        private void ZeroPendulumClicked(object sender, EventArgs e)
        {
            RunOp("角度置零", "已受理", delegate
            {
                _engine.ZeroPendulum();
                if (_engine.State == EngineState.Disconnected)
                {
                    LogReject("Zero(角度置零)", REJECT_NOT_ENABLED, "总线已断开，角度置零未下发", null);
                    return;
                }
                Log("[标定] 角度置零已排队，θ 零点取当前下垂位。");
            });
        }

        // ================================================================ 标定与限位（原始计数）
        //
        // 本段是界面层唯一的「原始 0x6064 计数 ↔ φ 弧度」换算点：
        //   φ = (计数 − 零点计数) × 2π / 一圈计数
        // 界面只存 / 只显示原始计数；弧度只在这里换算，供控制层 SafetyLimits 使用。
        // 一圈计数取 EffectiveArmCountsPerRev()（控制层实读优先，读不到才用界面值）。

        /// <summary>原始计数 → φ 弧度（界面层唯一换算点）。一圈计数未标定时返回 NaN（不猜）。</summary>
        private double CountsToPhiRad(int rawCount)
        {
            return CountsToPhiRadAt(rawCount, ReadArmZero());
        }

        /// <summary>指定零点下的原始计数 → φ 弧度。改零点时要用旧 / 新两个零点各算一次。</summary>
        private double CountsToPhiRadAt(int rawCount, int zeroCount)
        {
            double cpr = EffectiveArmCountsPerRev();
            if (!(cpr > 0.0))
                return double.NaN;
            int delta = unchecked(rawCount - zeroCount);
            return delta * 2.0 * Math.PI / cpr;
        }

        /// <summary>φ 弧度 → 原始计数（与 <see cref="CountsToPhiRadAt"/> 互逆）。</summary>
        private int PhiRadToCountsAt(double rad, int zeroCount)
        {
            double cpr = EffectiveArmCountsPerRev();
            if (!(cpr > 0.0) || double.IsNaN(rad) || double.IsInfinity(rad))
                return zeroCount;
            double raw = zeroCount + rad / (2.0 * Math.PI) * cpr;
            if (raw >= int.MaxValue) return int.MaxValue;
            if (raw <= int.MinValue) return int.MinValue;
            return (int)Math.Round(raw, MidpointRounding.AwayFromZero);
        }

        private void ArmZeroCountChanged(object sender, EventArgs e)
        {
            if (_suppressCalibrationEvents)
                return;
            _armZeroDirty = true;
            ScheduleParamApply();
        }

        private void LimitCountsChanged(object sender, EventArgs e)
        {
            if (_suppressCalibrationEvents)
                return;
            _limitCountsDirty = true;
            ScheduleParamApply();
        }

        /// <summary>「设置 0 点」：取当前 0x6064 → 填进原始计数框 → 立刻写进控制层 → 落盘。</summary>
        private void SetArmZeroClicked(object sender, EventArgs e)
        {
            CancelArmCalibration("改为设置 0 点", false);
            int raw;
            if (!TryReadLiveArmPosition(out raw))
            {
                LogReject("SetArmZero(设置 0 点)", REJECT_NOT_ENABLED,
                    "0x6064 没有正在跑的实时值（未连接 / 未进 OP / 遥测停更），0 点未设置", null);
                SetStatus("0 点未设置：0x6064 没有实时值。", UiStyles.AlarmColor);
                return;
            }
            _suppressCalibrationEvents = true;
            try
            {
                SetNumber(_armZeroCountBox, raw);
            }
            finally
            {
                _suppressCalibrationEvents = false;
            }
            _armZeroDirty = false;
            if (!ApplyArmZero(raw, "捕获当前位置"))
                return;
            SaveParametersNow("设置 0 点");
        }

        /// <summary>
        /// 把 0 点写进控制层并读回验证；失败时保持旧值并把输入框还原（不假装成功）。
        /// <para>
        /// 软限位是**绝对物理计数**：改 0 点只换坐标原点，物理限位不搬 —— 写入前按旧零点算出限位计数，
        /// 写入后按新零点反算回弧度，所以同一段行程仍然被同两个位置夹住。除非这次是**首次**设 0 点
        /// （此前从未设过，没有可参照的物理位置），此时限位随原点落到新坐标系。
        /// 反算后的行程若超过输入合理性上界（控制层 SafetyLimits 校验），零点写入直接回滚。
        /// </para>
        /// </summary>
        private bool ApplyArmZero(int raw, string source)
        {
            EngineState state = _engine.State;
            if (state == EngineState.Enabled || state == EngineState.Swinging || state == EngineState.Balancing)
            {
                LogReject("SetArmZero(设置 0 点)", REJECT_INTERLOCK,
                    "当前 " + FormatState(state, _lastEStopLatch) + " 不能改 0 点（φ 基准一变位置指令会跳），写入被拒", null);
                SetStatus("0 点未写入：先「停止」去使能，再设置 0 点。", UiStyles.WarnOrange);
                RestoreArmZeroBox();
                return false;
            }

            int oldZero = _engine.ArmZeroCount;
            bool firstZero = !_engine.ArmZeroCountSet;
            int absMin = oldZero;
            int absMax = oldZero;
            bool pinLimits = !firstZero && TryGetAbsoluteLimitCounts(oldZero, out absMin, out absMax);

            _engine.SetArmZeroCount(raw);
            int applied = _engine.ArmZeroCount;
            if (applied != raw)
            {
                LogReject("SetArmZero(设置 0 点)", REJECT_OTHER,
                    "0 点未写入：控制层仍是 raw=" + applied + "（请求 " + raw + "），检查是否在使能流程中", null);
                SetStatus("0 点未写入：控制层仍是 raw=" + applied + "。", UiStyles.WarnOrange);
                RestoreArmZeroBox();
                return false;
            }

            if (pinLimits)
            {
                SafetyLimits candidate = _limitsShadow;
                candidate.PhiMinRad = CountsToPhiRadAt(absMin, raw);
                candidate.PhiMaxRad = CountsToPhiRadAt(absMax, raw);
                string limitReason;
                if (double.IsNaN(candidate.PhiMinRad) || double.IsNaN(candidate.PhiMaxRad) ||
                    !candidate.IsValid(out limitReason))
                {
                    _engine.SetArmZeroCount(oldZero);
                    LogReject("SetArmZero(设置 0 点)", REJECT_OTHER,
                        "0 点未写入：按新零点保住原物理限位（" + absMin.ToString("N0") + " / " +
                        absMax.ToString("N0") + "）会超出输入合理性上界，写入已回滚，限位与零点都保持原值", null);
                    SetStatus("0 点未写入：新零点会让限位超出输入合理性上界。先重新采集左右限位，再设 0 点。",
                        UiStyles.WarnOrange);
                    RestoreArmZeroBox();
                    return false;
                }
                _limitsShadow = candidate;
                _engine.SetSafetyLimits(candidate);
            }

            Log("[标定] 关节 0 点已设为 raw=" + raw + "（" + source + "）。" +
                (pinLimits
                    ? "左右限位按绝对计数保持不动（" + absMin.ToString("N0") + " / " + absMax.ToString("N0") + "）。"
                    : "首次设 0 点：限位随原点落到新坐标系。"));
            SetStatus("0 点已设为 raw=" + raw + "。");
            RefreshLimitCountFields();
            RefreshCalibrationCard();
            RefreshSafetyText();
            return true;
        }

        /// <summary>按给定零点把当前生效限位换算成绝对原始计数。一圈计数未标定时返回 false。</summary>
        private bool TryGetAbsoluteLimitCounts(int zeroCount, out int minRaw, out int maxRaw)
        {
            minRaw = zeroCount;
            maxRaw = zeroCount;
            double cpr = EffectiveArmCountsPerRev();
            if (!(cpr > 0.0))
                return false;
            minRaw = PhiRadToCountsAt(_limitsShadow.PhiMinRad, zeroCount);
            maxRaw = PhiRadToCountsAt(_limitsShadow.PhiMaxRad, zeroCount);
            return true;
        }

        private void RestoreArmZeroBox()
        {
            _suppressCalibrationEvents = true;
            try
            {
                SetNumber(_armZeroCountBox, _engine.ArmZeroCount);
            }
            finally
            {
                _suppressCalibrationEvents = false;
            }
        }

        /// <summary>「设置左 / 右限位」：取当前 0x6064，按原始计数写进对应限位并立刻下发。</summary>
        private void SetLeftLimitClicked(object sender, EventArgs e)
        {
            SetLimitFromCurrent(false);
        }

        private void SetRightLimitClicked(object sender, EventArgs e)
        {
            SetLimitFromCurrent(true);
        }

        private void SetLimitFromCurrent(bool upper)
        {
            CancelArmCalibration(upper ? "改为设置右限位" : "改为设置左限位", false);
            int raw;
            if (!TryReadLiveArmPosition(out raw))
            {
                LogReject("SetLimit(限位采集)", REJECT_NOT_ENABLED,
                    "0x6064 没有正在跑的实时值（未连接 / 未进 OP / 遥测停更），限位未采集", null);
                SetStatus("限位未采集：0x6064 没有实时值，先「连接」。", UiStyles.AlarmColor);
                return;
            }
            if (!ApplyLimitFromRaw(raw, upper, "捕获当前位置"))
                return;
            SaveParametersNow(upper ? "设置右限位" : "设置左限位");
        }

        /// <summary>
        /// 原始计数 → φ 弧度 → 写进 SafetyLimits。另一侧沿用当前生效值，避免拿可能正在编辑的旧框值互相打架。
        /// 成功返回 true。
        /// </summary>
        private bool ApplyLimitFromRaw(int raw, bool upper, string source)
        {
            double rad = CountsToPhiRad(raw);
            if (double.IsNaN(rad))
            {
                LogReject("SetLimit(限位采集)", REJECT_NOT_CALIBRATED,
                    "每圈计数未标定（=0），原始计数换算不出角度，限位未写入", null);
                SetStatus("限位未写入：先做一次「一圈标定」。", UiStyles.WarnOrange);
                return false;
            }
            double minRad = upper ? _limitsShadow.PhiMinRad : rad;
            double maxRad = upper ? rad : _limitsShadow.PhiMaxRad;
            if (!ApplyLimitsRad(minRad, maxRad, true, source + " raw=" + raw))
                return false;
            _limitCountsDirty = false;
            return true;
        }

        // ---------------------------------------------------------------- 一圈标定（手动转一圈）
        //
        // 单按钮三态：空闲 → 已置位（点一下开始）→ 待确认（转完再点，出结果）→ 写入（第三次点）。
        // 一圈计数 = |末 − 始|，差值按 32 位有符号回绕算（0x6064 越过 0x7FFFFFFF/0x80000000 也正确）。
        // 全程只按原始计数显示，不换算圈数 / 角度。

        private void ArmCalibrateClicked(object sender, EventArgs e)
        {
            if (_armCalibrationStage == ARM_CAL_ARMED)
            {
                FinishArmCalibrationMeasure();
                return;
            }
            if (_armCalibrationStage == ARM_CAL_PENDING)
            {
                CommitArmCalibration();
                return;
            }
            StartArmCalibration();
        }

        /// <summary>第一次点：进入校准态（按钮置位），记下起点原始计数。</summary>
        private void StartArmCalibration()
        {
            int raw;
            if (!TryReadLiveArmPosition(out raw))
            {
                LogReject("ArmCalibrate(一圈标定)", REJECT_NOT_ENABLED,
                    "0x6064 没有正在跑的实时值（未连接 / 未进 OP / 遥测停更），标定未开始", null);
                SetStatus("标定未开始：0x6064 没有实时值。", UiStyles.AlarmColor);
                return;
            }
            EngineState state = _engine.State;
            if (state != EngineState.Connected && state != EngineState.Stopped)
            {
                LogReject("ArmCalibrate(一圈标定)", REJECT_INTERLOCK,
                    "当前 " + FormatState(state, _lastEStopLatch) + " 不能手动转关节：先「停止」去使能再标定", null);
                SetStatus("标定未开始：先「停止」去使能。", UiStyles.WarnOrange);
                return;
            }
            _armCalibrationStage = ARM_CAL_ARMED;
            _armCalibrationStartRaw = raw;
            _armCalibrationLastRaw = raw;
            _armCalibrationLastRawValid = true;
            Log("[标定] 一圈标定已置位：起点 raw=" + raw + "。");
            SetStatus("标定已置位：起点 raw=" + raw + "。");
            RefreshCalibrationCard();
            RefreshButtons();
        }

        /// <summary>第二次点：读末位置 → 带符号差值 → 合理性检查 → 停在「待确认」，不落库。</summary>
        private void FinishArmCalibrationMeasure()
        {
            int endRaw;
            if (!TryReadLiveArmPosition(out endRaw))
            {
                LogReject("ArmCalibrate(一圈标定)", REJECT_NOT_ENABLED,
                    "0x6064 没有正在跑的实时值，取不到终点，标定保持置位（可再点一次「结束并计算」）", null);
                SetStatus("标定未结束：0x6064 没有实时值。", UiStyles.AlarmColor);
                return;
            }
            int delta = unchecked(endRaw - _armCalibrationStartRaw);
            double measured = Math.Abs((double)delta);
            double oldCpr = EffectiveArmCountsPerRev();

            // 合理性检查（不静默写坏值）：① 差值为 0 不写；② 与既有值差一个数量级以上 = 没转满 / 转多了。
            // 两种都保持置位，让用户继续转到正确位置再结束。
            if (!(measured > 0.0))
            {
                Log(LogLevel.Warn, "[标定] 一圈标定：测得 0 counts，未出结果，保持置位。");
                SetStatus("测得 0 counts，保持置位。", UiStyles.WarnOrange);
                return;
            }
            if (oldCpr > 0.0 && (measured < oldCpr * 0.1 || measured > oldCpr * 10.0))
            {
                Log(LogLevel.Warn,
                    "[标定] 一圈标定：测得 " + measured.ToString("N0") + " counts，既有 " +
                    oldCpr.ToString("N0") + "（" + (measured / oldCpr).ToString("F2", CultureInfo.InvariantCulture) +
                    " 倍，超出 0.1–10 倍），视为没转满 / 转多了，保持置位。");
                SetStatus("测得 " + measured.ToString("N0") + " counts（既有 " + oldCpr.ToString("N0") +
                    "，差 " + (measured / oldCpr).ToString("F2", CultureInfo.InvariantCulture) +
                    " 倍）：超出 0.1–10 倍，保持置位。", UiStyles.WarnOrange);
                return;
            }
            if (measured > int.MaxValue)
            {
                Log(LogLevel.Warn, "[标定] 一圈标定：测得 " + measured.ToString("N0") + " counts 超出可表示范围，保持置位。");
                SetStatus("测得值超出可表示范围，保持置位。", UiStyles.WarnOrange);
                return;
            }

            _armCalibrationMeasuredCounts = (int)Math.Round(measured, MidpointRounding.AwayFromZero);
            _armCalibrationStage = ARM_CAL_PENDING;
            _armCalibrationLastRawValid = false;
            Log("[标定] 一圈标定已算出：Δraw=" + delta + " → 一圈 " +
                _armCalibrationMeasuredCounts.ToString("N0") + " counts（待确认写入）。");
            SetStatus("测得一圈 = " + _armCalibrationMeasuredCounts.ToString("N0") + " counts（待确认）。");
            RefreshCalibrationCard();
            RefreshButtons();
        }

        /// <summary>第三次点：把测得的原始计数写进控制层并落盘（用户已手动确认）。</summary>
        private void CommitArmCalibration()
        {
            int cpr = _armCalibrationMeasuredCounts;
            if (cpr <= 0)
            {
                CancelArmCalibration("测得一圈计数为 0", true);
                return;
            }
            // 交叉校验基准要在写入前取：写入会按测得的 counts/圈 反推细分数，事后就比不出来了。
            double theoryBefore = _microStepBox == null
                ? 0.0
                : (double)(MOTOR_FULL_STEPS_PER_REV * _microStepBox.Value);
            double oldCpr = EffectiveArmCountsPerRev();
            _engine.SetArmCountsPerRev(cpr);
            if (_engine.ArmCountsPerRev != cpr)
            {
                LogReject("ArmCalibrate(一圈标定)", REJECT_INTERLOCK,
                    "测得的一圈计数 " + cpr + " 未写入控制层（状态 " + FormatState(_engine.State, _lastEStopLatch) +
                    " 不允许改标定），旧值保留，标定保持在待确认", null);
                SetStatus("未写入：当前状态不允许改标定，先「停止」再点「确认写入」。", UiStyles.WarnOrange);
                return;
            }
            ApplyArmCountsPerRev(cpr, null, "手动一圈 raw " + _armCalibrationStartRaw);
            WarnIfCalibrationOffStepTheory(cpr, theoryBefore, oldCpr);

            _armCalibrationStage = ARM_CAL_IDLE;
            _armCalibrationLastRawValid = false;
            Log("[标定] 一圈标定已写入：" + cpr.ToString("N0") + " counts（已落盘）。");
            SetStatus("一圈计数已写入：" + cpr.ToString("N0") + " counts。");
            SaveParametersNow("一圈标定");
            RefreshCalibrationCard();
            RefreshButtons();
        }

        /// <summary>
        /// 测得的 counts/圈 与「200 × 细分」理论值差 &gt;2%（或与旧标定值差 &gt;20%）时报警。
        /// 一圈计数与「200 × 细分」理论值的交叉校验 —— 现在只有这一处测一圈计数。只报警，不阻止写入。
        /// </summary>
        private void WarnIfCalibrationOffStepTheory(int cpr, double theory, double oldCpr)
        {
            string warning = null;
            if (theory > 0.0)
            {
                double diffPct = Math.Abs(cpr - theory) / theory * 100.0;
                if (diffPct > 2.0)
                {
                    warning = "测得 " + cpr.ToString("N0") + " counts/圈，与「200 × 细分 = " +
                        theory.ToString("N0") + "」差 " + diffPct.ToString("F2", CultureInfo.InvariantCulture) +
                        "%（>2%）：先核对细分 / 减速比，再确认这次是否真的转满一圈。";
                }
            }
            if (warning == null && oldCpr > 0.0)
            {
                double diffPct = (cpr - oldCpr) / oldCpr * 100.0;
                if (Math.Abs(diffPct) > 20.0)
                {
                    warning = "测得 " + cpr.ToString("N0") + " counts/圈，与既有 " + oldCpr.ToString("N0") +
                        " 差 " + diffPct.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) +
                        "%：已按测得值写入，若既有值才对请重测。";
                }
            }
            if (warning == null)
                return;
            Log(LogLevel.Warn, "[标定] " + warning);
            SetStatus(warning, UiStyles.WarnOrange);
        }

        /// <summary>终止标定会话（logIt = true 时把原因写进日志与状态行）。</summary>
        private void CancelArmCalibration(string reason, bool logIt)
        {
            if (_armCalibrationStage == ARM_CAL_IDLE)
                return;
            _armCalibrationStage = ARM_CAL_IDLE;
            _armCalibrationLastRawValid = false;
            _armCalibrationMeasuredCounts = 0;
            if (logIt)
            {
                Log(LogLevel.Warn, "[标定] 一圈标定已结束（未写入）：" + reason + "。旧值保留。");
                SetStatus("标定未写入：" + reason + "，旧值保留。", UiStyles.WarnOrange);
            }
            RefreshCalibrationCard();
            RefreshButtons();
        }

        /// <summary>标定进行中把当前累计原始计数差值记下来（不改变任何参数）。</summary>
        private void UpdateArmCalibration()
        {
            if (_armCalibrationStage != ARM_CAL_ARMED)
                return;
            EngineState state = _engine.State;
            if (state != EngineState.Connected && state != EngineState.Stopped)
            {
                CancelArmCalibration("状态变为 " + FormatState(state, _lastEStopLatch), true);
                return;
            }
            PendulumTelemetry telemetry;
            if (!TryReadTelemetry(out telemetry) || telemetry.TimestampTicks <= 0)
                return;
            long age = Stopwatch.GetTimestamp() - telemetry.TimestampTicks;
            if (age < 0 || age > (long)(Stopwatch.Frequency * LIVE_ARM_FRESH_MS / 1000.0))
                return;
            _armCalibrationLastRaw = telemetry.ArmPositionCount;
            _armCalibrationLastRawValid = true;
        }

        private bool TryReadLiveArmPosition(out int raw)
        {
            raw = 0;
            PendulumTelemetry telemetry;
            if (!TryReadTelemetry(out telemetry) || telemetry.TimestampTicks <= 0)
                return false;
            long age = Stopwatch.GetTimestamp() - telemetry.TimestampTicks;
            if (age < 0 || age > (long)(Stopwatch.Frequency * LIVE_ARM_FRESH_MS / 1000.0))
                return false;
            raw = telemetry.ArmPositionCount;
            return true;
        }

        // ================================================================ 参数（写进控制层）

        private void PidParamChanged(object sender, EventArgs e)
        {
            if (_suppressParamEvents)
                return;
            _pidDirty = true;
            ScheduleParamApply();
        }

        private void PumpParamChanged(object sender, EventArgs e)
        {
            if (_suppressParamEvents)
                return;
            _pumpDirty = true;
            ScheduleParamApply();
        }

        private void PendulumCprChanged(object sender, EventArgs e)
        {
            if (_suppressParamEvents)
                return;
            _cprDirty = true;
            ScheduleParamApply();
        }

        /// <summary>每圈计数变化 → 反推细分数（细分 = 每圈计数 / 200，取整）。两个框都可手改。</summary>
        private void ArmCprConvChanged(object sender, EventArgs e)
        {
            if (_suppressParamEvents)
                return;
            if (!_suppressConvEvents && _microStepBox != null)
            {
                _suppressConvEvents = true;
                try
                {
                    SetNumber(_microStepBox,
                        Math.Round((double)_armCprConvBox.Value / (double)MOTOR_FULL_STEPS_PER_REV));
                }
                finally
                {
                    _suppressConvEvents = false;
                }
            }
            if (_armCprConvBox.Value > 0)
                _persistedArmCountsPerRev = (int)_armCprConvBox.Value;
            UpdateStepCountsLabel();
            RefreshLimitCountFields();
        }

        /// <summary>细分数变化 → 每转计数 = 200 × 细分数（1.8°/步 → 200 整步/圈）。</summary>
        private void MicroStepChanged(object sender, EventArgs e)
        {
            if (_suppressParamEvents)
                return;
            if (!_suppressConvEvents && _armCprConvBox != null)
            {
                _suppressConvEvents = true;
                try
                {
                    SetNumber(_armCprConvBox, (double)(MOTOR_FULL_STEPS_PER_REV * _microStepBox.Value));
                }
                finally
                {
                    _suppressConvEvents = false;
                }
            }
            if (_armCprConvBox != null && _armCprConvBox.Value > 0)
                _persistedArmCountsPerRev = (int)_armCprConvBox.Value;
            UpdateStepCountsLabel();
            RefreshLimitCountFields();
        }

        private void UpdateStepCountsLabel()
        {
            if (_stepCountsLabel == null || _microStepBox == null || _armCprConvBox == null)
                return;
            UiStyles.SetLabel(_stepCountsLabel,
                "200 × " + _microStepBox.Value.ToString("0") + " = " +
                _armCprConvBox.Value.ToString("N0") + " counts/圈");
        }

        private void ScheduleParamApply()
        {
            if (_paramApplyTimer == null)
                return;
            _paramApplyTimer.Stop();
            _paramApplyTimer.Start();
        }

        private void OnParamApplyTick(object sender, EventArgs e)
        {
            _paramApplyTimer.Stop();
            if (_pidDirty)
            {
                _pidDirty = false;
                ApplyPidParams();
            }
            if (_pumpDirty)
            {
                _pumpDirty = false;
                ApplyPumpParams();
            }
            if (_cprDirty)
            {
                _cprDirty = false;
                ApplyPendulumCpr((double)_pendulumCprBox.Value, "输入框");
            }
            // 标定卡：手输原始计数同样 250 ms 去抖后立刻生效（点击即用，不再要二次确认）。
            if (_armZeroDirty)
            {
                _armZeroDirty = false;
                ApplyArmZero((int)_armZeroCountBox.Value, "手输原始计数");
            }
            if (_limitCountsDirty)
            {
                _limitCountsDirty = false;
                ApplyLimitsFromCountBoxes();
            }
        }

        /// <summary>手输左 / 右限位的原始计数 → 度 → SafetyLimits。左右一起取，保持互相约束。</summary>
        private void ApplyLimitsFromCountBoxes()
        {
            int minRaw = (int)_limitMinCountsBox.Value;
            int maxRaw = (int)_limitMaxCountsBox.Value;
            double minRad = CountsToPhiRad(minRaw);
            double maxRad = CountsToPhiRad(maxRaw);
            if (double.IsNaN(minRad) || double.IsNaN(maxRad))
            {
                LogReject("SetLimit(手输计数)", REJECT_NOT_CALIBRATED,
                    "每圈计数未标定（=0），原始计数换算不出角度，限位未写入", null);
                SetStatus("限位未写入：先做一次「一圈标定」。", UiStyles.WarnOrange);
                return;
            }
            if (!ApplyLimitsRad(minRad, maxRad, true, "手输原始计数 " + minRaw + " / " + maxRaw))
                RefreshLimitCountFields();
        }

        /// <summary>卡片④：外环 Ka / Kad / Kai 写进 BalancePid（控制层双缓冲，下一拍顶换）。</summary>
        private void ApplyPidParams()
        {
            PidGains gains = _pidShadow;
            gains.Ka = (double)_kpBox.Value;
            gains.Kad = (double)_kiBox.Value;
            gains.Kai = (double)_kdBox.Value;
            // Ka 低于 g/l 时闭环常数项仍在右半平面：这不是"调得不好"，是结构上稳不住，必须拒绝。
            if (!(gains.Ka > PidGains.GravityOverPendulumLength))
            {
                LogReject("SetBalancePid(PID 参数)", REJECT_OTHER,
                    "外环 Ka=" + UiStyles.Gain(gains.Ka) +
                    " 未写入：Ka 必须大于 g/l ≈ " + PidGains.GravityOverPendulumLength.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "，否则任何关节动作都稳不住", null);
                SetStatus("PID 参数未写入：Ka 必须大于 g/l ≈ " + PidGains.GravityOverPendulumLength.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "，否则任何关节动作都稳不住。", UiStyles.WarnOrange);
                return;
            }
            // Kad=0 会被控制层按默认值补齐，界面不能显示一个控制层没在用的值。
            if (!(gains.Kad > 0))
            {
                LogReject("SetBalancePid(PID 参数)", REJECT_OTHER, "外环 Kad=0 未写入：Kad 必须大于 0", null);
                SetStatus("PID 参数未写入：Kad 必须大于 0。", UiStyles.WarnOrange);
                return;
            }
            string reason;
            if (!gains.IsValid(out reason))
            {
                LogReject("SetBalancePid(PID 参数)", REJECT_OTHER, "PID 参数无效，未写入：" + reason, null);
                SetStatus("PID 参数无效，未写入：" + reason, UiStyles.WarnOrange);
                return;
            }
            _pidShadow = gains;
            _engine.SetBalancePid(gains);
            UpdatePidLawHint();
            RefreshUFullScale();
        }

        /// <summary>卡片④：把泵增益 / 目标幅度 / 泵频 / 相位写进 SwingUpParams。</summary>
        private void ApplyPumpParams()
        {
            PumpParameters pump = PumpParameters.From(_swingShadow);
            pump.Ke = (double)_keBox.Value;
            pump.PumpAmpDeg = (double)_pumpAmpBox.Value;
            pump.PumpHz = (double)_pumpFreqBox.Value;
            pump.PhaseOffsetDeg = (double)_pumpPhaseBox.Value;
            string reason;
            if (!pump.IsValid(out reason))
            {
                LogReject("SetSwingUp(能量泵)", REJECT_OTHER, "泵参数无效，未写入：" + reason, null);
                SetStatus("能量泵参数无效，未写入：" + reason, UiStyles.WarnOrange);
                UpdatePumpStatusLabel();
                return;
            }
            if (_engine.State == EngineState.Swinging)
            {
                LogReject("SetSwingUp(能量泵)", REJECT_INTERLOCK, "起摆中，泵参数未改", null);
                SetStatus("起摆中：泵参数暂不修改（等起摆结束再改）。", UiStyles.WarnOrange);
                UpdatePumpStatusLabel();
                return;
            }
            SwingUpParams p = _swingShadow;
            pump.ApplyTo(ref p);
            if (!p.IsValid(out reason))
            {
                LogReject("SetSwingUp(能量泵)", REJECT_OTHER, "换算后的控制层泵参数无效，未写入：" + reason, null);
                SetStatus("能量泵参数换算失败，未写入：" + reason, UiStyles.WarnOrange);
                UpdatePumpStatusLabel();
                return;
            }
            _swingShadow = p;
            _engine.SetSwingUpParams(p);
            if (_persistedExtras != null)
                _persistedExtras.Pump = pump;
            UpdatePumpStatusLabel();
        }

        /// <summary>
        /// 把软限位写进 SafetyLimits（控制环每拍 Clamp 目标角）。调用方已把原始计数换算成弧度
        /// （<see cref="CountsToPhiRad"/> 是唯一换算点），这里只做校验与下发。
        /// </summary>
        private bool ApplyLimitsRad(double minRad, double maxRad, bool logWidening, string source)
        {
            if (!(minRad < maxRad))
            {
                LogReject("SetSafetyLimits(软限位)", REJECT_OTHER,
                    "左限位对应计数必须小于右限位（当前 " + minRad.ToString("F4") + " / " +
                    maxRad.ToString("F4") + " rad），未写入", null);
                SetStatus("限位未写入：左限位必须小于右限位。", UiStyles.WarnOrange);
                return false;
            }
            SafetyLimits s = _limitsShadow;
            bool widened = minRad < s.PhiMinRad || maxRad > s.PhiMaxRad;
            int oldMinRaw = PhiRadToCountsAt(s.PhiMinRad, ReadArmZero());
            int oldMaxRaw = PhiRadToCountsAt(s.PhiMaxRad, ReadArmZero());
            s.PhiMinRad = minRad;
            s.PhiMaxRad = maxRad;
            string reason;
            if (!s.IsValid(out reason))
            {
                LogReject("SetSafetyLimits(软限位)", REJECT_OTHER, "软限位无效，未写入：" + reason, null);
                SetStatus("限位未写入：" + reason, UiStyles.WarnOrange);
                return false;
            }
            _limitsShadow = s;
            _engine.SetSafetyLimits(s);
            int minRaw = PhiRadToCountsAt(minRad, ReadArmZero());
            int maxRaw = PhiRadToCountsAt(maxRad, ReadArmZero());
            string text = minRaw.ToString("N0") + " ~ " + maxRaw.ToString("N0") + " counts";
            string pending = _engine.State == EngineState.Disconnected ? "（未连接：连接后生效）" : "";
            Log("限位已下发：" + text + pending + "（" + source + "）。");
            if (widened && logWidening)
            {
                Log(LogLevel.Warn, "限位被放宽：原 " + oldMinRaw.ToString("N0") + " ~ " +
                    oldMaxRaw.ToString("N0") + " counts，现 " + text + "（放宽已留痕）。");
            }
            SetStatus("限位已下发：" + text + pending + "。");
            RefreshLimitCountFields();
            RefreshSafetyText();
            return true;
        }

        private void UpdatePumpStatusLabel()
        {
            if (_pumpStatusLabel == null)
                return;
            PumpParameters pump = PumpParameters.From(_swingShadow);
            string text = "已下发 k_e=" + UiStyles.Gain(pump.Ke) + "\r\n" +
                pump.PumpAmpDeg.ToString("F1") + "° · " + pump.PumpHz.ToString("F2") + " Hz · 相位 " + pump.PhaseOffsetDeg.ToString("F1") + "°";
            bool swinging = _engine.State == EngineState.Swinging;
            UiStyles.SetLabelColored(_pumpStatusLabel, text, swinging ? UiStyles.WarnOrange : UiStyles.CaptionText);
        }

        /// <summary>
        /// 把当前生效的限位回填到标定卡的两个原始计数框（弧度 → 原始计数，唯一换算点在 CountsToPhiRad / PhiRadToCountsAt）。
        /// 正在编辑的框不覆盖（避免和用户输入打架）；CPR 未标定时填 0 并保持可编辑。
        /// </summary>
        private void RefreshLimitCountFields()
        {
            if (_limitMinCountsBox == null || _limitMaxCountsBox == null)
                return;
            int zero = ReadArmZero();
            _suppressCalibrationEvents = true;
            try
            {
                if (!_limitMinCountsBox.Focused)
                    SetNumber(_limitMinCountsBox, PhiRadToCountsAt(_limitsShadow.PhiMinRad, zero));
                if (!_limitMaxCountsBox.Focused)
                    SetNumber(_limitMaxCountsBox, PhiRadToCountsAt(_limitsShadow.PhiMaxRad, zero));
            }
            finally
            {
                _suppressCalibrationEvents = false;
            }
        }

        private double EffectiveArmCountsPerRev()
        {
            try
            {
                int resolved = _engine.ResolvedArmCountsPerRev;
                if (resolved > 0)
                    return resolved;
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref _readErrors) <= UI_LOG_ERROR_LIMIT)
                    Log(LogLevel.Warn, "读一圈标定失败，换算用界面值：" + DescribeException(ex));
            }
            double ui = _armCprConvBox == null ? (double)DEFAULT_ARM_COUNTS_PER_REV : (double)_armCprConvBox.Value;
            return ui > 0.0 ? ui : (double)DEFAULT_ARM_COUNTS_PER_REV;
        }

        /// <summary>内环 PID 对话框：只改 Kpφ / Kiφ / Kdφ，外环三项以卡片④为准。</summary>
        private void PidTuningClicked(object sender, EventArgs e)
        {
            using (PidTuningDialog dialog = new PidTuningDialog(_pidShadow))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;
                PidGains gains;
                string error;
                if (!dialog.TryGetGains(out gains, out error))
                {
                    LogReject("SetBalancePid(内环调参)", REJECT_OTHER, "内环 PID 参数无效，未写入：" + error, null);
                    SetStatus("内环 PID 参数无效，未写入：" + error, UiStyles.WarnOrange);
                    return;
                }
                _pidShadow = gains;
                _engine.SetBalancePid(gains);
                Log("内环 PID 已应用：Kpφ=" + UiStyles.Gain(gains.KpPhi) + " Kiφ=" + UiStyles.Gain(gains.KiPhi) +
                    " Kdφ=" + UiStyles.Gain(gains.KdPhi) + "（外环以 PID 参数卡为准）。");
                SetStatus("内环 PID 已应用。");
                SaveParametersNow("内环 PID 调参");
            }
        }

        // ================================================================ 持久化

        private void AutoLoadParams()
        {
            string path = ParamStore.DefaultPath;
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            PersistedExtras extras;
            string deniPath;
            string note;
            string error;
            bool ok = ParamStore.TryLoad(path, _engine.DeniPath,
                out pid, out swing, out limits, out extras, out deniPath, out note, out error);
            if (!ok)
            {
                _persistedExtras = PersistedExtras.CreateDefault((double)DEFAULT_ARM_COUNTS_PER_REV);
                // 结局记进共享状态（CLI status 行同源），并让界面「参数」读数也说出来：
                // 只写日志的话，用户看到的还是出厂值，不知道自己的参数整份被拒。
                ParamStore.ReportDefaultFileLoad(path, false, error, null);
                if (File.Exists(path))
                {
                    Log(LogLevel.Error, "[参数] 启动自动载入参数失败（已回退控制层默认值）：" + error);
                    if (_paramSavedLabel != null)
                        UiStyles.SetLabelColored(_paramSavedLabel, "载入失败（默认值）", UiStyles.WarnOrange);
                }
                else
                {
                    Log("[参数] 未找到参数文件（首次运行），使用控制层默认值：" + path);
                }
                return;
            }
            ParamStore.ReportDefaultFileLoad(path, true, null, note);

            // 旧参数文件缺加速度律字段时按唯一规则补齐（PidGains.ResolveAccelerationLaw），
            // 界面与后续保存必须用补齐后的值，不能把 0 显示/写回。
            bool legacyPidGains = !pid.HasAccelerationLawGains();
            if (pid.ResolveAccelerationLaw() && legacyPidGains)
                Log(LogLevel.Warn, "外环增益为旧版位置映射律参数，不可换算，已用默认 Ka=500/Kad=55/Kai=0，请重新整定");
            _engine.SetBalancePid(pid);
            _engine.SetSwingUpParams(swing);
            _engine.SetSafetyLimits(limits);
            _pidShadow = pid;
            _swingShadow = swing;
            _limitsShadow = limits;
            _persistedExtras = extras ?? PersistedExtras.CreateDefault((double)DEFAULT_ARM_COUNTS_PER_REV);

            ApplyCalibrationFromFile(_persistedExtras.Calibration, false);
            if (_persistedExtras.Captures != null)
                _engine.ImportCaptureRecords(_persistedExtras.Captures);

            _suppressParamEvents = true;
            FillPidBoxes();
            FillPumpBoxes();
            _suppressParamEvents = false;
            UpdatePumpStatusLabel();
            FillCalibrationFields();
            RefreshLimitCountFields();
            RefreshUFullScale();
            RefreshSafetyText();
            LoadInitialCpr();

            if (_persistedExtras.Identify != null && _persistedExtras.Identify.HasResult)
            {
                Log("已载入上次参数自测：f_n=" + _persistedExtras.Identify.NaturalFreqHz.ToString("F3") +
                    " Hz，置信度 " + _persistedExtras.Identify.Confidence.ToString("F2"));
            }
            Log("[参数] 参数已自动载入：" + path +
                (_persistedExtras.SavedAtUtc.HasValue
                    ? "（保存于 " + _persistedExtras.SavedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + "）"
                    : ""));
            UpdateParamSavedLabel("参数已载入", _persistedExtras.SavedAtUtc.HasValue
                ? _persistedExtras.SavedAtUtc.Value.ToLocalTime()
                : DateTime.Now);
            if (!string.IsNullOrEmpty(note))
                Log(LogLevel.Warn, note);
        }

        private void ApplyCalibrationFromFile(CalibrationParameters calibration, bool force)
        {
            if (calibration == null)
                return;
            if (calibration.ArmCountsPerRev > 0)
                _persistedArmCountsPerRev = calibration.ArmCountsPerRev;
            // 关节 0 点（原始计数）：只有文件里明确 set 过才恢复；旧文件没这个键就保持「首次使能取当前位置」。
            if (calibration.HasArmZeroCount)
            {
                _engine.SetArmZeroCount(calibration.ArmZeroCount);
                if (_engine.ArmZeroCount != calibration.ArmZeroCount)
                {
                    Log(LogLevel.Warn, "参数文件里的关节 0 点 raw=" + calibration.ArmZeroCount +
                        " 未写入（当前 " + FormatState(_engine.State, _lastEStopLatch) + " 不允许改零点），控制层仍是 raw=" +
                        _engine.ArmZeroCount + "。");
                }
                else
                {
                    Log("标定已按参数文件恢复：关节 0 点 raw=" + calibration.ArmZeroCount + "（原始 0x6064 计数）。");
                }
            }
            if (!(calibration.PendulumCpr > 0))
                return;

            double fileCpr = calibration.PendulumCpr;
            // 旧参数文件里的 600 是 GC1502 脉冲计数口径（不乘 4）；GC1602 是 AB 四倍频，同一机械
            // 每转 = 600 线 × 4 = 2400。直接沿用 600 会让 θ 偏 4 倍，这里按台架新口径迁移并留痕。
            double legacyGc1502Cpr = 600.0;
            if (Math.Abs(fileCpr - legacyGc1502Cpr) < 1e-9)
            {
                double migrated = CalibrationParameters.CreateDefault().PendulumCpr;
                Log(LogLevel.Warn, "参数文件里的杆每转计数 600 是 GC1502 脉冲口径（旧值），" +
                    "已按 GC1602 AB 四倍频口径迁移为 " + migrated.ToString("0.###") + "（600 线 × 4）。");
                fileCpr = migrated;
            }

            double current = _engine.PendulumCountsPerRev;
            bool apply = force || !_engine.PendulumCountsPerRevExplicit;
            if (!apply)
            {
                if (Math.Abs(current - fileCpr) > 1e-6)
                {
                    Log(LogLevel.Warn, "参数文件里的杆每转计数 " + fileCpr.ToString("0.###") +
                        " 与本次显式 --pendulum-cpr " + current.ToString("0.###") + " 不同：以显式启动值为准。");
                }
                return;
            }
            if (Math.Abs(current - fileCpr) < 1e-6)
                return;

            _engine.PendulumCountsPerRev = fileCpr;
            double applied = _engine.PendulumCountsPerRev;
            if (Math.Abs(applied - fileCpr) > 1e-6)
            {
                LogReject("Calibrate(参数文件)", REJECT_OTHER,
                    "杆每转计数未写入（当前 " + FormatState(_engine.State, _lastEStopLatch) + " 不允许改标定），仍是 " +
                    applied.ToString("0.###") + "，文件值 " + fileCpr.ToString("0.###"), null);
                return;
            }
            Log("标定已按参数文件恢复：杆每转计数 = " + applied.ToString("0.###") + "。");
        }

        private PersistedExtras BuildPersistedExtras()
        {
            PersistedExtras extras = _persistedExtras ??
                PersistedExtras.CreateDefault((double)DEFAULT_ARM_COUNTS_PER_REV);

            extras.Pump = PumpParameters.From(_swingShadow);
            if (extras.Identify == null)
                extras.Identify = new IdentifyParameters();
            extras.SoftLimits = SoftLimitParameters.From(_limitsShadow, EffectiveArmCountsPerRev());

            if (extras.Calibration == null)
                extras.Calibration = CalibrationParameters.CreateDefault();
            double pendulumCpr = _engine.PendulumCountsPerRev;
            if (pendulumCpr > 0)
                extras.Calibration.PendulumCpr = pendulumCpr;
            else if (!(extras.Calibration.PendulumCpr > 0))
                extras.Calibration.PendulumCpr = CalibrationParameters.CreateDefault().PendulumCpr;
            if (_armCprConvBox != null && _armCprConvBox.Value > 0)
                extras.Calibration.ArmCountsPerRev = (int)_armCprConvBox.Value;
            else if (extras.Calibration.ArmCountsPerRev <= 0)
                extras.Calibration.ArmCountsPerRev = (int)DEFAULT_ARM_COUNTS_PER_REV;
            // 关节减速比：控制层只在构造期生效，这里记录当前生效值，下次入口（Program）读回并应用。
            double gear = _engine.ArmGearRatio;
            if (gear > 0 && !double.IsNaN(gear) && !double.IsInfinity(gear))
                extras.Calibration.ArmGearRatio = gear;
            // 关节零点是原始 0x6064 计数，原样落盘；没设过（ArmZeroCountSet=false）就不写，
            // 保持「使能首次归零取当前位置」的老语义，不凭空造一个零点。
            if (_engine.ArmZeroCountSet)
            {
                extras.Calibration.HasArmZeroCount = true;
                extras.Calibration.ArmZeroCount = _engine.ArmZeroCount;
            }
            else
            {
                extras.Calibration.HasArmZeroCount = false;
            }

            extras.Captures = new List<CaptureRecord>(_engine.CaptureRecordsSnapshot());
            extras.ClampCaptures();
            return extras;
        }

        private void FlushPendingParamEdits()
        {
            if (_paramApplyTimer != null)
                _paramApplyTimer.Stop();
            if (_pidDirty)
            {
                _pidDirty = false;
                ApplyPidParams();
            }
            if (_pumpDirty)
            {
                _pumpDirty = false;
                ApplyPumpParams();
            }
            if (_cprDirty)
            {
                _cprDirty = false;
                ApplyPendulumCpr((double)_pendulumCprBox.Value, "保存前提交");
            }
            if (_armZeroDirty)
            {
                _armZeroDirty = false;
                ApplyArmZero((int)_armZeroCountBox.Value, "保存前提交");
            }
            if (_limitCountsDirty)
            {
                _limitCountsDirty = false;
                ApplyLimitsFromCountBoxes();
            }
        }

        private bool SaveParametersNow(string reason)
        {
            return SaveParametersTo(ParamStore.DefaultPath, reason);
        }

        /// <summary>
        /// 原子保存到指定路径（默认 furuta_params.json）。抽成带 path 的入口，自检程序可在临时目录验证落盘，
        /// 不碰现场参数文件。失败路径都写可读日志，不空吞、不假装成功。
        /// </summary>
        internal bool SaveParametersTo(string path, string reason)
        {
            if (_savingParams)
                return false;
            _savingParams = true;
            try
            {
                FlushPendingParamEdits();
                PersistedExtras extras = BuildPersistedExtras();
                string error;
                if (!ParamStore.Save(path, _pidShadow, _swingShadow, _limitsShadow,
                        _engine.DeniPath, extras, out error))
                {
                    Log(LogLevel.Error, "[参数] 参数保存失败（" + reason + "）：" + error);
                    SetStatus("参数保存失败：" + error, UiStyles.AlarmColor);
                    return false;
                }
                _persistedExtras = extras;
                UpdateParamSavedLabel("参数已保存", DateTime.Now);
                Log("[参数] 参数已保存（" + reason + "）：" + path +
                    " · 捕获记录 " + (extras.Captures == null ? 0 : extras.Captures.Count) + " 条");
                return true;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, "参数保存异常（" + reason + "）：" + DescribeException(ex));
                SetStatus("参数保存异常：" + ex.Message, UiStyles.AlarmColor);
                return false;
            }
            finally
            {
                _savingParams = false;
            }
        }

        private void UpdateParamSavedLabel(string prefix, DateTime time)
        {
            if (_paramSavedLabel == null)
                return;
            UiStyles.SetLabelColored(_paramSavedLabel, prefix + " " + time.ToString("HH:mm:ss"), UiStyles.OkGreen);
        }

        private void AttachParamCommitHandlers()
        {
            NumericUpDown[] boxes =
            {
                _kpBox, _kiBox, _kdBox,
                _keBox, _pumpAmpBox, _pumpFreqBox, _pumpPhaseBox,
                _limitMinCountsBox, _limitMaxCountsBox, _armCprConvBox, _microStepBox, _pendulumCprBox,
                _armZeroCountBox
            };
            for (int i = 0; i < boxes.Length; i++)
            {
                if (boxes[i] == null) continue;
                boxes[i].Leave += ParamBoxCommitted;
                boxes[i].KeyDown += ParamBoxKeyDown;
            }
        }

        private void ParamBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
                return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            ParamBoxCommitted(sender, EventArgs.Empty);
        }

        private void ParamBoxCommitted(object sender, EventArgs e)
        {
            try
            {
                NumericUpDown box = sender as NumericUpDown;
                FlushPendingParamEdits();
                if (box == _armCprConvBox || box == _microStepBox)
                {
                    UpdateStepCountsLabel();
                    RefreshLimitCountFields();
                    Log("一圈换算已更新：细分 " + _microStepBox.Value.ToString("0") +
                        " → 每转计数 " + _armCprConvBox.Value.ToString("0") +
                        "（200 × 细分，1.8°/步）。");
                }
                if (box == _kpBox || box == _kiBox || box == _kdBox)
                {
                    Log("PID 外环已应用：Ka=" + UiStyles.Gain(_pidShadow.Ka) +
                        " Kad=" + UiStyles.Gain(_pidShadow.Kad) +
                        " Kai=" + UiStyles.Gain(_pidShadow.Kai) + "（下一拍顶换）。");
                }
                if (box == _keBox || box == _pumpAmpBox || box == _pumpFreqBox || box == _pumpPhaseBox)
                {
                    PumpParameters pump = PumpParameters.From(_swingShadow);
                    Log("能量泵参数已应用：k_e=" + UiStyles.Gain(pump.Ke) +
                        " 幅度=" + pump.PumpAmpDeg.ToString("F1") + "°" +
                        " 频率=" + pump.PumpHz.ToString("F2") + " Hz" +
                        " 相位=" + pump.PhaseOffsetDeg.ToString("F1") + "°（下一拍顶换）。");
                }
                if (box == _armZeroCountBox)
                {
                    Log("标定：0 点原始计数已提交 raw=" + _engine.ArmZeroCount + "。");
                }
                if (box == _limitMinCountsBox || box == _limitMaxCountsBox)
                {
                    Log("标定：限位原始计数已提交 " + _limitMinCountsBox.Value.ToString("N0") +
                        " ~ " + _limitMaxCountsBox.Value.ToString("N0") + " counts。");
                }
                SaveParametersNow("参数提交");
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, "参数提交失败：" + DescribeException(ex));
            }
        }

        /// <summary>把杆每转计数写进控制层，并读回验证是否真的生效；拒绝时把输入框还原成控制层值。</summary>
        private bool ApplyPendulumCpr(double cpr, string source)
        {
            _engine.PendulumCountsPerRev = cpr;
            double applied = _engine.PendulumCountsPerRev;
            if (Math.Abs(applied - cpr) > 1e-6)
            {
                LogReject("Calibrate(杆标定)", REJECT_OTHER,
                    "杆每转计数未写入：当前 " + FormatState(_engine.State, _lastEStopLatch) + " 不允许改标定，仍是 " +
                    applied.ToString("0.###") + "，停机后再设", null);
                SetStatus("杆标定未写入：运行态不可改，先「停止」再设。", UiStyles.AlarmColor);
                _suppressParamEvents = true;
                try { SetNumber(_pendulumCprBox, applied > 0 ? applied : 0.0); }
                finally { _suppressParamEvents = false; }
                return false;
            }
            Log("杆每转计数已设为 " + cpr.ToString("0.###") + "（线数 × 4 × 传动比，" + source + "）。");
            SetStatus("杆每转计数已设为 " + cpr.ToString("0.###") + "。");
            return true;
        }

        /// <summary>
        /// 每圈计数的唯一写入口：界面换算框 + 持久化影子 + 控制层三处一起更新。
        /// 来源说明写进日志（一圈标定 / 手输都走这里，避免两套写法）。
        /// microStep 传 null 时按 200 整步/圈反推细分；控制层写入在闭环运行中会被拒（诊断行有原因）。
        /// </summary>
        private void ApplyArmCountsPerRev(double armCounts, decimal? microStep, string source)
        {
            if (!(armCounts > 0) || double.IsNaN(armCounts) || double.IsInfinity(armCounts))
                return;
            int rounded = (int)Math.Round(armCounts, MidpointRounding.AwayFromZero);
            if (rounded <= 0)
                return;
            _suppressParamEvents = true;
            _suppressConvEvents = true;
            try
            {
                SetNumber(_armCprConvBox, rounded);
                SetNumber(_microStepBox, microStep.HasValue
                    ? (double)microStep.Value
                    : Math.Round(rounded / (double)MOTOR_FULL_STEPS_PER_REV));
                _persistedArmCountsPerRev = rounded;
            }
            finally
            {
                _suppressConvEvents = false;
                _suppressParamEvents = false;
            }
            // 立刻写进控制层（停机态接受；下次使能 / 起摆由 0x2102 实读值复核，实读优先）。
            _engine.SetArmCountsPerRev(rounded);
            int appliedCpr = _engine.ResolvedArmCountsPerRev;
            if (appliedCpr > 0 && appliedCpr != rounded)
            {
                Log(LogLevel.Warn, "每圈计数：控制层仍在用 " + appliedCpr.ToString("N0") +
                    "（当前 " + FormatState(_engine.State, _lastEStopLatch) +
                    " 不允许改标定，诊断行有原因）；界面换算已按 " + rounded.ToString("N0") + "，去使能后再应用一次。");
            }
            UpdateStepCountsLabel();
            RefreshLimitCountFields();
            Log("每圈计数已应用：" + rounded.ToString("N0") + " counts/圈（" + source +
                "），细分 " + _microStepBox.Value.ToString("0") + "。");
        }

        // ================================================================ 起摆内自动参数自测

        private void IdentifyAndApply(string source)
        {
            try
            {
                IdentificationResult result = _engine.IdentifyNow();
                Log("参数自测（" + source + "）：" + result.Line);

                if (_persistedExtras == null)
                    _persistedExtras = PersistedExtras.CreateDefault((double)DEFAULT_ARM_COUNTS_PER_REV);
                _persistedExtras.Identify = IdentifyParameters.From(result);

                if (!result.Sufficient)
                {
                    SetStatus("参数自测：样本不足（" + result.InsufficientReason + "），未改参数。", UiStyles.WarnOrange);
                    SaveParametersNow("参数自测");
                    return;
                }

                bool swingRunning = _engine.State == EngineState.Swinging;
                bool canApply = !swingRunning;
                bool applied = false;
                if (canApply && result.Confidence >= 0.5)
                {
                    PumpParameters pump = PumpParameters.From(_swingShadow);
                    if (IsFinitePositive(result.PumpHz))
                        pump.PumpHz = result.PumpHz;
                    if (!double.IsNaN(result.PumpAmpDeg) && !double.IsInfinity(result.PumpAmpDeg) &&
                        result.PumpAmpDeg >= 0)
                    {
                        pump.PumpAmpDeg = Math.Min(result.PumpAmpDeg, 180.0);
                    }
                    double factoryKe = SwingUpParams.CreateDefault().Ke;
                    double keReference = _lastAppliedIdentifyKe > 0 ? _lastAppliedIdentifyKe : factoryKe;
                    bool keUntouched = Math.Abs(_swingShadow.Ke - keReference) < 1e-9;
                    if (IsFinitePositive(result.Ke) && keUntouched)
                        pump.Ke = result.Ke;

                    string reason;
                    if (!pump.IsValid(out reason))
                    {
                        Log(LogLevel.Warn, "自测结果未应用：泵参数不合法 —— " + reason);
                    }
                    else
                    {
                        SwingUpParams candidate = _swingShadow;
                        pump.ApplyTo(ref candidate);
                        if (!candidate.IsValid(out reason))
                        {
                            Log(LogLevel.Warn, "自测结果未应用：换算后的控制层参数不合法 —— " + reason);
                        }
                        else
                        {
                            _swingShadow = candidate;
                            _engine.SetSwingUpParams(candidate);
                            _suppressParamEvents = true;
                            FillPumpBoxes();
                            _suppressParamEvents = false;
                            UpdatePumpStatusLabel();
                            _persistedExtras.Pump = pump;
                            applied = true;
                            _lastAppliedIdentifyKe = keUntouched ? pump.Ke : 0;
                            Log("自测结果已自动应用：泵频=" + pump.PumpHz.ToString("F3") + " Hz，泵幅=" +
                                pump.PumpAmpDeg.ToString("F2") + "°，k_e=" + UiStyles.Gain(pump.Ke) +
                                (keUntouched ? "" : "（k_e 保留用户值）") + "，置信度 " + result.Confidence.ToString("F2") + "。");
                        }
                    }
                }
                if (!applied)
                {
                    string why = !canApply
                        ? "起摆进行中（泵参数暂不修改）"
                        : "置信度 " + result.Confidence.ToString("F2") + " < 0.50";
                    Log("自测结果未自动应用：" + why + "；参数文件已记录推荐值。");
                    SetStatus("参数自测完成（未自动应用：" + why + "）。", UiStyles.WarnOrange);
                }
                else
                {
                    SetStatus("参数自测完成：泵参数已按自测结果更新（置信度 " +
                        result.Confidence.ToString("F2") + "）。");
                }

                SaveParametersNow("参数自测");
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, "参数自测失败：" + DescribeException(ex));
                SetStatus("参数自测失败：" + ex.Message, UiStyles.AlarmColor);
            }
        }

        private static bool IsFinitePositive(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
        }

        /// <summary>杆无有效读数（表盘反馈指示灯用）。</summary>
        private bool ShouldWarnPendulumFeedback()
        {
            if (_engine.State == EngineState.Disconnected)
                return false;
            return !_engine.IsPendulumFeedbackLive;
        }

        private void RestoreDefaultsClicked(object sender, EventArgs e)
        {
            RunOp("恢复默认", delegate
            {
                EngineState state = _engine.State;
                if (state != EngineState.Disconnected && state != EngineState.Connected && state != EngineState.Stopped)
                {
                    LogReject("RestoreDefaults(恢复默认)", REJECT_INTERLOCK,
                        "当前 " + FormatState(state, _lastEStopLatch) + "，只在未连接 / 已连接 / 已停可恢复默认", null);
                    SetStatus("恢复默认被拒：当前 " + FormatState(state, _lastEStopLatch) + "。", UiStyles.WarnOrange);
                    return;
                }
                PidGains pid = PidGains.CreateDefault();
                SwingUpParams swing = SwingUpParams.CreateDefault();
                _engine.SetBalancePid(pid);
                _engine.SetSwingUpParams(swing);
                _pidShadow = pid;
                _swingShadow = swing;
                if (_persistedExtras != null)
                {
                    _persistedExtras.Identify = new IdentifyParameters();
                    _persistedExtras.Pump = PumpParameters.CreateDefault();
                }
                _lastAppliedIdentifyKe = 0;
                _suppressParamEvents = true;
                FillPidBoxes();
                FillPumpBoxes();
                _suppressParamEvents = false;
                UpdatePumpStatusLabel();
                RefreshUFullScale();
                // 软限位与标定是实测出来的位置，恢复默认不碰它们。
                Log(LogLevel.Warn, "已恢复默认：平衡 PID / 能量泵；自测结果清空，标定 / 软限位 / 历史记录保留。");
                SetStatus("已恢复默认参数（标定与限位保持不动）。");
                SaveParametersNow("恢复默认");
            });
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            try
            {
                FlushPendingParamEdits();
                SaveParametersNow("关窗兜底");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("关窗保存异常：" + ex.GetType().Name + " " + ex.Message);
            }
        }

        private void SaveParamsClicked(object sender, EventArgs e)
        {
            if (SaveParametersNow("手动保存"))
                SetStatus("参数已保存：" + ParamStore.DefaultPath);
        }

        private async void LoadParamsClicked(object sender, EventArgs e)
        {
            EngineState state = _engine.State;
            if (state != EngineState.Disconnected && state != EngineState.Connected && state != EngineState.Stopped)
            {
                LogReject("LoadConfig(载入参数)", REJECT_INTERLOCK,
                    "当前 " + FormatState(state, _lastEStopLatch) + "，只在未连接 / 已连接 / 已停可载入", null);
                SetStatus("载入被拒：当前 " + FormatState(state, _lastEStopLatch) + "。", UiStyles.WarnOrange);
                return;
            }
            string path = ParamStore.DefaultPath;
            PidGains pid = default(PidGains);
            SwingUpParams swing = default(SwingUpParams);
            SafetyLimits limits = default(SafetyLimits);
            PersistedExtras extras = null;
            string deniPath = null;
            string note = null;
            string error = null;
            bool ok = await Task.Run(delegate
            {
                return ParamStore.TryLoad(path, _engine.DeniPath,
                    out pid, out swing, out limits, out extras, out deniPath, out note, out error);
            });
            if (!ok)
            {
                // 手动载入失败也写回共享结局，并让「参数」读数改口：否则开机自动载入成功过的
                // 「参数已载入」会一直挂着，看起来像这次也读成功。
                ParamStore.ReportDefaultFileLoad(path, false, error, null);
                Log(LogLevel.Error, "载入参数失败：" + error);
                SetStatus("载入参数失败：" + error, UiStyles.AlarmColor);
                if (_paramSavedLabel != null)
                    UiStyles.SetLabelColored(_paramSavedLabel, "载入失败", UiStyles.WarnOrange);
                return;
            }
            // 旧参数文件缺加速度律字段时按唯一规则补齐（PidGains.ResolveAccelerationLaw），
            // 界面与后续保存必须用补齐后的值，不能把 0 显示/写回。
            bool legacyPidGains = !pid.HasAccelerationLawGains();
            if (pid.ResolveAccelerationLaw() && legacyPidGains)
                Log(LogLevel.Warn, "外环增益为旧版位置映射律参数，不可换算，已用默认 Ka=500/Kad=55/Kai=0，请重新整定");
            _engine.SetBalancePid(pid);
            _engine.SetSwingUpParams(swing);
            _engine.SetSafetyLimits(limits);
            _pidShadow = pid;
            _swingShadow = swing;
            _limitsShadow = limits;
            _persistedExtras = extras ?? PersistedExtras.CreateDefault((double)DEFAULT_ARM_COUNTS_PER_REV);
            ApplyCalibrationFromFile(_persistedExtras.Calibration, true);
            if (_persistedExtras.Captures != null)
                _engine.ImportCaptureRecords(_persistedExtras.Captures);
            _suppressParamEvents = true;
            FillPidBoxes();
            FillPumpBoxes();
            _suppressParamEvents = false;
            UpdatePumpStatusLabel();
            FillCalibrationFields();
            RefreshLimitCountFields();
            RefreshSafetyText();
            RefreshUFullScale();
            LoadInitialCpr();
            Log("[参数] 参数已载入并应用：" + path);
            if (!string.IsNullOrEmpty(note))
                Log(LogLevel.Warn, note);
            SetStatus("参数已载入并应用。");
            ParamStore.ReportDefaultFileLoad(path, true, null, note);
            UpdateParamSavedLabel("参数已载入", DateTime.Now);
        }

        private void LoadInitialState()
        {
            string reason;
            bool pidOk = false;
            bool swingOk = false;
            bool limitsOk = false;
            try
            {
                _pidShadow = _engine.BalancePid;
                pidOk = _pidShadow.IsValid(out reason);
                _swingShadow = _engine.SwingUpParams;
                swingOk = _swingShadow.IsValid(out reason);
                _limitsShadow = _engine.SafetyLimits;
                limitsOk = _limitsShadow.IsValid(out reason);
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, "读控制层当前参数失败：" + DescribeException(ex));
            }
            if (!pidOk)
                _pidShadow = DefaultGains;
            if (!swingOk)
                _swingShadow = DefaultSwing;
            if (!limitsOk)
                _limitsShadow = SafetyLimits.CreateDefault();

            _suppressParamEvents = true;
            FillPidBoxes();
            FillPumpBoxes();
            _suppressParamEvents = false;
            UpdatePumpStatusLabel();
            FillCalibrationFields();
            RefreshLimitCountFields();
            LoadInitialCpr();
            if (!pidOk || !swingOk || !limitsOk)
                Log(LogLevel.Warn, "控制层参数未初始化，PID / 设备参数卡先按 CreateDefault() 起手值显示。");
            else
                Log("PID / 设备参数卡已按控制层当前参数回填。");
        }

        private void FillPidBoxes()
        {
            SetNumber(_kpBox, _pidShadow.Ka);
            SetNumber(_kiBox, _pidShadow.Kad);
            SetNumber(_kdBox, _pidShadow.Kai);
            UpdatePidLawHint();
        }

        /// <summary>PID 卡提示行：把当前生效的关节加速度/参考角速度限幅与方向追加到提示行（只读）。</summary>
        private void UpdatePidLawHint()
        {
            if (_pidHintLabel == null)
                _pidHintLabel = FindByAccessibleName(this, "lblPidHint") as Label;
            if (_pidHintLabel == null)
                return;
            if (_pidHintBaseText == null)
                _pidHintBaseText = _pidHintLabel.Text ?? string.Empty;
            string line = "关节加速度限幅 " + _pidShadow.AccMax.ToString("F0", CultureInfo.InvariantCulture) +
                " rad/s² · 参考角速度限幅 " + _pidShadow.ArmRateMax.ToString("F1", CultureInfo.InvariantCulture) +
                " rad/s · 方向 " + (_pidShadow.Sign < 0 ? "-1" : "+1");
            UiStyles.SetLabel(_pidHintLabel,
                string.IsNullOrEmpty(_pidHintBaseText) ? line : _pidHintBaseText + "\r\n" + line);
        }

        private void FillPumpBoxes()
        {
            PumpParameters pump = PumpParameters.From(_swingShadow);
            SetNumber(_keBox, pump.Ke);
            SetNumber(_pumpAmpBox, pump.PumpAmpDeg);
            SetNumber(_pumpFreqBox, pump.PumpHz);
            SetNumber(_pumpPhaseBox, pump.PhaseOffsetDeg);
        }

        /// <summary>
        /// 载入参数 / 恢复默认后回填标定卡的原始计数框：0 点取控制层生效值，
        /// 左右限位由当前生效弧度反算（内部只保留弧度一份权威，不在文件里造第二份计数真相）。
        /// </summary>
        private void FillCalibrationFields()
        {
            if (_armZeroCountBox == null)
                return;
            int zero = _engine.ArmZeroCount;
            _suppressCalibrationEvents = true;
            try
            {
                SetNumber(_armZeroCountBox, zero);
                SetNumber(_limitMinCountsBox, PhiRadToCountsAt(_limitsShadow.PhiMinRad, zero));
                SetNumber(_limitMaxCountsBox, PhiRadToCountsAt(_limitsShadow.PhiMaxRad, zero));
            }
            finally
            {
                _suppressCalibrationEvents = false;
            }
            _armZeroDirty = false;
            _limitCountsDirty = false;
        }

        private void LoadInitialCpr()
        {
            double cpr;
            try
            {
                cpr = _engine.PendulumCountsPerRev;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, "读杆每转计数失败：" + DescribeException(ex));
                return;
            }
            _suppressParamEvents = true;
            try
            {
                // 未标定时显示 0（不拿 2400 冒充已标定），起摆门检会明确拒绝并提示填写。
                SetNumber(_pendulumCprBox, cpr > 0 ? cpr : 0.0);
            }
            finally
            {
                _suppressParamEvents = false;
            }

            int resolved = 0;
            try
            {
                resolved = _engine.ResolvedArmCountsPerRev;
            }
            catch (Exception ex)
            {
                Log(LogLevel.Warn, "读一圈计数失败，换算先用 " + DEFAULT_ARM_COUNTS_PER_REV + "：" +
                    DescribeException(ex));
            }
            double armFallback = _persistedArmCountsPerRev > 0
                ? (double)_persistedArmCountsPerRev
                : (double)DEFAULT_ARM_COUNTS_PER_REV;
            double armCounts = resolved > 0 ? resolved : armFallback;
            _suppressParamEvents = true;
            _suppressConvEvents = true;
            try
            {
                SetNumber(_armCprConvBox, armCounts);
                SetNumber(_microStepBox, Math.Round(armCounts / (double)MOTOR_FULL_STEPS_PER_REV));
            }
            finally
            {
                _suppressConvEvents = false;
                _suppressParamEvents = false;
            }
            UpdateStepCountsLabel();
            if (cpr <= 0)
                Log(LogLevel.Warn, "杆每转计数未标定（=0）：填「线数 × 4 × 传动比」，否则「起摆」会被拒。");
        }

        private static void SetNumber(NumericUpDown box, double value)
        {
            if (box == null || double.IsNaN(value) || double.IsInfinity(value))
                return;
            decimal dec = (decimal)value;
            if (dec < box.Minimum) dec = box.Minimum;
            if (dec > box.Maximum) dec = box.Maximum;
            dec = Math.Round(dec, box.DecimalPlaces);
            if (box.Value != dec)
                box.Value = dec;
        }

        private void RefreshUFullScale()
        {
            try
            {
                PidGains pid = _engine.BalancePid;
                double limit = Math.Abs(pid.OutMax);
                if (limit > 1e-6)
                    _uFullScaleRad = limit;
            }
            catch (Exception ex)
            {
                Log("读平衡 PID 输出限幅失败，沿用 " + _uFullScaleRad.ToString("F2") + " rad：" +
                    DescribeException(ex));
            }
        }

        private void RefreshSafetyText()
        {
            if (_safetyLabel == null)
                return;
            try
            {
                SafetyLimits limits = _limitsShadow;
                string text = string.Format(
                    "安全阈值（只读）\r\nθ跳闸 {0:F1}° · θ失稳 {1:F1}° · φ误差 {2:F1}° · ω {3:F1}°/s",
                    limits.ThetaTripRad * UiStyles.RadToDeg,
                    limits.ThetaLostRad * UiStyles.RadToDeg,
                    limits.PhiErrMaxRad * UiStyles.RadToDeg,
                    limits.OmegaArmMaxRadPerSec * UiStyles.RadToDeg);
                UiStyles.SetLabel(_safetyLabel, text);
            }
            catch (Exception ex)
            {
                UiStyles.SetLabel(_safetyLabel, "安全阈值 读取失败：" + ex.Message);
            }
        }

        // ================================================================ 操作闸门

        private Task RunOp(string label, Action action)
        {
            return RunOp(label, "完成", action);
        }

        /// <summary>
        /// doneWord：动作收尾时写进日志的词。纯排队命令（只写 _pendingCommand、真正动作在周期线程里跑）
        /// 必须传「已受理」，不能写「完成」，否则界面会把"命令已排队"说成"已经做完"。
        /// 传 null = 动作自己已经写了验收后的成功 / 失败行，闸门不再补一句可能自相矛盾的收尾。
        /// </summary>
        private Task RunOp(string label, string doneWord, Action action)
        {
            if (Interlocked.CompareExchange(ref _opBusy, 1, 0) != 0)
            {
                LogReject(label, REJECT_OTHER,
                    "上一项操作还在进行（" + (_opLabel ?? "…") + "），本次点击未执行，急停不受此限制", null);
                SetStatus("上一项操作还在进行（" + (_opLabel ?? "…") + "），等它结束再点。", UiStyles.WarnOrange);
                return Task.FromResult(0);
            }
            _opLabel = label;
            RefreshButtons();
            SetStatus(label + " 执行中…界面不阻塞，随时可急停。");
            Log("[操作] " + label + " 开始");
            return Task.Run(delegate
            {
                try
                {
                    action();
                    if (!string.IsNullOrEmpty(doneWord))
                        Log("[操作] " + label + " " + doneWord);
                }
                catch (Exception ex)
                {
                    Log(LogLevel.Error, "[操作] " + label + " 失败：" + DescribeException(ex) +
                        (string.IsNullOrEmpty(ex.StackTrace) ? "" : "  " + FirstLines(ex.StackTrace, 3)));
                    SetStatus(label + " 失败：" + ex.Message, UiStyles.AlarmColor);
                }
                finally
                {
                    Interlocked.Exchange(ref _opBusy, 0);
                    _opLabel = null;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            RefreshIdleStatus();
                            RefreshButtons();
                        }));
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            });
        }

        private static string FirstLines(string text, int lines)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            string[] parts = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int take = Math.Min(lines, parts.Length);
            string result = "";
            for (int i = 0; i < take; i++)
                result += (i > 0 ? " | " : "") + parts[i].Trim();
            return result;
        }
    }
}
