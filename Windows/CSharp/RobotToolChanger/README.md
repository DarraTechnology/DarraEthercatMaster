# 机器人末端工具快换 (Robot Tool Changer)

六轴机器人末端在运行中更换工具模块（夹爪 / 真空吸盘 / 力控 / 焊枪等）：每个工具槽位是一个可插拔
EtherCAT 从站，主站自动识别模块、核对身份与模块目录、校验 PDO 字节数、下发安全输出与启动 SDO；
全部槽位就绪后机器人才允许启动轨迹。模块丢失、身份不符、配置失败或 WKC 亏空会**锁存安全联锁**，
机器人**保持位置**等待操作员确认，而不是继续带载运行。

> **本样例定位**：**安全联锁型工具快换** —— 模块异常 = 锁存 + `HoldPosition`（轨迹停、CSP 目标冻结、伺服保持使能），
> 并包含模块身份/型号目录/PDO/SDO 配置和机器人 CiA402 CSP 运动。

> **当前源码状态（2026-11-15）**：`Control/` 控制层（配置、槽位、身份、安全联锁、机器人轴）+ 程序入口 `Program.cs`
> + `Ui/` 界面 + `Cli/` 命令行 + `tool_changer.sample.json` 示例配置全部入库，Debug / Release 双配置均已产出
> `bin\x64\{Debug,Release}\net472\RobotToolChanger.exe`（`--help` 退出码 0，缺配置 3、未知 JSON 键 4、重复槽位 5、未知开关 2）。
> 2026-11-15 补齐四项运动安全：每轴行程限位门、运行期 `0x6061` CSP 复查、急停 QuickStop 有界序列、`0x603F` 驱动错误码判据。
> 本文件同时充当 `SafetyInterlock.cs` 注释中引用的“README §安全策略”。

---

## 控制层结构 (`Control/`)

| 文件 | 职责 |
|------|------|
| `ToolChangerConfig.cs` | `tool_changer.json` 加载与完整校验（格式 `robot_tool_changer.v1`，任一项不合法整体拒载） |
| `ToolChangerSession.cs` | 连接/Build、Hot-Connect 或 `IsOptional` 登记、槽位监督线程、身份与 profile、自动/手动重扫、WKC 基线、安全锁存 |
| `SlotState.cs` | `EngineState` / `SlotPhase` / `SafetyTrigger` 与 UI/CLI 共用的不可变快照 |
| `ModuleIdentity.cs` | 从站身份（VID/PID/REV/SN/Alias）；区分“同型号”与“同一件模块” |
| `SafetyInterlock.cs` | 唯一一套安全联锁：`Latch` / `TryAcknowledge` / `EnsureMotionAllowed` |
| `RobotArmController.cs` | CiA402 CSP 机器人轴：`Configure` / `EnableAll` / `StartTrajectory` / `HoldPosition` / `EmergencyStop` |
| `DiagnosticLog.cs` | 异步落盘诊断日志（有界队列，丢弃计数可观测） |

角色边界：`ToolChangerSession` 不直接判模块身份细节，`RobotArmController` 不碰工具槽位，`SafetyInterlock`
不读 SDK —— 每件事只有一处实现，UI/CLI 只读同一份快照。

> **时间基准**：演示轨迹由 `RobotArmController` 挂在 SDK 的 PDO 周期同步回调
> （`master.Events.ProcessDataCyclicSync`，PDO 线程内直接执行）上，**逐总线周期**推进。
> 轨迹相位 = 回调次数 × `master.LoopCycle`，周期值只读自 SDK，不写死拍长；也不是硬实时隔离证明。
> 回调只做"读 PDO 内存 → 算目标 → 写 0x607A"，字符串/日志/SDO/文件 IO 都在非实时管家线程。

## 安全策略（§安全策略）

1. **模块丢失**：锁存 `ModuleLost` 并 `HoldPosition` —— 轨迹立即停，CSP 目标冻结在最后一拍目标，
   伺服**保持使能**。不贸然断电：带载六轴断电可能下坠/撞击，保持位置给操作员撤离时间。
2. **身份不符 / 换件 / 未登记型号**：锁存 `ModuleMismatch`。身份判定：
   SII 身份与 CoE `0x1018` 交叉校验；`SameModule` 在序列号可读时要求 SN 相等，否则只能证明“同型号”。
3. **模块配置失败**：PDO 字节数不符 / 安全输出写入失败 / SDO 写入失败 → 锁存 `ModuleConfigFailed`。
4. **WKC 亏空**：实测聚合 WKC 连续 3 拍低于**配置期基线** → 锁存 `WkcDeficit`。
   按 R1：不下调 `expected_wkc`、不停 OP；0 站可达也不归因链路断。
