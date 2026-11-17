using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using FurutaPendulum.Control;

namespace FurutaPendulum.Cli
{
    /// <summary>23 条命令的实现。每条 = 调 PendulumEngine 一个方法 + 格式化输出，不含控制算法与安全判定。</summary>
    internal sealed partial class CliSession
    {
        /// <summary>零点校准前摆杆须在自然下垂位的容差 [rad]。</summary>
        private const double ZERO_PENDULUM_TOLERANCE_RAD = 0.2;

        private double MotionElapsedMs()
        {
            long start = Interlocked.Read(ref _motionStartTicks);
            return start < 0 ? 0 : _clock.ElapsedMilliseconds - start;
        }

        // ---------- 1. status ----------

        private CommandResult CmdStatus(ParsedCommand command, long started)
        {
            PendulumTelemetry t = new PendulumTelemetry();
            bool haveTelemetry = TrySnapshot(out t);

            if (_options.Json)
            {
                _output.AckWith("status", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "status", "state=" + StateNow(), e =>
                    {
                        WriteTelemetryFields(e, t, haveTelemetry);
                        WriteArmCalibrationFields(e);
                        WriteParamFileFields(e);
                        WriteResourceIndicatorFields(e);
                    });
            }
            else
            {
                _output.Line(BuildStatusTable(t, haveTelemetry));
            }
            _output.WriteLogRecord("status", "state=" + StateNow(), "status", true, 0, "ok");

            if (command.Has("watch"))
                return RunWatchLoop(command, 1.0, -1, started);
            return CommandResult.Success();
        }

        private string BuildStatusTable(PendulumTelemetry t, bool haveTelemetry)
        {
            EngineState state = _engine == null ? EngineState.Disconnected : _engine.State;
            PidGains pid = _engine == null ? new PidGains() : _engine.BalancePid;
            SwingUpParams swing = _engine == null ? new SwingUpParams() : _engine.SwingUpParams;
            SafetyLimits limits = _engine == null ? new SafetyLimits() : _engine.SafetyLimits;
            EngineDiagnostics diag = _engine == null ? new EngineDiagnostics() : _engine.Diagnostics;

            var rows = new List<KeyValuePair<string, string>>(24);
            string busName = _engine == null ? "None" : _engine.BusStateName;
            rows.Add(new KeyValuePair<string, string>("状态", state.ToString() + "  " + StateLabel(state)));
            rows.Add(new KeyValuePair<string, string>("总线", busName + " (WKC " + t.ActualWkc.ToString(CultureInfo.InvariantCulture) + "/" + t.ExpectedWkc.ToString(CultureInfo.InvariantCulture) + ")"));
            rows.Add(new KeyValuePair<string, string>("进 OP 方式",
                _engine == null ? "—" : _engine.OpEntryText));
            rows.Add(new KeyValuePair<string, string>("摆杆 θ", CliOutput.Deg(t.ThetaRad) + "  (偏离直立 " + Signed(t.ThetaFromUprightRad) + " rad)  " + PendulumHoldTargetText()));
            rows.Add(new KeyValuePair<string, string>("摆杆角速度 ω", t.OmegaRadPerSec.ToString("0.000", CultureInfo.InvariantCulture) + " rad/s"));
            rows.Add(new KeyValuePair<string, string>("摆杆 ω 交叉校验",
                (t.FreqCrossCheckValid
                     ? t.OmegaFromFreqRadPerSec.ToString("0.000", CultureInfo.InvariantCulture) + " rad/s"
                     : "不可用（GC1502 频率计才有 FreqCh1；GC1602 无频率计）") +
                "  (GC1502 频率计平均量，只做 ω 交叉校验，不进控制律、不能当 dθ/dt)"));
            rows.Add(new KeyValuePair<string, string>("摆臂 φ", CliOutput.Deg(t.PhiRad) + "  (目标 " + CliOutput.Deg(t.PhiTargetRad) + ", 参考 " + CliOutput.Deg(t.PhiRefRad) + ")"));
            rows.Add(new KeyValuePair<string, string>("摆臂角速度 φ̇", t.PhiDotRadPerSec.ToString("0.000", CultureInfo.InvariantCulture) + " rad/s"));
            rows.Add(new KeyValuePair<string, string>("起始位置 φ_home",
                CliOutput.Deg(t.PhiHomeRad) + "  (坐标定义恒 0：使能即自动归零，起始位置 = 开启时坐标 0，电机保持位；重标定用 zero arm；当前偏差 " + Signed(t.PhiDevFromHomeRad) + " rad)"));
            rows.Add(new KeyValuePair<string, string>("控制输出",
                "uθ=" + Rad(t.ControlThetaOut) + " rad  uφ=" + Rad(t.ControlPhiOut) + " rad  饱和=" + (t.IsSaturated ? "是" : "否")));
            rows.Add(new KeyValuePair<string, string>("平衡 PID", PidSummary(pid)));
            rows.Add(new KeyValuePair<string, string>("摆杆每转计数",
                CprText()));
            rows.Add(new KeyValuePair<string, string>("GCAN 计数切片",
                GcanCounterText(t, diag)));
            rows.Add(new KeyValuePair<string, string>("摆臂标定",
                ArmCprText()));
            rows.Add(new KeyValuePair<string, string>("起摆参数",
                "pumpAmp=" + F2(swing.PumpAmplitude) + " rad/s²  pumpHz=" + F2(swing.PumpFrequencyHz) +
                "  ke=" + F3(swing.Ke) + "  timeoutMs=" + swing.TimeoutMs.ToString(CultureInfo.InvariantCulture) +
                "  全自动甩摆(无需人工扶摆)  到位判据 " + SwitchCriterionText(swing)));
            rows.Add(new KeyValuePair<string, string>("安全阈值",
                "θ_trip=" + F2(limits.ThetaTripRad) + " rad  θ_lost=" + F2(limits.ThetaLostRad) +
                "  φ_err=" + F2(limits.PhiErrMaxRad) + "  φ∈[" + F2(limits.PhiMinRad) + "," + F2(limits.PhiMaxRad) + "]"));
            rows.Add(new KeyValuePair<string, string>("整圈捕获", CaptureSummaryText(t)));
            rows.Add(new KeyValuePair<string, string>("参数文件", ParamFileText()));
            rows.Add(new KeyValuePair<string, string>("能量 (起摆用)",
                "E=" + F3(t.EnergyJ) + " J  E*=" + F3(t.EnergyTargetJ) + " J  Δ=" + F3(t.EnergyDeltaJ) + " J"));
            rows.Add(new KeyValuePair<string, string>("实测周期",
                CycleUsText(t, diag)));
            rows.Add(new KeyValuePair<string, string>("WKC",
                "实测 " + t.ActualWkc.ToString(CultureInfo.InvariantCulture) +
                " / 期望 " + t.ExpectedWkc.ToString(CultureInfo.InvariantCulture) +
                "  (累计亏 " + diag.WcDeficit.ToString(CultureInfo.InvariantCulture) + ")"));
            rows.Add(new KeyValuePair<string, string>("PDO",
                "丢帧累计 " + diag.PdoFrameLossTotal.ToString(CultureInfo.InvariantCulture) +
                "  连续 " + diag.PdoFrameLossConsecutive.ToString(CultureInfo.InvariantCulture)));
            rows.Add(new KeyValuePair<string, string>("最近故障",
                (t.FaultCode == FaultCode.None ? "无 (None)" : t.FaultCode.ToString())));
            rows.Add(new KeyValuePair<string, string>("急停锁存", t.EStopLatch ? "是" : "否"));
            rows.Add(new KeyValuePair<string, string>("日志丢行",
                (_output.Log != null ? _output.Log.DroppedCount : 0).ToString(CultureInfo.InvariantCulture)));
            rows.Add(new KeyValuePair<string, string>("遥测丢行", _output.TelemetryDropped.ToString(CultureInfo.InvariantCulture)));
            rows.Add(new KeyValuePair<string, string>("资源指示", ResourceIndicator()));

            var text = new System.Text.StringBuilder(2048);
            text.Append("项目".PadRight(22)).Append("  值").Append(Environment.NewLine);
            text.Append(new string('-', 22)).Append("  ").Append(new string('-', 44)).Append(Environment.NewLine);
            for (int i = 0; i < rows.Count; i++)
                text.Append(rows[i].Key.PadRight(PadWidth(rows[i].Key, 22))).Append("  ").Append(rows[i].Value).Append(Environment.NewLine);
            if (!haveTelemetry)
                text.Append("（尚无遥测快照，未连接或未起周期）").Append(Environment.NewLine);
            return text.ToString();
        }

        /// <summary>
        /// 「参数文件」一行：路径 + 实际路径回退说明 + 本次读默认文件的结局。
        /// 整份拒载时必须写清「已回落默认值」和中文原因（可截断，但必须指向日志）——
        /// 只显示一个路径会让人以为文件里的参数已经生效（存量 theta_switch_rad=0.28 就是实例）。
        /// </summary>
        private string ParamFileText()
        {
            string text = ParamStore.DefaultPath;
            if (!string.IsNullOrEmpty(ParamStore.EffectivePathNote))
                text += "  ⇒ " + ParamStore.EffectivePathNote;

            ParamStore.ParamFileLoadReport report = ParamStore.LastDefaultFileLoad;
            if (report == null)
                return text;

            switch (report.Outcome)
            {
                case ParamStore.ParamFileLoadOutcome.Loaded:
                    // 「读到」不等于「用上」：CLI 启动的自动读取只恢复构造期摆臂标定
                    // （calibration.arm_gear_ratio / calibration.arm_counts_per_rev），
                    // PID / 起摆 / 安全阈值仍要 --config 显式载入。状态行必须把这件事说清楚，
                    // 否则用户会以为文件里的整定值已经在跑。
                    return text + (string.IsNullOrEmpty(report.Note)
                        ? "（已读取并校验通过，启动只恢复摆臂标定（减速比 / 摆臂每转计数）；PID / 起摆 / 安全阈值用 --config 显式载入）"
                        : "（已读取并校验通过，启动只恢复摆臂标定（减速比 / 摆臂每转计数）；部分段已回退：" + BriefParamLoadText(report.Note) + "）");
                case ParamStore.ParamFileLoadOutcome.Missing:
                    return text + "（文件不存在，按控制层默认值启动）";
                default:
                    return text + "（整份拒载，已回落控制层默认值：" + BriefParamLoadText(report.Error) +
                           "；完整原因见日志 " + ParamLogPathText() + "）";
            }
        }

        /// <summary>
        /// status 的 --json 信封补参数文件结局（与人读表格的「参数文件」行同源）：
        /// 整份拒载时 paramFileOutcome=rejected 并带中文原因，不让人只看一个路径。
        /// </summary>
        private void WriteParamFileFields(JsonEnvelope e)
        {
            e.Str("paramFile", ParamStore.DefaultPath);
            ParamStore.ParamFileLoadReport report = ParamStore.LastDefaultFileLoad;
            if (report == null)
            {
                e.Str("paramFileOutcome", "not_read");
                return;
            }
            e.Str("paramFileOutcome", ParamFileOutcomeToken(report.Outcome));
            if (!string.IsNullOrEmpty(report.Error)) e.Str("paramFileError", report.Error);
            if (!string.IsNullOrEmpty(report.Note)) e.Str("paramFileNote", report.Note);
        }

        private static string ParamFileOutcomeToken(ParamStore.ParamFileLoadOutcome outcome)
        {
            switch (outcome)
            {
                case ParamStore.ParamFileLoadOutcome.Loaded: return "loaded";
                case ParamStore.ParamFileLoadOutcome.Missing: return "missing";
                default: return "rejected";
            }
        }

        /// <summary>长原因压成 status 行能读的一段（到第一个分句 + 上限）；完整原文仍在日志里。</summary>
        private static string BriefParamLoadText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "未给出原因";
            int cut = text.Length;
            int clause = text.IndexOf('；');
            if (clause > 0 && clause < cut) cut = clause;
            const int MaxChars = 96;
            if (cut > MaxChars) cut = MaxChars;
            string brief = text.Substring(0, cut);
            return cut < text.Length ? brief + "…" : brief;
        }

        /// <summary>status 行指向的日志落点；日志没开成时给目录，绝不空着。</summary>
        private string ParamLogPathText()
        {
            if (_output.Log == null)
                return "(日志未启用)";
            return string.IsNullOrEmpty(_output.Log.CurrentFilePath)
                ? _output.Log.DirectoryPath
                : _output.Log.CurrentFilePath;
        }

