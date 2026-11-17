using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace RobotToolChanger.Control
{
    /// <summary>
    /// 工具快插案例的配置文件。刻意不引任何新 NuGet（net472 自带 DataContractJsonSerializer）。
    ///
    /// 设计原则：配置文件只描述"这台机器上装了什么、槽位怎么映射、模块身份是什么"，
    /// 不描述 SDK 行为、不写死任何从站对象字典。凡是本案例不支持/不确定的字段，
    /// 一律拒绝加载（fail closed），不做"猜一个默认值"。
    /// </summary>
    internal sealed class ToolChangerConfig
    {
        public const string ExpectedFormat = "robot_tool_changer.v1";
        public const string DefaultFileName = "tool_changer.json";
        public const string SampleFileName = "tool_changer.sample.json";

        public string SourcePath;
        public string Format;
        /// <summary>DENI 路径。相对路径按配置文件所在目录解析。</summary>
        public string DeniPath;
        /// <summary>网卡名/描述。空 = 按 DENI Source MAC 自动匹配唯一物理网卡。</summary>
        public string NicName;

        /// <summary>机器人轴（CiA402 CSP）从站序号，1 基；与工具槽位不得重叠。</summary>
        public int[] ArmSlaves = new int[0];
        /// <summary>演示轨迹幅值（驱动位置单位）。0 = 不配置运动，arm start 会被拒绝。</summary>
        public int AmplitudeCounts = 0;
        /// <summary>
        /// 每轴机械行程下限（驱动位置单位），长度必须等于 <see cref="ArmSlaves"/>。
        /// 缺省（JSON 未提供）= 未配置行程限位：任何运动一律拒绝（安全默认，不猜行程）。
        /// </summary>
        public int[] MinPositionCounts = new int[0];
        /// <summary>每轴机械行程上限（驱动位置单位），与 <see cref="MinPositionCounts"/> 成对提供、长度相同。</summary>
        public int[] MaxPositionCounts = new int[0];
        public double FrequencyHz = 0.1;
        public double RampSeconds = 2.0;
        public int FollowingErrorLimitCounts = 2000;
        public int SupervisorPeriodMs = 100;
        public bool AutoRescan = true;
        public int AutoRescanIntervalMs = 1000;

        public List<SlotDefinition> Slots = new List<SlotDefinition>();
        public List<ModuleProfile> Modules = new List<ModuleProfile>();

        /// <summary>
        /// 行程限位是否每轴都配齐。false = 拒绝 arm start（安全默认：未知机械行程不允许运动）。
        /// 判据只有这一处，RobotArmController 不另写一份"有没有限位"的判断。
        /// </summary>
        public bool HasTravelLimits
        {
            get
            {
                return ArmSlaves != null && ArmSlaves.Length > 0
                    && MinPositionCounts != null && MaxPositionCounts != null
                    && MinPositionCounts.Length == ArmSlaves.Length
                    && MaxPositionCounts.Length == ArmSlaves.Length;
            }
        }

        public static string DefaultPath
        {
            get
            {
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory ?? string.Empty, DefaultFileName);
            }
        }

        /// <summary>
        /// 从 JSON 加载并完整校验。任一项不合法 → 整体拒载，绝不半套生效。
        /// </summary>
        public static bool TryLoad(string path, out ToolChangerConfig config, out string error)
        {
            config = null;
            error = null;

            if (string.IsNullOrWhiteSpace(path))
            {
                error = "配置文件路径为空。";
                return false;
            }
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                error = "配置文件路径非法：" + Describe(ex);
                return false;
            }
            if (!File.Exists(fullPath))
            {
                error = string.Format(CultureInfo.InvariantCulture,
                    "配置文件不存在：{0}。请把 {1} 复制为 {2} 后按现场填写。",
                    fullPath, SampleFileName, DefaultFileName);
                return false;
            }

            ToolChangerConfigDto dto;
            try
            {
                using (FileStream stream = File.OpenRead(fullPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(ToolChangerConfigDto));
                    dto = serializer.ReadObject(stream) as ToolChangerConfigDto;
                }
            }
            catch (Exception ex)
            {
                error = "解析 JSON 失败：" + Describe(ex);
                return false;
            }
            if (dto == null)
            {
                error = "配置文件根节点为空。";
                return false;
            }

            var cfg = new ToolChangerConfig();
            cfg.SourcePath = fullPath;
            cfg.Format = dto.Format == null ? string.Empty : dto.Format.Trim();
            cfg.DeniPath = ResolveRelativeDirectory(dto.Deni, Path.GetDirectoryName(fullPath));
            cfg.NicName = dto.Nic == null ? string.Empty : dto.Nic.Trim();
            cfg.AmplitudeCounts = dto.AmplitudeCounts;
            cfg.MinPositionCounts = dto.MinPositionCounts == null ? new int[0] : (int[])dto.MinPositionCounts.Clone();
            cfg.MaxPositionCounts = dto.MaxPositionCounts == null ? new int[0] : (int[])dto.MaxPositionCounts.Clone();
            cfg.FrequencyHz = dto.FrequencyHz;
            cfg.RampSeconds = dto.RampSeconds;
            cfg.FollowingErrorLimitCounts = dto.FollowingErrorLimitCounts;
            cfg.SupervisorPeriodMs = dto.SupervisorPeriodMs;
            cfg.AutoRescan = dto.AutoRescan;
            cfg.AutoRescanIntervalMs = dto.AutoRescanIntervalMs;

            var errors = new List<string>();

            if (!string.Equals(cfg.Format, ExpectedFormat, StringComparison.Ordinal))
            {
                errors.Add(string.Format(CultureInfo.InvariantCulture,
                    "format 必须是 \"{0}\"，实际 \"{1}\"。", ExpectedFormat, cfg.Format));
            }
            if (dto.ArmSlaves != null)
            {
                var arm = new List<int>();
                var seenArm = new HashSet<int>();
                foreach (int i in dto.ArmSlaves)
                {
                    if (i <= 0) { errors.Add("armSlaves 里的从站序号必须 ≥1（1 基）。"); continue; }
                    if (!seenArm.Add(i)) { errors.Add("armSlaves 里从站 " + i + " 重复。"); continue; }
                    arm.Add(i);
                }
                cfg.ArmSlaves = arm.ToArray();
            }

            if (cfg.SupervisorPeriodMs <= 0) cfg.SupervisorPeriodMs = 100;
            if (cfg.SupervisorPeriodMs < 50) cfg.SupervisorPeriodMs = 50;
            if (cfg.SupervisorPeriodMs > 1000) cfg.SupervisorPeriodMs = 1000;
            if (cfg.AutoRescanIntervalMs < 100) cfg.AutoRescanIntervalMs = 100;
            if (cfg.AutoRescanIntervalMs > 60000) cfg.AutoRescanIntervalMs = 60000;
            if (cfg.FrequencyHz <= 0 || double.IsNaN(cfg.FrequencyHz) || double.IsInfinity(cfg.FrequencyHz))
                errors.Add("frequencyHz 必须是 >0 的有限数。");
            if (cfg.RampSeconds < 0 || double.IsNaN(cfg.RampSeconds) || double.IsInfinity(cfg.RampSeconds))
                errors.Add("rampSeconds 必须是 ≥0 的有限数。");
            if (cfg.FollowingErrorLimitCounts <= 0)
                errors.Add("followingErrorLimitCounts 必须 >0（保持位置时的跟随误差上限，单位=驱动位置单位）。");
            if (cfg.AmplitudeCounts < 0)
                errors.Add("amplitudeCounts 不能为负。0 = 未配置运动，arm start 会被拒绝。");

            // ---- 每轴行程限位（安全默认 fail closed）----
            // 缺省 = 未配置 = 拒绝运动（不猜机械行程）；只给一半 = 配置错误，不是"另一侧不限"。
            // 逐轴包络 Home ± amplitude 是否越界要等运行时读到实际位置才能判，见 RobotArmController.StartTrajectory。
            bool minGiven = cfg.MinPositionCounts.Length > 0;
            bool maxGiven = cfg.MaxPositionCounts.Length > 0;
            if (minGiven != maxGiven)
            {
                errors.Add("minPositionCounts 与 maxPositionCounts 必须成对提供（每轴一个值，单位=驱动位置单位）；"
                    + "只给一半等于没有行程限位，整体拒绝加载。");
            }
            else if (minGiven)
            {
                if (cfg.ArmSlaves.Length == 0)
                {
                    errors.Add("armSlaves 为空时不要提供 minPositionCounts / maxPositionCounts："
                        + "行程限位按轴配置，没有机器人轴就没有可校验的限位。");
                }
                else
                {
                    if (cfg.MinPositionCounts.Length != cfg.ArmSlaves.Length)
                    {
                        errors.Add(string.Format(CultureInfo.InvariantCulture,
                            "minPositionCounts 有 {0} 个值，但 armSlaves 有 {1} 个轴；每轴必须恰好一个值。",
                            cfg.MinPositionCounts.Length, cfg.ArmSlaves.Length));
                    }
                    if (cfg.MaxPositionCounts.Length != cfg.ArmSlaves.Length)
                    {
                        errors.Add(string.Format(CultureInfo.InvariantCulture,
                            "maxPositionCounts 有 {0} 个值，但 armSlaves 有 {1} 个轴；每轴必须恰好一个值。",
                            cfg.MaxPositionCounts.Length, cfg.ArmSlaves.Length));
                    }
                    if (cfg.MinPositionCounts.Length == cfg.ArmSlaves.Length
                        && cfg.MaxPositionCounts.Length == cfg.ArmSlaves.Length)
                    {
                        for (int i = 0; i < cfg.ArmSlaves.Length; i++)
                        {
                            if (cfg.MinPositionCounts[i] > cfg.MaxPositionCounts[i])
                            {
                                errors.Add(string.Format(CultureInfo.InvariantCulture,
                                    "轴 {0}（从站 {1}）: minPositionCounts[{2}]={3} 大于 maxPositionCounts[{2}]={4}；行程下限不能大于上限。",
                                    i + 1, cfg.ArmSlaves[i], i, cfg.MinPositionCounts[i], cfg.MaxPositionCounts[i]));
                            }
                        }
                    }
                }
            }

            // ---- 槽位 ----
            var seenSlot = new HashSet<int>();
            var seenSlave = new HashSet<int>();
            var seenAlias = new HashSet<int>();
            if (dto.Slots == null || dto.Slots.Length == 0)
            {
                errors.Add("slots 不能为空：本案例至少需要一个工具槽位。");
            }
            else
            {
                foreach (SlotDto d in dto.Slots)
                {
                    if (d == null) { errors.Add("slots 里存在空条目。"); continue; }
                    SlotDefinition slot = new SlotDefinition();
                    slot.SlotNumber = d.Slot;
                    slot.SlaveIndex = d.Slave;
                    slot.Alias = d.Alias;
                    slot.Registration = ParseRegistration(d.Registration, out bool regOk);
                    if (!regOk)
                        errors.Add(string.Format(CultureInfo.InvariantCulture,
                            "槽位 {0}: registration 只能是 hotconnect / isoptional / none，实际 \"{1}\"。",
                            d.Slot, d.Registration));

                    if (slot.SlotNumber <= 0) { errors.Add("slots.slot 必须 ≥1。"); continue; }
                    if (slot.SlotNumber > 255) { errors.Add("slots.slot 不能超过 255。"); continue; }
                    if (!seenSlot.Add(slot.SlotNumber)) { errors.Add("slots.slot " + slot.SlotNumber + " 重复。"); continue; }
                    if (slot.SlaveIndex <= 0) { errors.Add("槽位 " + slot.SlotNumber + ": slave 必须 ≥1（1 基）。"); continue; }
                    if (!seenSlave.Add(slot.SlaveIndex)) { errors.Add("从站 " + slot.SlaveIndex + " 被多个槽位引用。"); continue; }
                    if (slot.Alias < 0 || slot.Alias > 65535)
                    {
                        errors.Add("槽位 " + slot.SlotNumber + ": alias 必须在 0..65535。");
                        continue;
                    }
                    if (slot.Alias != 0 && !seenAlias.Add(slot.Alias))
                    {
                        errors.Add("槽位 " + slot.SlotNumber + ": alias " + slot.Alias + " 与其他槽位重复。");
                        continue;
                    }
                    if (slot.Registration == SlotRegistration.HotConnect && slot.Alias == 0)
                    {
                        errors.Add(string.Format(CultureInfo.InvariantCulture,
                            "槽位 {0}: registration=hotconnect 需要非 0 alias（ETG.1020 §8.3，Alias 必须预先烧录到 ESC 0x0012）。",
                            slot.SlotNumber));
                        continue;
                    }
                    cfg.Slots.Add(slot);
                }
            }

            foreach (int arm in cfg.ArmSlaves)
            {
                if (seenSlave.Contains(arm))
                    errors.Add("armSlaves 的从站 " + arm + " 同时被工具槽位引用；同一从站不能既是机器人轴又是工具模块。");
            }

            // ---- 模块目录 ----
            var seenModule = new HashSet<string>(StringComparer.Ordinal);
            if (dto.Modules != null)
            {
                foreach (ModuleDto d in dto.Modules)
                {
                    if (d == null) { errors.Add("modules 里存在空条目。"); continue; }
                    ModuleProfile profile;
                    string moduleError;
                    if (!TryBuildProfile(d, out profile, out moduleError))
                    {
                        errors.Add(moduleError);
                        continue;
                    }
                    string key = profile.VendorId.ToString("X8", CultureInfo.InvariantCulture)
                        + ":" + profile.ProductId.ToString("X8", CultureInfo.InvariantCulture);
                    if (!seenModule.Add(key))
                    {
                        errors.Add("modules 里 VID/PID 重复：" + profile.VendorId.ToString("X8") + "/" + profile.ProductId.ToString("X8"));
                        continue;
                    }
                    cfg.Modules.Add(profile);
                }
            }

            if (errors.Count > 0)
            {
                var sb = new StringBuilder();
                sb.Append("配置文件校验失败（").Append(fullPath).Append("）：");
                for (int i = 0; i < errors.Count; i++)
                    sb.Append("\n  ").Append(i + 1).Append(". ").Append(errors[i]);
                error = sb.ToString();
                return false;
            }

            config = cfg;
            return true;
        }

        private static bool TryBuildProfile(ModuleDto d, out ModuleProfile profile, out string error)
        {
            profile = null;
            error = null;

            if (string.IsNullOrWhiteSpace(d.Kind))
            {
                error = "modules[].kind 不能为空（例如 Gripper / Vacuum / ForceSensor / Welding）。";
                return false;
            }
            uint vid, pid, minRev = 0;
            if (!TryParseUInt32(d.VendorId, out vid) || vid == 0)
            {
                error = "模块 " + d.Kind + ": vendorId 必须是非 0 的 32 位整数（支持 0x 前缀）。";
                return false;
            }
            if (!TryParseUInt32(d.ProductCode, out pid) || pid == 0)
            {
                error = "模块 " + d.Kind + ": productCode 必须是非 0 的 32 位整数（支持 0x 前缀）。";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(d.MinRevision) && !TryParseUInt32(d.MinRevision, out minRev))
            {
                error = "模块 " + d.Kind + ": minRevision 不是合法 32 位整数（支持 0x 前缀）。";
                return false;
            }
            if (d.InputBytes < 0 || d.OutputBytes < 0)
            {
                error = "模块 " + d.Kind + ": inputBytes/outputBytes 不能为负（0 = 不做字节数校验）。";
                return false;
            }
            // 单模块过程映像上限按 EtherCAT 过程映像地址空间取 64 KiB - 1；
            // 同时避免下面 offset + size 的 int 加法在极端配置下溢出绕过越界校验。
            if (d.InputBytes > 65535 || d.OutputBytes > 65535)
            {
                error = "模块 " + d.Kind + ": inputBytes/outputBytes 不能超过 65535。";
                return false;
            }

            var p = new ModuleProfile();
            p.Kind = d.Kind.Trim();
            p.VendorId = vid;
            p.ProductId = pid;
            p.MinRevision = minRev;
            p.ExpectedInputBytes = d.InputBytes;
            p.ExpectedOutputBytes = d.OutputBytes;

            if (d.Inputs != null)
            {
                foreach (InputFieldDto f in d.Inputs)
                {
                    if (f == null) continue;
                    int size;
                    if (!TryGetFieldSize(f.Type, out size))
                    {
                        error = "模块 " + p.Kind + ": 输入字段 " + f.Name + " 的 type 不合法（u8/i8/u16/i16/u32/i32）。";
                        return false;
                    }
                    if (f.Offset < 0)
                    {
                        error = "模块 " + p.Kind + ": 输入字段 " + f.Name + " 的 offset 不能为负。";
                        return false;
                    }
                    if (f.Offset > 65535)
                    {
                        error = "模块 " + p.Kind + ": 输入字段 " + f.Name + " 的 offset 不能超过 65535。";
                        return false;
                    }
                    p.Inputs.Add(new PdoField
                    {
                        Name = string.IsNullOrWhiteSpace(f.Name) ? ("in@" + f.Offset) : f.Name.Trim(),
                        Offset = f.Offset,
                        Size = size,
                        TypeName = f.Type.Trim().ToLowerInvariant()
                    });
                }
            }

            if (d.Outputs != null)
            {
                foreach (OutputFieldDto f in d.Outputs)
                {
                    if (f == null) continue;
                    int size;
                    if (!TryGetFieldSize(f.Type, out size))
                    {
                        error = "模块 " + p.Kind + ": 输出字段 " + f.Name + " 的 type 不合法（u8/i8/u16/i16/u32/i32）。";
                        return false;
                    }
                    if (f.Offset < 0)
                    {
                        error = "模块 " + p.Kind + ": 输出字段 " + f.Name + " 的 offset 不能为负。";
                        return false;
                    }
                    if (f.Offset > 65535)
                    {
                        error = "模块 " + p.Kind + ": 输出字段 " + f.Name + " 的 offset 不能超过 65535。";
                        return false;
                    }
                    byte[] safe;
                    if (!TryEncodeInteger(f.SafeValue, size, IsSignedType(f.Type), out safe))
                    {
                        error = "模块 " + p.Kind + ": 输出字段 " + f.Name + " 的 safeValue 无法按 " + size + " 字节编码。";
                        return false;
                    }
                    p.Outputs.Add(new PdoOutputField
                    {
                        Name = string.IsNullOrWhiteSpace(f.Name) ? ("out@" + f.Offset) : f.Name.Trim(),
                        Offset = f.Offset,
                        Size = size,
                        TypeName = f.Type.Trim().ToLowerInvariant(),
                        SafeValue = safe
                    });
                }
            }

            // 输出字段重叠校验：同一字节被两个字段写 = 配置错误（会互相覆盖，现场很难查）。
            for (int i = 0; i < p.Outputs.Count; i++)
            {
                for (int j = i + 1; j < p.Outputs.Count; j++)
                {
                    if (p.Outputs[i].Overlaps(p.Outputs[j]))
                    {
                        error = "模块 " + p.Kind + ": 输出字段 " + p.Outputs[i].Name + " 与 " + p.Outputs[j].Name + " 的字节范围重叠。";
                        return false;
                    }
                }
            }

            // 声明了字节数时，字段必须落在声明范围内：越界字段会在运行期才显示"越界"，
            // 而本案例的设计口径是配置不合法整体拒载（fail closed），不能带半套字段跑。
            if (p.ExpectedInputBytes > 0)
            {
                for (int i = 0; i < p.Inputs.Count; i++)
                {
                    if (p.Inputs[i].Offset + p.Inputs[i].Size > p.ExpectedInputBytes)
                    {
                        error = "模块 " + p.Kind + ": 输入字段 " + p.Inputs[i].Name + " 越界（offset="
                            + p.Inputs[i].Offset + " size=" + p.Inputs[i].Size
                            + " inputBytes=" + p.ExpectedInputBytes + "）。";
                        return false;
                    }
                }
            }
            if (p.ExpectedOutputBytes > 0)
            {
                for (int i = 0; i < p.Outputs.Count; i++)
                {
                    if (p.Outputs[i].Offset + p.Outputs[i].Size > p.ExpectedOutputBytes)
                    {
                        error = "模块 " + p.Kind + ": 输出字段 " + p.Outputs[i].Name + " 越界（offset="
                            + p.Outputs[i].Offset + " size=" + p.Outputs[i].Size
                            + " outputBytes=" + p.ExpectedOutputBytes + "）。";
                        return false;
                    }
                }
            }

            if (d.SdoConfig != null)
            {
                foreach (SdoConfigDto s in d.SdoConfig)
                {
                    if (s == null) continue;
                    uint index;
                    if (!TryParseUInt32(s.Index, out index) || index < 0x1000u || index > 0xFFFFu)
                    {
                        error = "模块 " + p.Kind + ": sdoConfig.index 必须在 0x1000..0xFFFF。";
                        return false;
                    }
                    if (s.SubIndex < 0 || s.SubIndex > 255)
                    {
                        error = "模块 " + p.Kind + ": sdoConfig.subIndex 必须在 0..255。";
                        return false;
                    }
                    byte[] data;
                    if (!TryParseHexBytes(s.Value, out data) || data.Length == 0)
                    {
                        error = "模块 " + p.Kind + ": sdoConfig.value 必须是非空十六进制字节串（例如 \"64 00\"）。";
                        return false;
                    }
                    if (data.Length > 64)
                    {
                        error = "模块 " + p.Kind + ": sdoConfig.value 超过 64 字节，本案例不做分段下载。";
                        return false;
                    }
                    p.SdoWrites.Add(new SdoWrite
                    {
                        Index = (ushort)index,
                        SubIndex = (byte)s.SubIndex,
                        Data = data,
                        Required = s.Required,
                        Description = s.Description == null ? string.Empty : s.Description.Trim()
                    });
                }
            }

            profile = p;
            return true;
        }

        private static SlotRegistration ParseRegistration(string text, out bool ok)
        {
            ok = true;
            if (string.IsNullOrWhiteSpace(text)) return SlotRegistration.HotConnect; // 默认按 Hot-Connect 登记
            string s = text.Trim();
            if (string.Equals(s, "hotconnect", StringComparison.OrdinalIgnoreCase)) return SlotRegistration.HotConnect;
            if (string.Equals(s, "isoptional", StringComparison.OrdinalIgnoreCase)) return SlotRegistration.IsOptional;
            if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)) return SlotRegistration.None;
            ok = false;
            return SlotRegistration.None;
        }

        private static string ResolveRelativeDirectory(string value, string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            string text = value.Trim();
            try
            {
                if (Path.IsPathRooted(text)) return Path.GetFullPath(text);
                return Path.GetFullPath(Path.Combine(baseDirectory ?? string.Empty, text));
            }
            catch (Exception)
            {
                return text;
            }
        }

        // =====================================================================
        // 字符串/字节工具（UI、CLI、配置校验共用；不允许各写一份）
        // =====================================================================

        internal static bool TryParseUInt32(string text, out uint value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            if (s.StartsWith("#x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            else if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            if (s.Length == 0) return false;
            bool hex = text.Trim().StartsWith("#x", StringComparison.OrdinalIgnoreCase)
                || text.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (hex)
                return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            return uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        internal static bool TryParseHexBytes(string text, out byte[] data)
        {
            data = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string normalized = text.Replace(",", " ").Replace("-", " ").Replace(":", " ");
            string[] parts = normalized.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<byte>(parts.Length);
            foreach (string part in parts)
            {
                string p = part;
                if (p.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) p = p.Substring(2);
                byte b;
                if (!byte.TryParse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                    return false;
                list.Add(b);
            }
            if (list.Count == 0) return false;
            data = list.ToArray();
            return true;
        }

        /// <summary>
        /// 把配置/命令行里的整数编码成小端字节。signed=true 时按二补码接受负值
        /// （字段类型声明为 i8/i16/i32 时不能只支持无符号，否则合法的负设定值会被拒）。
        /// 十六进制写法按位模式处理，不做符号扩展。
        /// </summary>
        internal static bool TryEncodeInteger(string text, int size, bool signed, out byte[] data)
        {
            data = null;
            if (size <= 0 || size > 4 || string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim();
            bool hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("#x", StringComparison.OrdinalIgnoreCase);

            uint value;
            if (signed && !hex)
            {
                long signedValue;
                if (!long.TryParse(trimmed, NumberStyles.Integer | NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out signedValue))
                    return false;
                long min = -(1L << (8 * size - 1));
                long max = (1L << (8 * size - 1)) - 1;
                if (signedValue < min || signedValue > max) return false;
                value = (uint)(ulong)signedValue & (size == 4 ? 0xFFFFFFFFu : ((1u << (8 * size)) - 1u));
            }
            else
            {
                if (!TryParseUInt32(trimmed, out value)) return false;
                // 拒绝"值被截断"的配置：例如 u8 写 0x1234 应该报错，而不是悄悄写 0x34。
                if (size < 4 && value >= (1u << (8 * size))) return false;
            }

            data = new byte[size];
            for (int i = 0; i < size; i++)
                data[i] = (byte)((value >> (8 * i)) & 0xFF);
            return true;
        }

        /// <summary>字段类型是否带符号（i8/i16/i32）。</summary>
        internal static bool IsSignedType(string type)
        {
            string t = (type ?? string.Empty).Trim();
            return t.StartsWith("i", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool TryGetFieldSize(string type, out int size)
        {
            size = 0;
            switch ((type ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "u8": case "i8": size = 1; return true;
                case "u16": case "i16": size = 2; return true;
                case "u32": case "i32": size = 4; return true;
                default: return false;
            }
        }

        internal static string DecodeField(byte[] frame, PdoField field)
        {
            if (frame == null || field.Offset < 0 || field.Offset + field.Size > frame.Length)
                return "越界";
            ulong raw = 0;
            for (int i = 0; i < field.Size; i++)
                raw |= (ulong)frame[field.Offset + i] << (8 * i);
            switch (field.TypeName)
            {
                case "i8": return ((sbyte)(byte)raw).ToString(CultureInfo.InvariantCulture);
                case "i16": return ((short)(ushort)raw).ToString(CultureInfo.InvariantCulture);
                case "i32": return ((int)(uint)raw).ToString(CultureInfo.InvariantCulture);
                default: return raw.ToString(CultureInfo.InvariantCulture);
            }
        }

        internal static string Describe(Exception ex)
        {
            if (ex == null) return "未知异常";
            string stack = ex.StackTrace ?? string.Empty;
            if (stack.Length > 400) stack = stack.Substring(0, 400);
            return ex.GetType().Name + ": " + ex.Message + (stack.Length > 0 ? " | " + stack : string.Empty);
        }

        // =====================================================================
        // DTO（JSON 形状；只做数据搬运，校验在 TryBuildProfile / TryLoad 里）
        // =====================================================================

        [DataContract]
        private sealed class ToolChangerConfigDto
        {
            [DataMember(Name = "format")] public string Format { get; set; }
            [DataMember(Name = "deni")] public string Deni { get; set; }
            [DataMember(Name = "nic")] public string Nic { get; set; }
            [DataMember(Name = "armSlaves")] public int[] ArmSlaves { get; set; }
            [DataMember(Name = "amplitudeCounts")] public int AmplitudeCounts { get; set; }
            [DataMember(Name = "minPositionCounts")] public int[] MinPositionCounts { get; set; }
            [DataMember(Name = "maxPositionCounts")] public int[] MaxPositionCounts { get; set; }
            [DataMember(Name = "frequencyHz")] public double FrequencyHz { get; set; }
            [DataMember(Name = "rampSeconds")] public double RampSeconds { get; set; }
            [DataMember(Name = "followingErrorLimitCounts")] public int FollowingErrorLimitCounts { get; set; }
            [DataMember(Name = "supervisorPeriodMs")] public int SupervisorPeriodMs { get; set; }
            [DataMember(Name = "autoRescan")] public bool AutoRescan { get; set; }
            [DataMember(Name = "autoRescanIntervalMs")] public int AutoRescanIntervalMs { get; set; }
            [DataMember(Name = "slots")] public SlotDto[] Slots { get; set; }
            [DataMember(Name = "modules")] public ModuleDto[] Modules { get; set; }
        }

        [DataContract]
        private sealed class SlotDto
        {
            [DataMember(Name = "slot")] public int Slot { get; set; }
            [DataMember(Name = "slave")] public int Slave { get; set; }
            [DataMember(Name = "alias")] public int Alias { get; set; }
            [DataMember(Name = "registration")] public string Registration { get; set; }
        }

        [DataContract]
        private sealed class ModuleDto
        {
            [DataMember(Name = "kind")] public string Kind { get; set; }
            [DataMember(Name = "vendorId")] public string VendorId { get; set; }
            [DataMember(Name = "productCode")] public string ProductCode { get; set; }
            [DataMember(Name = "minRevision")] public string MinRevision { get; set; }
            [DataMember(Name = "inputBytes")] public int InputBytes { get; set; }
            [DataMember(Name = "outputBytes")] public int OutputBytes { get; set; }
            [DataMember(Name = "inputs")] public InputFieldDto[] Inputs { get; set; }
            [DataMember(Name = "outputs")] public OutputFieldDto[] Outputs { get; set; }
            [DataMember(Name = "sdoConfig")] public SdoConfigDto[] SdoConfig { get; set; }
        }

        [DataContract]
        private sealed class InputFieldDto
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "offset")] public int Offset { get; set; }
            [DataMember(Name = "type")] public string Type { get; set; }
        }

        [DataContract]
        private sealed class OutputFieldDto
        {
            [DataMember(Name = "name")] public string Name { get; set; }
            [DataMember(Name = "offset")] public int Offset { get; set; }
            [DataMember(Name = "type")] public string Type { get; set; }
            [DataMember(Name = "safeValue")] public string SafeValue { get; set; }
        }

        [DataContract]
        private sealed class SdoConfigDto
        {
            [DataMember(Name = "index")] public string Index { get; set; }
            [DataMember(Name = "subIndex")] public int SubIndex { get; set; }
            [DataMember(Name = "value")] public string Value { get; set; }
            [DataMember(Name = "description")] public string Description { get; set; }
            [DataMember(Name = "required")] public bool Required { get; set; }
        }
    }

    // =====================================================================
    // 运行时模型
    // =====================================================================

    internal enum SlotRegistration
    {
        /// <summary>扫描期按 Alias 登记 Hot-Connect 组（本案例默认；缺席不阻塞 OP，且运行中可被 HotSwapRebuild 重定基线）。</summary>
        HotConnect = 0,
        /// <summary>对已扫到的从站置 slave.IsOptional = true（必须在 OP 前；语义与 Hot-Connect 不同，见 README）。</summary>
        IsOptional = 1,
        /// <summary>不做可选登记。</summary>
        None = 2
    }

    internal sealed class SlotDefinition
    {
        public int SlotNumber;
        public int SlaveIndex;
        public int Alias;
        public SlotRegistration Registration;
    }

    internal sealed class ModuleProfile
    {
        public string Kind;
        public uint VendorId;
        public uint ProductId;
        public uint MinRevision;
        /// <summary>期望的输入过程映像字节数；0 = 不校验。</summary>
        public int ExpectedInputBytes;
        /// <summary>期望的输出过程映像字节数；0 = 不校验。</summary>
        public int ExpectedOutputBytes;
        public readonly List<PdoField> Inputs = new List<PdoField>();
        public readonly List<PdoOutputField> Outputs = new List<PdoOutputField>();
        public readonly List<SdoWrite> SdoWrites = new List<SdoWrite>();

        public bool Matches(ModuleIdentity identity)
        {
            if (identity.VendorId != VendorId || identity.ProductId != ProductId) return false;
            // Revision 规则与 native 一致：actual >= configured 视为匹配（同型号固件升级/备件）。
            return identity.Revision >= MinRevision;
        }
    }

    /// <summary>过程映像字段（偏移/长度/类型）；输出字段在此之上追加安全值，故本类不加 sealed。</summary>
    internal class PdoField
    {
        public string Name;
        public int Offset;
        public int Size;
        public string TypeName;
    }

    internal sealed class PdoOutputField : PdoField
    {
        public byte[] SafeValue;

        public bool Overlaps(PdoOutputField other)
        {
            int a0 = Offset, a1 = Offset + Size;
            int b0 = other.Offset, b1 = other.Offset + other.Size;
            return a0 < b1 && b0 < a1;
        }
    }

    internal sealed class SdoWrite
    {
        public ushort Index;
        public byte SubIndex;
        public byte[] Data;
        public bool Required;
        public string Description;
    }
}
