# STF-EC 同步轴 / 电子齿轮 (Synchronized Axis / Electronic Gear)

基于 Darra EtherCAT Master 类库的多轴 *同步轴* 运动控制案例，WinForms 界面。
多个轴按各自 **齿比** 跟随一个 **虚拟主轴** 运动 —— 齿比 1:1 即所有轴**同一数据点同时映射**（完全一致运动），
齿比 ≠ 1 即 **电子齿轮**（按固定比例联动）。

> **支持的设备 profile**：**HCFA X3E**、**FASTECH Ezi-SERVO2**、以及保留的 **STF-EC**（VendorId `0x00000168`，Shanghai AMP&MOONS' Automation）。
> **ESI**：HCFA `HCFA_X3E_Servo_Driver2.1.30_.xml`、Ezi `FASTECH_Ezi-SERVO2_EtherCAT.xml`；STF-EC 需厂商提供的 `AMA Stepper EtherCAT v3.1.6.xml`。**这三份 ESI 都不随 git 仓库交付**（工作副本里在 **仓根** `其他依赖文件/ESI/`，该目录被 `.gitignore` 排除，干净 clone 后不存在），请自备后用主站 GUI 导入，再扫描导出 DENI。
> 连接时按从站实际身份（VendorId / ProductCode）匹配 profile；PDO 布局以 ESI 默认映射为权威，实际分配经 `0x1C12`/`0x1C13` 校验，CPR/换算比例以设备 SDO 实证为准。
>
> **运行前提**：Windows x64 测试机或现场机（开发机只编译），.NET Framework 4.7.2 / x64，NuGet `Darra.EtherCAT.Master` **2.13.9**，官方安装器安装并绑定专用网卡，管理员权限运行。**主口接线**：PC 专用网卡 → 从站 1 ECAT-IN → ECAT-OUT → 下一台 ECAT-IN；DENI 只声明一张网卡，**不启用冗余**，主站副口留空。驱动只走官方安装器的静默安装 / 卸载流程，不要手拷 `.sys` 或手工 `netcfg` 绑卡。

---

## 一、什么是同步轴 / 电子齿轮

工业运动控制里，**电子凸轮 (Electronic Cam)** 用一张主从位置曲线让从轴跟随主轴运动。
**电子齿轮 (Electronic Gear)** 是凸轮的**线性特例**：从轴位置 = 主轴位置 × 固定齿比，曲线退化成一条直线。

本例就是电子齿轮：

```
从轴目标位置 = 启动同步时的基准位置(Base) + 虚拟主轴位置(masterPos) × 齿比(Ratio)
```

- **齿比 = 1.000**：所有轴的目标增量完全相同 → 用户口中「同一数据点同时映射」，多个轴像被同一根轴带动一样齐步走。
- **齿比 = 2.000**：该轴走主轴的 2 倍 → 主轴转 1 圈，从轴转 2 圈。
- **齿比 = 0.500**：该轴走主轴的一半。
- **齿比 = -1.000**：该轴反方向等速跟随。

把每个轴齿比设成不同值，就能直观看到比例联动。

---

## 二、为什么只用 CSP（不用 PP）

同步联动要求**每个 PDO 周期都精确给出新的目标位置**，这正是 **CSP（周期同步位置, Mode=8）** 的用途：
主站每周期（默认 **500µs**，可调）经 DC（Sync0）把插值后的目标位置下发，从站做精插补。

PP（轮廓位置）是「发一个目标点、驱动器内部走梯形曲线」的点对点模式，**不适合连续同步**，因此本例**完全去掉 PP 分支**，运行模式 `0x6060` 恒为 8。

---

## 三、虚拟主轴

本例不需要一个真实的「主轴」硬件，而是用一个**软件计数器**当虚拟主轴：