        /// <summary>
        /// 整圈捕获的一行状态：等待抬升 / 记录中 / 未进行；记录中带累计角与关键点数，
        /// 并把「摆杆读数距最近一次变化多久」一起给出 —— CH1 冻结时这一行就能直接看出问题。
        /// </summary>
        private string CaptureSummaryText(PendulumTelemetry t)
        {
            string ch1;
            if (_engine == null)
            {
                ch1 = "CH1 无引擎";
            }
            else
            {
                double age = _engine.PendulumFeedbackAgeSeconds;
                if (double.IsInfinity(age))
                    ch1 = "CH1 从未见变化（未连接 / 未使能）";
                else if (_engine.IsPendulumFeedbackLive)
                    ch1 = "CH1 变化距今 " + F2(age) + " s";
                else
                    ch1 = "CH1 连续 " + F2(age) + " s 无变化（无有效读数）";
            }
            if (t.CaptureActive)
            {
                return "记录中：累计 " + F2(t.CaptureSweepDeg) + "° / 360°（最大 " + F2(t.CaptureMaxSweepDeg) +
                       "°）  关键点 " + t.CaptureKeyPoints.ToString(CultureInfo.InvariantCulture) +
                       "  " + F2(t.CaptureHoldSeconds) + " s  " + ch1;
            }
            if (t.ReleaseWaitActive)
            {
                return "等待抬升" + (t.ReleaseArmed ? "（已上膛，松手即开始计圈）" : "（把摆杆抬到顶部 180°）") + "  " + ch1;
            }
            string reason = _engine == null ? null : _engine.CaptureInvalidReason;
            return "未进行（摆杆自然下垂静止后点「捕获」）" +
                   (string.IsNullOrEmpty(reason) ? "" : "  上次失效：" + reason) + "  " + ch1;
        }

        private static int PadWidth(string text, int width)
        {
            int display = 0;
            for (int i = 0; i < text.Length; i++) display += text[i] > 0x2E80 ? 2 : 1;
            return Math.Max(1, width - display + text.Length);
        }

        private static string StateLabel(EngineState state)
        {
            switch (state)
            {
                case EngineState.Disconnected: return "[未连接]";
                case EngineState.Connected: return "[已连接]";
                case EngineState.Enabled: return "[已使能]";
                case EngineState.Swinging: return "[起摆中]";
                case EngineState.Balancing: return "[平衡中]";
                case EngineState.Stopped: return "[已停]";
                case EngineState.Fault: return "[故障]";
                default: return string.Empty;
            }
        }

        private static string BusText(EngineState state, PendulumTelemetry t)
        {
            string bus;
            switch (state)
            {
                case EngineState.Enabled:
                case EngineState.Swinging:
                case EngineState.Balancing:
                    bus = "OP";
                    break;
                case EngineState.Connected:
                case EngineState.Stopped:
                    bus = "SafeOp";
                    break;
                case EngineState.Fault:
                    bus = "SafeOp (Fault)";
                    break;
                default:
                    return "—";
            }
            string cycleText = "周期未测";
            if (t.CycleDeltaTicks > 0)
            {
                double us = t.CycleDeltaTicks * 1000000.0 / Stopwatch.Frequency;
                cycleText = "周期 " + us.ToString("0", CultureInfo.InvariantCulture) + " µs";
            }
            return bus + " (WKC " + t.ActualWkc.ToString(CultureInfo.InvariantCulture) + "/" +
                   t.ExpectedWkc.ToString(CultureInfo.InvariantCulture) + ", " + cycleText + ")";
        }

        private static string CycleUsText(PendulumTelemetry t, EngineDiagnostics diag)
        {
            double us = t.CycleDeltaTicks * 1000000.0 / Stopwatch.Frequency;
            return us.ToString("0.0", CultureInfo.InvariantCulture) + " µs  抖动 RMS=" +
                   diag.CycleJitterUs.Rms.ToString("0.0", CultureInfo.InvariantCulture) + " µs  Max=" +
                   diag.CycleJitterUs.Maximum.ToString("0.0", CultureInfo.InvariantCulture) + " µs";
        }

        // ---------- 资源真假指示（profile 定档） ----------

        /// <summary>本次会话读到的资源指示。定档只读一次并缓存：档位是启动期事实，运行中切换必须重启（PLC 同口径）。</summary>
        private volatile ResourceIndicatorReading _resourceIndicator;
        private readonly object _resourceIndicatorGate = new object();

        /// <summary>
        /// 取资源指示（首次调用读 profile.json 并缓存；回落时记一条日志，原因同时进状态行）。
        /// 只读 —— 本程序永不写 profile.json，改档唯一通道是 PLC 的 setup-profile.ps1。
        /// </summary>
        private ResourceIndicatorReading ResourceIndicatorNow()
        {
            ResourceIndicatorReading reading = _resourceIndicator;
            if (reading != null) return reading;

            lock (_resourceIndicatorGate)
            {
                if (_resourceIndicator != null) return _resourceIndicator;

                reading = ResourceProfileProbe.Read();
                _resourceIndicator = reading;
                if (!reading.Resolved)
                {
                    // 回落必须留痕：状态行只给短原因，日志给完整原因（含堆栈），售后可直接核对本机到底配没配档位。
                    // 路径已经写在原因里（未配置 / 读取失败 / 文件异常三种都带），这里不再重复一遍。
                    _output.WriteLogRecord(
                        "profile_fallback",
                        "[DEV/SIM] 回落：" + reading.Note +
                        (reading.LogDetail == null ? "" : "；明细=" + reading.LogDetail),
                        "status", true, 0, "ok");
                }
                return reading;
            }
        }

        /// <summary>
        /// 资源真假指示的显示文本：读到合法档位就直接给标签，回落则「标签 + 回落原因」。
        /// 永远显示，不许隐藏（设计稿 13.3 / 20.4）；缺文件 / 读不到 / JSON 坏 / 档位非法
        /// 一律回落 [DEV/SIM] 并明写原因，绝不冒充 [TEST/RIG] 或 [PROD]。
        /// </summary>
        private string ResourceIndicator()
        {
            ResourceIndicatorReading reading = ResourceIndicatorNow();
            return reading.Note == null ? reading.Label : reading.Label + "  回落：" + reading.Note;
        }

        /// <summary>
        /// status 的 --json 信封补资源指示（信封不写 null 键：未解析时档位字段给 unresolved，原因另给一列）。
        /// 人读表格与 JSON 两条出口都带它，避免 --json 下把真假指示藏掉。
        /// </summary>
        private void WriteResourceIndicatorFields(JsonEnvelope e)
        {
            ResourceIndicatorReading reading = ResourceIndicatorNow();
            e.Str("resourceIndicator", reading.Label)
             .Str("resourceProfile", reading.Resolved ? ResourceProfileProbe.ToToken(reading.Tier) : "unresolved");
            if (!reading.Resolved)
                e.Str("resourceProfileNote", reading.Note);
        }

        /// <summary>摆杆每转计数 CPR_PENDULUM（线数×4×传动比）。0 = 未标定，起摆会被控制层拒绝。</summary>
        private string CprText()
        {
            double cpr = _engine == null ? 0 : _engine.PendulumCountsPerRev;
            if (cpr <= 0)
                return "未标定（=0）→ SwingUp 会拒绝。用 --pendulum-cpr <线数×4×传动比> 给值（台架默认 2400 = 600 线 × 4，GC1602 AB 四倍频）";
            return cpr.ToString("0.###", CultureInfo.InvariantCulture) + "  (线数×4×传动比)";
        }

        /// <summary>
        /// GCAN 计数切片的各通道原值（CH1/CH2 计数 + GC1502 才有的两路频率计）。
        /// 全部是过程映像直读原值：计数是 encoder counts，频率单位 Hz。只展示，不参与控制律。
        /// 计数切片未识别（未连接 / 0xF050 读不到）就明说，不拿 0 冒充读数。
        /// </summary>
        private static string GcanCounterText(PendulumTelemetry t, EngineDiagnostics diag)
        {
            switch (diag.CounterSlice)
            {
                case GcanSliceKind.Gc1502Counter:
                    return "GC1502  CH1=" + t.PendulumCount.ToString(CultureInfo.InvariantCulture) + " count / " +
                           t.PendulumFreqCh1Hz.ToString(CultureInfo.InvariantCulture) + " Hz  " +
                           "CH2=" + unchecked((int)t.PendulumCountCh2).ToString(CultureInfo.InvariantCulture) + " count / " +
                           t.PendulumFreqCh2Hz.ToString(CultureInfo.InvariantCulture) + " Hz";
                case GcanSliceKind.Gc1602Counter:
                    return "GC1602  CH1=" + t.PendulumCount.ToString(CultureInfo.InvariantCulture) + " count  " +
                           "CH2=" + unchecked((int)t.PendulumCountCh2).ToString(CultureInfo.InvariantCulture) +
                           " count  (AB 正交，无频率计)";
                default:
                    return "未识别（未连接 / GCAN 0xF050 读不到计数切片）";
            }
        }

        /// <summary>
        /// 摆杆保持位（直立点）的 count 视角文本：±CPR/2 count (180°)。
        /// wrap 语义下 +CPR/2 与 −CPR/2 是同一个直立点（+π ≡ −π），从哪侧甩上算哪侧。
        /// </summary>
        private string PendulumHoldTargetText()
        {
            double cpr = _engine == null ? 0 : _engine.PendulumCountsPerRev;
            if (cpr <= 0) return "保持目标 ±(CPR/2) count (180°)，CPR 未标定";
            return "保持目标 ±" + (cpr / 2.0).ToString("0.###", CultureInfo.InvariantCulture) + " count (180°)";
        }

        /// <summary>
        /// 到位判据（起摆 → 平衡切换）的 count 视角文本：粗筛三阈值 |ψ| &lt; θ_switch、|ω| &lt; ω_switch、
        /// |φ| &lt; φ_switch 连续 N_c 拍，且每一拍都要过联合捕获门：
        /// 不稳定模态幅值 |u| 上限（u = ψ + ω/ω_n）+ 摆臂行程预算（需行程 = 每模幅值行程·|u| +
        /// 逆速行程项 + 裕量 ≤ 朝发力方向剩余行程）。三条独立阈值单独判会在失稳区放行，必须叠加后两道。
        /// </summary>
        private string SwitchCriterionText(SwingUpParams swing)
        {
            double cpr = _engine == null ? 0 : _engine.PendulumCountsPerRev;
            string counts = cpr > 0
                ? "≈" + Math.Round(swing.ThetaSwitchRad * cpr / (2.0 * Math.PI)).ToString(CultureInfo.InvariantCulture) +
                  " count @" + cpr.ToString("0.###", CultureInfo.InvariantCulture)
                : "count 视角待标定 CPR";
            // 联合捕获门的 6 个字段在旧参数文件里没有（读出 0 = 未配置），控制层按内置默认补齐；
            // 状态行按同一口径显示生效值，否则会把「0 = 未配置」当成真实门槛（0 = 永远不满足）。
            SwingUpParams def = SwingUpParams.CreateDefault();
            double modeMax = EffectiveSwingValue(swing.CaptureModeAmplitudeMaxRad, def.CaptureModeAmplitudeMaxRad);
            double strokePerMode = EffectiveSwingValue(swing.CaptureStrokePerModeRad, def.CaptureStrokePerModeRad);
            double margin = EffectiveSwingValue(swing.CaptureStrokeMarginRad, def.CaptureStrokeMarginRad);
            double adverseStroke = EffectiveSwingValue(swing.CaptureAdverseRateStrokeSec, def.CaptureAdverseRateStrokeSec);
            double rateLimit = EffectiveSwingValue(swing.CaptureArmRateLimitRadPerSec, def.CaptureArmRateLimitRadPerSec);
            double pendulumRate = EffectiveSwingValue(swing.CapturePendulumRateRadPerSec, def.CapturePendulumRateRadPerSec);
            return "|偏离直立| < " + F2(swing.ThetaSwitchRad) + " rad (" + counts + ") 且 |ω| < " +
                   F2(swing.OmegaSwitchRadPerSec) + " rad/s 且 |φ| < " + F2(swing.PhiSwitchRad) +
                   " rad，连续 " + swing.SwitchHoldCycles.ToString(CultureInfo.InvariantCulture) + " 拍；" +
                   "联合捕获门（每拍）：|u=ψ+ω/" + F2(pendulumRate) + "| ≤ " + F2(modeMax) +
                   " rad 且 |φ̇| ≤ " + F2(rateLimit) + " rad/s 且需求行程 " + F2(strokePerMode) + "·|u|+" +
                   F2(adverseStroke) + "·|φ̇|+" + F2(margin) + " rad ≤ 剩余行程";
        }