5. **行程限位门**：`arm start` 前逐轴校验本次目标包络 `Home ± amplitudeCounts` 是否落在
   `[minPositionCounts, maxPositionCounts]` 内（`Home` = 使能/启动时刻的实际位置）。越界 → **拒绝启动并指出轴号、请求范围、允许范围**；
   `minPositionCounts`/`maxPositionCounts` 未配置 → **拒绝启动并提示“未配置行程限位”**（默认即启用校验，不猜机械行程、不夹取到限位）。
6. **机器人轴异常**：掉线 / 驱动故障 / 使能丢失 / 运行期模式丢失 → 锁存并保持位置。
   - 驱动故障判据 = 状态字 bit3 **或 `0x603F != 0`**（后者补“驱动器报错但状态字未进 Fault”的盲区，如 `0x7500` / `0x8611`）；
     `0x603F` 读失败（SDK 哨兵 `0xFFFF`）不等于“无错误”，该轴退化为只靠状态字判据并在日志里说明。
   - 运行期复查 `0x6061`（actual mode）：不是 CSP → 锁存 `ModeRejected` + `HoldPosition`，**从此不再写目标位置**
     （锁存直到 `arm enable` 重新回读确认 CSP；不在运行中自动恢复写目标，避免模式丢失期间驱动被别的模式带动后位置回跳）。
     N 的依据：`0x6061` 映射进 TxPDO 时读值是纯内存 → **每个总线周期**复查；未映射时一次 SDO 往返 → 按
     `ModeRecheckMs`（250 ms）折算成 `N = 250ms × 1e6 / master.LoopCycle` 个周期节流（默认 1 ms 周期 → 250 拍）。
     `0x603F` 在 SDK 里固定是 SDO 读，按 `DriveErrorCodeRecheckMs`（500 ms）同样折算（默认 → 500 拍）。
     跟随误差去抖窗 `FollowingErrorConfirmMs`（30 ms，默认 → 30 拍）也按同一公式折算。周期值只来自 `master.LoopCycle`。
   - **跟随误差超限**连续 N 个总线周期 → 锁存并升级 `EmergencyStop`（N = `FollowingErrorConfirmMs` 30 ms 折算，默认 1 ms 周期 → 30 拍）。
   - `EmergencyStop` 序列：`0x0002` QuickStop → **有界等待**状态字进 QuickStopActive（预算 1 s）→ `0x0000` DisableVoltage。
     事实边界：若驱动器把 QuickStop 配置成“立即断使能”（`0x605A=1/2`，不存在 QuickStopActive 中间态），
     等待立即结束，实际等价于“立即断压、无斜坡”；日志按实测轴数如实记录，不写成“斜坡一定生效”。
7. **复位**：只有“所有槽位就绪 + 机器人轴健康”才允许 `TryAcknowledge`；复位后机器人仍处于保持位置，
   必须再显式 `arm enable`（重新确认 CSP）→ `arm start` 才恢复轨迹。急停优先级最高，且保留最初根因证据。
8. `EnsureMotionAllowed` 是启动运动前的硬门：联锁锁存时拒绝运动，不“试一下”。
9. **软件联锁不替代 STO/急停硬件回路**；本样例是控制层演示，不是安全认证实现。

## 配置 `tool_changer.json`

顶层字段（详见 `ToolChangerConfig.cs`）：

| 字段 | 说明 |
|------|------|
| `format` | 必须为 `robot_tool_changer.v1` |
| `deni` / `nic` | DENI 路径（相对配置文件目录）与网卡名；`nic` 空 = 按 DENI 自动匹配 |
| `armSlaves` | 机器人轴从站号（1 基），不得与工具槽位重复 |
| `amplitudeCounts` / `frequencyHz` / `rampSeconds` | 演示轨迹幅值/频率/平滑斜坡；幅值 0 = 拒绝启动运动 |
| `minPositionCounts` / `maxPositionCounts` | **每轴**机械行程下限/上限（数组，长度必须等于 `armSlaves`，单位=驱动位置单位）。`arm start` 前校验 `home ± amplitudeCounts` 是否落在区间内；**缺省 = 未配置行程限位 = 拒绝启动**（安全默认，不猜行程、不夹取到限位） |
| `followingErrorLimitCounts` | 保持位置/跟踪时的跟随误差上限（驱动位置单位） |
| `supervisorPeriodMs` | 槽位监督周期（夹紧到 50..1000，默认 100） |
| `autoRescan` / `autoRescanIntervalMs` | 插站自动重扫开关与周期（100..60000） |
| `slots[]` | `slot` / `slave` / `alias` / `registration`（`hotconnect` 默认 / `isoptional` / `none`） |
| `modules[]` | 模块目录：`kind`、`vendorId`、`productCode`、`minRevision`、`inputBytes`/`outputBytes`、`inputs[]`、`outputs[]`（含 `safeValue`）、`sdoConfig[]`（含 `required`） |

