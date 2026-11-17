using System;
using System.Globalization;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 平衡控制律的增益包。
    /// <para>
    /// <b>当前生效的是加速度反馈律</b>（<see cref="Ka"/> / <see cref="Kad"/> / <see cref="Kai"/> /
    /// <see cref="KPhi"/> / <see cref="KPhiDot"/> / <see cref="AccMax"/> / <see cref="ArmRateMax"/> /
    /// <see cref="Sign"/>）：摆杆角误差经状态反馈算成<b>摆臂角加速度</b>指令，再积分两次得到参考角，
    /// 内环只补跟踪残差。见 PendulumEngine.RunControlLaw。
    /// </para>
    /// <para>
    /// <b>Kp/Ki/Kd 是历史字段</b>：它们是旧「摆臂位置映射」律的增益（量纲 rad臂/rad杆），
    /// 与加速度律的增益不是一回事，也没有正确换算关系，所以控制律**不再读取**它们。
    /// 保留只为旧参数文件的读写往返与既有界面控件不失去绑定。
    /// </para>
    /// <para>
    /// 加速度律字段在旧参数文件里读出来是 0（文件里没有这些键），0 一律视为「未配置」，
    /// 由 PendulumEngine 按 <see cref="CreateAccelerationLawDefaults"/> 补齐并提示重新整定。
    /// </para>
    /// </summary>
    public struct PidGains
    {
        /// <summary>双缓冲代号。UI 写影子缓冲时自增，周期线程在拍首顶换后看到新代号。</summary>
        public uint Generation;

        // ---- 加速度反馈律（当前生效）----
        // 外环输出 aCmd 的量纲是摆臂角加速度 [rad/s²]。

        /// <summary>摆杆角误差增益 Ka [rad/s² per rad]。默认 500。必须 &gt; g/l（本台架 g/l = 196.2），低于它必不稳。</summary>
        public double Ka;

        /// <summary>摆杆角速度增益 Kad [rad/s² per rad/s]。默认 55。</summary>
        public double Kad;

        /// <summary>摆杆角误差积分增益 [rad/s² per (rad·s)]。默认 0（PD 足够；大扰动时再开）。</summary>
        public double Kai;

        /// <summary>摆臂偏置回中增益 Kφ [rad/s² per rad]。默认 4.0。取正号（cart-pole 型）。</summary>
        public double KPhi;

        /// <summary>摆臂阻尼增益 Kφ̇ [rad/s² per rad/s]。默认 4.0。取正号（cart-pole 型）。</summary>
        public double KPhiDot;

        /// <summary>外环加速度指令限幅 AccMax [rad/s²]。默认 60。</summary>
        public double AccMax;

        /// <summary>参考角速度限幅 ArmRateMax [rad/s]。默认 6.0。</summary>
        public double ArmRateMax;

        /// <summary>符号 Sign（+1 / -1）。0 视为 +1。默认 +1。改它等于把整条外环的极性翻过来。</summary>
        public double Sign;

        // ---- 内环 φ 跟踪环（当前生效）----
        // 误差 eφ = φ_ref - φ，输出 uφ 单位 rad（叠加到 φ_ref 上的修正量）。

        /// <summary>内环比例增益 [rad/rad]。默认 0.5。</summary>
        public double KpPhi;

        /// <summary>内环积分增益 [1/s]。默认 0。</summary>
        public double KiPhi;

        /// <summary>
        /// 内环微分增益 [s]，作用在 φ̇ 上，D-on-PV。默认 0.0009。
        /// <para>
        /// 它和 <see cref="TdLpMs"/> 一起决定内环的<b>离散</b>稳定性：低通把微分放大成
        /// 等效速度增益 KdΦ·(1−α)/dt（α = TdLp/(TdLp+dt)），2 kHz 下一拍延迟就能把闭环极点顶出单位圆。
        /// 上限见 <see cref="IsValid"/> 的离散稳定性校验，不要超过它。
        /// </para>
        /// </summary>
        public double KdPhi;

        // ---- 历史字段：旧「摆臂位置映射」律的增益，控制律不再读取 ----
        // 保留仅为旧参数文件往返与既有界面绑定；新律的增益见 Ka / Kad / Kai。

        /// <summary>历史字段（位置映射律外环 P，[rad臂/rad杆]），当前控制律不读取。</summary>
        public double Kp;

        /// <summary>历史字段（位置映射律外环 I，[1/s]），当前控制律不读取。</summary>
        public double Ki;

        /// <summary>历史字段（位置映射律外环 D，[s]），当前控制律不读取。</summary>
        public double Kd;

        // ---- 两环共用 ----

        /// <summary>
        /// 微分一阶低通时间常数 [ms]。默认 2 ms，500µs 周期下 α=0.8。同时用作 ω / φ̇ 反馈的低通。
        /// <para>
        /// 提醒：提高它能压低微分带来的离散增益，但内环闭环极点会随之变慢（极点趋近单位圆），
        /// 外环看到的相位滞后也变大。KdΦ=0.005 时单靠加大 TdLp 最好也只能把极点模压到 0.965，
        /// 到不了 0.95 —— 要压极点应当先降 <see cref="KdPhi"/>。
        /// </para>
        /// </summary>
        public double TdLpMs;

        /// <summary>输出下限 [rad]。外环限 uθ，内环限 uφ。</summary>
        public double OutMin;

        /// <summary>输出上限 [rad]。外环限 uθ，内环限 uφ。</summary>
        public double OutMax;

        /// <summary>输出变化率限幅 [rad/s]。≤0 表示关闭。</summary>
        public double OutRateLimit;

        /// <summary>积分项对输出的最大贡献 [rad]。≤0 自动取 OutMax-OutMin。</summary>
        public double MaxIntegral;

        /// <summary>误差死区 [rad]。≤0 表示关闭。</summary>
        public double DeadBand;

        /// <summary>
        /// 旧参数文件里没有加速度律字段（读出来全 0）时返回 false。
        /// 调用方据此判断"要不要按内置默认补齐并提示用户重新整定"。
        /// </summary>
        public bool HasAccelerationLawGains()
        {
            return Ka != 0 || Kad != 0 || KPhi != 0 || KPhiDot != 0;
        }

        /// <summary>
        /// 加速度律的稳定性下限 [1/s²] = g/l，**l 是摆杆重心到转轴的距离，不是摆臂半径**。
        /// 闭环常数项是 (g/l) − Ka，要落在左半平面必须 Ka 大于它。
        /// <para>
        /// 取值 196.2 = 9.81 / 0.05，对应**等效摆长 0.05 m**（偏短的摆，做的是保守下限）；
        /// 台架实测等效摆长 ≈0.12 m（自由摆动 1.422 Hz）⇒ g/l = 81.75，出厂 Ka = 500 同时高于两者，
        /// 所以现行默认不受这条取值影响。换摆杆后按 9.81 / 实测等效摆长 复核，别拿臂半径当 l
        /// （旧注释把 0.05 m 写成「摆臂半径 r」，与 r/l 这个耦合比里的 r 撞名，已更正）。
        /// </para>
        /// </summary>
        public const double GravityOverPendulumLength = 196.2;

        /// <summary>
        /// 加速度反馈律增益的补全与校核。<b>加载（ParamStore）与运行期（PendulumEngine）共用这一份规则</b>，
        /// 不要在别处再写一遍 —— 两套规则会演变成「读进来合法、跑起来被改」。
        /// 缺项（0）与越界项一律回落内置默认；Ka 必须 &gt; g/l；Sign 只接受 ±1。
        /// <para>
        /// 内环 φ 的离散闭环稳定性也在这里守一道：极点出了单位圆就把整组内环增益
        /// （KpΦ/KiΦ/KdΦ/TdLp）回落内置默认 —— 老参数文件里写着 0.005 这种半拍就放大的
        /// 微分增益时，读进来的那份增益不能原样进周期线程。
        /// </para>
        /// </summary>
        /// <returns>true = 至少替换过一项（调用方据此提示现场重新整定）。</returns>
        public bool ResolveAccelerationLaw()
        {
            PidGains def = CreateAccelerationLawDefaults();
            bool replaced = false;
            // Ka 的判据是结构性的：低于 g/l 时闭环极点仍在右半平面，调得再准也站不住。
            if (!(Ka > GravityOverPendulumLength) || !ControlMath.IsFinite(Ka)) { Ka = def.Ka; replaced = true; }
            // Kad 的下界同理，按阻尼比给：ζ = Kad / (2·√(Ka − g/l))。取 ζ 下限 0.05（很松，
            // 只挡"几乎没有阻尼"），Ka=500 时下界约 1.7。这条同时挡住旧律 kd≈0.06 落进 kad 的量级错位。
            double kadFloor = 0.1 * Math.Sqrt(Math.Max(0.0, Ka - GravityOverPendulumLength));
            if (!(Kad >= kadFloor) || !ControlMath.IsFinite(Kad)) { Kad = def.Kad; replaced = true; }
            if (!ControlMath.IsFinite(Kai)) { Kai = def.Kai; replaced = true; }
            if (!(KPhi > 0) || !ControlMath.IsFinite(KPhi)) { KPhi = def.KPhi; replaced = true; }
            if (!(KPhiDot > 0) || !ControlMath.IsFinite(KPhiDot)) { KPhiDot = def.KPhiDot; replaced = true; }
            if (!(AccMax > 0) || !ControlMath.IsFinite(AccMax)) { AccMax = def.AccMax; replaced = true; }
            if (!(ArmRateMax > 0) || !ControlMath.IsFinite(ArmRateMax)) { ArmRateMax = def.ArmRateMax; replaced = true; }
            // NaN 对两个比较都成立，会落到这里被替换掉。
            if (Sign != 1.0 && Sign != -1.0) { Sign = def.Sign; replaced = true; }
            // 内环 φ 的离散闭环极点：跑出单位圆就整组回落内置默认（判据与 IsValid 共用一份）。
            if (!(InnerLoopMaxPole(KpPhi, KiPhi, KdPhi, TdLpMs, CycleConstants.CycleSeconds) < 1.0))
            {
                PidGains full = CreateDefault();
                KpPhi = full.KpPhi;
                KiPhi = full.KiPhi;
                KdPhi = full.KdPhi;
                TdLpMs = full.TdLpMs;
                replaced = true;
            }
            return replaced;
        }

        /// <summary>
        /// 校验一组增益是否可用。失败时 reason 里写清是哪一项不合法，供前端直接显示。
        /// </summary>
        public bool IsValid(out string reason)
        {
            // 全零增益一律当"未初始化"，不是合法增益。UI/CLI 靠这条区分"没配过"和"配成 0"。
            // 加速度律字段配了值时就以它们为准：历史 Kp/Ki/Kd 已不参与控制，
            // 不该因为它们恰好是 0 就把一组合法的加速度律增益判成"没配过"。
            if (!HasAccelerationLawGains() && Kp == 0 && Ki == 0 && Kd == 0)
            {
                reason = "增益全零视为未初始化，不是合法增益（加速度律 Ka/Kad，或旧版 Kp/Ki/Kd）。";
                return false;
            }
            if (!ControlMath.IsFinite(Kp) ||
                !ControlMath.IsFinite(Ki) ||
                !ControlMath.IsFinite(Kd))
            {
                reason = "Kp/Ki/Kd（外环 θ）必须是有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(KpPhi) ||
                !ControlMath.IsFinite(KiPhi) ||
                !ControlMath.IsFinite(KdPhi))
            {
                reason = "KpPhi/KiPhi/KdPhi（内环 φ）必须是有限数。";
                return false;
            }
            // 加速度律字段：旧参数文件里没有这些键，读出来全 0 —— 那是「未配置」，
            // 由 PendulumEngine 按内置默认补齐，不是非法值，不能因此拒载整个文件。
            // 只有真的配了值（非全零）时才要求每一项都是有限数。
            if (HasAccelerationLawGains())
            {
                if (!ControlMath.IsFinite(Ka) || !ControlMath.IsFinite(Kad) || !ControlMath.IsFinite(Kai) ||
                    !ControlMath.IsFinite(KPhi) || !ControlMath.IsFinite(KPhiDot) ||
                    !ControlMath.IsFinite(AccMax) || !ControlMath.IsFinite(ArmRateMax) ||
                    !ControlMath.IsFinite(Sign))
                {
                    reason = "加速度律增益（Ka/Kad/Kai/KPhi/KPhiDot/AccMax/ArmRateMax/Sign）必须是有限数。";
                    return false;
                }
            }
            if (!ControlMath.IsFinite(TdLpMs) || TdLpMs < 0)
            {
                reason = "TdLpMs 必须是 ≥0 的有限数，单位 ms。";
                return false;
            }
            // 内环 φ 的离散闭环稳定性：极点必须全部落在单位圆内。
            // 这一条挡的是“参数看着都在合理范围、按 2 kHz 推一拍却是发散的”那种组态
            // （例：KdΦ=0.005 在 dt=0.5 ms / TdLp=2 ms 下 |z|max=2.617，每拍放大）。
            // 判据与 ResolveAccelerationLaw 的回落共用同一份 InnerLoopMaxPole，不要在别处再写一遍。
            {
                double dtStab = CycleConstants.CycleSeconds;
                double maxPole = InnerLoopMaxPole(KpPhi, KiPhi, KdPhi, TdLpMs, dtStab);
                if (!(maxPole < 1.0))
                {
                    reason = DescribeInnerLoopInstability(maxPole, dtStab);
                    return false;
                }
            }
            if (!ControlMath.IsFinite(OutMin) || !ControlMath.IsFinite(OutMax) || !(OutMin < OutMax))
            {
                reason = "OutMin 必须小于 OutMax，且两者都是有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(OutRateLimit))
            {
                reason = "OutRateLimit 必须是有限数，≤0 表示关闭限速。";
                return false;
            }
            if (!ControlMath.IsFinite(MaxIntegral))
            {
                reason = "MaxIntegral 必须是有限数，≤0 表示自动取 OutMax-OutMin。";
                return false;
            }
            if (!ControlMath.IsFinite(DeadBand))
            {
                reason = "DeadBand 必须是有限数，≤0 表示关闭死区。";
                return false;
            }
            reason = null;
            return true;
        }

        // ============ 内环 φ 的离散闭环稳定性（IsValid 与 Resolve 共用）============
        //
        // 被控对象取最坏情况：单拍延迟的位置跟随（指令下一拍才到位）
        //     φ(k+1) = φ_ref(k) + u(k)
        // 控制器就是 PidController 的内环分支（Ki=0 时 u = Kpφ·e + Kdφ·f）：
        //     f(k) = α·f(k-1) − g·(φ(k) − φ(k-1))
        //     α = TdLp/(TdLp+dt)，g = (1−α)/dt
        // z 域上 F(z) = −g·(z−1)/(z−α)·Φ(z)，闭环特征式（Ki=0）为
        //     z² + (Kpφ − α + Kdφ·g)·z − (Kpφ·α + Kdφ·g) = 0
        // 另有一个 z=0 的死拍极点，不影响稳定性。Kiφ≠0 时梯形积分再引入一个 (z−1) 极点，
        // 特征式升到三阶：
        //     z³ + (Kpφ + Kdφ·g − 1 − α + Kiφ·dt/2)·z²
        //        + (α − Kpφ·(1+α) − 2·Kdφ·g + Kiφ·dt/2·(1−α))·z
        //        + (Kpφ·α + Kdφ·g − Kiφ·dt/2·α) = 0
        // 判据 = 全部极点 |z| < 1。dt 取项目固定控制周期 CycleConstants.CycleSeconds（500µs）。

        /// <summary>微分一阶低通的离散系数 α = TdLp/(TdLp+dt)。与 PidController.Configure 同一式子。</summary>
        private static double InnerLoopAlpha(double tdLpMs, double dt)
        {
            double td = tdLpMs > 0 ? tdLpMs * 0.001 : 0.0;
            return td > 0 ? td / (td + dt) : 0.0;
        }

        /// <summary>
        /// 内环 φ 闭环极点的最大模。&lt;1 稳定；≥1（含 NaN）即该组增益不可用。
        /// </summary>
        private static double InnerLoopMaxPole(double kp, double ki, double kd, double tdLpMs, double dt)
        {
            double alpha = InnerLoopAlpha(tdLpMs, dt);
            double bg = kd * (1.0 - alpha) / dt;
            if (ki == 0.0)
            {
                double p = kp - alpha + bg;
                double q = -(kp * alpha + bg);
                double disc = p * p - 4.0 * q;
                if (disc >= 0.0)
                {
                    double s = Math.Sqrt(disc);
                    return Math.Max(Math.Abs((-p + s) * 0.5), Math.Abs((-p - s) * 0.5));
                }
                return Math.Sqrt(q);            // 共轭复根，模 = √q
            }
            // 三阶特征式，系数按上面推导搬过来
            return CubicMaxRoot(
                kp + bg - 1.0 - alpha + ki * dt * 0.5,
                alpha - kp * (1.0 + alpha) - 2.0 * bg + ki * dt * 0.5 * (1.0 - alpha),
                kp * alpha + bg - ki * dt * 0.5 * alpha);
        }

        /// <summary>z³ + a2·z² + a1·z + a0 的最大根模（闭式，无迭代）。</summary>
        private static double CubicMaxRoot(double a2, double a1, double a0)
        {
            // 先压成 y³ + p·y + q = 0，z = y − a2/3
            double shift = a2 / 3.0;
            double p = a1 - a2 * a2 / 3.0;
            double q = 2.0 * a2 * a2 * a2 / 27.0 - a2 * a1 / 3.0 + a0;
            if (p == 0.0 && q == 0.0) return Math.Abs(shift);   // 三重根
            double disc = q * q * 0.25 + p * p * p / 27.0;
            double m = 0.0;
            if (disc > 0.0)
            {
                // 一实根 + 一对共轭复根
                double s = Math.Sqrt(disc);
                double u = Cbrt(-q * 0.5 + s);
                double v = Cbrt(-q * 0.5 - s);
                m = Math.Abs(u + v - shift);
                double re = -0.5 * (u + v) - shift;
                double im = Math.Sqrt(3.0) * 0.5 * (u - v);
                double mag = Math.Sqrt(re * re + im * im);
                if (mag > m) m = mag;
            }
            else
            {
                // 三个实根：y = 2·√(−p/3)·cos(θ/3 − 2πk/3)
                double r = Math.Sqrt(-p / 3.0);
                double arg = -q / (2.0 * r * r * r);
                if (arg > 1.0) arg = 1.0;
                else if (arg < -1.0) arg = -1.0;
                double theta = Math.Acos(arg);
                for (int k = 0; k < 3; k++)
                {
                    double mag = Math.Abs(2.0 * r * Math.Cos((theta + 2.0 * Math.PI * k) / 3.0) - shift);
                    if (mag > m) m = mag;
                }
            }
            return m;
        }

        private static double Cbrt(double x)
        {
            return x >= 0 ? Math.Pow(x, 1.0 / 3.0) : -Math.Pow(-x, 1.0 / 3.0);
        }

        /// <summary>单调谓词：求 ok(x) 为真的最大 x，lo 必须为真；hi 也为真时直接返回 hi。</summary>
        private static double LargestOk(double lo, double hi, Func<double, bool> ok)
        {
            if (!ok(lo)) return double.NaN;
            if (ok(hi)) return hi;
            for (int i = 0; i < 60; i++)
            {
                double mid = 0.5 * (lo + hi);
                if (ok(mid)) lo = mid; else hi = mid;
            }
            return lo;
        }

        /// <summary>上区间谓词：求 ok(x) 为真的最小 x；hi 都不成立时返回 NaN。</summary>
        private static double SmallestOk(double lo, double hi, Func<double, bool> ok)
        {
            if (ok(lo)) return lo;
            if (!ok(hi)) return double.NaN;
            for (int i = 0; i < 60; i++)
            {
                double mid = 0.5 * (lo + hi);
                if (ok(mid)) hi = mid; else lo = mid;
            }
            return hi;
        }

        /// <summary>
        /// 内环不稳定的中文原因：说清是哪组增益、极点模多大、临界值在哪、怎么改。
        /// 只在不稳定分支调用（含一次粗扫 + 三次二分），不进周期路径。
        /// </summary>
        private string DescribeInnerLoopInstability(double maxPole, double dt)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            // 结构体内的 lambda 不能捕获 this，先把要用到的字段拷成局部量（CS1673）。
            double kp = KpPhi, ki = KiPhi, kd = KdPhi, tdLp = TdLpMs;
            double alpha = InnerLoopAlpha(tdLp, dt);
            double kdLimit = LargestOk(0.0, 0.05,
                x => InnerLoopMaxPole(kp, ki, x, tdLp, dt) < 1.0);
            double kdComfort = LargestOk(0.0, 0.05,
                x => InnerLoopMaxPole(kp, ki, x, tdLp, dt) <= 0.95);
            double tdLimit = SmallestOk(0.05, 500.0,
                x => InnerLoopMaxPole(kp, ki, kd, x, dt) < 1.0);
            double kpLimit = LargestOk(0.0, 10.0,
                x => InnerLoopMaxPole(x, ki, kd, tdLp, dt) < 1.0);
            double kiLimit = LargestOk(0.0, 1e6,
                x => InnerLoopMaxPole(kp, x, kd, tdLp, dt) < 1.0);

            string head = "内环 φ 的离散闭环不稳定：KpΦ=" + ControlMath.Gain(kp)
                + "、KiΦ=" + ControlMath.Gain(ki)
                + "、KdΦ=" + ControlMath.Gain(kd)
                + "、TdLp=" + tdLp.ToString("0.###", inv)
                + " ms、dt=" + (dt * 1000.0).ToString("0.###", inv) + " ms 时，"
                + "闭环极点 |z|max=" + maxPole.ToString("0.0000", inv)
                + " ≥ 1（临界值 1）。"
                + "有效微分增益 KdΦ·(1−α)/dt=" + (kd * (1.0 - alpha) / dt).ToString("0.000", inv)
                + "（α=" + alpha.ToString("0.000", inv) + "）";

            // 诊断顺序：先看降 KdΦ 能不能救（这是已知的病根），再看 KpΦ，最后看 KiΦ。
            // 每一条只在"确实要改这个参数"时才给建议 —— 否则提示没有可操作性。
            string fix;
            bool tdHelps = !double.IsNaN(tdLimit) && tdLimit > tdLp;
            // 建议值必须"照着改一定站得住"：KdΦ 向下取整、TdLp 向上取整，
            // 否则 0.001125 会被四舍五入成 0.00113，用户照填反而落在不稳定侧。
            if (!double.IsNaN(kdLimit) && kdLimit < kd)
            {
                fix = "；KdΦ 需 ≤ " + (Math.Floor(kdLimit * 1e6) / 1e6).ToString("0.######", inv);
                if (!double.IsNaN(kdComfort) && kdComfort < kdLimit)
                    fix += "（留裕量建议 ≤ " + (Math.Floor(kdComfort * 1e6) / 1e6).ToString("0.######", inv)
                        + "，对应 |z| ≤ 0.95）";
                if (tdHelps)
                    fix += "；或 TdLp ≥ " + (Math.Ceiling(tdLimit * 100.0) / 100.0).ToString("0.00", inv)
                        + " ms（保留当前 KdΦ）";
            }
            else if (!double.IsNaN(kpLimit) && kpLimit < kp)
            {
                fix = "；KdΦ 降到 0 也不够，KpΦ 需 ≤ " + (Math.Floor(kpLimit * 1e4) / 1e4).ToString("0.####", inv);
                if (tdHelps)
                    fix += "；或 TdLp ≥ " + (Math.Ceiling(tdLimit * 100.0) / 100.0).ToString("0.00", inv) + " ms";
            }
            else if (!double.IsNaN(kiLimit) && kiLimit < Math.Abs(ki))
            {
                fix = "；KdΦ/KpΦ 都不是病根，是积分项：KiΦ 需 ≤ "
                    + (Math.Floor(kiLimit * 1e4) / 1e4).ToString("0.####", inv);
            }
            else
            {
                fix = "；这组增益怎么调都站不住，请回到内置默认（KpΦ=0.5 / KiΦ=0 / KdΦ=0.0009 / TdLp=2 ms）重新整定";
            }
            return head + fix + "。";
        }

        /// <summary>值拷贝一份，方便前端在改参数前留底。</summary>
        public PidGains Clone()
        {
            return this;
        }

        /// <summary>
        /// 起手值：加速度律 Ka=500 / Kad=55 / Kai=0 / Kφ=4.0 / Kφ̇=4.0，AccMax=60 rad/s²，
        /// ArmRateMax=6.0 rad/s，Sign=+1；内环 0.5 / 0 / 0.0009；TdLp 2 ms；内环输出限幅 ±0.35 rad。
        /// </summary>
        public static PidGains CreateDefault()
        {
            PidGains g = CreateAccelerationLawDefaults();
            g.KpPhi = 0.5;
            g.KiPhi = 0;
            // 0.0009 而不是老的 0.005：2 kHz + 单拍延迟下 0.005 的闭环极点模是 2.617（每拍放大），
            // 0.0009 是 0.902（实测 0.896），仍在 0.95 目标线以内且留了裕量。上限 0.001125。
            g.KdPhi = 0.0009;
            g.TdLpMs = 2.0;
            // OutMin/OutMax 只作用于内环的位置修正量 [rad]；外环输出的物理限幅是 AccMax [rad/s²]。
            g.OutMin = -0.35;
            g.OutMax = 0.35;
            g.OutRateLimit = 0;
            g.MaxIntegral = 0;
            g.DeadBand = 0;
            // 历史字段保持旧起手值：旧参数文件读进来再存出去时不会无故改动这几项。
            g.Kp = 4.0;
            g.Ki = 0;
            g.Kd = 0.06;
            return g;
        }

        /// <summary>
        /// 加速度反馈律的内置默认值。旧参数文件没有对应字段（读出来全 0）时按它补齐。
        /// <para>
        /// 量级依据：摆杆方程 ψ̈ = (g/l)·ψ + (r/l)·φ̈；取 aCmd = −Ka·ψ − Kad·ψ̇ 后闭环常数项为
        /// (g/l) − Ka，要它落在左半平面必须 Ka &gt; g/l。本台架 g/l = 9.81/0.05 = 196.2，
        /// Ka=500 留了约 2.5 倍裕量；Kad=55 给该极点约 0.12 的阻尼比。
        /// </para>
        /// </summary>
        public static PidGains CreateAccelerationLawDefaults()
        {
            PidGains g = new PidGains();
            g.Ka = 500.0;
            g.Kad = 55.0;
            g.Kai = 0.0;
            g.KPhi = 4.0;
            g.KPhiDot = 4.0;
            g.AccMax = 60.0;
            g.ArmRateMax = 6.0;
            g.Sign = 1.0;
            return g;
        }
    }
}
