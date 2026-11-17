using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Threading;
using DarraEtherCAT_Master;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 托管 PDO 周期执行器（通用伺服参考）。
    /// 内核周期线程只响门铃；0x607A / 控制字必须在本线程 cycleAction 里每拍算完并写出。
    /// 本线程保持 Normal，禁止抬到 Highest。Wait 超时必须 0，禁止在周期路径上 Sleep。
    /// </summary>
    internal sealed class CyclePdoWorker
    {
        // 超时必须 0：Wait 1ms 会把亚毫秒内核拍合并，伺服跟丢 SYNC。
        private const uint WAIT_TIMEOUT_MILLISECONDS = 0;
        private const int MinCycleNanoseconds = 125000;
        private readonly long _cycleTicks;

        private readonly object _lifecycleGate = new object();
        private readonly object _ownerIdentity;
        private readonly ushort _masterIndex;
        private readonly Action<ushort> _cycleAction;
        private readonly Action<Exception> _faultAction;
        private readonly Func<uint, bool> _waitForCycle;
        private readonly Action _releaseWaiter;
        private readonly string _threadName;
        private readonly CancellationTokenSource _stopSource =
            new CancellationTokenSource();
        private Thread _thread;
        private Exception _firstFault;
        private int _started;
        private int _admissionOpen;
        private int _inFlight;
        private int _completed;
        private int _stopRequested;
        private int _released;
        private int _releaseSucceeded;
        private int _normalPriorityObserved;
        // 纯诊断计数。diagnostic 为空时热路径只多一次空判断。
        private readonly Action<string> _diagnostic;
        // 周期序号读自内核 CycleCount。门铃只在 PdIn 发布时响；
        // 内核跳过 merge 时门铃不响，但 CycleCount 每拍仍 +1，用序号补漏拍。
        private readonly Func<ulong> _cycleCountReader;
        private ulong _lastTapeCycle;
        private int _diagCalls;
        private int _diagTrue;
        private int _diagAdmissionSkipped;
        private long _diagLastWaitMs;
        private long _diagLastEmitTicks;

        private CyclePdoWorker(
            object ownerIdentity,
            ushort masterIndex,
            Action<ushort> cycleAction,
            Action<Exception> faultAction,
            Func<uint, bool> waitForCycle,
            Action releaseWaiter,
            string threadName,
            Action<string> diagnostic,
            uint cycleNanoseconds,
            Func<ulong> cycleCountReader)
        {
            _ownerIdentity = ownerIdentity ??
                throw new ArgumentNullException(
                    nameof(ownerIdentity));
            if (masterIndex == 0)
                throw new ArgumentOutOfRangeException(nameof(masterIndex));
            _cycleAction = cycleAction ??
                throw new ArgumentNullException(nameof(cycleAction));
            _waitForCycle = waitForCycle ??
                throw new ArgumentNullException(nameof(waitForCycle));
            _releaseWaiter = releaseWaiter ??
                throw new ArgumentNullException(nameof(releaseWaiter));
            if (string.IsNullOrWhiteSpace(threadName))
                throw new ArgumentException(
                    "周期 worker 线程名不能为空。",
                    nameof(threadName));

            _masterIndex = masterIndex;
            _faultAction = faultAction;
            _threadName = threadName;
            _diagnostic = diagnostic;
            _cycleCountReader = cycleCountReader;
            if (cycleNanoseconds < MinCycleNanoseconds)
                cycleNanoseconds = MinCycleNanoseconds;
            _cycleTicks = Math.Max(
                1L,
                (long)Stopwatch.Frequency * cycleNanoseconds / 1000000000L);
        }

        /// <summary>
        /// 生产路径入口。owner.LoopCycle 决定补拍自旋上限；cycleAction 里每拍必须写 0x607A。
        /// </summary>
        internal static CyclePdoWorker StartNew(
            DarraEtherCAT owner,
            Action<ushort> cycleAction,
            Action<Exception> faultAction,
            string threadName,
            Action<string> diagnostic = null)
        {
            if (owner == null)
                throw new ArgumentNullException(
                    nameof(owner));
            if (owner.MasterNumber == 0)
                throw new ArgumentOutOfRangeException(
                    nameof(owner));
            if (cycleAction == null)
                throw new ArgumentNullException(
                    nameof(cycleAction));
            if (string.IsNullOrWhiteSpace(threadName))
                throw new ArgumentException(
                    "周期 worker 线程名不能为空。",
                    nameof(threadName));
            var receiver =
                new CycleEventReceiver(
                    owner.MasterNumber);
            var tape =
                new PdoConsistentReader(owner.MasterNumber);
            var worker =
                new CyclePdoWorker(
                    owner,
                    owner.MasterNumber,
                    cycleAction,
                    faultAction,
                    receiver.WaitForCycle,
                    receiver.Dispose,
                    threadName,
                    diagnostic,
                    owner.LoopCycle,
                    () => tape.CycleCount);
            try
            {
                worker.Start();
                return worker;
            }
            catch
            {
                worker.ReleaseAfterDrain();
                throw;
            }
        }

        /// <summary>
        /// 仅供纯软件并发合同注入可控 waiter；不得用于生产总线路径。
        /// </summary>
        internal static CyclePdoWorker StartForContract(
            ushort masterIndex,
            Action<ushort> cycleAction,
            Action<Exception> faultAction,
            Func<uint, bool> waitForCycle,
            Action releaseWaiter,
            string threadName,
            Action<string> diagnostic = null)
        {
            var worker =
                new CyclePdoWorker(
                    new object(),
                    masterIndex,
                    cycleAction,
                    faultAction,
                    waitForCycle,
                    releaseWaiter,
                    threadName,
                    diagnostic,
                    1000000,
                    null);
            try
            {
                worker.Start();
                return worker;
            }
            catch
            {
                worker.ReleaseAfterDrain();
                throw;
            }
        }

        internal bool IsStarted =>
            Volatile.Read(ref _started) != 0;

        internal ushort MasterIndex =>
            _masterIndex;

        internal object OwnerIdentity =>
            _ownerIdentity;

        internal bool IsDrained
        {
            get
            {
                if (Volatile.Read(ref _released) != 0)
                    return true;
                return Volatile.Read(ref _completed) != 0 &&
                    Volatile.Read(ref _inFlight) == 0;
            }
        }

        internal int InFlight =>
            Volatile.Read(ref _inFlight);

        internal bool NormalPriorityObserved =>
            Volatile.Read(
                ref _normalPriorityObserved) != 0;

        internal Exception FirstFault =>
            Volatile.Read(ref _firstFault);

        internal void RequestStop()
        {
            Volatile.Write(ref _admissionOpen, 0);
            Thread.MemoryBarrier();
            if (Interlocked.Exchange(
                    ref _stopRequested,
                    1) != 0)
                return;
            try
            {
                _stopSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // ReleaseAfterDrain 已完成；重复停止保持幂等。
            }
        }

        /// <summary>
        /// 只在 IsDrained=true 后释放托管 waiter。不会 Join、强杀或释放仍在飞的 owner。
        /// </summary>
        internal bool ReleaseAfterDrain()
        {
            lock (_lifecycleGate)
            {
                if (_released != 0)
                    return _releaseSucceeded != 0;
                if (Volatile.Read(ref _completed) == 0 ||
                    Volatile.Read(ref _inFlight) != 0)
                    return false;

                bool released = true;
                try
                {
                    _releaseWaiter();
                }
                catch (Exception ex)
                {
                    released = false;
                    RecordFirstFault(ex);
                }

                try
                {
                    _stopSource.Dispose();
                }
                catch (Exception ex)
                {
                    released = false;
                    RecordFirstFault(ex);
                }

                _thread = null;
                Volatile.Write(
                    ref _releaseSucceeded,
                    released ? 1 : 0);
                Volatile.Write(ref _released, 1);
                return released;
            }
        }

        private void Start()
        {
            lock (_lifecycleGate)
            {
                if (_released != 0)
                    throw new ObjectDisposedException(
                        nameof(CyclePdoWorker));
                if (Interlocked.CompareExchange(
                        ref _started,
                        1,
                        0) != 0)
                    throw new InvalidOperationException(
                        "同一周期 worker 只能启动一次。");

                Volatile.Write(ref _admissionOpen, 1);
                _thread =
                    new Thread(Run)
                    {
                        IsBackground = true,
                        Name = _threadName,
                        Priority = ThreadPriority.Normal
                    };
                try
                {
                    _thread.Start();
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _admissionOpen, 0);
                    RecordFirstFault(ex);
                    Volatile.Write(ref _completed, 1);
                    throw;
                }
            }
        }

        // 停机后 WaitForCycle 可能 AccessViolation。
        // net472 默认 catch(Exception) 抓不到损坏状态异常，必须标 HandleProcessCorruptedStateExceptions.
        [HandleProcessCorruptedStateExceptions]
        [SecurityCritical]
        private void Run()
        {
            try
            {
                Thread.CurrentThread.Priority =
                    ThreadPriority.Normal;
                if (Thread.CurrentThread.Priority !=
                    ThreadPriority.Normal)
                    throw new InvalidOperationException(
                        "PDO worker 未保持 ThreadPriority.Normal。");
                Volatile.Write(
                    ref _normalPriorityObserved,
                    1);

                while (!_stopSource.IsCancellationRequested)
                {
                    // 诊断约 1s 输出一次。节流只比 tick，热路径不做字符串格式化。
                    long diagTicks = Stopwatch.GetTimestamp();
                    bool diagDue =
                        _diagnostic != null &&
                        diagTicks -
                            Volatile.Read(ref _diagLastEmitTicks) >=
                            Stopwatch.Frequency;
                    if (diagDue)
                    {
                        EmitDiag(false);
                        Volatile.Write(
                            ref _diagLastEmitTicks,
                            diagTicks);
                    }

                    if (Volatile.Read(ref _stopRequested) != 0)
                        break;
                    long waitStarted =
                        Stopwatch.GetTimestamp();
                    bool cycleReady;
                    try
                    {
                        // 0ms：立即看 CycleCount/门铃。1ms Wait 会把 500µs 内核拍合并成 ~2ms。
                        cycleReady = _waitForCycle(
                            WAIT_TIMEOUT_MILLISECONDS);
                    }
                    catch (AccessViolationException)
                    {
                        break;
                    }
                    // 门铃没响时用 CycleCount 序号补拍，避免漏写 0x607A。
                    if (!cycleReady && _cycleCountReader != null)
                    {
                        ulong tape = _cycleCountReader();
                        if (tape != 0 && tape != _lastTapeCycle)
                        {
                            cycleReady = true;
                            _lastTapeCycle = tape;
                        }
                    }
                    else if (cycleReady && _cycleCountReader != null)
                    {
                        ulong tape = _cycleCountReader();
                        if (tape != 0)
                            _lastTapeCycle = tape;
                    }
                    if (!cycleReady)
                    {
                        long deadline = waitStarted + _cycleTicks;
                        while (Stopwatch.GetTimestamp() < deadline)
                        {
                            if (Volatile.Read(ref _stopRequested) != 0 ||
                                _stopSource.IsCancellationRequested)
                                break;
                            Thread.SpinWait(32);
                        }
                        if (Volatile.Read(ref _stopRequested) == 0 &&
                            !_stopSource.IsCancellationRequested)
                        {
                            try
                            {
                                cycleReady = _waitForCycle(0);
                            }
                            catch (AccessViolationException)
                            {
                                cycleReady = false;
                            }
                        }
                    }
                    Interlocked.Increment(ref _diagCalls);
                    if (cycleReady)
                        Interlocked.Increment(ref _diagTrue);
                    Volatile.Write(
                        ref _diagLastWaitMs,
                        (Stopwatch.GetTimestamp() - waitStarted) *
                        1000L / Stopwatch.Frequency);
                    if (!cycleReady)
                    {
                        continue;
                    }
                    // 等到门铃后禁止再 Wait(1)。快路径约 50µs 时再睡 1ms，
                    // 会把 1ms 周期在用户态拉成 2ms，伺服跟丢 SYNC。

                    if (Volatile.Read(
                            ref _admissionOpen) == 0)
                    {
                        Interlocked.Increment(
                            ref _diagAdmissionSkipped);
                        continue;
                    }

                    Interlocked.Increment(ref _inFlight);
                    try
                    {
                        if (Volatile.Read(
                                ref _admissionOpen) == 0)
                        {
                            Interlocked.Increment(
                                ref _diagAdmissionSkipped);
                            continue;
                        }
                        // 本拍内必须算完并写出 0x607A / 控制字，禁止再抛到 UI 线程。
                        _cycleAction(_masterIndex);
                    }
                    finally
                    {
                        Interlocked.Decrement(
                            ref _inFlight);
                    }
                    // 本拍若跨过内核下一门铃，立刻再跑一拍把 0x607A 补上。
                    // timeout=0，没有新周期立刻回 Wait，禁止再睡。
                    if (Volatile.Read(ref _admissionOpen) != 0 &&
                        Volatile.Read(ref _stopRequested) == 0)
                    {
                        bool extraReady = false;
                        try
                        {
                            extraReady = _waitForCycle(0);
                        }
                        catch (AccessViolationException)
                        {
                            extraReady = false;
                        }
                        if (extraReady)
                        {
                            Interlocked.Increment(ref _diagCalls);
                            Interlocked.Increment(ref _diagTrue);
                            Interlocked.Increment(ref _inFlight);
                            try
                            {
                                if (Volatile.Read(ref _admissionOpen) != 0)
                                    _cycleAction(_masterIndex);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref _inFlight);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                RecordFirstFault(ex);
                Volatile.Write(ref _admissionOpen, 0);
                try
                {
                    _stopSource.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // owner 已完成 release。
                }
            }
            finally
            {
                Volatile.Write(ref _admissionOpen, 0);
                Volatile.Write(ref _completed, 1);
                // 线程退出终结统计（正常退出与 catch 退出都经过此处）。
                EmitDiag(true);
            }
        }

        /// <summary>
        /// 周期统计输出。任何异常都静默，诊断 sink 不得影响周期语义。
        /// </summary>
        private void EmitDiag(bool exit)
        {
            Action<string> diagnostic = _diagnostic;
            if (diagnostic == null)
                return;
            try
            {
                string message = exit
                    ? string.Format(
                        "roundWORKERDIAG1: thread=exit calls={0} true={1} admitSkip={2}",
                        Volatile.Read(ref _diagCalls),
                        Volatile.Read(ref _diagTrue),
                        Volatile.Read(ref _diagAdmissionSkipped))
                    : string.Format(
                        "roundWORKERDIAG1: thread=alive calls={0} true={1} admitSkip={2} admissionOpen={3} inFlight={4} lastWaitMs={5}",
                        Volatile.Read(ref _diagCalls),
                        Volatile.Read(ref _diagTrue),
                        Volatile.Read(ref _diagAdmissionSkipped),
                        Volatile.Read(ref _admissionOpen),
                        Volatile.Read(ref _inFlight),
                        Volatile.Read(ref _diagLastWaitMs));
                diagnostic(message);
            }
            catch
            {
                // 诊断输出失败不得影响周期语义。
            }
        }

        private void RecordFirstFault(Exception exception)
        {
            if (exception == null)
                return;
            if (Interlocked.CompareExchange(
                    ref _firstFault,
                    exception,
                    null) != null)
                return;
            if (_faultAction == null)
                return;
            try
            {
                _faultAction(exception);
            }
            catch
            {
                // fault sink 只能锁存标量；其异常不能覆盖原始根因。
            }
        }
    }

    internal static class CyclePdoWorkerContractTests
    {
        internal static void Run()
        {
            VerifyNormalEventAndBoundedStop();
            VerifyStopDuringInFlightRetainsOwner();
            VerifyFirstFaultStopsAdmission();
            VerifyImmediateTimeoutDoesNotSpin();
        }

        private static void VerifyNormalEventAndBoundedStop()
        {
            using (var signal =
                new AutoResetEvent(false))
            {
                int calls = 0;
                int callbackThread = 0;
                ThreadPriority observed =
                    ThreadPriority.Highest;
                int released = 0;
                CyclePdoWorker worker =
                    CyclePdoWorker.StartForContract(
                        1,
                        masterIndex =>
                        {
                            Require(masterIndex == 1,
                                "worker master index 漂移。");
                            callbackThread =
                                Thread.CurrentThread
                                    .ManagedThreadId;
                            observed =
                                Thread.CurrentThread.Priority;
                            Interlocked.Increment(ref calls);
                        },
                        null,
                        timeout =>
                            signal.WaitOne(
                                checked((int)timeout)),
                        () => Interlocked.Increment(
                            ref released),
                        "HCFA-Worker-Contract-Normal");
                signal.Set();
                Require(
                    SpinWait.SpinUntil(
                        () => Volatile.Read(ref calls) == 1,
                        1000),
                    "cycle event 未唤醒 worker。");
                Require(
                    callbackThread !=
                        Thread.CurrentThread.ManagedThreadId &&
                    observed == ThreadPriority.Normal &&
                    worker.NormalPriorityObserved,
                    "周期逻辑未在独立 NORMAL worker 执行。");

                worker.RequestStop();
                Require(
                    SpinWait.SpinUntil(
                        () => worker.IsDrained,
                        1000),
                    "wait 中停止未在有限 timeout 后排空。");
                Require(worker.ReleaseAfterDrain(),
                    "排空后 waiter 释放失败。");
                Require(worker.ReleaseAfterDrain(),
                    "ReleaseAfterDrain 必须幂等。");
                Require(Volatile.Read(ref released) == 1,
                    "waiter 必须精确释放一次。");
            }
        }

        private static void VerifyStopDuringInFlightRetainsOwner()
        {
            using (var signal =
                new AutoResetEvent(false))
            using (var entered =
                new ManualResetEventSlim(false))
            using (var release =
                new ManualResetEventSlim(false))
            {
                CyclePdoWorker worker =
                    CyclePdoWorker.StartForContract(
                        1,
                        masterIndex =>
                        {
                            entered.Set();
                            release.Wait();
                        },
                        null,
                        timeout =>
                            signal.WaitOne(
                                checked((int)timeout)),
                        () => { },
                        "HCFA-Worker-Contract-Blocked");
                signal.Set();
                Require(entered.Wait(1000),
                    "阻塞 handler 未进入。");
                worker.RequestStop();
                Require(!worker.IsDrained &&
                    !worker.ReleaseAfterDrain(),
                    "在飞 handler 未结束时不得释放 owner。");
                release.Set();
                Require(
                    SpinWait.SpinUntil(
                        () => worker.IsDrained,
                        1000),
                    "解除 handler 后 worker 未排空。");
                Require(worker.ReleaseAfterDrain(),
                    "解除阻塞后 worker 未释放。");
            }
        }

        private static void VerifyFirstFaultStopsAdmission()
        {
            int waits = 0;
            int callbacks = 0;
            Exception reported = null;
            CyclePdoWorker worker =
                CyclePdoWorker.StartForContract(
                    1,
                    masterIndex =>
                    {
                        Interlocked.Increment(ref callbacks);
                        throw new InvalidOperationException(
                            "contract callback fault");
                    },
                    exception =>
                        Interlocked.CompareExchange(
                            ref reported,
                            exception,
                            null),
                    timeout =>
                        Interlocked.Increment(ref waits) == 1,
                    () => { },
                    "HCFA-Worker-Contract-Fault");
            Require(
                SpinWait.SpinUntil(
                    () => worker.IsDrained,
                    1000),
                "handler 异常后 worker 未停止。");
            Require(callbacks == 1 &&
                worker.FirstFault is
                    InvalidOperationException &&
                ReferenceEquals(
                    worker.FirstFault,
                    reported),
                "first-fault 未精确锁存或异常后仍接纳周期。");
            Require(worker.ReleaseAfterDrain(),
                "fault worker 排空后未释放。");
        }

        private static void VerifyImmediateTimeoutDoesNotSpin()
        {
            int waits = 0;
            CyclePdoWorker worker =
                CyclePdoWorker.StartForContract(
                    1,
                    masterIndex => { },
                    null,
                    timeout =>
                    {
                        Interlocked.Increment(ref waits);
                        return false;
                    },
                    () => { },
                    "HCFA-Worker-Contract-NoSpin");
            Thread.Sleep(30);
            worker.RequestStop();
            Require(
                SpinWait.SpinUntil(
                    () => worker.IsDrained,
                    1000),
                "立即 timeout waiter 未排空。");
            Require(
                Volatile.Read(ref waits) < 200,
                "立即返回的 waiter 触发了托管自旋。");
            Require(worker.ReleaseAfterDrain(),
                "no-spin worker 未释放。");
        }

        private static void Require(
            bool condition,
            string message)
        {
            if (!condition)
                throw new InvalidOperationException(
                    message);
        }
    }
}
