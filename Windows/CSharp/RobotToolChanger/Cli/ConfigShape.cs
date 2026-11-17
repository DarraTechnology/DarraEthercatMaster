using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace RobotToolChanger.Cli
{
    /// <summary>
    /// 配置文件形状守卫：只回答一个问题——"这个 JSON 里有没有本案例不认识的键"。
    ///
    /// 为什么必须有这一层：底层 <c>ToolChangerConfig.TryLoad</c> 用 DataContractJsonSerializer，
    /// 会把未声明的键<b>静默丢弃</b>。工具快换的配置里出现拼错的键（比如 <c>armSlave</c> 少了个 s、
    /// <c>toolSlots</c> 写成 <c>slots</c> 的近义词），后果是"配置没生效却报加载成功"——
    /// 现场极难查。本类按 fail closed 把这类键挑出来，让程序拒绝启动而不是带半套配置跑。
    ///
    /// 职责边界：本类只判形状（键名 / 节点类型），不判取值语义；取值校验仍在 ToolChangerConfig。
    /// 键名表与 <c>ToolChangerConfigDto</c> 的 [DataMember] 一一对应，改 DTO 时同步改这里。
    /// </summary>
    internal static class ConfigShape
    {
        private static readonly HashSet<string> RootKeys = Set(
            "format", "deni", "nic", "armSlaves", "amplitudeCounts", "minPositionCounts", "maxPositionCounts",
            "frequencyHz", "rampSeconds",
            "followingErrorLimitCounts", "supervisorPeriodMs", "autoRescan", "autoRescanIntervalMs",
            "slots", "modules");

        private static readonly HashSet<string> SlotKeys = Set("slot", "slave", "alias", "registration");

        private static readonly HashSet<string> ModuleKeys = Set(
            "kind", "vendorId", "productCode", "minRevision", "inputBytes", "outputBytes",
            "inputs", "outputs", "sdoConfig");

        private static readonly HashSet<string> InputFieldKeys = Set("name", "offset", "type");

        private static readonly HashSet<string> OutputFieldKeys = Set("name", "offset", "type", "safeValue");

        private static readonly HashSet<string> SdoKeys = Set("index", "subIndex", "value", "description", "required");

        /// <summary>
        /// 校验形状。
        /// <paramref name="unknownKey"/> = true 表示发现不认识的键（退出码 4）；
        /// false 表示是别的形状问题（解析失败 / 节点类型不对），交给 ToolChangerConfig 走退出码 5。
        /// </summary>
        public static bool TryValidate(string path, out string error, out bool unknownKey)
        {
            error = null;
            unknownKey = false;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "配置文件路径为空。";
                return false;
            }

            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex)
            {
                error = "配置文件路径非法：" + Describe(ex);
                return false;
            }
            if (!File.Exists(full))
            {
                error = "配置文件不存在：" + full;
                return false;
            }

            string text;
            try { text = File.ReadAllText(full, Encoding.UTF8); }
            catch (Exception ex)
            {
                error = "配置文件读失败：" + Describe(ex);
                return false;
            }

            object graph;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                graph = serializer.DeserializeObject(text);
            }
            catch (Exception ex)
            {
                error = "配置 JSON 解析失败：" + Describe(ex);
                return false;
            }

            var unknown = new List<string>();
            var shape = new List<string>();
            WalkObject("根节点", graph, RootKeys, unknown, shape);
            WalkChildArrays(graph, unknown, shape);

            if (unknown.Count > 0)
            {
                unknownKey = true;
                error = "配置里有 " + unknown.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个本案例不认识的键（拼错的键名不会生效，整体拒绝加载）：\n  "
                    + string.Join("\n  ", unknown.ToArray())
                    + "\n合法键见 tool_changer.sample.json。";
                return false;
            }
            if (shape.Count > 0)
            {
                error = "配置节点类型不对：\n  " + string.Join("\n  ", shape.ToArray());
                return false;
            }
            return true;
        }

        /// <summary>根节点下的两个数组：slots / modules；modules 再带 inputs / outputs / sdoConfig。</summary>
        private static void WalkChildArrays(object graph, List<string> unknown, List<string> shape)
        {
            var root = graph as IDictionary<string, object>;
            if (root == null) return;

            object slotsValue;
            if (TryGet(root, "slots", out slotsValue))
                WalkArray("slots", slotsValue, SlotKeys, null, unknown, shape);

            object modulesValue;
            if (TryGet(root, "modules", out modulesValue))
                WalkArray("modules", modulesValue, ModuleKeys, ModuleChildren, unknown, shape);
        }

        /// <summary>模块节点里再套的三个数组。</summary>
        private static void ModuleChildren(string modulePath, object module, List<string> unknown, List<string> shape)
        {
            var map = module as IDictionary<string, object>;
            if (map == null) return;

            object inputs;
            if (TryGet(map, "inputs", out inputs))
                WalkArray(modulePath + ".inputs", inputs, InputFieldKeys, null, unknown, shape);
            object outputs;
            if (TryGet(map, "outputs", out outputs))
                WalkArray(modulePath + ".outputs", outputs, OutputFieldKeys, null, unknown, shape);
            object sdo;
            if (TryGet(map, "sdoConfig", out sdo))
                WalkArray(modulePath + ".sdoConfig", sdo, SdoKeys, null, unknown, shape);
        }

        private delegate void ChildWalker(string path, object node, List<string> unknown, List<string> shape);

        private static void WalkArray(string path, object value, HashSet<string> keys,
            ChildWalker children, List<string> unknown, List<string> shape)
        {
            var array = value as object[];
            if (array == null)
            {
                shape.Add(path + " 应当是数组。");
                return;
            }
            for (int i = 0; i < array.Length; i++)
            {
                string itemPath = path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                if (!(array[i] is IDictionary<string, object>))
                {
                    shape.Add(itemPath + " 应当是对象。");
                    continue;
                }
                WalkObject(itemPath, array[i], keys, unknown, shape);
                if (children != null) children(itemPath, array[i], unknown, shape);
            }
        }

        private static void WalkObject(string path, object value, HashSet<string> keys,
            List<string> unknown, List<string> shape)
        {
            var map = value as IDictionary<string, object>;
            if (map == null)
            {
                shape.Add(path + " 应当是对象。");
                return;
            }
            foreach (KeyValuePair<string, object> pair in map)
            {
                if (keys.Contains(pair.Key)) continue;
                unknown.Add(path + " 的 \"" + pair.Key + "\"");
            }
        }

        private static bool TryGet(IDictionary<string, object> map, string key, out object value)
        {
            if (map.TryGetValue(key, out value) && value != null) return true;
            value = null;
            return false;
        }

        private static HashSet<string> Set(params string[] keys)
        {
            return new HashSet<string>(keys, StringComparer.Ordinal);
        }

        private static string Describe(Exception ex)
        {
            return ex == null ? "未知异常" : ex.GetType().Name + ": " + ex.Message;
        }
    }
}
