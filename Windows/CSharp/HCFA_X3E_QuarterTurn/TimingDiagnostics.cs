using System;
using System.Diagnostics;
using System.Threading;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 固定容量、按单调时间淘汰的三秒统计窗口。
    /// PDO 线程是唯一写者；UI 只读快照。写入路径无锁、无分配。
    /// </summary>
    internal sealed class TimingDiagnostics
    {
        private readonly long[] _ticks;
        private readonly double[] _values;
        private readonly double[] _squares;
        private readonly long[] _maxSequence;
        private readonly double[] _maxValues;
        private readonly long _windowTicks;
        private int _head;
        private int _count;
        private long _sequence;
        private long _maxHead;
        private long _maxTail;
        private double _sum;
        private double _squareSum;
        private int _version;
        private long _overflow;
        private double _lifetimeMax;
        private long _lifetimeMaxAt;

        public TimingDiagnostics(int capacity, double windowSeconds)
        {
            _ticks = new long[capacity];
            _values = new double[capacity];
            _squares = new double[capacity];
            _maxSequence = new long[capacity + 1];
            _maxValues = new double[capacity + 1];
            _windowTicks = (long)(Stopwatch.Frequency * windowSeconds);
        }

        // 仅 PDO 线程调用。version 奇=正在写，UI TryRead 读到奇数就重试。
        public void Add(long now, double value, long sessionStart)
        {
            Interlocked.Increment(ref _version);
            Expire(now);
            if (_count == _ticks.Length)
            {
                RemoveHead();
                _overflow++;
            }
            int tail = (_head + _count) % _ticks.Length;
            double square = value * value;
            _ticks[tail] = now;
            _values[tail] = value;
            _squares[tail] = square;
            _sum += value;
            _squareSum += square;
            _count++;

            long sequence = ++_sequence;
            int capacity = _maxValues.Length;
            while (_maxTail > _maxHead && _maxValues[(int)((_maxTail - 1) % capacity)] <= value) _maxTail--;
            int maxTail = (int)(_maxTail % capacity);
            _maxValues[maxTail] = value;
            _maxSequence[maxTail] = sequence;
            _maxTail++;
            DropExpiredMax();
            if (value > _lifetimeMax)
            {
                _lifetimeMax = value;
                _lifetimeMaxAt = now - sessionStart;
            }
            Interlocked.Increment(ref _version);
        }

        private void Expire(long now)
        {
            long oldest = now - _windowTicks;
            while (_count > 0 && _ticks[_head] < oldest) RemoveHead();
            DropExpiredMax();
        }

        private void RemoveHead()
        {
            _sum -= _values[_head];
            _squareSum -= _squares[_head];
            _head = (_head + 1) % _ticks.Length;
            _count--;
        }

        private void DropExpiredMax()
        {
            long firstSequence = _sequence - _count + 1;
            int capacity = _maxValues.Length;
            while (_maxTail > _maxHead && _maxSequence[(int)(_maxHead % capacity)] < firstSequence) _maxHead++;
        }

        public void Reset()
        {
            // 只在回调已进入 Start 握手阶段时由 PDO 线程调用，避免多写者。
            Interlocked.Increment(ref _version);
            _head = 0;
            _count = 0;
            _sequence = 0;
            _maxHead = 0;
            _maxTail = 0;
            _sum = 0;
            _squareSum = 0;
            _overflow = 0;
            _lifetimeMax = 0;
            _lifetimeMaxAt = 0;
            Interlocked.Increment(ref _version);
        }

        public bool TryRead(out TimingSnapshot snapshot)
        {
            snapshot = default(TimingSnapshot);
            // UI 线程只读。version 奇数=PDO 正在写，最多重试 8 次，失败则本帧跳过。
            for (int retry = 0; retry < 8; retry++)
            {
                int begin = Volatile.Read(ref _version);
                if ((begin & 1) != 0) continue;
                int count = _count;
                double sum = _sum;
                double square = _squareSum;
                long maxHead = _maxHead;
                long maxTail = _maxTail;
                double maximum = maxTail > maxHead ? _maxValues[(int)(maxHead % _maxValues.Length)] : 0;
                double lifetime = _lifetimeMax;
                long lifetimeAt = _lifetimeMaxAt;
                long overflow = _overflow;
                Thread.MemoryBarrier();
                int end = Volatile.Read(ref _version);
                if (begin != end || (end & 1) != 0) continue;
                snapshot = default(TimingSnapshot);
                snapshot.Count = count;
                snapshot.Average = count == 0 ? 0 : sum / count;
                snapshot.Maximum = maximum;
                snapshot.Rms = count == 0 ? 0 : Math.Sqrt(Math.Max(0, square / count));
                snapshot.LifetimeMaximum = lifetime;
                snapshot.LifetimeAtTicks = lifetimeAt;
                snapshot.Overflow = overflow;
                return true;
            }
            return false;
        }
    }

    internal struct TimingSnapshot
    {
        public int Count;
        public double Average;
        public double Maximum;
        public double Rms;
        public double LifetimeMaximum;
        public long LifetimeAtTicks;
        public long Overflow;

        public TimingSnapshot(int count, double average, double maximum, double rms, double lifetimeMaximum, long lifetimeAtTicks, long overflow)
        {
            Count = count;
            Average = average;
            Maximum = maximum;
            Rms = rms;
            LifetimeMaximum = lifetimeMaximum;
            LifetimeAtTicks = lifetimeAtTicks;
            Overflow = overflow;
        }
    }
}