- **自动推进**：点「启动同步」后，每个 PDO 周期主轴位置 `+= 速度 × 周期`。例如速度 = 10000 脉冲/秒、周期 500µs → 每周期 +5 脉冲。
- **手动点动**：按住「◀ 主轴-」/「主轴+ ▶」直接推/退主轴位置，松开即停，方便手动对位观察比例运动。
- **启动同步瞬间**会重新快照各轴当前实际位置作为 `Base`，并把主轴清零，保证从「当前位置」平滑开始，不会跳变。
- **启动同步前有门**：全部轴须处于 OperationEnabled 且 DC 就绪，否则拒启并说明原因（急停/组停会停同步，恢复后须重新启动 = 重新复核）；运行中显示**实现周期**（相邻周期实测 EMA），偏离配置 >1% 记日志。

---

## 四、设备 profile、PDO 映射与周期

### 设备 profile 机制

三种设备各有一个 profile：**HCFA X3E**、**FASTECH Ezi-SERVO2**、**STF-EC**（保留）。
连接后按从站实际身份（VendorId / ProductCode）匹配 profile，profile 提供：预期 PDO 布局、CiA 402 差异、
CPR/换算比例的取证对象。**连接前的身份不符（如接错型号）直接拒绝连接，不输出任何运动命令**；运行中收到 `SlaveIdentityMismatch` 事件则按「身份不符」故障处理并组停。

### PDO 映射：ESI 默认布局为权威 + 设备分配校验

- **PDO 结构/布局权威 = ESI 默认映射**（部分厂商设备 OD 不写 PDO 结构，无法从设备读到映射条目）。
  每个 profile 带一张 ESI 布局表：HCFA 9/25B、Ezi-SERVO2 12/22B、STF-EC 29/35B，运行期按 ESI 偏移读写整帧。
- 进入 PreOp 后用 CoE 读 `0x1C12`/`0x1C13` **仅校验实际 PDO 分配**是否与 ESI 一致（分配数量、各 PDO 索引），如实报告差异；
  **设备无法提供映射结构时（SDO 读不到）不视为失败**，按 ESI 布局继续，由过程映像字节数兜底校验。
- 实际分配与 ESI 不一致时如实报错并拒绝进 OP，**不凑合跑**。控制字/状态字/目标位置/实际位置为必需条目，缺一即失败。

### 每轴 CPR / 换算比例（以设备 SDO 实证为准）

每轴的每转脉冲数（CPR）与换算比例**从设备 SDO 实证读取**（如编码器分辨率 / 电子齿轮比等对象，按 profile 指定），
不再写死 10000。位置显示按每轴实证比例换算成角度，速度显示 PDO 原值（计数/秒，不做比例换算）；读不到证据时按「CPR 未知」处理 —— 位置显示原始计数并标注，不做角度换算（不猜默认每圈计数，不冒充实测）。电子齿轮比 `0x6091` 的符号决定方向（负值反向），改齿轮比后重连会按实读值重新换算；`0x607A` 与 `0x6064` 始终使用同一位置单位。

### 周期与 DC Sync0

- **默认周期 500µs**，界面上「周期(µs)」可调：**125 ~ 10000µs**，步进 25（需在启动同步前设定）。连接时先写 `master.LoopCycle = cycleNs` 并**读回校验**（不一致就拒绝进入运动链路），所以 DENI 里的 1 ms 会被界面周期覆盖，以连接日志的 `LoopCycle` 为准。
- DC 能力从站按当前周期启用 **Sync0**：`ConfigureDC(cycleNs)`（**纳秒**，= 界面「周期(µs)」× 1000），并先设 `master.LoopCycle = cycleNs` 读回校验。目标位置每周期下发，从站精插补。**Ezi-SERVO2 例外**：跳过手动 `ConfigureDC`（过早武装 SYNC0 到进 OP 的空窗会撞其同步错误看门狗 latch 0x7500），由 `SetState(OP)` 的 AutoStartup 武装 SYNC0；代码里**没有**显式写 `0x10F1:02 = 65535`（注释里的 65535 是推荐上限说明），而是故障复位 / 使能边沿后经 SDO 清 `0x10F1:01` 计数器（写失败只记日志）。
- 同步轴 **只用 CSP (`0x6060=8`) + DC Sync0**。PP 是点到点，不适合连续同步，本例完全去掉 PP 分支。
- CiA 402 使能握手由 PDO 控制字驱动：`0x06 → 0x07 → 0x0F`，每步按 `0x6041` 实测状态推进（`(sw & 0x6F) == 0x27` = OperationEnabled）。**本案例故障复位发 `0x0080`**，若驱动器要求 bit2 保持 1，按标准改成 `0x0006 → 0x0086` 上升沿；`(sw & 0x4F) == 0x08` = Fault。未使能 / 握手中时目标位置恒等于实际位置（无跳变）。Ezi-SERVO2 在故障复位 / 使能边沿后另经 SDO 清 `0x10F1:01` 同步错误计数器（失败只记日志）。