        /// <summary>
        /// 起摆参数的生效值：&gt;0 且有限就用它，否则按控制层同一口径回落内置默认
        /// （旧参数文件缺 Capture* 键时读出来是 0 = 未配置）。</summary>
        private static double EffectiveSwingValue(double value, double fallback)
        {
            return value > 0 && ControlMath.IsFinite(value) ? value : fallback;
        }

        // ---------- 摆臂标定链（01 §11.4）：显式值 = 权威 / 0 → 0x2102×减速比 推导 / 0x608F 仅交叉校验 ----------

        /// <summary>摆臂标定来源。--json 的 armCalibrationSource 就是它的枚举名。</summary>
        private enum ArmCalibrationSource
        {
            /// <summary>`--arm-cpr` 显式给值，它就是本次的启动标定。</summary>
            Explicit,
            /// <summary>命令行没给：入口从参数文件 calibration.arm_counts_per_rev 恢复的标定（使能 / 起摆时 0x2102 实读仍优先）。</summary>
            PersistedFile,
            /// <summary>没给显式值：走 EC1 标定链 0x2102（开闭环细分设置）实读 × 减速比，控制层在使能 / 起摆时定标。</summary>
            Derived0x2102,
            /// <summary>显式值与推导都拿不到（没连总线就读不到 0x2102），未标定。</summary>
            Uncalibrated
        }

        /// <summary>
        /// 摆臂减速比 = 电机转数 / 摆臂转数。以控制层构造期生效值为准（入口可能从参数文件恢复），
        /// 没有引擎时退回命令行值（不给 = 1.0）。
        /// </summary>
        internal double ArmGearRatioValue()
        {
            if (_engine != null)
                return _engine.ArmGearRatio;
            return _options.ArmGearRatio.HasValue ? _options.ArmGearRatio.Value : 1.0;
        }

        /// <summary>减速比显示文本（至少一位小数：1 → 1.0，2.5 → 2.5）。显示格式统一走这里。</summary>
        internal static string ArmGearText(double gear)
        {
            return gear.ToString("0.0##", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 摆臂标定来源：<see cref="ArmCalibrationSource.Explicit"/> = `--arm-cpr` 显式给值；
        /// 命令行没给但控制层里有值 = 入口从参数文件 <c>calibration.arm_counts_per_rev</c> 恢复的标定；
        /// 都没有就走 0x2102 × 减速比 推导（0x2102 由控制层在使能 / 起摆时实读，CLI 不猜数值）；
        /// 还没连总线 = 0x2102 也读不到，未标定。
        /// </summary>
        private ArmCalibrationSource ArmCalibrationSourceNow()
        {
            int configuredCpr = _engine == null ? 0 : _engine.ArmCountsPerRev;
            if (configuredCpr > 0)
            {
                // 同一个数有两种来路：命令行旗标 / 参数文件恢复。显示与 --json 必须说清是哪一种。
                bool cliExplicit = _options != null && _options.ArmCpr.HasValue;
                return cliExplicit ? ArmCalibrationSource.Explicit : ArmCalibrationSource.PersistedFile;
            }
            EngineState state = _engine == null ? EngineState.Disconnected : _engine.State;
            return state == EngineState.Disconnected ? ArmCalibrationSource.Uncalibrated : ArmCalibrationSource.Derived0x2102;
        }

        /// <summary>
        /// 摆臂标定实值（控制层定标结果，与 <see cref="PendulumEngine.ResolvedArmCountsPerRev"/> 同义）：
        /// 显式值或 0x2102×减速比的推导结果，未定标 = 0。人读行与 --json 的 resolvedArmCountsPerRev 都取它。
        /// </summary>
        private int ArmCprResolved()
        {
            return _engine == null ? 0 : _engine.ResolvedArmCountsPerRev;
        }

        /// <summary>
        /// 摆臂每转计数 CPR_ARM（= 电机每转计数 × 减速比）的标定链一行。命令行显式值与参数文件恢复值都给数
        /// （并标明来路）；推导分支给控制层定标出来的实值（CLI 侧没有 OD 读口，不猜这个数），还没定标就明说；
        /// 三条都拿不到 = 未标定。
        /// </summary>
        private string ArmCprText()
        {
            string gearText = ArmGearText(ArmGearRatioValue());
            switch (ArmCalibrationSourceNow())
            {
                case ArmCalibrationSource.Explicit:
                    return _engine.ArmCountsPerRev.ToString(CultureInfo.InvariantCulture) +
                        " count/rev  (来源: --arm-cpr 显式)";
                case ArmCalibrationSource.PersistedFile:
                    return _engine.ArmCountsPerRev.ToString(CultureInfo.InvariantCulture) +
                        " count/rev  (来源: 参数文件 calibration.arm_counts_per_rev；使能 / 起摆时 0x2102 实读仍优先)";
                case ArmCalibrationSource.Derived0x2102:
                {
                    int resolved = ArmCprResolved();
                    return resolved > 0
                        ? resolved.ToString(CultureInfo.InvariantCulture) +
                          " count/rev  (来源: 0x2102×减速比 " + gearText + ")"
                        : "尚未定标  (来源: 0x2102×减速比 " + gearText + "，使能 / 起摆时实读 0x2102 定标)";
                }
                default:
                    return "未标定, 起摆将被拒（不给 --arm-cpr 时按 0x2102×减速比 " + gearText + " 推导，连上总线后使能 / 起摆时定标）";
            }
        }

        /// <summary>
        /// status 的 --json 信封补摆臂标定四件套（信封不写 null 键：未定标时 resolvedArmCountsPerRev 给 0）。
        /// armCountsPerRev = 控制层当前配置的兜底值（命令行显式值或参数文件恢复值；纯 0x2102 推导分支给 0）。
        /// </summary>
        private void WriteArmCalibrationFields(JsonEnvelope e)
        {
            ArmCalibrationSource source = ArmCalibrationSourceNow();
            bool configured = source == ArmCalibrationSource.Explicit || source == ArmCalibrationSource.PersistedFile;
            e.Int("armCountsPerRev", configured ? _engine.ArmCountsPerRev : 0)
             .Num("armGearRatio", ArmGearRatioValue())
             .Str("armCalibrationSource", source.ToString())
             .Int("resolvedArmCountsPerRev", ArmCprResolved());
        }

        // ---------- 2. connect ----------


        /// <summary>
        /// 连接后实际选中的摆臂从站 0 基下标（真解析结果）。未连接 / 未解析 = -1。
        /// 回执必须报它，不能报请求值 ArmSlaveIndex —— 自动识别时请求值是 -1、两者不等。
        /// </summary>
        private int ArmSlaveResolved()
        {
            return _engine == null ? -1 : _engine.ResolvedArmSlaveIndex;
        }

        /// <summary>摆臂从站的回显文本，用 1 基序号（与 --arm-slave、status 的 "Slave n" 同口径）。</summary>
        private string ArmSlaveText()
        {
            int resolved = ArmSlaveResolved();
            return resolved < 0
                ? "摆臂=未解析"
                : "摆臂=从站#" + (resolved + 1).ToString(CultureInfo.InvariantCulture);
        }

        private CommandResult CmdConnect(ParsedCommand command, StateGate gate, long started)
        {
            if (gate == StateGate.Idempotent)
            {
                _output.AckWith("connect", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "already connected", "bus=" + BusStateUpper() + "  wkc=" + WkcText() + "  " + ArmSlaveText() + "  (幂等跳过)",
                    e => e.Str("bus", BusStateUpper()).Str("idempotent", "true")
                         .Int("resolvedArmSlaveIndex", ArmSlaveResolved()));
                return CommandResult.Success();
            }

            string configPath = command.Value("config");
            if (!string.IsNullOrEmpty(configPath))
            {
                CommandResult loaded = ApplyConfigFile(configPath, started);
                if (!loaded.Ok) return loaded;
            }

            // Connect() 不抛异常：拒绝连接走 Faulted 事件，原因在 FaultInfo.Detail 里
            // （摆臂候选清单那类排查信息就在里面）。这里抓住本次 connect 的那一次故障、原文透传，
            // 并按状态如实收口 —— 绝不把没连上 ack 成 "connected"（事件在人读模式不打印，不补这行原因就丢了）。
            FaultInfo fault = default(FaultInfo);
            bool faulted = false;
            EventHandler<FaultInfo> catchFault = (sender, info) => { fault = info; faulted = true; };
            _engine.Faulted += catchFault;
            try
            {
                _engine.Connect();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:IdentityMismatch", ex.GetType().Name + ": " + ex.Message, "connect", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.ConnectFailed, "FaultCode:IdentityMismatch");
            }
            finally
            {
                _engine.Faulted -= catchFault;
            }

            if (_engine.State != EngineState.Connected)
            {
                int code = ExitCodes.ForFault(faulted ? fault.Code : FaultCode.None);
                if (code == ExitCodes.Ok) code = ExitCodes.ConnectFailed;
                string errorCode = faulted && fault.Code != FaultCode.None
                    ? "FaultCode:" + fault.Code
                    : "connect_failed";
                string detail = faulted && !string.IsNullOrEmpty(fault.Detail)
                    ? fault.Detail
                    : "控制层没给故障详情。";
                _output.ErrorLine("connect_failed",
                    "connect 未连上，当前 " + StateNow() + "。" + detail,
                    errorCode, code);
                return CommandResult.Fail(code, errorCode);
            }

            PendulumTelemetry t;
            bool have = TrySnapshot(out t);
            // 摆臂回执打 ResolvedArmSlaveIndex（真解析结果）而不是请求值 ArmSlaveIndex：
            // 自动识别时请求值是 -1、两者不等，报请求值就是骗人。显示用 1 基序号，与 --arm-slave 同口径。
            _output.AckWith("connect", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "connected", "bus=" + (_engine == null ? "None" : _engine.BusStateName) + "  op=" + OpEntryShort() + "  wkc=" + WkcText() + "  " + ArmSlaveText() + "  (" + CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started) + ")",
                e =>
                {
                    e.Str("bus", BusStateUpper()).Int("actualWkc", have ? t.ActualWkc : 0).Int("expectedWkc", have ? t.ExpectedWkc : 0)
                     .Str("opEntry", _engine == null ? "" : _engine.OpEntryText)
                     .Int("resolvedArmSlaveIndex", ArmSlaveResolved());
                });
            _output.WriteLogRecord("connect",
                "DENI 校验 + Build 完成，总线实测状态 " + BusStateUpper() + "（进 OP 方式见启动日志 op_entry）",
                "connect", true, 0, "ok");
            return CommandResult.Success();
        }

        /// <summary>主站实测总线状态的大写名（OP / SAFEOP / PREOP / INIT / NONE），不按引擎状态猜。</summary>
        private string BusStateUpper()
        {
            return (_engine == null ? "None" : _engine.BusStateName).ToUpperInvariant();
        }

        /// <summary>进 OP 方式的短标注：direct 是仅诊断用的非标准路径，必须让脚本和人一眼看出来。</summary>
        private string OpEntryShort()
        {
            return _engine != null && _engine.OpEntryMode == OpEntryMode.DirectFromPreOp
                ? "direct(仅诊断,非标准路径)"
                : "standard";
        }

        private string WkcText()
        {
            PendulumTelemetry t;
            if (!TrySnapshot(out t)) return "—/—";
            return t.ActualWkc.ToString(CultureInfo.InvariantCulture) + "/" + t.ExpectedWkc.ToString(CultureInfo.InvariantCulture);
        }

        // ---------- 3. disconnect ----------

        private CommandResult CmdDisconnect(ParsedCommand command, StateGate gate, long started)
        {
            if (gate == StateGate.Idempotent)
            {
                _output.AckWith("disconnect", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "already disconnected", "teardown=clean", e => e.Str("teardown", "clean"));
                return CommandResult.Success();
            }

            bool force = command.Has("force");
            if (force) _output.Warn("! warning  --force 跳过等待直接拆，仅在设备已失联时使用");

            if (!force && (_engine.State == EngineState.Swinging || _engine.State == EngineState.Balancing))
                SafeEmergencyStop("disconnect");

            int code = Teardown(false);
            if (code != ExitCodes.Ok)
            {
                _output.AckWith("disconnect", false, code, "teardown_failed", _clock.ElapsedMilliseconds - started, StateNow(),
                    "teardown failed", "teardown=failed", null);
                return CommandResult.Fail(code, "teardown_failed");
            }
            _output.AckWith("disconnect", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "disconnected", "teardown=clean  (" + CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started) + ")",
                e => e.Str("teardown", "clean"));
            return CommandResult.Success();
        }

        // ---------- 4. enable ----------

