using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 控制律里反复用到的数值小工具。全部纯函数，无状态、无分配。
    /// </summary>
    internal static class ControlMath
    {
        public const double TwoPi = 6.283185307179586476925286766559;

        /// <summary>net472 没有 double.IsFinite，这里自己判。NaN 与 ±∞ 一律当非有限。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        /// <summary>
        /// 把角折到 [-π, π]。手写 ±2π 归一，不用 % —— C# 对负数取模的符号跟数学上的余数不一样。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double WrapPi(double x)
        {
            if (!IsFinite(x)) return 0;
            const double pi = 3.1415926535897932384626433832795;
            double twoPi = TwoPi;
            // 先粗归一，防止调用方传进来一个绕了很多圈的角。
            double y = x;
            if (y > twoPi || y < -twoPi)
            {
                y = y - twoPi * Math.Floor((y + pi) / twoPi);
            }
            while (y > pi) y -= twoPi;
            while (y < -pi) y += twoPi;
            return y;
        }

        /// <summary>
        /// Hermite 平滑阶跃：x ≤ e0 返回 0，x ≥ e1 返回 1，中间按 3t²−2t³ 过渡。
        /// 增益调度用它，避免在调度区间两端出现一阶不可导的折角。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double SmoothStep(double e0, double e1, double x)
        {
            if (!IsFinite(e0) || !IsFinite(e1) || !IsFinite(x)) return 0;
            if (!(e1 > e0)) return x >= e1 ? 1.0 : 0.0;
            double t = (x - e0) / (e1 - e0);
            if (t <= 0.0) return 0.0;
            if (t >= 1.0) return 1.0;
            return t * t * (3.0 - 2.0 * t);
        }

        /// <summary>
        /// 从 previous 往 target 走，单步最多 maxDelta。就是阶跃护栏 / 速度限幅。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Slew(double target, double previous, double maxDelta)
        {
            if (!(maxDelta > 0) || !IsFinite(maxDelta)) return target;
            double delta = target - previous;
            if (delta > maxDelta) return previous + maxDelta;
            if (delta < -maxDelta) return previous - maxDelta;
            return target;
        }

        /// <summary>
        /// 驱动器 0x606C 实际速度（**单位 Pulse/s**，即驱动位置单位/秒）→ 摆臂角速度 [rad/s]。
        /// 换算链只有一条：`rad/s = Pulse/s ÷ 每转位置单位 × 2π`。
        /// <para>
        /// 每转位置单位 = 「摆臂转一圈等于多少个 0x6064 / 0x606C 位置单位」，由标定链给出，
        /// 不是经验系数：有 0x608F / 0x6091 的机型按 OD 实读合成（0x608F:01 × 0x6091:01/0x6091:02），
        /// EC1 这类没有这两个对象的按 0x2102 细分实读 P × 减速比（CPR_ARM）。两条路都在
        /// <see cref="PendulumEngine.ResolveArmCalibration"/> 里裁决成同一个数，本函数只认结果。
        /// </para>
        /// <para>
        /// 为什么不是 rpm：手册 4.1.3 与 V1.0.1 修订历史写 rpm，但 5.3 表写 Pulse/s，实机实测站得住的是
        /// Pulse/s —— 本台架 EC1 回 0x606C = 2000/3000（量化步长 1000），按 Pulse/s ÷ 10000 × 2π 得
        /// 1.257/1.885 rad/s，与同拍 φ 差分速度上限 1.66 rad/s 一致；按 rpm 换算得 209/314 rad/s，
        /// 比 Ω_arm_max=12 rad/s 大 20 倍以上。详见 README「0x606C 单位」一节。
        /// </para>
        /// <para>
        /// 0x606B / 0x6081 也是 Pulse/s，与 0x606C 同口径；位置差分（0x6064）同样是 Pulse，
        /// 三者的计数口径一致，别再把某一个当 rpm 单独换算。
        /// </para>
        /// <para>
        /// ⚠ 本台架 EC1 回的是**幅值**（|速度|）：30 s 起摆里摆臂反复换向，0x606C 23k 拍无一为负；
        /// 且量化步长 1000 Pulse/s（≈0.628 rad/s），低速段在 0 与该步长之间跳。所以换算结果是 |φ̇|，
        /// 只能当速度表 / 粗交叉校验，**不能**给出带符号的 φ̇（那一路只走 φ 差分）。
        /// </para>
        /// </summary>
        public static double ArmRadPerSecFromDrivePulsePerSec(double pulsePerSec, double countsPerRevArm)
        {
            if (!IsFinite(pulsePerSec) || !(countsPerRevArm > 0) || !IsFinite(countsPerRevArm)) return 0;
            return pulsePerSec * TwoPi / countsPerRevArm;
        }

        /// <summary>
        /// 控制增益的统一显示精度：5 位小数，固定宽度，InvariantCulture（与界面 UiStyles.Gain 同口径）。
        /// <para>
        /// 增益（Ka / Kad / Kai / Kφ / Kφ̇ / KpΦ / KiΦ / KdΦ / Ke）一律走这里，不要在调用点散落格式串：
        /// 内环 KdΦ 出厂 0.0009、Kai 与辨识出的 k_e 都可能落在千分位以下，2~3 位小数会把它们显示成
        /// 0.001 / 0.00，现场照显示值回写就吃掉稳定裕量。角度、速度、能量、限幅、滤波常数等物理量
        /// 不要用这个，按各自既有精度显示（3 位足够，扩精度只会破坏既有输出）。
        /// </para>
        /// <para>非有限值写 n/a（防止 NaN 混进日志）。只用于诊断/日志拼串，不进周期路径。</para>
        /// </summary>
        public static string Gain(double value)
        {
            if (!IsFinite(value)) return "n/a";
            return value.ToString("0.00000", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 32 位计数差分（处理回绕）：now - zero 先按无符号减法，再按位转有符号。
        /// GC1502 的计数是 UDINT，越过 0xFFFFFFFF→0 会绕回；这样算能从"0xFFFFFFFE → 0x00000001"
        /// 拿到正确的 +3 而不是 -4294967293。GC1602 的 DINT 不绕回时结果与直接相减完全一致。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CountDelta(uint now, uint zero)
        {
            return unchecked((int)(now - zero));
        }
    }

    /// <summary>
    /// 位置式 PID，带梯形积分、back-calc 抗饱和、积分硬钳、D-on-PV 与一阶微分低通。
    /// 一个实例管一环（外环 θ / 内环 φ 各一个）。周期线程独占，配置来自 SetBalancePid 的顶换。
    /// 周期路径零分配、零锁、零异常路径。
    /// </summary>
    internal sealed class PidController
    {
        private double _kp, _ki, _kd;
        private double _alpha;
        private double _outMin, _outMax;
        private double _outRateLimit;
        private double _iAccMax;
        private double _deadBand;
        private double _kb;
        private double _iAcc;
        private double _iAccPrev;
        private double _dFilt;
        private double _pvPrev;
        private double _errPrev;
        private double _uPrev;
        private bool _primed;
        private bool _integralEnabled = true;

        /// <summary>
        /// 积分使能。false 时积分器保持 0、I 项不输出、也不参与反灌；重新置 true 从 0 起算。
        /// 切平衡后先关一段时间再打开，避免把上一段（起摆）的积分残量带进平衡。
        /// 只在周期线程写，读写同线程，无需同步。
        /// </summary>
        public bool IntegralEnabled
        {
            get { return _integralEnabled; }
            set { _integralEnabled = value; }
        }

        /// <summary>上一拍的 P 项，供遥测读取（只由周期线程写）。</summary>
        public double Pterm;

        /// <summary>上一拍的 I 项，供遥测读取。</summary>
        public double Iterm;

        /// <summary>上一拍的 D 项，供遥测读取。</summary>
        public double Dterm;

        /// <summary>上一拍的最终输出，供遥测读取。</summary>
        public double LastOutput;

        /// <summary>上一拍是否被限幅（含输出限幅或限速），供遥测读取。</summary>
        public bool LastSaturated;

        /// <summary>
        /// 套用一组增益。只在拍首或生命周期节点调用，不在一拍中间换参数。
        /// useArmLoop=false 取外环 θ 的 Kp/Ki/Kd，true 取内环 φ 的 KpPhi/KiPhi/KdPhi。
        /// dtSeconds 是固定控制周期（由 DENI 周期换算，不是墙钟实测值）。
        /// </summary>
        public void Configure(PidGains gains, double dtSeconds, bool useArmLoop)
        {
            // 外环 θ 用加速度反馈律的增益（Ka/Kai/Kad），内环 φ 用跟踪环增益（KpPhi/KiPhi/KdPhi）。
            _kp = useArmLoop ? gains.KpPhi : gains.Ka;
            _ki = useArmLoop ? gains.KiPhi : gains.Kai;
            _kd = useArmLoop ? gains.KdPhi : gains.Kad;

            // 微分一阶低通：α = TdLp / (TdLp + dt)。dt=500µs、TdLp=2ms → α=0.8。
            double tdSec = gains.TdLpMs > 0 ? gains.TdLpMs * 0.001 : 0;
            double dt = dtSeconds > 0 ? dtSeconds : CycleConstants.CycleSeconds;
            _alpha = tdSec > 0 ? tdSec / (tdSec + dt) : 0;

            if (useArmLoop)
            {
                // 内环输出是位置修正量 [rad]，用 OutMin/OutMax。
                _outMin = gains.OutMin;
                _outMax = gains.OutMax;
            }
            else
            {
                // 外环输出是摆臂角加速度 [rad/s²]，物理限幅就是 AccMax。
                // 绝不能沿用 OutMin/OutMax —— 那是旧位置映射律的 ±0.35 rad 口径，
                // 拿来钳加速度会把外环卡死在 ±0.35 rad/s²，整个平衡律等于废掉。
                double accMax = ControlMath.IsFinite(gains.AccMax) && gains.AccMax > 0
                    ? gains.AccMax
                    : PidGains.CreateAccelerationLawDefaults().AccMax;
                _outMin = -accMax;
                _outMax = accMax;
            }
            _outRateLimit = gains.OutRateLimit;
            _deadBand = gains.DeadBand;

            // 积分项对输出的最大贡献：MaxIntegral≤0 时取本环满量程。
            double iOutMax = gains.MaxIntegral > 0 ? gains.MaxIntegral : (_outMax - _outMin);
            // I = Ki * iAcc，要 |I| ≤ iOutMax 就得 |iAcc| ≤ iOutMax/|Ki|。Ki=0 时积分本来就不输出。
            _iAccMax = _ki != 0 ? iOutMax / Math.Abs(_ki) : iOutMax;
            if (!ControlMath.IsFinite(_iAccMax) || _iAccMax < 0) _iAccMax = 0;

            // back-calc 系数：Kb = 1/(|Ki|·Tt)，Tt = Ti = Kp/Ki。
            // 这里按定义展开，别写成 Kb = Ki（那是差 Ki² 倍的错值）。
            if (_ki == 0)
            {
                // 没有积分项就没有饱和可灌回去，Kb 不起作用。
                _kb = 0;
            }
            else
            {
                double kbMax = dt > 0 ? 1.0 / dt : 0;
                double kb;
                if (_kp != 0)
                {
                    double tt = Math.Abs(_kp / _ki);
                    kb = 1.0 / (Math.Abs(_ki) * tt);
                }
                else
                {
                    // Kp=0（纯积分环）时 Tt = Kp/Ki = 0，按定义式 Kb 发散到无穷。
                    // 取上限 1/dt：一拍最多把超出的部分整个吐回积分器，不会把 iAcc 打飞。
                    kb = kbMax;
                }
                if (!ControlMath.IsFinite(kb) || kb < 0) kb = 0;
                if (kbMax > 0 && kb > kbMax) kb = kbMax;
                _kb = kb;
            }
        }

        /// <summary>清空全部状态。起摆开始、急停、断开时调用。</summary>
        public void Reset()
        {
            _iAcc = 0;
            _iAccPrev = 0;
            _dFilt = 0;
            _pvPrev = 0;
            _errPrev = 0;
            _uPrev = 0;
            _primed = false;
            _integralEnabled = true;
            Pterm = 0;
            Iterm = 0;
            Dterm = 0;
            LastOutput = 0;
            LastSaturated = false;
        }

        /// <summary>只清积分器，保留微分滤波历史（切换点用，免 D 项跳变）。</summary>
        public void ResetIntegral()
        {
            _iAcc = 0;
            _iAccPrev = 0;
            Iterm = 0;
        }

        /// <summary>
        /// 把本拍积分增量回滚掉。用于"饱和时不允许继续往钳位同方向累加"：
        /// 反向的增量保留，退出饱和时积分才能自己卸掉。
        /// <para>
        /// 由调用方在它自己的限幅点上判定 —— 本环的 OutMin/OutMax 看不到下游合并后的限幅
        /// （外环输出还要再叠摆臂项、再被软限位收紧），只看本环的 LastSaturated 会漏判。
        /// </para>
        /// </summary>
        public void RollbackIntegral()
        {
            _iAcc = _iAccPrev;
            Iterm = _ki * _iAcc;
        }

        /// <summary>
        /// bumpless 预置：把微分滤波器直接摆到当前过程变量的变化率上，D 项在切换那拍不跳变。
        /// dPv 是过程变量自身的导数（θ 用 ω，φ 用 φ̇），内部按 D-on-PV 取负号存。
        /// </summary>
        public void Seed(double pv, double dPv)
        {
            _pvPrev = pv;
            _errPrev = 0;
            _dFilt = -dPv;
            _primed = true;
        }

        /// <summary>
        /// 推进一拍。sp=设定值，pv=过程变量，dt=固定周期（秒）。
        /// 入参非有限直接返回上一拍输出，不推进积分器 —— 硬钳对 NaN 的比较恒 false，拉不回来。
        /// </summary>
        public double Step(double sp, double pv, double dt)
        {
            if (!ControlMath.IsFinite(sp) || !ControlMath.IsFinite(pv) || !ControlMath.IsFinite(dt))
            {
                LastSaturated = true;
                return _uPrev;
            }

            if (!_primed)
            {
                // 第一拍：先锚定过程变量，微分按 0 算，避免拿未初始化的 pvPrev 造一个巨大 D 项。
                _primed = true;
                _pvPrev = pv;
                _errPrev = 0;
                _dFilt = 0;
            }

            double err = sp - pv;
            if (_deadBand > 0)
            {
                double absErr = err < 0 ? -err : err;
                if (absErr < _deadBand) err = 0;
            }

            double p = _kp * err;

            // 梯形积分：iAcc += (err + errPrev)/2 * dt
            _iAccPrev = _iAcc;
            double iAcc;
            double iOut;
            if (_integralEnabled)
            {
                iAcc = _iAcc + (err + _errPrev) * 0.5 * dt;
                if (iAcc > _iAccMax) iAcc = _iAccMax;
                else if (iAcc < -_iAccMax) iAcc = -_iAccMax;
                iOut = _ki * iAcc;
            }
            else
            {
                // 积分关闭：累加器保持 0，I 项不输出，也不参与下面的反灌。
                iAcc = 0;
                iOut = 0;
            }

            // D-on-PV：对过程变量求导再取负，没有 setpoint kick。
            double dRaw = -(pv - _pvPrev) / dt;
            double dFilt = _alpha * _dFilt + (1 - _alpha) * dRaw;
            double dOut = _kd * dFilt;

            double uRaw = p + iOut + dOut;
            double uClamp = uRaw;
            if (uRaw > _outMax) uClamp = _outMax;
            else if (uRaw < _outMin) uClamp = _outMin;

            if (_integralEnabled)
            {
                // back-calc 抗饱和：把超出的部分按 Kb 反灌回积分器。
                iAcc -= _kb * (uRaw - uClamp) * dt;
                if (iAcc > _iAccMax) iAcc = _iAccMax;
                else if (iAcc < -_iAccMax) iAcc = -_iAccMax;
            }

            double u = uClamp;
            bool saturated = uClamp != uRaw;
            if (_outRateLimit > 0)
            {
                double maxDelta = _outRateLimit * dt;
                double limited = ControlMath.Slew(uClamp, _uPrev, maxDelta);
                if (limited != uClamp) saturated = true;
                u = limited;
            }

            _iAcc = iAcc;
            _dFilt = dFilt;
            _pvPrev = pv;
            _errPrev = err;
            _uPrev = u;

            Pterm = p;
            Iterm = _ki * iAcc;
            Dterm = dOut;
            LastOutput = u;
            LastSaturated = saturated;
            return u;
        }
    }

    /// <summary>周期常量。周期由 DENI 定死，控制律一律按固定 dt 推进，不拿墙钟当 dt。</summary>
    internal static class CycleConstants
    {
        /// <summary>默认总线周期 500000 ns = 500µs = 2000 Hz。</summary>
        public const uint DefaultCycleNs = 500000;

        /// <summary>固定控制周期 [s]。与 PendulumEngineOptions.CycleNs 换算结果保持一致。</summary>
        public const double CycleSeconds = 0.0005;

    }
}