## 伺服启动易错点 (CiA 402 / PDO / DENI)

换任何 CiA 402 伺服从站时，先核对这三条，再谈同步：

### DENI
- `config.deni` **不可手工编辑**，必须用主站 GUI 扫描真实从站后导出。缺文件或拓扑不符会进不了 OP。
- 本例可与 `STF-EC_CSP_PP` 共用同一份 DENI（硬件与默认 PDO 相同）。

### PDO
- **布局权威 = ESI 默认映射**（HCFA 9/25B、Ezi-SERVO2 12/22B、STF-EC 29/35B），运行期按 ESI 偏移读写整帧字节。
- `0x1C12`/`0x1C13` **仅校验实际 PDO 分配**是否与 ESI 一致；设备 OD 读不到映射结构时按 ESI 继续，由过程映像字节数兜底。
- 同步轴 **只用 CSP (`0x6060=8`) + DC Sync0**（默认 500µs，可调）。PP 是点到点，不适合连续同步。

### CiA 402
- 控制字 `0x6040`：`0x06 → 0x07 → 0x0F`，每步按 `0x6041` 实测状态推进；**本案例故障复位发 `0x0080`**，若驱动器要求 bit2 保持 1，按标准改成 `0x0006 → 0x0086` 上升沿。状态字掩码：`(sw & 0x6F) == 0x27` = OperationEnabled，`(sw & 0x6F) == 0x07` = QuickStopActive，`(sw & 0x4F) == 0x08` = Fault。连接后不自动使能；未使能时目标 = 实际。
- 启动同步瞬间快照各轴 `Base` 并把虚拟主轴清零，否则一启动就跳变。
- WKC 实测小于期望 = 有从站没响应：报警并按 `IsLost` 定位，**不要**停 OP、不要改期望 WKC、不要去使能还在响应的轴。WKC=0 也不等于线缆断了。

---

## 五、config.deni 用法

程序启动时读取：

```
<可执行文件目录>\EtherCATRestore\config.deni
```

若文件不存在会弹窗提示。生成方式：

