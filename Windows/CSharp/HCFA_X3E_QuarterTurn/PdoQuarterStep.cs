using System;

namespace HCFA_X3E_QuarterTurn
{
    /// <summary>
    /// 周期驱动 1/4 圈插补。每个 PDO 周期调一次 Next，只前进一步；漏拍 hold 上一目标，
    /// 绝不按墙钟补跳。0x7500 是 CiA 通讯类错误（603F），常见成因是 0x607A 阶跃过大。
    /// 250ms 转 1/4、停 100ms。更快的 100ms/20ms 档对本机伺服跟随过陡，转 2~3 步即报 0x7500。
    /// </summary>
    internal static class PdoQuarterStep
    {
        // 250ms 走 1/4 圈、停 100ms（本样例的默认节奏，与 MoveMs / DwellMs 常量一致）。
        // 峰值 131072 pulse/s，设定点连续。不要改回 100ms/20ms：跟随过陡，伺服易报 0x7500。
        public const int MoveMs = 250;
        public const int DwellMs = 100;
        public const string Stamp = "QTR250D100";
        // 默认总线周期 500µs = 2000Hz，用于每拍相位步进与阶跃护栏。
        public const long CycleNs = 500000;

        // 五次 smoothstep 无量纲斜率峰值 dS/du 在 u=0.5 = 1.875。
        private const double SmoothstepPeakSlope = 1.875;

        public static long MoveTicks(long frequency)
        {
            return frequency * MoveMs / 1000L;
        }

        public static long DwellTicks(long frequency)
        {
            return frequency * DwellMs / 1000L;
        }

        /// <summary>周期驱动轨迹状态。每个调用方独占一个实例（单线程 PDO 回调）。</summary>
        public struct Stepper
        {
            public long PhaseTicks;   // 增量累进的相位（走+停）
            public int LastTarget;    // 上一拍写入 607A 的目标
            public long LastNowTicks; // 上一拍墙钟（诊断用）
            public bool Init;
        }

        /// <summary>
        /// 每拍允许的 0x607A 目标增量上限（阶跃护栏）。
        /// = smoothstep 峰值斜率 × 每步脉冲 × (本拍实耗 / 走完时间)，留 1.5 倍裕量。
        /// 自校准：一拍只放一小步，漏拍 gap 也按比例放，绝不一次跳完整个 1/4 圈。
        /// </summary>
        public static long MaxStepForElapsed(int quarter, long frequency, long elapsedTicks)
        {
            if (quarter <= 0 || frequency <= 0 || elapsedTicks <= 0)
                return 2;
            double moveTicks = MoveTicks(frequency);
            if (moveTicks <= 0)
                return 2;
            double perStep = SmoothstepPeakSlope * quarter * (elapsedTicks / moveTicks) * 1.5;
            long step = (long)Math.Ceiling(perStep);
            return step < 2 ? 2 : step;
        }

        /// <summary>
        /// 周期驱动推进一拍。每个 PDO 周期只前进一步（增量式）：
        /// 相位按一周期量累进；墙钟滞后（漏拍/卡顿）时 hold 相位不补跳；
        /// 输出目标再经阶跃钳位到 MaxStepForElapsed，堵死“目标阶跃过大”这一 0x7500 成因。
        /// 停顿拍也要返回保持目标（调用方每拍仍写 0x607A）。
        /// </summary>
        public static int Next(
            ref Stepper state,
            int origin,
            int quarter,
            long nowTicks,
            long frequency,
            out bool inMove,
            out long which)
        {
            inMove = false;
            which = 0;
            if (quarter <= 0 || frequency <= 0)
                return origin;

            long cycleTicks = frequency * CycleNs / 1000000000L;
            if (cycleTicks <= 0)
                cycleTicks = 1;
            long moveTicks = MoveTicks(frequency);
            long dwellTicks = DwellTicks(frequency);
            long turnTicks = moveTicks + dwellTicks;
            if (turnTicks <= 0)
                return origin;

            long gap = 0;
            // 增量式：每拍相位 +1 周期。首拍只锚定不推进。
            if (!state.Init)
            {
                state.Init = true;
                state.LastNowTicks = nowTicks;
                state.LastTarget = origin;
            }
            else
            {
                // 每拍推进一个周期。回调慢于 2ms 也不 hold，否则相位永不走、607A 停在原点。
                // 不按墙钟补跳多个周期。阶跃护栏按本拍实耗钳增量。
                gap = nowTicks - state.LastNowTicks;
                state.LastNowTicks = nowTicks;
                state.PhaseTicks += cycleTicks;
            }

            which = state.PhaseTicks / turnTicks;
            long phaseIn = state.PhaseTicks % turnTicks;
            inMove = phaseIn < moveTicks;

            long fromLong = (long)origin + which * quarter;
            long toLong = fromLong + quarter;
            if (fromLong > int.MaxValue) fromLong = int.MaxValue;
            if (toLong > int.MaxValue) toLong = int.MaxValue;

            long ideal;
            if (!inMove)
            {
                // 停顿段：目标钉在本 1/4 圈终点。
                ideal = toLong;
            }
            else
            {
                double u = (double)phaseIn / moveTicks;
                if (u < 0) u = 0;
                if (u > 1) u = 1;
                // 五次 smoothstep，避免梯形速度突变。
                double smooth = u * u * u * (10.0 + u * (-15.0 + 6.0 * u));
                ideal = fromLong +
                    (long)Math.Round(smooth * (toLong - fromLong), MidpointRounding.AwayFromZero);
            }

            // 阶跃护栏：相对上一目标钳位到每拍允许增量。
            long maxStep = MaxStepForElapsed(quarter, frequency, gap > 0 ? gap : cycleTicks);
            long delta = ideal - state.LastTarget;
            long clamped = state.LastTarget;
            if (delta > maxStep) clamped = state.LastTarget + maxStep;
            else if (delta < -maxStep) clamped = state.LastTarget - maxStep;
            else clamped = ideal;
            if (clamped > int.MaxValue) clamped = int.MaxValue;
            if (clamped < int.MinValue) clamped = int.MinValue;
            state.LastTarget = (int)clamped;
            return state.LastTarget;
        }
    }
}
