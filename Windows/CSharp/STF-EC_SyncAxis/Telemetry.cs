using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using DarraEtherCAT_Master;

namespace STF_EC_SyncAxis
{
    // 可选遥测: 仅当命令行带 --telemetry 时启用, 默认行为完全不变。
    // 目的: 同步轴/DC 证据采集 (目标/实际/跟随误差/同步误差 + 0x092C/0x0920/0x0980/0x09A0/
    // SYNC0 武装/IN SYNC/抖动/周期)。采样在后台线程, 不进入 PDO 实时回调。
    public partial class MainForm
    {
        const int TEL_AXIS_SLOTS = 3;
        const int TEL_PERIOD_MS = 50;

        volatile bool _telStop;
        Thread _telThread;
        string _telPath;
        string _telProbePath;
        long _telSyncLostCount;
        long _telRows;

        // DC 综合证据采集 (只读, 不改任何控制路径):
        //   · 1Hz 原始 ESC 寄存器 0x0920 (System Time Offset, 8B) / 0x092C (System Time Difference, 4B, 符号-幅度)
        //   · 会话/同步边沿一次性 SDO 探针 (0x603F 故障码 / 0x10F1:01 同步错误计数 / 0x1C32/0x1C33 同步模式)
        readonly string[] _telReg0920 = new string[TEL_AXIS_SLOTS];
        readonly string[] _telReg092cRaw = new string[TEL_AXIS_SLOTS];
        readonly int[] _telReg092cNs = new int[TEL_AXIS_SLOTS];
        readonly bool[] _telReg092cValid = new bool[TEL_AXIS_SLOTS];
        int _telSessionSeq;
        int _telSyncSeq;
        object _telLastMaster;
        int _telLastSlaveCount;
        bool _telLastSyncRunning;
        int _telSdoSyncSession;

