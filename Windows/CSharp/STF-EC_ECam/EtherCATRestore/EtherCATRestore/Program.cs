// Darra EtherCAT Master C# 调用案例 (STF-EC 多轴步进 状态恢复)
// 主站状态: OP  从站数量: 由 config.deni 决定 (本仓不随附, 需用主站 GUI 从真实从站扫描导出)
//
// 本程序加载 config.deni 把全部 STF-EC 从站恢复到 OP 状态, 逐轴最小 PDO 循环示例。
// config.deni 需用主站 GUI 扫描真实 STF-EC 从站后导出, 放在本目录 (见同目录说明文件)。

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using DarraEtherCAT_Master;
using static DarraEtherCAT_Master.LogCategory;

namespace EtherCATRestore
{
    // STF-EC 默认 PDO 分配 (RxPDO 0x1600~0x1603 / TxPDO 0x1A00~0x1A03)
    // 字段顺序必须与 PDO 条目顺序逐字节一致

    // 从站 1: STF-EC - 输出 PDO (29 字节)
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Slave1_OutputPDO
    {
        public ushort ControlWord;          // Control Word 0x6040:0
        public sbyte ModesOfOperation;      // Modes of Operation 0x6060:0
        public int TargetPosition;          // Target Position 0x607A:0
        public uint ProfileVelocity;        // Profile Velocity 0x6081:0
        public uint ProfileAcceleration;    // Profile Acceleration 0x6083:0
        public uint ProfileDeceleration;    // Profile Deceleration 0x6084:0
        public int TargetVelocity;          // Target Velocity 0x60FF:0
        public uint PhysicalOutputs;        // Physical outputs 0x60FE:1
        public ushort TouchProbeFunction;   // Touch probe function 0x60B8:0
    }

    // STF-EC - 输入 PDO (35 字节, 与 config.deni 实测逐字节一致)
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Slave1_InputPDO
    {
        public ushort ErrorCode;                // Error Code 0x603F:0
        public ushort StatusWord;               // Status Word 0x6041:0
        public sbyte ModesOfOperationDisplay;   // Modes of Operation Display 0x6061:0
        public int PositionActualValue;         // Position Actual Value 0x6064:0
        public int VelocityActualValue;         // Velocity Actual Value 0x606C:0
        public uint DigitalInputs;              // Digital Inputs 0x60FD:0
        public ushort TouchProbeStatus;         // Touch probe status 0x60B9:0
        public int TouchProbe1PosValue;         // Touch probe pos1 pos 0x60BA:0
        public int TouchProbe1NegValue;         // Touch probe pos1 neg 0x60BB:0
        public int TouchProbe2PosValue;         // Touch probe pos2 pos 0x60BC:0
        public int TouchProbe2NegValue;         // Touch probe pos2 neg 0x60BD:0
    }

    class Program
    {
        static DarraEtherCAT master;
        static volatile bool running = true;

        // DENI 默认路径: 先看当前目录 (直接跑 exe / dotnet run 的常见姿势), 再看 exe 目录
        // (csproj 会把 config.deni 复制到输出目录)。两处都没有就返回当前目录路径, 报错信息里看得见。
        static string ResolveDefaultDeniPath()
        {
            string cwd = Path.Combine(Directory.GetCurrentDirectory(), "config.deni");
            if (File.Exists(cwd)) return cwd;
            string exeDir = Path.Combine(AppContext.BaseDirectory, "config.deni");
            if (File.Exists(exeDir)) return exeDir;
            return cwd;
        }

        static void Main(string[] args)
        {
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; running = false; };