1. 用 **Darra EtherCAT 主站 GUI** 扫描总线上的从站（HCFA X3E / FASTECH Ezi-SERVO2 / STF-EC 均可）；
2. 导出网络配置为 `config.deni`；
3. **源码树**放到 `EtherCATRestore/EtherCATRestore/config.deni`（与本案例的 `EtherCATRestore.csproj` 同级；编译时按 `Link` 复制成输出目录下的 `EtherCATRestore\config.deni`）；**已编译的 exe** 则直接放到 exe 同级的 `EtherCATRestore\` 下。

> DENI 只描述拓扑/身份基线；PDO 映射仍以连接后设备实证为准（见第四节）。STF-EC 场景可与 `STF-EC_CSP_PP` 案例共用同一份 `config.deni`。
>
> 同目录下的 `EtherCATRestore/` 是一个独立控制台小工具（按 DENI 把从站恢复到 OP，并打印状态字 / 错误码 / 实际位置），**不参与主案例编译**。用 `dotnet run --project EtherCATRestore/EtherCATRestore/EtherCATRestore.csproj` 启动（需 .NET 8 SDK）；它的 `run.bat` 未入库（被 `.gitignore` 排除），干净 clone 后请直接用这条命令。

---

## 六、操作步骤

1. **连接**：点「连接」，从 Build 后的 Init 起走 **PreOp（身份/PDO/DC 配置）→ SafeOp（尺寸自检 + 安全帧）→ OP**，等待状态变绿「已连接 (CSP 同步轴)」，总览表列出全部轴。连接**不会**自动使能。
2. **设周期**（可选）：在「周期(µs)」设定 PDO 周期（默认 500，范围 125~10000，步进 25）。
3. **全部使能**：点「全部使能」，各轴驱动状态进入 `OperationEnabled`。
4. **设齿比**（可选）：在总览表「齿比」列双击某行直接输入，例如轴 2 填 `2.000`、轴 3 填 `0.500`。默认全为 `1.000`。
5. **启动同步**：设好「速度(脉冲/秒)」后点「启动同步」，主轴位置开始推进，各轴按齿比一起动起来。
   - 齿比都 = 1 → 所有轴目标位置完全一致（同一数据点同时映射）。
   - 齿比不同 → 各轴位置按比例拉开，肉眼可见电子齿轮效果。
6. **手动对位**（可选）：用「◀ 主轴-」/「主轴+ ▶」按住点动主轴，观察各轴比例跟随。
7. **停止 / 急停**：「停止」停止主轴推进（各轴保持当前位置）；「全部去使能 (急停)」走**受控停**（Quick Stop `0x0002` 按 0x6085 斜坡减速 → 确认 QuickStopActive `(sw & 0x6F) == 0x07` → **`0x0000` Disable Voltage 回 SwitchOnDisabled** → 需要时再 `0x0006`；QuickStopActive 下直接发 `0x0006` 不是合法迁移，不直接断力矩）并停同步。
8. **断开**：点「断开」，程序**先确认全轴已去使能**（必要时自动执行去使能并等待确认），确认后才停止通讯并释放主站。

---

## 七、安全流程

- **不自动使能**：连接后所有轴保持去使能，使能只走「全部使能」按钮，无隐藏自动路径。
- **只用界面既有按钮**：运动相关命令仅限界面上已有的按钮（连接 / 断开 / 启动同步 / 停止 / 主轴点动 / 全部使能 / 全部去使能 / 全部故障复位 / 报警复位），不新增隐藏命令。
- **组停**：任一故障级报警 → 停虚拟主轴 + **全组去使能** + 闭锁（详见下方报警章节）。
- **断开前确认去使能**：断开先确认全轴已去使能（未去使能先执行去使能并等确认），确认完成才断链释放主站。
- **软件急停 / 去使能不替代安全回路**：硬接线急停、STO、正负限位和机械清场必须独立有效。多轴同步是耦合运动，行程 / 夹点必须按最坏齿比预留；首次上电先空载、低速、小齿比确认方向与急停。

---

## 八、界面说明

| 区域 | 内容 |
|------|------|
| 顶部 | 连接 / 断开 / 连接状态 / 轴数；模式固定为 CSP (Mode=8) |
| 虚拟主轴 | 速度设置、**周期(µs) 设置**、启动同步 / 停止、主轴手动点动、主轴当前位置 |
| 轴总览 | 每轴：选 / 轴号 / 地址 / **齿比(可编辑)** / 驱动状态 / 状态字 / 实际位置(°) / 目标位置(°) / 实际速度 / 使能 |
| 全局控制 | 全部使能 / 全部去使能(急停) / 全部故障复位（作用于勾选轴，未勾选 = 全部） |
| 日志 | 主站事件、状态切换、DLL 日志（异步刷新，不阻塞控制线程） |

> 位置显示按**每轴实证 CPR/换算比例**换算成角度（°）（见第四节），不写死固定细分数。

---

## 九、线程模型与健壮性

- **PDO 控制回调（每周期，默认 500µs）**：推进虚拟主轴 + 逐轴算目标位置下发 + 写状态快照。
- **StatusUpdateLoop**（约 50ms 后台线程）：经 `BeginInvoke`（异步，避免断开时与 UI 线程 Join 互等死锁）刷新总览表与主轴位置，`try/catch` 兜住 `ObjectDisposedException` / `InvalidOperationException`。
- UI 写控制变量、PDO 写快照，字段用 `volatile` 隔离，互不阻塞。
- 通讯异常不抛未处理异常，断开 / 关闭走统一清理（取消订阅 → `Abort()` → `Close()`）。

---

## 用到的 SDK API (Darra EtherCAT Master 类库)

| 类别 | API |
|------|-----|
| 主站构建 | `var r = new DarraEtherCAT().SetENI(deni).EnableAutoStartup().Build();` — `Build()` 返回 `BuildResult`（`Success` / `Message` / `Master`），案例取 `r.Master` |
| 周期 | `master.LoopCycle`（ns，可写；写入后必须读回校验） |
| 状态机 | `master.SetState(EcState.PreOp / SafeOp / OP)` |
| DC | `slave.HasDC` / `slave.ConfigureDC(cycleNs)`（参数单位 **ns**，= 界面周期 µs × 1000）；Ezi-SERVO2 跳过手动配置，由 `SetState(OP)` 的 AutoStartup 武装 |
| PDO | `slave.OutputsByteCount` / `slave.InputsByteCount`（尺寸自检）；`slave.CopyInputPdo` / `slave.WriteOutputPdo`（整帧）；`slave.PDO.InputsMapping<T>()`（`ref readonly T`）/ `OutputsMapping<T>()`（`ref T`） |
| SDO | `slave.CoE.SDOWrite(idx, sub, byte[])` / `slave.CoE.SDORead(idx, sub)` |
| 诊断 | `slave.IsLost / State / ErrorCode`；`slave.Diagnostics.DC.IsInSync`；`master.LinkState`；`DarraEtherCAT.GetGroupExpectedWKC / GetGroupActualWKC(MasterNumber, 1)` |
| 事件 | `ProcessDataCyclicSync / StateChanged / SlaveStateChanged / EmergencyEventDetailed / SlaveOffline / PDOFrameLoss / DCSyncLost / SlaveIdentityMismatch` |
| 关闭 | `DarraEtherCAT.Abort()`（静态）/ `master.Close()` |

## 编译运行

> **不要用 `dotnet build`**：本工程是老式 csproj（`ToolsVersion="4.0"`，没有 `Microsoft.Common.props` 导入），
> `dotnet build` 会报 CS0246。必须用 Visual Studio 或 `MSBuild.exe` 并指定 x64：
>
> ```powershell
> & "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe" `
>   .\STF-EC_SyncAxis.csproj /restore /p:Configuration=Debug /p:Platform=x64
> ```
>
> MSBuild 路径按本机安装的 VS 版本调整；产物只有一份 `bin\Debug\`（Release 为 `bin\Release\`）。

1. 用 Visual Studio 打开 `STF-EC_SyncAxis.csproj`（平台 x64），NuGet 还原 `Darra.EtherCAT.Master` 2.13.9。
2. 把现场 GUI 导出的 `config.deni` 放到 `EtherCATRestore/EtherCATRestore/config.deni`（与本案例 `EtherCATRestore.csproj` 同级，编译时复制成 `bin\Debug\EtherCATRestore\config.deni`）。**该文件不参与编译，缺失不影响编译**；只在点「连接」时弹窗提示。
3. 编译，确认 `bin\Debug\EtherCATRestore\config.deni`、`Darra.Core.dll` 与 `STF_EC_SyncAxis.exe` 存在。
4. 以**管理员权限**运行 `bin\Debug\STF_EC_SyncAxis.exe`，按「六、操作步骤」执行。

## 报警 / 诊断 (同步轴专用)

主界面「轴总览」下方新增 **报警状态横幅**(绿=正常 / 橙=警告 / 红=故障)+ **报警明细表**(时间/轴/严重度/类型/消息/状态)+ **[报警复位]** 按钮; 出问题的轴在总览表中整行标红。

### 报警分两大类

**同步类**
- **跟随误差**: |实际位置 − 本周期下发目标| 连续超限(默认 5000 脉冲, 按脉冲计与 CPR 无关)→ 故障。
- **同步中掉OP**: 轴在同步运行中掉出 OperationEnabled → 故障。
- **驱动故障**: 状态字 Fault 或 0x603F 错误码非 0 → 故障。
- **AL状态**: 从站 AL 状态码非 NoError(如 SyncManagerWatchdog)→ 故障(带枚举名)。
- **DC失步**: 从站 DC 不同步 / 偏差过大 → 警告(DCSyncLost 事件偏差超半周期升故障)。

**通讯类**
- **掉站 / 掉OP**: 从站离线(SlaveOffline / IsLost)或掉出 OP → 故障。
- **链路断**: 主/副链路断 或 master.LinkState 降级 → 故障/警告(端口级精确定位)。
- **主站掉OP**: 主站掉出 OP → 故障。
- **紧急码**: Emergency 事件(错误寄存器 bit4/5 = 故障, 否则警告)。
- **丢帧**: PDO 连续丢帧 ≥ 5 → 故障, 否则警告。
- **WKC短缺**: 实测 WKC < 期望 → 报警并由 IsLost 逐轴定位。不要停 OP、不要改期望 WKC、不要去使能还在响应的轴。
- **身份不符**: 接错型号 → 故障(组停)。

### 反应: 组停 + 闭锁

任一 **故障** 级报警 → **组停**: 停虚拟主轴 + **全组受控停去使能** (`0x0002` 斜坡 → 确认 QuickStopActive → `0x0000` 回 SwitchOnDisabled，需要时再 `0x0006`) + **闭锁**。
- 同步是耦合运动: 一轴停而其它继续跑会撕裂机构, 故默认全停。
- 闭锁期 **[启动同步] / [全部使能] 被拦**, 必须 **[报警复位]**(要求全轴无驱动故障)才解锁。
- **[全部去使能(急停)] 永远可用**。
- 从站掉线恢复 **不自动重使能**: 上线仅清离线报警, 需人工 [全部故障复位] + [全部使能]。

### 防误报

- 启动同步 / 改齿比 / 刚使能 / 故障复位后有 **~200ms 宽限期** 不判跟随误差(实际正在追目标, 必有大偏差 = 正常瞬态)。
- 跟随误差需 **连续 ~50ms** 超限才报(防单帧 DC 抖动)。
- 阈值默认 5000 脉冲；**实际生效阈值 = 该值 + 4×|本周期目标增量|**（CSP 下实际位置天然滞后目标约一个周期增量，高速/大齿比时固定阈值会误报）。可按轴在 `AxisController.FollowErrLimit` 整定；产品建议收紧到 500~1000。

### 线程模型 (报警安全)

- **PDO 热路径(每周期, 默认 500µs)**: 只算跟随误差 + 置 `volatile` 闩, 完全无锁、不碰 UI/SDK 托管属性。
- **后台(50ms)**: 据闩 + 轮询 SDK 属性(IsLost/State/ErrorCode/链路/DC/WKC)在 `AlarmManager`(内部 lock)升降报警, 再 Invoke 刷 UI。
- **事件回调线程**: 走 `AlarmManager.Enqueue` 无锁队列投递, 由后台 Drain 落地。

> 诊断提示: WKC=0 / 扫不到从站 ≠ 链路断。先看链路断/掉站报警定位真实断点, 别先归因线缆。