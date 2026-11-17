using System.Threading;

namespace HCFA_X3E_QuarterTurn
{
    internal struct CompletionSnapshot
    {
        // 完成事件快照：目标/实际/跟随误差、节拍迟到、WKC。UI 只读这些字段。
        public int Segment;
        public int Turn;
        public int Direction;
        public int Target;
        public int Actual;
        public int Error;
        public int HoldPeakToPeak;
        public int ArrivalUs;
        public long SegmentActualUs;
        public long SegmentDeviationUs;
        public long CircleActualUs;
        public long CircleDeviationUs;
        public double JitterMaximumUs;
        public double HoldMaximumPulse;
        public long MissedCycles;
        public long LateCycles;
        public int DcDifferenceNs;
        public ushort WkcActual;
        public ushort WkcExpected;
        public long FrameLoss;
    }

    /// <summary>
    /// PDO 单生产者、UI 单消费者的预分配完成快照环。
    /// 只在 1/4 圈走完等完成事件入队，不是每周期 PDO。满则丢、计数，禁止阻塞周期线程。
    /// </summary>
    internal sealed class SpscCompletionQueue
    {
        private readonly CompletionSnapshot[] _items;
        private long _write;
        private long _read;
        private long _drops;

        public SpscCompletionQueue(int capacity) { _items = new CompletionSnapshot[capacity]; }
        public long Drops { get { return Interlocked.Read(ref _drops); } }

        public bool TryEnqueue(ref CompletionSnapshot item)
        {
            long write = _write;
            // 满则丢。PDO 线程禁止在这里等 UI 消费。
            if (write - Volatile.Read(ref _read) >= _items.Length)
            {
                Interlocked.Increment(ref _drops);
                return false;
            }
            _items[(int)(write % _items.Length)] = item;
            Volatile.Write(ref _write, write + 1);
            return true;
        }

        public bool TryDequeue(out CompletionSnapshot item)
        {
            long read = _read;
            if (read >= Volatile.Read(ref _write)) { item = default(CompletionSnapshot); return false; }
            item = _items[(int)(read % _items.Length)];
            Volatile.Write(ref _read, read + 1);
            return true;
        }
    }
}