            try
            {
                // 从命令行参数或默认路径加载 DENI 配置
                string deniPath = args.Length > 0 ? args[0] : ResolveDefaultDeniPath();
                if (!File.Exists(deniPath))
                    throw new FileNotFoundException($"配置文件不存在: {deniPath} (请用主站 GUI 扫描 STF-EC 后导出 config.deni, 放到本目录或编译输出目录)");

                // 流式 API 初始化主站
                // SetENI: 加载 DENI 配置 (包含网口、从站、DC、启动参数等)
                // EnableAutoStartup: 自动配置 DENI 中未覆盖的从站
                // Build: 执行初始化，扫描从站
                // 如需覆盖 DENI 中的网口，在 SetENI 之后调用 .SetNetwork("网口名称")
                var result = new DarraEtherCAT()
                    .SetENI(deniPath)
                    .EnableAutoStartup()
                    .Build();
                if (!result.Success) throw new Exception($"主站初始化失败: {result.Message}");
                master = result;
                Console.WriteLine($"主站初始化完成, 从站数量: {master.SlaveCount}");

                // ── 事件注册 (在状态转换前注册，确保捕获转换过程中的事件) ──
                master.Events.StateChanged += (s, e) =>
                    Console.WriteLine($"[状态] 主站: {e.OldState} → {e.NewState}");
                master.Events.SlaveStateChanged += (masterIdx, slaveIdx, oldState, newState) =>
                    Console.WriteLine($"[状态] 从站{slaveIdx}: {oldState} → {newState}");
                master.Events.EmergencyEventDetailed += (s, e) =>
                    Console.WriteLine($"[紧急] 从站{e.SlaveIndex} 错误码: 0x{e.ErrorCode:X4} 寄存器: 0x{e.ErrorReg:X4}");
                master.Events.SlaveOffline += (slaveIdx) =>
                    Console.WriteLine($"[离线] 从站{slaveIdx} 已断开");
                master.Events.SlaveOnline += (slaveIdx) =>
                    Console.WriteLine($"[上线] 从站{slaveIdx} 已恢复");
                master.Events.PDOFrameLoss += (masterIdx, group, consecutive, total) =>
                    Console.WriteLine($"[丢帧] 组{group} 连续丢帧: {consecutive}, 累计: {total}");

                // ── 日志监听 ──
                // 只递增式打印新增条目: 每次 Updated 都整表重印 = O(n²) 刷屏 (历史越长越慢)。
                DarraEtherCAT.Logs.SetFilter(LogCategory.Error, LogCategory.Warning, LogCategory.Message);
                int processedLogs = DarraEtherCAT.Logs.Count;
                DarraEtherCAT.Logs.Updated += () =>
                {
                    try
                    {
                        var logs = DarraEtherCAT.Logs;
                        int total = logs.Count;
                        if (processedLogs > total) processedLogs = 0;   // 日志被清空: 从头再来
                        for (int li = processedLogs; li < total; li++)
                            Console.WriteLine($"[日志] {logs[li]}");
                        processedLogs = total;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[日志] 读取异常: {ex.GetType().Name}: {ex.Message}");
                    }
                };

                // ── 状态转换 (DENI 中的启动参数在状态转换时自动应用) ──
                if (!master.SetState(EcState.PreOp)) throw new Exception("切换到 PreOp 失败");
                Console.WriteLine("  → PreOp 完成");
                if (!master.SetState(EcState.SafeOp)) throw new Exception("切换到 SafeOp 失败");
                Console.WriteLine("  → SafeOp 完成");
                if (!master.SetState(EcState.OP)) throw new Exception("切换到 OP 失败");
                Console.WriteLine("  → OP 完成");
                Console.WriteLine($"主站已进入 OP 状态");

                // PDO 读写循环 (逐轴) — 只读输入映像, 每次按从站索引取 ref (指向共享内存), 不驱动电机。
                int n = master.SlaveCount;
                Console.WriteLine($"进入 PDO 循环, 共 {n} 轴, 总线周期 {master.LoopCycle}ns (Ctrl+C 退出)...\n");
                var printClock = Stopwatch.StartNew();
                while (running)
                {
                    // 每满 1s 打印一次各轴状态字 / 错误码 / 实际位置 (只读)。
                    // 用 Stopwatch 计时而不是数 tick: Thread.Sleep(1) 在 Windows 上通常 1~16ms, 数 tick 会把"每秒"拖成十几秒。
                    if (printClock.ElapsedMilliseconds >= 1000)
                    {
                        printClock.Restart();
                        for (int i = 0; i < n; i++)
                        {
                            try
                            {
                                var slave = master.Slaves[i];
                                // 掉站时 I 区保留的是掉站前最后一帧, InputsMapping 会抛 PdoInputStaleException。
                                // 先判 IsLost 跳过, 保证一个轴掉线不会打断其余轴的监视。
                                if (slave.IsLost) { Console.WriteLine($"  轴{i + 1}: 掉站 (跳过陈旧输入映像)"); continue; }
                                ref readonly var input = ref slave.PDO.InputsMapping<Slave1_InputPDO>();
                                Console.WriteLine($"  轴{i + 1}: SW=0x{input.StatusWord:X4} Err=0x{input.ErrorCode:X4} Pos={input.PositionActualValue}");
                            }
                            catch (PdoInputStaleException) { Console.WriteLine($"  轴{i + 1}: 输入映像陈旧 (从站离线), 跳过"); }
                            catch (Exception ex) { Console.WriteLine($"  轴{i + 1}: 读取失败 {ex.GetType().Name}: {ex.Message}"); }
                        }
                    }
                    // 示例: 驱动某轴 (按 CiA402 状态机递推 ControlWord 0x06->0x07->0x0F)
                    // ref var output = ref master.Slaves[0].PDO.OutputsMapping<Slave1_OutputPDO>();
                    // output.ControlWord = 0x0F; output.ModesOfOperation = 8; output.TargetPosition = ...;
                    Thread.Sleep(1);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n错误: {ex.Message}");
            }
            finally
            {
                master?.Stop();
                master?.Close();
                master?.Dispose();
                Console.WriteLine("主站已关闭");
            }
        }
    }
}
