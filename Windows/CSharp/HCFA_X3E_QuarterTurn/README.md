# 通用伺服启动参考（默认型号：禾川 X3E · 2000 Hz）

顶栏写死本例默认型号 **禾川 X3E**，总线周期 **2000 Hz（500 µs）**。1 ms 周期在这台机型上 cyclic WKC 会是 0，进不了 OP。

双击 GUI，把现场 DENI 放到 `EtherCATRestore\`，然后 **连接 → 使能 → 开始**。轨迹单源是 [`PdoQuarterStep.cs`](PdoQuarterStep.cs)：墙钟每 **250 ms** 走精确 `PPR/4`（1/4 圈），再停 **100 ms**，一直重复直到点停止。`0x607A` 每个总线周期（500 µs）算一次，不是按 250 ms 才写一帧。

本目录是 Windows x64 开源案例，演示 CiA 402 伺服在 EtherCAT 上的启动顺序。它不能替代硬接线急停、STO 和设备厂商规定的调试流程，也不能当成仿真通过就等于现场安全。

项目基于 .NET Framework 4.7.2。仓库内是 `DEV/SOURCE` 联调（`ProjectReference` 同仓 SDK），不是 NuGet / 发布包身份证明。CLI 仍要求绑定本批 `Darra.Core.dll` 与 `DarraRT_Eth.sys` 的 SHA256。

## 双击 GUI

不要准备两份 `.sha256`。那是 `--hil-auto` 验收用来绑定「这一批 Core.dll + 已装驱动」的，不是开源演示步骤。

1. 把现场从主站 GUI 导出的唯一 `.deni` 放到 `EtherCATRestore\`。**GUI 连接强制要求 DC Sync0**：这份 DENI 必须是 `DistributedClocks enabled="true"`，且 `DcCycleTime`、从站 `<DC>/CycleTime0`、`deni:DC.Sync0CycleNs` 都精确等于 `CycleTime`。FreeRun（DC disabled）的 DENI 只能走 `--hil-auto`，GUI 会以「GUI 必须走 DC SYNC0，拒绝 FreeRun」拒绝连接——这是源码里的硬门，不是提示。
2. 双击 `HCFA_X3E_QuarterTurn.exe`。
3. 按按钮顺序做：**① 连接**（只到 SafeOp）→ **② 使能**（CiA 402：`0x6040` `06 → 07 → 0F`，这时才进 OP）→ **③ 开始**（每个 500 µs PDO 算 `0x607A`：250 ms 走 `PPR/4`，停 100 ms）。
4. 点停止才请求 `0x6040=0`。不要跳过 SafeOp，不要一进 OP 就写目标位置。

```powershell
.\bin\x64\Release\net472\HCFA_X3E_QuarterTurn.exe
.\bin\x64\Release\net472\HCFA_X3E_QuarterTurn.exe --gui --config <path-to.deni>
```

`--hil-auto` 才需要成对的 `--expected-core-sha256` 与 `--expected-driver-sha256`。

## 易错点

- **DENI 必须与网卡、从站一致。** 接口名 + 6 字节 MAC 要唯一匹配这块物理网卡；从站 Vendor / Product / Revision 必须是 DENI 里那一台。对不上就 fail closed，不要猜 Realtek / ASIX，也不要用 ESI 冒充 DENI。
- **使能前先过无运动门。** 未勾使能 / 未传 `--enable-no-motion` 时只建总线进 OP，持续 `0x6040=0`，目标位置跟随实际位置。位置一漂就保持去使能。不要一进 OP 就发 S-ON。
- **不要把仿真或本案例当成安全。** 本工具不替代硬接线急停、STO、限位和机械清场。GUI 运动前仍要分别确认：急停可触达、STO 有效、正负限位与行程安全、空载且人员清场、PPR 与电子齿轮比为精确值、正方向安全。
- **20 ms 档会丢使能**（现场见 `0x7500`），不是默认可跑档。默认只认 250 ms 转 1/4 + 100 ms 停。
- **WKC 口径**：expected 是配置期固定真值，actual 如实读。`actual < expected` = 有从站没响应：报警并逐轴定位，**不要**下调 expected、不要停 OP。WKC=0 也不等于线缆断了（帧发出没从 A 口回来才说明链路通，问题在接收侧）。本案例只有 1 台从站，验收要求 actual 精确等于非零 expected。GUI 在总线不健康（PDO 世代/主从站状态/链路/WKC 任一不满足）时只冻结上一拍 `0x607A` 目标、不再推进轨迹，不主动停 OP。
- **旧文案「1000 步单次 90° 然后自动 6040=0」已废**，以 `PdoQuarterStep` 为准。不要把 `--quarter-turn` 和 `--soak-seconds` 混用（互斥）。

## 启动方式

保留三条入口，不要改成别的默认：

| 入口 | 行为 |
|---|---|
| 无参数 | 开源演示窗。有 `.deni` 就能点连接；没有两份 `.sha256` 也能看界面、走 连接→使能→开始 |
| `--gui` | 同上。可只带 `--config`。只有成对传入两个 SHA 时才走测试机身份预检 |
| `--hil-auto` | 可选无头验收，必须绑定 Core 与驱动 SHA。不是日常操作入口 |

另有 `--hil-export-deni`：无头从已进 OP 的主站导出校正后的 DENI，然后退出。不是 soak，也不使能电机。

可执行文件带 `requireAdministrator`。未提升时 Windows 会出 UAC；不要把 UAC 等待当成程序卡死。

## 硬件接线与运行前提

- **主口接线**：PC 专用网卡（官方安装器绑定的 DarraRT_Eth）→ X3E 的 ECAT-IN；X3E 的 ECAT-OUT 可继续级联。本案例 `ExpectedSlaveCount=1`，DENI 只声明一张网卡，**不启用冗余**，主站副口留空。
- **运行机器**：带真实 X3E 从站的 Windows x64 测试机或现场机；开发机只编译。运行前确认硬接线急停、STO、正负限位和机械清场独立有效。
- **SDK / 依赖**：本案例是 **DEV/SOURCE** 联调，`ProjectReference` 指向仓根 `Darra_EtherCAT_ClassLibrary/CSharp/Darra.SDK.CSharp.csproj`，需 `/p:DarraCoreManifest=<manifest.json>` 与 `/p:DarraCoreChannel=Test|Formal`；不是 NuGet 消费者。
- **强名称密钥**：本案例的 `AssemblyOriginatorKeyFile` 指向仓根 `Darra_EtherCAT_ClassLibrary/CSharp/keys/Darra.SDK.CSharp.snk`，该 `.snk` 被根 `.gitignore` 排除（`**/keys/*.snk`）。本案例已按「密钥存在才签名」处理，**clone 后缺密钥只影响签名，不影响本案例编译**；仓库内 SDK 工程仍要求该密钥，因此缺密钥的干净 clone 依然不能直接 build（需按 SDK 工程说明补密钥）。
- **驱动安装**：只走官方安装器的静默安装 / 卸载流程，不要手拷 `.sys` 或手工 `netcfg` 绑卡。可执行文件带 `requireAdministrator`。
- **ESI**：`HCFA_X3E_Servo_Driver2.1.30_.xml`（仓内 `其他依赖文件/ESI/`；该目录被根 `.gitignore` 排除，clone 不含 ESI，需从发布包或厂家资料取）；先在主站 GUI 导入再扫描导出 DENI。

## DENI 是唯一配置真相

工具不生成、改写或用 ESI 冒充 DENI。连接顺序：DENI 接口名 + MAC 只读证明 → `SetENI`（GUI 另加 `SetNetwork`）+ `DisableAutoStartup` + `Build` → PreOp → SafeOp → OP。主站与从站必须同时到目标状态；进 OP 后 actual WKC 必须精确等于非零 expected WKC。

当前契约要求 DENI 明确给出：

- 总线周期默认 **500 µs**（`500000 ns` / **2000 Hz**）。1 ms 在本默认型号上进不了 OP。
- **CLI 契约**：`--hil-auto` 默认要求 DENI `DistributedClocks disabled`（FreeRun / `active_dc=0`）；显式 `--dc-sync0` 时才要求 `enabled="true"`，且 `DcCycleTime`、从站 `<DC>/CycleTime0`、`deni:DC.Sync0CycleNs` 都精确等于 `CycleTime`（通常 `1000000`），否则 `LoadConfigJson` 失败。`--dc-sync0` 走 `ConfigureDC(DcSyncMode.DcSynchron, 1_000_000 /* ns = 1 ms */, 0, null)` 武装 SYNC0（第 2 个参数是**纳秒**，不是 µs / Hz），读回 `1C32:01=2 / 1C33:01=2` 才放行。
- **GUI 契约相反**：GUI 连接只接受 DC-enabled DENI（`DcSync0=true`），FreeRun DENI 会在连接时被硬拒。不要把 GUI 和 `--hil-auto` 的 DENI 混用。
- 唯一非空网卡接口、非零 6 字节 MAC、`ExpectedSlaveCount=1`。
- `UseUdp=false`、`FrameHighPriority=false`。
- 启动参数不得写 `0x10F1`、`0x2104`、`0x2109`、`0x2114`、`0x2115`、`0x2120`、`0x6040`、`0x605A..0x605E`、`0x6060`、`0x6071`、`0x607A` 或 `0x60FF`。`StartupParam` 与任意 `InitCmd` 命中上述整对象都会在 Build 前 fail closed。
- 单从站身份：Vendor `0x000116C7`、Product `0x003E0402`。**Revision 有三套来源，必须分开看**：DENI / EEPROM 声明 `RevisionNo = 1`（HIL 契约按它校验 DENI）；SII EEPROM 实读 `slave.RevId = 0`（GUI 运行时身份核对按它，`HCFA_REVISION = 0`）；SDO `0x1018:3` 报 `2`（HIL 的 `SdoRevision` 单独按真机值处理）。不要把三者混成一个数字，否则 GUI 会在 PreOp 后以身份不符拒绝连接。

PreOp 在线回读映射（不符则使能前失败）：

- `0x1C12` 只分配 `0x1600`，`0x1C13` 只分配 `0x1A00`。
- RxPDO `0x1600`（9 B）：`6040:uint16`、`6060:int8`、`607A:int32`、`60B8:uint16`。
- TxPDO `0x1A00`（25 B）：`603F:uint16`、`6041:uint16`、`6064:int32`、`6061:int8`、`60B9:uint16`、`60BA:int32`、`60F4:int32`、`60FD:uint32`、`213F:uint16`。

CSP 的插补时间周期 `0x60C2` 必须按实际 `LoopCycle` 编码（1 ms = `Value 1 / Index -3`，500 µs = `50 / -5`），**禁止写死 1 ms**；本案例在 SafeOp 映射完成后按 `LoopCycle` 写入并读回。

## 使能与运动（安全顺序）

**第一阶段（默认）**：无运动门。进 OP 后持续 `0x6040=0`，`0x607A` 跟随实际位置。首个新鲜 PDO 锁为原点，之后位置脉冲变化 → 验收失败并保持去使能。不把 DS402 `Fault` / `FaultReaction` 当成健康。

**第二阶段（`--enable-no-motion` 或 GUI 使能）**：仍不改位置目标。锁存当前位置后串行验证：主从站保持 OP、WKC 匹配、`0x603F=0`、`0x6061=8`、状态可识别且非 Fault、实际位置不偏离锁存值，连续 **100** 个真实 PDO 周期。然后依次 Shutdown → Switch On → Enable Operation，每阶段独立 5 秒截止；必须先看到请求后的新 PDO 已写入 `0x6040`，再接受 `0x6041`。这只证明「使能但不运动」，不是运动授权。

**第三阶段（GUI「开始测试」或 `--hil-auto --motion-soak`）**：轨迹仍是 250 ms 走 `PPR/4` + 停 100 ms。PPR 必须 SDO 实读 `0x608F:01`（禁止猜 `10000`），且大于零、能被 4 整除。运动判据只认 `0x6064`；墙钟 500 ms 内编码器冻结且跟随误差大于 256 即停。到位后不会自动去使能，点停止才 `0x6040=0`。

停止只请求 `0x6040=0x0000 Disable Voltage`（不再先发 Quick Stop），7 秒内必须有独立的「请求 generation → 精确 9 B 写入 → 更晚 25 B 状态」。后发状态只接受已下电的 `NotReadyToSwitchOn` / `SwitchOnDisabled` / `Fault`。

周期路径只用 SDK 的 `CopyInputPdo` / `CopyOutputPdo` / `WriteOutputPdo`，`Success` 且 25 B / 9 B 对齐后才解码或确认写入。托管回调不写日志。

## 0 拷贝钉页写法（本案例为何用快照）

SDK 的 0 拷贝金路径是进 OP 后**映射一次**，`ref` 钉在内核过程映像上。本例的 `HcfaRxPdo` / `HcfaTxPdo` 都是 `Pack = 1` 的 packed 结构体，字段顺序与 DENI 映射一致，可直接这样写：

```csharp
// 进 OP 后各映射一次（不要每拍重新 Mapping；未进 OP 会抛 "PDO 输入/输出映像不可用"）
ref readonly HcfaTxPdo tx = ref slave.PDO.InputsMapping<HcfaTxPdo>();  // 输入 25 B，只读
ref HcfaRxPdo rx = ref slave.PDO.OutputsMapping<HcfaRxPdo>();          // 输出 9 B，可写

