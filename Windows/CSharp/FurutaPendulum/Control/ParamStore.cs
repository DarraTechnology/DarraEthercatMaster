using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace FurutaPendulum.Control
{
    /// <summary>
    /// 调参文件的存取。UI 与 CLI 共用这一套，禁止两边各写一份序列化。
    /// net472 不引任何新 NuGet，走框架自带的 DataContractJsonSerializer。
    ///
    /// 落点（<see cref="DefaultPath"/>）：默认 **exe 同级 furuta_params.json**。
    /// 只有 exe 目录确实不可写（例如装在 Program Files 且没给写权限）才回退到
    /// %AppData%\DarraEtherCAT\FurutaPendulum\furuta_params.json，并通过 <see cref="EffectivePathNote"/>
    /// 明确说明「实际路径是哪个、为什么回退」——绝不静默换位置。旧位置的同名文件只提示、不删。
    ///
    /// 读回对 BOM 容错：UTF-8 BOM（含被脚本写重了的多个 BOM）、UTF-16 LE/BE BOM、前导空白都能读；
    /// 这些「打开就报意外字符 'ï'」的情况实测出现过（文件被别的工具带 BOM 另存）。
    /// 读回一律走各参数类的 IsValid 校验，必需段（pid / swingup / limits）任一不合法就整体拒载；
    /// 可选段（pump / identify / soft_limits / calibration / captures）逐段校验，坏了就用默认值并写 note，
    /// 不让一段辨识历史拖垮整份调参文件。绝不半套生效。
    /// </summary>
    public static class ParamStore
    {
        private const string FileFormat = "furuta_params.v1";

        /// <summary>参数文件名（exe 同级与回退目录同名，便于手工搬迁）。</summary>
        public const string FileName = "furuta_params.json";

        private const string FallbackFolder = "DarraEtherCAT";

        private static readonly object PathGate = new object();
        private static string _effectivePath;
        private static string _effectiveNote;

        /// <summary>
        /// JSON 里的单位约定：角度 rad、角速度 rad/s、角加速度 rad/s²、时间 ms。
        /// 可选段另有 deg 字段（泵幅等效角、软限位、辨识偏置），键名自带单位后缀，不会混。
        /// </summary>
        private const string UnitConvention = "角度=rad，角速度=rad/s，角加速度=rad/s²，时间=ms（可选段键名自带 deg / counts 单位后缀）";

        /// <summary>exe 同级参数文件的完整路径（不论该目录是否可写）。</summary>
        public static string ExeDirectoryPath
        {
            get { return Path.Combine(ResolveExeDirectory(), FileName); }
        }

        /// <summary>
        /// exe 所在目录：优先用入口程序集的位置（真正「exe 旁边」），拿不到才退回 AppDomain.BaseDirectory。
        /// GUI / CLI 两种模式下都等于 FurutaPendulum.exe 所在目录。
        /// </summary>
        private static string ResolveExeDirectory()
        {
            try
            {
                System.Reflection.Assembly entry = System.Reflection.Assembly.GetEntryAssembly();
                if (entry != null)
                {
                    string location = entry.Location;
                    if (!string.IsNullOrEmpty(location))
                    {
                        string dir = Path.GetDirectoryName(location);
                        if (!string.IsNullOrEmpty(dir)) return dir;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("解析 exe 目录失败，退回 BaseDirectory：" + DiagText.Describe(ex));
            }
            return AppDomain.CurrentDomain.BaseDirectory ?? string.Empty;
        }

        /// <summary>回退路径：%AppData%\DarraEtherCAT\FurutaPendulum\furuta_params.json。</summary>
        public static string FallbackPath
        {
            get
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(appData))
                    appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(appData ?? string.Empty, FallbackFolder, "FurutaPendulum", FileName);
            }
        }

        /// <summary>
        /// 实际生效的参数文件路径：默认 exe 同级；exe 目录不可写时回退到 <see cref="FallbackPath"/>。
        /// 结果缓存（写探针只在第一次解析时做一次）。
        /// </summary>
        public static string DefaultPath
        {
            get { return ResolveEffectivePath(); }
        }

        /// <summary>
        /// 关于实际路径的说明（回退原因 / 发现旧路径文件）；一切正常时 = null。
        /// UI 状态行、CLI 回执与日志用它明确告诉用户「文件到底在哪」，不静默回退。
        /// </summary>
        public static string EffectivePathNote
        {
            get
            {
                ResolveEffectivePath();
                return _effectiveNote;
            }
        }

        /// <summary>旧位置候选（只用于提示「可从这里导入」，不自动读、不删除）。</summary>
        public static string[] LegacyPaths()
        {
            List<string> list = new List<string>();
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(appData))
            {
                list.Add(Path.Combine(appData, "DarraEtherCAT", "FurutaPendulum", FileName));
                list.Add(Path.Combine(appData, FileName));
            }
            if (!string.IsNullOrEmpty(local) &&
                !string.Equals(local, appData, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(Path.Combine(local, "DarraEtherCAT", "FurutaPendulum", FileName));
            }
            return list.ToArray();
        }

        /// <summary>清掉路径解析缓存（自检 / 换目录后重新探测用）。</summary>
        public static void ResetPathProbe()
        {
            lock (PathGate)
            {
                _effectivePath = null;
                _effectiveNote = null;
            }
        }

        // ---- 默认参数文件的载入结局（只用于「让人看见」，不参与任何控制逻辑）----

        private static readonly object LoadReportGate = new object();
        private static ParamFileLoadReport _lastDefaultFileLoad;

        /// <summary>
        /// 最近一次读「默认参数文件」（<see cref="DefaultPath"/>）的结局；null = 本进程还没读过。
        /// CLI 的 status「参数文件」行与启动日志靠它把「整份拒载、已回落默认」说清楚 ——
        /// 只显示一个路径会让人以为文件里的参数已经生效（存量 theta_switch_rad=0.28 就是实例）。
        /// </summary>
        public static ParamFileLoadReport LastDefaultFileLoad
        {
            get { lock (LoadReportGate) { return _lastDefaultFileLoad; } }
        }

        /// <summary>
        /// 记一笔参数载入结局。只有 path 指向默认参数文件时才记：其它路径（--config 指定的文件）
        /// 本来就不该冒充「status 行显示的那份文件」的状态。失败时 error 必须是完整中文原因。
        /// </summary>
        public static void ReportDefaultFileLoad(string path, bool ok, string error, string note)
        {
            string target = string.IsNullOrEmpty(path) ? DefaultPath : path;
            if (!IsDefaultFile(target))
                return;

            ParamFileLoadOutcome outcome;
            if (ok)
                outcome = ParamFileLoadOutcome.Loaded;
            else
                outcome = File.Exists(target) ? ParamFileLoadOutcome.Rejected : ParamFileLoadOutcome.Missing;

            ParamFileLoadReport report = new ParamFileLoadReport(
                target, outcome,
                ok ? null : (string.IsNullOrEmpty(error) ? "未给出原因" : error),
                ok ? note : null,
                DateTime.UtcNow);
            lock (LoadReportGate) { _lastDefaultFileLoad = report; }
        }

        /// <summary>path 是否就是默认参数文件（全路径、忽略大小写比对；比对失败一律当不是）。</summary>
        private static bool IsDefaultFile(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;
            try
            {
                return string.Equals(
                    Path.GetFullPath(path), Path.GetFullPath(DefaultPath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("参数文件路径比对失败：" + DiagText.Describe(ex));
                return false;
            }
        }

        /// <summary>一次参数文件载入的结局分类（供 status 行 / 启动日志显示，不参与控制逻辑）。</summary>
        public enum ParamFileLoadOutcome
        {
            /// <summary>读出来了；可选段可能有回退（见 <see cref="ParamFileLoadReport.Note"/>）。</summary>
            Loaded,
            /// <summary>文件存在但整份被拒（格式 / 必需段 / 越界），控制层按默认值跑。</summary>
            Rejected,
            /// <summary>文件不存在（首次运行 / 路径变了）。</summary>
            Missing
        }

        /// <summary>默认参数文件的一次载入结局快照，构造后只读。</summary>
        public sealed class ParamFileLoadReport
        {
            public ParamFileLoadReport(string path, ParamFileLoadOutcome outcome, string error, string note,
                DateTime attemptedAtUtc)
            {
                Path = path;
                Outcome = outcome;
                Error = error;
                Note = note;
                AttemptedAtUtc = attemptedAtUtc;
            }

            /// <summary>读的是哪个文件（默认参数文件的完整路径）。</summary>
            public string Path { get; private set; }
            /// <summary>结局：已载入 / 整份拒载 / 文件不存在。</summary>
            public ParamFileLoadOutcome Outcome { get; private set; }
            /// <summary>整份拒载或读失败的中文原因（可能很长）；Loaded 时为 null。</summary>
            public string Error { get; private set; }
            /// <summary>可选段回退 / DENI 不一致等提示；没有则 null。</summary>
            public string Note { get; private set; }
            /// <summary>这次尝试的 UTC 时间。</summary>
            public DateTime AttemptedAtUtc { get; private set; }
        }

        /// <summary>解析并缓存实际路径（含回退说明与旧路径提示）。</summary>
        private static string ResolveEffectivePath()
        {
            lock (PathGate)
            {
                if (!string.IsNullOrEmpty(_effectivePath))
                    return _effectivePath;

                string exePath = ExeDirectoryPath;
                string note = null;
                string chosen;
                string exeDir = Path.GetDirectoryName(exePath);
                if (!string.IsNullOrEmpty(exeDir) && IsDirectoryWritable(exeDir))
                {
                    chosen = exePath;
                }
                else
                {
                    chosen = FallbackPath;
                    note = string.Format(
                        "exe 目录不可写（{0}），参数文件改存 {1}（实际路径就是这条，写盘核验后再显示「已保存」）。",
                        exePath, chosen);
                }

                string legacy = FindLegacyFile(chosen);
                if (!string.IsNullOrEmpty(legacy))
                {
                    string legacyNote = string.Format(
                        "发现旧路径参数文件 {0}：可点「载入参数」从旧路径导入（不会自动删除旧文件）。", legacy);
                    note = string.IsNullOrEmpty(note) ? legacyNote : note + " " + legacyNote;
                }

                _effectiveNote = note;
                _effectivePath = chosen;
                return chosen;
            }
        }

        /// <summary>找第一个存在的旧路径文件（跳过当前生效路径）。</summary>
        private static string FindLegacyFile(string currentPath)
        {
            string[] candidates;
            try
            {
                candidates = LegacyPaths();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("枚举旧参数路径失败：" + DiagText.Describe(ex));
                return null;
            }
            for (int i = 0; i < candidates.Length; i++)
            {
                if (string.Equals(candidates[i], currentPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    if (File.Exists(candidates[i])) return candidates[i];
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("检查旧参数文件失败：" + DiagText.Describe(ex));
                }
            }
            return null;
        }

        /// <summary>
        /// 目录可写探针：在目标目录建一个临时文件再删掉。任何异常都算不可写（不猜）。
        /// 只在首次解析路径时做一次。
        /// </summary>
        public static bool IsDirectoryWritable(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return false;
            string probe = Path.Combine(directory, ".furuta_write_probe_" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(0x20);
                }
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("参数目录写探针失败：" + directory + " " + DiagText.Describe(ex));
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(probe)) File.Delete(probe);
                }
                catch (Exception cleanup)
                {
                    System.Diagnostics.Debug.WriteLine("参数写探针清理失败：" + DiagText.Describe(cleanup));
                }
            }
        }

        /// <summary>
        /// 存三组参数到 path（兼容旧调用）。可选段不会丢：extras 传 null 时保留文件里已有的
        /// pump / identify / soft_limits / calibration / captures，CLI 的 save-config 不会抹掉辨识与捕获历史。
        /// path 传 null / 空 时用 DefaultPath。
        /// deniPath 是保存当时生效的 DENI 路径，只作整定溯源记录写进文件，不参与任何配置。
        /// </summary>
        public static bool Save(string path, PidGains pid, SwingUpParams swing, SafetyLimits limits, string deniPath, out string error)
        {
            return Save(path, pid, swing, limits, deniPath, null, out error);
        }

        /// <summary>
        /// 存三组必需参数 + 可选段（泵 / 辨识 / 软限位 / 标定 / 捕获记录）。
        /// 任一段不合法就整体不写，reason 原样给出。extras 传 null = 保留文件里已有的可选段。
        /// </summary>
        public static bool Save(string path, PidGains pid, SwingUpParams swing, SafetyLimits limits,
            string deniPath, PersistedExtras extras, out string error)
        {
            error = null;
            string reason;
            // 落盘前先按同一份规则补全/校核加速度律增益：调用方传进来的可能是旧结构（新字段全 0），
            // 直接把 0 写进文件，下次加载又得当「未配置」再补一遍。这里写回的始终是运行期生效值。
            // pid 是值参数，这里的修改只影响本函数要写入的那份文档，不改调用方的变量。
            pid.ResolveAccelerationLaw();
            if (!pid.IsValid(out reason))
            {
                error = "平衡增益不合法，未保存：" + reason;
                return false;
            }
            if (!swing.IsValid(out reason))
            {
                error = "起摆参数不合法，未保存：" + reason;
                return false;
            }
            if (!limits.IsValid(out reason))
            {
                error = "安全阈值不合法，未保存：" + reason;
                return false;
            }
            if (extras != null && !extras.IsValid(out reason))
            {
                error = "可选参数段不合法，未保存：" + reason;
                return false;
            }

            string target = string.IsNullOrEmpty(path) ? DefaultPath : path;
            // 可选段合并：新传进来的段覆盖旧文件，缺的段保留旧文件里的（不因一次只改 PID 就抹掉辨识/捕获历史）。
            PersistedExtras existing = null;
            if (File.Exists(target))
            {
                string existingNote;
                if (!TryReadExtrasOnly(target, out existing, out existingNote))
                {
                    // 旧文件读不出可选段：不影响主参数保存，但绝不把「读不出」当成「原来是空的」。
                    // 这里不阻断保存（主参数仍要落盘），只是本次无法保留旧的可选段。
                    System.Diagnostics.Debug.WriteLine("保存时读取旧可选段失败：" + existingNote);
                }
            }
            PersistedExtras extrasToWrite = MergeExtras(existing, extras);
            // soft_limits 与必需段 limits 是同一组摆臂限位的两种口径，加载时 soft_limits 优先。
            // 调用方没给这一段（例如 CLI save-config 只传 limits）时必须按本次要写的 limits 重算：
            // 否则文件里会留下上一次的 soft_limits，下次加载把刚改的限位悄悄改回旧值。
            if (extrasToWrite != null && (extras == null || extras.SoftLimits == null))
            {
                double armCpr = extrasToWrite.Calibration != null ? extrasToWrite.Calibration.ArmCountsPerRev : 0;
                SoftLimitParameters derived = SoftLimitParameters.From(limits, armCpr);
                string derivedReason;
                // 度超出 soft_limits 能表达的范围（±3600°）时不写这一段，加载会退回 limits 段，两段仍然一致。
                extrasToWrite.SoftLimits = derived.IsValid(out derivedReason) ? derived : null;
            }

            string temp = target + ".tmp-" + Environment.TickCount.ToString("X8") + "-" +
                          Guid.NewGuid().ToString("N");
            try
            {
                string dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                ParamDocument doc = new ParamDocument();
                doc.Format = FileFormat;
                doc.UnitConvention = UnitConvention;
                // 溯源记录：写保存当时生效的 DENI 路径；拿不到就不写这个键，不写空串冒充。
                doc.DeniPath = string.IsNullOrEmpty(deniPath) ? null : deniPath;
                doc.Pid = PidDoc.From(pid);
                doc.Swing = SwingDoc.From(swing);
                doc.Limits = LimitsDoc.From(limits);
                DateTime savedAtUtc = DateTime.UtcNow;
                if (extrasToWrite != null)
                {
                    if (extrasToWrite.Pump != null) doc.Pump = PumpDoc.From(extrasToWrite.Pump);
                    if (extrasToWrite.Identify != null) doc.Identify = IdentifyDoc.From(extrasToWrite.Identify);
                    if (extrasToWrite.SoftLimits != null) doc.SoftLimits = SoftLimitDoc.From(extrasToWrite.SoftLimits);
                    if (extrasToWrite.Calibration != null) doc.Calibration = CalibrationDoc.From(extrasToWrite.Calibration);
                    if (extrasToWrite.Captures != null && extrasToWrite.Captures.Count > 0)
                        doc.Captures = CaptureDoc.FromList(extrasToWrite.Captures);
                    extrasToWrite.SavedAtUtc = savedAtUtc;
                }
                doc.SavedAt = FormatTimestamp(savedAtUtc);

                using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false, true, "  "))
                {
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(ParamDocument));
                    serializer.WriteObject(writer, doc);
                    writer.Flush();
                }
                // 原子落位：临时文件写完整再改名，中途崩溃不留半截 JSON，旧文件也还在。
                // 目标已存在时用 File.Replace；网络盘 / 非 NTFS / 被别的进程占着时它会一直失败，
                // 这时退化成「整文件覆盖」（临时文件已完整，覆盖失败也只会保留旧文件，不会写半截）。
                ReplaceWithRetry(temp, target);
                if (extras != null)
                {
                    extras.SavedAtUtc = savedAtUtc;
                    extras.SectionsPresent = true;
                }
                return true;
            }
            catch (Exception ex)
            {
                // 失败也要把半截临时文件收走，别在 exe 同级留垃圾。收不掉就留痕，不空吞。
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception cleanup)
                {
                    System.Diagnostics.Debug.WriteLine("参数临时文件清理失败：" + DiagText.Describe(cleanup));
                }
                error = string.Format("写 {0} 失败：{1}", target, DiagText.Describe(ex));
                return false;
            }
        }

        /// <summary>
        /// 把写完整的临时文件落到目标路径。先试 File.Replace（原子、保留旧文件语义），
        /// 失败重试 3 次（杀软 / 另一个实例短暂占用）；仍失败就整文件覆盖 ——
        /// File.Replace 在网络盘 / 非 NTFS 上会直接抛 IOException，不能让它把保存永远卡死。
        /// 所有失败都保留临时文件直到成功，最后统一清理。
        /// </summary>
        private static void ReplaceWithRetry(string temp, string target)
        {
            Exception last = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (File.Exists(target)) File.Replace(temp, target, null);
                    else File.Move(temp, target);
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                           ex is NotSupportedException || ex is PlatformNotSupportedException)
                {
                    last = ex;
                    System.Threading.Thread.Sleep(20 * (attempt + 1));
                }
            }

            try
            {
                File.Copy(temp, target, true);
                try
                {
                    File.Delete(temp);
                }
                catch (Exception cleanup)
                {
                    System.Diagnostics.Debug.WriteLine("参数临时文件清理失败：" + DiagText.Describe(cleanup));
                }
            }
            catch (Exception copyError)
            {
                throw new IOException(string.Format(
                    "目标 {0} 替换失败（{1}: {2}），整文件覆盖也失败（{3}: {4}）。",
                    target, last == null ? "?" : last.GetType().Name, last == null ? "?" : last.Message,
                    copyError.GetType().Name, copyError.Message), copyError);
            }
        }

        /// <summary>
        /// 从 path 读三组参数（兼容旧调用，不要可选段）。path 传 null / 空 时用 DefaultPath。
        /// 校验按**段**隔离：哪一段不合法只回退那一段，其余段照常生效；起摆段内部逐字段修复，
        /// 只换越界的那一项。每一处回退都写进 deniNote，绝不静默回落。
        /// currentDeniPath 是当前生效的 DENI 路径，只拿来跟文件里的 deniPath 记录比对：
        /// 不一致就把提示放进 deniNote 交给上层显示，绝不拿文件里的值去换 DENI / 切拓扑。
        /// </summary>
        public static bool TryLoad(string path, string currentDeniPath,
            out PidGains pid, out SwingUpParams swing, out SafetyLimits limits,
            out string deniPath, out string deniNote, out string error)
        {
            PersistedExtras extras;
            return TryLoad(path, currentDeniPath, out pid, out swing, out limits, out extras,
                out deniPath, out deniNote, out error);
        }

        /// <summary>
        /// 从 path 读三组必需参数 + 可选段（泵 / 辨识 / 软限位 / 标定 / 捕获记录）。
        /// 段缺失 = 整份不认（格式契约破了，猜下去只会更糟）；段存在但不合法 = **只回退那一段**，
        /// 起摆段内部再逐字段修复（只换越界项），全部写进 note，不让一段历史拖垮整份文件。
        /// 可选段里的 pump / soft_limits 会覆盖 swing / limits 的对应字段（工程口径优先），并在下方注释说明。
        /// </summary>
        public static bool TryLoad(string path, string currentDeniPath,
            out PidGains pid, out SwingUpParams swing, out SafetyLimits limits, out PersistedExtras extras,
            out string deniPath, out string deniNote, out string error)
        {
            pid = PidGains.CreateDefault();
            swing = SwingUpParams.CreateDefault();
            limits = SafetyLimits.CreateDefault();
            extras = null;
            deniPath = null;
            deniNote = null;
            error = null;

            string target = string.IsNullOrEmpty(path) ? DefaultPath : path;
            if (!File.Exists(target))
            {
                error = string.Format(
                    "参数文件不存在：{0}；本次按控制层默认值启动（平衡 PID / 起摆 / 安全阈值 / 软限位 / 标定全部取默认，捕获记录为空）。",
                    target);
                return false;
            }

            ParamDocument doc;
            try
            {
                // DataContractJsonSerializer 不认 BOM（记事本 / 脚本另存会带 BOM，实测还见过 BOM 被写重）。
                // 先按 BOM / 前导空白归一成 UTF-8 文本再喂序列化器，参数文件手改过也能读回。
                byte[] payload = ReadJsonPayload(target);
                using (MemoryStream stream = new MemoryStream(payload.Length))
                {
                    stream.Write(payload, 0, payload.Length);
                    stream.Position = 0;
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(ParamDocument));
                    doc = serializer.ReadObject(stream) as ParamDocument;
                }
            }
            catch (Exception ex)
            {
                error = string.Format(
                    "读 {0} 失败：{1}；本次按控制层默认值启动（文件里的参数一项都没生效）。",
                    target, DiagText.Describe(ex));
                return false;
            }

            if (doc == null)
            {
                error = string.Format(
                    "{0} 里没有可识别的参数内容；本次按控制层默认值启动（文件里的参数一项都没生效）。", target);
                return false;
            }
            if (doc.Format != FileFormat)
            {
                // 格式标记不符 = 整份不认，绝不猜旧字段含义。但必须把「丢了什么、回落到什么」写清楚：
                // 现场只看控件的话，看到的是出厂值，看不出自己调过的参数被整份跳过。
                error = string.Format(
                    "{0} 的格式标记是 {1}，本版只认 {2}：整份参数拒载，文件里出现的段（{3}）全部丢弃，"
                    + "本次按控制层默认值启动（平衡 PID / 起摆 / 安全阈值 / 软限位 / 标定取默认，捕获记录不载入）。",
                    target, doc.Format ?? "(空)", FileFormat, DescribePresentSections(doc));
                return false;
            }
            if (doc.Pid == null || doc.Swing == null || doc.Limits == null)
            {
                List<string> missing = new List<string>();
                if (doc.Pid == null) missing.Add("pid");
                if (doc.Swing == null) missing.Add("swingup");
                if (doc.Limits == null) missing.Add("limits");
                error = string.Format(
                    "{0} 缺必需段（缺：{1}）；文件里出现的段是（{2}）；整份拒载，本次按控制层默认值启动，其余段也未生效。",
                    target, string.Join("、", missing.ToArray()), DescribePresentSections(doc));
                return false;
            }

            PidGains loadedPid = doc.Pid.ToGains();
            // 加速度反馈律增益：旧文件没有这些键（全 0）或值越界 → 按内置默认补齐。
            // 补齐规则只有一份（PidGains.ResolveAccelerationLaw，运行期用的也是它），
            // 但**绝不静默**：下面把「为什么补、补成了什么」写成一条提示交出去。
            bool legacyAccelerationGains = !loadedPid.HasAccelerationLawGains();
            string accelerationGainNote = null;
            if (loadedPid.ResolveAccelerationLaw())
            {
                accelerationGainNote = legacyAccelerationGains
                    ? string.Format(CultureInfo.InvariantCulture,
                        "外环增益是旧版位置映射律参数（kp={0:G} kd={1:G}），与加速度反馈律量纲不同、不可换算，" +
                        "已用默认 Ka={2:G}/Kad={3:G}/Kai={4:G}（Kφ={5:G}、Kφ̇={6:G}、AccMax={7:G} rad/s²、" +
                        "ArmRateMax={8:G} rad/s、Sign={9:0}）；请在 PID 卡里按新律重新整定。",
                        doc.Pid.Kp, doc.Pid.Kd, loadedPid.Ka, loadedPid.Kad, loadedPid.Kai,
                        loadedPid.KPhi, loadedPid.KPhiDot, loadedPid.AccMax, loadedPid.ArmRateMax, loadedPid.Sign)
                    : string.Format(CultureInfo.InvariantCulture,
                        "pid 段的加速度律增益有缺项或越界（Ka 必须 > g/l={0:G}；" +
                        "Kad 需满足阻尼比下限 Kad ≥ 0.1·√(Ka−g/l)（Ka=500 时约 1.7）；" +
                        "Kφ / Kφ̇ / AccMax / ArmRateMax 必须为正；Sign 只接受 ±1），" +
                        "已回落默认 Ka={1:G}/Kad={2:G}/Kai={3:G}/Kφ={4:G}/Kφ̇={5:G}/AccMax={6:G}/" +
                        "ArmRateMax={7:G}/Sign={8:0}；请核对后重新保存。",
                        PidGains.GravityOverPendulumLength, loadedPid.Ka, loadedPid.Kad, loadedPid.Kai,
                        loadedPid.KPhi, loadedPid.KPhiDot, loadedPid.AccMax, loadedPid.ArmRateMax, loadedPid.Sign);
            }
            SwingUpParams loadedSwing = doc.Swing.ToParams();
            SafetyLimits loadedLimits = doc.Limits.ToLimits();

            // 旧版出厂的 J_eq / mgl = 1.0 / 1.0 隐含 ω_n = 1 rad/s（等效摆长 9.81 m），与任何真实摆杆都差
            // 一个数量级：目标能量 2·mgl 会在摆杆几乎没动时就被判"已到顶"，能量泵反向抽能，起摆上不去。
            // 这一对是旧版**默认值**的指纹（不是用户调出来的合理值），照旧值跑等于把起摆整条支路废掉，
            // 所以读到就当未标定处理，换成按等效摆长配好的一对，并如实写进提示里。
            string legacyEnergyNote = null;
            if (loadedLimits.JEq == 1.0 && loadedLimits.Mgl == 1.0)
            {
                SafetyLimits energyDefaults = SafetyLimits.CreateDefault();
                loadedLimits.JEq = energyDefaults.JEq;
                loadedLimits.Mgl = energyDefaults.Mgl;
                legacyEnergyNote = string.Format(
                    CultureInfo.InvariantCulture,
                    "安全段里的能量参数是旧版出厂占位值 J_eq=1/mgl=1 kg·m²·N·m（比值隐含 ω_n=1 rad/s，等效摆长 9.81 m），"
                    + "已换成按等效摆长 l=0.12 m 配好的 J_eq={0:G}/mgl={1:G}（ω_n=√(mgl/J_eq)={2:F4} rad/s）。"
                    + "实测摆杆质量 / 重心距不同时，按 J_eq=m·l²、mgl=m·g·l 成对给，别只改一项。",
                    loadedLimits.JEq, loadedLimits.Mgl, Math.Sqrt(loadedLimits.Mgl / loadedLimits.JEq));
            }

            // 校验失败只回退**出问题的那一段**，绝不因为一段历史字段越界就把整份文件丢掉。
            // 旧口径是「任一组必需参数不合法 = 整份拒载」：参数文件里 theta_switch_rad=0.28（超包线）
            // 与 pump_amplitude_rad_per_s2=0（旧版把它当「未初始化」）两处就足以让用户调好的
            // PID / 软限位 / 标定全部回落出厂值，而提示只有一句「整份拒载」——现场看到的是参数「自己变回去了」。
            // 现在：起摆段**逐字段**修复（只换越界那一项），PID / 安全阈值**逐段**回退，全部写进 notes。
            List<string> notes = new List<string>();
            string reason;

            if (!loadedPid.IsValid(out reason))
            {
                notes.Add("pid 段的平衡增益不合法，已整段回退控制层默认值（其它段照常生效）：" + reason +
                          "；文件里的 pid 段 " + DescribeSection(doc.Pid) +
                          "；回落到 " + DescribeSection(PidDoc.From(PidGains.CreateDefault())));
                loadedPid = PidGains.CreateDefault();
            }

            SwingUpParams resolvedSwing;
            string swingRepair;
            if (loadedSwing.TryResolveInvalidFields(out resolvedSwing, out swingRepair))
            {
                notes.Add("swingup 段有字段越界，已**逐字段**回退出厂值（只换那一项，其它字段照常生效）："
                          + swingRepair + "；文件里的 swingup 段 " + DescribeSection(doc.Swing));
                loadedSwing = resolvedSwing;
            }
            if (!loadedSwing.IsValid(out reason))
            {
                // 逐字段修复后仍不合法 = 分组约束互相打架（例如捕获门的行程预算算不出可用解）。
                // 这时整段回退，并把「文件里写的」与「最终生效的」都摊开给现场看。
                notes.Add("swingup 段逐字段修复后仍不合法，已整段回退控制层默认起摆参数（其它段照常生效）：" + reason +
                          "；文件里的 swingup 段 " + DescribeSection(doc.Swing) +
                          "；回落到 " + DescribeSection(SwingDoc.From(SwingUpParams.CreateDefault())));
                loadedSwing = SwingUpParams.CreateDefault();
            }

            // 软限位单独先查一道输入合理性：旧判据只看 min < max，±62.83 rad（±10 圈）会一路合法通过，
            // 限位形同不存在。超宽值绝不静默接受：写清读到的值 / 判定依据 / 回落值，
            // 并把这一对 φ 回落到控制层默认值，其余安全阈值仍按既有规则校验（不整段丢）。
            if (SafetyLimits.ArmTravelExceedsReasonableLimit(loadedLimits.PhiMinRad, loadedLimits.PhiMaxRad))
            {
                double travelRad = SafetyLimits.ArmTravelRad(loadedLimits.PhiMinRad, loadedLimits.PhiMaxRad);
                double radToDeg = 180.0 / Math.PI;
                SafetyLimits limitsDefault = SafetyLimits.CreateDefault();
                notes.Add(string.Format(CultureInfo.InvariantCulture,
                    "limits 段的软限位超出输入合理性范围：读到的 φ∈[{0:F6},{1:F6}] rad（[{2:F1},{3:F1}]°），" +
                    "单侧行程 {4:F6} rad（{5:F1}°，约 {6:F2} 圈）。判据：单侧行程不得超过 " +
                    "SafetyLimits.MaxReasonableArmTravelRad = {7:F6} rad（{8:F0}°），超过这条上界必然是编码器多圈累加或参数误填，" +
                    "限位会形同不存在；已回落到控制层默认 φ∈[{9:F6},{10:F6}] rad（±{11:F1}°），请按实际需要重填。",
                    loadedLimits.PhiMinRad, loadedLimits.PhiMaxRad,
                    loadedLimits.PhiMinRad * radToDeg, loadedLimits.PhiMaxRad * radToDeg,
                    travelRad, travelRad * radToDeg, travelRad / (2.0 * Math.PI),
                    SafetyLimits.MaxReasonableArmTravelRad, SafetyLimits.MaxReasonableArmTravelRad * radToDeg,
                    limitsDefault.PhiMinRad, limitsDefault.PhiMaxRad, limitsDefault.PhiMaxRad * radToDeg));
                loadedLimits.PhiMinRad = limitsDefault.PhiMinRad;
                loadedLimits.PhiMaxRad = limitsDefault.PhiMaxRad;
            }

            if (!loadedLimits.IsValid(out reason))
            {
                notes.Add("limits 段的安全阈值不合法，已整段回退控制层默认值（其它段照常生效）：" + reason +
                          "；文件里的 limits 段 " + DescribeSection(doc.Limits) +
                          "；回落到 " + DescribeSection(LimitsDoc.From(SafetyLimits.CreateDefault())));
                loadedLimits = SafetyLimits.CreateDefault();
            }

            if (!string.IsNullOrEmpty(accelerationGainNote)) notes.Add(accelerationGainNote);
            if (!string.IsNullOrEmpty(legacyEnergyNote)) notes.Add(legacyEnergyNote);
            PersistedExtras loadedExtras = new PersistedExtras();

            // ---- 标定（先读，软限位的 counts 反推要用它）----
            if (doc.Calibration != null)
            {
                CalibrationParameters calibration = doc.Calibration.ToParameters();
                if (calibration.IsValid(out reason))
                {
                    loadedExtras.Calibration = calibration;
                    // 文件里真有这一段且通过校验：入口恢复构造期标定时只认这个来源。
                    loadedExtras.CalibrationFromFile = true;
                }
                else
                {
                    CalibrationParameters fallbackCalibration = CalibrationParameters.CreateDefault();
                    loadedExtras.Calibration = fallbackCalibration;
                    notes.Add("标定段不合法，已整段回退默认值：" + reason +
                              "；文件里的标定段 " + DescribeSection(doc.Calibration) +
                              "；回落到 " + DescribeSection(CalibrationDoc.From(fallbackCalibration)));
                }
            }
            else
            {
                loadedExtras.Calibration = CalibrationParameters.CreateDefault();
            }

            // ---- 泵参数（工程口径：k_e / 泵幅 deg / 泵频 / 相位 deg）----
            if (doc.Pump != null)
            {
                PumpParameters pump = doc.Pump.ToParameters();
                if (pump.IsValid(out reason))
                {
                    SwingUpParams candidate = loadedSwing;
                    double swingKe = loadedSwing.Ke;
                    pump.ApplyTo(ref candidate);
                    // 泵段是**旧能量泵**口径的工程视图：它的 k_e 与 swingup 段是同一个控制层字段。
                    // 但能量法现在归 swingup 段管，泵段只该负责泵幅 / 泵频 / 相位 —— 否则旧文件里
                    // 那个历史的 pump.ke（台架存的是 1.0）会在载入时**静默盖掉**现场刚调好的 ke
                    // （例如 30），起摆又退回「权限只有一点点」的老状态，而且日志里看不出是谁改的。
                    // 所以：ke 一律以 swingup 段为准，两段不一致就写一条 note 说明忽略了泵段的值。
                    if (ControlMath.IsFinite(swingKe) && swingKe > 0 &&
                        ControlMath.IsFinite(pump.Ke) && pump.Ke > 0 &&
                        Math.Abs(pump.Ke - swingKe) > 1e-9)
                    {
                        candidate.Ke = swingKe;
                        notes.Add(string.Format(CultureInfo.InvariantCulture,
                            "泵段 ke_rad_per_s2_per_j={0:G6} 与 swingup 段的 ke={1:G6} 不一致：按 swingup 段生效"
                            + "（泵段只管泵幅 / 泵频 / 相位，能量增益归 swingup 段）。要改能量增益请改 swingup.ke。",
                            pump.Ke, swingKe));
                    }
                    if (candidate.IsValid(out reason))
                    {
                        loadedSwing = candidate;
                        // 落盘口径也同步成生效值，避免下次保存又把旧的 pump.ke 写回去。
                        pump.Ke = candidate.Ke;
                        loadedExtras.Pump = pump;
                    }
                    else
                    {
                        PumpParameters fallbackPump = PumpParameters.From(loadedSwing);
                        loadedExtras.Pump = fallbackPump;
                        notes.Add("泵参数段换算到控制层后不合法，已整段回退当前 swingup 段的泵字段：" + reason +
                                  "；文件里的泵段 " + DescribeSection(doc.Pump) +
                                  "；回落到 " + DescribeSection(PumpDoc.From(fallbackPump)));
                    }
                }
                else
                {
                    PumpParameters fallbackPump = PumpParameters.From(loadedSwing);
                    loadedExtras.Pump = fallbackPump;
                    notes.Add("泵参数段不合法，已整段回退当前 swingup 段的泵字段：" + reason +
                              "；文件里的泵段 " + DescribeSection(doc.Pump) +
                              "；回落到 " + DescribeSection(PumpDoc.From(fallbackPump)));
                }
            }
            else
            {
                loadedExtras.Pump = PumpParameters.From(loadedSwing);
            }

            // ---- 软限位（度优先；度无效才用 counts + 摆臂每转计数反推）----
            if (doc.SoftLimits != null)
            {
                SoftLimitParameters softLimits = doc.SoftLimits.ToParameters();
                double armCpr = loadedExtras.Calibration == null ? 0 : loadedExtras.Calibration.ArmCountsPerRev;
                double minRad;
                double maxRad;
                if (softLimits.TryResolveRadians(armCpr, out minRad, out maxRad))
                {
                    SafetyLimits candidate = loadedLimits;
                    candidate.PhiMinRad = minRad;
                    candidate.PhiMaxRad = maxRad;
                    if (SafetyLimits.ArmTravelExceedsReasonableLimit(minRad, maxRad))
                    {
                        // soft_limits 段是工程口径的权威段（优先于 limits 段），但它自己超宽时不能把已经归一好的
                        // limits 段再冲掉：写清读到的值 / 依据 / 回落值，并按控制层默认 ±1.8 rad 生效。
                        double travelRad = SafetyLimits.ArmTravelRad(minRad, maxRad);
                        double radToDeg = 180.0 / Math.PI;
                        SafetyLimits limitsDefault = SafetyLimits.CreateDefault();
                        loadedLimits.PhiMinRad = limitsDefault.PhiMinRad;
                        loadedLimits.PhiMaxRad = limitsDefault.PhiMaxRad;
                        loadedExtras.SoftLimits = SoftLimitParameters.From(loadedLimits, armCpr);
                        notes.Add(string.Format(CultureInfo.InvariantCulture,
                            "soft_limits 段换算出的摆臂软限位超出合理行程：读到的 {0:F6}~{1:F6} rad（{2:F1}~{3:F1}°），" +
                            "单侧行程 {4:F6} rad（{5:F1}°，约 {6:F2} 圈）。判据：摆臂单侧行程不得超过 " +
                            "SafetyLimits.MaxReasonableArmTravelRad = {7:F6} rad（{8:F0}°），超过这条包线必然是编码器多圈累加或参数误填，" +
                            "软限位会形同不存在；已回落到控制层默认 φ∈[{9:F6},{10:F6}] rad（±{11:F1}°），请按机械实际行程重填。",
                            minRad, maxRad, minRad * radToDeg, maxRad * radToDeg,
                            travelRad, travelRad * radToDeg, travelRad / (2.0 * Math.PI),
                            SafetyLimits.MaxReasonableArmTravelRad, SafetyLimits.MaxReasonableArmTravelRad * radToDeg,
                            limitsDefault.PhiMinRad, limitsDefault.PhiMaxRad, limitsDefault.PhiMaxRad * radToDeg));
                    }
                    else if (candidate.IsValid(out reason))
                    {
                        // 正常保存时两段同源，不会走到这里；手改文件让两段对不上时先留一条提示再按
                        // soft_limits 生效，不静默覆盖 limits 段里写的值。
                        if (Math.Abs(minRad - loadedLimits.PhiMinRad) > 1e-9 ||
                            Math.Abs(maxRad - loadedLimits.PhiMaxRad) > 1e-9)
                        {
                            notes.Add(string.Format(CultureInfo.InvariantCulture,
                                "soft_limits 与 limits 段的摆臂限位不一致，按 soft_limits 生效：{0:F6}~{1:F6} rad（limits 段写的是 {2:F6}~{3:F6} rad）。",
                                minRad, maxRad, loadedLimits.PhiMinRad, loadedLimits.PhiMaxRad));
                        }
                        loadedLimits = candidate;
                        loadedExtras.SoftLimits = softLimits;
                    }
                    else
                    {
                        SoftLimitParameters fallbackSoft = SoftLimitParameters.From(loadedLimits, armCpr);
                        loadedExtras.SoftLimits = fallbackSoft;
                        notes.Add("软限位段换算到控制层后不合法，已保留 limits 段原值：" + reason +
                                  "；文件里的 soft_limits 段 " + DescribeSection(doc.SoftLimits) +
                                  "；回落到 " + DescribeSection(SoftLimitDoc.From(fallbackSoft)));
                    }
                }
                else
                {
                    SoftLimitParameters fallbackSoft = SoftLimitParameters.From(loadedLimits, armCpr);
                    loadedExtras.SoftLimits = fallbackSoft;
                    notes.Add("软限位段既没有合法角度、也没有可用 counts，已保留 limits 段原值" +
                              "；文件里的 soft_limits 段 " + DescribeSection(doc.SoftLimits) +
                              "；回落到 " + DescribeSection(SoftLimitDoc.From(fallbackSoft)));
                }
            }
            else
            {
                double armCpr = loadedExtras.Calibration == null ? 0 : loadedExtras.Calibration.ArmCountsPerRev;
                loadedExtras.SoftLimits = SoftLimitParameters.From(loadedLimits, armCpr);
            }

            // ---- 辨识结果 ----
            if (doc.Identify != null)
            {
                IdentifyParameters identify = doc.Identify.ToParameters();
                if (identify.IsValid(out reason))
                    loadedExtras.Identify = identify;
                else
                {
                    loadedExtras.Identify = new IdentifyParameters();
                    notes.Add("辨识结果段不合法，已按「未辨识」处理（自然频率 0 / 置信度 0 / 无辨识时间）：" + reason +
                              "；文件里的 identify 段 " + DescribeSection(doc.Identify));
                }
            }
            else
            {
                loadedExtras.Identify = new IdentifyParameters();
            }

            // ---- 捕获记录（逐条校验，坏条目跳过但留痕）----
            loadedExtras.Captures = new List<CaptureRecord>();
            if (doc.Captures != null)
            {
                int skipped = 0;
                List<string> skippedDetails = new List<string>();
                for (int i = 0; i < doc.Captures.Count; i++)
                {
                    CaptureRecord record;
                    string captureError;
                    if (doc.Captures[i].TryToRecord(out record, out captureError))
                        loadedExtras.Captures.Add(record);
                    else
                    {
                        skipped++;
                        // 留前 3 条的具体原因（时间戳 + 哪个字段坏了），再多只报总数，避免刷屏。
                        if (skippedDetails.Count < 3)
                        {
                            string stamp = string.IsNullOrEmpty(doc.Captures[i].Timestamp)
                                ? "无时间戳"
                                : doc.Captures[i].Timestamp;
                            skippedDetails.Add("第 " + (i + 1).ToString(CultureInfo.InvariantCulture) +
                                               " 条[" + stamp + "]：" + captureError);
                        }
                    }
                }
                loadedExtras.Captures.Sort(delegate (CaptureRecord a, CaptureRecord b)
                {
                    return a.TimestampUtc.CompareTo(b.TimestampUtc);
                });
                loadedExtras.ClampCaptures();
                if (skipped > 0)
                {
                    string detail = skippedDetails.Count == 0
                        ? ""
                        : "（" + string.Join("；", skippedDetails.ToArray()) +
                          (skipped > skippedDetails.Count ? "；其余不再列出" : "") + "）";
                    notes.Add("捕获记录有 " + skipped.ToString(CultureInfo.InvariantCulture) +
                              " 条不合法，已跳过" + detail + "。");
                }
            }
            loadedExtras.SavedAtUtc = ParseTimestamp(doc.SavedAt);
            // saved_at 每次保存都会写，不能拿它判断「可选段是否存在」；只看五个真正的可选段。
            loadedExtras.SectionsPresent = doc.Pump != null || doc.Identify != null ||
                                           doc.SoftLimits != null || doc.Calibration != null ||
                                           doc.Captures != null;

            pid = loadedPid;
            swing = loadedSwing;
            limits = loadedLimits;
            extras = loadedExtras;
            deniPath = doc.DeniPath;
            string deniNoteText = DeniPathNote(doc.DeniPath, currentDeniPath);
            if (notes.Count > 0)
            {
                string optionalNote = string.Join("；", notes.ToArray());
                deniNoteText = string.IsNullOrEmpty(deniNoteText) ? optionalNote : deniNoteText + "；" + optionalNote;
            }
            deniNote = deniNoteText;
            return true;
        }

        /// <summary>
        /// 把一段参数序列化成一行 JSON 文本，供加载失败时在日志里写清「哪个字段、什么值」。
        /// 走和参数文件同一个序列化器，键名与文件一致；诊断本身失败只留一句说明，不再抛。
        /// </summary>
        private static string DescribeSection(object section)
        {
            if (section == null)
                return "(缺失)";
            try
            {
                using (MemoryStream stream = new MemoryStream())
                {
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(section.GetType());
                    serializer.WriteObject(stream, section);
                    return Encoding.UTF8.GetString(stream.ToArray());
                }
            }
            catch (Exception ex)
            {
                return "(段内容读出失败：" + DiagText.Describe(ex) + ")";
            }
        }

        /// <summary>列出文件里实际出现的段名，用于整份拒载时说明哪些内容被丢弃。</summary>
        private static string DescribePresentSections(ParamDocument doc)
        {
            List<string> present = new List<string>();
            if (doc.Pid != null) present.Add("pid");
            if (doc.Swing != null) present.Add("swingup");
            if (doc.Limits != null) present.Add("limits");
            if (doc.Pump != null) present.Add("pump");
            if (doc.Identify != null) present.Add("identify");
            if (doc.SoftLimits != null) present.Add("soft_limits");
            if (doc.Calibration != null) present.Add("calibration");
            if (doc.Captures != null && doc.Captures.Count > 0)
                present.Add("captures(" + doc.Captures.Count.ToString(CultureInfo.InvariantCulture) + " 条)");
            return present.Count == 0 ? "无可识别段" : string.Join("、", present.ToArray());
        }

        /// <summary>
        /// 读三组参数但不做 DENI 比对（启动期 --config 载入用，那时连接还没建，没有可比的当前路径）。
        /// </summary>
        public static bool TryLoad(string path, out PidGains pid, out SwingUpParams swing, out SafetyLimits limits, out string error)
        {
            string deniPath;
            string deniNote;
            return TryLoad(path, null, out pid, out swing, out limits, out deniPath, out deniNote, out error);
        }

        /// <summary>
        /// 读参数文件并归一成「无 BOM 的 UTF-8 字节」：
        ///   - UTF-16 LE / BE BOM：按对应编码解码后再转 UTF-8；
        ///   - UTF-8 BOM：可以出现多次（被脚本 / 编辑器重复写过），逐个剥掉；
        ///   - 前导空白：一起剥掉（手改文件常见）。
        /// 实测故障原文：`反序列化对象 ... 时出现错误。遇到意外字符“ï”` —— 就是 BOM 首字节 0xEF 被当正文。
        /// </summary>
        private static byte[] ReadJsonPayload(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (raw.Length >= 2 &&
                ((raw[0] == 0xFF && raw[1] == 0xFE) || (raw[0] == 0xFE && raw[1] == 0xFF)))
            {
                Encoding encoding = raw[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
                string text = encoding.GetString(raw, 2, raw.Length - 2);
                text = text.TrimStart('\uFEFF');
                return new UTF8Encoding(false).GetBytes(text);
            }

            int offset = 0;
            while (offset + 2 < raw.Length &&
                   raw[offset] == 0xEF && raw[offset + 1] == 0xBB && raw[offset + 2] == 0xBF)
            {
                offset += 3;
            }
            while (offset < raw.Length &&
                   (raw[offset] == 0x20 || raw[offset] == 0x09 || raw[offset] == 0x0A || raw[offset] == 0x0D))
            {
                offset++;
            }
            byte[] normalized = new byte[raw.Length - offset];
            Buffer.BlockCopy(raw, offset, normalized, 0, normalized.Length);
            return normalized;
        }

        /// <summary>
        /// 文件里记的 DENI 与当前生效的不是同一个才给提示。两边任一为空就不吭声（没得比，不硬报）。
        /// 只是溯源提醒，不改配置、不切拓扑。
        /// </summary>
        private static string DeniPathNote(string savedDeniPath, string currentDeniPath)
        {
            if (string.IsNullOrEmpty(savedDeniPath) || string.IsNullOrEmpty(currentDeniPath))
                return null;
            if (string.Equals(savedDeniPath, currentDeniPath, StringComparison.OrdinalIgnoreCase))
                return null;
            return string.Format(
                "参数文件记的 DENI 是 {0}，当前生效的是 {1}：这是上次整定的溯源记录，本次仍按当前 DENI 跑，未切换拓扑。",
                savedDeniPath, currentDeniPath);
        }

        /// <summary>
        /// 只读文件里的可选段（保存时用来保留旧段）。走完整 TryLoad，必需段不合法时返回 false，
        /// 由调用方决定是否继续保存主参数；读不出就如实留痕，不假装旧段是空的。
        /// </summary>
        private static bool TryReadExtrasOnly(string path, out PersistedExtras extras, out string note)
        {
            extras = null;
            note = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;
            PidGains pid;
            SwingUpParams swing;
            SafetyLimits limits;
            string deniPath;
            string error;
            bool ok = TryLoad(path, null, out pid, out swing, out limits, out extras,
                out deniPath, out note, out error);
            if (!ok)
            {
                note = error;
                extras = null;
            }
            return ok;
        }

        /// <summary>
        /// 合并可选段：新传入的非空段覆盖旧段，缺的段保留旧段，捕获列表优先用新传入的。
        /// 两边都没有 = null（文件里不写可选段）。
        /// </summary>
        private static PersistedExtras MergeExtras(PersistedExtras existing, PersistedExtras incoming)
        {
            if (incoming == null && (existing == null || !existing.SectionsPresent))
            {
                // 旧格式文件 + 调用方不传可选段（CLI save-config）：保持旧文件原样，不凭空补写默认段。
                return null;
            }
            PersistedExtras merged = new PersistedExtras();
            merged.Pump = incoming != null && incoming.Pump != null
                ? incoming.Pump
                : (existing != null ? existing.Pump : null);
            merged.Identify = incoming != null && incoming.Identify != null
                ? incoming.Identify
                : (existing != null ? existing.Identify : null);
            merged.SoftLimits = incoming != null && incoming.SoftLimits != null
                ? incoming.SoftLimits
                : (existing != null ? existing.SoftLimits : null);
            merged.Calibration = incoming != null && incoming.Calibration != null
                ? incoming.Calibration
                : (existing != null ? existing.Calibration : null);
            if (incoming != null && incoming.Captures != null)
                merged.Captures = new List<CaptureRecord>(incoming.Captures);
            else if (existing != null && existing.Captures != null)
                merged.Captures = new List<CaptureRecord>(existing.Captures);
            else
                merged.Captures = new List<CaptureRecord>();
            merged.ClampCaptures();
            return merged;
        }

        /// <summary>UTC 时间戳统一走 ISO-8601（"o" 往返格式），不用 /Date(ms)/ 这种难读格式。</summary>
        private static string FormatTimestamp(DateTime? value)
        {
            if (!value.HasValue) return null;
            return value.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        }

        private static DateTime? ParseTimestamp(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            DateTime parsed;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsed))
                return parsed;
            return null;
        }

        // ==================== JSON 载荷 ====================

        [DataContract]
        private sealed class ParamDocument
        {
            [DataMember(Name = "format", Order = 0)]
            public string Format;

            [DataMember(Name = "unit_convention", Order = 1)]
            public string UnitConvention;

            /// <summary>整定溯源记录：保存当时生效的 DENI 路径。只记录，读回也不拿它切拓扑。</summary>
            [DataMember(Name = "deniPath", Order = 2, EmitDefaultValue = false)]
            public string DeniPath;

            [DataMember(Name = "pid", Order = 3)]
            public PidDoc Pid;

            [DataMember(Name = "swingup", Order = 4)]
            public SwingDoc Swing;

            [DataMember(Name = "limits", Order = 5)]
            public LimitsDoc Limits;

            /// <summary>能量泵工程口径（k_e / 泵幅 deg / 泵频 / 相位 deg）。读回时覆盖 swingup 段的泵字段。</summary>
            [DataMember(Name = "pump", Order = 6, EmitDefaultValue = false)]
            public PumpDoc Pump;

            /// <summary>系统辨识结果。没有结果时不写这一段。</summary>
            [DataMember(Name = "identify", Order = 7, EmitDefaultValue = false)]
            public IdentifyDoc Identify;

            /// <summary>软限位（deg 权威 + counts 派生）。读回时覆盖 limits 段的 PhiMin/PhiMax。</summary>
            [DataMember(Name = "soft_limits", Order = 8, EmitDefaultValue = false)]
            public SoftLimitDoc SoftLimits;

            /// <summary>机器标定（摆杆每转计数 / 摆臂每转计数）。</summary>
            [DataMember(Name = "calibration", Order = 9, EmitDefaultValue = false)]
            public CalibrationDoc Calibration;

            /// <summary>最近 20 次整圈捕获记录（按时间先后，含关键点）。</summary>
            [DataMember(Name = "captures", Order = 10, EmitDefaultValue = false)]
            public List<CaptureDoc> Captures;

            /// <summary>最后一次成功保存的时间（ISO-8601 UTC）。只作显示与溯源。</summary>
            [DataMember(Name = "saved_at", Order = 11, EmitDefaultValue = false)]
            public string SavedAt;
        }

        /// <summary>
        /// 平衡控制律增益。字段单位：
        /// 加速度律 Ka/Kad/Kai [rad/s² per rad 或 rad/s]、Kφ/Kφ̇ [rad/s² per rad 或 rad/s]、
        /// AccMax [rad/s²]、ArmRateMax [rad/s]、Sign 无量纲（±1）；
        /// 内环 KpPhi/KiPhi/KdPhi [rad/rad]、[1/s]、[s]；TdLpMs [ms]，Out/MaxIntegral [rad]，OutRateLimit [rad/s]，DeadBand [rad]。
        /// <para>
        /// kp/ki/kd 是**历史字段**（旧摆臂位置映射律），只为旧文件往返保留，控制律不读取。
        /// </para>
        /// </summary>
        [DataContract]
        private sealed class PidDoc
        {
            [DataMember(Name = "kp", Order = 0)] public double Kp;
            [DataMember(Name = "ki", Order = 1)] public double Ki;
            [DataMember(Name = "kd", Order = 2)] public double Kd;
            [DataMember(Name = "kp_phi", Order = 3)] public double KpPhi;
            [DataMember(Name = "ki_phi", Order = 4)] public double KiPhi;
            [DataMember(Name = "kd_phi", Order = 5)] public double KdPhi;
            [DataMember(Name = "td_lp_ms", Order = 6)] public double TdLpMs;
            [DataMember(Name = "out_min_rad", Order = 7)] public double OutMin;
            [DataMember(Name = "out_max_rad", Order = 8)] public double OutMax;
            [DataMember(Name = "out_rate_rad_per_s", Order = 9)] public double OutRateLimit;
            [DataMember(Name = "max_integral_rad", Order = 10)] public double MaxIntegral;
            [DataMember(Name = "deadband_rad", Order = 11)] public double DeadBand;
            // 加速度反馈律（当前生效）。旧文件没有这 8 个键，读出来是 0 = 未配置，由加载裁决补齐。
            [DataMember(Name = "ka", Order = 12)] public double Ka;
            [DataMember(Name = "kad", Order = 13)] public double Kad;
            [DataMember(Name = "kai", Order = 14)] public double Kai;
            [DataMember(Name = "k_phi_acc", Order = 15)] public double KPhiAcc;
            [DataMember(Name = "k_phi_dot_acc", Order = 16)] public double KPhiDotAcc;
            [DataMember(Name = "acc_max_rad_per_s2", Order = 17)] public double AccMax;
            [DataMember(Name = "arm_rate_max_rad_per_s", Order = 18)] public double ArmRateMax;
            [DataMember(Name = "sign", Order = 19)] public double Sign;

            public static PidDoc From(PidGains g)
            {
                PidDoc d = new PidDoc();
                d.Kp = g.Kp;
                d.Ki = g.Ki;
                d.Kd = g.Kd;
                d.KpPhi = g.KpPhi;
                d.KiPhi = g.KiPhi;
                d.KdPhi = g.KdPhi;
                d.TdLpMs = g.TdLpMs;
                d.OutMin = g.OutMin;
                d.OutMax = g.OutMax;
                d.OutRateLimit = g.OutRateLimit;
                d.MaxIntegral = g.MaxIntegral;
                d.DeadBand = g.DeadBand;
                d.Ka = g.Ka;
                d.Kad = g.Kad;
                d.Kai = g.Kai;
                d.KPhiAcc = g.KPhi;
                d.KPhiDotAcc = g.KPhiDot;
                d.AccMax = g.AccMax;
                d.ArmRateMax = g.ArmRateMax;
                d.Sign = g.Sign;
                return d;
            }

            public PidGains ToGains()
            {
                PidGains g = new PidGains();
                g.Kp = Kp;
                g.Ki = Ki;
                g.Kd = Kd;
                g.KpPhi = KpPhi;
                g.KiPhi = KiPhi;
                g.KdPhi = KdPhi;
                g.TdLpMs = TdLpMs;
                g.OutMin = OutMin;
                g.OutMax = OutMax;
                g.OutRateLimit = OutRateLimit;
                g.MaxIntegral = MaxIntegral;
                g.DeadBand = DeadBand;
                g.Ka = Ka;
                g.Kad = Kad;
                g.Kai = Kai;
                g.KPhi = KPhiAcc;
                g.KPhiDot = KPhiDotAcc;
                g.AccMax = AccMax;
                g.ArmRateMax = ArmRateMax;
                g.Sign = Sign;
                return g;
            }
        }

        /// <summary>
        /// 起摆参数。字段单位：TargetEnergyGain 无量纲，Ke [rad/s² per J]，AMax/PumpAmplitude [rad/s²]，
        /// KPhi [1/s²]，KPhiDot [1/s]，PumpFrequencyHz [Hz]，Theta/PhiSwitch [rad]，OmegaSwitch [rad/s]，TimeoutMs [ms]。
        /// Capture* 是捕获门联合判据：模幅值上限 [rad]、每模幅值所需摆臂行程 [rad/rad]、行程裕量 [rad]、
        /// 逆速行程折算 [s]、臂速上限 [rad/s]、摆杆固有角频率 [rad/s]。
        /// </summary>
        [DataContract]
        private sealed class SwingDoc
        {
            [DataMember(Name = "target_energy_gain", Order = 0)] public double TargetEnergyGain;
            [DataMember(Name = "ke_rad_per_s2_per_j", Order = 1)] public double Ke;
            [DataMember(Name = "amax_rad_per_s2", Order = 2)] public double AMax;
            [DataMember(Name = "kphi_per_s2", Order = 3)] public double KPhi;
            [DataMember(Name = "kphidot_per_s", Order = 4)] public double KPhiDot;
            [DataMember(Name = "pump_amplitude_rad_per_s2", Order = 5)] public double PumpAmplitude;
            [DataMember(Name = "pump_frequency_hz", Order = 6)] public double PumpFrequencyHz;
            [DataMember(Name = "theta_switch_rad", Order = 7)] public double ThetaSwitchRad;
            [DataMember(Name = "omega_switch_rad_per_s", Order = 8)] public double OmegaSwitchRadPerSec;
            [DataMember(Name = "phi_switch_rad", Order = 9)] public double PhiSwitchRad;
            [DataMember(Name = "switch_hold_cycles", Order = 10)] public int SwitchHoldCycles;
            [DataMember(Name = "timeout_ms", Order = 11)] public int TimeoutMs;
            [DataMember(Name = "pump_phase_offset_rad", Order = 12)] public double PumpPhaseOffsetRad;
            // 捕获门联合判据（不稳定模态幅值 + 摆臂行程预算）。旧参数文件没有这 6 个键，读出来是 0 = 未配置，
            // 由控制层按内置默认补齐（SwingUpParams.CreateDefault），不能因为缺键拒载整份文件。
            [DataMember(Name = "capture_mode_amplitude_max_rad", Order = 13)] public double CaptureModeAmplitudeMaxRad;
            [DataMember(Name = "capture_stroke_per_mode_rad", Order = 14)] public double CaptureStrokePerModeRad;
            [DataMember(Name = "capture_stroke_margin_rad", Order = 15)] public double CaptureStrokeMarginRad;
            [DataMember(Name = "capture_adverse_rate_stroke_sec", Order = 16)] public double CaptureAdverseRateStrokeSec;
            [DataMember(Name = "capture_arm_rate_limit_rad_per_s", Order = 17)] public double CaptureArmRateLimitRadPerSec;
            [DataMember(Name = "capture_pendulum_rate_rad_per_s", Order = 18)] public double CapturePendulumRateRadPerSec;

            public static SwingDoc From(SwingUpParams p)
            {
                SwingDoc d = new SwingDoc();
                d.TargetEnergyGain = p.TargetEnergyGain;
                d.Ke = p.Ke;
                d.AMax = p.AMax;
                d.KPhi = p.KPhi;
                d.KPhiDot = p.KPhiDot;
                d.PumpAmplitude = p.PumpAmplitude;
                d.PumpFrequencyHz = p.PumpFrequencyHz;
                d.ThetaSwitchRad = p.ThetaSwitchRad;
                d.OmegaSwitchRadPerSec = p.OmegaSwitchRadPerSec;
                d.PhiSwitchRad = p.PhiSwitchRad;
                d.SwitchHoldCycles = p.SwitchHoldCycles;
                d.TimeoutMs = p.TimeoutMs;
                d.PumpPhaseOffsetRad = p.PumpPhaseOffsetRad;
                d.CaptureModeAmplitudeMaxRad = p.CaptureModeAmplitudeMaxRad;
                d.CaptureStrokePerModeRad = p.CaptureStrokePerModeRad;
                d.CaptureStrokeMarginRad = p.CaptureStrokeMarginRad;
                d.CaptureAdverseRateStrokeSec = p.CaptureAdverseRateStrokeSec;
                d.CaptureArmRateLimitRadPerSec = p.CaptureArmRateLimitRadPerSec;
                d.CapturePendulumRateRadPerSec = p.CapturePendulumRateRadPerSec;
                return d;
            }

            public SwingUpParams ToParams()
            {
                SwingUpParams p = new SwingUpParams();
                p.TargetEnergyGain = TargetEnergyGain;
                p.Ke = Ke;
                p.AMax = AMax;
                p.KPhi = KPhi;
                p.KPhiDot = KPhiDot;
                p.PumpAmplitude = PumpAmplitude;
                p.PumpFrequencyHz = PumpFrequencyHz;
                p.ThetaSwitchRad = ThetaSwitchRad;
                p.OmegaSwitchRadPerSec = OmegaSwitchRadPerSec;
                p.PhiSwitchRad = PhiSwitchRad;
                p.SwitchHoldCycles = SwitchHoldCycles;
                p.TimeoutMs = TimeoutMs;
                p.PumpPhaseOffsetRad = PumpPhaseOffsetRad;
                // 缺失（旧文件）= 0 = 未配置，保持 0 交给控制层按内置默认补齐，这里不擅自填默认值。
                p.CaptureModeAmplitudeMaxRad = CaptureModeAmplitudeMaxRad;
                p.CaptureStrokePerModeRad = CaptureStrokePerModeRad;
                p.CaptureStrokeMarginRad = CaptureStrokeMarginRad;
                p.CaptureAdverseRateStrokeSec = CaptureAdverseRateStrokeSec;
                p.CaptureArmRateLimitRadPerSec = CaptureArmRateLimitRadPerSec;
                p.CapturePendulumRateRadPerSec = CapturePendulumRateRadPerSec;
                return p;
            }
        }

        /// <summary>
        /// 安全阈值。字段单位：ThetaTrip/ThetaLost/PhiErr/PhiMin/PhiMax [rad]，OmegaArmMax [rad/s]，JEq [kg·m²]，Mgl [N·m]。
        /// </summary>
        [DataContract]
        private sealed class LimitsDoc
        {
            [DataMember(Name = "theta_trip_rad", Order = 0)] public double ThetaTripRad;
            [DataMember(Name = "theta_lost_rad", Order = 1)] public double ThetaLostRad;
            [DataMember(Name = "phi_err_max_rad", Order = 2)] public double PhiErrMaxRad;
            [DataMember(Name = "phi_min_rad", Order = 3)] public double PhiMinRad;
            [DataMember(Name = "phi_max_rad", Order = 4)] public double PhiMaxRad;
            [DataMember(Name = "omega_arm_max_rad_per_s", Order = 5)] public double OmegaArmMaxRadPerSec;
            [DataMember(Name = "jeq_kg_m2", Order = 6)] public double JEq;
            [DataMember(Name = "mgl_n_m", Order = 7)] public double Mgl;
            // 耦合比 r/l（无量纲）。缺这一段 / 缺这个键 = 未标定（0），旧参数文件照读，不报错。
            [DataMember(Name = "radius_ratio", Order = 8)] public double RadiusRatio;

            public static LimitsDoc From(SafetyLimits s)
            {
                LimitsDoc d = new LimitsDoc();
                d.ThetaTripRad = s.ThetaTripRad;
                d.ThetaLostRad = s.ThetaLostRad;
                d.PhiErrMaxRad = s.PhiErrMaxRad;
                d.PhiMinRad = s.PhiMinRad;
                d.PhiMaxRad = s.PhiMaxRad;
                d.OmegaArmMaxRadPerSec = s.OmegaArmMaxRadPerSec;
                d.JEq = s.JEq;
                d.Mgl = s.Mgl;
                d.RadiusRatio = s.RadiusRatio;
                return d;
            }

            public SafetyLimits ToLimits()
            {
                SafetyLimits s = new SafetyLimits();
                s.ThetaTripRad = ThetaTripRad;
                s.ThetaLostRad = ThetaLostRad;
                s.PhiErrMaxRad = PhiErrMaxRad;
                s.PhiMinRad = PhiMinRad;
                s.PhiMaxRad = PhiMaxRad;
                s.OmegaArmMaxRadPerSec = OmegaArmMaxRadPerSec;
                s.JEq = JEq;
                s.Mgl = Mgl;
                s.RadiusRatio = RadiusRatio;
                return s;
            }
        }

        /// <summary>
        /// 能量泵工程口径。泵幅用「等效摆臂角幅值 [deg]」保存，避免把加速度幅当成角度看；
        /// 换算关系 A_rad = A_acc / (2πf)²，读回时按 pump_hz 还原成控制层的 rad/s²。
        /// </summary>
        [DataContract]
        private sealed class PumpDoc
        {
            [DataMember(Name = "ke_rad_per_s2_per_j", Order = 0)] public double Ke;
            [DataMember(Name = "pump_amp_deg", Order = 1)] public double PumpAmpDeg;
            [DataMember(Name = "pump_hz", Order = 2)] public double PumpHz;
            [DataMember(Name = "phase_offset_deg", Order = 3)] public double PhaseOffsetDeg;

            public static PumpDoc From(PumpParameters p)
            {
                PumpDoc d = new PumpDoc();
                d.Ke = p.Ke;
                d.PumpAmpDeg = p.PumpAmpDeg;
                d.PumpHz = p.PumpHz;
                d.PhaseOffsetDeg = p.PhaseOffsetDeg;
                return d;
            }

            public PumpParameters ToParameters()
            {
                PumpParameters p = new PumpParameters();
                p.Ke = Ke;
                p.PumpAmpDeg = PumpAmpDeg;
                p.PumpHz = PumpHz;
                p.PhaseOffsetDeg = PhaseOffsetDeg;
                return p;
            }
        }

        /// <summary>
        /// 系统辨识结果。NaN 不直接进 JSON：用 has_* 标志 + 0 值表达「不可辨识」，
        /// 读回时再还原成 NaN，避免不同 JSON 序列化器对 NaN 的写法不一致。
        /// </summary>
        [DataContract]
        private sealed class IdentifyDoc
        {
            [DataMember(Name = "natural_freq_hz", Order = 0)] public double NaturalFreqHz;
            [DataMember(Name = "damping_zeta", Order = 1)] public double DampingZeta;
            [DataMember(Name = "has_damping_zeta", Order = 2)] public bool HasDampingZeta;
            [DataMember(Name = "theta_offset_deg", Order = 3)] public double ThetaOffsetDeg;
            [DataMember(Name = "has_theta_offset", Order = 4)] public bool HasThetaOffset;
            [DataMember(Name = "catch_rate_limit_deg_per_s", Order = 5)] public double CatchRateLimitDegPerSec;
            [DataMember(Name = "has_catch_rate_limit", Order = 6)] public bool HasCatchRateLimit;
            [DataMember(Name = "confidence", Order = 7)] public double Confidence;
            [DataMember(Name = "identified_at", Order = 8, EmitDefaultValue = false)] public string IdentifiedAt;
            [DataMember(Name = "ke_source", Order = 9, EmitDefaultValue = false)] public string KeSource;
            [DataMember(Name = "half_period_samples", Order = 10)] public int HalfPeriodSamples;
            [DataMember(Name = "extrema_samples", Order = 11)] public int ExtremaSamples;
            [DataMember(Name = "capture_samples", Order = 12)] public int CaptureSamples;
            [DataMember(Name = "recommended_pump_hz", Order = 13)] public double RecommendedPumpHz;
            [DataMember(Name = "recommended_pump_amp_deg", Order = 14)] public double RecommendedPumpAmpDeg;
            [DataMember(Name = "has_recommended_pump_amp", Order = 15)] public bool HasRecommendedPumpAmp;
            [DataMember(Name = "recommended_ke", Order = 16)] public double RecommendedKe;

            public static IdentifyDoc From(IdentifyParameters p)
            {
                IdentifyDoc d = new IdentifyDoc();
                d.NaturalFreqHz = p.NaturalFreqHz;
                d.HasDampingZeta = !double.IsNaN(p.DampingZeta) && ControlMath.IsFinite(p.DampingZeta);
                d.DampingZeta = d.HasDampingZeta ? p.DampingZeta : 0;
                d.HasThetaOffset = !double.IsNaN(p.ThetaOffsetDeg) && ControlMath.IsFinite(p.ThetaOffsetDeg);
                d.ThetaOffsetDeg = d.HasThetaOffset ? p.ThetaOffsetDeg : 0;
                d.HasCatchRateLimit = !double.IsNaN(p.CatchRateLimitDegPerSec) &&
                                      ControlMath.IsFinite(p.CatchRateLimitDegPerSec);
                d.CatchRateLimitDegPerSec = d.HasCatchRateLimit ? p.CatchRateLimitDegPerSec : 0;
                d.Confidence = p.Confidence;
                d.IdentifiedAt = FormatTimestamp(p.IdentifiedAtUtc);
                d.KeSource = string.IsNullOrEmpty(p.KeSource) ? null : p.KeSource;
                d.HalfPeriodSamples = p.HalfPeriodSamples;
                d.ExtremaSamples = p.ExtremaSamples;
                d.CaptureSamples = p.CaptureSamples;
                d.RecommendedPumpHz = p.RecommendedPumpHz;
                d.RecommendedPumpAmpDeg = p.RecommendedPumpAmpDeg;
                d.HasRecommendedPumpAmp = p.HasRecommendedPumpAmp;
                d.RecommendedKe = p.RecommendedKe;
                return d;
            }

            public IdentifyParameters ToParameters()
            {
                IdentifyParameters p = new IdentifyParameters();
                p.NaturalFreqHz = NaturalFreqHz;
                p.DampingZeta = HasDampingZeta ? DampingZeta : double.NaN;
                p.ThetaOffsetDeg = HasThetaOffset ? ThetaOffsetDeg : double.NaN;
                p.CatchRateLimitDegPerSec = HasCatchRateLimit ? CatchRateLimitDegPerSec : double.NaN;
                p.Confidence = Confidence;
                p.IdentifiedAtUtc = ParseTimestamp(IdentifiedAt);
                p.KeSource = KeSource;
                p.HalfPeriodSamples = HalfPeriodSamples;
                p.ExtremaSamples = ExtremaSamples;
                p.CaptureSamples = CaptureSamples;
                p.RecommendedPumpHz = RecommendedPumpHz;
                p.RecommendedPumpAmpDeg = RecommendedPumpAmpDeg;
                p.HasRecommendedPumpAmp = HasRecommendedPumpAmp;
                p.RecommendedKe = RecommendedKe;
                return p;
            }
        }

        /// <summary>软限位：度是权威值，counts 是按摆臂每转计数派生的展示/反推值。</summary>
        [DataContract]
        private sealed class SoftLimitDoc
        {
            [DataMember(Name = "min_counts", Order = 0)] public int MinCounts;
            [DataMember(Name = "max_counts", Order = 1)] public int MaxCounts;
            [DataMember(Name = "min_deg", Order = 2)] public double MinDeg;
            [DataMember(Name = "max_deg", Order = 3)] public double MaxDeg;

            public static SoftLimitDoc From(SoftLimitParameters p)
            {
                SoftLimitDoc d = new SoftLimitDoc();
                d.MinCounts = p.MinCounts;
                d.MaxCounts = p.MaxCounts;
                d.MinDeg = p.MinDeg;
                d.MaxDeg = p.MaxDeg;
                return d;
            }

            public SoftLimitParameters ToParameters()
            {
                SoftLimitParameters p = new SoftLimitParameters();
                p.MinCounts = MinCounts;
                p.MaxCounts = MaxCounts;
                p.MinDeg = MinDeg;
                p.MaxDeg = MaxDeg;
                return p;
            }
        }

        /// <summary>机器标定。摆杆每转计数是控制层 θ 标定；摆臂每转计数是界面换算假设值；减速比用于下次启动构造控制层。</summary>
        [DataContract]
        private sealed class CalibrationDoc
        {
            [DataMember(Name = "pendulum_cpr", Order = 0)] public double PendulumCpr;
            [DataMember(Name = "arm_counts_per_rev", Order = 1)] public int ArmCountsPerRev;
            [DataMember(Name = "arm_gear_ratio", Order = 2, EmitDefaultValue = false)] public double ArmGearRatio;
            /// <summary>摆臂零点（原始 0x6064 计数）。has_arm_zero_count 才表示设过；旧文件缺键 = 未设定。</summary>
            [DataMember(Name = "arm_zero_count", Order = 3, EmitDefaultValue = false)] public int ArmZeroCount;
            [DataMember(Name = "has_arm_zero_count", Order = 4, EmitDefaultValue = false)] public bool HasArmZeroCount;

            public static CalibrationDoc From(CalibrationParameters p)
            {
                CalibrationDoc d = new CalibrationDoc();
                d.PendulumCpr = p.PendulumCpr;
                d.ArmCountsPerRev = p.ArmCountsPerRev;
                d.ArmGearRatio = p.ArmGearRatio;
                d.ArmZeroCount = p.ArmZeroCount;
                d.HasArmZeroCount = p.HasArmZeroCount;
                return d;
            }

            public CalibrationParameters ToParameters()
            {
                CalibrationParameters p = new CalibrationParameters();
                p.PendulumCpr = PendulumCpr;
                p.ArmCountsPerRev = ArmCountsPerRev;
                // 旧文件没有这个键（DataMember 缺省 = 0）：按无减速 1.0 处理，不把 0 当合法减速比。
                p.ArmGearRatio = ArmGearRatio > 0 ? ArmGearRatio : 1.0;
                p.ArmZeroCount = ArmZeroCount;
                p.HasArmZeroCount = HasArmZeroCount;
                return p;
            }
        }

        /// <summary>
        /// 一次整圈捕获记录。旧字段（caught / hold_sec / fell / release_*）保留用于读回旧文件；
        /// 新字段带 has_valid / has_release 标志 —— 旧文件缺这些键时按旧口径解释，绝不把旧记录误判成新语义。
        /// </summary>
        [DataContract]
        private sealed class CaptureDoc
        {
            [DataMember(Name = "timestamp", Order = 0, EmitDefaultValue = false)] public string Timestamp;
            [DataMember(Name = "started_at", Order = 1, EmitDefaultValue = false)] public string StartedAt;
            [DataMember(Name = "has_release", Order = 2)] public bool HasRelease;
            [DataMember(Name = "release_theta_deg", Order = 3)] public double ReleaseThetaDeg;
            [DataMember(Name = "release_omega_rad_per_s", Order = 4)] public double ReleaseOmegaRadPerSec;
            [DataMember(Name = "valid", Order = 5)] public bool Valid;
            [DataMember(Name = "has_valid", Order = 6)] public bool HasValid;
            [DataMember(Name = "invalid_reason", Order = 7, EmitDefaultValue = false)] public string InvalidReason;
            [DataMember(Name = "start_theta_deg", Order = 8)] public double StartThetaDeg;
            [DataMember(Name = "start_pendulum_count", Order = 9)] public int StartPendulumCount;
            [DataMember(Name = "lift_sec", Order = 10)] public double LiftSeconds;
            [DataMember(Name = "rev_sec", Order = 11)] public double RevolutionSeconds;
            [DataMember(Name = "sweep_deg", Order = 12)] public double SweepDeg;
            [DataMember(Name = "max_sweep_deg", Order = 13)] public double MaxSweepDeg;
            [DataMember(Name = "lift_sign", Order = 14)] public int LiftSign;
            [DataMember(Name = "max_omega_rad_per_s", Order = 15)] public double MaxOmegaRadPerSec;
            [DataMember(Name = "max_dev_deg", Order = 16)] public double MaxDeviationDeg;
            [DataMember(Name = "key_points", Order = 17, EmitDefaultValue = false)] public List<KeyPointDoc> KeyPoints;
            [DataMember(Name = "caught", Order = 18)] public bool Caught;
            [DataMember(Name = "hold_sec", Order = 19)] public double HoldSeconds;
            [DataMember(Name = "capture_delay_sec", Order = 20)] public double CaptureDelaySeconds;
            [DataMember(Name = "has_capture_delay", Order = 21)] public bool HasCaptureDelay;
            [DataMember(Name = "fell", Order = 22)] public bool Fell;

            public static CaptureDoc From(CaptureRecord r)
            {
                CaptureDoc d = new CaptureDoc();
                d.Timestamp = FormatTimestamp(r.TimestampUtc);
                d.StartedAt = FormatTimestamp(r.StartTimestampUtc);
                d.HasRelease = ControlMath.IsFinite(r.ReleaseThetaDeg);
                d.ReleaseThetaDeg = d.HasRelease ? r.ReleaseThetaDeg : 0;
                d.ReleaseOmegaRadPerSec = d.HasRelease && ControlMath.IsFinite(r.ReleaseOmegaRadPerSec)
                    ? r.ReleaseOmegaRadPerSec
                    : 0;
                d.Valid = r.Valid;
                d.HasValid = true;
                d.InvalidReason = string.IsNullOrEmpty(r.InvalidReason) ? null : r.InvalidReason;
                d.StartThetaDeg = r.StartThetaDeg;
                d.StartPendulumCount = r.StartPendulumCount;
                d.LiftSeconds = r.LiftSeconds;
                d.RevolutionSeconds = r.RevolutionSeconds;
                d.SweepDeg = r.SweepDeg;
                d.MaxSweepDeg = r.MaxSweepDeg;
                d.LiftSign = r.LiftSign;
                d.MaxOmegaRadPerSec = r.MaxOmegaRadPerSec;
                d.MaxDeviationDeg = r.MaxDeviationDeg;
                d.KeyPoints = KeyPointDoc.FromList(r.KeyPoints);
                // 旧口径字段跟随新语义写（读旧程序的调用方至少能看到「有效/无效」与整圈耗时）。
                d.Caught = r.Caught;
                d.HoldSeconds = r.HoldSeconds;
                d.HasCaptureDelay = !double.IsNaN(r.CaptureDelaySeconds) && ControlMath.IsFinite(r.CaptureDelaySeconds);
                d.CaptureDelaySeconds = d.HasCaptureDelay ? r.CaptureDelaySeconds : 0;
                d.Fell = r.Fell;
                return d;
            }

            public bool TryToRecord(out CaptureRecord record, out string error)
            {
                record = default(CaptureRecord);
                error = null;
                DateTime? timestamp = ParseTimestamp(Timestamp);
                if (!timestamp.HasValue)
                {
                    error = "timestamp 缺失或无法解析";
                    return false;
                }
                if (!ControlMath.IsFinite(HoldSeconds) || !ControlMath.IsFinite(MaxDeviationDeg) ||
                    HoldSeconds < 0 || MaxDeviationDeg < 0)
                {
                    error = "保持时长 / 最大偏离不合法（非有限数或负值）";
                    return false;
                }

                // 旧文件没有 has_valid：按旧口径 valid = caught，且释放值一定存在。
                bool hasValid = HasValid;
                bool valid = HasValid ? Valid : Caught;
                bool hasRelease = HasValid ? HasRelease : true;
                if (hasRelease &&
                    (!ControlMath.IsFinite(ReleaseThetaDeg) || !ControlMath.IsFinite(ReleaseOmegaRadPerSec)))
                {
                    error = "释放角 / 角速度含非有限数";
                    return false;
                }
                if (!ControlMath.IsFinite(LiftSeconds) || !ControlMath.IsFinite(RevolutionSeconds) ||
                    !ControlMath.IsFinite(SweepDeg) || !ControlMath.IsFinite(MaxSweepDeg) ||
                    !ControlMath.IsFinite(MaxOmegaRadPerSec) || !ControlMath.IsFinite(MaxDeviationDeg))
                {
                    error = "整圈统计字段含非有限数";
                    return false;
                }

                record.TimestampUtc = timestamp.Value.ToUniversalTime();
                record.StartTimestampUtc = ParseTimestamp(StartedAt) ?? record.TimestampUtc;
                record.ReleaseThetaDeg = hasRelease ? ReleaseThetaDeg : double.NaN;
                record.ReleaseOmegaRadPerSec = hasRelease ? ReleaseOmegaRadPerSec : double.NaN;
                record.Valid = valid;
                record.Caught = valid;
                record.InvalidReason = valid
                    ? null
                    : (string.IsNullOrEmpty(InvalidReason) ? "未绕满一整圈" : InvalidReason);
                record.StartThetaDeg = ControlMath.IsFinite(StartThetaDeg) ? StartThetaDeg : 0;
                record.StartPendulumCount = StartPendulumCount;
                record.LiftSeconds = LiftSeconds < 0 ? 0 : LiftSeconds;
                record.RevolutionSeconds = RevolutionSeconds < 0 ? 0 : RevolutionSeconds;
                record.HoldSeconds = HoldSeconds;
                record.SweepDeg = SweepDeg;
                record.MaxSweepDeg = MaxSweepDeg;
                record.LiftSign = LiftSign == 0 ? 1 : LiftSign;
                record.MaxOmegaRadPerSec = MaxOmegaRadPerSec;
                record.MaxDeviationDeg = MaxDeviationDeg;
                record.CaptureDelaySeconds = HasCaptureDelay && ControlMath.IsFinite(CaptureDelaySeconds) &&
                                             CaptureDelaySeconds >= 0
                    ? CaptureDelaySeconds
                    : double.NaN;
                // 新记录不按最大偏离推「跌倒」：整圈本来就会跑到 180° 偏离，旧推导会把有效记录误标成跌倒。
                record.Fell = hasValid
                    ? Fell
                    : (Fell || MaxDeviationDeg > CaptureSession.FallRad * (180.0 / Math.PI));
                record.KeyPoints = KeyPointDoc.ToArray(KeyPoints);
                return true;
            }

            public static List<CaptureDoc> FromList(List<CaptureRecord> records)
            {
                List<CaptureDoc> list = new List<CaptureDoc>();
                if (records == null)
                    return list;
                int skip = records.Count > PersistedExtras.CaptureRecordLimit
                    ? records.Count - PersistedExtras.CaptureRecordLimit
                    : 0;
                for (int i = skip; i < records.Count; i++)
                    list.Add(From(records[i]));
                return list;
            }
        }

        /// <summary>
        /// 整圈捕获的一个关键点。键名用短名（一次记录最多 24 点 × 20 条），单位在 <see cref="CaptureKeyPoint"/> 注释里。
        /// </summary>
        [DataContract]
        private sealed class KeyPointDoc
        {
            [DataMember(Name = "t", Order = 0)] public double TimeSeconds;
            [DataMember(Name = "k", Order = 1)] public int Kind;
            [DataMember(Name = "theta", Order = 2)] public double ThetaDeg;
            [DataMember(Name = "sweep", Order = 3)] public double SweepDeg;
            [DataMember(Name = "w", Order = 4)] public double Omega;
            [DataMember(Name = "a", Order = 5)] public double Alpha;
            [DataMember(Name = "arm", Order = 6)] public double ArmDeg;
            [DataMember(Name = "armw", Order = 7)] public double ArmOmega;
            [DataMember(Name = "deriv", Order = 8)] public bool HasDerivative;

            public static List<KeyPointDoc> FromList(CaptureKeyPoint[] points)
            {
                if (points == null || points.Length == 0)
                    return null;
                List<KeyPointDoc> list = new List<KeyPointDoc>(points.Length);
                int count = points.Length > CaptureRecord.MaxKeyPoints + 2
                    ? CaptureRecord.MaxKeyPoints + 2
                    : points.Length;
                for (int i = 0; i < count; i++)
                {
                    KeyPointDoc d = new KeyPointDoc();
                    d.TimeSeconds = points[i].TimeSeconds;
                    d.Kind = (int)points[i].Kind;
                    d.ThetaDeg = points[i].ThetaDeg;
                    d.SweepDeg = points[i].SweepDeg;
                    d.Omega = points[i].OmegaRadPerSec;
                    d.Alpha = points[i].AlphaRadPerSec2;
                    d.ArmDeg = points[i].ArmDeg;
                    d.ArmOmega = points[i].ArmOmegaRadPerSec;
                    d.HasDerivative = points[i].HasDerivative;
                    list.Add(d);
                }
                return list;
            }

            public static CaptureKeyPoint[] ToArray(List<KeyPointDoc> docs)
            {
                if (docs == null || docs.Count == 0)
                    return null;
                List<CaptureKeyPoint> points = new List<CaptureKeyPoint>(docs.Count);
                for (int i = 0; i < docs.Count && points.Count < CaptureRecord.MaxKeyPoints + 2; i++)
                {
                    KeyPointDoc d = docs[i];
                    if (d == null) continue;
                    if (!ControlMath.IsFinite(d.TimeSeconds) || !ControlMath.IsFinite(d.ThetaDeg) ||
                        !ControlMath.IsFinite(d.SweepDeg) || !ControlMath.IsFinite(d.Omega) ||
                        !ControlMath.IsFinite(d.Alpha) || !ControlMath.IsFinite(d.ArmDeg) ||
                        !ControlMath.IsFinite(d.ArmOmega))
                        continue;
                    if (d.Kind < (int)CaptureKeyPointKind.Start || d.Kind > (int)CaptureKeyPointKind.End)
                        continue;
                    CaptureKeyPoint p = new CaptureKeyPoint();
                    p.TimeSeconds = d.TimeSeconds;
                    p.Kind = (CaptureKeyPointKind)d.Kind;
                    p.ThetaDeg = d.ThetaDeg;
                    p.SweepDeg = d.SweepDeg;
                    p.OmegaRadPerSec = d.Omega;
                    p.AlphaRadPerSec2 = d.Alpha;
                    p.ArmDeg = d.ArmDeg;
                    p.ArmOmegaRadPerSec = d.ArmOmega;
                    p.HasDerivative = d.HasDerivative;
                    points.Add(p);
                }
                return points.Count == 0 ? null : points.ToArray();
            }
        }
    }
}
