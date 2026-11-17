using System;
using System.Collections.Generic;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 能量泵参数的「工程口径」持久化视图。控制层里泵幅是加速度幅 [rad/s²]；
    /// 现场更好理解的是「等效摆臂角幅值」[deg]，两者换算：A_rad = A_acc / (2πf)²。
    /// 本类只做换算与校验，不参与控制律。
    /// </summary>
    public sealed class PumpParameters
    {
        /// <summary>能量误差 → 摆臂加速度增益 [rad/s² per J]。</summary>
        public double Ke;

        /// <summary>泵幅的等效摆臂角幅值 [deg]。</summary>
        public double PumpAmpDeg;

        /// <summary>泵频 [Hz]。</summary>
        public double PumpHz;

        /// <summary>泵相位偏移 [deg]。</summary>
        public double PhaseOffsetDeg;

        /// <summary>校验一组泵参数。失败时 reason 写清哪一项不合法。</summary>
        public bool IsValid(out string reason)
        {
            if (!ControlMath.IsFinite(Ke) || Ke <= 0)
            {
                reason = "k_e 必须是 >0 的有限数，单位 rad/s² per J。";
                return false;
            }
            if (!ControlMath.IsFinite(PumpHz) || PumpHz <= 0 || PumpHz > 100)
            {
                reason = "泵频必须是 (0,100] Hz 的有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(PumpAmpDeg) || PumpAmpDeg < 0 || PumpAmpDeg > 3600)
            {
                reason = "泵幅（等效摆臂角幅值）必须是 [0,3600] deg 的有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(PhaseOffsetDeg))
            {
                reason = "相位偏移必须是有限数，单位 deg。";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>把工程口径写回控制层的 SwingUpParams（加速度幅、泵频、相位弧度）。</summary>
        public void ApplyTo(ref SwingUpParams swing)
        {
            double omega = 2.0 * Math.PI * PumpHz;
            swing.Ke = Ke;
            swing.PumpFrequencyHz = PumpHz;
            swing.PumpAmplitude = DegToRad(PumpAmpDeg) * omega * omega;
            swing.PumpPhaseOffsetRad = DegToRad(NormalizeDegrees(PhaseOffsetDeg));
        }

        /// <summary>从控制层当前参数生成工程口径。泵频 ≤0 时泵幅记 0（无法换算，不猜）。</summary>
        public static PumpParameters From(SwingUpParams swing)
        {
            PumpParameters p = new PumpParameters();
            p.Ke = swing.Ke;
            p.PumpHz = swing.PumpFrequencyHz;
            p.PhaseOffsetDeg = NormalizeDegrees(swing.PumpPhaseOffsetRad * (180.0 / Math.PI));
            double omega = 2.0 * Math.PI * swing.PumpFrequencyHz;
            if (omega > 1e-9 && ControlMath.IsFinite(swing.PumpAmplitude))
                p.PumpAmpDeg = swing.PumpAmplitude / (omega * omega) * (180.0 / Math.PI);
            else
                p.PumpAmpDeg = 0;
            return p;
        }

        /// <summary>起手值：与控制层 SwingUpParams.CreateDefault() 对齐（泵幅 0 = 关泵，泵频 1 Hz）。</summary>
        public static PumpParameters CreateDefault()
        {
            SwingUpParams swing = SwingUpParams.CreateDefault();
            return From(swing);
        }

        internal static double DegToRad(double deg)
        {
            return deg * Math.PI / 180.0;
        }

        internal static double NormalizeDegrees(double deg)
        {
            if (!ControlMath.IsFinite(deg)) return 0;
            double d = deg % 360.0;
            if (d < 0) d += 360.0;
            return d;
        }
    }

    /// <summary>
    /// 系统辨识结果（持久化视图）。没有结果时 <see cref="NaturalFreqHz"/> = 0 / <see cref="Confidence"/> = 0，
    /// 读回后按「无结果」处理，不拿旧值冒充本次辨识。
    /// </summary>
    public sealed class IdentifyParameters
    {
        /// <summary>自然频率 [Hz]。</summary>
        public double NaturalFreqHz;

        /// <summary>阻尼比；不可辨识 = NaN。</summary>
        public double DampingZeta = double.NaN;

        /// <summary>静止角偏置 [deg]；不可辨识 = NaN。</summary>
        public double ThetaOffsetDeg = double.NaN;

        /// <summary>可捕获释放角速度上限 [deg/s]；不可辨识 = NaN。</summary>
        public double CatchRateLimitDegPerSec = double.NaN;

        /// <summary>0–1 置信度。</summary>
        public double Confidence;

        /// <summary>辨识时间（UTC）。</summary>
        public DateTime? IdentifiedAtUtc;

        /// <summary>k_e 初值的来源说明。</summary>
        public string KeSource;

        public int HalfPeriodSamples;
        public int ExtremaSamples;
        public int CaptureSamples;

        /// <summary>辨识推荐的泵频 [Hz]；0 = 未知。</summary>
        public double RecommendedPumpHz;

        /// <summary>辨识推荐的泵幅（等效摆臂角）[deg]。</summary>
        public double RecommendedPumpAmpDeg;

        /// <summary>推荐泵幅是否可辨识（没有泵能量样本时为 false，不编数）。</summary>
        public bool HasRecommendedPumpAmp;

        /// <summary>辨识推荐的 k_e 初值 [rad/s² per J]；0 = 未知。</summary>
        public double RecommendedKe;

        /// <summary>是否有可用结果。</summary>
        public bool HasResult
        {
            get { return NaturalFreqHz > 0 && Confidence > 0; }
        }

        /// <summary>校验。空结果（全部 0 / NaN）也算合法，表示「还没辨识过」。</summary>
        public bool IsValid(out string reason)
        {
            if ((NaturalFreqHz == 0 || double.IsNaN(NaturalFreqHz)) && Confidence == 0)
            {
                reason = null;
                return true;
            }
            if (!ControlMath.IsFinite(NaturalFreqHz) || NaturalFreqHz <= 0 || NaturalFreqHz > 100)
            {
                reason = "naturalFreqHz 必须是 (0,100] Hz 的有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(Confidence) || Confidence < 0 || Confidence > 1)
            {
                reason = "confidence 必须在 [0,1]。";
                return false;
            }
            if (!IsFiniteOrNaN(DampingZeta) || (!double.IsNaN(DampingZeta) && DampingZeta < 0))
            {
                reason = "dampingZeta 必须是 ≥0 的有限数或 NaN。";
                return false;
            }
            if (!IsFiniteOrNaN(ThetaOffsetDeg))
            {
                reason = "thetaOffsetDeg 必须是有限数或 NaN。";
                return false;
            }
            if (!IsFiniteOrNaN(CatchRateLimitDegPerSec) ||
                (!double.IsNaN(CatchRateLimitDegPerSec) && CatchRateLimitDegPerSec < 0))
            {
                reason = "catchRateLimitDegPerSec 必须是 ≥0 的有限数或 NaN。";
                return false;
            }
            if (!ControlMath.IsFinite(RecommendedPumpHz) || RecommendedPumpHz < 0 || RecommendedPumpHz > 100)
            {
                reason = "recommendedPumpHz 必须是 [0,100] Hz 的有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(RecommendedPumpAmpDeg) ||
                RecommendedPumpAmpDeg < 0 || RecommendedPumpAmpDeg > 3600)
            {
                reason = "recommendedPumpAmpDeg 必须是 [0,3600] deg 的有限数。";
                return false;
            }
            if (!ControlMath.IsFinite(RecommendedKe) || RecommendedKe < 0)
            {
                reason = "recommendedKe 必须是 ≥0 的有限数。";
                return false;
            }
            reason = null;
            return true;
        }

        private static bool IsFiniteOrNaN(double value)
        {
            return double.IsNaN(value) || ControlMath.IsFinite(value);
        }

        /// <summary>从辨识结果生成持久化视图。样本不足时按「无结果」落盘（不把 NaN 写进文件）。</summary>
        public static IdentifyParameters From(IdentificationResult result)
        {
            IdentifyParameters p = new IdentifyParameters();
            p.HalfPeriodSamples = result.HalfPeriodSamples;
            p.ExtremaSamples = result.ExtremaSamples;
            p.CaptureSamples = result.CaptureSamples;
            p.KeSource = result.KeSource;
            if (!result.Sufficient)
            {
                // 保留样本数 / 来源便于溯源，但主结果归零：读回就是「还没辨识过」。
                p.NaturalFreqHz = 0;
                p.DampingZeta = double.NaN;
                p.ThetaOffsetDeg = double.NaN;
                p.CatchRateLimitDegPerSec = double.NaN;
                p.Confidence = 0;
                p.IdentifiedAtUtc = null;
                return p;
            }
            p.NaturalFreqHz = result.NaturalFreqHz;
            p.DampingZeta = result.DampingZeta;
            p.ThetaOffsetDeg = result.ThetaOffsetDeg;
            p.CatchRateLimitDegPerSec = result.CatchRateLimitDegPerSec;
            p.Confidence = result.Confidence;
            p.IdentifiedAtUtc = DateTime.UtcNow;
            p.RecommendedPumpHz = ControlMath.IsFinite(result.PumpHz) && result.PumpHz > 0 ? result.PumpHz : 0;
            p.HasRecommendedPumpAmp = !double.IsNaN(result.PumpAmpDeg) && ControlMath.IsFinite(result.PumpAmpDeg);
            p.RecommendedPumpAmpDeg = p.HasRecommendedPumpAmp ? result.PumpAmpDeg : 0;
            p.RecommendedKe = ControlMath.IsFinite(result.Ke) && result.Ke > 0 ? result.Ke : 0;
            return p;
        }
    }

    /// <summary>
    /// 摆臂软限位（持久化视图）。度是界面/工程权威值；counts 是按传入的摆臂每转计数派生的展示值，
    /// 读回时若度无效才用 counts 反推。控制层真正生效的是换算后的 PhiMinRad / PhiMaxRad。
    /// </summary>
    public sealed class SoftLimitParameters
    {
        /// <summary>
        /// 软限位默认值 = 控制层默认（<see cref="SafetyLimits.CreateDefault"/> 的 ±5.5 rad）。
        /// 只作为「文件里没有这一对值」时的落笔初值；界面上不存在「恢复默认行程」这类按钮。
        /// </summary>
        public static readonly double DefaultMinDeg = SafetyLimits.CreateDefault().PhiMinRad * (180.0 / Math.PI);
        public static readonly double DefaultMaxDeg = SafetyLimits.CreateDefault().PhiMaxRad * (180.0 / Math.PI);

        public int MinCounts;
        public int MaxCounts;
        public double MinDeg = DefaultMinDeg;
        public double MaxDeg = DefaultMaxDeg;

        /// <summary>校验度口径（counts 只作展示，不参与合法性）。</summary>
        public bool IsValid(out string reason)
        {
            if (!ControlMath.IsFinite(MinDeg) || !ControlMath.IsFinite(MaxDeg) || !(MinDeg < MaxDeg))
            {
                reason = "软限位必须是有限数且下限 < 上限（单位 deg）。";
                return false;
            }
            if (Math.Abs(MinDeg) > 3600 || Math.Abs(MaxDeg) > 3600)
            {
                reason = "软限位绝对值不能超过 3600°（±10 转）。";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>换算成控制层的弧度限位。度优先；度无效时用 counts + 摆臂每转计数反推。</summary>
        public bool TryResolveRadians(double armCountsPerRev, out double minRad, out double maxRad)
        {
            minRad = 0;
            maxRad = 0;
            double minDeg = MinDeg;
            double maxDeg = MaxDeg;
            bool valid = ControlMath.IsFinite(minDeg) && ControlMath.IsFinite(maxDeg) && minDeg < maxDeg;
            if (!valid && armCountsPerRev > 0 && MinCounts < MaxCounts)
            {
                minDeg = MinCounts * 360.0 / armCountsPerRev;
                maxDeg = MaxCounts * 360.0 / armCountsPerRev;
                valid = true;
            }
            if (!valid)
                return false;
            minRad = PumpParameters.DegToRad(minDeg);
            maxRad = PumpParameters.DegToRad(maxDeg);
            return true;
        }

        /// <summary>从控制层安全阈值生成持久化视图。</summary>
        public static SoftLimitParameters From(SafetyLimits limits, double armCountsPerRev)
        {
            SoftLimitParameters p = new SoftLimitParameters();
            p.MinDeg = limits.PhiMinRad * (180.0 / Math.PI);
            p.MaxDeg = limits.PhiMaxRad * (180.0 / Math.PI);
            if (armCountsPerRev > 0 && ControlMath.IsFinite(armCountsPerRev))
            {
                p.MinCounts = (int)Math.Round(p.MinDeg / 360.0 * armCountsPerRev, MidpointRounding.AwayFromZero);
                p.MaxCounts = (int)Math.Round(p.MaxDeg / 360.0 * armCountsPerRev, MidpointRounding.AwayFromZero);
            }
            return p;
        }

        /// <summary>默认软限位（取控制层默认，见 <see cref="DefaultMinDeg"/>）。</summary>
        public static SoftLimitParameters CreateDefault(double armCountsPerRev)
        {
            SoftLimitParameters p = new SoftLimitParameters();
            if (armCountsPerRev > 0 && ControlMath.IsFinite(armCountsPerRev))
            {
                p.MinCounts = (int)Math.Round(DefaultMinDeg / 360.0 * armCountsPerRev, MidpointRounding.AwayFromZero);
                p.MaxCounts = (int)Math.Round(DefaultMaxDeg / 360.0 * armCountsPerRev, MidpointRounding.AwayFromZero);
            }
            return p;
        }
    }

    /// <summary>
    /// 机器标定（持久化视图）。pendulumCpr 是控制层真正用的 θ 标定；armCountsPerRev 是界面换算
    /// 与工程假设值，控制层的摆臂权威标定仍是 --arm-cpr / 0x2102 × 减速比；armGearRatio 只在下次
    /// 启动构造控制层时生效（入口 Program 在未给 --arm-gear 时读回）。
    /// </summary>
    public sealed class CalibrationParameters
    {
        /// <summary>摆杆每转计数（用户指定出厂 2400）。0 = 未标定。</summary>
        public double PendulumCpr = 2400.0;

        /// <summary>摆臂每转计数（用户指定当前假设 10000）。0 = 未定。</summary>
        public int ArmCountsPerRev = 10000;

        /// <summary>
        /// 摆臂减速比 = 电机转数 / 摆臂转数（1 = 无减速）。只用于下次启动构造控制层 ——
        /// 控制层运行期没有改写口，所以文件值在入口（Program）读进 PendulumEngineOptions。
        /// </summary>
        public double ArmGearRatio = 1.0;

        /// <summary>
        /// 摆臂零点：φ = 0 对应的原始 0x6064 计数（32 位有符号原样存，不做角度换算）。
        /// 只有 <see cref="HasArmZeroCount"/> = true 时生效；false = 用户没设过，使能首次归零仍取当前位置。
        /// </summary>
        public int ArmZeroCount;

        /// <summary>文件里是否真的写过摆臂零点；false = 未设定（旧文件 / 从未点过「设置 0 点」）。</summary>
        public bool HasArmZeroCount;

        public bool IsValid(out string reason)
        {
            if (!ControlMath.IsFinite(PendulumCpr) || PendulumCpr < 0 || PendulumCpr > 100000000)
            {
                reason = "pendulumCpr 必须是 [0,1e8] 的有限数。";
                return false;
            }
            if (ArmCountsPerRev < 0 || ArmCountsPerRev > 100000000)
            {
                reason = "armCountsPerRev 必须是 [0,1e8] 的整数。";
                return false;
            }
            if (!ControlMath.IsFinite(ArmGearRatio) || !(ArmGearRatio > 0) || ArmGearRatio > 1000000)
            {
                reason = "armGearRatio 必须是 (0,1e6] 的有限数（电机转数 / 摆臂转数）。";
                return false;
            }
            reason = null;
            return true;
        }

        public static CalibrationParameters CreateDefault()
        {
            return new CalibrationParameters();
        }
    }

    /// <summary>
    /// furuta_params.json 里主参数（pid / swingup / limits）之外的全部持久化内容。
    /// 同一个文件、同一套序列化，不另造第二个配置文件。
    /// </summary>
    public sealed class PersistedExtras
    {
        public PumpParameters Pump;
        public IdentifyParameters Identify;
        public SoftLimitParameters SoftLimits;
        public CalibrationParameters Calibration;

        /// <summary>最近 N=20 次捕获记录（按时间先后，最新的在最后）。</summary>
        public List<CaptureRecord> Captures;

        /// <summary>本文件最后一次成功保存的时间（UTC）。只作显示与溯源。</summary>
        public DateTime? SavedAtUtc;

        /// <summary>
        /// 读盘时文件里是否真的出现过可选段。false = 旧格式文件 / 全默认合成的对象；
        /// 保存时据此决定「extras 传 null」要不要补写默认可选段（旧文件保持原样，不凭空升级）。
        /// 不序列化（JSON 载荷在 ParamStore 的 Doc 类里）。
        /// </summary>
        public bool SectionsPresent;

        /// <summary>
        /// 读盘时 calibration 段是否真的存在且校验通过。false = 旧格式文件没有这一段 / 这一段不合法被
        /// 「整段回退默认值」——此时 <see cref="Calibration"/> 里的数（armCountsPerRev = 10000、
        /// armGearRatio = 1.0）是程序默认值，不是文件里的现场标定，入口不得拿它冒充恢复出来的标定。
        /// 不序列化（JSON 载荷在 ParamStore 的 Doc 类里）。
        /// </summary>
        public bool CalibrationFromFile;

        public const int CaptureRecordLimit = 20;

        /// <summary>整体校验：任一段不合法就不写入（避免半套生效）。</summary>
        public bool IsValid(out string reason)
        {
            reason = null;
            string part;
            if (Pump != null && !Pump.IsValid(out part))
            {
                reason = "泵参数段不合法：" + part;
                return false;
            }
            if (Identify != null && !Identify.IsValid(out part))
            {
                reason = "辨识结果段不合法：" + part;
                return false;
            }
            if (SoftLimits != null && !SoftLimits.IsValid(out part))
            {
                reason = "软限位段不合法：" + part;
                return false;
            }
            if (Calibration != null && !Calibration.IsValid(out part))
            {
                reason = "标定段不合法：" + part;
                return false;
            }
            return true;
        }

        /// <summary>只保留最近 20 条捕获记录（按时间排序后截尾）。</summary>
        public void ClampCaptures()
        {
            if (Captures == null)
            {
                Captures = new List<CaptureRecord>();
                return;
            }
            if (Captures.Count > CaptureRecordLimit)
                Captures.RemoveRange(0, Captures.Count - CaptureRecordLimit);
        }

        /// <summary>起手值：控制层默认参数 + 用户指定的标定 / 软限位默认。</summary>
        public static PersistedExtras CreateDefault(double armCountsPerRev)
        {
            PersistedExtras extras = new PersistedExtras();
            extras.Pump = PumpParameters.CreateDefault();
            extras.Identify = new IdentifyParameters();
            extras.SoftLimits = SoftLimitParameters.CreateDefault(armCountsPerRev);
            extras.Calibration = CalibrationParameters.CreateDefault();
            if (armCountsPerRev > 0 && ControlMath.IsFinite(armCountsPerRev))
                extras.Calibration.ArmCountsPerRev = (int)Math.Round(armCountsPerRev, MidpointRounding.AwayFromZero);
            extras.Captures = new List<CaptureRecord>();
            extras.SavedAtUtc = null;
            return extras;
        }
    }
}