// 周期里直接用：
ushort status = tx.StatusWord;        // 读字段 = 当前总线值（快照路径下必须重新 Copy 才是新值）
rx.TargetPosition = nextPosition;     // 写字段 = 写总线（下个周期发往从站）
```

`ref` 在 Close / 换代前有效：输入映射是 `ref readonly`，任意线程可读、写它无效；输出映射是 `ref T`，任意线程可读写。不要求把访问放进实时回调；需要与周期对齐时在 `ProcessDataCyclicSync` 里用**已经映射好的** ref。细节见仓根 SDK 源码 `Darra_EtherCAT_ClassLibrary/CSharp/Master/Slave/PDO.cs` 的 `InputsMapping<T>()` / `OutputsMapping<T>()`（或文档站 sdk/csharp/slave/pdo-io）。

**本案例的周期路径仍走 Copy 快照**：验收契约要求每拍拿到**精确 25 B / 9 B 的 generation 快照并确认 `PdoIoStatus.Success`**（版本化事务提交 + 尺寸对齐后才解码），这是有意的取舍，并不是 0 拷贝不可用，与主 README 的金路径不冲突。自己的工程追求每拍零拷贝时，用上面的 `InputsMapping` / `OutputsMapping`。

## 用到的 SDK API (Darra EtherCAT Master 类库)

| 类别 | API |
|------|-----|
| 主站构建 | `var r = new DarraEtherCAT().SetENI(deni).SetNetwork(nicName).DisableAutoStartup().Build();` — `Build()` 返回 `BuildResult`（`Success` / `Message` / `Master`）；GUI 与 HIL 都先判 `Success`、失败读 `Message` |
| 状态机 | `master.SetState(EcState.PreOp / SafeOp / OP)`；主站与从站必须同时到目标状态 |
| 周期 | `master.LoopCycle`（ns；本案例 500000） |
| DC | `slave.ConfigureDC(DcSyncMode.DcSynchron, 1_000_000, 0, null)`（第 2 参数 **ns**）/ `slave.HasDC` |
| PDO 快照 | `slave.CopyInputPdo(Span<byte>, out copied, out required)` / `slave.WriteOutputPdo(ReadOnlySpan<byte>, out written, out required)`；只认 `PdoIoStatus.Success` 且 25 B / 9 B 精确匹配 |
| PDO 零拷贝 | `slave.PDO.InputsMapping<T>()` → `ref readonly T`；`slave.PDO.OutputsMapping<T>()` → `ref T`；进 OP 后映射一次复用 |
| SDO | `slave.CoE.SDOWrite(idx, sub, byte[])` / `slave.CoE.SDORead(idx, sub)`（只读判定器与 0x60C2 用） |
| WKC | `DarraEtherCAT.GetGroupExpectedWKC(master.MasterNumber, 1)` / `GetGroupActualWKC(...)`；expected 配置期固定，actual 如实读 |
| 事件 / 诊断 | `master.Events.StateChanged / SlaveStateChanged / EmergencyEventDetailed / SlaveOffline / PDOFrameLoss`；`slave.IsLost / State / ErrorCode` |
| 关闭 | `DarraEtherCAT.Abort()`（静态）/ `master.Close()` |

## Err.040 与只读恢复

HCFA X3E 的 `Err.040` 是使能命令冲突：驱动内部 JOG / 辨识已经在上电，此时再请求 S-ON。旧版案例曾改 DI1 极性并清掉 DI6/DI7 限位，这些参数跨进程保留，换新 EXE 不会自动恢复。

本案例不写 `0x2104` / `0x2109` / `0x2114` / `0x2115` / `0x2120`，也不提供「恢复默认值」。Build 后在 PreOp、SafeOp，以及每个 `0x6040=0x06/0x07/0x0F` 之前，用同一只读判定器读 36 个对象。任一传输失败、JOG/辨识活动、物理或通信 S-ON 已有效、发送本案例命令前已经 SwitchedOn/OperationEnabled、`Err.040` 或旧版改写足迹，都在 S-ON 前失败闭锁。诊断器没有写接口，也不会盲目发 `0x6040 bit7` 复位。

命中旧足迹时：先保持 STO/急停，在厂家面板里停 JOG/辨识、去掉竞争 S-ON，再按电气图人工恢复 DI/限位。不要让本案例猜原值。

## 激活

没有硬编码激活码，也没有默认网络激活。只有命令行带 `--activate-sdk` 且测试环境变量明确授权并提供凭据时，才同步激活一次。缺授权、缺凭据或失败返回非零。凭据不要写进 README、命令记录或日志。

---

## 可选验收：`--hil-auto` / `--hil-export-deni`

下面是自动化验收用的 CLI，不是日常双击流程。口吻：可选、显式、失败即停。

```text
HCFA_X3E_QuarterTurn.exe --hil-auto --config <path> --expected-core-sha256 <64hex> --expected-driver-sha256 <64hex> [--nic <exact-deni-interface>] [--soak-seconds 1200] [--enable-no-motion | --quarter-turn] [--dc-sync0] [--activate-sdk] [--motion-soak] [--motion-soak-seconds 1200]
```

```text
HCFA_X3E_QuarterTurn.exe --hil-export-deni --config <path> --expected-core-sha256 <64hex> --expected-driver-sha256 <64hex> [--nic <exact-deni-interface>] [--out <path>] [--activate-sdk]
```

- `--config` 必须是真实 `.deni`，HIL 会 `SetENI` 加载，不是只校验路径。
- `--nic` 只是只读身份重复证明，不调用 `SetNetwork`、不扫从站。
- `--expected-core-sha256` 与 `--expected-driver-sha256` 必须同时给出精确 64 位十六进制，否则 exit `2`。
- `--soak-seconds` 默认且最小 `1200`（20 分钟）；更短值是参数错误。仅 `--hil-auto` 可用。
- `--quarter-turn` 与 `--enable-no-motion`、`--soak-seconds` 互斥；`--motion-soak` 与 `--enable-no-motion`、`--soak-seconds` 互斥（持续运动用 `--motion-soak-seconds`）。
- `--hil-export-deni` 或 `--gui` 传入 soak / 使能 / 运动参数即参数错误。
- 未知参数、重复、缺值、无效路径或非 `.deni` → 非零。退出码：`0` 成功，`1` 运行失败，`2` 参数错误，`3` SDK 激活失败，`130` 取消。

示例（用本批真实 SHA 替换占位符）：

```powershell
# 默认 20 分钟保持去使能
.\bin\x64\Release\net472\HCFA_X3E_QuarterTurn.exe --hil-auto --config .\config.deni --expected-core-sha256 <core-64hex> --expected-driver-sha256 <driver-64hex>

