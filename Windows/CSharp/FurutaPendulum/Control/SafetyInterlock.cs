using System;
using System.Globalization;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 安全联锁阈值。收窄随时可以，放宽要打日志留痕。
    /// </summary>
    public struct SafetyLimits
    {
        /// <summary>双缓冲代号。SetSafetyLimits 时自增，周期线程在拍首顶换。</summary>
        public uint Generation;

        /// <summary>S1 硬限：|wrapPi(θ-π)| 超过它立即停。默认 1.05 rad ≈ 60°。</summary>
        public double ThetaTripRad;

        /// <summary>S13 软限：平衡中偏离直立超过它连续一定拍数判平衡丢失。默认 0.40 rad。</summary>
        public double ThetaLostRad;

        /// <summary>S2 跟随误差上限 |φ_target - φ| [rad]。默认 0.25。</summary>
        public double PhiErrMaxRad;

        /// <summary>
        /// 关节软限位 [rad]。绝对角（起始位置 ≡ 坐标 0，不随锁存角变）。默认 **-5.5 rad（-315°）**。
        /// <para>
        /// 设备本身没有硬限位，唯一限位就是这里由用户采集 / 输入的软限位；默认值只是首次使用前的占位，
        /// 现场应按实际需要重新采集左右限位。软限位在控制环内做越界拒绝（Clamp / 跳闸）。
        /// </para>
        /// </summary>
        public double PhiMinRad;

        /// <summary>关节软限位 [rad]。绝对角。默认 **+5.5 rad（+315°）**，说明见 <see cref="PhiMinRad"/>。</summary>
        public double PhiMaxRad;

        /// <summary>
        /// 软限位单侧行程的输入合理性上界 [rad] = 3π（单侧 1.5 转）。
        /// 这是防止参数误填一个量级的内部检查，不是设备能力，也不是可「恢复默认」的行程数字。
        /// <para>
        /// 依据：编码器读数是多圈累加的；参数误填或清零前累加过多圈时 φ_min / φ_max 会被写成
        /// ±62.83 rad（±3600° = ±10 圈），区间宽到等于没有限位。单侧行程超过这条上界一律判为
        /// 「明显不合理的超宽值」拒收。
        /// </para>
        /// <para>
        /// 只拦超宽值，<b>不</b>把行程收紧到默认值 —— 实际软限位由用户按需要采集。
        /// </para>
        /// </summary>
        public const double MaxReasonableArmTravelRad = 3.0 * Math.PI;

        /// <summary>
        /// 摆臂-摆杆耦合比 r/l 的合理上界（无量纲）。依据：r 是臂轴到摆轴的距离、l 是摆杆重心距，
        /// 摆杆挂在摆臂上，几何上 r 不可能远大于 l；超过 1.5 只能是参数填错（例如把毫米当米）。
        /// </summary>
        public const double MaxReasonableRadiusRatio = 1.5;

        /// <summary>关节单侧行程 [rad] = max(|φ_min|, |φ_max|)。合法性判定与告警文案共用这一个口径。</summary>
        public static double ArmTravelRad(double phiMinRad, double phiMaxRad)
        {
            return Math.Max(Math.Abs(phiMinRad), Math.Abs(phiMaxRad));
        }

        /// <summary>关节单侧行程是否超过 <see cref="MaxReasonableArmTravelRad"/>（= 明显不合理的超宽值）。</summary>
        public static bool ArmTravelExceedsReasonableLimit(double phiMinRad, double phiMaxRad)
        {
            return ArmTravelRad(phiMinRad, phiMaxRad) > MaxReasonableArmTravelRad;
        }

        /// <summary>
        /// 摆臂最大角速度 [rad/s]，输出 slew 的基准。默认 20.0。
        /// <para>
        /// 怎么定出来的（不是拍的）：起摆要在一个泵动半周期内把摆臂从一端扫到另一端，否则那半个周期白跑。
        /// 摆杆固有频率 f ≈ 1.44 Hz ⇒ 半周期 T/2 ≈ 0.347 s；正弦往复的峰值角速度
        /// <code>v_peak = A · 2πf</code>（A = 半行程）。按 A = 1.8 rad（±103°，旧默认）算
        /// v_peak ≈ 16.3 rad/s —— **旧默认 12 rad/s 连 ±103° 的正弦扫程都跑不满**，
        /// 这正是台架实测量到的「摆臂峰值只有 4.9~9.6 rad/s、甩不起来」的直接约束之一。
        /// 取 20 rad/s（对 A=1.8 rad 留 23% 余量）。A 再大就要按同式重算：
        /// A=3.0 rad ⇒ 27.1 rad/s，A=5.5 rad ⇒ 49.7 rad/s（这一档明显超出本机构能力，
        /// 起摆的真实幅值不会到那里 —— 台架实测一次泵动的 φ 峰峰只有 0.85 rad）。
        /// 上机必须对照驱动器速度限幅（0x6080）确认，不能只改这里。
        /// </para>
        /// </summary>
        public double OmegaArmMaxRadPerSec;

        /// <summary>
        /// 摆杆绕转轴等效转动惯量 [kg·m²]，只用于起摆的能量估计。
        /// <para>
        /// 能量法对**整体尺度**不敏感（E 与 E* 同乘一个系数，Δ 同步缩放，被 Ke 吸收），但对
        /// **J_eq 与 Mgl 的比值**极其敏感：比值决定等效摆长与固有角频率，
        /// 即 ω_n = √(mgl/J_eq)。出厂值按「等效点质量 m 落在重心距 l 处」给：
        /// J_eq = m·l²，mgl = m·g·l ⇒ ω_n² = g/l。
        /// </para>
        /// 默认 l = 0.12 m（台架实测自由摆动 f_n = 1.422 Hz ⇒ l = g/(2πf_n)² ≈ 0.123 m），
        /// 故 J_eq = Mgl/ω_n² = 1.0/81.75 = 0.0122324 kg·m²。换摆杆必须按 J_eq = m·l²、mgl = m·g·l 同步给。
        /// </summary>
        public double JEq;

        /// <summary>
        /// 摆杆重力矩系数 m·g·l [N·m]，起摆能量估计与目标能量 E* = 2·mgl·(1+ε) 都用它。
        /// <para>
        /// 默认 1.0 N·m 对应等效点质量 m ≈ 0.85 kg @ l = 0.12 m（1.0 / (9.81 × 0.12)）。
        /// 这个质量是**能量尺度约定**，不是称出来的：能量法对整体尺度不敏感，改质量时按
        /// J_eq = m·l² 与 Mgl = m·g·l 成对缩放，ω_n 与整组行为不变。
        /// </para>
        /// </summary>
        public double Mgl;

        /// <summary>
        /// 摆臂轴到摆杆轴的距离 r 与等效摆长 l 的比值（无量纲，r/l）。**0 = 未标定**。
        /// <para>
        /// 能量法本身不读它（φ̈ = −u_E·sign(θ̇·cosθ) 与 r 无关），但**能量注入的绝对量级**正比于
        /// m·l·r：每周期注入 ΔE = 4·(m·l·r)·u_E·G(θ)，G(θ) 在 θ=90° 处约等于 1。所以
        /// 「起摆爬到某个幅值就上不去」到底是权限不够还是摩擦吃掉，只有知道 r/l 才能算清：
        /// 注入率与 u_E 成正比、与 r/l 成正比，而损耗与幅值成正比，两者相等就是极限环幅值。
        /// </para>
        /// <para>
        /// 取值来源只有两种，日志里如实打印，不许用默认值冒充实测：
        /// ① 机构实测 —— 量出臂轴到摆轴的距离 r，再除以等效摆长 l = g/ω_n²（由自由摆动频率辨识）；
        /// ② 默认未标定 —— 本字段 0，日志打印「r/l 未标定」，起摆仍可跑，但注入量级无法预测。
        /// 几何上 r 必须小于 l 的量级（摆杆挂在臂上，r 是臂的半径，l 是摆杆重心距），
        /// 因此 0 &lt; r/l ≤ 1.5 之外的值一律按「明显不合理」拒收。
        /// </para>
        /// </summary>
        public double RadiusRatio;

        /// <summary>校验一组安全阈值。失败时 reason 写清哪一项不合法。</summary>
        public bool IsValid(out string reason)
        {
            if (!ControlMath.IsFinite(ThetaTripRad) || ThetaTripRad <= 0)
            {
                reason = "ThetaTripRad 必须是 >0 的有限数，单位 rad。";
                return false;
            }
            if (!ControlMath.IsFinite(ThetaLostRad) || ThetaLostRad <= 0)
            {
                reason = "ThetaLostRad 必须是 >0 的有限数，单位 rad。";
                return false;
            }
            if (ThetaLostRad > ThetaTripRad)
            {
                reason = "ThetaLostRad 不能大于 ThetaTripRad（软限先于硬限触发才有意义）。";
                return false;
            }
            if (!ControlMath.IsFinite(PhiErrMaxRad) || PhiErrMaxRad <= 0)
            {
                reason = "PhiErrMaxRad 必须是 >0 的有限数，单位 rad。";
                return false;
            }
            if (!ControlMath.IsFinite(PhiMinRad) || !ControlMath.IsFinite(PhiMaxRad) || !(PhiMinRad < PhiMaxRad))
            {
                reason = "PhiMinRad 必须小于 PhiMaxRad，且两者都是有限数，单位 rad。";
                return false;
            }
            // 输入合理性：旧判据只看 min < max，±62.83 rad（±10 圈）会一路合法通过，限位形同不存在。
            // 这里只拒明显不合理的超宽值，判据与上界见 MaxReasonableArmTravelRad。
            if (ArmTravelExceedsReasonableLimit(PhiMinRad, PhiMaxRad))
            {
                double travelRad = ArmTravelRad(PhiMinRad, PhiMaxRad);
                double radToDeg = 180.0 / Math.PI;
                reason = string.Format(CultureInfo.InvariantCulture,
                    "软限位超出输入合理性范围：φ∈[{0:F6},{1:F6}] rad（[{2:F1},{3:F1}]°），单侧行程 {4:F6} rad（{5:F1}°）。" +
                    "判据：单侧行程不得超过 {6:F6} rad（{7:F0}°，输入合理性上界）；" +
                    "超过这条上界必然是编码器多圈累加或参数误填，请重新采集左右软限位。",
                    PhiMinRad, PhiMaxRad,
                    PhiMinRad * radToDeg, PhiMaxRad * radToDeg,
                    travelRad, travelRad * radToDeg,
                    MaxReasonableArmTravelRad, MaxReasonableArmTravelRad * radToDeg);
                return false;
            }
            if (!ControlMath.IsFinite(OmegaArmMaxRadPerSec) || OmegaArmMaxRadPerSec <= 0)
            {
                reason = "OmegaArmMaxRadPerSec 必须是 >0 的有限数，单位 rad/s。";
                return false;
            }
            if (!ControlMath.IsFinite(JEq) || JEq <= 0)
            {
                reason = "JEq 必须是 >0 的有限数，单位 kg·m²（起摆能量估计用）。";
                return false;
            }
            if (!ControlMath.IsFinite(Mgl) || Mgl <= 0)
            {
                reason = "Mgl 必须是 >0 的有限数，单位 N·m（起摆能量估计用）。";
                return false;
            }
            // 耦合比 r/l：0 = 未标定（合法，日志会如实打「未标定」）；配了就必须是物理上说得通的正数。
            // 上界 1.5 的依据：r 是臂轴到摆轴的距离、l 是摆杆重心距，摆杆挂在臂上，r 大于 l 就不成立。
            if (!ControlMath.IsFinite(RadiusRatio) || RadiusRatio < 0 || RadiusRatio > MaxReasonableRadiusRatio)
            {
                reason = string.Format(CultureInfo.InvariantCulture,
                    "摆臂-摆杆耦合比 r/l 必须在 [0,{0:F2}] 内且有限（0 = 未标定）：读到的值是 {1}。"
                    + "r 是臂轴到摆轴的距离、l 是摆杆重心距，摆杆挂在臂上时 r 不可能远大于 l。",
                    MaxReasonableRadiusRatio, RadiusRatio);
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>值拷贝一份，方便前端在改参数前留底。</summary>
        public SafetyLimits Clone()
        {
            return this;
        }

        /// <summary>起手值，照控制层契约 §2.3 与 §4.3。</summary>
        public static SafetyLimits CreateDefault()
        {
            SafetyLimits s = new SafetyLimits();
            s.ThetaTripRad = 1.05;
            s.ThetaLostRad = 0.40;
            s.PhiErrMaxRad = 0.25;
            s.PhiMinRad = -5.5;
            s.PhiMaxRad = 5.5;
            s.OmegaArmMaxRadPerSec = 20.0;
            // 能量法两件套必须成对给：比值决定 ω_n，单项改一个 = 把能量尺度算错。
            // 旧默认 1.0/1.0 隐含 ω_n = 1 rad/s（等效摆长 9.81 m），与台架实测 1.422 Hz（ω_n = 8.93 rad/s）
            // 差 8.9 倍：目标能量 2·mgl 会在摆杆只有 ω ≈ 2 rad/s 时被判"已到顶"，能量泵随即反向抽能，
            // 起摆永远上不去。默认按 l = 0.12 m（实测等效摆长）、Mgl = 1.0 N·m（等效质量 ≈0.85 kg）给。
            s.JEq = 0.0122324159;
            s.Mgl = 1.0;
            // 耦合比 r/l 出厂**不猜**：台架上从没标定过（历史拟合值 0.015~0.021 与几何估计 ~0.4 差 20 倍，
            // 那个矛盾本身说明拟合被臂加速度的量化噪声污染了）。0 = 未标定，起摆照跑，
            // 日志打印「r/l 未标定」，等机构实测后由参数文件 limits.radius_ratio 填进来。
            s.RadiusRatio = 0.0;
            return s;
        }
    }

    /// <summary>
    /// 一拍联锁所需的事实。全是标量，由周期线程填好再交给 SafetyInterlock，判据不散落在控制律里。
    /// </summary>
    internal struct SafetyInputs
    {
        public EngineState State;
        public double ThetaFromUprightRad;
        public double OmegaRadPerSec;
        public double PhiRad;
        public double PhiTargetRad;
        /// <summary>起始位置（home），坐标定义下恒为 0（使能自动归零）。只随帧带出，联锁判据不使用。</summary>
        public double PhiHomeRad;
        public ushort StatusWord;
        public ushort ErrorCode;

        /// <summary>0x6061 运行模式状态。必须 == 8（CSP），不是就按使能/模式丢失处理，不降级 PP/PV。</summary>
        public sbyte ModesDisplay;

        // 全局 WKC（expected/actual）照实进 Telemetry / Diagnostics / FaultInfo，但不进联锁判据：
        // S5 只看自有两台是否还在响应，旁观从站掉 WKC 不触发 Fault。
        /// <summary>
        /// 自有两台（GCAN + 摆臂步进）本拍是否还在响应。S5 只看这一条：
        /// 旁观从站掉 WKC 是诊断事件，不触发 Fault（总线共享，别人的设备波动不该让倒立摆停机）。
        /// </summary>
        public bool OwnedSlavesResponding;

        /// <summary>自有两台本拍是否都在 OP。S7 只看这一条，旁观从站掉出 OP 不触发 Fault。</summary>
        public bool OwnedSlavesInOp;

        public uint PdoFrameLossConsecutive;
        public bool TelemetryWriteStalled;

        /// <summary>S11 证据一：0x6041 状态字侧的急停/STO 证据（掉 Quick Stop Active，或自称使能却把 bit5 拉低）。</summary>
        public bool EStopInputActive;

        /// <summary>
        /// S11 证据二：0x60FD bit23 急停输入（EC1 的 17B TxPDO 才拿得到）。
        /// 状态字判不了"驱动已去使能时急停仍闭合"，这条补那个盲区。
        /// ⚠ 该链路响应 ≥10 ms（输入脉宽 >10 ms + 0x2703 滤波 1000µs），只能当 10 ms 级保护，
        /// 不能当 1 ms 级保护用；真正的硬线保护不经过驱动器。
        /// </summary>
        public bool ArmEStopInputActive;

        public bool CallbackFault;
        public bool EnableSequenceActive;

        /// <summary>
        /// 受控停 QuickStop 路径进行中（0x0002 斜坡 / 0x0000 收尾未走完）。
        /// 这段窗口里驱动**被故意**带离 Operation Enabled（进 QuickStopActive）、目标=实际、运动质量
        /// 判据失去意义，所以 S1/S2/S3/S12/S13 这些"保运动"联锁暂停；S4/S5/S6/S9/S10/S11 照判。
        /// </summary>
        public bool ControlledStopActive;

        /// <summary>
        /// 我们自己送过 QuickStop 且驱动可能还挂着 QuickStopActive（受控停进行中 + 收尾后短暂余量）。
        /// 只用于 S11 状态字证据的让位——自己命令出来的 QuickStopActive 与急停/STO 同形，不能当急停证据；
        /// 0x60FD bit23 数字输入证据不受它影响。S4 的判据域也不受它影响（收尾余量里不判驱动报错，
        /// 保住"停完就是 Stopped"的既有落位）。
        /// </summary>
        public bool OwnQuickStopRecent;

        public double SwingUpElapsedSec;
        public double SwingUpTimeoutSec;
    }

    /// <summary>
    /// 安全联锁。命中即锁存 Fault，由 PendulumEngine 负责把 0x6040 清零。
    /// 每条联锁有自己的 arming 状态域：不在域里就不判。
    /// 例：S1 是"偏离直立超过 θ_trip"，摆杆自然下垂时偏离就是 π，如果在 Enabled/Stopped 也判，
    /// 第一拍就误跳。所以 S1/S13 只在 Balancing 判，S2/S3/S4/S7 只在驱动在跑的那几态判。
    /// <para>
    /// 这里**只判"驱动器 / 总线真的坏了"**（状态字、0x603F、WKC、帧、急停输入），
    /// 不判"运动学上应该怎样"——例如"摆臂动了摆杆也该动"这类推断在非平衡态必然假阳性：
    /// 手动点动摆臂时摆杆自然下垂不动本来就是正常现象。过程映像是否新鲜由 BusSession 的
    /// IsLost / PdoInputStale 负责（陈旧帧根本进不到控制律），不在这里重复判。
    /// </para>
    /// </summary>
    internal sealed class SafetyInterlock
    {
        // 拍数阈值照契约 §2.3：S2/S5 连续 200 拍，S13 连续 300 拍。
        private const int FollowingErrorTripCycles = 200;
        private const int WkcMismatchTripCycles = 200;
        private const int BalanceLostTripCycles = 300;

        // S6 的阈值契约没给具体数，这里定 20 帧连续丢才判，避免单帧抖动误跳。
        private const uint PdoFrameLossTripConsecutive = 20;

        private int _followingErrorCycles;
        private int _wkcMismatchCycles;
        private int _balanceLostCycles;

        /// <summary>清空所有累计计数。使能、起摆、急停、断开时调用。</summary>
        public void ResetCounters()
        {
            _followingErrorCycles = 0;
            _wkcMismatchCycles = 0;
            _balanceLostCycles = 0;
        }

        /// <summary>
        /// 逐条判一拍。返回 true = 有联锁命中，code 里给故障码。
        /// 命中后由调用方锁存 Fault，这里只管判，不管动作。
        /// </summary>
        public bool Evaluate(in SafetyInputs input, SafetyLimits limits, out FaultCode code)
        {
            code = FaultCode.None;
            EngineState state = input.State;
            // driving = 正在驱动摆臂的那几态。受控停（QuickStop 路径）进行中时驱动被故意带离
            // Operation Enabled、目标钉实际，"保运动"的判据失效，driving / balancing 一并收起。
            bool driving = (state == EngineState.Enabled ||
                            state == EngineState.Swinging ||
                            state == EngineState.Balancing) && !input.ControlledStopActive;
            bool balancing = state == EngineState.Balancing && !input.ControlledStopActive;

            // S1 摆杆硬限：平衡中偏离直立超过 θ_trip 立即停。
            if (balancing && Math.Abs(input.ThetaFromUprightRad) > limits.ThetaTripRad)
            {
                code = FaultCode.ThetaOverrun;
                return true;
            }

            // S2 跟随误差：|φ_target - φ| 超限连续 200 拍。
            if (driving)
            {
                double err = Math.Abs(input.PhiTargetRad - input.PhiRad);
                if (ControlMath.IsFinite(err) && err > limits.PhiErrMaxRad) _followingErrorCycles++;
                else _followingErrorCycles = 0;
                if (_followingErrorCycles >= FollowingErrorTripCycles)
                {
                    code = FaultCode.FollowingError;
                    return true;
                }
            }
            else
            {
                _followingErrorCycles = 0;
            }

            // S3 使能/模式丢失：状态字不再 Operation Enabled，或 0x6061 回读不是 CSP（8）。
            // 后半条是 EC1 适配加的（04 §5E-6）：进 OP 后模式掉了就停 PLC、目标钉实际、日志报差异，
            // 绝不降级成 PP/PV 凑合跑摆臂。0x6060 每周期都写 8，回读对不上就是驱动器真没在 CSP。
            if (driving && (!CiA402.IsOperationEnabled(input.StatusWord) ||
                            input.ModesDisplay != CiA402.ModeCsp))
            {
                code = FaultCode.EnableLost;
                return true;
            }

            // S4 驱动报错：0x603F != 0。使能序列里也算——那时候驱动报错只会被 0x80 掩掉，不会进 Fault。
            // 开环丢步的唯一线索 0x8401「位置超差」（不可清除）也走这条：EC1 没有 0x6065 跟随误差阈值，
            // 失步保护只能靠它 + 主站侧自算偏差，命中即报 DriveFault 并保留 0x603F 原值进诊断。
            if ((driving || input.EnableSequenceActive || input.ControlledStopActive) && input.ErrorCode != 0)
            {
                code = FaultCode.DriveFault;
                return true;
            }

            // S5 自有从站（GCAN + 摆臂）掉 WKC 连续 200 拍。
            // WKC 口径一个字没改：expected 配置期固定不动，actual 如实读，禁止任何下调 / 扣除 / 加回。
            // 变的只是安全动作的**范围** —— 只看自有两台是否还在响应；旁观从站掉 WKC 是诊断事件 +
            // 遥测如实显示 + 日志报警，不触发 Fault（总线共享，别人的设备波动不该让倒立摆停机）。
            if (!input.OwnedSlavesResponding) _wkcMismatchCycles++;
            else _wkcMismatchCycles = 0;
            if (_wkcMismatchCycles >= WkcMismatchTripCycles)
            {
                code = FaultCode.WkcInvalid;
                return true;
            }

            // S6 PDO 丢帧连续超阈。
            if (input.PdoFrameLossConsecutive > PdoFrameLossTripConsecutive)
            {
                code = FaultCode.PdoFrameLoss;
                return true;
            }

            // S7 自有从站（GCAN + 摆臂）掉出 OP。只看自有两台：
            // 旁观从站（Beckhoff 链等）掉出 OP 只报诊断 + 遥测如实显示，不触发 Fault。
            if (driving && !input.OwnedSlavesInOp)
            {
                code = FaultCode.EtherCatState;
                return true;
            }

            // S9 周期回调抛异常（由 PendulumEngine 抓到后塞进来）。
            if (input.CallbackFault)
            {
                code = FaultCode.CallbackException;
                return true;
            }

            // S10 遥测环写停。周期侧这一半判的是"本拍遥测没落地"；
            // 周期线程整体停摆那一半由 PendulumEngine 在事件泵里按 200 ms 心跳判。
            if (input.TelemetryWriteStalled)
            {
                code = FaultCode.TimingInvalid;
                return true;
            }

            // S11 硬接线急停 / STO 动作。任何态都判：急停在停着的时候动作也是要如实报出来的。
            // 两条证据任一命中即判：① 0x6041 状态字（掉 Quick Stop Active / 自称使能却 bit5 拉低）；
            // ② 0x60FD bit23 急停输入（EC1 的 17B TxPDO 才拿得到，补"驱动已去使能时急停仍闭合"这个盲区）。
            // ⚠ 证据②的链路响应 ≥10 ms（输入脉宽 >10 ms + 0x2703 滤波 1000µs），只能当 10 ms 级保护，
            //   不能当 1 ms 级保护用；真正的硬线保护（STO / 继电器切 VDC）不经过驱动器。
            // 状态字证据在自己送过 QuickStop 的窗口里让位（0x0002 送驱动进 QuickStopActive 与急停/STO 同形）；
            // 0x60FD bit23 数字输入证据不受影响，受控停期间真急停照样锁存。
            if ((!input.OwnQuickStopRecent && input.EStopInputActive) || input.ArmEStopInputActive)
            {
                code = FaultCode.EStopInput;
                return true;
            }

            // S12 起摆超时。上限取当前生效的 SwingUpParams.TimeoutMs，由调用方换算成秒传进来。
            if (state == EngineState.Swinging && !input.ControlledStopActive &&
                input.SwingUpTimeoutSec > 0 &&
                input.SwingUpElapsedSec > input.SwingUpTimeoutSec)
            {
                code = FaultCode.SwingUpTimeout;
                return true;
            }

            // S13 平衡丢失：偏离直立超过 θ_lost 连续 300 拍。
            if (balancing)
            {
                if (Math.Abs(input.ThetaFromUprightRad) > limits.ThetaLostRad) _balanceLostCycles++;
                else _balanceLostCycles = 0;
                if (_balanceLostCycles >= BalanceLostTripCycles)
                {
                    code = FaultCode.BalanceLost;
                    return true;
                }
            }
            else
            {
                _balanceLostCycles = 0;
            }

            return false;
        }
    }
}
