namespace RobotToolChanger.Cli
{
    /// <summary>
    /// 退出码表（唯一真相）。脚本判据直接读这里，help 文案也从这里渲染，不允许各处写字面量。
    ///
    /// 前 4 个非 0 码对应本案例的 4 类冒烟输入，互不相同：
    ///   缺配置 = 3、配置未知键 = 4、配置内容非法（含重复槽位）= 5、命令行未知开关 = 2。
    /// </summary>
    internal static class ExitCodes
    {
        /// <summary>成功；--help / --version 也走这里（帮助文本是正常输出，不是错误）。</summary>
        public const int Ok = 0;

        /// <summary>未分类的运行期异常（代码 bug 或 IO 异常兜底）。</summary>
        public const int General = 1;

        /// <summary>命令行参数错：未知开关、开关缺值、值不合法、未知命令。</summary>
        public const int InvalidArguments = 2;

        /// <summary>配置缺失：找不到 tool_changer.json / --config 指定的文件。</summary>
        public const int ConfigMissing = 3;

        /// <summary>配置里出现本案例不认识的键（fail closed：拼错的键名不会被静默忽略）。</summary>
        public const int ConfigUnknownKey = 4;

        /// <summary>配置内容非法：JSON 解析失败、format 不符、槽位/从站/alias 重复、字段越界等。</summary>
        public const int ConfigInvalid = 5;

        /// <summary>连接或命令执行失败（Build 失败、DENI 缺失、写工具输出失败等）。</summary>
        public const int RunFailed = 6;

        /// <summary>安全联锁锁存，动作被拒绝（模块丢失 / 身份不符 / 跟随误差 / 急停）。</summary>
        public const int Interlock = 7;

        /// <summary>当前状态不允许该动作（例如未使能就 arm start、未连接就 rescan）。</summary>
        public const int StateRejected = 8;

        /// <summary>Ctrl+C 中断。</summary>
        public const int Cancelled = 130;

        /// <summary>
        /// 内部哨兵：命令层用它表示"会话要求退出"（quit / exit）。它<b>不是</b>进程退出码，
        /// 入口必须翻译成 <see cref="Ok"/>；放进本表只为让退出码相关常量只有一处定义。
        /// </summary>
        public const int Quit = -1;
    }
}
