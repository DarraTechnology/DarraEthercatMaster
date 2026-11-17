using System;
using System.Collections.Generic;
using System.Globalization;

namespace RobotToolChanger.Control
{
    /// <summary>
    /// 唯一一套安全联锁。UI 与 CLI 都不自己判"能不能动"：
    ///   · 控制线程发现异常 → <see cref="Latch"/>；
    ///   · UI/CLI 的"确认复位" → <see cref="TryAcknowledge"/>；
    ///   · 机器人启动轨迹前 → <see cref="EnsureMotionAllowed"/>。
    ///
    /// 掉模块后的机器人动作在本案例里固定为"保持位置"（CSP 目标冻结在掉模块时刻的目标），
    /// 理由见 README §安全策略：六轴带载断电可能下坠/撞击，保持位置让操作员有时间安全撤离；
    /// 硬件 STO 仍是最终安全层，本软件不替代 STO/急停回路。
    /// </summary>
    internal sealed class SafetyInterlock
    {
        private const int HistoryLimit = 32;
        private readonly object _gate = new object();
        private readonly List<SafetyFault> _history = new List<SafetyFault>();
        private SafetyFault _fault;

        public bool IsLatched
        {
            get { lock (_gate) return _fault != null; }
        }

        public SafetyFault CurrentFault
        {
            get { lock (_gate) return _fault; }
        }

        public SafetyFault[] History
        {
            get { lock (_gate) return _history.ToArray(); }
        }

        /// <summary>
        /// 锁存一个安全故障。返回 true = 本次新锁存；false = 已有同级或更高优先级的锁存。
        /// 优先级：急停 &gt; 其它。已有故障时不覆盖原始根因，只在 detail 里保留补充信息。
        /// </summary>
        public bool Latch(SafetyTrigger trigger, string code, string detail, int slotNumber, int slaveIndex,
            out SafetyFault effective)
        {
            lock (_gate)
            {
                var incoming = new SafetyFault(trigger, code, detail, slotNumber, slaveIndex);
                _history.Add(incoming);
                if (_history.Count > HistoryLimit) _history.RemoveAt(0);

                if (_fault == null)
                {
                    _fault = incoming;
                    effective = _fault;
                    return true;
                }

                if (_fault.Trigger != SafetyTrigger.EmergencyStop
                    && trigger == SafetyTrigger.EmergencyStop)
                {
                    // 急停是更高优先级：替换为急停，但保留原故障作为补充证据。
                    _fault = new SafetyFault(SafetyTrigger.EmergencyStop, code,
                        detail + "（此前已锁存：" + _fault.ToText() + "）", slotNumber, slaveIndex);
                    effective = _fault;
                    return true;
                }

                effective = _fault;
                return false;
            }
        }

        /// <summary>
        /// 操作员确认复位。只有"所有槽位就绪 + 机器人轴健康"才放行；
        /// 放行后机器人仍处于保持位置，必须再显式 arm start 才恢复轨迹。
        /// </summary>
        public bool TryAcknowledge(bool allSlotsReady, string slotProblem,
            bool armHealthy, string armProblem, out string error)
        {
            lock (_gate)
            {
                if (_fault == null)
                {
                    error = "当前没有待确认的安全故障。";
                    return false;
                }
                if (!allSlotsReady)
                {
                    error = "不能确认复位：工具槽位未全部就绪。" + (slotProblem ?? string.Empty);
                    return false;
                }
                if (!armHealthy)
                {
                    error = "不能确认复位：机器人轴状态不健康。" + (armProblem ?? string.Empty);
                    return false;
                }

                SafetyFault cleared = _fault;
                _fault = null;
                _history.Add(new SafetyFault(SafetyTrigger.None, "ACK",
                    "操作员确认复位，清除：" + cleared.ToText(), cleared.SlotNumber, cleared.SlaveIndex));
                if (_history.Count > HistoryLimit) _history.RemoveAt(0);
                error = null;
                return true;
            }
        }

        /// <summary>启动运动前的硬门。返回 false 时 caller 必须拒绝动作，不得"试一下"。</summary>
        public bool EnsureMotionAllowed(out string reason)
        {
            lock (_gate)
            {
                if (_fault == null)
                {
                    reason = null;
                    return true;
                }
                reason = "安全联锁锁存中，拒绝运动：" + _fault.ToText();
                return false;
            }
        }

        /// <summary>断开/关闭时清空。只清锁存，不清历史（历史留给诊断）。</summary>
        public void ClearForDisconnect()
        {
            lock (_gate)
            {
                _fault = null;
            }
        }

        public string Describe()
        {
            lock (_gate)
            {
                return _fault == null ? "无安全锁存" : _fault.ToText();
            }
        }
    }
}
