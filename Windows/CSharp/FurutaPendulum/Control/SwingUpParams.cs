using System;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 起摆（能量法）参数。换一台摆（换 J_eq / mgl）只调 Ke 与 AMax，其余基本不动。
    /// </summary>
    public struct SwingUpParams
    {
        /// <summary>双缓冲代号。SetSwingUpParams 时自增，周期线程在拍首顶换。</summary>
        public uint Generation;

        /// <summary>
        /// 目标能量裕量 ε（无量纲）。E* = 2·mgl·(1 + ε)，2·mgl 就是"刚好能到直立"的分界能量。默认 **-0.002**。
        /// <para>
        /// 必须是**极小且略负**：这个数是起摆与平衡的交接点，它不是"多给点余量更保险"，而是必须落在
        /// 切换判据能接住的那条能量带上。推导（θ 自下垂点量起，ψ = π − θ 为离直立角）：
        /// <code>
        /// E = 0.5·J·ω² + mgl·(1 + cosψ)            // 注意直立处 (1+cosψ)=2
        /// 摆杆在 ψ_turn 处折返（ω=0）⇒ E = mgl·(1 + cosψ_turn)
        /// 切换判据要求 |ψ| ≤ θ_switch（默认 0.10 rad）
        /// ⇒ 可交接能量带 E ∈ [mgl·(1+cos0.10), 2mgl) = [1.9950, 2.0)（mgl=1 时）
        /// </code>
        /// 也就是说 **E* 必须落在分界线下方 0.25% 以内**（ε ∈ [−0.0025, 0)）；
        /// 一旦 ε&gt;0（旧默认 +0.05），摆杆到顶时必然还带着
        /// ω = √(2·0.05·2mgl/J) ≈ 4.05 rad/s，既过不了 |ω| ≤ 3.0，也过不了捕获门的
        /// 模态幅值预算（u = ψ + ω/ω_n ≈ 0.45 ≫ 0.16）——**这时的"起摆成功"在数学上不可能**。
        /// 台架实测正是这样：E 冲到 2.094 J（E* 的 99.7%），但摆杆以 9 rad/s 掠过顶端，永远抓不住。
        /// 取 −0.002（E* = 1.996 J ⇒ ψ_turn ≈ 0.089 rad）给 θ_switch = 0.10 留约 10% 余量。
        /// </para>
        /// </summary>
        public double TargetEnergyGain;

        /// <summary>
        /// 能量误差 → 摆臂加速度增益 [rad/s² per J]。默认 10.0。
        /// <para>
        /// 量级自检：能量误差从 ΔE = E* ≈ 2.1 J（Mgl=1.0）起算，Ke=10 ⇒ u_E=21 rad/s²，
        /// 顶在 AMax=20 上饱和；要到 ΔE &lt; 2.0 J 才退出饱和，也就是**整个起摆区间都用满权限**。
        /// 旧值 1.0 让 u_E 上限只有 2.1 rad/s²（当时 AMax=8 的 26%），能量注入率被凭空砍掉一个量级 ——
        /// 那不是「留余量」，是把起摆能力废掉。改 Mgl 的整体尺度后要按同比例改 Ke
        /// （u_E = Ke·ΔE 的物理量级 = Ke·Mgl）。
        /// </para>
        /// </summary>
        public double Ke;

        /// <summary>
        /// 摆臂加速度限幅 [rad/s²]。默认 20.0。
        /// <para>
        /// 它决定能量法的权限上限：dE/dt = −m·l·r·θ̇·cosθ·φ̈，注入率与 φ̈ 成正比。
        /// 旧值 8.0 与平衡律的 <see cref="PidGains.AccMax"/>=60 rad/s² 差 7.5 倍，
        /// 起摆这段最需要权限的区间反而被限得最死。默认取 20（仿真里再往上收益就饱和，
        /// 摆臂速度由 <see cref="SafetyLimits.OmegaArmMaxRadPerSec"/>=12 rad/s 兜底）；
        /// 机构实际能给的加速度以驱动器不报 0x8403（PWM 周期内脉冲增量过大）为准。
        /// 现场若仍看到能量爬升慢，先看 `[SWING]` 里本拍 φ̈ 有没有顶在 AMax 上。
        /// </para>
        /// </summary>
        public double AMax;

        /// <summary>摆臂回中增益 [1/s²]。作用在 φ 上（起始位置 ≡ 坐标 0，没有第二个锚点）。默认 6.0。</summary>
        public double KPhi;

        /// <summary>摆臂阻尼增益 [1/s]。作用在 φ̇ 上。默认 1.5。</summary>
        public double KPhiDot;

        /// <summary>
        /// 回中 / 阻尼项允许占用的加速度预算比例（无量纲，0~1）。默认 0.20。
        /// <para>
        /// 起摆的摆臂加速度预算只有 AMax 那么多，能量项和回中项在抢它。旧版回中项没有单独限额，
        /// 实测 φ̇=9.6 rad/s 时 `-KPhiDot·φ̇ = -14.4 rad/s²`（旧 KPhiDot=1.5），在 AMax=40 里占 36%、
        /// 在 AMax=20 里占 72%，把摆臂的往复幅值压到 **0.85 rad 峰峰**（软限位 3.6 rad）——
        /// 现场看到的就是「摆臂就转那么点距离、甩不起来」。
        /// 钳到 20% 之后，无论 φ / φ̇ 多大，能量项都至少还有 80% 的权限；回中仍然生效（防摆臂漂走）。
        /// 0 = 未配置（旧参数文件没有这个键），由 <see cref="SwingUpController"/> 按默认 0.20 补齐。
        /// </para>
        /// </summary>
        public double CenterAuthRatio;

        /// <summary>
        /// 往复泵加速度幅值 [rad/s²]，不是角度。0 = 关泵（**出厂默认就是关**）。
        /// <para>
        /// 泵是一条**开环**支路：固定频率的 sin 与摆杆相位没有任何锁定关系，只在 |ω| 很小时才放行。
        /// 修正后的能量项已经是闭环、自找相位的，泵再叠上去只会跟它抢拍，所以出厂关掉；
        /// 要留作对照实验就打开，日志/遥测会打**本拍实际施加量**（<c>PumpAccelRadPerSec2</c>），
        /// 不是这里的配置值。
        /// </para>
        /// <para>
        /// 历史教训：旧版把这一项当成「起摆驱动力」，日志恒打配置值 2.00，实测却从来没参与过
        /// （旧分支在 |ω| &lt; 0.30 时根本不计算泵项），排障时被误读成「泵在工作」。
        /// </para>
        /// </summary>
        public double PumpAmplitude;

        /// <summary>
        /// 往复泵频率 [Hz]。泵关着时这个值不起作用。
        /// 默认 1.4390 = ω_n/2π（等效摆长 0.12 m；设计值，不是台架实测）。
        /// 泵必须落在摆杆固有频率上才能持续注入能量，偏离太多等于白推。
        /// <para>
        /// **起摆开始时会用系统辨识的实测值覆盖它**：<see cref="SystemIdentifier.Identify"/> 给出
        /// <c>NaturalFreqHz</c> 且样本充分时，<c>PendulumEngine</c> 把本字段换成实测值并打日志说明来源；
        /// 辨识不可用则明确打「使用默认 ω_n（未辨识）」。这样参数文件里 <c>natural_freq_hz = 0</c>
        /// （从没辨识过）与「辨识过但没人回灌」两种状态在日志里一眼可辨。
        /// </para>
        /// </summary>
        public double PumpFrequencyHz;

        /// <summary>
        /// 往复泵相位偏移 [rad]。0 = 正弦从 0 起振；换泵序 / 现场微调相位时用。
        /// 只影响泵项 sin(2πft + φ0)，不改变能量注入项的符号门。
        /// </summary>
        public double PumpPhaseOffsetRad;

        /// <summary>
        /// 切换判据（= 到位判据）：|wrapPi(θ-π)| 上限 [rad]。默认 0.10 ≈ 5.7°。
        /// count 视角：摆杆 2400 count/rev 时 0.10 rad ≈ 38 count（0.15°/count），连续 <see cref="SwitchHoldCycles"/> 拍才算到位。
        /// <para>
        /// 取值依据是**离线实测的可恢复包线**，不是经验值：模型 H（0x6064 镜像指令 + 100 Hz 伺服）、
        /// φ∈[-1.8, 1.8] rad、ArmRateMax=6、ψ̇=0、2 kHz 下按 ψ0 = 0.02…0.30 逐 0.01 细扫，
        /// **ψ0 ≤ 0.14 rad 全部收敛，ψ0 ≥ 0.15 rad 全部失控**（补测 0.145 rad 亦收敛；
        /// 失控机制是摆臂撞软限位后失去对摆杆的加速度输入，引擎会如实切 BalanceLost）。
        /// 门限必须落在实测包线以内：门开得比能力大 = 明知会失控还进平衡。
        /// 取 0.10 rad，比 0.14 rad 的细扫边界留约 29% 余量。
        /// </para>
        /// </summary>
        public double ThetaSwitchRad;

        /// <summary>
        /// 离线实测的平衡可恢复包线 [rad]：ψ0 ≤ 它必收敛，ψ0 ≥ 0.15 rad 必失控（见 ThetaSwitchRad 的细扫口径）。
        /// 捕获门限一律不许超过它；参数文件里的旧值（0.28）由 IsValid 拒收并回落默认，避免老文件把门重新开大。
        /// </summary>
        public const double VerifiedRecoverableThetaRad = 0.14;

        /// <summary>切换判据：|ω| 上限 [rad/s]。默认 3.0。</summary>
        public double OmegaSwitchRadPerSec;

        /// <summary>切换判据：|φ| 上限 [rad]（起始位置 ≡ 坐标 0）。默认 0.6，摆臂别在极限位。</summary>
        public double PhiSwitchRad;

        // ---- 捕获门联合判据（默认 0 = 未配置，由 SwingUpController 按 CreateDefault 的标定值补齐） ----
        // 三条阈值各自独立判会在失稳区放行：离线实测 ψ0=0.10、ω=+0.5 必失控，而同样 ψ0=0.10、ω=0 收敛；
        // ψ0=0.08、ω=+0.5 在 φ=0 收敛、在 φ=-0.6 失控。可恢复集不是矩形，下面这一组把「摆杆状态」和
        // 「摆臂还剩多少行程」放在同一个预算里判：线性化不稳定模态 u = ψ + ω/ω_n 决定要吸收多少，
        // 摆臂行程决定还能不能吸收。

        /// <summary>
        /// 捕获门：不稳定模态幅值上限 [rad]，u = ψ + ω/ω_n。默认 0.16（离线标定 0.163 为实测硬边界）。
        /// <para>
        /// ψ 是离直立角，ω 是摆杆角速度，ω_n = <see cref="CapturePendulumRateRadPerSec"/>。
        /// 该坐标是线性化模型 ψ̈=(g/l)ψ+(r/l)φ̈ 的不稳定特征方向：u 为正表示摆正朝远离直立的方向走，
        /// 摆臂必须向负方向加速才能把它拉回来。它同时解释了两侧不对称——同样 |ψ|=0.10 时，
        /// ω=+0.5 的 u=0.155 落在边界外（失控），ω=-2 的 u=-0.121 仍在边界内（收敛）。
        /// </para>
        /// </summary>
        public double CaptureModeAmplitudeMaxRad;

        /// <summary>
        /// 捕获门：每 1 rad 模态幅值需要多少摆臂行程去吸收 [rad/rad]。默认 12.3（离线标定）。
        /// 实测摆臂参考行程与 |u| 近似线性（0.06→0.74 rad、0.10→1.23 rad、0.14→1.76 rad）。
        /// </summary>
        public double CaptureStrokePerModeRad;

        /// <summary>捕获门：行程预算的固定裕量 [rad]。默认 0.05，用来吸收模型误差与 ω 估计滞后。</summary>
        public double CaptureStrokeMarginRad;

        /// <summary>
        /// 捕获门：摆臂已经在朝限位方向运动时，每 1 rad/s 额外占用的行程 [rad/(rad/s)]。默认 0.5。
        /// 反向速度要先把臂刹住，实测每 rad/s 多走 0.3~0.5 rad（越靠近边界越陡）；
        /// 按线性折算比 v²/2a 在大速度时更保守。
        /// </summary>
        public double CaptureAdverseRateStrokeSec;

        /// <summary>
        /// 捕获门：摆臂速度绝对值上限 [rad/s]，两个方向都算。默认 4.0。
        /// 臂速过大时 aArm=Kφ̇·φ̇ 项会压过摆杆的加速度需求（实测 |u| 很小、|φ̇|=6 时必然失控）。
        /// </summary>
        public double CaptureArmRateLimitRadPerSec;

        /// <summary>
        /// 捕获门：摆杆固有角频率 ω_n = √(mgl/J_eq) [rad/s]，把角速度折算成等价摆角。
        /// 默认 9.0416（等效摆长 0.12 m 时 √(9.81/0.12)；台架实测自由摆动 1.422 Hz ⇒ 8.93 rad/s，差 1.2%）。
        /// 换摆杆必须同步改它，并与 <see cref="SafetyLimits.JEq"/> / <see cref="SafetyLimits.Mgl"/> 的比值一致：
        /// 那两项的出厂默认已按 ω_n² = 81.75 配好，三者对不上时先把 J_eq / mgl 配成 m·l² 与 m·g·l。
        /// </summary>
        public double CapturePendulumRateRadPerSec;

        /// <summary>
        /// 离线标定的模态幅值拒绝上界 [rad]：细扫里 |u| ≥ 0.17 的格点无一收敛，0.163 已实测失控，
        /// 参数设置超过它一律由 <see cref="IsValid"/> 拒收。
        /// </summary>
        public const double VerifiedMaxCaptureModeAmplitudeRad = 0.20;

        /// <summary>切换判据必须连续满足的拍数 N_c。默认 60 拍 = 30 ms。</summary>
        public int SwitchHoldCycles;

        /// <summary>
        /// 起摆超时 [ms]。超时进 Fault(SwingUpTimeout)。默认 180000（3 min）。
        /// <para>
        /// 这个数只决定「多久算失败」，不改变控制律。本机实测从静止爬到捕获窗要 150 s 量级
        /// （2026-11-16：147 s 到 E=1.86 J，E* = 2.1 J），旧的 30 s 必然误判。
        /// 台架换摆杆 / 换耦合后按 <c>[SWING]</c> 里 E(t) 的斜率重估，不要靠放宽切换判据凑成功。
        /// </para>
        /// </summary>
        public int TimeoutMs;

        // ---- 起动微扰 / ω 估计 ----
        // 旧参数文件里没有这些键，读出来是 0；0 一律视为「未配置」，由 SwingUpController 按
        // CreateDefault 的默认值补齐。现场不需要为了跑起来手工填它们。

        /// <summary>
        /// 起动微扰的摆臂加速度幅值 [rad/s²]。默认 5.0。
        /// <para>
        /// 能量律 dE/dt ∝ −θ̇·cosθ·φ̈ 在 ω ≡ 0 处恒为 0，是数学上的鞍点：严格静止时任何符号门都给不出方向。
        /// 台架噪声虽然迟早会把它推离死点，但方向随机、起步慢；这里在起摆最开始的
        /// <see cref="BootstrapSec"/> 秒里给一段**确定方向**的小加速度，把对称打破后立刻交给能量律。
        /// 它不依赖摆杆固有频率，也不需要相位，因此换摆杆不用重标。
        /// 取值要够把摆杆推出编码器噪声（2400 count/rev 时 1 count ≈ 0.15°），又不能大到把摆臂甩出窗口。
        /// </para>
        /// </summary>
        public double BootstrapAccelRadPerSec2;

        /// <summary>起动微扰持续时长 [s]。默认 0.25。到时自动退出，之后完全是闭环能量律。</summary>
        public double BootstrapSec;

        /// <summary>
        /// 能量律相位门的软符号宽度 [rad/s]。默认 0.10。
        /// <para>
        /// 相位门取 x/√(x²+ε²)，x = ω·cosθ：|ω| ≫ ε 时近似 ±1（等于经典 bang-bang 能量法），
        /// |ω| ≪ ε 时按比例收小，避免 ω≈0 时把采样噪声放大成摆臂抖动。
        /// **它不是起摆闸门**：这里没有「|ω| 不够就不算能量」的分支，任何非零 ω 都会被同向放大。
        /// 旧版的 0.30 rad/s 硬闸门就是死锁根源 —— 抖速把摆幅顶到刚好 0.30 附近，能量法又更弱，永远交不出去。
        /// </para>
        /// </summary>
        public double EnergySoftOmegaRadPerSec;

        /// <summary>ω 最小二乘估计窗 [ms]。默认 40。窗越长噪声越小、滞后越大。</summary>
        public double OmegaWindowMs;

        /// <summary>增益调度：离直立近于它时泵注入开始淡出 [rad]。默认 1.00。</summary>
        public double ThetaFadeStartRad;

        /// <summary>增益调度：离直立近于它时泵注入降到 <see cref="ThetaFadeFloor"/> [rad]。默认 0.45。</summary>
        public double ThetaFadeEndRad;

        /// <summary>贴合直立时的注入下限（0~1）。默认 0.15。</summary>
        public double ThetaFadeFloor;

        /// <summary>
        /// 能量裕量 ε 的合法下界。见 <see cref="TargetEnergyGain"/>：ε 太小 ⇒ 摆杆折返点离直立太远，
        /// |ψ| 永远进不了 θ_switch；−0.02 对应折返点 ψ ≈ 0.28 rad，已明显超出捕获包线，再小就是无谓空转。
        /// </summary>
        public const double MinTargetEnergyGain = -0.02;

        /// <summary>
        /// 能量裕量 ε 的合法上界。ε = 0.02 时 E* 仍低于分界线 0.02·2mgl，到顶速度 ≈ 2.6 rad/s；
        /// 再大就必然过不了 |ω| ≤ 3.0 与捕获门的模态幅值预算，属于"明知抓不住还往上冲"。
        /// </summary>
        public const double MaxTargetEnergyGain = 0.02;

        /// <summary>校验一组起摆参数。失败时 reason 写清哪一项不合法。</summary>
        public bool IsValid(out string reason)
        {
            // 泵是可选的：PumpAmplitude = 0 就是「关泵」，是合法的出厂配置。
            // （旧版把「泵幅 0」当成未初始化整组拒收，导致只想关泵的现场连其它起摆参数一起丢。）
            if (!ControlMath.IsFinite(PumpAmplitude) || PumpAmplitude < 0)
            {
                reason = "PumpAmplitude 必须是 ≥0 的有限数，单位 rad/s²（往复泵加速度幅值，不是角度）。0 = 关泵。";
                return false;
            }
            if (!ControlMath.IsFinite(TargetEnergyGain) ||
                TargetEnergyGain < MinTargetEnergyGain || TargetEnergyGain > MaxTargetEnergyGain)
            {
                reason = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "TargetEnergyGain（能量裕量 ε）必须在 [{0:F4}, {1:F2}] 内且有限：读到的值是 {2:G6}。"
                    + "E* = 2·mgl·(1+ε)，ε 太大 ⇒ 摆杆到顶还带着速度（ε=0.05 时 ω≈4 rad/s），"
                    + "既过不了 |ω| ≤ ω_switch 也过不了捕获门；ε 太小 ⇒ 永远爬不到 |ψ| ≤ θ_switch。"
                    + "出厂 -0.002（见字段注释里的推导）。",
                    MinTargetEnergyGain, MaxTargetEnergyGain, TargetEnergyGain);
                return false;
            }
            if (!ControlMath.IsFinite(Ke) || Ke <= 0)
            {
                reason = "Ke 必须是 >0 的有限数，单位 rad/s² per J。";
                return false;
            }
            if (!ControlMath.IsFinite(AMax) || AMax <= 0)
            {
                reason = "AMax 必须是 >0 的有限数，单位 rad/s²。";
                return false;
            }
            if (!ControlMath.IsFinite(KPhi) || KPhi < 0)
            {
                reason = "KPhi 必须是 ≥0 的有限数，单位 1/s²。";
                return false;
            }
            if (!ControlMath.IsFinite(KPhiDot) || KPhiDot < 0)
            {
                reason = "KPhiDot 必须是 ≥0 的有限数，单位 1/s。";
                return false;
            }
            if (!ControlMath.IsFinite(PumpFrequencyHz) || PumpFrequencyHz < 0)
            {
                reason = "PumpFrequencyHz 必须是 ≥0 的有限数，单位 Hz。";
                return false;
            }
            if (!ControlMath.IsFinite(PumpPhaseOffsetRad))
            {
                reason = "PumpPhaseOffsetRad 必须是有限数，单位 rad。";
                return false;
            }
            if (!ControlMath.IsFinite(ThetaSwitchRad) || ThetaSwitchRad <= 0)
            {
                reason = "ThetaSwitchRad 必须是 >0 的有限数，单位 rad。";
                return false;
            }
            // 捕获门限不许超过离线实测的平衡可恢复包线：门开得比能力大 = 明知会失控还进平衡。
            // 旧参数文件存的是 0.28 rad，载入 / 保存时都会被这条拒收（由 ParamStore 回落默认起摆参数）。
            if (ThetaSwitchRad > VerifiedRecoverableThetaRad)
            {
                reason = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "ThetaSwitchRad={0:F3} rad 超过离线实测的平衡可恢复包线 {1:F2} rad：ψ0 再大时摆臂会撞软限位、"
                    + "失去对摆杆的加速度输入，进平衡必然失控。请收窄到 {1:F2} rad 以内。",
                    ThetaSwitchRad, VerifiedRecoverableThetaRad);
                return false;
            }
            if (!ControlMath.IsFinite(OmegaSwitchRadPerSec) || OmegaSwitchRadPerSec <= 0)
            {
                reason = "OmegaSwitchRadPerSec 必须是 >0 的有限数，单位 rad/s。";
                return false;
            }
            if (!ControlMath.IsFinite(PhiSwitchRad) || PhiSwitchRad <= 0)
            {
                reason = "PhiSwitchRad 必须是 >0 的有限数，单位 rad。";
                return false;
            }
            // 联合判据参数：旧参数文件没有这些键，全 0 = 未配置（由控制器按标定默认值补齐），
            // 不能因此拒载整个文件。只要配了任意一项，这一组就必须完整合法 —— 半套参数会让行程预算失真。
            bool hasCaptureEnvelope = CaptureModeAmplitudeMaxRad != 0 || CaptureStrokePerModeRad != 0 ||
                                      CaptureStrokeMarginRad != 0 || CaptureAdverseRateStrokeSec != 0 ||
                                      CaptureArmRateLimitRadPerSec != 0 || CapturePendulumRateRadPerSec != 0;
            if (hasCaptureEnvelope)
            {
                if (!ControlMath.IsFinite(CaptureModeAmplitudeMaxRad) || CaptureModeAmplitudeMaxRad <= 0)
                {
                    reason = "CaptureModeAmplitudeMaxRad 必须是 >0 的有限数，单位 rad（不稳定模态幅值上限）。";
                    return false;
                }
                if (CaptureModeAmplitudeMaxRad > VerifiedMaxCaptureModeAmplitudeRad)
                {
                    reason = string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "CaptureModeAmplitudeMaxRad={0:F3} rad 超过离线实测的模态幅值拒绝上界 {1:F2} rad："
                        + "|u|=0.163 rad 的格点已实测失控，再放宽等于把失稳区放进来。请收窄到 {1:F2} rad 以内。",
                        CaptureModeAmplitudeMaxRad, VerifiedMaxCaptureModeAmplitudeRad);
                    return false;
                }
                if (!ControlMath.IsFinite(CaptureStrokePerModeRad) ||
                    CaptureStrokePerModeRad < 1.0 || CaptureStrokePerModeRad > 40.0)
                {
                    reason = "CaptureStrokePerModeRad 必须在 [1, 40] rad/rad 内且有限（离线标定值 12.3）。"
                        + "小于 1 等于不判行程，大于 40 会让判据永远不成立。";
                    return false;
                }
                if (!ControlMath.IsFinite(CaptureStrokeMarginRad) ||
                    CaptureStrokeMarginRad <= 0 || CaptureStrokeMarginRad > 0.5)
                {
                    reason = "CaptureStrokeMarginRad 必须在 (0, 0.5] rad 内且有限（默认 0.05）。"
                        + "填 0 会被运行期当作「未配置」而补回默认值，所以这里直接拒收，不做静默回落。";
                    return false;
                }
                if (!ControlMath.IsFinite(CaptureAdverseRateStrokeSec) ||
                    CaptureAdverseRateStrokeSec <= 0 || CaptureAdverseRateStrokeSec > 5.0)
                {
                    reason = "CaptureAdverseRateStrokeSec 必须在 (0, 5] rad/(rad/s) 内且有限（默认 0.5）。";
                    return false;
                }
                if (!ControlMath.IsFinite(CaptureArmRateLimitRadPerSec) ||
                    CaptureArmRateLimitRadPerSec < 0.5 || CaptureArmRateLimitRadPerSec > 20.0)
                {
                    reason = "CaptureArmRateLimitRadPerSec 必须在 [0.5, 20] rad/s 内且有限（默认 4.0）。"
                        + "小于 0.5 等于要求摆臂几乎静止，捕获门永远等不到满足。";
                    return false;
                }
                if (!ControlMath.IsFinite(CapturePendulumRateRadPerSec) ||
                    CapturePendulumRateRadPerSec < 1.0 || CapturePendulumRateRadPerSec > 60.0)
                {
                    reason = "CapturePendulumRateRadPerSec 必须在 [1, 60] rad/s 内且有限（样机默认 9.0416）。"
                        + "它等于 √(mgl/J_eq)，填错会把 ω 折算成错误的等价摆角。";
                    return false;
                }
                // 一致性：判据最严处（|u| 取上限）需要的行程必须落在默认软限位的全行程以内，
                // 否则这条判据永远不可能满足，起摆只会一路走到超时。
                double worstStroke = CaptureStrokePerModeRad * CaptureModeAmplitudeMaxRad + CaptureStrokeMarginRad;
                if (!(worstStroke > 0) || worstStroke >= 3.0)
                {
                    reason = string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "联合判据在 |u| 取上限时要求 {0:F2} rad 摆臂行程，已接近/超过软限位全行程 3.6 rad："
                        + "这样的组合永远等不到满足，起摆会直接超时。请减小 CaptureStrokePerModeRad、"
                        + "CaptureModeAmplitudeMaxRad 或 CaptureStrokeMarginRad。", worstStroke);
                    return false;
                }
            }
            if (SwitchHoldCycles <= 0)
            {
                reason = "SwitchHoldCycles 必须 >0（连续满足的拍数 N_c）。";
                return false;
            }
            if (TimeoutMs <= 0)
            {
                reason = "TimeoutMs 必须 >0，单位 ms。";
                return false;
            }
            // 起动微扰 / ω 估计窗：旧参数文件没有这些键，全 0 = 未配置（由控制器补默认），
            // 不能因此拒载整个文件。只有真配了值时才要求都是有限数。
            bool hasScheduling = OmegaWindowMs != 0 || BootstrapAccelRadPerSec2 != 0 ||
                                 BootstrapSec != 0 || EnergySoftOmegaRadPerSec != 0 ||
                                 ThetaFadeStartRad != 0;
            if (hasScheduling)
            {
                if (!ControlMath.IsFinite(OmegaWindowMs) ||
                    !ControlMath.IsFinite(BootstrapAccelRadPerSec2) ||
                    !ControlMath.IsFinite(BootstrapSec) ||
                    !ControlMath.IsFinite(EnergySoftOmegaRadPerSec) ||
                    !ControlMath.IsFinite(ThetaFadeStartRad) ||
                    !ControlMath.IsFinite(ThetaFadeEndRad) ||
                    !ControlMath.IsFinite(ThetaFadeFloor))
                {
                    reason = "起动微扰 / 相位软门 / ω 估计窗参数必须是有限数。";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        /// <summary>值拷贝一份，方便前端在改参数前留底。</summary>
        public SwingUpParams Clone()
        {
            return this;
        }

        /// <summary>
        /// 逐字段修复：只把**不合格的那一项**换成出厂默认值，合格的字段原样保留，
        /// 每一处替换都写进 report（字段名 / 读到的值 / 生效的默认值 / 原因），绝不静默回落。
        /// <para>
        /// 与 <see cref="IsValid"/> 的分工：
        /// IsValid 是「整组提交」的严格门 —— 操作者在界面上按确定时，一组不合法的值必须整组拒绝并告诉他错在哪；
        /// 本方法只在**从参数文件读回**时用 —— 参数文件里一个历史字段越界（例如旧版留下的
        /// theta_switch_rad=0.28、pump_amplitude=0）不应该把用户调好的其它字段一起丢掉。
        /// </para>
        /// </summary>
        /// <param name="resolved">修复后的参数（this 不被修改）。</param>
        /// <param name="report">逐条替换说明；无替换时为 null。</param>
        /// <returns>是否发生过替换。</returns>
        public bool TryResolveInvalidFields(out SwingUpParams resolved, out string report)
        {
            SwingUpParams p = this;
            SwingUpParams def = CreateDefault();
            System.Collections.Generic.List<string> notes = new System.Collections.Generic.List<string>();

            // ---- 能量项 ----
            if (!ControlMath.IsFinite(p.TargetEnergyGain) ||
                p.TargetEnergyGain < MinTargetEnergyGain || p.TargetEnergyGain > MaxTargetEnergyGain)
            {
                notes.Add(Replace("TargetEnergyGain", p.TargetEnergyGain, def.TargetEnergyGain,
                    string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "必须在 [{0:F4}, {1:F2}] 内（ε 太大抓不住、太小爬不到）", MinTargetEnergyGain, MaxTargetEnergyGain)));
                p.TargetEnergyGain = def.TargetEnergyGain;
            }
            if (!ControlMath.IsFinite(p.Ke) || p.Ke <= 0)
            {
                notes.Add(Replace("Ke", p.Ke, def.Ke, "必须是 >0 的有限数 [rad/s² per J]"));
                p.Ke = def.Ke;
            }
            if (!ControlMath.IsFinite(p.AMax) || p.AMax <= 0)
            {
                notes.Add(Replace("AMax", p.AMax, def.AMax, "必须是 >0 的有限数 [rad/s²]"));
                p.AMax = def.AMax;
            }
            if (!ControlMath.IsFinite(p.KPhi) || p.KPhi < 0)
            {
                notes.Add(Replace("KPhi", p.KPhi, def.KPhi, "必须是 ≥0 的有限数 [1/s²]"));
                p.KPhi = def.KPhi;
            }
            if (!ControlMath.IsFinite(p.KPhiDot) || p.KPhiDot < 0)
            {
                notes.Add(Replace("KPhiDot", p.KPhiDot, def.KPhiDot, "必须是 ≥0 的有限数 [1/s]"));
                p.KPhiDot = def.KPhiDot;
            }
            if (!ControlMath.IsFinite(p.PumpAmplitude) || p.PumpAmplitude < 0)
            {
                notes.Add(Replace("PumpAmplitude", p.PumpAmplitude, def.PumpAmplitude, "必须是 ≥0 的有限数 [rad/s²]，0 = 关泵"));
                p.PumpAmplitude = def.PumpAmplitude;
            }
            if (!ControlMath.IsFinite(p.PumpFrequencyHz) || p.PumpFrequencyHz < 0)
            {
                notes.Add(Replace("PumpFrequencyHz", p.PumpFrequencyHz, def.PumpFrequencyHz, "必须是 ≥0 的有限数 [Hz]"));
                p.PumpFrequencyHz = def.PumpFrequencyHz;
            }
            if (!ControlMath.IsFinite(p.PumpPhaseOffsetRad))
            {
                notes.Add(Replace("PumpPhaseOffsetRad", p.PumpPhaseOffsetRad, def.PumpPhaseOffsetRad, "必须是有限数 [rad]"));
                p.PumpPhaseOffsetRad = def.PumpPhaseOffsetRad;
            }

            // ---- 切换判据 ----
            if (!ControlMath.IsFinite(p.ThetaSwitchRad) || p.ThetaSwitchRad <= 0)
            {
                notes.Add(Replace("ThetaSwitchRad", p.ThetaSwitchRad, def.ThetaSwitchRad, "必须是 >0 的有限数 [rad]"));
                p.ThetaSwitchRad = def.ThetaSwitchRad;
            }
            else if (p.ThetaSwitchRad > VerifiedRecoverableThetaRad)
            {
                notes.Add(Replace("ThetaSwitchRad", p.ThetaSwitchRad, def.ThetaSwitchRad, string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "超过离线实测的平衡可恢复包线 {0:F2} rad，门开得比能力大 = 明知会失控还进平衡",
                    VerifiedRecoverableThetaRad)));
                p.ThetaSwitchRad = def.ThetaSwitchRad;
            }
            if (!ControlMath.IsFinite(p.OmegaSwitchRadPerSec) || p.OmegaSwitchRadPerSec <= 0)
            {
                notes.Add(Replace("OmegaSwitchRadPerSec", p.OmegaSwitchRadPerSec, def.OmegaSwitchRadPerSec, "必须是 >0 的有限数 [rad/s]"));
                p.OmegaSwitchRadPerSec = def.OmegaSwitchRadPerSec;
            }
            if (!ControlMath.IsFinite(p.PhiSwitchRad) || p.PhiSwitchRad <= 0)
            {
                notes.Add(Replace("PhiSwitchRad", p.PhiSwitchRad, def.PhiSwitchRad, "必须是 >0 的有限数 [rad]"));
                p.PhiSwitchRad = def.PhiSwitchRad;
            }

            // ---- 捕获门联合判据：旧文件缺键 = 0 = 未配置，不算错误；配了但越界才修 ----
            bool captureConfigured = p.CaptureModeAmplitudeMaxRad != 0 || p.CaptureStrokePerModeRad != 0 ||
                                     p.CaptureStrokeMarginRad != 0 || p.CaptureAdverseRateStrokeSec != 0 ||
                                     p.CaptureArmRateLimitRadPerSec != 0 || p.CapturePendulumRateRadPerSec != 0;
            if (captureConfigured)
            {
                if (!ControlMath.IsFinite(p.CaptureModeAmplitudeMaxRad) || p.CaptureModeAmplitudeMaxRad <= 0 ||
                    p.CaptureModeAmplitudeMaxRad > VerifiedMaxCaptureModeAmplitudeRad)
                {
                    notes.Add(Replace("CaptureModeAmplitudeMaxRad", p.CaptureModeAmplitudeMaxRad, def.CaptureModeAmplitudeMaxRad,
                        "必须在 (0, 0.20] rad 内（|u|=0.163 已实测失控）"));
                    p.CaptureModeAmplitudeMaxRad = def.CaptureModeAmplitudeMaxRad;
                }
                if (!ControlMath.IsFinite(p.CaptureStrokePerModeRad) ||
                    p.CaptureStrokePerModeRad < 1.0 || p.CaptureStrokePerModeRad > 40.0)
                {
                    notes.Add(Replace("CaptureStrokePerModeRad", p.CaptureStrokePerModeRad, def.CaptureStrokePerModeRad,
                        "必须在 [1, 40] rad/rad 内"));
                    p.CaptureStrokePerModeRad = def.CaptureStrokePerModeRad;
                }
                if (!ControlMath.IsFinite(p.CaptureStrokeMarginRad) ||
                    p.CaptureStrokeMarginRad <= 0 || p.CaptureStrokeMarginRad > 0.5)
                {
                    notes.Add(Replace("CaptureStrokeMarginRad", p.CaptureStrokeMarginRad, def.CaptureStrokeMarginRad,
                        "必须在 (0, 0.5] rad 内"));
                    p.CaptureStrokeMarginRad = def.CaptureStrokeMarginRad;
                }
                if (!ControlMath.IsFinite(p.CaptureAdverseRateStrokeSec) ||
                    p.CaptureAdverseRateStrokeSec <= 0 || p.CaptureAdverseRateStrokeSec > 5.0)
                {
                    notes.Add(Replace("CaptureAdverseRateStrokeSec", p.CaptureAdverseRateStrokeSec, def.CaptureAdverseRateStrokeSec,
                        "必须在 (0, 5] rad/(rad/s) 内"));
                    p.CaptureAdverseRateStrokeSec = def.CaptureAdverseRateStrokeSec;
                }
                if (!ControlMath.IsFinite(p.CaptureArmRateLimitRadPerSec) ||
                    p.CaptureArmRateLimitRadPerSec < 0.5 || p.CaptureArmRateLimitRadPerSec > 20.0)
                {
                    notes.Add(Replace("CaptureArmRateLimitRadPerSec", p.CaptureArmRateLimitRadPerSec, def.CaptureArmRateLimitRadPerSec,
                        "必须在 [0.5, 20] rad/s 内"));
                    p.CaptureArmRateLimitRadPerSec = def.CaptureArmRateLimitRadPerSec;
                }
                if (!ControlMath.IsFinite(p.CapturePendulumRateRadPerSec) ||
                    p.CapturePendulumRateRadPerSec < 1.0 || p.CapturePendulumRateRadPerSec > 60.0)
                {
                    notes.Add(Replace("CapturePendulumRateRadPerSec", p.CapturePendulumRateRadPerSec, def.CapturePendulumRateRadPerSec,
                        "必须在 [1, 60] rad/s 内（= √(mgl/J_eq)）"));
                    p.CapturePendulumRateRadPerSec = def.CapturePendulumRateRadPerSec;
                }
            }

            if (p.SwitchHoldCycles <= 0)
            {
                notes.Add(Replace("SwitchHoldCycles", p.SwitchHoldCycles, def.SwitchHoldCycles, "必须 >0 拍"));
                p.SwitchHoldCycles = def.SwitchHoldCycles;
            }
            if (p.TimeoutMs <= 0)
            {
                notes.Add(Replace("TimeoutMs", p.TimeoutMs, def.TimeoutMs, "必须 >0 ms"));
                p.TimeoutMs = def.TimeoutMs;
            }

            // ---- 起动微扰 / 相位软门 / ω 估计窗：0 = 未配置（由控制器补默认），非零就必须有限 ----
            if (!ControlMath.IsFinite(p.OmegaWindowMs) || p.OmegaWindowMs < 0)
            {
                notes.Add(Replace("OmegaWindowMs", p.OmegaWindowMs, def.OmegaWindowMs, "必须是 ≥0 的有限数 [ms]"));
                p.OmegaWindowMs = def.OmegaWindowMs;
            }
            if (!ControlMath.IsFinite(p.BootstrapAccelRadPerSec2) || p.BootstrapAccelRadPerSec2 < 0)
            {
                notes.Add(Replace("BootstrapAccelRadPerSec2", p.BootstrapAccelRadPerSec2, def.BootstrapAccelRadPerSec2,
                    "必须是 ≥0 的有限数 [rad/s²]"));
                p.BootstrapAccelRadPerSec2 = def.BootstrapAccelRadPerSec2;
            }
            if (!ControlMath.IsFinite(p.BootstrapSec) || p.BootstrapSec < 0)
            {
                notes.Add(Replace("BootstrapSec", p.BootstrapSec, def.BootstrapSec, "必须是 ≥0 的有限数 [s]"));
                p.BootstrapSec = def.BootstrapSec;
            }
            if (!ControlMath.IsFinite(p.EnergySoftOmegaRadPerSec) || p.EnergySoftOmegaRadPerSec <= 0)
            {
                notes.Add(Replace("EnergySoftOmegaRadPerSec", p.EnergySoftOmegaRadPerSec, def.EnergySoftOmegaRadPerSec,
                    "必须是 >0 的有限数 [rad/s]"));
                p.EnergySoftOmegaRadPerSec = def.EnergySoftOmegaRadPerSec;
            }
            if (!ControlMath.IsFinite(p.ThetaFadeStartRad) || !ControlMath.IsFinite(p.ThetaFadeEndRad) ||
                !ControlMath.IsFinite(p.ThetaFadeFloor) ||
                p.ThetaFadeStartRad < 0 || p.ThetaFadeEndRad < 0 ||
                p.ThetaFadeFloor < 0 || p.ThetaFadeFloor > 1)
            {
                notes.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "近直立淡出组（ThetaFadeStartRad={0} / ThetaFadeEndRad={1} / ThetaFadeFloor={2}）→ 默认 {3}/{4}/{5}（角度需 ≥0，下限需在 [0,1]）",
                    Describe(p.ThetaFadeStartRad), Describe(p.ThetaFadeEndRad), Describe(p.ThetaFadeFloor),
                    Describe(def.ThetaFadeStartRad), Describe(def.ThetaFadeEndRad), Describe(def.ThetaFadeFloor)));
                p.ThetaFadeStartRad = def.ThetaFadeStartRad;
                p.ThetaFadeEndRad = def.ThetaFadeEndRad;
                p.ThetaFadeFloor = def.ThetaFadeFloor;
            }

            resolved = p;
            report = notes.Count == 0 ? null : string.Join("；", notes.ToArray());
            return notes.Count > 0;
        }

        /// <summary>一条替换说明：字段=旧值 → 默认值（原因）。</summary>
        private static string Replace(string name, double value, double fallback, string rule)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}={1} → {2}（{3}）", name, Describe(value), Describe(fallback), rule);
        }

        private static string Replace(string name, int value, int fallback, string rule)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0}={1} → {2}（{3}）", name, value, fallback, rule);
        }

        /// <summary>数值可读化：NaN / Infinity 直接写出来，别显示成 "-2147483648" 之类。</summary>
        private static string Describe(double value)
        {
            if (double.IsNaN(value)) return "NaN";
            if (double.IsPositiveInfinity(value)) return "+Inf";
            if (double.IsNegativeInfinity(value)) return "-Inf";
            return value.ToString("G6", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>起手值，照控制层契约 §4.3 的增益量级表。</summary>
        public static SwingUpParams CreateDefault()
        {
            SwingUpParams p = new SwingUpParams();
            // ε 必须略负且极小：E* = 2mgl(1+ε) 要落在 [1.9950, 2.0) 这条"可交接能量带"里
            // （推导见字段注释）。旧默认 +0.05 让摆杆以 4 rad/s 掠过顶端，切换判据在数学上永远不成立。
            p.TargetEnergyGain = -0.002;
            // Ke 必须让 u_E = Ke·ΔE 在整个爬升区间都顶到 AMax：Ke=60 时饱和点是 ΔE > AMax/Ke = 0.67 J
            // （E < 1.33 J）—— 大半程用满权限，接近目标时按 ΔE 线性收小。
            // 台架实测（2026-11-16，同一摆杆、同一 ε=-0.002、210 s）：
            //   Ke=30/AMax=20（u_E=20）⇒ E 峰 1.364 J（68%）、离直立最近 74.4°，稳定但上不去；
            //   Ke=60/AMax=40（u_E=40）⇒ E 峰 2.163 J（108%）、离直立最近 27.2°，能到顶附近。
            // 旧值 1.0 让 u_E 上限只有 2.1 rad/s²，能量注入率被凭空砍掉一个量级。
            p.Ke = 60.0;
            // 摆臂加速度权限。必须与平衡律一致量级：平衡律 PidGains.AccMax 默认 60 rad/s²。
            // 20 实测只能爬到 68% E*（见上），40 才够；台架 40 rad/s² 连续跑 240 s 无 0x8403、
            // 无跟随误差报警，且仍低于平衡律的 60。
            p.AMax = 40.0;
            p.KPhi = 3.0;
            p.KPhiDot = 0.8;
            // 回中项最多占 20% 的加速度预算，剩下 80% 留给能量注入（理由见字段注释）。
            p.CenterAuthRatio = 0.20;
            // 泵默认关：修正后的闭环能量项自己找相位，开环正弦只会跟它抢拍。
            // 需要时在界面上把泵幅打开做对照实验，日志会如实打本拍实际施加量。
            p.PumpAmplitude = 0.0;
            p.PumpFrequencyHz = 1.4390;
            p.PumpPhaseOffsetRad = 0.0;
            p.ThetaSwitchRad = 0.10;
            p.OmegaSwitchRadPerSec = 3.0;
            p.PhiSwitchRad = 0.6;
            p.CaptureModeAmplitudeMaxRad = 0.16;
            p.CaptureStrokePerModeRad = 12.3;
            p.CaptureStrokeMarginRad = 0.05;
            p.CaptureAdverseRateStrokeSec = 0.5;
            p.CaptureArmRateLimitRadPerSec = 4.0;
            p.CapturePendulumRateRadPerSec = 9.0416;
            p.SwitchHoldCycles = 60;
            // 起摆截止。旧默认 30 s 是按「权限充足、一两个来回就上去」的想象给的，台架实测不成立：
            // 本机耦合弱，从静止爬到捕获窗要 150 s 量级（147 s 才到 E=1.86 J），30 s 必然误判失败。
            // 180 s 留一倍余量；它只决定「多久算失败」，到点进 Fault(SwingUpTimeout) 后摆臂照常受软限位与
            // 摆动看门狗管，不会因为超时长就变成危险动作。无头模式的运动看门狗 300 s 仍在它之后兜底。
            p.TimeoutMs = 180000;
            p.BootstrapAccelRadPerSec2 = 5.0;
            p.BootstrapSec = 0.25;
            p.EnergySoftOmegaRadPerSec = 0.10;
            p.OmegaWindowMs = 40.0;
            p.ThetaFadeStartRad = 1.00;
            p.ThetaFadeEndRad = 0.45;
            p.ThetaFadeFloor = 0.15;
            return p;
        }
    }
}