# 使能但不运动
.\bin\x64\Release\net472\HCFA_X3E_QuarterTurn.exe --hil-auto --config .\config.deni --expected-core-sha256 <core-64hex> --expected-driver-sha256 <driver-64hex> --soak-seconds 1200 --enable-no-motion

# 持续 1/4 圈节拍（须已确认机械安全）
.\bin\x64\Release\net472\HCFA_X3E_QuarterTurn.exe --hil-auto --config .\config.deni --expected-core-sha256 <core-64hex> --expected-driver-sha256 <driver-64hex> --motion-soak --motion-soak-seconds 1200

# 导出校正 DENI（默认写 config.deni.exported，--out 不得覆盖源文件）
.\bin\x64\Release\net472\HCFA_X3E_QuarterTurn.exe --hil-export-deni --config .\config.deni --expected-core-sha256 <core-64hex> --expected-driver-sha256 <driver-64hex>
```

`--hil-export-deni` 无 GUI。前半段与 `--hil-auto` 相同（身份预检 → DENI 网卡唯一匹配 → `SetENI + Build` 进 OP，PDO 保持 `0x6040=0`、模式 8、目标跟随实际，不使能、不运动），然后按主站实测校正接口 / MAC / 周期 / 身份 / PDO 映射并自检后落盘。从站枚举用 Build 之后的 `master.Slaves`，不做独立预扫。成功 stdout 有 `DENI 导出成功` 与 `{"status":"exported",...}`。

`--gui` 与 `--hil-auto` 都在 SDK 激活、网卡枚举、Build 之前做只读预检；GUI 每次点连接再验一次，失败则永久锁定，必须排除问题后重启。

## 附录 A — 身份预检（fail closed）

任一证据缺失、不唯一或对不上都停：

- `DarraRT_Eth` 服务 `Running`；磁盘 `DarraRT_Eth.sys` SHA256 等于 `--expected-driver-sha256`。
- `ReservedCpuSets` 为非空 `REG_BINARY`（最高端连续 1–4 个逻辑处理器），系统至少留两个非 RT CPU；`RtReservedCores` 位数一致；`RtReservedApplyTimeStamp` 证明已经历重启。驱动 `Parameters` 下不得残留旧 `ReservedCpuSets` / `RtCore*`。
- 软件级与服务级 `AllowedInterfaceGuids` 各仅一条且相等，并与 DENI 唯一物理 NIC GUID 一致。
- DENI GUID ↔ `Get-NetAdapter` PnP ID ↔ 网络 Class key 双向可证；`*RSS=0`；IRQ `DevicePolicy=4` 且只绑一个非 RT CPU。

`DARRA_MOTION_SOAK=1` 等同持续运动开关。（SDK 用户态自动绑卡已整体删除，`DARRA_SKIP_AUTOBIND` 不再存在；绑定由官方安装器在 OS 层完成。）

## 附录 B — 长时验收与拆线（压缩）

默认 soak 要同时看到：周期计数前进、WKC 持续匹配、PDO 不丢帧、应用进程/控制线程为 Normal、消息泵心跳前进、资源采样完整、SDK 事件可计数。目标位置在无运动档不得变化。队列溢出即失败。工具不禁用、重启或重配网卡。

无论成败，GUI / HIL 只走 `EtherCatTeardownOwner<T>`：有 PDO 所有权时只请求 `6040=0x0000`，总期限 20 秒（其中 `6040=0` 上限 7 秒）。顺序固定为 `6040=0 → SafeOp → PreOp → INIT 回读 → callback drain → Abort → Close → Dispose`。INIT 未确认绝不 Close。通过一次 soak 只证明本次 NIC / DENI / 从站 / SDK / 驱动组合走完该路径，不能外推硬实时或其它硬件。

产物目录只有 `bin\x64\<Configuration>\net472\`。本项目不可 pack / publish；真实 `.deni` 不会从源码自动拷到输出。现场 DENI 与日志不要打进产品发布包。