        private CommandResult CmdEnable(ParsedCommand command, StateGate gate, long started)
        {
            if (gate == StateGate.Idempotent)
            {
                _output.AckWith("enable", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "already enabled", "noMotionGate=pass  (幂等跳过)", e => e.Str("noMotionGate", "pass"));
                return CommandResult.Success();
            }

            CommandResult confirm;
            if (!ConfirmIfNeeded(command, out confirm)) return EchoConfirmFail(command, started, confirm);

            try
            {
                _engine.Enable();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:EnableLost", ex.GetType().Name + ": " + ex.Message, "enable", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.DeviceFault, "FaultCode:EnableLost");
            }

            // Enable() 只把命令交给周期线程。故障复位可能先占几秒，引擎超时 5 秒，
            // 故障清除后时限会重计。这里留 12 秒，把诊断泵出来。立刻检查会把还没完成的使能判失败。
            EngineState enabledState = WaitForEnableResult(12000);
            if (enabledState != EngineState.Enabled)
            {
                string why = string.IsNullOrEmpty(_lastDiagnostic) ? "没有诊断" : _lastDiagnostic;
                return FailEcho(command, started, ExitCodes.DeviceFault, "FaultCode:EnableLost",
                    "使能后状态为 " + enabledState + "，期望 Enabled。" + why);
            }

            int seconds;
            if (command.TryInt("seconds", out seconds) && seconds > 0)
            {
                CommandResult hold = HoldMotion(command, "enable", seconds, started);
                if (!hold.Ok) return hold;
                return CommandResult.Success();
            }
            if (command.Has("seconds"))
                _output.Warn("! warning  enable --seconds 0 表示不限时保持使能，靠 Ctrl+C 或联锁停机");

            _output.AckWith("enable", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "enabled", "noMotionGate=pass  (" + CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started) + ")",
                e => e.Str("noMotionGate", "pass"));
            return CommandResult.Success();
        }

        /// <summary>
        /// 等周期线程把使能跑完。等待中必须 Pump，否则诊断和状态事件出不来。
        /// 标定拒绝、急停、超时会停在 Connected 并留下诊断，不必空等满 8 秒。
        /// </summary>
        private EngineState WaitForEnableResult(int timeoutMs)
        {
            long start = _clock.ElapsedMilliseconds;
            while (_clock.ElapsedMilliseconds - start < timeoutMs)
            {
                Pump();
                EngineState state = _engine.State;
                if (state == EngineState.Enabled || state == EngineState.Fault ||
                    state == EngineState.Swinging || state == EngineState.Balancing)
                    return state;
                if (EnableAlreadyRefused(_lastDiagnostic))
                    return state;
                Thread.Sleep(20);
            }
            Pump();
            return _engine.State;
        }

        private static bool EnableAlreadyRefused(string diagnostic)
        {
            if (string.IsNullOrEmpty(diagnostic)) return false;
            return diagnostic.IndexOf("不能使能", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("拒绝", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("未标定", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("超时", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("急停锁存", StringComparison.Ordinal) >= 0;
        }

        private static bool SwingUpAlreadyRefused(string diagnostic)
        {
            if (string.IsNullOrEmpty(diagnostic)) return false;
            return diagnostic.IndexOf("不能起摆", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("拒绝起摆", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("未标定", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("急停锁存", StringComparison.Ordinal) >= 0
                || diagnostic.IndexOf("总线未连接", StringComparison.Ordinal) >= 0;
        }

        private CommandResult EchoConfirmFail(ParsedCommand command, long started, CommandResult confirm)
        {
            _output.AckWith(command.Name, false, confirm.Code, confirm.ErrorCode,
                _clock.ElapsedMilliseconds - started, StateNow(),
                "危险命令需要 --yes（非交互模式）", "需要 --yes", null);
            return confirm;
        }

        // ---------- 5. disable ----------

        private CommandResult CmdDisable(ParsedCommand command, StateGate gate, long started)
        {
            try
            {
                _engine.Disable();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:DriveFault", ex.GetType().Name + ": " + ex.Message, "disable", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.DeviceFault, "FaultCode:DriveFault");
            }
            PendulumTelemetry t;
            TrySnapshot(out t);
            _output.AckWith("disable", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "disabled", "state=NotReadyToSwitchOn  (" + CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started) + ")",
                e => e.Int("statusWord", t.StatusWord));
            return CommandResult.Success();
        }

        // ---------- 6. swingup ----------

        private CommandResult CmdSwingUp(ParsedCommand command, StateGate gate, long started)
        {
            if (gate == StateGate.Idempotent)
            {
                _output.AckWith("swingup", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "already swinging", "phase=Swinging", e => e.Str("phase", "Swinging"));
                return CommandResult.Success();
            }

            CommandResult confirm;
            if (!ConfirmIfNeeded(command, out confirm)) return EchoConfirmFail(command, started, confirm);

            // 标定前置：CPR 未给值时控制层会拒绝起摆，这里先报配置错，省掉一轮起摆超时。
            // 真正的拒绝仍由控制层做（S12/诊断），CLI 不写第二套判定。
            if (_engine.PendulumCountsPerRev <= 0)
            {
                _output.ErrorLine("config_invalid",
                    "摆杆每转计数 CPR_PENDULUM 未标定（=0），换算不出 θ，控制层会拒绝起摆。" +
                    "用 --pendulum-cpr <线数×4×传动比> 给值（机器标定，不进 furuta_params.json）。",
                    "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }

            // 起摆截止只有一个数：--timeout-ms（别名 --timeout，单位 ms）给了就用它，没给就用当前起摆参数的
            // TimeoutMs（默认 30000）。这个数**同时**是控制层 S12 联锁的截止与 CLI 的等待上限 ——
            // 两边永远同值，不会出现「引擎按参数里的 30 s 自己跳 SwingUpTimeout、CLI 还等 60 s」的分裂。
            int timeoutMs;
            bool deadlineGiven = command.Has("timeout-ms") || command.Has("timeout");
            if (deadlineGiven)
            {
                string rawTimeout = command.Value("timeout-ms") ?? command.Value("timeout");
                if (!command.TryInt("timeout-ms", out timeoutMs) && !command.TryInt("timeout", out timeoutMs))
                    return BadNumber("timeout-ms", rawTimeout, started);
                if (timeoutMs <= 0)
                {
                    _output.ErrorLine("invalid_arguments",
                        "旗标 --timeout-ms 必须是正整数毫秒（本次起摆截止），收到 \"" + (rawTimeout ?? string.Empty) + "\"",
                        "invalid_arguments", ExitCodes.InvalidArguments);
                    return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
                }
            }
            else
            {
                timeoutMs = _engine.SwingUpParams.TimeoutMs;
                if (timeoutMs <= 0) timeoutMs = 30000;   // 起摆截止兜底，默认 30 s（S12 口径）
            }

            // 全局 --timeout（秒）是 CLI 自己的单命令看门狗，与起摆截止各管一层：它更短就先中断等待、
            // 按 FaultCode:SwingUpTimeout 收口，但**不改**控制层截止。提前说一声，免得分不清是谁到点。
            long cliWatchdogMs = CommandTimeoutBudgetMs(started);
            if (cliWatchdogMs > 0 && cliWatchdogMs < timeoutMs)
            {
                _output.Warn("--timeout 单命令执行上限 " + cliWatchdogMs.ToString(CultureInfo.InvariantCulture) +
                    " ms 短于本次起摆截止 " + timeoutMs.ToString(CultureInfo.InvariantCulture) +
                    " ms：到点由 CLI 中断等待收口，控制层截止不变。");
            }

            try
            {
                // 命令行给了截止 = 本次起摆的截止：克隆当前起摆参数只改 TimeoutMs，走既有 SetSwingUpParams 的
                // generation 双缓冲提交路径（帧首 SwapIfDirty 先于 pending 命令顶换，见 PendulumEngine），
                // 再请求起摆。不绕过它直接写 _swingActive，也不新增第二套超时变量。
                if (deadlineGiven && _engine.SwingUpParams.TimeoutMs != timeoutMs)
                {
                    SwingUpParams swing = _engine.SwingUpParams.Clone();
                    swing.TimeoutMs = timeoutMs;
                    _engine.SetSwingUpParams(swing);
                }
                _engine.SwingUp();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:SwingUpTimeout", ex.GetType().Name + ": " + ex.Message, "swingup", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.BusFault, "FaultCode:SwingUpTimeout");
            }

            // SwingUp() 只把命令交给周期线程。第一拍还是 Enabled 不能当成起摆失败。
            long swingSeen = _clock.ElapsedMilliseconds;
            long deadline = swingSeen + timeoutMs;
            bool gcanProbeDone = false;
            long motionProbeLog = 0;
            while (_clock.ElapsedMilliseconds < deadline)
            {
                Pump();
                if (_cancelRequested || _exitRequested)
                    return CommandResult.Fail(ExitCodes.Cancelled, "cancelled");
                // --timeout 到点：只中断起摆等待并按超时收口（归它既有的起摆超时码），不急停。
                if (CommandExpired) return CommandResult.Timeout();

                PendulumTelemetry t;
                bool have = TrySnapshot(out t);
                EngineState state = _engine.State;
                long swingElapsed = _clock.ElapsedMilliseconds - swingSeen;
                if (have && swingElapsed <= 2000 && swingElapsed - motionProbeLog >= 100)
                {
                    motionProbeLog = swingElapsed;
                    _output.Warn("motion t=" + swingElapsed + "ms arm=" + t.ArmPositionCount +
                        " phi=" + F2(t.PhiRad) + " CH1=" + t.PendulumCount + "/" + t.PendulumFreqCh1Hz +
                        "Hz CH2=" + t.PendulumCountCh2 + "/" + t.PendulumFreqCh2Hz + "Hz");
                }

                if (state == EngineState.Balancing)
                {
                    _output.AckWith("swingup", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                        "swingup", "phase=swing→balance  omega=" + (have ? F2(t.OmegaRadPerSec) : "0.00") + " rad/s  elapsed=" +
                        CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started),
                        e => e.Str("phase", "swing→balance").Num("omegaRadPerSec", have ? t.OmegaRadPerSec : 0)
                             .Num("elapsedSec", (_clock.ElapsedMilliseconds - started) / 1000.0));
                    return CommandResult.Success();
                }

                if (state != EngineState.Swinging)
                {
                    if (state == EngineState.Enabled &&
                        _clock.ElapsedMilliseconds - swingSeen < 1500 &&
                        !SwingUpAlreadyRefused(_lastDiagnostic))
                    {
                        Thread.Sleep(20);
                        continue;
                    }
                    FaultCode fault = have ? t.FaultCode : FaultCode.None;
                    int code = ExitCodes.ForFault(fault);
                    if (code == ExitCodes.Ok) code = ExitCodes.BusFault;
                    string detail = "起摆中断，状态 " + state + "，故障 " + fault;
                    return FailEcho(command, started, code, "FaultCode:" + fault, detail);
                }

                if (!gcanProbeDone && have && t.SwingUpPhase > 0.4)
                {
                    gcanProbeDone = true;
                    uint[] raw;
                    string probeError;
                    if (_engine.TryReadGcanCounterSnapshot(out raw, out probeError))
                    {
                        _output.Warn("GC1502 SDO 0x6003: " + string.Join(",", raw) +
                            "；PDO: CH1=" + t.PendulumCount + "/" + t.PendulumFreqCh1Hz +
                            "Hz CH2=" + t.PendulumCountCh2 + "/" + t.PendulumFreqCh2Hz + "Hz");
                    }
                    else
                    {
                        _output.Warn("GC1502 SDO 对照读取失败：" + probeError);
                    }
                }

                // 切换判据已满足 = SwitchCountdown 归 0（01 §7）。起步那几拍判据必不满足，加 0.1s 下限防初值误判。
                if (have && t.SwingUpPhase > 0.1 && t.SwitchCountdown == 0)
                {
                    _output.AckWith("swingup", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                        "swingup", "phase=swing→balance-ready  omega=" + F2(t.OmegaRadPerSec) + " rad/s  elapsed=" +
                        CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started),
                        e => e.Str("phase", "swing→balance-ready").Num("omegaRadPerSec", t.OmegaRadPerSec)
                             .Num("elapsedSec", (_clock.ElapsedMilliseconds - started) / 1000.0));
                    return CommandResult.Success();
                }

                Thread.Sleep(20);
            }

            return FailEcho(command, started, ExitCodes.BusFault, "FaultCode:SwingUpTimeout",
                "起摆 " + timeoutMs.ToString(CultureInfo.InvariantCulture) + " ms 未达切换判据");
        }

        // ---------- 7. balance ----------

        private CommandResult CmdBalance(ParsedCommand command, StateGate gate, long started)
        {
            CommandResult confirm;
            if (!ConfirmIfNeeded(command, out confirm)) return EchoConfirmFail(command, started, confirm);

            try
            {
                _engine.Balance();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:BalanceLost", ex.GetType().Name + ": " + ex.Message, "balance", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.Interlock, "FaultCode:BalanceLost");
            }

            PendulumTelemetry t;
            bool have = TrySnapshot(out t);

            int seconds;
            if (command.TryInt("seconds", out seconds) && seconds > 0)
            {
                CommandResult hold = HoldMotion(command, "balance", seconds, started);
                if (!hold.Ok) return hold;
                return CommandResult.Success();
            }

            if (command.Has("seconds"))
            {
                _output.Warn("! warning  balance --seconds 0 表示不限时运行，靠 Ctrl+C 或联锁停机");
            }

            _output.AckWith("balance", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "balance", "state=Balancing  偏离直立 " + Signed(have ? t.ThetaFromUprightRad : 0) + " rad  (" +
                CliOutput.FormatSeconds(_clock.ElapsedMilliseconds - started) + ")",
                e => e.Num("thetaFromUprightRad", have ? t.ThetaFromUprightRad : 0));
            return CommandResult.Success();
        }

        // ---------- 8. stop / 10. fault-reset ----------

        /// <summary>
        /// 受控停（QuickStop 路径）：0x0002 按 0x6085 斜坡减速 → 确认 QuickStopActive → 0x0000 去使能（等待有界 2s）。
        /// 清 EStopLatch 前只读复检 S11 硬接线急停，未松开保持 Fault 并拒绝（裁定 5）。
        /// </summary>
        private CommandResult CmdStop(ParsedCommand command, StateGate gate, long started)
        {
            if (gate == StateGate.Idempotent)
            {
                _output.AckWith("stop", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "already stopped", "state=Stopped  estopLatch=false", e => e.Bool("estopLatch", false));
                return CommandResult.Success();
            }
            return RunStopSequence("stop", started);
        }

        private CommandResult CmdFaultReset(ParsedCommand command, StateGate gate, long started)
        {
            return RunStopSequence("fault-reset", started);
        }

        private CommandResult RunStopSequence(string commandName, long started)
        {
            CommandResult precheck = PrecheckHardwareEStop(commandName, started);
            if (!precheck.Ok) return precheck;

            try
            {
                _engine.Stop();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:StopSequenceTimeout", ex.GetType().Name + ": " + ex.Message, commandName, Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.DeviceFault, "FaultCode:StopSequenceTimeout");
            }

            PendulumTelemetry t;
            bool have = TrySnapshot(out t);
            double phiDev = have ? t.PhiDevFromHomeRad : 0;
            bool latched = _engine.IsEStopLatched;
            _output.AckWith(commandName, true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                commandName, "state=" + StateNow() + "  estopLatch=" + (latched ? "true" : "false") +
                "  φ偏差(起始位0)=" + Signed(phiDev) + " rad" + (commandName == "fault-reset" ? "  interlocks=clear" : string.Empty),
                e => e.Bool("estopLatch", latched).Num("phiDevFromHomeRad", phiDev)
                     .Str("interlocks", commandName == "fault-reset" ? "clear" : "checked"));
            _pendingFaultExit = 0;
            return CommandResult.Success();
        }

        /// <summary>
        /// 只读复检 S11（硬接线急停 / STO）。仍闭合就拒绝并保持 Fault（裁定 5）。
        /// 证据取控制层 EmergencyStopInputActive（0x6041 的 Quick Stop 位）+ FaultCode=EStopInput。
        /// 本案例 PDO 无独立 DI 通道，硬急停只能从状态字取证据：驱动已下电时「仍闭合」与「已松开」
        /// 在状态字上不可区分，所以文案必须写明需现场确认，不能说成软件百分百能判。
        /// </summary>
        private CommandResult PrecheckHardwareEStop(string commandName, long started)
        {
            if (_engine == null) return CommandResult.Success();

            PendulumTelemetry t = new PendulumTelemetry();
            bool have = TrySnapshot(out t);
            // 自己的受控停（QuickStop 路径）会把驱动送进 QuickStopActive，与急停/STO 在状态字上同形，
            // 受控停进行中状态字证据不判，免得连敲 stop 把自己的受控停误报成硬急停。
            bool inputActive = !_engine.IsControlledStopActive && _engine.EmergencyStopInputActive;
            bool faultSaysEStop = have && t.FaultCode == FaultCode.EStopInput;
            if (!inputActive && !faultSaysEStop) return CommandResult.Success();

            _output.ErrorLine("interlock",
                "硬接线急停 / STO 证据仍在（S11），保持 Fault 并拒绝 " + commandName + "。" +
                "证据：状态字 0x6041 QuickStop 位=" + (inputActive ? "动作" : "未动作") +
                "，FaultCode=" + (have ? t.FaultCode.ToString() : "None") +
                "，EStopLatch=" + (_engine.IsEStopLatched ? "true" : "false") +
                "，θ=" + Rad(t.ThetaRad) + " rad。" +
                "注意：硬急停只能从状态字取证据，驱动已下电时「仍闭合」与「已松开」在状态字上不可区分，" +
                "请现场确认急停按钮 / STO 已松开后再复位。",
                "FaultCode:EStopInput", ExitCodes.Interlock);
            _pendingFaultExit = ExitCodes.Interlock;
            return CommandResult.Fail(ExitCodes.Interlock, "FaultCode:EStopInput");
        }

        // ---------- 9. estop ----------

        private CommandResult CmdEStop(ParsedCommand command, long started)
        {
            string reason = command.Value("reason") ?? "manual";
            try
            {
                _engine.EmergencyStop();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:DriveFault", "急停清零动作失败：" + ex.GetType().Name + ": " + ex.Message, "estop", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.DeviceFault, "FaultCode:DriveFault");
            }
            _output.Event("estop", "estop", e => e.Str("reason", reason).Bool("estopLatch", true));
            PendulumTelemetry t;
            bool have = TrySnapshot(out t);
            _output.AckWith("estop", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "estop", "state=" + StateNow() + "  estopLatch=true  reason=" + reason,
                e => e.Str("reason", reason).Bool("estopLatch", true).Num("phiDevFromHomeRad", have ? t.PhiDevFromHomeRad : 0));
            _output.Warn("软件 EmergencyStop() 只把 0x6040 清零，不是安全回路，不替代硬接线急停 / STO / 限位。");
            return CommandResult.Success();
        }

        // ---------- 11/12/20. setpid / setswingup / setlimits ----------

        private CommandResult CmdSetPid(ParsedCommand command, long started)
        {
            PidGains before = _engine == null ? new PidGains() : _engine.BalancePid;
            if (!command.AnyFlag())
            {
                if (!_options.Json && !_options.Quiet) _output.Line(PidGainTable(before));
                if (!_options.Json && !_options.Quiet) _output.Line(AccelerationLawSummary(before));
                return EchoParams("setpid", started, PidSummary(before), e => WritePidFields(e, before));
            }

            // clone 现值再覆盖：没给的字段（含另一环、TdLp / 限幅 / 死区）一律保留，不许清零。
            PidGains gains = before;
            var deltas = new List<string>();

            // 当前生效的加速度律：带符号 = 相对现值增减，不带符号 = 绝对设置（与历史 kp/ki/kd 同一语义）。
            if (!ApplyGainFlag(command, "ka", ref gains.Ka, deltas)) return BadNumber("ka", command.Value("ka"), started);
            if (!ApplyGainFlag(command, "kad", ref gains.Kad, deltas)) return BadNumber("kad", command.Value("kad"), started);
            if (!ApplyGainFlag(command, "kai", ref gains.Kai, deltas)) return BadNumber("kai", command.Value("kai"), started);
            // 历史字段：保留读写只为旧参数文件往返，当前控制律不读取。
            // 历史外环 kp/ki/kd 与内环 kp-phi/ki-phi/kd-phi：带符号 = 相对增减，不带符号 = 绝对设置。
            if (!ApplyGainFlag(command, "kp", ref gains.Kp, deltas)) return BadNumber("kp", command.Value("kp"), started);
            if (!ApplyGainFlag(command, "ki", ref gains.Ki, deltas)) return BadNumber("ki", command.Value("ki"), started);
            if (!ApplyGainFlag(command, "kd", ref gains.Kd, deltas)) return BadNumber("kd", command.Value("kd"), started);
            if (!ApplyGainFlag(command, "kp-phi", ref gains.KpPhi, deltas)) return BadNumber("kp-phi", command.Value("kp-phi"), started);
            if (!ApplyGainFlag(command, "ki-phi", ref gains.KiPhi, deltas)) return BadNumber("ki-phi", command.Value("ki-phi"), started);
            if (!ApplyGainFlag(command, "kd-phi", ref gains.KdPhi, deltas)) return BadNumber("kd-phi", command.Value("kd-phi"), started);

            // 滤波 / 限幅类：一律绝对设置（负号就是取值本身，如 out-min=-0.35）。
            if (command.Has("td-lp-ms") && !command.TryDouble("td-lp-ms", out gains.TdLpMs)) return BadNumber("td-lp-ms", command.Value("td-lp-ms"), started);
            if (command.Has("out-min") && !command.TryDouble("out-min", out gains.OutMin)) return BadNumber("out-min", command.Value("out-min"), started);
            if (command.Has("out-max") && !command.TryDouble("out-max", out gains.OutMax)) return BadNumber("out-max", command.Value("out-max"), started);
            if (command.Has("out-rate") && !command.TryDouble("out-rate", out gains.OutRateLimit)) return BadNumber("out-rate", command.Value("out-rate"), started);
            if (command.Has("max-i") && !command.TryDouble("max-i", out gains.MaxIntegral)) return BadNumber("max-i", command.Value("max-i"), started);
            if (command.Has("deadband") && !command.TryDouble("deadband", out gains.DeadBand)) return BadNumber("deadband", command.Value("deadband"), started);

            // 加速度律限幅与方向：绝对设置。--sign 只接受 +1 / -1，其余取值一律拒收。
            if (command.Has("acc-max") && !command.TryDouble("acc-max", out gains.AccMax)) return BadNumber("acc-max", command.Value("acc-max"), started);
            if (command.Has("arm-rate-max") && !command.TryDouble("arm-rate-max", out gains.ArmRateMax)) return BadNumber("arm-rate-max", command.Value("arm-rate-max"), started);
            if (command.Has("sign"))
            {
                string rawSign = (command.Value("sign") ?? string.Empty).Trim();
                if (rawSign != "+1" && rawSign != "-1")
                {
                    _output.ErrorLine("invalid_arguments",
                        "--sign 只接受 +1 或 -1，收到 \"" + rawSign + "\"", "invalid_arguments", ExitCodes.InvalidArguments);
                    return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
                }
                gains.Sign = rawSign == "-1" ? -1.0 : 1.0;
            }

            string reason;
            // 结构性判据先于 IsValid：这些值被控制层按默认补齐时，CLI 报的"已生效"就与现场实际不符。
            if (!(gains.Ka > PidGains.GravityOverPendulumLength))
            {
                _output.ErrorLine("invalid_arguments",
                    "Ka 必须大于 g/l ≈ " + PidGains.GravityOverPendulumLength.ToString("0.#", CultureInfo.InvariantCulture) +
                    "，否则任何摆臂动作都稳不住（当前 Ka=" + F3(gains.Ka) + "）",
                    "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            if (!(gains.Kad > 0))
            {
                _output.ErrorLine("invalid_arguments", "Kad 必须大于 0", "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            if (!(gains.AccMax > 0))
            {
                _output.ErrorLine("invalid_arguments", "AccMax 必须大于 0 [rad/s²]", "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            if (!(gains.ArmRateMax > 0))
            {
                _output.ErrorLine("invalid_arguments", "ArmRateMax 必须大于 0 [rad/s]", "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            if (!gains.IsValid(out reason))
            {
                _output.ErrorLine("invalid_arguments", "PidGains 不合法，整体未写入：" + reason, "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }

            _engine.SetBalancePid(gains);
            PidGains after = _engine.BalancePid;

            if (!_options.Json && !_options.Quiet)
            {
                _output.Line("setpid 增益对照（带符号=相对增减，不带=绝对设置）:");
                for (int i = 0; i < deltas.Count; i++) _output.Line(deltas[i]);
                _output.Line("已生效（generation " + before.Generation.ToString(CultureInfo.InvariantCulture) +
                             "→" + after.Generation.ToString(CultureInfo.InvariantCulture) +
                             "，双缓冲下个周期拍首顶换）");
            }
            _output.WriteLogRecord("pid_changed",
                string.Join("  ", deltas.ToArray()) + "  gen " + before.Generation.ToString(CultureInfo.InvariantCulture) +
                "→" + after.Generation.ToString(CultureInfo.InvariantCulture),
                "setpid", true, 0, "ok");
            return EchoParams("setpid", started, PidSummary(after), e =>
            {
                WritePidFields(e, after);
                e.Bool("applied", true).Str("changes", string.Join("  ", deltas.ToArray()))
                 .Int("genBefore", before.Generation).Int("genAfter", after.Generation);
            });
        }

        private CommandResult CmdSetSwingUp(ParsedCommand command, long started)
        {
            SwingUpParams swing = _engine == null ? new SwingUpParams() : _engine.SwingUpParams;
            if (!command.AnyFlag())
                return EchoParams("setswingup", started, SwingSummary(swing), e => WriteSwingFields(e, swing));

            if (command.Has("energy-gain") && !command.TryDouble("energy-gain", out swing.TargetEnergyGain)) return BadNumber("energy-gain", command.Value("energy-gain"), started);
            if (command.Has("ke") && !command.TryDouble("ke", out swing.Ke)) return BadNumber("ke", command.Value("ke"), started);
            if (command.Has("amax") && !command.TryDouble("amax", out swing.AMax)) return BadNumber("amax", command.Value("amax"), started);
            if (command.Has("kphi") && !command.TryDouble("kphi", out swing.KPhi)) return BadNumber("kphi", command.Value("kphi"), started);
            if (command.Has("kphidot") && !command.TryDouble("kphidot", out swing.KPhiDot)) return BadNumber("kphidot", command.Value("kphidot"), started);
            if (command.Has("pump-amp") && !command.TryDouble("pump-amp", out swing.PumpAmplitude)) return BadNumber("pump-amp", command.Value("pump-amp"), started);
            if (command.Has("pump-hz") && !command.TryDouble("pump-hz", out swing.PumpFrequencyHz)) return BadNumber("pump-hz", command.Value("pump-hz"), started);
            if (command.Has("theta-switch") && !command.TryDouble("theta-switch", out swing.ThetaSwitchRad)) return BadNumber("theta-switch", command.Value("theta-switch"), started);
            if (command.Has("omega-switch") && !command.TryDouble("omega-switch", out swing.OmegaSwitchRadPerSec)) return BadNumber("omega-switch", command.Value("omega-switch"), started);
            if (command.Has("phi-switch") && !command.TryDouble("phi-switch", out swing.PhiSwitchRad)) return BadNumber("phi-switch", command.Value("phi-switch"), started);
            if (command.Has("hold-cycles") && !command.TryInt("hold-cycles", out swing.SwitchHoldCycles)) return BadNumber("hold-cycles", command.Value("hold-cycles"), started);
            int timeoutMs;
            if (command.Has("timeout-ms") || command.Has("timeout"))
            {
                if (!command.TryInt("timeout-ms", out timeoutMs) && !command.TryInt("timeout", out timeoutMs))
                    return BadNumber("timeout-ms", command.Value("timeout-ms") ?? command.Value("timeout"), started);
                swing.TimeoutMs = timeoutMs;
            }

            string reason;
            if (!swing.IsValid(out reason))
            {
                _output.ErrorLine("invalid_arguments", "SwingUpParams 不合法，整体未写入：" + reason, "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            _engine.SetSwingUpParams(swing);
            SwingUpParams after = _engine.SwingUpParams;
            return EchoParams("setswingup", started, SwingSummary(after), e => WriteSwingFields(e, after));
        }

        private CommandResult CmdSetLimits(ParsedCommand command, long started)
        {
            SafetyLimits limits = _engine == null ? new SafetyLimits() : _engine.SafetyLimits;
            if (!command.AnyFlag())
                return EchoParams("setlimits", started, LimitsSummary(limits), e => WriteLimitFields(e, limits));

            if (command.Has("theta-trip") && !command.TryDouble("theta-trip", out limits.ThetaTripRad)) return BadNumber("theta-trip", command.Value("theta-trip"), started);
            if (command.Has("theta-lost") && !command.TryDouble("theta-lost", out limits.ThetaLostRad)) return BadNumber("theta-lost", command.Value("theta-lost"), started);
            if (command.Has("phi-err-max") && !command.TryDouble("phi-err-max", out limits.PhiErrMaxRad)) return BadNumber("phi-err-max", command.Value("phi-err-max"), started);
            if (command.Has("phi-min") && !command.TryDouble("phi-min", out limits.PhiMinRad)) return BadNumber("phi-min", command.Value("phi-min"), started);
            if (command.Has("phi-max") && !command.TryDouble("phi-max", out limits.PhiMaxRad)) return BadNumber("phi-max", command.Value("phi-max"), started);
            if (command.Has("omega-arm-max") && !command.TryDouble("omega-arm-max", out limits.OmegaArmMaxRadPerSec)) return BadNumber("omega-arm-max", command.Value("omega-arm-max"), started);
            if (command.Has("jeq") && !command.TryDouble("jeq", out limits.JEq)) return BadNumber("jeq", command.Value("jeq"), started);
            if (command.Has("mgl") && !command.TryDouble("mgl", out limits.Mgl)) return BadNumber("mgl", command.Value("mgl"), started);

            string reason;
            if (!limits.IsValid(out reason))
            {
                _output.ErrorLine("invalid_arguments", "SafetyLimits 不合法，整体未写入：" + reason, "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            SafetyLimits before = _engine.SafetyLimits;
            _engine.SetSafetyLimits(limits);
            SafetyLimits after = _engine.SafetyLimits;
            _output.WriteLogRecord("limits_changed",
                "θ_trip " + F2(before.ThetaTripRad) + "→" + F2(after.ThetaTripRad) +
                "  θ_lost " + F2(before.ThetaLostRad) + "→" + F2(after.ThetaLostRad) +
                "  φ_err " + F2(before.PhiErrMaxRad) + "→" + F2(after.PhiErrMaxRad) +
                "  φ∈[" + F2(after.PhiMinRad) + "," + F2(after.PhiMaxRad) + "]",
                "setlimits", true, 0, "ok");
            return EchoParams("setlimits", started, LimitsSummary(after), e => WriteLimitFields(e, after));
        }

        private CommandResult EchoParams(string commandName, long started, string human, Action<JsonEnvelope> extra)
        {
            _output.AckWith(commandName, true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                commandName, human, extra);
            return CommandResult.Success();
        }

        private CommandResult BadNumber(string flag, string raw, long started)
        {
            string message = "旗标 --" + flag + " 的取值 \"" + (raw ?? string.Empty) + "\" 不是数值";
            _output.ErrorLine("invalid_arguments", message, "invalid_arguments", ExitCodes.InvalidArguments);
            return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
        }

        // ---------- 13/14. save-config / load-config ----------

        private CommandResult CmdSaveConfig(ParsedCommand command, long started)
        {
            string path = command.Value("path");
            if (string.IsNullOrWhiteSpace(path)) path = ParamStore.DefaultPath;
            string error;
            PidGains pid = _engine.BalancePid;
            SwingUpParams swing = _engine.SwingUpParams;
            SafetyLimits limits = _engine.SafetyLimits;
            // deniPath 只作整定溯源记录写进文件，不拿它切拓扑。
            if (!ParamStore.Save(path, pid, swing, limits, _engine.DeniPath, out error))
            {
                _output.ErrorLine("config_invalid", "写参数文件失败：" + error, "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }
            long bytes = 0;
            try
            {
                bytes = new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // 文件长度只用于显示，取不到不影响保存结果，但必须留痕。
                _output.WriteLogRecord("size_unavailable", ex.GetType().Name + ": " + ex.Message, "save-config", false,
                    ExitCodes.Ok, "ok");
            }
            // 回退到 %AppData% / 发现旧路径参数文件：明说，不静默。
            if (!string.IsNullOrEmpty(ParamStore.EffectivePathNote))
                _output.Warn("! warning  参数文件路径：" + ParamStore.EffectivePathNote);
            _output.AckWith("save-config", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "saved", "path=" + path + "  bytes=" + bytes.ToString(CultureInfo.InvariantCulture) +
                "  gen=" + pid.Generation.ToString(CultureInfo.InvariantCulture) + "/" +
                swing.Generation.ToString(CultureInfo.InvariantCulture) + "/" +
                limits.Generation.ToString(CultureInfo.InvariantCulture),
                e => e.Str("path", path).Int("bytes", bytes)
                     .Int("pidGen", pid.Generation).Int("swingGen", swing.Generation).Int("limitsGen", limits.Generation));
            return CommandResult.Success();
        }

        private CommandResult CmdLoadConfig(ParsedCommand command, StateGate gate, long started)
        {
            string path = command.Value("path");
            if (string.IsNullOrWhiteSpace(path)) path = ParamStore.DefaultPath;
            return ApplyConfigFile(path, started);
        }

        private CommandResult ApplyConfigFile(string path, long started)
        {
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            string deniPath;
            string deniNote;
            string error;
            if (!ParamStore.TryLoad(path, _engine.DeniPath, out pid, out swing, out limits, out deniPath, out deniNote, out error))
            {
                // 载入的是默认参数文件时，status 行要跟着改口：否则前面「整份拒载」的旧结论会一直挂着。
                ParamStore.ReportDefaultFileLoad(path, false, error, null);
                _output.ErrorLine("config_invalid", "读参数文件失败：" + error, "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }

            string reason;
            if (!pid.IsValid(out reason) || !swing.IsValid(out reason) || !limits.IsValid(out reason))
            {
                ParamStore.ReportDefaultFileLoad(path, false, "参数文件字段不合法，整体未生效：" + reason, null);
                _output.ErrorLine("config_invalid", "参数文件字段不合法，整体未生效：" + reason, "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }

            ParamStore.ReportDefaultFileLoad(path, true, null, deniNote);
            _engine.SetBalancePid(pid);
            _engine.SetSwingUpParams(swing);
            _engine.SetSafetyLimits(limits);
            // 文件里记的 DENI 与当前生效的不同：只提示，不切拓扑、不换 DENI。
            if (!string.IsNullOrEmpty(deniNote))
                _output.Warn("! warning  " + deniNote);
            if (!string.IsNullOrEmpty(ParamStore.EffectivePathNote))
                _output.Warn("! warning  参数文件路径：" + ParamStore.EffectivePathNote);
            _output.AckWith("load-config", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "loaded", "path=" + path + "  Ka=" + F3(pid.Ka) + " Kad=" + F3(pid.Kad) + " Kai=" + F3(pid.Kai) +
                "  历史kp=" + F3(pid.Kp) + "  pumpHz=" + F2(swing.PumpFrequencyHz) +
                "  thetaTripRad=" + F2(limits.ThetaTripRad) +
                // 联合捕获门的 6 个值原样回显文件里读到的数（0 = 文件未配置，控制层按内置默认补齐）：
                // 参数持久化往返核对就靠这一行，不需要再去翻 JSON。
                "  captureGate(uMax=" + F2(swing.CaptureModeAmplitudeMaxRad) + " rad, strokePerU=" +
                F2(swing.CaptureStrokePerModeRad) + " rad/rad, margin=" + F2(swing.CaptureStrokeMarginRad) +
                " rad, adverseRate=" + F2(swing.CaptureAdverseRateStrokeSec) + " s, armRateMax=" +
                F2(swing.CaptureArmRateLimitRadPerSec) + " rad/s, omegaN=" +
                F2(swing.CapturePendulumRateRadPerSec) + " rad/s)",
                e => e.Str("path", path).Num("ka", pid.Ka).Num("kad", pid.Kad).Num("kai", pid.Kai)
                     .Num("kp", pid.Kp).Num("pumpHz", swing.PumpFrequencyHz)
                     .Num("thetaTripRad", limits.ThetaTripRad).Num("phiHomeRad", ReadPhiHome())
                     .Num("captureModeAmplitudeMaxRad", swing.CaptureModeAmplitudeMaxRad)
                     .Num("captureStrokePerModeRad", swing.CaptureStrokePerModeRad)
                     .Num("captureStrokeMarginRad", swing.CaptureStrokeMarginRad)
                     .Num("captureAdverseRateStrokeSec", swing.CaptureAdverseRateStrokeSec)
                     .Num("captureArmRateLimitRadPerSec", swing.CaptureArmRateLimitRadPerSec)
                     .Num("capturePendulumRateRadPerSec", swing.CapturePendulumRateRadPerSec));
            return CommandResult.Success();
        }

        private double ReadPhiHome()
        {
            PendulumTelemetry t;
            return TrySnapshot(out t) ? t.PhiHomeRad : 0;
        }

        // ---------- 15/16. telemetry / watch ----------

        private CommandResult CmdTelemetry(ParsedCommand command, long started)
        {
            double hz = 1.0;
            if (command.Has("hz"))
            {
                double raw;
                if (!command.TryDouble("hz", out raw) || raw < 1.0 || raw > 20.0)
                {
                    _output.ErrorLine("invalid_arguments", "--hz 取值范围 1..20", "invalid_arguments", ExitCodes.InvalidArguments);
                    return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
                }
                hz = raw;
            }
            int seconds = -1;
            if (command.Has("seconds") && !command.TryInt("seconds", out seconds))
                return BadNumber("seconds", command.Value("seconds"), started);

            if (command.Has("once"))
            {
                PendulumTelemetry t = new PendulumTelemetry();
                bool have = TrySnapshot(out t);
                if (!_options.Json && !_options.Quiet) _output.Line(TelemetryHeader());
                WriteTelemetryLine(t, have);
                return CommandResult.Success();
            }
            return RunTelemetryLoop(command, hz, seconds, started);
        }

        private CommandResult CmdWatch(ParsedCommand command, long started)
        {
            double interval = 1.0;
            if (command.Has("interval"))
            {
                double raw;
                if (!command.TryDouble("interval", out raw) || raw <= 0)
                    return BadNumber("interval", command.Value("interval"), started);
                interval = raw;
            }
            int seconds = -1;
            if (command.Has("seconds") && !command.TryInt("seconds", out seconds))
                return BadNumber("seconds", command.Value("seconds"), started);
            return RunWatchLoop(command, interval, seconds, started);
        }

        private CommandResult RunTelemetryLoop(ParsedCommand command, double hz, int seconds, long started)
        {
            bool headerWritten = false;
            long deadline = seconds > 0 ? _clock.ElapsedMilliseconds + seconds * 1000L : long.MaxValue;
            int intervalMs = Math.Max(1, (int)(1000.0 / hz));

            while (_clock.ElapsedMilliseconds < deadline)
            {
                Pump();
                if (_cancelRequested || _exitRequested) return CommandResult.Fail(ExitCodes.Cancelled, "cancelled");
                // --timeout 到点：只中断流式输出等待并按超时收口，不急停。
                if (CommandExpired) return CommandResult.Timeout();
                PendulumTelemetry t;
                bool have = TrySnapshot(out t);
                if (!_options.Json && !headerWritten)
                {
                    _output.Line(TelemetryHeader());
                    headerWritten = true;
                }
                WriteTelemetryLine(t, have);

                if (have && t.FaultCode != FaultCode.None && t.FaultCode != FaultCode.UserStop)
                {
                    int code = ExitCodes.ForFault(t.FaultCode);
                    _output.ErrorLine("interlock", "遥测显示故障 " + t.FaultCode + "，停止流式输出",
                        "FaultCode:" + t.FaultCode, code);
                    return CommandResult.Fail(code == ExitCodes.Ok ? ExitCodes.BusFault : code, "FaultCode:" + t.FaultCode);
                }
                Thread.Sleep(intervalMs);
            }
            return CommandResult.Success();
        }

        private CommandResult RunWatchLoop(ParsedCommand command, double intervalSeconds, int seconds, long started)
        {
            long deadline = seconds > 0 ? _clock.ElapsedMilliseconds + seconds * 1000L : long.MaxValue;
            int intervalMs = Math.Max(100, (int)(intervalSeconds * 1000.0));
            long begin = _clock.ElapsedMilliseconds;

            while (_clock.ElapsedMilliseconds < deadline)
            {
                Pump();
                if (_cancelRequested || _exitRequested) return CommandResult.Fail(ExitCodes.Cancelled, "cancelled");
                // --timeout 到点：只中断流式输出等待并按超时收口，不急停。
                if (CommandExpired) return CommandResult.Timeout();
                PendulumTelemetry t;
                bool have = TrySnapshot(out t);
                WriteWatchLine(t, have, _clock.ElapsedMilliseconds - begin);

                if (have && t.FaultCode != FaultCode.None && t.FaultCode != FaultCode.UserStop)
                {
                    int code = ExitCodes.ForFault(t.FaultCode);
                    _output.ErrorLine("interlock", "监视中命中故障 " + t.FaultCode, "FaultCode:" + t.FaultCode, code);
                    return CommandResult.Fail(code == ExitCodes.Ok ? ExitCodes.BusFault : code, "FaultCode:" + t.FaultCode);
                }
                Thread.Sleep(intervalMs);
            }
            return CommandResult.Success();
        }

        // ---------- 17/18/19/22. quit / help / version / log-path ----------

        private CommandResult CmdQuit(ParsedCommand command, long started)
        {
            _exitRequested = true;
            int code = Teardown(true);
            _output.AckWith("quit", code == ExitCodes.Ok, code, code == ExitCodes.Ok ? "ok" : "teardown_failed",
                _clock.ElapsedMilliseconds - started, StateNow(), "quit",
                "teardown=" + (code == ExitCodes.Ok ? "clean" : "failed"), e => e.Str("teardown", code == ExitCodes.Ok ? "clean" : "failed"));
            return code == ExitCodes.Ok ? CommandResult.Success() : CommandResult.Fail(code, "teardown_failed");
        }

        private CommandResult CmdHelp(ParsedCommand command, long started)
        {
            if (command.Positional.Count > 0)
            {
                CommandSpec spec = CommandTable.Find(command.Positional[0]);
                if (spec == null)
                {
                    _output.ErrorLine("invalid_arguments", "未知命令 \"" + command.Positional[0] + "\"", "invalid_arguments", ExitCodes.InvalidArguments);
                    return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
                }
                _output.Line(CliCommandParser.BuildCommandHelp(spec));
                return CommandResult.Success();
            }
            _output.Line(CliCommandParser.BuildHelpText());
            return CommandResult.Success();
        }

        private CommandResult CmdVersion(ParsedCommand command, long started)
        {
            string text = CliCommandParser.BuildVersionText();
            if (_options.Json)
                _output.AckWith("version", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "version", text, e => e.Str("version", text));
            else
                _output.Line(text);
            return CommandResult.Success();
        }

        private CommandResult CmdLogPath(ParsedCommand command, long started)
        {
            string path = _output.Log == null ? string.Empty : _output.Log.CurrentFilePath;
            if (string.IsNullOrEmpty(path))
                path = _output.Log == null ? string.Empty : System.IO.Path.Combine(_output.Log.DirectoryPath, "(尚未开写)");
            if (_options.Json)
                _output.AckWith("log-path", true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                    "log path", path, e => e.Str("logPath", path).Str("logDir", _output.Log == null ? string.Empty : _output.Log.DirectoryPath));
            else
                _output.Line(path);
            return CommandResult.Success();
        }

        // ---------- 21. zero ----------

        private CommandResult CmdZero(ParsedCommand command, StateGate gate, long started)
        {
            if (command.Positional.Count == 0)
            {
                _output.ErrorLine("invalid_arguments", "用法: zero pendulum | zero arm", "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }
            string what = command.Positional[0].ToLowerInvariant();
            if (what != "pendulum" && what != "arm")
            {
                _output.ErrorLine("invalid_arguments", "用法: zero pendulum | zero arm，收到 \"" + command.Positional[0] + "\"",
                    "invalid_arguments", ExitCodes.InvalidArguments);
                return CommandResult.Fail(ExitCodes.InvalidArguments, "invalid_arguments");
            }

            PendulumTelemetry t;
            bool have = TrySnapshot(out t);

            if (what == "pendulum" && have && _engine.PendulumCountsPerRev > 0)
            {
                double theta = t.ThetaRad;
                if (Math.Abs(theta) > ZERO_PENDULUM_TOLERANCE_RAD)
                {
                    _output.Line("摆杆须松手自然下垂。当前 θ=" + Rad(theta) + " rad，看起来不在下垂位。");
                    _output.ErrorLine("config_invalid", "请把摆杆放到自然下垂位再执行", "FaultCode:ConfigInvalid", ExitCodes.ConfigError);
                    return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
                }
            }
            else if (what == "pendulum" && _engine.PendulumCountsPerRev <= 0)
            {
                // CPR 未标定时 θ 算不出来，没法程序化判下垂位 —— 如实说明，不假装判过。
                _output.Warn("! warning  CPR_PENDULUM 未标定，无法程序化判摆杆是否在自然下垂位，请现场确认摆杆已松手下垂。");
            }

            CommandResult confirm;
            if (!ConfirmIfNeeded(command, out confirm)) return EchoConfirmFail(command, started, confirm);

            try
            {
                if (what == "pendulum") _engine.ZeroPendulum();
                else _engine.ZeroArm();
            }
            catch (Exception ex)
            {
                _output.Error("FaultCode:ConfigInvalid", ex.GetType().Name + ": " + ex.Message, "zero", Truncate(ex.StackTrace));
                return CommandResult.Fail(ExitCodes.ConfigError, "FaultCode:ConfigInvalid");
            }

            PendulumTelemetry after;
            bool haveAfter = TrySnapshot(out after);
            string human = what == "pendulum"
                ? "theta=" + Rad(haveAfter ? after.ThetaRad : 0) + " rad  (摆杆零点已重标定，θ 零点 = 自然下垂位)"
                : "phi=" + Rad(haveAfter ? after.PhiRad : 0) + " rad  φ_zero_count=" +
                  (haveAfter ? after.ArmPositionCount : 0).ToString(CultureInfo.InvariantCulture) +
                  "  (摆臂零点已重标定：当前位置 = 坐标 0 = 起始位置，home 恒为 0，不锁存任意角)";
            _output.AckWith("zero " + what, true, ExitCodes.Ok, "ok", _clock.ElapsedMilliseconds - started, StateNow(),
                "zero " + what, human,
                e => e.Str("target", what)
                     .Int("armPositionCount", haveAfter ? after.ArmPositionCount : 0)
                     .Num("thetaRad", haveAfter ? after.ThetaRad : 0)
                     .Num("phiRad", haveAfter ? after.PhiRad : 0)
                     .Num("phiHomeRad", haveAfter ? after.PhiHomeRad : 0));
            return CommandResult.Success();
        }

        // ---------- 格式化辅助 ----------

        private void WriteTelemetryFields(JsonEnvelope e, PendulumTelemetry t, bool have)
        {
            e.Int("Sequence", t.Sequence);
            e.Int("TimestampTicks", t.TimestampTicks);
            e.Str("EngineState", t.EngineState.ToString());
            e.Num("ThetaRad", t.ThetaRad);
            e.Num("ThetaFromUprightRad", t.ThetaFromUprightRad);
            e.Num("OmegaRadPerSec", t.OmegaRadPerSec);
            // 频率计换算的 ω：GC1502 FreqCh1 是平均量，只做 ω 交叉校验，不进控制律、不能当 dθ/dt。
            e.Num("OmegaFromFreqRadPerSec", t.OmegaFromFreqRadPerSec);
            e.Bool("FreqCrossCheckValid", t.FreqCrossCheckValid);
            // 摆杆保持位（直立）的 count 视角：±CPR/2 count (180°)。wrap 语义下 +CPR/2 ≡ -CPR/2，两侧是同一点。
            e.Num("pendulumHoldTargetCount", _engine == null || _engine.PendulumCountsPerRev <= 0
                     ? 0 : _engine.PendulumCountsPerRev / 2.0)
             .Str("pendulumHoldTarget", PendulumHoldTargetText());
            e.Num("PhiRad", t.PhiRad);
            e.Num("PhiDotRadPerSec", t.PhiDotRadPerSec);
            e.Num("PhiRefRad", t.PhiRefRad);
            e.Num("PhiTargetRad", t.PhiTargetRad);
            e.Num("PhiHomeRad", t.PhiHomeRad);
            e.Num("PhiDevFromHomeRad", t.PhiDevFromHomeRad);
            e.Int("PendulumCount", t.PendulumCount);
            // GCAN 计数切片原值：CH1 计数已在 PendulumCount，这里补两路频率与 CH2 计数。
            e.Int("pendulumFreqCh1Hz", t.PendulumFreqCh1Hz);
            e.Int("PendulumCountCh2", unchecked((int)t.PendulumCountCh2));
            e.Int("pendulumFreqCh2Hz", t.PendulumFreqCh2Hz);
            e.Int("ArmPositionCount", t.ArmPositionCount);
            e.Int("ArmTargetCount", t.ArmTargetCount);
            e.Num("ControlThetaOut", t.ControlThetaOut);
            e.Num("ControlPhiOut", t.ControlPhiOut);
            e.Num("PtermTheta", t.PtermTheta);
            e.Num("ItermTheta", t.ItermTheta);
            e.Num("DtermTheta", t.DtermTheta);
            e.Num("PtermPhi", t.PtermPhi);
            e.Num("ItermPhi", t.ItermPhi);
            e.Num("DtermPhi", t.DtermPhi);
            e.Num("EnergyJ", t.EnergyJ);
            e.Num("EnergyTargetJ", t.EnergyTargetJ);
            e.Num("EnergyDeltaJ", t.EnergyDeltaJ);
            e.Num("SwingUpPhase", t.SwingUpPhase);
            e.Int("SwitchCountdown", t.SwitchCountdown);
            // 整圈捕获：进度 + 释放点；没释放时 CaptureRelease* 写 0 但 hasCaptureRelease=false（不拿 0 冒充）。
            e.Bool("ReleaseWaitActive", t.ReleaseWaitActive)
             .Bool("ReleaseArmed", t.ReleaseArmed)
             .Bool("CaptureActive", t.CaptureActive)
             .Bool("hasCaptureRelease", !double.IsNaN(t.CaptureReleaseThetaDeg) &&
                                        !double.IsInfinity(t.CaptureReleaseThetaDeg))
             .Num("CaptureReleaseThetaDeg", t.CaptureReleaseThetaDeg)
             .Num("CaptureReleaseOmegaRadPerSec", t.CaptureReleaseOmegaRadPerSec)
             .Num("CaptureSweepDeg", t.CaptureSweepDeg)
             .Num("CaptureMaxSweepDeg", t.CaptureMaxSweepDeg)
             .Num("CaptureMaxDeviationDeg", t.CaptureMaxDeviationDeg)
             .Num("CaptureRecordSeconds", t.CaptureHoldSeconds)
             .Int("CaptureKeyPoints", t.CaptureKeyPoints)
             .Bool("pendulumFeedbackLive", _engine != null && _engine.IsPendulumFeedbackLive)
             .Num("pendulumFeedbackAgeSeconds",
                 _engine == null ? -1 : (double.IsInfinity(_engine.PendulumFeedbackAgeSeconds)
                     ? -1
                     : _engine.PendulumFeedbackAgeSeconds));
            e.Int("ControlWord", t.ControlWord);
            e.Int("StatusWord", t.StatusWord);
            e.Int("DriveErrorCode", t.DriveErrorCode);
            e.Int("ModesDisplay", t.ModesDisplay);
            e.Int("FollowingErrorCount", t.FollowingErrorCount);
            e.Int("ActualWkc", t.ActualWkc);
            e.Int("ExpectedWkc", t.ExpectedWkc);
            e.Int("CycleDeltaTicks", t.CycleDeltaTicks);
            e.Int("ComputeTicks", t.ComputeTicks);
            e.Str("FaultCode", t.FaultCode.ToString());
            e.Bool("EStopLatch", t.EStopLatch);
            e.Bool("IsSaturated", t.IsSaturated);
            e.Int("SaturatedCycles", t.SaturatedCycles);
            e.Int("elapsedMs", (long)MotionElapsedMs());
            e.Int("dropped", _output.TelemetryDropped);
            if (!have) e.Str("note", "no-snapshot");
        }

        private void WritePidFields(JsonEnvelope e, PidGains g)
        {
            e.Num("ka", g.Ka).Num("kad", g.Kad).Num("kai", g.Kai)
             .Num("kPhi", g.KPhi).Num("kPhiDot", g.KPhiDot)
             .Num("accMax", g.AccMax).Num("armRateMax", g.ArmRateMax).Num("sign", g.Sign)
             .Num("kp", g.Kp).Num("ki", g.Ki).Num("kd", g.Kd)
             .Num("kpPhi", g.KpPhi).Num("kiPhi", g.KiPhi).Num("kdPhi", g.KdPhi)
             .Num("tdLpMs", g.TdLpMs)
             .Num("outMin", g.OutMin).Num("outMax", g.OutMax).Num("outRateLimit", g.OutRateLimit)
             .Num("maxIntegral", g.MaxIntegral).Num("deadBand", g.DeadBand).Int("gen", g.Generation);
        }

        private void WriteSwingFields(JsonEnvelope e, SwingUpParams s)
        {
            e.Num("targetEnergyGain", s.TargetEnergyGain).Num("ke", s.Ke).Num("aMax", s.AMax)
             .Num("kPhi", s.KPhi).Num("kPhiDot", s.KPhiDot)
             .Num("pumpAmpRadPerSec2", s.PumpAmplitude).Num("pumpHz", s.PumpFrequencyHz)
             .Num("thetaSwitchRad", s.ThetaSwitchRad).Num("omegaSwitchRadPerSec", s.OmegaSwitchRadPerSec)
             .Num("phiSwitchRad", s.PhiSwitchRad).Int("switchHoldCycles", s.SwitchHoldCycles)
             .Int("timeoutMs", s.TimeoutMs).Int("gen", s.Generation);
        }

        private void WriteLimitFields(JsonEnvelope e, SafetyLimits s)
        {
            e.Num("thetaTripRad", s.ThetaTripRad).Num("thetaLostRad", s.ThetaLostRad)
             .Num("phiErrMaxRad", s.PhiErrMaxRad).Num("phiMinRad", s.PhiMinRad).Num("phiMaxRad", s.PhiMaxRad)
             .Num("omegaArmMaxRadPerSec", s.OmegaArmMaxRadPerSec).Num("jeq", s.JEq).Num("mgl", s.Mgl)
             .Int("gen", s.Generation);
        }

        /// <summary>加速度反馈律的当前生效增益；历史 Kp/Ki/Kd 单独标注，避免被当成整定入口。</summary>
        private static string AccelerationLawSummary(PidGains g)
        {
            return "加速度律（当前生效）Ka=" + F3(g.Ka) + " Kad=" + F3(g.Kad) + " Kai=" + F3(g.Kai) +
                   "  Kφ=" + F3(g.KPhi) + " Kφ̇=" + F3(g.KPhiDot) +
                   "  AccMax=" + F1(g.AccMax) + " rad/s²  ArmRateMax=" + F2(g.ArmRateMax) + " rad/s" +
                   "  Sign=" + (g.Sign < 0 ? "-1" : "+1") +
                   "  | 历史字段（控制律不读取）Kp=" + F3(g.Kp) + " Ki=" + F3(g.Ki) + " Kd=" + F3(g.Kd);
        }

        private static string PidSummary(PidGains g)
        {
            return "加速度律 Ka=" + F3(g.Ka) + " Kad=" + F3(g.Kad) + " Kai=" + F3(g.Kai) +
                   "  Kφ=" + F3(g.KPhi) + " Kφ̇=" + F3(g.KPhiDot) +
                   "  AccMax=" + F1(g.AccMax) + " ArmRateMax=" + F2(g.ArmRateMax) +
                   "  Sign=" + (g.Sign < 0 ? "-1" : "+1") +
                   "  | 历史(不读取) Kp=" + F3(g.Kp) + " Ki=" + F3(g.Ki) + " Kd=" + F3(g.Kd) +
                   "  | φ内环 Kp=" + F3(g.KpPhi) + " Ki=" + F3(g.KiPhi) + " Kd=" + F3(g.KdPhi) +
                   "  tdLpMs=" + F1(g.TdLpMs) +
                   "  out=[" + F2(g.OutMin) + "," + F2(g.OutMax) + "]" +
                   "  gen=" + g.Generation.ToString(CultureInfo.InvariantCulture);
        }

        private static string SwingSummary(SwingUpParams s)
        {
            return "pumpAmp=" + F2(s.PumpAmplitude) + " rad/s²  pumpHz=" + F2(s.PumpFrequencyHz) +
                   "  ke=" + F3(s.Ke) + "  aMax=" + F2(s.AMax) + "  timeoutMs=" + s.TimeoutMs.ToString(CultureInfo.InvariantCulture) +
                   "  gen=" + s.Generation.ToString(CultureInfo.InvariantCulture);
        }

        private static string LimitsSummary(SafetyLimits s)
        {
            return "thetaTripRad=" + F2(s.ThetaTripRad) + "  thetaLostRad=" + F2(s.ThetaLostRad) +
                   "  phiErrMaxRad=" + F2(s.PhiErrMaxRad) + "  phi=[" + F2(s.PhiMinRad) + "," + F2(s.PhiMaxRad) + "]" +
                   "  gen=" + s.Generation.ToString(CultureInfo.InvariantCulture);
        }

        private void WriteTelemetryLine(PendulumTelemetry t, bool have)
        {
            if (_options.Json)
            {
                _output.TelemetrySample(e => WriteTelemetryFields(e, t, have));
                return;
            }
            if (_options.Quiet) return;
            _output.Line(TelemetryRow(t));
        }

        private static string TelemetryHeader()
        {
            return "  时间      状态       θ(°)     偏离直立   ω(rad/s)  φ(°)     φ̇(rad/s)  φ偏差(起始位0)  uθ      uφ     周期(µs)  WKC";
        }

        private static string TelemetryRow(PendulumTelemetry t)
        {
            double cycleUs = t.CycleDeltaTicks * 1000000.0 / Stopwatch.Frequency;
            return "  " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
                   "  " + t.EngineState.ToString().PadRight(10) +
                   "  " + Deg7(t.ThetaRad) +
                   "  " + Signed(t.ThetaFromUprightRad).PadLeft(9) +
                   "  " + t.OmegaRadPerSec.ToString("0.00", CultureInfo.InvariantCulture).PadLeft(9) +
                   "  " + Deg7(t.PhiRad) +
                   "  " + t.PhiDotRadPerSec.ToString("0.00", CultureInfo.InvariantCulture).PadLeft(9) +
                   "  " + Signed(t.PhiDevFromHomeRad).PadLeft(14) +
                   "  " + t.ControlThetaOut.ToString("0.000", CultureInfo.InvariantCulture) +
                   "  " + t.ControlPhiOut.ToString("0.000", CultureInfo.InvariantCulture) +
                   "  " + cycleUs.ToString("0.0", CultureInfo.InvariantCulture).PadLeft(8) +
                   "  " + t.ActualWkc.ToString(CultureInfo.InvariantCulture) + "/" + t.ExpectedWkc.ToString(CultureInfo.InvariantCulture);
        }

        private void WriteWatchLine(PendulumTelemetry t, bool have, long elapsedMs)
        {
            long totalSeconds = elapsedMs / 1000;
            string stamp = "[" + (totalSeconds / 3600).ToString("00", CultureInfo.InvariantCulture) + ":" +
                           ((totalSeconds / 60) % 60).ToString("00", CultureInfo.InvariantCulture) + ":" +
                           (totalSeconds % 60).ToString("00", CultureInfo.InvariantCulture) + "]";
            double cycleUs = t.CycleDeltaTicks * 1000000.0 / Stopwatch.Frequency;
            Console.Out.WriteLine(
                stamp + " " + t.EngineState.ToString().PadRight(10) +
                "  θ=" + Deg7(t.ThetaRad) + "(" + Signed(t.ThetaFromUprightRad) + "rad)" +
                "  ω=" + t.OmegaRadPerSec.ToString("0.00", CultureInfo.InvariantCulture) +
                "  φ=" + Deg7(t.PhiRad) +
                "  φ̇=" + t.PhiDotRadPerSec.ToString("0.00", CultureInfo.InvariantCulture) +
                "  φ偏差(起始位0)=" + Signed(t.PhiDevFromHomeRad) +
                "  uθ=" + t.ControlThetaOut.ToString("0.000", CultureInfo.InvariantCulture) +
                "  uφ=" + t.ControlPhiOut.ToString("0.000", CultureInfo.InvariantCulture) +
                "  cyc=" + cycleUs.ToString("0.0", CultureInfo.InvariantCulture) + "µs" +
                "  wkc=" + t.ActualWkc.ToString(CultureInfo.InvariantCulture) + "/" + t.ExpectedWkc.ToString(CultureInfo.InvariantCulture) +
                "  fault=" + t.FaultCode +
                "  drop=" + _output.TelemetryDropped.ToString(CultureInfo.InvariantCulture));
        }

        private static string Rad(double v)
        {
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        private static string Deg7(double rad)
        {
            return (rad * 180.0 / Math.PI).ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static string Signed(double v)
        {
            return (v >= 0 ? "+" : string.Empty) + v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        private static string F1(double v) { return v.ToString("0.0", CultureInfo.InvariantCulture); }
        private static string F2(double v) { return v.ToString("0.00", CultureInfo.InvariantCulture); }
        // 增益显示统一 5 位小数：Kdφ 默认 0.0009，3 位小数会被显示成 0.001（照抄回写会吃掉裕量）。
        // 名字沿用 F3（CliSession.Tune.cs 的表头 / 增益对照也调它），实际精度是 5 位。
        // 口径：Ka/Kad/Kai/Kφ/Kφ̇/Kp/Ki/Kd/内环三项/起摆 ke 一律走它；TdLp、限幅、死区、角度、速度、
        // 能量、计数、泵幅、泵频这些不是增益，按各自单位用 F1/F2。
        private static string F3(double v) { return v.ToString("0.00000", CultureInfo.InvariantCulture); }
    }
}
