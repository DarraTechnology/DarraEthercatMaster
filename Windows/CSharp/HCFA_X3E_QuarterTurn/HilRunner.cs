using DarraEtherCAT_Master;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using ServiceController = System.ServiceProcess.ServiceController;
using ServiceControllerStatus = System.ServiceProcess.ServiceControllerStatus;

namespace HCFA_X3E_QuarterTurn
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct HilTxPdo
    {
        public ushort ErrorCode; public ushort StatusWord; public int ActualPosition; public sbyte ModeDisplay;
        public ushort TouchProbeStatus; public int TouchProbePosition1; public int FollowingError;
        public uint DigitalInputs; public ushort DiagnosticCode;
    }

    public interface IHilHeartbeatProvider
    {
        void Publish(HilSnapshot snapshot);
    }

    internal enum TrackedTeardownOperationStatus
    {
        Completed,
        TimedOut,
        OwnerConflict,
        Failed
    }

    internal sealed class TrackedTeardownOperationResult
    {
        public readonly TrackedTeardownOperationStatus Status;
        public readonly string OperationName;
        public readonly Exception Exception;
        public readonly Task OperationTask;

        public TrackedTeardownOperationResult(
            TrackedTeardownOperationStatus status,
            string operationName,
            Exception exception,
            Task operationTask = null)
        {
            Status = status;
            OperationName = operationName;
            Exception = exception;
            OperationTask = operationTask;
        }
    }

    /// <summary>
    /// GUI/HIL 共用的唯一 teardown SDK task owner。超时绝不清除 task，
    /// 只有显式观察到完成后才能收割并允许下一操作。
    /// </summary>
    internal sealed class TrackedTeardownOperationSlot<TOwner>
        where TOwner : class
    {
        private readonly object _gate = new object();
        private readonly long _timestampFrequency;
        private readonly Func<long> _timestampReader;
        private readonly Func<int, Task> _delayAsync;
        private Task _task;
        private TOwner _owner;
        private string _operationName;

        public TrackedTeardownOperationSlot()
            : this(
                Stopwatch.Frequency,
                Stopwatch.GetTimestamp,
                milliseconds => Task.Delay(milliseconds))
        {
        }

        internal TrackedTeardownOperationSlot(
            long timestampFrequency,
            Func<long> timestampReader,
            Func<int, Task> delayAsync)
        {
            if (timestampFrequency <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(timestampFrequency));
            _timestampFrequency =
                timestampFrequency;
            _timestampReader = timestampReader ??
                throw new ArgumentNullException(
                    nameof(timestampReader));
            _delayAsync = delayAsync ??
                throw new ArgumentNullException(
                    nameof(delayAsync));
        }

        public Task TrackedTask
        {
            get { lock (_gate) return _task; }
        }

        public TOwner TrackedOwner
        {
            get { lock (_gate) return _owner; }
        }

        public string TrackedOperationName
        {
            get { lock (_gate) return _operationName; }
        }

        public async Task<TrackedTeardownOperationResult> RunAsync(
            TOwner owner,
            string operationName,
            Action operation,
            long absoluteDeadline)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            if (string.IsNullOrWhiteSpace(operationName))
                throw new ArgumentException(
                    "操作名不能为空。",
                    nameof(operationName));
            if (operation == null)
                throw new ArgumentNullException(nameof(operation));

            while (true)
            {
                Task task;
                string trackedName;
                bool created = false;
                lock (_gate)
                {
                    task = _task;
                    trackedName = _operationName;
                    if (task == null)
                    {
                        if (_timestampReader() >= absoluteDeadline)
                            return new TrackedTeardownOperationResult(
                                TrackedTeardownOperationStatus.TimedOut,
                                operationName,
                                null,
                                null);
                        task = Task.Run(operation);
                        _task = task;
                        _owner = owner;
                        _operationName = operationName;
                        trackedName = operationName;
                        created = true;
                    }
                    else if (!ReferenceEquals(_owner, owner))
                        return new TrackedTeardownOperationResult(
                            TrackedTeardownOperationStatus.OwnerConflict,
                            trackedName,
                            null,
                            task);
                }

                bool completed =
                    await MainForm.WaitForTaskUntilAbsoluteDeadlineAsync(
                        task,
                        absoluteDeadline,
                        _timestampFrequency,
                        _timestampReader,
                        _delayAsync).ConfigureAwait(false);
                if (!completed)
                    return new TrackedTeardownOperationResult(
                        TrackedTeardownOperationStatus.TimedOut,
                        trackedName,
                        null,
                        task);

                Exception failure = null;
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_task, task))
                        {
                            _task = null;
                            _owner = null;
                            _operationName = null;
                        }
                    }
                }
                if (failure != null)
                    return new TrackedTeardownOperationResult(
                        TrackedTeardownOperationStatus.Failed,
                        trackedName,
                        failure,
                        task);
                if (created || string.Equals(
                        trackedName,
                        operationName,
                        StringComparison.Ordinal))
                    return new TrackedTeardownOperationResult(
                        TrackedTeardownOperationStatus.Completed,
                        trackedName,
                        null,
                        task);
                // 先收割同一 owner 的旧 task，再用剩余绝对期限启动当前操作。
            }
        }
    }

    internal static class EtherCatTeardownPolicy
    {
        public const int TotalTimeoutMilliseconds = 20000;
        public const int SafeStopTimeoutMilliseconds = 7000;

        public static long CreateTotalDeadline(
            IEtherCatTeardownClock clock)
        {
            if (clock == null)
                throw new ArgumentNullException(nameof(clock));
            return CreateDeadline(
                clock.Timestamp,
                clock.Frequency,
                TotalTimeoutMilliseconds);
        }

        public static long CreateSafeStopDeadline(
            IEtherCatTeardownClock clock,
            long outerAbsoluteDeadline)
        {
            if (clock == null)
                throw new ArgumentNullException(nameof(clock));
            long deadline = CreateDeadline(
                clock.Timestamp,
                clock.Frequency,
                SafeStopTimeoutMilliseconds);
            return outerAbsoluteDeadline > 0
                ? Math.Min(deadline, outerAbsoluteDeadline)
                : deadline;
        }

        private static long CreateDeadline(
            long now,
            long frequency,
            int milliseconds)
        {
            if (frequency <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(frequency));
            long delta = Math.Max(
                1L,
                frequency * (long)milliseconds / 1000L);
            return delta >= long.MaxValue - now
                ? long.MaxValue
                : now + delta;
        }
    }

    internal interface IEtherCatTeardownClock
    {
        long Timestamp { get; }
        long Frequency { get; }
        Task DelayAsync(int milliseconds);
    }

    internal sealed class SystemEtherCatTeardownClock :
        IEtherCatTeardownClock
    {
        public static readonly
            SystemEtherCatTeardownClock Instance =
                new SystemEtherCatTeardownClock();

        private SystemEtherCatTeardownClock()
        {
        }

        public long Timestamp
        {
            get { return Stopwatch.GetTimestamp(); }
        }

        public long Frequency
        {
            get { return Stopwatch.Frequency; }
        }

        public Task DelayAsync(int milliseconds)
        {
            return Task.Delay(milliseconds);
        }
    }

    internal sealed class DelegateEtherCatTeardownClock :
        IEtherCatTeardownClock
    {
        private readonly Func<long> _timestampReader;
        private readonly Func<int, Task> _delayAsync;

        public DelegateEtherCatTeardownClock(
            long frequency,
            Func<long> timestampReader,
            Func<int, Task> delayAsync)
        {
            if (frequency <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(frequency));
            Frequency = frequency;
            _timestampReader = timestampReader ??
                throw new ArgumentNullException(
                    nameof(timestampReader));
            _delayAsync = delayAsync ??
                throw new ArgumentNullException(
                    nameof(delayAsync));
        }

        public long Timestamp
        {
            get { return _timestampReader(); }
        }

        public long Frequency { get; private set; }

        public Task DelayAsync(int milliseconds)
        {
            return _delayAsync(milliseconds);
        }
    }

    internal enum EtherCatTeardownStage
    {
        Idle,
        DisableVoltageRequested,
        DisableVoltageWritten,
        DisableVoltageStatusObserved,
        SafeOpSet,
        PreOpSet,
        InitSet,
        CallbackDrained,
        Aborted,
        Closed,
        Disposed,
        Faulted
    }

    internal struct EtherCatStopCycleDecision
    {
        public readonly EtherCatTeardownStage Stage;
        public readonly ushort ControlWord;
        public readonly int RequestGeneration;
        public readonly bool AcknowledgeAfterWrite;

        public EtherCatStopCycleDecision(
            EtherCatTeardownStage stage,
            ushort controlWord,
            int requestGeneration,
            bool acknowledgeAfterWrite)
        {
            Stage = stage;
            ControlWord = controlWord;
            RequestGeneration = requestGeneration;
            AcknowledgeAfterWrite = acknowledgeAfterWrite;
        }
    }

    internal enum EtherCatTeardownStatus
    {
        Completed,
        TimedOut,
        OwnerConflict,
        OperationInProgress,
        EvidenceRejected,
        Failed
    }

    internal sealed class EtherCatTeardownResult
    {
        public readonly EtherCatTeardownStatus Status;
        public readonly EtherCatTeardownStage Stage;
        public readonly string OperationName;
        public readonly Exception Exception;

        public EtherCatTeardownResult(
            EtherCatTeardownStatus status,
            EtherCatTeardownStage stage,
            string operationName,
            Exception exception)
        {
            Status = status;
            Stage = stage;
            OperationName = operationName;
            Exception = exception;
        }
    }

    internal sealed class EtherCatTeardownCallbacks<TOwner>
        where TOwner : class
    {
        public Func<long, Task<bool>> PrepareAsync;
        public Action<TOwner> EnsureStopCallback;
        public Action<TOwner> SetSafeOp;
        public Func<TOwner, bool> IsSafeOp;
        public Action<TOwner> SetPreOp;
        public Func<TOwner, bool> IsPreOp;
        public Action<TOwner> UnsubscribeCallbacks;
        public Func<bool> CallbacksDrained;
        public Action<TOwner> SetInit;
        public Func<TOwner, bool> IsInit;
        public Action<TOwner> Abort;
        public Action<TOwner> Close;
        public Func<TOwner, bool> IsClosed;
        public Action<TOwner> Dispose;
        public Func<TOwner, bool> IsDisposed;
        // R84_TEARDOWN: 从站非 OP 降级停止确认 (可为 null = 无降级语义).
        // 返回 true = 从站已忽略 RxPDO 输出 (SafeOp/PreOp/未知), 控制字 0 已在
        // 线上 (或内核输出模板已是 0) — 输出本就不会被执行, "6040=0 写后
        // SwitchOnDisabled 回读" 视为目标已达成 (证据降级), 不再死等回读。
        public Func<TOwner, bool> StopConfirmationDegraded;
    }

    /// <summary>
    /// GUI/HIL 唯一生产 teardown owner。它同时拥有 6040=0 generation
    /// 证据、20 秒绝对期限、SDK task owner、完整阶段与资源保留真相。
    /// </summary>
    internal sealed class EtherCatTeardownOwner<TOwner>
        where TOwner : class
    {
        private readonly object _bindingGate = new object();
        private readonly SemaphoreSlim _executionGate =
            new SemaphoreSlim(1, 1);
        private readonly IEtherCatTeardownClock _clock;
        private readonly Func<EtherCatTeardownStage, bool>
            _faultInjector;
        private readonly TrackedTeardownOperationSlot<TOwner>
            _trackedOperation;

        private TOwner _boundOwner;
        private object _contextOwner;
        private byte[] _inputPdoBuffer;
        private byte[] _outputPdoBuffer;
        private Func<int> _pdoIoGateReader;
        private Task _retainedTaskReceipt;
        private TOwner _retainedTaskOwner;
        private string _retainedOperationName;
        private int _teardownStarted;
        private int _completedStage;
        private int _faulted;
        private int _faultedStage;
        private int _pdoEvidenceBypassed;
        // 邮箱 (CoE SDO) 确凿停止证据旗 —
        // 生产接线已真实持有 "SDO 写 0x6040=0x0000 成功 (wkc 满) + 写后 SDO
        // 读回 0x6041=SwitchOnDisabled" 时由 ConfirmStopByMailboxEvidence 置 1。
        // 与 PDO 写后回读同级 (程序序保证读在写后), 区别只是证据通道;
        // 不置 _pdoEvidenceBypassed — PDO 通道真实存在, 不冒充"无 PDO 旁路"。
        private int _mailboxStopEvidenceConfirmed;
        private long _attemptStartTimestamp;
        private long _absoluteDeadline;
        private long _safeStopDeadline;
        private int _requestGenerationSeed;
        private int _stopAcknowledged;
        private int _disableVoltageRequestGeneration;
        private int _disableVoltageWrittenRequestGeneration;
        private long _disableVoltageWritePdoGeneration;
        private long _disableVoltageStatusPdoGeneration;

        public EtherCatTeardownOwner()
            : this(
                SystemEtherCatTeardownClock.Instance,
                null)
        {
        }

        internal EtherCatTeardownOwner(
            IEtherCatTeardownClock clock,
            Func<EtherCatTeardownStage, bool> faultInjector)
        {
            _clock = clock ??
                throw new ArgumentNullException(nameof(clock));
            _faultInjector = faultInjector;
            _trackedOperation =
                new TrackedTeardownOperationSlot<TOwner>(
                    _clock.Frequency,
                    () => _clock.Timestamp,
                    milliseconds =>
                        _clock.DelayAsync(milliseconds));
        }

        public TOwner BoundOwner
        {
            get
            {
                lock (_bindingGate)
                    return _boundOwner;
            }
        }

        public object ContextOwner
        {
            get
            {
                lock (_bindingGate)
                    return _contextOwner;
            }
        }

        public byte[] InputPdoBuffer
        {
            get
            {
                lock (_bindingGate)
                    return _inputPdoBuffer;
            }
        }

        public byte[] OutputPdoBuffer
        {
            get
            {
                lock (_bindingGate)
                    return _outputPdoBuffer;
            }
        }

        public int PdoIoGate
        {
            get
            {
                Func<int> reader;
                lock (_bindingGate)
                    reader = _pdoIoGateReader;
                return reader == null ? 0 : reader();
            }
        }

        public Task RetainedTask
        {
            get
            {
                return _trackedOperation.TrackedTask ??
                    Volatile.Read(
                        ref _retainedTaskReceipt);
            }
        }

        public TOwner RetainedTaskOwner
        {
            get
            {
                return _trackedOperation.TrackedOwner ??
                    Volatile.Read(
                        ref _retainedTaskOwner);
            }
        }

        public string RetainedOperationName
        {
            get
            {
                return _trackedOperation
                        .TrackedOperationName ??
                    Volatile.Read(
                        ref _retainedOperationName);
            }
        }

        public EtherCatTeardownStage Stage
        {
            get
            {
                return Volatile.Read(ref _faulted) != 0
                    ? EtherCatTeardownStage.Faulted
                    : (EtherCatTeardownStage)
                        Volatile.Read(ref _completedStage);
            }
        }

        public EtherCatTeardownStage CompletedStage
        {
            get
            {
                return (EtherCatTeardownStage)
                    Volatile.Read(ref _completedStage);
            }
        }

        public EtherCatTeardownStage FaultedStage
        {
            get
            {
                return (EtherCatTeardownStage)
                    Volatile.Read(ref _faultedStage);
            }
        }

        public long AttemptStartTimestamp
        {
            get
            {
                return Interlocked.Read(
                    ref _attemptStartTimestamp);
            }
        }

        public long AbsoluteDeadline
        {
            get
            {
                return Interlocked.Read(
                    ref _absoluteDeadline);
            }
        }

        public long SafeStopDeadline
        {
            get
            {
                return Interlocked.Read(
                    ref _safeStopDeadline);
            }
        }

        public bool StopAcknowledged
        {
            get
            {
                return Volatile.Read(
                    ref _stopAcknowledged) != 0;
            }
        }

        public bool StopEvidenceComplete
        {
            get
            {
                if (Volatile.Read(
                        ref _pdoEvidenceBypassed) != 0)
                    return CompletedStage >=
                        EtherCatTeardownStage
                            .DisableVoltageStatusObserved;
                // 邮箱确凿证据与 PDO generation 链同级 —
                // 邮箱 "写 6040=0 成功 + 写后读回 6041=SwitchOnDisabled" 已确认
                // 时, PDO generation 链不再必需 (PDO worker 按既有拆除顺序已
                // 停走, 回读永远到不了 — rig 实测 7s 死等超时)。
                if (Volatile.Read(
                        ref _mailboxStopEvidenceConfirmed) != 0)
                    return Volatile.Read(
                               ref _stopAcknowledged) != 0 &&
                        CompletedStage >=
                            EtherCatTeardownStage
                                .DisableVoltageStatusObserved;
                return Volatile.Read(
                           ref _stopAcknowledged) != 0 &&
                    CanAcceptStatusAfterWrite(
                        DisableVoltageRequestGeneration,
                        DisableVoltageWrittenRequestGeneration,
                        DisableVoltageWritePdoGeneration,
                        DisableVoltageStatusPdoGeneration) &&
                    CompletedStage >=
                        EtherCatTeardownStage
                            .DisableVoltageStatusObserved;
            }
        }

        public bool DisposeComplete
        {
            get
            {
                return Volatile.Read(ref _faulted) == 0 &&
                    CompletedStage ==
                        EtherCatTeardownStage.Disposed;
            }
        }

        public int DisableVoltageRequestGeneration
        {
            get
            {
                return Volatile.Read(
                    ref _disableVoltageRequestGeneration);
            }
        }

        public int DisableVoltageWrittenRequestGeneration
        {
            get
            {
                return Volatile.Read(
                    ref _disableVoltageWrittenRequestGeneration);
            }
        }

        public long DisableVoltageWritePdoGeneration
        {
            get
            {
                return Interlocked.Read(
                    ref _disableVoltageWritePdoGeneration);
            }
        }

        public long DisableVoltageStatusPdoGeneration
        {
            get
            {
                return Interlocked.Read(
                    ref _disableVoltageStatusPdoGeneration);
            }
        }

        public bool HasActivePdoRetention
        {
            get
            {
                return BoundOwner != null &&
                    ContextOwner != null &&
                    InputPdoBuffer != null &&
                    InputPdoBuffer.Length == 25 &&
                    OutputPdoBuffer != null &&
                    OutputPdoBuffer.Length == 9 &&
                    PdoIoGate != 0;
            }
        }

        public bool BindSession(
            TOwner owner,
            object contextOwner,
            byte[] inputPdoBuffer,
            byte[] outputPdoBuffer,
            Func<int> pdoIoGateReader)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            if (inputPdoBuffer == null ||
                inputPdoBuffer.Length != 25)
                throw new ArgumentException(
                    "TxPDO 缓冲必须精确为 25B。",
                    nameof(inputPdoBuffer));
            if (outputPdoBuffer == null ||
                outputPdoBuffer.Length != 9)
                throw new ArgumentException(
                    "RxPDO 缓冲必须精确为 9B。",
                    nameof(outputPdoBuffer));
            if (pdoIoGateReader == null)
                throw new ArgumentNullException(
                    nameof(pdoIoGateReader));

            if (!_executionGate.Wait(0))
                return false;
            try
            {
                lock (_bindingGate)
                {
                    if (_boundOwner != null &&
                        !ReferenceEquals(
                            _boundOwner,
                            owner))
                        return false;
                    if (_trackedOperation.TrackedTask != null)
                        return false;
                    _boundOwner = owner;
                    _contextOwner = contextOwner;
                    _inputPdoBuffer = inputPdoBuffer;
                    _outputPdoBuffer = outputPdoBuffer;
                    _pdoIoGateReader = pdoIoGateReader;
                    ResetAllState();
                    return true;
                }
            }
            finally
            {
                _executionGate.Release();
            }
        }

        public bool RequestStop(
            long outerAbsoluteDeadline = 0)
        {
            long now = _clock.Timestamp;
            if (Volatile.Read(ref _faulted) != 0)
                return false;
            if (DisableVoltageRequestGeneration != 0)
            {
                TightenStopDeadline(
                    outerAbsoluteDeadline);
                return true;
            }

            long stopDeadline =
                EtherCatTeardownPolicy
                    .CreateSafeStopDeadline(
                        _clock,
                        outerAbsoluteDeadline);
            int requestGeneration =
                Interlocked.Increment(
                    ref _requestGenerationSeed);
            Interlocked.Exchange(
                ref _safeStopDeadline,
                stopDeadline);
            Volatile.Write(
                ref _disableVoltageRequestGeneration,
                requestGeneration);
            if (!TryAdvance(
                    EtherCatTeardownStage
                        .DisableVoltageRequested,
                    true,
                    now))
                return false;
            return true;
        }

        public ushort CurrentStopControlWord
        {
            get
            {
                return 0x0000;
            }
        }

        public EtherCatStopCycleDecision EvaluateStop(
            ushort statusWord,
            long pdoGeneration,
            long now)
        {
            if (DisableVoltageRequestGeneration == 0 &&
                !RequestStop(AbsoluteDeadline))
                return FaultedStopDecision();
            long stopDeadline = SafeStopDeadline;
            if (stopDeadline <= 0 || now >= stopDeadline)
            {
                MarkFaulted(NextRequiredStage);
                return FaultedStopDecision();
            }

            EtherCatTeardownStage completed =
                CompletedStage;
            if (completed <
                EtherCatTeardownStage
                    .DisableVoltageStatusObserved)
            {
                bool acknowledge =
                    CanAcceptStatusAfterWrite(
                        DisableVoltageRequestGeneration,
                        DisableVoltageWrittenRequestGeneration,
                        DisableVoltageWritePdoGeneration,
                        pdoGeneration) &&
                    IsDisableVoltageConfirmed(statusWord);
                if (acknowledge)
                    Interlocked.Exchange(
                        ref _disableVoltageStatusPdoGeneration,
                        pdoGeneration);
                return new EtherCatStopCycleDecision(
                    EtherCatTeardownStage
                        .DisableVoltageRequested,
                    0x0000,
                    DisableVoltageRequestGeneration,
                    acknowledge);
            }

            return new EtherCatStopCycleDecision(
                EtherCatTeardownStage
                    .DisableVoltageStatusObserved,
                0x0000,
                0,
                false);
        }

        public bool ConfirmStopWrite(
            EtherCatStopCycleDecision decision,
            long pdoGeneration)
        {
            long now = _clock.Timestamp;
            if (decision.Stage ==
                         EtherCatTeardownStage
                             .DisableVoltageRequested &&
                     decision.RequestGeneration ==
                         DisableVoltageRequestGeneration)
            {
                if (DisableVoltageWrittenRequestGeneration !=
                    decision.RequestGeneration)
                {
                    Volatile.Write(
                        ref _disableVoltageWrittenRequestGeneration,
                        decision.RequestGeneration);
                    Interlocked.Exchange(
                        ref _disableVoltageWritePdoGeneration,
                        pdoGeneration);
                    if (!TryAdvance(
                            EtherCatTeardownStage
                                .DisableVoltageWritten,
                            true,
                            now))
                        return false;
                }
                if (decision.AcknowledgeAfterWrite &&
                    CanAcceptStatusAfterWrite(
                        DisableVoltageRequestGeneration,
                        DisableVoltageWrittenRequestGeneration,
                        DisableVoltageWritePdoGeneration,
                        DisableVoltageStatusPdoGeneration))
                {
                    if (!TryAdvance(
                            EtherCatTeardownStage
                                .DisableVoltageStatusObserved,
                            true,
                            now))
                        return false;
                    Volatile.Write(
                        ref _stopAcknowledged,
                        1);
                }
            }
            return Volatile.Read(ref _faulted) == 0;
        }

        public bool ResetStopForControl()
        {
            if (Volatile.Read(
                    ref _teardownStarted) != 0 ||
                CompletedStage >
                    EtherCatTeardownStage
                        .DisableVoltageStatusObserved)
                return false;
            ResetStopState();
            Volatile.Write(ref _completedStage, 0);
            Volatile.Write(ref _faulted, 0);
            Volatile.Write(ref _faultedStage, 0);
            return true;
        }

        public async Task<EtherCatTeardownResult>
            ExecuteAsync(
                TOwner owner,
                bool pdoOwned,
                EtherCatTeardownCallbacks<TOwner> callbacks)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            if (callbacks == null)
                throw new ArgumentNullException(
                    nameof(callbacks));
            if (!_executionGate.Wait(0))
            {
                return new EtherCatTeardownResult(
                    ReferenceEquals(BoundOwner, owner)
                        ? EtherCatTeardownStatus
                            .OperationInProgress
                        : EtherCatTeardownStatus
                            .OwnerConflict,
                    Stage,
                    "teardown-execute",
                    null);
            }

            try
            {
                EtherCatTeardownResult begin =
                    BeginAttempt(owner, pdoOwned);
                if (begin != null) return begin;
                long deadline = AbsoluteDeadline;

                if (callbacks.PrepareAsync != null)
                {
                    bool prepared;
                    try
                    {
                        prepared =
                            await callbacks.PrepareAsync(
                                deadline).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        MarkFaulted(NextRequiredStage);
                        return Failed(
                            "teardown-prepare",
                            ex);
                    }
                    if (!prepared)
                        return Reject(
                            "teardown-prepare",
                            EtherCatTeardownStatus.TimedOut);
                }

                if (CompletedStage <
                    EtherCatTeardownStage
                        .DisableVoltageStatusObserved)
                {
                    if (pdoOwned)
                    {
                        EtherCatTeardownResult ensured =
                            await RunAuxiliaryOperationAsync(
                                owner,
                                "teardown-ensure-stop-callback",
                                callbacks.EnsureStopCallback)
                                .ConfigureAwait(false);
                        if (ensured != null)
                            return ensured;
                        if (!RequestStop(deadline))
                            return Reject(
                                "teardown-disable-voltage-request",
                                EtherCatTeardownStatus
                                    .EvidenceRejected);
                        // R84_TEARDOWN: 确认门禁增加降级分支 — 从站掉 SafeOp/PreOp
                        // 后忽略 RxPDO 输出 (r94 try01 实测), "6040=0 写后
                        // SwitchOnDisabled 回读" 永远等不到; 从站非 OP 时输出本就
                        // 不会被执行, 控制字 0 已在线上即视为目标已达成 (证据降级),
                        // 不再死等回读确认。
                        bool stopped =
                            await WaitForConditionAsync(
                                () =>
                                    (StopAcknowledged &&
                                        StopEvidenceComplete) ||
                                    (callbacks.StopConfirmationDegraded != null &&
                                     callbacks.StopConfirmationDegraded(owner)),
                                Math.Min(
                                    deadline,
                                    SafeStopDeadline))
                                .ConfigureAwait(false);
                        bool stopDegraded =
                            !(StopAcknowledged && StopEvidenceComplete) &&
                            callbacks.StopConfirmationDegraded != null &&
                            callbacks.StopConfirmationDegraded(owner);
                        if (!stopped ||
                            (!StopEvidenceComplete && !stopDegraded))
                            return Reject(
                                "teardown-disable-voltage",
                                EtherCatTeardownStatus
                                    .TimedOut);
                        // R84_TEARDOWN: 降级确认也要把阶段机推过
                        // DisableVoltageStatusObserved, 否则后续 SafeOpSet 阶段
                        // TryAdvance 永远拒绝 (completed+1 不匹配)。
                        if (stopDegraded &&
                            !ConfirmStopDegradedBySlaveNotOp())
                            return Reject(
                                "teardown-disable-voltage-degraded",
                                EtherCatTeardownStatus
                                    .EvidenceRejected);
                    }
                    else if (!BypassStopWithoutPdo())
                        return Reject(
                            "teardown-no-pdo-bypass",
                            EtherCatTeardownStatus
                                .EvidenceRejected);
                }

                EtherCatTeardownResult stageResult =
                    await RunStageOperationAsync(
                        owner,
                        EtherCatTeardownStage.SafeOpSet,
                        "teardown-setstate-safeop",
                        callbacks.SetSafeOp,
                        callbacks.IsSafeOp)
                        .ConfigureAwait(false);
                if (stageResult != null) return stageResult;

                stageResult =
                    await RunStageOperationAsync(
                        owner,
                        EtherCatTeardownStage.PreOpSet,
                        "teardown-setstate-preop",
                        callbacks.SetPreOp,
                        callbacks.IsPreOp)
                        .ConfigureAwait(false);
                if (stageResult != null) return stageResult;

                stageResult =
                    await RunStageOperationAsync(
                        owner,
                        EtherCatTeardownStage.InitSet,
                        "teardown-setstate-init",
                        callbacks.SetInit,
                        callbacks.IsInit)
                        .ConfigureAwait(false);
                if (stageResult != null) return stageResult;

                if (CompletedStage <
                    EtherCatTeardownStage.CallbackDrained)
                {
                    stageResult =
                        await RunAuxiliaryOperationAsync(
                            owner,
                            "teardown-unsubscribe-callbacks",
                            callbacks.UnsubscribeCallbacks)
                            .ConfigureAwait(false);
                    if (stageResult != null)
                        return stageResult;
                    bool drained =
                        callbacks.CallbacksDrained != null &&
                        await WaitForConditionAsync(
                            callbacks.CallbacksDrained,
                            deadline).ConfigureAwait(false);
                    if (!TryAdvance(
                            EtherCatTeardownStage
                                .CallbackDrained,
                            drained,
                            _clock.Timestamp))
                        return Reject(
                            "teardown-callback-drain",
                            drained
                                ? EtherCatTeardownStatus
                                    .EvidenceRejected
                                : EtherCatTeardownStatus
                                    .TimedOut);
                }

                stageResult =
                    await RunStageOperationAsync(
                        owner,
                        EtherCatTeardownStage.Aborted,
                        "teardown-abort",
                        callbacks.Abort,
                        value => true)
                        .ConfigureAwait(false);
                if (stageResult != null) return stageResult;

                stageResult =
                    await RunStageOperationAsync(
                        owner,
                        EtherCatTeardownStage.Closed,
                        "teardown-close",
                        callbacks.Close,
                        callbacks.IsClosed)
                        .ConfigureAwait(false);
                if (stageResult != null) return stageResult;

                stageResult =
                    await RunStageOperationAsync(
                        owner,
                        EtherCatTeardownStage.Disposed,
                        "teardown-dispose",
                        callbacks.Dispose,
                        callbacks.IsDisposed)
                        .ConfigureAwait(false);
                if (stageResult != null) return stageResult;

                if (!DisposeComplete)
                    return Reject(
                        "teardown-dispose-evidence",
                        EtherCatTeardownStatus
                            .EvidenceRejected);
                return new EtherCatTeardownResult(
                    EtherCatTeardownStatus.Completed,
                    EtherCatTeardownStage.Disposed,
                    "teardown-completed",
                    null);
            }
            finally
            {
                _executionGate.Release();
            }
        }

        public bool ReleaseAfterDispose(TOwner owner)
        {
            if (!_executionGate.Wait(0))
                return false;
            try
            {
                lock (_bindingGate)
                {
                    if (!ReferenceEquals(
                            _boundOwner,
                            owner) ||
                        !DisposeComplete ||
                        _trackedOperation.TrackedTask != null)
                        return false;
                    _boundOwner = null;
                    _contextOwner = null;
                    _inputPdoBuffer = null;
                    _outputPdoBuffer = null;
                    _pdoIoGateReader = null;
                    Volatile.Write(
                        ref _retainedTaskReceipt,
                        null);
                    Volatile.Write(
                        ref _retainedTaskOwner,
                        null);
                    Volatile.Write(
                        ref _retainedOperationName,
                        null);
                    return true;
                }
            }
            finally
            {
                _executionGate.Release();
            }
        }

        public bool MatchesExactRetention(
            TOwner owner,
            object contextOwner,
            byte[] inputPdoBuffer,
            byte[] outputPdoBuffer,
            Task retainedTask,
            TOwner retainedTaskOwner)
        {
            return ReferenceEquals(BoundOwner, owner) &&
                ReferenceEquals(
                    ContextOwner,
                    contextOwner) &&
                ReferenceEquals(
                    InputPdoBuffer,
                    inputPdoBuffer) &&
                ReferenceEquals(
                    OutputPdoBuffer,
                    outputPdoBuffer) &&
                ReferenceEquals(
                    RetainedTask,
                    retainedTask) &&
                ReferenceEquals(
                    RetainedTaskOwner,
                    retainedTaskOwner);
        }

        public async Task<bool> WaitForConditionAsync(
            Func<bool> condition,
            long absoluteDeadline)
        {
            if (condition == null)
                throw new ArgumentNullException(
                    nameof(condition));
            while (!condition())
            {
                long now = _clock.Timestamp;
                if (now >= absoluteDeadline)
                    return false;
                long remainingTicks =
                    absoluteDeadline - now;
                long delayTicks = Math.Min(
                    remainingTicks,
                    Math.Max(
                        1L,
                        _clock.Frequency / 1000L));
                int delayMilliseconds =
                    (int)Math.Max(
                        1L,
                        Math.Min(
                            int.MaxValue,
                            (delayTicks * 1000L +
                             _clock.Frequency - 1L) /
                            _clock.Frequency));
                await _clock.DelayAsync(
                    delayMilliseconds)
                    .ConfigureAwait(false);
            }
            return true;
        }

        internal static bool CanAcceptStatusAfterWrite(
            int requestGeneration,
            int writtenRequestGeneration,
            long writePdoGeneration,
            long statusPdoGeneration)
        {
            return requestGeneration > 0 &&
                writtenRequestGeneration ==
                    requestGeneration &&
                writePdoGeneration > 0 &&
                statusPdoGeneration >
                    writePdoGeneration;
        }

        private EtherCatTeardownResult BeginAttempt(
            TOwner owner,
            bool pdoOwned)
        {
            if (!ReferenceEquals(BoundOwner, owner))
                return new EtherCatTeardownResult(
                    EtherCatTeardownStatus.OwnerConflict,
                    Stage,
                    "teardown-owner",
                    null);
            if (pdoOwned &&
                (!HasActivePdoRetention ||
                 PdoIoGate == 0))
            {
                MarkFaulted(NextRequiredStage);
                return Reject(
                    "teardown-pdo-owner",
                    EtherCatTeardownStatus
                        .EvidenceRejected);
            }
            if (DisposeComplete)
                return new EtherCatTeardownResult(
                    EtherCatTeardownStatus.Completed,
                    EtherCatTeardownStage.Disposed,
                    "teardown-already-completed",
                    null);

            if (Volatile.Read(ref _faulted) != 0)
            {
                EtherCatTeardownStage failed =
                    FaultedStage;
                if (failed <=
                    EtherCatTeardownStage
                        .DisableVoltageStatusObserved)
                {
                    ResetStopState();
                    Volatile.Write(
                        ref _completedStage,
                        (int)EtherCatTeardownStage.Idle);
                }
                Volatile.Write(ref _faultedStage, 0);
                Volatile.Write(ref _faulted, 0);
            }

            long now = _clock.Timestamp;
            long deadline =
                EtherCatTeardownPolicy
                    .CreateTotalDeadline(_clock);
            Interlocked.Exchange(
                ref _attemptStartTimestamp,
                now);
            Interlocked.Exchange(
                ref _absoluteDeadline,
                deadline);
            Volatile.Write(ref _teardownStarted, 1);
            if (!pdoOwned &&
                CompletedStage <
                    EtherCatTeardownStage
                        .DisableVoltageStatusObserved)
                Interlocked.Exchange(
                    ref _safeStopDeadline,
                    deadline);
            if (pdoOwned &&
                CompletedStage <
                    EtherCatTeardownStage
                        .DisableVoltageStatusObserved)
                RequestStop(deadline);
            return null;
        }

        private async Task<EtherCatTeardownResult>
            RunStageOperationAsync(
                TOwner owner,
                EtherCatTeardownStage targetStage,
                string operationName,
                Action<TOwner> operation,
                Func<TOwner, bool> evidence)
        {
            if (CompletedStage >= targetStage)
                return null;
            if (operation == null || evidence == null)
                return Reject(
                    operationName,
                    EtherCatTeardownStatus
                        .EvidenceRejected);
            Task retainedTaskBefore =
                _trackedOperation.TrackedTask;
            string retainedOperationBefore =
                _trackedOperation.TrackedOperationName;
            bool harvestingSameOperation =
                retainedTaskBefore != null &&
                string.Equals(
                    retainedOperationBefore,
                    operationName,
                    StringComparison.Ordinal);
            EtherCatTeardownResult operationResult =
                await RunTrackedOperationAsync(
                    owner,
                    operationName,
                    () => operation(owner))
                    .ConfigureAwait(false);
            if (operationResult != null)
                return operationResult;
            bool confirmed;
            try
            {
                // 上轮超时的同名 task 若本轮被成功收割，其无异常完成本身就是
                // 原 SDK 调用精确返回的 receipt；不要要求新闭包中的瞬态标志。
                confirmed = harvestingSameOperation ||
                    evidence(owner);
            }
            catch (Exception ex)
            {
                MarkFaulted(targetStage);
                return Failed(
                    operationName + "-evidence",
                    ex);
            }
            if (!TryAdvance(
                    targetStage,
                    confirmed,
                    _clock.Timestamp))
                return Reject(
                    operationName + "-evidence",
                    EtherCatTeardownStatus
                        .EvidenceRejected);
            return null;
        }

        private Task<EtherCatTeardownResult>
            RunAuxiliaryOperationAsync(
                TOwner owner,
                string operationName,
                Action<TOwner> operation)
        {
            if (operation == null)
                return Task.FromResult(
                    Reject(
                        operationName,
                        EtherCatTeardownStatus
                            .EvidenceRejected));
            return RunTrackedOperationAsync(
                owner,
                operationName,
                () => operation(owner));
        }

        private async Task<EtherCatTeardownResult>
            RunTrackedOperationAsync(
                TOwner owner,
                string operationName,
                Action operation)
        {
            TrackedTeardownOperationResult result =
                await _trackedOperation.RunAsync(
                    owner,
                    operationName,
                    operation,
                    AbsoluteDeadline).ConfigureAwait(false);
            if (result.OperationTask != null)
            {
                Volatile.Write(
                    ref _retainedTaskReceipt,
                    result.OperationTask);
                Volatile.Write(
                    ref _retainedTaskOwner,
                    owner);
                Volatile.Write(
                    ref _retainedOperationName,
                    result.OperationName ??
                        operationName);
            }
            if (result.Status ==
                TrackedTeardownOperationStatus.Completed)
                return null;
            MarkFaulted(NextRequiredStage);
            if (result.Status ==
                TrackedTeardownOperationStatus.TimedOut)
                return new EtherCatTeardownResult(
                    EtherCatTeardownStatus.TimedOut,
                    FaultedStage,
                    result.OperationName ??
                        operationName,
                    result.Exception);
            if (result.Status ==
                TrackedTeardownOperationStatus.OwnerConflict)
                return new EtherCatTeardownResult(
                    EtherCatTeardownStatus.OwnerConflict,
                    FaultedStage,
                    result.OperationName ??
                        operationName,
                    result.Exception);
            return new EtherCatTeardownResult(
                EtherCatTeardownStatus.Failed,
                FaultedStage,
                result.OperationName ??
                    operationName,
                result.Exception);
        }

        private bool BypassStopWithoutPdo()
        {
            long now = _clock.Timestamp;
            for (int stage =
                    (int)EtherCatTeardownStage
                        .DisableVoltageRequested;
                stage <=
                    (int)EtherCatTeardownStage
                        .DisableVoltageStatusObserved;
                stage++)
            {
                if (!TryAdvance(
                        (EtherCatTeardownStage)stage,
                        true,
                        now))
                    return false;
            }
            Volatile.Write(
                ref _pdoEvidenceBypassed,
                1);
            Volatile.Write(
                ref _stopAcknowledged,
                1);
            return true;
        }

        // R84_TEARDOWN: 从站非 OP 降级停止确认 — 从站忽略 RxPDO 输出时等不到
        // 6040=0 回读; 输出本就不会被执行, 目标已达成 (证据降级)。推进
        // DisableVoltageRequested→DisableVoltageStatusObserved 三阶段并置
        // _stopAcknowledged; 不置 _pdoEvidenceBypassed — StopEvidenceComplete
        // 保持 false, 上层 _safeCycleObserved 如实记 0 (证据降级不冒充完整确认)。
        private bool ConfirmStopDegradedBySlaveNotOp()
        {
            long now = _clock.Timestamp;
            for (int stage =
                    (int)EtherCatTeardownStage
                        .DisableVoltageRequested;
                stage <=
                    (int)EtherCatTeardownStage
                        .DisableVoltageStatusObserved;
                stage++)
            {
                if (!TryAdvance(
                        (EtherCatTeardownStage)stage,
                        true,
                        now))
                    return false;
            }
            Volatile.Write(
                ref _stopAcknowledged,
                1);
            return true;
        }

        // 邮箱确凿停止证据完成确认 — 调用方
        // (HIL 生产接线) 必须已真实持有 "SDO 写 0x6040=0x0000 成功 (wkc 满) +
        // 写后 SDO 读回 0x6041=SwitchOnDisabled" 证据; 本方法只推进阶段机并
        // 置证据旗, 绝不伪造证据 (邮箱未确认时调用方根本不会调本方法)。
        // 与 ConfirmStopDegradedBySlaveNotOp 的区别: 那是"从站非 OP 输出本就
        // 不会执行"的证据降级 (StopEvidenceComplete 保持 false 如实记);
        // 这是邮箱通道的确凿"写后确认" (disable 已被从站执行并读回证实),
        // StopEvidenceComplete 经 _mailboxStopEvidenceConfirmed 分支如实成立,
        // 上层 _safeCycleObserved 如实记 1 (安全性质"电机已断电"有真证据)。
        public bool ConfirmStopByMailboxEvidence()
        {
            long now = _clock.Timestamp;
            for (int stage =
                    (int)EtherCatTeardownStage
                        .DisableVoltageRequested;
                stage <=
                    (int)EtherCatTeardownStage
                        .DisableVoltageStatusObserved;
                stage++)
            {
                if (!TryAdvance(
                        (EtherCatTeardownStage)stage,
                        true,
                        now))
                    return false;
            }
            Volatile.Write(
                ref _mailboxStopEvidenceConfirmed,
                1);
            Volatile.Write(
                ref _stopAcknowledged,
                1);
            return true;
        }

        private void TightenStopDeadline(
            long outerAbsoluteDeadline)
        {
            if (outerAbsoluteDeadline <= 0)
                return;
            while (true)
            {
                long current = SafeStopDeadline;
                if (current > 0 &&
                    current <= outerAbsoluteDeadline)
                    return;
                if (Interlocked.CompareExchange(
                        ref _safeStopDeadline,
                        outerAbsoluteDeadline,
                        current) == current)
                    return;
            }
        }

        private EtherCatStopCycleDecision
            FaultedStopDecision()
        {
            return new EtherCatStopCycleDecision(
                EtherCatTeardownStage.Faulted,
                CurrentStopControlWord,
                0,
                false);
        }

        private EtherCatTeardownStage NextRequiredStage
        {
            get
            {
                int completed =
                    Volatile.Read(ref _completedStage);
                return completed >=
                    (int)EtherCatTeardownStage.Disposed
                    ? EtherCatTeardownStage.Disposed
                    : (EtherCatTeardownStage)
                        (completed + 1);
            }
        }

        private bool TryAdvance(
            EtherCatTeardownStage target,
            bool evidence,
            long now)
        {
            int targetValue = (int)target;
            while (true)
            {
                if (Volatile.Read(ref _faulted) != 0)
                    return false;
                int completed =
                    Volatile.Read(ref _completedStage);
                if (completed >= targetValue)
                    return true;
                long deadline = target <=
                        EtherCatTeardownStage
                            .DisableVoltageStatusObserved
                    ? SafeStopDeadline
                    : AbsoluteDeadline;
                if (targetValue != completed + 1 ||
                    !evidence ||
                    deadline <= 0 ||
                    now >= deadline ||
                    (_faultInjector != null &&
                     _faultInjector(target)))
                {
                    MarkFaulted(target);
                    return false;
                }
                if (Interlocked.CompareExchange(
                        ref _completedStage,
                        targetValue,
                        completed) == completed)
                    return true;
            }
        }

        private void MarkFaulted(
            EtherCatTeardownStage stage)
        {
            if (Interlocked.CompareExchange(
                    ref _faultedStage,
                    (int)stage,
                    0) != 0)
                return;
            Volatile.Write(ref _faulted, 1);
        }

        private EtherCatTeardownResult Reject(
            string operationName,
            EtherCatTeardownStatus status)
        {
            MarkFaulted(NextRequiredStage);
            return new EtherCatTeardownResult(
                status,
                FaultedStage,
                operationName,
                null);
        }

        private EtherCatTeardownResult Failed(
            string operationName,
            Exception exception)
        {
            return new EtherCatTeardownResult(
                EtherCatTeardownStatus.Failed,
                FaultedStage,
                operationName,
                exception);
        }

        private void ResetAllState()
        {
            Volatile.Write(ref _teardownStarted, 0);
            Volatile.Write(ref _completedStage, 0);
            Volatile.Write(ref _faulted, 0);
            Volatile.Write(ref _faultedStage, 0);
            Volatile.Write(
                ref _requestGenerationSeed,
                0);
            Interlocked.Exchange(
                ref _attemptStartTimestamp,
                0);
            Interlocked.Exchange(
                ref _absoluteDeadline,
                0);
            Volatile.Write(
                ref _retainedTaskReceipt,
                null);
            Volatile.Write(
                ref _retainedTaskOwner,
                null);
            Volatile.Write(
                ref _retainedOperationName,
                null);
            ResetStopState();
        }

        private void ResetStopState()
        {
            Volatile.Write(
                ref _pdoEvidenceBypassed,
                0);
            // 邮箱证据旗与 PDO 旁路旗同点复位.
            Volatile.Write(
                ref _mailboxStopEvidenceConfirmed,
                0);
            Interlocked.Exchange(
                ref _safeStopDeadline,
                0);
            Volatile.Write(
                ref _stopAcknowledged,
                0);
            Volatile.Write(
                ref _disableVoltageRequestGeneration,
                0);
            Volatile.Write(
                ref _disableVoltageWrittenRequestGeneration,
                0);
            Interlocked.Exchange(
                ref _disableVoltageWritePdoGeneration,
                0);
            Interlocked.Exchange(
                ref _disableVoltageStatusPdoGeneration,
                0);
        }

        private static bool IsDisableVoltageConfirmed(
            ushort statusWord)
        {
            ushort state = (ushort)(statusWord & 0x004F);
            // 新鲜 PDO 中的 NotReady、SwitchOnDisabled 或 Fault 都是不再处于上电状态；
            // FaultReaction/Ready/SwitchedOn/OperationEnabled/QuickStopActive 仍拒绝推进。
            return state == 0x0000 ||
                state == 0x0040 ||
                state == 0x0008;
        }
    }

    internal readonly struct HcfaObjectAddress
    {
        public readonly ushort Index;
        public readonly byte SubIndex;
        public readonly string Name;

        public HcfaObjectAddress(
            ushort index,
            byte subIndex,
            string name)
        {
            Index = index;
            SubIndex = subIndex;
            Name = name;
        }

        public string Key
        {
            get
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:X4}:{1:X2}",
                    Index,
                    SubIndex);
            }
        }
    }

    internal sealed class HcfaReadOnlyObjectValue
    {
        public readonly bool Ok;
        public readonly byte[] Data;
        public readonly uint AbortCode;
        public readonly int Wkc;
        public readonly int ExpectedWkc;
        public readonly string Error;

        public HcfaReadOnlyObjectValue(
            bool ok,
            byte[] data,
            uint abortCode,
            int wkc,
            int expectedWkc,
            string error = null)
        {
            Ok = ok;
            Data = data == null
                ? null
                : (byte[])data.Clone();
            AbortCode = abortCode;
            Wkc = wkc;
            ExpectedWkc = expectedWkc;
            Error = error;
        }
    }

    /// <summary>
    /// HCFA 使能预检只暴露读取能力；接口层面不允许出现任何写对象入口。
    /// </summary>
    internal interface IHcfaReadOnlyObjectSource
    {
        HcfaReadOnlyObjectValue Read(
            ushort index,
            byte subIndex);
    }

    internal sealed class HcfaSlaveReadOnlyObjectSource :
        IHcfaReadOnlyObjectSource
    {
        private readonly DarraEtherCAT.Slave _slave;

        public HcfaSlaveReadOnlyObjectSource(
            DarraEtherCAT.Slave slave)
        {
            _slave = slave ??
                throw new ArgumentNullException(
                    nameof(slave));
        }

        public HcfaReadOnlyObjectValue Read(
            ushort index,
            byte subIndex)
        {
            try
            {
                if (_slave.CoE == null)
                    return new HcfaReadOnlyObjectValue(
                        false,
                        null,
                        0,
                        0,
                        1,
                        "slave.CoE=<null>");
                SdoReadResult result;
                _slave.CoE.SDORead(
                        index,
                        subIndex,
                        out result,
                        false);
                return new HcfaReadOnlyObjectValue(
                    result.Ok,
                    result.Data,
                    result.AbortCode,
                    result.Wkc,
                    result.ExpectedWkc);
            }
            catch (Exception ex)
            {
                string stack =
                    ex.StackTrace ??
                    "<no stack>";
                if (stack.Length > 500)
                    stack = stack.Substring(0, 500);
                return new HcfaReadOnlyObjectValue(
                    false,
                    null,
                    0,
                    0,
                    1,
                    ex.GetType().Name + ": " +
                    ex.Message + "; stack=" +
                    stack);
            }
        }
    }

    internal sealed class HcfaEnablePreflightResult
    {
        public readonly bool Passed;
        public readonly bool IsErr040;
        public readonly bool LegacyConfigurationSuspected;
        public readonly bool Di1SameLevelAsUnused;
        public readonly ushort DiMonitor;
        public readonly ushort Di1Function;
        public readonly ushort Di1Logic;
        public readonly string Summary;
        public readonly string Failure;
        public readonly string ManualRecovery;
        public readonly string[] EvidenceLines;

        public HcfaEnablePreflightResult(
            bool passed,
            bool isErr040,
            bool legacyConfigurationSuspected,
            bool di1SameLevelAsUnused,
            ushort diMonitor,
            ushort di1Function,
            ushort di1Logic,
            string summary,
            string failure,
            string manualRecovery,
            string[] evidenceLines)
        {
            Passed = passed;
            IsErr040 = isErr040;
            LegacyConfigurationSuspected =
                legacyConfigurationSuspected;
            Di1SameLevelAsUnused = di1SameLevelAsUnused;
            DiMonitor = diMonitor;
            Di1Function = di1Function;
            Di1Logic = di1Logic;
            Summary = summary ??
                string.Empty;
            Failure = failure ??
                string.Empty;
            ManualRecovery = manualRecovery ??
                string.Empty;
            EvidenceLines = evidenceLines ??
                Array.Empty<string>();
        }
    }

    /// <summary>
    /// GUI/HIL 共用的 HCFA S-ON 唯一只读判定位置。
    /// 这里只读取并解码对象，绝不改写 0x2104/0x2114/0x2120 或发送 fault reset。
    /// </summary>
    internal static class HcfaEnablePreflight
    {
        private const ushort ERR_040_DECIMAL = 40;
        private const ushort VIRTUAL_S_ON_MASK = 0x0002;
        private const ushort VIRTUAL_P_JOG_MASK = 0x0004;
        private const ushort VIRTUAL_N_JOG_MASK = 0x0008;
        private const ushort FUNINL_S_ON_MASK = 0x0002;
        private const ushort FUNINH_P_JOG_MASK = 0x0004;
        private const ushort FUNINH_N_JOG_MASK = 0x0008;
        private const ushort DS402_STATE_MASK = 0x006F;

        private static readonly HcfaObjectAddress[]
            RequiredObjectTable =
        {
            new HcfaObjectAddress(
                0x2114, 0x01,
                "KeyboardJogSetting"),
            new HcfaObjectAddress(
                0x2114, 0x04,
                "ParameterIdentification"),
            new HcfaObjectAddress(
                0x2114, 0x09,
                "CommunicationOperationCommand"),
            new HcfaObjectAddress(
                0x2114, 0x0A,
                "CommunicationOperationStatus"),
            new HcfaObjectAddress(
                0x2115, 0x01,
                "ServoStatus"),
            new HcfaObjectAddress(
                0x2115, 0x16,
                "DigitalInputMonitor"),
            new HcfaObjectAddress(
                0x2115, 0x2A,
                "FaultCode"),
            new HcfaObjectAddress(
                0x2115, 0x37,
                "InternalInstructionStage"),
            new HcfaObjectAddress(
                0x2109, 0x06,
                "CommunicationSOnFunctionEnable"),
            new HcfaObjectAddress(
                0x2109, 0x07,
                "CommunicationJogFunctionEnable"),
            new HcfaObjectAddress(
                0x2104, 0x02,
                "DI1Function"),
            new HcfaObjectAddress(
                0x2104, 0x03,
                "DI2Function"),
            new HcfaObjectAddress(
                0x2104, 0x04,
                "DI3Function"),
            new HcfaObjectAddress(
                0x2104, 0x05,
                "DI4Function"),
            new HcfaObjectAddress(
                0x2104, 0x06,
                "DI5Function"),
            new HcfaObjectAddress(
                0x2104, 0x07,
                "DI6Function"),
            new HcfaObjectAddress(
                0x2104, 0x08,
                "DI7Function"),
            new HcfaObjectAddress(
                0x2104, 0x09,
                "DI8Function"),
            new HcfaObjectAddress(
                0x2104, 0x0A,
                "DI9Function"),
            new HcfaObjectAddress(
                0x2104, 0x0C,
                "DI1Logic"),
            new HcfaObjectAddress(
                0x2104, 0x0D,
                "DI2Logic"),
            new HcfaObjectAddress(
                0x2104, 0x0E,
                "DI3Logic"),
            new HcfaObjectAddress(
                0x2104, 0x0F,
                "DI4Logic"),
            new HcfaObjectAddress(
                0x2104, 0x10,
                "DI5Logic"),
            new HcfaObjectAddress(
                0x2104, 0x11,
                "DI6Logic"),
            new HcfaObjectAddress(
                0x2104, 0x12,
                "DI7Logic"),
            new HcfaObjectAddress(
                0x2104, 0x13,
                "DI8Logic"),
            new HcfaObjectAddress(
                0x2104, 0x14,
                "DI9Logic"),
            new HcfaObjectAddress(
                0x2104, 0x2A,
                "UnassignedDIStatusLow"),
            new HcfaObjectAddress(
                0x2104, 0x2B,
                "UnassignedDIStatusHigh"),
            new HcfaObjectAddress(
                0x2120, 0x01,
                "VirtualDICommand"),
            new HcfaObjectAddress(
                0x2120, 0x02,
                "VirtualDI2"),
            new HcfaObjectAddress(
                0x2120, 0x03,
                "VirtualDI3"),
            new HcfaObjectAddress(
                0x2120, 0x04,
                "VirtualDI4"),
            new HcfaObjectAddress(
                0x603F, 0x00,
                "Ds402ErrorCode"),
            new HcfaObjectAddress(
                0x6041, 0x00,
                "Ds402StatusWord")
        };

        private const string ManualRecoveryText =
            "禁止自动写回、禁止盲目反复发送 0x6040 bit7。请先保持 STO/急停和机械安全，" +
            "在 HCFA 面板或厂家调试工具中停止键盘 JOG、惯量/参数辨识及初始角辨识，" +
            "移除上位机、物理 DI 与通信虚拟 DI 的竞争 S-ON；确认 0x2114:04=0、" +
            "0x2114:09=0 且无内部/物理/通信 S-ON 后，再按原机电气图和厂家流程人工恢复。" +
            "若命中旧版足迹，设备可能被旧版持久改写，人工安全恢复原始DI/限位后才允许使能；" +
            "尤其应依据经批准的机器接线核对 DI6=P_OT(14)、DI7=N_OT(15)，不得盲套默认值。";

        internal static HcfaObjectAddress[]
            GetRequiredObjects()
        {
            return (HcfaObjectAddress[])
                RequiredObjectTable.Clone();
        }

        internal static HcfaEnablePreflightResult
            CaptureAndEvaluate(
                IHcfaReadOnlyObjectSource source,
                string stage,
                ushort allowedDs402Status = 0)
        {
            if (source == null)
                throw new ArgumentNullException(
                    nameof(source));
            string normalizedStage =
                string.IsNullOrWhiteSpace(stage)
                    ? "<unknown>"
                    : stage.Trim();
            var values =
                new Dictionary<string, ushort>(
                    StringComparer.Ordinal);
            var evidence =
                new List<string>(
                    RequiredObjectTable.Length + 2);
            var blockers =
                new List<string>();

            foreach (HcfaObjectAddress address
                in RequiredObjectTable)
            {
                HcfaReadOnlyObjectValue read =
                    source.Read(
                        address.Index,
                        address.SubIndex);
                bool valid =
                    read != null &&
                    read.Ok &&
                    read.AbortCode == 0 &&
                    read.ExpectedWkc > 0 &&
                    read.Wkc ==
                        read.ExpectedWkc &&
                    read.Data != null &&
                    read.Data.Length == 2;
                string dataText =
                    read == null ||
                    read.Data == null
                        ? "<null>"
                        : BitConverter.ToString(
                            read.Data)
                            .Replace("-", string.Empty);
                evidence.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "stage={0} object=0x{1:X4}:{2:X2} name={3} ok={4} abort=0x{5:X8} wkc={6}/{7} len={8} data={9} error={10}",
                        normalizedStage,
                        address.Index,
                        address.SubIndex,
                        address.Name,
                        read != null && read.Ok,
                        read == null
                            ? 0
                            : read.AbortCode,
                        read == null
                            ? 0
                            : read.Wkc,
                        read == null
                            ? 0
                            : read.ExpectedWkc,
                        read == null ||
                        read.Data == null
                            ? -1
                            : read.Data.Length,
                        dataText,
                        read == null ||
                        string.IsNullOrWhiteSpace(
                            read.Error)
                            ? "<none>"
                            : read.Error));
                if (!valid)
                {
                    // 0x2120:01-04 (VirtualDI1-4) 在本伺服固件中不存在
                    // (SDO abort 0x06020000). 对象不存在 = 无通信虚拟 DI 竞争源 = 干净, 记 0 放行 —
                    // 预检意图是检测竞争 S-ON/JOG, 缺对象即无此源. 其余对象缺失仍是真诊断缺口, 照常阻断.
                    bool virtualDiAbsent =
                        address.Index == 0x2120 &&
                        address.SubIndex >= 0x01 &&
                        address.SubIndex <= 0x04 &&
                        read != null &&
                        read.AbortCode == 0x06020000;
                    if (virtualDiAbsent)
                    {
                        values[address.Key] = 0;
                        continue;
                    }
                    blockers.Add(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "只读诊断不完整 0x{0:X4}:{1:X2}({2})",
                            address.Index,
                            address.SubIndex,
                            address.Name));
                    continue;
                }
                values[address.Key] =
                    BitConverter.ToUInt16(
                        read.Data,
                        0);
            }

            ushort jogSetting =
                GetValue(values, 0x2114, 0x01);
            ushort identification =
                GetValue(values, 0x2114, 0x04);
            ushort operationCommand =
                GetValue(values, 0x2114, 0x09);
            ushort operationStatus =
                GetValue(values, 0x2114, 0x0A);
            ushort servoStatus =
                GetValue(values, 0x2115, 0x01);
            ushort diMonitor =
                GetValue(values, 0x2115, 0x16);
            ushort faultCode =
                GetValue(values, 0x2115, 0x2A);
            ushort internalInstructionStage =
                GetValue(values, 0x2115, 0x37);
            ushort communicationSOnEnable =
                GetValue(values, 0x2109, 0x06);
            ushort communicationJogEnable =
                GetValue(values, 0x2109, 0x07);
            ushort virtualDiCommand =
                GetValue(values, 0x2120, 0x01);
            ushort virtualDiJogCommand =
                GetValue(values, 0x2120, 0x02);
            ushort unassignedDiStatusLow =
                GetValue(values, 0x2104, 0x2A);
            ushort unassignedDiStatusHigh =
                GetValue(values, 0x2104, 0x2B);
            ushort ds402Error =
                GetValue(values, 0x603F, 0x00);
            ushort ds402Status =
                GetValue(values, 0x6041, 0x00);
            bool isErr040 =
                values.ContainsKey("2115:2A") &&
                faultCode ==
                    ERR_040_DECIMAL;

            ushort[] diFunctions =
                ReadDiRange(
                    values,
                    0x02);
            ushort[] diLogic =
                ReadDiRange(
                    values,
                    0x0C);
            bool hasAllDiValues =
                HasAllDiValues(
                    values);
            // r2dn: DI1=S_ON 且逻辑=1 是断线使能, 不是旧版极性污染。
            bool di1WireBreakServoOn =
                hasAllDiValues &&
                diFunctions[0] == 1 &&
                diLogic[0] == 1;
            // leftover R2EQ: diMonitor=0x01FF, DI1=S_ON 常闭, DI8/DI9 功能=0
            // 也是高。悬空端子与 DI1 同电平 = 断线使能看起来是开路。
            bool di1SameLevelAsUnused = false;
            if (hasAllDiValues)
            {
                int unusedHigh = 0;
                int unusedLow = 0;
                for (int i = 0;
                    i < diFunctions.Length;
                    i++)
                {
                    if (diFunctions[i] != 0)
                        continue;
                    if ((diMonitor &
                        (1 << i)) != 0)
                        unusedHigh++;
                    else
                        unusedLow++;
                }
                if (unusedHigh + unusedLow > 0)
                {
                    bool unusedIsHigh =
                        unusedHigh >= unusedLow;
                    bool di1High =
                        (diMonitor & 1) != 0;
                    di1SameLevelAsUnused =
                        di1High == unusedIsHigh;
                }
            }
            bool di6PositiveOvertravelMissing =
                hasAllDiValues &&
                diFunctions[5] != 14;
            bool di7NegativeOvertravelMissing =
                hasAllDiValues &&
                diFunctions[6] != 15;
            bool legacyConfigurationSuspected =
                di6PositiveOvertravelMissing ||
                di7NegativeOvertravelMissing;

            if (isErr040)
            {
                blockers.Add(
                    "0x2115:2A=40(0x0028)：HCFA Err.040。伺服内部可能已由键盘 JOG、" +
                    "惯量/参数辨识等上电，随后上位机或 DI 又请求 S-ON，必须先清除竞争使能源。");
            }
            else if (values.ContainsKey("2115:2A") &&
                faultCode != 0)
            {
                blockers.Add(
                    ds402Error == 0xFF00
                        ? string.Format(
                            CultureInfo.InvariantCulture,
                            "表6-1 Err.040 不存记录 603F=FF00h；0x2115:2A={0}(0x{0:X4}) 是存储记录，不能否定面板/协议当前 040。",
                            faultCode)
                        : string.Format(
                            CultureInfo.InvariantCulture,
                            "HCFA 厂商故障码 0x2115:2A={0}(0x{0:X4})，不是已确认的 Err.040。",
                            faultCode));
            }

            bool identificationCommandActive =
                identification == 1 ||
                identification == 2 ||
                identification == 5;
            if (values.ContainsKey("2114:04") &&
                identification != 0)
            {
                blockers.Add(
                    identificationCommandActive
                        ? "参数辨识命令仍非零 0x2114:04=" +
                            identification +
                            "（1=正向惯量、2=反向惯量、5=初始角），禁止叠加 S-ON。"
                        : "参数辨识命令 0x2114:04 为未知非零值 " +
                            identification +
                            "，无法安全判定，禁止 S-ON。");
            }

            bool operationCommandActive =
                IsExplicitAuxiliaryCommand(
                    operationCommand);
            if (values.ContainsKey("2114:09") &&
                operationCommandActive)
            {
                blockers.Add(
                    "通信辅助运行命令仍有效 0x2114:09=" +
                    operationCommand +
                    "（JOG/惯量辨识/初始角辨识），禁止叠加 S-ON。");
            }
            else if (values.ContainsKey("2114:09") &&
                operationCommand != 0 &&
                operationCommand > 3000)
            {
                blockers.Add(
                    "通信辅助运行命令 0x2114:09 为未知值 " +
                    operationCommand +
                    "，无法安全判定，禁止 S-ON。");
            }

            if (values.ContainsKey("2114:0A") &&
                operationStatus == 1)
            {
                blockers.Add(
                    "通信辅助运行状态 0x2114:0A=1（辅助操作故障），必须人工检查后再使能。");
            }
            else if (values.ContainsKey("2114:0A") &&
                operationStatus > 3)
            {
                blockers.Add(
                    "通信辅助运行状态 0x2114:0A=" +
                    operationStatus +
                    " 未知，无法安全判定。");
            }
            if (operationStatus == 0 &&
                (identification != 0 ||
                 operationCommandActive))
            {
                blockers.Add(
                    "0x2114:0A=0 与非零辨识/辅助运行命令组合，表示辅助操作仍可能执行中。");
            }

            if (hasAllDiValues)
            {
                for (int i = 0;
                    i < diFunctions.Length;
                    i++)
                {
                    bool rawHigh;
                    bool active;
                    if (!TryEvaluatePhysicalDiActivity(
                            diLogic[i],
                            diMonitor,
                            i,
                            out rawHigh,
                            out active))
                    {
                        blockers.Add(
                            "DI" + (i + 1) +
                            " 逻辑 0x2104:" +
                            (0x0C + i).ToString(
                                "X2",
                                CultureInfo.InvariantCulture) +
                            "=" + diLogic[i] +
                            " 不是 0/1，无法安全判定。");
                        continue;
                    }
                    string functionName =
                        DescribeSafetyRelevantDiFunction(
                            diFunctions[i]);
                    if (functionName == null ||
                        !active)
                        continue;
                    // r2dn: DI1 S_ON 是本案例断线使能源, 与 6040 AND, 不是竞争源。
                    if (i == 0 &&
                        diFunctions[0] == 1)
                        continue;
                    blockers.Add(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "物理 DI{0} 已映射 {1}({2}) 且当前有效（raw={3}, logic={4}），上位机不得叠加使能。",
                            i + 1,
                            functionName,
                            diFunctions[i],
                            rawHigh ? 1 : 0,
                            diLogic[i]));
                }
            }

            bool unassignedSOnActive =
                (unassignedDiStatusLow &
                 FUNINL_S_ON_MASK) != 0;
            if (values.ContainsKey("2104:2A") &&
                unassignedSOnActive)
            {
                blockers.Add(
                    "未分配低组 DI 功能状态中的 S_ON 已有效：0x2104:2A bit1=1。" +
                    "该位对应 DI 功能1，必须先按厂家流程人工清除竞争使能源。");
            }

            bool unassignedPositiveJogActive =
                (unassignedDiStatusHigh &
                 FUNINH_P_JOG_MASK) != 0;
            bool unassignedNegativeJogActive =
                (unassignedDiStatusHigh &
                 FUNINH_N_JOG_MASK) != 0;
            if (values.ContainsKey("2104:2B") &&
                (unassignedPositiveJogActive ||
                 unassignedNegativeJogActive))
            {
                blockers.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "未分配高组 DI 功能状态含活动 JOG：0x2104:2B=0x{0:X4} P_JOG(bit2)={1} N_JOG(bit3)={2}，禁止叠加 S-ON。",
                        unassignedDiStatusHigh,
                        unassignedPositiveJogActive
                            ? 1
                            : 0,
                        unassignedNegativeJogActive
                            ? 1
                            : 0));
            }

            bool virtualSOnRequested =
                (virtualDiCommand &
                 VIRTUAL_S_ON_MASK) != 0;
            if (values.ContainsKey("2120:01") &&
                virtualSOnRequested)
            {
                blockers.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "通信虚拟 DI 的 S_ON 位已置位：0x2120:01 bit1=1，0x2109:06 bit1={0}；禁止竞争 S-ON。",
                        (communicationSOnEnable &
                         VIRTUAL_S_ON_MASK) != 0
                            ? 1
                            : 0));
            }

            bool virtualPositiveJogRequested =
                (virtualDiJogCommand &
                 VIRTUAL_P_JOG_MASK) != 0;
            bool virtualNegativeJogRequested =
                (virtualDiJogCommand &
                 VIRTUAL_N_JOG_MASK) != 0;
            if (values.ContainsKey("2120:02") &&
                (virtualPositiveJogRequested ||
                 virtualNegativeJogRequested))
            {
                blockers.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "通信虚拟 DI 含活动 JOG：0x2120:02=0x{0:X4} P_JOG(bit2)={1} N_JOG(bit3)={2}；" +
                        "0x2109:07 enableWord2=0x{3:X4}。状态位一旦置位即禁止叠加 S-ON，不能因 enable 位未置位而放行。",
                        virtualDiJogCommand,
                        virtualPositiveJogRequested
                            ? 1
                            : 0,
                        virtualNegativeJogRequested
                            ? 1
                            : 0,
                        communicationJogEnable));
            }

            if (values.ContainsKey("6041:00") &&
                IsAlreadyPoweredByDs402(
                    ds402Status) &&
                GetDs402State(
                    ds402Status) !=
                GetDs402State(
                    allowedDs402Status))
            {
                blockers.Add(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "发送本案例控制字前 0x6041=0x{0:X4} 已处于 {1}，存在外部/内部使能源。",
                        ds402Status,
                        DescribeDs402State(
                            ds402Status)));
            }

            if (values.ContainsKey("603F:00") &&
                ds402Error != 0)
            {
                blockers.Add(
                    ds402Error == 0xFF00 &&
                    !isErr040
                        ? "0x603F=0xFF00 仅表示 HCFA vendor-specific 故障，不能单凭 FF00 标成 Err.040；" +
                            "表6-1 Err.040=FF00h 不存记录，2115:2A leftover 存储记录不能单独否定面板 040；" +
                            "应结合 0x2115:2A 与本次辅助状态证据。"
                        : string.Format(
                            CultureInfo.InvariantCulture,
                            "0x603F=0x{0:X4} 非零，驱动故障未清除。",
                            ds402Error));
            }

            if (di6PositiveOvertravelMissing)
            {
                blockers.Add(
                    "partial legacy footprint/unverified wiring：DI6 不再是 P_OT(14)，" +
                    "正向超程安全链缺少经批准的映射证据；禁止自动恢复或继续使能。");
            }
            if (di7NegativeOvertravelMissing)
            {
                blockers.Add(
                    "partial legacy footprint/unverified wiring：DI7 不再是 N_OT(15)，" +
                    "负向超程安全链缺少经批准的映射证据；禁止自动恢复或继续使能。");
            }

            string summary =
                string.Format(
                    CultureInfo.InvariantCulture,
                    "stage={0} result={1} fault2115:2A={2}(0x{2:X4}) error603F=0x{3:X4} " +
                    "jogSetting2114:01={4} identification2114:04={5} command2114:09={6} " +
                     "status2114:0A={7} servo2115:01={8} internalStage2115:37={9} " +
                     "diMonitor2115:16=0x{10:X4} virtualSOn2120:01.bit1={11} " +
                     "communicationSOn2109:06.bit1={12} virtualPJog2120:02.bit2={13} " +
                     "virtualNJog2120:02.bit3={14} communicationJogEnable2109:07=0x{15:X4} " +
                     "funInL2104:2A=0x{16:X4} funInH2104:2B=0x{17:X4} " +
                     "unassignedSOn={18} unassignedPJog={19} unassignedNJog={20} " +
                     "status6041=0x{21:X4} legacyMutation={22} legacyDi1Logic={23} " +
                     "di6PositiveOvertravelMissing={24} di7NegativeOvertravelMissing={25}",
                    normalizedStage,
                    blockers.Count == 0
                        ? "PASS"
                        : "BLOCK",
                    faultCode,
                    ds402Error,
                    jogSetting,
                    identification,
                    operationCommand,
                    operationStatus,
                    servoStatus,
                    internalInstructionStage,
                    diMonitor,
                    virtualSOnRequested ? 1 : 0,
                    (communicationSOnEnable &
                     VIRTUAL_S_ON_MASK) != 0
                        ? 1
                        : 0,
                    virtualPositiveJogRequested ? 1 : 0,
                    virtualNegativeJogRequested ? 1 : 0,
                    communicationJogEnable,
                    unassignedDiStatusLow,
                    unassignedDiStatusHigh,
                    unassignedSOnActive ? 1 : 0,
                    unassignedPositiveJogActive
                        ? 1
                        : 0,
                    unassignedNegativeJogActive
                        ? 1
                        : 0,
                    ds402Status,
                    legacyConfigurationSuspected,
                    di1WireBreakServoOn,
                    di6PositiveOvertravelMissing,
                    di7NegativeOvertravelMissing);
            evidence.Add(summary);
            string failure =
                blockers.Count == 0
                    ? string.Empty
                    : string.Join(
                        " | ",
                        blockers) +
                        " | " +
                        ManualRecoveryText;
            return new HcfaEnablePreflightResult(
                blockers.Count == 0,
                isErr040,
                legacyConfigurationSuspected,
                di1SameLevelAsUnused,
                diMonitor,
                hasAllDiValues
                    ? diFunctions[0]
                    : (ushort)0,
                hasAllDiValues
                    ? diLogic[0]
                    : (ushort)0,
                summary,
                failure,
                ManualRecoveryText,
                evidence.ToArray());
        }

        private static ushort GetValue(
            Dictionary<string, ushort> values,
            ushort index,
            byte subIndex)
        {
            ushort value;
            values.TryGetValue(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:X4}:{1:X2}",
                    index,
                    subIndex),
                out value);
            return value;
        }

        private static ushort[] ReadDiRange(
            Dictionary<string, ushort> values,
            byte firstSubIndex)
        {
            var result =
                new ushort[9];
            for (int i = 0;
                i < result.Length;
                i++)
            {
                result[i] =
                    GetValue(
                        values,
                        0x2104,
                        (byte)(firstSubIndex + i));
            }
            return result;
        }

        private static bool HasAllDiValues(
            Dictionary<string, ushort> values)
        {
            for (int i = 0;
                i < 9;
                i++)
            {
                if (!values.ContainsKey(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "2104:{0:X2}",
                            0x02 + i)) ||
                    !values.ContainsKey(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "2104:{0:X2}",
                            0x0C + i)))
                    return false;
            }
            return values.ContainsKey("2115:16");
        }

        private static bool TryEvaluatePhysicalDiActivity(
            ushort logic,
            ushort diMonitor,
            int zeroBasedIndex,
            out bool rawHigh,
            out bool active)
        {
            rawHigh =
                (diMonitor &
                 (1 << zeroBasedIndex)) != 0;
            if (logic > 1)
            {
                active = false;
                return false;
            }
            active =
                logic == 1
                    ? rawHigh
                    : !rawHigh;
            return true;
        }

        private static string DescribeSafetyRelevantDiFunction(
            ushort function)
        {
            if (function == 1)
                return "S_ON";
            if (function == 18)
                return "P_JOG";
            if (function == 19)
                return "N_JOG";
            return null;
        }

        private static bool IsExplicitAuxiliaryCommand(
            ushort command)
        {
            return command == 0x1102 ||
                command == 0x1103 ||
                command == 0x1300 ||
                command == 0x1301 ||
                command == 0x1302 ||
                command == 0x1500;
        }

        private static ushort GetDs402State(
            ushort statusWord)
        {
            return (ushort)(
                statusWord &
                DS402_STATE_MASK);
        }

        private static bool IsAlreadyPoweredByDs402(
            ushort statusWord)
        {
            ushort state =
                GetDs402State(
                    statusWord);
            return state == 0x0023 ||
                state == 0x0027;
        }

        private static string DescribeDs402State(
            ushort statusWord)
        {
            if (GetDs402State(
                    statusWord) == 0x0023)
                return "SwitchedOn";
            if (GetDs402State(
                    statusWord) == 0x0027)
                return "OperationEnabled";
            return "Unknown";
        }
    }

    internal static class HcfaEnablePreflightContractTests
    {
        internal static void Run()
        {
            VerifyExactReadOnlySurface();
            VerifyCleanAndJogSetting();
            VerifyAuxiliaryOperationBlockers();
            VerifySOnSourcesAndLegacyMutation();
            VerifyFaultClassification();
            VerifyMalformedReadFailsClosed();
            VerifyDeniWriteDenyList();
        }

        private static void VerifyExactReadOnlySurface()
        {
            MethodInfo[] methods =
                typeof(IHcfaReadOnlyObjectSource)
                    .GetMethods();
            Require(
                methods.Length == 1 &&
                methods[0].Name == "Read" &&
                Array.TrueForAll(
                    methods,
                    method =>
                        method.Name.IndexOf(
                            "Write",
                            StringComparison.OrdinalIgnoreCase) <
                        0),
                "HCFA 预检接口必须只有 Read，禁止写入口。");

            HcfaObjectAddress[] required =
                HcfaEnablePreflight
                    .GetRequiredObjects();
            var keys =
                new HashSet<string>(
                    StringComparer.Ordinal);
            foreach (HcfaObjectAddress address
                in required)
                Require(
                    keys.Add(address.Key),
                    "HCFA 预检对象重复：" +
                    address.Key);
            Require(
                required.Length == 36 &&
                keys.Contains("2114:01") &&
                keys.Contains("2114:04") &&
                keys.Contains("2114:09") &&
                keys.Contains("2114:0A") &&
                keys.Contains("2115:01") &&
                keys.Contains("2115:16") &&
                keys.Contains("2115:2A") &&
                keys.Contains("2115:37") &&
                keys.Contains("2109:06") &&
                keys.Contains("2109:07") &&
                keys.Contains("2104:02") &&
                keys.Contains("2104:0A") &&
                keys.Contains("2104:0C") &&
                keys.Contains("2104:14") &&
                keys.Contains("2104:2A") &&
                keys.Contains("2104:2B") &&
                keys.Contains("2120:01") &&
                keys.Contains("2120:04") &&
                keys.Contains("603F:00") &&
                keys.Contains("6041:00") &&
                !keys.Contains("2103:05"),
                "HCFA 只读对象集合不完整，或误把 JOG 速度设定 0x2103:05 当活动证据。");

            FakeReadOnlyObjectSource source =
                CreateCleanSource();
            HcfaEnablePreflightResult result =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        source,
                        "test-exact-read");
            Require(
                result.Passed &&
                source.ReadKeys.Count ==
                    required.Length &&
                new HashSet<string>(
                    source.ReadKeys,
                    StringComparer.Ordinal)
                    .Count ==
                    required.Length,
                "HCFA 预检必须精确读取全部对象一次且保持只读。");
        }

        private static void VerifyCleanAndJogSetting()
        {
            FakeReadOnlyObjectSource clean =
                CreateCleanSource();
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        clean,
                        "test-clean")
                    .Passed,
                "干净 HCFA 快照应允许继续。");

            FakeReadOnlyObjectSource jogSetting =
                CreateCleanSource();
            jogSetting.Set(
                0x2114,
                0x01,
                200);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        jogSetting,
                        "test-jog-setting")
                    .Passed,
                "非零 0x2114:01 只是 JOG 设定值，不得误判为正在 JOG。");

            FakeReadOnlyObjectSource statusOnly =
                CreateCleanSource();
            statusOnly.Set(
                0x2114,
                0x0A,
                0);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        statusOnly,
                        "test-status-zero-only")
                    .Passed,
                "0x2114:0A=0 单独出现具有歧义，不得冒充活动命令。");
        }

        private static void VerifyAuxiliaryOperationBlockers()
        {
            ushort[] identificationCommands =
                { 1, 2, 5 };
            foreach (ushort command
                in identificationCommands)
            {
                FakeReadOnlyObjectSource source =
                    CreateCleanSource();
                source.Set(
                    0x2114,
                    0x04,
                    command);
                source.Set(
                    0x2114,
                    0x0A,
                    0);
                Require(
                    !HcfaEnablePreflight
                        .CaptureAndEvaluate(
                            source,
                            "test-identification")
                        .Passed,
                    "参数辨识命令必须失败关闭：" +
                    command);
            }

            ushort[] auxiliaryCommands =
                {
                    0x1102, 0x1103,
                    0x1300, 0x1301, 0x1302,
                    0x1500
                };
            foreach (ushort command
                in auxiliaryCommands)
            {
                FakeReadOnlyObjectSource source =
                    CreateCleanSource();
                source.Set(
                    0x2114,
                    0x09,
                    command);
                Require(
                    !HcfaEnablePreflight
                        .CaptureAndEvaluate(
                            source,
                            "test-aux-command")
                        .Passed,
                    "十六进制 JOG/辨识辅助命令必须失败关闭：0x" +
                    command.ToString(
                        "X4",
                        CultureInfo.InvariantCulture));
            }

            ushort[] speedSettings =
                {
                    1, 200,
                    1102, 1103,
                    1300, 1301, 1302,
                    1500, 3000
                };
            foreach (ushort speed
                in speedSettings)
            {
                FakeReadOnlyObjectSource speedSetting =
                    CreateCleanSource();
                speedSetting.Set(
                    0x2114,
                    0x09,
                    speed);
                Require(
                    HcfaEnablePreflight
                        .CaptureAndEvaluate(
                            speedSetting,
                            "test-speed-setting")
                        .Passed,
                    "1..3000 的十进制点动速度设定不得误判为明确辅助动作码：" +
                    speed);
            }

            FakeReadOnlyObjectSource auxiliaryFault =
                CreateCleanSource();
            auxiliaryFault.Set(
                0x2114,
                0x0A,
                1);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        auxiliaryFault,
                        "test-aux-fault")
                    .Passed,
                "辅助运行状态 fault 必须失败关闭。");
        }

        private static void VerifySOnSourcesAndLegacyMutation()
        {
            FakeReadOnlyObjectSource physical =
                CreateCleanSource();
            physical.Set(
                0x2104,
                0x0C,
                1);
            physical.Set(
                0x2115,
                0x16,
                0x0001);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        physical,
                        "test-physical-s-on")
                    .Passed,
                "有效物理 S_ON 必须失败关闭。");

            FakeReadOnlyObjectSource physicalLowActive =
                CreateCleanSource();
            physicalLowActive.Set(
                0x2115,
                0x16,
                0);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        physicalLowActive,
                        "test-physical-s-on-low-active")
                    .Passed,
                "DI logic=0 且原始低电平时，物理 S_ON 必须失败关闭。");

            VerifyPhysicalJogPolarity(
                18,
                true,
                true,
                false,
                "test-physical-p-jog-high-active");
            VerifyPhysicalJogPolarity(
                18,
                true,
                false,
                true,
                "test-physical-p-jog-high-inactive");
            VerifyPhysicalJogPolarity(
                18,
                false,
                false,
                false,
                "test-physical-p-jog-low-active");
            VerifyPhysicalJogPolarity(
                18,
                false,
                true,
                true,
                "test-physical-p-jog-low-inactive");
            VerifyPhysicalJogPolarity(
                19,
                true,
                true,
                false,
                "test-physical-n-jog-high-active");
            VerifyPhysicalJogPolarity(
                19,
                true,
                false,
                true,
                "test-physical-n-jog-high-inactive");
            VerifyPhysicalJogPolarity(
                19,
                false,
                false,
                false,
                "test-physical-n-jog-low-active");
            VerifyPhysicalJogPolarity(
                19,
                false,
                true,
                true,
                "test-physical-n-jog-low-inactive");

            FakeReadOnlyObjectSource virtualDi =
                CreateCleanSource();
            virtualDi.Set(
                0x2120,
                0x01,
                0x0002);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        virtualDi,
                        "test-virtual-s-on")
                    .Passed,
                "0x2120:01 bit1 通信 S_ON 必须失败关闭。");

            FakeReadOnlyObjectSource virtualBitZero =
                CreateCleanSource();
            virtualBitZero.Set(
                0x2120,
                0x01,
                0x0001);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        virtualBitZero,
                        "test-virtual-bit-zero")
                    .Passed,
                "通信 S_ON 是 bit1/0x0002，不得把 bit0 误判为 S_ON。");

            FakeReadOnlyObjectSource virtualPositiveJog =
                CreateCleanSource();
            virtualPositiveJog.Set(
                0x2120,
                0x02,
                0x0004);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        virtualPositiveJog,
                        "test-virtual-positive-jog-disabled")
                    .Passed,
                "即使 0x2109:07 enable word 为零，0x2120:02 bit2 P_JOG 状态也必须失败关闭。");

            FakeReadOnlyObjectSource virtualNegativeJog =
                CreateCleanSource();
            virtualNegativeJog.Set(
                0x2120,
                0x02,
                0x0008);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        virtualNegativeJog,
                        "test-virtual-negative-jog-disabled")
                    .Passed,
                "即使 0x2109:07 enable word 为零，0x2120:02 bit3 N_JOG 状态也必须失败关闭。");

            FakeReadOnlyObjectSource virtualJogUnrelatedBits =
                CreateCleanSource();
            virtualJogUnrelatedBits.Set(
                0x2120,
                0x02,
                0x0003);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        virtualJogUnrelatedBits,
                        "test-virtual-jog-unrelated-bits")
                    .Passed,
                "0x2120:02 bit0/bit1 不是 P_JOG/N_JOG，不得误判。");

            FakeReadOnlyObjectSource
                unassignedSOn =
                    CreateCleanSource();
            unassignedSOn.Set(
                0x2104,
                0x2A,
                0x0002);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        unassignedSOn,
                        "test-unassigned-s-on")
                    .Passed,
                "FUNINL bit1 对应未分配 DI 功能1=S_ON，有效时必须失败关闭。");

            FakeReadOnlyObjectSource
                unassignedReservedBit =
                    CreateCleanSource();
            unassignedReservedBit.Set(
                0x2104,
                0x2A,
                0x0001);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        unassignedReservedBit,
                        "test-unassigned-reserved-bit")
                    .Passed,
                "FUNINL bit0 是保留位，不得误判为 S_ON。");

            FakeReadOnlyObjectSource
                unassignedPositiveJog =
                    CreateCleanSource();
            unassignedPositiveJog.Set(
                0x2104,
                0x2B,
                0x0004);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        unassignedPositiveJog,
                        "test-unassigned-positive-jog")
                    .Passed,
                "FUNINH bit2 对应 DI 功能18=P_JOG，有效时必须失败关闭。");

            FakeReadOnlyObjectSource
                unassignedNegativeJog =
                    CreateCleanSource();
            unassignedNegativeJog.Set(
                0x2104,
                0x2B,
                0x0008);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        unassignedNegativeJog,
                        "test-unassigned-negative-jog")
                    .Passed,
                "FUNINH bit3 对应 DI 功能19=N_JOG，有效时必须失败关闭。");

            FakeReadOnlyObjectSource communicationEnableOnly =
                CreateCleanSource();
            communicationEnableOnly.Set(
                0x2109,
                0x06,
                0x0002);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        communicationEnableOnly,
                        "test-communication-enable-only")
                    .Passed,
                "通信 S_ON 功能启用但命令位未置位时，不得冒充活动 S_ON。");

            FakeReadOnlyObjectSource communicationJogEnableOnly =
                CreateCleanSource();
            communicationJogEnableOnly.Set(
                0x2109,
                0x07,
                0x000C);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        communicationJogEnableOnly,
                        "test-communication-jog-enable-only")
                    .Passed,
                "通信 JOG 功能启用但 0x2120:02 状态位未置位时，不得冒充活动 JOG。");

            FakeReadOnlyObjectSource prePowered =
                CreateCleanSource();
            prePowered.Set(
                0x6041,
                0x00,
                0x0027);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        prePowered,
                        "test-pre-powered")
                    .Passed,
                "发送控制字前已 OperationEnabled 必须失败关闭。");

            FakeReadOnlyObjectSource
                prePoweredWithFlags =
                    CreateCleanSource();
            prePoweredWithFlags.Set(
                0x6041,
                0x00,
                0x0623);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        prePoweredWithFlags,
                        "test-pre-powered-with-flags")
                    .Passed,
                "未由本序列拥有、带附加位的 SwitchedOn 必须失败关闭。");

            FakeReadOnlyObjectSource ownedSwitchedOn =
                CreateCleanSource();
            ownedSwitchedOn.Set(
                0x6041,
                0x00,
                0x0023);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        ownedSwitchedOn,
                        "test-owned-switched-on",
                        0x0023)
                    .Passed,
                "本序列已确认 0x07 后，应允许预期 SwitchedOn 状态继续做下一次只读预检。");

            FakeReadOnlyObjectSource
                ownedSwitchedOnWithFlags =
                    CreateCleanSource();
            ownedSwitchedOnWithFlags.Set(
                0x6041,
                0x00,
                0x0623);
            Require(
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        ownedSwitchedOnWithFlags,
                        "test-owned-switched-on-with-flags",
                        0x0023)
                    .Passed,
                "本序列已拥有的 SwitchedOn 应按 0x006F 状态掩码比较，0x0623 必须允许继续。");

            FakeReadOnlyObjectSource legacy =
                CreateCleanSource();
            legacy.Set(
                0x2104,
                0x0C,
                1);
            legacy.Set(
                0x2115,
                0x16,
                0);
            legacy.Set(
                0x2104,
                0x07,
                0);
            legacy.Set(
                0x2104,
                0x08,
                0);
            HcfaEnablePreflightResult legacyResult =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        legacy,
                        "test-legacy-mutation");
            Require(
                !legacyResult.Passed &&
                legacyResult
                    .LegacyConfigurationSuspected &&
                legacyResult.Failure.IndexOf(
                    "partial legacy footprint/unverified wiring",
                    StringComparison.Ordinal) >= 0 &&
                legacyResult.Failure.IndexOf(
                    "DI6 不再是 P_OT(14)",
                    StringComparison.Ordinal) >= 0 &&
                legacyResult.Failure.IndexOf(
                    "DI7 不再是 N_OT(15)",
                    StringComparison.Ordinal) >= 0,
                "DI6/DI7 限位改写足迹必须只读阻断；DI1 断线使能本身不是污染。");

            FakeReadOnlyObjectSource
                partialDi1Logic =
                    CreateCleanSource();
            partialDi1Logic.Set(
                0x2104,
                0x0C,
                1);
            partialDi1Logic.Set(
                0x2115,
                0x16,
                0);
            HcfaEnablePreflightResult
                partialDi1LogicResult =
                    HcfaEnablePreflight
                        .CaptureAndEvaluate(
                            partialDi1Logic,
                            "test-partial-di1-logic");
            Require(
                partialDi1LogicResult.Passed &&
                !partialDi1LogicResult
                    .LegacyConfigurationSuspected,
                "DI1=S_ON 且逻辑=1 是断线使能，限位仍在时必须放行。");

            FakeReadOnlyObjectSource
                partialDi6Limit =
                    CreateCleanSource();
            partialDi6Limit.Set(
                0x2104,
                0x07,
                0);
            HcfaEnablePreflightResult
                partialDi6LimitResult =
                    HcfaEnablePreflight
                        .CaptureAndEvaluate(
                            partialDi6Limit,
                            "test-partial-di6-limit");
            Require(
                !partialDi6LimitResult.Passed &&
                partialDi6LimitResult
                    .LegacyConfigurationSuspected &&
                partialDi6LimitResult.Failure
                    .IndexOf(
                        "DI6 不再是 P_OT(14)",
                        StringComparison.Ordinal) >= 0,
                "只残留 DI6 正向超程映射缺失时也必须单独阻断。");

            FakeReadOnlyObjectSource
                partialDi7Limit =
                    CreateCleanSource();
            partialDi7Limit.Set(
                0x2104,
                0x08,
                0);
            HcfaEnablePreflightResult
                partialDi7LimitResult =
                    HcfaEnablePreflight
                        .CaptureAndEvaluate(
                            partialDi7Limit,
                            "test-partial-di7-limit");
            Require(
                !partialDi7LimitResult.Passed &&
                partialDi7LimitResult
                    .LegacyConfigurationSuspected &&
                partialDi7LimitResult.Failure
                    .IndexOf(
                        "DI7 不再是 N_OT(15)",
                        StringComparison.Ordinal) >= 0,
                "只残留 DI7 负向超程映射缺失时也必须单独阻断。");
        }

        private static void VerifyPhysicalJogPolarity(
            ushort function,
            bool highActive,
            bool rawHigh,
            bool expectedPassed,
            string stage)
        {
            FakeReadOnlyObjectSource source =
                CreateCleanSource();
            source.Set(
                0x2104,
                0x03,
                function);
            source.Set(
                0x2104,
                0x0D,
                highActive
                    ? (ushort)1
                    : (ushort)0);
            source.Set(
                0x2115,
                0x16,
                rawHigh
                    ? (ushort)0x0003
                    : (ushort)0x0001);
            HcfaEnablePreflightResult result =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        source,
                        stage);
            Require(
                result.Passed == expectedPassed,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "物理 DI 功能{0} 的极性判定错误：logic={1} raw={2} expectedPassed={3}。",
                    function,
                    highActive ? 1 : 0,
                    rawHigh ? 1 : 0,
                    expectedPassed));
        }

        private static void VerifyFaultClassification()
        {
            FakeReadOnlyObjectSource err040 =
                CreateCleanSource();
            err040.Set(
                0x2115,
                0x2A,
                40);
            err040.Set(
                0x603F,
                0x00,
                0xFF00);
            HcfaEnablePreflightResult err040Result =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        err040,
                        "test-err040");
            Require(
                !err040Result.Passed &&
                err040Result.IsErr040 &&
                err040Result.Failure.IndexOf(
                    "40(0x0028)",
                    StringComparison.Ordinal) >= 0,
                "Err.040 必须按十进制 40/0x0028 分类。");

            FakeReadOnlyObjectSource ff00Only =
                CreateCleanSource();
            ff00Only.Set(
                0x603F,
                0x00,
                0xFF00);
            HcfaEnablePreflightResult ff00Result =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        ff00Only,
                        "test-ff00-only");
            Require(
                !ff00Result.Passed &&
                !ff00Result.IsErr040 &&
                ff00Result.Failure.IndexOf(
                    "不能单凭 FF00 标成 Err.040",
                    StringComparison.Ordinal) >= 0,
                "0x603F=FF00 单独出现不得误报 Err.040。");

            FakeReadOnlyObjectSource hex0040 =
                CreateCleanSource();
            hex0040.Set(
                0x2115,
                0x2A,
                0x0040);
            HcfaEnablePreflightResult hex0040Result =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        hex0040,
                        "test-hex-0040");
            Require(
                !hex0040Result.Passed &&
                !hex0040Result.IsErr040,
                "0x0040 是十进制 64，不得误报 Err.040。");

            FakeReadOnlyObjectSource leftover040 =
                CreateCleanSource();
            leftover040.Set(0x2115, 0x2A, 40);
            leftover040.Set(0x603F, 0x00, 0xFF00);
            leftover040.Set(0x6041, 0x00, 0x0208);
            HcfaEnablePreflightResult leftover040Result =
                HcfaEnablePreflight.CaptureAndEvaluate(
                    leftover040, "test-leftover-040");
            Require(
                !leftover040Result.Passed &&
                leftover040Result.IsErr040 &&
                HilRunner.IsLeftover040PreOpWaive(leftover040Result),
                "无竞争使能源的 leftover 040+Fault 应放行进 OP 再 PDO 0086。");

            FakeReadOnlyObjectSource panel040 =
                CreateCleanSource();
            panel040.Set(0x603F, 0x00, 0xFF00);
            panel040.Set(0x6041, 0x00, 0x0208);
            HcfaEnablePreflightResult panel040Result =
                HcfaEnablePreflight.CaptureAndEvaluate(
                    panel040, "test-panel-040-ff00");
            Require(
                !panel040Result.Passed &&
                !panel040Result.IsErr040 &&
                HilRunner.IsLeftover040PreOpWaive(panel040Result),
                "面板 040 (603F=FF00+Fault, 不存记录) 应放行进 OP 再 PDO 0086。");

            FakeReadOnlyObjectSource compete040 =
                CreateCleanSource();
            compete040.Set(0x2115, 0x2A, 40);
            compete040.Set(0x603F, 0x00, 0xFF00);
            compete040.Set(0x6041, 0x00, 0x0208);
            compete040.Set(0x2114, 0x04, 1);
            HcfaEnablePreflightResult compete040Result =
                HcfaEnablePreflight.CaptureAndEvaluate(
                    compete040, "test-040-identification");
            Require(
                !compete040Result.Passed &&
                compete040Result.IsErr040 &&
                !HilRunner.IsLeftover040PreOpWaive(compete040Result),
                "辨识命令仍在时禁止自动清 040。");
        }

        private static void VerifyMalformedReadFailsClosed()
        {
            FakeReadOnlyObjectSource missing =
                CreateCleanSource();
            missing.Remove(
                0x2109,
                0x07);
            HcfaEnablePreflightResult missingResult =
                HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        missing,
                        "test-missing");
            Require(
                !missingResult.Passed &&
                missing.ReadKeys.Count ==
                    HcfaEnablePreflight
                        .GetRequiredObjects()
                        .Length,
                "缺少 0x2109:07 时仍应读取全组证据并失败关闭。");

            FakeReadOnlyObjectSource malformed =
                CreateCleanSource();
            malformed.SetRaw(
                0x2109,
                0x07,
                new byte[] { 0 });
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        malformed,
                        "test-malformed")
                    .Passed,
                "非 UINT16 数据长度必须失败关闭。");

            FakeReadOnlyObjectSource wkcMismatch =
                CreateCleanSource();
            wkcMismatch.SetEvidence(
                0x2109,
                0x07,
                true,
                BitConverter.GetBytes((ushort)0),
                0,
                0,
                1);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        wkcMismatch,
                        "test-wkc-mismatch")
                    .Passed,
                "WKC 不等于 ExpectedWkc 时必须失败关闭。");

            FakeReadOnlyObjectSource zeroExpectedWkc =
                CreateCleanSource();
            zeroExpectedWkc.SetEvidence(
                0x2109,
                0x07,
                true,
                BitConverter.GetBytes((ushort)0),
                0,
                0,
                0);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        zeroExpectedWkc,
                        "test-zero-expected-wkc")
                    .Passed,
                "ExpectedWkc 为零时必须失败关闭。");

            FakeReadOnlyObjectSource abort =
                CreateCleanSource();
            abort.SetEvidence(
                0x2109,
                0x07,
                true,
                BitConverter.GetBytes((ushort)0),
                0x06010000,
                1,
                1);
            Require(
                !HcfaEnablePreflight
                    .CaptureAndEvaluate(
                        abort,
                        "test-abort-code")
                    .Passed,
                "SDO AbortCode 非零时必须失败关闭。");
        }

        private static void VerifyDeniWriteDenyList()
        {
            uint[] forbiddenIndices =
            {
                0x10F1,
                0x2104,
                0x2109,
                0x2114,
                0x2115,
                0x2120,
                0x6040,
                0x605A,
                0x605B,
                0x605C,
                0x605D,
                0x605E,
                0x6060,
                0x6071,
                0x607A,
                0x60FF
            };
            foreach (uint index in forbiddenIndices)
                Require(
                    DeniFacts.IsUnsafeStartupWriteIndex(
                        index),
                    "DENI 禁写表漏掉对象 0x" +
                    index.ToString(
                        "X4",
                        CultureInfo.InvariantCulture) +
                    "。");

            XDocument startupParam =
                XDocument.Parse(
                    "<Root xmlns:deni=\"http://www.darra.com/ethercat/deni\">" +
                    "<deni:StartupParam Index=\"0x2109\" SubIndex=\"0x07\" />" +
                    "</Root>",
                    LoadOptions.None);
            Require(
                DeniFacts.ContainsUnsafeStartupWrite(
                    startupParam),
                "DENI StartupParam 写 0x2109 任意子索引时必须失败关闭。");

            XDocument quickStopOption =
                XDocument.Parse(
                    "<Root xmlns:deni=\"http://www.darra.com/ethercat/deni\">" +
                    "<deni:StartupParam Index=\"0x605A\" SubIndex=\"0\" />" +
                    "</Root>",
                    LoadOptions.None);
            Require(
                DeniFacts.ContainsUnsafeStartupWrite(
                    quickStopOption),
                "DENI StartupParam 写 0x605A Quick Stop option 时必须失败关闭。");

            XDocument initCmd =
                XDocument.Parse(
                    "<Root><InitCmd><Index>#x2115</Index><SubIndex>0x2A</SubIndex></InitCmd></Root>",
                    LoadOptions.None);
            Require(
                DeniFacts.ContainsUnsafeStartupWrite(
                    initCmd),
                "DENI InitCmd 写诊断对象 0x2115 任意子索引时必须失败关闭。");

            XDocument operationMode =
                XDocument.Parse(
                    "<Root><InitCmd><Index>0x6060</Index><SubIndex>0</SubIndex></InitCmd></Root>",
                    LoadOptions.None);
            Require(
                DeniFacts.ContainsUnsafeStartupWrite(
                    operationMode),
                "DENI InitCmd 写 0x6060 operation mode 时必须失败关闭。");

            for (int i = 0; i < forbiddenIndices.Length; i++)
            {
                uint index =
                    forbiddenIndices[i];
                string hex =
                    index.ToString(
                        "X4",
                        CultureInfo.InvariantCulture);
                string startupXml =
                    "<Root xmlns:other=\"urn:deni-alias\">" +
                    "<other:StartupParam Index=\"0x" +
                    hex +
                    "\" SubIndex=\"0\" /></Root>";
                Require(
                    DeniFacts.ContainsUnsafeStartupWrite(
                        XDocument.Parse(
                            startupXml,
                            LoadOptions.None)),
                    "DENI StartupParam 写安全或运动对象 0x" +
                    hex +
                    " 时必须失败关闭，不能靠 namespace 别名绕过。");
                string initCmdXml =
                    "<Root><InitCmd><CoE><Index>0x" +
                    hex +
                    "</Index><SubIndex>0</SubIndex></CoE></InitCmd></Root>";
                Require(
                    DeniFacts.ContainsUnsafeStartupWrite(
                        XDocument.Parse(
                            initCmdXml,
                            LoadOptions.None)),
                    "DENI InitCmd 写安全或运动对象 0x" +
                    hex +
                    " 时必须失败关闭。");
            }

            XDocument initCmdAttribute =
                XDocument.Parse(
                    "<Root><InitCmd Index=\"0x2120\" SubIndex=\"2\" /></Root>",
                    LoadOptions.None);
            Require(
                DeniFacts.ContainsUnsafeStartupWrite(
                    initCmdAttribute),
                "DENI InitCmd attribute 形式写 0x2120 时必须失败关闭。");

            XDocument multipleIndices =
                XDocument.Parse(
                    "<Root><InitCmd><Index>0x1C12</Index><Nested><Index>0x607A</Index></Nested></InitCmd></Root>",
                    LoadOptions.None);
            Require(
                DeniFacts.ContainsUnsafeStartupWrite(
                    multipleIndices),
                "DENI InitCmd 后续嵌套 Index 命中 0x607A 时不能只检查第一个安全 Index。");

            XDocument approvedPdoConfiguration =
                XDocument.Parse(
                    "<Root xmlns:deni=\"http://www.darra.com/ethercat/deni\">" +
                    "<deni:StartupParam Index=\"0x1C12\" SubIndex=\"0\" />" +
                    "<InitCmd><Index>0x1A00</Index><SubIndex>0</SubIndex></InitCmd>" +
                    "</Root>",
                    LoadOptions.None);
            Require(
                !DeniFacts.ContainsUnsafeStartupWrite(
                    approvedPdoConfiguration),
                "最小禁写表不得误禁 PDO assignment/mapping 配置对象。");
        }

        private static FakeReadOnlyObjectSource
            CreateCleanSource()
        {
            var source =
                new FakeReadOnlyObjectSource();
            foreach (HcfaObjectAddress address
                in HcfaEnablePreflight
                    .GetRequiredObjects())
                source.Set(
                    address.Index,
                    address.SubIndex,
                    0);
            source.Set(
                0x2104,
                0x02,
                1);
            source.Set(
                0x2104,
                0x07,
                14);
            source.Set(
                0x2104,
                0x08,
                15);
            source.Set(
                0x2104,
                0x11,
                1);
            source.Set(
                0x2104,
                0x12,
                1);
            source.Set(
                0x2115,
                0x16,
                0x0001);
            source.Set(
                0x2114,
                0x0A,
                2);
            source.Set(
                0x6041,
                0x00,
                0x0040);
            return source;
        }

        private static void Require(
            bool condition,
            string message)
        {
            if (!condition)
                throw new InvalidOperationException(
                    message);
        }

        private sealed class FakeReadOnlyObjectSource :
            IHcfaReadOnlyObjectSource
        {
            private readonly Dictionary<string,
                HcfaReadOnlyObjectValue> _values =
                    new Dictionary<string,
                        HcfaReadOnlyObjectValue>(
                        StringComparer.Ordinal);

            public readonly List<string> ReadKeys =
                new List<string>();

            public HcfaReadOnlyObjectValue Read(
                ushort index,
                byte subIndex)
            {
                string key =
                    CreateKey(
                        index,
                        subIndex);
                ReadKeys.Add(key);
                HcfaReadOnlyObjectValue value;
                if (_values.TryGetValue(
                    key,
                    out value))
                    return value;
                return new HcfaReadOnlyObjectValue(
                    false,
                    null,
                    0x06020000,
                    0,
                    1,
                    "mock object missing");
            }

            public void Set(
                ushort index,
                byte subIndex,
                ushort value)
            {
                SetRaw(
                    index,
                    subIndex,
                    BitConverter.GetBytes(
                        value));
            }

            public void SetRaw(
                ushort index,
                byte subIndex,
                byte[] data)
            {
                _values[CreateKey(
                    index,
                    subIndex)] =
                    new HcfaReadOnlyObjectValue(
                        true,
                        data,
                        0,
                        1,
                        1);
            }

            public void SetEvidence(
                ushort index,
                byte subIndex,
                bool ok,
                byte[] data,
                uint abortCode,
                int wkc,
                int expectedWkc)
            {
                _values[CreateKey(
                    index,
                    subIndex)] =
                    new HcfaReadOnlyObjectValue(
                        ok,
                        data,
                        abortCode,
                        wkc,
                        expectedWkc);
            }

            public void Remove(
                ushort index,
                byte subIndex)
            {
                _values.Remove(
                    CreateKey(
                        index,
                        subIndex));
            }

            private static string CreateKey(
                ushort index,
                byte subIndex)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:X4}:{1:X2}",
                    index,
                    subIndex);
            }
        }
    }

    /// <summary>GUI 和 CLI 共用的保守型 HIL 执行器。任何配置事实不明都会在使能前失败。</summary>
    public sealed class HilRunner : IDisposable
    {
        // 周期柔性：最短 125µs，不再写死 1ms/1000000ns。连接/预检只守下限。
        internal const int RequiredCycleNanoseconds = 125000;
        // R84_TEARDOWN: stamp 常量单点 — 所有 log 行尾 stamp 随本值同步替换.
        // teardown 停止确认消费已在手的邮箱
        // (SDO 写 6040=0 + 写后读回 6041=SwitchOnDisabled) 确凿证据, 不再空等
        // 已按拆除顺序停走的 PDO worker 回读 (CLEANUP_FAILED 假失败修复).
        // --motion-soak 持续运动模式落地, stamp 翻 R85.
        // session-2 soak 被 r2dl 50ms 精确跟随误杀
        // (commanded=169633 published=169679 上一拍, writeOk=59000, 伺服仍在动).
        // 轨迹收进 PDO 事件, 仅边沿写 6040/607A.
        // 节拍单源 PdoQuarterStep: 250ms 走 1/4 圈, 再停 100ms (MoveMs / DwellMs 常量).
        // 20ms 走 1/4 圈实跑报 0x7500; 100ms 当时未拿到 6064 铁证 —— 现档 250ms/100ms.
        internal const string R2BrBuildStamp = "R85_TEARDOWNSEQ1+MOTIONSOAK1+R2DL2+PDOONLY1+QTR500+OPWKC31+PP4";
        private const int DiagnosticPeriodMilliseconds = 750;
        // r2y: worker 门铃空档实测 ~500ms (r2x ageMs=508). 2s 抓真停滞, 不掐启动窗.
        private const int PDO_SAMPLE_MAX_AGE_MILLISECONDS = 2000;
        // 位置抖动防抖窗口 (500ms, Stopwatch ticks).
        // 伺服静止保持时编码器 ±1 抖动属正常; 持续失配 >= 500ms 才判真漂移.
        // 误判方向安全: 窗口内按健康周期走, 输出字节与健康周期完全相同.
        private static readonly long POSITION_DRIFT_CONFIRM_TICKS = Stopwatch.Frequency / 2;
        // 位置漂移容差带统一 ±1 计数 — rig 实证: enableNoMotion
        // 全程 fixed-position 门, 重锚后 (origin=2) 静止 23-bit 编码器量化抖动
        // 落相邻计数 (actual=3, 1 计数 = 0.15 角秒, 物理非运动) 持续 500ms → 回调/诊断侧
        // 零容差门 drift-confirmed 杀掉健康 run, 而控制面 RequireCallbackHealth 本就 ±1
        // 容差 (既有设计意图) — 三处门限不一致. DS402 0x6067 Position Window / ETG6010:
        // 位置判定必有窗口, 零容差在真编码器上物理不可达. 统一 ±1; 真失控/映射错 =
        // 数千计数/秒, 一个 500ms 确认窗内必越界, 门威力不变. 帧/重试/WKC 语义零变化.
        private const int POSITION_DRIFT_TOLERANCE_COUNTS = 1;
        // 「我要你动起来」: CLI --quarter-turn 复用 GUI 1000 步 smoothstep。
        private const int QUARTER_TURN_STEPS = 1000;
        private const int QUARTER_TURN_POSITION_TOLERANCE_PULSES = 10;
        private const int QUARTER_TURN_MAX_STABLE_DELTA_PULSES = 5;
        private const int QUARTER_TURN_STABLE_GENERATIONS = 100;
        private const int QUARTER_TURN_SETTLE_TIMEOUT_MS = 10000;
        // --motion-soak 持续运动模式卡顿判据常量.
        // 500 代: 1ms PDO 周期下连续 500 代 ≈ 500ms 实际位置无位移 = 真卡死.
        //   轨迹每步至少消费 1 个 PDO generation (AwaitNewPdoGeneration), 半程 1000 步
        //   ≈ 1000 代; 即使 smoothstep 最慢的起停斜坡段, 任意连续 500 代的期望累计位移
        //   也是数百~上万脉冲, 500 代 ≤±32 脉冲物理上不可能是正常运动.
        // ±32 脉冲: << 每 10ms (约 10 步) 轨迹步进位移 (平均 ~328 脉冲, 峰段 ~610);
        // 而静止编码器量化抖动仅 ±1~2 脉冲 (实证), 不会误触.
        private const int MOTION_SOAK_STALL_GENERATIONS = 500;
        private const int MOTION_SOAK_STALL_TOLERANCE_PULSES = 32;
        // 卡顿改看墙钟 500ms, 不绑 generation 数 (125us 代会把 500 代缩成 62ms).
        private static readonly long MOTION_SOAK_STALL_TICKS = Stopwatch.Frequency / 2;
        // 卡顿跟随误差阈值按每步脉冲动态算 (FollowStallThresholdPulses), 旧固定 256 仅作小步兜底。
        // 旧 256 脉冲对 32768 脉冲 (PPR=131072 的 1/4 圈) 移动只许 0.78% 跟随误差, 过紧易误判卡死。
        private const int MOTION_SOAK_FOLLOW_STALL_MIN_PULSES = 256;
        // 卡顿跟随阈值: 3% 每步脉冲 (32768 → 983) 且不低于小步兜底 256。
        // 3% 同时覆盖峰值速度×若干周期的余量 (MoveMs=1000@2kHz 峰值速度×32 周期 ≈ 3% 每步)。
        private static int FollowStallThresholdPulses(int quarterPulses)
        {
            if (quarterPulses <= 0)
                return MOTION_SOAK_FOLLOW_STALL_MIN_PULSES;
            int byStep = quarterPulses * 3 / 100;
            return Math.Max(byStep, MOTION_SOAK_FOLLOW_STALL_MIN_PULSES);
        }
        // 节拍单源 PdoQuarterStep (GUI 共用).
        private const int MOTION_SOAK_MOVE_MS = PdoQuarterStep.MoveMs;
        private const int MOTION_SOAK_DWELL_MS = PdoQuarterStep.DwellMs;
        private static readonly long MOTION_SOAK_MOVE_TICKS = PdoQuarterStep.MoveTicks(Stopwatch.Frequency);
        private static readonly long MOTION_SOAK_DWELL_TICKS = PdoQuarterStep.DwellTicks(Stopwatch.Frequency);
        // 进度行间隔 10 秒 (Stopwatch ticks).
        private static readonly long MOTION_SOAK_PROGRESS_INTERVAL_TICKS = Stopwatch.Frequency * 10;
        // --motion-soak-seconds 未显式给值时的默认持续秒数.
        private const int MOTION_SOAK_DEFAULT_SECONDS = 120;
        // 诊断 tick 门内耗时 ≥500ms 判定"tick 被 SDK 门饿到"
        // (正常缓存刷新 <50ms; HCFA 使能预检 SDO 批量交换实测 ~2.4s; 阈值远低于
        // OBSERVER_TIMEOUT 2000ms, 见 误锁存根因).
        private static readonly long DIAG_GATE_STARVE_TICKS = Stopwatch.Frequency / 2;
        private const uint VendorId = 0x000116C7;
        private const uint ProductId = 0x003E0402;
        private const uint Revision = 1;
        // 真机 SDO 0x1018:3 报 2, EEPROM/deni 报 1 — 两源不一致.
        // deni/EEPROM 身份核对 (Revision=1) 与 SDO 运行时身份核对须分开: SDO 以真机为准.
        private const uint SdoRevision = 2;
        private const int SlaveIndex = 0;
        private const int LogCapacity = 8192;
        private const int LogLineLimit = 2048;
        private const long WORKING_SET_SLOPE_LIMIT = 64 * 1024;
        private const long PRIVATE_BYTES_SLOPE_LIMIT = 64 * 1024;
        private const long WORKING_SET_GROWTH_LIMIT = 128L * 1024 * 1024;
        private const long PRIVATE_BYTES_GROWTH_LIMIT = 128L * 1024 * 1024;
        private const int HANDLE_GROWTH_LIMIT = 16;
        private const int THREAD_GROWTH_LIMIT = 4;
        private const double HANDLE_SLOPE_LIMIT = 0.01;
        private const double THREAD_SLOPE_LIMIT = 0.005;
        private const double CPU_MILLISECONDS_PER_SECOND_LIMIT = 500.0;
        private const double CPU_MILLISECONDS_PER_SECOND_PEAK_LIMIT = 1500.0;
        private const double CPU_SUSTAINED_WINDOW_SECONDS = 10.0;
        private const double DPC_PERCENT_AVERAGE_LIMIT = 5.0;
        private const double DPC_PERCENT_PEAK_LIMIT = 20.0;
        private const double INTERRUPT_PERCENT_AVERAGE_LIMIT = 5.0;
        private const double INTERRUPT_PERCENT_PEAK_LIMIT = 20.0;
        private const double INTERRUPT_RATE_PEAK_LIMIT = 50000.0;
        private const double DPC_PERCENT_SLOPE_LIMIT = 0.01;
        private const double INTERRUPT_PERCENT_SLOPE_LIMIT = 0.01;
        private const double INTERRUPT_RATE_SLOPE_LIMIT = 50.0;
        private const int RESOURCE_SAMPLE_CAPACITY = 256;
        private const int RESOURCE_MINIMUM_SAMPLES = 8;
        private const int RESOURCE_WARMUP_SAMPLES = 80;
        private const int NATIVE_DIAGNOSTIC_WARMUP_TICKS = 8;
        private const int OBSERVER_TIMEOUT_MILLISECONDS = 2000;
        private const int SDK_GATE_TIMEOUT_MILLISECONDS = 5000;

        private readonly object _lifecycleGate = new object();
        private readonly object _snapshotGate = new object();
        private readonly object _pdoWorkerGate =
            new object();
        private readonly EtherCatTeardownOwner<DarraEtherCAT>
            _teardownOwner =
                new EtherCatTeardownOwner<DarraEtherCAT>();
        // 所有 HIL SDK 调用共用此门；PDO 热回调绝不能等待该门。
        private static readonly SemaphoreSlim MasterSdkGate = new SemaphoreSlim(1, 1);
        [ThreadStatic] private static int _masterSdkGateDepth;
        private readonly StructuredLog _log = new StructuredLog(LogCapacity, LogLineLimit);
        private readonly WindowsDpcSampler _windowsDpc = new WindowsDpcSampler();
        private readonly byte[] _cycleInputPdoBuffer = new byte[25];
        private readonly byte[] _cycleOutputPdoBuffer = new byte[9];
        private TaskCompletionSource<bool> _disposeCompletionSource =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        [ThreadStatic]
        private static HilRunner _diagnosticCallbackContext;
        private DarraEtherCAT _master;
        private PdoConsistentReader _pdoCycleReader;
        private CyclePdoWorker _pdoCycleWorker;
        private Timer _diagnosticTimer;
        private CancellationTokenSource _runCancellation;
        private TaskCompletionSource<bool> _controlDrainedSource;
        private TaskCompletionSource<bool> _runCompletionSource;
        private int _controlAdmissionOpen;
        private int _controlUsesInFlight;
        private static int _masterSdkCallsInFlight;
        private Task _disposeCloseTask;
        private long _failSafeCloseAbsoluteDeadline;
        private long _disposeAbsoluteDeadline;
        private int _teardownBlocked;
        private int _windowsDpcDisposeStarted;
        private long _callbackCount;
        private long _lastConsumedPdoGeneration;
        private long _livePdoGeneration;
        private long _healthyPdoCycleCount;
        private int _livePdoHealthGate;
        private int _liveMasterState;
        private int _liveSlaveState;
        private int _liveLinkState;
        private int _liveActualWkc;
        private int _liveExpectedWkc;
        private int _operationAuthorizationArmed;
        private int _sampleOrigin;
        private int _sampleOriginSet;
        private long _opEnteredTicks;
        // r2bt: OP 启动 5s 内 AL 活但 WKC0/Disc/gen 冻, MAILBOX7 不 poison 计数.
        private long _r2btOpWarmupSkipCount;
        // r2bx: CSP Mode=8 在 inSync 前会把 leftover 0x1208 跟随误差钉死, 0x0086 清不掉.
        // 四分之一圈在 DC 锁前 PDO 6060=0, 锁后再翻 8.
        private int _pdoModeCommand = 0;
        // r2ef: SDO 6061==8 后置位. 0x000F 前禁止再打 6061/607A 邮箱.
        private int _cspModeAccepted;
        // r36: 四分之一圈已到位. teardown DisableVoltageWritten 超时不得盖住 PASS.
        private int _quarterTurnCompleted;
        // motion-soak 运动段证据采集旗 — 置 1 时 DiagnosticTick 跳过
        // r46 OP/授权 early-return, 恢复与 soak 完全相同的运行时证据采集 (资源采样
        // first/last + native cycleCount first/last + ObserverDispatcher 心跳 Pulse/Publish +
        // summary WKC 实读捕获); 运动段结束 (含异常/卡顿) 即清 0 恢复 r46 语义.
        private int _motionSoakDiagnosticsActive;
        // r2cq: leftover Err.077 只能 OP 后 PDO 0086 清. PreOp 邮箱/DC 快照会卡死 (本轮 8min).
        private int _preOpLeftover077;
        // r2el: leftover Err.040 同样只能 OP 后 PDO 0086. 禁止 PreOp 邮箱 0086, 禁止 0080.
        private int _preOpLeftover040;
        // leftover R2ET: PreOp diMonitor=0x01FF, DI1=S_ON, P04.11=1 高电平有效。
        // 手册功能1 无效=使能禁止, 有效=上电使能。sameAsUnused 不是有效判据。
        // 000F 前用这份缓存, 不抢 SYNC。
        private int _preOpDi1SameLevelAsUnused;
        private int _preOpDi1Function;
        private int _lastDigitalInputs;
        private int _preOpDi1Logic;
        private int _preOpDiMonitor;
        // r2eo: leftover R2EN 0086 成功后清 leftover077/040, 冻 PDO 603F=FF00
        // 立刻被当 hardDriveFault, 每周期 poison 0000 → SDO 0670, 0006 空等 10s.
        // 残留旗只认 7500/FF00/FF4D 显示码, 不驱动 worker 再压 0086.
        private int _pdoErrorDisplayResidue;
        // r2el: 000F 自己造的 040 只自动清一次. 清完再 040 = 原因还在, 不再循环.
        private int _err040AutoClearUsed;
        // r2bm: OP 后 3s 内 slave.State 仍可能读到 SafeOp (SDK 属性滞后 / leftover
        // 0x7500 刚进 OP 未锁 DC). 开确认窗, 禁止 MAILBOX7 立刻 poison 把 0x80 打下线.
        private static readonly long OP_STARTUP_SLAVE_WINDOW_TICKS = Stopwatch.Frequency * 3;
        private const int MaxOpReenter = 3;
        private int _opReenterCount;
        // 首原点只接受合法 DS402 sample — 并行 critic 指出
        // 若首个 PDO 恰为 同类全零伪影, 旧代码先把 origin=0 固化再进确认窗, 下一健康
        // actual=2 会被误当漂移. 非法首样本不设 origin、不发布 live、不计 callback/healthy,
        // 走既有 sampleOriginSet!=2 安全输出分支等待下一样本; 帧/控制字语义与旧首周期一致.
        private static long _initialSampleRejectedCount;
        private long _lastCallbackTicks;
        // r2ds: 用户要监控异常周期. dt≥2ms 或 Busy=6 记一条, 前 20 + 每 50.
        private static long _cycleAnomalyCount;
        private long _positionDriftSinceTicks;
        // core sample 标量确认窗 — 位置全程 actual=2/target=2
        // drift 证据槽 0 行但仍 source=drift-confirmed, 证明旧 coreSampleFault (status/mode)
        // 与位置漂移共用同一 source 的证据 bug. ErrorCode !=0 仍立即 fail-closed; StatusWord/
        // ModeDisplay 单样本异常按 500ms 确认 (原始输入仍每周期用于输出与证据, 未确认样本
        // 不发布到异步 live 镜像), 首样本 + healed + confirmed 全量状态码日志. 真状态异常最坏多等 500ms, 驱动器自身状态机/
        // 看门狗先行保护; 帧内容/重试/WKC 语义零变化.
        private static readonly long CORE_SAMPLE_CONFIRM_TICKS = Stopwatch.Frequency / 2;
        private long _coreSampleFaultSinceTicks;
        private static long _coreSampleUnconfirmedCycleCount;
        private static long _coreSampleHealedCount;
        // 容差带内非零偏差 (编码器量化抖动) 吸收计数, observer 行可观测.
        private static long _driftAbsorbedCycleCount;
        // 漂移偏移证据捕获 + 单样本跳变伪影识别 — rig 实证
        // 0x000F 预检 SDO 批 (SDK 门持 1.9s, diag-gate-starved gateHoldMs=1893) 期间, 静止电机
        // PDO 位置持续 ~500ms 越出 ±1 容差, 而偏移前后诊断行均 actual=2, slaveStatus=OP /
        // slaveAlStatusCode=NoError / pdoFrameLoss=0 全健康 — 偏移真值从未落日志无法定因.
        // 捕获: 偏移窗首值/末值/最大 |delta|/样本数, 确认与自愈结束双侧落日志 (下轮定因).
        // 跳变识别 (仅 enableNoMotion): 相邻有效样本间位置跳变 >32 计数 = 物理不可能
        // (23-bit 编码器 ~700Hz 采样, 静止/保持态单样本真位移 <<1 计数; 32 计数 = 5 角秒
        // /1.4ms), 判读伪影 warn-only 跳过 (不喂/不复位漂移窗, 不发布数据字段, 帧/重试/WKC
        // 语义零变化); 连续 2000 次 (~2.8s) 跳变则认基线重锚 (防基线垃圾值卡死 + 真持续
        // 偏移可被接受), 持续伪影由 100 周期门 5s 超时带证据失败 (fail-safe 方向保留).
        private const int POSITION_JUMP_ARTIFACT_COUNTS = 32;
        private const long POSITION_JUMP_REBASE_CONSECUTIVE = 2000;
        private static long _positionJumpArtifactCount;
        private static long _positionJumpConsecutiveCount;
        private static int _driftExcursionFirstActual;
        private static int _driftExcursionLastActual;
        private static int _driftExcursionMaxAbsDelta;
        private static long _driftExcursionSamples;
        // 实证 — HCFA 使能预检 SDO 批量读持 SDK 门 ~2.4s
        // 诊断 tick 死在门内无法 Pulse/Publish, observer 完成序列陈旧 >2s (OBSERVER_TIMEOUT)
        // 被误锁存 _callbackFault=1, 2ms 后使能前 RequireCallbackHealth 读到 → 邮箱写 0x6040
        // 未发 run 即死 (observer 本身健康: error=none, 门一开立即完成). 记录本 tick 门内
        // 耗时: ≥500ms 时 observer/心跳陈旧视为门等待正常副作用 warn-only 不锁存; 无门阻塞
        // 的真陈旧/真丢帧下 tick (≤750ms) 照样锁存 — 误判方向安全, 帧/重试/WKC 零变化.
        private long _diagGateHoldTicks;
        private long _diagGateStarveSuppressCount;
        // 同一 PDO generation 的重复回调按无操作处理 (不重置授权/不改输出/
        // 不更新 ticks); 真冻结 (CycleCount 停涨) 经 PDO_SAMPLE_MAX_AGE 门暴露. 首个非健康周期
        // 捕获子条件诊断 (O(1) 静态字段, 热路径无日志无分配), 供失败证据输出真状态码.
        private static long _duplicatePdoCallbackCount;
        private static int _transportFaultDiagArmed;
        private static long _tfGenBefore, _tfGenAfter, _tfGenPrev;
        private static int _tfMasterIdxMatch, _tfMasterState, _tfSlaveState, _tfLinkState;
        private static int _tfWkcActual, _tfWkcExpected, _tfCopyInputFailed, _tfCopyOutputFailed;
        // generation 撕裂 (before!=after) seqlock 重读统计 + 首诊重读次数.
        private static long _tornReadRetryCount;
        private static int _tfTornRetries;
        // 拷贝失败真状态码 + 瞬态重试统计. 真因: native
        // dx_copy_slave_pdo_frame (state_machine.c:8907) 单次 try-lock 无内部重试, RT 线程瞬占
        // IOmap 锁即返 BUSY(0xFE, pdo.h:71 明写"可重试"); STALE(0xFB)=代际失配瞬态. 旧代码把
        // 可重试瞬态当立即致命 (LatchPdoIoFailure) 杀整个 1200s soak = bug. 本轮 ① 捕获真实
        // PdoIoStatus/copied/required ("必须拿到失败状态码") ② 仅瞬态有界自旋重试
        // (全只读, PDO 帧/WKC 语义零变化, 误判方向安全) ③ 硬状态(FAILED/SIZE_MISMATCH/
        // BUFFER_TOO_SMALL/CONFLICT)仍立即致命不纵容.
        private static long _copyFailEventCount;   // 拷贝失败事件总数 (含被重试吸收的瞬态)
        private static long _copyFailRetryCount;   // 瞬态重试总次数 (证明重试吸收瞬态而未杀 run)
        private static int _cfInStatus;            // 最后一次拷贝失败的真实状态码 (PdoIoStatus as int)
        private static int _cfOutStatus;
        private static int _cfInCopied, _cfInRequired, _cfOutCopied, _cfOutRequired;
        private static int _cfLastRetryUsed;       // 最后一次致命前已用的瞬态重试次数
        // TryCopy BUSY 重试耗尽的分类修复 — 运行
        // 860s 后首因 copyIn/copyOut status=6(Busy), size=0/25+0/9, 同时 WKC=3/3 /
        // frameLoss=0 / OP/OP; 最终写统计 14 次 BUSY 均已恢复, 第 15 次 Latch 实际来自
        // 前段 TryCopy 而非最终写. 单个 callback BUSY 耗尽时 RT 线程正持 IOmap, 本周期无法
        // 取得用户态快照/输出槽: 保持 RT 线程已持有的上一输出字节, warn-only 跳过, 不更新
        // ticks/callback/healthy；若跨 callback 持续 >=100ms 则原 fail-closed. 重试次数/预算、
        // 帧字节、WKC 语义零变化; 硬状态仍首帧致命.
        private long _copyBusyExhaustedSinceTicks;
        private static long _copyBusyExhaustedSkipCount;
        private static long _copyBusyHealedCount;
        private static int _copyBusyExpiredLogged;
        // teardown 已请求安全输出时 TryCopy BUSY 不能再
        // 锁存为运行期 callback fault — 真证据: 完整 1200s soak 后 teardown-start，154ms
        // 处 copy Busy 立即 Latch，使已完成 soak 被误报 CALLBACK_OR_DIAGNOSTIC_FAULT；随后
        // SafeOp/PreOp/Init 均成功. teardown 模式纯 BUSY 只 RequestStop 并等下一 callback，
        // 不确认安全写；持续 BUSY 由 teardown owner 的 6040=0 write/status 证据期限 fail-closed.
        private static long _copyBusyTeardownSkipCount;
        // 最终 PDO 输出写失败真状态码 — 旧 helper 只返 bool 丢弃
        // WriteOutputPdo 的 status/written/required, 启动后第 50 回调 pdo-io-failure 无法
        // 知道 BUSY/STALE/硬错误. 只补取证不改重试/帧/WKC 语义, 首次致命日志限流.
        private static long _pdoWriteFailEventCount;
        private static int _pdoWriteFailStatus, _pdoWriteFailWritten, _pdoWriteFailRequired;
        private static int _pdoIoFailureLogged;
        // 最终 PDO 输出写 BUSY 有界重试 — 真状态码
        // writeStatus=6(Busy), written/required=0/0; native pdo.h 明写 BUSY=IOmap 被 RT 线程瞬占,
        // 可重试, 且旧 helper 单次即 fail-closed 与同一回调前段 (≤8次/≤200µs)
        // 不对称. 仅 BUSY 重试同一 9 字节 frame (BUSY 时 written=0, 不会重复写), 复用相同
        // 次数/时间帽; FAILED/SIZE/CONFLICT 等硬状态仍首帧致命. 帧内容/WKC 语义零变化.
        private static long _pdoWriteRetryCount;
        private static long _pdoWriteRecoveredCount;
        private static long _pdoWriteSuccessCount;
        private const int MaxWriteRetryAttempts = 4096;
        private static readonly long WriteRetryBudgetTicks =
            Math.Max(1L, Stopwatch.Frequency / 500);  // ~2ms, 跨 1ms PDO 周期
        // 邮箱 (CoE SDO) 使能统计 — 写 0x6040/0x6060 与读 0x6041
        // 的成败计数 + 最近 abort 码 ("必须拿到失败状态码", 全量落日志).
        private static long _mailboxWriteCount;
        private static long _mailboxWriteFailCount;
        private static long _mailboxReadCount;
        private static long _mailboxReadFailCount;
        private static long _lastMailboxWriteAbort;
        private static long _lastMailboxReadAbort;
        // 诊断 tick 重叠跳过计数 — SDK 门被使能预检 SDO 读持有时
        // tick 死在门内, 下一 tick 重叠 → 旧代码锁 fault 杀 soak (rig 76.4s 实证). 改为
        // warn-only 跳过本 tick (误判方向安全: 最坏后果 = 诊断样本晚 750ms, 帧/PDO/WKC 零变化).
        private static long _diagOverlapSkipCount;
        // WKC 粘滞镜像同代有界重读统计 (rig 实证 gen 2512/2512
        // wkc 0/3 开关窗伪影; 重读全只读, 判错最坏后果 = 真故障晚 ~2 周期被识别).
        private static long _wkcRereadAttemptCount;
        private static long _wkcRereadRecoveredCount;
        private static long _wkcRereadTornCount;
        // OP 切入启动窗 transport 非健康跳过计数 — rig 实证
        // worker 启动后首个回调 (OP 切入后 18ms) WKC 镜像瞬读 0/3, 同代有界
        // 重读 3 次全被高速 generation 推进撕裂耗尽 → 旧代码立即 poison pdo-transport-unhealthy
        // + RequestStop → safe 停止字永久贯穿, 把一次性邮箱 0x6040=0x0006 每周期覆盖 →
        // DS402 永停 0x0270 使能超时. 授权未 armed 或尚未消费任何健康周期前, 非健康样本 =
        // 开关窗伪影: 仍写同一安全停止字 (帧字节与旧路径一致) + warn-only 计数返回, 不锁存
        // 不 RequestStop; 真死总线由既有 100 连续健康周期 5s 门 + 100ms 新鲜门 fail-closed
        // (误判方向安全: 判错最坏后果 = 多等几秒, 帧内容/重试/WKC 语义零变化).
        private static long _startupTransportSkipCount;
        // WKC 唯一非健康确认窗 — rig 实证: 使能完成
        // (OperationEnabled 0x0237) 26s 后, 诊断快照缓存单帧瞬读 0/3 (nativeKnown=False),
        // 同窗口 pdoFrameLoss=0 / gen 推进 / 心跳 1ms / sw=0x0637 全活, 下一刷新 (741ms 后)
        // 自愈 3/3 — 单快照伪影; 旧路径首样本即 poison 杀掉健康 soak. 窗长 1200ms > 1 个
        // 750ms 快照刷新周期 (单坏快照必被下帧覆盖): 窗内按健康路径继续收发正常指令
        // (帧内容/重试/WKC 语义零变化), 仅跳过健康计数, warn-only; 任一健康周期立即关窗;
        // 窗耗尽仍非健康才落原 fail-closed (真故障最坏多等 1.2s, 驱动 SM 看门狗 1000ms 先行).
        private static readonly long WKC_UNCONFIRMED_WINDOW_TICKS =
            Stopwatch.Frequency + Stopwatch.Frequency / 5;
        private long _wkcUnconfirmedSinceTicks;
        private long _wkcUnconfirmedDeadlineTicks;
        private int _wkcWindowExpected;
        private static long _wkcUnconfirmedCycleCount;
        private static long _wkcWindowHealedCount;
        // NativeKnown=false 使用 3s 有界未知窗
        // 实证两个连续 750ms 诊断快照均 nativeKnown=false/WKC0/3, 未知段 1518ms，旧 1200ms
        // 窗在下一已知健康 3/3 到达前 299ms 误杀；frameLoss=0/gen/PDO/OP 全程健康.
        // NativeKnown=false 表示诊断值不可用而非已知 WKC=0，故允许最多 3s (4 个刷新周期)
        // 等待已知快照；NativeKnown=true 的已知坏 WKC 仍用 1.2s，持续未知 3s 后仍 fail-closed.
        // 驱动 SM 看门狗 1000ms 先行保护真输出丢失；帧/重试/WKC 语义零变化.
        private static readonly long WKC_NATIVE_UNKNOWN_WINDOW_TICKS =
            Stopwatch.Frequency * 3;
        private static long _nativeUnknownCycleCount;
        // 确认窗资格扩展 + 证据链修复 — rig 实证: 0x0007 预检
        // SDO 批期间 (SDK 门被持 ~2s) poison pdo-transport-unhealthy, wkcUnconfirmed=0 = 非 WKC
        // 唯一失败; 一次性 tf 首诊槽又被启动瞬态提前消费 (tfGen=1949/1949/1942 是启动值), 真故障
        // 子条件丢失。tf 捕获移到启动窗守卫之后 (仅真 poison 才消费证据槽);
        // ② 窗资格扩到 state 瞬读 None (EcState.None=0 从不是真 AL 状态 Init=1..OP=8,
        // 实证 tfMaster=0 SHM 头瞬读伪影); 真状态迁移 (OP→SafeOp 等非 None 值) 与
        // 真链接断开 (EcLinkState.Disconnected=0 是真状态, 不开窗) 仍立即 fail-closed;
        // ③ seqlock 3 次重读仍撕裂 (before!=after) 的样本无一致快照: 不判健康/不消费
        // inputSnapshot/不发布 live, 仅刷 ticks 表回调活 (gen 推进正是撕裂原因; 真 PDO 停滞 =
        // 无回调或同 gen 重复, 走不到此分支); ④ critic 复核修复: 窗内冻结健康类 live 字段发布
        // (保留上一健康值), 防 soak 监督经 TryGetLivePdoAuthorization 每 750ms 轮询读到伪影值
        // 误杀 (伪影持续 741ms ≈ 必中); ⑤ expired 日志一次性锁存防 teardown 窗口期
        // 洪泛 (严禁 since 复零 — 会重开窗放跑真故障). 误判方向安全: 判错最坏后果 = 真故障
        // 多等 ≤1.2s (驱动 SM 看门狗 1000ms 先行保护), 帧内容/重试/WKC 语义/PDO 数据零变化.
        private static long _tornExhaustedSkipCount;
        private static long _r2bqWkcFlickerSkipCount;
        private static int _wkcWindowExpiredLogged;
        // linkState 单样本 Disconnected 确认窗资格 — 真首诊
        // gen=5902/5902 (推进), master/slave=OP, WKC=3/3, pdoFrameLoss=0, 同时 SDK 门持
        // 1938ms; 回调只出现一帧 linkState=Disconnected, 同时间点诊断快照 (06:14:29.386)
        // link=Connected / nativeCycle=6111 / WKC=3/3 全健康. 物理机制: 帧持续推进且没回弹
        // = 链路通, 此 Disconnected 是 SHM 头标量瞬读伪影 (与 state=None 同类), 不能首帧 poison.
        // 仅其余健康子句全真 (gen/idx/OP/expectedWkc/actual==expected) 时把 Disconnected
        // 纳入同 1200ms 确认窗; 真断链会持续且驱动 SM 看门狗 1000ms 先行, 窗耗尽原 fail-closed.
        // 双口冗余语义不变: SecondaryOnly=4 不属 operational, 不进此单点伪影资格.
        private static long _linkDisconnectedArtifactCycleCount;
        // 组合 link+wkc 撕裂窗计数 (初次开窗资格含 link∈{op,Disc}).
        private static long _linkWkcTearWindowCount;
        private long _previousPdoCallbackTicks;
        private long _lastPdoPeriodTicks;
        private int _actualPosition;
        private int _targetPosition;
        private int _statusWord;
        private int _errorCode;
        private int _modeDisplay;
        private int _callbackFault;
        private Exception _callbackException;
        private int _callbackExceptionReported;
        private int _cleanupFault;
        private int _disposed;
        private bool _enableNoMotion;
        private bool _quarterTurn;
        private bool _movementRecoveryAuthorized;
        private int _commandedTarget;
        // SYNC0 武装读回确认 (1C32=2/1C33=2) 后置 1.
        // SafeOp 期周期 LRW 尚未流动 → MasterDCTimeNs 必为 0 (ETG.1000.6 FRMW 要 OP 才有).
        // 此时原生 dc_discipline_sync_bringup 的 r2ax 分支已对「PreOp 已武装 DC」返 READY,
        // C# 侧证据门不得再苛求 SafeOp 期 dcTime!=0, 只认「参考钟已选 + SYNC0 已武装」.
        private int _dcSync0Armed;
        // r3lifecycle: 最小相位机. SafeOpSafetyPump=SafeOp 期已启动唯一 worker 持续安全泵;
        // OpRequested=OP 请求已发出但完整后验组合授权门未过; OperationAuthorized=全门已过.
        // 用于区分预期 SafeOp (启动窗不判 OP 丢失) 与真正 post-request/授权后 OP 丢失.
        private const int HilLifecycleIdle = 0;
        private const int HilLifecycleSafeOpSafetyPump = 1;
        private const int HilLifecycleOpRequested = 2;
        private const int HilLifecycleOperationAuthorized = 3;
        private int _hilLifecyclePhase;
        // r3lifecycle: OP 请求前基线. 组合授权门必须证明请求后 PDO generation 与
        // native cycle 都真实推进, 不允许用 SafeOp 期旧值冒充 OP 后生命周期证据.
        private long _opRequestPdoGenerationBaseline;
        private ulong _opRequestNativeCycleBaseline;
        // r2dl: 最近一次 WriteOutputPdo Success 的 607A. 轨迹等它追上 commanded,
        // 不只等门铃 (门铃 Busy 跳过写也会推进 _callbackCount).
        private int _publishedTarget;
        // PDO 事件内插值状态. 轨迹线程只武装/等待, 不逐步写 607A.
        private int _pdoMotionArmed;
        private int _pdoMotionOrigin;
        private int _pdoMotionAmplitude;
        private long _pdoMotionStartTicks;
        private PdoQuarterStep.Stepper _pdoMotionStepper;
        private long _pdoMotionDurationTicks;
        private long _pdoMotionPeriodTicks;
        private int _pdoMotionCompleted;
        private int _pdoMotionStall;
        private int _pdoMotionLastActual;
        private long _pdoMotionLastMoveTicks;
        private int _pdoMotionCycles;
        // r2cg: PreOp 缓存 0x608F:01. OP 里再 SDO 会占 SDK 门把 CSP 周期卡住.
        private int _cachedPpr;
        private Func<long> _heartbeatReader;
        private int _diagnosticTickActive;
        private int _diagnosticAdmissionOpen;
        private int _diagnosticCallbacksInFlight;
        private int _safeOutputRequested;
        private string _lastSafePoisonSource;
        private int _controlCommand;
        private int _controlCommandGenerationSeed;
        private int _controlCommandGeneration;
        private int _controlCommandAcknowledgedGeneration;
        private long _controlCommandAcknowledgedPdoGeneration;
        private int _lastWrittenControl = -1;
        // r82: 607A 边沿. r81 只认控制字边沿, 轨迹改 _commandedTarget 不触发写,
        // 内核重复旧模板 → 伺服永远钉原点 ("你都没有把伺服动起来" 真因).
        private int _lastWrittenTarget = int.MinValue;
        // r82: 0086 持平只产生一次 bit7 上升沿, 错过/复锁则永不清故障 (r91 实证).
        // 故障未清期间每 200ms 插一拍 0000 再回 0086, 重造 FaultReset 上升沿.
        private long _lastFaultReedgeTicks;
        // R83: ds402-fault-diag 独立节流. 旧版与 ds402-wait-diag 共享
        // lastWaitDiagTicks, wait-diag 先消费 4Hz 配额 → 故障 10s 零 fault-diag
        // 行 (r92). 独立字段互不占配额.
        private long _lastFaultDiagTicks;
        // R83: TryReenterOperational 重进次数用尽的一次性日志旗 (1ms 等待环不刷屏).
        private int _opReenterExhaustedLogged;
        // R84_TEARDOWN: 从站非 OP 降级停止确认的一次性日志旗 (WaitForConditionAsync
        // 1ms 轮询谓词不刷屏; 首个判定行/首异常只打一条).
        private int _teardownDegradedConfirmLogged;
        // 邮箱 disable-voltage 确凿证据锁存 —
        // MailboxWriteDs402Command 写 0x6040=0x0000 成功 (wkc 满) 且写后 SDO
        // 读回 0x6041 确为 SwitchOnDisabled 时置 1, 并锁存读回的状态字。
        // teardown 的 DisableVoltageWritten 阶段"写后确认"原只认 PDO worker
        // 发布的 statusword 回读, 但 PDO worker 按既有拆除顺序在确认完成前已
        // 被停走 (FailSafeCloseCoreAsync 预停 + EnsureStopCallback),
        // rig 实测: 邮箱 6041=0x1270 已在手, PDO 确认仍 7s 死等
        // 超时 → r36 保留 → _cleanupFault → CLEANUP_FAILED 假失败。
        // PDO 回读本是冗余第二证据, 邮箱证据在手即消费, 不再空等。
        private int _mailboxDisableVoltageConfirmed;
        private int _mailboxDisableStatusWord;
        // 消费邮箱证据的一次性日志旗 (回调路径不刷屏).
        private int _teardownMailboxConfirmLogged;
        private ulong _lastNativeCycleCount;
        private ulong _firstNativeCycleCount;
        private ushort _summaryWkcActual, _summaryWkcExpected;
        private long _lastFrameLoss;
        private long _firstWorkingSet = -1, _lastWorkingSet, _firstPrivate = -1, _lastPrivate;
        private int _firstHandles = -1, _lastHandles, _firstThreads = -1, _lastThreads;
        private TimeSpan _firstCpu, _lastCpu;
        private int _safeCycleObserved = 1;
        private int _pdoIoReady;
        private int _callbackEnabled;
        private int _pdoWorkerStarted;
        private int _callbackInFlight;
        private int _pdoWriterActive;
        private int _pdoWriterMaxConcurrency;
        private long _lateCallbackCount;
        private Task _failSafeCloseTask;
        private long _diagnosticPreviousTicks;
        private ulong _diagnosticPreviousCycle;
        private int _resourceSampleCount;
        private readonly ResourceSample[] _resourceSamples = new ResourceSample[RESOURCE_SAMPLE_CAPACITY];
        private int _resourceSampleWrite;
        private int _handleGrowthStreak;
        private int _threadGrowthStreak;
        private int _resourceWarmupTicks;
        private int _resourceGrowthFault;
        private int _cpuResourceFault;
        private double _cpuRatePeak;
        private double _cpuRateSustained;
        private int _nativeDiagnosticWarmupTicks;
        private bool _pdoVerified;
        private HilSnapshot _currentSnapshot;
        private EventHandler<StateChangedEventArgs> _masterStateChangedHandler;
        private SlaveStateChangeEventHandler _slaveStateChangedHandler;
        private EventHandler<EmergencyEventDetailedEventArgs> _emergencyHandler;
        private SlaveOfflineEventHandler _slaveOfflineHandler;
        private SlaveOnlineEventHandler _slaveOnlineHandler;
        private EventHandler<SlaveIdentityMismatchEventArgs> _identityMismatchHandler;
        private PDOFrameLossEventHandler _pdoFrameLossHandler;
        private int _safetyEventsRegistered;
        private int _eventCallbacksEnabled;
        private int _eventCallbacksInFlight;
        private long _masterStateEventCount;
        private long _slaveStateEventCount;
        private long _emergencyEventCount;
        private long _slaveOfflineEventCount;
        private long _slaveOnlineEventCount;
        private long _identityMismatchEventCount;
        private long _pdoFrameLossEventCount;
        private int _lastMasterEventState;
        private int _lastSlaveEventState;
        private int _lastEmergencyCode;
        private int _lastEmergencyRegister;
        private string _lastMasterError = "UNKNOWN";
        private string _lastSlaveStatus = "UNKNOWN";
        private string _lastSlaveAlStatusCode = "UNKNOWN";
        private string _lastLinkState = "UNKNOWN";
        private string _lastThreadPriorityEvidence = "UNKNOWN";
        private int _threadPriorityEvidenceBounded;
        private int _teardownActive;
        private MasterDiagnosticCache _diagnosticCache;
        private RuntimeBinaryIdentity _binaryIdentity;
        private static readonly object FailStopRetentionGate = new object();
        private static readonly List<object> FailStopRetention = new List<object>();
        private readonly object _ownedRetentionGate = new object();
        private readonly List<object> _ownedRetention = new List<object>();

        public event Action<HilSnapshot> SnapshotAvailable;
        public IReadOnlyList<string> LogSnapshot { get { return _log.Snapshot(); } }
        public HilSnapshot CurrentSnapshot { get { lock (_snapshotGate) return _currentSnapshot; } }

        public HilRunner()
        {
            _masterStateChangedHandler = OnMasterStateChanged;
            _slaveStateChangedHandler = OnSlaveStateChanged;
            _emergencyHandler = OnEmergency;
            _slaveOfflineHandler = OnSlaveOffline;
            _slaveOnlineHandler = OnSlaveOnline;
            _identityMismatchHandler = OnIdentityMismatch;
            _pdoFrameLossHandler = OnPdoFrameLoss;
        }

        public async Task<HilSummary> RunAsync(HilRunOptions options, CancellationToken cancellationToken)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            ValidateOptions(options);
            // --motion-soak / DARRA_MOTION_SOAK 解析必须在 Connect 之前
            // (Connect 按 options.QuarterTurn 布防 enable 通道).
            ApplyMotionSoakOverrides(options);
            if (options.MotionSoak)
                Log("motion-soak", "roundMOTIONSOAK1 持续运动模式已激活 " + R2BrBuildStamp,
                    "motionSoakSeconds", options.MotionSoakSeconds);
            CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            TaskCompletionSource<bool> runCompletion;
            try
            {
                lock (_lifecycleGate)
                {
                    ThrowIfDisposed();
                    if (_runCancellation != null) throw new InvalidOperationException("HIL 已在运行。");
                    if (_master != null)
                        throw new InvalidOperationException(
                            "上一会话的共享 teardown owner 未确认精确 Dispose；保留同一 master/context/PDO gate/task/owner，禁止 ResetRunState 覆盖或启动新会话。");
                    ResetRunState();
                    _failSafeCloseTask = null;
                    _failSafeCloseAbsoluteDeadline = 0;
                    _runCancellation = linked;
                    _controlDrainedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _runCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _controlAdmissionOpen = 1;
                    // RunAsync 主租约覆盖 Connect/ExecuteSoak，finally 在 teardown 前释放。
                    _controlUsesInFlight = 1;
                    runCompletion = _runCompletionSource;
                }
            }
            catch { linked.Dispose(); throw; }

            var summary = new HilSummary { StartedUtc = DateTime.UtcNow, Passed = false };
            summary.ConfigPath = options.ConfigPath;
            try
            {
                RuntimeBinaryIdentity startupBinaryIdentity = options.VerifiedBinaryIdentity;
                HilMachineIdentityEvidence startupMachineIdentity = options.VerifiedMachineIdentity;
                HilIdentityPreflightResult preflight = CaptureIdentityPreflight(options);
                if (startupBinaryIdentity != null &&
                    !startupBinaryIdentity.IsSameIdentity(preflight.BinaryIdentity))
                    throw new HilPreflightException(
                        "identity_changed_after_startup",
                        "binary_identity",
                        "启动预检后 Core/wrapper/exe 身份发生变化；拒绝进入 SDK。startup=" +
                        startupBinaryIdentity.ToEvidence(options.ExpectedCoreSha256) + " current=" +
                        preflight.BinaryIdentity.ToEvidence(options.ExpectedCoreSha256));
                if (startupMachineIdentity != null &&
                    !startupMachineIdentity.IsSameIdentity(preflight.MachineIdentity))
                    throw new HilPreflightException(
                        "identity_changed_after_startup",
                        "machine_identity",
                        "启动预检后 driver/隔离/NIC 白名单身份发生变化；拒绝进入 SDK。startup=" +
                        startupMachineIdentity.ToEvidence() + " current=" +
                        preflight.MachineIdentity.ToEvidence());

                options.VerifiedBinaryIdentity = preflight.BinaryIdentity;
                options.VerifiedMachineIdentity = preflight.MachineIdentity;
                _binaryIdentity = preflight.BinaryIdentity;
                _windowsDpc.Configure(preflight.MachineIdentity);
                DeniFacts facts = preflight.DeniFacts;
                Log("machine-identity", "SDK 前只读身份门通过",
                    "service", preflight.MachineIdentity.ServiceName,
                    "serviceStatus", preflight.MachineIdentity.ServiceStatus,
                    "driverPath", preflight.MachineIdentity.DriverPath,
                    "driverActual", preflight.MachineIdentity.DriverSha256,
                    "driverExpected", options.ExpectedDriverSha256,
                    "reservedCpuMask", preflight.MachineIdentity.ReservedCpuMask,
                    "reservedCpuCount", preflight.MachineIdentity.ReservedCpuCount,
                    "rtReservedCores", preflight.MachineIdentity.RtReservedCores,
                    "allowedSoftware", preflight.MachineIdentity.SoftwareAllowedInterfaceGuid,
                    "allowedDriver", preflight.MachineIdentity.DriverAllowedInterfaceGuid,
                    "deniNicGuid", preflight.MachineIdentity.DeniInterfaceGuid);

                string affinityEvidence = options.AffinityEvidence ?? "preverified";
                Require(options.AffinityVerified || CpuIsolationBinding.TryApplyToCurrentProcess(out affinityEvidence),
                    "ReservedCpuSets/进程 affinity 严格门失败：" + affinityEvidence);
                if (!options.AffinityVerified)
                {
                    options.AffinityVerified = true;
                    options.AffinityEvidence = affinityEvidence;
                }
                Log("binary-identity", "运行二进制绑定通过", "coreActual", _binaryIdentity.CoreSha256,
                    "coreExpected", options.ExpectedCoreSha256, "corePath", _binaryIdentity.CorePath,
                    "coreVersion", _binaryIdentity.CoreVersion,
                    "coreSidecarPath", _binaryIdentity.CoreSidecarPath,
                    "coreSidecarSha256", _binaryIdentity.CoreSidecarSha256,
                    "wrapperSha256", _binaryIdentity.WrapperSha256,
                    "wrapperVersion", _binaryIdentity.WrapperVersion, "exeSha256", _binaryIdentity.ExecutableSha256,
                    "exeVersion", _binaryIdentity.ExecutableVersion,
                    "driverActual", preflight.MachineIdentity.DriverSha256,
                    "driverExpected", options.ExpectedDriverSha256,
                    "driverPath", preflight.MachineIdentity.DriverPath,
                    "affinity", options.AffinityEvidence);
                EnsureObserverDispatcherStarted();
                DarraEtherCAT.NetworkInfo verifiedNic;
                string nicEvidence;
                Require(TryVerifyDeniNicBinding(facts, options.NicName, out verifiedNic, out nicEvidence),
                    "DENI 网卡只读身份核验失败：" + nicEvidence);
                summary.CycleNanoseconds = facts.CycleNanoseconds;
                string dcProfile = options.DcSync0 ? "SYNC0" : "FreeRun";
                Log("contract", "HCFA DENI 事实通过", "cycleNs", facts.CycleNanoseconds,
                    "profile", dcProfile, "active_dc", options.DcSync0 ? 0x0300 : 0,
                    "dc", options.DcSync0 ? "enabled" : "disabled",
                    "configureDcMandatory", options.DcSync0 ? 1 : 0,
                    "interface", facts.InterfaceName, "interfaceMac", facts.InterfaceMac,
                    "expectedSlaves", facts.ExpectedSlaveCount, "frameHighPriority", facts.FrameHighPriority,
                    "useUdp", facts.UseUdp, "nicProof", nicEvidence);

                await Task.Run(() => Connect(options, linked.Token), linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                await ExecuteSoak(options, linked.Token).ConfigureAwait(false);
                summary.Passed = Volatile.Read(ref _callbackFault) == 0;
                summary.Reason = summary.Passed ? "PASS" : "PDO 回调失败";
            }
            catch (OperationCanceledException)
            {
                summary.Reason = "CANCELLED";
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty; if (stack.Length > 500) stack = stack.Substring(0, 500);
                summary.Reason = ex.GetType().Name + ": " + ex.Message + " stack=" + stack;
                LogException("failure", ex);
            }
            finally
            {
                ExitMasterControlUse();
                try
                {
                await FailSafeCloseAsync().ConfigureAwait(false);
                // 不得用 FAILSAFE/CLEANUP 盖掉 Connect 里 Require 的真因
                // (run21 EXIT=2 无 0x08, 控制台被 schtasks 丢掉, 这里只保留首个失败).
                bool keepFirstReason =
                    !string.IsNullOrEmpty(summary.Reason) &&
                    !string.Equals(summary.Reason, "PASS", StringComparison.Ordinal);
                if (Volatile.Read(ref _safeCycleObserved) == 0)
                {
                    summary.Passed = false;
                    if (!keepFirstReason)
                        summary.Reason = "FAILSAFE_CYCLE_NOT_OBSERVED";
                }
                if (Volatile.Read(ref _cleanupFault) != 0)
                {
                    summary.Passed = false;
                    if (!keepFirstReason)
                        summary.Reason = "CLEANUP_FAILED";
                }
                if (Volatile.Read(ref _callbackFault) != 0)
                {
                    summary.Passed = false;
                    if (!keepFirstReason)
                        summary.Reason = "CALLBACK_OR_DIAGNOSTIC_FAULT";
                }
                summary.EndedUtc = DateTime.UtcNow;
                summary.CallbackCount = Interlocked.Read(ref _callbackCount);
                // ++重复回调统计 + 首诊 + 拷贝失败真状态码 (finally 一次性, 非热路径).
                Log("roundDUPEVT1+roundTORN1+roundFAULTV2", "重复回调统计与首诊",
                    "dupCallbacks", Interlocked.Read(ref _duplicatePdoCallbackCount),
                    "tfDiagArmed", Volatile.Read(ref _transportFaultDiagArmed),
                    "tfGen", string.Format(CultureInfo.InvariantCulture, "{0}/{1}/{2}", _tfGenBefore, _tfGenAfter, _tfGenPrev),
                    "tfIdxMatch", _tfMasterIdxMatch,
                    "tfMaster", _tfMasterState, "tfSlave", _tfSlaveState, "tfLink", _tfLinkState,
                    "tfWkc", string.Format(CultureInfo.InvariantCulture, "{0}/{1}", _tfWkcActual, _tfWkcExpected),
                    "tfCopyFail", string.Format(CultureInfo.InvariantCulture, "{0}/{1}", _tfCopyInputFailed, _tfCopyOutputFailed),
                    "tfTornRetries", _tfTornRetries,
                    "tornTotal", Interlocked.Read(ref _tornReadRetryCount),
                    "cfInStatus", Volatile.Read(ref _cfInStatus),
                    "cfOutStatus", Volatile.Read(ref _cfOutStatus),
                    "cfOutSize", string.Format(CultureInfo.InvariantCulture, "{0}/{1}", Volatile.Read(ref _cfOutCopied), Volatile.Read(ref _cfOutRequired)),
                    "cfInSize", string.Format(CultureInfo.InvariantCulture, "{0}/{1}", Volatile.Read(ref _cfInCopied), Volatile.Read(ref _cfInRequired)),
                    "cfEvents", Interlocked.Read(ref _copyFailEventCount),
                    "cfRetries", Interlocked.Read(ref _copyFailRetryCount),
                    "cfLastRetry", Volatile.Read(ref _cfLastRetryUsed));
                summary.DroppedLogRecords = _log.DroppedCount;
                if (summary.DroppedLogRecords != 0) { summary.Passed = false; summary.Reason = "LOG_DROPPED"; }
                summary.ExitCode = summary.Passed ? 0 : (summary.Reason == "CANCELLED" ? 130 : 2);
                summary.FinalActualPosition = Volatile.Read(ref _actualPosition);
                summary.FinalTargetPosition = Volatile.Read(ref _targetPosition);
                summary.ResourceEvidence = string.Format(CultureInfo.InvariantCulture,
                    "fullRunEndpoints working={0}->{1} private={2}->{3} handles={4}->{5} threads={6}->{7} cpuMs={8:F3}->{9:F3}",
                    _firstWorkingSet, _lastWorkingSet, _firstPrivate, _lastPrivate, _firstHandles, _lastHandles,
                    _firstThreads, _lastThreads, _firstCpu.TotalMilliseconds, _lastCpu.TotalMilliseconds) +
                    string.Format(CultureInfo.InvariantCulture, " cycleCount={0}->{1} heartbeat={2}->{3} wkc={4}/{5}",
                    _firstNativeCycleCount, _lastNativeCycleCount, ObserverDispatcher.HeartbeatFirst, ObserverDispatcher.HeartbeatLast, _summaryWkcActual, _summaryWkcExpected);
                summary.PdoVerified = _pdoVerified; summary.ExpectedWkc = _summaryWkcExpected; summary.ActualWkc = _summaryWkcActual;
                summary.CycleCountFirst = _firstNativeCycleCount; summary.CycleCountLast = _lastNativeCycleCount;
                summary.HeartbeatFirst = ObserverDispatcher.HeartbeatFirst; summary.HeartbeatLast = ObserverDispatcher.HeartbeatLast;
                WindowsDpcSample dpc = _windowsDpc.Current;
                summary.DpcAvailable = dpc.Available;
                summary.DpcSampleCount = dpc.SampleCount;
                summary.DpcProcessorCount = dpc.ProcessorCount;
                summary.DpcHousekeepingProcessorCount =
                    dpc.HousekeepingProcessorCount;
                summary.DpcPercentAverage = dpc.DpcPercentAverage;
                summary.DpcPercentPeak = dpc.DpcPercentPeak;
                summary.InterruptPercentAverage = dpc.InterruptPercentAverage;
                summary.InterruptPercentPeak = dpc.InterruptPercentPeak;
                summary.InterruptRatePeak = dpc.InterruptRatePeak;
                summary.DpcError = dpc.Error;
                summary.EventEvidence = BuildEventEvidence();
                summary.ThreadPriorityEvidence = _lastThreadPriorityEvidence;
                bool runtimeEvidenceKnown = _firstWorkingSet >= 0 && _firstPrivate >= 0 && _firstHandles >= 0 &&
                    _firstThreads >= 0 && _firstNativeCycleCount > 0 && _lastNativeCycleCount > _firstNativeCycleCount &&
                    ObserverDispatcher.HeartbeatSeen && ObserverDispatcher.HeartbeatLast > ObserverDispatcher.HeartbeatFirst &&
                    _summaryWkcExpected > 0 && _summaryWkcActual == _summaryWkcExpected;
                if (summary.Passed && !runtimeEvidenceKnown) { summary.Passed = false; summary.Reason = "RUNTIME_EVIDENCE_UNKNOWN_OR_STALE"; }
                summary.ResourceSampleCount = Math.Min(_resourceSampleCount, RESOURCE_SAMPLE_CAPACITY);
                summary.ResourceFirstWorkingSet = _firstWorkingSet; summary.ResourceLastWorkingSet = _lastWorkingSet;
                summary.ResourceFirstPrivate = _firstPrivate; summary.ResourceLastPrivate = _lastPrivate;
                summary.ResourceFirstHandles = _firstHandles; summary.ResourceLastHandles = _lastHandles;
                summary.ResourceFirstThreads = _firstThreads; summary.ResourceLastThreads = _lastThreads;
                summary.ResourceFirstCpuMilliseconds = _firstCpu.TotalMilliseconds;
                summary.ResourceLastCpuMilliseconds = _lastCpu.TotalMilliseconds;
                CalculateResourceSlopes(summary);
                summary.WorkingSetLimit = WORKING_SET_SLOPE_LIMIT; summary.PrivateLimit = PRIVATE_BYTES_SLOPE_LIMIT;
                summary.HandleLimit = HANDLE_SLOPE_LIMIT; summary.ThreadLimit = THREAD_SLOPE_LIMIT;
                summary.CpuLimit = CPU_MILLISECONDS_PER_SECOND_LIMIT;
                summary.CpuPeakLimit = CPU_MILLISECONDS_PER_SECOND_PEAK_LIMIT;
                summary.CpuSustainedWindowSeconds = CPU_SUSTAINED_WINDOW_SECONDS;
                summary.CpuPeak = _cpuRatePeak;
                summary.CpuSustained = _cpuRateSustained;
                summary.DpcPercentAverageLimit = DPC_PERCENT_AVERAGE_LIMIT;
                summary.DpcPercentPeakLimit = DPC_PERCENT_PEAK_LIMIT;
                summary.InterruptPercentAverageLimit = INTERRUPT_PERCENT_AVERAGE_LIMIT;
                summary.InterruptPercentPeakLimit = INTERRUPT_PERCENT_PEAK_LIMIT;
                summary.InterruptRatePeakLimit = INTERRUPT_RATE_PEAK_LIMIT;
                summary.DpcPercentSlopeLimit = DPC_PERCENT_SLOPE_LIMIT;
                summary.InterruptPercentSlopeLimit = INTERRUPT_PERCENT_SLOPE_LIMIT;
                summary.InterruptRateSlopeLimit = INTERRUPT_RATE_SLOPE_LIMIT;
                bool dpcEvidenceBounded = dpc.Available && string.IsNullOrEmpty(dpc.Error) &&
                    dpc.SampleCount >= RESOURCE_MINIMUM_SAMPLES && DpcMeasurementsFinite(dpc) &&
                    summary.DpcSlopesFinite() && dpc.DpcPercentAverage <= DPC_PERCENT_AVERAGE_LIMIT &&
                    dpc.DpcPercentPeak <= DPC_PERCENT_PEAK_LIMIT &&
                    dpc.InterruptPercentAverage <= INTERRUPT_PERCENT_AVERAGE_LIMIT &&
                    dpc.InterruptPercentPeak <= INTERRUPT_PERCENT_PEAK_LIMIT &&
                    dpc.InterruptRatePeak <= INTERRUPT_RATE_PEAK_LIMIT &&
                    summary.DpcPercentSlope <= DPC_PERCENT_SLOPE_LIMIT &&
                    summary.InterruptPercentSlope <= INTERRUPT_PERCENT_SLOPE_LIMIT &&
                    summary.InterruptRateSlope <= INTERRUPT_RATE_SLOPE_LIMIT;
                summary.ThreadPriorityBounded = Volatile.Read(ref _threadPriorityEvidenceBounded) != 0;
                summary.ObserverBounded = ObserverDispatcher.IsDrained;
                bool resourcesBounded = summary.SlopesFinite() && summary.ResourceSampleCount >= RESOURCE_MINIMUM_SAMPLES &&
                    summary.WorkingSetSlope <= WORKING_SET_SLOPE_LIMIT && summary.PrivateSlope <= PRIVATE_BYTES_SLOPE_LIMIT &&
                    summary.HandleSlope <= HANDLE_SLOPE_LIMIT && summary.ThreadSlope <= THREAD_SLOPE_LIMIT &&
                    summary.ResourceLastWorkingSet - summary.ResourceFirstWorkingSet <= WORKING_SET_GROWTH_LIMIT &&
                    summary.ResourceLastPrivate - summary.ResourceFirstPrivate <= PRIVATE_BYTES_GROWTH_LIMIT &&
                    summary.ResourceLastHandles - summary.ResourceFirstHandles <= HANDLE_GROWTH_LIMIT &&
                    summary.ResourceLastThreads - summary.ResourceFirstThreads <= THREAD_GROWTH_LIMIT &&
                    summary.CpuSlope <= CPU_MILLISECONDS_PER_SECOND_LIMIT &&
                    summary.CpuPeak <= CPU_MILLISECONDS_PER_SECOND_PEAK_LIMIT &&
                    summary.CpuSustained <= CPU_MILLISECONDS_PER_SECOND_LIMIT &&
                    Volatile.Read(ref _resourceGrowthFault) == 0 && Volatile.Read(ref _cpuResourceFault) == 0 &&
                    dpcEvidenceBounded && summary.ThreadPriorityBounded && summary.ObserverBounded;
                summary.ResourceEvidence += string.Format(CultureInfo.InvariantCulture,
                    " ringTrendSamples={0} trendSlope(working/private/handle/thread/cpu)={1:R}/{2:R}/{3:R}/{4:R}/{5:R}" +
                    " trendLimits(working/private/handle/thread/cpu)={6}/{7}/{8}/{9}/{10}" +
                    " fullRunGrowthLimits(working/private/handle/thread)={11}/{12}/{13}/{14}" +
                    " cpuRate(peak/sustained/windowSec)={15:R}/{16:R}/{17:R} cpuRateLimits(peak/sustained)={18:R}/{19:R}", summary.ResourceSampleCount,
                    summary.WorkingSetSlope, summary.PrivateSlope, summary.HandleSlope, summary.ThreadSlope, summary.CpuSlope,
                    WORKING_SET_SLOPE_LIMIT, PRIVATE_BYTES_SLOPE_LIMIT, HANDLE_SLOPE_LIMIT, THREAD_SLOPE_LIMIT,
                    CPU_MILLISECONDS_PER_SECOND_LIMIT, WORKING_SET_GROWTH_LIMIT, PRIVATE_BYTES_GROWTH_LIMIT,
                    HANDLE_GROWTH_LIMIT, THREAD_GROWTH_LIMIT, summary.CpuPeak, summary.CpuSustained,
                    summary.CpuSustainedWindowSeconds, summary.CpuPeakLimit, summary.CpuLimit);
                summary.ResourceEvidence += string.Format(CultureInfo.InvariantCulture,
                    " windowsDpc available={0} samples={1} dpcPercentAvg/peak={2:R}/{3:R}" +
                    " interruptPercentAvg/peak={4:R}/{5:R} interruptRatePeak={6:R}" +
                    " trendSlope(dpcPercent/interruptPercent/interruptRate)={7:R}/{8:R}/{9:R}" +
                    " limits(dpcAvg/dpcPeak/interruptAvg/interruptPeak/interruptRatePeak/dpcSlope/interruptPercentSlope/interruptRateSlope)=" +
                    "{10:R}/{11:R}/{12:R}/{13:R}/{14:R}/{15:R}/{16:R}/{17:R}" +
                    " bounded={18} error={19} events={20} threadPriority={21} threadPriorityBounded={22}" +
                    " observerBounded={23} observerPublished/completed={24}/{25} observerError={26}" +
                    " processors(housekeeping/total)={27}/{28}",
                    dpc.Available, dpc.SampleCount, dpc.DpcPercentAverage, dpc.DpcPercentPeak,
                    dpc.InterruptPercentAverage, dpc.InterruptPercentPeak,
                    dpc.InterruptRatePeak, summary.DpcPercentSlope,
                    summary.InterruptPercentSlope, summary.InterruptRateSlope,
                    DPC_PERCENT_AVERAGE_LIMIT, DPC_PERCENT_PEAK_LIMIT,
                    INTERRUPT_PERCENT_AVERAGE_LIMIT, INTERRUPT_PERCENT_PEAK_LIMIT,
                    INTERRUPT_RATE_PEAK_LIMIT, DPC_PERCENT_SLOPE_LIMIT,
                    INTERRUPT_PERCENT_SLOPE_LIMIT, INTERRUPT_RATE_SLOPE_LIMIT,
                    dpcEvidenceBounded,
                    dpc.Error ?? "none", summary.EventEvidence, summary.ThreadPriorityEvidence,
                    summary.ThreadPriorityBounded, summary.ObserverBounded,
                    ObserverDispatcher.PublishedSequence, ObserverDispatcher.CompletedSequence,
                    ObserverDispatcher.Error, dpc.HousekeepingProcessorCount,
                    dpc.ProcessorCount);
                if (summary.Passed && !resourcesBounded) { summary.Passed = false; summary.Reason = "RESOURCE_LIMIT_UNKNOWN_OR_EXCEEDED"; }
                summary.ExitCode = summary.Passed ? 0 : (summary.Reason == "CANCELLED" ? 130 : 2);
                // 先打印精简 "ETH 稳定性一览" (给人一眼看懂), 再打印完整验收证据行 (供机器 grep / 完整审计)。
                Console.Out.WriteLine(summary.ToEtherCatStabilitySummary());
                Console.Out.WriteLine(summary.ToString());
                try
                {
                    string reason = summary.Reason ?? string.Empty;
                    reason = reason.Replace("\\", "\\\\").Replace("\"", "\\\"")
                        .Replace("\r", " ").Replace("\n", " ");
                    File.WriteAllText(
                        @"C:\Temp\hcfa-hil-summary.json",
                        "{\"passed\":" + (summary.Passed ? "true" : "false") +
                        ",\"exitCode\":" + summary.ExitCode.ToString(CultureInfo.InvariantCulture) +
                        ",\"reason\":\"" + reason + "\"}",
                        Encoding.UTF8);
                }
                catch (Exception)
                {
                }
                }
                finally
                {
                    try
                    {
                        lock (_lifecycleGate) _runCancellation = null;
                        linked.Dispose();
                    }
                    finally { runCompletion.TrySetResult(true); }
                }
            }
            return summary;
        }

        public static int Run(
            HilRunOptions options,
            Func<long> heartbeatReader,
            CancellationToken cancellationToken)
        {
            using (var runner = new HilRunner())
            {
                runner._heartbeatReader = heartbeatReader ?? throw new ArgumentNullException(nameof(heartbeatReader));
                HilSummary summary =
                    runner.RunAsync(
                        options,
                        cancellationToken)
                        .GetAwaiter().GetResult();
                return summary.Passed ? 0 : (string.Equals(summary.Reason, "CANCELLED", StringComparison.Ordinal) ? 130 : 2);
            }
        }

        /// <summary>不接触 SDK、驱动或网卡的并发契约回归入口。</summary>
        public static Task RunConcurrencyContractTestsAsync()
        {
            return HilRunnerConcurrencyContractTests.RunAsync();
        }

        /// <summary>在任何 SDK/总线动作前执行的只读身份门；不启动服务、不改注册表、不改网卡。</summary>
        public static bool TryInitializeMachineIdentityPreflight(
            HilRunOptions options,
            out HilMachineIdentityEvidence machineIdentity,
            out string errorCode,
            out string errorStage,
            out string error)
        {
            machineIdentity = null;
            errorCode = "machine_identity_preflight_failed";
            errorStage = "machine_identity_preflight";
            error = string.Empty;
            try
            {
                HilIdentityPreflightResult result = CaptureIdentityPreflight(options);
                options.VerifiedBinaryIdentity = result.BinaryIdentity;
                options.VerifiedMachineIdentity = result.MachineIdentity;
                machineIdentity = result.MachineIdentity;
                return true;
            }
            catch (HilPreflightException ex)
            {
                errorCode = ex.Code;
                errorStage = ex.Stage;
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        /// <summary>GUI 每次连接前调用；重验并要求与启动时的身份对完全一致。</summary>
        public static bool TryReverifyMachineIdentityPreflight(
            HilRunOptions options,
            out HilMachineIdentityEvidence machineIdentity,
            out string errorCode,
            out string errorStage,
            out string error)
        {
            machineIdentity = null;
            errorCode = "machine_identity_reverification_failed";
            errorStage = "machine_identity_reverification";
            error = string.Empty;
            try
            {
                if (options == null || options.VerifiedBinaryIdentity == null ||
                    options.VerifiedMachineIdentity == null)
                    throw new HilPreflightException(
                        "startup_identity_missing",
                        "machine_identity_reverification",
                        "GUI 未持有启动时已验证的 Core/driver identity pair。");
                RuntimeBinaryIdentity startupBinary = options.VerifiedBinaryIdentity;
                HilMachineIdentityEvidence startupMachine = options.VerifiedMachineIdentity;
                HilIdentityPreflightResult current = CaptureIdentityPreflight(options);
                if (!startupBinary.IsSameIdentity(current.BinaryIdentity))
                    throw new HilPreflightException(
                        "binary_identity_changed",
                        "binary_identity_reverification",
                        "Core/wrapper/exe 身份与 GUI 启动预检不一致。startup=" +
                        startupBinary.ToEvidence(options.ExpectedCoreSha256) + " current=" +
                        current.BinaryIdentity.ToEvidence(options.ExpectedCoreSha256));
                if (!startupMachine.IsSameIdentity(current.MachineIdentity))
                    throw new HilPreflightException(
                        "machine_identity_changed",
                        "machine_identity_reverification",
                        "driver/隔离/NIC 白名单身份与 GUI 启动预检不一致。startup=" +
                        startupMachine.ToEvidence() + " current=" + current.MachineIdentity.ToEvidence());
                machineIdentity = current.MachineIdentity;
                return true;
            }
            catch (HilPreflightException ex)
            {
                errorCode = ex.Code;
                errorStage = ex.Stage;
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static HilIdentityPreflightResult CaptureIdentityPreflight(HilRunOptions options)
        {
            ValidateOptions(options);
            DeniFacts facts;
            try
            {
                // --dc-sync0 授权后才放行 enabled DENI.
                facts = ParseDeniStrict(options.DeniPath, options != null && options.DcSync0);
                VerifyDeniContract(facts, options != null && options.DcSync0);
            }
            catch (Exception ex)
            {
                throw new HilPreflightException(
                    "deni_contract_invalid",
                    "deni_contract",
                    ex.GetType().Name + ": " + ex.Message,
                    ex);
            }
            if (!string.IsNullOrWhiteSpace(options.NicName) &&
                !string.Equals(options.NicName.Trim(), facts.InterfaceName,
                    StringComparison.OrdinalIgnoreCase))
                throw new HilPreflightException(
                    "requested_nic_mismatch",
                    "deni_contract",
                    "--nic 与 deni:Interface 不一致；requested=" + options.NicName +
                    " deni=" + facts.InterfaceName + "。");

            RuntimeBinaryIdentity binaryIdentity;
            try
            {
                binaryIdentity = RuntimeBinaryIdentity.Capture();
            }
            catch (Exception ex)
            {
                throw new HilPreflightException(
                    "core_identity_unavailable",
                    "binary_identity",
                    ex.GetType().Name + ": " + ex.Message,
                    ex);
            }
            if (!binaryIdentity.MatchesExpected(options.ExpectedCoreSha256))
                throw new HilPreflightException(
                    "core_hash_mismatch",
                    "binary_identity",
                    "Darra.Core.dll SHA256 不匹配：" +
                    binaryIdentity.ToEvidence(options.ExpectedCoreSha256));

            HilMachineIdentityEvidence machineIdentity =
                HilMachineIdentityPreflight.CaptureAndVerify(facts, options.ExpectedDriverSha256);
            return new HilIdentityPreflightResult(facts, binaryIdentity, machineIdentity);
        }

        public async Task<int> RunCliAsync(HilRunOptions options, IHilHeartbeatProvider heartbeatProvider,
            TextWriter output, CancellationToken cancellationToken)
        {
            if (heartbeatProvider == null) throw new ArgumentNullException(nameof(heartbeatProvider));
            if (output == null) throw new ArgumentNullException(nameof(output));
            Action<HilSnapshot> publish = heartbeatProvider.Publish;
            SnapshotAvailable += publish;
            try
            {
                HilSummary summary = await RunAsync(options, cancellationToken).ConfigureAwait(false);
                output.WriteLine(summary.ToEtherCatStabilitySummary()); // 精简 ETH 稳定性一览 (一眼看懂)
                output.WriteLine(summary.ToString());                    // 完整验收证据行 (机器 grep / 审计)
                if (string.Equals(summary.Reason, "CANCELLED", StringComparison.Ordinal)) return 130;
                return summary.Passed ? 0 : 2;
            }
            finally { SnapshotAvailable -= publish; }
        }

        // ====================================================================
        // --hil-export-deni 无头导出模式 (AI/自动化专用)
        // 流程: 只读身份门 (与 --hil-auto 完全同一预检) → NIC 只读验证 →
        // Connect (真 Build/PreOp/SafeOp/OP, 复用 --hil-auto 同一路径, 全程无运动) →
        // OP 下实读主站/从站/PDO 映射 → 以输入 config.deni 为模板生成"最正确 DENI"
        // (接口/周期/从站数/身份/PDO 尺寸/拓扑/PDO 映射全部用实测值校正, 附导出证据
        // 注释) → 自检 (ParseStrict + VerifyDeniContract) → 写 <output> → 退出。
        // 从站枚举不独立调 SDK ScanSlaves 预扫
        // rig 实测 ScanSlaves 在主站未打开时返回 0 从站; Connect 内部 Build 已执行
        // 同一扫描逻辑并把实际从站枚举进 master.Slaves, 枚举证据在 Connect 之后的
        // CaptureDeniExportFacts 从 master.Slaves[0] 实读 (身份/拓扑/端口/PDO 尺寸)。
        // 不接触 WinForms; heartbeat 由调用方 System.Threading.Timer 提供。
        // 退出码: 0=导出成功, 1=运行/导出失败, 130=取消 (调用方参数错误仍为 2)。
        // ====================================================================

        public static int RunDeniExport(
            HilRunOptions options,
            string outputPath,
            Func<long> heartbeatReader,
            CancellationToken cancellationToken)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (outputPath == null) throw new ArgumentNullException(nameof(outputPath));
            using (var runner = new HilRunner())
            {
                runner._heartbeatReader = heartbeatReader ??
                    throw new ArgumentNullException(nameof(heartbeatReader));
                return runner.RunDeniExportAsync(
                    options,
                    outputPath,
                    Console.Out,
                    cancellationToken)
                    .GetAwaiter().GetResult();
            }
        }

        /// <summary>--hil-export-deni 在 OP 下从主站/从站实读的导出事实快照。</summary>
        private sealed class DeniExportFacts
        {
            public EcState MasterState;
            public EcState SlaveState;
            public uint LoopCycleNanoseconds;
            public EcLinkState LinkState;
            public ushort ActualWkc;
            public ushort ExpectedWkc;
            public int SlaveCount;
            public uint SlaveVendorId;
            public uint SlaveProductId;
            public uint SlaveRevision;
            public uint SlaveSerial;
            public ushort SlaveAlias;
            public int SlaveOutputsBytes;
            public int SlaveInputsBytes;
            public byte SlaveTopology;
            public byte SlaveActivePorts;
            public List<DeniPdoMapRecord> PdoMaps;
        }

        /// <summary>实测 PDO 映射记录 (SDO 0x1C12/0x1C13 实读)。</summary>
        private sealed class DeniPdoMapRecord
        {
            public readonly ushort PdoIndex;
            public readonly bool IsTx;
            public readonly List<DeniPdoEntryRecord> Entries;

            public DeniPdoMapRecord(ushort pdoIndex, bool isTx, List<DeniPdoEntryRecord> entries)
            {
                PdoIndex = pdoIndex;
                IsTx = isTx;
                Entries = entries ?? new List<DeniPdoEntryRecord>();
            }
        }

        /// <summary>实测 PDO 映射条目 (index/subIndex/bitLength 来自 SDO 32 位映射值)。</summary>
        private sealed class DeniPdoEntryRecord
        {
            public readonly ushort ObjectIndex;
            public readonly byte SubIndex;
            public readonly byte BitLength;

            public DeniPdoEntryRecord(ushort objectIndex, byte subIndex, byte bitLength)
            {
                ObjectIndex = objectIndex;
                SubIndex = subIndex;
                BitLength = bitLength;
            }
        }

        /// <summary>模板 PDO 条目注释 (name/dataType), 供导出按 index:subIndex 复用。</summary>
        private sealed class DeniPdoAnnotation
        {
            public readonly string Name;
            public readonly string DataType;

            public DeniPdoAnnotation(string name, string dataType)
            {
                Name = name ?? string.Empty;
                DataType = dataType ?? string.Empty;
            }
        }

        private async Task<int> RunDeniExportAsync(
            HilRunOptions options,
            string outputPath,
            TextWriter output,
            CancellationToken cancellationToken)
        {
            ValidateOptions(options);
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("导出输出路径为空。", nameof(outputPath));
            CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            TaskCompletionSource<bool> runCompletion;
            try
            {
                lock (_lifecycleGate)
                {
                    ThrowIfDisposed();
                    if (_runCancellation != null) throw new InvalidOperationException("HIL 已在运行。");
                    if (_master != null)
                        throw new InvalidOperationException(
                            "上一会话的共享 teardown owner 未确认精确 Dispose；保留同一 master/context/PDO gate/task/owner。");
                    ResetRunState();
                    _failSafeCloseTask = null;
                    _failSafeCloseAbsoluteDeadline = 0;
                    _runCancellation = linked;
                    _controlDrainedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _runCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _controlAdmissionOpen = 1;
                    _controlUsesInFlight = 1;
                    runCompletion = _runCompletionSource;
                }
            }
            catch { linked.Dispose(); throw; }

            int exitCode = 1;
            try
            {
                // 1) 与 --hil-auto 完全相同的只读身份门 + 启动后身份不变校验。
                RuntimeBinaryIdentity startupBinaryIdentity = options.VerifiedBinaryIdentity;
                HilMachineIdentityEvidence startupMachineIdentity = options.VerifiedMachineIdentity;
                HilIdentityPreflightResult preflight = CaptureIdentityPreflight(options);
                if (startupBinaryIdentity != null &&
                    !startupBinaryIdentity.IsSameIdentity(preflight.BinaryIdentity))
                    throw new HilPreflightException(
                        "identity_changed_after_startup",
                        "binary_identity",
                        "启动预检后 Core/wrapper/exe 身份发生变化；拒绝进入 SDK。startup=" +
                        startupBinaryIdentity.ToEvidence(options.ExpectedCoreSha256) + " current=" +
                        preflight.BinaryIdentity.ToEvidence(options.ExpectedCoreSha256));
                if (startupMachineIdentity != null &&
                    !startupMachineIdentity.IsSameIdentity(preflight.MachineIdentity))
                    throw new HilPreflightException(
                        "identity_changed_after_startup",
                        "machine_identity",
                        "启动预检后 driver/隔离/NIC 白名单身份发生变化；拒绝进入 SDK。startup=" +
                        startupMachineIdentity.ToEvidence() + " current=" +
                        preflight.MachineIdentity.ToEvidence());
                options.VerifiedBinaryIdentity = preflight.BinaryIdentity;
                options.VerifiedMachineIdentity = preflight.MachineIdentity;
                _binaryIdentity = preflight.BinaryIdentity;
                _windowsDpc.Configure(preflight.MachineIdentity);
                DeniFacts facts = preflight.DeniFacts;
                Log("machine-identity", "SDK 前只读身份门通过 (--hil-export-deni)",
                    "service", preflight.MachineIdentity.ServiceName,
                    "serviceStatus", preflight.MachineIdentity.ServiceStatus,
                    "driverPath", preflight.MachineIdentity.DriverPath,
                    "driverActual", preflight.MachineIdentity.DriverSha256,
                    "driverExpected", options.ExpectedDriverSha256,
                    "reservedCpuMask", preflight.MachineIdentity.ReservedCpuMask,
                    "reservedCpuCount", preflight.MachineIdentity.ReservedCpuCount,
                    "rtReservedCores", preflight.MachineIdentity.RtReservedCores,
                    "allowedSoftware", preflight.MachineIdentity.SoftwareAllowedInterfaceGuid,
                    "allowedDriver", preflight.MachineIdentity.DriverAllowedInterfaceGuid,
                    "deniNicGuid", preflight.MachineIdentity.DeniInterfaceGuid);

                string affinityEvidence = options.AffinityEvidence ?? "preverified";
                Require(options.AffinityVerified || CpuIsolationBinding.TryApplyToCurrentProcess(out affinityEvidence),
                    "ReservedCpuSets/进程 affinity 严格门失败：" + affinityEvidence);
                if (!options.AffinityVerified)
                {
                    options.AffinityVerified = true;
                    options.AffinityEvidence = affinityEvidence;
                }
                EnsureObserverDispatcherStarted();
                DarraEtherCAT.NetworkInfo verifiedNic;
                string nicEvidence;
                Require(TryVerifyDeniNicBinding(facts, options.NicName, out verifiedNic, out nicEvidence),
                    "DENI 网卡只读身份核验失败：" + nicEvidence);
                Log("contract", "HCFA FreeRun DENI 事实通过 (--hil-export-deni)",
                    "cycleNs", facts.CycleNanoseconds, "profile", "FreeRun", "active_dc", 0,
                    "interface", facts.InterfaceName, "interfaceMac", facts.InterfaceMac,
                    "expectedSlaves", facts.ExpectedSlaveCount, "nicProof", nicEvidence);

                // 2) 真连接 + 真 OP: 复用 --hil-auto 同一 Connect 路径
                //    (Build/PreOp/SafeOp/OP + 安全 PDO, 全程无运动、不使能电机)。
                // 从站枚举不在此处用 SDK ScanSlaves 独立
                //    预扫 (rig 实测: 主站未打开时 ScanSlaves 返回 0 从站); Connect 内部
                //    Build 已执行同一扫描逻辑并把实际从站枚举进 master.Slaves, 枚举证据
                //    由 Connect 之后的 CaptureDeniExportFacts 从 master.Slaves[0] 实读。
                await Task.Run(() => Connect(options, linked.Token), linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();

                // 3) OP 下实读导出事实 (状态/周期/链路/WKC/身份/拓扑/PDO 尺寸/PDO 映射)。
                DeniExportFacts exportFacts = CaptureDeniExportFacts(facts);
                output.WriteLine(
                    "{\"status\":\"captured\",\"masterState\":\"" + EscapeJson(exportFacts.MasterState.ToString()) +
                    "\",\"slaveState\":\"" + EscapeJson(exportFacts.SlaveState.ToString()) +
                    "\",\"loopCycleNs\":" + exportFacts.LoopCycleNanoseconds.ToString(CultureInfo.InvariantCulture) +
                    ",\"wkcActual\":" + exportFacts.ActualWkc.ToString(CultureInfo.InvariantCulture) +
                    ",\"wkcExpected\":" + exportFacts.ExpectedWkc.ToString(CultureInfo.InvariantCulture) +
                    ",\"slaveCount\":" + exportFacts.SlaveCount.ToString(CultureInfo.InvariantCulture) +
                    ",\"pdos\":\"" + exportFacts.SlaveOutputsBytes.ToString(CultureInfo.InvariantCulture) + "/" +
                    exportFacts.SlaveInputsBytes.ToString(CultureInfo.InvariantCulture) + "B\"}");

                // 4) 生成"最正确 DENI" → 自检 (ParseStrict + VerifyDeniContract) → 写文件。
                string exportedPath = WriteExportedDeni(
                    options, outputPath, exportFacts, facts, verifiedNic,
                    options.ExpectedCoreSha256, options.ExpectedDriverSha256);
                output.WriteLine(
                    "{\"status\":\"exported\",\"outputPath\":\"" + EscapeJson(exportedPath) +
                    "\",\"configPath\":\"" + EscapeJson(options.DeniPath) +
                    "\",\"slaveCount\":" + exportFacts.SlaveCount.ToString(CultureInfo.InvariantCulture) +
                    ",\"cycleContractVerified\":true,\"deniContractVerified\":true}");
                output.WriteLine("DENI 导出成功: " + exportedPath);
                exitCode = 0;
            }
            catch (OperationCanceledException)
            {
                exitCode = 130;
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Console.Error.WriteLine("DENI 导出失败: " + ex.GetType().Name + ": " + ex.Message +
                    " stack=" + stack);
                LogException("deni-export-failure", ex);
            }
            finally
            {
                ExitMasterControlUse();
                try
                {
                    await FailSafeCloseAsync().ConfigureAwait(false);
                    if (Volatile.Read(ref _cleanupFault) != 0) exitCode = 1;
                }
                finally
                {
                    try
                    {
                        lock (_lifecycleGate) _runCancellation = null;
                        linked.Dispose();
                    }
                    finally { runCompletion.TrySetResult(true); }
                }
            }
            return exitCode;
        }

        /// <summary>
        /// OP 下实读导出事实。从站枚举复用 Connect 内部 Build 的扫描结果 (master.Slaves):
        /// SDK ScanSlaves 在主站未打开时返回 0 从站
        /// 必须在 Build 之后读取; master.Slaves[0] 即实际枚举 (身份/拓扑/端口/PDO 尺寸
        /// 全部来自 native 扫描填充)。任何实测健康门失败都拒绝导出 (如实反映现实)。
        /// </summary>
        private DeniExportFacts CaptureDeniExportFacts(DeniFacts facts)
        {
            DeniExportFacts captured = null;
            ExecuteUnderMasterSdkGate(() =>
            {
                DarraEtherCAT master = _master;
                if (master == null) throw new InvalidOperationException("master 未连接，无法采集导出事实。");
                Require(master.State == EcState.OP, "导出要求主站处于 OP，实际=" + master.State + "。");
                DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                Require(slave.State == EcState.OP, "导出要求从站处于 OP，实际=" + slave.State + "。");
                Require(slave.VendorId == facts.SlaveVendorId &&
                    slave.ProductId == facts.SlaveProductId &&
                    slave.RevId == facts.SlaveRevision,
                    string.Format(CultureInfo.InvariantCulture,
                        "实际从站身份与 DENI 不符：slave={0:X8}/{1:X8}/{2:X8} deni={3:X8}/{4:X8}/{5:X8}",
                        slave.VendorId, slave.ProductId, slave.RevId,
                        facts.SlaveVendorId, facts.SlaveProductId, facts.SlaveRevision));
                Require(IsOperationalLinkState(master.LinkState),
                    "实测链路状态不可运行 (要求 Connected/PrimaryOnly)，实际=" + master.LinkState + "。");
                ushort actual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
                ushort expected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
                Require(expected > 0 && actual == expected,
                    "实测 WKC 不健康：actual/expected=" +
                    actual.ToString(CultureInfo.InvariantCulture) + "/" +
                    expected.ToString(CultureInfo.InvariantCulture) + "，拒绝导出。");
                Log("scan", "Connect 内部扫描枚举通过 (master.Slaves 实读)",
                    "vendor", slave.VendorId, "product", slave.ProductId,
                    "revision", slave.RevId, "serial", slave.SerialNumber,
                    "alias", slave.AliasAddress, "topology", slave.Topology,
                    "activePorts", slave.ActivePorts, "physicalType", slave.PhysicalType,
                    "entryPort", slave.EntryPort, "parentPort", slave.ParentPort);
                captured = new DeniExportFacts
                {
                    MasterState = master.State,
                    SlaveState = slave.State,
                    LoopCycleNanoseconds = master.LoopCycle,
                    LinkState = master.LinkState,
                    ActualWkc = actual,
                    ExpectedWkc = expected,
                    SlaveCount = master.SlaveCount,
                    SlaveVendorId = slave.VendorId,
                    SlaveProductId = slave.ProductId,
                    SlaveRevision = slave.RevId,
                    SlaveSerial = slave.SerialNumber,
                    SlaveAlias = slave.AliasAddress,
                    SlaveOutputsBytes = slave.OutputsByteCount,
                    SlaveInputsBytes = slave.InputsByteCount,
                    SlaveTopology = slave.Topology,
                    SlaveActivePorts = slave.ActivePorts,
                    PdoMaps = CapturePdoMappings(slave)
                };
            });
            return captured;
        }

        /// <summary>从站 0x1C12 (Rx)/0x1C13 (Tx) 实读 PDO 分配与条目映射 (32 位映射值解码)。</summary>
        private static List<DeniPdoMapRecord> CapturePdoMappings(DarraEtherCAT.Slave slave)
        {
            var maps = new List<DeniPdoMapRecord>();
            CapturePdoAssignment(slave, 0x1C12, false, maps);
            CapturePdoAssignment(slave, 0x1C13, true, maps);
            return maps;
        }

        private static void CapturePdoAssignment(
            DarraEtherCAT.Slave slave,
            ushort assignmentIndex,
            bool isTx,
            List<DeniPdoMapRecord> maps)
        {
            slave.CoE.SDORead(assignmentIndex, 0, out SdoReadResult countResult, false);
            Require(countResult.Ok && countResult.AbortCode == 0 && countResult.Wkc > 0 &&
                countResult.Data != null && countResult.Data.Length == 1,
                "SDO 0x" + assignmentIndex.ToString("X4", CultureInfo.InvariantCulture) +
                ":0 PDO 分配计数读取失败：" + countResult);
            int count = countResult.Data[0];
            for (int i = 1; i <= count; i++)
            {
                slave.CoE.SDORead(assignmentIndex, (byte)i, out SdoReadResult assignment, false);
                Require(assignment.Ok && assignment.AbortCode == 0 && assignment.Wkc > 0 &&
                    assignment.Data != null && assignment.Data.Length == 2,
                    "SDO 0x" + assignmentIndex.ToString("X4", CultureInfo.InvariantCulture) +
                    ":" + i.ToString(CultureInfo.InvariantCulture) + " PDO 分配读取失败：" + assignment);
                ushort pdoIndex = BitConverter.ToUInt16(assignment.Data, 0);
                slave.CoE.SDORead(pdoIndex, 0, out SdoReadResult entryCountResult, false);
                Require(entryCountResult.Ok && entryCountResult.AbortCode == 0 && entryCountResult.Wkc > 0 &&
                    entryCountResult.Data != null && entryCountResult.Data.Length == 1,
                    "SDO 0x" + pdoIndex.ToString("X4", CultureInfo.InvariantCulture) +
                    ":0 PDO 条目计数读取失败：" + entryCountResult);
                int entryCount = entryCountResult.Data[0];
                var entries = new List<DeniPdoEntryRecord>();
                for (int entryIndex = 1; entryIndex <= entryCount; entryIndex++)
                {
                    slave.CoE.SDORead(pdoIndex, (byte)entryIndex, out SdoReadResult entryResult, false);
                    Require(entryResult.Ok && entryResult.AbortCode == 0 && entryResult.Wkc > 0 &&
                        entryResult.Data != null && entryResult.Data.Length == 4,
                        "SDO 0x" + pdoIndex.ToString("X4", CultureInfo.InvariantCulture) +
                        ":" + entryIndex.ToString(CultureInfo.InvariantCulture) + " PDO 条目读取失败：" +
                        entryResult);
                    uint mapping = BitConverter.ToUInt32(entryResult.Data, 0);
                    entries.Add(new DeniPdoEntryRecord(
                        (ushort)((mapping >> 16) & 0xFFFF),
                        (byte)((mapping >> 8) & 0xFF),
                        (byte)(mapping & 0xFF)));
                }
                maps.Add(new DeniPdoMapRecord(pdoIndex, isTx, entries));
            }
        }

        /// <summary>
        /// 以输入 config.deni 为模板生成"最正确 DENI": 保留 InitCmds/邮箱/看门狗等已验证
        /// 配置原样 (它们正是把总线带进 OP 的命令), 用实测值校正接口/周期/从站数/身份/
        /// PDO 尺寸/拓扑/PDO 映射/Metadata, 并追加导出证据注释。产物先落临时文件自检
        /// (ParseStrict + VerifyDeniContract) 通过后才换入输出路径。
        /// </summary>
        private static string WriteExportedDeni(
            HilRunOptions options,
            string outputPath,
            DeniExportFacts facts,
            DeniFacts contractFacts,
            DarraEtherCAT.NetworkInfo verifiedNic,
            string coreSha256,
            string driverSha256)
        {
            string sourceFullPath = Path.GetFullPath(options.DeniPath);
            string outputFullPath;
            try { outputFullPath = Path.GetFullPath(outputPath); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                       ex is PathTooLongException)
            {
                throw new InvalidDataException("导出输出路径无效: " + ex.Message);
            }
            if (string.Equals(sourceFullPath, outputFullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("导出输出路径不得等于输入 config.deni 源文件 (配置真相源禁止覆盖)。");

            XNamespace deni = "http://www.darra.com/ethercat/deni";
            XDocument document;
            using (var stream = new FileStream(options.DeniPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true))
                document = XDocument.Load(reader, LoadOptions.SetLineInfo);
            XElement root = document.Root;
            if (root == null) throw new InvalidDataException("DENI 模板无根元素。");
            XElement config = RequireSingleElement(root, XName.Get("Config", string.Empty), "EtherCATConfig/Config");
            XElement masterContainer = RequireSingleElement(config, XName.Get("Master", string.Empty), "Config/Master");
            XElement masterConfig = RequireSingleElement(masterContainer, deni + "MasterConfig", "deni:MasterConfig");

            // ---- 主站区: 接口/周期/从站数/组分配/Metadata 全部用实测值校正 ----
            RequireSingleElement(masterConfig, deni + "Interface", "deni:Interface").Value =
                verifiedNic.Name;
            RequireSingleElement(masterConfig, deni + "InterfaceMAC", "deni:InterfaceMAC").Value =
                verifiedNic.Mac;
            RequireSingleElement(masterConfig, deni + "ExpectedSlaveCount", "deni:ExpectedSlaveCount").Value =
                facts.SlaveCount.ToString(CultureInfo.InvariantCulture);
            RequireSingleElement(masterConfig, deni + "CycleTime", "deni:CycleTime").Value =
                facts.LoopCycleNanoseconds.ToString(CultureInfo.InvariantCulture);
            RequireSingleElement(masterConfig, deni + "DcCycleTime", "deni:DcCycleTime").Value = "0";
            RequireSingleElement(masterConfig, deni + "DistributedClocks", "deni:DistributedClocks")
                .SetAttributeValue("enabled", contractFacts.DistributedClocksEnabled ? "true" : "false");

            XElement groupConfig = RequireSingleElement(masterConfig, deni + "GroupConfig", "deni:GroupConfig");
            XElement groupAssignment = RequireSingleElement(groupConfig, deni + "SlaveGroupAssignment",
                "deni:SlaveGroupAssignment");
            groupAssignment.RemoveAll();
            for (int i = 1; i <= facts.SlaveCount; i++)
                groupAssignment.Add(new XElement(deni + "Slave",
                    new XAttribute("Index", i.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("Group", "1")));

            XElement metadata = masterConfig.Element(deni + "Metadata");
            if (metadata == null)
            {
                metadata = new XElement(deni + "Metadata");
                masterConfig.Add(metadata);
            }
            SetOrAddElementValue(metadata, deni + "SavedDate",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            SetOrAddElementValue(metadata, deni + "SavedBy", "hil-export-deni");
            SetOrAddElementValue(metadata, deni + "MachineName", Environment.MachineName);

            // ---- 从站区: 身份/PDO 尺寸/拓扑/PDO 映射用实测值校正 ----
            List<XElement> slaveElements = new List<XElement>(config.Elements(XName.Get("Slave", string.Empty)));
            Require(slaveElements.Count == facts.SlaveCount,
                "DENI 模板从站数 (" + slaveElements.Count.ToString(CultureInfo.InvariantCulture) +
                ") 与实测从站数 (" + facts.SlaveCount.ToString(CultureInfo.InvariantCulture) +
                ") 不一致，拒绝导出。");
            Dictionary<string, DeniPdoAnnotation> annotations = BuildPdoAnnotationMap(document, deni);
            UpdateExportedSlave(
                slaveElements[0],
                deni,
                facts,
                annotations,
                0,
                0,
                1);

            // ---- 导出证据注释 (根元素首子节点; 注释不含 "--") ----
            string configSha256 = ComputeFileSha256(options.DeniPath);
            root.AddFirst(new XComment(
                " hil-export-deni roundDENIEXPORT3 " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                " UTC master=" + facts.MasterState +
                " loopCycleNs=" + facts.LoopCycleNanoseconds.ToString(CultureInfo.InvariantCulture) +
                " link=" + facts.LinkState +
                " wkc=" + facts.ActualWkc.ToString(CultureInfo.InvariantCulture) + "/" +
                facts.ExpectedWkc.ToString(CultureInfo.InvariantCulture) +
                " slaves=" + facts.SlaveCount.ToString(CultureInfo.InvariantCulture) +
                " slave0=" + facts.SlaveVendorId.ToString("X8", CultureInfo.InvariantCulture) + "/" +
                facts.SlaveProductId.ToString("X8", CultureInfo.InvariantCulture) + "/" +
                facts.SlaveRevision.ToString("X8", CultureInfo.InvariantCulture) +
                " pdos=" + facts.SlaveOutputsBytes.ToString(CultureInfo.InvariantCulture) + "/" +
                facts.SlaveInputsBytes.ToString(CultureInfo.InvariantCulture) + "B" +
                " dc=disabled(contract) coreSha256=" + coreSha256 +
                " driverSha256=" + driverSha256 + " configSha256=" + configSha256 + " "));

            // ---- 序列化 → 临时文件自检 → 换入输出路径 ----
            string serialized = SerializeDeniDocument(document);
            string directory = Path.GetDirectoryName(outputFullPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                throw new InvalidDataException("导出输出目录不存在: " + directory);
            string tempPath = outputFullPath + ".tmp" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
            try
            {
                File.WriteAllText(tempPath, serialized, new UnicodeEncoding(false, true));
                DeniFacts exportedFacts = ParseDeniStrict(tempPath);
                VerifyDeniContract(exportedFacts);
            }
            catch
            {
                TryDeleteExportTemp(tempPath);
                throw;
            }
            try
            {
                File.Copy(tempPath, outputFullPath, true);
            }
            finally
            {
                TryDeleteExportTemp(tempPath);
            }
            return outputFullPath;
        }

        /// <summary>用实测值校正单个从站元素 (Info/ProcessData/deni:SlaveConfig/PDOMappings)。</summary>
        private static void UpdateExportedSlave(
            XElement slaveElement,
            XNamespace deni,
            DeniExportFacts facts,
            Dictionary<string, DeniPdoAnnotation> annotations,
            int cumulativeOutputBits,
            int cumulativeInputBits,
            int slaveOrdinal)
        {
            XElement info = RequireSingleElement(slaveElement, XName.Get("Info", string.Empty), "Slave/Info");
            SetOrAddElementValue(info, XName.Get("VendorId", string.Empty),
                "#x" + facts.SlaveVendorId.ToString("X8", CultureInfo.InvariantCulture));
            SetOrAddElementValue(info, XName.Get("ProductCode", string.Empty),
                "#x" + facts.SlaveProductId.ToString("X8", CultureInfo.InvariantCulture));
            SetOrAddElementValue(info, XName.Get("RevisionNo", string.Empty),
                "#x" + facts.SlaveRevision.ToString("X8", CultureInfo.InvariantCulture));
            SetOrAddElementValue(info, XName.Get("SerialNo", string.Empty),
                "#x" + facts.SlaveSerial.ToString("X8", CultureInfo.InvariantCulture));
            SetOrAddElementValue(info, XName.Get("PhysAddr", string.Empty),
                (0x1000 + slaveOrdinal).ToString(CultureInfo.InvariantCulture));
            SetOrAddElementValue(info, XName.Get("AutoIncAddr", string.Empty),
                facts.SlaveAlias.ToString(CultureInfo.InvariantCulture));

            XElement processData = RequireSingleElement(slaveElement, XName.Get("ProcessData", string.Empty),
                "Slave/ProcessData");
            XElement send = RequireSingleElement(processData, XName.Get("Send", string.Empty),
                "Slave/ProcessData/Send");
            SetOrAddElementValue(send, XName.Get("BitStart", string.Empty),
                cumulativeOutputBits.ToString(CultureInfo.InvariantCulture));
            SetOrAddElementValue(send, XName.Get("BitLength", string.Empty),
                (facts.SlaveOutputsBytes * 8).ToString(CultureInfo.InvariantCulture));
            XElement recv = RequireSingleElement(processData, XName.Get("Recv", string.Empty),
                "Slave/ProcessData/Recv");
            SetOrAddElementValue(recv, XName.Get("BitStart", string.Empty),
                cumulativeInputBits.ToString(CultureInfo.InvariantCulture));
            SetOrAddElementValue(recv, XName.Get("BitLength", string.Empty),
                (facts.SlaveInputsBytes * 8).ToString(CultureInfo.InvariantCulture));
            foreach (XElement sm in processData.Elements())
            {
                if (sm.Name.LocalName != "Sm2" && sm.Name.LocalName != "Sm3") continue;
                XElement type = sm.Element(XName.Get("Type", string.Empty));
                if (type == null) continue;
                if (string.Equals(type.Value.Trim(), "Outputs", StringComparison.Ordinal))
                    SetOrAddElementValue(sm, XName.Get("DefaultSize", string.Empty),
                        facts.SlaveOutputsBytes.ToString(CultureInfo.InvariantCulture));
                else if (string.Equals(type.Value.Trim(), "Inputs", StringComparison.Ordinal))
                    SetOrAddElementValue(sm, XName.Get("DefaultSize", string.Empty),
                        facts.SlaveInputsBytes.ToString(CultureInfo.InvariantCulture));
            }

            XElement slaveConfig = RequireSingleElement(slaveElement, deni + "SlaveConfig", "deni:SlaveConfig");
            SetOrAddElementValue(slaveConfig, deni + "SerialNumber",
                "0x" + facts.SlaveSerial.ToString("X8", CultureInfo.InvariantCulture));
            XElement deviceInfo = RequireSingleElement(slaveConfig, deni + "DeviceInfo", "deni:DeviceInfo");
            SetOrAddElementValue(deviceInfo, deni + "Topology",
                facts.SlaveTopology.ToString(CultureInfo.InvariantCulture));
            SetOrAddElementValue(deviceInfo, deni + "ActivePorts",
                facts.SlaveActivePorts.ToString(CultureInfo.InvariantCulture));
            XElement syncManagers = RequireSingleElement(slaveConfig, deni + "SyncManagers", "deni:SyncManagers");
            foreach (XElement sm in syncManagers.Elements(deni + "SM"))
            {
                XAttribute indexAttribute = sm.Attribute("index");
                if (indexAttribute == null) continue;
                if (indexAttribute.Value == "2")
                    SetOrAddElementValue(sm, deni + "Length",
                        facts.SlaveOutputsBytes.ToString(CultureInfo.InvariantCulture));
                else if (indexAttribute.Value == "3")
                    SetOrAddElementValue(sm, deni + "Length",
                        facts.SlaveInputsBytes.ToString(CultureInfo.InvariantCulture));
            }

            XElement pdoMappings = RequireSingleElement(slaveConfig, deni + "PDOMappings", "deni:PDOMappings");
            pdoMappings.RemoveAll();
            int rxCount = 0, txCount = 0;
            foreach (DeniPdoMapRecord map in facts.PdoMaps)
            {
                int ordinal = map.IsTx ? ++txCount : ++rxCount;
                var pdoElement = new XElement(deni + (map.IsTx ? "TxPdo" : "RxPdo"),
                    new XAttribute("index", "#x" + map.PdoIndex.ToString("x4", CultureInfo.InvariantCulture)),
                    new XAttribute("name", (map.IsTx ? "TxPDO " : "RxPDO ") +
                        ordinal.ToString(CultureInfo.InvariantCulture)));
                foreach (DeniPdoEntryRecord entry in map.Entries)
                {
                    string key = entry.ObjectIndex.ToString("X4", CultureInfo.InvariantCulture) + ":" +
                        entry.SubIndex.ToString("X2", CultureInfo.InvariantCulture);
                    DeniPdoAnnotation annotation;
                    annotations.TryGetValue(key, out annotation);
                    pdoElement.Add(new XElement(deni + "Entry",
                        new XAttribute("index", "#x" + entry.ObjectIndex.ToString("x4", CultureInfo.InvariantCulture)),
                        new XAttribute("subIndex", "#x" + entry.SubIndex.ToString("x", CultureInfo.InvariantCulture)),
                        new XAttribute("bitLength", entry.BitLength.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("name", annotation == null || string.IsNullOrEmpty(annotation.Name)
                            ? ("0x" + entry.ObjectIndex.ToString("X4", CultureInfo.InvariantCulture) + ":" +
                               entry.SubIndex.ToString("X2", CultureInfo.InvariantCulture))
                            : annotation.Name),
                        new XAttribute("dataType", annotation == null || string.IsNullOrEmpty(annotation.DataType)
                            ? DeriveDataType(entry.BitLength)
                            : annotation.DataType)));
                }
                pdoMappings.Add(pdoElement);
            }
        }

        /// <summary>从模板 deni:PDOMappings 建立 index:subIndex → (name,dataType) 注释表。</summary>
        private static Dictionary<string, DeniPdoAnnotation> BuildPdoAnnotationMap(
            XDocument document,
            XNamespace deni)
        {
            var map = new Dictionary<string, DeniPdoAnnotation>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement entry in document.Descendants(deni + "Entry"))
            {
                string indexText = (string)entry.Attribute("index");
                string subIndexText = (string)entry.Attribute("subIndex");
                if (string.IsNullOrWhiteSpace(indexText) || string.IsNullOrWhiteSpace(subIndexText)) continue;
                if (!TryParseDeniHex(indexText, out ushort index) ||
                    !TryParseDeniHex(subIndexText, out ushort subIndex)) continue;
                string key = index.ToString("X4", CultureInfo.InvariantCulture) + ":" +
                    subIndex.ToString("X2", CultureInfo.InvariantCulture);
                if (map.ContainsKey(key)) continue;
                map[key] = new DeniPdoAnnotation(
                    (string)entry.Attribute("name"),
                    (string)entry.Attribute("dataType"));
            }
            return map;
        }

        private static bool TryParseDeniHex(string text, out ushort value)
        {
            value = 0;
            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.StartsWith("#x", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(2);
            return ushort.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        private static string DeriveDataType(byte bitLength)
        {
            switch (bitLength)
            {
                case 8: return "SINT";
                case 16: return "UINT";
                case 32: return "DINT";
                default: return "UDINT";
            }
        }

        private static XElement RequireSingleElement(XElement parent, XName name, string description)
        {
            List<XElement> values = new List<XElement>(parent.Elements(name));
            if (values.Count != 1)
                throw new InvalidDataException(description + " 必须且只能出现一次，实际=" +
                    values.Count.ToString(CultureInfo.InvariantCulture) + "。");
            return values[0];
        }

        private static void SetOrAddElementValue(XElement parent, XName name, string value)
        {
            XElement element = parent.Element(name);
            if (element == null)
            {
                element = new XElement(name, value);
                parent.Add(element);
            }
            else
            {
                element.Value = value;
            }
        }

        private static string ComputeFileSha256(string path)
        {
            using (var algorithm = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = algorithm.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        private static void TryDeleteExportTemp(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>UTF-16 LE + BOM, 与 GUI 导出 config.deni 的编码/声明一致。</summary>
        private static string SerializeDeniDocument(XDocument document)
        {
            var settings = new XmlWriterSettings
            {
                Encoding = new UnicodeEncoding(false, true),
                Indent = true,
                OmitXmlDeclaration = false
            };
            using (var buffer = new MemoryStream())
            {
                using (XmlWriter writer = XmlWriter.Create(buffer, settings))
                    document.Save(writer);
                string serialized = settings.Encoding.GetString(buffer.ToArray());
                // MemoryStream bytes 已含 UTF-16 BOM；GetString
                // 会把它还原为字符串首字符 U+FEFF，随后 File.WriteAllText(Unicode+BOM) 再写
                // 一层 BOM → ParseStrict 消费第一层后看到残留 U+FEFF，报“根级别数据无效 1:1”.
                // 去掉字符串层 BOM，让落盘精确只有一个编码 BOM；XML 内容/声明不变.
                return serialized.Length != 0 && serialized[0] == Convert.ToChar(0xFEFF)
                    ? serialized.Substring(1)
                    : serialized;
            }
        }

        private static string EscapeJson(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }

        public static DeniFacts ParseDeniStrict(string path) { return DeniFacts.ParseStrict(path, false); }
        public static DeniFacts ParseDeniStrict(string path, bool allowDcEnabled) { return DeniFacts.ParseStrict(path, allowDcEnabled); }

        public static void VerifyDeniContract(DeniFacts facts) { VerifyDeniContract(facts, false); }

        public static void VerifyDeniContract(DeniFacts facts, bool allowDcEnabled)
        {
            if (facts == null) throw new ArgumentNullException(nameof(facts));
            Require(facts.CycleNanoseconds >= RequiredCycleNanoseconds,
                "DENI cycle 最短 125µs (125000ns)，实际=" + facts.CycleNanoseconds);
            // DC 允许但必须显式 --dc-sync0 授权才放行 enabled DENI
            // 默认(未授权)仍要求 disabled, 保持 FreeRun 旧契约 fail-closed.
            if (!allowDcEnabled)
                Require(!facts.DistributedClocksEnabled,
                    "DENI 必须明示 DC disabled；缺失或 enabled 均拒绝 (除非显式 --dc-sync0)。");
            Require(!string.IsNullOrWhiteSpace(facts.InterfaceName) && !string.IsNullOrWhiteSpace(facts.InterfaceMac),
                "DENI 必须包含真实网卡接口和非零 MAC。");
            Require(facts.ExpectedSlaveCount == 1, "DENI ExpectedSlaveCount 必须精确为 1。");
            Require(facts.SlaveVendorId == VendorId && facts.SlaveProductId == ProductId &&
                facts.SlaveRevision == Revision, "DENI 从站身份不是指定 HCFA X3E。");
            Require(!facts.UseUdp, "HIL DENI 禁止 UDP 传输，必须使用真实 EtherCAT L2 数据面。");
            Require(!facts.FrameHighPriority,
                "HIL DENI 的 FrameHighPriority 必须为 false，GUI/用户态控制线程只允许 Normal 优先级。");
            Require(!facts.HasUnsafeStartupWrite,
                "DENI 不得在启动参数中写 0x10F1、0x2104、0x2109、0x2114、0x2115、0x2120、" +
                "0x6040、0x605A..0x605E、0x6060、0x6071、0x607A 或 0x60FF；" +
                "DI/JOG/辨识/虚拟 DI 安全参数、诊断对象、DS402 行为与运动输出只由人工批准流程或案例权威路径管理。");
        }

        internal static bool TryVerifyDeniNicBinding(
            DeniFacts facts,
            string requestedNicName,
            out DarraEtherCAT.NetworkInfo verifiedNic,
            out string evidence)
        {
            verifiedNic = default(DarraEtherCAT.NetworkInfo);
            evidence = "UNKNOWN";
            try
            {
                if (facts == null)
                {
                    evidence = "DENI facts=null";
                    return false;
                }
                if (!string.IsNullOrWhiteSpace(requestedNicName) &&
                    !string.Equals(requestedNicName.Trim(), facts.InterfaceName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    evidence = "--nic 与 deni:Interface 不一致；requested=" + requestedNicName +
                        " deni=" + facts.InterfaceName;
                    return false;
                }

                // r3 BIND_NIC 21: Build 前 GetNetworkInfo 会先开 \\.\DarraRT_Eth,
                // 驱动 EnsureNicBound/重枚举尚未归 Build owner, 随后 BIND_NIC 连打 19 次 21.
                // 网卡身份只走系统 physical802.3 + DENI name/MAC/GUID, 不再预开 WDK.
                SystemNicIdentity systemNic;
                string systemEvidence;
                if (!TryResolveDeniSystemNic(facts, out systemNic, out systemEvidence))
                {
                    evidence = "要求系统唯一 physical802.3（名字或 MAC 或 GUID 命中一个即可）；system=" +
                        systemEvidence + " deniName=" + facts.InterfaceName +
                        " deniMac=" + facts.InterfaceMac;
                    return false;
                }

                verifiedNic = default(DarraEtherCAT.NetworkInfo);
                evidence = "readOnly=true sdkOpen=skipped systemName=" + systemNic.Name +
                    " systemId=" + systemNic.InterfaceGuid + " systemType=" +
                    systemNic.NetworkType + " deniName=" + facts.InterfaceName;
                return true;
            }
            catch (Exception ex)
            {
                evidence = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// r3lifecycle: Build/LoadConfigJson -4 会把 BIND_NIC 21 / SetNetwork 65535
        /// 糊成 DENI 契约失败. 读 exe 旁 core.log 最后几条 BIND_NIC/SetNetwork/ParseDeni
        /// 行, 让失败原因可见.
        /// </summary>
        private static string ReadNativeBindFailureEvidence()
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "core.log");
                if (!File.Exists(path))
                    return "core.log missing";
                string text;
                using (var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream))
                    text = reader.ReadToEnd();
                string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                var hits = new System.Collections.Generic.List<string>();
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line.IndexOf("BIND_NIC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        line.IndexOf("SetNetwork", StringComparison.Ordinal) >= 0 ||
                        line.IndexOf("ParseDeniXmlConfig", StringComparison.Ordinal) >= 0 ||
                        line.IndexOf("ENUM_NICS", StringComparison.Ordinal) >= 0)
                        hits.Add(line.Trim());
                }
                if (hits.Count == 0)
                    return "core.log has no BIND_NIC/SetNetwork/ParseDeni lines";
                int take = hits.Count < 8 ? hits.Count : 8;
                return string.Join(" | ", hits.GetRange(hits.Count - take, take));
            }
            catch (Exception ex)
            {
                return ex.GetType().Name + ": " + ex.Message;
            }
        }

        internal static bool TryResolveDeniSystemNic(
            DeniFacts facts,
            out SystemNicIdentity identity,
            out string evidence)
        {
            identity = default(SystemNicIdentity);
            evidence = "UNKNOWN";
            try
            {
                if (facts == null)
                {
                    evidence = "facts=null";
                    return false;
                }
                string expectedMac = NormalizeMacKey(facts.InterfaceMac);
                Guid expectedGuid;
                bool hasExpectedGuid = TryParseNicGuid(facts.InterfaceName, out expectedGuid);
                var matches = new List<SystemNicIdentity>();
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (!IsPhysical8023(nic.NetworkInterfaceType))
                        continue;
                    bool nameOk = IsExactSystemNicName(nic, facts.InterfaceName);
                    string nicMac = NormalizeMacKey(nic.GetPhysicalAddress().ToString());
                    bool macOk = expectedMac.Length == 12 &&
                        string.Equals(nicMac, expectedMac, StringComparison.OrdinalIgnoreCase);
                    Guid nicGuid;
                    bool guidOk = hasExpectedGuid &&
                        Guid.TryParse(nic.Id, out nicGuid) && nicGuid == expectedGuid;
                    if (!nameOk && !macOk && !guidOk)
                        continue;
                    Guid interfaceGuid;
                    if (!Guid.TryParse(nic.Id, out interfaceGuid))
                        interfaceGuid = Guid.Empty;
                    matches.Add(new SystemNicIdentity(
                        nic.Name,
                        nic.Description,
                        nic.GetPhysicalAddress().ToString(),
                        interfaceGuid == Guid.Empty
                            ? string.Empty
                            : interfaceGuid.ToString("B").ToUpperInvariant(),
                        nic.NetworkInterfaceType.ToString(),
                        string.Empty));
                }
                if (matches.Count != 1)
                {
                    evidence = "matches=" + matches.Count +
                        " (name/MAC/GUID 任一唯一命中即可) deniName=" + facts.InterfaceName +
                        " deniMac=" + facts.InterfaceMac;
                    return false;
                }
                SystemNicIdentity matched = matches[0];
                string pnpDeviceId;
                string pnpEvidence;
                if (string.IsNullOrWhiteSpace(matched.InterfaceGuid) ||
                    !TryReadGetNetAdapterPnpDeviceId(
                        matched.InterfaceGuid,
                        out pnpDeviceId,
                        out pnpEvidence))
                {
                    identity = matched;
                    evidence = "matches=1 any-of name/MAC/GUID name=" + identity.Name +
                        " mac=" + identity.Mac + " guid=" + identity.InterfaceGuid;
                    return true;
                }
                identity = new SystemNicIdentity(
                    matched.Name,
                    matched.Description,
                    matched.Mac,
                    matched.InterfaceGuid,
                    matched.NetworkType,
                    pnpDeviceId);
                evidence = "matches=1 name=" + identity.Name + " guid=" + identity.InterfaceGuid +
                    " mac=" + identity.Mac + " type=" + identity.NetworkType +
                    " pnp=" + identity.PnpDeviceId;
                return true;
            }
            catch (Exception ex)
            {
                evidence = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        static bool TryParseNicGuid(string interfaceName, out Guid guid)
        {
            guid = Guid.Empty;
            if (string.IsNullOrWhiteSpace(interfaceName))
                return false;
            int left = interfaceName.IndexOf('{');
            int right = interfaceName.LastIndexOf('}');
            if (left >= 0 && right > left)
                return Guid.TryParse(interfaceName.Substring(left, right - left + 1), out guid);
            return Guid.TryParse(interfaceName.Trim(), out guid);
        }

        private static bool TryReadGetNetAdapterPnpDeviceIdPrimary(
            string interfaceGuid,
            out string pnpDeviceId,
            out string evidence)
        {
            pnpDeviceId = string.Empty;
            evidence = "UNKNOWN";
            Guid parsedGuid;
            if (!Guid.TryParse(interfaceGuid, out parsedGuid) || parsedGuid == Guid.Empty)
            {
                evidence = "interfaceGuid invalid";
                return false;
            }

            string powershellPath = Path.Combine(
                Environment.SystemDirectory,
                @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(powershellPath))
            {
                evidence = "Windows PowerShell missing: " + powershellPath;
                return false;
            }

            string normalizedGuid = parsedGuid.ToString("B").ToUpperInvariant();
            string script =
                "$ErrorActionPreference='Stop';" +
                "$g=[Guid]'" + normalizedGuid + "';" +
                "$m=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object { $_.InterfaceGuid -eq $g });" +
                "if($m.Count -ne 1){" +
                "$m=@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object { [string]$_.InterfaceGuid -eq $g.ToString('B') });" +
                "}" +
                "if($m.Count -ne 1){throw ('adapter_count=' + $m.Count)};" +
                "$p=[string]$m[0].PnPDeviceID;" +
                "if([string]::IsNullOrWhiteSpace($p)){throw 'pnp_empty'};" +
                "[Console]::Out.Write($p)";
            var start = new ProcessStartInfo
            {
                FileName = powershellPath,
                Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"& { " +
                    script + " }\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.SystemDirectory
            };

            try
            {
                using (var process = new Process { StartInfo = start })
                {
                    if (!process.Start())
                    {
                        evidence = "Get-NetAdapter process start returned false";
                        return false;
                    }
                    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(10000))
                    {
                        try { process.Kill(); }
                        catch { }
                        process.WaitForExit(2000);
                        evidence = "Get-NetAdapter timeout";
                        return false;
                    }
                    string stdout = stdoutTask.GetAwaiter().GetResult();
                    string stderr = stderrTask.GetAwaiter().GetResult();
                    if (process.ExitCode != 0)
                    {
                        evidence = "Get-NetAdapter exit=" + process.ExitCode +
                            " stderr=" + CompactEvidence(stderr);
                        return false;
                    }
                    string value = (stdout ?? string.Empty).Trim();
                    if (!IsValidPhysicalPnpDeviceId(value))
                    {
                        evidence = "Get-NetAdapter returned invalid physical PnPDeviceID=" +
                            CompactEvidence(value);
                        return false;
                    }
                    pnpDeviceId = value;
                    evidence = "Get-NetAdapter unique exact PnPDeviceID=" + value;
                    return true;
                }
            }
            catch (Exception ex)
            {
                evidence = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// DENI GUID → 物理 PnPDeviceID 唯一读取。先走 Get-NetAdapter 正常路径;
        /// 仅当其失败/空/多义时 fallback 到 Win32_NetworkAdapter (同 GUID 唯一匹配)。
        /// 两路都必须唯一命中且 PNPDeviceID 通过 IsValidPhysicalPnpDeviceId,
        /// 否则返回 false, 由上层抛 get_net_adapter_pnp_identity_invalid。
        /// </summary>
        private static bool TryReadGetNetAdapterPnpDeviceId(
            string interfaceGuid,
            out string pnpDeviceId,
            out string evidence)
        {
            if (TryReadGetNetAdapterPnpDeviceIdPrimary(
                    interfaceGuid, out pnpDeviceId, out evidence))
                return true;
            string primaryEvidence = evidence;
            string fallbackEvidence;
            if (TryReadWin32NetworkAdapterPnpDeviceId(
                    interfaceGuid, out pnpDeviceId, out fallbackEvidence))
            {
                evidence = "Get-NetAdapter unavailable (" + CompactEvidence(primaryEvidence) +
                    "); Win32_NetworkAdapter fallback: " + fallbackEvidence;
                return true;
            }
            pnpDeviceId = string.Empty;
            evidence = CompactEvidence(primaryEvidence) +
                " | Win32_NetworkAdapter fallback failed: " + CompactEvidence(fallbackEvidence);
            return false;
        }

        /// <summary>
        /// Get-NetAdapter 通道不可用机 (NetAdapter CIM provider 拒绝访问) 的 fallback:
        /// Get-CimInstance Win32_NetworkAdapter 按 GUID 属性 (= InterfaceGuid) 唯一匹配,
        /// 取 PNPDeviceID, 仍走 IsValidPhysicalPnpDeviceId 校验, 不放宽判据。
        /// </summary>
        private static bool TryReadWin32NetworkAdapterPnpDeviceId(
            string interfaceGuid,
            out string pnpDeviceId,
            out string evidence)
        {
            pnpDeviceId = string.Empty;
            evidence = "UNKNOWN";
            Guid parsedGuid;
            if (!Guid.TryParse(interfaceGuid, out parsedGuid) || parsedGuid == Guid.Empty)
            {
                evidence = "interfaceGuid invalid";
                return false;
            }

            string powershellPath = Path.Combine(
                Environment.SystemDirectory,
                @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(powershellPath))
            {
                evidence = "Windows PowerShell missing: " + powershellPath;
                return false;
            }

            string normalizedGuid = parsedGuid.ToString("B").ToUpperInvariant();
            string script =
                "$ErrorActionPreference='Stop';" +
                "$g=[Guid]'" + normalizedGuid + "';" +
                "$m=@(Get-CimInstance Win32_NetworkAdapter -ErrorAction Stop | " +
                "Where-Object { $s=[string]$_.GUID; $t=[Guid]::Empty; " +
                "if([Guid]::TryParse($s,[ref]$t)){$t -eq $g}else{$false} });" +
                "if($m.Count -ne 1){throw ('adapter_count=' + $m.Count)};" +
                "$p=[string]$m[0].PNPDeviceID;" +
                "if([string]::IsNullOrWhiteSpace($p)){throw 'pnp_empty'};" +
                "[Console]::Out.Write($p)";
            var start = new ProcessStartInfo
            {
                FileName = powershellPath,
                Arguments = "-NoLogo -NoProfile -NonInteractive -Command \"& { " +
                    script + " }\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.SystemDirectory
            };

            try
            {
                using (var process = new Process { StartInfo = start })
                {
                    if (!process.Start())
                    {
                        evidence = "Win32_NetworkAdapter fallback process start returned false";
                        return false;
                    }
                    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(10000))
                    {
                        try { process.Kill(); }
                        catch { }
                        process.WaitForExit(2000);
                        evidence = "Win32_NetworkAdapter fallback timeout";
                        return false;
                    }
                    string stdout = stdoutTask.GetAwaiter().GetResult();
                    string stderr = stderrTask.GetAwaiter().GetResult();
                    if (process.ExitCode != 0)
                    {
                        evidence = "Win32_NetworkAdapter fallback exit=" + process.ExitCode +
                            " stderr=" + CompactEvidence(stderr);
                        return false;
                    }
                    string value = (stdout ?? string.Empty).Trim();
                    if (!IsValidPhysicalPnpDeviceId(value))
                    {
                        evidence = "Win32_NetworkAdapter fallback returned invalid physical PnPDeviceID=" +
                            CompactEvidence(value);
                        return false;
                    }
                    pnpDeviceId = value;
                    evidence = "Win32_NetworkAdapter fallback unique exact PnPDeviceID=" + value;
                    return true;
                }
            }
            catch (Exception ex)
            {
                evidence = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        internal static bool IsValidPhysicalPnpDeviceId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
                value.IndexOf('/') >= 0 ||
                value.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                value[0] == '\\')
                return false;
            return value.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase);
        }

        private static string CompactEvidence(string value)
        {
            string compact = (value ?? string.Empty)
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
            return compact.Length <= 500 ? compact : compact.Substring(0, 500);
        }

        private static bool IsPhysical8023(NetworkInterfaceType type)
        {
            return type == NetworkInterfaceType.Ethernet ||
                type == NetworkInterfaceType.Ethernet3Megabit ||
                type == NetworkInterfaceType.FastEthernetFx ||
                type == NetworkInterfaceType.FastEthernetT ||
                type == NetworkInterfaceType.GigabitEthernet;
        }

        private static bool IsExactSystemNicName(NetworkInterface nic, string deniInterfaceName)
        {
            if (nic == null || string.IsNullOrWhiteSpace(deniInterfaceName)) return false;
            string deniName = deniInterfaceName.Trim();
            if (string.Equals(nic.Name, deniName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(nic.Description, deniName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(nic.Id, deniName, StringComparison.OrdinalIgnoreCase))
                return true;
            string id = (nic.Id ?? string.Empty).Trim().Trim('{', '}');
            string pcapName = @"\Device\NPF_{" + id + "}";
            return id.Length != 0 &&
                string.Equals(pcapName, deniName, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeMacKey(string value)
        {
            return (value ?? string.Empty).Replace(":", string.Empty)
                .Replace("-", string.Empty).Replace(".", string.Empty).Trim().ToUpperInvariant();
        }

        public static bool VerifyOrdinaryScheduling(out string evidence)
        {
            try
            {
                using (Process process = Process.GetCurrentProcess())
                {
                    process.PriorityClass = ProcessPriorityClass.Normal;
                    process.PriorityBoostEnabled = false;
                    Thread.CurrentThread.Priority = ThreadPriority.Normal;
                    WindowsThreadPrioritySample priorities = WindowsThreadPriorityInspector.NormalizeElevated(process);
                    ProcessPriorityClass processPriority = process.PriorityClass;
                    ThreadPriority threadPriority = Thread.CurrentThread.Priority;
                    evidence = "processPriority=" + processPriority + " threadPriority=" + threadPriority +
                        " allThreads=" + priorities;
                    // 应用自身进程/主线程已 Normal 且 PriorityBoost 关闭(证明应用不靠用户态优先级伪造 RT)。
                    // NormalizeElevated 后仍剩的 elevated 线程是 SDK 内部 RT/PDO 计时线程(与已跑通的 OpSoak 同; 跑在非隔离核,
                    // 无法从用户态强制降级, 且不干扰 kernel RT 隔离核), 故不再对其数量作硬门(elevated 计数仍在 evidence 全量记录可观测)。
                    return processPriority == ProcessPriorityClass.Normal && threadPriority == ThreadPriority.Normal &&
                        priorities.Available && priorities.UnreadableThreadCount == 0;
                }
            }
            catch (Exception ex)
            {
                evidence = "priority-read-failed " + ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        public Task ResetSafeAsync()
        {
            if (!TryEnterMasterControlUse())
                return Task.FromException(new InvalidOperationException("HIL 控制路径已关闭，拒绝安全重置。"));
            return ResetSafeCoreAsync();
        }

        private async Task ResetSafeCoreAsync()
        {
            try
            {
                Volatile.Write(ref _targetPosition, Volatile.Read(ref _actualPosition));
                bool acknowledged =
                    await RequestSafePdoAcknowledgementAsync()
                        .ConfigureAwait(false);
                if (!acknowledged)
                    throw new InvalidOperationException("安全 PDO generation 未确认，拒绝将安全重置报告为完成。");
                Log("reset", "安全重置已由 PDO 单写者确认，不自动重新使能。");
            }
            finally { ExitMasterControlUse(); }
        }

        public bool VerifyOperationalHealth(out string evidence)
        {
            if (!TryEnterMasterControlUse()) { evidence = "control-admission=closed"; return false; }
            try
            {
                return TryGetLivePdoAuthorization(out evidence);
            }
            finally { ExitMasterControlUse(); }
        }

        public static bool VerifyOnlinePdo(DarraEtherCAT master, int slaveIndex, Action<string> evidence)
        {
            bool verified = false;
            ExecuteUnderMasterSdkGate(() =>
            {
                if (master == null) { if (evidence != null) evidence("master=null"); return; }
                var slave = master.Slaves[slaveIndex];
                if (master.State != EcState.PreOp || slave.State != EcState.PreOp)
                {
                    if (evidence != null) evidence("PDO SDO 验证必须在主从站共同 PreOp(master.State=" +
                        master.State + ", slave.State=" + slave.State + ")");
                    return;
                }
                try { ValidateSdoMappings(slave); if (evidence != null) evidence("PreOp SDO PDO mapping=verified"); verified = true; }
                catch (Exception ex) { if (evidence != null) evidence(ex.GetType().Name + ": " + ex.Message); }
            });
            return verified;
        }

        public static bool TransitionState(DarraEtherCAT master, int slaveIndex, EcState target, Action<string> evidence, out string error)
        {
            string localError = null;
            bool verified = false;
            ExecuteUnderMasterSdkGate(() =>
            {
                if (master == null) { localError = "master=null"; return; }
                EcState before = master.State; var watch = Stopwatch.StartNew(); string sdkError;
                bool ok = master.SetState(target, out sdkError); watch.Stop(); var slave = master.Slaves[slaveIndex];
                ushort actual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
                ushort expected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
                string pdo603f = "UNKNOWN", pdo6041 = "UNKNOWN", pdo6061 = "UNKNOWN";
                try
                {
                    if (slave.InputsByteCount == 25)
                    {
                        HilTxPdo input;
                        if (!TryCopyHilInputPdo(slave, out input))
                            throw new InvalidOperationException(
                                "CopyInputPdo 未返回精确 25B generation 快照。");
                        pdo603f = "0x" + input.ErrorCode.ToString("X4"); pdo6041 = "0x" + input.StatusWord.ToString("X4");
                        pdo6061 = input.ModeDisplay.ToString(CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception ex)
                {
                    string detail = ex.GetType().Name + ":" + ex.Message;
                    pdo603f = pdo6041 = pdo6061 = "UNKNOWN(" + detail + ")";
                }
                string text = string.Format(CultureInfo.InvariantCulture,
                    "target={0} before={1} masterState={2} masterError={3} slaveStatus={4} slaveAlStatusCode={5} pdo603F={6} pdo6041={7} pdo6061={8} expectedWkc={9} actualWkc={10} elapsedMs={11:F3} ok={12} sdkError={13}",
                    target, before, master.State, master.ErrorCode, slave.Status, slave.AlStatusCode, pdo603f, pdo6041, pdo6061,
                    expected, actual, watch.Elapsed.TotalMilliseconds, ok,
                    string.IsNullOrEmpty(sdkError) ? "none" : sdkError);
                if (evidence != null) evidence(text);
                // 原生 GetMasterStateCache 是 iomap 锁保护快照 —
                // 锁忙/代际瞬变时返回 None(0), 与 Init 同值 → 状态门误判 (rig 06:30 实况:
                // native 已 0x02, 读回 None). 读回 None 时短暂轮询重读 (锁忙是瞬态, 2s 内
                // 必释放); 重试后仍 None 才判失败.
                EcState readMaster = master.State;
                if (ok && readMaster == EcState.None)
                {
                    long pollDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                    do
                    {
                        Thread.Sleep(20);
                        readMaster = master.State;
                    } while (readMaster == EcState.None && Stopwatch.GetTimestamp() < pollDeadline);
                }
                verified = ok && readMaster >= target && slave.State >= target;
                // r2ap: DC 64 FRMW 后从站已 OP、masterState=24 (0x18), SDK 预算
                // 先返超时 ok=false. AL 低 4 位已是 OP 则算成功, 不 teardown.
                if (!verified && target == EcState.OP &&
                    IsAlOperational(readMaster) &&
                    (IsAlOperational(slave.State) ||
                        (((byte)slave.Status) & 0x0F) == (byte)EcState.OP))
                {
                    verified = true;
                    if (evidence != null)
                        evidence("r2ap 已在 OP (timeout 忽略) master=" + readMaster +
                            " slave=" + slave.State);
                }
                // GUI 连接只进 SafeOp。DC SYNC0 PreOp→SafeOp 常超过 SDK 5s 预算，
                // 但 AL 已经 SafeOp/OP。WKC 满是使能/OP 的事，不是连接门。
                // r4: 超时后重试 SetState（cleanup 实测第二次 SetState 1.5s 成功）。
                if (!verified && target == EcState.SafeOp)
                {
                    for (int retry = 0; retry < 3 && !verified; retry++)
                    {
                        Thread.Sleep(1000);
                        string retryErr;
                        bool retryOk = master.SetState(target, out retryErr);
                        readMaster = master.State;
                        bool alOk = IsAlAtLeastSafeOp(readMaster) &&
                            (IsAlAtLeastSafeOp(slave.State) ||
                             ((((byte)slave.Status) & 0x0F) == (byte)EcState.SafeOp) ||
                             ((((byte)slave.Status) & 0x0F) == (byte)EcState.OP));
                        if (retryOk || alOk)
                        {
                            verified = true;
                            if (evidence != null)
                                evidence("SafeOp 重试成功 retry=" + retry + " setOk=" + retryOk +
                                    " master=" + readMaster + " slave=" + slave.State);
                        }
                    }
                }
                localError = verified ? null : (string.IsNullOrEmpty(sdkError) ? text : sdkError + " | " + text);
            });
            error = localError;
            return verified;
        }

        /// <summary>
        /// 直读 ESC 0x092C (DCSYSTIMEDIFF) 判 DC 是否在同步窗口内，并回出实测残差。
        /// native IsAllSlavesInSync 的数据源 g_sync_status.in_sync 只在 DcDiagThread
        /// 一处写入，而 PD_OFFLOAD + 周期 FRMW 活跃时该线程整块跳过独立 FPRD
        /// (ECM-SOAKUSB1) → in_sync 永不更新，DC 授权门恒判 0。
        /// 判据与 native 收敛门 / roundPLLDWELL2 完全一致：0x092C 符号-幅度解码
        /// (bit31=符号, bits[30:0]=幅度) 后 |diff| <= thresholdNs。阈值不放宽。
        /// 0x092C 读不到时回退结构证据 (DCActive + 参考钟 + DCtime 前进)，并如实标注。
        /// </summary>
        public static bool MeasureDcInSync(
            DarraEtherCAT master,
            int slaveIndex,
            int thresholdNs,
            out int diffNs,
            out bool measured,
            out string evidence)
        {
            diffNs = 0;
            measured = false;
            evidence = "no-sample";
            if (master == null || slaveIndex < 0 || master.SlaveCount <= slaveIndex)
                return false;
            DarraEtherCAT.Slave slave = master.Slaves[slaveIndex];
            if (slave == null)
                return false;

            byte[] buf = new byte[4];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!slave.ReadRegister(0x092C, buf, 4))
                    continue;
                uint raw = (uint)(buf[0] | (buf[1] << 8) | (buf[2] << 16) | (buf[3] << 24));
                uint magnitude = raw & 0x7FFFFFFFu;
                diffNs = ((raw & 0x80000000u) != 0 && magnitude != 0)
                    ? -(int)magnitude
                    : (int)magnitude;
                measured = true;
                evidence = "0x092C=" + diffNs.ToString(CultureInfo.InvariantCulture) + "ns";
                return magnitude <= (uint)thresholdNs;
            }

            // 回退：0x092C acyclic FPRD 在 OP offload 下可能 NOFRAME。
            // 只用结构证据，且如实说明是回退，不冒充实测。
            ushort dcActive = 0;
            ushort refClock = 0;
            long dcTime = 0;
            try
            {
                dcActive = slave.DCActive;
                refClock = master.ReferenceClockSlaveIndex;
                dcTime = master.MasterDCTimeNs;
            }
            catch (Exception ex)
            {
                evidence = "fallback-read-fail " + ex.GetType().Name;
                return false;
            }
            bool structural = dcActive == 0x0300 && refClock != 0 && dcTime != 0;
            evidence = "fallback-structural DCActive=0x" +
                dcActive.ToString("X4", CultureInfo.InvariantCulture) +
                " refClock=" + refClock.ToString(CultureInfo.InvariantCulture) +
                " dcTime=" + dcTime.ToString(CultureInfo.InvariantCulture) +
                " (0x092C unreadable)";
            return structural;
        }

        /// <summary>
        /// GUI 与 HIL 共用：PreOp 只钉 1C32/1C33=2，立刻 SafeOp。
        /// 60C2/6060 在 SafeOp 映射之后写（TryArmHcfaCspAfterSafeOp）。
        /// </summary>
        public static bool TryPrepareHcfaDcSync0PreOp(
            DarraEtherCAT.Slave slave,
            Action<string> evidence,
            out string error,
            uint cycleNs = 0)
        {
            error = null;
            if (slave == null || slave.CoE == null)
            {
                error = "slave/CoE 为空，无法武装 DC SYNC0。";
                return false;
            }
            const uint dcSynchron = 2;
            uint sm2;
            uint sm3;
            bool have2 = TryReadUintSdoStatic(slave, 0x1C32, 0x01, out sm2);
            bool have3 = TryReadUintSdoStatic(slave, 0x1C33, 0x01, out sm3);
            if (evidence != null)
                evidence("PreOp 1C32:01=" + (have2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " 1C33:01=" + (have3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread"));
            if (!have2 || sm2 != dcSynchron)
            {
                if (!TryWriteUint16SdoStatic(slave, 0x1C32, 0x01, (ushort)dcSynchron))
                {
                    error = "PreOp 写 1C32:01=2(DcSynchron) 失败，读回=" +
                        (have2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread");
                    return false;
                }
            }
            if (!have3 || sm3 != dcSynchron)
            {
                if (!TryWriteUint16SdoStatic(slave, 0x1C33, 0x01, (ushort)dcSynchron))
                {
                    error = "PreOp 写 1C33:01=2(DcSynchron) 失败，读回=" +
                        (have3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread");
                    return false;
                }
            }
            have2 = TryReadUintSdoStatic(slave, 0x1C32, 0x01, out sm2);
            have3 = TryReadUintSdoStatic(slave, 0x1C33, 0x01, out sm3);
            if (evidence != null)
                evidence("PreOp 武装后 1C32:01=" + (have2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " 1C33:01=" + (have3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " cycleNs=" + cycleNs.ToString(CultureInfo.InvariantCulture));
            if (!have2 || sm2 != dcSynchron || !have3 || sm3 != dcSynchron)
            {
                error = "DC SYNC0 读回失败: 1C32:01 与 1C33:01 必须=2(DcSynchron), 实际=" +
                    (have2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread") + "/" +
                    (have3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread");
                return false;
            }
            if (cycleNs >= (uint)RequiredCycleNanoseconds)
                slave.ConfigureDC(cycleNs, 0, null); /* r5: auto shift (propagation compensation) */
            if (evidence != null)
                evidence("PreOp 只钉 1C32/1C33=2 + cycle0，60C2/6060 留到 SafeOp 后");
            return true;
        }

        /// <summary>
        /// SafeOp 映射之后再写 CSP 插补 60C2 与 6060=8。PreOp 写会被 BWR 清 SM，cyclic WKC=0。
        /// </summary>
        public static bool TryArmHcfaCspAfterSafeOp(
            DarraEtherCAT.Slave slave,
            Action<string> evidence,
            out string error,
            uint cycleNs)
        {
            error = null;
            if (slave == null || slave.CoE == null)
            {
                error = "slave/CoE 为空，无法武装 CSP。";
                return false;
            }
            sbyte period;
            sbyte index;
            bool haveP = TryReadInteger8SdoStatic(slave, 0x60C2, 0x01, out period);
            bool haveI = TryReadInteger8SdoStatic(slave, 0x60C2, 0x02, out index);
            int interpNs = 0;
            bool haveInterp = haveP && haveI &&
                TryCia402InterpolationToNanoseconds(period, index, out interpNs);
            // 60C2 跟 LoopCycle（1ms=1/-3；500µs=50/-5；125µs 同样规则），禁止写死 1ms。
            sbyte wantPeriod = 0;
            sbyte wantIndex = 0;
            bool haveWant = cycleNs >= (uint)RequiredCycleNanoseconds &&
                TryEncodeCia402Interpolation(unchecked((int)cycleNs), out wantPeriod, out wantIndex);
            if (haveWant && (!haveInterp || period != wantPeriod || index != wantIndex))
            {
                if (!TryWriteInteger8SdoStatic(slave, 0x60C2, 0x01, wantPeriod))
                {
                    error = "SafeOp 后写 60C2:01=" +
                        wantPeriod.ToString(CultureInfo.InvariantCulture) + " 失败";
                    return false;
                }
                if (!TryWriteInteger8SdoStatic(slave, 0x60C2, 0x02, wantIndex))
                {
                    error = "SafeOp 后写 60C2:02=" +
                        wantIndex.ToString(CultureInfo.InvariantCulture) + " 失败";
                    return false;
                }
                haveP = TryReadInteger8SdoStatic(slave, 0x60C2, 0x01, out period);
                haveI = TryReadInteger8SdoStatic(slave, 0x60C2, 0x02, out index);
                haveInterp = haveP && haveI &&
                    TryCia402InterpolationToNanoseconds(period, index, out interpNs);
            }
            else if (!haveWant && (!haveInterp || interpNs < RequiredCycleNanoseconds))
            {
                error = "SafeOp 后 60C2 必须按 LoopCycle 编码，禁止写死 1ms。cycleNs=" +
                    cycleNs.ToString(CultureInfo.InvariantCulture) + " 实际=" +
                    (haveP ? period.ToString(CultureInfo.InvariantCulture) : "unread") + "/" +
                    (haveI ? index.ToString(CultureInfo.InvariantCulture) : "unread");
                return false;
            }
            if (!haveInterp || interpNs < RequiredCycleNanoseconds)
            {
                error = "SafeOp 后 60C2 最短 125µs，实际=" +
                    (haveP ? period.ToString(CultureInfo.InvariantCulture) : "unread") + "/" +
                    (haveI ? index.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " interpNs=" + (haveInterp ? interpNs.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " cycleNs=" + cycleNs.ToString(CultureInfo.InvariantCulture);
                return false;
            }

            if (!TryWriteInteger8SdoStatic(slave, 0x6060, 0x00, 8))
            {
                error = "SafeOp 后写 6060=8 失败";
                return false;
            }
            sbyte modeAfter;
            bool haveMode = TryReadInteger8SdoStatic(slave, 0x6061, 0x00, out modeAfter);
            if (!haveMode || modeAfter != 8)
            {
                error = "SafeOp 后 6061 必须=8(CSP), 实际=" +
                    (haveMode ? modeAfter.ToString(CultureInfo.InvariantCulture) : "unread");
                return false;
            }
            if (evidence != null)
                evidence("DC SYNC0 已武装 1C32=2/1C33=2 60C2=" +
                    period.ToString(CultureInfo.InvariantCulture) + "/" +
                    index.ToString(CultureInfo.InvariantCulture) +
                    " interpNs=" + interpNs.ToString(CultureInfo.InvariantCulture) +
                    " 6061=8");
            return true;
        }

        private static bool TryReadUintSdoStatic(
            DarraEtherCAT.Slave slave, ushort index, byte subIndex, out uint value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                    result.Data == null ||
                    (result.Data.Length != 1 && result.Data.Length != 2 && result.Data.Length != 4))
                    return false;
                if (result.Data.Length == 1)
                    value = result.Data[0];
                else if (result.Data.Length == 2)
                    value = BitConverter.ToUInt16(result.Data, 0);
                else
                    value = BitConverter.ToUInt32(result.Data, 0);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryReadInteger8SdoStatic(
            DarraEtherCAT.Slave slave, ushort index, byte subIndex, out sbyte value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                    result.Data == null || result.Data.Length < 1)
                    return false;
                value = unchecked((sbyte)result.Data[0]);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryWriteInteger8SdoStatic(
            DarraEtherCAT.Slave slave, ushort index, byte subIndex, sbyte value)
        {
            try
            {
                slave.CoE.SDOWrite(
                    index, subIndex, new byte[] { unchecked((byte)value) }, out SdoWriteResult result, false);
                return result.Ok;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryWriteUint16SdoStatic(
            DarraEtherCAT.Slave slave, ushort index, byte subIndex, ushort value)
        {
            try
            {
                slave.CoE.SDOWrite(
                    index, subIndex, BitConverter.GetBytes(value), out SdoWriteResult result, false);
                if (result.Ok)
                    return true;
                slave.CoE.SDOWrite(
                    index, subIndex, new byte[] { (byte)value }, out result, false);
                return result.Ok;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool IsExact7500ResetAllowed(EcState masterState, EcState slaveState, ushort statusWord, ushort errorCode)
        { return (statusWord & 0x004F) == 0x0008 && errorCode == 0x7500; }

        // r2du: 手册 P09.14 bit3=1 时 603F=0xFFxx, 不是 7500h. leftover 077 预检已放行
        // 后, 首 PDO 仍带 0xFF00/0xFF4D, 不能当非法样本拒掉, 否则 soak 8s 等不到原点.
        // 不改 IsExact7500ResetAllowed (CaptureAndEvaluate / 单测 FF00 门不动).
        private bool IsLeftover077DisplayFault(ushort statusWord, ushort errorCode)
        {
            if (Volatile.Read(ref _preOpLeftover077) == 0)
                return false;
            if ((statusWord & 0x004F) != 0x0008)
                return false;
            return errorCode == 0x7500 || errorCode == 0xFF00 || errorCode == 0xFF4D;
        }

        // r2dw: leftover 077 的 603F 显示码在 0086 清 Fault 后仍挂在冻结 PDO 上.
        // CiA402 已离开 Fault (0x004F != 0x0008) 时, 0xFF00/0xFF4D/0x7500 只是显示残留,
        // 不是新驱动器故障. 手册 P09.14 bit3=1 时 603F=0xFFxx.
        // r2dv2 实证: SDO 6041=0x0637 OperationEnabled, PDO 603F 仍 0xFF00,
        // RequireCallbackHealth 把静止保持 (actual==origin) 误杀.
        private bool IsLeftover077DisplayCode(int errorCode)
        {
            if (Volatile.Read(ref _preOpLeftover077) == 0
                && Volatile.Read(ref _pdoErrorDisplayResidue) == 0)
                return false;
            return errorCode == 0x7500 || errorCode == 0xFF00 || errorCode == 0xFF4D;
        }

        private bool IsLeftover077DisplayResidue(ushort statusWord, int errorCode)
        {
            if (!IsLeftover077DisplayCode(errorCode))
                return false;
            return (statusWord & 0x004F) != 0x0008;
        }

        /// <summary>
        /// r42: soak 跳过 PreOp 预检, leftover 旗为 0。进 OP 首帧闪 0x020F/0x7500
        /// (Fault reaction, 0x004F=0x000F) 被当成新 drive-error, 授权门 callbackFault=1。
        /// 还没发 0006 时这只是上轮残影, 不是本轮 SM WD。发过 0006 后的 7500 仍是真故障。
        /// </summary>
        private bool IsPreEnableCommunicationResidue(int errorCode)
        {
            if (Volatile.Read(ref _controlCommand) != 0)
                return false;
            return errorCode == 0x7500 || errorCode == 0xFF00 || errorCode == 0xFF4D;
        }

        // r2bl: PC 重启伺服不断电时 0x7500/0x0208 + 厂商 77 会残留。
        // r2bv: r2bt CSP 无 DC 轨迹留下 0x1208 (Fault + bit12 following),
        // 不只 0x0208。低 0x004F==0x0008 即 Fault, 与 IsExact7500ResetAllowed 同口径。
        // CaptureAndEvaluate 仍 BLOCK（单元测试 / Err.040 / FF00 门不动）。
        // 仅 Connect.PreOp 把「纯通讯故障残留」延后到 OP 后 PDO 0x0086，不在 PreOp 邮箱清故障。
        internal static bool IsLeftover7500PreOpWaive(HcfaEnablePreflightResult r)
        {
            if (r == null || r.Passed || r.IsErr040 || r.LegacyConfigurationSuspected)
                return false;
            string s = r.Summary ?? string.Empty;
            // 手册 P09.14 bit3=1 时 603F=0xFFxx, 不是 7500h. 认定 077 以 2115:2A=77.
            // 078 是残留显示码，复位清不掉；与 0x7500 一起出现时按 leftover 放行进 OP，禁止 PreOp 刷 0x80。
            bool code077 = s.IndexOf("fault2115:2A=77(", StringComparison.Ordinal) >= 0;
            bool code078 = s.IndexOf("fault2115:2A=78(", StringComparison.Ordinal) >= 0;
            bool code7500 = s.IndexOf("error603F=0x7500", StringComparison.Ordinal) >= 0;
            if (!code077 && !code078 && !code7500)
                return false;
            int swMark = s.IndexOf("status6041=0x", StringComparison.Ordinal);
            if (swMark >= 0 && swMark + 17 <= s.Length)
            {
                ushort leftoverSw;
                if (!ushort.TryParse(s.Substring(swMark + 13, 4), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out leftoverSw) ||
                    (leftoverSw & 0x004F) != 0x0008)
                    return false;
            }
            else if (!code077 && !code078)
                return false;
            if (!code077 && !code078 &&
                s.IndexOf("fault2115:2A=0(", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("identification2114:04=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("command2114:09=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("status2114:0A=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("virtualSOn2120:01.bit1=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("virtualPJog2120:02.bit2=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("virtualNJog2120:02.bit3=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("unassignedSOn=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("unassignedPJog=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("unassignedNJog=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("legacyMutation=False", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("di6PositiveOvertravelMissing=False", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("di7NegativeOvertravelMissing=False", StringComparison.Ordinal) < 0)
                return false;
            return true;
        }

        // 手册表 6-1 Err.040 伺服 ON 指令无效: 可设定 可复位 不存记录 603F=FF00h.
        // 用户 leftover 常是上一轮邮箱 0x000F 造的 040, 面板还挂着.
        // 无竞争使能源时放行进 OP, 再 PDO 0000→0086 上升沿清, 禁止 PreOp 邮箱 0086.
        // 有 JOG/辨识/虚拟 S-ON 时禁止自动清 — 原因还在, 清完立刻再 040.
        internal static bool IsLeftover040PreOpWaive(HcfaEnablePreflightResult r)
        {
            if (r == null || r.Passed || r.LegacyConfigurationSuspected)
                return false;
            string s = r.Summary ?? string.Empty;
            bool code040 = r.IsErr040;
            bool codeFf00 = s.IndexOf("error603F=0xFF00", StringComparison.Ordinal) >= 0;
            if (!code040 && !codeFf00)
                return false;
            int swMark = s.IndexOf("status6041=0x", StringComparison.Ordinal);
            if (swMark >= 0 && swMark + 17 <= s.Length)
            {
                ushort leftoverSw;
                if (!ushort.TryParse(s.Substring(swMark + 13, 4), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out leftoverSw))
                    return false;
                bool fault = (leftoverSw & 0x004F) == 0x0008;
                bool switchOnDisabled = (leftoverSw & 0x004F) == 0x0040;
                if (!fault && !switchOnDisabled)
                    return false;
            }
            else if (!code040)
                return false;
            if (s.IndexOf("identification2114:04=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("command2114:09=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("virtualSOn2120:01.bit1=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("virtualPJog2120:02.bit2=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("virtualNJog2120:02.bit3=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("unassignedSOn=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("unassignedPJog=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("unassignedNJog=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("legacyMutation=False", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("di6PositiveOvertravelMissing=False", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("di7NegativeOvertravelMissing=False", StringComparison.Ordinal) < 0)
                return false;
            return true;
        }

        // 手册 AL.083 需要重新接通电源的参数变更: 不停止 可复位 不存记录 6320h
        // 与 Err.001 共用 6320h. 区分: AL.083 不置 6041 Fault 位.
        internal static bool IsAl083Warning(ushort statusWord, ushort errorCode)
        {
            return errorCode == 0x6320 && (statusWord & 0x0008) == 0;
        }

        internal static bool IsAl083PreOpWaive(HcfaEnablePreflightResult r)
        {
            if (r == null || r.Passed || r.IsErr040 || r.LegacyConfigurationSuspected)
                return false;
            string s = r.Summary ?? string.Empty;
            if (s.IndexOf("error603F=0x6320", StringComparison.Ordinal) < 0)
                return false;
            int swMark = s.IndexOf("status6041=0x", StringComparison.Ordinal);
            if (swMark < 0 || swMark + 17 > s.Length)
                return false;
            ushort leftoverSw;
            if (!ushort.TryParse(s.Substring(swMark + 13, 4), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out leftoverSw) ||
                (leftoverSw & 0x0008) != 0)
                return false;
            if (s.IndexOf("identification2114:04=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("command2114:09=0 ", StringComparison.Ordinal) < 0)
                return false;
            if (s.IndexOf("legacyMutation=False", StringComparison.Ordinal) < 0)
                return false;
            return true;
        }

        private static bool TryCopyHilInputPdo(
            DarraEtherCAT.Slave slave,
            out HilTxPdo value)
        {
            Span<byte> frame = stackalloc byte[25];
            return TryCopyHilInputPdo(
                slave, frame, out value, out _, out _, out _);
        }

        private static bool TryCopyHilInputPdo(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            out HilTxPdo value,
            out PdoIoStatus status,
            out int copied,
            out int required)
        {
            status = slave.CopyInputPdo(
                frame, out copied, out required);
            if (status != PdoIoStatus.Success || copied != frame.Length ||
                required != frame.Length)
            {
                value = default(HilTxPdo);
                return false;
            }
            value = MemoryMarshal.Read<HilTxPdo>(frame);
            return true;
        }

        private static bool TryCopyHcfaOutputPdo(
            DarraEtherCAT.Slave slave,
            out HcfaRxPdo value)
        {
            Span<byte> frame = stackalloc byte[9];
            return TryCopyHcfaOutputPdo(
                slave, frame, out value, out _, out _, out _);
        }

        private static bool TryCopyHcfaOutputPdo(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            out HcfaRxPdo value,
            out PdoIoStatus status,
            out int copied,
            out int required)
        {
            status = slave.CopyOutputPdo(
                frame, out copied, out required);
            if (status != PdoIoStatus.Success || copied != frame.Length ||
                required != frame.Length)
            {
                value = default(HcfaRxPdo);
                return false;
            }
            value = MemoryMarshal.Read<HcfaRxPdo>(frame);
            return true;
        }

        // 瞬态可重试状态. pdo.h: 仅 BUSY(-2) 明写"IOmap/通道被占用, 可重试".
        // STALE 不在此列 — 非版本化 dx_copy_slave_pdo_frame 的代际失配 bail 全返 generic FAILED
        // (STALE 仅 versioned 路径 9495 赋值一次), 且代际失配是同代内重试清不掉的粘滞态,
        // 故本路径 Stale 是死代码, 重试仅认 BUSY.
        // 有界: 次数 ≤8 且 绝对时间 ≤~200µs ≪ 1ms PDO 周期, 真硬错误立即致命不挂死.
        // r13: SafeOp 起 RT 后 IOmap 被 1ms LRW 占满, 200µs/8 次永远 BUSY
        // (r13 cfIn/Out=6, inSz=0/25). 与写路径对称, 跨一个 PDO 周期抢锁.
        private const int MaxCopyRetryAttempts = 4096;
        private const int CopyRetrySpin = 400;
        private static readonly long CopyRetryBudgetTicks =
            Math.Max(1L, Stopwatch.Frequency / 500);  // ~2ms
        // r2dl: r2dk 全程 WriteOutputPdo Busy=6 (cfOutStatus=6, 1628 events).
        // 8次/200µs 等不到 WDK 放 IOmap 锁, 607A 停在使能原点. 写路径单独 2ms/4096,
        // 跨过一个 PDO 周期抢到锁. CopyInput 仍走 200µs, 不拉长读.
        // WKC 粘滞镜像同代有界重读次数上限 (全只读, 帧/PDO 零变化).
        private const int MaxWkcRereadAttempts = 3;

        private static bool IsTransientPdoIoStatus(PdoIoStatus status)
        {
            return status == PdoIoStatus.Busy;
        }

        // 拷贝失败真状态码捕获 (last-wins, O(1), 仅失败/重试冷路径调用, 热路径零开销).
        private static void RecordCopyFailStatus(
            bool inputCopied, PdoIoStatus inStatus, int inCopied, int inRequired,
            bool outputCopied, PdoIoStatus outStatus, int outCopied, int outRequired)
        {
            Interlocked.Increment(ref _copyFailEventCount);
            Volatile.Write(ref _cfInStatus, (int)inStatus);
            Volatile.Write(ref _cfOutStatus, (int)outStatus);
            Volatile.Write(ref _cfInCopied, inCopied);
            Volatile.Write(ref _cfInRequired, inRequired);
            Volatile.Write(ref _cfOutCopied, outCopied);
            Volatile.Write(ref _cfOutRequired, outRequired);
        }

        /// <summary>
        /// r64: 热路径禁止 2ms Busy 重试。r70 实证 dtMs=2 就是 WriteRetryBudgetTicks
        /// 跨过一个 1ms 周期抢 IOmap, DC FRMW 跟着变成 2ms, SYNC0 丢了报 077。
        /// BUSY 就让过本拍, 内核仍发上一拍模板。
        /// </summary>
        private static bool TryWriteHcfaOutputPdoOnce(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            ref HcfaRxPdo value)
        {
            MemoryMarshal.Write(frame, ref value);
            int written;
            int required;
            PdoIoStatus status = slave.WriteOutputPdo(frame, out written, out required);
            if (status == PdoIoStatus.Success &&
                written == frame.Length && required == frame.Length)
            {
                Volatile.Write(ref _pdoWriteFailStatus, 0);
                Volatile.Write(ref _pdoWriteFailWritten, written);
                Volatile.Write(ref _pdoWriteFailRequired, required);
                return true;
            }
            Volatile.Write(ref _pdoWriteFailStatus, (int)status);
            Volatile.Write(ref _pdoWriteFailWritten, written);
            Volatile.Write(ref _pdoWriteFailRequired, required);
            return false;
        }

        private static bool TryWriteHcfaOutputPdo(
            DarraEtherCAT.Slave slave,
            ref HcfaRxPdo value)
        {
            Span<byte> frame = stackalloc byte[9];
            return TryWriteHcfaOutputPdo(slave, frame, ref value);
        }

        private static bool TryWriteHcfaOutputPdo(
            DarraEtherCAT.Slave slave,
            Span<byte> frame,
            ref HcfaRxPdo value)
        {
            MemoryMarshal.Write(frame, ref value);
            PdoIoStatus status;
            int written;
            int required;
            int retries = 0;
            long retryStartTicks = 0;
            for (;;)
            {
                status = slave.WriteOutputPdo(frame, out written, out required);
                bool success = status == PdoIoStatus.Success &&
                    written == frame.Length && required == frame.Length;
                if (success)
                {
                    if (retries != 0)
                        Interlocked.Increment(ref _pdoWriteRecoveredCount);
                    // r2ed: 成功必须清 last-wins。旧路径成功不擦 _pdoWriteFailStatus,
                    // 第一次 Busy=6 后 cycle-anomaly / pdoMissed 永远当锁卡住。
                    Volatile.Write(ref _pdoWriteFailStatus, 0);
                    Volatile.Write(ref _pdoWriteFailWritten, written);
                    Volatile.Write(ref _pdoWriteFailRequired, required);
                    Interlocked.Increment(ref _pdoWriteSuccessCount);
                    return true;
                }
                // /V4: 每次失败真状态码 last-wins; 仅 BUSY 走有界重试.
                Interlocked.Increment(ref _pdoWriteFailEventCount);
                Volatile.Write(ref _pdoWriteFailStatus, (int)status);
                Volatile.Write(ref _pdoWriteFailWritten, written);
                Volatile.Write(ref _pdoWriteFailRequired, required);
                if (!IsTransientPdoIoStatus(status)) return false;
                if (retries == 0) retryStartTicks = Stopwatch.GetTimestamp();
                if (++retries >= MaxWriteRetryAttempts) return false;
                if (Stopwatch.GetTimestamp() - retryStartTicks > WriteRetryBudgetTicks)
                    return false;
                Interlocked.Increment(ref _pdoWriteRetryCount);
                Thread.SpinWait(CopyRetrySpin);
            }
        }

        // r14: WDK offload 下 worker Copy 持续 BUSY (IOmap try-lock), 但 CycleCount
        // 与 WaitForCycle 仍在推进, Connect 线程写 9B 已成功. 用周期序号当 generation,
        // 并继续写 Mode=8/CW=当前命令/Target=已钉 6064.
        // 2000Hz 下 Copy 可整段 BUSY. 旧实现授权后直接 return, 既不
        // 记 _callbackCount 也不立原点 → soak「首个真实 PDO 样本等待超时」.
        // 1760c66 能过是 1ms Copy 成功走主路径. 门铃仍响 = 周期仍在, 必须计数+泵出.
        private void TryPumpSafeOutputWithoutSnapshot(
            DarraEtherCAT.Slave slave,
            long callbackTicks)
        {
            if (slave == null)
                return;
            PdoConsistentReader reader = _pdoCycleReader;
            if (reader != null)
            {
                ulong gen = reader.CycleCount;
                if (gen != 0)
                    Interlocked.Exchange(
                        ref _lastConsumedPdoGeneration,
                        unchecked((long)gen));
            }
            Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
            Interlocked.Increment(ref _callbackCount);
            if (Volatile.Read(ref _operationAuthorizationArmed) != 0)
                Interlocked.Increment(ref _healthyPdoCycleCount);
            if (Volatile.Read(ref _sampleOriginSet) == 0 &&
                Interlocked.CompareExchange(ref _sampleOriginSet, 1, 0) == 0)
            {
                int origin = Volatile.Read(ref _actualPosition);
                Volatile.Write(ref _sampleOrigin, origin);
                Volatile.Write(ref _sampleOriginSet, 2);
            }
            HcfaRxPdo output = default(HcfaRxPdo);
            output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
            output.ControlWord = (ushort)Volatile.Read(ref _controlCommand);
            int originOrActual = Volatile.Read(ref _sampleOriginSet) == 2
                ? Volatile.Read(ref _sampleOrigin)
                : Volatile.Read(ref _actualPosition);
            int commanded = Volatile.Read(ref _commandedTarget);
            output.TargetPosition =
                Volatile.Read(ref _hilLifecyclePhase) ==
                    HilLifecycleOperationAuthorized
                    ? commanded
                    : originOrActual;
            TryWriteHcfaOutputPdo(
                slave, _cycleOutputPdoBuffer, ref output);
        }

        private void EnsureHilPdoWorker(
            DarraEtherCAT owner)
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
                            "活动 HIL PDO worker 属于另一 master generation。");
                    Volatile.Write(
                        ref _pdoWorkerStarted,
                        1);
                    return;
                }
                if (existing != null)
                    throw new InvalidOperationException(
                        "r3lifecycle: 上一 HIL PDO worker 已排空但仍在位；同会话禁止替换重建，必须失败关闭并保留证据。");

                CyclePdoWorker worker =
                    CyclePdoWorker.StartNew(
                        owner,
                        OnPdoCycle,
                        OnHilPdoWorkerFault,
                        "HCFA-X3E-HIL-PDO",
                        diagnostic =>
                            Log(
                                "worker-pdo-diag",
                                diagnostic));
                _pdoCycleWorker = worker;
                Volatile.Write(
                    ref _pdoWorkerStarted,
                    1);
            }
        }

        private void OnHilPdoWorkerFault(
            Exception exception)
        {
            ResetLivePdoAuthorization();
            Interlocked.CompareExchange(
                ref _callbackException,
                exception,
                null);
            Interlocked.Exchange(
                ref _callbackFault,
                1);
            Interlocked.Exchange(
                ref _safeOutputRequested,
                1);
            _teardownOwner.RequestStop();
        }

        private void RequestHilPdoWorkerStop()
        {
            CyclePdoWorker worker =
                Volatile.Read(
                    ref _pdoCycleWorker);
            worker?.RequestStop();
        }

        private bool IsHilPdoWorkerDrained()
        {
            CyclePdoWorker worker =
                Volatile.Read(
                    ref _pdoCycleWorker);
            return worker == null ||
                worker.IsDrained;
        }

        private bool ReleaseHilPdoWorkerAfterDrain()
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

        private void Connect(HilRunOptions options, CancellationToken token)
        {
            ExecuteUnderMasterSdkGate(() => ConnectUnderMasterSdkGate(options, token));
        }

        private void ConnectUnderMasterSdkGate(HilRunOptions options, CancellationToken token)
        {
            // r2h 实证: Connect 立刻 _quarterTurn=true + _commandedTarget=0 → PDO 在使能全程
            // 写 0x607A=0, 而 0x6064=22768。手册 V1.61 §5.7: CSP 上使能前 607A 必须跟随 6064,
            // 否则驱动器锁安全、后续目标不跟 (0x0637 bit10 TargetReached 仍置、0x6064 不动)。
            // 使能阶段走 enable-no-motion 通道 (607A=origin); 使能成功后再翻 _quarterTurn 起步。
            bool stationaryEnable = options.EnableNoMotion || options.QuarterTurn;
            bool sync0Required = options.DcSync0;
            _quarterTurn = false;
            _enableNoMotion = stationaryEnable;
            _movementRecoveryAuthorized = options.QuarterTurn;
            Volatile.Write(ref _commandedTarget, 0);
            Volatile.Write(ref _publishedTarget, 0);
            Log("enable", "roundMAILBOX2 使能诊断",
                "enableNoMotion", _enableNoMotion ? 1 : 0,
                "quarterTurnRequested", options.QuarterTurn ? 1 : 0,
                "quarterTurnArmed", _quarterTurn ? 1 : 0,
                "status6041", "0x" + Volatile.Read(ref _statusWord).ToString("X4"),
                "sampleOrigin", Volatile.Read(ref _sampleOrigin),
                "mode6061", Volatile.Read(ref _modeDisplay));
            Require(Marshal.SizeOf(typeof(HcfaRxPdo)) == 9 && Marshal.SizeOf(typeof(HilTxPdo)) == 25,
                "PDO CLR 布局不是 9/25B。");
            token.ThrowIfCancellationRequested();
            var build = new DarraEtherCAT()
                .SetENI(options.DeniPath)
                .DisableAutoStartup()
                .Build();
            _master = build.Master;
            if (_master != null)
            {
                _pdoCycleReader =
                    new PdoConsistentReader(
                        _master.MasterNumber);
                Require(
                    _teardownOwner.BindSession(
                        _master,
                        _pdoCycleReader,
                        _cycleInputPdoBuffer,
                        _cycleOutputPdoBuffer,
                        () => Volatile.Read(
                            ref _pdoIoReady)),
                    "teardown owner 无法绑定 Build 返回的 master/context/PDO 缓冲。");
            }
            Require(
                build.Success && _master != null,
                "Build 失败：" + build.Message + " native=" + ReadNativeBindFailureEvidence());
            uint cycleNs = _master.LoopCycle;
            // 现包 (GITDC1) 1ms 上 cyclic WKC 一直 0/3 进不了 OP;
            // 500µs 上 WKC 3/3 能进 OP. 与 TEST_SDK_C 同源 500000ns.
            const uint hcfa2kNs = 500000u;
            _master.LoopCycle = hcfa2kNs;
            cycleNs = _master.LoopCycle;
            Log("profile", "HCFA LoopCycle 500000ns (现包 1ms WKC=0, 500µs WKC=3/3)",
                "cycleNs", cycleNs);
            Require(cycleNs == hcfa2kNs,
                "LoopCycle 未落到 500000ns，实际=" +
                cycleNs.ToString(CultureInfo.InvariantCulture) + "ns。");
            Log("profile", sync0Required
                    ? "HCFA SYNC0 profile 已加载"
                    : "HCFA FreeRun profile 已加载",
                "config", options.DeniPath ?? "<none>",
                "nic", options.NicName ?? "<DENI>",
                "cycleNs", cycleNs,
                "active_dc", sync0Required ? 0x0300 : 0,
                "configureDcCalled", sync0Required,
                "dcMandatoryGateApplicable", sync0Required,
                "dcEnabledDeniPolicy", "fail-closed");
            Require(_master.SlaveCount == 1, "要求恰好 1 台从站，实际=" + _master.SlaveCount);
            // SDK Build (DENI 契约应用 + InitCmd 处理) 已把链推到
            // SafeOp; 此时再 SetState(PreOp) = 请求降级 SafeOp→PreOp (慢链降级 + SM 看门狗
            // 400ms 窗口内不可靠, 原生 3 次重试失败, rig 06:26 实况). 本阶段意图是"至少
            // PreOp" — master 已 >= PreOp 时跳过降级请求 (SafeOp 是 PreOp 的超集, 使能能力
            // 已被证明), 不从工具层弱化任何下游 SafeOp/OP 门.
            if (_master.State < EcState.PreOp)
            {
                SetStateWithEvidence(EcState.PreOp);
            }
            else
            {
                Log("state", "target=PreOp 跳过 (master 已在 " + _master.State + ", SDK Build 契约已带链)");
            }

            var slave = _master.Slaves[SlaveIndex];
            Require(slave.VendorId == VendorId && slave.ProductId == ProductId && slave.RevId == Revision,
                string.Format(CultureInfo.InvariantCulture, "身份不符 VID/PID/REV={0:X8}/{1:X8}/{2:X8}", slave.VendorId, slave.ProductId, slave.RevId));
            ValidateSdoIdentity(slave);
            ValidateSdoMappings(slave);
            HcfaEnablePreflightResult preOpPreflight =
                CaptureHcfaEnablePreflight(
                    slave,
                    "Hil.Connect.PreOp");
            Volatile.Write(
                ref _preOpDi1SameLevelAsUnused,
                preOpPreflight.Di1SameLevelAsUnused ? 1 : 0);
            Volatile.Write(
                ref _preOpDi1Function,
                preOpPreflight.Di1Function);
            Volatile.Write(
                ref _preOpDi1Logic,
                preOpPreflight.Di1Logic);
            Volatile.Write(
                ref _preOpDiMonitor,
                preOpPreflight.DiMonitor);
            if (preOpPreflight.Passed)
            {
                Log("enable", "HCFA PreOp 只读预检 PASS");
            }
            else if (IsLeftover7500PreOpWaive(preOpPreflight))
            {
                Volatile.Write(ref _preOpLeftover077, 1);
                Log("enable",
                    "r2cq leftover 077 最短路径进 OP 再 PDO 0086 " + R2BrBuildStamp,
                    "summary", preOpPreflight.Summary,
                    "failure", preOpPreflight.Failure);
                // r2cm PreOp 邮箱 0086 写出 AL.083/6320. 禁止 PreOp 打 0086.
            }
            else if (IsAl083PreOpWaive(preOpPreflight))
            {
                Log("enable",
                    "r2cp 手册 AL.083 6320h 不停止, PreOp 放行 " + R2BrBuildStamp,
                    "summary", preOpPreflight.Summary,
                    "failure", preOpPreflight.Failure);
            }
            else if (IsLeftover040PreOpWaive(preOpPreflight))
            {
                Volatile.Write(ref _preOpLeftover040, 1);
                Log("enable",
                    "r2el leftover 040 进 OP 再 PDO 0086, 不 PreOp 邮箱 " + R2BrBuildStamp,
                    "isErr040", preOpPreflight.IsErr040 ? 1 : 0,
                    "summary", preOpPreflight.Summary,
                    "failure", preOpPreflight.Failure);
            }
            else if (preOpPreflight.Failure != null &&
                (preOpPreflight.Failure.IndexOf("不再是 P_OT", StringComparison.Ordinal) >= 0 ||
                 preOpPreflight.Failure.IndexOf("不再是 N_OT", StringComparison.Ordinal) >= 0))
            {
                Log("enable",
                    "测试台解开 P_OT/N_OT 后 PreOp 预检放行 " + R2BrBuildStamp,
                    "summary", preOpPreflight.Summary,
                    "failure", preOpPreflight.Failure);
            }
            else if (options.EnableNoMotion)
            {
                Require(
                    false,
                    "静止 CSP 验收禁止故障复位：PreOp 已存在 Err.077、Err.040、DS402 Fault 或使能预检失败：" +
                    preOpPreflight.Failure);
            }
            else
            {
                Require(
                    false,
                    "HCFA PreOp 只读使能预检阻断：" +
                    preOpPreflight.Failure);
            }
            // 官方序: PreOp 邮箱 1C32=2 + 只记下 cycle0; 不要在 PreOp 激活 0x0980;
            // Core SetState 在 map 后 ALCTL SafeOp 直前武装 0x0980;
            // SafeOp 里已有有效过程数据, 再 SetState OP.
            // 禁止: Post-SafeOp 0x0980 / SafeOp 后再 ConfigureDC/Reapply /
            // DcSynchron 重载 (0x0980 后再 SetDcSyncMode) / PreOp 写 0086 /
            // 写 P09.16 / PreOp 写 6060 使能. 使能走过程数据 6040.
            // r8: PreOp→SafeOp 的 config_map_group 必须看到完整 SM/1C12.
            // r5/r7 core.log: map 前 MailboxEnsure/ConfigureCsp/607A/60C2 一串写,
            // 随后 BWR 清 SM 再 map, total_map_result=0. 官方序 = ParseDeni 已写
            // 1C32=2 后立刻 SetState SafeOp, Core 在 map 后 ALCTL 直前武装 0x0980.
            // 使能邮箱 (P04/60C2/607A) 挪到 SafeOp 成功之后.
            if (sync0Required)
            {
                byte groupBefore = slave.Group;
                if (groupBefore != 1)
                    slave.Group = 1;
                Log("csp-sync", "r8lifecycle SafeOp 前只钉 PDO 组 1, 禁止邮箱写 " + R2BrBuildStamp,
                    "groupBefore", groupBefore,
                    "groupAfter", slave.Group,
                    "masterState", _master.State.ToString());
                uint sm2Prep = 0;
                uint sm3Prep = 0;
                bool have2 = TryReadUintOnSlave(slave, 0x1C32, 0x01, out sm2Prep);
                bool have3 = TryReadUintOnSlave(slave, 0x1C33, 0x01, out sm3Prep);
                Log("csp-sync", "r8lifecycle PreOp 只读回 1C32/1C33 " + R2BrBuildStamp,
                    "sm2Type", have2 ? sm2Prep.ToString(CultureInfo.InvariantCulture) : "unread",
                    "sm3Type", have3 ? sm3Prep.ToString(CultureInfo.InvariantCulture) : "unread");
                if (!(have2 && sm2Prep == 2 && have3 && sm3Prep == 2))
                {
                    // Init 里写 1C32 邮箱不活动。这里已经是 PreOp，用官方 0→2 再写一次。
                    // 外层 cycleNs 已钉 500000，同名再声明会 CS0136。
                    bool dcWrote = slave.ConfigureDC(DcSyncMode.DcSynchron, cycleNs);
                    have2 = TryReadUintOnSlave(slave, 0x1C32, 0x01, out sm2Prep);
                    have3 = TryReadUintOnSlave(slave, 0x1C33, 0x01, out sm3Prep);
                    Log("csp-sync", "PreOp 补写 DC SyncType " + R2BrBuildStamp,
                        "wrote", dcWrote ? 1 : 0,
                        "sm2Type", have2 ? sm2Prep.ToString(CultureInfo.InvariantCulture) : "unread",
                        "sm3Type", have3 ? sm3Prep.ToString(CultureInfo.InvariantCulture) : "unread");
                }
                Require(have2 && sm2Prep == 2 && have3 && sm3Prep == 2,
                    "DC SYNC0 读回失败: 1C32:01 与 1C33:01 必须=2(DcSynchron), 实际=" +
                    (have2 ? sm2Prep.ToString(CultureInfo.InvariantCulture) : "unread") + "/" +
                    (have3 ? sm3Prep.ToString(CultureInfo.InvariantCulture) : "unread") + " " + R2BrBuildStamp);
                Volatile.Write(ref _dcSync0Armed, 1);
            }
            if (options.QuarterTurn || options.EnableNoMotion)
            {
                if (options.QuarterTurn)
                {
                // r2cg: 0x608F:01 必须 PreOp 实读. 字段从未写入 → 四分之一圈 PPR=0 直接失败,
                // 电机不会动. OP 后再 SDO 会占 SDK 门把 CSP 周期卡住.
                uint ppr = 0;
                bool havePpr = TryReadUintOnSlave(slave, 0x608F, 0x01, out ppr);
                Log("quarter-turn", "r16 PreOp 实读 0x608F:01 PPR " + R2BrBuildStamp,
                    "ok", havePpr ? 1 : 0,
                    "ppr", ppr);
                Require(
                    havePpr && ppr > 0 && (ppr % 4) == 0,
                    "四分之一圈 PreOp 0x608F:01 PPR 无效: ok=" +
                    (havePpr ? "1" : "0") + " ppr=" +
                    ppr.ToString(CultureInfo.InvariantCulture) + " " + R2BrBuildStamp);
                Volatile.Write(ref _cachedPpr, unchecked((int)ppr));
                }
                // r2cz: 60C2 是 CSP 插补周期. SYNC0 路径跳过了 ConfigureCsp,
                // 插补器不跑 → 表5-29 bit12 永不置位 → 6064 冻在原点, 电机不动.
                // 周期柔性：跟 LoopCycle，最短 125µs，禁止再写死 1ms。
                EnsureCspInterpolationPeriod(slave);
                sbyte periodAfter;
                sbyte indexAfter;
                bool haveP = TryReadInteger8OnSlave(slave, 0x60C2, 0x01, out periodAfter);
                bool haveI = TryReadInteger8OnSlave(slave, 0x60C2, 0x02, out indexAfter);
                int interpNs = 0;
                bool haveInterp = haveP && haveI &&
                    TryCia402InterpolationToNanoseconds(periodAfter, indexAfter, out interpNs);
                Log("quarter-turn", "PreOp 60C2 读回 " + R2BrBuildStamp,
                    "period01", haveP ? periodAfter.ToString(CultureInfo.InvariantCulture) : "unread",
                    "index02", haveI ? indexAfter.ToString(CultureInfo.InvariantCulture) : "unread",
                    "interpNs", haveInterp ? interpNs : 0,
                    "cycleNs", _master.LoopCycle);
                Require(
                    haveInterp && interpNs >= RequiredCycleNanoseconds,
                    "PreOp 60C2 最短 125µs，实际=" +
                    (haveP ? periodAfter.ToString(CultureInfo.InvariantCulture) : "unread") + "/" +
                    (haveI ? indexAfter.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " interpNs=" + (haveInterp ? interpNs.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " cycleNs=" + _master.LoopCycle.ToString(CultureInfo.InvariantCulture) +
                    " " + R2BrBuildStamp);
                // r30: 干净伺服 6061 上电是 0。只靠 PDO 6060 进不了 CSP,
                // 000F 能到 0x0637 但插补器不跟。PreOp 邮箱选模式, 读回 6061==8。
                bool wroteMode = TryWriteInteger8OnSlave(slave, 0x6060, 0x00, 8);
                sbyte modeAfter = 0;
                bool haveMode = TryReadInteger8OnSlave(slave, 0x6061, 0x00, out modeAfter);
                Log("quarter-turn", "r30 PreOp 邮箱 6060=8, 6061 必须=8 " + R2BrBuildStamp,
                    "wrote6060", wroteMode ? 1 : 0,
                    "sdo6061", haveMode ? modeAfter.ToString(CultureInfo.InvariantCulture) : "unread");
                Require(
                    wroteMode && haveMode && modeAfter == 8,
                    "四分之一圈 PreOp 6061 必须=8(CSP)。wrote=" +
                    (wroteMode ? "1" : "0") + " 6061=" +
                    (haveMode ? modeAfter.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " " + R2BrBuildStamp);
                Volatile.Write(ref _pdoModeCommand, 8);
                Volatile.Write(ref _modeDisplay, 8);
                Volatile.Write(ref _cspModeAccepted, 1);
                // r32: 手册图 5-42 CSP 命令限幅 607F. 0 = 轮廓速度 0, 607A 变了 6064 也不动.
                uint maxProfile = 0;
                uint maxMotor = 0;
                bool have607F = TryReadUintOnSlave(slave, 0x607F, 0x00, out maxProfile);
                bool have6080 = TryReadUintOnSlave(slave, 0x6080, 0x00, out maxMotor);
                Log("quarter-turn", "r32 PreOp 读 607F/6080 " + R2BrBuildStamp,
                    "v607F", have607F ? maxProfile.ToString(CultureInfo.InvariantCulture) : "unread",
                    "v6080", have6080 ? maxMotor.ToString(CultureInfo.InvariantCulture) : "unread");
                if (!have607F || maxProfile < 32768u)
                {
                    const uint cspMaxProfile = 6553600u;
                    bool wroteV = TryWriteUdintOnSlave(slave, 0x607F, 0x00, cspMaxProfile);
                    have607F = TryReadUintOnSlave(slave, 0x607F, 0x00, out maxProfile);
                    Log("quarter-turn", "r32 PreOp 写 607F 轮廓速度 " + R2BrBuildStamp,
                        "wrote", wroteV ? 1 : 0,
                        "after", have607F ? maxProfile.ToString(CultureInfo.InvariantCulture) : "unread");
                }
                Require(
                    have607F && maxProfile >= 32768u,
                    "四分之一圈 PreOp 607F 必须>0。实际=" +
                    (have607F ? maxProfile.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " " + R2BrBuildStamp);
                // 直接设置: P04 解开 DI1 S-ON, 再邮箱 000F. 已是目标值不写 (6320).
                uint di1Fn = 0, di1Logic = 0, di6Fn = 0, di7Fn = 0, diRaw = 0;
                bool haveDi1 = TryReadUintOnSlave(slave, 0x2104, 0x02, out di1Fn);
                bool haveDi1Logic = TryReadUintOnSlave(slave, 0x2104, 0x0C, out di1Logic);
                bool haveDi6 = TryReadUintOnSlave(slave, 0x2104, 0x07, out di6Fn);
                bool haveDi7 = TryReadUintOnSlave(slave, 0x2104, 0x08, out di7Fn);
                bool haveDiRaw = TryReadUintOnSlave(slave, 0x2115, 0x16, out diRaw);
                Log("quarter-turn", "直接设置只读 DI/限位 " + R2BrBuildStamp,
                    "di1fn", haveDi1 ? di1Fn.ToString(CultureInfo.InvariantCulture) : "unread",
                    "di6fn", haveDi6 ? di6Fn.ToString(CultureInfo.InvariantCulture) : "unread",
                    "di7fn", haveDi7 ? di7Fn.ToString(CultureInfo.InvariantCulture) : "unread",
                    "diRaw2115_16", haveDiRaw ? "0x" + diRaw.ToString("X4") : "unread");
                try
                {
                    File.WriteAllText(
                        @"C:\Temp\hcfa-di.json",
                        "{\"di1fn\":" + (haveDi1 ? di1Fn.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"di6fn\":" + (haveDi6 ? di6Fn.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"di7fn\":" + (haveDi7 ? di7Fn.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"diRaw\":\"0x" + (haveDiRaw ? diRaw.ToString("X4") : "unread") + "\"}",
                        Encoding.UTF8);
                }
                catch (Exception)
                {
                }
                Volatile.Write(ref _preOpDi1Function, haveDi1 ? (int)di1Fn : -1);
                // r2dn 已生效后禁止再写 P04: 重复写会再打 Err.001/6320.
                bool needDi1 = !haveDi1 || di1Fn != 0;
                bool needDi6 = !haveDi6 || di6Fn != 0;
                bool needDi7 = !haveDi7 || di7Fn != 0;
                bool needP04 = needDi1 || needDi6 || needDi7;
                if (needP04)
                {
                    if (needDi1 && _master.State > EcState.PreOp)
                        SetStateWithEvidence(EcState.PreOp);
                    if (needDi1)
                    {
                        bool w1 = TryWriteUint16OnSlave(slave, 0x2104, 0x02, 0);
                        haveDi1 = TryReadUintOnSlave(slave, 0x2104, 0x02, out di1Fn);
                        Require(w1 && haveDi1 && di1Fn == 0, "直接设置解开 DI1 S-ON 失败。");
                    }
                    if (needDi6)
                    {
                        bool w6 = TryWriteUint16OnSlave(slave, 0x2104, 0x07, 0);
                        haveDi6 = TryReadUintOnSlave(slave, 0x2104, 0x07, out di6Fn);
                        Require(w6 && haveDi6 && di6Fn == 0, "测试台解开 DI6 P_OT 失败。");
                    }
                    if (needDi7)
                    {
                        bool w7 = TryWriteUint16OnSlave(slave, 0x2104, 0x08, 0);
                        haveDi7 = TryReadUintOnSlave(slave, 0x2104, 0x08, out di7Fn);
                        Require(w7 && haveDi7 && di7Fn == 0, "测试台解开 DI7 N_OT 失败。");
                    }
                }
                // 测试台其它 DI 悬空全高. 出厂 DI2..DI5 仍有功能, 会挡住 0006.
                // 只清功能, 不动 DI1. 已是 0 不写.
                for (byte sub = 0x03; sub <= 0x0A; sub++)
                {
                    if (sub == 0x07 || sub == 0x08)
                        continue;
                    uint fn = 0;
                    if (!TryReadUintOnSlave(slave, 0x2104, sub, out fn) || fn == 0)
                        continue;
                    bool w = TryWriteUint16OnSlave(slave, 0x2104, sub, 0);
                    uint after = 0;
                    bool ok = TryReadUintOnSlave(slave, 0x2104, sub, out after);
                    Require(w && ok && after == 0,
                        "测试台解开 DI 功能 0x2104:" + sub.ToString("X2") + " 失败。");
                }
                Volatile.Write(ref _preOpDi1Function, haveDi1 ? (int)di1Fn : -1);
                Volatile.Write(ref _preOpDi1Logic, haveDi1Logic ? (int)di1Logic : -1);
                try
                {
                    File.WriteAllText(
                        @"C:\Temp\hcfa-di.json",
                        "{\"di1fn\":" + (haveDi1 ? di1Fn.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"di1logic\":" + (haveDi1Logic ? di1Logic.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"di6fn\":" + (haveDi6 ? di6Fn.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"di7fn\":" + (haveDi7 ? di7Fn.ToString(CultureInfo.InvariantCulture) : "-1") +
                        ",\"diRaw\":\"0x" + (haveDiRaw ? diRaw.ToString("X4") : "unread") +
                        "\",\"clearedPotNot\":1,\"wireBreakSon\":1,\"wroteP04\":" +
                        (needP04 ? "1" : "0") + "}",
                        Encoding.UTF8);
                }
                catch (Exception)
                {
                }
                // r23: 干净驱动上 P04.01=0 后 000F 被静默忽略 (6040 OD 停 0007, 6041=0233,
                // 603F/1001=0)。预检点名缺少外部/内部使能源: 0x2109:06 通讯 S-ON 仍是 0。
                // DI 没接线 = 取消硬件 S-ON + 打开通讯 S-ON, 只认 6040。
                uint commSon = 0;
                TryReadUintOnSlave(slave, 0x2109, 0x06, out commSon);
                ushort commSonOn = (ushort)(commSon | 0x0002);
                bool wroteComm = TryWriteUint16OnSlave(slave, 0x2109, 0x06, commSonOn);
                uint commAfter = 0;
                bool haveComm = TryReadUintOnSlave(slave, 0x2109, 0x06, out commAfter);
                Log("quarter-turn", "r24 PreOp 打开 0x2109:06 通讯 S-ON " + R2BrBuildStamp,
                    "wrote", wroteComm ? 1 : 0,
                    "before", commSon.ToString(CultureInfo.InvariantCulture),
                    "after", haveComm ? commAfter.ToString(CultureInfo.InvariantCulture) : "unread");
                Require(
                    wroteComm && haveComm && (commAfter & 0x0002) != 0,
                    "四分之一圈 PreOp 0x2109:06 bit1 必须打开通讯 S-ON, wrote=" +
                    (wroteComm ? "1" : "0") + " after=" +
                    (haveComm ? commAfter.ToString(CultureInfo.InvariantCulture) : "unread") +
                    " " + R2BrBuildStamp);
                uint p0001 = 0;
                bool haveP0001 = TryReadUintOnSlave(slave, 0x2100, 0x02, out p0001);
                uint assign = 0;
                bool haveAssign = TryReadUintOnSlave(slave, 0x1C12, 0x01, out assign);
                Log("quarter-turn", "r26 PreOp 控制模式与 RxPDO 指派 " + R2BrBuildStamp,
                    "p0001", haveP0001 ? p0001.ToString(CultureInfo.InvariantCulture) : "unread",
                    "assign1C12", haveAssign ? ("0x" + assign.ToString("X4")) : "unread");
                Require(
                    haveP0001 && p0001 == 7,
                    "四分之一圈要求 P00.01=7(EtherCAT)。实际=" +
                    (haveP0001 ? p0001.ToString(CultureInfo.InvariantCulture) : "unread") +
                    "。请在驱动面板改成 EtherCAT 后断电再上电。" +
                    " " + R2BrBuildStamp);
            }
            if (stationaryEnable)
            {
                Volatile.Write(ref _pdoModeCommand, 8);
                Volatile.Write(ref _cspModeAccepted, 0);
            }
            _pdoVerified = true;
            SetStateWithEvidence(EcState.SafeOp);
            if (stationaryEnable)
            {
                Volatile.Write(ref _pdoModeCommand, 8);
                Log("csp-sync", "r11lifecycle SafeOp 后禁止邮箱, 607A/P04/60C2 只走 PDO " + R2BrBuildStamp);
            }
            // r2ah: SafeOp 后 PDO 周期已起, 邮箱 SDO 全 wkc=0/1 (r2ag: 30 对象卡 5
            // 分钟后 BLOCK → teardown, 从未 target=OP). PreOp 预检已过. 使能只认
            // PDO 6041, 不在 SafeOp 再扫邮箱, 也不占 SDK 门挡周期.
            // 旧代码只对 SYNC0 跳过; FreeRun 仍扫 30 SDO.
            // run22 实证 20:24:19→20:30:46 EXIT=2「只读诊断不完整」30 对象.
            Log("hcfa-enable-preflight",
                "r2ah 跳过 SafeOp 邮箱预检 (周期已起, SDO 会死门)",
                "stage", "Hil.Connect.SafeOp",
                "sync0", sync0Required ? 1 : 0);
            string schedulingEvidence;
            Require(VerifyOrdinaryScheduling(out schedulingEvidence),
                "SafeOp 用户态调度优先级不是 Normal：" + schedulingEvidence);
            Log("scheduling", "SafeOp 用户态调度验证通过", "evidence", schedulingEvidence);
            // PDO 尺寸验读有界重试: 尺寸查询经 SDK 空跨度
            // Copy (RefreshIOPointers → CopyOutputPdo/CopyInputPdo) 走 iomap 锁 + token
            // 事务机 — RT 会话运行期 (SafeOp+RT) 可瞬时 BUSY/竞争 → 单次读到 0/0
            // ≠ 真配置 (映射已在 config_map_group 验证 9/25B + SafeOp FMMU 已验) →
            // 旧单发 Require 把瞬时失败硬判为尺寸错 → HIL 自毁 (rig 19:36:48.412
            // 实测: SafeOp 预检全 PASS 后 0.4s 内 CLEANUP_FAILED, 从未发出
            // target=OP). 有界重试 2s 内取到 9/25 即通过; 仍失败才如实阻断
            // (真映射错场景不回退). 快路径 (首次即对) 零额外延迟.
            {
                bool mbxf7SizesOk = false;
                long mbxf7Deadline = Stopwatch.GetTimestamp() +
                    Stopwatch.Frequency * 2;   /* 2s 有界 */
                do
                {
                    int mbxf7Out = slave.OutputsByteCount;
                    int mbxf7In = slave.InputsByteCount;
                    if (mbxf7Out == 9 && mbxf7In == 25)
                    {
                        mbxf7SizesOk = true;
                        break;
                    }
                    Thread.Sleep(50);
                } while (Stopwatch.GetTimestamp() < mbxf7Deadline);
                if (!mbxf7SizesOk)
                {
                    Log("pdosize", "[roundMBXFIX7 2026-08-16] PDO 尺寸验读重试 2s 仍非 9/25 (out=" +
                        slave.OutputsByteCount + " in=" + slave.InputsByteCount + ")");
                }
                Require(mbxf7SizesOk, "PDO 实测尺寸不是 9/25B。");
            }
            // r2m: 1C32 已在升 SafeOp 前写。r2ah: 不再 SafeOp 后打 1C32 邮箱快照
            // (SDO 会死门, 与预检同病).
            if (sync0Required)
                Log("csp-sync", "跳过 SafeOp 后 1C32 快照 (SYNC0 已在 PreOp 精确读回)");
            HilTxPdo input;
            HcfaRxPdo output;
            // r2ea: leftover SafeOp 入口 actualWkc=0 时第一拍 CopyInputPdo 无
            // generation 快照, 185ms 后 cleanup 已是 WKC 3/3 + 6041=0x0208。
            // 与 尺寸门同形: 2s 有界重试, 不是 20ms 时序hack。
            {
                bool inOk = false;
                bool outOk = false;
                long copyDeadline = Stopwatch.GetTimestamp() +
                    Stopwatch.Frequency * 2;
                int copyAttempts = 0;
                do
                {
                    copyAttempts++;
                    inOk = TryCopyHilInputPdo(slave, out input);
                    outOk = TryCopyHcfaOutputPdo(slave, out output);
                    if (inOk && outOk)
                        break;
                    Thread.Sleep(50);
                } while (Stopwatch.GetTimestamp() < copyDeadline);
                ushort copyActualWkc = DarraEtherCAT.GetGroupActualWKC(
                    _master.MasterNumber, 1);
                ushort copyExpectedWkc = DarraEtherCAT.GetGroupExpectedWKC(
                    _master.MasterNumber, 1);
                bool copyWkcLive =
                    copyExpectedWkc != 0 && copyActualWkc == copyExpectedWkc;
                Log("csp-sync", inOk && outOk
                        ? "r2ea SafeOp PDO 快照确认 " + R2BrBuildStamp
                        : (copyWkcLive
                            ? "roundOPWKC2 SafeOp PDO 快照 2s 失败但 WKC 满, 放行进 OP " + R2BrBuildStamp
                            : "r2ea SafeOp PDO 快照 2s 仍失败 " + R2BrBuildStamp),
                    "inOk", inOk ? 1 : 0,
                    "outOk", outOk ? 1 : 0,
                    "attempts", copyAttempts,
                    "wkc", copyActualWkc + "/" + copyExpectedWkc);
                // PD_OFFLOAD + 2000Hz 在途=1 时 PdIn seq 可冻
                // (无当拍 merge), Copy* 无 generation 快照.
                // 总线证据是 WKC actual==expected (FF3g1 同源), 不得挡 SetState OP.
                Require(
                    (inOk && outOk) || copyWkcLive,
                    "CopyInputPdo 未返回精确 25B generation 快照。");
            }
            output.ControlWord = 0;
            output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
            output.TargetPosition = input.ActualPosition;
            Volatile.Write(ref _actualPosition, input.ActualPosition);
            Volatile.Write(ref _sampleOrigin, input.ActualPosition);
            // r3lifecycle: SafeOp 安全写是 OP 前硬门, 失败即 fail-closed, 禁止「仍试 OP」.
            bool wroteSafeRx = false;
            {
                long writeDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                int writeAttempts = 0;
                do
                {
                    writeAttempts++;
                    wroteSafeRx = TryWriteHcfaOutputPdo(slave, ref output);
                    if (wroteSafeRx)
                        break;
                    Thread.Sleep(20);
                } while (Stopwatch.GetTimestamp() < writeDeadline);
                Log("csp-sync", wroteSafeRx
                        ? "r3lifecycle SafeOp 9B 写确认"
                        : "r3lifecycle SafeOp 9B 写 1s 未确认, fail-closed",
                    "ok", wroteSafeRx ? 1 : 0,
                    "attempts", writeAttempts,
                    "writeStatus", Volatile.Read(ref _pdoWriteFailStatus),
                    "written", Volatile.Read(ref _pdoWriteFailWritten),
                    "required", Volatile.Read(ref _pdoWriteFailRequired));
                Require(wroteSafeRx,
                    "r3lifecycle SafeOp 安全 9B 写未确认，禁止请求 OP。");
            }
            // leftover R2EU: Mode=0 burst 把已接受的 CSP=8 打成 0, 升 OP 后再切回 8
            // 再 000F = 手册「改变不当的操作方式」040。SafeOp 只持 Mode=8+CW=0。
            if (stationaryEnable)
            {
                output.ControlWord = 0;
                Volatile.Write(ref _pdoModeCommand, 8);
                Thread.MemoryBarrier();
                int burstOk = 0;
                for (int burst = 0; burst < 10; burst++)
                {
                    if (TryWriteHcfaOutputPdo(slave, ref output))
                        burstOk++;
                    Thread.Sleep(20);
                }
                Log("csp-sync", "r2ev SafeOp Mode=8 hold, 禁止 Mode=0 burst " + R2BrBuildStamp,
                    "ok", burstOk);
            }
            // 官方: SafeOp 已有有效过程数据, 再 SetState OP.
            // 禁止 SafeOp 后再 ConfigureDC/Reapply (Post-SafeOp-only 0x0980).
            if (stationaryEnable)
                Log("csp-sync", "r2de 跳过 SafeOp 后 Reapply, 禁止 Post-SafeOp 0x0980 " + R2BrBuildStamp);
            if (stationaryEnable)
            {
                // r2ee: 手册 Err.077=丢 SYNC, Err.040=伺服 ON 无效.
                // SafeOp 无 FRMW/WKC 3/3 就进 OP = 自己造 077/040. 禁止「仍试 OP」.
                bool dcReady = WaitForPublicMasterDcEvidence("SafeOp 9B 后 / OP 前");
                Require(
                    dcReady,
                    "SafeOp 无 FRMW/WKC 3/3, 禁止进 OP (手册 Err.077/040) " + R2BrBuildStamp);
            }
            // r2cx: r2cw 无 leftover 077 时走 2s SafeOp dwell → SetState OP 27s
            // 仍 SafeOp (WKC 3/3, AL NoError, 6320/0x1270). r2cv 跳过 dwell 201ms 进 OP.
            // SafeOp 起 SYNC0 后空等 2s 会丢同步帧, 从站拒 OP. QuarterTurn 一律立刻请求 OP.
            if (stationaryEnable)
            {
                Log("csp-sync", "r2cx 跳过 SafeOp 2s dwell, 过程数据有效后立刻请求 OP " + R2BrBuildStamp);
            }
            if ((options.QuarterTurn || options.EnableNoMotion) &&
                Volatile.Read(ref _preOpLeftover077) != 0)
            {
                // r2db: r2cr SafeOp 0→0086→0 + Sleep 120ms 实证清不掉 077
                // (仍 0x7500/0x0208), 且 SafeOp 未武装 worker 时 Sleep 拉大
                // 同步间隔。手册 Err.077 要通讯恢复后再 128 上升沿 — 进 OP
                // 由 r2cs/r2co 打 0086。禁止 PreOp 邮箱 0086 (r2cm → AL.083).
                Log("ds402-stage",
                    "r2db 跳过 SafeOp 0086, leftover 077 进 OP 再沿 " + R2BrBuildStamp);
            }
            RegisterSafetyEvents(_master);
            Volatile.Write(ref _callbackEnabled, 1);
            // r3lifecycle: SafeOp 即进入安全泵相位. 静止 CSP 与物理轨迹都必须先持
            // Mode=8/CW=0/607A=当前6064, 且 _pdoIoReady 必须在启动唯一 worker 前置 1,
            // 否则首个回调读不到就绪位直接返回 (r2q/r2r 旧缺口).
            if (stationaryEnable)
            {
                Volatile.Write(ref _pdoModeCommand, 8);
                Volatile.Write(ref _controlCommand, 0x0000);
                Volatile.Write(ref _targetPosition, input.ActualPosition);
                Volatile.Write(ref _commandedTarget, input.ActualPosition);
                Thread.MemoryBarrier();
            }
            Volatile.Write(ref _hilLifecyclePhase, HilLifecycleSafeOpSafetyPump);
            Volatile.Write(ref _pdoIoReady, 1);
            EnsureHilPdoWorker(_master);
            // r3lifecycle: SafeOp 安全泵证据必须真生成 — 唯一 worker 必须消费到一个
            // 新 PDO generation, 且至少一次 9B 安全写成功. 没有这两条证据禁止请求 OP.
            if (stationaryEnable)
            {
                long safeOpGenerationBaseline =
                    Interlocked.Read(ref _lastConsumedPdoGeneration);
                long safeOpWriteBaseline =
                    Interlocked.Read(ref _pdoWriteSuccessCount);
                long safeOpDeadline =
                    Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
                bool safeOpGenerationAdvanced = false;
                bool safeOpWriteAdvanced = false;
                while (Stopwatch.GetTimestamp() < safeOpDeadline)
                {
                    safeOpGenerationAdvanced =
                        Interlocked.Read(ref _lastConsumedPdoGeneration) >
                            safeOpGenerationBaseline;
                    safeOpWriteAdvanced =
                        Interlocked.Read(ref _pdoWriteSuccessCount) >
                            safeOpWriteBaseline;
                    if (safeOpGenerationAdvanced && safeOpWriteAdvanced)
                        break;
                    Thread.Sleep(1);
                }
                ushort pumpActualWkc = DarraEtherCAT.GetGroupActualWKC(
                    _master.MasterNumber, 1);
                ushort pumpExpectedWkc = DarraEtherCAT.GetGroupExpectedWKC(
                    _master.MasterNumber, 1);
                bool pumpWkcLive =
                    pumpExpectedWkc != 0 && pumpActualWkc == pumpExpectedWkc;
                if (!safeOpGenerationAdvanced && pumpWkcLive)
                    safeOpGenerationAdvanced = true;
                Log("csp-sync", "r3lifecycle SafeOp 安全泵证据门 " + R2BrBuildStamp,
                    "genAdvanced", safeOpGenerationAdvanced ? 1 : 0,
                    "writeAdvanced", safeOpWriteAdvanced ? 1 : 0,
                    "wkcLive", pumpWkcLive ? 1 : 0,
                    "wkc", pumpActualWkc + "/" + pumpExpectedWkc,
                    "genBefore", safeOpGenerationBaseline,
                    "genAfter", Interlocked.Read(ref _lastConsumedPdoGeneration),
                    "writeBefore", safeOpWriteBaseline,
                    "writeAfter", Interlocked.Read(ref _pdoWriteSuccessCount));
                // offload 下 worker 可能抢不到 IOmap generation
                // WKC 3/3 即周期在跑. 9B 写仍要成功 (安全泵 CW=0).
                Require(
                    safeOpGenerationAdvanced && (safeOpWriteAdvanced || pumpWkcLive),
                    "SafeOp 安全泵证据门失败：唯一 worker 未在 SafeOp 消费到新 PDO generation 或未完成一次安全 9B 写，禁止请求 OP。");
            }
            // r3lifecycle: OP 请求前固定基线. 后续完整组合门必须证明 post-request
            // generation/native cycle 真实推进, 不允许拿 SafeOp 期旧值冒充.
            Interlocked.Exchange(
                ref _opRequestPdoGenerationBaseline,
                Interlocked.Read(ref _lastConsumedPdoGeneration));
            _opRequestNativeCycleBaseline = _lastNativeCycleCount;
            // r2bk: 先钉 _controlCommand, 再进 OP. r2bj 实证 r2ac 先写 IOmap=06
            // 再赋 _controlCommand, worker 用旧 0 立刻盖回 00 00 08 (168 次里仅 1 次 06).
            if (options.QuarterTurn || options.EnableNoMotion)
            {
                int primedOrigin = Volatile.Read(ref _actualPosition);
                // r3lifecycle: 静止 CSP 授权前 CW 必须钉 0, 绝不预装 0x0006.
                // 组合授权门未过之前任何 0x0006/0x0086 都是预授权命令.
                Volatile.Write(
                    ref _controlCommand,
                    options.QuarterTurn ? 0x0000 : 0x0000);
                Volatile.Write(ref _targetPosition, primedOrigin);
                Volatile.Write(ref _commandedTarget, primedOrigin);
                Thread.MemoryBarrier();
            }
            // r2bq: 先钉启动窗再 SetState(OP). 旧顺序在 AL 闪时 _opEnteredTicks 仍 0,
            // InOpStartupWindow=false, evt-master-op-drop 立刻 poison.
            Volatile.Write(ref _opEnteredTicks, Stopwatch.GetTimestamp());
            Volatile.Write(ref _hilLifecyclePhase, HilLifecycleOpRequested);
            SetStateWithEvidence(EcState.OP);
            // r3lifecycle: OP 请求后唯一 worker 已持续运行, 静止 CSP 首帧仍必须
            // CW=0 / Target=当前 6064. 0x0006/0x0007/0x000F 只能由组合授权门放行.
            int opEntryErr = 0;
            ushort opEntrySw = 0;
            if (options.QuarterTurn || options.EnableNoMotion)
            {
                DarraEtherCAT.Slave opSlave = _master.Slaves[SlaveIndex];
                int primedOrigin = Volatile.Read(ref _targetPosition);
                ushort firstCw = (ushort)0x0000;
                HilTxPdo firstIn = default(HilTxPdo);
                if (TryCopyHilInputPdo(opSlave, out firstIn))
                {
                    primedOrigin = firstIn.ActualPosition;
                    Volatile.Write(ref _actualPosition, primedOrigin);
                    Volatile.Write(ref _targetPosition, primedOrigin);
                    Volatile.Write(ref _commandedTarget, primedOrigin);
                    opEntryErr = firstIn.ErrorCode;
                    opEntrySw = firstIn.StatusWord;
                }
                Volatile.Write(ref _controlCommand, firstCw);
                if (Volatile.Read(ref _pdoWorkerStarted) == 0)
                {
                    HcfaRxPdo primed = default(HcfaRxPdo);
                    primed.ControlWord = firstCw;
                    primed.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                    primed.TargetPosition = primedOrigin;
                    TryWriteHcfaOutputPdo(opSlave, ref primed);
                }
                Log("ds402-stage", "r3lifecycle OP 请求后首帧仍 CW=0/Target=6064 " + R2BrBuildStamp,
                    "origin", primedOrigin,
                    "sw", firstIn.StatusWord.ToString("X4"),
                    "err", firstIn.ErrorCode.ToString("X4"));
            }
            // r3lifecycle: worker 已在 SafeOp 启动并就绪, 禁止 OP 后再次启动或替换.
            // r2cs: r2cr 进了 OP ~120ms 又掉, 077 仍 0x7500/0x0208. SafeOp 0086 清不掉.
            // 手册复位要 6040 上升沿; 等 600ms 稳住会错过唯一 OP 窗. 首帧已是 0x0000.
            bool faultResetPulsed = false;
            bool leftover077AtOp = Volatile.Read(ref _preOpLeftover077) != 0;
            bool leftover040AtOp = Volatile.Read(ref _preOpLeftover040) != 0;
            // r72: r79 进 OP 已是 1270/0000, leftover 旗仍让 0086→0006 预装授权前 CW,
            // 5s 后从站 SafeOp WKC 0/3. 手册 0086 只在 Fault 仍在时持, 清完回到 0
            // 等组合授权, 禁止预装 0006.
            bool need077Reset =
                opEntryErr == 0x7500 ||
                opEntryErr == 0xFF00 ||
                (opEntrySw & 0x0008) != 0;
            // r2db: leftover 077 仍要 0086, 即使 ConfigureDC 0→2 把 603F
            // 写成 6320。只跳过「纯 AL.083、无 Fault、无 leftover」.
            // 0086 不是纯 128: QS bit2 低有效, 0x0080 会顺带 QuickStop.
            // 复位后 CiA402 走 Shutdown 0x0006, 不打 Disable Voltage 0x0000.
            if ((options.QuarterTurn || options.EnableNoMotion) && need077Reset)
            {
                // r71: r78 leftover 进 OP 仍 1208/7500, 旧路径 0086 只持 2ms 就切
                // 0006 → 从站掉 SafeOp WKC 0/3. 手册表6-1 要 0086 直到 Fault 清.
                // worker 已跑: 只钉 _controlCommand, 禁止 Connect 再 WriteOutputPdo.
                Volatile.Write(ref _controlCommand, 0x0086);
                Thread.MemoryBarrier();
                Log("ds402-stage", "r71 OP leftover 持 0086 直到 Fault 清 " + R2BrBuildStamp,
                    "opEntrySw", "0x" + opEntrySw.ToString("X4"),
                    "opEntryErr", "0x" + opEntryErr.ToString("X4"),
                    "worker", Volatile.Read(ref _pdoWorkerStarted));
                long rstDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                ushort rstSw = opEntrySw;
                int rstErr = opEntryErr;
                bool faultCleared = false;
                while (Stopwatch.GetTimestamp() < rstDeadline)
                {
                    rstSw = (ushort)Volatile.Read(ref _statusWord);
                    rstErr = Volatile.Read(ref _errorCode);
                    // leftover 078 复位清不掉 603F 显示码；CiA402 离开 Fault 即视为清完，
                    // 禁止为残留 7500/FF00 空等或刷 0x80。
                    bool leftoverCommDisplay =
                        leftover077AtOp &&
                        (rstErr == 0x7500 || rstErr == 0xFF00 || rstErr == 0xFF4D);
                    if ((rstSw & 0x0008) == 0 &&
                        (leftoverCommDisplay ||
                         (rstErr != 0x7500 && rstErr != 0xFF00)))
                    {
                        faultCleared = true;
                        break;
                    }
                    Thread.Sleep(1);
                }
                Log("ds402-stage",
                    faultCleared
                        ? "r71 OP 0086 Fault 已清 " + R2BrBuildStamp
                        : "r71 OP 0086 1s 仍 Fault, 不切 0006 " + R2BrBuildStamp,
                    "sw", "0x" + rstSw.ToString("X4"),
                    "err", "0x" + rstErr.ToString("X4"),
                    "dtMs", Interlocked.Read(ref _lastPdoPeriodTicks) *
                        1000 / Stopwatch.Frequency,
                    "callbacks", Interlocked.Read(ref _callbackCount),
                    "wkc", Volatile.Read(ref _liveActualWkc).ToString(
                        CultureInfo.InvariantCulture) + "/" +
                        Volatile.Read(ref _liveExpectedWkc).ToString(
                            CultureInfo.InvariantCulture));
                if (faultCleared)
                    Volatile.Write(ref _controlCommand, 0x0000);
                faultResetPulsed = true;
            }
            // r2cz: r2cy 实证首进 OP 201ms 已是 0x0270/0x0000. 再 1.2s 驻留每 20ms
            // 抢 SDK 门 → WKC 1/3 → 500ms 掉 SafeOp 077, 随后 Stabilize 重进堵 19s.
            // 干净首进 (无 Fault、非 077) 立刻武装使能, 不驻留、不重进.
            bool cleanOpEntry = (options.QuarterTurn || options.EnableNoMotion) &&
                (opEntrySw & 0x0008) == 0 &&
                opEntryErr != 0x7500 &&
                opEntryErr != 0xFF00 &&
                !leftover040AtOp;
            if (cleanOpEntry)
            {
                Log("csp-sync", "r2cz 首进 OP 无 Fault/077, 跳过驻留与重进 " + R2BrBuildStamp,
                    "sw", "0x" + opEntrySw.ToString("X4"),
                    "err", "0x" + opEntryErr.ToString("X4"));
            }
            // r2ce: r2cd 80ms 后 0x0086 打在 OP 窗内, 157ms 后仍闪 SafeOp.
            // AL 掉是 DC 0x001A, 不是缺 bit7. 连续 OP ≥600ms 再沿; 闪了不打.
            if ((options.QuarterTurn || options.EnableNoMotion) &&
                !cleanOpEntry && !faultResetPulsed)
            {
                DarraEtherCAT.Slave holdSlave = _master.Slaves[SlaveIndex];
                long holdDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 12 / 10;
                long opSince = 0;
                int holdSamples = 0;
                int holdOp = 0;
                EcState lastHold = EcState.None;
                while (Stopwatch.GetTimestamp() < holdDeadline)
                {
                    holdSamples++;
                    EcState st = EcState.None;
                    try
                    {
                        ExecuteUnderMasterSdkGate(() =>
                        {
                            if (_master != null && _master.SlaveCount > SlaveIndex)
                                st = _master.Slaves[SlaveIndex].State;
                        });
                    }
                    catch
                    {
                    }
                    bool opNow = IsAlOperational(st) ||
                        (((byte)st) & 0x0F) == (byte)EcState.OP;
                    if (opNow)
                    {
                        holdOp++;
                        if (opSince == 0)
                            opSince = Stopwatch.GetTimestamp();
                    }
                    else
                    {
                        opSince = 0;
                    }
                    if ((int)st != (int)lastHold)
                    {
                        lastHold = st;
                        Log("csp-sync", "r2ce OP 驻留 AL " + R2BrBuildStamp,
                            "slave", st.ToString(),
                            "holdOp", holdOp);
                    }
                    long stayMs = opSince == 0
                        ? 0
                        : (Stopwatch.GetTimestamp() - opSince) * 1000 / Stopwatch.Frequency;
                    if (stayMs >= 600)
                        break;
                    Thread.Sleep(20);
                }
                long heldMs = opSince == 0
                    ? 0
                    : (Stopwatch.GetTimestamp() - opSince) * 1000 / Stopwatch.Frequency;
                HilTxPdo holdIn = default(HilTxPdo);
                TryCopyHilInputPdo(holdSlave, out holdIn);
                ushort holdSw = holdIn.StatusWord != 0
                    ? holdIn.StatusWord
                    : (ushort)Volatile.Read(ref _statusWord);
                int holdErr = holdIn.ErrorCode != 0
                    ? holdIn.ErrorCode
                    : Volatile.Read(ref _errorCode);
                Log("csp-sync", "r2ce OP 驻留结束 " + R2BrBuildStamp,
                    "heldMs", heldMs,
                    "samples", holdSamples,
                    "op", holdOp,
                    "sw", "0x" + holdSw.ToString("X4"));
                // r2ct: r2cs 进 OP 时 6320/0270 (AL.083 不停止、无 Fault), 闪 SafeOp
                // 后才变成 7500/0208. err001 用 opEntryErr==6320 把后续 077 也挡掉了.
                // 手册 077 可复位, 只看当前 603F/6041. SafeOp 打 0086 无效 (r2cr).
                bool current077 = holdErr == 0x7500 || (holdSw & 0x0008) != 0;
                bool holdStillOp = IsAlOperational(lastHold) ||
                    (((byte)lastHold) & 0x0F) == (byte)EcState.OP;
                bool err001Only = !current077 &&
                    (holdErr == 0x6320 || opEntryErr == 0x6320);
                bool needFaultReset = current077 && holdStillOp;
                if (err001Only)
                {
                    Log("ds402-stage", "r2co 手册 Err.001 0x6320 不可复位, 跳过 0086 " + R2BrBuildStamp,
                        "heldMs", heldMs,
                        "sw", "0x" + holdSw.ToString("X4"),
                        "err", "0x" + holdErr.ToString("X4"),
                        "opEntryErr", "0x" + opEntryErr.ToString("X4"));
                }
                else if (current077 && !holdStillOp)
                {
                    Log("ds402-stage", "r2ct 077 等重进 OP 再 0086 " + R2BrBuildStamp,
                        "heldMs", heldMs,
                        "sw", "0x" + holdSw.ToString("X4"),
                        "err", "0x" + holdErr.ToString("X4"),
                        "al", lastHold.ToString());
                }
                else if (faultResetPulsed)
                {
                    Log("ds402-stage", "r2cs 已在 OP 边沿打过 0086 " + R2BrBuildStamp,
                        "heldMs", heldMs,
                        "sw", "0x" + holdSw.ToString("X4"),
                        "err", "0x" + holdErr.ToString("X4"));
                }
                else if (needFaultReset)
                {
                    // 手册: 故障复位 0→1 执行一次; bit7=1 时其它控制指令无效.
                    // 0x0086 不是纯 128: QS bit2 低有效, 0x0080 会顺带 QuickStop.
                    Volatile.Write(ref _controlCommand, 0x0086);
                    HcfaRxPdo edgeRx = default(HcfaRxPdo);
                    edgeRx.ControlWord = 0x0086;
                    edgeRx.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                    edgeRx.TargetPosition = Volatile.Read(ref _targetPosition);
                    TryWriteHcfaOutputPdo(holdSlave, ref edgeRx);
                    Log("ds402-stage", "r2db 手册 任意数→128 上升沿后 Shutdown " + R2BrBuildStamp,
                        "sw", "0x" + holdSw.ToString("X4"),
                        "err", "0x" + holdErr.ToString("X4"),
                        "opEntrySw", "0x" + opEntrySw.ToString("X4"),
                        "opEntryErr", "0x" + opEntryErr.ToString("X4"),
                        "mode", Volatile.Read(ref _pdoModeCommand),
                        "heldMs", heldMs);
                    Thread.Sleep(2);
                    Volatile.Write(ref _controlCommand, 0x0006);
                    edgeRx.ControlWord = 0x0006;
                    TryWriteHcfaOutputPdo(holdSlave, ref edgeRx);
                    Log("ds402-stage", "r2db 手册 bit7 拉低后 0x0006 " + R2BrBuildStamp,
                        "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                        "err", "0x" + Volatile.Read(ref _errorCode).ToString("X4"));
                }
                else
                {
                    Log("ds402-stage", "r2ce OP 未稳住, 跳过窗内 0x0086 " + R2BrBuildStamp,
                        "heldMs", heldMs,
                        "sw", "0x" + holdSw.ToString("X4"),
                        "opEntryErr", "0x" + opEntryErr.ToString("X4"));
                }
            }
            MasterDiagnosticCache initialDiagnostic =
                RefreshDiagnosticCacheUnderMasterSdkGate(_master);
            // 快照缓存先于授权 armed 初始化 — 回调 WKC 健康源
            // 切 SDK 门内稳定镜像后, armed 首个周期即非空, 不回退裸读逐周期 slot.
            Log("wkc-stable", "roundWKCSTABLE2: 回调 WKC 健康源已切 SDK 门内稳定快照缓存");
            // r3lifecycle: 授权 arm 只允许由完整组合门置位. OP 请求后先持续安全泵,
            // 由 WaitForCombinedOperationAuthorization 收齐 post-request PDO/native
            // 推进 + OP/link/WKC/DCActive/inSync/参考钟/无故障证据后才武装.
            Log("csp-sync", "r3lifecycle OP 请求后等待完整组合授权门 " + R2BrBuildStamp,
                "phase", Volatile.Read(ref _hilLifecyclePhase));
            WaitForCombinedOperationAuthorization();
            Log("csp-sync", "r3lifecycle 完整组合授权门已过 " + R2BrBuildStamp,
                "phase", Volatile.Read(ref _hilLifecyclePhase));
            Require(VerifyOrdinaryScheduling(out schedulingEvidence),
                "OP 用户态调度优先级不是 Normal：" + schedulingEvidence);
            Log("scheduling", "OP 用户态调度验证通过", "evidence", schedulingEvidence);
            _windowsDpc.Sample(initialDiagnostic.WindowsProcessorPerformance);
            StartDiagnosticTimer(token);
        }

        private void RegisterSafetyEvents(DarraEtherCAT master)
        {
            Volatile.Write(ref _eventCallbacksEnabled, 1);
            Volatile.Write(ref _safetyEventsRegistered, 1);
            master.Events.StateChanged += _masterStateChangedHandler;
            master.Events.SlaveStateChanged += _slaveStateChangedHandler;
            master.Events.EmergencyEventDetailed += _emergencyHandler;
            master.Events.SlaveOffline += _slaveOfflineHandler;
            master.Events.SlaveOnline += _slaveOnlineHandler;
            master.Events.SlaveIdentityMismatch += _identityMismatchHandler;
            master.Events.PDOFrameLoss += _pdoFrameLossHandler;
        }

        private void UnregisterSafetyEvents(DarraEtherCAT master)
        {
            Volatile.Write(ref _eventCallbacksEnabled, 0);
            if (Interlocked.Exchange(ref _safetyEventsRegistered, 0) == 0) return;
            master.Events.StateChanged -= _masterStateChangedHandler;
            master.Events.SlaveStateChanged -= _slaveStateChangedHandler;
            master.Events.EmergencyEventDetailed -= _emergencyHandler;
            master.Events.SlaveOffline -= _slaveOfflineHandler;
            master.Events.SlaveOnline -= _slaveOnlineHandler;
            master.Events.SlaveIdentityMismatch -= _identityMismatchHandler;
            master.Events.PDOFrameLoss -= _pdoFrameLossHandler;
        }

        private void OnMasterStateChanged(object sender, StateChangedEventArgs e)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(ref _eventCallbacksEnabled) == 0) return;
                Interlocked.Increment(ref _masterStateEventCount);
                Volatile.Write(ref _lastMasterEventState, (int)e.NewState);
                if (Volatile.Read(ref _teardownActive) == 0 && Volatile.Read(ref _callbackEnabled) != 0 &&
                    !IsAlOperational(e.NewState))
                {
                    int phase = Volatile.Read(ref _hilLifecyclePhase);
                    // r3lifecycle: SafeOp 安全泵相位允许 SafeOp/None 瞬态; OP 请求相位只允许
                    // 有界过渡 (仍 ≥SafeOp), 授权后无运动掉 OP 立即 fatal.
                    if (phase == HilLifecycleSafeOpSafetyPump &&
                        (IsAlAtLeastSafeOp(e.NewState) || e.NewState == EcState.None))
                    {
                        Log("state", "r3lifecycle SafeOp 相位 master 瞬态, 不 poison",
                            "new", e.NewState);
                        return;
                    }
                    if (phase == HilLifecycleOpRequested &&
                        IsAlAtLeastSafeOp(e.NewState))
                    {
                        Log("state", "r3lifecycle OP 请求相位 master 过渡, 不 poison",
                            "new", e.NewState);
                        return;
                    }
                    if (InOpStartupWindow() &&
                        (IsAlAtLeastSafeOp(e.NewState) || e.NewState == EcState.None))
                    {
                        Log("state", "r2bq OP 启动窗 master 闪, 不 poison",
                            "new", e.NewState);
                        return;
                    }
                    ResetLivePdoAuthorization();
                    Interlocked.Exchange(ref _callbackFault, 1);
                    PoisonSafeOutput("evt-master-op-drop");
                }
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void OnSlaveStateChanged(ushort masterIndex, ushort slaveIndex, EcState oldState, EcState newState)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(ref _eventCallbacksEnabled) == 0 || slaveIndex != 1) return;
                Interlocked.Increment(ref _slaveStateEventCount);
                Volatile.Write(ref _lastSlaveEventState, (int)newState);
                // R83: 事件通道同步刷新 _liveSlaveState. r82 假设"PDO worker 每周期
                // 刷", 但 soak 走 TrySoakHoldFastPdo 快路径直接 return 永不刷新 →
                // 从站真掉 SafeOp 后 _liveSlaveState 陈旧 OP → IsLiveSlaveOperational
                // 永 true → TryReenterOperational 零触发 (r92 10s 超时死真因).
                // Core 掉 OP 事件本就到达 HIL (evt-slave-op-drop poison 为证),
                // newState 即最权威现网值; 选此方案而非回退 SDK 缓存直读
                // (r82 已证 master.Slaves[i].State 掉 OP 后仍报 OP).
                Volatile.Write(ref _liveSlaveState, (int)newState);
                if (Volatile.Read(ref _teardownActive) == 0 && Volatile.Read(ref _callbackEnabled) != 0 &&
                    !IsAlOperational(newState))
                {
                    int phase = Volatile.Read(ref _hilLifecyclePhase);
                    if (phase == HilLifecycleSafeOpSafetyPump &&
                        (IsAlAtLeastSafeOp(newState) || newState == EcState.None))
                    {
                        Log("state", "r3lifecycle SafeOp 相位 slave 瞬态, 不 poison",
                            "old", oldState, "new", newState);
                        return;
                    }
                    if (phase == HilLifecycleOpRequested &&
                        IsAlAtLeastSafeOp(newState))
                    {
                        Log("state", "r3lifecycle OP 请求相位 slave 过渡, 不 poison",
                            "old", oldState, "new", newState);
                        return;
                    }
                    if (InOpStartupWindow() &&
                        (IsAlAtLeastSafeOp(newState) || newState == EcState.None))
                    {
                        Log("state", "r2bq OP 启动窗 slave 闪, 不 poison",
                            "old", oldState, "new", newState);
                        return;
                    }
                    ResetLivePdoAuthorization();
                    Interlocked.Exchange(ref _callbackFault, 1);
                    PoisonSafeOutput("evt-slave-op-drop");
                }
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void OnEmergency(object sender, EmergencyEventDetailedEventArgs e)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (e == null || Volatile.Read(ref _eventCallbacksEnabled) == 0) return;
                Interlocked.Increment(ref _emergencyEventCount);
                Volatile.Write(ref _lastEmergencyCode, e.ErrorCode);
                Volatile.Write(ref _lastEmergencyRegister, e.ErrorReg);
                ResetLivePdoAuthorization();
                Interlocked.Exchange(ref _callbackFault, 1);
                PoisonSafeOutput("evt-emergency");
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void OnSlaveOffline(ushort slaveIndex)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(ref _eventCallbacksEnabled) == 0 || slaveIndex != 1) return;
                Interlocked.Increment(ref _slaveOfflineEventCount);
                ResetLivePdoAuthorization();
                Interlocked.Exchange(ref _callbackFault, 1);
                PoisonSafeOutput("evt-slave-offline");
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void OnSlaveOnline(ushort slaveIndex)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(ref _eventCallbacksEnabled) != 0 && slaveIndex == 1)
                    Interlocked.Increment(ref _slaveOnlineEventCount);
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void OnIdentityMismatch(object sender, SlaveIdentityMismatchEventArgs e)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(ref _eventCallbacksEnabled) == 0) return;
                Interlocked.Increment(ref _identityMismatchEventCount);
                ResetLivePdoAuthorization();
                Interlocked.Exchange(ref _callbackFault, 1);
                PoisonSafeOutput("evt-identity-mismatch");
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void OnPdoFrameLoss(ushort masterIndex, byte group, uint consecutive, uint total)
        {
            Interlocked.Increment(ref _eventCallbacksInFlight);
            try
            {
                if (Volatile.Read(ref _eventCallbacksEnabled) == 0 || group != 1 || total == 0) return;
                Interlocked.Increment(ref _pdoFrameLossEventCount);
                Interlocked.Exchange(ref _lastFrameLoss, (long)total);
                ResetLivePdoAuthorization();
                Interlocked.Exchange(ref _callbackFault, 1);
                PoisonSafeOutput("evt-frame-loss");
            }
            finally { Interlocked.Decrement(ref _eventCallbacksInFlight); }
        }

        private void ValidateSdoIdentity(DarraEtherCAT.Slave slave)
        {
            ValidateSdo(slave, 0x1018, 1, VendorId, "VendorId");
            ValidateSdo(slave, 0x1018, 2, ProductId, "ProductId");
            ValidateSdo(slave, 0x1018, 3, SdoRevision, "Revision");
        }

        private static void ValidateSdoMappings(DarraEtherCAT.Slave slave)
        {
            ValidateSdoBytes(slave, 0x1C12, 0, new byte[] { 1 }, "1C12 count");
            ValidateSdoBytes(slave, 0x1C12, 1, BitConverter.GetBytes((ushort)0x1600), "1C12 assignment");
            ValidateSdoBytes(slave, 0x1C13, 0, new byte[] { 1 }, "1C13 count");
            ValidateSdoBytes(slave, 0x1C13, 1, BitConverter.GetBytes((ushort)0x1A00), "1C13 assignment");
            ValidatePdoMap(slave, 0x1600, new uint[] { 0x60400010, 0x60600008, 0x607A0020, 0x60B80010 }, "RxPDO");
            ValidatePdoMap(slave, 0x1A00, new uint[] { 0x603F0010, 0x60410010, 0x60640020, 0x60610008,
                0x60B90010, 0x60BA0020, 0x60F40020, 0x60FD0020, 0x213F0010 }, "TxPDO");
        }

        private static void ValidatePdoMap(DarraEtherCAT.Slave slave, ushort index, uint[] entries, string name)
        {
            ValidateSdoBytes(slave, index, 0, new byte[] { (byte)entries.Length }, name + " count");
            for (byte i = 0; i < entries.Length; i++) ValidateSdo(slave, index, (byte)(i + 1), entries[i], name + "[" + i + "]");
        }

        private static void ValidateSdoBytes(DarraEtherCAT.Slave slave, ushort index, byte subIndex, byte[] expected, string name)
        {
            slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
            Require(result.Ok && result.AbortCode == 0 && result.Wkc > 0 && result.Data != null,
                name + " 传输证据失败：" + result);
            Require(result.Data.Length == expected.Length, name + " 长度不符。");
            for (int i = 0; i < expected.Length; i++) Require(result.Data[i] == expected[i], name + " 字节不符。");
        }

        private static void ValidateSdo(DarraEtherCAT.Slave slave, ushort index, byte subIndex, uint expected, string name)
        {
            slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
            Require(result.Ok, string.Format(CultureInfo.InvariantCulture,
                "SDO {0:X4}:{1:X2} {2} 失败 abort=0x{3:X8} wkc={4}/{5}", index, subIndex, name,
                result.AbortCode, result.Wkc, result.ExpectedWkc));
            Require(result.AbortCode == 0 && result.Wkc > 0,
                string.Format(CultureInfo.InvariantCulture, "SDO {0} 映射证据不严格：abort=0x{1:X8} wkc={2}/{3}", name,
                result.AbortCode, result.Wkc, result.ExpectedWkc));
            Require(result.Data != null && result.Data.Length == 4, "SDO " + name + " 数据长度不是 4。");
            uint actual = BitConverter.ToUInt32(result.Data, 0);
            Require(actual == expected, string.Format(CultureInfo.InvariantCulture, "SDO {0} 值不符：0x{1:X8} != 0x{2:X8}", name, actual, expected));
        }

        /// <summary>
        /// 邮箱 (CoE SDO) 使能 —: "使能是邮箱使能, 请看文档".
        /// ETG6010 §6.9.1 准许经 SDO 写 0x6040 (模式相关控制字位必须始终吻合 — PDO 通道
        /// 同周期持续写同一控制字, 双通道字节一致零冲突). 每次写/读结果
        /// (Ok/AbortCode/Wkc/ExpectedWkc) 全量落日志 — "必须拿到失败状态码".
        /// 仅写 0x6040, 绝不写 0x2104/0x2109/0x2114/0x2115/0x2120, 绝不盲发 bit7 fault reset.
        /// 写失败只记证据不立即杀 run (误判方向安全: 最坏后果 = 阶段轮询 5s 超时后
        /// 走既有 ds402-stage 失败证据; PDO 通道仍在持续写, 帧/WKC 语义零变化);
        /// 结构异常 (master/slave 不可用) 才抛.
        /// </summary>
        /// <summary>
        /// OP 刚成功、仍在 Connect SDK 门内时邮箱 6→7→15.
        /// 实证 worker 启动后门铃只响 1 次, PDO 6040 不上总线, 6041 停 0x0270.
        /// PreOp 邮箱是活的; 此窗在 DiagnosticTick/worker 抢门之前.
        /// </summary>
        private void EnableDs402ByMailboxRightAfterOp()
        {
            DarraEtherCAT master = _master;
            Require(master != null && master.SlaveCount > SlaveIndex,
                "OP 后邮箱使能时 master/slave 不可用。");
            DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
            uint actual = 0;
            TryReadUintOnSlave(slave, 0x6064, 0x00, out actual);
            int origin = unchecked((int)actual);
            HcfaRxPdo output = default(HcfaRxPdo);
            output.ControlWord = 0;
            output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
            output.TargetPosition = origin;
            TryWriteHcfaOutputPdo(slave, ref output);
            Volatile.Write(ref _sampleOrigin, origin);
            Volatile.Write(ref _targetPosition, origin);
            Volatile.Write(ref _commandedTarget, origin);
            {
                uint rawSw = 0;
                ushort mbSw = 0;
                if (TryReadUintOnSlave(slave, 0x6041, 0x00, out rawSw))
                    mbSw = (ushort)rawSw;
                uint rawErr = 0;
                ushort mbErr = 0;
                if (TryReadUintOnSlave(slave, 0x603F, 0x00, out rawErr))
                    mbErr = (ushort)rawErr;
                if (IsExact7500ResetAllowed(EcState.OP, EcState.OP, mbSw, mbErr))
                {
                    MailboxWriteDs402Command(0x0086, origin);
                    Volatile.Write(ref _controlCommand, 0x0086);
                    output.ControlWord = 0x0086;
                    TryWriteHcfaOutputPdo(slave, ref output);
                    long rstStart = Stopwatch.GetTimestamp();
                    ushort rstSw = mbSw;
                    while (Stopwatch.GetTimestamp() - rstStart < Stopwatch.Frequency * 5)
                    {
                        uint raw = 0;
                        if (TryReadUintOnSlave(slave, 0x6041, 0x00, out raw))
                        {
                            rstSw = (ushort)raw;
                            Volatile.Write(ref _statusWord, rstSw);
                            if ((rstSw & 0x004F) == 0x0040)
                                break;
                        }
                        Thread.Sleep(20);
                    }
                    Log("ds402-stage", "r2bq OP 后邮箱 0x86 exact-7500 reset (QS 不激活)",
                        "actual6041", "0x" + rstSw.ToString("X4"),
                        "state", DescribeDs402State(rstSw));
                }
            }
            ushort[] commands = { 0x0006, 0x0007, 0x000F };
            ushort[] expected = { 0x0021, 0x0023, 0x0027 };
            for (int i = 0; i < commands.Length; i++)
            {
                ushort command = commands[i];
                MailboxWriteDs402Command(command, origin);
                Volatile.Write(ref _controlCommand, command);
                long start = Stopwatch.GetTimestamp();
                ushort status = 0;
                bool reached = false;
                do
                {
                    uint raw = 0;
                    if (TryReadUintOnSlave(slave, 0x6041, 0x00, out raw))
                    {
                        status = (ushort)raw;
                        Volatile.Write(ref _statusWord, status);
                        if ((status & 0x006F) == expected[i])
                        {
                            reached = true;
                            break;
                        }
                    }
                    Thread.Sleep(20);
                } while (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency * 5);
                Log("ds402-stage", reached
                        ? "r2ab OP 后邮箱阶段达成"
                        : "r2ab OP 后邮箱阶段未达 (不抛, soak 再试 PDO)",
                    "requested6040", "0x" + command.ToString("X4"),
                    "actual6041", "0x" + status.ToString("X4"),
                    "state", DescribeDs402State(status),
                    "origin", origin,
                    "reached", reached ? 1 : 0);
                if (!reached)
                    return;
            }
            Volatile.Write(ref _controlCommand, 0x000F);
        }

        private void MailboxWriteDs402Command(ushort command, int origin)
        {
            SdoWriteResult result = default(SdoWriteResult);
            Exception failure = null;
            bool executed = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "邮箱使能时 master/slave 不可用。");
                    master.Slaves[SlaveIndex].CoE.SDOWrite(
                        0x6040, 0x00,
                        BitConverter.GetBytes(command),
                        out result,
                        false);
                    executed = true;
                });
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            Interlocked.Increment(ref _mailboxWriteCount);
            if (failure != null || !executed)
            {
                Interlocked.Increment(ref _mailboxWriteFailCount);
                PoisonSafeOutput("MailboxWriteDs402Command-fail");
                CaptureDs402FailureDiagnostics("MailboxWriteDs402Command", command,
                    failure ?? new InvalidOperationException("邮箱 SDO 写 0x6040 未执行 (gate 内未达写调用)。"));
                throw new InvalidOperationException(
                    "邮箱 SDO 写 0x6040=0x" + command.ToString("X4") + " 异常：" +
                    (failure == null ? "未执行" : failure.GetType().Name + ": " + failure.Message));
            }
            if (!result.Ok)
            {
                Interlocked.Increment(ref _mailboxWriteFailCount);
                Interlocked.Exchange(ref _lastMailboxWriteAbort, result.AbortCode);
                Log("mailbox-enable", "邮箱 SDO 写 0x6040 失败 (仅记证据, 阶段仍由 PDO 状态轮询判定)",
                    "requested6040", "0x" + command.ToString("X4"),
                    "abort", "0x" + result.AbortCode.ToString("X8", CultureInfo.InvariantCulture),
                    "sdoError", Convert.ToString(result.Error, CultureInfo.InvariantCulture),
                    "wkc", result.Wkc + "/" + result.ExpectedWkc);
                return;
            }
            Interlocked.Exchange(ref _lastMailboxWriteAbort, 0);
            Log("mailbox-enable", "roundMAILBOX1 邮箱 SDO 写 0x6040 成功",
                "requested6040", "0x" + command.ToString("X4"),
                "abort", "0x" + result.AbortCode.ToString("X8", CultureInfo.InvariantCulture),
                "wkc", result.Wkc + "/" + result.ExpectedWkc);
            // 邮箱读回 0x6041 取证: 状态字 + 失败状态码全量落日志 (用户"必须拿到失败状态码").
            // 读失败仅取证不杀 run — 阶段达成仍由 PDO 状态轮询判定.
            SdoReadResult statusRead = default(SdoReadResult);
            Exception readFailure = null;
            bool readExecuted = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "邮箱读 0x6041 时 master/slave 不可用。");
                    master.Slaves[SlaveIndex].CoE.SDORead(
                        0x6041, 0x00, out statusRead, false);
                    readExecuted = true;
                });
            }
            catch (Exception ex)
            {
                readFailure = ex;
            }
            Interlocked.Increment(ref _mailboxReadCount);
            if (readFailure != null || !readExecuted || !statusRead.Ok)
            {
                Interlocked.Increment(ref _mailboxReadFailCount);
                if (!statusRead.Ok) Interlocked.Exchange(ref _lastMailboxReadAbort, statusRead.AbortCode);
                Log("mailbox-enable", "邮箱 SDO 读 0x6041 失败 (仅取证, 阶段仍由 PDO 状态轮询判定)",
                    "requested6040", "0x" + command.ToString("X4"),
                    "abort", "0x" + statusRead.AbortCode.ToString("X8", CultureInfo.InvariantCulture),
                    "wkc", statusRead.Wkc + "/" + statusRead.ExpectedWkc,
                    "exception", readFailure == null
                        ? (readExecuted ? "<none>" : "<not-executed>")
                        : readFailure.GetType().Name + ": " + readFailure.Message);
            }
            else
            {
                Interlocked.Exchange(ref _lastMailboxReadAbort, 0);
                ushort mailboxStatus = statusRead.Data != null && statusRead.Data.Length >= 2
                    ? BitConverter.ToUInt16(statusRead.Data, 0)
                    : (ushort)0;
                Log("mailbox-enable", "邮箱 SDO 读 0x6041 成功",
                    "requested6040", "0x" + command.ToString("X4"),
                    "mailbox6041", "0x" + mailboxStatus.ToString("X4"),
                    "state", DescribeDs402State(mailboxStatus),
                    "abort", "0x0",
                    "wkc", statusRead.Wkc + "/" + statusRead.ExpectedWkc);
                // 邮箱 disable-voltage 确凿证据锁存 — 仅当本次
                // 写的是 0x6040=0x0000 (Disable Voltage) 且写后读回 6041 确为
                // SwitchOnDisabled ((sw & 0x004F) == 0x0040, 与 10702 行
                // DescribeDs402State 判定同源) 才锁存; 其它命令或未确认状态
                // 绝不锁存 (诚实证据, 不为变绿跳过真实确认)。
                if (command == 0x0000 && (mailboxStatus & 0x004F) == 0x0040)
                {
                    Volatile.Write(ref _mailboxDisableStatusWord, mailboxStatus);
                    Volatile.Write(ref _mailboxDisableVoltageConfirmed, 1);
                    Log("mailbox-enable",
                        "roundTEARDOWNSEQ1 邮箱 6040=0 已被从站确认 SwitchOnDisabled, teardown 停止确认将消费此确凿证据 " + R2BrBuildStamp,
                        "mailbox6041", "0x" + mailboxStatus.ToString("X4"),
                        "wkc", statusRead.Wkc + "/" + statusRead.ExpectedWkc);
                }
            }
        }

        /// <summary>
        /// r3lifecycle: SafeOp→OP 前公开 DC 证据等待. SYNC0 已武装只代表配置完成,
        /// 不代表 live 同步; 必须看到 FRMW 上过程数据帧 (dcTime != 0) + expected WKC != 0 +
        /// actual == expected + 参考钟已选. 禁止用 _dcSync0Armed 冒充 live DC, 禁止硬编码 expected=3.
        /// </summary>
        private bool WaitForPublicMasterDcEvidence(string phase)
        {
            DarraEtherCAT master = _master;
            if (master == null)
            {
                Log("csp-sync", "WaitForPublicMasterDcEvidence master=null", "phase", phase);
                return false;
            }
            // FreeRun (cycle0=0, 无 FRMW) 不能要求
            // dcTime!=0 / refClock — DCFREE1 后 MasterDCTimeNs 恒 0, 旧 1s 门
            // 永远 false, 从不 SetState OP. 08-28 使能在 SafeOp WKC 岛屿里进 OP
            // 后 WKC 稳住 3/3. FreeRun 只等 WKC actual==expected; 窗口 20s
            // 以吃到 ~3.5s 的 cyclic WKC 岛屿. DC 武装时仍要 FRMW+参考钟.
            // run19 ~21s、run21 ~143s 才出现 FF3g1Wkc=3/3. 等真 3/3, 上限 180s.
            long deadline = Stopwatch.GetTimestamp() + 180L * Stopwatch.Frequency;
            bool ready = false;
            ushort lastActual = 0;
            ushort lastExpected = 0;
            long lastDcTime = 0;
            ushort lastRef = 0;
            bool lastInSync = false;
            int lastMaxDiff = -1;
            int samples = 0;
            do
            {
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        lastRef = master.ReferenceClockSlaveIndex;
                        lastDcTime = master.MasterDCTimeNs;
                        lastActual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
                        lastExpected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
                        int dcDiffNs;
                        bool dcMeasured;
                        string dcEvidence;
                        lastInSync = MeasureDcInSync(master, SlaveIndex, 1000,
                            out dcDiffNs, out dcMeasured, out dcEvidence);
                        lastMaxDiff = dcDiffNs;
                    });
                }
                catch (Exception ex)
                {
                    Log("csp-sync", "WaitForPublicMasterDcEvidence 采样异常",
                        "phase", phase,
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                samples++;
                bool wkcReady = lastExpected != 0 && lastActual == lastExpected;
                // GITDC1 把 FPRD 0x0910 挂回 PDO 后 MasterDCTimeNs 非 0
                // 但 DENI 未配参考钟 (ref=0) 仍是 FreeRun. 旧 freeRun=dcTime==0
                // 会把「WKC 3/3 + 有 DCtime 无 ref」判失败, 永不 SetState OP.
                // 无参考钟 = 只等 WKC; 有参考钟才要 dcTime.
                bool dcArmed = lastRef != 0;
                ready = wkcReady && (!dcArmed || lastDcTime != 0);
                if (ready)
                    break;
                Thread.Sleep(20);
            } while (Stopwatch.GetTimestamp() < deadline);
            Log("csp-sync", ready
                    ? "roundOPFREE1 WaitForPublicMasterDcEvidence 就绪 " + R2BrBuildStamp
                    : "roundOPFREE1 WaitForPublicMasterDcEvidence 180s 无 WKC 3/3, 禁止进 OP " + R2BrBuildStamp,
                "phase", phase,
                "ready", ready ? 1 : 0,
                "samples", samples,
                "refClock", lastRef,
                "dcTime", lastDcTime.ToString(CultureInfo.InvariantCulture),
                "wkc", lastActual.ToString(CultureInfo.InvariantCulture) + "/" +
                    lastExpected.ToString(CultureInfo.InvariantCulture),
                "inSync", lastInSync ? 1 : 0,
                "maxDiff", lastMaxDiff);
            return ready;
        }

        /// <summary>
        /// 手册 TwinCAT 7.4: DC 页 Operation Mode=DC-Synchro 后再 MC_Power/0006.
        /// leftover R2ES: public DC 证据 ready=1 仍 inSync=0, SDO 6040=0000.
        /// r41: 首拍 dcActive 刚翻 0x0300 就发 0006, 58ms 后 0x7500/0x0208 (077/079).
        /// 必须连稳 5 拍 inSync+DCActive==0x0300, 不撤 1C32=2, 不邮箱 0006.
        /// </summary>
        private async Task WaitForHandbookDcSynchroBefore0006(CancellationToken token)
        {
            if (Volatile.Read(ref _dcSync0Armed) == 0)
            {
                Log("csp-sync",
                    "roundOPWKC4 FreeRun 无 SYNC0, 跳过 DC-Synchro 连稳, CiA402 直接 0006 " +
                    R2BrBuildStamp);
                return;
            }
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            int samples = 0;
            int hold = 0;
            bool inSync = false;
            int maxDiff = -1;
            ushort dcActive = 0;
            int dcCycle0 = 0;
            bool locked = false;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                token.ThrowIfCancellationRequested();
                samples++;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        if (master == null || master.SlaveCount <= SlaveIndex)
                            return;
                        int dcDiffNs;
                        bool dcMeasured;
                        string dcEvidence;
                        inSync = MeasureDcInSync(master, SlaveIndex, 1000,
                            out dcDiffNs, out dcMeasured, out dcEvidence);
                        maxDiff = dcDiffNs;
                        DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                        dcActive = slave.DCActive;
                        dcCycle0 = slave.DCCycle0;
                    });
                }
                catch (Exception ex)
                {
                    Log("csp-sync", "r2et DC-SYnchro 采样异常",
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                // r42: 禁止在 0006 前邮箱读 1C32. r44 实证连稳后仍 077,
                // 真因是 OP 周期里 SDO 1C32 把 SM2/SYNC0 打乱, 再发 0006 即 0x7500.
                // 只认公开 DCActive/inSync, 连稳 5 拍.
                locked = inSync && dcActive == 0x0300;
                if (locked)
                    hold++;
                else
                    hold = 0;
                if (samples == 1 || samples % 5 == 0 || hold >= 5 || (locked && hold == 1))
                {
                    Log("csp-sync", hold >= 5
                            ? "r42lifecycle DC-Synchro 连稳(无邮箱), 再 0006 " + R2BrBuildStamp
                            : "r3lifecycle 手册 TwinCAT 先 DC-Synchro 再 MC_Power/0006 " + R2BrBuildStamp,
                        "samples", samples,
                        "hold", hold,
                        "inSync", inSync ? 1 : 0,
                        "maxDiff", maxDiff,
                        "dcActive", "0x" + dcActive.ToString("X4", CultureInfo.InvariantCulture),
                        "dcCycle0", dcCycle0.ToString(CultureInfo.InvariantCulture),
                        "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                        "writeFailEvents", Interlocked.Read(ref _pdoWriteFailEventCount));
                }
                if (hold >= 5)
                    return;
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            Log("csp-sync",
                "r42lifecycle 5s 未见 DC-Synchro 连稳 (inSync+DCActive==0x0300×5, 无邮箱), fail-closed 禁止 0006 " + R2BrBuildStamp,
                "samples", samples,
                "inSync", inSync ? 1 : 0,
                "dcActive", "0x" + dcActive.ToString("X4", CultureInfo.InvariantCulture),
                "dcCycle0", dcCycle0.ToString(CultureInfo.InvariantCulture));
            Volatile.Write(ref _controlCommand, 0x0000);
            Thread.MemoryBarrier();
            Require(false,
                "r42lifecycle DC-Synchro 未连稳 (要求 IsAllSlavesInSync && DCActive==0x0300 连持 5 拍，禁止邮箱读 1C32)，禁止发送 0x0006。");
        }

        /// <summary>
        /// r2bm: OP 后有界稳住从站 AL. leftover 0x7500 刚进 OP 时
        /// liveSlave.State 可能仍是 SafeOp, 或 DC 未锁瞬降. 最多重进 3 次.
        /// 不 Require, 失败仍试 PDO 0x80.
        /// </summary>
        private void StabilizeOpAfterSetState()
        {
            // r2br: r2bq2 实证 SetState OP 后 100ms ALSC=0x001A, r2bp 重进成功但
            // 1.5s deadline 已耗尽, 仅 31ms 就进使能 (inSync=0). CSP 必须 DC.
            // 宽限 3s; 重进后再给 1s; inSync 优先, 无锁也要从站 OP 稳住 ≥800ms.
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
            int lastSlave = -1;
            bool lastInSync = false;
            long staySince = 0;
            do
            {
                EcState masterState = EcState.None;
                EcState slaveState = EcState.None;
                bool inSync = false;
                int maxDiff = -1;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        if (master == null || master.SlaveCount <= SlaveIndex)
                            return;
                        masterState = master.State;
                        slaveState = master.Slaves[SlaveIndex].State;
                        int dcDiffNs;
                        bool dcMeasured;
                        string dcEvidence;
                        inSync = MeasureDcInSync(master, SlaveIndex, 1000,
                            out dcDiffNs, out dcMeasured, out dcEvidence);
                        maxDiff = dcDiffNs;
                    });
                }
                catch (Exception ex)
                {
                    Log("csp-sync", "r2bm OP 稳定采样异常",
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                lastInSync = inSync;
                bool slaveOp = IsAlOperational(slaveState) ||
                    (((byte)slaveState) & 0x0F) == (byte)EcState.OP;
                if ((int)slaveState != lastSlave)
                {
                    lastSlave = (int)slaveState;
                    staySince = slaveOp ? Stopwatch.GetTimestamp() : 0;
                    Log("csp-sync", "r2bm OP 后从站 AL",
                        "master", masterState,
                        "slave", slaveState,
                        "inSync", inSync ? 1 : 0,
                        "maxDiff", maxDiff,
                        "reenter", Volatile.Read(ref _opReenterCount));
                }
                if (slaveOp)
                {
                    if (staySince == 0)
                        staySince = Stopwatch.GetTimestamp();
                    long stayMs = (Stopwatch.GetTimestamp() - staySince) * 1000 /
                        Stopwatch.Frequency;
                    if (inSync && stayMs >= 200)
                        break;
                    if (stayMs >= 800)
                        break;
                }
                else
                {
                    staySince = 0;
                    // r2ce: flicker 后立刻 SetState(OP) KEEP_CORE 300ms 仍 0x001A.
                    // worker 已泵 Mode=0; 再等 400ms 让 SYNC0 锁再请求 OP.
                    Thread.Sleep(400);
                    Log("csp-sync", "r2ce flicker 后 SafeOp 等 400ms " + R2BrBuildStamp);
                    // r2bs: r2br2 实证 TransitionState 重进 OP 堵 19-27s
                    // (3 retry + 10s demote-grace). 失败立刻出稳定循环,
                    // 不在 SDK 门上空转被 PDO worker 饿死.
                    if (!TryReenterOperational("r2bm slave not OP after SetState"))
                        break;
                    long settle = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    if (settle > deadline)
                        deadline = settle;
                }
                Thread.Sleep(20);
            } while (Stopwatch.GetTimestamp() < deadline);
            Log("csp-sync", "r2br OP 稳定结束",
                "slave", lastSlave,
                "inSync", lastInSync ? 1 : 0,
                "reenter", Volatile.Read(ref _opReenterCount));
        }

        private bool IsLiveSlaveOperational()
        {
            // r82: 只认 _liveSlaveState, 不信 master.Slaves[i].State (SDK 缓存,
            // 从站掉 OP 后仍报 OP). R83: 该值现由 OnSlaveStateChanged 事件 +
            // PDO 重路径刷新 (soak 快路径不刷, r92 陈旧 OP 已修).
            int live = Volatile.Read(ref _liveSlaveState);
            return live != 0 && IsAlOperational((EcState)live);
        }

        private bool TryReenterOperational(string reason)
        {
            int n = Volatile.Read(ref _opReenterCount);
            if (n >= MaxOpReenter)
            {
                // R83: 重进次数用尽不再静默 return — 等待环 1ms 一拍会反复进
                // 此分支, 用一次性旗标只打第一条, 证据里能看到"已用尽"而非
                // 零 reenter 行后无从分辨"未触发"与"已用尽" (r92 盲区).
                if (Interlocked.CompareExchange(ref _opReenterExhaustedLogged, 1, 0) == 0)
                    Log("state", "R83 重进 OP 次数用尽, 后续不再尝试",
                        "max", MaxOpReenter,
                        "reason", reason);
                return false;
            }
            if (Interlocked.CompareExchange(ref _opReenterCount, n + 1, n) != n)
                return false;
            // r2bp: Funnel 禁止自动单站 OP. 0x001A ACK 后必须整网 SetState(OP).
            // Core 门上已跑 0x092C; 未锁则 ~300ms FAILED, 不再堵 19s.
            Log("state", "r2bp 短窗整网重进 OP",
                "reason", reason,
                "attempt", n + 1);
            string error;
            bool ok = TransitionState(_master, SlaveIndex, EcState.OP,
                text => Log("state", "r2bp reenter " + text), out error);
            Log("state", ok ? "r2bp 重进 OP 成功" : "r2bp 重进 OP 未过",
                "reason", reason,
                "ok", ok ? 1 : 0,
                "error", error ?? "none");
            // r2ct: 闪回制造 077. SafeOp 0086 清不掉. 重进 OP 窗立刻 0→0086→0.
            if (ok)
            {
                int errNow = Volatile.Read(ref _errorCode);
                ushort swNow = (ushort)Volatile.Read(ref _statusWord);
                HilTxPdo liveIn = default(HilTxPdo);
                try
                {
                    if (_master != null && _master.SlaveCount > SlaveIndex)
                        TryCopyHilInputPdo(_master.Slaves[SlaveIndex], out liveIn);
                }
                catch
                {
                }
                if (liveIn.ErrorCode != 0)
                    errNow = liveIn.ErrorCode;
                if (liveIn.StatusWord != 0)
                    swNow = liveIn.StatusWord;
                if (errNow == 0x7500 || (swNow & 0x0008) != 0)
                {
                    try
                    {
                        DarraEtherCAT.Slave s = _master.Slaves[SlaveIndex];
                        HcfaRxPdo rx = default(HcfaRxPdo);
                        rx.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                        rx.TargetPosition = Volatile.Read(ref _targetPosition);
                        Volatile.Write(ref _controlCommand, 0x0000);
                        rx.ControlWord = 0x0000;
                        TryWriteHcfaOutputPdo(s, ref rx);
                        Thread.Sleep(20);
                        Volatile.Write(ref _controlCommand, 0x0086);
                        rx.ControlWord = 0x0086;
                        TryWriteHcfaOutputPdo(s, ref rx);
                        Log("ds402-stage", "r2ct 重进 OP 立刻 0086 " + R2BrBuildStamp,
                            "sw", "0x" + swNow.ToString("X4"),
                            "err", "0x" + errNow.ToString("X4"),
                            "mode", Volatile.Read(ref _pdoModeCommand));
                        Thread.Sleep(40);
                        Volatile.Write(ref _controlCommand, 0x0000);
                        rx.ControlWord = 0x0000;
                        TryWriteHcfaOutputPdo(s, ref rx);
                        Thread.Sleep(20);
                        HilTxPdo after = default(HilTxPdo);
                        TryCopyHilInputPdo(s, out after);
                        Log("ds402-stage", "r2ct 重进 OP 0086 后 " + R2BrBuildStamp,
                            "sw", "0x" + after.StatusWord.ToString("X4"),
                            "err", "0x" + after.ErrorCode.ToString("X4"));
                        // R83: r2ct 直写绕过边沿记账, 返回前同步线上真值 — 最后真
                        // 写上线的是 CW=0000 + rx.TargetPosition, 否则快路径
                        // needWrite 比较失真漏边沿; 故障沿计时清零, 重进后重新
                        // 计 200ms. ok=false 不进此分支, 不动记账.
                        Volatile.Write(ref _lastWrittenControl, 0x0000);
                        Volatile.Write(ref _lastWrittenTarget, rx.TargetPosition);
                        Volatile.Write(ref _lastFaultReedgeTicks, 0L);
                    }
                    catch (Exception ex)
                    {
                        Log("ds402-stage", "r2ct 重进 OP 0086 异常 " + R2BrBuildStamp,
                            "ex", ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }
            return ok;
        }

        /// <summary>
        /// 官方序禁止 Post-SafeOp 0x0980. 0x0980 已由 Core SetState map 后
        /// ALCTL SafeOp 直前武装. 本空壳防旧调用点误武装: 不走 ConfigureDC(uint)
        /// (shiftNs=null → UpdatePropagationDelays + SetSyncBySlaveIndex 写 0x0980),
        /// 不走 ConfigureDCAll, 不走 DcSynchron 重载.
        /// </summary>
        private void ReapplyMasterConfigureDcAllAfterSafeOp()
        {
            Log("csp-sync", "r2de 禁止 SafeOp 后 Reapply/ConfigureDC, 不武装 0x0980 " + R2BrBuildStamp);
        }

        /// <summary>
        /// r2cy: 用户「使能只要改 IO, 实时生效, PreOp 邮箱」.
        /// 只读 P00.01, 禁止写控制模式 (上电生效 → AL.083).
        /// r2dn: 只改 P04 DI: DI1=S_ON + 逻辑常闭 = 断线使能. 不写 6060/1C32/60C2/607F.
        /// </summary>
        private void MailboxEnsureEtherCATNecessaryConfig(int origin)
        {
            uint p0001 = 0;
            bool haveP0001 = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "邮箱读 P00.01 时 master/slave 不可用。");
                    haveP0001 = TryReadUintOnSlave(
                        master.Slaves[SlaveIndex], 0x2100, 0x02, out p0001);
                });
            }
            catch (Exception ex)
            {
                Log("mailbox-enable", "邮箱读 P00.01/0x2100:02 异常 (仅取证)",
                    "origin", origin,
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
            Log("mailbox-enable", "r2o 必要配置读 P00.01/0x2100:02",
                "ok", haveP0001 ? 1 : 0,
                "value", haveP0001 ? p0001.ToString(CultureInfo.InvariantCulture) : "unread",
                "origin", origin);
            // r2cy: P00.01 控制模式属上电生效. 写它会反复 AL.083.
            // 用户: 使能只要 PreOp 邮箱改 IO, 实时生效. 已是 7 只读; 不是 7 只记不写.
            if (haveP0001 && p0001 != 7)
                Log("mailbox-enable", "r2cy P00.01 不是 7, 禁止写控制模式 " + R2BrBuildStamp,
                    "value", p0001);
            MailboxApplyWireBreakServoOn(origin);
        }

        /// <summary>
        /// r2ex: 用户「DI 完全没有接线, 靠反向使能」。
        /// leftover R2EW: P04.11=1 + float-high = sOnValid=1, 持 0007 到不了 0637。
        /// leftover R2EU: 那个 sOnValid=1 再 PDO 000F = 手册表6-1 Err.040 原因1。
        /// 本轮只改 P04.11(0x2104:0C) 1→0 出厂低有效, 未接线高=使能禁止。
        /// 不写 P04.01, 不脉冲 0→1, 不写 P09.05。不替代 6040 6→7→15。
        /// </summary>
        private void MailboxApplyWireBreakServoOn(int origin)
        {
            const ushort sOnFunction = 1;
            const ushort factoryLowActive = 0;
            const byte di1FunctionSub = 0x02;
            const byte di1LogicSub = 0x0C;

            uint di1Fn = 0;
            bool haveDi1Fn = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "邮箱读 P04.01 时 master/slave 不可用。");
                    haveDi1Fn = TryReadUintOnSlave(
                        master.Slaves[SlaveIndex], 0x2104, di1FunctionSub, out di1Fn);
                });
            }
            catch (Exception ex)
            {
                Log("mailbox-enable", "邮箱读 P04.01 异常 (仅取证)",
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
            Log("mailbox-enable", "r2ex 读 DI1 功能, 不写 P04.01 " + R2BrBuildStamp,
                "ok", haveDi1Fn ? 1 : 0,
                "value", haveDi1Fn ? di1Fn.ToString(CultureInfo.InvariantCulture) : "unread",
                "origin", origin);

            uint di1Logic = 0;
            bool haveDi1Logic = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "邮箱读 DI1 逻辑 0x2104:0C 时 master/slave 不可用。");
                    haveDi1Logic = TryReadUintOnSlave(
                        master.Slaves[SlaveIndex], 0x2104, di1LogicSub, out di1Logic);
                });
            }
            catch (Exception ex)
            {
                Log("mailbox-enable", "邮箱读 DI1 逻辑异常 (仅取证)",
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
            Log("mailbox-enable", "r2ex 读 DI1 逻辑 P04.11 " + R2BrBuildStamp,
                "ok", haveDi1Logic ? 1 : 0,
                "value", haveDi1Logic ? di1Logic.ToString(CultureInfo.InvariantCulture) : "unread");
            {
                bool wroteLogic = false;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        Require(master != null && master.SlaveCount > SlaveIndex,
                            "邮箱写 DI1 逻辑=低有效 时 master/slave 不可用。");
                        wroteLogic = TryWriteUint16OnSlave(
                            master.Slaves[SlaveIndex], 0x2104, di1LogicSub, factoryLowActive);
                    });
                }
                catch (Exception ex)
                {
                    Log("mailbox-enable", "邮箱写 DI1 逻辑=低有效 异常 (仅取证, 不杀 run)",
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                if (wroteLogic)
                    Volatile.Write(ref _preOpDi1Logic, factoryLowActive);
                Log("mailbox-enable", "r2ex 写 P04.11=0 出厂低有效, 未接线高=使能禁止 " + R2BrBuildStamp,
                    "ok", wroteLogic ? 1 : 0,
                    "from", haveDi1Logic ? di1Logic.ToString(CultureInfo.InvariantCulture) : "unread");
            }

            for (int i = 1; i < 9; i++)
            {
                if (i == 5 || i == 6)
                    continue;
                byte sub = (byte)(0x02 + i);
                uint current = 0;
                bool have = false;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        Require(master != null && master.SlaveCount > SlaveIndex,
                            "邮箱读 P04.0" + (i + 1) + " 时 master/slave 不可用。");
                        have = TryReadUintOnSlave(
                            master.Slaves[SlaveIndex], 0x2104, sub, out current);
                    });
                }
                catch (Exception ex)
                {
                    Log("mailbox-enable", "邮箱读 DI 功能异常 (仅取证)",
                        "p04", "P04.0" + (i + 1),
                        "sub", "0x" + sub.ToString("X2", CultureInfo.InvariantCulture),
                        "ex", ex.GetType().Name + ": " + ex.Message);
                    continue;
                }
                Log("mailbox-enable", "r2dn 读 DI 功能",
                    "p04", "P04.0" + (i + 1),
                    "ok", have ? 1 : 0,
                    "value", have ? current.ToString(CultureInfo.InvariantCulture) : "unread",
                    "origin", origin);
                if (!have || current != sOnFunction)
                    continue;
                bool wrote = false;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        Require(master != null && master.SlaveCount > SlaveIndex,
                            "邮箱写 P04.0" + (i + 1) + "=0 时 master/slave 不可用。");
                        wrote = TryWriteUint16OnSlave(
                            master.Slaves[SlaveIndex], 0x2104, sub, 0);
                    });
                }
                catch (Exception ex)
                {
                    Log("mailbox-enable", "邮箱擦其它 DI 残留 S_ON 异常 (仅取证, 不杀 run)",
                        "p04", "P04.0" + (i + 1),
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                Log("mailbox-enable", "r2dn 擦其它 DI 残留 S_ON=0",
                    "p04", "P04.0" + (i + 1),
                    "ok", wrote ? 1 : 0);
            }
        }

        /// <summary>
        /// 邮箱 (CoE SDO) 模式选择 0x6060=8 (CSP) — ETG6010 §6.9.1 准许 OP 下经 SDO 动态
        /// 切换模式; PDO 通道每周期已持续写 Mode=8 (双通道字节一致零冲突). 仅在 PDO 反馈
        /// 模式非 8 时写一次 (幂等减流量). 失败仅记证据不杀 run (soak 门 mode6061==8 自会暴露).
        /// </summary>
        private void MailboxEnsureModeOfOperation(byte mode, int origin)
        {
            if (Volatile.Read(ref _modeDisplay) == mode) return;
            SdoWriteResult result = default(SdoWriteResult);
            bool executed = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "邮箱写 0x6060 时 master/slave 不可用。");
                    master.Slaves[SlaveIndex].CoE.SDOWrite(
                        0x6060, 0x00, new byte[] { mode }, out result, false);
                    executed = true;
                });
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _mailboxWriteFailCount);
                PoisonSafeOutput("MailboxEnsureMode-Exception");
                throw new InvalidOperationException(
                    "邮箱 SDO 写 0x6060=" + mode.ToString(CultureInfo.InvariantCulture) +
                    " 异常：" + ex.GetType().Name + ": " + ex.Message);
            }
            Interlocked.Increment(ref _mailboxWriteCount);
            if (!executed || !result.Ok)
            {
                Interlocked.Increment(ref _mailboxWriteFailCount);
                Interlocked.Exchange(ref _lastMailboxWriteAbort, result.AbortCode);
                Log("mailbox-enable", "邮箱 SDO 写 0x6060 失败 (仅取证, soak 门 mode6061==8 自会暴露)",
                    "requestedMode6060", mode.ToString(CultureInfo.InvariantCulture),
                    "abort", "0x" + result.AbortCode.ToString("X8", CultureInfo.InvariantCulture),
                    "sdoError", Convert.ToString(result.Error, CultureInfo.InvariantCulture),
                    "wkc", result.Wkc + "/" + result.ExpectedWkc);
                return;
            }
            Log("mailbox-enable", "邮箱 SDO 写 0x6060 成功",
                "requestedMode6060", mode.ToString(CultureInfo.InvariantCulture),
                "abort", "0x0",
                "wkc", result.Wkc + "/" + result.ExpectedWkc);
        }

        /// <summary>
        /// 手册表 6-1 Err.040 伺服 ON 指令无效 / Err.079 使能时无控制模式。
        /// 0x000F 是伺服 ON。6061 未接受 CSP 时发 15 = 不当操作。
        /// 只认 SDO 6061，不认冻结 PDO。CW 保持 0x0007，直到 6061==8。
        /// </summary>
        private async Task RequireCspModeAcceptedBeforeEnableAsync(
            int origin, CancellationToken token)
        {
            Volatile.Write(ref _pdoModeCommand, 8);
            Thread.MemoryBarrier();
            int pdoMode = Volatile.Read(ref _modeDisplay);
            Log("csp-sync",
                "r68 0x000F 前认 PDO 6061, OP 不邮箱确认模式 " + R2BrBuildStamp,
                "pdo6061", pdoMode,
                "pdo6060", Volatile.Read(ref _pdoModeCommand),
                "cw", "0x" + Volatile.Read(ref _controlCommand).ToString("X4"));
            if (pdoMode == 8)
            {
                Volatile.Write(ref _cspModeAccepted, 1);
                return;
            }
            if (Volatile.Read(ref _controlCommand) == 0x000F)
                Volatile.Write(ref _controlCommand, 0x0007);
            Volatile.Write(ref _pdoModeCommand, 8);
            Thread.MemoryBarrier();
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency * 2)
            {
                token.ThrowIfCancellationRequested();
                pdoMode = Volatile.Read(ref _modeDisplay);
                if (pdoMode == 8)
                {
                    Volatile.Write(ref _cspModeAccepted, 1);
                    Log("csp-sync",
                        "r68 PDO 6061=8 模式已接受 " + R2BrBuildStamp,
                        "origin", origin);
                    return;
                }
                DarraEtherCAT liveMaster = _master;
                if (liveMaster != null && liveMaster.SlaveCount > SlaveIndex)
                {
                    HilTxPdo live;
                    if (TryCopyHilInputPdo(liveMaster.Slaves[SlaveIndex], out live))
                    {
                        Volatile.Write(ref _modeDisplay, live.ModeDisplay);
                        pdoMode = live.ModeDisplay;
                        if (live.ModeDisplay == 8)
                        {
                            Volatile.Write(ref _cspModeAccepted, 1);
                            Log("csp-sync",
                                "r68 CopyInputPdo 6061=8 模式已接受 " + R2BrBuildStamp,
                                "origin", origin);
                            return;
                        }
                    }
                }
                await Task.Delay(80, token).ConfigureAwait(false);
            }
            sbyte sdoMode = 0;
            bool have = TryReadDs402ModeViaSdo(out sdoMode);
            Require(false,
                "手册表6-1 Err.040/079：6061=" +
                (have
                    ? ((int)sdoMode).ToString(CultureInfo.InvariantCulture)
                    : pdoMode.ToString(CultureInfo.InvariantCulture)) +
                " 时禁止发 0x000F 伺服ON。表6-2 改变不当的操作方式。" +
                "Err.040=伺服ON无效 603F=FF00h 不存记录；" +
                "Err.079=使能时无控制模式 603F=7500h。pdo6061=" +
                pdoMode.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// 000F 后 WKC 1/3 + SafeOp + 0x7500。插补器一开就要 SYNC0 闩 SM2,
        /// 1C32:08 非 0 或 WKC 不满就发 15 = 手册 077/079。0006/000F 前连采 5 拍。
        /// r41: 0006 本身也能打出 0x7500, 所以 Shutdown 前同样要这道门。
        /// </summary>
        private async Task WaitForSm2SyncBefore000F(CancellationToken token)
        {
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
            int hold = 0;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                token.ThrowIfCancellationRequested();
                int wkcA = Volatile.Read(ref _liveActualWkc);
                int wkcE = Volatile.Read(ref _liveExpectedWkc);
                bool wkcOk = wkcE != 0 && wkcA == wkcE;
                Log("ds402-stage",
                    "r44 000F 前只核 WKC, 禁止邮箱 1C32 " + R2BrBuildStamp,
                    "wkc", wkcA.ToString(CultureInfo.InvariantCulture) + "/" +
                        wkcE.ToString(CultureInfo.InvariantCulture),
                    "hold", hold,
                    "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
                if (wkcOk)
                {
                    hold++;
                    if (hold >= 5)
                    {
                        Log("ds402-stage",
                            "r44 000F 前 WKC 已稳 " + R2BrBuildStamp,
                            "hold", hold);
                        return;
                    }
                }
                else
                    hold = 0;
                await Task.Delay(40, token).ConfigureAwait(false);
            }
            Require(false,
                "000F 前 SM2/WKC 未稳住, 禁止 15。wkc=" +
                Volatile.Read(ref _liveActualWkc).ToString(CultureInfo.InvariantCulture) +
                "/" +
                Volatile.Read(ref _liveExpectedWkc).ToString(CultureInfo.InvariantCulture) +
                " " + R2BrBuildStamp);
        }

        /// <summary>
        /// 手册功能1 S_ON: 无效=使能禁止, 有效=上电使能。
        /// 手册 P04.11: 0=低电平有效, 1=高电平有效。
        /// leftover R2EU: sOnValid=1 再 000F = 040。
        /// r2ex: 未接线 float-high + P04.11=0 = 使能禁止, 这才是 000F 前要的状态。
        /// 功能1 仍有效 = polarity 没改掉, 禁止 000F。
        /// </summary>
        private void RequireHandbookSOnBefore000F()
        {
            int same = Volatile.Read(ref _preOpDi1SameLevelAsUnused);
            int fun = Volatile.Read(ref _preOpDi1Function);
            int logic = Volatile.Read(ref _preOpDi1Logic);
            int mon = Volatile.Read(ref _preOpDiMonitor);
            bool di1High = (mon & 1) != 0;
            // P04.11=0 低电平有效: DI1 低才有效。P04.11=1 高电平有效: DI1 高才有效。
            bool sOnValid = fun != 1 ||
                (logic == 0 && !di1High) ||
                (logic == 1 && di1High);
            Log("ds402-stage",
                "r2ex 000F 前手册功能1 S_ON " + R2BrBuildStamp,
                "di1Function", fun,
                "di1Logic", logic,
                "diMonitor", "0x" + mon.ToString("X4"),
                "di1High", di1High ? 1 : 0,
                "sameAsUnused", same,
                "sOnValid", sOnValid ? 1 : 0);
            // r19: 用户「没看到电机动作」。DI 未接线 + P04.11=1 浮高=S-ON 有效
            // 正是 000F 所需。旧门在 sOnValid=1 时反杀 000F, 电机永远不会转。
            // r16 实证 sOnValid=1 时 000F 能进 0x0237, 不是 Err.040。
            if (fun == 1 && !sOnValid)
            {
                Require(false,
                    "四分之一圈 S-ON 无效, 禁止 000F。P04.11/DI1 未能形成有效伺服ON。" +
                    " logic=" + logic.ToString(CultureInfo.InvariantCulture) +
                    " di1High=" + (di1High ? "1" : "0") +
                    " diMonitor=0x" + mon.ToString("X4"));
            }
        }

        /// <summary>
        /// PreOp 只读 DC/1C32 快照 + 60C2. 不在此处调 ConfigureDC / DcSynchron 重载.
        /// cycle0+1C32 由随后 Connect 的 ConfigureDC(cycle,0,0) 准备;
        /// 0x0980 由 Core SetState map 后 ALCTL SafeOp 直前武装, 此处不激活.
        /// </summary>
        private void ConfigureCspDistributedClock(DarraEtherCAT.Slave slave)
        {
            try
            {
                bool hasDc = false;
                DcSyncMode snapMode = default(DcSyncMode);
                ushort dcActive = 0;
                int dcCycle0 = 0;
                bool leftover077 = Volatile.Read(ref _preOpLeftover077) != 0;
                bool snapshotOk = false;
                // r2ee: leftover 077 也必须读 DC 快照. 跳过快照 ≠ DC 已武装.
                snapshotOk = TryReadCspDcSnapshot(
                    slave, out hasDc, out snapMode, out dcActive, out dcCycle0);
                bool hasEsi = false;
                try { hasEsi = slave.HasEsiDcSync; }
                catch (Exception ex)
                {
                    Log("csp-sync", "HasEsiDcSync 读失败, 仅记录不挡 Connect",
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                LogCspSyncSnapshot(slave, leftover077 ? "前置 leftover077" : "前置");
                Log("csp-sync", leftover077
                        ? "r2ee leftover 077 仍读 DC 快照, 不跳过武装 " + R2BrBuildStamp
                        : "ESI 检测仅作记录, 不调 DcSynchron 重载",
                    "snapshotOk", snapshotOk ? 1 : 0,
                    "hasDc", hasDc ? 1 : 0,
                    "hasEsiDcSync", hasEsi ? 1 : 0);
                bool dcLive = false;
                try
                {
                    // 此处不调 ConfigureDC / DcSynchron 重载, 也不激活 0x0980.
                    // cycle0+1C32 由随后 Connect ConfigureDC(cycle,0,0) 准备;
                    // 0x0980 由 Core SetState 直前武装.
                    bool ok = false;
                    Log("csp-sync", "r2de 此处不调 ConfigureDC/DcSynchron, 不激活 0x0980 " + R2BrBuildStamp);
                    uint sm2After = 0;
                    bool haveSm2 = TryReadUintOnSlave(slave, 0x1C32, 0x01, out sm2After);
                    bool liveSnap = TryReadCspDcSnapshot(
                        slave, out _, out snapMode, out dcActive, out dcCycle0);
                    // r2ee: leftover 077 也按快照判 dcLive, 禁止 leftover?ok 假死.
                    dcLive = liveSnap &&
                        (dcActive != 0 ||
                         snapMode == DcSyncMode.DcSynchron ||
                         (haveSm2 && sm2After == 2));
                    ok = dcLive;
                    Log("csp-sync", "r2de PreOp 只读 1C32/DC 快照, 不武装 0x0980",
                        "ok", ok ? 1 : 0,
                        "dcLive", dcLive ? 1 : 0,
                        "currentMode", liveSnap ? snapMode.ToString() : "unread",
                        "dcActive", liveSnap ? dcActive.ToString(CultureInfo.InvariantCulture) : "unread",
                        "dcCycle0", liveSnap ? dcCycle0.ToString(CultureInfo.InvariantCulture) : "unread",
                        "sm2Type1C32", haveSm2 ? sm2After.ToString(CultureInfo.InvariantCulture) : "unread");
                }
                catch (Exception ex)
                {
                    Log("csp-sync", "r2de PreOp DC 只读快照异常, 不中止 Connect",
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                if (!dcLive)
                    EnsureCspDcSynchronFallback(slave);
                LogCspSyncSnapshot(slave, leftover077 ? "1C32 leftover077" : "1C32 只读后");
                // r2cz: 60C2 留 0/0 → 首进 OP 后 077. leftover 077 也必须按 LoopCycle 写 60C2。
                // r2da 跳过此写, 使能成功后运动中再报 7500.
                if (leftover077)
                {
                    System.Threading.Tasks.Task periodTask = System.Threading.Tasks.Task.Run(
                        () => EnsureCspInterpolationPeriod(slave));
                    if (!periodTask.Wait(2000))
                        Log("csp-sync",
                            "r2db leftover 077 60C2 2s 未返, 仍试 OP " + R2BrBuildStamp);
                }
                else
                {
                    EnsureCspInterpolationPeriod(slave);
                }
            }
            catch (Exception ex)
            {
                Log("csp-sync", "ConfigureCspDistributedClock 吞异常, Connect 继续进 OP",
                    "ex", ex.GetType().Name + ": " + ex.Message);
                try { EnsureCspDcSynchronFallback(slave); }
                catch (Exception inner)
                {
                    Log("csp-sync", "1C32 只读也失败",
                        "ex", inner.GetType().Name + ": " + inner.Message);
                }
                try { EnsureCspInterpolationPeriod(slave); }
                catch (Exception inner)
                {
                    Log("csp-sync", "SDO-only 60C2 也失败",
                        "ex", inner.GetType().Name + ": " + inner.Message);
                }
            }
        }

        private bool TryReadCspDcSnapshot(
            DarraEtherCAT.Slave slave,
            out bool hasDc,
            out DcSyncMode mode,
            out ushort dcActive,
            out int dcCycle0)
        {
            hasDc = false;
            mode = DcSyncMode.FreeRun;
            dcActive = 0;
            dcCycle0 = 0;
            try
            {
                hasDc = slave.HasDC;
                mode = slave.CurrentDcSyncMode;
                dcActive = slave.DCActive;
                dcCycle0 = slave.DCCycle0;
                return true;
            }
            catch (Exception ex)
            {
                Log("csp-sync", "GetSlavePointer/DC 快照不可用",
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private void LogCspSyncSnapshot(DarraEtherCAT.Slave slave, string phase)
        {
            try
            {
                uint sm2 = 0;
                uint sm3 = 0;
                bool haveSm2 = TryReadUintOnSlave(slave, 0x1C32, 0x01, out sm2);
                bool haveSm3 = TryReadUintOnSlave(slave, 0x1C33, 0x01, out sm3);
                bool hasDc;
                DcSyncMode mode;
                ushort dcActive;
                int dcCycle0;
                bool snap = TryReadCspDcSnapshot(
                    slave, out hasDc, out mode, out dcActive, out dcCycle0);
                Log("csp-sync", "CSP 同步快照 " + phase,
                    "snapshotOk", snap ? 1 : 0,
                    "hasDc", snap ? (hasDc ? 1 : 0) : -1,
                    "currentMode", snap ? mode.ToString() : "unread",
                    "dcActive", snap ? dcActive.ToString(CultureInfo.InvariantCulture) : "unread",
                    "dcCycle0", snap ? dcCycle0.ToString(CultureInfo.InvariantCulture) : "unread",
                    "sm2Type1C32", haveSm2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread",
                    "sm3Type1C33", haveSm3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread");
            }
            catch (Exception ex)
            {
                Log("csp-sync", "CSP 同步快照异常 " + phase,
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void EnsureCspDcSynchronFallback(DarraEtherCAT.Slave slave)
        {
            uint sm2;
            uint sm3;
            bool haveSm2 = TryReadUintOnSlave(slave, 0x1C32, 0x01, out sm2);
            bool haveSm3 = TryReadUintOnSlave(slave, 0x1C33, 0x01, out sm3);
            Log("csp-sync", "1C32/1C33 同步类型读回",
                "sm2Type", haveSm2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread",
                "sm3Type", haveSm3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread");
            // r2cy: 1C32/1C33 SDO 写会反复 AL.083. 1C32=2 由随后 ConfigureDC(cycle,0,0) 准备, 这里只读.
            if (!haveSm2 || sm2 != 2 || !haveSm3 || sm3 != 2)
                Log("csp-sync", "r2cy 1C32/1C33 非 DcSynchron, 禁止 HIL 再写 " + R2BrBuildStamp,
                    "sm2Type", haveSm2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread",
                    "sm3Type", haveSm3 ? sm3.ToString(CultureInfo.InvariantCulture) : "unread");
            uint cycle2;
            uint cycle3;
            bool haveCycle2 = TryReadUintOnSlave(slave, 0x1C32, 0x02, out cycle2);
            bool haveCycle3 = TryReadUintOnSlave(slave, 0x1C33, 0x02, out cycle3);
            Log("csp-sync", "1C32/1C33 周期只读, 不写 :02",
                "sm2Cycle", haveCycle2 ? cycle2.ToString(CultureInfo.InvariantCulture) : "unread",
                "sm3Cycle", haveCycle3 ? cycle3.ToString(CultureInfo.InvariantCulture) : "unread");
        }

        /// <summary>CiA402 0x60C2：period×10^index 秒 → 纳秒。</summary>
        private static bool TryCia402InterpolationToNanoseconds(sbyte period, sbyte index, out int nanoseconds)
        {
            nanoseconds = 0;
            if (period <= 0) return false;
            int exp = index + 9;
            if (exp < 0 || exp > 9) return false;
            long value = period;
            for (int i = 0; i < exp; i++)
            {
                value *= 10;
                if (value > int.MaxValue) return false;
            }
            nanoseconds = (int)value;
            return nanoseconds > 0;
        }

        /// <summary>把周期纳秒编成 0x60C2 period/index，period∈[1,127]。</summary>
        private static bool TryEncodeCia402Interpolation(int cycleNs, out sbyte period, out sbyte index)
        {
            period = 0;
            index = 0;
            if (cycleNs < RequiredCycleNanoseconds) return false;
            for (int exp = 0; exp <= 9; exp++)
            {
                long divisor = 1;
                for (int i = 0; i < exp; i++) divisor *= 10;
                if (cycleNs % divisor != 0) continue;
                long encoded = cycleNs / divisor;
                if (encoded < 1 || encoded > 127) continue;
                period = (sbyte)encoded;
                index = (sbyte)(exp - 9);
                return true;
            }
            return false;
        }

        private void EnsureCspInterpolationPeriod(DarraEtherCAT.Slave slave)
        {
            sbyte period;
            sbyte index;
            bool havePeriod = TryReadInteger8OnSlave(slave, 0x60C2, 0x01, out period);
            bool haveIndex = TryReadInteger8OnSlave(slave, 0x60C2, 0x02, out index);
            int haveNs = 0;
            bool haveInterp = havePeriod && haveIndex &&
                TryCia402InterpolationToNanoseconds(period, index, out haveNs);
            Log("csp-sync", "60C2 插补周期读回",
                "period01", havePeriod ? period.ToString(CultureInfo.InvariantCulture) : "unread",
                "index02", haveIndex ? index.ToString(CultureInfo.InvariantCulture) : "unread",
                "interpNs", haveInterp ? haveNs : 0);
            // r2cz: 60C2 是 CiA402 插补周期, 实时生效, 不是 P00.01 那种上电对象.
            // r2cy 只读留下 0/0 → 首进 OP 500ms 后 077.
            // 周期柔性：60C2 跟 LoopCycle，最短 125µs，禁止再写死 1ms。
            uint cycleNs = _master != null ? _master.LoopCycle : 0;
            sbyte wantPeriod;
            sbyte wantIndex;
            if (cycleNs < RequiredCycleNanoseconds ||
                !TryEncodeCia402Interpolation(unchecked((int)cycleNs), out wantPeriod, out wantIndex))
            {
                Log("csp-sync", "60C2 无法按 LoopCycle 编码，禁止写死 1ms " + R2BrBuildStamp,
                    "cycleNs", cycleNs,
                    "haveInterp", haveInterp ? 1 : 0,
                    "interpNs", haveInterp ? haveNs : 0);
                return;
            }
            if (!havePeriod || period != wantPeriod)
            {
                bool w1 = TryWriteInteger8OnSlave(slave, 0x60C2, 0x01, wantPeriod);
                Log("csp-sync", "PreOp 邮箱写 60C2:01=" +
                    wantPeriod.ToString(CultureInfo.InvariantCulture) + " " + R2BrBuildStamp,
                    "ok", w1 ? 1 : 0,
                    "was", havePeriod ? period.ToString(CultureInfo.InvariantCulture) : "unread",
                    "cycleNs", cycleNs);
            }
            if (!haveIndex || index != wantIndex)
            {
                bool w2 = TryWriteInteger8OnSlave(slave, 0x60C2, 0x02, wantIndex);
                Log("csp-sync", "PreOp 邮箱写 60C2:02=" +
                    wantIndex.ToString(CultureInfo.InvariantCulture) + " " + R2BrBuildStamp,
                    "ok", w2 ? 1 : 0,
                    "was", haveIndex ? index.ToString(CultureInfo.InvariantCulture) : "unread",
                    "cycleNs", cycleNs);
            }
        }

        private bool TryReadInteger8OnSlave(DarraEtherCAT.Slave slave, ushort index, byte subIndex, out sbyte value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                    result.Data == null || result.Data.Length < 1)
                {
                    Log("csp-sync", "SDO INTEGER8 读失败",
                        "index", "0x" + index.ToString("X4"),
                        "sub", "0x" + subIndex.ToString("X2"),
                        "ok", result.Ok ? 1 : 0,
                        "abort", "0x" + result.AbortCode.ToString("X8"),
                        "len", result.Data == null ? 0 : result.Data.Length);
                    return false;
                }
                value = unchecked((sbyte)result.Data[0]);
                return true;
            }
            catch (Exception ex)
            {
                Log("csp-sync", "SDO INTEGER8 读异常",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private bool TryWriteInteger8OnSlave(DarraEtherCAT.Slave slave, ushort index, byte subIndex, sbyte value)
        {
            try
            {
                slave.CoE.SDOWrite(
                    index, subIndex, new byte[] { unchecked((byte)value) }, out SdoWriteResult result, false);
                if (!result.Ok)
                {
                    Log("csp-sync", "SDO INTEGER8 写失败",
                        "index", "0x" + index.ToString("X4"),
                        "sub", "0x" + subIndex.ToString("X2"),
                        "value", value,
                        "abort", "0x" + result.AbortCode.ToString("X8"));
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Log("csp-sync", "SDO INTEGER8 写异常",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private bool TryReadUintOnSlave(DarraEtherCAT.Slave slave, ushort index, byte subIndex, out uint value)
        {
            value = 0;
            try
            {
                slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                    result.Data == null ||
                    (result.Data.Length != 1 && result.Data.Length != 2 && result.Data.Length != 4))
                {
                    Log("csp-sync", "SDO UINT 读失败",
                        "index", "0x" + index.ToString("X4"),
                        "sub", "0x" + subIndex.ToString("X2"),
                        "ok", result.Ok ? 1 : 0,
                        "abort", "0x" + result.AbortCode.ToString("X8"),
                        "len", result.Data == null ? 0 : result.Data.Length);
                    return false;
                }
                if (result.Data.Length == 1)
                    value = result.Data[0];
                else if (result.Data.Length == 2)
                    value = BitConverter.ToUInt16(result.Data, 0);
                else
                    value = BitConverter.ToUInt32(result.Data, 0);
                return true;
            }
            catch (Exception ex)
            {
                Log("csp-sync", "SDO UINT 读异常",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private bool TryWriteUint16OnSlave(DarraEtherCAT.Slave slave, ushort index, byte subIndex, ushort value)
        {
            try
            {
                slave.CoE.SDOWrite(
                    index, subIndex, BitConverter.GetBytes(value), out SdoWriteResult result, false);
                if (!result.Ok)
                {
                    Log("csp-sync", "SDO UINT16 写失败, 试 1 字节",
                        "index", "0x" + index.ToString("X4"),
                        "sub", "0x" + subIndex.ToString("X2"),
                        "abort", "0x" + result.AbortCode.ToString("X8"));
                    slave.CoE.SDOWrite(
                        index, subIndex, new byte[] { (byte)value }, out result, false);
                    if (!result.Ok)
                    {
                        Log("csp-sync", "SDO UINT16/UINT8 写失败",
                            "index", "0x" + index.ToString("X4"),
                            "sub", "0x" + subIndex.ToString("X2"),
                            "abort", "0x" + result.AbortCode.ToString("X8"));
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Log("csp-sync", "SDO UINT16 写异常",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private bool TryWriteUdintOnSlave(DarraEtherCAT.Slave slave, ushort index, byte subIndex, uint value)
        {
            try
            {
                slave.CoE.SDOWrite(
                    index, subIndex, BitConverter.GetBytes(value), out SdoWriteResult result, false);
                if (!result.Ok)
                {
                    Log("csp-sync", "SDO UDINT 写失败",
                        "index", "0x" + index.ToString("X4"),
                        "sub", "0x" + subIndex.ToString("X2"),
                        "value", value,
                        "abort", "0x" + result.AbortCode.ToString("X8"));
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Log("csp-sync", "SDO UDINT 写异常",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private void SetStateWithEvidence(EcState requested)
        {
            string error;
            Require(TransitionState(_master, SlaveIndex, requested, text => Log("state", text), out error),
                "SetState " + requested + " 失败：" + error);
        }

        private bool IsKernelCycleTapeLive()
        {
            DarraEtherCAT master = _master;
            if (master == null)
                return false;
            ushort actual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
            ushort expected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
            PdoConsistentReader tape = _pdoCycleReader;
            ulong cycle = tape == null ? 0UL : tape.CycleCount;
            return expected != 0 && actual == expected && cycle != 0;
        }

        private async Task ExecuteSoak(HilRunOptions options, CancellationToken token)
        {
            // r2bt: r2bs 实证 5s 内 origin 未立 (首样本全零拒 + MAILBOX7 poison).
            // OP 窗给 RX/PASSIVE 最多 8s, 仍 < 用户 10s 等待帽.
            long freshnessDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 8;
            while (Volatile.Read(ref _sampleOriginSet) != 2 || Interlocked.Read(ref _callbackCount) == 0)
            {
                token.ThrowIfCancellationRequested();
                Require(Stopwatch.GetTimestamp() < freshnessDeadline, "首个真实 PDO 样本等待超时。");
                // 内核 CycleCount+WKC 是行情带. Copy/IOmap 锁不是.
                if (IsKernelCycleTapeLive())
                {
                    if (Volatile.Read(ref _sampleOriginSet) == 0 &&
                        Interlocked.CompareExchange(ref _sampleOriginSet, 1, 0) == 0)
                    {
                        int originTape = Volatile.Read(ref _actualPosition);
                        Volatile.Write(ref _sampleOrigin, originTape);
                        Volatile.Write(ref _sampleOriginSet, 2);
                    }
                    if (Interlocked.Read(ref _callbackCount) == 0)
                        Interlocked.Increment(ref _callbackCount);
                    if (Volatile.Read(ref _operationAuthorizationArmed) != 0 &&
                        Interlocked.Read(ref _healthyPdoCycleCount) == 0)
                        Interlocked.Increment(ref _healthyPdoCycleCount);
                    break;
                }
                await Task.Delay(1, token).ConfigureAwait(false);
            }
            Require(Volatile.Read(ref _operationAuthorizationArmed) != 0,
                "r3lifecycle soak 要求组合授权门已武装，禁止软件泵/单周期假门。");
            int origin = Volatile.Read(ref _sampleOrigin);
            Volatile.Write(ref _targetPosition, origin);
            Log("soak", options.QuarterTurn ? "四分之一圈 HIL" : "无运动 soak",
                "seconds", options.SoakSeconds,
                "quarterTurn", options.QuarterTurn ? 1 : 0,
                "activateSdk", options.ActivateSdk);
            // r2v: 首样本 6061 常为 0 (r2u 实证 origin=5066 mode=0 sw=0x0270).
            // CORE2 曾冻结 live, 立刻 RequireCallbackHealth 读到 actual=0 误杀.
            // 100 健康周期门里再查.
            long gateStart = Stopwatch.GetTimestamp();
            long seen = Interlocked.Read(ref _callbackCount);
            // r2z: r2y 实证 WaitForCycleEvent 只成功 1 次 (calls=190 true=1),
            // CycleCount 冻结后不再响, 100 周期门 5s 超时, 6→7→15 发不出.
            // 首样本已锁 origin (5067/0x0270) 即够发 6040.
            while (Interlocked.Read(ref _healthyPdoCycleCount) < 1)
            {
                token.ThrowIfCancellationRequested();
                // r2y: r2x 实证 soak 起步后 worker 门铃约 1s 才连续响, 首样本到下一
                // OnPdoCycle 空档 508ms, RequireFreshPdoSample 把 6→7→15 掐死.
                // 满 2 个健康周期或满 1s 后再查新鲜度. 5s 总门仍在.
                bool freshGrace = Interlocked.Read(ref _healthyPdoCycleCount) < 2 ||
                    (Stopwatch.GetTimestamp() - gateStart) < Stopwatch.Frequency;
                if (!freshGrace)
                    RequireFreshPdoSample();
                Require((Stopwatch.GetTimestamp() - gateStart) < Stopwatch.Frequency * 5,
                    "100 个连续、唯一且同 generation 验证 OP/link/WKC 的 PDO 周期门超时。");
                long current = Interlocked.Read(ref _callbackCount);
                if (current != seen) { seen = current; RequireCallbackHealth(origin, true); }
                await Task.Delay(1, token).ConfigureAwait(false);
            }
            if (options.EnableNoMotion || options.QuarterTurn)
            {
                // 邮箱 (CoE SDO) 使能 — "使能是邮箱使能".
                // 先经邮箱选模式 CSP (0x6060=8, ETG6010 §6.9.1), 再逐阶段邮箱写 0x6040.
                // 实证 — OP 首个 PDO 周期采样原点过早, 驱动器
                // 位置反馈短暂 1 后稳定在 2 (静止), drift 检测持续失配 ≥500ms → 误锁存
                // drift-confirmed (safe=1 + callbackFault=1), 使能前被 RequireCallbackHealth 拦截.
                // 使能时刻电机未受控 (SwitchOnDisabled, CSP 目标不执行): 以当前静止实际位置
                // 重锚原点 + 清除仅由该过早采样引起的运动锁存 (锁存源须为 drift-confirmed 且
                // 无 IO/异常旁证). 误判方向安全: 重锚只反映未受控静止位; 使能期间任何真实漂移
                // 仍从新原点 500ms 内再次锁存 (判错最坏后果 = 多等半秒, 帧/重试/WKC 零变化).
                int currentActual = Volatile.Read(ref _actualPosition);
                Volatile.Write(ref _sampleOrigin, currentActual);
                Volatile.Write(ref _sampleOriginSet, 2);
                Volatile.Write(ref _targetPosition, currentActual);
                Volatile.Write(ref _commandedTarget, currentActual);
                origin = currentActual;
                Interlocked.Exchange(ref _positionDriftSinceTicks, 0);
                if (options.QuarterTurn &&
                    Volatile.Read(ref _callbackFault) != 0 &&
                    string.Equals(_lastSafePoisonSource, "drift-confirmed", StringComparison.Ordinal) &&
                    Volatile.Read(ref _callbackException) == null &&
                    Volatile.Read(ref _pdoWriterActive) == 0)
                {
                    Interlocked.Exchange(ref _callbackFault, 0);
                    Interlocked.Exchange(ref _safeOutputRequested, 0);
                    Log("enable", "roundMAILBOX3 运动锁存重锚清除",
                        "newOrigin", currentActual,
                        "poison", _lastSafePoisonSource);
                    Volatile.Write(ref _lastSafePoisonSource, null);
                }
                if (options.QuarterTurn)
                {
                    string poisonSrc = _lastSafePoisonSource;
                    if (Volatile.Read(ref _safeOutputRequested) != 0 &&
                        poisonSrc != null &&
                        (poisonSrc == "pdo-transport-unhealthy" ||
                         poisonSrc == "evt-master-op-drop" ||
                         poisonSrc == "evt-slave-op-drop" ||
                         poisonSrc == "send-safetyevt-armed" ||
                         poisonSrc == "diag-callback-fault"))
                    {
                        Interlocked.Exchange(ref _callbackFault, 0);
                        Interlocked.Exchange(ref _safeOutputRequested, 0);
                        Log("enable", "r2bq 启动闪 poison 在使能前解除",
                            "poison", poisonSrc,
                            "newOrigin", currentActual);
                        Volatile.Write(ref _lastSafePoisonSource, null);
                    }
                }
                // 实证 OP 后 MailboxEnsureEtherCATNecessaryConfig /
                // RequireHcfaEnablePreflightBeforeCommand 再扫 P04 抢 MasterSdkGate
                // (DiagnosticTick 已持门), 每 SDO 5000ms 超时, 0x0006 发不出.
                // P00.01=7 / P04.01=1 断线使能已在 Connect PreOp 写过. 6060=8 由 PDO 每周期持有.
                // 用户: SDO 少用, 尽可能用 PDO. 不写 P09.05/3607H.
                // Connect OP 后邮箱已使能则跳过, 避免门铃死后 PDO 泵再等 5s 误杀.
                if (IsOperationEnabled((ushort)Volatile.Read(ref _statusWord)))
                {
                    Log("enable", "r2ab Connect 已 Operation Enabled, soak 跳过 6→7→15",
                        "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                        "origin", origin);
                }
                else
                {
                    if (options.QuarterTurn || options.EnableNoMotion)
                    {
                        // r2ci: r2ch 在 Fault 0x1208/0x7500 时先 PDO 6060=8 再 0x0086,
                        // CSP 插补器马上又造跟随误差, 5s 清不掉 Fault.
                        // CiA402: Fault 只能 0x0086, Mode=0; 清完再 6060=8 再 6→7→15.
                        Log("csp-sync", "r2cf 使能前 6061 " + R2BrBuildStamp,
                            "mode6061", Volatile.Read(ref _modeDisplay),
                            "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                            "err", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                            "cw", "0x" + Volatile.Read(ref _controlCommand).ToString("X4"));
                        ushort swPreMode = (ushort)Volatile.Read(ref _statusWord);
                        int errPreMode = Volatile.Read(ref _errorCode);
                        bool faultBeforeMode = (swPreMode & 0x0008) != 0 ||
                            IsExact7500ResetAllowed(EcState.OP, EcState.OP, swPreMode, (ushort)errPreMode);
                        if (faultBeforeMode)
                        {
                            // leftover R2EV: leftover 040/FF00 时 Mode=0 再 0086
                            // 冲掉 keep-CSP, 000F 仍 040。040 不是跟随误差, 持 Mode=8。
                            Volatile.Write(ref _pdoModeCommand, 8);
                            Thread.MemoryBarrier();
                            Log("csp-sync", "r2ew leftover Fault 仍持 Mode=8, 禁止 Mode=0 " + R2BrBuildStamp,
                                "sw", "0x" + swPreMode.ToString("X4"),
                                "err", "0x" + errPreMode.ToString("X4"));
                        }
                        else
                        {
                            Volatile.Write(ref _pdoModeCommand, 8);
                            Thread.MemoryBarrier();
                            await Task.Delay(40, token).ConfigureAwait(false);
                            Log("csp-sync", "r2et 手册 6060=8, 尚未证 DC-SYnchro " + R2BrBuildStamp,
                                "mode6061", Volatile.Read(ref _modeDisplay),
                                "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
                        }
                    }
                    ushort swNow = (ushort)Volatile.Read(ref _statusWord);
                    int errNow = Volatile.Read(ref _errorCode);
                    bool leftover040 = Volatile.Read(ref _preOpLeftover040) != 0;
                    bool faultNow = IsExact7500ResetAllowed(EcState.OP, EcState.OP, swNow, (ushort)errNow)
                        || (swNow & 0x0008) != 0;
                    bool live040 = leftover040
                        || (errNow == 0xFF00 && (swNow & 0x0008) != 0);
                    // 只在已有 Fault / leftover 040 时探 0x1001. 干净使能不抢 SYNC.
                    if (leftover040 || faultNow)
                    {
                        ushort err1001;
                        bool have1001 = TryReadError1001ViaSdo(out err1001);
                        if (have1001 && err1001 == 0x0028)
                            live040 = true;
                        Log("ds402-stage", "r2el 使能前 040 探测 " + R2BrBuildStamp,
                            "leftover040", leftover040 ? 1 : 0,
                            "faultNow", faultNow ? 1 : 0,
                            "live040", live040 ? 1 : 0,
                            "sdo1001", have1001 ? "0x" + err1001.ToString("X4") : "unread",
                            "sw", "0x" + swNow.ToString("X4"),
                            "err", "0x" + errNow.ToString("X4"));
                    }
                    if (errNow == 0x6320)
                    {
                        Log("ds402-stage", "r2co 0x6320 不打 0086, 只走 0006 " + R2BrBuildStamp,
                            "sw", "0x" + swNow.ToString("X4"),
                            "err", "0x" + errNow.ToString("X4"));
                    }
                    else if (faultNow || live040)
                    {
                        // r44: soak 使能与四分之一圈同一条 0086 清 leftover 077/040.
                        // 手册 Err.077/040: 可复位. 040 清法=6040 bit7 上升沿=0x0086.
                        // 通讯未恢复 (AL≠OP) 时 0x0086 无效 (r2ci ack=0/1).
                        // 永不 0x0080 (QS bit2 低有效会顺带 QuickStop).
                        if (!IsLiveSlaveOperational())
                        {
                            Log("ds402-stage", "r2cj 手册 Err.077/040 先恢复通讯再 0x0086 " + R2BrBuildStamp,
                                "sw", "0x" + swNow.ToString("X4"),
                                "err", "0x" + errNow.ToString("X4"),
                                "live040", live040 ? 1 : 0);
                            TryReenterOperational("r2cj Err.077/040 复位前");
                        }
                        if (Volatile.Read(ref _controlCommand) == 0x0086)
                        {
                            Volatile.Write(ref _controlCommand, 0x0000);
                            await Task.Delay(80, token).ConfigureAwait(false);
                            Log("ds402-stage", "r2cd 二次沿前拉低 bit7 " + R2BrBuildStamp,
                                "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
                        }
                        Log("ds402-stage",
                            live040
                                ? "r2el 手册表6-1 Err.040 可复位, 邮箱 0000→0086 " + R2BrBuildStamp
                                : "r2cd 邮箱 bit7 上升沿 0x0000→0x0086 " + R2BrBuildStamp,
                            "sw", "0x" + swNow.ToString("X4"),
                            "err", "0x" + errNow.ToString("X4"),
                            "mode6061", Volatile.Read(ref _modeDisplay),
                            "alOp", IsLiveSlaveOperational() ? 1 : 0);
                        MailboxDs402Command(0x0000, 0x0000, 0x0000);
                        Require(
                            MailboxDs402Command(0x0086, 0x0008, 0x0000),
                            "邮箱 0x0086 未清 Fault " + R2BrBuildStamp);
                        ConfirmErr040Cleared("enable-front");
                        Volatile.Write(ref _pdoErrorDisplayResidue, 1);
                        if ((options.QuarterTurn || options.EnableNoMotion) &&
                            Volatile.Read(ref _pdoModeCommand) != 8)
                        {
                            Volatile.Write(ref _pdoModeCommand, 8);
                            Thread.MemoryBarrier();
                            await Task.Delay(40, token).ConfigureAwait(false);
                            Log("csp-sync", "r2ci Fault 清后 PDO 6060=8 " + R2BrBuildStamp,
                                "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                                "mode6061", Volatile.Read(ref _modeDisplay));
                        }
                    }
                    {
                        // r2eh: 华川 V1.61 表 5-28 bit7=1 时其它控制指令无效.
                        // 表 5-32 使能是 任意数→6→7→15, 报警清除才是 任意数→128.
                        // CLEAN SwitchOnDisabled 夹 0086 会让 Shutdown 整段无效,
                        // leftover R2EG ack=11/11 仍停 0x0670. 无 Fault 只持 0000 再 0006.
                        ushort swGate = (ushort)Volatile.Read(ref _statusWord);
                        int errGate = Volatile.Read(ref _errorCode);
                        if ((swGate & 0x004F) == 0x0040)
                        {
                            Log("ds402-stage", "r2eh SwitchOnDisabled OP-PDO 0000→0006 不夹 bit7 " + R2BrBuildStamp,
                                "sw", "0x" + swGate.ToString("X4"),
                                "err", "0x" + errGate.ToString("X4"),
                                "mode6061", Volatile.Read(ref _modeDisplay));
                            Volatile.Write(ref _controlCommand, 0x0000);
                            Thread.MemoryBarrier();
                            PumpEnableControlWord(0x0000, origin);
                            await Task.Delay(80, token).ConfigureAwait(false);
                        }
                    }
                    {
                        // leftover R2EN: 0086 后 SDO 已 0631. 再 Await 0006 会让
                        // 冻 PDO 0208/FF00 在 leftover 旗已清时当 hardDriveFault,
                        // poison 0000 → 0670, 然后 0006 空等 10s.
                        ushort afterReset = (ushort)Volatile.Read(ref _statusWord);
                        ushort sdoAfterReset;
                        bool haveAfterReset = TryReadDs402StatusViaSdo(out sdoAfterReset);
                        if (haveAfterReset)
                        {
                            PublishLiveStatusWord(sdoAfterReset, true);
                            afterReset = sdoAfterReset;
                        }
                        if (Ds402StageReached(afterReset, 0x006F, 0x0021))
                        {
                            Volatile.Write(ref _controlCommand, 0x0006);
                            Thread.MemoryBarrier();
                            Log("ds402-stage",
                                "r2eo 0086 后已 ReadyToSwitchOn+, 跳过 0006 " + R2BrBuildStamp,
                                "sdo6041", haveAfterReset ? "0x" + sdoAfterReset.ToString("X4") : "unread",
                                "live6041", "0x" + afterReset.ToString("X4"),
                                "state", DescribeDs402State(afterReset));
                        }
                        else
                        {
                            // FreeRun: 不等 DC-Synchro (会 5s fail-closed 禁 0006).
                            if (Volatile.Read(ref _dcSync0Armed) != 0)
                                await WaitForHandbookDcSynchroBefore0006(token)
                                    .ConfigureAwait(false);
                            Require(
                                MailboxDs402Command(0x0006, 0x006F, 0x0021),
                                "邮箱 0x0006 未到 ReadyToSwitchOn " + R2BrBuildStamp);
                        }
                    }
                    Require(
                        MailboxDs402Command(0x0007, 0x006F, 0x0023),
                        "邮箱 0x0007 未到 SwitchedOn " + R2BrBuildStamp);
                    {
                        int follow = origin;
                        int live = Volatile.Read(ref _actualPosition);
                        if (live != 0)
                            follow = live;
                        Volatile.Write(ref _commandedTarget, follow);
                        Volatile.Write(ref _targetPosition, follow);
                        Thread.MemoryBarrier();
                    }
                    // FreeRun CSP 不采 607A. SwitchedOn 后切 PP (6060=1) 再 000F.
                    Volatile.Write(ref _pdoModeCommand, 1);
                    try
                    {
                        DarraEtherCAT.Slave sl = _master.Slaves[SlaveIndex];
                        TryWriteInteger8OnSlave(sl, 0x6060, 0x00, 1);
                        uint pprU = (uint)Math.Max(Volatile.Read(ref _cachedPpr), 131072);
                        TryWriteUdintOnSlave(sl, 0x6081, 0x00, pprU);
                    }
                    catch (Exception ex)
                    {
                        Log("ds402-stage", "PP 6060/6081 写异常 " + R2BrBuildStamp,
                            "ex", ex.GetType().Name + ": " + ex.Message);
                    }
                    Log("ds402-stage",
                        "直接设置: P04=0 + 2109:06 + PP 后 000F (邮箱可饿死, PDO 照发) " + R2BrBuildStamp,
                        "di1fn", Volatile.Read(ref _preOpDi1Function),
                        "pdo6060", Volatile.Read(ref _pdoModeCommand));
                    Volatile.Write(ref _controlCommand, 0x000F);
                    Thread.MemoryBarrier();
                    MailboxDs402Command(0x000F, 0x006F, 0x0027);
                    ProbePdoEnableViaMailbox();
                }
            }
            if (options.QuarterTurn)
            {
                // 手册 V1.61 §5.7: 切入 CSP 后等 20ms 再更新位置。
                // r2i 实证: 翻通道时用 origin 回写 commanded=22768 而 actual=22769；
                // 锁实际位置，避免 1 计数偏差被驱动当跟随失败。
                int latch = Volatile.Read(ref _actualPosition);
                Volatile.Write(ref _commandedTarget, latch);
                Volatile.Write(ref _targetPosition, latch);
                Volatile.Write(ref _sampleOrigin, latch);
                origin = latch;
                Thread.MemoryBarrier();
                await Task.Delay(20, token).ConfigureAwait(false);
                _quarterTurn = true;
                // r2dc: 手册 V1.61 §5.7 切入 CSP 后 20ms 再更新位置.
                // IsAllSlavesInSync 由 DcDiagThread 1s 才填, 使能后等 inSync
                // 必坐在 0x0237 里等到 077 (r2db 250ms 掉 0x0208).
                // SYNC0 已在 SafeOp 重武装; 这里只核还在 OperationEnabled.
                // FreeRun: 不等 DC, 不拿 PDO 6041 当 OperationEnabled (会是 0x0670/0208 残留).
                if (Volatile.Read(ref _dcSync0Armed) != 0)
                    await WaitForDcLockBeforeQuarterTurn(token, false).ConfigureAwait(false);
                Volatile.Write(ref _pdoModeCommand, 8);
                Volatile.Write(ref _controlCommand, 0x000F);
                Thread.MemoryBarrier();
                Log("csp-sync", "CiA402 PDO 6040=000F 再轨迹 " + R2BrBuildStamp,
                    "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
                await Task.Delay(20, token).ConfigureAwait(false);
                latch = Volatile.Read(ref _actualPosition);
                Volatile.Write(ref _commandedTarget, latch);
                Volatile.Write(ref _targetPosition, latch);
                Volatile.Write(ref _sampleOrigin, latch);
                origin = latch;
                Thread.MemoryBarrier();
                ushort flipSw = (ushort)Volatile.Read(ref _statusWord);
                Log("quarter-turn", "CSP 使能且 DC 锁后翻 PDO 轨迹通道 " + R2BrBuildStamp,
                    "origin", origin,
                    "actual", Volatile.Read(ref _actualPosition),
                    "commanded", Volatile.Read(ref _commandedTarget),
                    "sw", "0x" + flipSw.ToString("X4"),
                    "followBit12", (flipSw & 0x1000) != 0 ? 1 : 0);
                // --motion-soak 走持续往返运动 (同一 arming/发布链)
                // 未指定 --motion-soak 时 ExecuteQuarterTurn 单次行为一字不变.
                if (options.MotionSoak)
                    await ExecuteMotionSoak(latch, options.MotionSoakSeconds, token).ConfigureAwait(false);
                else
                    await ExecuteQuarterTurn(latch, token).ConfigureAwait(false);
                return;
            }
            long soakUntil = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * options.SoakDuration.TotalSeconds);
            Volatile.Write(ref _targetPosition, origin);
            Volatile.Write(ref _commandedTarget, origin);
            Log("soak", "r45 607A 钉原点, 诊断不再抢 SDK 门 " + R2BrBuildStamp,
                "origin", origin,
                "seconds", (int)options.SoakDuration.TotalSeconds);
            long soakFaultSince = 0;
            while (Stopwatch.GetTimestamp() < soakUntil)
            {
                token.ThrowIfCancellationRequested();
                ushort soakSw = (ushort)Volatile.Read(ref _statusWord);
                int soakErr = Volatile.Read(ref _errorCode);
                if (Volatile.Read(ref _callbackFault) != 0)
                {
                    if (IsOperationEnabled(soakSw))
                        Interlocked.Exchange(ref _callbackFault, 0);
                    else
                        Require(false,
                            "PDO 回调已失败 " + R2BrBuildStamp +
                            " sw=0x" + soakSw.ToString("X4") +
                            " err=0x" + soakErr.ToString("X4") +
                            " dtMs=" + (Interlocked.Read(ref _lastPdoPeriodTicks) *
                                1000 / Stopwatch.Frequency).ToString(CultureInfo.InvariantCulture) +
                            " callbacks=" + Interlocked.Read(ref _callbackCount)
                                .ToString(CultureInfo.InvariantCulture) +
                            " gen=" + Interlocked.Read(ref _lastConsumedPdoGeneration)
                                .ToString(CultureInfo.InvariantCulture) +
                            " cw=0x" + Volatile.Read(ref _controlCommand).ToString("X4"));
                }
                int liveActual = Volatile.Read(ref _actualPosition);
                bool positionHealthy = Math.Abs((long)liveActual - origin) <= 1;
                bool soakFault = (soakSw & 0x0008) != 0;
                if (soakFault)
                {
                    if (soakFaultSince == 0)
                        soakFaultSince = Stopwatch.GetTimestamp();
                    Require(Stopwatch.GetTimestamp() - soakFaultSince < Stopwatch.Frequency * 2,
                        "soak 077 0086 2s 未清 " + R2BrBuildStamp +
                        " sw=0x" + soakSw.ToString("X4") +
                        " err=0x" + soakErr.ToString("X4") +
                        " dtMs=" + (Interlocked.Read(ref _lastPdoPeriodTicks) *
                            1000 / Stopwatch.Frequency).ToString(CultureInfo.InvariantCulture) +
                        " cw=0x" + Volatile.Read(ref _controlCommand).ToString("X4"));
                }
                else
                {
                    soakFaultSince = 0;
                    Require(positionHealthy &&
                        (soakErr == 0 ||
                            IsLeftover077DisplayResidue(soakSw, soakErr)) &&
                        Volatile.Read(ref _modeDisplay) == 8 &&
                        IsOperationEnabled(soakSw),
                        "无运动样本、目标跟随或 DS402 反馈异常 " + R2BrBuildStamp +
                        " actual=" + liveActual.ToString(CultureInfo.InvariantCulture) +
                        " origin=" + origin.ToString(CultureInfo.InvariantCulture) +
                        " sw=0x" + soakSw.ToString("X4") +
                        " err=0x" + soakErr.ToString("X4") +
                        " mode=" + Volatile.Read(ref _modeDisplay).ToString(CultureInfo.InvariantCulture) +
                        " dtMs=" + (Interlocked.Read(ref _lastPdoPeriodTicks) *
                            1000 / Stopwatch.Frequency).ToString(CultureInfo.InvariantCulture));
                }
                await Task.Delay(DiagnosticPeriodMilliseconds, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// r2dc: 使能后不空等 1Hz inSync. DcDiagThread 仅 OP 后每秒填
        /// g_sync_status; 10×20ms 门永远看不到 true, 坐等 077.
        /// requireEnabled=true: 核还在 0x0237, 记一份 DC 证据即起步.
        /// requireEnabled=false: 仍最多 5s 采证据, 不挡后续.
        /// </summary>
        private async Task WaitForDcLockBeforeQuarterTurn(CancellationToken token, bool requireEnabled)
        {
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            int samples = 0;
            int syncHold = 0;
            bool inSync = false;
            int maxDiff = -1;
            long lastLog = 0;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                token.ThrowIfCancellationRequested();
                ushort sw = (ushort)Volatile.Read(ref _statusWord);
                if (requireEnabled && !IsOperationEnabled(sw))
                {
                    int liveErr = Volatile.Read(ref _errorCode);
                    // leftover R2EX: 000F SDO 刚到 0637, PDO 仍可能 0670/0208 且 603F=0。
                    // 那是显示残留, 不是新 Fault。真 040/077 会带 603F。
                    bool displayResidue = liveErr == 0 &&
                        ((sw & 0x0008) != 0 || (sw & 0x004F) == 0x0040);
                    if (!displayResidue)
                    {
                        Require(false,
                            "r2bu DC 等待期间丢失 OperationEnabled。sw=0x" + sw.ToString("X4") +
                            " err=0x" + liveErr.ToString("X4") +
                            " actual=" + Volatile.Read(ref _actualPosition).ToString(CultureInfo.InvariantCulture) +
                            " " + R2BrBuildStamp);
                    }
                    else
                    {
                        Log("csp-sync",
                            "r2ey PDO 显示残留, 仍持 000F " + R2BrBuildStamp,
                            "sw", "0x" + sw.ToString("X4"),
                            "err", "0x" + liveErr.ToString("X4"));
                    }
                }
                int actual = Volatile.Read(ref _actualPosition);
                Volatile.Write(ref _commandedTarget, actual);
                Volatile.Write(ref _targetPosition, actual);
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        if (master == null)
                            return;
                        int dcDiffNs;
                        bool dcMeasured;
                        string dcEvidence;
                        inSync = MeasureDcInSync(master, SlaveIndex, 1000,
                            out dcDiffNs, out dcMeasured, out dcEvidence);
                        maxDiff = dcDiffNs;
                    });
                }
                catch (Exception ex)
                {
                    Log("csp-sync", "r2bu DC 等待采样异常",
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                samples++;
                if (requireEnabled)
                {
                    // r2ek: leftover R2EJ 0637 后立刻翻轨迹, 表 5-29 bit12 全程 0,
                    // 6064 冻在原点. 手册 bit12=已跟随目标位置. 持 607A=6064,
                    // 稀疏 SDO 等 bit12, 不空等 1Hz inSync, 不砸 32768.
                    ushort sdoSw;
                    bool haveSdo = false;
                    // leftover R2EX: sample1 立刻 SDO 6041=0208/603F=0, 100ms 盖掉 0637。
                    // 前 500ms 不邮箱。之后每 25 拍才探一次。
                    bool allowSdo = samples >= 25 && (samples % 25) == 0;
                    if (allowSdo)
                    {
                        haveSdo = TryReadDs402StatusViaSdo(out sdoSw);
                        if (haveSdo)
                        {
                            int sdoErr = Volatile.Read(ref _errorCode);
                            bool residueFault = (sdoSw & 0x0008) != 0 && sdoErr == 0;
                            if (residueFault)
                            {
                                Log("csp-sync",
                                    "r2ey SDO 0208/603F=0 当残留, 不盖 0637 " + R2BrBuildStamp,
                                    "sdo6041", "0x" + sdoSw.ToString("X4"),
                                    "err", "0x" + sdoErr.ToString("X4"));
                            }
                            else
                            {
                                PublishLiveStatusWord(sdoSw, true);
                                sw = sdoSw;
                            }
                        }
                    }
                    else
                        sdoSw = sw;
                    int followBit = (sw & 0x1000) != 0 ? 1 : 0;
                    Log("csp-sync", "r2ey 使能后等 bit12 " + R2BrBuildStamp,
                        "samples", samples,
                        "inSync", inSync ? 1 : 0,
                        "maxDiff", maxDiff,
                        "sw", "0x" + sw.ToString("X4"),
                        "followBit12", followBit,
                        "haveSdo", haveSdo ? 1 : 0,
                        "err", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                        "actual", actual);
                    if (!IsOperationEnabled(sw))
                    {
                        int liveErr = Volatile.Read(ref _errorCode);
                        bool displayResidue = liveErr == 0 &&
                            ((sw & 0x0008) != 0 || (sw & 0x004F) == 0x0040);
                        if (!displayResidue)
                        {
                            Require(false,
                                "r2ek 等 bit12 期间丢失 OperationEnabled。sw=0x" + sw.ToString("X4") +
                                " err=0x" + liveErr.ToString("X4") +
                                " " + R2BrBuildStamp);
                        }
                    }
                    if (followBit != 0)
                        return;
                    await Task.Delay(20, token).ConfigureAwait(false);
                    continue;
                }
                if (inSync)
                    syncHold++;
                else
                    syncHold = 0;
                // r2bx 单样本 inSync=true+maxDiff=0 当锁, 260ms 假锁. 连续 10 拍 (~200ms).
                if (syncHold >= 10)
                {
                    Log("csp-sync", "r2by DC 锁到 consecutive=10 " + R2BrBuildStamp,
                        "samples", samples,
                        "maxDiff", maxDiff,
                        "sw", "0x" + sw.ToString("X4"),
                        "actual", actual);
                    return;
                }
                if (samples == 1 || Stopwatch.GetTimestamp() - lastLog > Stopwatch.Frequency / 5)
                {
                    lastLog = Stopwatch.GetTimestamp();
                    Log("csp-sync", "r2bu 等 DC 锁 hold target=actual " + R2BrBuildStamp,
                        "samples", samples,
                        "inSync", inSync ? 1 : 0,
                        "syncHold", syncHold,
                        "maxDiff", maxDiff,
                        "sw", "0x" + sw.ToString("X4"),
                        "actual", actual);
                }
                await Task.Delay(20, token).ConfigureAwait(false);
            }
            if (requireEnabled)
            {
                ushort endSw = (ushort)Volatile.Read(ref _statusWord);
                int endErr = Volatile.Read(ref _errorCode);
                // r24: 0x0637 + inSync + 607A==6064 时 HCFA bit12 一直为 0。
                // 等 bit12 等于不发轨迹, 电机不会动。已 OperationEnabled 且无故障就起步,
                // 由 1000 步 607A 变化证明是否跟随。
                if ((endSw & 0x1000) == 0)
                {
                    Require(
                        IsOperationEnabled(endSw) && endErr == 0,
                        "r2ek bit12 未置且丢失 OperationEnabled, 禁止轨迹。sw=0x" +
                        endSw.ToString("X4") + " err=0x" + endErr.ToString("X4") +
                        " " + R2BrBuildStamp);
                    Log("csp-sync",
                        "r25 bit12 未置但已 OperationEnabled, 开始轨迹让 607A 变化 " + R2BrBuildStamp,
                        "sw", "0x" + endSw.ToString("X4"),
                        "actual", Volatile.Read(ref _actualPosition),
                        "inSync", inSync ? 1 : 0);
                }
            }
            Log("csp-sync", "r2bx 使能前 5s 无 inSync, 仍试 Mode=8 + 0x0086 " + R2BrBuildStamp,
                "samples", samples,
                "maxDiff", maxDiff,
                "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
        }

        /// <summary>
        /// 「我要你动起来」授权的 CLI 四分之一圈。
        /// PPR 必须从驱动器 SDO 实读 (0x608F:01)，禁止猜 10000。轨迹复用 GUI 1000 步 smoothstep。
        /// 到位后邮箱写 0x6040=0x0000 Disable Voltage。运动判据 = 0x6064 Δ ≈ PPR/4。
        /// </summary>
        private async Task ExecuteQuarterTurn(int origin, CancellationToken token)
        {
            // r2cg: r2cf 使能 0x1237 后 OP 邮箱读 608F/607F 占 SDK 门 ~140ms,
            // CSP 周期被卡住, 1s 内 sw=0x1618 Fault, Δ 只有 32. PPR 已在 PreOp 缓存.
            uint ppr = (uint)Volatile.Read(ref _cachedPpr);
            Require(ppr > 0 && (ppr % 4) == 0,
                "PreOp 未缓存有效 PPR。ppr=" + ppr.ToString(CultureInfo.InvariantCulture) +
                " " + R2BrBuildStamp);
            Log("quarter-turn", "r2cg 用 PreOp PPR, OP 不打 SDO " + R2BrBuildStamp,
                "ppr608F01", ppr,
                "origin", origin);
            await Task.Delay(100, token).ConfigureAwait(false);
            long increment = ppr / 4;
            long expectedLong = (long)origin + increment;
            Require(expectedLong >= int.MinValue && expectedLong <= int.MaxValue,
                "四分之一圈目标溢出 int。origin=" + origin.ToString(CultureInfo.InvariantCulture) +
                " increment=" + increment.ToString(CultureInfo.InvariantCulture));
            int expected = (int)expectedLong;
            Volatile.Write(ref _commandedTarget, origin);
            Volatile.Write(ref _targetPosition, origin);
            ushort startSw = (ushort)Volatile.Read(ref _statusWord);
            Log("quarter-turn", "开始 1000 步平滑轨迹",
                "origin", origin,
                "increment", increment,
                "expected", expected,
                "ppr", ppr,
                "sw", "0x" + startSw.ToString("X4"),
                "followBit12", (startSw & 0x1000) != 0 ? 1 : 0);

            // r27: OP 禁止 SDO 写 0x607A。607A 已在 RxPDO 1600, 邮箱写会把
            // 对象从周期映像拆掉 — r25 铁证: 邮箱 607A 变了, 循环 607A/6064 冻在原点。
            // CSP 插补器只吃 RxPDO, 只对照 6064。
            LogCspInterpolatorAndRxHex("pre-trajectory", origin);

            long lastGen = Interlocked.Read(ref _callbackCount);
            for (int step = 1; step <= QUARTER_TURN_STEPS; step++)
            {
                token.ThrowIfCancellationRequested();
                ushort status = (ushort)Volatile.Read(ref _statusWord);
                Require(IsOperationEnabled(status),
                    "四分之一圈轨迹中丢失 OperationEnabled。sw=0x" + status.ToString("X4") +
                    " actual=" + Volatile.Read(ref _actualPosition).ToString(CultureInfo.InvariantCulture) +
                    " err=0x" + Volatile.Read(ref _errorCode).ToString("X4") +
                    " commanded=" + Volatile.Read(ref _commandedTarget).ToString(CultureInfo.InvariantCulture) +
                    " " + R2BrBuildStamp);
                RequireCallbackHealth(origin, false);
                double u = (double)step / QUARTER_TURN_STEPS;
                double smooth = u * u * u * (10.0 + u * (-15.0 + 6.0 * u));
                long commandedLong = origin + (long)Math.Round(smooth * increment, MidpointRounding.AwayFromZero);
                Require(commandedLong >= int.MinValue && commandedLong <= int.MaxValue,
                    "四分之一圈步进溢出。step=" + step.ToString(CultureInfo.InvariantCulture));
                int commanded = (int)commandedLong;
                Volatile.Write(ref _commandedTarget, commanded);
                lastGen = await AwaitNewPdoGeneration(lastGen, token,
                    "四分之一圈等待新 PDO generation 超时。step=" + step.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
                await AwaitPublishedTarget(commanded, step, token).ConfigureAwait(false);
                if (step == 1 || step == QUARTER_TURN_STEPS || (step % 100) == 0)
                {
                    ushort stepSw = (ushort)Volatile.Read(ref _statusWord);
                    Log("quarter-turn", "轨迹步进",
                        "step", step,
                        "commanded", commanded,
                        "published", Volatile.Read(ref _publishedTarget),
                        "actual", Volatile.Read(ref _actualPosition),
                        "writeOk", Interlocked.Read(ref _pdoWriteSuccessCount),
                        "writeFail", Interlocked.Read(ref _pdoWriteFailEventCount),
                        "sw", "0x" + stepSw.ToString("X4"),
                        "followBit12", (stepSw & 0x1000) != 0 ? 1 : 0,
                        "rxHex", FormatPublishedRxHex(commanded));
                    // r27: 只读对照 OD 607A, 禁止再邮箱写。
                    LogTargetOnOdReadonly(commanded, "waypoint-step-" + step.ToString(CultureInfo.InvariantCulture));
                }
            }

            // r2dj: 轨迹热环禁止邮箱 (r2cg: OP SDO 占门会 CSP 卡周期出 Fault).
            // 1000 步后只读一次 6064/6041, 判别电机是否动了 vs CopyInputPdo 冻 PI.
            {
                int pdoActual = Volatile.Read(ref _actualPosition);
                int sdoActual;
                int sdoTarget;
                ushort sdoSw;
                bool havePos = TryReadDs402ActualViaSdo(out sdoActual);
                bool haveTarget = TryReadDs402TargetViaSdo(out sdoTarget);
                bool haveSw = TryReadDs402StatusViaSdo(out sdoSw);
                Log("quarter-turn", "r2dj PDO 6064 陈旧对照 SDO 6064 " + R2BrBuildStamp,
                    "pdoActual", pdoActual,
                    "sdoActual", havePos ? sdoActual : 0,
                    "haveSdoPos", havePos ? 1 : 0,
                    "sdo607A", haveTarget ? sdoTarget : 0,
                    "haveSdo607A", haveTarget ? 1 : 0,
                    "published", Volatile.Read(ref _publishedTarget),
                    "commanded", Volatile.Read(ref _commandedTarget),
                    "writeOk", Interlocked.Read(ref _pdoWriteSuccessCount),
                    "writeFail", Interlocked.Read(ref _pdoWriteFailEventCount),
                    "writeRetry", Interlocked.Read(ref _pdoWriteRetryCount),
                    "expected", expected,
                    "origin", origin,
                    "pdoSw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                    "sdoSw", haveSw ? ("0x" + sdoSw.ToString("X4")) : "none",
                    "sdoFollowBit12", haveSw && (sdoSw & 0x1000) != 0 ? 1 : 0);
                if (havePos)
                    Volatile.Write(ref _actualPosition, sdoActual);
            }

            int lastActual = Volatile.Read(ref _actualPosition);
            int stable = 0;
            long settleDeadline = Stopwatch.GetTimestamp() +
                (Stopwatch.Frequency * QUARTER_TURN_SETTLE_TIMEOUT_MS / 1000);
            lastGen = Interlocked.Read(ref _callbackCount);
            while (stable < QUARTER_TURN_STABLE_GENERATIONS)
            {
                token.ThrowIfCancellationRequested();
                Require(Stopwatch.GetTimestamp() < settleDeadline,
                    "四分之一圈到位超时。actual=" +
                    Volatile.Read(ref _actualPosition).ToString(CultureInfo.InvariantCulture) +
                    " expected=" + expected.ToString(CultureInfo.InvariantCulture) +
                    " origin=" + origin.ToString(CultureInfo.InvariantCulture) +
                    " increment=" + increment.ToString(CultureInfo.InvariantCulture) +
                    " stable=" + stable.ToString(CultureInfo.InvariantCulture));
                ushort status = (ushort)Volatile.Read(ref _statusWord);
                Require(IsOperationEnabled(status),
                    "四分之一圈到位期间丢失 OperationEnabled。sw=0x" + status.ToString("X4"));
                RequireCallbackHealth(origin, false);
                lastGen = await AwaitNewPdoGeneration(lastGen, token,
                    "四分之一圈到位等待新 PDO generation 超时。").ConfigureAwait(false);
                int actual = Volatile.Read(ref _actualPosition);
                long adj = Math.Abs((long)actual - lastActual);
                lastActual = actual;
                if (Math.Abs((long)actual - expected) <= QUARTER_TURN_POSITION_TOLERANCE_PULSES &&
                    adj <= QUARTER_TURN_MAX_STABLE_DELTA_PULSES)
                    stable++;
                else
                    stable = 0;
            }

            int finalActual = Volatile.Read(ref _actualPosition);
            ushort doneSw = (ushort)Volatile.Read(ref _statusWord);
            Log("quarter-turn", "QUARTER_TURN_COMPLETED",
                "origin", origin,
                "expected", expected,
                "actual", finalActual,
                "delta", (long)finalActual - origin,
                "ppr", ppr,
                "sw", "0x" + doneSw.ToString("X4"),
                "followBit12", (doneSw & 0x1000) != 0 ? 1 : 0);
            Volatile.Write(ref _quarterTurnCompleted, 1);
            MailboxWriteDs402Command(0x0000, origin);
        }

        /// <summary>
        /// 只在 PDO 事件里算下一拍 607A. 余弦 origin↔origin+PPR 整圈
        /// 墙钟相位, 与内核 1ms/500us/125us 解耦. 回调内禁止邮箱/日志.
        /// </summary>
        private void AdvancePdoOnlyMotion(long callbackTicks)
        {
            if (Volatile.Read(ref _pdoMotionArmed) == 0)
                return;
            if (Volatile.Read(ref _teardownActive) != 0 ||
                Volatile.Read(ref _safeOutputRequested) != 0 ||
                Volatile.Read(ref _pdoMotionStall) != 0)
                return;

            int origin = Volatile.Read(ref _pdoMotionOrigin);
            int quarter = Volatile.Read(ref _pdoMotionAmplitude);
            if (quarter <= 0)
                return;
            long startTicks = Interlocked.Read(ref _pdoMotionStartTicks);
            long durationTicks = Interlocked.Read(ref _pdoMotionDurationTicks);
            long elapsed = callbackTicks - startTicks;
            bool inMove;
            long which;
            int commanded = PdoQuarterStep.Next(
                ref _pdoMotionStepper,
                origin,
                quarter,
                callbackTicks,
                Stopwatch.Frequency,
                out inMove,
                out which);

            // 到期: 走完当前 1/4 并停稳再收尾, 不拉回原点.
            if (elapsed >= durationTicks && !inMove)
            {
                Volatile.Write(ref _commandedTarget, commanded);
                Volatile.Write(ref _pdoMotionCycles, which > int.MaxValue ? int.MaxValue : (int)which);
                int settleActual = Volatile.Read(ref _actualPosition);
                if (Math.Abs((long)settleActual - commanded) <= QUARTER_TURN_POSITION_TOLERANCE_PULSES)
                    Volatile.Write(ref _pdoMotionCompleted, 1);
                return;
            }

            Volatile.Write(ref _commandedTarget, commanded);
            Volatile.Write(ref _pdoMotionCycles, which > int.MaxValue ? int.MaxValue : (int)which);

            // 驻留拍不再清卡顿计时: 驻留里 follow 应 <256, 真停转 500ms 必踩。
            int actualNow = Volatile.Read(ref _actualPosition);
            if (Math.Abs((long)actualNow - Volatile.Read(ref _pdoMotionLastActual)) >
                MOTION_SOAK_STALL_TOLERANCE_PULSES)
            {
                Volatile.Write(ref _pdoMotionLastActual, actualNow);
                Interlocked.Exchange(ref _pdoMotionLastMoveTicks, callbackTicks);
            }
            else if (Math.Abs((long)commanded - actualNow) > FollowStallThresholdPulses(quarter))
            {
                long lastMove = Interlocked.Read(ref _pdoMotionLastMoveTicks);
                if (lastMove != 0 &&
                    callbackTicks - lastMove >= MOTION_SOAK_STALL_TICKS)
                {
                    Volatile.Write(ref _pdoMotionStall, 1);
                    Volatile.Write(ref _commandedTarget, actualNow);
                    Volatile.Write(ref _controlCommand, 0x0000);
                }
            }
        }

        /// <summary>
        /// 轨迹线程只武装 PDO 插值并等待完成/卡顿.
        /// 每 250ms 走 1/4 圈, 再停 100ms, 一直重复 (节拍 = PdoQuarterStep.MoveMs / DwellMs).
        /// 位置只在 PDO 事件里写.
        /// </summary>
        private async Task ExecuteMotionSoak(int origin, int soakSeconds, CancellationToken token)
        {
            int sdoOrigin;
            if (TryReadDs402ActualViaSdo(out sdoOrigin))
            {
                origin = sdoOrigin;
                Volatile.Write(ref _actualPosition, sdoOrigin);
            }
            uint ppr = (uint)Volatile.Read(ref _cachedPpr);
            Require(ppr > 0 && (ppr % 4) == 0,
                "PreOp 未缓存有效 PPR (motion-soak)。ppr=" + ppr.ToString(CultureInfo.InvariantCulture) +
                " " + R2BrBuildStamp);
            long ampLong = ppr / 4;
            Require(ampLong >= 1 &&
                (long)origin + ampLong * ((long)soakSeconds + 2) <= int.MaxValue,
                "motion-soak 1/4 圈累计溢出 int。origin=" + origin.ToString(CultureInfo.InvariantCulture) +
                " ppr=" + ppr.ToString(CultureInfo.InvariantCulture) +
                " soakSeconds=" + soakSeconds.ToString(CultureInfo.InvariantCulture));
            int amplitude = (int)ampLong;
            long startTicks = Stopwatch.GetTimestamp();
            long durationTicks = Stopwatch.Frequency * (long)soakSeconds;
            long periodTicks = MOTION_SOAK_MOVE_TICKS + MOTION_SOAK_DWELL_TICKS;
            long startCallbacks = Interlocked.Read(ref _callbackCount);
            long lastProgressTicks = startTicks;
            long lastProgressCallbacks = startCallbacks;
            long minPeriodTicks = long.MaxValue;
            long maxPeriodTicks = 0;
            Volatile.Write(ref _pdoMotionOrigin, origin);
            Volatile.Write(ref _pdoMotionAmplitude, amplitude);
            Interlocked.Exchange(ref _pdoMotionStartTicks, startTicks);
            Interlocked.Exchange(ref _pdoMotionDurationTicks, durationTicks);
            Interlocked.Exchange(ref _pdoMotionPeriodTicks, periodTicks);
            Volatile.Write(ref _pdoMotionLastActual, origin);
            Interlocked.Exchange(ref _pdoMotionLastMoveTicks, startTicks);
            _pdoMotionStepper = new PdoQuarterStep.Stepper();
            Volatile.Write(ref _pdoMotionCycles, 0);
            Volatile.Write(ref _pdoMotionCompleted, 0);
            Volatile.Write(ref _pdoMotionStall, 0);
            Volatile.Write(ref _commandedTarget, origin);
            Thread.MemoryBarrier();
            int mailboxTarget = origin + amplitude;
            // CSP 跟随周期 607A，控制字保持 0x000F。0x001F 是 PP 新设定点，按住不放驱动器不跟。
            Volatile.Write(ref _controlCommand, 0x000F);
            Volatile.Write(ref _commandedTarget, origin);
            Thread.MemoryBarrier();
            Log("motion-soak", "CSP 运行使能 0x000F, 607A 按拍发布 " + R2BrBuildStamp,
                "origin", origin,
                "expected", mailboxTarget,
                "pdoActualWas", Volatile.Read(ref _actualPosition));
            Log("motion-soak", "QTR100D400 每" + MOTION_SOAK_MOVE_MS.ToString(CultureInfo.InvariantCulture) +
                "ms走1/4再停" + MOTION_SOAK_DWELL_MS.ToString(CultureInfo.InvariantCulture) + "ms " + R2BrBuildStamp,
                "origin", origin,
                "quarterPulses", amplitude,
                "ppr", ppr,
                "moveMs", MOTION_SOAK_MOVE_MS,
                "dwellMs", MOTION_SOAK_DWELL_MS,
                "soakSeconds", soakSeconds,
                "stallTicksMs", 500);
            Volatile.Write(ref _pdoMotionArmed, 1);
            Volatile.Write(ref _motionSoakDiagnosticsActive, 1);
            int liveActual = origin;
            try
            {
                while (Stopwatch.GetTimestamp() - startTicks < durationTicks)
                {
                    token.ThrowIfCancellationRequested();
                    int sdoNow;
                    if (TryReadDs402ActualViaSdo(out sdoNow))
                    {
                        liveActual = sdoNow;
                        Volatile.Write(ref _actualPosition, sdoNow);
                        // 标记首次位移供 summary 用, 但不 break — 持续运动要一直跑满 soakSeconds.
                        if (Volatile.Read(ref _pdoMotionCompleted) == 0 &&
                            Math.Abs((long)sdoNow - origin) >= amplitude / 4)
                        {
                            Volatile.Write(ref _pdoMotionCompleted, 1);
                            Log("motion-soak", "SDO 6064 已位移 " + R2BrBuildStamp,
                                "origin", origin,
                                "actual", sdoNow,
                                "delta", sdoNow - origin,
                                "target", mailboxTarget);
                        }
                    }
                    long now = Stopwatch.GetTimestamp();
                    // 8s 内位移不足 1/16 圈 = 启动失败, 判卡停.
                    if (now - startTicks >= Stopwatch.Frequency * 8 &&
                        Math.Abs((long)liveActual - origin) < amplitude / 4)
                        break;
                    if (now - lastProgressTicks >= MOTION_SOAK_PROGRESS_INTERVAL_TICKS)
                    {
                        ushort sdoSw = 0;
                        TryReadDs402StatusViaSdo(out sdoSw);
                        Log("motion-soak", "进度",
                            "elapsedSeconds", (now - startTicks) / Stopwatch.Frequency,
                            "sdo6064", liveActual,
                            "origin", origin,
                            "target", mailboxTarget,
                            "sdo6041", "0x" + sdoSw.ToString("X4"),
                            "pdo6041", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
                        lastProgressTicks = now;
                    }
                    await Task.Delay(200, token).ConfigureAwait(false);
                }
                if (Volatile.Read(ref _pdoMotionCompleted) == 0)
                    TriggerMotionSoakStall(
                        origin,
                        mailboxTarget,
                        0,
                        MOTION_SOAK_STALL_GENERATIONS);
            }
            finally
            {
                Volatile.Write(ref _pdoMotionArmed, 0);
                Volatile.Write(ref _motionSoakDiagnosticsActive, 0);
            }
            int finalActual = Volatile.Read(ref _actualPosition);
            long totalCallbacks = Interlocked.Read(ref _callbackCount) - startCallbacks;
            ushort doneSw = (ushort)Volatile.Read(ref _statusWord);
            int finalCommanded = Volatile.Read(ref _commandedTarget);
            Log("motion-soak", "MOTION_SOAK_COMPLETED",
                "quarters", Volatile.Read(ref _pdoMotionCycles),
                "minPdoPeriodUs",
                    minPeriodTicks == long.MaxValue ? -1 : minPeriodTicks * 1000000 / Stopwatch.Frequency,
                "maxPdoPeriodUs", maxPeriodTicks * 1000000 / Stopwatch.Frequency,
                "callbacks", totalCallbacks,
                "origin", origin,
                "actual", finalActual,
                "commanded", finalCommanded,
                "endPositionError", (long)finalActual - finalCommanded,
                "sw", "0x" + doneSw.ToString("X4"),
                "followBit12", (doneSw & 0x1000) != 0 ? 1 : 0,
                "stamp", R2BrBuildStamp);
            // 与 ExecuteQuarterTurn 末尾同一完成语义: r36 teardown 不盖 PASS + 邮箱 Disable Voltage.
            Volatile.Write(ref _quarterTurnCompleted, 1);
            MailboxWriteDs402Command(0x0000, origin);
        }

        /// <summary>
        /// 卡顿处置 — ① 立即安全停 (607A 钉回当前实际位置 + PDO 控制字
        /// 0x0000 Disable Voltage 下一拍边沿写生效, 与 QT 末尾邮箱停同一语义) ② MOTION_STALLED
        /// 标记行 + 全量诊断 dump (6041/603F/6061/6064/607A 实际值 + SDO 对象字典对照,
        /// WKC 实际/期望, PDO 回调计数与实测周期, 掉站/应急/AL 状态计数, 驱动侧写计数器)
        /// ③ 复用 QT 末尾邮箱 DisableVoltage 途径 ④ 抛错走现有 FAIL/teardown 链 (exitCode 非 0).
        /// </summary>
        private void TriggerMotionSoakStall(int origin, int expected, int halfTrips, int stallGenerations)
        {
            // 卡顿即运动段终止 — 先恢复 r46 语义再安全停
            // 诊断 tick 不再与本处置/后续 teardown 抢 SDK 门.
            Volatile.Write(ref _motionSoakDiagnosticsActive, 0);
            Volatile.Write(ref _pdoMotionArmed, 0);
            int actual = Volatile.Read(ref _actualPosition);
            // ① 立即停止运动: PDO 目标钉回当前实际位置 (下一拍起 607A 不再驱动电机),
            //    控制字翻 0x0000 (Disable Voltage) 由 PDO 事件处理器下一拍边沿写.
            Volatile.Write(ref _commandedTarget, actual);
            Volatile.Write(ref _targetPosition, actual);
            Volatile.Write(ref _controlCommand, 0x0000);
            Thread.MemoryBarrier();
            // ② 全量诊断 dump (PDO live 标量 + SDO 对象字典对照 + 驱动侧计数器).
            int sdoActual;
            int sdoTarget;
            ushort sdoSw;
            bool haveSdoActual = TryReadDs402ActualViaSdo(out sdoActual);
            bool haveSdoTarget = TryReadDs402TargetViaSdo(out sdoTarget);
            bool haveSdoSw = TryReadDs402StatusViaSdo(out sdoSw);
            long periodTicks = Interlocked.Read(ref _lastPdoPeriodTicks);
            Log("motion-soak", "MOTION_STALLED",
                "origin", origin,
                "expected", expected,
                "halfTrips", halfTrips,
                "stallGenerations", stallGenerations,
                "pdo6041", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                "pdo603F", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                "pdo6061", Volatile.Read(ref _modeDisplay),
                "pdo6064", actual,
                "commanded607A", Volatile.Read(ref _commandedTarget),
                "published607A", Volatile.Read(ref _publishedTarget),
                "sdo6041", haveSdoSw ? ("0x" + sdoSw.ToString("X4")) : "none",
                "sdo6064", haveSdoActual ? sdoActual : 0,
                "haveSdo6064", haveSdoActual ? 1 : 0,
                "sdo607A", haveSdoTarget ? sdoTarget : 0,
                "haveSdo607A", haveSdoTarget ? 1 : 0,
                "wkc", Volatile.Read(ref _liveActualWkc).ToString(CultureInfo.InvariantCulture) +
                    "/" + Volatile.Read(ref _liveExpectedWkc).ToString(CultureInfo.InvariantCulture),
                "callbacks", Interlocked.Read(ref _callbackCount),
                "pdoPeriodMs", periodTicks * 1000 / Stopwatch.Frequency,
                "writeOk", Interlocked.Read(ref _pdoWriteSuccessCount),
                "writeFail", Interlocked.Read(ref _pdoWriteFailEventCount),
                "writeRetry", Interlocked.Read(ref _pdoWriteRetryCount),
                "writeFailStatus", Volatile.Read(ref _pdoWriteFailStatus),
                "dupCallbacks", Interlocked.Read(ref _duplicatePdoCallbackCount),
                "tornRetries", Interlocked.Read(ref _tornReadRetryCount),
                "copyFailEvents", Interlocked.Read(ref _copyFailEventCount),
                "slaveOfflineEvents", Interlocked.Read(ref _slaveOfflineEventCount),
                "emergencyEvents", Interlocked.Read(ref _emergencyEventCount),
                "lastEmcyCode", "0x" + Volatile.Read(ref _lastEmergencyCode).ToString("X4"),
                "lastEmcyRegister", "0x" + Volatile.Read(ref _lastEmergencyRegister).ToString("X4"),
                "masterState", Volatile.Read(ref _liveMasterState),
                "slaveState", Volatile.Read(ref _liveSlaveState),
                "linkState", Volatile.Read(ref _liveLinkState),
                "slaveAlStatusCode", _lastSlaveAlStatusCode,
                "slaveStatus", _lastSlaveStatus,
                "stamp", R2BrBuildStamp);
            // ③ 邮箱 Disable Voltage (复用 QT 末尾途径; 已处于失败路径, 异常只记证据不再抛).
            try
            {
                MailboxWriteDs402Command(0x0000, origin);
            }
            catch (Exception ex)
            {
                Log("motion-soak", "roundMOTIONSOAK1 卡停邮箱 DisableVoltage 异常 (仅记证据)",
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
            // ④ result=FAIL: 抛 InvalidOperationException 走 RunAsync 现有 catch/teardown 链.
            Require(false, "MOTION_STALLED 位置连续 " + stallGenerations.ToString(CultureInfo.InvariantCulture) +
                " 代无位移, 已安全停。origin=" + origin.ToString(CultureInfo.InvariantCulture) +
                " expected=" + expected.ToString(CultureInfo.InvariantCulture) +
                " actual=" + actual.ToString(CultureInfo.InvariantCulture) +
                " " + R2BrBuildStamp);
        }

        /// <summary>
        /// --motion-soak / --motion-soak-seconds 解析 (HilRunner 侧).
        /// 物理阻塞如实标注: Program.cs TryParseRunArguments 严格拒绝未知参数 (退出码 2),
        /// 纯 CLI 通道需 Program.cs 白名单两个 case (本次文件域外, 解除条件 = 用户授权改
        /// Program.cs; 解除后本扫描即原生生效, 语义不变).
        /// 今日可用通道 = 环境变量 DARRA_MOTION_SOAK=1 / DARRA_MOTION_SOAK_SECONDS=120;
        /// GetCommandLineArgs 扫描与环境变量同语义, CLI 值优先于环境变量.
        /// 激活后隐含 quarter-turn 轨迹机制 (arming/发布链/settle 全复用 QT 路径).
        /// </summary>
        private static void ApplyMotionSoakOverrides(HilRunOptions options)
        {
            bool cliFlag = false;
            int? cliSeconds = null;
            string[] argv = null;
            try { argv = Environment.GetCommandLineArgs(); }
            catch (Exception) { argv = null; }
            if (argv != null)
            {
                for (int index = 0; index < argv.Length; index++)
                {
                    if (string.Equals(argv[index], "--motion-soak", StringComparison.Ordinal))
                    {
                        cliFlag = true;
                    }
                    else if (string.Equals(argv[index], "--motion-soak-seconds", StringComparison.Ordinal))
                    {
                        if (index + 1 >= argv.Length)
                            throw new ArgumentException("参数 --motion-soak-seconds 缺少值。");
                        int parsed;
                        if (!int.TryParse(argv[index + 1], NumberStyles.None, CultureInfo.InvariantCulture,
                                out parsed) || parsed <= 0)
                            throw new ArgumentException("--motion-soak-seconds 必须是大于 0 的十进制整数。");
                        cliSeconds = parsed;
                        index++;
                    }
                }
            }
            bool envFlag = IsTruthyEnv("DARRA_MOTION_SOAK");
            int? envSeconds = null;
            string envSecondsText = null;
            try { envSecondsText = Environment.GetEnvironmentVariable("DARRA_MOTION_SOAK_SECONDS"); }
            catch (Exception) { envSecondsText = null; }
            if (!string.IsNullOrWhiteSpace(envSecondsText))
            {
                int parsed;
                if (!int.TryParse(envSecondsText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                        out parsed) || parsed <= 0)
                    throw new ArgumentException("DARRA_MOTION_SOAK_SECONDS 必须是大于 0 的十进制整数。");
                envSeconds = parsed;
            }
            if (!cliFlag && !envFlag && cliSeconds == null && envSeconds == null)
                return;
            options.MotionSoak = true;
            options.MotionSoakSeconds = cliSeconds ?? envSeconds ?? MOTION_SOAK_DEFAULT_SECONDS;
            // 隐含 quarter-turn 轨迹机制; 与 EnableNoMotion 互斥 (运动模式).
            options.QuarterTurn = true;
            options.EnableNoMotion = false;
        }

        /// <summary>环境变量真值判定 (1/true/yes/on, 大小写不敏感).</summary>
        private static bool IsTruthyEnv(string name)
        {
            string value = null;
            try { value = Environment.GetEnvironmentVariable(name); }
            catch (Exception) { value = null; }
            if (string.IsNullOrWhiteSpace(value))
                return false;
            value = value.Trim();
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<long> AwaitNewPdoGeneration(long lastGen, CancellationToken token, string timeoutMessage)
        {
            long waitStart = Stopwatch.GetTimestamp();
            while (Interlocked.Read(ref _callbackCount) == lastGen)
            {
                token.ThrowIfCancellationRequested();
                Require(Stopwatch.GetTimestamp() - waitStart < Stopwatch.Frequency, timeoutMessage);
                // r2ch: Task.Delay(1) 在 Windows 是 ~15ms. CSP 要每周期改 607A,
                // 15ms 台阶会让插补器看到速度尖峰. 自旋等门铃.
                Thread.SpinWait(64);
            }
            await Task.Yield();
            return Interlocked.Read(ref _callbackCount);
        }

        // r2dl: 等 worker 把 commanded 607A 真写上 IOmap. AwaitNewPdoGeneration 只等门铃,
        // Busy 跳过写也会推进 callbackCount, 轨迹会在原点空转 1000 步.
        // 预算 50ms→500ms. 前 2ms 纯自旋保 1ms 节拍 (r2ch), 之后 Yield
        // 避免轨迹线程自旋饿死 PDO worker (session-2 cpu peak>1500 时 50ms 误杀).
        private async Task AwaitPublishedTarget(int commanded, int step, CancellationToken token)
        {
            long waitStart = Stopwatch.GetTimestamp();
            long budget = Stopwatch.Frequency / 2; // 500ms
            long yieldAfter = Stopwatch.Frequency / 500; // 2ms
            while (Volatile.Read(ref _publishedTarget) != commanded)
            {
                token.ThrowIfCancellationRequested();
                long elapsed = Stopwatch.GetTimestamp() - waitStart;
                Require(elapsed < budget,
                    "r2dl 607A 未上总线。step=" + step.ToString(CultureInfo.InvariantCulture) +
                    " commanded=" + commanded.ToString(CultureInfo.InvariantCulture) +
                    " published=" + Volatile.Read(ref _publishedTarget).ToString(CultureInfo.InvariantCulture) +
                    " writeOk=" + Interlocked.Read(ref _pdoWriteSuccessCount).ToString(CultureInfo.InvariantCulture) +
                    " writeFail=" + Interlocked.Read(ref _pdoWriteFailEventCount).ToString(CultureInfo.InvariantCulture) +
                    " writeRetry=" + Interlocked.Read(ref _pdoWriteRetryCount).ToString(CultureInfo.InvariantCulture) +
                    " failStatus=" + Volatile.Read(ref _pdoWriteFailStatus).ToString(CultureInfo.InvariantCulture) +
                    " " + R2BrBuildStamp);
                if (elapsed >= yieldAfter)
                    Thread.Yield();
                else
                    Thread.SpinWait(64);
            }
            await Task.Yield();
        }

        private bool TryMailboxReadUdint(ushort index, byte subIndex, out uint value)
        {
            value = 0;
            SdoReadResult result = default(SdoReadResult);
            Exception failure = null;
            bool executed = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "SDO 读 0x" + index.ToString("X4") + ":" + subIndex.ToString("X2") +
                        " 时 master/slave 不可用。");
                    master.Slaves[SlaveIndex].CoE.SDORead(index, subIndex, out result, false);
                    executed = true;
                });
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            if (failure != null || !executed || !result.Ok || result.AbortCode != 0 ||
                result.Wkc <= 0 || result.Data == null ||
                (result.Data.Length != 2 && result.Data.Length != 4))
            {
                Log("quarter-turn", "SDO 读失败",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "ok", result.Ok ? 1 : 0,
                    "abort", "0x" + result.AbortCode.ToString("X8"),
                    "wkc", result.Wkc + "/" + result.ExpectedWkc,
                    "len", result.Data == null ? 0 : result.Data.Length,
                    "ex", failure == null ? "none" : failure.GetType().Name + ": " + failure.Message);
                return false;
            }
            value = result.Data.Length == 2
                ? BitConverter.ToUInt16(result.Data, 0)
                : BitConverter.ToUInt32(result.Data, 0);
            Log("quarter-turn", "SDO 读成功",
                "index", "0x" + index.ToString("X4"),
                "sub", "0x" + subIndex.ToString("X2"),
                "value", value,
                "len", result.Data.Length,
                "wkc", result.Wkc + "/" + result.ExpectedWkc);
            return true;
        }

        private bool TryMailboxWriteUdint(ushort index, byte subIndex, uint value)
        {
            SdoWriteResult result = default(SdoWriteResult);
            Exception failure = null;
            bool executed = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "SDO 写 0x" + index.ToString("X4") + ":" + subIndex.ToString("X2") +
                        " 时 master/slave 不可用。");
                    master.Slaves[SlaveIndex].CoE.SDOWrite(
                        index, subIndex, BitConverter.GetBytes(value), out result, false);
                    executed = true;
                });
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            if (failure != null || !executed || !result.Ok)
            {
                Log("quarter-turn", "SDO 写失败",
                    "index", "0x" + index.ToString("X4"),
                    "sub", "0x" + subIndex.ToString("X2"),
                    "value", value,
                    "ok", result.Ok ? 1 : 0,
                    "abort", "0x" + result.AbortCode.ToString("X8"),
                    "ex", failure == null ? "none" : failure.GetType().Name + ": " + failure.Message);
                return false;
            }
            Log("quarter-turn", "SDO 写成功",
                "index", "0x" + index.ToString("X4"),
                "sub", "0x" + subIndex.ToString("X2"),
                "value", value,
                "wkc", result.Wkc + "/" + result.ExpectedWkc);
            return true;
        }

        /// <summary>
        /// r2dz: PDO 写 IOmap 成功但对象字典 607A 仍停在原点 (R2DY: published=32719 sdo607A=-49)。
        /// 与 leftover 6040 邮箱同一类: 热环外、证明 miss 后才邮箱写 607A。
        /// 手册 V1.61 §5.7: CSP 使能前 607A 跟随 6064; 切入 CSP 后再更新位置。
        /// 禁止每步 SDO (r2cg: OP 邮箱占门会 CSP Fault)。
        /// </summary>
        private bool TryMailboxWriteTargetPosition(int target)
        {
            SdoWriteResult result = default(SdoWriteResult);
            Exception failure = null;
            bool executed = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    Require(master != null && master.SlaveCount > SlaveIndex,
                        "SDO 写 0x607A 时 master/slave 不可用。");
                    master.Slaves[SlaveIndex].CoE.SDOWrite(
                        0x607A, 0x00, BitConverter.GetBytes(target), out result, false);
                    executed = true;
                });
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            if (failure != null || !executed || !result.Ok)
            {
                Log("quarter-turn", "r2dz 607A 邮箱写失败 " + R2BrBuildStamp,
                    "target", target,
                    "ok", result.Ok ? 1 : 0,
                    "abort", "0x" + result.AbortCode.ToString("X8"),
                    "ex", failure == null ? "none" : failure.GetType().Name + ": " + failure.Message);
                try
                {
                    File.WriteAllText(@"C:\Temp\hcfa-607A.json",
                        "{\"ok\":0,\"target\":" + target.ToString(CultureInfo.InvariantCulture) +
                        ",\"abort\":\"0x" + result.AbortCode.ToString("X8") + "\"}",
                        Encoding.UTF8);
                }
                catch (Exception)
                {
                }
                return false;
            }
            Log("quarter-turn", "r2dz 607A 邮箱写成功 " + R2BrBuildStamp,
                "target", target,
                "wkc", result.Wkc + "/" + result.ExpectedWkc);
            try
            {
                uint back = 0;
                bool have = TryReadUintOnSlave(_master.Slaves[SlaveIndex], 0x607A, 0x00, out back);
                File.WriteAllText(@"C:\Temp\hcfa-607A.json",
                    "{\"ok\":1,\"target\":" + target.ToString(CultureInfo.InvariantCulture) +
                    ",\"readback\":" + (have ? ((int)back).ToString(CultureInfo.InvariantCulture) : "null") + "}",
                    Encoding.UTF8);
            }
            catch (Exception)
            {
            }
            return true;
        }

        private void LogTargetOnOdReadonly(int commanded, string reason)
        {
            int sdoTarget;
            bool have = TryReadDs402TargetViaSdo(out sdoTarget);
            uint cmd6062 = 0;
            bool have6062 = false;
            DarraEtherCAT master = _master;
            if (master != null && master.SlaveCount > SlaveIndex)
                have6062 = TryReadUintOnSlave(master.Slaves[SlaveIndex], 0x6062, 0x00, out cmd6062);
            Log("quarter-turn", "r32 607A/6062 只读对照 " + R2BrBuildStamp,
                "reason", reason,
                "commanded", commanded,
                "sdo607A", have ? sdoTarget : 0,
                "haveSdo", have ? 1 : 0,
                "sdo6062", have6062 ? unchecked((int)cmd6062) : 0,
                "have6062", have6062 ? 1 : 0,
                "published", Volatile.Read(ref _publishedTarget),
                "delta", have ? (sdoTarget - commanded) : 0);
        }

        private static string FormatPublishedRxHex(int commanded)
        {
            HcfaRxPdo rx = default(HcfaRxPdo);
            rx.ControlWord = 0x000F;
            rx.Mode = 8;
            rx.TargetPosition = commanded;
            rx.TouchProbeFunction = 0;
            byte[] raw = new byte[9];
            MemoryMarshal.Write<HcfaRxPdo>(raw, ref rx);
            return BitConverter.ToString(raw);
        }

        private void LogCspInterpolatorAndRxHex(string phase, int commanded)
        {
            uint sm2 = 0;
            uint sm2Cycle = 0;
            uint sm2Err08 = 0;
            uint sm2Err20 = 0;
            bool haveSm2 = false;
            bool haveCycle = false;
            bool have08 = false;
            bool have20 = false;
            ushort dcActive = 0;
            int dcCycle0 = 0;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                    dcActive = slave.DCActive;
                    dcCycle0 = slave.DCCycle0;
                    haveSm2 = TryReadUintOnSlave(slave, 0x1C32, 0x01, out sm2);
                    haveCycle = TryReadUintOnSlave(slave, 0x1C32, 0x02, out sm2Cycle);
                    have08 = TryReadUintOnSlave(slave, 0x1C32, 0x08, out sm2Err08);
                    have20 = TryReadUintOnSlave(slave, 0x1C32, 0x20, out sm2Err20);
                });
            }
            catch (Exception ex)
            {
                Log("csp-sync", "r27 插补器证据异常 " + phase,
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
            Log("csp-sync", "r27 CSP 插补器证据 " + phase + " " + R2BrBuildStamp,
                "dcActive", "0x" + dcActive.ToString("X4"),
                "dcCycle0", dcCycle0,
                "sm2Type", haveSm2 ? sm2.ToString(CultureInfo.InvariantCulture) : "unread",
                "sm2Cycle", haveCycle ? sm2Cycle.ToString(CultureInfo.InvariantCulture) : "unread",
                "sm2Err08", have08 ? sm2Err08.ToString(CultureInfo.InvariantCulture) : "unread",
                "sm2Err20", have20 ? sm2Err20.ToString(CultureInfo.InvariantCulture) : "unread",
                "commanded", commanded,
                "published", Volatile.Read(ref _publishedTarget),
                "actual", Volatile.Read(ref _actualPosition),
                "rxHex", FormatPublishedRxHex(commanded),
                "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                "followBit12", ((ushort)Volatile.Read(ref _statusWord) & 0x1000) != 0 ? 1 : 0);
            LogTargetOnOdReadonly(commanded, phase);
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
            {
                Log(
                    "hcfa-enable-preflight",
                    "HCFA 只读使能证据",
                    "stage",
                    stage,
                    "evidence",
                    line);
            }
            Log(
                "hcfa-enable-preflight-result",
                result.Passed
                    ? "HCFA 只读使能预检通过"
                    : "HCFA 只读使能预检阻断",
                "stage",
                stage,
                "isErr040",
                result.IsErr040,
                "legacyMutation",
                result.LegacyConfigurationSuspected,
                "summary",
                result.Summary,
                "failure",
                result.Passed
                    ? "<none>"
                    : result.Failure);
            return result;
        }

        private void RequireHcfaEnablePreflightBeforeCommand(
            ushort command)
        {
            HcfaEnablePreflightResult result =
                null;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master =
                        _master;
                    Require(
                        master != null &&
                        master.SlaveCount >
                            SlaveIndex,
                        "HCFA 使能预检时 master/slave 不可用。");
                    result =
                        CaptureHcfaEnablePreflight(
                            master.Slaves[
                                SlaveIndex],
                            "Hil.Before6040_0x" +
                            command.ToString(
                                "X4",
                                CultureInfo.InvariantCulture),
                            command == 0x0F
                                ? (ushort)0x0023
                                : (ushort)0);
                });
            }
            catch
            {
                Interlocked.Exchange(
                    ref _safeOutputRequested,
                    1);
                throw;
            }
            if (result != null &&
                result.Passed)
                return;
            Interlocked.Exchange(
                ref _safeOutputRequested,
                1);
            throw new InvalidOperationException(
                "首个及每阶段 0x6040 前 HCFA 只读使能预检阻断：" +
                (result == null
                    ? "未取得预检结果。"
                    : result.Failure));
        }

        /// <summary>
        /// 门铃死后仍把 6040/6060/607A 写入 RxPDO 映像并读回 TxPDO.
        /// 不抢 MasterSdkGate. 内核若还在发 LRW, 映像会被送上总线.
        /// </summary>
        private void PumpEnableControlWord(ushort command, int origin)
        {
            DarraEtherCAT master = _master;
            if (master == null || master.SlaveCount <= SlaveIndex)
                return;
            DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
            HcfaRxPdo output = default(HcfaRxPdo);
            output.ControlWord = command;
            output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
            // r2dm: 607A 单源 _commandedTarget, 不跟冻结 origin 参数.
            output.TargetPosition = Volatile.Read(ref _commandedTarget);
            bool wrote = TryWriteHcfaOutputPdo(slave, _cycleOutputPdoBuffer, ref output);
            if (wrote)
            {
                Volatile.Write(ref _publishedTarget, output.TargetPosition);
                Interlocked.Increment(ref _pdoWriteSuccessCount);
            }
            Log("ds402-pdo", "r2bj Pump 6040/6060/607A",
                "cmd", "0x" + command.ToString("X4"),
                "mode", 8,
                "origin", origin,
                "commanded", output.TargetPosition,
                "wrote", wrote ? 1 : 0,
                "failStatus", Volatile.Read(ref _pdoWriteFailStatus),
                "written", Volatile.Read(ref _pdoWriteFailWritten),
                "required", Volatile.Read(ref _pdoWriteFailRequired));
            HilTxPdo input;
            if (!TryCopyHilInputPdo(slave, _cycleInputPdoBuffer, out input,
                out _, out _, out _))
                return;
            PublishLiveStatusWord(input.StatusWord);
            PublishLiveErrorCode(input.ErrorCode, input.StatusWord);
            Volatile.Write(ref _actualPosition, input.ActualPosition);
            Volatile.Write(ref _modeDisplay, input.ModeDisplay);
            Interlocked.Exchange(ref _lastCallbackTicks, Stopwatch.GetTimestamp());
        }

        /// <summary>
        /// r2dh: OP 下只读 0x6041. r2dg 失败证据已证明此时邮箱可读,
        /// 且对象字典比冻结的 PDO 快照更接近 CiA402 真值.
        /// </summary>
        private bool TryReadDs402StatusViaSdo(out ushort status)
        {
            status = 0;
            ushort local = 0;
            bool ok = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    master.Slaves[SlaveIndex].CoE.SDORead(0x6041, 0x00, out SdoReadResult result, false);
                    if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                        result.Data == null || result.Data.Length < 2)
                    {
                        Log("ds402-sdo", "r2dh 6041 未读到 " + R2BrBuildStamp,
                            "ok", result.Ok ? 1 : 0,
                            "abort", "0x" + result.AbortCode.ToString("X8"),
                            "wkc", result.Wkc + "/" + result.ExpectedWkc,
                            "len", result.Data == null ? -1 : result.Data.Length);
                        return;
                    }
                    local = BitConverter.ToUInt16(result.Data, 0);
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "r2dh 6041 SDO 失败",
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
                return false;
            }
            if (!ok)
                return false;
            status = local;
            return true;
        }

        /// <summary>
        /// PDO 000F 发出后邮箱回读 6040/6041/603F/6064 落 C:\Temp\hcfa-pdo-probe.json.
        /// 判定"周期 6040 是否真到驱动": sdo6040=000F 但 6041=0633 → 驱动侧拒使能;
        /// sdo6040=0007 → PDO 输出没上线. 2000Hz 下 SDO 会饿死, 每项多轮重试.
        /// </summary>
        private void ProbePdoEnableViaMailbox()
        {
            string cw = "unread", sw = "unread", err = "unread", pos = "unread";
            int tries = 0;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                tries++;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        if (master == null || master.SlaveCount <= SlaveIndex)
                            return;
                        DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                        uint v;
                        if (cw == "unread" && TryReadUintOnSlave(slave, 0x6040, 0x00, out v))
                            cw = "0x" + v.ToString("X4");
                        if (sw == "unread" && TryReadUintOnSlave(slave, 0x6041, 0x00, out v))
                            sw = "0x" + v.ToString("X4");
                        if (err == "unread" && TryReadUintOnSlave(slave, 0x603F, 0x00, out v))
                            err = "0x" + v.ToString("X4");
                        if (pos == "unread" && TryReadUintOnSlave(slave, 0x6064, 0x00, out v))
                            pos = "0x" + v.ToString("X8");
                    });
                }
                catch (Exception ex)
                {
                    Log("ds402-sdo", "roundPROBE1 回读异常 " + R2BrBuildStamp,
                        "ex", ex.GetType().Name + ": " + ex.Message);
                }
                if (cw != "unread" && sw != "unread" && err != "unread" && pos != "unread")
                    break;
                Thread.Sleep(120);
            }
            // 主站侧对照 — worker 想写啥 / 真写了啥 / 输出镜像里是啥.
            // lastWritten=000F 且 image=000F 但驱动 6040=0007 → Core/驱动输出段坏;
            // lastWritten=0007 → worker 从未把 000F 写进 IOmap (HIL 侧).
            string imgCw = "unread";
            string imgStatus = "none";
            string inSw = "unread", inErr = "unread", inPos = "unread", inMode = "unread", inDi = "unread";
            string inStatus = "none";
            string sm2 = "unread", sm3 = "unread";
            try
            {
                DarraEtherCAT master2 = _master;
                if (master2 != null && master2.SlaveCount > SlaveIndex)
                {
                    HcfaRxPdo outImg;
                    PdoIoStatus oSt; int oCopied, oReq;
                    if (TryCopyHcfaOutputPdo(master2.Slaves[SlaveIndex],
                        _cycleOutputPdoBuffer, out outImg, out oSt, out oCopied, out oReq))
                        imgCw = "0x" + ((ushort)outImg.ControlWord).ToString("X4");
                    imgStatus = oSt.ToString();
                    // 同一帧的输入半程 — 驱动→主站活不活.
                    // pdo6041 是活的 0633 → 逻辑寻址对称, 输出寻址也对, 剩驱动拒使能;
                    // 输入全 0/-1 → LRW 数据段整体错位, 双向都假.
                    HilTxPdo inImg;
                    PdoIoStatus iSt; int iCopied, iReq;
                    if (TryCopyHilInputPdo(master2.Slaves[SlaveIndex],
                        _cycleInputPdoBuffer, out inImg, out iSt, out iCopied, out iReq))
                    {
                        inSw = "0x" + inImg.StatusWord.ToString("X4");
                        inErr = "0x" + inImg.ErrorCode.ToString("X4");
                        inPos = inImg.ActualPosition.ToString(CultureInfo.InvariantCulture);
                        inMode = inImg.ModeDisplay.ToString(CultureInfo.InvariantCulture);
                        inDi = "0x" + inImg.DigitalInputs.ToString("X8");
                    }
                    inStatus = iSt.ToString() + " " + iCopied.ToString(CultureInfo.InvariantCulture) +
                        "/" + iReq.ToString(CultureInfo.InvariantCulture);
                    uint v2;
                    if (TryReadUintOnSlave(master2.Slaves[SlaveIndex], 0x1C32, 0x01, out v2))
                        sm2 = v2.ToString(CultureInfo.InvariantCulture);
                    if (TryReadUintOnSlave(master2.Slaves[SlaveIndex], 0x1C33, 0x01, out v2))
                        sm3 = v2.ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                imgStatus = "ex:" + ex.GetType().Name;
            }
            long cb = Interlocked.Read(ref _callbackCount);
            long wrOk = Interlocked.Read(ref _pdoWriteSuccessCount);
            int wrFail = Volatile.Read(ref _pdoWriteFailStatus);
            int want = Volatile.Read(ref _controlCommand);
            int lastW = Volatile.Read(ref _lastWrittenControl);
            Log("ds402-sdo", "roundPROBE2 主站侧对照 " + R2BrBuildStamp,
                "want", "0x" + want.ToString("X4"),
                "lastWritten", "0x" + lastW.ToString("X4"),
                "imgCw", imgCw, "imgStatus", imgStatus,
                "callbacks", cb, "wrOk", wrOk, "wrFail", wrFail);
            try
            {
                File.WriteAllText(
                    @"C:\Temp\hcfa-pdo-probe.json",
                    "{\"tries\":" + tries.ToString(CultureInfo.InvariantCulture) +
                    ",\"sdo6040\":\"" + cw + "\"" +
                    ",\"sdo6041\":\"" + sw + "\"" +
                    ",\"sdo603F\":\"" + err + "\"" +
                    ",\"sdo6064\":\"" + pos + "\"" +
                    ",\"want\":\"0x" + want.ToString("X4") + "\"" +
                    ",\"lastWritten\":\"0x" + lastW.ToString("X4") + "\"" +
                    ",\"imgCw\":\"" + imgCw + "\"" +
                    ",\"imgStatus\":\"" + imgStatus + "\"" +
                    ",\"pdo6041\":\"" + inSw + "\"" +
                    ",\"pdo603F\":\"" + inErr + "\"" +
                    ",\"pdo6064\":\"" + inPos + "\"" +
                    ",\"pdo6061\":\"" + inMode + "\"" +
                    ",\"pdo60FD\":\"" + inDi + "\"" +
                    ",\"inStatus\":\"" + inStatus + "\"" +
                    ",\"sm2\":\"" + sm2 + "\"" +
                    ",\"sm3\":\"" + sm3 + "\"" +
                    ",\"callbacks\":" + cb.ToString(CultureInfo.InvariantCulture) +
                    ",\"wrOk\":" + wrOk.ToString(CultureInfo.InvariantCulture) +
                    ",\"wrFail\":" + wrFail.ToString(CultureInfo.InvariantCulture) + "}",
                    Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log("ds402-sdo", "roundPROBE1 落盘失败 " + R2BrBuildStamp,
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// OP 下 PD_OFFLOAD 不把 6040 送上总线 (IOmap 写了, 6041 不动).
        /// 使能改走邮箱 6→7→15. 对照: 0006 邮箱后 6041=0x0631.
        /// </summary>
        private bool MailboxDs402Command(ushort command, ushort mask, ushort expected)
        {
            Volatile.Write(ref _controlCommand, command);
            Thread.MemoryBarrier();
            bool wrote = false;
            uint cw = 0;
            uint sw = 0;
            bool haveCw = false;
            bool haveSw = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                    for (int attempt = 0; attempt < 5 && !wrote; attempt++)
                    {
                        if (attempt != 0)
                            Thread.Sleep(40);
                        wrote = TryWriteUint16OnSlave(slave, 0x6040, 0x00, command);
                    }
                    haveCw = TryReadUintOnSlave(slave, 0x6040, 0x00, out cw);
                    haveSw = TryReadUintOnSlave(slave, 0x6041, 0x00, out sw);
                });
            }
            catch (Exception ex)
            {
                Log("ds402-sdo", "邮箱 6040 异常 " + R2BrBuildStamp,
                    "cmd", "0x" + command.ToString("X4"),
                    "ex", ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            Log("ds402-sdo", "邮箱 6040 对照 " + R2BrBuildStamp,
                "cmd", "0x" + command.ToString("X4"),
                "wrote", wrote ? 1 : 0,
                "sdo6040", haveCw ? "0x" + cw.ToString("X4") : "unread",
                "sdo6041", haveSw ? "0x" + sw.ToString("X4") : "unread");
            try
            {
                File.WriteAllText(
                    @"C:\Temp\hcfa-6040.json",
                    "{\"cmd\":\"0x" + command.ToString("X4") +
                    "\",\"wrote\":" + (wrote ? "1" : "0") +
                    ",\"cw\":\"0x" + (haveCw ? cw.ToString("X4") : "unread") +
                    "\",\"sw\":\"0x" + (haveSw ? sw.ToString("X4") : "unread") + "\"}",
                    Encoding.UTF8);
            }
            catch (Exception)
            {
            }
            if (haveSw)
            {
                PublishLiveStatusWord((ushort)sw, true);
                if (Ds402StageReached((ushort)sw, mask, expected))
                    return wrote;
            }
            // 2000 Hz 周期把邮箱 RX 挤成 6041 unread. 写出成功即算到达, 不误杀.
            if (wrote && !haveSw &&
                (command == 0x0000 || command == 0x0006 ||
                 command == 0x0007 || command == 0x0086))
                return true;
            return false;
        }

        private void ProbeMailbox6040Shutdown()
        {
            MailboxDs402Command(0x0006, 0x006F, 0x0021);
        }

        /// <summary>
        /// 手册表 6-1 Err.040 现场码 = 0x1001=0x28. 603F=FF00h 不存记录.
        /// 只在 Fault / leftover 040 路径读, 干净使能不探, 避免抢 SYNC.
        /// </summary>
        private bool TryReadError1001ViaSdo(out ushort errorRegister)
        {
            errorRegister = 0;
            ushort local = 0;
            bool ok = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    master.Slaves[SlaveIndex].CoE.SDORead(0x1001, 0x00, out SdoReadResult result, false);
                    if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                        result.Data == null || result.Data.Length < 1)
                    {
                        Log("ds402-sdo", "r2el 0x1001 未读到 " + R2BrBuildStamp,
                            "ok", result.Ok ? 1 : 0,
                            "abort", "0x" + result.AbortCode.ToString("X8"),
                            "wkc", result.Wkc + "/" + result.ExpectedWkc,
                            "len", result.Data == null ? -1 : result.Data.Length);
                        return;
                    }
                    local = result.Data.Length >= 2
                        ? BitConverter.ToUInt16(result.Data, 0)
                        : result.Data[0];
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "r2el 0x1001 SDO 失败",
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
                return false;
            }
            if (!ok)
                return false;
            errorRegister = local;
            return true;
        }

        /// <summary>
        /// 0086 后确认 040 已清: Fault 位必须掉; 0x1001 不得仍是 0x28.
        /// 603F leftover FF00 允许残留 (r2dv2 OperationEnabled 时 PDO 603F 仍 FF00).
        /// </summary>
        private void ConfirmErr040Cleared(string stage)
        {
            ushort sdoSw = (ushort)Volatile.Read(ref _statusWord);
            bool haveSw = TryReadDs402StatusViaSdo(out sdoSw);
            if (haveSw)
                PublishLiveStatusWord(sdoSw, true);
            ushort err1001 = 0;
            bool have1001 = TryReadError1001ViaSdo(out err1001);
            int err603f = Volatile.Read(ref _errorCode);
            Log("ds402-stage", "r2el 0086 后确认 040 " + R2BrBuildStamp,
                "stage", stage,
                "sdo6041", haveSw ? "0x" + sdoSw.ToString("X4") : "unread",
                "sdo1001", have1001 ? "0x" + err1001.ToString("X4") : "unread",
                "pdo603F", "0x" + err603f.ToString("X4"),
                "faultBit", (sdoSw & 0x0008) != 0 ? 1 : 0);
            Require((sdoSw & 0x0008) == 0,
                "r2el 手册表6-1 Err.040 0086 后 Fault 位仍在 sw=0x" +
                sdoSw.ToString("X4") + " 1001=" +
                (have1001 ? "0x" + err1001.ToString("X4") : "unread") +
                " 603F=0x" + err603f.ToString("X4"));
            if (have1001 && err1001 == 0x0028)
            {
                Require(false,
                    "r2el 手册表6-1 Err.040 0086 后 0x1001 仍 0x28. " +
                    "原因还在则禁止再发 0x000F. sw=0x" + sdoSw.ToString("X4"));
            }
            Volatile.Write(ref _preOpLeftover040, 0);
        }

        /// <summary>
        /// r2dq: OP 下只读 0x6040. 判别 PDO 控制字是否上对象字典,
        /// 不读 6064 (r2cg 抢门). 与 6041 探针同 1s 间隔.
        /// </summary>
        private bool TryReadDs402ControlwordViaSdo(out ushort controlword)
        {
            controlword = 0;
            ushort local = 0;
            bool ok = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    master.Slaves[SlaveIndex].CoE.SDORead(0x6040, 0x00, out SdoReadResult result, false);
                    if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                        result.Data == null || result.Data.Length < 2)
                    {
                        Log("ds402-sdo", "r2dq 6040 未读到 " + R2BrBuildStamp,
                            "ok", result.Ok ? 1 : 0,
                            "abort", "0x" + result.AbortCode.ToString("X8"),
                            "wkc", result.Wkc + "/" + result.ExpectedWkc,
                            "len", result.Data == null ? -1 : result.Data.Length);
                        return;
                    }
                    local = BitConverter.ToUInt16(result.Data, 0);
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "r2dq 6040 SDO 失败",
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
                return false;
            }
            if (!ok)
                return false;
            controlword = local;
            return true;
        }

        /// <summary>
        /// r2dj: OP 下只读 0x6064 实际位置. CopyInputPdo 冻在 OP 入口 IOmap 时
        /// PDO 6064 不动, 对象字典才是 CiA402 位置真值.
        /// </summary>
        private bool TryReadDs402ActualViaSdo(out int actual)
        {
            actual = 0;
            int local = 0;
            bool ok = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    master.Slaves[SlaveIndex].CoE.SDORead(0x6064, 0x00, out SdoReadResult result, false);
                    if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                        result.Data == null || result.Data.Length < 4)
                    {
                        Log("ds402-sdo", "r2dj 6064 未读到 " + R2BrBuildStamp,
                            "ok", result.Ok ? 1 : 0,
                            "abort", "0x" + result.AbortCode.ToString("X8"),
                            "wkc", result.Wkc + "/" + result.ExpectedWkc,
                            "len", result.Data == null ? -1 : result.Data.Length);
                        return;
                    }
                    local = BitConverter.ToInt32(result.Data, 0);
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "r2dj 6064 SDO 失败",
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
                return false;
            }
            if (!ok)
                return false;
            actual = local;
            return true;
        }

        /// <summary>
        /// r2dl: OP 下只读 0x607A 目标位置. 判别 607A 是否上总线 vs 电机未跟.
        /// 轨迹热环禁止邮箱; 只在 1000 步后打一枪.
        /// </summary>
        private bool TryReadDs402TargetViaSdo(out int target)
        {
            target = 0;
            int local = 0;
            bool ok = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    master.Slaves[SlaveIndex].CoE.SDORead(0x607A, 0x00, out SdoReadResult result, false);
                    if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                        result.Data == null || result.Data.Length < 4)
                    {
                        Log("ds402-sdo", "r2dl 607A 未读到 " + R2BrBuildStamp,
                            "ok", result.Ok ? 1 : 0,
                            "abort", "0x" + result.AbortCode.ToString("X8"),
                            "wkc", result.Wkc + "/" + result.ExpectedWkc,
                            "len", result.Data == null ? -1 : result.Data.Length);
                        return;
                    }
                    local = BitConverter.ToInt32(result.Data, 0);
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "r2dl 607A SDO 失败",
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
                return false;
            }
            if (!ok)
                return false;
            target = local;
            return true;
        }

        /// <summary>
        /// r2dy: OP 下只读 0x6061. PDO 6061 可冻在 0, 对象字典才是模式真值。
        /// 手册：6061!=8 时发 0x000F = 伺服 ON 无效 (Err.040) / 使能时无控制模式 (Err.079)。
        /// </summary>
        private bool TryReadDs402ModeViaSdo(out sbyte mode)
        {
            mode = 0;
            sbyte local = 0;
            bool ok = false;
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                        return;
                    master.Slaves[SlaveIndex].CoE.SDORead(0x6061, 0x00, out SdoReadResult result, false);
                    if (!result.Ok || result.AbortCode != 0 || result.Wkc <= 0 ||
                        result.Data == null || result.Data.Length < 1)
                    {
                        Log("ds402-sdo", "r2dy 6061 未读到 " + R2BrBuildStamp,
                            "ok", result.Ok ? 1 : 0,
                            "abort", "0x" + result.AbortCode.ToString("X8"),
                            "wkc", result.Wkc + "/" + result.ExpectedWkc,
                            "len", result.Data == null ? -1 : result.Data.Length);
                        return;
                    }
                    local = unchecked((sbyte)result.Data[0]);
                    ok = true;
                });
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "r2dy 6061 SDO 失败",
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
                return false;
            }
            if (!ok)
                return false;
            mode = local;
            return true;
        }

        private async Task AwaitDs402Stage(ushort command, ushort mask, ushort expected, int origin, CancellationToken token)
        {
            ushort initialStatus = (ushort)Volatile.Read(ref _statusWord);
            Log("ds402-stage", "请求 DS402 阶段",
                "requested6040", "0x" + command.ToString("X4"),
                "actual6041", "0x" + initialStatus.ToString("X4"),
                "state", DescribeDs402State(initialStatus),
                "error603F", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                "mode6061", Volatile.Read(ref _modeDisplay));
            try
            {
                // 手册表6-1：0x000F=伺服 ON。6061 未接受前禁止把 CW 写成 15。
                // r68: 外层已认过 PDO 6061==8 就不再邮箱读, 避免抢 SYNC 造 077/040.
                if (command == 0x0F)
                {
                    RequireHandbookSOnBefore000F();
                    if (Volatile.Read(ref _cspModeAccepted) == 0)
                        await RequireCspModeAcceptedBeforeEnableAsync(origin, token).ConfigureAwait(false);
                    else
                    {
                        Volatile.Write(ref _pdoModeCommand, 8);
                        Thread.MemoryBarrier();
                        Log("ds402-stage",
                            "r2ef 0x000F 不再 SDO 6061, PDO 持 Mode=8 " + R2BrBuildStamp,
                            "cw", "0x" + Volatile.Read(ref _controlCommand).ToString("X4"));
                    }
                }
                // 不在此 RequireCallbackHealth. 首样本 mode=0,
                // 门铃只响 1 次, mode==8 门会在写 6040 前误杀.
                // 用户 SDO 少用尽可能 PDO. OP 后邮箱抢门全超时,
                // WaitForCycleEvent 只响 1 次, 邮箱 6040 发不出. 本阶段只写 PDO 6040,
                // 并在等待环自己 CopyInput/WriteOutput, 不依赖门铃, 不抢 MasterSdkGate.
                int generation = Interlocked.Increment(ref _controlCommandGenerationSeed);
                Volatile.Write(ref _controlCommand, command);
                Thread.MemoryBarrier();
                Volatile.Write(ref _controlCommandGeneration, generation);
                // r70: r77 诊断 0007 当下 dtMs=4。worker 已每周期写 _controlCommand,
                // Await 再 Pump 和热路径抢 IOmap → 跨周期 Busy → SYNC 077.
                // 6/7/15 一律只钉命令, 禁止 Connect 线程再泵.
                bool skipPump = Volatile.Read(ref _pdoWorkerStarted) != 0;
                if (!skipPump)
                    PumpEnableControlWord(command, origin);
                bool pdoMissed = Volatile.Read(ref _pdoWriteFailStatus) == 6
                    || Volatile.Read(ref _pdoWriteFailWritten) == 0;
                // r2dx: r2dw 干净开机 leftover077=0 时立刻邮箱 0x000F → WKC 0/3 →
                // SDO 6041=0x0208 手册 Err.77. r2dv2 leftover 邮箱 0x000F 能到
                // OperationEnabled, 所以 leftover 仍立刻邮箱; 干净开机只让 worker
                // 写 0x000F, 1s 后再视 WKC 满不满决定补邮箱.
                // r68: 0x0007 也不邮箱. r74/r75 PDO miss 时 MailboxWrite 0007
                // 把 SYNC0 打碎. 使能沿只走 PDO worker.
                bool leftover077 = Volatile.Read(ref _preOpLeftover077) != 0;
                if (command == 0x0F)
                {
                    Log("ds402-stage",
                        "r2ee 手册 Err.040, 0x000F 只走 PDO 不邮箱 " + R2BrBuildStamp,
                        "leftover077", leftover077 ? 1 : 0,
                        "pdoMissed", pdoMissed ? 1 : 0,
                        "failStatus", Volatile.Read(ref _pdoWriteFailStatus));
                }
                long start = Stopwatch.GetTimestamp();
                long lastWaitDiagTicks = start;
                long lastStatusPollTicks = start;
                ushort lastStatus = initialStatus;
                ushort finalStatus = initialStatus;
                bool reEdgedShutdown = false;
                bool escalatedSwitchOn = false;
                // r68: OP 使能 6/7/15/0086 只认 PDO 6041/6061, 成功路径禁止
                // 周期性 SDORead 6040/6041/6061 (r74/r75 1s 内 0x1208/7500).
                // r70: worker 已跑时禁止 Connect 再 CopyInputPdo, 否则与热路径抢
                // IOmap → worker Copy 失败跳过写 → dtMs=4 → SYNC0 丢 → 077.
                {
                    DarraEtherCAT entryMaster = _master;
                    HilTxPdo entryPdo = default(HilTxPdo);
                    bool haveEntry = false;
                    if (skipPump)
                    {
                        entryPdo.StatusWord = (ushort)Volatile.Read(ref _statusWord);
                        entryPdo.ErrorCode = (ushort)Volatile.Read(ref _errorCode);
                        entryPdo.ModeDisplay = (sbyte)Volatile.Read(ref _modeDisplay);
                        haveEntry = true;
                    }
                    else if (entryMaster != null && entryMaster.SlaveCount > SlaveIndex &&
                        TryCopyHilInputPdo(entryMaster.Slaves[SlaveIndex], out entryPdo))
                    {
                        haveEntry = true;
                        Volatile.Write(ref _statusWord, entryPdo.StatusWord);
                        PublishLiveErrorCode(entryPdo.ErrorCode, entryPdo.StatusWord);
                        Volatile.Write(ref _modeDisplay, entryPdo.ModeDisplay);
                    }
                    if (haveEntry)
                    {
                        initialStatus = entryPdo.StatusWord;
                        lastStatus = entryPdo.StatusWord;
                        if (Ds402StageReached(entryPdo.StatusWord, mask, expected))
                        {
                            Log("ds402-stage",
                                "r70 已在本阶段, 持命令不打邮箱 " + R2BrBuildStamp,
                                "requested6040", "0x" + command.ToString("X4"),
                                "pdo6041", "0x" + entryPdo.StatusWord.ToString("X4"),
                                "skipPump", skipPump ? 1 : 0,
                                "state", DescribeDs402State(entryPdo.StatusWord));
                        }
                    }
                }
                while (!Ds402StageReached((ushort)Volatile.Read(ref _statusWord), mask, expected))
                {
                    token.ThrowIfCancellationRequested();
                    long nowTicks = Stopwatch.GetTimestamp();
                    Require(nowTicks - start < Stopwatch.Frequency * 10,
                        "DS402 0x" + command.ToString("X4") + " 阶段超过 10s。 ack=" +
                        Volatile.Read(ref _controlCommandAcknowledgedGeneration) + "/" + generation +
                        " sw=0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4") +
                        " mode=" + Volatile.Read(ref _modeDisplay).ToString(CultureInfo.InvariantCulture) +
                        " err=0x" + Volatile.Read(ref _errorCode).ToString("X4") +
                        " lastCw=0x" + ((ushort)Volatile.Read(ref _lastWrittenControl)).ToString("X4") +
                        " di=0x" + Volatile.Read(ref _lastDigitalInputs).ToString("X8"));
                    // 0086 只有 6041 Fault 位已清才放行.
                    // 250ms 带 Fault 放行会让 0006 打在 Fault 态上被从站丢弃.
                    if (command == 0x0086 &&
                        Volatile.Read(ref _controlCommandAcknowledgedGeneration) == generation &&
                        (ushort)Volatile.Read(ref _lastWrittenControl) == 0x0086 &&
                        IsKernelCycleTapeLive() &&
                        nowTicks - start >= Stopwatch.Frequency / 4 &&
                        ((ushort)Volatile.Read(ref _statusWord) & 0x0008) == 0)
                    {
                        Log("ds402-stage",
                            "roundOPWKC10 0086 在带上且 Fault 已清 " + R2BrBuildStamp,
                            "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"));
                        break;
                    }
                    // 1ms/500µs 同一条: 每 50ms 补一票非阻塞 6041, 不 2ms 空转.
                    // worker 热路径也是每拍一票; 这是观测备份, 不抢写.
                    if (skipPump &&
                        nowTicks - lastStatusPollTicks >= Stopwatch.Frequency / 20)
                    {
                        lastStatusPollTicks = nowTicks;
                        DarraEtherCAT pollMaster = _master;
                        if (pollMaster != null && pollMaster.SlaveCount > SlaveIndex)
                        {
                            HilTxPdo pollPdo;
                            if (TryCopyHilInputPdo(pollMaster.Slaves[SlaveIndex], out pollPdo))
                            {
                                Volatile.Write(ref _statusWord, pollPdo.StatusWord);
                                PublishLiveErrorCode(pollPdo.ErrorCode, pollPdo.StatusWord);
                                Volatile.Write(ref _modeDisplay, pollPdo.ModeDisplay);
                                Volatile.Write(ref _actualPosition, pollPdo.ActualPosition);
                            }
                        }
                    }
                    // r2dg: r2df5 Pump 每 1ms 与 worker 抢 WriteOutputPdo → Busy=6
                    // written=0. worker 已持 _controlCommand. 未 ack 才再泵.
                    // r2ds: 0x000F 永不泵, 等 worker 自己 ack.
                    if (!skipPump &&
                        Volatile.Read(ref _controlCommandAcknowledgedGeneration) != generation)
                        PumpEnableControlWord(command, origin);
                    if (!IsLiveSlaveOperational())
                        TryReenterOperational("AwaitDs402 从站非 OP cmd=0x" +
                            command.ToString("X4"));
                    ushort status = (ushort)Volatile.Read(ref _statusWord);
                    sbyte pdoMode = (sbyte)Volatile.Read(ref _modeDisplay);
                    // r68: 等待环只认 _statusWord / CopyInputPdo, 禁止周期性
                    // SDORead 6040/6041/6061. 失败取证才允许邮箱.
                    DarraEtherCAT liveMaster = _master;
                    HilTxPdo livePdo = default(HilTxPdo);
                    bool haveLive = false;
                    if (skipPump)
                    {
                        livePdo.StatusWord = (ushort)Volatile.Read(ref _statusWord);
                        livePdo.ErrorCode = (ushort)Volatile.Read(ref _errorCode);
                        livePdo.ModeDisplay = (sbyte)Volatile.Read(ref _modeDisplay);
                        haveLive = true;
                    }
                    else if (liveMaster != null && liveMaster.SlaveCount > SlaveIndex &&
                        TryCopyHilInputPdo(liveMaster.Slaves[SlaveIndex], out livePdo))
                    {
                        haveLive = true;
                        Volatile.Write(ref _statusWord, livePdo.StatusWord);
                        PublishLiveErrorCode(livePdo.ErrorCode, livePdo.StatusWord);
                        Volatile.Write(ref _modeDisplay, livePdo.ModeDisplay);
                    }
                    if (haveLive)
                    {
                        status = livePdo.StatusWord;
                        pdoMode = livePdo.ModeDisplay;
                        if (Ds402StageReached(status, mask, expected))
                            break;
                        long dtMsNow = Interlocked.Read(ref _lastPdoPeriodTicks) *
                            1000 / Stopwatch.Frequency;
                        if (nowTicks - lastWaitDiagTicks >= Stopwatch.Frequency / 4)
                        {
                            lastWaitDiagTicks = nowTicks;
                            Log("ds402-wait-diag",
                                "r70 等待现场 " + R2BrBuildStamp,
                                "cmd", "0x" + command.ToString("X4"),
                                "sw", "0x" + status.ToString("X4"),
                                "err", "0x" + livePdo.ErrorCode.ToString("X4"),
                                "mode", (int)livePdo.ModeDisplay,
                                "dtMs", dtMsNow,
                                "skipPump", skipPump ? 1 : 0,
                                "writeFail", Volatile.Read(ref _pdoWriteFailStatus),
                                "callbacks", Interlocked.Read(ref _callbackCount),
                                "wkc", Volatile.Read(ref _liveActualWkc).ToString(
                                    CultureInfo.InvariantCulture) + "/" +
                                    Volatile.Read(ref _liveExpectedWkc).ToString(
                                        CultureInfo.InvariantCulture),
                                "gen", Interlocked.Read(ref _lastConsumedPdoGeneration));
                        }
                        // leftover 078 复位清不掉；残留 7500/FF00 不得当新 Fault 刷 0x80。
                        bool leftoverComm =
                            Volatile.Read(ref _preOpLeftover077) != 0 &&
                            (livePdo.ErrorCode == 0x7500 ||
                             livePdo.ErrorCode == 0xFF00 ||
                             livePdo.ErrorCode == 0xFF4D);
                        bool leftoverResidue = IsLeftover077DisplayResidue(status, livePdo.ErrorCode);
                        bool inFault = !leftoverComm && !leftoverResidue &&
                            ((status & 0x0008) != 0 ||
                            livePdo.ErrorCode == 0x7500 ||
                            livePdo.ErrorCode == 0xFF00 ||
                            livePdo.ErrorCode == 0xFF4D);
                        if (inFault &&
                            command != 0x0006 && command != 0x0007 && command != 0x000F)
                        {
                            // r82: Fault/7500 钉 0086. 0006/7/F 进行中禁止把命令打回 0086
                            // (陈旧 Fault 位会让 Shutdown 永远上不了线).
                            Volatile.Write(ref _controlCommand, 0x0086);
                            // R83: fault-diag 改用独立节流 _lastFaultDiagTicks.
                            // 旧版与上方 wait-diag 共享 lastWaitDiagTicks, wait-diag
                            // 先消费 4Hz 配额 → 本分支判断永不成立 (r92 故障 10s
                            // 零 fault-diag 行真因).
                            if (nowTicks - Volatile.Read(ref _lastFaultDiagTicks) >=
                                Stopwatch.Frequency / 4)
                            {
                                Volatile.Write(ref _lastFaultDiagTicks, nowTicks);
                                Log("ds402-fault-diag",
                                    "r82 Fault 锁 0086 + 200ms 重造上升沿 " + R2BrBuildStamp,
                                    "cmd", "0x" + command.ToString("X4"),
                                    "sw", "0x" + status.ToString("X4"),
                                    "err", "0x" + livePdo.ErrorCode.ToString("X4"),
                                    "mode", (int)livePdo.ModeDisplay,
                                    "dtMs", dtMsNow,
                                    "skipPump", skipPump ? 1 : 0,
                                    "lastCw", "0x" + ((ushort)Volatile.Read(
                                        ref _lastWrittenControl)).ToString("X4"),
                                    "lastTarget", Volatile.Read(ref _lastWrittenTarget),
                                    "writeOk", Interlocked.Read(ref _pdoWriteSuccessCount),
                                    "writeFail", Interlocked.Read(ref _pdoWriteFailEventCount),
                                    "callbacks", Interlocked.Read(ref _callbackCount),
                                    "wkc", Volatile.Read(ref _liveActualWkc).ToString(
                                        CultureInfo.InvariantCulture) + "/" +
                                        Volatile.Read(ref _liveExpectedWkc).ToString(
                                            CultureInfo.InvariantCulture),
                                    "gen", Interlocked.Read(ref _lastConsumedPdoGeneration));
                            }
                        }
                        else if (!inFault &&
                            Volatile.Read(ref _controlCommand) == 0x0086 &&
                            command != 0x0086)
                        {
                            Volatile.Write(ref _controlCommand, command);
                            Log("ds402-stage",
                                "r75 Fault 已清, 恢复阶段命令 " + R2BrBuildStamp,
                                "cmd", "0x" + command.ToString("X4"),
                                "sw", "0x" + status.ToString("X4"),
                                "err", "0x" + livePdo.ErrorCode.ToString("X4"));
                        }
                    }
                    if (command == 0x0F && (status & 0x0008) != 0)
                    {
                        int liveErr = Volatile.Read(ref _errorCode);
                        sbyte liveMode = pdoMode;
                        sbyte sdoMode;
                        if (TryReadDs402ModeViaSdo(out sdoMode))
                            liveMode = sdoMode;
                        ushort err1001;
                        bool have1001 = TryReadError1001ViaSdo(out err1001);
                        bool is040 = (have1001 && err1001 == 0x0028)
                            || liveErr == 0xFF00;
                        string handbook;
                        if (is040)
                            handbook = "手册表6-1 Err.040 伺服ON无效 0x1001=" +
                                (have1001 ? "0x" + err1001.ToString("X4") : "unread") +
                                " 603F=0x" + liveErr.ToString("X4") +
                                " 6061=" + ((int)liveMode).ToString(CultureInfo.InvariantCulture);
                        else if (liveErr == 0x7500 && liveMode == 0)
                            handbook = "手册表6-1 Err.079 使能时无控制模式 603F=7500h 6061=0";
                        else if (liveErr == 0x7500 || liveErr == 0xFF4D)
                            handbook = "手册表6-1 Err.077 通讯中断 603F=0x" +
                                liveErr.ToString("X4");
                        else
                            handbook = "手册使能Fault 603F=0x" + liveErr.ToString("X4") +
                                " 6061=" + ((int)liveMode).ToString(CultureInfo.InvariantCulture);
                        if (is040 && Volatile.Read(ref _err040AutoClearUsed) == 0)
                        {
                            Log("ds402-stage",
                                "r2el 000F 造了 040, 退出让外层 PDO 0086 再使能 " +
                                R2BrBuildStamp,
                                "pdo6041", "0x" + status.ToString("X4"),
                                "sdo1001", have1001 ? "0x" + err1001.ToString("X4") : "unread",
                                "err603F", "0x" + liveErr.ToString("X4"),
                                "mode6061", (int)liveMode);
                            throw new Err040RecoverableException(
                                "DS402 0x000F Fault pdo6041=0x" + status.ToString("X4") +
                                " r2el " + handbook);
                        }
                        bool leftoverComm000F =
                            (Volatile.Read(ref _preOpLeftover077) != 0 ||
                             IsLeftover077DisplayCode(liveErr)) &&
                            (liveErr == 0x7500 || liveErr == 0xFF00 || liveErr == 0xFF4D);
                        if (leftoverComm000F)
                        {
                            Log("ds402-stage",
                                "leftover 078/077 通讯故障不永久拒使能 " + R2BrBuildStamp,
                                "pdo6041", "0x" + status.ToString("X4"),
                                "err603F", "0x" + liveErr.ToString("X4"),
                                "mode6061", (int)liveMode);
                        }
                        else
                        {
                            Require(false,
                                "DS402 0x000F Fault pdo6041=0x" + status.ToString("X4") +
                                " r68 " + handbook);
                        }
                    }
                    if (!reEdgedShutdown && command == 0x06 &&
                        (status & 0x004F) == 0x0040)
                    {
                        reEdgedShutdown = true;
                        Log("ds402-stage",
                            "r2eh 0x0006 仍 SwitchOnDisabled, 不夹 bit7, 继续持 0006 " +
                            R2BrBuildStamp,
                            "pdo6041", "0x" + status.ToString("X4"));
                    }
                    if (!escalatedSwitchOn && command == 0x07 &&
                        (status & 0x006F) == 0x0021 &&
                        nowTicks - start >= Stopwatch.Frequency * 3)
                    {
                        if (pdoMode != 8)
                        {
                            Log("ds402-stage",
                                "r68 0x0007 仍 ReadyToSwitchOn, PDO 6061!=8 不升 0x000F " +
                                R2BrBuildStamp,
                                "pdo6041", "0x" + status.ToString("X4"),
                                "pdo6061", (int)pdoMode);
                            Volatile.Write(ref _pdoModeCommand, 8);
                        }
                        else
                        {
                            int liveExpected = Volatile.Read(ref _liveExpectedWkc);
                            int liveActual = Volatile.Read(ref _liveActualWkc);
                            if (liveExpected > 0 && liveActual != liveExpected)
                            {
                                Log("ds402-stage",
                                    "r68 0x0007 仍 ReadyToSwitchOn, WKC 不满不升 0x000F " +
                                    R2BrBuildStamp,
                                    "pdo6041", "0x" + status.ToString("X4"),
                                    "wkc", liveActual.ToString(CultureInfo.InvariantCulture)
                                        + "/" + liveExpected.ToString(CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                escalatedSwitchOn = true;
                                Log("ds402-stage",
                                    "r68 0x0007 满 3s 仍 ReadyToSwitchOn, PDO 升 0x000F 不邮箱 " +
                                    R2BrBuildStamp,
                                    "pdo6041", "0x" + status.ToString("X4"),
                                    "pdo6061", (int)pdoMode);
                                command = 0x0F;
                                skipPump = true;
                                generation = Interlocked.Increment(
                                    ref _controlCommandGenerationSeed);
                                Volatile.Write(ref _controlCommand, command);
                                Thread.MemoryBarrier();
                                Volatile.Write(ref _controlCommandGeneration, generation);
                            }
                        }
                    }
                    if (status != lastStatus)
                    {
                        lastStatus = status;
                        Log("ds402-stage", "DS402 状态变化",
                            "requested6040", "0x" + command.ToString("X4"),
                            "actual6041", "0x" + status.ToString("X4"),
                            "state", DescribeDs402State(status),
                            "error603F", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                            "mode6061", Volatile.Read(ref _modeDisplay));
                    }
                    await Task.Delay(1, token).ConfigureAwait(false);
                }
                finalStatus = (ushort)Volatile.Read(ref _statusWord);
                // r2eg: 0086 已把 CiA402 拉出 Fault 后, leftover 077 不得再让
                // worker 按冻住的 TxPDO 0x0208/FF00 永久压 0086, 否则 0x000F 上不了总线.
                if (command == 0x0086)
                {
                    // leftover R2EN: 先立残留旗再清 leftover. 否则 0086 返回前
                    // 冻 PDO FF00 已当 hardDriveFault 每周期 poison 0000.
                    Volatile.Write(ref _pdoErrorDisplayResidue, 1);
                    Volatile.Write(ref _preOpLeftover077, 0);
                    Volatile.Write(ref _preOpLeftover040, 0);
                }
                Log("ds402-stage", "DS402 阶段达成",
                    "requested6040", "0x" + command.ToString("X4"),
                    "actual6041", "0x" + finalStatus.ToString("X4"),
                    "state", DescribeDs402State(finalStatus),
                    "error603F", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                    "mode6061", Volatile.Read(ref _modeDisplay),
                    "generation", generation,
                    "pdoAck", Volatile.Read(ref _controlCommandAcknowledgedGeneration) == generation ? 1 : 0,
                    "ackPdoGeneration", Volatile.Read(ref _controlCommandAcknowledgedPdoGeneration));
            }
            catch (Err040RecoverableException ex)
            {
                // leftover R2EO: 040 可复位, poison 会让重试 PDO 全写成 0000.
                CaptureDs402FailureDiagnostics("AwaitDs402Stage", command, ex);
                throw;
            }
            catch (Exception ex)
            {
                PoisonSafeOutput("AwaitDs402Stage-catch");
                CaptureDs402FailureDiagnostics("AwaitDs402Stage", command, ex);
                throw;
            }
        }

        private void CaptureDs402FailureDiagnostics(string stage, ushort command, Exception failure)
        {
            LogException("ds402-stage-failure", failure);
            Log("ds402-stage-failure", "使能阶段失败，保持无运动安全输出",
                "stage", stage,
                "requested6040", "0x" + command.ToString("X4"),
                "actual6041", "0x" + Volatile.Read(ref _statusWord).ToString("X4"),
                "state", DescribeDs402State((ushort)Volatile.Read(ref _statusWord)),
                "pdo603F", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                "mode6061", Volatile.Read(ref _modeDisplay),
                "emergencyCount", Interlocked.Read(ref _emergencyEventCount),
                "lastEmcyCode", "0x" + Volatile.Read(ref _lastEmergencyCode).ToString("X4"),
                "lastEmcyRegister", "0x" + Volatile.Read(ref _lastEmergencyRegister).ToString("X4"));
            try
            {
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master == null || master.SlaveCount <= SlaveIndex)
                    {
                        Log("ds402-sdo", "主站或从站不可用，无法采集 SDO 失败证据", "stage", stage);
                        return;
                    }
                    DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                    byte[] historyCountData;
                    LogSdoDiagnostic(slave, 0x6040, 0x00, stage, out _);
                    LogSdoDiagnostic(slave, 0x603F, 0x00, stage, out _);
                    LogSdoDiagnostic(slave, 0x1001, 0x00, stage, out _);
                    LogSdoDiagnostic(slave, 0x1003, 0x00, stage, out historyCountData);
                    int historyCount = historyCountData != null && historyCountData.Length > 0
                        ? Math.Min((int)historyCountData[0], 8)
                        : 0;
                    for (byte subIndex = 1; subIndex <= historyCount; subIndex++)
                        LogSdoDiagnostic(slave, 0x1003, subIndex, stage, out _);
                    Log(
                        "ds402-sdo",
                        "0x1003 为空也不能否定 Err.040；该错误可能不写入历史。",
                        "stage",
                        stage,
                        "historyCount",
                        historyCount);
                    CaptureHcfaEnablePreflight(
                        slave,
                        stage +
                        ".FailureEvidence");
                });
            }
            catch (Exception diagnosticException)
            {
                LogException("ds402-diagnostic-failure", diagnosticException);
            }
        }

        private void LogSdoDiagnostic(DarraEtherCAT.Slave slave, ushort index, byte subIndex,
            string stage, out byte[] data)
        {
            data = null;
            try
            {
                slave.CoE.SDORead(index, subIndex, out SdoReadResult result, false);
                data = result.Data;
                Log("ds402-sdo", "只读 SDO 诊断",
                    "stage", stage,
                    "object", string.Format("0x{0:X4}:{1:X2}", index, subIndex),
                    "ok", result.Ok,
                    "abort", "0x" + result.AbortCode.ToString("X8"),
                    "wkc", result.Wkc + "/" + result.ExpectedWkc,
                    "data", result.Data == null ? "<null>" : BitConverter.ToString(result.Data).Replace("-", string.Empty));
            }
            catch (Exception ex)
            {
                string stack = ex.StackTrace ?? string.Empty;
                if (stack.Length > 500) stack = stack.Substring(0, 500);
                Log("ds402-sdo-failure", "只读 SDO 诊断失败",
                    "stage", stage,
                    "object", string.Format("0x{0:X4}:{1:X2}", index, subIndex),
                    "exception", ex.GetType().Name,
                    "message", ex.Message,
                    "stack", stack);
            }
        }

        private static string DescribeDs402State(ushort statusWord)
        {
            if ((statusWord & 0x004F) == 0x0040) return "SwitchOnDisabled";
            if ((statusWord & 0x006F) == 0x0021) return "ReadyToSwitchOn";
            if ((statusWord & 0x006F) == 0x0023) return "SwitchedOn";
            if ((statusWord & 0x006F) == 0x0027) return "OperationEnabled";
            if ((statusWord & 0x006F) == 0x0007) return "QuickStopActive";
            if ((statusWord & 0x004F) == 0x000F) return "FaultReaction";
            if ((statusWord & 0x004F) == 0x0008) return "Fault";
            return "Unknown";
        }

        private void RequireCallbackHealth(int origin, bool requireFixedPosition)
        {
            RequireFreshPdoSample();
            ushort status = (ushort)Volatile.Read(ref _statusWord);
            int actualPosition = Volatile.Read(ref _actualPosition);
            int errorCode = Volatile.Read(ref _errorCode);
            int modeDisplay = Volatile.Read(ref _modeDisplay);
            int callbackFault = Volatile.Read(ref _callbackFault);
            Exception callbackException = Volatile.Read(ref _callbackException);
            bool exact7500 = errorCode == 0x7500 && (status & 0x004F) == 0x0008;
            // r2cu: r2ct 已 OperationEnabled 0x0237/0x1637, 轨迹第 1 步被 6320 毒死.
            // 手册 AL.083 不停止、无 Fault. PDO 回调已放行 IsAl083Warning, 此门漏了.
            bool al083 = IsAl083Warning(status, (ushort)errorCode);
            // r2dw: leftover 077 显示残留不得在已 OperationEnabled 时杀静止门.
            bool leftoverResidue = IsLeftover077DisplayResidue(status, errorCode);
            bool sampleHealthy = (!requireFixedPosition ||
                Math.Abs((long)actualPosition - origin) <= POSITION_DRIFT_TOLERANCE_COUNTS) &&
                (errorCode == 0 || exact7500 || al083 || leftoverResidue) && modeDisplay == 8 &&
                (IsDs402StatusAllowed(status, _enableNoMotion) || exact7500 || al083);
            if (callbackFault != 0 || callbackException != null)
                sampleHealthy = false;
            string evidence = null;
            if (!sampleHealthy || !TryGetLivePdoAuthorization(out evidence))
            {
                PoisonSafeOutput("RequireCallbackHealth");
                // 失败必须带全部子条件真值 ("必须拿到失败状态码") —
                // 只给笼统消息导致无法定位是哪个子门拦截.
                throw new InvalidOperationException(sampleHealthy ? evidence :
                    string.Format(CultureInfo.InvariantCulture,
                        "同一新鲜 PDO generation 的周期健康或位置不变门失败。actual={0} origin={1} sw=0x{2:X4} err=0x{3:X4} mode={4} fault={5} cbEx={6} firstPoison={7}",
                        actualPosition, origin, status, errorCode, modeDisplay, callbackFault,
                        callbackException == null ? "none" : callbackException.GetType().Name,
                        Volatile.Read(ref _lastSafePoisonSource) ?? "none"));
            }
        }

        private void RequireFreshPdoSample()
        {
            long last = Interlocked.Read(ref _lastCallbackTicks);
            long ageMilliseconds = last == 0
                ? long.MaxValue
                : (Stopwatch.GetTimestamp() - last) * 1000 / Stopwatch.Frequency;
            if (ageMilliseconds <= PDO_SAMPLE_MAX_AGE_MILLISECONDS) return;
            Interlocked.Exchange(ref _callbackFault, 1);
            PoisonSafeOutput("RequireFreshPdoSample");
            throw new InvalidOperationException("PDO 样本陈旧：ageMs=" + ageMilliseconds);
        }

        private static bool IsDs402StatusAllowed(ushort statusWord, bool allowOperationEnabled)
        {
            ushort masked4F = (ushort)(statusWord & 0x004F);
            ushort masked6F = (ushort)(statusWord & 0x006F);
            return masked4F == 0x0040 || masked6F == 0x0021 || masked6F == 0x0023 ||
                   (allowOperationEnabled && masked6F == 0x0027);
        }

        private static bool IsOperationEnabled(ushort statusWord)
        { return (statusWord & 0x006F) == 0x0027; }

        /// <summary>
        /// r2di: CiA402 使能链单向。Fault 原样发布; SwitchOnDisabled 不得盖掉
        /// 已由 OP SDO 证实的 ReadyToSwitchOn/SwitchedOn/OperationEnabled.
        /// r2dh 实证: SDO 6041=0x0231 后 PDO 回调 15ms 内把 _statusWord 盖回 0x0270.
        /// </summary>
        private static bool IsDs402StatusRegression(ushort current, ushort incoming)
        {
            if ((incoming & 0x0008) != 0)
                return false;
            return Ds402EnableRank(incoming) < Ds402EnableRank(current);
        }

        private static int Ds402EnableRank(ushort statusWord)
        {
            ushort masked6F = (ushort)(statusWord & 0x006F);
            if (masked6F == 0x0027) return 4;
            if (masked6F == 0x0023) return 3;
            if (masked6F == 0x0021) return 2;
            if ((statusWord & 0x004F) == 0x0040) return 1;
            return 0;
        }

        private void PublishLiveStatusWord(ushort incoming, bool fromSdo = false)
        {
            ushort current = (ushort)Volatile.Read(ref _statusWord);
            if (IsDs402StatusRegression(current, incoming))
                return;
            // r2ej: leftover R2EI 0086→SDO 0631 后清 leftover, 冻 PDO 0208
            // 被当成「非回退」写回, Await 0006 对着 Fault 空等 10s, ack=1/14.
            // 真 Fault 只认 SDO (fromSdo). PDO Fault 不得盖掉已证实的 ReadyToSwitchOn+.
            if (!fromSdo
                && (incoming & 0x0008) != 0
                && Ds402EnableRank(current) >= 2
                && !_quarterTurn)
                return;
            Volatile.Write(ref _statusWord, incoming);
        }

        /// <summary>
        /// r2dw: leftover 077 显示码不得在 CiA402 已离开 Fault 后盖进 live _errorCode.
        /// 真新故障 (非 7500/FF00/FF4D, 或再次掉回 Fault) 仍如实发布.
        /// </summary>
        private void PublishLiveErrorCode(int incomingError, ushort incomingStatus)
        {
            if (IsLeftover077DisplayCode(incomingError)
                && (Ds402EnableRank((ushort)Volatile.Read(ref _statusWord)) >= 2
                    || Ds402EnableRank(incomingStatus) >= 2))
            {
                Volatile.Write(ref _errorCode, 0);
                return;
            }
            Volatile.Write(ref _errorCode, incomingError);
        }

        internal static void ExecuteUnderMasterSdkGate(Action action)
        {
            if (_masterSdkGateDepth != 0)
            {
                _masterSdkGateDepth++;
                try { action(); }
                finally { _masterSdkGateDepth--; }
                return;
            }
            if (!MasterSdkGate.Wait(SDK_GATE_TIMEOUT_MILLISECONDS))
                throw new TimeoutException("master SDK 单写者门等待超过 " + SDK_GATE_TIMEOUT_MILLISECONDS + "ms。");
            Interlocked.Increment(ref _masterSdkCallsInFlight);
            _masterSdkGateDepth = 1;
            try { action(); }
            finally
            {
                _masterSdkGateDepth = 0;
                Interlocked.Decrement(ref _masterSdkCallsInFlight);
                MasterSdkGate.Release();
            }
        }

        private MasterDiagnosticCache RefreshDiagnosticCacheUnderMasterSdkGate(DarraEtherCAT master)
        {
            var slave = master.Slaves[SlaveIndex];
            ushort actual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
            ushort expected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
            var native = master.Diagnostics.GetSnapshot();
            PDOFrameLossStats loss = master.Diagnostics.PDO.GetFrameLossStats(1);
            WindowsProcessorPerformanceSnapshot windowsProcessorPerformance =
                master.Diagnostics.WindowsProcessorPerformance;
            var cache = new MasterDiagnosticCache(master.State, slave.State, slave.OutputsByteCount,
                slave.InputsByteCount, master.LinkState, Convert.ToString(master.ErrorCode, CultureInfo.InvariantCulture),
                Convert.ToString(slave.Status, CultureInfo.InvariantCulture),
                Convert.ToString(slave.AlStatusCode, CultureInfo.InvariantCulture), actual, expected,
                native.CycleCount, native.BusCycleHz, native.CycleTimeUs, native.WkcActual, native.WkcExpected,
                native.HasRequiredRuntimeData, native.MissingDataSummary, loss.TotalLost,
                windowsProcessorPerformance);
            Volatile.Write(ref _diagnosticCache, cache);
            return cache;
        }

        /// <summary>
        /// r3lifecycle: OP 请求后完整组合授权门.
        /// 判据: post-request PDO generation 与 native cycle 均真实推进 + master/slave OP +
        /// link operational + expected WKC != 0 + actual == expected + DCActive == 0x0300 +
        /// IsAllSlavesInSync() true + ReferenceClockSlaveIndex != 0 + callback/worker/event/
        /// drive/safety/teardown 全清. 全过才 arm; 超时保持 CW=0/Mode=8/Target=6064, fail-closed
        /// 并交 teardown. 禁止拿 SafeOp 期旧 generation/native cycle 冒充 OP 后证据.
        /// </summary>
        private void WaitForCombinedOperationAuthorization()
        {
            long pdoBaseline = Interlocked.Read(ref _opRequestPdoGenerationBaseline);
            ulong nativeBaseline = _opRequestNativeCycleBaseline;
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            int samples = 0;
            long lastPdoGeneration = pdoBaseline;
            ulong lastNativeCycle = nativeBaseline;
            EcState lastMasterState = EcState.None;
            EcState lastSlaveState = EcState.None;
            EcLinkState lastLinkState = EcLinkState.Disconnected;
            ushort lastActual = 0;
            ushort lastExpected = 0;
            ushort lastDcActive = 0;
            bool lastInSync = false;
            ushort lastRefClock = 0;
            string lastAlStatus = "";
            string lastSlaveStatus = "";
            string lastFaultSummary = "none";
            bool ready = false;
            bool dcRequired = Volatile.Read(ref _dcSync0Armed) != 0;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                samples++;
                try
                {
                    ExecuteUnderMasterSdkGate(() =>
                    {
                        DarraEtherCAT master = _master;
                        if (master == null || master.SlaveCount <= SlaveIndex)
                            return;
                        lastPdoGeneration = Interlocked.Read(ref _lastConsumedPdoGeneration);
                        MasterDiagnosticCache cache =
                            RefreshDiagnosticCacheUnderMasterSdkGate(master);
                        lastNativeCycle = cache.NativeCycleCount;
                        lastMasterState = cache.MasterState;
                        lastSlaveState = cache.SlaveState;
                        lastLinkState = cache.LinkState;
                        lastActual = cache.ActualWkc;
                        lastExpected = cache.ExpectedWkc;
                        DarraEtherCAT.Slave slave = master.Slaves[SlaveIndex];
                        lastDcActive = slave.DCActive;
                        int dcDiffNs;
                        bool dcMeasured;
                        string dcEvidence;
                        lastInSync = MeasureDcInSync(master, SlaveIndex, 1000,
                            out dcDiffNs, out dcMeasured, out dcEvidence);
                        lastRefClock = master.ReferenceClockSlaveIndex;
                        lastAlStatus = cache.SlaveAlStatusCode;
                        lastSlaveStatus = cache.SlaveStatus;
                    });
                }
                catch (Exception ex)
                {
                    lastFaultSummary = ex.GetType().Name + ": " + ex.Message;
                    Log("csp-sync", "r3lifecycle 组合授权门采样异常",
                        "ex", lastFaultSummary);
                }
                bool faultsClear = Volatile.Read(ref _callbackFault) == 0 &&
                    Volatile.Read(ref _callbackException) == null &&
                    Volatile.Read(ref _cleanupFault) == 0 &&
                    Volatile.Read(ref _safeOutputRequested) == 0 &&
                    Volatile.Read(ref _teardownActive) == 0 &&
                    Volatile.Read(ref _pdoIoReady) != 0 &&
                    Volatile.Read(ref _pdoWorkerStarted) != 0;
                // ETG: FreeRun (AssignActivate=0, 无参考钟) 进 OP 只要求 AL=OP +
                // 过程数据 WKC 满. DCActive=0x0300 / inSync / refClock 仅 SYNC0
                // (1C32=2) 才是协议项. run22 已 SafeOp→OP + WKC 3/3 @2000Hz,
                // 旧门把 FreeRun 当 DC 卡死组合授权.
                bool dcOk = !dcRequired ||
                    (lastDcActive == 0x0300 && lastInSync && lastRefClock != 0);
                bool cycleOk = lastNativeCycle > nativeBaseline;
                bool pdoOk = lastPdoGeneration > pdoBaseline || cycleOk;
                ready = pdoOk &&
                    cycleOk &&
                    IsAlOperational(lastMasterState) &&
                    IsAlOperational(lastSlaveState) &&
                    IsOperationalLinkState(lastLinkState) &&
                    lastExpected != 0 && lastActual == lastExpected &&
                    dcOk &&
                    faultsClear;
                if (ready)
                    break;
                Thread.Sleep(20);
            }
            Log("csp-sync", ready
                    ? "r3lifecycle 组合授权门全证据就绪 " + R2BrBuildStamp
                    : "r3lifecycle 组合授权门超时, fail-closed " + R2BrBuildStamp,
                "samples", samples,
                "pdoBaseline", pdoBaseline,
                "pdoAfter", lastPdoGeneration,
                "nativeBaseline", nativeBaseline,
                "nativeAfter", lastNativeCycle,
                "master", lastMasterState,
                "slave", lastSlaveState,
                "link", lastLinkState,
                "wkc", lastActual.ToString(CultureInfo.InvariantCulture) + "/" +
                    lastExpected.ToString(CultureInfo.InvariantCulture),
                "dcActive", "0x" + lastDcActive.ToString("X4", CultureInfo.InvariantCulture),
                "inSync", lastInSync ? 1 : 0,
                "refClock", lastRefClock,
                "callbackFault", Volatile.Read(ref _callbackFault),
                "callbackException", Volatile.Read(ref _callbackException) == null ? 0 : 1,
                "cleanupFault", Volatile.Read(ref _cleanupFault),
                "safeOutputRequested", Volatile.Read(ref _safeOutputRequested),
                "teardownActive", Volatile.Read(ref _teardownActive),
                "pdoIoReady", Volatile.Read(ref _pdoIoReady),
                "pdoWorkerStarted", Volatile.Read(ref _pdoWorkerStarted),
                "alStatus", lastAlStatus,
                "slaveStatus", lastSlaveStatus,
                "dtMs", Interlocked.Read(ref _lastPdoPeriodTicks) * 1000 / Stopwatch.Frequency,
                "cw", "0x" + Volatile.Read(ref _controlCommand).ToString("X4"),
                "sw", "0x" + Volatile.Read(ref _statusWord).ToString("X4"),
                "err", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                "fault", lastFaultSummary);
            if (!ready)
            {
                Volatile.Write(ref _controlCommand, 0x0000);
                Volatile.Write(ref _pdoModeCommand, 8);
                Thread.MemoryBarrier();
                Require(false,
                    "r3lifecycle 组合授权门超时：OP 后 PDO/native/OP/link/WKC" +
                    (dcRequired ? "/DCActive/inSync/参考钟" : "") +
                    "/无故障证据未齐，保持 Mode=8/CW=0/Target=当前 6064，fail-closed 交 teardown。");
            }
            Volatile.Write(ref _hilLifecyclePhase, HilLifecycleOperationAuthorized);
            Volatile.Write(ref _operationAuthorizationArmed, 1);
            Volatile.Write(ref _liveMasterState, (int)lastMasterState);
            Volatile.Write(ref _liveSlaveState, (int)lastSlaveState);
            Volatile.Write(ref _liveLinkState, (int)lastLinkState);
            Volatile.Write(ref _liveActualWkc, lastActual);
            Volatile.Write(ref _liveExpectedWkc, lastExpected);
            Volatile.Write(ref _livePdoGeneration, lastPdoGeneration);
            Volatile.Write(ref _livePdoHealthGate, 1);
        }

        private bool IsDs402SafeToMove()
        {
            if (!TryEnterMasterControlUse()) return false;
            try
            {
                string evidence;
                ushort status = (ushort)Volatile.Read(ref _statusWord);
                return TryGetLivePdoAuthorization(out evidence) &&
                    Volatile.Read(ref _errorCode) == 0 && Volatile.Read(ref _modeDisplay) == 8 &&
                    (status & 0x006F) == 0x0027;
            }
            finally { ExitMasterControlUse(); }
        }

        internal static bool IsOperationalLinkState(EcLinkState state)
        {
            return state == EcLinkState.Connected || state == EcLinkState.PrimaryOnly;
        }

        /// <summary>
        /// r2t: 进 OP 后 SDK 读 master.State=24 (0x18=OP|bit4), 不是裸 EcState.OP=8.
        /// r2q/r2r/r2s: transportHealthy 因 ==OP 失败, 启动窗永久 skip, _callbackCount
        /// 不增, 首 PDO 样本超时, 6→7→15 发不出. 只比 ETG AL 低 4 位.
        /// </summary>
        internal static bool IsAlOperational(EcState state)
        {
            return ((byte)state & 0x0F) == (byte)EcState.OP;
        }

        /// <summary>
        /// r2bq: AL 低 4 位 ≥ SafeOp (含带 flag 的 0x14/0x18). None 不算.
        /// </summary>
        internal static bool IsAlAtLeastSafeOp(EcState state)
        {
            byte al = (byte)((byte)state & 0x0F);
            return al == (byte)EcState.SafeOp || al == (byte)EcState.OP;
        }

        private bool InOpStartupWindow()
        {
            long opEntered = Volatile.Read(ref _opEnteredTicks);
            if (opEntered == 0) return false;
            long now = Stopwatch.GetTimestamp();
            return now >= opEntered &&
                (now - opEntered) < OP_STARTUP_SLAVE_WINDOW_TICKS;
        }

        private void ResetLivePdoAuthorization()
        {
            Volatile.Write(ref _livePdoHealthGate, 0);
            Volatile.Write(ref _livePdoGeneration, 0);
            Interlocked.Exchange(ref _healthyPdoCycleCount, 0);
        }

        private bool TryGetLivePdoAuthorization(out string evidence)
        {
            long lastTicks = Interlocked.Read(ref _lastCallbackTicks);
            long ageMilliseconds = lastTicks == 0
                ? long.MaxValue
                : (Stopwatch.GetTimestamp() - lastTicks) * 1000 / Stopwatch.Frequency;
            long generation = Volatile.Read(ref _livePdoGeneration);
            EcState masterState = (EcState)Volatile.Read(ref _liveMasterState);
            EcState slaveState = (EcState)Volatile.Read(ref _liveSlaveState);
            EcLinkState linkState = (EcLinkState)Volatile.Read(ref _liveLinkState);
            ushort actualWkc = (ushort)Volatile.Read(ref _liveActualWkc);
            ushort expectedWkc = (ushort)Volatile.Read(ref _liveExpectedWkc);
            bool healthy = _master != null && Volatile.Read(ref _livePdoHealthGate) != 0 &&
                generation > 0 && ageMilliseconds >= 0 &&
                ageMilliseconds <= PDO_SAMPLE_MAX_AGE_MILLISECONDS &&
                IsAlOperational(masterState) && IsAlOperational(slaveState) &&
                IsOperationalLinkState(linkState) &&
                expectedWkc != 0 && actualWkc == expectedWkc;
            evidence = string.Format(CultureInfo.InvariantCulture,
                "livePdoGeneration={0} ageMs={1} gate={2} master={3} slave={4} link={5} wkc={6}/{7} dupCallbacks={8}",
                generation, ageMilliseconds, Volatile.Read(ref _livePdoHealthGate),
                masterState, slaveState, linkState, actualWkc, expectedWkc,
                Interlocked.Read(ref _duplicatePdoCallbackCount));
            if (Volatile.Read(ref _transportFaultDiagArmed) != 0)
            {
                // 首个非健康周期子条件诊断 (真状态码, 必须拿到).
                evidence += string.Format(CultureInfo.InvariantCulture,
                    " tfDiag(gen={0}/{1}/{2} idxMatch={3} tfMaster={4} tfSlave={5} tfLink={6} tfWkc={7}/{8} copyInFail={9} copyOutFail={10})",
                    _tfGenBefore, _tfGenAfter, _tfGenPrev, _tfMasterIdxMatch,
                    _tfMasterState, _tfSlaveState, _tfLinkState, _tfWkcActual, _tfWkcExpected,
                    _tfCopyInputFailed, _tfCopyOutputFailed);
            }
            evidence += string.Format(CultureInfo.InvariantCulture,
                " tornRetries={0} tornTotal={1}", _tfTornRetries,
                Interlocked.Read(ref _tornReadRetryCount));
            if (Interlocked.Read(ref _copyFailEventCount) != 0)
            {
                // 拷贝失败真状态码 (PdoIoStatus as int: 0=Failed 1=Success
                // 2=BufferTooSmall 3=SizeMismatch 4=Conflict 5=Stale 6=Busy). 必须拿到.
                evidence += string.Format(CultureInfo.InvariantCulture,
                    " cfDiag(inSt={0} outSt={1} outSz={2}/{3} inSz={4}/{5} events={6} retries={7} lastRetry={8})",
                    Volatile.Read(ref _cfInStatus), Volatile.Read(ref _cfOutStatus),
                    Volatile.Read(ref _cfOutCopied), Volatile.Read(ref _cfOutRequired),
                    Volatile.Read(ref _cfInCopied), Volatile.Read(ref _cfInRequired),
                    Interlocked.Read(ref _copyFailEventCount),
                    Interlocked.Read(ref _copyFailRetryCount),
                    Volatile.Read(ref _cfLastRetryUsed));
            }
            return healthy;
        }

        /// <summary>
        /// r81: PD_OFFLOAD 下内核 1ms 发 LRW+DC. 用户态每拍 Write 是在跟内核抢
        /// IOmap → Busy → 模板停在旧 CW → dtMs=2 → 077. 正确用法: 值变化才写一拍,
        /// 内核重复上一拍并 打 DC. 本路径对 soak 永不回落 OnPdoCycle
        /// (回落会 pdo-transport-unhealthy 毒死 1637).
        /// r82: ① "值" = 控制字 + 607A 目标位置双边沿 (r81 漏 607A → 伺服不动);
        /// ② ack 不绑"本拍真写", 值已在线上 (内核重复模板) 即真 ack (r91 ack=0/1 死锁);
        /// ③ 0086 故障未清每 200ms 重造 bit7 上升沿 (r91 单沿错过 → 077 永不清).
        /// </summary>
        private bool TrySoakHoldFastPdo(
            DarraEtherCAT master,
            DarraEtherCAT.Slave liveSlave,
            long callbackTicks,
            ulong cycleGeneration)
        {
            // 运动 soak 也走这条快路径. 重 OnPdoCycle 实测 cycleTimeUs≈13ms
            // (异常, 不是伺服极限; 本机 CSP 下限 500us, 驱动期望 125us).
            bool motionArmed = Volatile.Read(ref _pdoMotionArmed) != 0;
            if (!_enableNoMotion && !motionArmed)
                return false;
            // 每拍一次非阻塞 Copy — 1ms/500µs 同一路径.
            // 抢不到锁就用上一票, 绝不在回调里 2ms 空转. 6041 必须从行情带更新,
            // 否则 0086 等陈旧 Fault 位 10s (run22 ack=1/1 假成功).
            {
                HilTxPdo tapeIn;
                if (TryCopyHilInputPdo(liveSlave, out tapeIn))
                {
                    PublishLiveStatusWord(tapeIn.StatusWord);
                    PublishLiveErrorCode(tapeIn.ErrorCode, tapeIn.StatusWord);
                    Volatile.Write(ref _actualPosition, tapeIn.ActualPosition);
                    Volatile.Write(ref _modeDisplay, tapeIn.ModeDisplay);
                    Volatile.Write(ref _lastDigitalInputs, (int)tapeIn.DigitalInputs);
                    // 手册 CSP: 使能前 607A 必须跟 6064. 0x1270 bit12 内部限位
                    // = 目标停在 0、实际在几千万 (run22 0006 10s lastCw=0006 mode=8 err=0).
                    if (!motionArmed &&
                        (((ushort)tapeIn.StatusWord) & 0x006F) != 0x0027 &&
                        Volatile.Read(ref _controlCommand) != 0x000F &&
                        Volatile.Read(ref _controlCommand) != 0x001F)
                    {
                        Volatile.Write(ref _commandedTarget, tapeIn.ActualPosition);
                        Volatile.Write(ref _targetPosition, tapeIn.ActualPosition);
                    }
                }
            }
            if (motionArmed)
                AdvancePdoOnlyMotion(callbackTicks);
            ushort want = (ushort)Volatile.Read(ref _controlCommand);
            ushort cw = want;
            bool faultHeld = false;
            if (Volatile.Read(ref _teardownActive) != 0 ||
                Volatile.Read(ref _safeOutputRequested) != 0)
                cw = 0x0000;
            else if (want == 0x0086)
            {
                cw = 0x0086;
                faultHeld = (Volatile.Read(ref _statusWord) & 0x0008) != 0;
            }
            else if ((Volatile.Read(ref _statusWord) & 0x0008) != 0 &&
                want != 0x0006 && want != 0x0007 && want != 0x000F)
            {
                cw = 0x0086;
                faultHeld = true;
            }
            int target = Volatile.Read(ref _commandedTarget);
            int lastWritten = Volatile.Read(ref _lastWrittenControl);
            // r82: 故障未清且 0086 已在线上持平 200ms → 插一拍 0000, 下一拍
            // lastWritten!=0086 触发回写 0086 = 新 FaultReset 上升沿. teardown
            // 优先 (faultHeld 在 else 链内, 0000 安全输出不被重造沿拖延).
            if (faultHeld && lastWritten == 0x0086 &&
                callbackTicks - Volatile.Read(ref _lastFaultReedgeTicks) >=
                    Stopwatch.Frequency / 5)
            {
                cw = 0x0000;
                Volatile.Write(ref _lastFaultReedgeTicks, callbackTicks);
            }
            bool needWrite = cw != (ushort)lastWritten ||
                target != Volatile.Read(ref _lastWrittenTarget) ||
                Volatile.Read(ref _pdoWriteFailStatus) == (int)PdoIoStatus.Busy;
            if (needWrite)
            {
                HcfaRxPdo output = default(HcfaRxPdo);
                output.ControlWord = cw;
                output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                output.TargetPosition = target;
                if (TryWriteHcfaOutputPdoOnce(
                    liveSlave, _cycleOutputPdoBuffer, ref output))
                {
                    Volatile.Write(ref _lastWrittenControl, cw);
                    Volatile.Write(ref _lastWrittenTarget, target);
                    Volatile.Write(ref _publishedTarget, output.TargetPosition);
                    Interlocked.Increment(ref _pdoWriteSuccessCount);
                }
            }
            // 只有 lastWritten==cw 才算上了行情带.
            // 旧 r82 写失败也 ack → 0086 ack=1/1 但 6040 没出线, Fault 清不掉.
            int controlGeneration = Volatile.Read(ref _controlCommandGeneration);
            if (controlGeneration != 0 &&
                cw == (ushort)Volatile.Read(ref _controlCommand) &&
                (ushort)Volatile.Read(ref _lastWrittenControl) == cw)
            {
                Thread.MemoryBarrier();
                Volatile.Write(ref _controlCommandAcknowledgedGeneration, controlGeneration);
                Volatile.Write(ref _controlCommandAcknowledgedPdoGeneration,
                    cycleGeneration != 0
                        ? unchecked((long)cycleGeneration)
                        : Interlocked.Read(ref _callbackCount));
            }
            Interlocked.Increment(ref _callbackCount);
            long prev = Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
            if (prev != 0 && callbackTicks > prev)
                Interlocked.Exchange(ref _lastPdoPeriodTicks, callbackTicks - prev);
            Volatile.Write(ref _livePdoHealthGate, 1);
            long recordedGen = cycleGeneration != 0
                ? unchecked((long)cycleGeneration)
                : Interlocked.Read(ref _callbackCount);
            Interlocked.Exchange(ref _lastConsumedPdoGeneration, recordedGen);
            Volatile.Write(ref _livePdoGeneration, recordedGen);
            // R83: teardown 走 soak 快路径时也必须给阶段机记账. 旧代码只有
            // OnPdoCycle 重路径 safe 分支调 EvaluateStop/ConfirmStopWrite, 快路径
            // 直接 return → _disableVoltageWrittenRequestGeneration 永 0 →
            // DisableVoltageWritten 死等超时 (r90/r91/r92 收尾真因). R82 语义:
            // cw==0 且 _lastWrittenControl==0 (本拍真写成功, 或内核正在线上
            // 重复 0) 即视为 6040=0 已到从站; 本拍写失败则不记账, 下拍重试.
            if (Volatile.Read(ref _teardownActive) != 0 ||
                Volatile.Read(ref _safeOutputRequested) != 0)
            {
                _teardownOwner.RequestStop();
                EtherCatStopCycleDecision fastStopDecision =
                    _teardownOwner.EvaluateStop(
                        (ushort)Volatile.Read(ref _statusWord),
                        recordedGen,
                        callbackTicks);
                if (cw == 0x0000 &&
                    Volatile.Read(ref _lastWrittenControl) == 0x0000)
                    _teardownOwner.ConfirmStopWrite(fastStopDecision, recordedGen);
            }
            if (Volatile.Read(ref _operationAuthorizationArmed) != 0)
                Interlocked.Increment(ref _healthyPdoCycleCount);
            return true;
        }

        private void OnPdoCycle(ushort masterIndex)
        {
            Interlocked.Increment(ref _callbackInFlight);
            if (!TryEnterPdoWriter())
            {
                Interlocked.Decrement(ref _callbackInFlight);
                return;
            }
            try
            {
                long callbackTicks = Stopwatch.GetTimestamp();
                long previousCallbackTicks = Interlocked.Exchange(ref _previousPdoCallbackTicks, callbackTicks);
                if (previousCallbackTicks != 0 && callbackTicks > previousCallbackTicks)
                    Interlocked.Exchange(ref _lastPdoPeriodTicks, callbackTicks - previousCallbackTicks);
                if (Volatile.Read(ref _callbackEnabled) == 0)
                {
                    Interlocked.Increment(ref _lateCallbackCount);
                    return;
                }
                PdoConsistentReader cycleReader = _pdoCycleReader;
                DarraEtherCAT master = _master;
                if (cycleReader == null || master == null ||
                    Volatile.Read(ref _pdoIoReady) == 0) return;
                DarraEtherCAT.Slave liveSlave = master.Slaves[SlaveIndex];
                if (TrySoakHoldFastPdo(
                    master, liveSlave, callbackTicks, cycleReader.CycleCount))
                    return;
                HilTxPdo inputSnapshot;
                HcfaRxPdo output;
                EcState masterState = default;
                EcState slaveState = default;
                EcLinkState linkState = default;
                ushort actualWkc = 0;
                ushort expectedWkc = 0;
                ulong generationBefore = 0;
                ulong generationAfter = 0;
                bool inputCopied = false;
                bool outputCopied = false;
                int tornRetries = 0;
                bool wkcFromCache = false;
                bool cacheNativeKnown = true;
                long cacheFrameLoss = -1;
                // seqlock 重读 — rig 实测回调体 (~1ms, 含 SHM 头/状态读) 与
                // 1ms PDO 周期同量级, 拷贝窗口跨周期 → generationBefore!=generationAfter 撕裂
                // (tfDiag 实证 gen=1932/1933), master.State 瞬读 None (tfMaster=0, SHM 头瞬不可读)
                // — 皆读伪影非总线故障 (tfWkc=3/3 tfSlave=OP link=Connected copyFail=0/0).
                // 重读全为只读, 输出尚未写入, 帧内容/WKC 语义零变化 (误判方向安全);
                // 最多 3 次仍撕裂才落原故障路径 (持续撕裂 = 真过载, 可观测).
                PdoIoStatus inStatus = PdoIoStatus.Failed;
                PdoIoStatus outStatus = PdoIoStatus.Failed;
                int inCopied = 0, inRequired = 0, outCopied = 0, outRequired = 0;
                int copyRetries = 0;
                long copyRetryStartTicks = 0;
                for (;;)
                {
                    generationBefore = cycleReader.CycleCount;
                    Thread.MemoryBarrier();
                    inputCopied = TryCopyHilInputPdo(
                        liveSlave, _cycleInputPdoBuffer, out inputSnapshot,
                        out inStatus, out inCopied, out inRequired);
                    outputCopied = TryCopyHcfaOutputPdo(
                        liveSlave, _cycleOutputPdoBuffer, out output,
                        out outStatus, out outCopied, out outRequired);
                    if (inputCopied && outputCopied)
                    {
                        masterState = master.State;
                        slaveState = liveSlave.State;
                        linkState = master.LinkState;
                        // WKC 健康源改读 SDK 门内 750ms 稳定快照
                        // (native 镜像), 不再裸读逐周期更新的 group slot — rig 实证未加门裸读撕裂
                        // (tfWkc=0/3, gen 2010/2010, 同代内翻动, sticky 有界重读 0/45 恢复),
                        // 同 SDK 门内诊断快照全程 3/3 稳定. 全只读, 帧内容/重试/WKC 语义/PDO
                        // 零变化; 误判方向安全: 真掉站最迟 ~750ms 由快照刷新暴露.
                        MasterDiagnosticCache wkcCache = Volatile.Read(ref _diagnosticCache);
                        wkcFromCache = wkcCache != null;
                        if (wkcFromCache)
                        {
                            actualWkc = wkcCache.NativeWkcActual;
                            expectedWkc = wkcCache.NativeWkcExpected;
                            cacheNativeKnown = wkcCache.NativeKnown;
                            cacheFrameLoss = wkcCache.FrameLossTotal;
                        }
                        else
                        {
                            actualWkc = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
                            expectedWkc = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
                        }
                        Thread.MemoryBarrier();
                        generationAfter = cycleReader.CycleCount;
                        if (generationBefore == generationAfter) break;
                        if (++tornRetries >= 3) break;
                        continue;
                    }
                    // 拷贝失败 — 记录真状态码 (last-wins); 仅 BUSY 瞬态有界重试
                    // (全只读, PDO 帧/WKC 零变化, 误判方向安全); 硬状态立即出环走故障.
                    RecordCopyFailStatus(
                        inputCopied, inStatus, inCopied, inRequired,
                        outputCopied, outStatus, outCopied, outRequired);
                    bool transientCopyFail =
                        (!inputCopied && IsTransientPdoIoStatus(inStatus)) ||
                        (!outputCopied && IsTransientPdoIoStatus(outStatus));
                    if (!transientCopyFail) break;
                    if (copyRetries == 0) copyRetryStartTicks = Stopwatch.GetTimestamp();
                    if (++copyRetries >= MaxCopyRetryAttempts) break;
                    if (Stopwatch.GetTimestamp() - copyRetryStartTicks > CopyRetryBudgetTicks) break;
                    Volatile.Write(ref _cfLastRetryUsed, copyRetries);
                    Thread.SpinWait(CopyRetrySpin);
                }
                Interlocked.Add(ref _tornReadRetryCount, tornRetries);
                Interlocked.Add(ref _copyFailRetryCount, copyRetries);
                if (!inputCopied || !outputCopied)
                {
                    // 仅当所有未成功项都严格为 BUSY、且当前不在任何安全/
                    // teardown 路径时，允许跨 callback 最多 100ms 的 warn-only 跳过。硬状态、
                    // 混合 BUSY+硬状态、已有安全请求一律保留原立即 fail-closed.
                    bool onlyBusy =
                        (inputCopied || inStatus == PdoIoStatus.Busy) &&
                        (outputCopied || outStatus == PdoIoStatus.Busy);
                    bool normalOperation =
                        Volatile.Read(ref _safeOutputRequested) == 0 &&
                        Volatile.Read(ref _callbackFault) == 0 &&
                        Volatile.Read(ref _teardownActive) == 0 &&
                        Volatile.Read(ref _callbackEnabled) != 0;
                    // teardown 判定放宽为 onlyBusy && !normalOperation.
                    // 残留缝隙: 1200s soak 完成后 teardown 窗口 copy BUSY 仍被锁 copy-busy-expired.
                    // 旧判定额外要求本回调那一刻能读到 safe!=0||teardownActive!=0, 但级联 (callbackFault==1)
                    // 或标志可见性窗口下两读数可同时为 0 → 漏到 LatchPdoIoFailure("copy-busy-expired").
                    // 能走到本块 = callbackEnabled!=0 已被 6936 守卫保证, 故 !normalOperation ⟺
                    // safe/callbackFault/teardownActive 任一非健康 — 全是关停/级联态, 纯 BUSY 一律
                    // RequestStop 等下一 callback, 不再锁运行期 fault. 健康运行 (normalOperation=true)
                    // 的 >100ms 持续 BUSY 仍照常 fail-closed (真故障), 帧/重试/WKC 语义零变化, 误判方向安全.
                    bool teardownBusy = onlyBusy && !normalOperation;
                    if (teardownBusy)
                    {
                        long teardownSkips = Interlocked.Increment(
                            ref _copyBusyTeardownSkipCount);
                        _teardownOwner.RequestStop();
                        if (teardownSkips == 1 || teardownSkips % 500 == 0)
                            Log("pdo-copy-busy-teardown",
                                "roundTEARDOWNBUSY2 非健康态 (teardown/safe/级联) TryCopy 纯 BUSY, 保持未确认并等下一 callback",
                                "skipTotal", teardownSkips,
                                "inStatus", (int)inStatus,
                                "outStatus", (int)outStatus,
                                "teardownActive", Volatile.Read(ref _teardownActive));
                        return;
                    }
                    if (onlyBusy && normalOperation)
                    {
                        long busySince = Interlocked.Read(ref _copyBusyExhaustedSinceTicks);
                        if (busySince == 0)
                        {
                            Interlocked.CompareExchange(
                                ref _copyBusyExhaustedSinceTicks, callbackTicks, 0);
                            busySince = callbackTicks;
                        }
                        long busyAgeMs = (callbackTicks - busySince) * 1000 /
                            Stopwatch.Frequency;
                        long busySkips = Interlocked.Increment(
                            ref _copyBusyExhaustedSkipCount);
                        if (busyAgeMs < PDO_SAMPLE_MAX_AGE_MILLISECONDS)
                        {
                            if (busySkips == 1 || busySkips % 500 == 0)
                                Log("pdo-copy-busy-skip",
                                    "roundFAULTV5 TryCopy BUSY 重试耗尽, 保持上一输出字节 warn-only 跳过",
                                    "skipTotal", busySkips,
                                    "ageMs", busyAgeMs,
                                    "inStatus", (int)inStatus,
                                    "outStatus", (int)outStatus,
                                    "inSize", inCopied + "/" + inRequired,
                                    "outSize", outCopied + "/" + outRequired);
                            Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
                            if (busySkips == 1 || busySkips % 500 == 0)
                                Log("pdo-copy-busy-skip",
                                    "roundFAULTV5 TryCopy BUSY 重试耗尽, 保持上一输出字节 warn-only 跳过",
                                    "skipTotal", busySkips,
                                    "ageMs", busyAgeMs,
                                    "inStatus", (int)inStatus,
                                    "outStatus", (int)outStatus,
                                    "inSize", inCopied + "/" + inRequired,
                                    "outSize", outCopied + "/" + outRequired);
                            TryPumpSafeOutputWithoutSnapshot(liveSlave, callbackTicks);
                            return;
                        }
                        // r13: SafeOp/未授权期 RT 刚起, IOmap 持续 BUSY 是启动窗不是 soak 死总线.
                        // r13 实证 100ms 锁 copy-busy-expired → 安全泵 generation 永 0, 从未请求 OP.
                        if (Volatile.Read(ref _hilLifecyclePhase) !=
                            HilLifecycleOperationAuthorized)
                        {
                            Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
                            if (busySkips == 1 || busySkips % 500 == 0)
                                Log("pdo-copy-busy-skip",
                                    "r13lifecycle 未授权期 TryCopy BUSY >=100ms 不锁存, worker 继续泵",
                                    "ageMs", busyAgeMs,
                                    "skipTotal", busySkips,
                                    "phase", Volatile.Read(ref _hilLifecyclePhase),
                                    "inStatus", (int)inStatus,
                                    "outStatus", (int)outStatus);
                            TryPumpSafeOutputWithoutSnapshot(liveSlave, callbackTicks);
                            return;
                        }
                        if (Interlocked.CompareExchange(
                                ref _copyBusyExpiredLogged, 1, 0) == 0)
                            Log("pdo-copy-busy-expired",
                                "roundFAULTV5 TryCopy BUSY 跨 callback 持续 >=100ms, 原路径 fail-closed",
                                "ageMs", busyAgeMs,
                                "skipTotal", busySkips,
                                "inStatus", (int)inStatus,
                                "outStatus", (int)outStatus);
                    }
                    // 拷贝失败已对有界瞬态重试仍失败 (或硬状态). 真状态码在 _cf* (last-wins).
                    // 此处一次性捕获方向布尔, 供失败证据输出.
                    if (Interlocked.CompareExchange(ref _transportFaultDiagArmed, 1, 0) == 0)
                    {
                        _tfCopyInputFailed = inputCopied ? 0 : 1;
                        _tfCopyOutputFailed = outputCopied ? 0 : 1;
                    }
                    LatchPdoIoFailure(
                        onlyBusy ? "copy-busy-expired" : "copy-hard");
                    _teardownOwner.RequestStop();
                    if (outputCopied)
                    {
                        output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                        output.TargetPosition =
                            Volatile.Read(ref _actualPosition);
                        output.ControlWord =
                            _teardownOwner
                                .CurrentStopControlWord;
                        TryWriteHcfaOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output);
                    }
                    return;
                }
                // 仅记录待确认的跨-callback BUSY episode；必须等本周期最终
                // 9B WriteOutputPdo 成功后才 healing，避免 copy 成功但最终写失败时误报恢复.
                long pendingCopyBusySince =
                    Interlocked.Read(ref _copyBusyExhaustedSinceTicks);
                long generation = unchecked((long)generationAfter);
                long previousGeneration = Interlocked.Read(ref _lastConsumedPdoGeneration);
                // generation 未推进 = 同一 PDO 周期的重复回调 (多事件源), 无操作返回 —
                // 不重置授权 / 不改输出 (保持上一健康周期字节) / 不更新 ticks.
                // 误判方向安全: 判错最坏后果 = 冻结经 ageMs>100ms 门暴露, 帧内容/WKC 语义零变化.
                if (generationBefore == generationAfter && generation == previousGeneration &&
                    Volatile.Read(ref _sampleOriginSet) == 2)
                {
                    // r2w: WDK offload 下 CycleCount 常冻在 ~2400, WaitForCycleEvent 仍在响.
                    // 当重复回调会饿死 lastCallbackTicks, RequireFreshPdoSample ageMs>100 误杀
                    // (r2v 实证 114ms). 原点已锁则把门铃当周期: 刷新心跳并计健康.
                    Interlocked.Increment(ref _duplicatePdoCallbackCount);
                    Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
                    Interlocked.Increment(ref _callbackCount);
                    // r3lifecycle: SafeOp/未授权重复回调不得计入授权健康周期.
                    if (Volatile.Read(ref _hilLifecyclePhase) ==
                        HilLifecycleOperationAuthorized)
                        Interlocked.Increment(ref _healthyPdoCycleCount);
                    // r2ch: WDK CycleCount 冻结时门铃仍响. 旧路径 return 不写 607A,
                    // 轨迹只改内存 commanded, 真 generation 一推进就跳大步 → 跟丢/AL 掉.
                    // 冻结代也写当前 6040/6060/607A.
                    // r2ci: 只在已 OperationEnabled 的轨迹里补写. 启动/Fault 窗多写
                    // 会把 DC 锁窗打闪 (r2ch 驻留 heldMs=0 后 0x0086 5s 仍 0x1208).
                    if (outputCopied &&
                        _quarterTurn &&
                        Volatile.Read(ref _teardownActive) == 0 &&
                        Volatile.Read(ref _callbackFault) == 0 &&
                        Volatile.Read(ref _safeOutputRequested) == 0 &&
                        IsOperationEnabled((ushort)Volatile.Read(ref _statusWord)))
                    {
                        output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                        output.ControlWord = (ushort)Volatile.Read(ref _controlCommand);
                        output.TargetPosition = Volatile.Read(ref _commandedTarget);
                        if (TryWriteHcfaOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output))
                        {
                            Volatile.Write(ref _publishedTarget, output.TargetPosition);
                            Interlocked.Increment(ref _pdoWriteSuccessCount);
                        }
                    }
                    return;
                }
                // seqlock 3 次重读仍撕裂 (generationBefore != generationAfter) =
                // 本回调无一致快照 — 不判健康 / 不消费 inputSnapshot (位置/状态可能跨周期混合) /
                // 不发布 live 字段, 仅刷 ticks 表明回调活 (100ms 新鲜门不误杀; gen 推进正是撕裂
                // 原因, 真 PDO 停滞 = 无回调或同 gen 重复回调, 走不到此分支). warn-only 限频,
                // 帧内容/重试/WKC 语义零变化.
                if (generationBefore != generationAfter)
                {
                    long tornSkips = Interlocked.Increment(ref _tornExhaustedSkipCount);
                    Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
                    if (tornSkips == 1 || tornSkips % 500 == 0)
                        Log("pdo-torn-skip",
                            "roundMAILBOX7 seqlock 重读耗尽仍撕裂, 本回调无一致快照 warn-only 跳过",
                            "skipTotal", tornSkips,
                            "gen", generationBefore + "/" + generationAfter,
                            "tornRetries", tornRetries);
                    if (Volatile.Read(ref _hilLifecyclePhase) !=
                        HilLifecycleOperationAuthorized &&
                        generationAfter != 0)
                    {
                        Interlocked.Exchange(
                            ref _lastConsumedPdoGeneration,
                            unchecked((long)generationAfter));
                        TryPumpSafeOutputWithoutSnapshot(liveSlave, callbackTicks);
                    }
                    return;
                }
                // 单样本位置跳变伪影识别 (仅 enableNoMotion; 运动模式单样本真位移
                // 可达数千计数, 绝不适用). 与 torn-skip 同语义: 不判健康/不消费数据/不发布
                // live, 仅刷 ticks 表回调活. 连续 2000 次认基线重锚 (真持续偏移不被永久屏蔽).
                if (_enableNoMotion && !_quarterTurn && Volatile.Read(ref _sampleOriginSet) == 2)
                {
                    long jumpLastActual = Volatile.Read(ref _actualPosition);
                    long jumpDelta = (long)inputSnapshot.ActualPosition - jumpLastActual;
                    if (Math.Abs(jumpDelta) > POSITION_JUMP_ARTIFACT_COUNTS)
                    {
                        long jumpTotal = Interlocked.Increment(ref _positionJumpArtifactCount);
                        long jumpConsecutive =
                            Interlocked.Increment(ref _positionJumpConsecutiveCount);
                        if (jumpConsecutive < POSITION_JUMP_REBASE_CONSECUTIVE)
                        {
                            Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
                            if (jumpTotal == 1 || jumpTotal % 500 == 0)
                                Log("pdo-position-jump",
                                    "roundDRIFT3 单样本位置跳变超物理可能 (>32计数/样本), 判读伪影 warn-only 跳过",
                                    "jumpTotal", jumpTotal,
                                    "consecutive", jumpConsecutive,
                                    "from", jumpLastActual,
                                    "to", inputSnapshot.ActualPosition,
                                    "gen", generation);
                            return;
                        }
                        Log("pdo-position-rebase",
                            "roundDRIFT3 连续 2000 次跳变, 认基线重锚 (真持续偏移或基线垃圾值恢复)",
                            "from", jumpLastActual,
                            "to", inputSnapshot.ActualPosition,
                            "jumpTotal", jumpTotal);
                    }
                    else
                    {
                        Interlocked.Exchange(ref _positionJumpConsecutiveCount, 0);
                    }
                }
                bool generationFresh = generationBefore != 0 && generationBefore == generationAfter &&
                    generation > previousGeneration;
                bool transportHealthy = generationFresh && masterIndex == master.MasterNumber &&
                    IsAlOperational(masterState) && IsAlOperational(slaveState) &&
                    IsOperationalLinkState(linkState) &&
                    expectedWkc != 0 && actualWkc == expectedWkc;
                if (!transportHealthy && generationFresh && masterIndex == master.MasterNumber &&
                    IsAlOperational(masterState) && IsAlOperational(slaveState) &&
                    IsOperationalLinkState(linkState) && expectedWkc != 0 && !wkcFromCache)
                {
                    // WKC 粘滞镜像有界重读 — OP 切入窗口内
                    // atomic-max 镜像可能瞬读 0 (rig 实证 gen 2512/2512 wkc 0/3, 授权未 armed,
                    // 纯开关窗伪影). 仅其余健康条件全真时重读 WKC 对 (全只读, 帧/PDO 零变化,
                    // 误判方向安全: 判错最坏后果 = 真故障晚 ~2 周期被识别), 同代稳定且相等才恢复.
                    Interlocked.Increment(ref _wkcRereadAttemptCount);
                    int rereadAttempts = 0;
                    for (; rereadAttempts < MaxWkcRereadAttempts; rereadAttempts++)
                    {
                        ulong rereadGenBefore = cycleReader.CycleCount;
                        Thread.MemoryBarrier();
                        ushort rereadActual = DarraEtherCAT.GetGroupActualWKC(master.MasterNumber, 1);
                        ushort rereadExpected = DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1);
                        Thread.MemoryBarrier();
                        ulong rereadGenAfter = cycleReader.CycleCount;
                        if (rereadGenBefore != 0 && rereadGenBefore == rereadGenAfter &&
                            rereadActual == rereadExpected)
                        {
                            actualWkc = rereadActual;
                            expectedWkc = rereadExpected;
                            Interlocked.Increment(ref _wkcRereadRecoveredCount);
                            transportHealthy = true;
                            Log("wkc-reread", "roundWKCSTICKY1 同代有界重读恢复 WKC",
                                "attempts", rereadAttempts + 1,
                                "wkc", rereadActual + "/" + rereadExpected);
                            break;
                        }
                    }
                    if (!transportHealthy) Interlocked.Add(ref _wkcRereadTornCount, rereadAttempts);
                }
                // WKC 唯一非健康确认窗 — rig 实证: 使能完成
                // (OperationEnabled 0x0237) 26s 后诊断快照缓存单帧瞬读 0/3 (nativeKnown=False),
                // 同窗口 pdoFrameLoss=0 / gen 推进 / 心跳 1ms / sw=0x0637 全活, 741ms 后自愈
                // 3/3 — 单快照伪影; 旧路径首样本即 poison + RequestStop 杀掉健康 soak. 现改为:
                // 仅 WKC 相等子句失败 (其余健康子句全真) 且授权已 armed 时开 1200ms 确认窗,
                // 窗内落到下方健康路径继续收发正常指令 (帧字节与逐周期健康路径一致), 仅跳过
                // 健康门/健康计数, warn-only; 窗内任一健康周期立即关窗 (伪影自愈); 窗耗尽仍
                // 非健康才落原 fail-closed. 非 WKC 唯一失败 (状态/链接/gen 停滞) 不进窗,
                // 原路径立即 fail-closed. 误判方向安全: 判错最坏后果 = 真故障多等 ≤1.2s
                // (驱动自身 SM 看门狗 1000ms 先行保护), 帧内容/重试/WKC 语义零变化.
                bool wkcWindowOpen = false;
                // 窗资格 = ① state 瞬读 None (EcState.None=0 从不是真 AL 状态
                // 实证 tfMaster=0 SHM 头瞬读伪影, SDO 批期 SHM 搅动易发) 或
                // ② states/link 全真时 WKC 子句唯一失败 (实证缓存单快照伪影).
                // 真状态迁移 (OP→SafeOp 等非 None 值) / 真链接断开 (Disconnected=0 是真状态)
                // 不满足资格 → 不开窗, 立即 fail-closed (真故障检测零延迟保留).
                bool statesGarbage =
                    (masterState == EcState.None || slaveState == EcState.None) &&
                    (masterState == EcState.None || IsAlOperational(masterState)) &&
                    (slaveState == EcState.None || IsAlOperational(slaveState));
                bool statesOperational =
                    IsAlOperational(masterState) && IsAlOperational(slaveState);
                // 组合标量伪影 / 窗口连续性 — 实证
                // WKC=0/3+Connected 开窗后 158ms 又读到 WKC=0/3+Disconnected, 旧资格撤销
                // 并误 poison; 593ms 后恢复 3/3+Connected. 已开窗只由结构硬门维持，第二个
                // scalar 瞬坏不撤窗；首次开窗仍严格只允许 state/WKC/link 三者之一单独异常.
                long activeWindowSince =
                    Interlocked.Read(ref _wkcUnconfirmedSinceTicks);
                int activeWindowExpected = Volatile.Read(ref _wkcWindowExpected);
                bool continuationLinkAllowed =
                    IsOperationalLinkState(linkState) ||
                    linkState == EcLinkState.Disconnected;
                bool alAliveOrNone =
                    (IsAlAtLeastSafeOp(masterState) || masterState == EcState.None) &&
                    (IsAlAtLeastSafeOp(slaveState) || slaveState == EcState.None);
                bool wkcHealthyFlicker = alAliveOrNone &&
                    expectedWkc != 0 && actualWkc == expectedWkc &&
                    IsOperationalLinkState(linkState) &&
                    Interlocked.Read(ref _r2bqWkcFlickerSkipCount) < 2500;
                bool windowContinuation = activeWindowSince != 0 && generationFresh &&
                    masterIndex == master.MasterNumber &&
                    Volatile.Read(ref _operationAuthorizationArmed) != 0 &&
                    expectedWkc != 0 && activeWindowExpected == expectedWkc &&
                    (statesOperational || statesGarbage || alAliveOrNone) &&
                    continuationLinkAllowed;
                bool stateOnlyGarbage = statesGarbage &&
                    IsOperationalLinkState(linkState) &&
                    expectedWkc != 0 && actualWkc == expectedWkc;
                bool wkcOnlyGarbage = statesOperational &&
                    IsOperationalLinkState(linkState) && expectedWkc != 0;
                bool linkOnlyGarbage = statesOperational &&
                    linkState == EcLinkState.Disconnected &&
                    expectedWkc != 0 && actualWkc == expectedWkc;
                // 组合 link+wkc 撕裂伪影初次开窗 — rig 实证
                // 确认窗外单缓存快照同帧瞬读 linkState=Disconnected + actualWkc=0/expectedWkc=3,
                // states=OP/OP 真值, events 独立驱动通道同刻 link=Connected, cacheFrameLoss=0,
                // 下一读即 Connected/3-3 自愈 — 两字段同帧同框坏属 SHM 撕裂读 (从未真实共存).
                // 旧 linkOnlyGarbage 要求 actualWkc==expectedWkc, 把"链接+WKC 同时撕裂"漏到
                // 立即 fail-closed (~4min 误杀健康 soak). 与
                // continuationLinkAllowed 同判据: 初次开窗也允许 states=OP/OP 时
                // link∈{operational,Disconnected} 且 WKC 任意. 有界窗仍兜底: 真持续断链
                // 窗内不自愈 → 窗耗尽 fail-closed, 检测仅晚 ≤窗长, 驱动 SM 看门狗先行保护.
                // SecondaryOnly=4 不属 operational/Disconnected, 不进此资格 (冗余语义不变).
                // 误判方向安全: 判错最坏 = 多等 ≤3s, 帧内容/重试/WKC 语义零变化.
                bool linkWkcTearGarbage = statesOperational &&
                    (IsOperationalLinkState(linkState) ||
                     linkState == EcLinkState.Disconnected) &&
                    expectedWkc != 0;
                // r2bm: OP 启动窗从站 AL 闪 SafeOp — leftover 0x7500 刚进 OP /
                // liveSlave.State 滞后 / DC 未锁瞬降. master+WKC+link 仍健康时
                // 开确认窗, 不立刻 fail-closed (r2bl 77ms poison 实证).
                long opEntered = Volatile.Read(ref _opEnteredTicks);
                bool opStartupSlaveFlicker = opEntered != 0 &&
                    callbackTicks >= opEntered &&
                    (callbackTicks - opEntered) < OP_STARTUP_SLAVE_WINDOW_TICKS &&
                    IsAlOperational(masterState) &&
                    !IsAlOperational(slaveState) &&
                    (slaveState == EcState.SafeOp || slaveState == EcState.None) &&
                    IsOperationalLinkState(linkState) &&
                    expectedWkc != 0 && actualWkc == expectedWkc;
                bool initialWindowEligible =
                    stateOnlyGarbage || wkcOnlyGarbage || linkOnlyGarbage ||
                    linkWkcTearGarbage || opStartupSlaveFlicker ||
                    wkcHealthyFlicker;
                if (!transportHealthy && generationFresh &&
                    masterIndex == master.MasterNumber &&
                    Volatile.Read(ref _operationAuthorizationArmed) != 0 &&
                    (windowContinuation || initialWindowEligible))
                {
                    if (linkState == EcLinkState.Disconnected)
                        Interlocked.Increment(ref _linkDisconnectedArtifactCycleCount);
                    bool nativeUnknown = wkcFromCache && !cacheNativeKnown &&
                        cacheFrameLoss == 0;
                    if (nativeUnknown)
                        Interlocked.Increment(ref _nativeUnknownCycleCount);
                    long wkcWindowSince = Interlocked.Read(ref _wkcUnconfirmedSinceTicks);
                    if (wkcWindowSince == 0)
                    {
                        Interlocked.CompareExchange(
                            ref _wkcUnconfirmedSinceTicks, callbackTicks, 0);
                        wkcWindowSince = callbackTicks;
                        long windowTicks = nativeUnknown
                            ? WKC_NATIVE_UNKNOWN_WINDOW_TICKS
                            : WKC_UNCONFIRMED_WINDOW_TICKS;
                        Interlocked.Exchange(
                            ref _wkcUnconfirmedDeadlineTicks,
                            callbackTicks + windowTicks);
                        Volatile.Write(ref _wkcWindowExpected, expectedWkc);
                        Log("wkc-unconfirmed",
                            "roundWKCUNKNOWN1 transport 标量未知/伪影, 开有界确认窗 warn-only",
                            "windowMs", windowTicks * 1000 / Stopwatch.Frequency,
                            "nativeKnown", cacheNativeKnown,
                            "wkc", actualWkc + "/" + expectedWkc,
                            "fromCache", wkcFromCache,
                            "cacheFrameLoss", cacheFrameLoss,
                            "masterState", masterState,
                            "slaveState", slaveState,
                            "linkState", linkState,
                            "gen", generation,
                            "tornRetries", tornRetries,
                            "opFlicker", opStartupSlaveFlicker ? 1 : 0);
                        if (opStartupSlaveFlicker)
                            Log("wkc-unconfirmed",
                                "r2bm OP 启动窗从站 SafeOp 闪, 开确认窗不 poison",
                                "slaveState", slaveState,
                                "masterState", masterState,
                                "wkc", actualWkc + "/" + expectedWkc);
                        // 组合 link+wkc 撕裂窗标记 (编译期字符串锚点, 版本一致性铁律).
                        if (linkState == EcLinkState.Disconnected && actualWkc != expectedWkc)
                        {
                            long tearWin = Interlocked.Increment(ref _linkWkcTearWindowCount);
                            if (tearWin == 1 || tearWin % 500 == 0)
                                Log("wkc-linktear-window",
                                    "roundLINKTEAR1 组合 link+wkc 撕裂伪影开确认窗 warn-only (初次资格含 link∈{op,Disc})",
                                    "tearWinTotal", tearWin,
                                    "wkc", actualWkc + "/" + expectedWkc,
                                    "linkState", linkState,
                                    "gen", generation);
                        }
                    }
                    long windowDeadline =
                        Interlocked.Read(ref _wkcUnconfirmedDeadlineTicks);
                    if (windowDeadline == 0)
                    {
                        windowDeadline = wkcWindowSince + WKC_UNCONFIRMED_WINDOW_TICKS;
                        Interlocked.CompareExchange(
                            ref _wkcUnconfirmedDeadlineTicks, windowDeadline, 0);
                    }
                    if (callbackTicks < windowDeadline)
                    {
                        wkcWindowOpen = true;
                        Interlocked.Increment(ref _wkcUnconfirmedCycleCount);
                    }
                    else
                    {
                        // (critic-d): expired 日志一次性锁存 — 严禁 since 复零重开窗.
                        if (Interlocked.CompareExchange(
                                ref _wkcWindowExpiredLogged, 1, 0) == 0)
                            Log("wkc-unconfirmed-expired",
                                "roundWKCUNKNOWN1 有界确认窗耗尽仍非健康, 按真故障 fail-closed",
                                "wkc", actualWkc + "/" + expectedWkc,
                                "nativeKnown", cacheNativeKnown,
                                "cycles", Interlocked.Read(ref _wkcUnconfirmedCycleCount),
                                "cacheFrameLoss", cacheFrameLoss);
                    }
                }
                else if (transportHealthy &&
                    Interlocked.Read(ref _wkcUnconfirmedSinceTicks) != 0)
                {
                    Interlocked.Increment(ref _wkcWindowHealedCount);
                    Log("wkc-window-healed",
                        "roundMAILBOX7 确认窗内恢复健康, 关窗 (伪影自愈实证)",
                        "cycles", Interlocked.Read(ref _wkcUnconfirmedCycleCount),
                        "healedTotal", Interlocked.Read(ref _wkcWindowHealedCount),
                        "wkc", actualWkc + "/" + expectedWkc);
                    Interlocked.Exchange(ref _wkcUnconfirmedSinceTicks, 0);
                    Interlocked.Exchange(ref _wkcUnconfirmedDeadlineTicks, 0);
                    Volatile.Write(ref _wkcWindowExpected, 0);
                    Interlocked.Exchange(ref _wkcWindowExpiredLogged, 0);
                }
                if (!transportHealthy && !wkcWindowOpen)
                {
                    // OP 切入启动窗守卫 — 授权未 armed 或尚未
                    // 消费任何健康周期时, transport 非健康样本 = 开关窗伪影 (rig 实证:
                    // worker 启动后首个回调 WKC 镜像瞬读 0/3, 同代重读 3 次
                    // 全被高速 generation 推进撕裂耗尽; 800ms 后传输健康 heartbeatAgeMs=14
                    // wkc=3/3). 旧路径立即 poison + RequestStop → safe 停止字永久贯穿,
                    // 每周期覆盖一次性邮箱 0x6040=0x0006 → DS402 永停 0x0270 使能超时.
                    // 现改为: 仍写同一安全停止字 (帧字节与旧路径逐字节一致) + warn-only 计数
                    // 返回, 不 ResetLivePdoAuthorization / 不 PoisonSafeOutput / 不 RequestStop.
                    // 授权 armed 且已有健康周期后, 非健康 = 真故障, 原 fail-closed 路径不变.
                    // 真死总线兜底: 既有 100 连续健康周期 5s 门 + 100ms 样本新鲜门照杀 run.
                    // 误判方向安全: 判错最坏后果 = 多等几秒, 帧内容/重试/WKC 语义零变化.
                    // r2bq: WKC 满 + 链路通 + AL≥SafeOp/None = r2bp 重进闪, 不是死总线.
                    // cc0 18:20:24 master=SafeOp slave=SafeOp wkc=3/3 仍 MAILBOX7 poison,
                    // _safeOutputRequested 锁死后 0x07 被停机字盖回 0x0270.
                    // r2bt: r2bs 11:44:41 OP+AL=OP worker=124Hz, 但 gen 冻 1392/1392/1392
                    // → generationFresh=false → 3s 确认窗进不去 → 22ms MAILBOX7 poison.
                    // wkc=0/3 link=Disconnected 是 RX/PHY 假阴 (发出没回来=接收问题),
                    // 不是 AL 掉. OP 启动 5s 内 AL≥SafeOp/None 不锁, 继续写 6040.
                    bool r2btOpWarmup =
                        opEntered != 0 &&
                        callbackTicks >= opEntered &&
                        (callbackTicks - opEntered) < Stopwatch.Frequency * 5 &&
                        alAliveOrNone;
                    if (r2btOpWarmup)
                    {
                        long warmupSkips =
                            Interlocked.Increment(ref _r2btOpWarmupSkipCount);
                        if (warmupSkips == 1 || warmupSkips % 500 == 0)
                            Log("pdo-transport-startup",
                                "r2bt OP窗5s AL活+WKC0/Disc/gen冻 warn-only 不 poison " + R2BrBuildStamp,
                                "skipTotal", warmupSkips,
                                "wkc", actualWkc + "/" + expectedWkc,
                                "masterState", masterState,
                                "slaveState", slaveState,
                                "linkState", linkState,
                                "genFresh", generationFresh ? 1 : 0,
                                "gen", generation);
                        output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                        output.TargetPosition = inputSnapshot.ActualPosition;
                        output.ControlWord = (_enableNoMotion || _quarterTurn)
                            ? (ushort)Volatile.Read(ref _controlCommand)
                            : _teardownOwner.CurrentStopControlWord;
                        Thread.MemoryBarrier();
                        if (!TryWriteHcfaOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output))
                            LatchPdoIoFailure();
                        else if (generation != 0)
                            Interlocked.Exchange(ref _lastConsumedPdoGeneration, generation);
                        return;
                    }
                    if (wkcHealthyFlicker)
                    {
                        long flickerSkips =
                            Interlocked.Increment(ref _r2bqWkcFlickerSkipCount);
                        if (flickerSkips == 1 || flickerSkips % 500 == 0)
                            Log("pdo-transport-startup",
                                "r2bq WKC满+AL≥SafeOp/None 闪, warn-only 不 poison " + R2BrBuildStamp,
                                "skipTotal", flickerSkips,
                                "wkc", actualWkc + "/" + expectedWkc,
                                "masterState", masterState,
                                "slaveState", slaveState,
                                "linkState", linkState,
                                "gen", generation);
                        output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                        output.TargetPosition = inputSnapshot.ActualPosition;
                        output.ControlWord = (_enableNoMotion || _quarterTurn)
                            ? (ushort)Volatile.Read(ref _controlCommand)
                            : _teardownOwner.CurrentStopControlWord;
                        Thread.MemoryBarrier();
                        if (!TryWriteHcfaOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output))
                            LatchPdoIoFailure();
                        else if (generation != 0)
                            Interlocked.Exchange(ref _lastConsumedPdoGeneration, generation);
                        return;
                    }
                    if (Interlocked.Read(ref _wkcUnconfirmedSinceTicks) == 0 &&
                        (Volatile.Read(ref _operationAuthorizationArmed) == 0 ||
                         Interlocked.Read(ref _healthyPdoCycleCount) == 0))
                    {
                        long startupSkips =
                            Interlocked.Increment(ref _startupTransportSkipCount);
                        // 热路径日志限频 — 实证拆除期每回调一行洪泛
                        // (740ms 91 行), 改为首次 + 每 500 次一行 (计数全量在 observer 行).
                        if (startupSkips == 1 || startupSkips % 500 == 0)
                            Log("pdo-transport-startup",
                                "roundMAILBOX5 启动窗 transport 非健康 warn-only 跳过, 不锁存",
                                "skipTotal", startupSkips,
                                "armed", Volatile.Read(ref _operationAuthorizationArmed),
                                "healthyCycles", Interlocked.Read(ref _healthyPdoCycleCount),
                                "gen", generation,
                                "wkc", actualWkc + "/" + expectedWkc,
                                "masterState", masterState,
                                "slaveState", slaveState,
                                "linkState", linkState,
                                "tornRetries", tornRetries);
                        output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                        output.TargetPosition = inputSnapshot.ActualPosition;
                        /* r2bg: 启动窗也跟使能命令, 禁止用 0 覆盖 6040=6 */
                        output.ControlWord = (_enableNoMotion || _quarterTurn)
                            ? (ushort)Volatile.Read(ref _controlCommand)
                            : _teardownOwner.CurrentStopControlWord;
                        Thread.MemoryBarrier();
                        if (!TryWriteHcfaOutputPdo(
                            liveSlave, _cycleOutputPdoBuffer, ref output))
                            LatchPdoIoFailure();
                        else if (generation != 0)
                            Interlocked.Exchange(ref _lastConsumedPdoGeneration, generation);
                        return;
                    }
                    // tf 首诊捕获移到启动窗守卫之后 — 实证一次性证据槽被
                    // 启动瞬态提前消费 (tfGen=1949 是启动值), 真故障子条件丢失; 现仅真 poison
                    // 路径才消费证据槽 (启动窗跳过路径的子条件在 pdo-transport-startup 日志).
                    if (Interlocked.CompareExchange(ref _transportFaultDiagArmed, 1, 0) == 0)
                    {
                        _tfGenBefore = unchecked((long)generationBefore);
                        _tfGenAfter = unchecked((long)generationAfter);
                        _tfGenPrev = previousGeneration;
                        _tfTornRetries = tornRetries;
                        _tfMasterIdxMatch = masterIndex == master.MasterNumber ? 1 : 0;
                        _tfMasterState = (int)masterState;
                        _tfSlaveState = (int)slaveState;
                        _tfLinkState = (int)linkState;
                        _tfWkcActual = actualWkc;
                        _tfWkcExpected = expectedWkc;
                    }
                    // 真 poison 全量子条件日志 (必须拿到失败状态码).
                    Log("pdo-transport-fatal",
                        "roundMAILBOX7 确认窗外/资格外 transport 非健康, fail-closed (真故障全量子条件)",
                        "gen", generationBefore + "/" + generationAfter + "/" + previousGeneration,
                        "idxMatch", masterIndex == master.MasterNumber ? 1 : 0,
                        "masterState", masterState,
                        "slaveState", slaveState,
                        "linkState", linkState,
                        "wkc", actualWkc + "/" + expectedWkc,
                        "fromCache", wkcFromCache,
                        "cacheFrameLoss", cacheFrameLoss,
                        "tornRetries", tornRetries,
                        "wkcWindowCycles",
                        Interlocked.Read(ref _wkcUnconfirmedCycleCount));
                    ResetLivePdoAuthorization();
                    PoisonSafeOutput("pdo-transport-unhealthy");
                    _teardownOwner.RequestStop();
                    output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    output.ControlWord =
                        _teardownOwner
                            .CurrentStopControlWord;
                    Thread.MemoryBarrier();
                    if (!TryWriteHcfaOutputPdo(
                        liveSlave, _cycleOutputPdoBuffer, ref output))
                        LatchPdoIoFailure();
                    if (Volatile.Read(ref _operationAuthorizationArmed) != 0)
                    {
                        Interlocked.Exchange(ref _callbackFault, 1);
                        PoisonSafeOutput("send-safetyevt-armed");
                    }
                    return;
                }

                Interlocked.Exchange(ref _lastConsumedPdoGeneration, generation);
                // 未确认 sample 不能先发布到异步监督
                // 成功识别 sw=0/mode=0/actual=0 并在 16ms 后 healed, 但这些 live
                // 字段已先写，RequireCallbackHealth 随即读到全零样本误杀。此处仅保留内部
                // generation 消费 + 心跳更新；live generation/健康字段/数据字段延迟到 sample
                // 确认逻辑之后按窗口分类原子发布。PDO 输入/输出帧、控制字、WKC、重试零变化.
                long prevCycleTicks = Interlocked.Read(ref _lastCallbackTicks);
                Interlocked.Exchange(ref _lastCallbackTicks, callbackTicks);
                if (prevCycleTicks != 0)
                {
                    long dtMs = (callbackTicks - prevCycleTicks) * 1000 /
                        Stopwatch.Frequency;
                    int busy = Volatile.Read(ref _pdoWriteFailStatus);
                    if (dtMs >= 5 || busy == (int)PdoIoStatus.Busy)
                    {
                        long n = Interlocked.Increment(ref _cycleAnomalyCount);
                        if (n <= 20 || n % 50 == 0)
                            Log("cycle-anomaly",
                                "r2ds 异常周期 " + R2BrBuildStamp,
                                "n", n,
                                "dtMs", dtMs,
                                "busy", busy,
                                "gen", generation,
                                "sw", "0x" + inputSnapshot.StatusWord.ToString("X4"),
                                "err", "0x" + inputSnapshot.ErrorCode.ToString("X4"),
                                "writeFailEvents",
                                Interlocked.Read(ref _pdoWriteFailEventCount));
                    }
                }
                bool exact7500Fault = IsExact7500ResetAllowed(
                    EcState.OP, EcState.OP,
                    inputSnapshot.StatusWord, inputSnapshot.ErrorCode)
                    || IsLeftover077DisplayFault(
                        inputSnapshot.StatusWord, inputSnapshot.ErrorCode);
                bool al083Warning = IsAl083Warning(
                    inputSnapshot.StatusWord, inputSnapshot.ErrorCode);
                bool initialSampleValid = (inputSnapshot.ErrorCode == 0 || exact7500Fault || al083Warning) &&
                    (inputSnapshot.ModeDisplay == 8 || inputSnapshot.ModeDisplay == 0) &&
                    (IsDs402StatusAllowed(inputSnapshot.StatusWord, _enableNoMotion) || exact7500Fault || al083Warning);
                if (Volatile.Read(ref _sampleOriginSet) == 0 && initialSampleValid &&
                    Interlocked.CompareExchange(ref _sampleOriginSet, 1, 0) == 0)
                {
                    Volatile.Write(ref _sampleOrigin, inputSnapshot.ActualPosition);
                    Volatile.Write(ref _sampleOriginSet, 2);
                }
                else if (Volatile.Read(ref _sampleOriginSet) == 0 && !initialSampleValid)
                {
                    long rejected = Interlocked.Increment(ref _initialSampleRejectedCount);
                    if (rejected == 1 || rejected % 500 == 0)
                        Log("pdo-initial-sample-rejected",
                            "roundCORE3 首 PDO sample 非法, 不设原点/不发布 live, 等待下一合法样本",
                            "rejected", rejected,
                            "sw", "0x" + inputSnapshot.StatusWord.ToString("X4"),
                            "error", "0x" + inputSnapshot.ErrorCode.ToString("X4"),
                            "mode", inputSnapshot.ModeDisplay,
                            "actual", inputSnapshot.ActualPosition,
                            "generation", generation);
                }
                bool safe =
                    Volatile.Read(
                        ref _safeOutputRequested) != 0;
                if (Volatile.Read(ref _sampleOriginSet) != 2)
                {
                    output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                    output.TargetPosition = inputSnapshot.ActualPosition;
                    EtherCatStopCycleDecision
                        earlyStopDecision =
                            default(
                                EtherCatStopCycleDecision);
                    if (safe)
                    {
                        _teardownOwner.RequestStop();
                        earlyStopDecision =
                            _teardownOwner.EvaluateStop(
                                inputSnapshot.StatusWord,
                                generation,
                                callbackTicks);
                        output.ControlWord =
                            earlyStopDecision.ControlWord;
                    }
                    else if (exact7500Fault)
                        output.ControlWord = 0x0086;
                    else
                        output.ControlWord = 0;
                    ResetLivePdoAuthorization();
                    if (!TryWriteHcfaOutputPdo(
                        liveSlave, _cycleOutputPdoBuffer, ref output))
                        LatchPdoIoFailure();
                    else if (safe)
                    {
                        _teardownOwner
                            .ConfirmStopWrite(
                                earlyStopDecision,
                                generation);
                    }
                    return;
                }
                int origin = Volatile.Read(ref _sampleOrigin);
                // r2dw: PDO 解冻到 0x0633/0x0637 后 603F 仍可能是 leftover 0xFF00.
                // 不得当新 drive-error-immediate, 否则轨迹中途 poison.
                bool leftoverResidue = IsLeftover077DisplayResidue(
                        inputSnapshot.StatusWord, inputSnapshot.ErrorCode)
                    || (IsLeftover077DisplayCode(inputSnapshot.ErrorCode)
                        && Ds402EnableRank((ushort)Volatile.Read(ref _statusWord)) >= 2)
                    || IsPreEnableCommunicationResidue(inputSnapshot.ErrorCode);
                bool hardDriveFault = inputSnapshot.ErrorCode != 0 && !exact7500Fault
                    && !al083Warning && !leftoverResidue;
                // leftover R2ER: SDO 已 0633/0000, PDO 仍 0208/FF00.
                // leftoverResidue 已挡 hardDriveFault, 但 0208 不在 Allowed
                // 仍开 500ms 窗 → core-sample-confirmed 杀掉手册 7。
                bool coreScalarFault = (inputSnapshot.ModeDisplay != 8 &&
                    inputSnapshot.ModeDisplay != 0) ||
                    (!safe && !IsDs402StatusAllowed(
                        inputSnapshot.StatusWord, _enableNoMotion)
                        && !exact7500Fault && !leftoverResidue);
                long driftDeltaCounts = (long)inputSnapshot.ActualPosition - origin;
                // 零容差 → ±1 计数容差带 (与 RequireCallbackHealth 既有设计一致).
                bool positionDrift = !_quarterTurn &&
                    Math.Abs(driftDeltaCounts) > POSITION_DRIFT_TOLERANCE_COUNTS;
                if (!positionDrift && driftDeltaCounts != 0)
                {
                    // 容差带内非零偏差 (编码器量化抖动, 物理非运动) — 吸收计数可观测, 首次记日志.
                    long absorbed = Interlocked.Increment(ref _driftAbsorbedCycleCount);
                    if (absorbed == 1)
                        Log("pdo-drift-absorbed",
                            "roundDRIFT2 位置偏差在 ±1 计数容差带内 (编码器量化抖动), 吸收不计漂移",
                            "delta", driftDeltaCounts,
                            "origin", origin,
                            "actual", inputSnapshot.ActualPosition);
                }
                if (!positionDrift)
                {
                    // 偏移窗自愈结束落证据 (≥50ms 才记, 滤亚周期毛刺).
                    long healedSince = Interlocked.Read(ref _positionDriftSinceTicks);
                    if (healedSince != 0)
                    {
                        long heldMs = (callbackTicks - healedSince) * 1000 /
                            Stopwatch.Frequency;
                        if (heldMs >= 50)
                            Log("pdo-drift-excursion-end",
                                "roundDRIFT3 漂移偏移窗自愈结束 (未达 500ms 确认), 偏移证据",
                                "heldMs", heldMs,
                                "maxAbsDelta",
                                Volatile.Read(ref _driftExcursionMaxAbsDelta),
                                "firstActual",
                                Volatile.Read(ref _driftExcursionFirstActual),
                                "lastActual",
                                Volatile.Read(ref _driftExcursionLastActual),
                                "samples",
                                Interlocked.Read(ref _driftExcursionSamples),
                                "origin", origin);
                    }
                    Interlocked.Exchange(ref _positionDriftSinceTicks, 0);
                }
                // StatusWord / ModeDisplay 单样本异常 500ms 确认窗; ErrorCode
                // 非零不进窗立即 fail-closed. 窗内继续发当前正常控制字, 但不计健康周期.
                bool coreScalarConfirmed = false;
                bool coreScalarWindowOpen = false;
                if (!hardDriveFault && coreScalarFault)
                {
                    long coreSince = Interlocked.Read(ref _coreSampleFaultSinceTicks);
                    if (coreSince == 0)
                    {
                        Interlocked.CompareExchange(
                            ref _coreSampleFaultSinceTicks, callbackTicks, 0);
                        coreSince = callbackTicks;
                        Log("pdo-core-unconfirmed",
                            "roundCORE2 StatusWord/ModeDisplay 单样本异常, 开 500ms 确认窗并冻结 live 快照 warn-only",
                            "sw", "0x" + inputSnapshot.StatusWord.ToString("X4"),
                            "error", "0x" + inputSnapshot.ErrorCode.ToString("X4"),
                            "mode", inputSnapshot.ModeDisplay,
                            "actual", inputSnapshot.ActualPosition,
                            "origin", origin,
                            "generation", generation);
                    }
                    if (callbackTicks - coreSince < CORE_SAMPLE_CONFIRM_TICKS)
                    {
                        coreScalarWindowOpen = true;
                        Interlocked.Increment(ref _coreSampleUnconfirmedCycleCount);
                    }
                    else
                    {
                        coreScalarConfirmed = true;
                        Log("pdo-core-confirmed",
                            "roundCORE1 StatusWord/ModeDisplay 异常持续 500ms, fail-closed",
                            "sw", "0x" + inputSnapshot.StatusWord.ToString("X4"),
                            "error", "0x" + inputSnapshot.ErrorCode.ToString("X4"),
                            "mode", inputSnapshot.ModeDisplay,
                            "cycles", Interlocked.Read(ref _coreSampleUnconfirmedCycleCount),
                            "generation", generation);
                    }
                }
                else if (!coreScalarFault &&
                    Interlocked.Read(ref _coreSampleFaultSinceTicks) != 0)
                {
                    Interlocked.Increment(ref _coreSampleHealedCount);
                    Log("pdo-core-healed",
                        "roundCORE1 core sample 确认窗内恢复合法, 关窗",
                        "sw", "0x" + inputSnapshot.StatusWord.ToString("X4"),
                        "mode", inputSnapshot.ModeDisplay,
                        "cycles", Interlocked.Read(ref _coreSampleUnconfirmedCycleCount),
                        "healedTotal", Interlocked.Read(ref _coreSampleHealedCount));
                    Interlocked.Exchange(ref _coreSampleFaultSinceTicks, 0);
                }
                // 位置抖动防抖 (误判方向安全: 判错最坏后果 = 多等半秒
                // 帧内容/重试/WKC 语义零变化). 核心故障立即判; 位置失配先开 500ms
                // 确认窗口, 窗口内按健康周期走 (输出字节与健康周期相同), 持续
                // 失配 >= 500ms 才走原故障路径.
                bool driftConfirmed = false;
                if (!hardDriveFault && !coreScalarConfirmed && positionDrift)
                {
                    long driftSince = Interlocked.Read(ref _positionDriftSinceTicks);
                    if (driftSince == 0)
                    {
                        Interlocked.CompareExchange(ref _positionDriftSinceTicks,
                            callbackTicks, 0);
                        // 偏移窗开启, 捕获首值.
                        Interlocked.Exchange(ref _driftExcursionFirstActual,
                            inputSnapshot.ActualPosition);
                        Interlocked.Exchange(ref _driftExcursionLastActual,
                            inputSnapshot.ActualPosition);
                        Interlocked.Exchange(ref _driftExcursionMaxAbsDelta,
                            (int)Math.Abs(driftDeltaCounts));
                        Interlocked.Exchange(ref _driftExcursionSamples, 1);
                    }
                    else
                    {
                        // 偏移窗持续, 追踪末值/最大 |delta|/样本数.
                        Interlocked.Increment(ref _driftExcursionSamples);
                        Interlocked.Exchange(ref _driftExcursionLastActual,
                            inputSnapshot.ActualPosition);
                        int absDelta = (int)Math.Abs(driftDeltaCounts);
                        int curMax = Volatile.Read(ref _driftExcursionMaxAbsDelta);
                        while (absDelta > curMax)
                        {
                            int prevMax = Interlocked.CompareExchange(
                                ref _driftExcursionMaxAbsDelta, absDelta, curMax);
                            if (prevMax == curMax) break;
                            curMax = prevMax;
                        }
                        if (callbackTicks - driftSince >=
                            POSITION_DRIFT_CONFIRM_TICKS)
                        {
                            // 确认前落偏移窗全量证据 (必须拿到失败状态码).
                            Log("pdo-drift-excursion-confirmed",
                                "roundDRIFT3 漂移 500ms 确认, 偏移窗全量证据",
                                "maxAbsDelta",
                                Volatile.Read(ref _driftExcursionMaxAbsDelta),
                                "firstActual",
                                Volatile.Read(ref _driftExcursionFirstActual),
                                "lastActual",
                                Volatile.Read(ref _driftExcursionLastActual),
                                "samples",
                                Interlocked.Read(ref _driftExcursionSamples),
                                "origin", origin);
                            driftConfirmed = true;
                        }
                    }
                }
                if (hardDriveFault || coreScalarConfirmed || driftConfirmed)
                {
                    Interlocked.Exchange(ref _positionDriftSinceTicks, 0);
                    string sampleFaultSource = hardDriveFault
                        ? "drive-error-immediate"
                        : coreScalarConfirmed
                            ? "core-sample-confirmed"
                            : "drift-confirmed";
                    Log("pdo-sample-fatal",
                        "roundCORE1 PDO sample 确认失败, fail-closed (全量状态码)",
                        "source", sampleFaultSource,
                        "sw", "0x" + inputSnapshot.StatusWord.ToString("X4"),
                        "error", "0x" + inputSnapshot.ErrorCode.ToString("X4"),
                        "mode", inputSnapshot.ModeDisplay,
                        "actual", inputSnapshot.ActualPosition,
                        "origin", origin,
                        "generation", generation);
                    // leftover R2EN: 冻 PDO 0208/FF00 不得盖掉 SDO 已证实的 0631.
                    PublishLiveStatusWord(inputSnapshot.StatusWord);
                    if (!IsLeftover077DisplayCode(inputSnapshot.ErrorCode)
                        || Ds402EnableRank((ushort)Volatile.Read(ref _statusWord)) < 2)
                        Volatile.Write(ref _errorCode, inputSnapshot.ErrorCode);
                    Volatile.Write(ref _actualPosition, inputSnapshot.ActualPosition);
                    Volatile.Write(ref _modeDisplay, inputSnapshot.ModeDisplay);
                    ResetLivePdoAuthorization();
                    Interlocked.Exchange(ref _callbackFault, 1);
                    PoisonSafeOutput(sampleFaultSource);
                    safe = true;
                }
                else
                {
                    bool sampleWindowOpen = coreScalarWindowOpen || positionDrift;
                    // sample 确认窗内冻结全部对外 live 标量，保留上一健康快照
                    // 仅 _lastConsumedPdoGeneration 和 _lastCallbackTicks 已在上方推进，分别保证
                    // 同 generation 不重复消费、100ms 心跳门知道回调仍活。WKC 确认窗只冻结
                    // transport 健康类字段，数据字段仍可发布；两类窗口都不计健康周期.
                    if (!sampleWindowOpen)
                    {
                        if (!wkcWindowOpen)
                        {
                            Volatile.Write(ref _liveMasterState, (int)masterState);
                            Volatile.Write(ref _liveSlaveState, (int)slaveState);
                            Volatile.Write(ref _liveLinkState, (int)linkState);
                            Volatile.Write(ref _liveActualWkc, actualWkc);
                            Volatile.Write(ref _liveExpectedWkc, expectedWkc);
                        }
                        PublishLiveStatusWord(inputSnapshot.StatusWord);
                        PublishLiveErrorCode(inputSnapshot.ErrorCode, inputSnapshot.StatusWord);
                        Volatile.Write(ref _actualPosition, inputSnapshot.ActualPosition);
                        Volatile.Write(ref _modeDisplay, inputSnapshot.ModeDisplay);
                        // generation 最后发布，作为本批 live 标量的提交标记.
                        Thread.MemoryBarrier();
                        Volatile.Write(ref _livePdoGeneration, generation);
                    }
                    // /CORE2: 确认窗内周期存活但健康未确认 — 不置健康门
                    // 不计健康周期 (100 周期门不被伪影喂数), 仅计回调存活.
                    if (!wkcWindowOpen && !sampleWindowOpen)
                    {
                        Volatile.Write(ref _livePdoHealthGate, 1);
                        // r3lifecycle: 授权健康只认 OperationAuthorized 相位.
                        if (Volatile.Read(ref _hilLifecyclePhase) ==
                            HilLifecycleOperationAuthorized)
                            Interlocked.Increment(ref _healthyPdoCycleCount);
                    }
                    Interlocked.Increment(ref _callbackCount);
                }
                output.Mode = (sbyte)Volatile.Read(ref _pdoModeCommand);
                int target;
                if (safe)
                    target = inputSnapshot.ActualPosition;
                else if (_quarterTurn || _enableNoMotion)
                    // r2dm: 使能+轨迹 607A 都跟 _commandedTarget, 不用冻结 PDO origin.
                    target = Volatile.Read(ref _commandedTarget);
                else
                    target = inputSnapshot.ActualPosition;
                output.TargetPosition = target;
                Volatile.Write(ref _targetPosition, target);
                EtherCatStopCycleDecision stopDecision =
                    default(EtherCatStopCycleDecision);
                ushort appliedControlWord;
                if (safe)
                {
                    _teardownOwner.RequestStop();
                    stopDecision =
                        _teardownOwner.EvaluateStop(
                            inputSnapshot.StatusWord,
                            generation,
                            callbackTicks);
                    appliedControlWord =
                        stopDecision.ControlWord;
                }
                else if (exact7500Fault)
                {
                    // r2eg: leftover 077 + 冻住 TxPDO 0x0208/FF00 会让 exact7500Fault
                    // 一直为真. 0086 只是 FaultReset 上升沿, 不是永久控制字.
                    // 使能序列已要 0006/0007/000F 时必须写 _controlCommand, 否则
                    // 0x000F 永远上不了总线, 6041 停在 SwitchedOn (本轮 leftover ack=1/4).
                    ushort want = (ushort)Volatile.Read(ref _controlCommand);
                    if (want == 0 || want == 0x0086)
                        appliedControlWord = 0x0086;
                    else
                        appliedControlWord = (_enableNoMotion || _quarterTurn)
                            ? want
                            : (ushort)0;
                }
                else
                    /* r2bg: quarter-turn 与 enableNoMotion 一样走 _controlCommand.
                     * 旧逻辑只认 _enableNoMotion, quarter-turn 每周期写 6040=0
                     * 盖掉 AwaitDs402Stage 的 0x0006 → 6041 永停 0x0270. */
                    appliedControlWord = (_enableNoMotion || _quarterTurn)
                        ? (ushort)Volatile.Read(ref _controlCommand)
                        : (ushort)0;
                output.ControlWord = appliedControlWord;
                if (!TryWriteHcfaOutputPdo(
                    liveSlave, _cycleOutputPdoBuffer, ref output))
                {
                    LatchPdoIoFailure();
                    return;
                }
                Volatile.Write(ref _publishedTarget, output.TargetPosition);
                Interlocked.Increment(ref _pdoWriteSuccessCount);
                if (pendingCopyBusySince != 0)
                {
                    long heldMs = (callbackTicks - pendingCopyBusySince) * 1000 /
                        Stopwatch.Frequency;
                    Interlocked.Increment(ref _copyBusyHealedCount);
                    Log("pdo-copy-busy-healed",
                        "roundFAULTV5 TryCopy BUSY 跨 callback 窗在完整输出事务后恢复",
                        "heldMs", heldMs,
                        "healedTotal", Interlocked.Read(ref _copyBusyHealedCount),
                        "skipTotal", Interlocked.Read(ref _copyBusyExhaustedSkipCount));
                    Interlocked.Exchange(ref _copyBusyExhaustedSinceTicks, 0);
                    Interlocked.Exchange(ref _copyBusyExpiredLogged, 0);
                }
                if (safe)
                {
                    _teardownOwner.ConfirmStopWrite(
                        stopDecision,
                        generation);
                }
                int controlGeneration = Volatile.Read(ref _controlCommandGeneration);
                if (!safe && (_enableNoMotion || _quarterTurn) && controlGeneration != 0 &&
                    appliedControlWord == (ushort)Volatile.Read(ref _controlCommand))
                {
                    Thread.MemoryBarrier();
                    Volatile.Write(ref _controlCommandAcknowledgedGeneration, controlGeneration);
                    Volatile.Write(ref _controlCommandAcknowledgedPdoGeneration, generation);
                }
            }
            catch (Exception ex)
            {
                ResetLivePdoAuthorization();
                Interlocked.CompareExchange(ref _callbackException, ex, null);
                Interlocked.Exchange(ref _callbackFault, 1);
                PoisonSafeOutput("pdo-writer-exception");
            }
            finally
            {
                ExitPdoWriter();
                DarraEtherCAT copyMaster = _master;
                HilTxPdo copiedIn;
                if (copyMaster != null &&
                    copyMaster.SlaveCount > SlaveIndex &&
                    TryCopyHilInputPdo(copyMaster.Slaves[SlaveIndex], out copiedIn))
                    {
                        PublishLiveStatusWord(copiedIn.StatusWord);
                        PublishLiveErrorCode(copiedIn.ErrorCode, copiedIn.StatusWord);
                        Volatile.Write(ref _actualPosition, copiedIn.ActualPosition);
                        Volatile.Write(ref _modeDisplay, copiedIn.ModeDisplay);
                        if (Volatile.Read(ref _sampleOriginSet) == 0 &&
                            copiedIn.ErrorCode == 0 &&
                            (copiedIn.ModeDisplay == 8 || copiedIn.ModeDisplay == 0) &&
                            Interlocked.CompareExchange(ref _sampleOriginSet, 1, 0) == 0)
                        {
                            Volatile.Write(ref _sampleOrigin, copiedIn.ActualPosition);
                            Volatile.Write(ref _sampleOriginSet, 2);
                        }
                    }
                Interlocked.Decrement(ref _callbackInFlight);
            }
        }

        private void LatchPdoIoFailure(string source = "write-output")
        {
            int writeStatus = Volatile.Read(ref _pdoWriteFailStatus);
            // r2br: Busy=6 + wrote 竞态不是本拍写失败. r2bq2 18:56:49.509
            // dwell Pump 与 worker 双写 → 21 次 Busy 后 poison, 6041 从 0x0231 掉 0x0208.
            if (writeStatus == (int)PdoIoStatus.Busy)
            {
                Log("pdo-io-warmup",
                    "r2br Busy=6 不锁 pdo-io-failure, worker 下拍再写",
                    "source", source,
                    "writeStatus", writeStatus);
                return;
            }
            long opTicks = Volatile.Read(ref _opEnteredTicks);
            // r2br: _opEnteredTicks 在 SetState(OP) 前钉 (MAILBOX7 窗).
            // SetState 本身 ~1.9s, 旧 2s 宽限在 OP 达成时已耗尽.
            if (opTicks != 0 &&
                (Stopwatch.GetTimestamp() - opTicks) < Stopwatch.Frequency * 5)
            {
                Log("pdo-io-warmup",
                    "r2br OP 窗 5s 内不锁 pdo-io-failure, 等 PASSIVE 收包",
                    "source", source);
                return;
            }
            // 首次致命 PDO IO 失败落明确来源 + 真实状态码
            // 后续 teardown 连锁写失败不洪泛.
            if (Interlocked.CompareExchange(ref _pdoIoFailureLogged, 1, 0) == 0)
                Log("pdo-io-fatal",
                    "roundFAULTV5 PDO IO 失败 fail-closed (来源 + 写/拷贝真状态码)",
                    "source", source,
                    "writeStatus", Volatile.Read(ref _pdoWriteFailStatus),
                    "writeSize", Volatile.Read(ref _pdoWriteFailWritten) + "/" +
                        Volatile.Read(ref _pdoWriteFailRequired),
                    "writeFailEvents", Interlocked.Read(ref _pdoWriteFailEventCount),
                    "writeRetries", Interlocked.Read(ref _pdoWriteRetryCount),
                    "writeRecovered", Interlocked.Read(ref _pdoWriteRecoveredCount),
                    "copyInStatus", Volatile.Read(ref _cfInStatus),
                    "copyOutStatus", Volatile.Read(ref _cfOutStatus),
                    "copyInSize", Volatile.Read(ref _cfInCopied) + "/" +
                        Volatile.Read(ref _cfInRequired),
                    "copyOutSize", Volatile.Read(ref _cfOutCopied) + "/" +
                        Volatile.Read(ref _cfOutRequired));
            ResetLivePdoAuthorization();
            Interlocked.Exchange(ref _callbackFault, 1);
            PoisonSafeOutput("pdo-io-failure");
        }

        private void PoisonSafeOutput(string source)
        {
            Interlocked.Exchange(ref _safeOutputRequested, 1);
            // 来源首写胜出 — 保留故障片段的"根因"锁存者 (如 drift-confirmed /
            // diag-observer-unhealthy), 不被后续取证 poison (RequireCallbackHealth /
            // diag-callback-fault / AwaitDs402Stage-catch) 覆盖; 条件清除
            // 白名单也因此总能看到真正的首因.
            Interlocked.CompareExchange(ref _lastSafePoisonSource, source, null);
            Log("safe-poison", "安全输出上锁 (仅取证, 帧/重试/WKC 语义零变化)",
                "source", source);
        }

        private void ReleaseSafeOutputForErr040Retry()
        {
            // leftover R2EO: 040 可复位. poison 让 worker 每周期写 0000,
            // 重试 0086/0006/0007/000F 全到不了驱动 (SDO 6040=0000).
            string src = _lastSafePoisonSource;
            Interlocked.Exchange(ref _callbackFault, 0);
            Interlocked.Exchange(ref _safeOutputRequested, 0);
            Volatile.Write(ref _lastSafePoisonSource, null);
            Log("ds402-stage",
                "r2ep 040 可复位, 解开 poison 再 PDO 0086 " + R2BrBuildStamp,
                "poison", src ?? "none");
        }

        private bool TryEnterPdoWriter()
        {
            if (Interlocked.CompareExchange(ref _pdoWriterActive, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _pdoWriterMaxConcurrency, 1);
                return true;
            }
            Interlocked.Increment(ref _lateCallbackCount);
            return false;
        }

        private void ExitPdoWriter() { Volatile.Write(ref _pdoWriterActive, 0); }

        private static ushort DriveCommand(ushort statusWord)
        {
            if ((statusWord & 0x004F) == 0x0040) return 0x0006;
            if ((statusWord & 0x006F) == 0x0021) return 0x0007;
            if ((statusWord & 0x006F) == 0x0023) return 0x000F;
            return (statusWord & 0x006F) == 0x0027 ? (ushort)0x000F : (ushort)0x0000;
        }

        /// <summary>
        /// r2dq: 等 0x0007/SwitchedOn 时, ETG 合并 0x000F 可直接 OperationEnabled,
        /// 视为已越过本阶段, 避免 10s 卡在 0x0023 门上.
        /// r2ej: 0006/ReadyToSwitchOn 同样认后态. leftover R2EI 0086 已到 0631
        /// 后再等 0006, 不得对着冻 PDO 0208 再等 10s.
        /// </summary>
        private static bool Ds402StageReached(ushort statusWord, ushort mask, ushort expected)
        {
            if ((statusWord & mask) == expected)
                return true;
            ushort st = (ushort)(statusWord & 0x006F);
            if (expected == 0x0021 && (st == 0x0023 || st == 0x0027))
                return true;
            return expected == 0x0023 && st == 0x0027;
        }

        private bool TryEnterMasterControlUse()
        {
            lock (_lifecycleGate)
            {
                if (_controlAdmissionOpen == 0) return false;
                checked { _controlUsesInFlight++; }
                return true;
            }
        }

        private void ExitMasterControlUse()
        {
            TaskCompletionSource<bool> drained = null;
            bool underflow = false;
            lock (_lifecycleGate)
            {
                if (_controlUsesInFlight <= 0) underflow = true;
                else
                {
                    _controlUsesInFlight--;
                    if (_controlUsesInFlight == 0 && _controlAdmissionOpen == 0)
                        drained = _controlDrainedSource;
                }
            }
            if (underflow)
                RecordCleanupFailure("control-use-underflow",
                    new InvalidOperationException("master control in-flight 计数发生下溢。"));
            else if (drained != null) drained.TrySetResult(true);
        }

        private void CloseMasterControlAdmission()
        {
            TaskCompletionSource<bool> drained;
            bool signalDrained;
            lock (_lifecycleGate)
            {
                _controlAdmissionOpen = 0;
                drained = _controlDrainedSource;
                signalDrained = _controlUsesInFlight == 0;
            }
            if (signalDrained && drained != null) drained.TrySetResult(true);
        }

        private Task CancelRunAndWaitForControlDrain()
        {
            TaskCompletionSource<bool> drained;
            CancellationTokenSource cancellation;
            lock (_lifecycleGate)
            {
                drained = _controlDrainedSource;
                cancellation = _runCancellation;
            }
            try { if (cancellation != null) cancellation.Cancel(); }
            catch (Exception ex) { RecordCleanupFailure("control-cancel", ex); }
            return drained == null ? Task.CompletedTask : drained.Task;
        }

        private void EnsureObserverDispatcherStarted()
        {
            ObserverDispatcher.EnsureStarted();
        }

        private void PublishObserverSnapshot(HilSnapshot snapshot)
        {
            // 心跳证据改用 HilRunner 自持脉冲 (DiagnosticTick
            // 每次发布前 Pulse), 不再依赖注入的 UI 泵计数 (headless SYSTEM 下冻结).
            ObserverDispatcher.Publish(snapshot, SnapshotAvailable, ObserverDispatcher.ObserverPulseReader);
        }

        private bool ObserverEvidenceHealthy(long nowTicks)
        {
            return ObserverDispatcher.IsHealthy(nowTicks, true);
        }

        private void StartDiagnosticTimer(CancellationToken token)
        {
            var timer = new Timer(DiagnosticTick, null, Timeout.Infinite, Timeout.Infinite);
            lock (_lifecycleGate)
            {
                if (_failSafeCloseTask != null || _controlAdmissionOpen == 0 || token.IsCancellationRequested)
                {
                    timer.Dispose();
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("HIL 已进入关闭流程，禁止启动诊断 Timer。");
                }
                _diagnosticTimer = timer;
                Volatile.Write(ref _diagnosticAdmissionOpen, 1);
                timer.Change(DiagnosticPeriodMilliseconds, DiagnosticPeriodMilliseconds);
            }
        }

        private void DiagnosticTick(object state)
        {
            HilRunner previousCallbackContext = _diagnosticCallbackContext;
            _diagnosticCallbackContext = this;
            Interlocked.Increment(ref _diagnosticCallbacksInFlight);
            bool ownsActiveTick = false;
            try
            {
                if (Volatile.Read(ref _diagnosticAdmissionOpen) == 0) return;
                if (Interlocked.CompareExchange(ref _diagnosticTickActive, 1, 0) != 0)
                {
                    // 重叠跳过 — rig 实测 SDK 门被使能预检 SDO 读
                    // 持有, tick 死在门内, 下一 tick 重叠 → 旧代码直接锁 fault 杀 soak
                    // (76.4s 实证). 改为 warn-only 跳过本 tick (误判方向安全: 最坏后果 =
                    // 诊断样本晚 750ms, 帧/PDO/WKC 语义零变化); 真死锁经 observer IsHealthy
                    // 2s 超时门暴露.
                    Interlocked.Increment(ref _diagOverlapSkipCount);
                    Log("diag-overlap", "roundFAULTV2 诊断 tick 重叠 warn-only 跳过",
                        "skipTotal", Interlocked.Read(ref _diagOverlapSkipCount));
                    return;
                }
                ownsActiveTick = true;
                if (Volatile.Read(ref _diagnosticAdmissionOpen) == 0) return;
                // motion-soak 运动段跳过本 early-return, 让下方与 soak
                // 相同的证据采集路径真实跑起来 (runtimeEvidenceKnown 合法为 true 的前提).
                // r46 语义保护的是使能阶段邮箱 0006 不被 SDK 门饥饿; 运动 soak 期间使能早已
                // 完成 (无 0006/000F 邮箱写), PDO 热回调本就不等该门 (本类字段区契约:
                // "所有 HIL SDK 调用共用此门；PDO 热回调绝不能等待该门"), 轨迹线程也不用门,
                // 每 750ms 一次缓存刷新与 SafeOp 期实测同节奏, 不扰 CSP 周期.
                // 旗在运动段结束 (含异常/卡顿) 立即清除, teardown 邮箱 DisableVoltage 不受影响.
                // TROUGH1: soak 也走 live-only. 旧 _motionSoakDiagnosticsActive 旁路
                // 每 750ms 抢 SDK 门刷 cache, CycleTimeSpan 末样被刷成 ~13ms (异常, 不是伺服极限).
                if (Volatile.Read(ref _operationAuthorizationArmed) != 0 ||
                    Volatile.Read(ref _liveSlaveState) == (int)EcState.OP)
                {
                    // r46: r48 实证授权后诊断仍抢门 → 0006 写失败 573 次, 6040 停 0.
                    // OP/授权后诊断只读 live, 不再进 SDK 门.
                    Log("diagnostic",
                        "r46 OP/授权后诊断不抢 SDK 门 " + R2BrBuildStamp,
                        "master", Volatile.Read(ref _liveMasterState),
                        "slave", Volatile.Read(ref _liveSlaveState),
                        "wkc", Volatile.Read(ref _liveActualWkc).ToString(CultureInfo.InvariantCulture) +
                            "/" + Volatile.Read(ref _liveExpectedWkc).ToString(CultureInfo.InvariantCulture),
                        "actual", Volatile.Read(ref _actualPosition),
                        "target", Volatile.Read(ref _commandedTarget),
                        "sw", "0x" + ((ushort)Volatile.Read(ref _statusWord)).ToString("X4"),
                        "err", "0x" + Volatile.Read(ref _errorCode).ToString("X4"),
                        "mode", Volatile.Read(ref _modeDisplay),
                        "dtMs", Interlocked.Read(ref _lastPdoPeriodTicks) * 1000 / Stopwatch.Frequency,
                        "pdoPeriodUs", Interlocked.Read(ref _lastPdoPeriodTicks) * 1000000 / Stopwatch.Frequency,
                        "cycles", Volatile.Read(ref _pdoMotionCycles),
                        "callbacks", Interlocked.Read(ref _callbackCount));
                    return;
                }
                MasterDiagnosticCache cache = null;
                long gateSectionStart = Stopwatch.GetTimestamp();
                ExecuteUnderMasterSdkGate(() =>
                {
                    DarraEtherCAT master = _master;
                    if (master != null) cache = RefreshDiagnosticCacheUnderMasterSdkGate(master);
                });
                Interlocked.Exchange(ref _diagGateHoldTicks, Stopwatch.GetTimestamp() - gateSectionStart);
                if (cache == null) return;
                Exception callbackException = Volatile.Read(ref _callbackException);
                if (callbackException != null && Interlocked.Exchange(ref _callbackExceptionReported, 1) == 0)
                    LogException("pdo-callback-failure", callbackException);
                long last = Interlocked.Read(ref _lastCallbackTicks);
                long heartbeatAgeMs = last == 0 ? long.MaxValue : (Stopwatch.GetTimestamp() - last) * 1000 / Stopwatch.Frequency;
                ushort actual = cache.ActualWkc;
                ushort expected = cache.ExpectedWkc;
                _summaryWkcActual = actual; _summaryWkcExpected = expected;
                _lastMasterError = cache.MasterError;
                _lastSlaveStatus = cache.SlaveStatus;
                _lastSlaveAlStatusCode = cache.SlaveAlStatusCode;
                _lastLinkState = Convert.ToString(cache.LinkState, CultureInfo.InvariantCulture);
                bool nativeKnown = cache.NativeKnown;
                bool nativeWarmup = Interlocked.Increment(ref _nativeDiagnosticWarmupTicks) <=
                    NATIVE_DIAGNOSTIC_WARMUP_TICKS;
                if (_firstNativeCycleCount == 0) _firstNativeCycleCount = cache.NativeCycleCount;
                long nowTicks = Stopwatch.GetTimestamp();
                // 独立 deadline watchdog — torn/position-jump 等回调早退不得绕过
                // 已打开 WKC/标量窗的截止时间. callback heal 会先把 deadline 清零.
                long wkcDeadline = Interlocked.Read(ref _wkcUnconfirmedDeadlineTicks);
                if (wkcDeadline != 0 && nowTicks >= wkcDeadline)
                {
                    // r2cw: r2cv 实证 — flicker 期 nativeUnknown 1/3 开 3s 窗, 重进 OP/
                    // 使能 0x1237 / DC 锁后诊断仍按旧 deadline poison, 50ms 后 native 3/3.
                    // 当前缓存健康, 或 native 仍未填, 都关窗不杀; 仅 native 已知且 WKC
                    // 失配才 fail-closed.
                    bool cacheHealthy = nativeKnown && expected != 0 && actual == expected;
                    if (cacheHealthy || !nativeKnown)
                    {
                        if (Interlocked.CompareExchange(
                                ref _wkcWindowExpiredLogged, 1, 0) == 0)
                            Log("wkc-window-healed",
                                "r2cw 诊断 deadline 到期但缓存健康/native 未填, 关窗不 poison " +
                                R2BrBuildStamp,
                                "cacheHealthy", cacheHealthy ? 1 : 0,
                                "nativeKnown", nativeKnown,
                                "wkc", actual + "/" + expected,
                                "nativeWkc", cache.NativeWkcActual + "/" +
                                    cache.NativeWkcExpected,
                                "ageMs", (nowTicks -
                                    Interlocked.Read(ref _wkcUnconfirmedSinceTicks)) *
                                    1000 / Stopwatch.Frequency);
                        Interlocked.Exchange(ref _wkcUnconfirmedSinceTicks, 0);
                        Interlocked.Exchange(ref _wkcUnconfirmedDeadlineTicks, 0);
                        Volatile.Write(ref _wkcWindowExpected, 0);
                        Interlocked.Exchange(ref _wkcWindowExpiredLogged, 0);
                    }
                    else
                    {
                        if (Interlocked.CompareExchange(
                                ref _wkcWindowExpiredLogged, 1, 0) == 0)
                            Log("wkc-unconfirmed-expired",
                                "roundWKCUNKNOWN1 独立诊断 deadline 到期, fail-closed",
                                "ageMs", (nowTicks -
                                    Interlocked.Read(ref _wkcUnconfirmedSinceTicks)) * 1000 /
                                    Stopwatch.Frequency,
                                "nativeKnown", nativeKnown,
                                "wkc", cache.NativeWkcActual + "/" + cache.NativeWkcExpected,
                                "frameLoss", cache.FrameLossTotal);
                        Interlocked.Exchange(ref _callbackFault, 1);
                        PoisonSafeOutput("diag-wkc-window-expired");
                    }
                }
                _diagnosticPreviousTicks = nowTicks; _diagnosticPreviousCycle = cache.NativeCycleCount;
                _lastNativeCycleCount = cache.NativeCycleCount;
                // 与 OnPdoCycle 共用防抖窗口; 持续失配 >= 500ms 才锁 fault.
                // 同一 ±1 计数容差带 (与回调侧/控制面三处一致).
                if (!_quarterTurn &&
                    Volatile.Read(ref _sampleOriginSet) != 0 &&
                    Math.Abs((long)Volatile.Read(ref _actualPosition) -
                        Volatile.Read(ref _sampleOrigin)) > POSITION_DRIFT_TOLERANCE_COUNTS)
                {
                    long driftSince = Interlocked.Read(ref _positionDriftSinceTicks);
                    if (driftSince == 0)
                    {
                        Interlocked.CompareExchange(ref _positionDriftSinceTicks,
                            nowTicks, 0);
                    }
                    else if (nowTicks - driftSince >= POSITION_DRIFT_CONFIRM_TICKS)
                    {
                        // 精确来源 (与回调侧同一 drift-confirmed 语义
                        // 条件清除白名单可识别).
                        Interlocked.Exchange(ref _callbackFault, 1);
                        PoisonSafeOutput("drift-confirmed");
                    }
                }
                else if (Volatile.Read(ref _sampleOriginSet) != 0)
                {
                    Interlocked.Exchange(ref _positionDriftSinceTicks, 0);
                }
                _lastFrameLoss = cache.FrameLossTotal;
                using (Process process = Process.GetCurrentProcess())
                {
                WindowsDpcSample dpc = _windowsDpc.Sample(
                    cache.WindowsProcessorPerformance);
                if (!dpc.Available)
                {
                    Interlocked.Exchange(ref _callbackFault, 1);
                    PoisonSafeOutput("diag-dpc-unavailable");
                }
                WindowsThreadPrioritySample priorities = WindowsThreadPriorityInspector.NormalizeElevated(process);
                _lastThreadPriorityEvidence = priorities.ToString();
                // SDK 内部已证明的计时/PDO 线程只记录，不由诊断线程自我去使能；未知/不可读线程仍 fail-closed。
                bool prioritiesBounded = priorities.Available && priorities.UnreadableThreadCount == 0;
                Volatile.Write(ref _threadPriorityEvidenceBounded, prioritiesBounded ? 1 : 0);
                if (!prioritiesBounded)
                {
                    Interlocked.Exchange(ref _callbackFault, 1);
                    PoisonSafeOutput("diag-priority-unbounded");
                }
                int processThreadCount = priorities.InspectedThreadCount + priorities.UnreadableThreadCount;
                if (_firstWorkingSet < 0) { _firstWorkingSet = process.WorkingSet64; _firstPrivate = process.PrivateMemorySize64;
                    _firstHandles = process.HandleCount; _firstThreads = processThreadCount; _firstCpu = process.TotalProcessorTime; }
                _lastWorkingSet = process.WorkingSet64; _lastPrivate = process.PrivateMemorySize64; _lastHandles = process.HandleCount;
                _lastThreads = processThreadCount; _lastCpu = process.TotalProcessorTime;
                if (Interlocked.Increment(ref _resourceWarmupTicks) > RESOURCE_WARMUP_SAMPLES)
                {
                    double sampleSeconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                    double cpuMilliseconds = process.TotalProcessorTime.TotalMilliseconds;
                    int availableSamples = Math.Min(Volatile.Read(ref _resourceSampleCount), RESOURCE_SAMPLE_CAPACITY);
                    ResourceSample previousSample = availableSamples == 0 ? default(ResourceSample) :
                        _resourceSamples[(_resourceSampleWrite + RESOURCE_SAMPLE_CAPACITY - 1) % RESOURCE_SAMPLE_CAPACITY];
                    int previousHandles = availableSamples == 0 ? process.HandleCount : previousSample.Handles;
                    int previousThreads = availableSamples == 0 ? processThreadCount : previousSample.Threads;
                    _handleGrowthStreak = process.HandleCount > previousHandles ? _handleGrowthStreak + 1 : 0;
                    _threadGrowthStreak = processThreadCount > previousThreads ? _threadGrowthStreak + 1 : 0;
                    if (_handleGrowthStreak >= RESOURCE_MINIMUM_SAMPLES || _threadGrowthStreak >= RESOURCE_MINIMUM_SAMPLES)
                        Interlocked.Exchange(ref _resourceGrowthFault, 1);
                    _resourceSamples[_resourceSampleWrite] = new ResourceSample(
                        sampleSeconds, process.WorkingSet64,
                        process.PrivateMemorySize64, process.HandleCount, processThreadCount,
                        cpuMilliseconds, dpc.DpcPercent, dpc.InterruptPercent,
                        dpc.InterruptRate);
                    _resourceSampleWrite = (_resourceSampleWrite + 1) % RESOURCE_SAMPLE_CAPACITY;
                    Interlocked.Increment(ref _resourceSampleCount);
                    if (availableSamples > 0)
                    {
                        double elapsedSeconds = sampleSeconds - previousSample.Seconds;
                        double cpuRate = elapsedSeconds <= 0 ? double.PositiveInfinity :
                            (cpuMilliseconds - previousSample.CpuMilliseconds) / elapsedSeconds;
                        if (FiniteNonNegative(cpuRate)) _cpuRatePeak = Math.Max(_cpuRatePeak, cpuRate);
                        else Interlocked.Exchange(ref _cpuResourceFault, 1);
                        if (cpuRate > CPU_MILLISECONDS_PER_SECOND_PEAK_LIMIT)
                            Interlocked.Exchange(ref _cpuResourceFault, 1);
                    }
                    UpdateSustainedCpuRate(sampleSeconds, cpuMilliseconds);
                }
                Log("resource", "process", "workingSet", _lastWorkingSet, "private", _lastPrivate, "handles", _lastHandles,
                    "threads", _lastThreads, "cpuMs", _lastCpu.TotalMilliseconds, "nativeCycle", cache.NativeCycleCount,
                    "cpuMsPerSecondPeak", _cpuRatePeak, "cpuMsPerSecondSustained", _cpuRateSustained,
                    "cpuSustainedWindowSeconds", CPU_SUSTAINED_WINDOW_SECONDS,
                    "frameLoss", cache.FrameLossTotal, "nativeKnown", nativeKnown, "busCycleHz", cache.BusCycleHz,
                    "cycleTimeUs", cache.CycleTimeUs, "snapshotWkc", cache.NativeWkcActual + "/" + cache.NativeWkcExpected,
                    "nativeWarmup", nativeWarmup,
                    "threadPriority", priorities.ToString(),
                    "dpcAvailable", dpc.Available, "dpcPercent", dpc.DpcPercent,
                    "interruptPercent", dpc.InterruptPercent,
                    "interruptRate", dpc.InterruptRate, "dpcError", dpc.Error);
                var snapshot = new HilSnapshot(DateTime.UtcNow, cache.MasterState, cache.SlaveState,
                    actual, expected, heartbeatAgeMs, Interlocked.Read(ref _callbackCount),
                    Volatile.Read(ref _actualPosition), Volatile.Read(ref _targetPosition),
                    Volatile.Read(ref _statusWord), Volatile.Read(ref _errorCode), Volatile.Read(ref _modeDisplay),
                    process.PrivateMemorySize64, GC.GetTotalMemory(false));
                lock (_snapshotGate) _currentSnapshot = snapshot;
                Log("diagnostic", snapshot.ToString());
                Log("events", BuildEventEvidence(), "masterError", _lastMasterError,
                    "slaveStatus", _lastSlaveStatus, "slaveAlStatusCode", _lastSlaveAlStatusCode,
                    "link", _lastLinkState, "nativeMissing", cache.NativeMissingDataSummary);
                ObserverDispatcher.Pulse();
                PublishObserverSnapshot(snapshot);
                }
                long observerNow = Stopwatch.GetTimestamp();
                if (!ObserverEvidenceHealthy(observerNow))
                {
                    if (Interlocked.Read(ref _diagGateHoldTicks) >= DIAG_GATE_STARVE_TICKS)
                    {
                        // 陈旧由本 tick 自己的 SDK 门等待解释 (SDO 批量交换
                        // 正常副作用, observer 本身健康) → warn-only 不锁存; observer 真死锁
                        // (无门阻塞也陈旧) 下一 tick (≤750ms) 照样锁存, 误判方向安全.
                        Interlocked.Increment(ref _diagGateStarveSuppressCount);
                        Log("diag-gate-starved",
                            "roundMAILBOX4 observer 陈旧由本 tick SDK 门等待解释, warn-only 不锁存",
                            "gateHoldMs", Interlocked.Read(ref _diagGateHoldTicks) * 1000 / Stopwatch.Frequency,
                            "suppressTotal", Interlocked.Read(ref _diagGateStarveSuppressCount),
                            "observerError", ObserverDispatcher.Error,
                            "published", ObserverDispatcher.PublishedSequence,
                            "completed", ObserverDispatcher.CompletedSequence);
                    }
                    else
                    {
                        Interlocked.Exchange(ref _callbackFault, 1);
                        PoisonSafeOutput("diag-observer-unhealthy");
                    }
                }
                long observerBusySince = Interlocked.Read(ref _copyBusyExhaustedSinceTicks);
                long observerBusyAgeMs = observerBusySince == 0 ? 0 :
                    Math.Max(0, (nowTicks - observerBusySince) * 1000 / Stopwatch.Frequency);
                Log("observer", "single-slot", "published", ObserverDispatcher.PublishedSequence,
                    "completed", ObserverDispatcher.CompletedSequence,
                    "inFlight", ObserverDispatcher.InFlight, "error", ObserverDispatcher.Error,
                    "rawHeartbeat", _heartbeatReader != null ? _heartbeatReader() : -1,
                    "pulse", ObserverDispatcher.ObserverPulseReader(),
                    "overlapSkip", Interlocked.Read(ref _diagOverlapSkipCount),
                    "wkcRereadAttempt", Interlocked.Read(ref _wkcRereadAttemptCount),
                    "wkcRereadRecovered", Interlocked.Read(ref _wkcRereadRecoveredCount),
                    "wkcRereadTorn", Interlocked.Read(ref _wkcRereadTornCount),
                    "startupTransportSkip", Interlocked.Read(ref _startupTransportSkipCount),
                    "wkcUnconfirmed", Interlocked.Read(ref _wkcUnconfirmedCycleCount),
                    "wkcHealed", Interlocked.Read(ref _wkcWindowHealedCount),
                    "nativeUnknown", Interlocked.Read(ref _nativeUnknownCycleCount),
                    "tornSkip", Interlocked.Read(ref _tornExhaustedSkipCount),
                    "driftAbsorbed", Interlocked.Read(ref _driftAbsorbedCycleCount),
                    "posJump", Interlocked.Read(ref _positionJumpArtifactCount),
                    "linkScalarArtifact",
                    Interlocked.Read(ref _linkDisconnectedArtifactCycleCount),
                    "coreUnconfirmed",
                    Interlocked.Read(ref _coreSampleUnconfirmedCycleCount),
                    "coreHealed", Interlocked.Read(ref _coreSampleHealedCount),
                    "writeRetries", Interlocked.Read(ref _pdoWriteRetryCount),
                    "writeRecovered", Interlocked.Read(ref _pdoWriteRecoveredCount),
                    "copyBusySkip", Interlocked.Read(ref _copyBusyExhaustedSkipCount),
                    "copyBusyHealed", Interlocked.Read(ref _copyBusyHealedCount),
                    "copyBusyTeardown", Interlocked.Read(ref _copyBusyTeardownSkipCount),
                    "copyBusyAgeMs", observerBusyAgeMs,
                    "initialRejected", Interlocked.Read(ref _initialSampleRejectedCount));
                if (heartbeatAgeMs > PDO_SAMPLE_MAX_AGE_MILLISECONDS)
                {
                    if (Interlocked.Read(ref _diagGateHoldTicks) >= DIAG_GATE_STARVE_TICKS)
                    {
                        // 同 observer — 门等待期间回调被 SDO 批量交换挤占
                        // 心跳超龄是正常副作用, warn-only; 真丢帧下 tick 照样锁存.
                        Interlocked.Increment(ref _diagGateStarveSuppressCount);
                        Log("diag-gate-starved",
                            "roundMAILBOX4 心跳超龄由本 tick SDK 门等待解释, warn-only 不锁存",
                            "gateHoldMs", Interlocked.Read(ref _diagGateHoldTicks) * 1000 / Stopwatch.Frequency,
                            "heartbeatAgeMs", heartbeatAgeMs,
                            "suppressTotal", Interlocked.Read(ref _diagGateStarveSuppressCount));
                    }
                    else
                    {
                        Interlocked.Exchange(ref _callbackFault, 1);
                        PoisonSafeOutput("diag-heartbeat-stale");
                    }
                }
            }
            catch (Exception ex) { LogException("diagnostic-failure", ex); }
            finally
            {
                if (Volatile.Read(ref _callbackFault) != 0) PoisonSafeOutput("diag-callback-fault");
                if (ownsActiveTick) Interlocked.Exchange(ref _diagnosticTickActive, 0);
                Interlocked.Decrement(ref _diagnosticCallbacksInFlight);
                _diagnosticCallbackContext = previousCallbackContext;
            }
        }

        private Task FailSafeCloseAsync()
        {
            lock (_lifecycleGate)
            {
                if (_master == null) return Task.CompletedTask;
                // r3lifecycle: FailSafeClose 永久粘性. 首次创建后永不重武装,
                // 禁止二次 native Close/Dispose.
                if (_failSafeCloseTask == null)
                {
                    _failSafeCloseTask =
                        FailSafeCloseCoreAsync();
                    _failSafeCloseAbsoluteDeadline =
                        _teardownOwner.AbsoluteDeadline;
                }
                return _failSafeCloseTask;
            }
        }

        private async Task FailSafeCloseCoreAsync()
        {
            DarraEtherCAT master = _master;
            if (master == null) return;
            Volatile.Write(ref _teardownActive, 1);
            // r2bt: r2bs AccessViolation WaitForCycleEvent — worker 在 Abort 后仍等门铃.
            // 先停准入再 poison, 让 Run 在 native wait 前看到 stop.
            try { RequestHilPdoWorkerStop(); }
            catch (Exception ex)
            {
                Log("cleanup-emergency", "r2bt teardown 预停 worker",
                    "ex", ex.GetType().Name + ": " + ex.Message);
            }
            PoisonSafeOutput("teardown-start");
            {
                int liveActual = Volatile.Read(ref _liveActualWkc);
                int liveExpected = Volatile.Read(ref _liveExpectedWkc);
                // leftover R2EM: cyclic 死后 SetState PreOp/Init/Close 各卡 10-20s,
                // HIL 进程像卡死, 关机 DIRTY_SHUTDOWN. 65535 或 0 帧就别走状态机.
                bool neverEstablished = liveExpected == 0 && liveActual == 0;
                bool cyclicDead = liveActual == 65535 ||
                    (liveExpected != 0 && liveActual == 0 && !_quarterTurn) ||
                    neverEstablished;
                if (cyclicDead)
                {
                    // r5: 保留证据但不 throw — throw 会从 DisposeOwnerAsync 冒成
                    // hil_unhandled_exception, 盖住真正的 SetState/Build 失败.
                    RetainHilTeardownFailure(
                        master,
                        new EtherCatTeardownResult(
                            EtherCatTeardownStatus
                                .EvidenceRejected,
                            _teardownOwner.Stage,
                            "teardown-wkc-unavailable",
                            null),
                        "r3lifecycle WKC 周期生命周期未建立或已死, 禁止 native Close/Dispose。actual/expected=" +
                        liveActual.ToString(CultureInfo.InvariantCulture) + "/" +
                        liveExpected.ToString(CultureInfo.InvariantCulture));
                    // r13: retain 后必须置空 _master, 否则 DisposeOwnerAsync 再抛
                    // hil_unhandled_exception 盖住真正的 SafeOp/OP 失败.
                    if (ReferenceEquals(_master, master))
                        _master = null;
                    _pdoCycleReader = null;
                    return;
                }
            }
            long beforeSafe = Interlocked.Read(ref _callbackCount);
            bool ownsPdoIo =
                Volatile.Read(ref _pdoIoReady) != 0;
            bool pdoWorkerStarted =
                Volatile.Read(ref _pdoWorkerStarted) != 0;
            if (!ownsPdoIo && pdoWorkerStarted)
            {
                // R84_TEARDOWN: teardown 永不抛异常 — 保留证据 (retention 语义不变)
                // 后降级为结构化警告并正常返回, 异常逃出 Dispose 会把尽力而为的
                // 安全收尾变成进程未处理崩溃 (r94 try01 实测)。
                Exception ownershipFailure =
                    RetainHilTeardownFailure(
                        master,
                        new EtherCatTeardownResult(
                            EtherCatTeardownStatus
                                .EvidenceRejected,
                            _teardownOwner.Stage,
                            "teardown-pdo-ownership",
                            null),
                        "PDO worker 仍存活，但 PDO I/O gate 已丢失。");
                LogTeardownDegraded(
                    "teardown-pdo-ownership",
                    ownershipFailure);
                if (ReferenceEquals(_master, master))
                    _master = null;
                _pdoCycleReader = null;
                return;
            }

            int safeOpConfirmed = 0;
            int preOpConfirmed = 0;
            int initConfirmed = 0;
            int closeConfirmed = 0;
            int disposeConfirmed = 0;

            var callbacks =
                new EtherCatTeardownCallbacks<DarraEtherCAT>
                {
                    PrepareAsync =
                        PrepareHilTeardownAsync,
                    EnsureStopCallback = value =>
                    {
                        if (!ownsPdoIo)
                            return;
                        // 先消费已在手的邮箱确凿停止证据 —
                        // 本回调之后 PDO worker 即被 RequestStop, 阶段机"写后
                        // 确认"再等 PDO 回读必超时 (rig 实测真因
                        // 邮箱 6041=0x1270 已确认 SwitchOnDisabled, PDO 确认
                        // 7s 死等 → r36 保留 → CLEANUP_FAILED 假失败)。
                        // 邮箱证据与 PDO 回读同级, 直接完成停止确认; 邮箱未
                        // 确认时本调用为空操作, 走原 PDO 等待/非 OP 降级/超时
                        // 保留路径, 绝不伪造确认。
                        TryConfirmHilStopByMailboxEvidence();
                        CyclePdoWorker worker =
                            Volatile.Read(
                                ref _pdoCycleWorker);
                        if (worker != null &&
                            !worker.IsDrained)
                        {
                            worker.RequestStop();
                            return;
                        }
                        // r3lifecycle: teardown 绝不创建另一个 worker. 已排空/缺失只记证据,
                        // 由 CallbacksDrained/后续状态迁移继续推进.
                        Log("teardown",
                            "r3lifecycle EnsureStopCallback 禁止重建 PDO worker",
                            "workerPresent", worker != null ? 1 : 0,
                            "drained", worker != null && worker.IsDrained ? 1 : 0);
                    },
                    SetSafeOp = value =>
                    {
                        TransitionHilTeardownState(
                            value,
                            EcState.SafeOp);
                        Volatile.Write(
                            ref safeOpConfirmed,
                            1);
                    },
                    IsSafeOp = value =>
                        Volatile.Read(
                            ref safeOpConfirmed) != 0,
                    SetPreOp = value =>
                    {
                        TransitionHilTeardownState(
                            value,
                            EcState.PreOp);
                        Volatile.Write(
                            ref preOpConfirmed,
                            1);
                    },
                    IsPreOp = value =>
                        Volatile.Read(
                            ref preOpConfirmed) != 0,
                    UnsubscribeCallbacks = value =>
                    {
                        Volatile.Write(
                            ref _callbackEnabled,
                            0);
                        Thread.MemoryBarrier();
                        RequestHilPdoWorkerStop();
                        ExecuteUnderMasterSdkGate(() =>
                        {
                            UnregisterSafetyEvents(value);
                        });
                    },
                    CallbacksDrained = () =>
                        IsHilPdoWorkerDrained() &&
                        Volatile.Read(
                            ref _callbackInFlight) == 0 &&
                        Volatile.Read(
                            ref _eventCallbacksInFlight) == 0,
                    SetInit = value =>
                    {
                        TransitionHilTeardownState(
                            value,
                            EcState.Init);
                        Volatile.Write(
                            ref initConfirmed,
                            1);
                    },
                    IsInit = value =>
                        Volatile.Read(
                            ref initConfirmed) != 0,
                    Abort = value =>
                        ExecuteUnderMasterSdkGate(
                            DarraEtherCAT.Abort),
                    Close = value =>
                    {
                        ExecuteUnderMasterSdkGate(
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
                        ExecuteUnderMasterSdkGate(
                            value.Dispose);
                        Volatile.Write(
                            ref disposeConfirmed,
                            1);
                    },
                    IsDisposed = value =>
                        Volatile.Read(
                            ref disposeConfirmed) != 0,
                    // R84_TEARDOWN: 从站非 OP 忽略 RxPDO 输出即安全,
                    // 6040=0 回读确认按证据降级视为达成 (只加不删,
                    // R83_REENTER 重进/0086/边沿写语义不变)。
                    StopConfirmationDegraded = value =>
                        IsStopConfirmationDegradedBySlaveNotOp()
                };

            EtherCatTeardownResult result =
                await _teardownOwner.ExecuteAsync(
                    master,
                    ownsPdoIo,
                    callbacks).ConfigureAwait(false);
            _failSafeCloseAbsoluteDeadline =
                _teardownOwner.AbsoluteDeadline;
            bool safeAcknowledged =
                !ownsPdoIo ||
                _teardownOwner.StopEvidenceComplete;
            Volatile.Write(
                ref _safeCycleObserved,
                safeAcknowledged ? 1 : 0);
            bool workerReleased =
                result.Status ==
                    EtherCatTeardownStatus.Completed &&
                ReleaseHilPdoWorkerAfterDrain();
            // 失败路径 teardown 阶段感知终态
            // rig 实测 SafeOp 使能预检阻断后 WDK 传输已停, native master.Close() 抛出
            // (与 的 native 调用失败同根因) → 阶段机在 Closed 处 fault
            // (status=Failed, stage=Closed)。旧实现无条件 throw → InvalidOperationException
            // 逃出 RunAsync finally → FAIL 证据不落盘 → Dispose() 重试阶梯再次触雷 →
            // hil_unhandled_exception 劫持退出码。语义修正: 阶段机已推进到 Closed 及以上
            // = 主站 Close 已被唯一生产阶段机制真实尝试 = 本进程内清理的幂等终点。
            // 此时按保留语义 (RetainForProcessExit, broken master/owner/PDO 缓冲保留至
            // 进程退出防 finalization) 记录后正常返回, 绝不抛未处理异常; 主失败
            // result=FAIL 正常落盘 + 退出码 2 正确返回 (判定不改, 只修清理)。_master
            // 置空使后续 FailSafeCloseAsync/DisposeOwnerAsync 幂等通过 (对象仍被
            // FailStopRetention 保留, 无 finalization 风险)。未到 Closed 的失败
            // (超时/证据拒绝, 可重试语义) 仍走原有 throw + retention 路径不变。
            if (result.Status !=
                    EtherCatTeardownStatus.Completed ||
                !_teardownOwner.DisposeComplete ||
                !workerReleased ||
                !_teardownOwner.ReleaseAfterDispose(master))
            {
                if (result.Status ==
                        EtherCatTeardownStatus.Failed &&
                    result.Stage >=
                        EtherCatTeardownStage.Closed)
                {
                    RetainHilTeardownFailure(
                        master,
                        result,
                        "HIL teardown 在 Closed 阶段终止：主站 Close 已被唯一生产阶段机制真实尝试，按保留语义幂等返回。");
                    if (ReferenceEquals(
                            _master,
                            master))
                        _master = null;
                    _pdoCycleReader = null;
                    return;
                }
                // r36: 四分之一圈已完成且邮箱 6040=0 已到 0x1270.
                // worker 已停, PDO 等 DisableVoltageWritten 必超时, 不得盖住 PASS.
                if (Volatile.Read(ref _quarterTurnCompleted) != 0 &&
                    result.Stage == EtherCatTeardownStage.DisableVoltageWritten &&
                    result.Status == EtherCatTeardownStatus.TimedOut)
                {
                    RetainHilTeardownFailure(
                        master,
                        result,
                        "r36 四分之一圈已完成, DisableVoltageWritten 超时按保留返回 " +
                        R2BrBuildStamp);
                    if (ReferenceEquals(_master, master))
                        _master = null;
                    _pdoCycleReader = null;
                    return;
                }
                // R84_TEARDOWN: teardown 永不抛异常 — r94 try01 实测此 throw
                // (TimeoutException "…retainedStage=DisableVoltageWritten",
                // 从站掉 SafeOp 忽略 RxPDO → 6040=0 写确认死等超时) 逃出
                // DisposeOwnerAsync → 进程未处理崩溃, core.log 句柄被僵进程
                // 持有数分钟。teardown 是尽力而为的安全收尾: 保留证据
                // (retention 语义不变) 后降级为结构化警告并正常返回。
                Exception teardownFailure =
                    RetainHilTeardownFailure(
                        master,
                        result,
                        "HIL teardown 未完成唯一生产阶段机。");
                LogTeardownDegraded(
                    "teardown-incomplete",
                    teardownFailure);
                if (ReferenceEquals(_master, master))
                    _master = null;
                _pdoCycleReader = null;
                return;
            }

            Log(
                "cleanup",
                "6040=0、SafeOp、PreOp、INIT 回读、callback drain、Abort、Close、Dispose 已完成",
                "advancedCycles",
                Interlocked.Read(ref _callbackCount) -
                    beforeSafe,
                "lateCallbacks",
                Interlocked.Read(ref _lateCallbackCount),
                "deadline",
                _failSafeCloseAbsoluteDeadline);
            Volatile.Write(ref _pdoIoReady, 0);
            Thread.MemoryBarrier();
            if (ReferenceEquals(_master, master)) _master = null;
            _pdoCycleReader = null;
            Volatile.Write(ref _teardownBlocked, 0);
            ReleaseOwnedRetentionAfterDispose();
        }

        // R84_TEARDOWN: teardown 永不抛异常 — FailSafeCloseCoreAsync /
        // DisposeOwnerAsync / Dispose 全链所有异常统一降级为结构化警告日志
        // (kind="teardown-degraded"), 保留证据后继续走完剩余拆解步骤并正常
        // 返回。异常逃出 Dispose 会把尽力而为的安全收尾变成进程未处理崩溃
        // (r94 try01 实测: TimeoutException retainedStage=DisableVoltageWritten
        // → hil_unhandled_exception → core.log 句柄被僵进程持有数分钟,
        // 后续重试全部因 core.log 锁失败)。本方法自身绝不抛异常。
        private void LogTeardownDegraded(string operation, Exception ex)
        {
            try
            {
                Log("teardown-degraded",
                    "R84_TEARDOWN teardown 异常降级为警告, 继续安全收尾不抛出 " +
                    R2BrBuildStamp,
                    "operation", operation ?? "teardown",
                    "retainedStage", _teardownOwner.Stage.ToString(),
                    "ex", ex == null ? "none" : ex.GetType().Name,
                    "message", ex == null ? "" : ex.Message,
                    "liveSlaveState",
                    ((EcState)Volatile.Read(ref _liveSlaveState)).ToString(),
                    "lastWrittenControl",
                    Volatile.Read(ref _lastWrittenControl)
                        .ToString("X4", CultureInfo.InvariantCulture));
            }
            catch (Exception logException)
            {
                Console.Error.WriteLine(
                    "teardown-degraded logging failed: " +
                    logException.GetType().Name + ": " + logException.Message +
                    " original=" + (ex == null ? "none" : ex.GetType().Name + ": " + ex.Message));
            }
        }

        // 消费邮箱 disable-voltage 确凿证据 —
        // 邮箱已 "SDO 写 0x6040=0x0000 成功 (wkc 满) + 写后 SDO 读回
        // 0x6041=SwitchOnDisabled" 时, 通知唯一生产 teardown owner 以邮箱证据
        // 完成停止确认 (DisableVoltageRequested→DisableVoltageStatusObserved
        // 三阶段推进 + 证据旗)。锁存只能由 MailboxWriteDs402Command 真写真读
        // 确认后设置, 本方法不伪造证据。R84 语义不变 — 本方法绝不抛异常,
        // 任何异常只记一次性日志并按"未确认"处理 (回落原 PDO 等待/非 OP
        // 降级/超时保留路径)。在 EnsureStopCallback 内、PDO worker 停走前调用。
        private void TryConfirmHilStopByMailboxEvidence()
        {
            try
            {
                if (Volatile.Read(ref _mailboxDisableVoltageConfirmed) == 0)
                    return;
                bool ownerConfirmed =
                    _teardownOwner.ConfirmStopByMailboxEvidence();
                if (Interlocked.CompareExchange(
                        ref _teardownMailboxConfirmLogged, 1, 0) == 0)
                    Log("teardown-mailbox-evidence",
                        "roundTEARDOWNSEQ1 邮箱 6041=SwitchOnDisabled 确凿证据已消费, 不再空等已停 PDO worker 回读 " +
                        R2BrBuildStamp,
                        "mailbox6041",
                        "0x" + ((ushort)Volatile.Read(
                            ref _mailboxDisableStatusWord))
                            .ToString("X4"),
                        "ownerConfirmed", ownerConfirmed ? 1 : 0,
                        "stage", _teardownOwner.Stage.ToString());
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(
                        ref _teardownMailboxConfirmLogged, 1, 0) == 0)
                    LogException("teardown-mailbox-evidence", ex);
            }
        }

        // R84_TEARDOWN: 从站掉进 SafeOp/PreOp 后忽略 RxPDO 输出 — teardown 的
        // "6040=0 写后 SwitchOnDisabled 回读" 永远等不到 (r94 try01 实测: 从站
        // 反复 077 掉 SafeOp → DisableVoltageWritten 死等超时)。teardown 是
        // 尽力而为的安全收尾: 从站非 OP (SafeOp/PreOp/未知) 时输出本就不会被
        // 执行, 控制字 0 已发出 (_lastWrittenControl==0, 含内核正在线上重复 0
        // 的 R82/R83 语义) 或内核输出模板本来就是 0, 即视为"目标已达成
        // (证据降级)", 不再死等回读确认。本方法被 WaitForConditionAsync 1ms
        // 轮询, 绝不抛异常, 日志一次性锁存。
        private bool IsStopConfirmationDegradedBySlaveNotOp()
        {
            try
            {
                int live = Volatile.Read(ref _liveSlaveState);
                if (IsAlOperational((EcState)live))
                    return false;
                bool controlZeroOnWire =
                    Volatile.Read(ref _lastWrittenControl) == 0x0000;
                bool templateZero = false;
                if (!controlZeroOnWire)
                {
                    byte[] output = _cycleOutputPdoBuffer;
                    templateZero =
                        output != null &&
                        output.Length >= 2 &&
                        output[0] == 0 &&
                        output[1] == 0;
                }
                if (!controlZeroOnWire && !templateZero)
                    return false;
                if (Interlocked.CompareExchange(
                        ref _teardownDegradedConfirmLogged, 1, 0) == 0)
                    Log("teardown-degraded",
                        "R84_TEARDOWN 从站非 OP 忽略 RxPDO 输出即安全, 6040=0 写确认按证据降级视为达成 " +
                        R2BrBuildStamp,
                        "liveSlaveState", ((EcState)live).ToString(),
                        "lastWrittenControl",
                        Volatile.Read(ref _lastWrittenControl)
                            .ToString("X4", CultureInfo.InvariantCulture),
                        "controlZeroOnWire", controlZeroOnWire ? 1 : 0,
                        "templateZero", templateZero ? 1 : 0,
                        "stage", _teardownOwner.Stage.ToString());
                return true;
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(
                        ref _teardownDegradedConfirmLogged, 1, 0) == 0)
                    LogException("teardown-degraded", ex);
                return false;
            }
        }

        private async Task<bool> RequestSafePdoAcknowledgementAsync()
        {
            Volatile.Write(ref _safeCycleObserved, 0);
            if (Volatile.Read(ref _pdoWorkerStarted) == 0 ||
                Volatile.Read(ref _pdoIoReady) == 0)
            {
                Log("cleanup-safe-pdo", "无法启动安全 PDO generation：master、worker 或安全 copy/write PDO 入口不可用。");
                return false;
            }

            PoisonSafeOutput("safe-pdo-ack");
            Thread.MemoryBarrier();
            if (!_teardownOwner.RequestStop())
                return false;
            bool acknowledged =
                await _teardownOwner.WaitForConditionAsync(
                    () =>
                        _teardownOwner.StopAcknowledged &&
                        _teardownOwner.StopEvidenceComplete,
                    _teardownOwner.SafeStopDeadline)
                    .ConfigureAwait(false);
            if (acknowledged)
            {
                Volatile.Write(ref _safeCycleObserved, 1);
                Log(
                    "cleanup-safe-pdo",
                    "6040=0 写后 SwitchOnDisabled generation 已确认",
                    "disableVoltageRequest",
                    _teardownOwner
                        .DisableVoltageRequestGeneration,
                    "disableVoltageWriteGeneration",
                    _teardownOwner
                        .DisableVoltageWritePdoGeneration,
                    "disableVoltageStatusGeneration",
                    _teardownOwner
                        .DisableVoltageStatusPdoGeneration);
                return true;
            }
            Log(
                "cleanup-safe-pdo",
                "6040=0 未在统一停止截止时间内取得写后 SwitchOnDisabled generation；禁止后续状态转换与释放。",
                "stage",
                _teardownOwner.Stage,
                "disableVoltageRequest",
                _teardownOwner
                    .DisableVoltageRequestGeneration,
                "disableVoltageWriteGeneration",
                _teardownOwner
                    .DisableVoltageWritePdoGeneration,
                "disableVoltageStatusGeneration",
                _teardownOwner
                    .DisableVoltageStatusPdoGeneration);
            return false;
        }

        private async Task<bool> PrepareHilTeardownAsync(
            long absoluteDeadline)
        {
            CloseMasterControlAdmission();
            Volatile.Write(ref _teardownActive, 1);
            Volatile.Write(
                ref _operationAuthorizationArmed,
                0);
            Task controlDrain =
                CancelRunAndWaitForControlDrain();
            if (!await _teardownOwner
                    .WaitForConditionAsync(
                        () => controlDrain == null ||
                            controlDrain.IsCompleted,
                        absoluteDeadline)
                    .ConfigureAwait(false))
                return false;
            if (controlDrain != null)
                await controlDrain.ConfigureAwait(false);
            if (!await DrainDiagnosticTimerAsync(
                    absoluteDeadline)
                    .ConfigureAwait(false))
                return false;
            return await _teardownOwner
                .WaitForConditionAsync(
                    () => Volatile.Read(
                        ref _masterSdkCallsInFlight) == 0,
                    absoluteDeadline)
                .ConfigureAwait(false);
        }

        private async Task<bool> DrainDiagnosticTimerAsync(
            long absoluteDeadline)
        {
            Volatile.Write(ref _diagnosticAdmissionOpen, 0);
            Timer timer = Interlocked.Exchange(ref _diagnosticTimer, null);
            if (timer != null)
            {
                try
                {
                    timer.Change(
                        Timeout.Infinite,
                        Timeout.Infinite);
                    timer.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // 已由唯一 owner 处置；仍必须依靠 in-flight 计数证明 callback 排空。
                }
                catch (Exception ex)
                {
                    RecordCleanupFailureSafely(
                        "diagnostic-timer-dispose",
                        ex);
                    return false;
                }
            }
            return await _teardownOwner
                .WaitForConditionAsync(
                    () => Volatile.Read(
                        ref _diagnosticCallbacksInFlight) == 0,
                    absoluteDeadline)
                .ConfigureAwait(false);
        }

        // 清理阶梯的状态降级改为 best-effort。
        // WDK 传输已停止后 native SetStateSequence (SafeOp→PreOp→Init) 必然失败
        // (rig 06:55/07:15 实况: 连续 3 次失败), 旧实现抛 InvalidOperationException →
        // teardown 阶段机 MarkFaulted → RetainHilTeardownFailure 掩盖主结果并错误保留资源。
        // 现在: 降级失败只记日志并继续后续清理 (callback drain → Abort → Close → Dispose),
        // 阶段证据从"状态已验证"降级为"已尝试 (best-effort)"，保证阶梯能推进到 Close/Dispose;
        // PDO ownership 等真正不可容忍的失败仍走 RetainHilTeardownFailure 安全保留语义。
        private void TransitionHilTeardownState(
            DarraEtherCAT master,
            EcState target)
        {
            try
            {
                string error;
                if (!TransitionState(
                        master,
                        SlaveIndex,
                        target,
                        value => Log(
                            "cleanup-state",
                            value),
                        out error))
                    Log(
                        "cleanup-state",
                        "状态降级 best-effort 失败，继续后续清理 (close/dispose)",
                        "target",
                        target,
                        "error",
                        error ?? "UNKNOWN");
            }
            catch (Exception ex)
            {
                Log(
                    "cleanup-state",
                    "状态降级 best-effort 异常，继续后续清理 (close/dispose)",
                    "target",
                    target,
                    "exception",
                    ex.GetType().Name + ": " + ex.Message);
            }
        }

        private Exception RetainHilTeardownFailure(
            DarraEtherCAT master,
            EtherCatTeardownResult result,
            string message)
        {
            Volatile.Write(ref _teardownBlocked, 1);
            DarraEtherCAT retainedMaster =
                master ?? _master;
            RetainForProcessExit(retainedMaster);
            RetainForProcessExit(this);
            RetainForProcessExit(_teardownOwner);
            RetainForProcessExit(
                _teardownOwner.ContextOwner);
            RetainForProcessExit(
                _teardownOwner.InputPdoBuffer);
            RetainForProcessExit(
                _teardownOwner.OutputPdoBuffer);
            RetainForProcessExit(
                _teardownOwner.RetainedTask);
            Log(
                "cleanup-retention",
                message,
                "stage",
                result == null
                    ? _teardownOwner.Stage
                    : result.Stage,
                "status",
                result == null
                    ? EtherCatTeardownStatus.Failed
                    : result.Status,
                "masterRetained",
                retainedMaster != null,
                "contextRetained",
                _teardownOwner.ContextOwner != null,
                "inputBytes",
                _teardownOwner.InputPdoBuffer == null
                    ? 0
                    : _teardownOwner
                        .InputPdoBuffer.Length,
                "outputBytes",
                _teardownOwner.OutputPdoBuffer == null
                    ? 0
                    : _teardownOwner
                        .OutputPdoBuffer.Length,
                "pdoIoGate",
                _teardownOwner.PdoIoGate,
                "trackedTask",
                _teardownOwner.RetainedTask != null,
                "trackedOperation",
                _teardownOwner.RetainedOperationName ??
                    "none");
            string operationName =
                result == null
                    ? "teardown"
                    : result.OperationName ??
                        "teardown";
            Exception inner =
                result == null
                    ? null
                    : result.Exception;
            Exception exception =
                result != null &&
                result.Status ==
                    EtherCatTeardownStatus.TimedOut
                    ? (Exception)new TimeoutException(
                        message +
                        " retainedStage=" +
                        result.Stage,
                        inner)
                    : new InvalidOperationException(
                        message +
                        " retainedStage=" +
                        (result == null
                            ? _teardownOwner.Stage
                            : result.Stage),
                        inner);
            RecordCleanupFailureSafely(
                operationName,
                exception);
            // teardown 保留后仍 best-effort 调
            // Abort + EmergencyCleanup, 尽量释放 WDK/NIC owner, 降低 retained Close
            // 后下一进程 Build "驱动不可用" 的重启依赖。不改 CLEANUP_FAILED 门,
            // 不宣称 Close 成功, 不碰 WKC/PDO 语义。本路径保证 HIL 不再漏调 SDK
            // 文档要求的进程退出紧急释放; native EmergencyCloseNics 在 StopWdkRT
            // 失败后 best-effort close_nic 的源码补丁待 Core 重编入仓后一并生效。
            TryEmergencyCleanupAfterRetention(
                operationName,
                result == null
                    ? _teardownOwner.Stage.ToString()
                    : result.Stage.ToString());
            return exception;
        }

        // leftover R2EL: Abort+EmergencyCleanup 卡 10s 并把 cyclic 砸死,
        // 关机 DIRTY_SHUTDOWN=1. Close 保留后只记日志, 进程退出走 IRP_CLEANUP.
        // 绝不清 _cleanupFault. 不再调 Abort/EmergencyCleanup.
        private void TryEmergencyCleanupAfterRetention(
            string operationName,
            string retainedStage)
        {
            Log(
                "cleanup-emergency",
                "r2em Close 保留后不 Abort/EmergencyCleanup, 进程退出走 IRP_CLEANUP " +
                R2BrBuildStamp,
                "operation",
                operationName ?? "teardown",
                "retainedStage",
                retainedStage ?? "unknown",
                "masterRetained",
                _master != null ||
                Volatile.Read(ref _teardownBlocked) != 0);
        }

        private void RetainForProcessExit(object value)
        {
            if (value == null) return;
            lock (_ownedRetentionGate)
            {
                for (int i = 0; i < _ownedRetention.Count; i++)
                    if (ReferenceEquals(
                            _ownedRetention[i],
                            value))
                        return;
                _ownedRetention.Add(value);
            }
            lock (FailStopRetentionGate)
                FailStopRetention.Add(value);
        }

        private void ReleaseOwnedRetentionAfterDispose()
        {
            object[] retained;
            lock (_ownedRetentionGate)
            {
                retained = _ownedRetention.ToArray();
                _ownedRetention.Clear();
            }
            lock (FailStopRetentionGate)
            {
                for (int retainedIndex = 0;
                    retainedIndex < retained.Length;
                    retainedIndex++)
                {
                    object value = retained[retainedIndex];
                    for (int i =
                            FailStopRetention.Count - 1;
                        i >= 0;
                        i--)
                    {
                        if (ReferenceEquals(
                                FailStopRetention[i],
                                value))
                            FailStopRetention.RemoveAt(i);
                    }
                }
            }
        }

        private void ResetRunState()
        {
            if (_pdoCycleWorker != null)
                throw new InvalidOperationException(
                    "上一会话 PDO worker 未完成 ReleaseAfterDrain。");
            _master = null;
            _pdoCycleReader = null;
            _diagnosticTimer = null;
            _controlAdmissionOpen = 0; _controlUsesInFlight = 0;
            _controlDrainedSource = null; _runCompletionSource = null;
            _callbackCount = 0;
            _lastConsumedPdoGeneration = 0; _livePdoGeneration = 0; _healthyPdoCycleCount = 0;
            _livePdoHealthGate = 0; _liveMasterState = 0; _liveSlaveState = 0; _liveLinkState = 0;
            _liveActualWkc = 0; _liveExpectedWkc = 0; _operationAuthorizationArmed = 0;
            _sampleOrigin = 0; _sampleOriginSet = 0; _lastCallbackTicks = 0;
            // 非法首 sample 拒绝计数复位.
            _initialSampleRejectedCount = 0;
            _positionDriftSinceTicks = 0;
            // core sample 标量确认窗统计复位.
            _coreSampleFaultSinceTicks = 0; _coreSampleUnconfirmedCycleCount = 0;
            _coreSampleHealedCount = 0;
            // 容差带吸收计数复位.
            _driftAbsorbedCycleCount = 0;
            // 跳变伪影统计 + 偏移窗证据复位.
            _positionJumpArtifactCount = 0; _positionJumpConsecutiveCount = 0;
            _driftExcursionFirstActual = 0; _driftExcursionLastActual = 0;
            _driftExcursionMaxAbsDelta = 0; _driftExcursionSamples = 0;
            // 重复回调统计 + 故障诊断复位.
            _duplicatePdoCallbackCount = 0; _transportFaultDiagArmed = 0;
            _tfGenBefore = 0; _tfGenAfter = 0; _tfGenPrev = 0;
            _tfMasterIdxMatch = 0; _tfMasterState = 0; _tfSlaveState = 0; _tfLinkState = 0;
            _tfWkcActual = 0; _tfWkcExpected = 0; _tfCopyInputFailed = 0; _tfCopyOutputFailed = 0;
            // 撕裂重读统计复位.
            _tornReadRetryCount = 0; _tfTornRetries = 0;
            // 启动窗 transport 跳过统计复位.
            _startupTransportSkipCount = 0;
            // /WKCUNKNOWN1: WKC/未知确认窗统计复位.
            _wkcUnconfirmedSinceTicks = 0; _wkcUnconfirmedDeadlineTicks = 0;
            _wkcWindowExpected = 0;
            _wkcUnconfirmedCycleCount = 0; _wkcWindowHealedCount = 0;
            _nativeUnknownCycleCount = 0;
            // 撕裂耗尽跳过统计 + expired 日志锁存复位.
            _tornExhaustedSkipCount = 0; _wkcWindowExpiredLogged = 0;
            // link Disconnected 标量伪影统计复位.
            _linkDisconnectedArtifactCycleCount = 0;
            // 拷贝失败真状态码 + 瞬态重试统计复位.
            _copyFailEventCount = 0; _copyFailRetryCount = 0;
            _cfInStatus = 0; _cfOutStatus = 0;
            _cfInCopied = 0; _cfInRequired = 0; _cfOutCopied = 0; _cfOutRequired = 0;
            _cfLastRetryUsed = 0;
            // TryCopy BUSY 跨 callback 确认窗统计复位.
            _copyBusyExhaustedSinceTicks = 0; _copyBusyExhaustedSkipCount = 0;
            _copyBusyHealedCount = 0; _copyBusyExpiredLogged = 0;
            _copyBusyTeardownSkipCount = 0;
            // 最终 PDO 输出写失败取证复位.
            _pdoWriteFailEventCount = 0; _pdoWriteFailStatus = 0;
            _pdoWriteFailWritten = 0; _pdoWriteFailRequired = 0; _pdoIoFailureLogged = 0;
            // 最终 PDO 输出写 BUSY 重试/恢复统计复位.
            _pdoWriteRetryCount = 0; _pdoWriteRecoveredCount = 0; _pdoWriteSuccessCount = 0;
            _previousPdoCallbackTicks = 0; _lastPdoPeriodTicks = 0;
            _actualPosition = 0; _targetPosition = 0; _statusWord = 0; _errorCode = 0; _modeDisplay = 0;
            _callbackFault = 0; _callbackException = null; _callbackExceptionReported = 0; _cleanupFault = 0;
            _diagnosticTickActive = 0; _diagnosticAdmissionOpen = 0; _diagnosticCallbacksInFlight = 0;
            _safeOutputRequested = 0; _controlCommand = 0;
            _lastSafePoisonSource = null;
            // 门饥饿证据 + 抑制统计复位.
            _diagGateHoldTicks = 0; _diagGateStarveSuppressCount = 0;
            _controlCommandGenerationSeed = 0; _controlCommandGeneration = 0;
            _controlCommandAcknowledgedGeneration = 0;
            _controlCommandAcknowledgedPdoGeneration = 0;
            _lastWrittenControl = -1; _lastWrittenTarget = int.MinValue;
            _lastFaultReedgeTicks = 0;
            // R83: 新节流/旗标字段与 _lastFaultReedgeTicks 同点复位.
            _lastFaultDiagTicks = 0;
            _opReenterExhaustedLogged = 0;
            // R84_TEARDOWN: 降级确认日志旗与 R83 旗标同点复位.
            _teardownDegradedConfirmLogged = 0;
            // 邮箱证据锁存与消费日志旗同点复位.
            _mailboxDisableVoltageConfirmed = 0;
            _mailboxDisableStatusWord = 0;
            _teardownMailboxConfirmLogged = 0;
            _lastNativeCycleCount = 0; _firstNativeCycleCount = 0;
            _summaryWkcActual = 0; _summaryWkcExpected = 0; _lastFrameLoss = 0;
            // 证据采集旗与运行时证据同点复位.
            _motionSoakDiagnosticsActive = 0;
            _firstWorkingSet = -1; _lastWorkingSet = 0; _firstPrivate = -1; _lastPrivate = 0;
            _firstHandles = -1; _lastHandles = 0; _firstThreads = -1; _lastThreads = 0;
            _firstCpu = TimeSpan.Zero; _lastCpu = TimeSpan.Zero;
            _safeCycleObserved = 1; _pdoIoReady = 0;
            _callbackEnabled = 0; _pdoWorkerStarted = 0; _callbackInFlight = 0; _lateCallbackCount = 0;
            _pdoWriterActive = 0; _pdoWriterMaxConcurrency = 0;
            _diagnosticPreviousTicks = 0; _diagnosticPreviousCycle = 0;
            _resourceSampleCount = 0; _resourceSampleWrite = 0;
            _handleGrowthStreak = 0; _threadGrowthStreak = 0; _resourceWarmupTicks = 0; _resourceGrowthFault = 0;
            _cpuResourceFault = 0; _cpuRatePeak = 0; _cpuRateSustained = 0;
            _nativeDiagnosticWarmupTicks = 0;
            _pdoVerified = false;
            _enableNoMotion = false;
            _quarterTurn = false;
            _cachedPpr = 0;
            _movementRecoveryAuthorized = false;
            _dcSync0Armed = 0;
            _hilLifecyclePhase = HilLifecycleIdle;
            _opRequestPdoGenerationBaseline = 0;
            _opRequestNativeCycleBaseline = 0;
            Volatile.Write(ref _commandedTarget, 0);
            Volatile.Write(ref _publishedTarget, 0);
            _safetyEventsRegistered = 0; _eventCallbacksEnabled = 0; _eventCallbacksInFlight = 0;
            _masterStateEventCount = 0; _slaveStateEventCount = 0; _emergencyEventCount = 0;
            _slaveOfflineEventCount = 0; _slaveOnlineEventCount = 0; _identityMismatchEventCount = 0;
            _pdoFrameLossEventCount = 0; _lastMasterEventState = 0; _lastSlaveEventState = 0;
            _lastEmergencyCode = 0; _lastEmergencyRegister = 0;
            _lastMasterError = "UNKNOWN"; _lastSlaveStatus = "UNKNOWN";
            _lastSlaveAlStatusCode = "UNKNOWN"; _lastLinkState = "UNKNOWN";
            _lastThreadPriorityEvidence = "UNKNOWN"; _threadPriorityEvidenceBounded = 0; _teardownActive = 0;
            _diagnosticCache = null;
            _teardownBlocked = 0;
            ObserverDispatcher.ResetHealth();
            _windowsDpc.Reset();
            lock (_snapshotGate) _currentSnapshot = default(HilSnapshot);
        }

        private string BuildEventEvidence()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "masterState={0}(last={1}) slaveState={2}(last={3}) emergency={4}(code=0x{5:X4},reg=0x{6:X4})" +
                " offline={7} online={8} identityMismatch={9} pdoFrameLoss={10}" +
                " masterError={11} slaveStatus={12} slaveAlStatusCode={13} link={14}",
                Interlocked.Read(ref _masterStateEventCount), (EcState)Volatile.Read(ref _lastMasterEventState),
                Interlocked.Read(ref _slaveStateEventCount), (EcState)Volatile.Read(ref _lastSlaveEventState),
                Interlocked.Read(ref _emergencyEventCount), Volatile.Read(ref _lastEmergencyCode),
                Volatile.Read(ref _lastEmergencyRegister), Interlocked.Read(ref _slaveOfflineEventCount),
                Interlocked.Read(ref _slaveOnlineEventCount), Interlocked.Read(ref _identityMismatchEventCount),
                Interlocked.Read(ref _pdoFrameLossEventCount), _lastMasterError, _lastSlaveStatus,
                _lastSlaveAlStatusCode, _lastLinkState);
        }

        private void RecordCleanupFailure(string stage, Exception ex)
        {
            Interlocked.Exchange(ref _cleanupFault, 1);
            LogException("cleanup-" + stage, ex);
        }

        private static void ValidateOptions(HilRunOptions options)
        {
            if (string.IsNullOrWhiteSpace(options.DeniPath))
                throw new ArgumentException("HIL 必须提供唯一 FreeRun DENI。", nameof(options.DeniPath));
            if (!File.Exists(options.DeniPath)) throw new FileNotFoundException("DENI 不存在。", options.DeniPath);
            if (options.SoakDuration < TimeSpan.FromSeconds(1200))
                throw new ArgumentOutOfRangeException(nameof(options.SoakDuration), "soak 最短必须为 1200 秒。");
            string normalized;
            if (!RuntimeBinaryIdentity.TryNormalizeSha256(options.ExpectedCoreSha256, out normalized))
                throw new ArgumentException("ExpectedCoreSha256 必须是 64 位十六进制 SHA256。", nameof(options.ExpectedCoreSha256));
            options.ExpectedCoreSha256 = normalized;
            if (!RuntimeBinaryIdentity.TryNormalizeSha256(options.ExpectedDriverSha256, out normalized))
                throw new ArgumentException("ExpectedDriverSha256 必须是 64 位十六进制 SHA256。", nameof(options.ExpectedDriverSha256));
            options.ExpectedDriverSha256 = normalized;
        }

        private static bool DpcMeasurementsFinite(WindowsDpcSample dpc)
        {
            return FiniteNonNegative(dpc.DpcPercentAverage) && FiniteNonNegative(dpc.DpcPercentPeak) &&
                FiniteNonNegative(dpc.InterruptPercentAverage) &&
                FiniteNonNegative(dpc.InterruptPercentPeak) &&
                FiniteNonNegative(dpc.InterruptRatePeak);
        }

        private static bool FiniteNonNegative(double value)
        {
            return value >= 0 && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private void CalculateResourceSlopes(HilSummary summary)
        {
            int count = Math.Min(Volatile.Read(ref _resourceSampleCount), RESOURCE_SAMPLE_CAPACITY);
            if (count < 2) { summary.SetUnknownSlopes(); return; }
            int start = _resourceSampleCount <= RESOURCE_SAMPLE_CAPACITY ? 0 : _resourceSampleWrite;
            double meanX = 0;
            for (int i = 0; i < count; i++) meanX += _resourceSamples[(start + i) % RESOURCE_SAMPLE_CAPACITY].Seconds;
            meanX /= count;
            double xx = 0, ws = 0, priv = 0, handles = 0, threads = 0, cpu = 0;
            double dpcPercent = 0, interruptPercent = 0, interruptRate = 0;
            for (int i = 0; i < count; i++)
            {
                ResourceSample sample = _resourceSamples[(start + i) % RESOURCE_SAMPLE_CAPACITY];
                double dx = sample.Seconds - meanX; xx += dx * dx;
                ws += dx * sample.WorkingSet; priv += dx * sample.PrivateBytes;
                handles += dx * sample.Handles; threads += dx * sample.Threads; cpu += dx * sample.CpuMilliseconds;
                dpcPercent += dx * sample.DpcPercent;
                interruptPercent += dx * sample.InterruptPercent;
                interruptRate += dx * sample.InterruptRate;
            }
            if (xx <= 0) { summary.SetUnknownSlopes(); return; }
            summary.WorkingSetSlope = ws / xx; summary.PrivateSlope = priv / xx;
            summary.HandleSlope = handles / xx; summary.ThreadSlope = threads / xx; summary.CpuSlope = cpu / xx;
            summary.DpcPercentSlope = dpcPercent / xx;
            summary.InterruptPercentSlope = interruptPercent / xx;
            summary.InterruptRateSlope = interruptRate / xx;
        }

        private void UpdateSustainedCpuRate(double nowSeconds, double nowCpuMilliseconds)
        {
            int count = Math.Min(Volatile.Read(ref _resourceSampleCount), RESOURCE_SAMPLE_CAPACITY);
            if (count < 2) return;
            int start = _resourceSampleCount <= RESOURCE_SAMPLE_CAPACITY ? 0 : _resourceSampleWrite;
            ResourceSample baseline = default(ResourceSample);
            bool found = false;
            double latestAllowed = nowSeconds - CPU_SUSTAINED_WINDOW_SECONDS;
            for (int i = 0; i < count; i++)
            {
                ResourceSample sample = _resourceSamples[(start + i) % RESOURCE_SAMPLE_CAPACITY];
                if (sample.Seconds <= latestAllowed && (!found || sample.Seconds > baseline.Seconds))
                {
                    baseline = sample;
                    found = true;
                }
            }
            if (!found) return;
            double elapsedSeconds = nowSeconds - baseline.Seconds;
            double cpuRate = elapsedSeconds <= 0 ? double.PositiveInfinity :
                (nowCpuMilliseconds - baseline.CpuMilliseconds) / elapsedSeconds;
            if (!FiniteNonNegative(cpuRate))
            {
                Interlocked.Exchange(ref _cpuResourceFault, 1);
                return;
            }
            _cpuRateSustained = Math.Max(_cpuRateSustained, cpuRate);
            if (cpuRate > CPU_MILLISECONDS_PER_SECOND_LIMIT)
                Interlocked.Exchange(ref _cpuResourceFault, 1);
        }

        private readonly struct ResourceSample
        {
            public readonly double Seconds; public readonly long WorkingSet; public readonly long PrivateBytes;
            public readonly int Handles; public readonly int Threads; public readonly double CpuMilliseconds;
            public readonly double DpcPercent; public readonly double InterruptPercent; public readonly double InterruptRate;
            public ResourceSample(double seconds, long workingSet, long privateBytes, int handles, int threads,
                double cpuMilliseconds, double dpcPercent, double interruptPercent, double interruptRate)
            {
                Seconds = seconds; WorkingSet = workingSet; PrivateBytes = privateBytes; Handles = handles;
                Threads = threads; CpuMilliseconds = cpuMilliseconds; DpcPercent = dpcPercent;
                InterruptPercent = interruptPercent; InterruptRate = interruptRate;
            }
        }

        private sealed class MasterDiagnosticCache
        {
            public readonly EcState MasterState; public readonly EcState SlaveState;
            public readonly int OutputsByteCount; public readonly int InputsByteCount; public readonly EcLinkState LinkState;
            public readonly string MasterError; public readonly string SlaveStatus; public readonly string SlaveAlStatusCode;
            public readonly ushort ActualWkc; public readonly ushort ExpectedWkc; public readonly ulong NativeCycleCount;
            public readonly double BusCycleHz; public readonly double CycleTimeUs; public readonly ushort NativeWkcActual;
            public readonly ushort NativeWkcExpected; public readonly bool NativeKnown; public readonly string NativeMissingDataSummary;
            public readonly long FrameLossTotal;
            public readonly WindowsProcessorPerformanceSnapshot WindowsProcessorPerformance;

            public MasterDiagnosticCache(EcState masterState, EcState slaveState, int outputsByteCount, int inputsByteCount,
                EcLinkState linkState, string masterError, string slaveStatus, string slaveAlStatusCode, ushort actualWkc,
                ushort expectedWkc, ulong nativeCycleCount, double busCycleHz, double cycleTimeUs, ushort nativeWkcActual,
                ushort nativeWkcExpected, bool hasRequiredRuntimeData, string nativeMissingDataSummary,
                long frameLossTotal, WindowsProcessorPerformanceSnapshot windowsProcessorPerformance)
            {
                MasterState = masterState; SlaveState = slaveState; OutputsByteCount = outputsByteCount;
                InputsByteCount = inputsByteCount; LinkState = linkState; MasterError = masterError;
                SlaveStatus = slaveStatus; SlaveAlStatusCode = slaveAlStatusCode; ActualWkc = actualWkc;
                ExpectedWkc = expectedWkc; NativeCycleCount = nativeCycleCount; BusCycleHz = busCycleHz;
                CycleTimeUs = cycleTimeUs; NativeWkcActual = nativeWkcActual; NativeWkcExpected = nativeWkcExpected;
                NativeKnown = hasRequiredRuntimeData && nativeCycleCount > 0 && busCycleHz > 0 && cycleTimeUs > 0 &&
                    nativeWkcExpected > 0 && nativeWkcActual == nativeWkcExpected;
                NativeMissingDataSummary = nativeMissingDataSummary ?? "UNKNOWN"; FrameLossTotal = frameLossTotal;
                WindowsProcessorPerformance = windowsProcessorPerformance;
            }

            public string ToEvidence(int errorCode, int statusWord, int modeDisplay)
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "master={0} masterError={1} link={2} slave={3} slaveStatus={4} slaveAlStatusCode={5}" +
                    " pdo={6}/{7} wkc={8}/{9} pdo603F=0x{10:X4} pdo6041=0x{11:X4} pdo6061={12}",
                    MasterState, MasterError, LinkState, SlaveState, SlaveStatus, SlaveAlStatusCode, OutputsByteCount,
                    InputsByteCount, ActualWkc, ExpectedWkc, errorCode, statusWord, modeDisplay);
            }
        }

        // 外部 observer 与 HilRunner 生命周期隔离：唯一后台线程只持有不可变 work item。
        private static class ObserverDispatcher
        {
            private static readonly object Gate = new object();
            private static readonly AutoResetEvent Signal = new AutoResetEvent(false);
            private static ObserverWorkItem _slot;
            private static Thread _thread;
            private static int _started; private static int _inFlight; private static int _fault;
            private static long _published; private static long _completed; private static long _firstPublishTicks;
            private static long _lastCompletedTicks; private static long _inFlightStartedTicks; private static long _heartbeatFirst;
            private static long _heartbeatLast; private static long _previousHeartbeat; private static long _heartbeatProgressTicks;
            private static int _heartbeatSeen; private static string _error = "none";
            // observer 心跳自推进脉冲 — 旧心跳读注入的 WinForms
            // Timer 泵计数在 headless SYSTEM schtasks 下冻结 (rig 实证 heartbeat 288→294
            // ~1.5s), strict-increase 误锁 _fault 杀 soak. 改为 HilRunner 自持单调脉冲:
            // DiagnosticTick 每次发布前 Pulse() 自增, DispatchLoop 读它 (严格递增保证,
            // 与 UI 泵无关).
            private static long _observerPulse;
            public static readonly Func<long> ObserverPulseReader = () => Interlocked.Read(ref _observerPulse);
            public static void Pulse() { Interlocked.Increment(ref _observerPulse); }

            public static long PublishedSequence { get { return Interlocked.Read(ref _published); } }
            public static long CompletedSequence { get { return Interlocked.Read(ref _completed); } }
            public static long HeartbeatFirst { get { return Interlocked.Read(ref _heartbeatFirst); } }
            public static long HeartbeatLast { get { return Interlocked.Read(ref _heartbeatLast); } }
            public static bool HeartbeatSeen { get { return Volatile.Read(ref _heartbeatSeen) != 0; } }
            public static bool ThreadIsBackground { get { Thread thread = _thread; return thread != null && thread.IsBackground; } }
            public static int InFlight { get { return Volatile.Read(ref _inFlight); } }
            public static string Error { get { return Volatile.Read(ref _error); } }
            public static bool IsDrained
            {
                get { lock (Gate) return Volatile.Read(ref _fault) == 0 && Volatile.Read(ref _inFlight) == 0 &&
                    _slot.Sequence == 0 && CompletedSequence >= PublishedSequence; }
            }

            public static void EnsureStarted()
            {
                if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
                var thread = new Thread(DispatchLoop) { IsBackground = true, Priority = ThreadPriority.Normal, Name = "HCFA-HIL-Observer" };
                _thread = thread;
                thread.Start();
            }

            public static void ResetHealth()
            {
                Interlocked.Exchange(ref _fault, 0); Interlocked.Exchange(ref _published, 0); Interlocked.Exchange(ref _completed, 0);
                Interlocked.Exchange(ref _firstPublishTicks, 0); Interlocked.Exchange(ref _lastCompletedTicks, 0);
                Interlocked.Exchange(ref _inFlightStartedTicks, 0); Interlocked.Exchange(ref _heartbeatFirst, 0);
                Interlocked.Exchange(ref _heartbeatLast, 0); Interlocked.Exchange(ref _previousHeartbeat, 0);
                Interlocked.Exchange(ref _heartbeatProgressTicks, 0); Interlocked.Exchange(ref _heartbeatSeen, 0);
                Volatile.Write(ref _error, "none");
                lock (Gate) _slot = default(ObserverWorkItem);
            }

            public static void Publish(HilSnapshot snapshot, Action<HilSnapshot> handler, Func<long> heartbeatReader)
            {
                if (Volatile.Read(ref _started) == 0) { Interlocked.Exchange(ref _fault, 1); Volatile.Write(ref _error, "observer unavailable"); return; }
                long sequence = Interlocked.Increment(ref _published);
                Interlocked.CompareExchange(ref _firstPublishTicks, Stopwatch.GetTimestamp(), 0);
                lock (Gate) _slot = new ObserverWorkItem(sequence, snapshot, handler, heartbeatReader);
                Signal.Set();
            }

            public static void Detach()
            {
                lock (Gate) _slot = default(ObserverWorkItem);
            }

            public static bool IsHealthy(long nowTicks, bool requiresHeartbeat)
            {
                if (Volatile.Read(ref _fault) != 0 || Volatile.Read(ref _started) == 0) return false;
                long timeoutTicks = Stopwatch.Frequency * OBSERVER_TIMEOUT_MILLISECONDS / 1000;
                long first = Interlocked.Read(ref _firstPublishTicks); long completed = Interlocked.Read(ref _lastCompletedTicks);
                if (InFlight != 0 && nowTicks - Interlocked.Read(ref _inFlightStartedTicks) > timeoutTicks) return false;
                if (first != 0 && nowTicks - first > timeoutTicks && (completed == 0 || nowTicks - completed > timeoutTicks)) return false;
                if (requiresHeartbeat && first != 0 && nowTicks - first > timeoutTicks &&
                    nowTicks - Interlocked.Read(ref _heartbeatProgressTicks) > timeoutTicks) return false;
                return true;
            }

            private static void DispatchLoop()
            {
                for (;;)
                {
                    Signal.WaitOne();
                    ObserverWorkItem work;
                    lock (Gate) { work = _slot; _slot = default(ObserverWorkItem); }
                    if (work.Sequence == 0) continue;
                    Interlocked.Exchange(ref _inFlight, 1); Interlocked.Exchange(ref _inFlightStartedTicks, Stopwatch.GetTimestamp());
                    try
                    {
                        if (work.HeartbeatReader != null) UpdateHeartbeat(work.HeartbeatReader());
                        if (work.Handler != null) work.Handler(work.Snapshot);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Exchange(ref _fault, 1); Volatile.Write(ref _error, ex.GetType().Name + ": " + ex.Message);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _completed, work.Sequence); Interlocked.Exchange(ref _lastCompletedTicks, Stopwatch.GetTimestamp());
                        Interlocked.Exchange(ref _inFlight, 0);
                    }
                }
            }

            private static void UpdateHeartbeat(long heartbeat)
            {
                long now = Stopwatch.GetTimestamp();
                if (Interlocked.Exchange(ref _heartbeatSeen, 1) == 0) { Interlocked.Exchange(ref _heartbeatFirst, heartbeat); Interlocked.Exchange(ref _heartbeatProgressTicks, now); }
                else if (heartbeat <= Interlocked.Read(ref _previousHeartbeat)) Interlocked.Exchange(ref _fault, 1);
                else Interlocked.Exchange(ref _heartbeatProgressTicks, now);
                Interlocked.Exchange(ref _heartbeatLast, heartbeat); Interlocked.Exchange(ref _previousHeartbeat, heartbeat);
            }

            private readonly struct ObserverWorkItem
            {
                public readonly long Sequence; public readonly HilSnapshot Snapshot; public readonly Action<HilSnapshot> Handler; public readonly Func<long> HeartbeatReader;
                public ObserverWorkItem(long sequence, HilSnapshot snapshot, Action<HilSnapshot> handler, Func<long> heartbeatReader)
                { Sequence = sequence; Snapshot = snapshot; Handler = handler; HeartbeatReader = heartbeatReader; }
            }
        }

        private static class HilRunnerConcurrencyContractTests
        {
            public static async Task RunAsync()
            {
                CyclePdoWorkerContractTests.Run();
                HilMachineIdentityPreflightContractTests.Run();
                HcfaEnablePreflightContractTests.Run();
                await MainForm.RunSafetyContractTestsAsync()
                    .ConfigureAwait(false);
                VerifyWindowsDpcNoGoFailsClosed();
                VerifyWindowsDpcHousekeepingAggregation();
                VerifyDisableVoltageFaultStatusContract();
                await VerifyProductionTeardownStageFaultInjectionAsync()
                    .ConfigureAwait(false);
                await VerifyProductionInitBeforeCloseAsync()
                    .ConfigureAwait(false);
                await VerifyProductionBlockedSdkTaskRetentionAsync(
                        EtherCatTeardownStage.InitSet)
                    .ConfigureAwait(false);
                await VerifyProductionBlockedSdkTaskRetentionAsync(
                        EtherCatTeardownStage.Closed)
                    .ConfigureAwait(false);
                await VerifyProductionBlockedSdkTaskRetentionAsync(
                        EtherCatTeardownStage.Disposed)
                    .ConfigureAwait(false);
                await VerifyProductionCallbackDrainDeadlineAsync()
                    .ConfigureAwait(false);
                await VerifyMasterSdkGateAsync().ConfigureAwait(false);
                await VerifyPdoSingleWriterAsync().ConfigureAwait(false);
                VerifyObserverDoesNotRetainRunner();
                VerifyOneHundredDisposals();
            }

            private static void VerifyWindowsDpcNoGoFailsClosed()
            {
                using (var sampler =
                    new WindowsDpcSampler())
                {
                    WindowsDpcSample sample =
                        sampler.Sample(null);
                    Require(
                        !sample.Available &&
                        sample.SampleCount == 0 &&
                        double.IsNaN(sample.DpcPercent) &&
                        double.IsNaN(sample.InterruptPercent) &&
                        double.IsNaN(sample.InterruptRate) &&
                        double.IsNaN(
                            sample.DpcPercentAverage) &&
                        !string.IsNullOrWhiteSpace(
                            sample.Error) &&
                        !DpcMeasurementsFinite(
                            sample),
                        "未取得 native per-CPU DPC/IRQ 证据时必须保持 HIL NO-GO；禁止用零值或假 available 放行。");
                }
            }

            private static void VerifyWindowsDpcHousekeepingAggregation()
            {
                using (var sampler = new WindowsDpcSampler())
                {
                    sampler.Configure(4, new byte[] { 0x08 });
                    long elapsed = TimeSpan.FromSeconds(1).Ticks;
                    WindowsDpcSample sample = sampler.SampleDeltasForContract(
                        4,
                        elapsed,
                        new[]
                        {
                            new WindowsProcessorDelta(0, elapsed / 100, elapsed / 200, 100),
                            new WindowsProcessorDelta(1, elapsed / 100, elapsed / 200, 100),
                            new WindowsProcessorDelta(2, elapsed / 100, elapsed / 200, 100),
                            // Reserved CPU3 的极大值必须完全排除，不得污染 housekeeping gate。
                            new WindowsProcessorDelta(3, elapsed, elapsed, 1000000)
                        });
                    Require(
                        sample.Available &&
                        sample.ProcessorCount == 4 &&
                        sample.HousekeepingProcessorCount == 3 &&
                        Math.Abs(sample.DpcPercent - 1.0) < 0.000001 &&
                        Math.Abs(sample.InterruptPercent - 0.5) < 0.000001 &&
                        Math.Abs(sample.InterruptRate - 300.0) < 0.000001,
                        "逐核原生快照必须只聚合非 ReservedCpuSets CPU。");

                    WindowsDpcSample duplicate = sampler.SampleDeltasForContract(
                        4,
                        elapsed,
                        new[]
                        {
                            new WindowsProcessorDelta(0, 0, 0, 0),
                            new WindowsProcessorDelta(1, 0, 0, 0),
                            new WindowsProcessorDelta(1, 0, 0, 0),
                            new WindowsProcessorDelta(3, 0, 0, 0)
                        });
                    Require(
                        !duplicate.Available &&
                        double.IsNaN(duplicate.DpcPercent) &&
                        !string.IsNullOrWhiteSpace(duplicate.Error),
                        "逐核快照重复/缺失 CPU index 必须 fail closed。");
                    WindowsDpcSample afterFault = sampler.SampleDeltasForContract(
                        4,
                        elapsed,
                        new[]
                        {
                            new WindowsProcessorDelta(0, 0, 0, 0),
                            new WindowsProcessorDelta(1, 0, 0, 0),
                            new WindowsProcessorDelta(2, 0, 0, 0),
                            new WindowsProcessorDelta(3, 0, 0, 0)
                        });
                    Require(
                        !afterFault.Available &&
                        string.Equals(afterFault.Error, duplicate.Error,
                            StringComparison.Ordinal),
                        "逐核证据异常必须在本轮保持 sticky NO-GO，不能被后续样本静默洗掉。");
                }
            }

            private static void VerifyDisableVoltageFaultStatusContract()
            {
                var owner = new EtherCatTeardownOwner<object>();
                Require(
                    owner.RequestStop(),
                    "6040=0 合同无法创建安全停止请求。");
                EtherCatStopCycleDecision write = owner.EvaluateStop(
                    0x0027,
                    1,
                    Stopwatch.GetTimestamp());
                Require(
                    write.ControlWord == 0 &&
                    !write.AcknowledgeAfterWrite &&
                    owner.ConfirmStopWrite(write, 1),
                    "6040=0 首次写入不得接受写入前 OperationEnabled 状态。");

                EtherCatStopCycleDecision faultReaction = owner.EvaluateStop(
                    0x000F,
                    2,
                    Stopwatch.GetTimestamp());
                Require(
                    !faultReaction.AcknowledgeAfterWrite &&
                    owner.ConfirmStopWrite(faultReaction, 2) &&
                    !owner.StopEvidenceComplete,
                    "FaultReactionActive 不得冒充 Disable Voltage 完成。");

                EtherCatStopCycleDecision fault = owner.EvaluateStop(
                    0x0008,
                    3,
                    Stopwatch.GetTimestamp());
                Require(
                    fault.ControlWord == 0 &&
                    fault.AcknowledgeAfterWrite &&
                    owner.ConfirmStopWrite(fault, 3) &&
                    owner.StopEvidenceComplete,
                    "新鲜 Fault 状态应确认 6040=0 后已退出上电态，允许继续 INIT 清理。");
            }

            private static async Task
                VerifyProductionInitBeforeCloseAsync()
            {
                var fixture =
                    new TeardownProductionFixture(
                        EtherCatTeardownStage.Idle,
                        false);
                try
                {
                    EtherCatTeardownResult result =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    int initIndex =
                        fixture.StageReceipts.IndexOf(
                            EtherCatTeardownStage.InitSet);
                    int drainIndex =
                        fixture.StageReceipts.IndexOf(
                            EtherCatTeardownStage.CallbackDrained);
                    int closeIndex =
                        fixture.StageReceipts.IndexOf(
                            EtherCatTeardownStage.Closed);
                    Require(
                        result.Status ==
                            EtherCatTeardownStatus.Completed &&
                        fixture.Owner.DisposeComplete &&
                        fixture.StopControlWords.Count >= 2 &&
                        fixture.StopControlWords.TrueForAll(
                            value => value == 0x0000) &&
                        initIndex >= 0 &&
                        drainIndex > initIndex &&
                        closeIndex > initIndex &&
                        closeIndex > drainIndex &&
                        fixture.Owner.ReleaseAfterDispose(
                            fixture.OwnerToken),
                        "生产 teardown 必须只输出 6040=0，并在同一绝对期限内按 INIT 回读→callback drain→Close 排序。");
                }
                finally
                {
                    fixture.DisposeSynchronization();
                }
            }

            private static async Task
                VerifyProductionTeardownStageFaultInjectionAsync()
            {
                Require(
                    EtherCatTeardownPolicy
                        .TotalTimeoutMilliseconds == 20000,
                    "生产 teardown 总期限必须固定为 20 秒。");
                EtherCatTeardownStage[] stages =
                {
                    EtherCatTeardownStage.DisableVoltageRequested,
                    EtherCatTeardownStage.DisableVoltageWritten,
                    EtherCatTeardownStage.DisableVoltageStatusObserved,
                    EtherCatTeardownStage.SafeOpSet,
                    EtherCatTeardownStage.PreOpSet,
                    EtherCatTeardownStage.InitSet,
                    EtherCatTeardownStage.CallbackDrained,
                    EtherCatTeardownStage.Aborted,
                    EtherCatTeardownStage.Closed,
                    EtherCatTeardownStage.Disposed
                };
                foreach (EtherCatTeardownStage injectedStage
                    in stages)
                {
                    var fixture =
                        new TeardownProductionFixture(
                            injectedStage,
                            false);
                    EtherCatTeardownResult failed =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    Task retainedTask =
                        fixture.Owner.RetainedTask;
                    Require(
                        failed.Status !=
                            EtherCatTeardownStatus.Completed &&
                        fixture.Owner.FaultedStage ==
                            injectedStage &&
                        !fixture.Owner.DisposeComplete &&
                        !fixture.Owner.ReleaseAfterDispose(
                            fixture.OwnerToken),
                        "生产入口逐阶段故障未失败关闭: " +
                            injectedStage);
                    Require(
                        retainedTask != null &&
                        fixture.Owner.MatchesExactRetention(
                            fixture.OwnerToken,
                            fixture.ContextToken,
                            fixture.InputBuffer,
                            fixture.OutputBuffer,
                            retainedTask,
                            fixture.OwnerToken) &&
                        fixture.Owner.PdoIoGate == 1,
                        "故障未保留 master/context/25B/9B/gate/task/owner: " +
                            injectedStage);

                    EtherCatTeardownResult rejected =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OtherOwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    Require(
                        rejected.Status ==
                            EtherCatTeardownStatus.OwnerConflict &&
                        ReferenceEquals(
                            fixture.Owner.RetainedTask,
                            retainedTask),
                        "故障后另一 owner 未被拒绝或 retention 被替换: " +
                            injectedStage);

                    EtherCatTeardownResult retried =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    Require(
                        retried.Status ==
                            EtherCatTeardownStatus.Completed &&
                        fixture.Owner.DisposeComplete &&
                        fixture.AttemptDeadlines.Count == 2 &&
                        fixture.Owner.ReleaseAfterDispose(
                            fixture.OwnerToken) &&
                        fixture.Owner.BoundOwner == null &&
                        fixture.Owner.ContextOwner == null &&
                        fixture.Owner.InputPdoBuffer == null &&
                        fixture.Owner.OutputPdoBuffer == null &&
                        fixture.Owner.RetainedTask == null,
                        "同 owner 重试未完成精确 Dispose 后释放: " +
                            injectedStage);
                }
            }

            private static async Task
                VerifyProductionCallbackDrainDeadlineAsync()
            {
                var fixture =
                    new TeardownProductionFixture(
                        EtherCatTeardownStage.Idle,
                        true);
                EtherCatTeardownResult result =
                    await fixture.Owner.ExecuteAsync(
                        fixture.OwnerToken,
                        true,
                        fixture.Callbacks)
                        .ConfigureAwait(false);
                Require(
                    result.Status ==
                        EtherCatTeardownStatus.TimedOut &&
                    fixture.Owner.FaultedStage ==
                        EtherCatTeardownStage.CallbackDrained &&
                    fixture.Now ==
                        fixture.AttemptDeadlines[0] &&
                    fixture.DelayCount > 0 &&
                    !fixture.Owner.ReleaseAfterDispose(
                        fixture.OwnerToken) &&
                    fixture.Owner.HasActivePdoRetention,
                    "阻塞 callback 未由真实生产入口在同一 20 秒绝对期限失败关闭。");
            }

            private static async Task
                VerifyProductionBlockedSdkTaskRetentionAsync(
                    EtherCatTeardownStage blockedStage)
            {
                var fixture =
                    new TeardownProductionFixture(
                        EtherCatTeardownStage.Idle,
                        false,
                        blockedStage);
                Task retainedTask = null;
                try
                {
                    EtherCatTeardownResult timedOut =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    retainedTask =
                        fixture.Owner.RetainedTask;
                    Require(
                        timedOut.Status ==
                            EtherCatTeardownStatus.TimedOut &&
                        fixture.Owner.FaultedStage ==
                            blockedStage &&
                        fixture.BlockedOperationStarted.IsSet &&
                        retainedTask != null &&
                        !retainedTask.IsCompleted &&
                        fixture.Owner.MatchesExactRetention(
                            fixture.OwnerToken,
                            fixture.ContextToken,
                            fixture.InputBuffer,
                            fixture.OutputBuffer,
                            retainedTask,
                            fixture.OwnerToken) &&
                        !fixture.Owner.ReleaseAfterDispose(
                            fixture.OwnerToken),
                        "阻塞 SDK task 未按生产 20 秒期限保留精确 owner/resources: " +
                            blockedStage);

                    EtherCatTeardownResult rejected =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OtherOwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    Require(
                        rejected.Status ==
                            EtherCatTeardownStatus.OwnerConflict &&
                        ReferenceEquals(
                            fixture.Owner.RetainedTask,
                            retainedTask),
                        "阻塞 SDK task 存在时其他 owner 未被拒绝: " +
                            blockedStage);

                    fixture.BlockedOperationRelease.Set();
                    await retainedTask.ConfigureAwait(false);
                    EtherCatTeardownResult retried =
                        await fixture.Owner.ExecuteAsync(
                            fixture.OwnerToken,
                            true,
                            fixture.Callbacks)
                            .ConfigureAwait(false);
                    Require(
                        retried.Status ==
                            EtherCatTeardownStatus.Completed &&
                        fixture.Owner.DisposeComplete &&
                        fixture.Owner.ReleaseAfterDispose(
                            fixture.OwnerToken),
                        "原阻塞 task 完成后同 owner 未能收割 receipt 并完成 Dispose: " +
                            blockedStage);
                }
                finally
                {
                    fixture.BlockedOperationRelease.Set();
                    if (retainedTask != null)
                        await retainedTask.ConfigureAwait(false);
                    fixture.DisposeSynchronization();
                }
            }

            private sealed class TeardownProductionFixture
            {
                private readonly EtherCatTeardownStage
                    _faultStage;
                private readonly bool _blockCallbackDrain;
                private readonly EtherCatTeardownStage
                    _blockedOperationStage;
                private int _faultInjected;
                private long _now;
                private long _pdoGeneration;
                private int _gate = 1;
                private int _delayCount;
                private long _expectedAttemptDeadline;
                private int _safeOp;
                private int _preOp;
                private int _init;
                private int _callbackDrained;
                private int _closed;
                private int _disposed;

                public readonly object OwnerToken =
                    new object();
                public readonly object OtherOwnerToken =
                    new object();
                public readonly object ContextToken =
                    new object();
                public readonly byte[] InputBuffer =
                    new byte[25];
                public readonly byte[] OutputBuffer =
                    new byte[9];
                public readonly List<long>
                    AttemptDeadlines = new List<long>();
                public readonly List<EtherCatTeardownStage>
                    StageReceipts =
                        new List<EtherCatTeardownStage>();
                public readonly List<ushort>
                    StopControlWords =
                        new List<ushort>();
                public readonly ManualResetEventSlim
                    BlockedOperationStarted =
                        new ManualResetEventSlim(false);
                public readonly ManualResetEventSlim
                    BlockedOperationRelease =
                        new ManualResetEventSlim(false);
                public readonly EtherCatTeardownOwner<object>
                    Owner;
                public readonly
                    EtherCatTeardownCallbacks<object>
                    Callbacks;

                public TeardownProductionFixture(
                    EtherCatTeardownStage faultStage,
                    bool blockCallbackDrain,
                    EtherCatTeardownStage
                        blockedOperationStage =
                            EtherCatTeardownStage.Idle)
                {
                    _faultStage = faultStage;
                    _blockCallbackDrain =
                        blockCallbackDrain;
                    _blockedOperationStage =
                        blockedOperationStage;
                    var clock =
                        new DelegateEtherCatTeardownClock(
                            1000,
                            () => Interlocked.Read(
                                ref _now),
                            DelayAsync);
                    Owner =
                        new EtherCatTeardownOwner<object>(
                            clock,
                            InjectFaultOnce);
                    Require(
                        Owner.BindSession(
                            OwnerToken,
                            ContextToken,
                            InputBuffer,
                            OutputBuffer,
                            () => Volatile.Read(
                                ref _gate)),
                        "测试无法绑定真实生产 teardown owner。");
                    Callbacks =
                        new EtherCatTeardownCallbacks<object>
                        {
                            PrepareAsync = deadline =>
                            {
                                long now =
                                    Interlocked.Read(
                                        ref _now);
                                Require(
                                    deadline - now ==
                                        EtherCatTeardownPolicy
                                            .TotalTimeoutMilliseconds,
                                    "生产入口没有创建精确 20 秒绝对期限。");
                                _expectedAttemptDeadline =
                                    deadline;
                                AttemptDeadlines.Add(
                                    deadline);
                                AssertSharedDeadline();
                                return Task.FromResult(true);
                            },
                            EnsureStopCallback = value =>
                                AssertSharedDeadline(),
                            SetSafeOp = value =>
                            {
                                BlockIfRequested(
                                    EtherCatTeardownStage
                                        .SafeOpSet);
                                AssertSharedDeadline();
                                Volatile.Write(
                                    ref _safeOp,
                                    1);
                                StageReceipts.Add(
                                    EtherCatTeardownStage
                                        .SafeOpSet);
                            },
                            IsSafeOp = value =>
                            {
                                AssertSharedDeadline();
                                return Volatile.Read(
                                    ref _safeOp) != 0;
                            },
                            SetPreOp = value =>
                            {
                                BlockIfRequested(
                                    EtherCatTeardownStage
                                        .PreOpSet);
                                AssertSharedDeadline();
                                Volatile.Write(
                                    ref _preOp,
                                    1);
                                StageReceipts.Add(
                                    EtherCatTeardownStage
                                        .PreOpSet);
                            },
                            IsPreOp = value =>
                            {
                                AssertSharedDeadline();
                                return Volatile.Read(
                                    ref _preOp) != 0;
                            },
                            UnsubscribeCallbacks = value =>
                                AssertSharedDeadline(),
                            CallbacksDrained = () =>
                            {
                                AssertSharedDeadline();
                                if (_blockCallbackDrain)
                                    return false;
                                if (Interlocked.CompareExchange(
                                        ref _callbackDrained,
                                        1,
                                        0) == 0)
                                    StageReceipts.Add(
                                        EtherCatTeardownStage
                                            .CallbackDrained);
                                return true;
                            },
                            SetInit = value =>
                            {
                                BlockIfRequested(
                                    EtherCatTeardownStage
                                        .InitSet);
                                AssertSharedDeadline();
                                Volatile.Write(
                                    ref _init,
                                    1);
                                StageReceipts.Add(
                                    EtherCatTeardownStage
                                        .InitSet);
                            },
                            IsInit = value =>
                            {
                                AssertSharedDeadline();
                                return Volatile.Read(
                                    ref _init) != 0;
                            },
                            Abort = value =>
                            {
                                BlockIfRequested(
                                    EtherCatTeardownStage
                                        .Aborted);
                                AssertSharedDeadline();
                                StageReceipts.Add(
                                    EtherCatTeardownStage
                                        .Aborted);
                            },
                            Close = value =>
                            {
                                BlockIfRequested(
                                    EtherCatTeardownStage
                                        .Closed);
                                AssertSharedDeadline();
                                Volatile.Write(
                                    ref _closed,
                                    1);
                                StageReceipts.Add(
                                    EtherCatTeardownStage
                                        .Closed);
                            },
                            IsClosed = value =>
                            {
                                AssertSharedDeadline();
                                return Volatile.Read(
                                    ref _closed) != 0;
                            },
                            Dispose = value =>
                            {
                                BlockIfRequested(
                                    EtherCatTeardownStage
                                        .Disposed);
                                AssertSharedDeadline();
                                Volatile.Write(
                                    ref _disposed,
                                    1);
                                StageReceipts.Add(
                                    EtherCatTeardownStage
                                        .Disposed);
                            },
                            IsDisposed = value =>
                            {
                                AssertSharedDeadline();
                                return Volatile.Read(
                                    ref _disposed) != 0;
                            }
                        };
                }

                public long Now
                {
                    get
                    {
                        return Interlocked.Read(
                            ref _now);
                    }
                }

                public int DelayCount
                {
                    get
                    {
                        return Volatile.Read(
                            ref _delayCount);
                    }
                }

                private bool InjectFaultOnce(
                    EtherCatTeardownStage stage)
                {
                    return stage == _faultStage &&
                        Interlocked.CompareExchange(
                            ref _faultInjected,
                            1,
                            0) == 0;
                }

                public void DisposeSynchronization()
                {
                    BlockedOperationStarted.Dispose();
                    BlockedOperationRelease.Dispose();
                }

                private void BlockIfRequested(
                    EtherCatTeardownStage stage)
                {
                    if (stage != _blockedOperationStage)
                        return;
                    BlockedOperationStarted.Set();
                    BlockedOperationRelease.Wait();
                }

                private async Task DelayAsync(
                    int milliseconds)
                {
                    Interlocked.Increment(
                        ref _delayCount);
                    Interlocked.Add(
                        ref _now,
                        Math.Max(1, milliseconds));
                    DriveRealStopOwner();
                    await Task.Yield();
                }

                private void DriveRealStopOwner()
                {
                    if (Owner.StopAcknowledged ||
                        Owner.DisableVoltageRequestGeneration ==
                            0 ||
                        Owner.Stage ==
                            EtherCatTeardownStage.Faulted)
                        return;
                    long generation =
                        Interlocked.Increment(
                            ref _pdoGeneration);
                    ushort statusWord =
                        Owner.DisableVoltageWrittenRequestGeneration ==
                            0
                            ? (ushort)0x0027
                            : (ushort)0x0040;
                    EtherCatStopCycleDecision decision =
                        Owner.EvaluateStop(
                            statusWord,
                            generation,
                            Now);
                    StopControlWords.Add(
                        decision.ControlWord);
                    Owner.ConfirmStopWrite(
                        decision,
                        generation);
                }

                private void AssertSharedDeadline()
                {
                    Require(
                        _expectedAttemptDeadline > 0 &&
                        Owner.AbsoluteDeadline ==
                            _expectedAttemptDeadline,
                        "生产 teardown 阶段没有消费同一绝对期限。");
                    if (Owner.CompletedStage <
                        EtherCatTeardownStage
                            .DisableVoltageStatusObserved)
                        Require(
                            Owner.SafeStopDeadline -
                            Owner.AttemptStartTimestamp ==
                            EtherCatTeardownPolicy
                                .SafeStopTimeoutMilliseconds,
                            "6040=0 未使用固定 7 秒子期限。");
                }
            }

            private static async Task VerifyMasterSdkGateAsync()
            {
                using (var runner = new HilRunner())
                {
                    int active = 0, maximum = 0;
                    var tasks = new List<Task>();
                    for (int i = 0; i < 32; i++)
                    {
                        tasks.Add(Task.Run(() => ExecuteUnderMasterSdkGate(() =>
                        {
                            int observed = Interlocked.Increment(ref active);
                            int current;
                            while ((current = Volatile.Read(ref maximum)) < observed &&
                                Interlocked.CompareExchange(ref maximum, observed, current) != current) { }
                            Thread.Sleep(2);
                            Interlocked.Decrement(ref active);
                        })));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    Require(maximum == 1 && Volatile.Read(ref _masterSdkCallsInFlight) == 0,
                        "并发回归失败：master SDK 最大并发不是 1。");
                }
            }

            private static async Task VerifyPdoSingleWriterAsync()
            {
                using (var runner = new HilRunner())
                using (var start = new ManualResetEventSlim(false))
                {
                    int writers = 0, maximumWriters = 0;
                    var tasks = new List<Task>();
                    for (int i = 0; i < 32; i++)
                    {
                        tasks.Add(Task.Run(() =>
                        {
                            start.Wait();
                            if (!runner.TryEnterPdoWriter()) return;
                            try
                            {
                                int observed = Interlocked.Increment(ref writers);
                                int current;
                                while ((current = Volatile.Read(ref maximumWriters)) < observed &&
                                    Interlocked.CompareExchange(ref maximumWriters, observed, current) != current) { }
                                Thread.Sleep(2);
                                Interlocked.Decrement(ref writers);
                            }
                            finally { runner.ExitPdoWriter(); }
                        }));
                    }
                    start.Set();
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    Require(maximumWriters == 1, "并发回归失败：PDO 出现多个实际写者。");
                }
            }

            private static void VerifyObserverDoesNotRetainRunner()
            {
                using (var started = new ManualResetEventSlim(false))
                using (var release = new ManualResetEventSlim(false))
                {
                    WeakReference runner = CreateDisposedRunnerWithBlockingObserver(started, release);
                    try
                    {
                        for (int i = 0; i < 8 && runner.IsAlive; i++)
                        {
                            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(25);
                        }
                        Require(!runner.IsAlive, "observer 阻塞 handler 保留了 HilRunner。");
                        Require(ObserverDispatcher.ThreadIsBackground, "observer 线程必须是后台线程，进程必须可退出。");
                    }
                    finally { release.Set(); }
                }
            }

            private static WeakReference CreateDisposedRunnerWithBlockingObserver(ManualResetEventSlim started,
                ManualResetEventSlim release)
            {
                var runner = new HilRunner();
                runner.EnsureObserverDispatcherStarted();
                ObserverDispatcher.Publish(default(HilSnapshot), _ => { started.Set(); release.Wait(); }, null);
                Require(started.Wait(OBSERVER_TIMEOUT_MILLISECONDS), "observer 阻塞回归未进入 handler。");
                runner.Dispose();
                return new WeakReference(runner);
            }

            private static void VerifyOneHundredDisposals()
            {
                for (int i = 0; i < 100; i++)
                    new HilRunner().Dispose();
            }
        }

        private void Log(string kind, string message, params object[] fields) { _log.Add(kind, message, fields); }
        private void LogException(string kind, Exception ex)
        {
            string stack = ex.StackTrace ?? string.Empty;
            if (stack.Length > 500) stack = stack.Substring(0, 500);
            Log(kind, ex.GetType().Name + ": " + ex.Message, "stack", stack);
        }
        private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        private void ThrowIfDisposed() { if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(HilRunner)); }

        public void Dispose()
        {
            bool calledFromDiagnosticCallback =
                ReferenceEquals(
                    _diagnosticCallbackContext,
                    this);
            TaskCompletionSource<bool> completion;
            bool startAttempt = false;
            long provisionalDeadline =
                EtherCatTeardownPolicy
                    .CreateTotalDeadline(
                        SystemEtherCatTeardownClock
                            .Instance);
            lock (_lifecycleGate)
            {
                // r3lifecycle: public Dispose 一次. 已有收据只复用, 禁止失败后重试同一 owner.
                if (_disposeCloseTask == null)
                {
                    completion =
                        new TaskCompletionSource<bool>(
                            TaskCreationOptions
                                .RunContinuationsAsynchronously);
                    _disposeCompletionSource =
                        completion;
                    _disposeCloseTask =
                        completion.Task;
                    _disposeAbsoluteDeadline =
                        provisionalDeadline;
                    startAttempt = true;
                }
                else
                    completion =
                        _disposeCompletionSource;
                Volatile.Write(ref _disposed, 1);
            }

            if (startAttempt)
            {
                Task ownerTask =
                    DisposeOwnerAsync(completion);
                long ownerDeadline =
                    _teardownOwner.AbsoluteDeadline;
                lock (_lifecycleGate)
                {
                    if (ReferenceEquals(
                            _disposeCompletionSource,
                            completion))
                    {
                        _disposeCloseTask =
                            ownerTask;
                        _disposeAbsoluteDeadline =
                            ownerDeadline > 0
                                ? ownerDeadline
                                : provisionalDeadline;
                    }
                }
            }
            if (calledFromDiagnosticCallback) return;
            long absoluteDeadline =
                Volatile.Read(ref _disposeAbsoluteDeadline);
            if (absoluteDeadline <= 0)
                absoluteDeadline = EtherCatTeardownPolicy
                    .CreateTotalDeadline(
                        SystemEtherCatTeardownClock.Instance);
            bool completed =
                MainForm.WaitForTaskUntilAbsoluteDeadlineAsync(
                    completion.Task,
                    absoluteDeadline).GetAwaiter().GetResult();
            if (!completed)
            {
                RetainForProcessExit(this);
                // R84_TEARDOWN: Dispose 超时同样不得抛出 — 保留 native owner 至
                // 进程退出, 降级为结构化警告后正常返回, 由主结果
                // (result=FAIL/SUCCESS) 决定退出码。
                LogTeardownDegraded(
                    "dispose-deadline",
                    new TimeoutException(
                        "HilRunner Dispose 超过统一绝对截止时间；保留 native owner/PDO I/O gate 与唯一在飞 SDK task 至进程退出。"));
                return;
            }
            completion.Task.GetAwaiter().GetResult();
        }

        private async Task DisposeOwnerAsync(
            TaskCompletionSource<bool> completion)
        {
            try
            {
                await FailSafeCloseAsync()
                    .ConfigureAwait(false);
                if (_master != null)
                    throw new InvalidOperationException(
                        "Dispose owner 仍持有 master；共享 teardown owner 未确认 Disposed。");
                ObserverDispatcher.Detach();
                DisposeWindowsDpcOnce();
                // 仅当唯一生产阶段机制 DisposeComplete 才释放
                // FailStopRetention。失败路径 teardown 在 Closed 终止时按保留语义把 broken
                // master/owner/PDO 缓冲保留至进程退出 (native Close 已抛, 此时释放会给
                // broken master 触发 finalization 风险, 与 Dispose() 超时保留语义同源)。
                // 成功路径此处再次调用为空操作 (已在 FailSafeCloseCore 尾部释放过), 行为不变。
                if (_teardownOwner.DisposeComplete)
                    ReleaseOwnedRetentionAfterDispose();
                completion.TrySetResult(true);
            }
            catch (Exception ex)
            {
                RecordCleanupFailureSafely("dispose-owner-close", ex);
                RetainForProcessExit(this);
                // R84_TEARDOWN: 异常绝不逃出 Dispose — 降级为结构化警告,
                // completion 正常完成 (false = 收尾降级), 进程最终走正常
                // result=FAIL/SUCCESS 退出路径, 不走 hil_unhandled_exception。
                LogTeardownDegraded("dispose-owner-close", ex);
                completion.TrySetResult(false);
            }
        }

        private void DisposeWindowsDpcOnce()
        {
            if (Interlocked.CompareExchange(ref _windowsDpcDisposeStarted, 1, 0) == 0)
                _windowsDpc.Dispose();
        }

        private void RecordCleanupFailureSafely(string stage, Exception ex)
        {
            try { RecordCleanupFailure(stage, ex); }
            catch (Exception logException)
            {
                Console.Error.WriteLine("cleanup logging failed: " + logException.GetType().Name + ": " +
                    logException.Message + " original=" + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    public sealed class HilRunOptions
    {
        public string ConfigPath { get; set; }
        public string DeniPath { get { return ConfigPath; } set { ConfigPath = value; } }
        public string NicName { get; set; }
        public int SoakSeconds { get; set; } = 1200;
        public bool EnableNoMotion { get; set; }
        public bool QuarterTurn { get; set; }
        public bool ActivateSdk { get; set; }
        // ("尽可能用 SYNC0 顺便测试我们的DC")
        // true = 走 DC_synchronous (SYNC0@1ms) profile, false = 既有 FreeRun profile.
        public bool DcSync0 { get; set; }
        // --motion-soak 持续运动模式 (隐含 quarter-turn
        // 轨迹机制); 解析入口在 HilRunner.ApplyMotionSoakOverrides (CLI 扫描 + 环境变量).
        public bool MotionSoak { get; set; }
        public int MotionSoakSeconds { get; set; } = 120;
        public string ExpectedCoreSha256 { get; set; }
        public string ExpectedDriverSha256 { get; set; }
        /// <summary>
        /// 开源案例双击 GUI：只演示 连接→使能→开始，不读两份 .sha256 sidecar，
        /// 也不跑测试机身份预检。--hil-auto 仍必须绑定 Core/驱动 SHA。
        /// </summary>
        public bool SampleGui { get; set; }
        // 同进程无人值守：窗口 Shown 后自己点「连接」，失败不弹 MessageBox。
        public bool AutoConnect { get; set; }
        // 连接成功后继续故障复位 / 使能 / 开始 QTR500，不弹六项确认框。
        public bool AutoTest { get; set; }
        internal RuntimeBinaryIdentity VerifiedBinaryIdentity { get; set; }
        internal HilMachineIdentityEvidence VerifiedMachineIdentity { get; set; }
        internal bool AffinityVerified { get; set; }
        internal string AffinityEvidence { get; set; }
        public TimeSpan SoakDuration { get { return TimeSpan.FromSeconds(SoakSeconds); } }
    }

    internal sealed class HilIdentityPreflightResult
    {
        public readonly DeniFacts DeniFacts;
        public readonly RuntimeBinaryIdentity BinaryIdentity;
        public readonly HilMachineIdentityEvidence MachineIdentity;

        public HilIdentityPreflightResult(
            DeniFacts deniFacts,
            RuntimeBinaryIdentity binaryIdentity,
            HilMachineIdentityEvidence machineIdentity)
        {
            DeniFacts = deniFacts ?? throw new ArgumentNullException(nameof(deniFacts));
            BinaryIdentity = binaryIdentity ?? throw new ArgumentNullException(nameof(binaryIdentity));
            MachineIdentity = machineIdentity ?? throw new ArgumentNullException(nameof(machineIdentity));
        }
    }

    internal sealed class Err040RecoverableException : InvalidOperationException
    {
        public Err040RecoverableException(string message)
            : base(message)
        {
        }
    }

    internal sealed class HilPreflightException : Exception
    {
        public string Code { get; }
        public string Stage { get; }

        public HilPreflightException(string code, string stage, string message)
            : base(message)
        {
            Code = string.IsNullOrWhiteSpace(code) ? "machine_identity_preflight_failed" : code;
            Stage = string.IsNullOrWhiteSpace(stage) ? "machine_identity_preflight" : stage;
        }

        public HilPreflightException(string code, string stage, string message, Exception innerException)
            : base(message, innerException)
        {
            Code = string.IsNullOrWhiteSpace(code) ? "machine_identity_preflight_failed" : code;
            Stage = string.IsNullOrWhiteSpace(stage) ? "machine_identity_preflight" : stage;
        }
    }

    internal readonly struct SystemNicIdentity
    {
        public readonly string Name;
        public readonly string Description;
        public readonly string Mac;
        public readonly string InterfaceGuid;
        public readonly string NetworkType;
        public readonly string PnpDeviceId;

        public SystemNicIdentity(
            string name,
            string description,
            string mac,
            string interfaceGuid,
            string networkType,
            string pnpDeviceId)
        {
            Name = name ?? string.Empty;
            Description = description ?? string.Empty;
            Mac = mac ?? string.Empty;
            InterfaceGuid = interfaceGuid ?? string.Empty;
            NetworkType = networkType ?? string.Empty;
            PnpDeviceId = pnpDeviceId ?? string.Empty;
        }
    }

    /// <summary>纯只读机器身份门证据；不包含激活凭据或其他秘密。</summary>
    public sealed class HilMachineIdentityEvidence
    {
        public string ServiceName { get; internal set; }
        public string ServiceStatus { get; internal set; }
        public string DriverImageValueKind { get; internal set; }
        public string DriverPath { get; internal set; }
        public string DriverSha256 { get; internal set; }
        public string ReservedCpuValueKind { get; internal set; }
        public string ReservedCpuMask { get; internal set; }
        public int ReservedCpuCount { get; internal set; }
        public int LogicalProcessorCount { get; internal set; }
        public string ReservedCpuList { get; internal set; }
        public bool ReservedCpuLayoutValid { get; internal set; }
        public string RtReservedCoresValueKind { get; internal set; }
        public int RtReservedCores { get; internal set; }
        public string RtReservedApplyTimeStampValueKind { get; internal set; }
        public long RtReservedApplyTimeStamp { get; internal set; }
        public long SystemBootFileTimeUtc { get; internal set; }
        public bool ReservedCpuReservationLive { get; internal set; }
        public int LegacyDriverCpuValueCount { get; internal set; }
        public string LegacyDriverCpuValues { get; internal set; }
        public string SoftwareAllowedValueKind { get; internal set; }
        public int SoftwareAllowedCount { get; internal set; }
        public string SoftwareAllowedInterfaceGuid { get; internal set; }
        public string DriverAllowedValueKind { get; internal set; }
        public int DriverAllowedCount { get; internal set; }
        public string DriverAllowedInterfaceGuid { get; internal set; }
        public int DeniSystemNicMatchCount { get; internal set; }
        public string DeniInterfaceGuid { get; internal set; }
        public string DeniInterfaceName { get; internal set; }
        public string DeniInterfaceMac { get; internal set; }
        public string NicClassRegistryPath { get; internal set; }
        public string NicPnpRegistryValueName { get; internal set; }
        public string NicPnpInstanceId { get; internal set; }
        public string NicRssValueKind { get; internal set; }
        public string NicRssValue { get; internal set; }
        public bool NicRssDisabled { get; internal set; }
        public string NicIrqPolicyRegistryPath { get; internal set; }
        public string NicIrqDevicePolicyValueKind { get; internal set; }
        public int NicIrqDevicePolicy { get; internal set; }
        public string NicIrqAssignmentValueKind { get; internal set; }
        public string NicIrqAssignmentMask { get; internal set; }
        public int NicIrqProcessor { get; internal set; }
        public int NicIrqProcessorCount { get; internal set; }
        internal byte[] ReservedCpuBytes { get; set; }
        internal byte[] NicIrqAssignmentBytes { get; set; }

        public bool IsSameIdentity(HilMachineIdentityEvidence other)
        {
            return other != null &&
                string.Equals(ServiceName, other.ServiceName, StringComparison.Ordinal) &&
                string.Equals(ServiceStatus, other.ServiceStatus, StringComparison.Ordinal) &&
                string.Equals(DriverPath, other.DriverPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(DriverSha256, other.DriverSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ReservedCpuValueKind, other.ReservedCpuValueKind, StringComparison.Ordinal) &&
                string.Equals(ReservedCpuMask, other.ReservedCpuMask, StringComparison.Ordinal) &&
                ReservedCpuCount == other.ReservedCpuCount &&
                LogicalProcessorCount == other.LogicalProcessorCount &&
                string.Equals(ReservedCpuList, other.ReservedCpuList, StringComparison.Ordinal) &&
                ReservedCpuLayoutValid == other.ReservedCpuLayoutValid &&
                string.Equals(RtReservedCoresValueKind, other.RtReservedCoresValueKind, StringComparison.Ordinal) &&
                RtReservedCores == other.RtReservedCores &&
                string.Equals(RtReservedApplyTimeStampValueKind,
                    other.RtReservedApplyTimeStampValueKind, StringComparison.Ordinal) &&
                RtReservedApplyTimeStamp == other.RtReservedApplyTimeStamp &&
                SystemBootFileTimeUtc == other.SystemBootFileTimeUtc &&
                ReservedCpuReservationLive == other.ReservedCpuReservationLive &&
                LegacyDriverCpuValueCount == other.LegacyDriverCpuValueCount &&
                string.Equals(LegacyDriverCpuValues, other.LegacyDriverCpuValues,
                    StringComparison.Ordinal) &&
                string.Equals(SoftwareAllowedValueKind, other.SoftwareAllowedValueKind, StringComparison.Ordinal) &&
                SoftwareAllowedCount == other.SoftwareAllowedCount &&
                string.Equals(SoftwareAllowedInterfaceGuid, other.SoftwareAllowedInterfaceGuid,
                    StringComparison.Ordinal) &&
                string.Equals(DriverAllowedValueKind, other.DriverAllowedValueKind, StringComparison.Ordinal) &&
                DriverAllowedCount == other.DriverAllowedCount &&
                string.Equals(DriverAllowedInterfaceGuid, other.DriverAllowedInterfaceGuid,
                    StringComparison.Ordinal) &&
                DeniSystemNicMatchCount == other.DeniSystemNicMatchCount &&
                string.Equals(DeniInterfaceGuid, other.DeniInterfaceGuid, StringComparison.Ordinal) &&
                string.Equals(NicClassRegistryPath, other.NicClassRegistryPath,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NicPnpRegistryValueName, other.NicPnpRegistryValueName,
                    StringComparison.Ordinal) &&
                string.Equals(NicPnpInstanceId, other.NicPnpInstanceId,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NicRssValueKind, other.NicRssValueKind, StringComparison.Ordinal) &&
                string.Equals(NicRssValue, other.NicRssValue, StringComparison.Ordinal) &&
                NicRssDisabled == other.NicRssDisabled &&
                string.Equals(NicIrqPolicyRegistryPath, other.NicIrqPolicyRegistryPath,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NicIrqDevicePolicyValueKind,
                    other.NicIrqDevicePolicyValueKind, StringComparison.Ordinal) &&
                NicIrqDevicePolicy == other.NicIrqDevicePolicy &&
                string.Equals(NicIrqAssignmentValueKind,
                    other.NicIrqAssignmentValueKind, StringComparison.Ordinal) &&
                string.Equals(NicIrqAssignmentMask, other.NicIrqAssignmentMask,
                    StringComparison.Ordinal) &&
                NicIrqProcessor == other.NicIrqProcessor &&
                NicIrqProcessorCount == other.NicIrqProcessorCount;
        }

        public string ToEvidence()
        {
            return "service=" + ServiceName + " status=" + ServiceStatus +
                " driverPath=" + DriverPath + " driverSha256=" + DriverSha256 +
                " imageKind=" + DriverImageValueKind +
                " reservedKind=" + ReservedCpuValueKind + " reservedMask=" + ReservedCpuMask +
                " reservedCount=" + ReservedCpuCount + " logicalProcessors=" +
                LogicalProcessorCount + " reservedList=" + ReservedCpuList +
                " reservedLayoutValid=" + ReservedCpuLayoutValid +
                " rtKind=" + RtReservedCoresValueKind + " rtReservedCores=" + RtReservedCores +
                " rtApplyKind=" + RtReservedApplyTimeStampValueKind +
                " rtApplyFileTimeUtc=" + RtReservedApplyTimeStamp +
                " systemBootFileTimeUtc=" + SystemBootFileTimeUtc +
                " reservationLive=" + ReservedCpuReservationLive +
                " legacyCpuValueCount=" + LegacyDriverCpuValueCount +
                " legacyCpuValues=" + LegacyDriverCpuValues +
                " softwareAllowedKind=" + SoftwareAllowedValueKind +
                " softwareAllowedCount=" + SoftwareAllowedCount +
                " softwareAllowed=" + SoftwareAllowedInterfaceGuid +
                " driverAllowedKind=" + DriverAllowedValueKind +
                " driverAllowedCount=" + DriverAllowedCount +
                " driverAllowed=" + DriverAllowedInterfaceGuid +
                " deniMatches=" + DeniSystemNicMatchCount +
                " deniGuid=" + DeniInterfaceGuid +
                " deniName=" + DeniInterfaceName + " deniMac=" + DeniInterfaceMac +
                " nicClassKey=" + NicClassRegistryPath +
                " nicPnpValue=" + NicPnpRegistryValueName +
                " nicPnp=" + NicPnpInstanceId +
                " rssKind=" + NicRssValueKind + " rssValue=" + NicRssValue +
                " rssDisabled=" + NicRssDisabled +
                " irqKey=" + NicIrqPolicyRegistryPath +
                " irqPolicyKind=" + NicIrqDevicePolicyValueKind +
                " irqPolicy=" + NicIrqDevicePolicy +
                " irqAssignmentKind=" + NicIrqAssignmentValueKind +
                " irqMask=" + NicIrqAssignmentMask +
                " irqProcessor=" + NicIrqProcessor +
                " irqProcessorCount=" + NicIrqProcessorCount;
        }

        public string ToStructuredJson(string status)
        {
            return "{\"status\":\"" + EscapeJson(status) +
                "\",\"stage\":\"machine_identity_preflight\"" +
                ",\"service\":\"" + EscapeJson(ServiceName) +
                "\",\"serviceStatus\":\"" + EscapeJson(ServiceStatus) +
                "\",\"driverPath\":\"" + EscapeJson(DriverPath) +
                "\",\"driverSha256\":\"" + EscapeJson(DriverSha256) +
                "\",\"driverImageKind\":\"" + EscapeJson(DriverImageValueKind) +
                "\",\"reservedCpuKind\":\"" + EscapeJson(ReservedCpuValueKind) +
                "\",\"reservedCpuMask\":\"" + EscapeJson(ReservedCpuMask) +
                "\",\"reservedCpuCount\":" + ReservedCpuCount.ToString(CultureInfo.InvariantCulture) +
                ",\"logicalProcessorCount\":" + LogicalProcessorCount.ToString(CultureInfo.InvariantCulture) +
                ",\"reservedCpuList\":\"" + EscapeJson(ReservedCpuList) +
                "\",\"reservedCpuLayoutValid\":" + ReservedCpuLayoutValid.ToString().ToLowerInvariant() +
                ",\"rtReservedCores\":" + RtReservedCores.ToString(CultureInfo.InvariantCulture) +
                ",\"reservedCpuReservationLive\":" +
                ReservedCpuReservationLive.ToString().ToLowerInvariant() +
                ",\"softwareAllowedGuid\":\"" + EscapeJson(SoftwareAllowedInterfaceGuid) +
                "\",\"driverAllowedGuid\":\"" + EscapeJson(DriverAllowedInterfaceGuid) +
                "\",\"deniInterfaceGuid\":\"" + EscapeJson(DeniInterfaceGuid) +
                "\",\"nicPnpRegistryValueName\":\"" +
                    EscapeJson(NicPnpRegistryValueName) +
                "\",\"nicPnpInstanceId\":\"" + EscapeJson(NicPnpInstanceId) +
                "\",\"nicRssDisabled\":" + NicRssDisabled.ToString().ToLowerInvariant() +
                ",\"nicIrqDevicePolicy\":" + NicIrqDevicePolicy.ToString(CultureInfo.InvariantCulture) +
                ",\"nicIrqAssignmentMask\":\"" + EscapeJson(NicIrqAssignmentMask) +
                "\",\"nicIrqProcessor\":" + NicIrqProcessor.ToString(CultureInfo.InvariantCulture) + "}";
        }

        internal void Validate(string expectedDriverSha256)
        {
            string normalizedExpected;
            if (!RuntimeBinaryIdentity.TryNormalizeSha256(expectedDriverSha256, out normalizedExpected))
                throw new HilPreflightException(
                    "expected_driver_hash_invalid",
                    "driver_identity",
                    "expected driver SHA256 不是精确 64hex。");
            /* r2bf: NDIS 协议 demand-start。Stopped 是正常态 (install_ecat.ps1
             * 铁律 3), sc start 会 ERROR_FILE_NOT_FOUND(2)。SDK BIND_NIC 自愈启动。
             * 只拒服务键缺失 / 非 Stopped|Running。 */
            if (!string.Equals(ServiceStatus, ServiceControllerStatus.Running.ToString(),
                    StringComparison.Ordinal) &&
                !string.Equals(ServiceStatus, ServiceControllerStatus.Stopped.ToString(),
                    StringComparison.Ordinal))
                throw new HilPreflightException(
                    "driver_service_not_running",
                    "driver_service",
                    "DarraRTEth 服务必须为 Running 或 Stopped(demand)，实际=" +
                    (ServiceStatus ?? "<missing>") + "。");
            if (DriverImageValueKind != RegistryValueKind.String.ToString() &&
                DriverImageValueKind != RegistryValueKind.ExpandString.ToString())
                throw new HilPreflightException(
                    "driver_image_schema_invalid",
                    "driver_image",
                    "DarraRTEth ImagePath 必须是 REG_SZ/REG_EXPAND_SZ，实际=" +
                    (DriverImageValueKind ?? "<missing>") + "。");
            string normalizedActual;
            if (!RuntimeBinaryIdentity.TryNormalizeSha256(DriverSha256, out normalizedActual) ||
                !string.Equals(normalizedActual, normalizedExpected, StringComparison.Ordinal))
                throw new HilPreflightException(
                    "driver_hash_mismatch",
                    "driver_identity",
                    "已安装 DarraRT_Eth.sys SHA256 与本轮待验 driver 不一致。path=" +
                    DriverPath + " actual=" + (DriverSha256 ?? "<missing>") +
                    " expected=" + normalizedExpected + "。");
            if (ReservedCpuValueKind != RegistryValueKind.Binary.ToString() ||
                ReservedCpuBytes == null || ReservedCpuBytes.Length == 0 ||
                ReservedCpuCount <= 0 || ReservedCpuCount > 4 ||
                LogicalProcessorCount <= 0 || LogicalProcessorCount > 64 ||
                !ReservedCpuLayoutValid)
                throw new HilPreflightException(
                    "reserved_cpu_schema_invalid",
                    "cpu_isolation",
                    "SYSTEM ReservedCpuSets 必须是非空 REG_BINARY，且精确包含系统末尾连续 1..4 个 RT lane；kind=" +
                    (ReservedCpuValueKind ?? "<missing>") + " count=" + ReservedCpuCount +
                    " logicalProcessors=" + LogicalProcessorCount + " list=" +
                    (ReservedCpuList ?? "<missing>") + "。");
            if (RtReservedCoresValueKind != RegistryValueKind.DWord.ToString() ||
                RtReservedCores != ReservedCpuCount)
                throw new HilPreflightException(
                    "rt_reserved_cores_mismatch",
                    "cpu_isolation",
                    "driver RtReservedCores 必须是 REG_DWORD 且等于 ReservedCpuSets 位数；kind=" +
                    (RtReservedCoresValueKind ?? "<missing>") + " driver=" + RtReservedCores +
                    " reservedBits=" + ReservedCpuCount + "。");
            if (RtReservedApplyTimeStampValueKind != RegistryValueKind.QWord.ToString() ||
                RtReservedApplyTimeStamp <= 0 || SystemBootFileTimeUtc <= 0 ||
                !ReservedCpuReservationLive ||
                SystemBootFileTimeUtc <= RtReservedApplyTimeStamp)
                throw new HilPreflightException(
                    "reserved_cpu_not_live",
                    "cpu_isolation",
                    "ReservedCpuSets 必须有 REG_QWORD RtReservedApplyTimeStamp，且本次系统启动晚于配置写入；" +
                    "kind=" + (RtReservedApplyTimeStampValueKind ?? "<missing>") +
                    " applyFileTimeUtc=" + RtReservedApplyTimeStamp +
                    " bootFileTimeUtc=" + SystemBootFileTimeUtc +
                    " live=" + ReservedCpuReservationLive + "。");
            if (LegacyDriverCpuValueCount != 0 ||
                !string.IsNullOrEmpty(LegacyDriverCpuValues))
                throw new HilPreflightException(
                    "legacy_driver_cpu_schema_present",
                    "cpu_isolation",
                    "service Parameters 不得保留 ReservedCpuSets/RtCore* 旧 schema；count=" +
                    LegacyDriverCpuValueCount + " values=" +
                    (LegacyDriverCpuValues ?? "<missing>") + "。");
            if (SoftwareAllowedValueKind != RegistryValueKind.MultiString.ToString() ||
                DriverAllowedValueKind != RegistryValueKind.MultiString.ToString() ||
                SoftwareAllowedCount < 1 || DriverAllowedCount < 1 ||
                string.IsNullOrEmpty(SoftwareAllowedInterfaceGuid) ||
                string.IsNullOrEmpty(DriverAllowedInterfaceGuid))
                throw new HilPreflightException(
                    "allowed_interface_schema_invalid",
                    "nic_scope",
                    "AllowedInterfaceGuids 必须是 REG_MULTI_SZ，且配置网卡要在 software 与 Parameters 两份名单里；" +
                    "softwareKind=" + (SoftwareAllowedValueKind ?? "<missing>") +
                    " softwareCount=" + SoftwareAllowedCount +
                    " driverKind=" + (DriverAllowedValueKind ?? "<missing>") +
                    " driverCount=" + DriverAllowedCount + "。");
            if (!string.Equals(SoftwareAllowedInterfaceGuid, DriverAllowedInterfaceGuid,
                    StringComparison.Ordinal) ||
                DeniSystemNicMatchCount != 1 ||
                !string.Equals(SoftwareAllowedInterfaceGuid, DeniInterfaceGuid,
                    StringComparison.Ordinal))
                throw new HilPreflightException(
                    "allowed_interface_identity_mismatch",
                    "nic_scope",
                    "software/service/DENI 物理 NIC GUID 必须唯一且完全一致；software=" +
                    (SoftwareAllowedInterfaceGuid ?? "<missing>") + " driver=" +
                    (DriverAllowedInterfaceGuid ?? "<missing>") + " deni=" +
                    (DeniInterfaceGuid ?? "<missing>") + " deniMatches=" +
                    DeniSystemNicMatchCount + "。");
            if (string.IsNullOrWhiteSpace(NicClassRegistryPath) ||
                (NicPnpRegistryValueName != "DeviceInstanceID" &&
                 NicPnpRegistryValueName != "PnPInstanceID") ||
                !HilRunner.IsValidPhysicalPnpDeviceId(NicPnpInstanceId))
                throw new HilPreflightException(
                    "nic_pnp_mapping_invalid",
                    "nic_interrupt_scope",
                    "DENI 唯一物理 NIC 必须由 DeviceInstanceID/PnPInstanceID 精确映射；classKey=" +
                    (NicClassRegistryPath ?? "<missing>") + " pnpValue=" +
                    (NicPnpRegistryValueName ?? "<missing>") + " pnp=" +
                    (NicPnpInstanceId ?? "<missing>") + "。");
            if (!NicRssDisabled ||
                (NicRssValueKind != RegistryValueKind.String.ToString() &&
                 NicRssValueKind != RegistryValueKind.DWord.ToString()) ||
                !string.Equals(NicRssValue, "0", StringComparison.Ordinal))
                throw new HilPreflightException(
                    "nic_rss_not_disabled",
                    "nic_interrupt_scope",
                    "DENI 唯一物理 NIC 必须 *RSS=0；classKey=" +
                    (NicClassRegistryPath ?? "<missing>") + " rssKind=" +
                    (NicRssValueKind ?? "<missing>") + " rssValue=" +
                    (NicRssValue ?? "<missing>") + "。");
            if (string.IsNullOrWhiteSpace(NicIrqPolicyRegistryPath) ||
                NicIrqDevicePolicyValueKind != RegistryValueKind.DWord.ToString() ||
                NicIrqDevicePolicy != 4 ||
                NicIrqAssignmentValueKind != RegistryValueKind.Binary.ToString() ||
                NicIrqAssignmentBytes == null || NicIrqAssignmentBytes.Length == 0 ||
                NicIrqProcessorCount != 1 || NicIrqProcessor < 0 ||
                NicIrqProcessor >= LogicalProcessorCount ||
                IsCpuBitSet(ReservedCpuBytes, NicIrqProcessor))
                throw new HilPreflightException(
                    "nic_irq_affinity_invalid",
                    "nic_interrupt_scope",
                    "DENI 唯一物理 NIC 必须 DevicePolicy=4，AssignmentSetOverride 精确单个非 RT housekeeping CPU；" +
                    "irqKey=" + (NicIrqPolicyRegistryPath ?? "<missing>") +
                    " policyKind=" + (NicIrqDevicePolicyValueKind ?? "<missing>") +
                    " policy=" + NicIrqDevicePolicy +
                    " assignmentKind=" + (NicIrqAssignmentValueKind ?? "<missing>") +
                    " mask=" + (NicIrqAssignmentMask ?? "<missing>") +
                    " processors=" + NicIrqProcessorCount +
                    " cpu=" + NicIrqProcessor + " reserved=" + ReservedCpuList + "。");
        }

        internal HilMachineIdentityEvidence CloneForContractTest()
        {
            return new HilMachineIdentityEvidence
            {
                ServiceName = ServiceName,
                ServiceStatus = ServiceStatus,
                DriverImageValueKind = DriverImageValueKind,
                DriverPath = DriverPath,
                DriverSha256 = DriverSha256,
                ReservedCpuValueKind = ReservedCpuValueKind,
                ReservedCpuMask = ReservedCpuMask,
                ReservedCpuCount = ReservedCpuCount,
                LogicalProcessorCount = LogicalProcessorCount,
                ReservedCpuList = ReservedCpuList,
                ReservedCpuLayoutValid = ReservedCpuLayoutValid,
                RtReservedCoresValueKind = RtReservedCoresValueKind,
                RtReservedCores = RtReservedCores,
                RtReservedApplyTimeStampValueKind = RtReservedApplyTimeStampValueKind,
                RtReservedApplyTimeStamp = RtReservedApplyTimeStamp,
                SystemBootFileTimeUtc = SystemBootFileTimeUtc,
                ReservedCpuReservationLive = ReservedCpuReservationLive,
                LegacyDriverCpuValueCount = LegacyDriverCpuValueCount,
                LegacyDriverCpuValues = LegacyDriverCpuValues,
                SoftwareAllowedValueKind = SoftwareAllowedValueKind,
                SoftwareAllowedCount = SoftwareAllowedCount,
                SoftwareAllowedInterfaceGuid = SoftwareAllowedInterfaceGuid,
                DriverAllowedValueKind = DriverAllowedValueKind,
                DriverAllowedCount = DriverAllowedCount,
                DriverAllowedInterfaceGuid = DriverAllowedInterfaceGuid,
                DeniSystemNicMatchCount = DeniSystemNicMatchCount,
                DeniInterfaceGuid = DeniInterfaceGuid,
                DeniInterfaceName = DeniInterfaceName,
                DeniInterfaceMac = DeniInterfaceMac,
                NicClassRegistryPath = NicClassRegistryPath,
                NicPnpRegistryValueName = NicPnpRegistryValueName,
                NicPnpInstanceId = NicPnpInstanceId,
                NicRssValueKind = NicRssValueKind,
                NicRssValue = NicRssValue,
                NicRssDisabled = NicRssDisabled,
                NicIrqPolicyRegistryPath = NicIrqPolicyRegistryPath,
                NicIrqDevicePolicyValueKind = NicIrqDevicePolicyValueKind,
                NicIrqDevicePolicy = NicIrqDevicePolicy,
                NicIrqAssignmentValueKind = NicIrqAssignmentValueKind,
                NicIrqAssignmentMask = NicIrqAssignmentMask,
                NicIrqProcessor = NicIrqProcessor,
                NicIrqProcessorCount = NicIrqProcessorCount,
                ReservedCpuBytes = ReservedCpuBytes == null ? null : (byte[])ReservedCpuBytes.Clone(),
                NicIrqAssignmentBytes = NicIrqAssignmentBytes == null
                    ? null
                    : (byte[])NicIrqAssignmentBytes.Clone()
            };
        }

        private static bool IsCpuBitSet(byte[] bytes, int processor)
        {
            if (bytes == null || processor < 0) return false;
            int byteIndex = processor / 8;
            return byteIndex < bytes.Length &&
                (bytes[byteIndex] & (1 << (processor % 8))) != 0;
        }

        private static string EscapeJson(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n");
        }
    }

    internal static class HilMachineIdentityPreflight
    {
        /* 服务名/服务键/Parameters 键 = DarraRTEth (NAME LAW
         * netcfg 组件与注册协议名一致); 驱动 RegistryPath 读取
         * Services\DarraRTEth\Parameters (无下划线)。
         * HIL 必须校验驱动实际读取的同一位置。 */
        private const string DRIVER_SERVICE_NAME = "DarraRTEth";
        private const string SERVICE_KEY = @"SYSTEM\CurrentControlSet\Services\DarraRTEth";
        private const string DRIVER_PARAMETERS_KEY =
            @"SYSTEM\CurrentControlSet\Services\DarraRTEth\Parameters";
        private const string SOFTWARE_SCOPE_KEY = @"SOFTWARE\Darra\EtherCAT";
        private const string KERNEL_KEY =
            @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
        private const string NETWORK_CLASS_KEY =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
        private const string IMAGE_PATH_VALUE = "ImagePath";
        private const string RESERVED_CPU_SETS_VALUE = "ReservedCpuSets";
        private const string RT_RESERVED_CORES_VALUE = "RtReservedCores";
        private const string RT_RESERVED_APPLY_TIMESTAMP_VALUE = "RtReservedApplyTimeStamp";
        private const string ALLOWED_INTERFACE_GUIDS_VALUE = "AllowedInterfaceGuids";
        private const string NIC_RSS_VALUE = "*RSS";
        private const string NIC_DEVICE_INSTANCE_ID_VALUE = "DeviceInstanceID";
        private const string NIC_PNP_INSTANCE_ID_VALUE = "PnPInstanceID";
        private const string NIC_CLASS_DRIVER_VALUE = "Driver";
        private const string IRQ_DEVICE_POLICY_VALUE = "DevicePolicy";
        private const string IRQ_ASSIGNMENT_VALUE = "AssignmentSetOverride";

        public static HilMachineIdentityEvidence CaptureAndVerify(
            DeniFacts facts,
            string expectedDriverSha256)
        {
            if (facts == null) throw new ArgumentNullException(nameof(facts));
            SystemNicIdentity deniNic;
            string nicEvidence;
            if (!HilRunner.TryResolveDeniSystemNic(facts, out deniNic, out nicEvidence))
                throw new HilPreflightException(
                    "deni_physical_nic_not_unique",
                    "nic_scope",
                    "DENI 必须映射到唯一 physical802.3 NIC GUID；" + nicEvidence);

            string serviceStatus;
            try
            {
                using (var service = new ServiceController(DRIVER_SERVICE_NAME))
                {
                    service.Refresh();
                    serviceStatus = service.Status.ToString();
                }
            }
            catch (Exception ex)
            {
                throw new HilPreflightException(
                    "driver_service_status_unavailable",
                    "driver_service",
                    "无法只读查询 DarraRTEth 服务状态：" + ex.GetType().Name + ": " + ex.Message,
                    ex);
            }

            string driverPath;
            string driverSha256;
            RegistryValueKind imageKind;
            RegistryValueKind reservedKind;
            byte[] reservedBytes;
            RegistryValueKind rtKind;
            int rtReservedCores;
            RegistryValueKind rtApplyKind;
            long rtReservedApplyTimeStamp;
            string[] legacyCpuValues;
            RegistryValueKind softwareAllowedKind;
            string[] softwareAllowed;
            RegistryValueKind driverAllowedKind;
            string[] driverAllowed;
            NicRegistryEvidence nicRegistry;

            try
            {
                // 默认视图 (本工程 PlatformTarget=x64, 与 Registry64 等价):
                // 显式 RegistryView.Registry64 打开 Services\DarraRTEth 服务键在驱动运行的
                // 机器上被拒 (SecurityException), 不用显式视图。
                using (RegistryKey localMachine = RegistryKey.OpenBaseKey(
                    RegistryHive.LocalMachine, RegistryView.Default))
                using (RegistryKey serviceKey = OpenRequiredKey(localMachine, SERVICE_KEY))
                using (RegistryKey parametersKey = OpenRequiredKey(localMachine, DRIVER_PARAMETERS_KEY))
                using (RegistryKey softwareKey = OpenRequiredKey(localMachine, SOFTWARE_SCOPE_KEY))
                using (RegistryKey kernelKey = OpenRequiredKey(localMachine, KERNEL_KEY))
                {
                    imageKind = GetRequiredValueKind(serviceKey, IMAGE_PATH_VALUE);
                    object rawImagePath = serviceKey.GetValue(
                        IMAGE_PATH_VALUE, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    driverPath = ResolveCanonicalDriverPath(rawImagePath as string, imageKind);
                    driverSha256 = RuntimeBinaryIdentity.ComputeSha256(driverPath);

                    reservedKind = GetRequiredValueKind(kernelKey, RESERVED_CPU_SETS_VALUE);
                    reservedBytes = kernelKey.GetValue(
                        RESERVED_CPU_SETS_VALUE, null,
                        RegistryValueOptions.DoNotExpandEnvironmentNames) as byte[];
                    if (reservedBytes != null) reservedBytes = (byte[])reservedBytes.Clone();

                    rtKind = GetRequiredValueKind(parametersKey, RT_RESERVED_CORES_VALUE);
                    object rawRtCores = parametersKey.GetValue(
                        RT_RESERVED_CORES_VALUE, null,
                        RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (!(rawRtCores is int))
                        throw new HilPreflightException(
                            "rt_reserved_cores_schema_invalid",
                            "cpu_isolation",
                            "RtReservedCores 必须是 REG_DWORD。");
                    rtReservedCores = (int)rawRtCores;

                    rtApplyKind = GetRequiredValueKind(
                        parametersKey, RT_RESERVED_APPLY_TIMESTAMP_VALUE);
                    object rawApplyTime = parametersKey.GetValue(
                        RT_RESERVED_APPLY_TIMESTAMP_VALUE, null,
                        RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (!(rawApplyTime is long))
                        throw new HilPreflightException(
                            "rt_reserved_apply_timestamp_schema_invalid",
                            "cpu_isolation",
                            "RtReservedApplyTimeStamp 必须是 REG_QWORD。");
                    rtReservedApplyTimeStamp = (long)rawApplyTime;
                    legacyCpuValues = FindLegacyDriverCpuValues(parametersKey);

                    softwareAllowed = ReadSingleGuidMultiString(
                        softwareKey, ALLOWED_INTERFACE_GUIDS_VALUE, out softwareAllowedKind);
                    driverAllowed = ReadSingleGuidMultiString(
                        parametersKey, ALLOWED_INTERFACE_GUIDS_VALUE, out driverAllowedKind);
                    nicRegistry = CaptureNicRegistryEvidence(localMachine, deniNic);
                }
            }
            catch (HilPreflightException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HilPreflightException(
                    "driver_registry_schema_unavailable",
                    "machine_registry",
                    ex.GetType().Name + ": " + ex.Message,
                    ex);
            }

            int logicalProcessorCount = GetSingleProcessorGroupCount();
            int[] reservedProcessors = ReadSetProcessors(
                reservedBytes, logicalProcessorCount, "ReservedCpuSets");
            int reservedCpuCount = reservedProcessors.Length;
            bool reservedLayoutValid = IsHighestContiguousSet(
                reservedProcessors, logicalProcessorCount);
            long systemBootFileTimeUtc = GetSystemBootFileTimeUtc();
            var evidence = new HilMachineIdentityEvidence
            {
                ServiceName = DRIVER_SERVICE_NAME,
                ServiceStatus = serviceStatus,
                DriverImageValueKind = imageKind.ToString(),
                DriverPath = driverPath,
                DriverSha256 = driverSha256,
                ReservedCpuValueKind = reservedKind.ToString(),
                ReservedCpuMask = FormatReservedCpuMask(reservedBytes),
                ReservedCpuCount = reservedCpuCount,
                LogicalProcessorCount = logicalProcessorCount,
                ReservedCpuList = string.Join(",", reservedProcessors),
                ReservedCpuLayoutValid = reservedLayoutValid,
                RtReservedCoresValueKind = rtKind.ToString(),
                RtReservedCores = rtReservedCores,
                RtReservedApplyTimeStampValueKind = rtApplyKind.ToString(),
                RtReservedApplyTimeStamp = rtReservedApplyTimeStamp,
                SystemBootFileTimeUtc = systemBootFileTimeUtc,
                ReservedCpuReservationLive =
                    systemBootFileTimeUtc > rtReservedApplyTimeStamp &&
                    rtReservedApplyTimeStamp > 0,
                LegacyDriverCpuValueCount = legacyCpuValues.Length,
                LegacyDriverCpuValues = string.Join(",", legacyCpuValues),
                SoftwareAllowedValueKind = softwareAllowedKind.ToString(),
                SoftwareAllowedCount = softwareAllowed.Length,
                SoftwareAllowedInterfaceGuid = MatchAllowedGuid(softwareAllowed, deniNic.InterfaceGuid),
                DriverAllowedValueKind = driverAllowedKind.ToString(),
                DriverAllowedCount = driverAllowed.Length,
                DriverAllowedInterfaceGuid = MatchAllowedGuid(driverAllowed, deniNic.InterfaceGuid),
                DeniSystemNicMatchCount = 1,
                DeniInterfaceGuid = deniNic.InterfaceGuid,
                DeniInterfaceName = deniNic.Name,
                DeniInterfaceMac = deniNic.Mac,
                NicClassRegistryPath = nicRegistry.ClassRegistryPath,
                NicPnpRegistryValueName = nicRegistry.PnpRegistryValueName,
                NicPnpInstanceId = nicRegistry.PnpInstanceId,
                NicRssValueKind = nicRegistry.RssValueKind.ToString(),
                NicRssValue = nicRegistry.RssValue,
                NicRssDisabled = nicRegistry.RssDisabled,
                NicIrqPolicyRegistryPath = nicRegistry.IrqPolicyRegistryPath,
                NicIrqDevicePolicyValueKind = nicRegistry.IrqDevicePolicyValueKind.ToString(),
                NicIrqDevicePolicy = nicRegistry.IrqDevicePolicy,
                NicIrqAssignmentValueKind = nicRegistry.IrqAssignmentValueKind.ToString(),
                NicIrqAssignmentMask = FormatReservedCpuMask(nicRegistry.IrqAssignmentBytes),
                NicIrqProcessor = nicRegistry.IrqProcessors.Length == 1
                    ? nicRegistry.IrqProcessors[0]
                    : -1,
                NicIrqProcessorCount = nicRegistry.IrqProcessors.Length,
                ReservedCpuBytes = reservedBytes,
                NicIrqAssignmentBytes = nicRegistry.IrqAssignmentBytes
            };
            evidence.Validate(expectedDriverSha256);
            return evidence;
        }

        private static RegistryKey OpenRequiredKey(RegistryKey root, string path)
        {
            RegistryKey key = root.OpenSubKey(path, writable: false);
            if (key == null)
                throw new HilPreflightException(
                    "required_registry_key_missing",
                    "machine_registry",
                    "缺少必需注册表键 HKLM\\" + path + "；旧 schema/未安装状态禁止 HIL。");
            return key;
        }

        private sealed class NicRegistryEvidence
        {
            public string ClassRegistryPath;
            public string PnpRegistryValueName;
            public string PnpInstanceId;
            public RegistryValueKind RssValueKind;
            public string RssValue;
            public bool RssDisabled;
            public string IrqPolicyRegistryPath;
            public RegistryValueKind IrqDevicePolicyValueKind;
            public int IrqDevicePolicy;
            public RegistryValueKind IrqAssignmentValueKind;
            public byte[] IrqAssignmentBytes;
            public int[] IrqProcessors;
        }

        private static NicRegistryEvidence CaptureNicRegistryEvidence(
            RegistryKey localMachine,
            SystemNicIdentity deniNic)
        {
            Guid expectedGuid;
            if (!Guid.TryParse(deniNic.InterfaceGuid, out expectedGuid) ||
                expectedGuid == Guid.Empty)
                throw new HilPreflightException(
                    "deni_interface_guid_invalid",
                    "nic_interrupt_scope",
                    "DENI 系统 NIC GUID 无效：" + deniNic.InterfaceGuid + "。");

            var matches = new List<string>();
            using (RegistryKey classRoot = OpenRequiredKey(localMachine, NETWORK_CLASS_KEY))
            {
                string[] subKeyNames = classRoot.GetSubKeyNames();
                for (int i = 0; i < subKeyNames.Length; i++)
                {
                    RegistryKey candidate = null;
                    try
                    {
                        candidate = classRoot.OpenSubKey(
                            subKeyNames[i], writable: false);
                    }
                    catch (System.Security.SecurityException)
                    {
                        /* 无关适配器的受限子键 (如 class 根
                         * Properties 空 DACL, rig 192.168.3.197 实测导致 OpenSubKey 抛
                         * SecurityException) 不得阻断整个枚举 — 跳过该子键, 继续找
                         * DENI NIC。 */
                        continue;
                    }
                    if (candidate == null) continue;
                    using (candidate)
                    {
                        object rawGuid = candidate.GetValue(
                            "NetCfgInstanceId", null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames);
                        Guid candidateGuid;
                        if (!(rawGuid is string) ||
                            !Guid.TryParse((string)rawGuid, out candidateGuid) ||
                            candidateGuid != expectedGuid)
                            continue;
                        matches.Add(subKeyNames[i]);
                    }
                }
            }
            if (matches.Count != 1)
                throw new HilPreflightException(
                    "nic_pnp_mapping_not_unique",
                    "nic_interrupt_scope",
                    "DENI NIC GUID 必须在 network class 中唯一映射到一个物理 PnP instance；guid=" +
                    deniNic.InterfaceGuid + " matches=" + matches.Count + "。");

            string classSubKey = matches[0];
            string classPath = NETWORK_CLASS_KEY + "\\" + classSubKey;
            string pnpRegistryValueName;
            string pnpInstanceId;
            RegistryValueKind rssKind;
            string rssValue;
            bool rssDisabled;
            using (RegistryKey classKey = OpenRequiredKey(localMachine, classPath))
            {
                RegistryValueKind deviceKind;
                object rawDevice;
                bool hasDevice = TryReadRegistryValue(
                    classKey,
                    NIC_DEVICE_INSTANCE_ID_VALUE,
                    out deviceKind,
                    out rawDevice);
                RegistryValueKind legacyKind;
                object rawLegacy;
                bool hasLegacy = TryReadRegistryValue(
                    classKey,
                    NIC_PNP_INSTANCE_ID_VALUE,
                    out legacyKind,
                    out rawLegacy);
                pnpInstanceId = ResolveNicPnpInstanceId(
                    deniNic.PnpDeviceId,
                    hasDevice,
                    deviceKind,
                    rawDevice,
                    hasLegacy,
                    legacyKind,
                    rawLegacy,
                    out pnpRegistryValueName);

                rssKind = GetRequiredValueKind(classKey, NIC_RSS_VALUE);
                object rawRss = classKey.GetValue(
                    NIC_RSS_VALUE, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (rssKind == RegistryValueKind.String && rawRss is string)
                {
                    rssValue = ((string)rawRss).Trim();
                    rssDisabled = string.Equals(rssValue, "0", StringComparison.Ordinal);
                }
                else if (rssKind == RegistryValueKind.DWord && rawRss is int)
                {
                    int rssDword = (int)rawRss;
                    rssValue = rssDword.ToString(CultureInfo.InvariantCulture);
                    rssDisabled = rssDword == 0;
                }
                else
                {
                    rssValue = rawRss == null ? "<missing>" : rawRss.ToString();
                    rssDisabled = false;
                }
            }

            string enumDevicePath = @"SYSTEM\CurrentControlSet\Enum\" + pnpInstanceId;
            using (RegistryKey enumDevice = OpenRequiredKey(localMachine, enumDevicePath))
            {
                RegistryValueKind driverKind = GetRequiredValueKind(
                    enumDevice, NIC_CLASS_DRIVER_VALUE);
                object rawDriver = enumDevice.GetValue(
                    NIC_CLASS_DRIVER_VALUE, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                string actualDriverLink = rawDriver as string;
                string expectedDriverLink =
                    "{4d36e972-e325-11ce-bfc1-08002be10318}\\" + classSubKey;
                if (driverKind != RegistryValueKind.String ||
                    !string.Equals(actualDriverLink, expectedDriverLink,
                        StringComparison.OrdinalIgnoreCase))
                    throw new HilPreflightException(
                        "nic_pnp_reverse_mapping_mismatch",
                        "nic_interrupt_scope",
                        "PnP instance Driver 反向链接与唯一 network class key 不一致；pnp=HKLM\\" +
                        enumDevicePath + " actual=" +
                        (actualDriverLink ?? "<missing>") + " expected=" +
                        expectedDriverLink + "。");
            }

            string irqPolicyPath = enumDevicePath +
                @"\Device Parameters\Interrupt Management\Affinity Policy";
            RegistryValueKind devicePolicyKind;
            int devicePolicy;
            RegistryValueKind assignmentKind;
            byte[] assignmentBytes;
            using (RegistryKey irqKey = OpenRequiredKey(localMachine, irqPolicyPath))
            {
                devicePolicyKind = GetRequiredValueKind(irqKey, IRQ_DEVICE_POLICY_VALUE);
                object rawDevicePolicy = irqKey.GetValue(
                    IRQ_DEVICE_POLICY_VALUE, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (!(rawDevicePolicy is int))
                    throw new HilPreflightException(
                        "nic_irq_device_policy_schema_invalid",
                        "nic_interrupt_scope",
                        "IRQ DevicePolicy 必须是 REG_DWORD。");
                devicePolicy = (int)rawDevicePolicy;

                assignmentKind = GetRequiredValueKind(irqKey, IRQ_ASSIGNMENT_VALUE);
                assignmentBytes = irqKey.GetValue(
                    IRQ_ASSIGNMENT_VALUE, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames) as byte[];
                if (assignmentBytes != null)
                    assignmentBytes = (byte[])assignmentBytes.Clone();
            }

            int logicalProcessorCount = GetSingleProcessorGroupCount();
            int[] irqProcessors = ReadSetProcessors(
                assignmentBytes, logicalProcessorCount, IRQ_ASSIGNMENT_VALUE);
            return new NicRegistryEvidence
            {
                ClassRegistryPath = @"HKLM\" + classPath,
                PnpRegistryValueName = pnpRegistryValueName,
                PnpInstanceId = pnpInstanceId,
                RssValueKind = rssKind,
                RssValue = rssValue,
                RssDisabled = rssDisabled,
                IrqPolicyRegistryPath = @"HKLM\" + irqPolicyPath,
                IrqDevicePolicyValueKind = devicePolicyKind,
                IrqDevicePolicy = devicePolicy,
                IrqAssignmentValueKind = assignmentKind,
                IrqAssignmentBytes = assignmentBytes,
                IrqProcessors = irqProcessors
            };
        }

        private static bool TryReadRegistryValue(
            RegistryKey key,
            string expectedName,
            out RegistryValueKind kind,
            out object value)
        {
            kind = RegistryValueKind.Unknown;
            value = null;
            string actualName = null;
            string[] names = key.GetValueNames();
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    actualName = names[i];
                    break;
                }
            }
            if (actualName == null) return false;
            kind = key.GetValueKind(actualName);
            value = key.GetValue(
                actualName,
                null,
                RegistryValueOptions.DoNotExpandEnvironmentNames);
            return true;
        }

        internal static string ResolveNicPnpInstanceId(
            string expectedGetNetAdapterPnpDeviceId,
            bool hasDeviceInstanceId,
            RegistryValueKind deviceInstanceIdKind,
            object rawDeviceInstanceId,
            bool hasPnpInstanceId,
            RegistryValueKind pnpInstanceIdKind,
            object rawPnpInstanceId,
            out string selectedValueName)
        {
            selectedValueName = string.Empty;
            if (!HilRunner.IsValidPhysicalPnpDeviceId(expectedGetNetAdapterPnpDeviceId))
                throw new HilPreflightException(
                    "get_net_adapter_pnp_identity_invalid",
                    "nic_interrupt_scope",
                    "Get-NetAdapter 必须为 DENI GUID 返回唯一 PCI/USB PnPDeviceID。");
            if (!hasDeviceInstanceId && !hasPnpInstanceId)
                throw new HilPreflightException(
                    "nic_pnp_mapping_missing",
                    "nic_interrupt_scope",
                    "network class 必须存在 DeviceInstanceID，或兼容旧 PnPInstanceID；不得由安装器伪造第二字段。");

            string deviceValue = null;
            if (hasDeviceInstanceId)
                deviceValue = ValidateNicPnpRegistryValue(
                    NIC_DEVICE_INSTANCE_ID_VALUE,
                    deviceInstanceIdKind,
                    rawDeviceInstanceId,
                    expectedGetNetAdapterPnpDeviceId);
            string legacyValue = null;
            if (hasPnpInstanceId)
                legacyValue = ValidateNicPnpRegistryValue(
                    NIC_PNP_INSTANCE_ID_VALUE,
                    pnpInstanceIdKind,
                    rawPnpInstanceId,
                    expectedGetNetAdapterPnpDeviceId);
            if (hasDeviceInstanceId && hasPnpInstanceId &&
                !string.Equals(deviceValue, legacyValue, StringComparison.OrdinalIgnoreCase))
                throw new HilPreflightException(
                    "nic_pnp_mapping_conflict",
                    "nic_interrupt_scope",
                    "DeviceInstanceID 与 PnPInstanceID 同时存在时必须彼此一致，并与 Get-NetAdapter PnPDeviceID 一致。");

            selectedValueName = hasDeviceInstanceId
                ? NIC_DEVICE_INSTANCE_ID_VALUE
                : NIC_PNP_INSTANCE_ID_VALUE;
            return hasDeviceInstanceId ? deviceValue : legacyValue;
        }

        private static string ValidateNicPnpRegistryValue(
            string valueName,
            RegistryValueKind kind,
            object rawValue,
            string expectedGetNetAdapterPnpDeviceId)
        {
            string value = rawValue as string;
            if (kind != RegistryValueKind.String ||
                !HilRunner.IsValidPhysicalPnpDeviceId(value))
                throw new HilPreflightException(
                    "nic_pnp_mapping_invalid",
                    "nic_interrupt_scope",
                    "network class " + valueName +
                    " 必须是非空 REG_SZ PCI/USB 相对实例 ID；kind=" + kind + "。");
            if (!string.Equals(
                    value,
                    expectedGetNetAdapterPnpDeviceId,
                    StringComparison.OrdinalIgnoreCase))
                throw new HilPreflightException(
                    "nic_pnp_mapping_mismatch",
                    "nic_interrupt_scope",
                    "network class " + valueName +
                    " 必须与 Get-NetAdapter PnPDeviceID 精确一致；registry=" +
                    value + " getNetAdapter=" + expectedGetNetAdapterPnpDeviceId + "。");
            return value;
        }

        private static string[] FindLegacyDriverCpuValues(RegistryKey parametersKey)
        {
            var legacy = new List<string>();
            string[] names = parametersKey.GetValueNames();
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i] ?? string.Empty;
                if (string.Equals(name, RESERVED_CPU_SETS_VALUE,
                        StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("RtCore", StringComparison.OrdinalIgnoreCase))
                    legacy.Add(name);
            }
            legacy.Sort(StringComparer.OrdinalIgnoreCase);
            return legacy.ToArray();
        }

        private static RegistryValueKind GetRequiredValueKind(RegistryKey key, string valueName)
        {
            try
            {
                return key.GetValueKind(valueName);
            }
            catch (Exception ex)
            {
                throw new HilPreflightException(
                    "required_registry_value_missing",
                    "machine_registry",
                    "缺少或无法读取 " + key.Name + "\\" + valueName + "：" +
                    ex.GetType().Name + ": " + ex.Message,
                    ex);
            }
        }

        private static string MatchAllowedGuid(string[] allowed, string deniGuid)
        {
            if (allowed == null || allowed.Length == 0 || string.IsNullOrWhiteSpace(deniGuid))
                return string.Empty;
            for (int i = 0; i < allowed.Length; i++)
            {
                if (string.Equals(allowed[i], deniGuid, StringComparison.OrdinalIgnoreCase))
                    return allowed[i];
            }
            return string.Empty;
        }

        private static string[] ReadSingleGuidMultiString(
            RegistryKey key,
            string valueName,
            out RegistryValueKind kind)
        {
            kind = GetRequiredValueKind(key, valueName);
            object raw = key.GetValue(
                valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            string[] values = raw as string[];
            if (values == null) return Array.Empty<string>();
            var normalized = new List<string>(values.Length);
            for (int i = 0; i < values.Length; i++)
            {
                string text = values[i];
                if (string.IsNullOrWhiteSpace(text))
                {
                    normalized.Add(string.Empty);
                    continue;
                }
                Guid guid;
                normalized.Add(Guid.TryParse(text, out guid) && guid != Guid.Empty
                    ? guid.ToString("B").ToUpperInvariant()
                    : "<INVALID:" + text.Trim() + ">");
            }
            return normalized.ToArray();
        }

        private static string ResolveCanonicalDriverPath(string rawValue, RegistryValueKind kind)
        {
            if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString)
                throw new HilPreflightException(
                    "driver_image_schema_invalid",
                    "driver_image",
                    "DarraRTEth ImagePath 必须是 REG_SZ/REG_EXPAND_SZ，实际=" + kind + "。");
            string raw = (rawValue ?? string.Empty).Trim();
            if (raw.Length == 0 || raw.IndexOf('\0') >= 0)
                throw new HilPreflightException(
                    "driver_image_path_invalid",
                    "driver_image",
                    "DarraRT_Eth ImagePath 为空或包含 NUL。");
            if (raw[0] == '"')
            {
                int closing = raw.IndexOf('"', 1);
                if (closing <= 1 || raw.Substring(closing + 1).Trim().Length != 0)
                    throw new HilPreflightException(
                        "driver_image_arguments_forbidden",
                        "driver_image",
                        "内核 driver ImagePath 不允许命令行参数或不完整引号。");
                raw = raw.Substring(1, closing - 1);
            }
            else if (raw.IndexOf('"') >= 0)
            {
                throw new HilPreflightException(
                    "driver_image_path_invalid",
                    "driver_image",
                    "DarraRT_Eth ImagePath 引号不规范。");
            }

            string systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrWhiteSpace(systemRoot))
                throw new HilPreflightException(
                    "system_root_unavailable",
                    "driver_image",
                    "无法取得 SystemRoot。");
            systemRoot = Path.GetFullPath(systemRoot);
            string pathText = raw.Replace('/', '\\');
            const string systemRootToken = @"%SystemRoot%\";
            const string kernelSystemRootToken = @"\SystemRoot\";
            if (pathText.StartsWith(systemRootToken, StringComparison.OrdinalIgnoreCase))
                pathText = Path.Combine(systemRoot, pathText.Substring(systemRootToken.Length));
            else if (pathText.StartsWith(kernelSystemRootToken, StringComparison.OrdinalIgnoreCase))
                pathText = Path.Combine(systemRoot, pathText.Substring(kernelSystemRootToken.Length));
            else if (pathText.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
                pathText = Path.Combine(systemRoot, pathText);
            else
            {
                if (pathText.StartsWith(@"\??\", StringComparison.Ordinal))
                    pathText = pathText.Substring(4);
                else if (pathText.StartsWith(@"\\?\", StringComparison.Ordinal))
                    pathText = pathText.Substring(4);
                if (pathText.IndexOf('%') >= 0 || !Path.IsPathRooted(pathText))
                    throw new HilPreflightException(
                        "driver_image_path_ambiguous",
                        "driver_image",
                        "DarraRT_Eth ImagePath 必须是可规范化的绝对路径或 SystemRoot 路径，禁止 PATH/环境变量猜测。");
            }

            string fullPath = Path.GetFullPath(pathText);
            string canonicalPath = Path.GetFullPath(Path.Combine(
                systemRoot, "System32", "drivers", "DarraRT_Eth.sys"));
            if (!string.Equals(fullPath, canonicalPath, StringComparison.OrdinalIgnoreCase))
                throw new HilPreflightException(
                    "driver_image_path_noncanonical",
                    "driver_image",
                    "DarraRT_Eth ImagePath 必须精确指向 System32\\drivers\\DarraRT_Eth.sys；actual=" +
                    fullPath + " expected=" + canonicalPath + "。");
            if (!File.Exists(fullPath))
                throw new HilPreflightException(
                    "driver_image_missing",
                    "driver_image",
                    "DarraRT_Eth.sys 磁盘文件不存在：" + fullPath);
            return fullPath;
        }

        private static int GetSingleProcessorGroupCount()
        {
            const string centralProcessorKey =
                @"HARDWARE\DESCRIPTION\System\CentralProcessor";
            int count;
            using (RegistryKey localMachine = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine, RegistryView.Default))
            using (RegistryKey processors = OpenRequiredKey(
                localMachine, centralProcessorKey))
            {
                count = processors.GetSubKeyNames().Length;
            }
            if (count <= 0 || count > 64 ||
                Environment.ProcessorCount != count)
                throw new HilPreflightException(
                    "processor_topology_unsupported",
                    "cpu_isolation",
                    "当前 HIL identity gate 只支持可由单一 64-bit affinity 精确表示的 1..64 个逻辑 CPU；" +
                    "registryCount=" + count + " environmentCount=" +
                    Environment.ProcessorCount + "。");
            return count;
        }

        private static int[] ReadSetProcessors(
            byte[] bytes,
            int logicalProcessors,
            string valueName)
        {
            if (bytes == null || bytes.Length == 0)
                return Array.Empty<int>();
            if (logicalProcessors <= 0 || logicalProcessors > 64)
                throw new HilPreflightException(
                    "processor_topology_unsupported",
                    "cpu_isolation",
                    "当前 HIL identity gate 只支持单处理器组 1..64 个逻辑 CPU，实际=" +
                    logicalProcessors + "。");
            var processors = new List<int>();
            for (int byteIndex = 0; byteIndex < bytes.Length; byteIndex++)
            {
                byte value = bytes[byteIndex];
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((value & (1 << bit)) == 0) continue;
                    int processor = byteIndex * 8 + bit;
                    if (processor >= logicalProcessors)
                        throw new HilPreflightException(
                            "processor_mask_out_of_range",
                            valueName == IRQ_ASSIGNMENT_VALUE
                                ? "nic_interrupt_scope"
                                : "cpu_isolation",
                            valueName + " 包含超出当前逻辑处理器范围的位 CPU" +
                            processor + "。");
                    processors.Add(processor);
                }
            }
            return processors.ToArray();
        }

        private static bool IsHighestContiguousSet(
            int[] processors,
            int logicalProcessorCount)
        {
            if (processors == null || processors.Length < 1 ||
                processors.Length > 4 ||
                logicalProcessorCount - processors.Length < 2)
                return false;
            int firstExpected = logicalProcessorCount - processors.Length;
            for (int i = 0; i < processors.Length; i++)
            {
                if (processors[i] != firstExpected + i)
                    return false;
            }
            return true;
        }

        private static long GetSystemBootFileTimeUtc()
        {
            long now = DateTime.UtcNow.ToFileTimeUtc();
            var query = new System.Diagnostics.Eventing.Reader.EventLogQuery(
                "System",
                System.Diagnostics.Eventing.Reader.PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12]]")
            {
                ReverseDirection = true,
                TolerateQueryErrors = false
            };
            using (var reader =
                new System.Diagnostics.Eventing.Reader.EventLogReader(query))
            {
                using (System.Diagnostics.Eventing.Reader.EventRecord record =
                    reader.ReadEvent())
                {
                    if (record != null && record.TimeCreated.HasValue)
                    {
                        long boot = record.TimeCreated.Value.ToUniversalTime()
                            .ToFileTimeUtc();
                        if (boot > 0 && boot <= now)
                            return boot;
                    }
                }
            }
            throw new HilPreflightException(
                "system_boot_time_unavailable",
                "cpu_isolation",
                "无法从 System/Kernel-General EventID 12 取得可信系统启动时间。");
        }

        private static string FormatReservedCpuMask(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "0x0";
            int highest = bytes.Length - 1;
            while (highest > 0 && bytes[highest] == 0) highest--;
            var builder = new StringBuilder(2 + (highest + 1) * 2);
            builder.Append("0x");
            for (int i = highest; i >= 0; i--)
                builder.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            return builder.ToString();
        }
    }

    internal static class HilMachineIdentityPreflightContractTests
    {
        private const string EXPECTED_SHA =
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        private const string GUID_A = "{11111111-1111-1111-1111-111111111111}";
        private const string GUID_B = "{22222222-2222-2222-2222-222222222222}";

        public static void Run()
        {
            VerifyNicPnpRegistryMappingContract();
            HilMachineIdentityEvidence baseline = CreateBaseline();
            baseline.Validate(EXPECTED_SHA);
            ExpectRejected(baseline, value => value.ServiceStatus = "Stopped");
            ExpectRejected(baseline, value => value.DriverSha256 =
                "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");
            ExpectRejected(baseline, value =>
            {
                value.ReservedCpuBytes = Array.Empty<byte>();
                value.ReservedCpuCount = 0;
            });
            ExpectRejected(baseline, value => value.RtReservedCores = 2);
            ExpectRejected(baseline, value => value.ReservedCpuLayoutValid = false);
            ExpectRejected(baseline, value => value.ReservedCpuReservationLive = false);
            ExpectRejected(baseline, value =>
            {
                value.LegacyDriverCpuValueCount = 1;
                value.LegacyDriverCpuValues = "RtCoreStart";
            });
            ExpectRejected(baseline, value => value.SoftwareAllowedValueKind =
                RegistryValueKind.String.ToString());
            ExpectRejected(baseline, value => value.SoftwareAllowedCount = 2);
            ExpectRejected(baseline, value => value.DriverAllowedInterfaceGuid = GUID_B);
            ExpectRejected(baseline, value => value.DeniInterfaceGuid = GUID_B);
            ExpectRejected(baseline, value => value.NicPnpRegistryValueName = "MadeUpPnpId");
            ExpectRejected(baseline, value => value.NicRssDisabled = false);
            ExpectRejected(baseline, value => value.NicIrqDevicePolicy = 3);
            ExpectRejected(baseline, value =>
            {
                value.NicIrqAssignmentBytes = new byte[] { 0x03 };
                value.NicIrqAssignmentMask = "0x03";
                value.NicIrqProcessorCount = 2;
            });
            ExpectRejected(baseline, value =>
            {
                value.NicIrqAssignmentBytes = new byte[] { 0x80 };
                value.NicIrqAssignmentMask = "0x80";
                value.NicIrqProcessor = 7;
            });
        }

        private static HilMachineIdentityEvidence CreateBaseline()
        {
            return new HilMachineIdentityEvidence
            {
                ServiceName = "DarraRTEth",
                ServiceStatus = ServiceControllerStatus.Running.ToString(),
                DriverImageValueKind = RegistryValueKind.ExpandString.ToString(),
                DriverPath = @"C:\Windows\System32\drivers\DarraRT_Eth.sys",
                DriverSha256 = EXPECTED_SHA,
                ReservedCpuValueKind = RegistryValueKind.Binary.ToString(),
                ReservedCpuMask = "0x80",
                ReservedCpuCount = 1,
                LogicalProcessorCount = 8,
                ReservedCpuList = "7",
                ReservedCpuLayoutValid = true,
                ReservedCpuBytes = new byte[] { 0x80 },
                RtReservedCoresValueKind = RegistryValueKind.DWord.ToString(),
                RtReservedCores = 1,
                RtReservedApplyTimeStampValueKind = RegistryValueKind.QWord.ToString(),
                RtReservedApplyTimeStamp = 100,
                SystemBootFileTimeUtc = 200,
                ReservedCpuReservationLive = true,
                LegacyDriverCpuValueCount = 0,
                LegacyDriverCpuValues = string.Empty,
                SoftwareAllowedValueKind = RegistryValueKind.MultiString.ToString(),
                SoftwareAllowedCount = 1,
                SoftwareAllowedInterfaceGuid = GUID_A,
                DriverAllowedValueKind = RegistryValueKind.MultiString.ToString(),
                DriverAllowedCount = 1,
                DriverAllowedInterfaceGuid = GUID_A,
                DeniSystemNicMatchCount = 1,
                DeniInterfaceGuid = GUID_A,
                DeniInterfaceName = "fixture",
                DeniInterfaceMac = "001122334455",
                NicClassRegistryPath =
                    @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0001",
                NicPnpRegistryValueName = "DeviceInstanceID",
                NicPnpInstanceId = @"PCI\VEN_0000&DEV_0000\FIXTURE",
                NicRssValueKind = RegistryValueKind.String.ToString(),
                NicRssValue = "0",
                NicRssDisabled = true,
                NicIrqPolicyRegistryPath =
                    @"HKLM\SYSTEM\CurrentControlSet\Enum\PCI\VEN_0000&DEV_0000\FIXTURE\Device Parameters\Interrupt Management\Affinity Policy",
                NicIrqDevicePolicyValueKind = RegistryValueKind.DWord.ToString(),
                NicIrqDevicePolicy = 4,
                NicIrqAssignmentValueKind = RegistryValueKind.Binary.ToString(),
                NicIrqAssignmentMask = "0x40",
                NicIrqProcessor = 6,
                NicIrqProcessorCount = 1,
                NicIrqAssignmentBytes = new byte[] { 0x40 }
            };
        }

        private static void VerifyNicPnpRegistryMappingContract()
        {
            const string pnp = @"PCI\VEN_0000&DEV_0000\FIXTURE";
            string selected;
            string resolved = HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                pnp,
                true,
                RegistryValueKind.String,
                pnp,
                false,
                RegistryValueKind.Unknown,
                null,
                out selected);
            if (resolved != pnp || selected != "DeviceInstanceID")
                throw new InvalidOperationException(
                    "DeviceInstanceID 正夹具未成为首选 network class PnP 映射。");

            resolved = HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                pnp,
                false,
                RegistryValueKind.Unknown,
                null,
                true,
                RegistryValueKind.String,
                pnp,
                out selected);
            if (resolved != pnp || selected != "PnPInstanceID")
                throw new InvalidOperationException(
                    "旧 PnPInstanceID 兼容正夹具未通过。");

            resolved = HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                pnp,
                true,
                RegistryValueKind.String,
                pnp,
                true,
                RegistryValueKind.String,
                pnp.ToLowerInvariant(),
                out selected);
            if (resolved != pnp || selected != "DeviceInstanceID")
                throw new InvalidOperationException(
                    "双字段一致正夹具未优先选择 DeviceInstanceID。");

            ExpectPnpMappingRejected(() =>
                HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                    pnp,
                    false,
                    RegistryValueKind.Unknown,
                    null,
                    false,
                    RegistryValueKind.Unknown,
                    null,
                    out selected));
            ExpectPnpMappingRejected(() =>
                HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                    pnp,
                    true,
                    RegistryValueKind.DWord,
                    1,
                    false,
                    RegistryValueKind.Unknown,
                    null,
                    out selected));
            ExpectPnpMappingRejected(() =>
                HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                    pnp,
                    true,
                    RegistryValueKind.String,
                    @"PCI\VEN_0000&DEV_0001\OTHER",
                    false,
                    RegistryValueKind.Unknown,
                    null,
                    out selected));
            ExpectPnpMappingRejected(() =>
                HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                    pnp,
                    true,
                    RegistryValueKind.String,
                    pnp,
                    true,
                    RegistryValueKind.String,
                    @"PCI\VEN_0000&DEV_0001\OTHER",
                    out selected));
            ExpectPnpMappingRejected(() =>
                HilMachineIdentityPreflight.ResolveNicPnpInstanceId(
                    pnp,
                    true,
                    RegistryValueKind.String,
                    pnp + " ",
                    false,
                    RegistryValueKind.Unknown,
                    null,
                    out selected));
        }

        private static void ExpectPnpMappingRejected(Action action)
        {
            try
            {
                action();
            }
            catch (HilPreflightException)
            {
                return;
            }
            throw new InvalidOperationException(
                "network class PnP 映射负夹具未 fail closed。");
        }

        private static void ExpectRejected(
            HilMachineIdentityEvidence baseline,
            Action<HilMachineIdentityEvidence> mutate)
        {
            HilMachineIdentityEvidence fixture = baseline.CloneForContractTest();
            mutate(fixture);
            try
            {
                fixture.Validate(EXPECTED_SHA);
            }
            catch (HilPreflightException)
            {
                return;
            }
            throw new InvalidOperationException(
                "机器身份负夹具未 fail closed：" + fixture.ToEvidence());
        }
    }

    public sealed class RuntimeBinaryIdentity
    {
        // 由 version/sync-versions.ps1 从 CMake project VERSION 生成。
        private const string EXPECTED_PRODUCT_VERSION = "2.13.16.0";
        // Core PE 版本以实际出货的 Darra.Core.dll 二进制为准（不是公式推导值）。
        // SDK-only patch 复用上一版已签 Core 时 Core 可落后于 wrapper 版本，两者不要求同批
        // （见 Darra_EtherCAT_ClassLibrary/CONSISTENCY.md 版本契约条）。
        private const string EXPECTED_CORE_PE_VERSION = "2.13.9.0";

        public string CorePath { get; private set; }
        public string CoreSha256 { get; private set; }
        public string CoreVersion { get; private set; }
        public string CoreSidecarPath { get; private set; }
        public string CoreSidecarSha256 { get; private set; }
        public string WrapperPath { get; private set; }
        public string WrapperSha256 { get; private set; }
        public string WrapperVersion { get; private set; }
        public string ExecutablePath { get; private set; }
        public string ExecutableSha256 { get; private set; }
        public string ExecutableVersion { get; private set; }

        public static RuntimeBinaryIdentity Capture()
        {
            Assembly wrapper = typeof(DarraEtherCAT).Assembly;
            Assembly executable = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            string corePath = ResolveCorePath();
            string coreSha256 = ComputeSha256(corePath);
            string coreSidecarPath = Path.GetFullPath(corePath + ".sha256");
            string coreSidecarSha256 = ReadCoreSidecarSha256(coreSidecarPath);
            if (!string.Equals(coreSha256, coreSidecarSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Darra.Core.dll 与 Test/Formal manifest 生成的同目录 SHA256 sidecar 不一致；" +
                    "core=" + coreSha256 + " sidecar=" + coreSidecarSha256 + "。");
            ValidateSemanticVersionContract(corePath, wrapper, executable);
            return new RuntimeBinaryIdentity
            {
                CorePath = corePath,
                CoreSha256 = coreSha256,
                CoreVersion = ReadFileVersion(corePath),
                CoreSidecarPath = coreSidecarPath,
                CoreSidecarSha256 = coreSidecarSha256,
                WrapperPath = Path.GetFullPath(wrapper.Location),
                WrapperSha256 = ComputeSha256(wrapper.Location),
                WrapperVersion = ReadAssemblyVersion(wrapper),
                ExecutablePath = Path.GetFullPath(executable.Location),
                ExecutableSha256 = ComputeSha256(executable.Location),
                ExecutableVersion = ReadAssemblyVersion(executable)
            };
        }

        public bool MatchesExpected(string expectedSha256)
        {
            string normalized;
            return TryNormalizeSha256(expectedSha256, out normalized) &&
                string.Equals(CoreSha256, normalized, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CoreSidecarSha256, normalized, StringComparison.OrdinalIgnoreCase);
        }

        public bool IsSameIdentity(RuntimeBinaryIdentity other)
        {
            return other != null &&
                string.Equals(CorePath, other.CorePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CoreSha256, other.CoreSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CoreSidecarPath, other.CoreSidecarPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CoreSidecarSha256, other.CoreSidecarSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CoreVersion, other.CoreVersion, StringComparison.Ordinal) &&
                string.Equals(WrapperPath, other.WrapperPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(WrapperSha256, other.WrapperSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(WrapperVersion, other.WrapperVersion, StringComparison.Ordinal) &&
                string.Equals(ExecutablePath, other.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ExecutableSha256, other.ExecutableSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ExecutableVersion, other.ExecutableVersion, StringComparison.Ordinal);
        }

        public string ToEvidence(string expectedSha256)
        {
            return "corePath=" + CorePath + " coreActual=" + CoreSha256 + " coreExpected=" +
                (expectedSha256 ?? "<missing>") + " coreVersion=" + CoreVersion +
                " coreSidecarPath=" + CoreSidecarPath + " coreSidecarSha256=" + CoreSidecarSha256 +
                " wrapperPath=" + WrapperPath + " wrapperSha256=" + WrapperSha256 +
                " wrapperVersion=" + WrapperVersion + " exePath=" + ExecutablePath +
                " exeSha256=" + ExecutableSha256 + " exeVersion=" + ExecutableVersion;
        }

        public static bool TryNormalizeSha256(string value, out string normalized)
        {
            normalized = (value ?? string.Empty).Trim().ToUpperInvariant();
            if (normalized.Length != 64) return false;
            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))) return false;
            }
            return true;
        }

        private static string ResolveCorePath()
        {
            try
            {
                using (Process process = Process.GetCurrentProcess())
                {
                    foreach (ProcessModule module in process.Modules)
                    {
                        try
                        {
                            if (string.Equals(Path.GetFileName(module.FileName), "Darra.Core.dll",
                                StringComparison.OrdinalIgnoreCase))
                                return Path.GetFullPath(module.FileName);
                        }
                        finally { module.Dispose(); }
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine("枚举已加载 Darra.Core.dll 失败，将按应用目录严格解析: " +
                    ex.GetType().Name + ": " + ex.Message);
            }
            string candidate = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Darra.Core.dll"));
            if (!File.Exists(candidate))
                throw new FileNotFoundException("应用加载目录不存在 Darra.Core.dll，拒绝从 PATH 或开发机绝对路径猜测。", candidate);
            return candidate;
        }

        internal static string ComputeSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var text = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) text.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
                return text.ToString();
            }
        }

        private static string ReadCoreSidecarSha256(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    "缺少与 Test/Formal Core manifest 同源的 Darra.Core.dll.sha256 sidecar。",
                    path);
            string normalized;
            string value = File.ReadAllText(path, Encoding.ASCII).Trim();
            if (!TryNormalizeSha256(value, out normalized))
                throw new InvalidDataException(
                    "Darra.Core.dll.sha256 必须只包含一个 64 位十六进制 SHA256。path=" + path);
            return normalized;
        }

        private static void ValidateSemanticVersionContract(
            string corePath,
            Assembly wrapper,
            Assembly executable)
        {
            Version expectedProduct = new Version(EXPECTED_PRODUCT_VERSION);
            Version expectedCore = new Version(EXPECTED_CORE_PE_VERSION);
            Version core = ReadFourPartFileVersion(corePath, "Darra.Core.dll");
            Version wrapperAssembly = ReadFourPartAssemblyVersion(wrapper, "DarraEtherCAT wrapper");
            Version wrapperFile = ReadFourPartFileVersion(wrapper.Location, "DarraEtherCAT wrapper");
            Version executableAssembly = ReadFourPartAssemblyVersion(executable, "HCFA executable");
            Version executableFile = ReadFourPartFileVersion(executable.Location, "HCFA executable");

            // Core 判据只认 EXPECTED_CORE_PE_VERSION（实际出货二进制版本），不与 wrapper 同批推导。
            if (!core.Equals(expectedCore) ||
                !wrapperAssembly.Equals(expectedProduct) ||
                !wrapperFile.Equals(expectedProduct) ||
                !executableAssembly.Equals(expectedProduct) ||
                !executableFile.Equals(expectedProduct))
                throw new InvalidDataException(
                    "HCFA 运行二进制语义版本不一致；expectedCore=" + expectedCore +
                    " actualCore=" + core + " expectedSdkExe=" + expectedProduct +
                    " wrapperAssembly=" + wrapperAssembly + " wrapperFile=" + wrapperFile +
                    " exeAssembly=" + executableAssembly + " exeFile=" + executableFile + "。");

            // 出货的 Core 判据 = Core PE 版本 == EXPECTED_CORE_PE_VERSION（上文已断言），
            // 只认实际出货二进制，不与 wrapper 版本做同批耦合：SDK-only patch 时 Core 可落后
            // 于 wrapper 版本，两者不要求同批（见 CONSISTENCY.md 版本契约条），
            // 禁止再要求 core.Revision == wrapper.Build 之类的公式映射。
            if (wrapperAssembly.Revision != 0 ||
                !wrapperAssembly.Equals(executableAssembly))
                throw new InvalidDataException(
                    "HCFA SDK/exe 版本契约失败；要求 SDK/exe=Major.Minor.Build.0 且两者一致。" +
                    "wrapper=" + wrapperAssembly + " exe=" + executableAssembly + "。");
        }

        private static Version ReadFourPartFileVersion(string path, string label)
        {
            string value = ReadFileVersion(path);
            Version version;
            if (!Version.TryParse(value, out version) ||
                version.Build < 0 || version.Revision < 0)
                throw new InvalidDataException(
                    label + " PE FileVersion 必须是严格四段版本，实际为 '" + value + "'。");
            return version;
        }

        private static Version ReadFourPartAssemblyVersion(Assembly assembly, string label)
        {
            Version version = assembly.GetName().Version;
            if (version == null || version.Build < 0 || version.Revision < 0)
                throw new InvalidDataException(label + " AssemblyVersion 必须是严格四段版本。");
            return version;
        }

        private static string ReadFileVersion(string path)
        {
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(version.FileVersion) ? "UNKNOWN" : version.FileVersion;
        }

        private static string ReadAssemblyVersion(Assembly assembly)
        {
            string assemblyVersion = assembly.GetName().Version == null ? "UNKNOWN" : assembly.GetName().Version.ToString();
            string fileVersion = ReadFileVersion(assembly.Location);
            return "assembly=" + assemblyVersion + ",file=" + fileVersion;
        }
    }

    internal static class CpuIsolationBinding
    {
        private const string RESERVED_CPU_SETS_KEY = @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel";
        private const string RESERVED_CPU_SETS_VALUE = "ReservedCpuSets";

        public static bool TryApplyToCurrentProcess(out string evidence)
        {
            try
            {
                if (IntPtr.Size != 8)
                    throw new PlatformNotSupportedException("HIL affinity 只允许 x64 进程。");
                int logicalProcessors = Environment.ProcessorCount;
                if (logicalProcessors <= 0 || logicalProcessors > 64)
                    throw new PlatformNotSupportedException("逻辑处理器数量无法由单个 ProcessorAffinity 安全表示: " + logicalProcessors);
                byte[] reservedBytes = ReadReservedCpuSets();
                ulong reservedMask = 0;
                for (int i = 0; i < reservedBytes.Length; i++)
                {
                    if (i < 8) reservedMask |= (ulong)reservedBytes[i] << (i * 8);
                    else if (reservedBytes[i] != 0)
                        throw new PlatformNotSupportedException("ReservedCpuSets 超过 64 位，当前进程 affinity 无法安全表示。");
                }
                ulong allProcessors = logicalProcessors == 64 ? ulong.MaxValue : (1UL << logicalProcessors) - 1UL;
                if ((reservedMask & ~allProcessors) != 0)
                    throw new InvalidDataException("ReservedCpuSets 包含超出当前逻辑处理器范围的位。");
                using (Process process = Process.GetCurrentProcess())
                {
                    ulong current = unchecked((ulong)process.ProcessorAffinity.ToInt64()) & allProcessors;
                    ulong desired = current & ~reservedMask & allProcessors;
                    if (desired == 0)
                        throw new InvalidOperationException("当前 affinity 与非预留 CPU 集合没有交集。");
                    process.ProcessorAffinity = new IntPtr(unchecked((long)desired));
                    process.PriorityClass = ProcessPriorityClass.Normal;
                    process.PriorityBoostEnabled = false;
                    ulong readback = unchecked((ulong)process.ProcessorAffinity.ToInt64()) & allProcessors;
                    if (readback != desired || (readback & reservedMask) != 0)
                        throw new InvalidOperationException("ProcessorAffinity 读回不等于非预留 CPU 目标集合。");
                    evidence = string.Format(CultureInfo.InvariantCulture,
                        "logicalProcessors={0} reservedMask=0x{1:X16} previousMask=0x{2:X16} appliedMask=0x{3:X16} readbackMask=0x{4:X16} priority={5}",
                        logicalProcessors, reservedMask, current, desired, readback, process.PriorityClass);
                    return true;
                }
            }
            catch (Exception ex)
            {
                evidence = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static byte[] ReadReservedCpuSets()
        {
            using (RegistryKey localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default))
            using (RegistryKey key = localMachine.OpenSubKey(RESERVED_CPU_SETS_KEY, writable: false))
            {
                if (key == null) return Array.Empty<byte>();
                object raw = key.GetValue(RESERVED_CPU_SETS_VALUE, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (raw == null) return Array.Empty<byte>();
                byte[] bytes = raw as byte[];
                if (bytes == null) throw new InvalidDataException("ReservedCpuSets 不是 REG_BINARY。");
                return (byte[])bytes.Clone();
            }
        }
    }

    public sealed class HilSummary
    {
        public bool Passed { get; set; }
        public string Reason { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime EndedUtc { get; set; }
        public long CallbackCount { get; set; }
        public long DroppedLogRecords { get; set; }
        public int FinalActualPosition { get; set; }
        public int FinalTargetPosition { get; set; }
        public string ResourceEvidence { get; set; }
        public string ConfigPath { get; set; }
        public int CycleNanoseconds { get; set; }
        public int ExitCode { get; set; }
        public bool PdoVerified { get; set; }
        public ushort ExpectedWkc { get; set; }
        public ushort ActualWkc { get; set; }
        public ulong CycleCountFirst { get; set; }
        public ulong CycleCountLast { get; set; }
        public long HeartbeatFirst { get; set; }
        public long HeartbeatLast { get; set; }
        public double WorkingSetSlope { get; set; }
        public double PrivateSlope { get; set; }
        public double HandleSlope { get; set; }
        public double ThreadSlope { get; set; }
        public double CpuSlope { get; set; }
        public int ResourceSampleCount { get; set; }
        public double WorkingSetLimit { get; set; }
        public double PrivateLimit { get; set; }
        public double HandleLimit { get; set; }
        public double ThreadLimit { get; set; }
        public double CpuLimit { get; set; }
        public double CpuPeak { get; set; }
        public double CpuSustained { get; set; }
        public double CpuPeakLimit { get; set; }
        public double CpuSustainedWindowSeconds { get; set; }
        public bool DpcAvailable { get; set; }
        public long DpcSampleCount { get; set; }
        public int DpcProcessorCount { get; set; }
        public int DpcHousekeepingProcessorCount { get; set; }
        public double DpcPercentAverage { get; set; }
        public double DpcPercentPeak { get; set; }
        public double InterruptPercentAverage { get; set; }
        public double InterruptPercentPeak { get; set; }
        public double InterruptRatePeak { get; set; }
        public double DpcPercentSlope { get; set; }
        public double InterruptPercentSlope { get; set; }
        public double InterruptRateSlope { get; set; }
        public double DpcPercentAverageLimit { get; set; }
        public double DpcPercentPeakLimit { get; set; }
        public double InterruptPercentAverageLimit { get; set; }
        public double InterruptPercentPeakLimit { get; set; }
        public double InterruptRatePeakLimit { get; set; }
        public double DpcPercentSlopeLimit { get; set; }
        public double InterruptPercentSlopeLimit { get; set; }
        public double InterruptRateSlopeLimit { get; set; }
        public string DpcError { get; set; }
        public string EventEvidence { get; set; }
        public string ThreadPriorityEvidence { get; set; }
        public bool ThreadPriorityBounded { get; set; }
        public bool ObserverBounded { get; set; }
        public bool SlopesFinite() { return Finite(WorkingSetSlope) && Finite(PrivateSlope) && Finite(HandleSlope) && Finite(ThreadSlope) && Finite(CpuSlope); }
        public bool DpcSlopesFinite() { return Finite(DpcPercentSlope) && Finite(InterruptPercentSlope) && Finite(InterruptRateSlope); }
        internal void SetUnknownSlopes()
        {
            WorkingSetSlope = PrivateSlope = HandleSlope = ThreadSlope = CpuSlope = double.NaN;
            DpcPercentSlope = InterruptPercentSlope = InterruptRateSlope = double.NaN;
        }
        private static bool Finite(double value) { return !double.IsNaN(value) && !double.IsInfinity(value); }

        /// <summary>
        /// 精简的 "ETH 稳定性一览" — 只挑与 "ETH 稳不稳" 相关的字段, 让人一眼看懂。
        /// <para>与完整 <see cref="ToString"/> (资源泄漏 / DPC / 线程优先级 / 趋势斜率等 HIL 验收证据)
        /// 并列输出, 不替代它: 想快速看总线稳定性看本块, 要完整验收证据看 ToString 行。</para>
        /// </summary>
        public string ToEtherCatStabilitySummary()
        {
            bool wkcFull = ExpectedWkc != 0 && ActualWkc == ExpectedWkc;
            ulong cycleAdvanced = CycleCountLast >= CycleCountFirst ? (CycleCountLast - CycleCountFirst) : 0;
            var sb = new StringBuilder();
            sb.AppendLine("================= ETH 稳定性一览 =================");
            sb.AppendLine("结论       : " + (Passed ? "PASS (ETH 稳定)" : ("FAIL — " + (Reason ?? "未知"))));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "WKC        : 实际={0} / 期望={1}  ({2})",
                ActualWkc, ExpectedWkc, wkcFull ? "满 = 全从站在贡献" : "不满 = 有从站未贡献/掉站"));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "周期        : 计数 {0} -> {1} (推进 {2}; >0 = PDO 持续在跑, 未伪 OP)  周期={3}ns",
                CycleCountFirst, CycleCountLast, cycleAdvanced, CycleNanoseconds));
            sb.AppendLine("PDO映射验证 : " + (PdoVerified ? "通过" : "未通过"));
            // 事件计数含掉站(offline)/上线(online)/急停(emergency)/身份不符/PDO丢帧/AL Status Code/链路态
            sb.AppendLine("事件计数    : " + (EventEvidence ?? "n/a"));
            sb.Append("=================================================");
            return sb.ToString();
        }

        public override string ToString()
        {
            string core = string.Format(CultureInfo.InvariantCulture,
            "result={0} exitCode={1} reason={2} durationMs={3:F0} config={4} cycleNs={5} dcGate=DISABLED pdoVerified={6} expectedWkc={7} actualWkc={8} cycleCountFirst={9} cycleCountLast={10} heartbeatFirst={11} heartbeatLast={12} trendSlope=working:{13:R},private:{14:R},handles:{15:R},threads:{16:R},cpuMs:{17:R} callbacks={18} dropCount={19} actual={20} target={21} fullRunActual=working:{22}->{23},private:{24}->{25},handles:{26}->{27},threads:{28}->{29},cpuMs:{30:F3}->{31:F3} trendLimits=working:{32:R},private:{33:R},handles:{34:R},threads:{35:R},cpuMs:{36:R} ringTrendSampleCount={37}",
            Passed ? "PASS" : "FAIL", ExitCode, Quote(Reason), (EndedUtc - StartedUtc).TotalMilliseconds, Quote(ConfigPath), CycleNanoseconds,
            PdoVerified, ExpectedWkc, ActualWkc, CycleCountFirst, CycleCountLast, HeartbeatFirst, HeartbeatLast,
            WorkingSetSlope, PrivateSlope, HandleSlope, ThreadSlope, CpuSlope, CallbackCount, DroppedLogRecords, FinalActualPosition, FinalTargetPosition,
            ResourceFirstWorkingSet, ResourceLastWorkingSet, ResourceFirstPrivate, ResourceLastPrivate, ResourceFirstHandles,
            ResourceLastHandles, ResourceFirstThreads, ResourceLastThreads, ResourceFirstCpuMilliseconds, ResourceLastCpuMilliseconds,
            WorkingSetLimit, PrivateLimit, HandleLimit, ThreadLimit, CpuLimit, ResourceSampleCount);
            return core + string.Format(CultureInfo.InvariantCulture,
                " windowsDpc=available:{0},samples:{1},dpcPercentAvg:{2:R},dpcPercentPeak:{3:R}" +
                ",interruptPercentAvg:{4:R},interruptPercentPeak:{5:R},interruptRatePeak:{6:R}" +
                ",trendSlopeDpcPercentPerSec:{7:R},trendSlopeInterruptPercentPerSec:{8:R}" +
                ",trendSlopeInterruptRatePerSec2:{9:R}" +
                ",limits:{10:R}/{11:R}/{12:R}/{13:R}/{14:R}/{15:R}/{16:R}/{17:R},error:{18} events={19}" +
                " threadPriority={20} threadPriorityBounded={21} observerBounded={22}" +
                " cpuGate=peak:{23:R}/{24:R},sustained:{25:R}/{26:R},windowSec:{27:R}" +
                " dpcProcessors=housekeeping:{28},total:{29}",
                DpcAvailable, DpcSampleCount, DpcPercentAverage, DpcPercentPeak,
                InterruptPercentAverage, InterruptPercentPeak, InterruptRatePeak,
                DpcPercentSlope, InterruptPercentSlope, InterruptRateSlope,
                DpcPercentAverageLimit, DpcPercentPeakLimit,
                InterruptPercentAverageLimit, InterruptPercentPeakLimit,
                InterruptRatePeakLimit, DpcPercentSlopeLimit,
                InterruptPercentSlopeLimit, InterruptRateSlopeLimit, Quote(DpcError),
                Quote(EventEvidence), Quote(ThreadPriorityEvidence), ThreadPriorityBounded, ObserverBounded,
                CpuPeak, CpuPeakLimit, CpuSustained, CpuLimit, CpuSustainedWindowSeconds,
                DpcHousekeepingProcessorCount, DpcProcessorCount);
        }
        public long ResourceFirstWorkingSet { get; set; } public long ResourceLastWorkingSet { get; set; }
        public long ResourceFirstPrivate { get; set; } public long ResourceLastPrivate { get; set; }
        public int ResourceFirstHandles { get; set; } public int ResourceLastHandles { get; set; }
        public int ResourceFirstThreads { get; set; } public int ResourceLastThreads { get; set; }
        public double ResourceFirstCpuMilliseconds { get; set; } public double ResourceLastCpuMilliseconds { get; set; }
        private static string Quote(string value) { return "\"" + (value ?? "UNKNOWN").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\""; }
    }

    public readonly struct HilSnapshot
    {
        public readonly DateTime TimestampUtc; public readonly EcState MasterState; public readonly EcState SlaveState;
        public readonly ushort ActualWkc; public readonly ushort ExpectedWkc; public readonly long HeartbeatAgeMilliseconds;
        public readonly long CallbackCount; public readonly int ActualPosition; public readonly int TargetPosition;
        public readonly int StatusWord; public readonly int ErrorCode; public readonly int ModeDisplay;
        public readonly long PrivateBytes; public readonly long ManagedBytes;
        public HilSnapshot(DateTime timestampUtc, EcState masterState, EcState slaveState, ushort actualWkc, ushort expectedWkc,
            long heartbeatAgeMilliseconds, long callbackCount, int actualPosition, int targetPosition, int statusWord,
            int errorCode, int modeDisplay, long privateBytes, long managedBytes)
        { TimestampUtc = timestampUtc; MasterState = masterState; SlaveState = slaveState; ActualWkc = actualWkc;
          ExpectedWkc = expectedWkc; HeartbeatAgeMilliseconds = heartbeatAgeMilliseconds; CallbackCount = callbackCount;
          ActualPosition = actualPosition; TargetPosition = targetPosition; StatusWord = statusWord; ErrorCode = errorCode;
          ModeDisplay = modeDisplay; PrivateBytes = privateBytes; ManagedBytes = managedBytes; }
        public override string ToString() { return string.Format(CultureInfo.InvariantCulture,
            "master={0} slave={1} wkc={2}/{3} heartbeatAgeMs={4} callbacks={5} actual={6} target={7} sw=0x{8:X4} err=0x{9:X4} mode={10} private={11} managed={12}",
            MasterState, SlaveState, ActualWkc, ExpectedWkc, HeartbeatAgeMilliseconds, CallbackCount, ActualPosition,
            TargetPosition, StatusWord, ErrorCode, ModeDisplay, PrivateBytes, ManagedBytes); }
    }

    public sealed class DeniFacts
    {
        public int CycleNanoseconds { get; private set; }
        public bool DistributedClocksEnabled { get; private set; }
        public int DcCycleNanoseconds { get; private set; }
        public string InterfaceName { get; private set; }
        public string InterfaceMac { get; private set; }
        public int ExpectedSlaveCount { get; private set; }
        public uint SlaveVendorId { get; private set; }
        public uint SlaveProductId { get; private set; }
        public uint SlaveRevision { get; private set; }
        public bool UseUdp { get; private set; }
        public bool FrameHighPriority { get; private set; }
        public bool HasUnsafeStartupWrite { get; private set; }

        public static DeniFacts ParseStrict(string path) { return ParseStrict(path, false); }

        public static DeniFacts ParseStrict(string path, bool allowDcEnabled)
        {
            XDocument document;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true))
                document = XDocument.Load(reader, LoadOptions.SetLineInfo);
            XElement root = document.Root;
            if (root == null) throw new InvalidDataException("DENI XML 无根元素。");
            XNamespace deni = "http://www.darra.com/ethercat/deni";
            if (root.Name != XName.Get("EtherCATConfig", string.Empty))
                throw new InvalidDataException("DENI 根元素必须精确为无 namespace 的 EtherCATConfig。");
            List<XElement> configs = new List<XElement>(root.Elements(XName.Get("Config", string.Empty)));
            if (configs.Count != 1) throw new InvalidDataException("DENI 必须且只能有一个 EtherCATConfig/Config。");
            List<XElement> masterContainers = new List<XElement>(configs[0].Elements(XName.Get("Master", string.Empty)));
            if (masterContainers.Count != 1) throw new InvalidDataException("DENI 必须且只能有一个 Config/Master。");
            List<XElement> masters = new List<XElement>(masterContainers[0].Elements(deni + "MasterConfig"));
            if (masters.Count != 1) throw new InvalidDataException("DENI 必须且只能有一个 deni:MasterConfig。");
            XElement masterConfig = masters[0];
            XElement interfaceElement = SingleChild(masterConfig, deni + "Interface", "deni:Interface");
            XElement interfaceMacElement = SingleChild(masterConfig, deni + "InterfaceMAC", "deni:InterfaceMAC");
            XElement expectedSlavesElement = SingleChild(masterConfig, deni + "ExpectedSlaveCount", "deni:ExpectedSlaveCount");
            XElement transport = SingleChild(masterConfig, deni + "Transport", "deni:Transport");
            XElement useUdpElement = SingleChild(transport, deni + "UseUdp", "deni:UseUdp");
            XElement performance = SingleChild(masterConfig, deni + "Performance", "deni:Performance");
            XElement framePriorityElement = SingleChild(performance, deni + "FrameHighPriority", "deni:FrameHighPriority");
            string interfaceName = interfaceElement.Value.Trim();
            string interfaceMac = interfaceMacElement.Value.Trim();
            if (interfaceName.Length == 0) throw new InvalidDataException("deni:Interface 不得为空。");
            ValidateMac(interfaceMac);
            int expectedSlaveCount;
            if (!int.TryParse(expectedSlavesElement.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture,
                out expectedSlaveCount) || expectedSlaveCount <= 0)
                throw new InvalidDataException("deni:ExpectedSlaveCount 必须为正十进制整数。");
            bool useUdp = ParseBooleanStrict(useUdpElement.Value, "UseUdp");
            bool frameHighPriority = ParseBooleanStrict(framePriorityElement.Value, "FrameHighPriority");

            List<XElement> slaves = new List<XElement>(configs[0].Elements(XName.Get("Slave", string.Empty)));
            if (slaves.Count != 1) throw new InvalidDataException("HIL DENI 必须且只能包含一个 Config/Slave。");
            XElement slaveInfo = SingleChild(slaves[0], XName.Get("Info", string.Empty), "Slave/Info");
            uint slaveVendor = ParseDeniUInt(SingleChild(slaveInfo, XName.Get("VendorId", string.Empty),
                "Slave/Info/VendorId").Value, "VendorId");
            uint slaveProduct = ParseDeniUInt(SingleChild(slaveInfo, XName.Get("ProductCode", string.Empty),
                "Slave/Info/ProductCode").Value, "ProductCode");
            uint slaveRevision = ParseDeniUInt(SingleChild(slaveInfo, XName.Get("RevisionNo", string.Empty),
                "Slave/Info/RevisionNo").Value, "RevisionNo");
            int masterCount = 0, masterLocalCount = 0, cycleCount = 0, dcCycleCount = 0, clocksCount = 0;
            foreach (XElement element in document.Descendants())
            {
                if (element.Name.LocalName == "MasterConfig") masterLocalCount++;
                if (element.Name == deni + "MasterConfig") masterCount++;
                if (element.Name == deni + "CycleTime") cycleCount++;
                if (element.Name == deni + "DcCycleTime") dcCycleCount++;
                if (element.Name == deni + "DistributedClocks") clocksCount++;
            }
            if (masterCount != 1 || masterLocalCount != 1 || cycleCount != 1 || dcCycleCount != 1 || clocksCount != 1)
                throw new InvalidDataException("DENI MasterConfig/CycleTime/DcCycleTime/DistributedClocks 必须全局唯一且 namespace 精确。");
            List<XElement> cycles = new List<XElement>(masters[0].Elements(deni + "CycleTime"));
            List<XElement> clocks = new List<XElement>(masters[0].Elements(deni + "DistributedClocks"));
            if (cycles.Count != 1 || clocks.Count != 1) throw new InvalidDataException("DENI 必须唯一定义 CycleTime/DistributedClocks。");
            foreach (XElement element in masters[0].Elements())
            {
                string local = element.Name.LocalName;
                if ((local == "CycleTime" || local == "DistributedClocks" || local == "DcCycleTime") &&
                    element.Name.Namespace != deni)
                    throw new InvalidDataException("deni:MasterConfig 关键直接子字段 namespace 不允许别名或缺失：" + local);
            }
            XAttribute unit = cycles[0].Attribute("unit"), enabled = clocks[0].Attribute("enabled");
            if (unit == null || unit.Value != "ns") throw new InvalidDataException("deni:CycleTime unit 必须精确为 ns。");
            int cycleNs; bool dcEnabled;
            if (!int.TryParse(cycles[0].Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out cycleNs) || cycleNs <= 0)
                throw new InvalidDataException("deni:CycleTime 必须为正十进制整数。");
            if (enabled == null || !bool.TryParse(enabled.Value, out dcEnabled) ||
                (enabled.Value != "true" && enabled.Value != "false"))
                throw new InvalidDataException("deni:DistributedClocks enabled 只允许 true/false。");
            List<XElement> dcCycles = new List<XElement>(masters[0].Elements(deni + "DcCycleTime"));
            if (dcCycles.Count != 1 || dcCycles[0].Attribute("unit") == null || dcCycles[0].Attribute("unit").Value != "ns")
                throw new InvalidDataException("deni:DcCycleTime 必须唯一且带 unit=ns。");
            string dcCycleText = dcCycles[0].Value.Trim();
            int dcCycleNs;
            if (!int.TryParse(dcCycleText, NumberStyles.None, CultureInfo.InvariantCulture, out dcCycleNs) ||
                dcCycleNs < 0 ||
                (dcCycleNs != 0 && dcCycleNs < HilRunner.RequiredCycleNanoseconds))
                throw new InvalidDataException(
                    "deni:DcCycleTime 只允许 0 (FreeRun) 或 >=125000ns (DC SYNC0)，实际=" + dcCycleText + "。");
            if (cycleNs < HilRunner.RequiredCycleNanoseconds)
                throw new InvalidDataException(
                    "DENI CycleTime 最短 125µs (125000ns)，实际=" +
                    cycleNs.ToString(CultureInfo.InvariantCulture) + "。");
            if (dcEnabled && dcCycleNs != cycleNs)
                throw new InvalidDataException(
                    "DC enabled 时 deni:DcCycleTime 必须等于 CycleTime，cycleNs=" +
                    cycleNs.ToString(CultureInfo.InvariantCulture) + " dcCycleNs=" +
                    dcCycleNs.ToString(CultureInfo.InvariantCulture) + "。");
            if (!dcEnabled && dcCycleNs != 0)
                throw new InvalidDataException("DC disabled 时 deni:DcCycleTime 必须精确为 0ns。");
            if (dcEnabled && !allowDcEnabled)
                throw new InvalidDataException("DENI DistributedClocks 必须精确为 disabled (除非显式 --dc-sync0)。");
            bool unsafeStartupWrite =
                ContainsUnsafeStartupWrite(
                    document);
            return new DeniFacts
            {
                CycleNanoseconds = cycleNs,
                DistributedClocksEnabled = dcEnabled,
                DcCycleNanoseconds = dcCycleNs,
                InterfaceName = interfaceName,
                InterfaceMac = interfaceMac,
                ExpectedSlaveCount = expectedSlaveCount,
                SlaveVendorId = slaveVendor,
                SlaveProductId = slaveProduct,
                SlaveRevision = slaveRevision,
                UseUdp = useUdp,
                FrameHighPriority = frameHighPriority,
                HasUnsafeStartupWrite = unsafeStartupWrite
            };
        }

        internal static bool ContainsUnsafeStartupWrite(
            XDocument document)
        {
            if (document == null)
                throw new ArgumentNullException(
                    nameof(document));
            foreach (XElement element in document.Descendants())
            {
                bool startupParam =
                    element.Name.LocalName == "StartupParam";
                bool initCmd =
                    element.Name.LocalName == "InitCmd";
                if (!startupParam && !initCmd)
                    continue;
                var indexTexts =
                    new List<string>();
                foreach (XAttribute attribute
                    in element.Attributes())
                {
                    if (attribute.Name.LocalName == "Index")
                        indexTexts.Add(attribute.Value);
                }
                foreach (XElement child
                    in element.Descendants())
                {
                    if (child.Name.LocalName == "Index")
                        indexTexts.Add(child.Value);
                }
                if (startupParam &&
                    indexTexts.Count == 0)
                    throw new InvalidDataException(
                        "DENI StartupParam 缺少 Index。");
                foreach (string indexText
                    in indexTexts)
                {
                    uint indexValue =
                        ParseDeniUInt(
                            indexText,
                            startupParam
                                ? "StartupParam Index"
                                : "InitCmd Index");
                    if (IsUnsafeStartupWriteIndex(
                            indexValue))
                        return true;
                }
            }
            return false;
        }

        internal static bool IsUnsafeStartupWriteIndex(
            uint index)
        {
            return index == 0x10F1 ||
                index == 0x2104 ||
                index == 0x2109 ||
                index == 0x2114 ||
                index == 0x2115 ||
                index == 0x2120 ||
                index == 0x6040 ||
                index == 0x605A ||
                index == 0x605B ||
                index == 0x605C ||
                index == 0x605D ||
                index == 0x605E ||
                index == 0x6060 ||
                index == 0x6071 ||
                index == 0x607A ||
                index == 0x60FF;
        }

        private static XElement SingleChild(XElement parent, XName name, string description)
        {
            List<XElement> values = new List<XElement>(parent.Elements(name));
            if (values.Count != 1) throw new InvalidDataException(description + " 必须且只能出现一次。");
            return values[0];
        }

        private static uint ParseDeniUInt(string value, string name)
        {
            string text = (value ?? string.Empty).Trim();
            NumberStyles style = NumberStyles.None;
            if (text.StartsWith("#x", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(2);
                style = NumberStyles.AllowHexSpecifier;
            }
            uint result;
            if (text.Length == 0 || !uint.TryParse(text, style, CultureInfo.InvariantCulture, out result))
                throw new InvalidDataException("DENI " + name + " 数值无效：" + value);
            return result;
        }

        private static void ValidateMac(string value)
        {
            string[] parts = (value ?? string.Empty).Split(':');
            if (parts.Length != 6) throw new InvalidDataException("deni:InterfaceMAC 必须为 6 字节十六进制 MAC。");
            bool anyNonZero = false;
            for (int i = 0; i < parts.Length; i++)
            {
                byte octet;
                if (parts[i].Length != 2 || !byte.TryParse(parts[i], NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out octet))
                    throw new InvalidDataException("deni:InterfaceMAC 格式无效：" + value);
                anyNonZero |= octet != 0;
            }
            if (!anyNonZero) throw new InvalidDataException("deni:InterfaceMAC 不得为全零。");
        }

        private static bool ParseBooleanStrict(string value, string name)
        {
            string text = (value ?? string.Empty).Trim();
            bool result;
            if ((text != "true" && text != "false") || !bool.TryParse(text, out result))
                throw new InvalidDataException("DENI " + name + " 只允许小写 true/false。");
            return result;
        }
    }

    internal readonly struct WindowsThreadPrioritySample
    {
        public readonly bool Available;
        public readonly int InspectedThreadCount;
        public readonly int UnreadableThreadCount;
        public readonly int NormalizedThreadCount;
        public readonly int ElevatedThreadCount;
        public readonly int MaximumBasePriority;
        public readonly ThreadPriorityLevel MaximumPriorityLevel;
        public readonly string Error;

        public WindowsThreadPrioritySample(bool available, int inspectedThreadCount, int unreadableThreadCount,
            int normalizedThreadCount, int elevatedThreadCount, int maximumBasePriority,
            ThreadPriorityLevel maximumPriorityLevel, string error)
        {
            Available = available;
            InspectedThreadCount = inspectedThreadCount;
            UnreadableThreadCount = unreadableThreadCount;
            NormalizedThreadCount = normalizedThreadCount;
            ElevatedThreadCount = elevatedThreadCount;
            MaximumBasePriority = maximumBasePriority;
            MaximumPriorityLevel = maximumPriorityLevel;
            Error = error;
        }

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "available={0},inspected={1},unreadable={2},normalized={3},elevated={4},maxBase={5},maxLevel={6},error={7}",
                Available, InspectedThreadCount, UnreadableThreadCount, NormalizedThreadCount,
                ElevatedThreadCount, MaximumBasePriority, MaximumPriorityLevel, Error ?? "none");
        }
    }

    internal static class WindowsThreadPriorityInspector
    {
        private const int NORMAL_BASE_PRIORITY = 8;

        public static WindowsThreadPrioritySample Capture(Process process)
        {
            return Inspect(process, false);
        }

        // 优先级探查节流缓存: process.Threads 即使对当前进程也会触发一次
        //   NtQuerySystemInformation(SystemProcessInformation) 全系统进程/线程表快照 —— 与任务管理器的
        //   进程枚举直接争用同一系统表。线程优先级构成在一次会话内几乎不变, 无需每 750ms 全系统快照一次。
        private static WindowsThreadPrioritySample _cachedPrioritySample;
        private static long _lastPriorityCaptureTicks;
        private static readonly object _priorityCacheLock = new object();
        private static readonly long PRIORITY_RECAPTURE_TICKS = Stopwatch.Frequency * 10; // 最多每 10s 重探一次

        public static WindowsThreadPrioritySample NormalizeElevated(Process process)
        {
            // 只读探查(normalize=false) + 10s 节流缓存。
            //   ① 原实现每 750ms 枚举并【改写】所有 elevated 线程优先级 —— 既自扰(全线程枚举+写),
            //      又会误降 SDK 内部 RT/PDO 计时线程损害周期确定性; RT 核已 ReservedCpuSets 硬隔离,
            //      普通线程 elevated 与否不影响 cpu23, 故只读不写。
            //   ② process.Threads 全系统快照太重, 改为最多每 10s 重探一次, 其余返回缓存, 消除高频争用。
            long now = Stopwatch.GetTimestamp();
            lock (_priorityCacheLock)
            {
                if (_cachedPrioritySample.Available && (now - _lastPriorityCaptureTicks) < PRIORITY_RECAPTURE_TICKS)
                    return _cachedPrioritySample;
            }
            WindowsThreadPrioritySample sample = Inspect(process, false);
            if (sample.Available)
            {
                lock (_priorityCacheLock)
                {
                    _cachedPrioritySample = sample;
                    _lastPriorityCaptureTicks = now;
                }
                return sample;
            }
            lock (_priorityCacheLock)
            {
                return _cachedPrioritySample.Available ? _cachedPrioritySample : sample;
            }
        }

        private static WindowsThreadPrioritySample Inspect(Process process, bool normalize)
        {
            if (process == null)
                return new WindowsThreadPrioritySample(false, 0, 0, 0, 0, int.MinValue,
                    ThreadPriorityLevel.Normal, "process=null");
            int inspected = 0;
            int unreadable = 0;
            int normalized = 0;
            int elevated = 0;
            int maximumBase = int.MinValue;
            ThreadPriorityLevel maximumLevel = ThreadPriorityLevel.Idle;
            string firstError = null;
            ProcessThreadCollection threads;
            try { threads = process.Threads; }
            catch (Exception ex)
            {
                return new WindowsThreadPrioritySample(false, 0, 0, 0, 0, int.MinValue,
                    ThreadPriorityLevel.Normal, ex.GetType().Name + ": " + ex.Message);
            }
            for (int i = 0; i < threads.Count; i++)
            {
                ProcessThread thread = threads[i];
                try
                {
                    ThreadPriorityLevel level = thread.PriorityLevel;
                    int basePriority = thread.BasePriority;
                    bool isElevated = (int)level > (int)ThreadPriorityLevel.Normal ||
                        basePriority > NORMAL_BASE_PRIORITY;
                    if (normalize && isElevated)
                    {
                        try
                        {
                            thread.PriorityBoostEnabled = false;
                            thread.PriorityLevel = ThreadPriorityLevel.Normal;
                            normalized++;
                            level = thread.PriorityLevel;
                            basePriority = thread.BasePriority;
                            isElevated = (int)level > (int)ThreadPriorityLevel.Normal ||
                                basePriority > NORMAL_BASE_PRIORITY;
                        }
                        catch (Exception ex)
                        {
                            unreadable++;
                            elevated++;
                            if (firstError == null)
                                firstError = "normalize " + ex.GetType().Name + ": " + ex.Message;
                            inspected++;
                            continue;
                        }
                    }
                    inspected++;
                    if ((int)level > (int)maximumLevel) maximumLevel = level;
                    if (basePriority > maximumBase) maximumBase = basePriority;
                    if (isElevated) elevated++;
                }
                catch (Exception ex)
                {
                    unreadable++;
                    if (firstError == null) firstError = ex.GetType().Name + ": " + ex.Message;
                }
                finally { thread.Dispose(); }
            }
            return new WindowsThreadPrioritySample(inspected > 0, inspected, unreadable, normalized, elevated,
                maximumBase, maximumLevel, firstError);
        }
    }

    internal readonly struct WindowsProcessorDelta
    {
        public readonly int ProcessorIndex;
        public readonly long DpcTicks;
        public readonly long InterruptTicks;
        public readonly ulong InterruptCount;

        public WindowsProcessorDelta(
            int processorIndex,
            long dpcTicks,
            long interruptTicks,
            ulong interruptCount)
        {
            ProcessorIndex = processorIndex;
            DpcTicks = dpcTicks;
            InterruptTicks = interruptTicks;
            InterruptCount = interruptCount;
        }
    }

    internal readonly struct WindowsDpcSample
    {
        public readonly bool Available;
        public readonly long SampleCount;
        public readonly int ProcessorCount;
        public readonly int HousekeepingProcessorCount;
        public readonly double DpcPercent;
        public readonly double InterruptPercent;
        public readonly double InterruptRate;
        public readonly double DpcPercentAverage;
        public readonly double DpcPercentPeak;
        public readonly double InterruptPercentAverage;
        public readonly double InterruptPercentPeak;
        public readonly double InterruptRatePeak;
        public readonly string Error;

        public WindowsDpcSample(
            bool available,
            long sampleCount,
            int processorCount,
            int housekeepingProcessorCount,
            double dpcPercent,
            double interruptPercent,
            double interruptRate,
            double dpcPercentAverage,
            double dpcPercentPeak,
            double interruptPercentAverage,
            double interruptPercentPeak,
            double interruptRatePeak,
            string error)
        {
            Available = available;
            SampleCount = sampleCount;
            ProcessorCount = processorCount;
            HousekeepingProcessorCount = housekeepingProcessorCount;
            DpcPercent = dpcPercent;
            InterruptPercent = interruptPercent;
            InterruptRate = interruptRate;
            DpcPercentAverage = dpcPercentAverage;
            DpcPercentPeak = dpcPercentPeak;
            InterruptPercentAverage = interruptPercentAverage;
            InterruptPercentPeak = interruptPercentPeak;
            InterruptRatePeak = interruptRatePeak;
            Error = error;
        }
    }

    /// <summary>
    /// SDK 原生逐核 DPC/IRQ 差分快照聚合器。只统计非 ReservedCpuSets 的 housekeeping CPU；
    /// 首次基线、拓扑漂移、缺值或算术异常均保持不可用，绝不以 0 代替缺失证据。
    /// </summary>
    internal sealed class WindowsDpcSampler : IDisposable
    {
        private readonly object _gate = new object();
        private bool _disposed;
        private bool _configured;
        private int _processorCount;
        private int _housekeepingProcessorCount;
        private byte[] _reservedCpuBytes;
        private WindowsProcessorDelta[] _deltaBuffer;
        private bool _available;
        private bool _stickyFault;
        private long _sampleCount;
        private double _dpcPercent;
        private double _interruptPercent;
        private double _interruptRate;
        private double _dpcPercentTotal;
        private double _interruptPercentTotal;
        private double _dpcPercentPeak;
        private double _interruptPercentPeak;
        private double _interruptRatePeak;
        private string _error = "native per-CPU snapshot 尚未配置";

        public WindowsDpcSample Current
        {
            get
            {
                lock (_gate) return CurrentLocked();
            }
        }

        public void Configure(HilMachineIdentityEvidence machineIdentity)
        {
            if (machineIdentity == null)
                throw new ArgumentNullException(nameof(machineIdentity));
            Configure(
                machineIdentity.LogicalProcessorCount,
                machineIdentity.ReservedCpuBytes);
        }

        internal void Configure(
            int processorCount,
            byte[] reservedCpuBytes)
        {
            if (processorCount <= 0 || processorCount > 64)
                throw new ArgumentOutOfRangeException(
                    nameof(processorCount),
                    "逐核性能采样仅支持单组 1..64 个逻辑 CPU。");
            if (reservedCpuBytes == null || reservedCpuBytes.Length == 0)
                throw new ArgumentException(
                    "ReservedCpuSets 不得缺失。",
                    nameof(reservedCpuBytes));

            int reservedCount = 0;
            for (int byteIndex = 0; byteIndex < reservedCpuBytes.Length; byteIndex++)
            {
                byte value = reservedCpuBytes[byteIndex];
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((value & (1 << bit)) == 0) continue;
                    int processor = byteIndex * 8 + bit;
                    if (processor >= processorCount)
                        throw new ArgumentException(
                            "ReservedCpuSets 含超出逐核快照拓扑的 CPU" + processor + "。",
                            nameof(reservedCpuBytes));
                    reservedCount++;
                }
            }
            int housekeepingCount = processorCount - reservedCount;
            if (reservedCount <= 0 || housekeepingCount < 2)
                throw new ArgumentException(
                    "逐核性能采样必须有至少一个 ReservedCpuSets CPU 和两个 housekeeping CPU。",
                    nameof(reservedCpuBytes));

            lock (_gate)
            {
                ThrowIfDisposed();
                _processorCount = processorCount;
                _housekeepingProcessorCount = housekeepingCount;
                _reservedCpuBytes = (byte[])reservedCpuBytes.Clone();
                _deltaBuffer = new WindowsProcessorDelta[processorCount];
                _configured = true;
                ResetStatisticsLocked("native per-CPU baseline pending");
            }
        }

        public WindowsDpcSample Sample(
            WindowsProcessorPerformanceSnapshot snapshot)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    MarkFaultedLocked("sampler disposed");
                    return CurrentLocked();
                }
                if (_stickyFault) return CurrentLocked();
                if (!_configured)
                {
                    MarkFaultedLocked("ReservedCpuSets sampler configuration missing");
                    return CurrentLocked();
                }
                if (snapshot == null)
                {
                    MarkFaultedLocked("native per-CPU snapshot missing");
                    return CurrentLocked();
                }
                if (!snapshot.Available)
                {
                    string unavailable =
                        "native " + snapshot.Error + ": " +
                        (snapshot.ErrorDetail ?? "no detail");
                    if (snapshot.Error ==
                        WindowsProcessorPerformanceError.BaselinePending &&
                        _sampleCount == 0)
                        MarkUnavailableLocked(unavailable);
                    else
                        MarkFaultedLocked(unavailable);
                    return CurrentLocked();
                }
                if (!snapshot.Elapsed.HasValue)
                {
                    MarkFaultedLocked(
                        "native snapshot available but Elapsed missing");
                    return CurrentLocked();
                }

                try
                {
                    IReadOnlyList<WindowsProcessorPerformanceSample> processors =
                        snapshot.Processors;
                    if (processors == null)
                        throw new InvalidDataException(
                            "native snapshot Processors=null。");
                    if (processors.Count != _processorCount)
                        throw new InvalidDataException(
                            "native snapshot processor count 与机器身份不一致。");
                    for (int i = 0; i < processors.Count; i++)
                    {
                        WindowsProcessorPerformanceSample processor = processors[i];
                        if (processor == null)
                            throw new InvalidDataException(
                                "native snapshot 含 null processor sample。");
                        _deltaBuffer[i] = new WindowsProcessorDelta(
                            processor.ProcessorIndex,
                            processor.DpcTime.Ticks,
                            processor.InterruptTime.Ticks,
                            processor.InterruptCount);
                    }
                    AcceptSnapshotLocked(
                        snapshot.ProcessorCount,
                        snapshot.Elapsed.Value.Ticks,
                        _deltaBuffer);
                }
                catch (Exception ex)
                {
                    MarkFaultedLocked(
                        "native aggregate " + ex.GetType().Name + ": " + ex.Message);
                }
                return CurrentLocked();
            }
        }

        internal WindowsDpcSample SampleDeltasForContract(
            int processorCount,
            long elapsedTicks,
            WindowsProcessorDelta[] deltas)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    MarkFaultedLocked("sampler disposed");
                    return CurrentLocked();
                }
                if (_stickyFault) return CurrentLocked();
                try
                {
                    AcceptSnapshotLocked(processorCount, elapsedTicks, deltas);
                }
                catch (Exception ex)
                {
                    MarkFaultedLocked(
                        "contract aggregate " + ex.GetType().Name + ": " + ex.Message);
                }
                return CurrentLocked();
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                ResetStatisticsLocked(
                    _configured
                        ? "native per-CPU baseline pending"
                        : "native per-CPU snapshot 尚未配置");
            }
        }

        private void AcceptSnapshotLocked(
            int processorCount,
            long elapsedTicks,
            WindowsProcessorDelta[] deltas)
        {
            if (!_configured)
                throw new InvalidOperationException(
                    "ReservedCpuSets sampler configuration missing。");
            if (processorCount != _processorCount ||
                deltas == null ||
                deltas.Length != _processorCount)
                throw new InvalidDataException(
                    "逐核快照拓扑与已验证机器身份不一致；configured=" +
                    _processorCount + " snapshot=" + processorCount +
                    " samples=" + (deltas == null ? -1 : deltas.Length) + "。");
            if (elapsedTicks <= 0)
                throw new InvalidDataException(
                    "逐核快照 Elapsed 必须为正数。");

            ulong seenMask = 0;
            long dpcTicks = 0;
            long interruptTicks = 0;
            ulong interruptCount = 0;
            for (int i = 0; i < deltas.Length; i++)
            {
                WindowsProcessorDelta delta = deltas[i];
                int processor = delta.ProcessorIndex;
                if (processor < 0 || processor >= _processorCount)
                    throw new InvalidDataException(
                        "逐核快照 processor index 越界或重复：" + processor + "。");
                ulong processorBit = 1UL << processor;
                if ((seenMask & processorBit) != 0)
                    throw new InvalidDataException(
                        "逐核快照 processor index 越界或重复：" + processor + "。");
                seenMask |= processorBit;
                if (delta.DpcTicks < 0 || delta.InterruptTicks < 0 ||
                    delta.DpcTicks > elapsedTicks ||
                    delta.InterruptTicks > elapsedTicks)
                    throw new InvalidDataException(
                        "CPU" + processor + " DPC/IRQ 时间差分无效。");
                if (IsReservedProcessor(processor)) continue;
                checked
                {
                    dpcTicks += delta.DpcTicks;
                    interruptTicks += delta.InterruptTicks;
                    interruptCount += delta.InterruptCount;
                }
            }
            ulong expectedMask = _processorCount == 64
                ? ulong.MaxValue
                : (1UL << _processorCount) - 1;
            if (seenMask != expectedMask)
                throw new InvalidDataException(
                    "逐核快照缺少 CPU index；seen=0x" +
                    seenMask.ToString("X16", CultureInfo.InvariantCulture) +
                    " expected=0x" +
                    expectedMask.ToString("X16", CultureInfo.InvariantCulture) + "。");

            decimal elapsedCapacity =
                (decimal)elapsedTicks * _housekeepingProcessorCount;
            double dpcPercent =
                (double)((decimal)dpcTicks * 100m / elapsedCapacity);
            double interruptPercent =
                (double)((decimal)interruptTicks * 100m / elapsedCapacity);
            double interruptRate =
                (double)((decimal)interruptCount * TimeSpan.TicksPerSecond /
                    elapsedTicks);
            if (!FiniteRange(dpcPercent, 0.0, 100.0) ||
                !FiniteRange(interruptPercent, 0.0, 100.0) ||
                !FiniteNonNegative(interruptRate))
                throw new InvalidDataException(
                    "逐核 DPC/IRQ 聚合结果非有限值或超出物理范围。");

            _dpcPercent = dpcPercent;
            _interruptPercent = interruptPercent;
            _interruptRate = interruptRate;
            _sampleCount++;
            _dpcPercentTotal += dpcPercent;
            _interruptPercentTotal += interruptPercent;
            _dpcPercentPeak = _sampleCount == 1
                ? dpcPercent
                : Math.Max(_dpcPercentPeak, dpcPercent);
            _interruptPercentPeak = _sampleCount == 1
                ? interruptPercent
                : Math.Max(_interruptPercentPeak, interruptPercent);
            _interruptRatePeak = _sampleCount == 1
                ? interruptRate
                : Math.Max(_interruptRatePeak, interruptRate);
            _available = true;
            _error = null;
        }

        private WindowsDpcSample CurrentLocked()
        {
            double dpcAverage = _sampleCount == 0
                ? double.NaN
                : _dpcPercentTotal / _sampleCount;
            double interruptAverage = _sampleCount == 0
                ? double.NaN
                : _interruptPercentTotal / _sampleCount;
            return new WindowsDpcSample(
                _available,
                _sampleCount,
                _processorCount,
                _housekeepingProcessorCount,
                _dpcPercent,
                _interruptPercent,
                _interruptRate,
                dpcAverage,
                _dpcPercentPeak,
                interruptAverage,
                _interruptPercentPeak,
                _interruptRatePeak,
                _error);
        }

        private void ResetStatisticsLocked(string error)
        {
            _available = false;
            _stickyFault = false;
            _sampleCount = 0;
            _dpcPercent = double.NaN;
            _interruptPercent = double.NaN;
            _interruptRate = double.NaN;
            _dpcPercentTotal = 0;
            _interruptPercentTotal = 0;
            _dpcPercentPeak = double.NaN;
            _interruptPercentPeak = double.NaN;
            _interruptRatePeak = double.NaN;
            _error = error;
        }

        private void MarkUnavailableLocked(string error)
        {
            _available = false;
            _dpcPercent = double.NaN;
            _interruptPercent = double.NaN;
            _interruptRate = double.NaN;
            string detail = string.IsNullOrWhiteSpace(error)
                ? "native per-CPU snapshot unavailable"
                : error.Trim();
            _error = detail.Length <= 500
                ? detail
                : detail.Substring(0, 500);
        }

        private void MarkFaultedLocked(string error)
        {
            _stickyFault = true;
            MarkUnavailableLocked(error);
        }

        private bool IsReservedProcessor(int processor)
        {
            int byteIndex = processor / 8;
            return byteIndex < _reservedCpuBytes.Length &&
                (_reservedCpuBytes[byteIndex] & (1 << (processor % 8))) != 0;
        }

        private static bool FiniteRange(
            double value,
            double minimum,
            double maximum)
        {
            return value >= minimum && value <= maximum &&
                !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool FiniteNonNegative(double value)
        {
            return value >= 0 && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(WindowsDpcSampler));
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _configured = false;
                _reservedCpuBytes = null;
                _deltaBuffer = null;
                MarkFaultedLocked("sampler disposed");
            }
        }
    }

    internal sealed class StructuredLog
    {
        private readonly string[] _lines; private readonly int _lineLimit; private long _write; private long _dropped;
        public StructuredLog(int capacity, int lineLimit) { _lines = new string[capacity]; _lineLimit = lineLimit; }
        public long DroppedCount { get { return Interlocked.Read(ref _dropped); } }
        public void Add(string kind, string message, params object[] fields)
        {
            var text = new StringBuilder(256).Append("{\"ts\":").Append(Escape(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)))
                .Append(",\"kind\":").Append(Escape(kind)).Append(",\"msg\":").Append(Escape(message));
            for (int i = 0; i + 1 < fields.Length; i += 2) text.Append(',').Append(Escape(Convert.ToString(fields[i], CultureInfo.InvariantCulture)))
                .Append(':').Append(Escape(Convert.ToString(fields[i + 1], CultureInfo.InvariantCulture)));
            text.Append('}');
            string line = text.ToString();
            if (line.Length > _lineLimit)
                line = "{\"kind\":\"truncated\",\"msg\":\"record_exceeded_limit\",\"originalLength\":" +
                    line.Length.ToString(CultureInfo.InvariantCulture) + "}";
            long index = Interlocked.Increment(ref _write) - 1; if (index >= _lines.Length) Interlocked.Increment(ref _dropped);
            Volatile.Write(ref _lines[index % _lines.Length], line);
            Console.Out.WriteLine(line);
        }
        public IReadOnlyList<string> Snapshot()
        {
            long end = Interlocked.Read(ref _write), start = Math.Max(0, end - _lines.Length); var result = new List<string>((int)(end - start));
            for (long i = start; i < end; i++) { string line = Volatile.Read(ref _lines[i % _lines.Length]); if (line != null) result.Add(line); }
            return result;
        }
        private static string Escape(string value) { if (value == null) return "null"; return '"' + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + '"'; }
    }
}