        void InitTelemetry()
        {
            string[] args = Environment.GetCommandLineArgs();
            bool enabled = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--telemetry", StringComparison.OrdinalIgnoreCase)) { enabled = true; break; }
            }
            if (!enabled) return;

            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
            try { Directory.CreateDirectory(dir); }
            catch (Exception ex)
            {
                DiagLog("[Telemetry] 创建目录失败 " + ex.GetType().Name + ": " + ex.Message);
                return;
            }
            _telPath = Path.Combine(dir, "telemetry_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".csv");
            _telProbePath = Path.Combine(dir, "probe_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".csv");
            _telThread = new Thread(TelemetryLoop) { IsBackground = true, Name = "SyncAxisTelemetry" };
            _telThread.Start();
            DiagLog("[Telemetry] start " + _telPath);
        }

        void StopTelemetry()
        {
            _telStop = true;
            try { if (_telThread != null && !_telThread.Join(3000)) DiagLog("[Telemetry] join timeout"); }
            catch (Exception ex) { DiagLog("[Telemetry] join " + ex.GetType().Name + ": " + ex.Message); }
            _telThread = null;
        }

        static string Tf(object v)
        {
            if (v == null) return "";
            IFormattable f = v as IFormattable;
            return f != null ? f.ToString(null, CultureInfo.InvariantCulture) : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        static void TelAppend(StringBuilder sb, string s)
        {
            sb.Append(s);
            sb.Append(',');
        }

        static void TelAppend(StringBuilder sb, object v)
        {
            TelAppend(sb, Tf(v));
        }

        void TelemetryLoop()
        {
            StreamWriter w = null;
            StreamWriter pw = null;
            try
            {
                w = new StreamWriter(_telPath, false, new UTF8Encoding(true));
                pw = new StreamWriter(_telProbePath, false, new UTF8Encoding(true));
                pw.WriteLine("wall,t_ms,event,session,sync_seq,axis,slave,is_ref,state,sw,error_603f,error_603f_ok,syncerr_10f1_01,syncerr_10f1_ok,sm2_1c32,sm2_ok,sm3_1c33,sm3_ok,assign_0980,cyc0_09a0_ns,sync0_armed,reg_0920_hex,win_applicable,win_diff_ns,win_in_sync,port0_crc,port1_crc,port2_crc,port3_crc,frame_err,lost_frames");
                pw.Flush();
                var sb = new StringBuilder(2048);
                sb.Append("t_ms,wall,master_pos,sync_running,cycle_ns,realized_cycle_ns,cb_ema_ns,cb_peak_ns,group_latched,");
                sb.Append("wkc,expected_wkc,bus_max_jitter_us,bus_avg_jitter_us,dc_max_drift_ns,dc_max_drift_known,dc_all_in_sync,dc_all_in_sync_known,dc_ref_clock,all_slaves_in_sync,cycle_count,dc_sync_lost_events");
                sb.Append(",packet_loss_rate,late_frame_rate,cyclic_lost_frames,wc_deficit,lost_slave_count,lost_slave_count_known");
                for (int i = 0; i < TEL_AXIS_SLOTS; i++)
                {
                    string p = ",a" + (i + 1) + "_";
                    sb.Append(p).Append("ratio");
                    sb.Append(p).Append("sw");
                    sb.Append(p).Append("state");
                    sb.Append(p).Append("actual");
                    sb.Append(p).Append("target");
                    sb.Append(p).Append("target_minus_actual");
                    sb.Append(p).Append("fe_snap");
                    sb.Append(p).Append("velocity");
                    sb.Append(p).Append("enabled");
                    sb.Append(p).Append("dc_in_sync");
                    sb.Append(p).Append("dc_sync_state");
                    sb.Append(p).Append("dc_diff_ns");
                    sb.Append(p).Append("dc_read_fault");
                    sb.Append(p).Append("win_applicable");
                    sb.Append(p).Append("win_in_sync");
                    sb.Append(p).Append("win_diff_ns");
                    sb.Append(p).Append("win_min_ns");
                    sb.Append(p).Append("win_max_ns");
                    sb.Append(p).Append("win_oos");
                    sb.Append(p).Append("assign_0980");
                    sb.Append(p).Append("cyc0_09a0_ns");
                    sb.Append(p).Append("sync0_armed");
                    sb.Append(p).Append("dc_active");
                    sb.Append(p).Append("is_ref_clock");
                    sb.Append(p).Append("jitter_pp_ns");
                    sb.Append(p).Append("jitter_sigma_ns");
                    sb.Append(p).Append("jitter_maxstep_ns");
                    sb.Append(p).Append("jitter_samples");
                    sb.Append(p).Append("start_0920_hex");
                    sb.Append(p).Append("reg_0920_hex");
                    sb.Append(p).Append("reg_092c_raw_hex");
                    sb.Append(p).Append("reg_092c_ns");
                }
                w.WriteLine(sb.ToString());
                w.Flush();

                long[] last0920Tick = new long[TEL_AXIS_SLOTS];
                long[] last0920TryMs = new long[TEL_AXIS_SLOTS];
                string[] last0920Hex = new string[TEL_AXIS_SLOTS];
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int lineNo = 0;
                long[] probeAt = new long[8];
                string[] probeEvt = new string[8];
                bool[] probeFull = new bool[8];
                int probeN = 0;

                while (!_telStop)
                {
                    long tMs = clock.ElapsedMilliseconds;
                    sb.Length = 0;
                    TelAppend(sb, tMs);
                    TelAppend(sb, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    long masterPos = _masterPos;
                    bool sync = _syncRunning;
                    TelAppend(sb, masterPos);
                    TelAppend(sb, sync ? "1" : "0");
                    TelAppend(sb, _cycleNs);
                    TelAppend(sb, _cycleEmaNsShow);
                    TelAppend(sb, _cbEmaNsShow);
                    TelAppend(sb, _cbPeakNsShow);
                    TelAppend(sb, _groupStopLatched ? "1" : "0");

                    var m = master;
                    var arr = axes;
                    if (m != null)
                    {
                        try
                        {
                            MasterDiagnosticsInfo md = m.Diagnostics;
                            TelAppend(sb, md.WKC);
                            TelAppend(sb, md.ExpectedWKC);
                            TelAppend(sb, md.BusMaxJitterUs);
                            TelAppend(sb, md.BusAvgJitterUs);
                            TelAppend(sb, md.DcMaxDriftNs);
                            TelAppend(sb, md.DcMaxDriftNsKnown ? "1" : "0");
                            TelAppend(sb, md.DcAllInSync ? "1" : "0");
                            TelAppend(sb, md.DcAllInSyncKnown ? "1" : "0");
                            TelAppend(sb, md.DcReferenceClockSlave);
                            TelAppend(sb, m.AllSlavesInSync.HasValue ? (m.AllSlavesInSync.Value ? "1" : "0") : "");
                            TelAppend(sb, md.CycleCount);
                            TelAppend(sb, md.PacketLossRate);
                            TelAppend(sb, md.LateFrameRate);
                            TelAppend(sb, md.CyclicLostFrameCount);
                            TelAppend(sb, (int)md.ExpectedWKC - (int)md.WKC); // WKC 缺额 = expected - actual (SDK 2.13.2 WcDeficit 属性在本包不可用, 由两个权威值直接算)
                            TelAppend(sb, md.LostSlaveCountKnown ? md.LostSlaveCount.ToString(CultureInfo.InvariantCulture) : "");
                            TelAppend(sb, md.LostSlaveCountKnown ? "1" : "0");
                        }
                        catch (Exception ex)
                        {
                            for (int k = 0; k < 17; k++) TelAppend(sb, "");
                            DiagLog("[Telemetry] master diag " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }
                    else
                    {
                        for (int k = 0; k < 17; k++) TelAppend(sb, "");
                    }
                    TelAppend(sb, Interlocked.Read(ref _telSyncLostCount));

                    // 会话/同步边沿探针调度 (只读): 新会话 = 新 master 对象 (连接时新建) 或从站数 0→N;
                    // 同步启动 = _syncRunning 0→1. 探针在后台线程执行, 不进入 PDO 实时回调。
                    int slaveCount = (m != null && m.Slaves != null) ? m.Slaves.Count : 0;
                    if (slaveCount > 0 && (_telLastSlaveCount == 0 || !ReferenceEquals(m, _telLastMaster)))
                    {
                        _telSessionSeq++;
                        _telLastMaster = m;
                        if (probeN < probeAt.Length) { probeAt[probeN] = tMs + 8000; probeEvt[probeN] = "session"; probeFull[probeN] = true; probeN++; }
                    }
                    _telLastSlaveCount = slaveCount;
                    if (sync && !_telLastSyncRunning)
                    {
                        _telSyncSeq++;
                        bool full = (_telSdoSyncSession != _telSessionSeq);
                        if (full) _telSdoSyncSession = _telSessionSeq;
                        if (probeN < probeAt.Length) { probeAt[probeN] = tMs + 1500; probeEvt[probeN] = "sync_start"; probeFull[probeN] = full; probeN++; }
                    }
                    else if (!sync && _telLastSyncRunning)
                    {
                        if (probeN < probeAt.Length) { probeAt[probeN] = tMs + 1000; probeEvt[probeN] = "sync_stop"; probeFull[probeN] = false; probeN++; }
                    }
                    _telLastSyncRunning = sync;
                    for (int pi = 0; pi < probeN; pi++)
                    {
                        if (tMs >= probeAt[pi])
                        {
                            TelProbe(pw, tMs, probeEvt[pi], _telSessionSeq, _telSyncSeq, m, arr, probeFull[pi]);
                            probeAt[pi] = probeAt[probeN - 1]; probeEvt[pi] = probeEvt[probeN - 1]; probeFull[pi] = probeFull[probeN - 1]; probeN--; pi--;
                        }
                    }

                    DcDiagnosticsSnapshot dcd = null;
                    if (m != null)
                    {
                        try { dcd = m.DcDiagnostics; } catch (Exception ex) { DiagLog("[Telemetry] DcDiagnostics " + ex.GetType().Name + ": " + ex.Message); }
                    }

                    for (int i = 0; i < TEL_AXIS_SLOTS; i++)
                    {
                        AxisController a = (arr != null && i < arr.Length) ? arr[i] : null;
                        if (a == null)
                        {
                            for (int k = 0; k < 32; k++) TelAppend(sb, "");
                            continue;
                        }
                        TelAppend(sb, a.Ratio);
                        TelAppend(sb, "0x" + a.SnapStatusWord.ToString("X4", CultureInfo.InvariantCulture));
                        TelAppend(sb, a.SnapDriveState);
                        TelAppend(sb, a.SnapActualPosition);
                        TelAppend(sb, a.SnapTargetPosition);
                        long tma = (long)a.SnapTargetPosition - (long)a.SnapActualPosition;
                        TelAppend(sb, tma);
                        TelAppend(sb, a.SnapFollowError);
                        TelAppend(sb, a.SnapActualVelocity);
                        TelAppend(sb, a.ServoEnabled ? "1" : "0");

                        DarraEtherCAT.Slave s = null;
                        if (m != null && m.Slaves != null && a.SlaveIndex >= 0 && a.SlaveIndex < m.Slaves.Count) s = m.Slaves[a.SlaveIndex];

                        bool inSync = false; string syncState = ""; int? diff = null; bool readFault = false;
                        if (s != null)
                        {
                            try
                            {
                                DarraEtherCAT.SlaveDCDiagnostics dc = s.Diagnostics.DC;
                                inSync = dc.IsInSync;
                                syncState = dc.SyncState.ToString();
                                diff = dc.SyncTimeDifference;
                                readFault = dc.ReadFaulted;
                            }
                            catch (Exception ex) { DiagLog("[Telemetry] ax" + (i + 1) + " dc " + ex.GetType().Name + ": " + ex.Message); }
                        }
                        TelAppend(sb, inSync ? "1" : "0");
                        TelAppend(sb, syncState);
                        TelAppend(sb, diff.HasValue ? diff.Value : (object)"");

                        DcSlaveSnapshot snap = null;
                        if (dcd != null && dcd.Slaves != null)
                        {
                            for (int j = 0; j < dcd.Slaves.Length; j++)
                            {
                                if (dcd.Slaves[j] != null && dcd.Slaves[j].SlaveIndex == a.SlaveIndex + 1) { snap = dcd.Slaves[j]; break; }
                            }
                        }
                        TelAppend(sb, readFault ? "1" : "0");
                        if (snap != null && snap.SyncWindow != null)
                        {
                            DcSyncWindowInfo win = snap.SyncWindow;
                            TelAppend(sb, win.Applicable ? "1" : "0");
                            TelAppend(sb, win.InSync.HasValue ? (win.InSync.Value ? "1" : "0") : "");
                            TelAppend(sb, win.DiffNs);
                            TelAppend(sb, win.MinDiffNs);
                            TelAppend(sb, win.MaxDiffNs);
                            TelAppend(sb, win.OutOfSyncCount);
                        }
                        else
                        {
                            for (int k = 0; k < 6; k++) TelAppend(sb, "");
                        }
                        if (snap != null)
                        {
                            TelAppend(sb, snap.AssignActivate);
                            TelAppend(sb, snap.Sync0CycleNs);
                            TelAppend(sb, snap.Sync0Armed.HasValue ? (snap.Sync0Armed.Value ? "1" : "0") : "");
                            TelAppend(sb, snap.IsDcActive ? "1" : "0");
                            TelAppend(sb, snap.IsReferenceClock ? "1" : "0");
                            if (snap.Jitter != null)
                            {
                                TelAppend(sb, snap.Jitter.PeakToPeakNs);
                                TelAppend(sb, snap.Jitter.SigmaNs);
                                TelAppend(sb, snap.Jitter.MaxStepNs);
                                TelAppend(sb, snap.Jitter.SampleCount);
                            }
                            else
                            {
                                for (int k = 0; k < 4; k++) TelAppend(sb, "");
                            }
                        }
                        else
                        {
                            for (int k = 0; k < 9; k++) TelAppend(sb, "");
                        }

                        // 0x0920 DC Start Time: 静态值, 仅在从站进入 OP 后尝试 CoE 一次
                        // (Ezi abort 0x06020000 对象不存在 / HCFA 0x05040000 超时 —— 真实结果由 diag 日志如实记录,
                        //  ESC 寄存器路径见下方 1Hz reg_0920_hex)。
                        if (s != null && last0920Hex[i] == null && last0920Tick[i] < 1 && (tMs - last0920TryMs[i]) >= 5000 && s.State == EcState.OP)
                        {
                            last0920Tick[i]++;
                            last0920TryMs[i] = tMs;
                            try
                            {
                                SdoReadResult r;
                                s.CoE.SDORead(0x0920, 0, out r, false);
                                int dlen = (r.Data == null) ? 0 : r.Data.Length;
                                if (r.Ok && r.AbortCode == 0 && dlen >= 8)
                                {
                                    var hx = new StringBuilder(16);
                                    for (int b = 0; b < 8; b++) hx.Append(r.Data[b].ToString("X2", CultureInfo.InvariantCulture));
                                    last0920Hex[i] = hx.ToString();
                                }
                                else
                                {
                                    DiagLog("[Telemetry] ax" + (i + 1) + " 0x0920 attempt " + last0920Tick[i] + " ok=" + r.Ok + " abort=0x" + r.AbortCode.ToString("X8", CultureInfo.InvariantCulture) + " wkc=" + r.Wkc + " len=" + dlen);
                                }
                            }
                            catch (Exception ex)
                            {
                                DiagLog("[Telemetry] ax" + (i + 1) + " 0x0920 read " + ex.GetType().Name + ": " + ex.Message);
                            }
                        }
                        TelAppend(sb, last0920Hex[i]);

                        // 原始 ESC 寄存器 (0x0920/0x092C) 只在会话边沿/同步停止时采样, 不在运行期 1Hz 轮询:
                        //   实测 ReadRegister 会与 PDO 回调争用主站锁, 回调耗时从 ~4µs 拉高到 ~520µs,
                        //   足以扰动 500µs 同步并触发 Ezi 0x7500 看门狗。运行期 0x092C 由 native 1Hz DcDiag 提供
                        //   (a*_win_diff_ns / a*_dc_diff_ns), 不额外插数据报。
                        TelAppend(sb, _telReg0920[i]);
                        TelAppend(sb, _telReg092cRaw[i]);
                        TelAppend(sb, _telReg092cValid[i] ? _telReg092cNs[i].ToString(CultureInfo.InvariantCulture) : "");
                    }

                    w.WriteLine(sb.ToString());
                    if (++lineNo % 20 == 0) w.Flush();
                    _telRows = lineNo;
                    Thread.Sleep(TEL_PERIOD_MS);
                }
                w.Flush();
            }
            catch (Exception ex)
            {
                DiagLog("[Telemetry] loop " + ex.GetType().Name + ": " + ex.Message + " | " + (ex.StackTrace ?? ""));
            }
            finally
            {
                try { if (w != null) { w.Flush(); w.Dispose(); } } catch (Exception ex) { DiagLog("[Telemetry] close " + ex.GetType().Name + ": " + ex.Message); }
                try { if (pw != null) { pw.Flush(); pw.Dispose(); } } catch (Exception ex) { DiagLog("[Telemetry] probe close " + ex.GetType().Name + ": " + ex.Message); }
                DiagLog("[Telemetry] stop rows=" + _telRows);
            }
        }

        /// <summary>字节数组 → 大写十六进制 (无分隔), 仅供证据列使用。</summary>
        static string TelHex(byte[] b, int n)
        {
            if (b == null) return "";
            if (n > b.Length) n = b.Length;
            var hx = new StringBuilder(n * 2);
            for (int i = 0; i < n; i++) hx.Append(b[i].ToString("X2", CultureInfo.InvariantCulture));
            return hx.ToString();
        }

        /// <summary>
        /// ESC 0x092C (System Time Difference) 唯一解码口径: 符号-幅度 (bit31=符号, bits[30:0]=幅度),
        /// 再按 0x66666666 ns 折叠周期归一 (与 native dc_decode_sys_time_diff / dc_unwrap_sys_time_diff 同序)。
        /// 0x80000000 = 无有效读数 (参考钟 N/A / 未武装)。
        /// </summary>
        static int TelDecode092c(uint raw, out bool valid)
        {
            if (raw == 0x80000000u) { valid = false; return 0; }
            uint magnitude = raw & 0x7FFFFFFFu;
            int decoded = ((raw & 0x80000000u) != 0 && magnitude != 0) ? -(int)magnitude : (int)magnitude;
            const long P = 1717986918L; // 0x66666666
            long v = decoded;
            while (v > P / 2) v -= P;
            while (v < -(P / 2)) v += P;
            valid = true;
            return (int)v;
        }

        /// <summary>
        /// 会话边沿/同步停止时的原始 ESC 寄存器读取 (0x0920 System Time Offset 8B / 0x092C System Time Difference 4B)。
        /// 不在运行期 1Hz 轮询: ReadRegister 与 PDO 回调争用主站锁会把回调耗时拉到 ~520µs, 扰动 500µs 同步。
        /// 0x0920 是静态偏移, 边沿采样即可; 运行期 0x092C 用 native 1Hz DcDiag。
        /// </summary>
        void TelReadRawRegs(int i, DarraEtherCAT.Slave s)
        {
            if (s == null) return;
            try
            {
                byte[] r8 = new byte[8];
                if (s.ReadRegister(0x0920, r8, 8)) _telReg0920[i] = TelHex(r8, 8);
                else _telReg0920[i] = "ERR";
            }
            catch (Exception ex)
            {
                _telReg0920[i] = "EXC";
                DiagLog("[Telemetry] ax" + (i + 1) + " reg0x0920 " + ex.GetType().Name + ": " + ex.Message);
            }
            try
            {
                byte[] r4 = new byte[4];
                if (s.ReadRegister(0x092C, r4, 4))
                {
                    uint raw = BitConverter.ToUInt32(r4, 0);
                    _telReg092cRaw[i] = "0x" + raw.ToString("X8", CultureInfo.InvariantCulture);
                    bool valid;
                    int ns = TelDecode092c(raw, out valid);
                    _telReg092cValid[i] = valid;
                    _telReg092cNs[i] = ns;
                }
                else
                {
                    _telReg092cRaw[i] = "ERR";
                    _telReg092cValid[i] = false;
                }
            }
            catch (Exception ex)
            {
                _telReg092cRaw[i] = "EXC";
                _telReg092cValid[i] = false;
                DiagLog("[Telemetry] ax" + (i + 1) + " reg0x092C " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// 会话/同步边沿探针: 每行一个轴。fullSdo=true 时读 0x603F / 0x10F1:01 / 0x1C32:01 / 0x1C33:01
        /// (仅新会话, 避免 50 次启停反复打邮箱); 其余事件只录 PDO/DC/寄存器快照。
        /// </summary>
        void TelProbe(StreamWriter pw, long tMs, string evt, int session, int syncSeq,
                      DarraEtherCAT m, AxisController[] arr, bool fullSdo)
        {
            if (pw == null) return;
            DcDiagnosticsSnapshot dcd = null;
            if (m != null)
            {
                try { dcd = m.DcDiagnostics; }
                catch (Exception ex) { DiagLog("[Telemetry] probe DcDiagnostics " + ex.GetType().Name + ": " + ex.Message); }
            }
            int n = (arr == null) ? 0 : arr.Length;
            string wall = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            for (int i = 0; i < n && i < TEL_AXIS_SLOTS; i++)
            {
                AxisController a = arr[i];
                if (a == null) continue;
                DarraEtherCAT.Slave s = null;
                if (m != null && m.Slaves != null && a.SlaveIndex >= 0 && a.SlaveIndex < m.Slaves.Count) s = m.Slaves[a.SlaveIndex];

                DcSlaveSnapshot snap = null;
                if (dcd != null && dcd.Slaves != null)
                {
                    for (int j = 0; j < dcd.Slaves.Length; j++)
                    {
                        if (dcd.Slaves[j] != null && dcd.Slaves[j].SlaveIndex == a.SlaveIndex + 1) { snap = dcd.Slaves[j]; break; }
                    }
                }
                bool isRef = snap != null && snap.IsReferenceClock;
                if (s != null && evt != "sync_start" && s.State == EcState.OP) TelReadRawRegs(i, s);
                SlaveErrorCounters ec = null;
                if (fullSdo && m != null)
                {
                    try { ec = m.Diagnostics.ReadSlaveErrorCounters(a.SlaveIndex + 1); }
                    catch (Exception ex) { DiagLog("[Telemetry] ax" + (i + 1) + " errcounters " + ex.GetType().Name + ": " + ex.Message); }
                }

                uint err = 0, se = 0, sm2 = 0, sm3 = 0;
                bool okErr = false, okSe = false, okSm2 = false, okSm3 = false;
                if (fullSdo && s != null)
                {
                    okErr = TrySdoReadU32(s, 0x603F, 0x00, out err);
                    okSe  = TrySdoReadU32(s, 0x10F1, 0x01, out se);
                    okSm2 = TrySdoReadU32(s, 0x1C32, 0x01, out sm2);
                    okSm3 = TrySdoReadU32(s, 0x1C33, 0x01, out sm3);
                }

                var sb2 = new StringBuilder(256);
                sb2.Append(wall).Append(',');
                sb2.Append(tMs.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb2.Append(evt).Append(',');
                sb2.Append(session.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb2.Append(syncSeq.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb2.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(',');
                sb2.Append((a.SlaveIndex + 1).ToString(CultureInfo.InvariantCulture)).Append(',');
                sb2.Append(isRef ? "1" : "0").Append(',');
                sb2.Append(a.SnapDriveState).Append(',');
                sb2.Append("0x" + a.SnapStatusWord.ToString("X4", CultureInfo.InvariantCulture)).Append(',');
                sb2.Append(okErr ? ("0x" + err.ToString("X4", CultureInfo.InvariantCulture)) : "").Append(',');
                sb2.Append(okErr ? "1" : "0").Append(',');
                sb2.Append(okSe ? se.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(okSe ? "1" : "0").Append(',');
                sb2.Append(okSm2 ? sm2.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(okSm2 ? "1" : "0").Append(',');
                sb2.Append(okSm3 ? sm3.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(okSm3 ? "1" : "0").Append(',');
                sb2.Append(snap != null ? Tf(snap.AssignActivate) : "").Append(',');
                sb2.Append(snap != null ? Tf(snap.Sync0CycleNs) : "").Append(',');
                sb2.Append(snap != null && snap.Sync0Armed.HasValue ? (snap.Sync0Armed.Value ? "1" : "0") : "").Append(',');
                sb2.Append(_telReg0920[i]).Append(',');
                if (snap != null && snap.SyncWindow != null)
                {
                    sb2.Append(snap.SyncWindow.Applicable ? "1" : "0").Append(',');
                    sb2.Append(Tf(snap.SyncWindow.DiffNs)).Append(',');
                    sb2.Append(snap.SyncWindow.InSync.HasValue ? (snap.SyncWindow.InSync.Value ? "1" : "0") : "");
                }
                else
                {
                    sb2.Append(",,,");
                }
                sb2.Append(',');
                sb2.Append(ec != null ? ec.Port0CrcErrors.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(ec != null ? ec.Port1CrcErrors.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(ec != null ? ec.Port2CrcErrors.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(ec != null ? ec.Port3CrcErrors.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(ec != null ? ec.FrameErrors.ToString(CultureInfo.InvariantCulture) : "").Append(',');
                sb2.Append(ec != null ? ec.LostFrames.ToString(CultureInfo.InvariantCulture) : "");
                pw.WriteLine(sb2.ToString());
            }
            pw.Flush();
        }
    }
}
