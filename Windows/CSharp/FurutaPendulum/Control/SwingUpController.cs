using System;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 能量法起摆控制器。单律：能量注入 + 摆臂回中阻尼 + 可选往复泵。
    /// 不需要精确建模，J_eq 与 mgl 只要相对量对就行，绝对值不敏感。
    /// 周期线程独占一个实例，逐拍推进，零分配。
    /// <para>
    /// 与旧版的差别（2026-11-16 修正）：旧版把「抖速」当独立分支，|ω| 不过闸门就永远出不去，
    /// 而能量项连符号都写成抽能方向，实测 30 s 只到 0.0008 J（目标的 0.04%）。
    /// 现版按 dE/dt = −m·l·r·θ̇·cosθ·φ̈ 直接取 φ̈ = −u_E·sign(θ̇·cosθ)，
    /// 不再设 |ω| 闸门 —— 标准 Furuta 能量法没有最小角速度要求，从静止（靠起动微扰打破对称）即可起振。
    /// </para>
    /// </summary>
    internal sealed class SwingUpController
    {
        // 往复泵的门限：|ω| 小于这个值才开泵，随 |ω| 增大线性关掉。
        // 泵**默认关闭**（PumpAmplitude = 0）：闭环能量项自己会找相位，开环正弦只会跟它抢拍。
        private const double PumpGateOmegaRadPerSec = 1.0;

        /// <summary>ω 最小二乘窗的样本容量上限。40 ms @ 500 µs = 80 拍，留 3 倍余量给更短的周期。</summary>
        private const int OmegaWindowCapacity = 256;

        /// <summary>样本少于这么多拍就不做最小二乘，直接回退到实测 ω。</summary>
        private const int OmegaWindowMinSamples = 4;

        /// <summary>内置默认参数。旧参数文件缺抖速 / 调度 / ω 窗口这些键时按它补齐（周期路径只读）。</summary>
        private static readonly SwingUpParams DefaultParams = SwingUpParams.CreateDefault();

        private double _phiCmd;
        private double _phiDotCmd;
        private double _phaseSec;
        private double _pumpPhase;
        private int _switchHold;
        private bool _running;
        private uint _paramsGeneration;

        // ω 最小二乘窗口（θ 已解缠，避免 0/2π 跨越把斜率打飞）。
        private readonly double[] _omegaTimeSec = new double[OmegaWindowCapacity];
        private readonly double[] _omegaThetaUnwrapped = new double[OmegaWindowCapacity];
        private int _omegaHead;
        private int _omegaCount;
        private double _omegaClockSec;
        private double _omegaLastRawTheta;
        private double _omegaUnwrappedTheta;

        // 本拍诊断。只由周期线程写，遥测拷走，读侧不改。
        public double EnergyJ;
        public double EnergyTargetJ;
        public double EnergyDeltaJ;
        public double PhaseSec;
        public int SwitchCountdown;

        /// <summary>本拍用于判据与泵律的 ω 估计 [rad/s]（窗内最小二乘；样本不足时为实测值）。</summary>
        public double OmegaEstRadPerSec;

        /// <summary>本拍是否处在「起动微扰」段（起摆最开始那一小段，用来打破 ω≡0 的对称死点）。</summary>
        public bool BootstrapActive;

        /// <summary>
        /// 本拍**实际**加到摆臂加速度上的往复泵分量 [rad/s²]（不是配置值）。
        /// 泵关着、或泵门被 |ω| 关掉时是 0；日志/遥测只能认这一个数，别拿配置的 PumpAmplitude 冒充。
        /// </summary>
        public double PumpAccelRadPerSec2;

        /// <summary>本拍能量项实际生效的摆臂加速度 [rad/s²]（含符号、含调度权重、未含回中与钳位）。</summary>
        public double EnergyAccelRadPerSec2;

        /// <summary>清空起摆状态。开始起摆、急停、断开时调用。</summary>
        public void Reset()
        {
            _phiCmd = 0;
            _phiDotCmd = 0;
            _phaseSec = 0;
            _pumpPhase = 0;
            _switchHold = 0;
            _running = false;
            ClearOmegaWindow();
            EnergyJ = 0;
            EnergyTargetJ = 0;
            EnergyDeltaJ = 0;
            PhaseSec = 0;
            SwitchCountdown = 0;
            OmegaEstRadPerSec = 0;
            BootstrapActive = false;
            PumpAccelRadPerSec2 = 0;
            EnergyAccelRadPerSec2 = 0;
        }

        /// <summary>清空 ω 估计窗。每次开始起摆重新积累，不把上一段的样本带进来。</summary>
        private void ClearOmegaWindow()
        {
            _omegaHead = 0;
            _omegaCount = 0;
            _omegaClockSec = 0;
            _omegaLastRawTheta = 0;
            _omegaUnwrappedTheta = 0;
        }

        /// <summary>
        /// 起摆开跑：摆臂目标从起始位置 0 起步（坐标定义下 home ≡ 0，不锁存当前角），速度清零，
        /// 泵相位按参数里的相位偏移起振（换泵序 / 现场微调相位走这一个入口）。
        /// </summary>
        public void Begin(SwingUpParams p)
        {
            _phiCmd = 0;
            _phiDotCmd = 0;
            _phaseSec = 0;
            _pumpPhase = NormalizePhase(p.PumpPhaseOffsetRad);
            _paramsGeneration = p.Generation;
            _switchHold = 0;
            _running = true;
            ClearOmegaWindow();
            EnergyJ = 0;
            EnergyTargetJ = 0;
            EnergyDeltaJ = 0;
            PhaseSec = 0;
            SwitchCountdown = 0;
            OmegaEstRadPerSec = 0;
            BootstrapActive = false;
            PumpAccelRadPerSec2 = 0;
            EnergyAccelRadPerSec2 = 0;
        }

        /// <summary>
        /// 推进一拍，算出本拍摆臂目标角 [rad]。
        /// 返回 true = 切换判据已连续满足 N_c 拍，可以交棒给平衡级联。
        /// 判据任一条破了就清零计数重来，不满足就绝不返回 true。
        /// </summary>
        public bool Step(
            double thetaRad,
            double omegaRadPerSec,
            double phiRad,
            double phiDotRadPerSec,
            SafetyLimits limits,
            SwingUpParams p,
            double dt,
            out double phiTargetRad)
        {
            phiTargetRad = _phiCmd;

            // 非有限输入 / 非正步长：一次坏样本（NaN、掉站残留）不能污染积分器与 ω 窗口。
            // 不推进任何内部状态，本拍也不宣告可切换。
            if (!ControlMath.IsFinite(dt) || dt <= 0 ||
                !ControlMath.IsFinite(thetaRad) || !ControlMath.IsFinite(omegaRadPerSec) ||
                !ControlMath.IsFinite(phiRad) || !ControlMath.IsFinite(phiDotRadPerSec))
            {
                return false;
            }

            if (!_running)
            {
                _running = true;
            }

            _phaseSec += dt;
            PhaseSec = _phaseSec;

            // 旧参数文件里没有这些键，读出来是 0：按内置默认补齐。
            SwingUpParams def = DefaultParams;
            double windowMs = Pick(p.OmegaWindowMs, def.OmegaWindowMs);
            double softOmega = Pick(p.EnergySoftOmegaRadPerSec, def.EnergySoftOmegaRadPerSec);
            double thetaFloor = ControlMath.Clamp(Pick(p.ThetaFadeFloor, def.ThetaFadeFloor), 0.0, 1.0);
            double thetaFadeStart = Pick(p.ThetaFadeStartRad, def.ThetaFadeStartRad);
            double thetaFadeEnd = Pick(p.ThetaFadeEndRad, def.ThetaFadeEndRad);
            double aMax = Pick(p.AMax, def.AMax);
            double ke = Pick(p.Ke, def.Ke);
            double bootAcc = Pick(p.BootstrapAccelRadPerSec2, def.BootstrapAccelRadPerSec2);
            double bootSec = Pick(p.BootstrapSec, def.BootstrapSec);

            // 软限位未配置（default(SafetyLimits) 全零）时用物理默认 ——
            // 否则 [0,0] 会把摆臂锁死在 0°，起摆连第一步都走不出去。
            double phiMin = limits.PhiMinRad;
            double phiMax = limits.PhiMaxRad;
            if (!ControlMath.IsFinite(phiMin) || !ControlMath.IsFinite(phiMax) || !(phiMin < phiMax))
            {
                SafetyLimits limitDefaults = SafetyLimits.CreateDefault();
                phiMin = limitDefaults.PhiMinRad;
                phiMax = limitDefaults.PhiMaxRad;
            }
            double omegaMax = limits.OmegaArmMaxRadPerSec > 0 && ControlMath.IsFinite(limits.OmegaArmMaxRadPerSec)
                ? limits.OmegaArmMaxRadPerSec
                : SafetyLimits.CreateDefault().OmegaArmMaxRadPerSec;

            double theta = thetaRad;
            double cosTheta = Math.Cos(theta);
            // ε 允许**负值**（出厂 -0.002，理由见 SwingUpParams.TargetEnergyGain 的推导）：
            // 判据是「有限数且落在 [MinTargetEnergyGain, MaxTargetEnergyGain]」，不能再用 >=0 挡掉它，
            // 否则现场填的负 ε 会被静默换成默认值，日志里还看不出是谁改的。
            double eps = ControlMath.IsFinite(p.TargetEnergyGain) &&
                         p.TargetEnergyGain >= SwingUpParams.MinTargetEnergyGain &&
                         p.TargetEnergyGain <= SwingUpParams.MaxTargetEnergyGain
                ? p.TargetEnergyGain
                : def.TargetEnergyGain;

            // 稳健 ω：窗内最小二乘斜率。样本不足时回退到实测 ω —— 绝不返回 0 / NaN，
            // 那会让切换门与失衡门同时失效，比噪声本身危险得多。
            double omegaEst = EstimateOmega(theta, omegaRadPerSec, dt, windowMs);
            OmegaEstRadPerSec = omegaEst;

            // 摆杆能量：以最低点为零势能。θ=0 下垂势能 0，θ=π 直立势能 2·mgl。
            double mgl = limits.Mgl > 0 && ControlMath.IsFinite(limits.Mgl) ? limits.Mgl : 1.0;
            double jEq = limits.JEq > 0 && ControlMath.IsFinite(limits.JEq) ? limits.JEq : 1.0;
            double energy = 0.5 * jEq * omegaEst * omegaEst
                          + mgl * (1.0 - cosTheta);
            double target = 2.0 * mgl * (1.0 + eps);
            double delta = target - energy;
            EnergyJ = energy;
            EnergyTargetJ = target;
            EnergyDeltaJ = delta;

            double upright = Math.Abs(ControlMath.WrapPi(theta - Math.PI));

            // 近直立淡出：离直立越近越少推，把最后一段交给平衡级联，避免把摆杆甩过头。
            // **不再按 |ω| 淡出** —— 能量误差 ΔE 本身就把注入量收得很干净，
            // 再叠一层「|ω| 大就少推」等于在摆得最快、最需要推力的时候砍掉 80% 的权限，
            // 实测把这一项去掉后同样的能量误差注入率高 4~5 倍。
            double weight = ControlMath.Clamp(
                thetaFloor + (1.0 - thetaFloor) * ControlMath.SmoothStep(thetaFadeEnd, thetaFadeStart, upright),
                0.0, 1.0);

            // 起摆中换参数（Generation 变）：泵相位按新偏移重新起振，避免旧相位与新频率错拍。
            if (p.Generation != _paramsGeneration)
            {
                _paramsGeneration = p.Generation;
                _pumpPhase = NormalizePhase(p.PumpPhaseOffsetRad);
            }

            _pumpPhase += ControlMath.TwoPi * p.PumpFrequencyHz * dt;
            // 泵频高时一拍可能越过好几个 2π，用倍数归一，别只减一次让相位越攒越大。
            if (_pumpPhase >= ControlMath.TwoPi)
                _pumpPhase -= ControlMath.TwoPi * Math.Floor(_pumpPhase / ControlMath.TwoPi);

            // ---- 能量注入项（单律，没有 |ω| 闸门）----
            // 推导（θ 自下垂点量起）：θ̈ = −(g/l)·sinθ − (r/l)·cosθ·φ̈，于是
            //     dE/dt = J·θ̇·θ̈ + mgl·sinθ·θ̇ = −m·l·r·θ̇·cosθ·φ̈
            // 要让 E 单调涨到 E*，必须取 φ̈ = −u_E·sign(θ̇·cosθ)；取正号是**抽能**方向。
            // 旧版（以及 01-控制层契约 §4.1 的公式）漏了这个负号，实测「一进能量法就掉回抖速」就是它。
            // u_E 由 Ke·ΔE 钳到 [0, AMax]：Ke 必须大到让它在整个爬升区间都顶在 AMax 上，
            // 否则能量注入率只有摆臂权限的 1/4（旧版 Ke=1.0 正是这样，30 s 只涨 0.0008 J）。
            //
            // **只注入、不抽能**：ΔE < 0（能量已过目标）时给 0，不取负号去"把多出来的能量抽回来"。
            // 台架实测（2026-11-16，Ke=60/AMax=40）负 u_E 是灾难：摆杆冲过顶端后能量在 2 s 内
            // 从 1.82 J 掉到 0.07 J（整条摆幅打回底部），随后又从零重爬 —— 一个 30~50 s 的大极限环，
            // 永远进不了捕获窗。能量多了该让摩擦自然衰减，而不是用摆臂硬抽。
            // ΔE < 0 期间的摆臂指令只剩回中项，摆臂回到 0 待命，不再参与注入。
            double uE = ControlMath.Clamp(ke * delta, 0.0, aMax);

            // 相位门用**软符号** x/√(x²+ε²)：|ω| ≫ ε 时近似 ±1（等于 bang-bang），
            // |ω| ≪ ε 时按比例收小，避免在 ω≈0 处把 2 kHz 的采样噪声放大成摆臂抖动。
            // 它只是数值正则化，**不是**起摆闸门：任何非零 ω 都会被同向放大。
            double phaseSignal = omegaEst * cosTheta;
            double softSign = phaseSignal / Math.Sqrt(
                phaseSignal * phaseSignal + softOmega * softOmega);

            double energyAcc = -uE * softSign * weight;
            EnergyAccelRadPerSec2 = energyAcc;

            // ---- 起动微扰 ----
            // 能量律在 ω ≡ 0 处是鞍点（dE/dt ∝ ω），数学上从严格静止起不来。
            // 真实台架总有噪声，但方向随机、起步慢；这里给一段**确定方向、有时限**的小加速度把对称打破，
            // 一旦摆杆动起来（ω ≠ 0）能量律立刻接管。它不依赖摆杆固有频率，也不需要认相位。
            BootstrapActive = _phaseSec <= bootSec;
            double acc = energyAcc + (BootstrapActive ? bootAcc : 0.0);

            // ---- 可选往复泵（默认关）----
            // 只按 |ω| 开门，且**只在本拍真的加上去时才记账**：日志/遥测读 PumpAccelRadPerSec2，
            // 不再拿配置的 PumpAmplitude 冒充实际施加量（旧版这里一直显示 2.00，而泵根本没参与）。
            PumpAccelRadPerSec2 = 0;
            if (p.PumpAmplitude > 0)
            {
                double pumpGate = 1.0 - Math.Abs(omegaEst) / PumpGateOmegaRadPerSec;
                if (pumpGate < 0) pumpGate = 0;
                else if (pumpGate > 1) pumpGate = 1;
                double pump = p.PumpAmplitude * Math.Sin(_pumpPhase) * pumpGate;
                acc += pump;
                PumpAccelRadPerSec2 = pump;
            }

            acc = ControlMath.Clamp(acc, -aMax, aMax);

            // 回中 / 阻尼叠在能量项之后，最后再钳一次。
            // 起始位置 ≡ 坐标 0（home 不是锁存角），回中项直接对 φ 本身，没有第二个锚点。
            //
            // **回中项不许吃掉能量注入的权限**（2026-11-16 台架实测的直接原因）：
            // 阻尼项 -KPhiDot·φ̇ 在 φ̇=9.6 rad/s 时是 -14.4 rad/s²（旧 KPhiDot=1.5），
            // 占 AMax=40 的 36%、占 AMax=20 的 72%；再叠 -KPhi·φ。结果是摆臂在一次泵动里
            // 只有 0.85 rad 峰峰（软限位 3.6 rad）——用户看到的「就转那么点距离、摆都甩不起来」就是它。
            // 现在把回中项**单独**钳到 CenterAuthRatio·AMax（默认 20%）：剩下的 80% 永远留给能量项，
            // 回中仍然生效（防摆臂漂走），但不再和注入抢权限。
            double centerRatio = Pick(p.CenterAuthRatio, def.CenterAuthRatio);
            double centerLimit = aMax * ControlMath.Clamp(centerRatio, 0.0, 1.0);
            double centering = -p.KPhi * phiRad - p.KPhiDot * _phiDotCmd;
            centering = ControlMath.Clamp(centering, -centerLimit, centerLimit);
            acc += centering;
            acc = ControlMath.Clamp(acc, -aMax, aMax);

            // 非有限加速度按 0 处理并保持可运行：不抛异常、不锁存故障。必须在积分前做。
            if (!ControlMath.IsFinite(acc)) acc = 0;

            _phiDotCmd = ControlMath.Clamp(_phiDotCmd + acc * dt, -omegaMax, omegaMax);
            _phiCmd = ControlMath.Clamp(_phiCmd + _phiDotCmd * dt, phiMin, phiMax);
            phiTargetRad = _phiCmd;

            // 切换判据（= 捕获门）：位置/角速度/摆臂三条阈值只是粗筛，真正决定能不能交棒的是
            // 「摆杆状态离直立有多远（不稳定模态幅值）」和「摆臂还剩多少行程能去吸收它」的联合预算。
            // 三条独立阈值单独判会在失稳区放行（实测 ψ=0.10、ω=+0.5 必失控），所以再叠一层联合判据。
            // ω 用最小二乘估计：2 ms 低通后的差分量噪声约为它的 100 倍，拿噪声判"ω 小"会抖成随机。
            double thetaFromUpright = ControlMath.WrapPi(theta - Math.PI);
            bool ready =
                Math.Abs(thetaFromUpright) <= p.ThetaSwitchRad &&
                Math.Abs(omegaEst) <= p.OmegaSwitchRadPerSec &&
                Math.Abs(phiRad) <= p.PhiSwitchRad &&
                CaptureGateAllows(thetaFromUpright, omegaEst, phiRad, phiDotRadPerSec, phiMin, phiMax, p);

            // 封顶在 N_c，免得长期挂在起摆把 int 撑溢出翻负、永不切换。
            if (ready) { if (_switchHold < p.SwitchHoldCycles) _switchHold++; }
            else _switchHold = 0;

            int remaining = p.SwitchHoldCycles - _switchHold;
            SwitchCountdown = remaining > 0 ? remaining : 0;
            return _switchHold >= p.SwitchHoldCycles;
        }

        /// <summary>
        /// 捕获门联合判据：不稳定模态幅值 + 摆臂行程预算。返回 true 才允许把摆杆交给平衡级联。
        /// <para>
        /// 为什么不用三个独立阈值：可恢复集在 (ψ, ω, φ) 里不是矩形。线性化模型
        /// ψ̈=(g/l)ψ+(r/l)φ̈ 的不稳定特征方向是 u=ψ+ω/ω_n —— u 才是「摆杆现在有多难拉住」的度量，
        /// 而摆臂能提供的只有行程：|u| 越大，吸收它需要的摆臂行程越长（实测近似线性 12.3 rad/rad）。
        /// 因此判据是「需求行程 + 裕量 ≤ 剩余行程」，再叠一条 |u| 硬上限与臂速硬上限。
        /// </para>
        /// <para>
        /// 保守取向：需求侧按实测上界取整，臂速项按线性（比 v²/2a 在大速度时更保守），
        /// 任何一条不满足都返回 false。宁可这一拍不交棒（起摆继续），也不在失稳区放行。
        /// 全部参数与标定数据见 <see cref="SwingUpParams"/> 的 Capture* 字段。
        /// </para>
        /// </summary>
        /// <param name="thetaFromUprightRad">ψ = wrapPi(θ-π) [rad]，正 = 摆杆偏向一侧。</param>
        /// <param name="omegaRadPerSec">ω 估计 [rad/s]。</param>
        /// <param name="phiRad">摆臂实际角 [rad]（起始位置 ≡ 0）。</param>
        /// <param name="phiDotRadPerSec">摆臂实际角速度 [rad/s]。</param>
        /// <param name="phiMinRad">摆臂软限位下限 [rad]。</param>
        /// <param name="phiMaxRad">摆臂软限位上限 [rad]。</param>
        /// <param name="p">起摆参数（含本判据的标定值）。</param>
        internal static bool CaptureGateAllows(
            double thetaFromUprightRad,
            double omegaRadPerSec,
            double phiRad,
            double phiDotRadPerSec,
            double phiMinRad,
            double phiMaxRad,
            SwingUpParams p)
        {
            if (!ControlMath.IsFinite(thetaFromUprightRad) || !ControlMath.IsFinite(omegaRadPerSec) ||
                !ControlMath.IsFinite(phiRad) || !ControlMath.IsFinite(phiDotRadPerSec) ||
                !ControlMath.IsFinite(phiMinRad) || !ControlMath.IsFinite(phiMaxRad) ||
                !(phiMinRad < phiMaxRad))
            {
                return false;
            }

            SwingUpParams def = DefaultParams;
            double modeMax = Pick(p.CaptureModeAmplitudeMaxRad, def.CaptureModeAmplitudeMaxRad);
            double strokePerMode = Pick(p.CaptureStrokePerModeRad, def.CaptureStrokePerModeRad);
            double margin = Pick(p.CaptureStrokeMarginRad, def.CaptureStrokeMarginRad);
            double adverseStroke = Pick(p.CaptureAdverseRateStrokeSec, def.CaptureAdverseRateStrokeSec);
            double rateLimit = Pick(p.CaptureArmRateLimitRadPerSec, def.CaptureArmRateLimitRadPerSec);
            double pendulumRate = Pick(p.CapturePendulumRateRadPerSec, def.CapturePendulumRateRadPerSec);

            // 不稳定模态坐标：u>0 = 摆杆偏向正侧且正在/将要往正走，摆臂必须向负加速把它拉回来。
            double modeAmp = thetaFromUprightRad + omegaRadPerSec / pendulumRate;

            // 摆臂朝发力方向还剩多少行程：u>0 要往负方向走（到 φ_min），u<0 反之。
            double available = modeAmp >= 0.0 ? phiRad - phiMinRad : phiMaxRad - phiRad;

            // 臂已经朝要去的方向有速度：先得把它刹住，这部分行程按速度线性计入（保守）。
            bool adverse = (modeAmp > 0.0 && phiDotRadPerSec < 0.0) ||
                           (modeAmp < 0.0 && phiDotRadPerSec > 0.0);
            double rateStroke = adverse ? adverseStroke * Math.Abs(phiDotRadPerSec) : 0.0;

            double required = strokePerMode * Math.Abs(modeAmp) + rateStroke + margin;
            return Math.Abs(modeAmp) <= modeMax
                && Math.Abs(phiDotRadPerSec) <= rateLimit
                && required <= available;
        }

        /// <summary>参数取值：&gt;0 且有限就用它，否则用内置默认（旧参数文件缺这些键时读出来全是 0）。</summary>
        private static double Pick(double value, double fallback)
        {
            return value > 0 && ControlMath.IsFinite(value) ? value : fallback;
        }

        /// <summary>
        /// 把 (t, θ) 压进环形缓冲，用窗内最小二乘斜率作为本拍的 ω。
        /// 摆杆 2400 count/rev 时 1 count ≈ 0.15°，2 kHz 差分噪声可以到数 rad/s；
        /// 40 ms 窗约 80 拍，把噪声压到 0.01 rad/s 量级。窗越长噪声越小、滞后越大，
        /// 40 ms 窗滞后约 20 ms，对固有周期约 0.7 s 的弱耦合摆可以接受。
        /// <para>
        /// 容量按目标窗长与步长自适应：125 µs（8 kHz）等短周期下窗口不会被静默截短。
        /// 样本不足 <see cref="OmegaWindowMinSamples"/> 拍、或斜率非有限时，
        /// <b>回退到实测 ω</b> —— 绝不返回 0 / NaN。
        /// </para>
        /// </summary>
        private double EstimateOmega(double thetaRad, double fallbackOmega, double dt, double windowMs)
        {
            double windowSec = windowMs > 0 && ControlMath.IsFinite(windowMs) ? windowMs * 0.001 : 0.040;
            double targetSamples = dt > 0 ? windowSec / dt : OmegaWindowMinSamples;
            if (targetSamples < OmegaWindowMinSamples) targetSamples = OmegaWindowMinSamples;
            if (targetSamples > OmegaWindowCapacity) targetSamples = OmegaWindowCapacity;
            int maxSamples = (int)targetSamples;

            // θ 解缠：跨越 0/2π 时斜率会被打飞，这里按相邻差分的 ±π 判据累积连续角。
            if (_omegaCount == 0)
            {
                _omegaLastRawTheta = thetaRad;
                _omegaUnwrappedTheta = thetaRad;
            }
            else
            {
                double d = thetaRad - _omegaLastRawTheta;
                if (d > Math.PI) d -= ControlMath.TwoPi;
                else if (d < -Math.PI) d += ControlMath.TwoPi;
                _omegaLastRawTheta = thetaRad;
                _omegaUnwrappedTheta += d;
            }

            _omegaClockSec += dt;
            _omegaTimeSec[_omegaHead] = _omegaClockSec;
            _omegaThetaUnwrapped[_omegaHead] = _omegaUnwrappedTheta;
            _omegaHead = (_omegaHead + 1) % OmegaWindowCapacity;
            if (_omegaCount < maxSamples) _omegaCount++;

            int n = _omegaCount;
            if (n < OmegaWindowMinSamples) return fallbackOmega;

            double meanT = 0;
            double meanY = 0;
            for (int i = 0; i < n; i++)
            {
                int idx = _omegaHead - 1 - i;
                if (idx < 0) idx += OmegaWindowCapacity;
                meanT += _omegaTimeSec[idx];
                meanY += _omegaThetaUnwrapped[idx];
            }
            meanT /= n;
            meanY /= n;

            double sxy = 0;
            double sxx = 0;
            for (int i = 0; i < n; i++)
            {
                int idx = _omegaHead - 1 - i;
                if (idx < 0) idx += OmegaWindowCapacity;
                double dx = _omegaTimeSec[idx] - meanT;
                sxy += dx * (_omegaThetaUnwrapped[idx] - meanY);
                sxx += dx * dx;
            }

            if (!(sxx > 1e-12)) return fallbackOmega;
            double slope = sxy / sxx;
            return ControlMath.IsFinite(slope) ? slope : fallbackOmega;
        }

        /// <summary>把相位归一到 [0, 2π)，避免负角 / 多圈相位参与 sin 时符号难读。</summary>
        private static double NormalizePhase(double phase)
        {
            if (!ControlMath.IsFinite(phase)) return 0;
            double value = phase % ControlMath.TwoPi;
            if (value < 0) value += ControlMath.TwoPi;
            return value;
        }
    }
}