校验要点：`registration=hotconnect` 必须有非 0 `alias`（ESC 0x0012 预先烧录）；槽位号/从站号不重复；
模块 VID/PID 不重复；输出字段字节范围不得重叠；`revision` 按 `actual >= minRevision` 匹配；
`minPositionCounts`/`maxPositionCounts` 必须**成对**提供、每轴恰好一个值、逐轴 `min ≤ max`，只给一半整体拒载。

> 示例里的 `minPositionCounts` / `maxPositionCounts`（±4000 counts）与模块 VID/PID 一样是**占位值**，
> 必须按机器人说明书/机械图纸的实际软限位改写；配错方向或幅值过大时 `arm start` 会直接拒绝并报出越界轴与区间。

## 用到的真实 SDK 能力（源码位置均在 `Control/`）

| 能力 | 位置 |
|------|------|
| Hot-Connect 组登记 / `IsOptional` 登记 | `ToolChangerSession.RegisterSlots`（所有 Hot-Connect 槽位都登记组表，含本次扫描缺席的槽位；`IsOptional` 仅对已扫描到的从站设置） |
| 周期自动重扫开关与周期 | `ToolChangerSession.Connect`（连接期先关，OP 后恢复） |
| 手动增量重建 / 拓扑刷新 | `ToolChangerSession.RescanNow`（`HotSwapRebuild` + `RefreshTopology`） |
| 逐站真 WKC 探针 | `ToolChangerSession.Connect`（`SetWkcProbeMode(1)`，只观测） |
| 重扫记账 | `ToolChangerSession.TickRescanBookkeeping`（`HotSwapRescanCount` / `LastHotSwapRescanResult` / `LastHotSwapRescanTime`） |
| 身份读取与 CoE 交叉校验 | `ToolChangerSession.TryReadIdentity` / `CrossCheckIdentity` |
| 模块 profile 应用（PDO 字节数 / 安全输出 / SDO） | `ToolChangerSession.ApplyProfile` |
| SDK 事件 | `ToolChangerSession.SubscribeEvents`（`SlaveOffline` / `SlaveIdentityMismatch` / `WkcShortageOccurred`） |
| CiA402 CSP 高层 API | `RobotArmController.cs` 的 `Configure` / `EnableAll`（`slave.CoE.CiA402`：`OperationMode` / `Enable` / `TargetPosition` / `PositionActual` / `Statusword`） |
| 运行期 `0x6061` 模式复查 / `0x603F` 错误码 | `RobotArmController.cs` 的 `CheckModeLocked` / `CheckDriveErrorCodeLocked` |
| 急停 QuickStop 序列（`0x0002` → 等 `0x07` → `0x0000`） | `RobotArmController.cs` 的 `QuickStopThenDisableLocked` |

## 运行前置

- Windows x64 + .NET Framework 4.7.2；Darra EtherCAT 驱动按官方安装包安装并绑定网卡
- GUI 导出的 `config.deni`（放 `EtherCATRestore\`），拓扑中本体轴为必需站
  （**本样例不附带 config.deni**：DENI 描述的是现场拓扑，必须用 GUI 对实际总线扫描后导出；
  源码目录里的 `EtherCATRestore\` 只是占位说明，运行时要放到 exe 同级的 `EtherCATRestore\` 或 `--deni` 指定）
- 每个工具槽位的模块 ESC Alias 已按配置烧录（`hotconnect` 槽位必须非 0 且唯一）
- 把 `tool_changer.sample.json` 复制为 `tool_changer.json` 并按现场填写；**其中 4 个模块的 `vendorId = 0x0000D4A2` / `productCode = 0x00001001..0x00001004` 是占位值**，必须按现场模块 SII 实测身份（CoE `0x1018`）填写，否则身份核对不通过、模块进不了 OP
- 机器人轴必须是 CiA402 驱动器；工具模块的 PDO 字节数与 `modules[]` 声明一致

## 相关样例

- [HCFA_X3E_QuarterTurn](../HCFA_X3E_QuarterTurn/) — 通用 CiA402 伺服上电/使能/点到点定位
