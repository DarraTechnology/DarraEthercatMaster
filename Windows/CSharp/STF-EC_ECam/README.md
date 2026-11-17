# STF-EC 电子凸轮 (Electronic Cam)

基于 Darra EtherCAT Master 类库的 **STF-EC 步进驱动器** *电子凸轮* 演示案例，WinForms 界面。一根**虚拟主轴**驱动多根从轴，每根从轴的位置按设定的**凸轮曲线**跟随主轴相位运动 —— 这就是包装、印刷、飞剪、灌装等场合里机械凸轮的电子化替代。

**轴数由 `config.deni` 实际扫描到的从站数量决定** (`master.SlaveCount`)，界面按轴数自动生成总览表。**本仓不随附 `config.deni`**（`.gitignore` 把 `*.deni` 排除在案例目录之外），必须先用主站 GUI 从真实从站扫描导出，放到 `EtherCATRestore/EtherCATRestore/`（见 [config.deni 用法](#configdeni-用法)）。导出 5 台 STF-EC (PhysAddr 0x1001~0x1005) 时，界面就是 5 根可作凸轮从轴的轴。

> 风格与同目录 `STF-EC_CSP_PP` 多轴案例一致 (同一套 CiA 402 状态机 + PDO 周期回调 + 异步日志 + PDO 重映与尺寸自检)，本例把"逐轴 CSP/PP 点动定位"换成"逐轴 CSP 跟随虚拟主轴"。

## 电子凸轮原理

机械凸轮：主轴每转一圈，从动件按凸轮轮廓做一段确定的位移 —— 从动件位移是主轴转角的函数 `s = f(θ)`。
电子凸轮就是把这条凸轮轮廓做成**数学曲线 / 凸轮表 (cam table)**，由控制器实时计算下发：

- **虚拟主轴 (Master)**：本例不用真实编码器，用软件相位 `masterPhase ∈ [0,1)` 当主轴，每个 PDO 周期推进 `Δphase = (主轴RPM / 60) × (master.LoopCycle / 1e9)`，到 1 自动回 0 循环。一圈 = 相位 0→360°。（周期取自 `master.LoopCycle`（单位 **ns**），**不写死 1 ms**：换 0.5 ms / 2 ms 总线周期，相位速度自动跟着变，不会出现「界面 60 RPM、实际 30/120 RPM」。）
- **凸轮表 / 插值**：从轴位移 = `Cam(曲线, 主轴相位)`。本例用解析曲线函数代替离散凸轮表 (相当于无限细分 + 连续插值)，避免查表/线性插值的台阶。
- **挂载 (Engage)**：从轴勾选"挂载"才跟随主轴；脱开则停在原地。`Base` 在**点「启动凸轮」时**统一快照各挂载轴当前实际位置，从轴目标 = `Base + Cam(...) * 行程`。注意：**挂载复选框本身不快照 `Base`**，且快照时未补偿 `Cam(相位)`，所以启动瞬间的跳变量 = `Cam(当前相位) × 行程`（正弦在相位 0 启动恰好为 0；摆线 / 直线在相位 0 时为 −1×行程）。要无跳变启动，必须在快照 `Base` 时扣除 `Cam(当前相位) × 行程`（本案例未做这项补偿）。
- **相位偏移 (Phase Offset)**：每根从轴可设各自的相位偏移 (度)，让多轴在凸轮上错开 —— 例如 5 轴各偏 0/72/144/216/288° 即在一个周期内均匀分布。
- **曲线类型 + 行程**：全局选曲线 (正弦/摆线/直线) 与行程 (脉冲)，曲线给出 -1..1 的归一化位移，乘以行程得到实际脉冲偏移。

从轴目标位置公式 (每周期, 每挂载轴)：

```
output.TargetPosition = Base + (int)Round( Cam(曲线, frac(masterPhase + 相位偏移/360)) * 行程 )
```

## 为什么只用 CSP (Mode = 8)

电子凸轮要求**每个控制周期都精确下发一个新目标位置**，并与总线周期硬同步 —— 这正是 **CSP 周期同步位置** 的语义：

- 主站每周期 (按 `master.LoopCycle`，典型 1ms) 把算好的凸轮目标位置写入 `0x607A`，驱动器只做位置跟随，**轨迹由主站算**。
- 需要 **DC Sync0 (= 总线周期)** 把各从站时钟对齐到同一节拍，多轴凸轮才不会彼此漂移；连接时 `if (slave.HasDC) slave.ConfigureDC(周期ns)` 启用（参数单位 **ns**，取值 = `master.LoopCycle`），同时把 `0x10F1:02` 写为 `65535`。
- PP (轮廓位置, Mode=1) 是驱动器**内部生成轨迹**的点到点定位，主站给不了逐周期的凸轮形状，**不适合凸轮**，本例不提供 PP 分支。

## 主站只算 CSP 跟随

主站职责很轻：① 推进虚拟主轴相位；② 对每根挂载从轴，用其相位偏移取曲线值算目标位置；③ 维持 CiA 402 使能握手 (`0x06 → 0x07 → 0x0F`，故障复位本案例发 `0x80`) 并把目标位置写进 RxPDO。不做内部插补、不做轨迹规划 —— 凸轮形状完全由曲线函数决定。

## 三种凸轮曲线 (`Cam(type, u)`，u = 主轴相位 ∈ [0,1)，返回 -1..1)

| 类型 | 名称 | 公式 | 特点 |
|------|------|------|------|
| 0 | 正弦 Sine | `sin(2πu)` | 一圈内一个完整正弦往复，加减速平滑，常用 |
| 1 | 摆线 Cycloidal | 0→0.5 平滑上升 0→1，0.5→1 镜像回落 1→0，再映射到 -1..1 | 起停加速度连续 (无冲击)，高速凸轮首选 |
| 2 | 直线/电子齿轮 | `2u-1` (线性斜坡；相位回绕时按锯齿回程) | 位移与主轴相位成正比；但相位在 `[0,1)` 回绕，每圈末尾目标会回退 2×行程。**无界 1:1 电子齿轮**（累计主轴位置、不回绕）见 `STF-EC_SyncAxis` 案例 |

> **同步轴 = 凸轮的直线特例**：凸轮曲线取"直线"时，从轴位移与主轴相位成比例。注意本案例的主轴相位是 `[0,1)` **循环**量，直线段到 1 会回到 0（锯齿回程，位置目标回退 2×行程），所以它是"循环凸轮"的直线段，不是无界跟随；要做累计主轴位置的电子齿轮 / 同步轴，见 `STF-EC_SyncAxis`（主轴位置不取模）。

界面右侧 `凸轮设置` 面板实时绘制当前选中曲线的预览 (位移 = f(主轴相位))。

## 设备信息

| 项 | 值 |
|----|----|
| 厂商 | Shanghai AMP&MOONS' Automation (鸣志) |
| VendorId | `0x00000168` |
| 型号 | STF-EC |
| ProductCode | `0x02` |
| 轴数 | 由 `config.deni` 扫描结果决定 (`master.SlaveCount`)；本仓不随附 DENI |
| 协议 | CoE (CiA 402, Profile 402) |
| 同步 | DC Sync0 = 总线周期 (`master.LoopCycle`，典型 1 ms)，CSP 必需 |
| ESI | 厂商提供的 `AMA Stepper EtherCAT v3.1.6.xml`（**本仓未随附**；先在主站 GUI 导入 ESI，再扫描导出 DENI） |
| SDK | NuGet `Darra.EtherCAT.Master` **2.13.9**（.NET Framework 4.7.2 / x64） |
| 接线 | PC 专用网卡（主站主口）→ 从站 1 ECAT-IN → ECAT-OUT → 下一台 ECAT-IN；DENI 只声明一张网卡，**不启用冗余**，主站副口留空 |
| 运行机器 | 连接真实 STF-EC 从站的 Windows x64 测试机或现场机；开发机只编译 |

## PDO 映射 (STF-EC 默认，与 STF-EC_CSP_PP 同)

| 方向 | PDO | 条目 | 字节 |
|------|-----|------|------|
| RxPDO 输出 | 0x1600 | ControlWord(0x6040) + ModesOfOperation(0x6060) + TargetPosition(0x607A) | 7 |
| | 0x1601 | ProfileVelocity(0x6081) + ProfileAcceleration(0x6083) + ProfileDeceleration(0x6084) | 12 |
| | 0x1602 | TargetVelocity(0x60FF) | 4 |
| | 0x1603 | PhysicalOutputs(0x60FE:1) + TouchProbeFunction(0x60B8) | 6 |
| TxPDO 输入 | 0x1A00 | ErrorCode(0x603F) + StatusWord(0x6041) + ModesOfOperationDisplay(0x6061) | 5 |
| | 0x1A01 | PositionActualValue(0x6064) | 4 |
| | 0x1A02 | VelocityActualValue(0x606C) | 4 |
| | 0x1A03 | DigitalInputs(0x60FD, 4 B) + TouchProbeStatus(0x60B9, 2 B) + TouchProbe1/2 Pos/Neg(0x60BA~0x60BD, 4×4 B) | 22 |

> **RxPDO 输出 29 字节 / TxPDO 输入 35 字节**。0x1A00 中错误码在前、状态字在后，结构体 `STF_Input` 已照此排列。连接时经 CoE 把 `0x1C12 / 0x1C13` 重映成完整 4+4，并用 `OutputsByteCount / InputsByteCount` 与结构体 `Marshal.SizeOf` 自检。
>
> **单位换算**：`0x607A` 与 `0x6064` 使用同一位置单位（counts）；界面「行程」也是脉冲。counts/圈**由驱动器提供，代码里没有常量可改**：连接时逐轴 SDO 实读 `0x2604:00`（STF-EC Steps per Rev），读不到再试 `0x608F:01`（CiA 402 编码器分辨率）。两者都读不到 = CPR 未知，位置列只显示原始计数并标注（不猜 10000）；改细分或电子齿轮比 `0x6091`（负值 = 反向）后重连即可。

## config.deni 用法

**仓库不随附 `config.deni`。** 根 `.gitignore` 对案例目录只放行 `*.cs / *.csproj / *.resx / *.txt / *.bat / README.md / app.config / app.manifest`，`config.deni` 在排除之列 —— **clone 下来这个文件不存在，属于预期**，不是打包漏了。

**要跑起来，自己导出一份放到源目录：**

```
EtherCATRestore/EtherCATRestore/config.deni      ← 放这里（与 EtherCATRestore.csproj 同级）
```

编译时 csproj 的通配符 `EtherCATRestore\**\*.*`（排除 `obj/`、`bin/`）把它复制到 `bin\<Debug|Release>\EtherCATRestore\config.deni`，程序运行时只读这个输出路径（`GetDeniPath()` = `exe目录\EtherCATRestore\config.deni`）。**根目录那份 `config.deni` 不参与编译，也不被程序读取**，只是本地留下的导出副本。

若没放：点「连接」直接弹「配置文件不存在: <路径>」，不会加载半套配置、也不会发起扫描。

导出要求：

- 用 **Darra 主站 GUI 扫描真实从站后导出**，不能手工编写 —— 带 SHA256 校验 + 逐字节 PDO/FMMU 启动指令，必须对应真实从站。
- 保持 STF-EC **默认 PDO 分配** (RxPDO 29 / TxPDO 35)，导出后界面轴数自动适配，无需改代码；若改了 PDO 分配，必须同步修改 `MainForm.cs` 的 `STF_Output / STF_Input` 结构体。
- **DENI 绑定导出机的网卡**：里面写死 `\Device\NPF_{GUID}` + `InterfaceMAC` + `MachineName`。换机器/换网卡要么在本机重新导出，要么在链式初始化里用 `.SetENI(deni).SetNetwork("网口名")` 覆盖网口（`SetNetwork` 写在 `SetENI` 之后才覆盖）。
- 参考：本仓历史上的一份 5 轴导出是 PhysAddr `0x1001~0x1005`、VendorId `0x00000168` / ProductCode `0x02`、`<deni:ExpectedSlaveCount>5`，仅供对照，不要当随附文件用。
- `run.bat` 同样不入库（案例目录只放行上面那几类文件）；要跑这个控制台直接 `dotnet run --project EtherCATRestore/EtherCATRestore/EtherCATRestore.csproj`。

## 操作步骤

1. **连接**：点「连接」，从 Build 后的 Init 起走 **PreOp（PDO 重映 + DC 配置）→ SafeOp（尺寸自检）→ OP**，进入 CSP。
2. **全部使能**：在「全局控制」点「全部使能」(未勾选「选」列 = 作用全部轴)，各轴进入 OperationEnabled。
3. **选曲线 + 行程**：右侧「凸轮设置」选曲线 (正弦/摆线/直线) 和行程脉冲；预览区即时显示曲线形状。
4. **(可选) 设相位偏移**：在轴总览表「相位偏移°」列给各轴填不同角度，让多轴在凸轮上错开。
5. **全部挂载**：点「全部挂载」(或逐轴勾「挂载」列)，把从轴挂到凸轮。
6. **启动凸轮**：在「虚拟主轴」设主轴 RPM，点「启动凸轮」—— 主轴相位开始推进，挂载轴按曲线跟随；「停止」让各轴停在当前位置，「相位归零」重新快照各轴 `Base` 并把主轴相位清零。**归零不保证无跳变**：正弦在相位 0 处为 0，摆线 / 直线在相位 0 处为 −1×行程（见上节公式）。

## 安全约定 (会真实驱动电机)

- 连接/上电后 **不会自动运动**：目标位置初始化为当前实际位置；未挂载或凸轮未运行时，从轴保持当前位置。
- **必须先「使能」再「挂载」再「启动凸轮」** 才会运动；`Base` 在「启动凸轮」时快照，启动瞬间目标跳变量 = `Cam(当前相位) × 行程`（见上节），不是无条件无跳变。
- 「停止」立即停止相位推进 (各轴保持)，「全部脱开 / 全部去使能」可随时退出跟随。
- **软件急停 / 去使能不替代安全回路**：硬接线急停、STO、正负限位和机械清场必须独立有效。凸轮是耦合运动，机构夹点 / 行程必须按最坏相位预留；首次上电先空载、低速、小行程确认方向与急停。

## 伺服启动易错点 (CiA 402 / PDO / DENI)

换任何 CiA 402 伺服从站时，先核对这三条，再谈凸轮：

### DENI
- `config.deni` **不可手工编辑**，必须用主站 GUI 扫描真实从站后导出。缺文件或拓扑不符会进不了 OP。
- 导出时保持 STF-EC 默认 PDO 分配 (Rx 29 / Tx 35)。轴数变了界面会自动适配。

### PDO
- 结构体字段顺序必须与 DENI 条目逐字节一致；**0x1A00 错误码在前、状态字在后**。
- 出厂默认 PDO 往往偏短：PreOp 经 CoE 重映 `0x1C12`/`0x1C13`，并用字节数与结构体自检。
- 电子凸轮 **只用 CSP (`0x6060=8`) + DC Sync0 = 总线周期**。PP 是点到点，主站给不出逐周期凸轮形状。

### CiA 402
- 控制字 `0x6040`：`0x06 → 0x07 → 0x0F`，每步按 `0x6041` 实测状态推进；**本案例故障复位发 `0x80`**，若驱动器要求 bit2 保持 1，按标准改成 `0x0006 → 0x0086` 上升沿。状态字掩码：`(sw & 0x6F) == 0x27` = OperationEnabled，`(sw & 0x4F) == 0x08` = Fault。连接后不自动使能；未使能 / 未挂载时目标 = 实际。
- `Base` 在「启动凸轮」时快照（不是挂载时），从轴目标 = `Base + Cam(...) * 行程`；启动前应让相位归零或按 `Cam(相位)×行程` 预留跳变量。
- WKC 实测小于期望 = 有从站没响应：报警并按 `IsLost` 定位，不要停 OP、不要改期望 WKC。WKC=0 也不等于线缆断了。

## 报警 / 诊断

界面底部「报警状态横幅 + 报警 / 诊断列表」实时反映总线与各凸轮从轴的健康状态。报警分三档严重度：**故障 (红)** / **警告 (橙)** / **信息 (灰)**；列表保留历史 (已恢复条目灰显)，故障源排除后点「报警复位」清理。

报警管理器线程安全：PDO 热路径只置 volatile 闩 + 事件回调线程入队，统一由 50ms UI 消费侧 `DrainPending` + `DetectAlarms` 决策呈现，生产侧不碰 UI。

### 报警类型

| 类型 | 来源 | 严重度 | 说明 |
|------|------|--------|------|
| 跟随误差 | PDO 闩 (50ms 决策) | 故障 | **挂载从轴 实际位置 vs 凸轮目标位置** 偏差连续超限 (去抖 ≈50ms)。阈值随凸轮速度自适应 (`静态值 + 4×每周期目标增量`)，避免高速/大行程误报 |
| 掉OP / 驱动故障 | PDO 闩 / 状态字 | 故障 | 凸轮运行中某轴掉出 OperationEnabled；或状态字 Fault / `0x603F` 错误码 |
| 掉站 / AL状态 | SDK 属性轮询 | 故障 | `slave.IsLost` / `State≠OP`；`slave.ErrorCode` (AL 状态) ≠ NoError |
| 链路断 | SDK 属性轮询 | 故障/警告 | 主链路断 = 故障；副链路断 / 主站链路降级 (PrimaryOnly/SecondaryOnly) = 警告 |
| DC失步 | SDK 属性轮询 | 警告 | `Diagnostics.DC.IsInSync=false`，多轴凸轮时钟漂移 |
| 主站掉OP / 丢帧 / WKC短缺 / 身份不符 / 紧急码 | 主站事件 / 主站级轮询 | 故障/警告 | 全局级 (主站) 报警；丢帧/WKC 连续超阈升为故障 |

### 组停 (Group Stop)

凸轮是多轴同步运动 —— 一旦某轴出现**故障级**报警，继续动其它轴会撕裂机构。故障触发 **组停**：

1. **停凸轮** (`_camRunning = false`，主轴相位停止推进)；
2. **全组去使能** (各轴目标钳到当前实际位置，控制字写 `0x0000` Disable Voltage——不是 Quick Stop `0x0002`)；
3. **闭锁** (`_groupStopLatched`)：拦截「启动凸轮」「全部使能」「全部挂载」，需排除故障源后点「报警复位」解锁。
   「全部去使能 (急停)」「全部脱开」**永远可用**，不受闭锁限制。

> 「报警复位」不能 ack 掉**仍存在的活故障**：清掉激活闩后，下个 50ms 周期 `DetectAlarms` 会重新升起轮询类故障 (掉站/AL/链路/跟随误差) 并重新组停；纯事件型 (身份不符/主站掉OP/丢帧/紧急码) 因无周期 Clear 来源，由「报警复位」清。复位前若仍有轴处于驱动故障态，先做「全部故障复位」。

### 跟随误差的防误报 (grace)

凸轮"刚挂载/启动/改轨迹"时，从轴实际位置正追赶新目标，瞬态偏差大但属正常。为此每轴有 **grace 宽限** (≈200ms，按 `master.LoopCycle` 换算成总线拍数，不是写死 200 拍)：下列操作触发 grace 重置，宽限期内不判跟随误差：

- **启动凸轮** (所有已挂载轴)；
- **挂载 / 脱开** 切换 (总览表「挂载」列)；
- **改曲线** (曲线类型下拉)；
- **改行程** (行程脉冲)；
- **改相位偏移** (总览表「相位偏移°」列)。

> 同步类报警 (跟随误差/掉OP) 来自 PDO 热路径闩；通讯类报警 (掉站/链路/DC/WKC/丢帧) 来自 SDK 属性 + 主站事件轮询。两类经同一 `AlarmManager` 去重 (键 = `轴|类型`)，互不抢占。

## 用到的 SDK API (Darra EtherCAT Master 类库)

| 类别 | API |
|------|-----|
| 主站构建 | `var r = new DarraEtherCAT().SetENI(deni).EnableAutoStartup().Build();` — `Build()` 返回 `BuildResult`（`Success` / `Message` / `Master`），案例取 `r.Master` |
| 状态转换 | `master.SetState(EcState.PreOp / SafeOp / OP)` → **`bool`**（每步都判返回值，失败不继续往上走） |
| 时间基准 | `master.LoopCycle`（**`uint` 纳秒**，PDO 交换周期）—— 虚拟主轴相位推进、`ConfigureDC` 的 Sync0、grace/去抖/受控停的 ms 判据全部按它换算，不写死 1 ms。⚠ 现状：DENI 里的 `<deni:CycleTime>` **不会**自动套到 `LoopCycle`（SDK 保持 1 ms 默认），要跑非 1 ms 周期必须显式写 `master.LoopCycle = 周期ns`（在 `SetState` 之前）|
| DC 同步 | `slave.HasDC` / `slave.ConfigureDC(周期ns)`（单位 **ns**，取值 = `master.LoopCycle`）；连接时还把 `0x10F1:02` 写为 `65535` 放宽同步错误容限 |
| SDO 读写 | `slave.CoE.SDOWrite(idx, sub, bytes)` / `SDORead(idx, sub, out SdoReadResult)`（PDO 重映 0x1C12/0x1C13、CPR 实读）；写/读都查 `SdoWriteResult` / `SdoReadResult` 的 `Ok` / `AbortCode` / `Wkc` |
| PDO 尺寸 | `slave.OutputsByteCount` / `slave.InputsByteCount` (与结构体自检) |
| PDO 映射 | `slave.PDO.InputsMapping<T>()` 返回 `ref readonly T`（只读）/ `slave.PDO.OutputsMapping<T>()` 返回 `ref T`（可写）；本例每拍各取一次 ref —— **不要长期缓存 ref**：SDK 的掉线守卫只在「取 ref 那一刻」判定，缓存会绕过守卫继续读掉站前的陈旧帧。**从站离线时 `InputsMapping<T>()` 抛 `PdoInputStaleException`**，热路径先判 `IsLost` 或接住异常 |
| 事件 | `master.Events.StateChanged / SlaveStateChanged / EmergencyEventDetailed / SlaveOffline / SlaveOnline / PDOFrameLoss / DCSyncLost / RedundancyModeChanged / SlavePortLinkChanged / SlaveIdentityMismatch` |
| 诊断 (报警轮询) | `slave.IsLost / State / ErrorCode (AL) / PrimaryLinkBroken / SecondaryLinkBroken / Diagnostics.DC.IsInSync`（`SyncTimeDifference` 是 **`int?`**：无 DC / 读失败为 null，不能当 0 显示）；`master.LinkState`；`DarraEtherCAT.GetGroupExpectedWKC / GetGroupActualWKC(MasterNumber, 1)`（expected 是配置期固定真值，**只报差值，绝不下调**） |
| 中止/关闭 | `DarraEtherCAT.Abort()` / `master.Close()` |

## 项目结构

```
STF-EC_ECam/
├── MainForm.cs              # 主窗体 (STF_Output/STF_Input + CiA402 + 虚拟主轴 + Cam() 曲线 + CSP 跟随回调 + AlarmManager 报警/诊断 + 组停闭锁)
├── MainForm.Designer.cs     # 界面布局 (虚拟主轴 / 凸轮设置+预览 / 轴总览 / 报警状态横幅+报警列表 / 全局控制 / 日志)
├── Program.cs               # 程序入口 (另有 --ui-audit 只读界面自检)
├── STF-EC_ECam.csproj       # .NET Framework 4.7.2 (x64), NuGet Darra.EtherCAT.Master 2.13.9
├── config.deni              # ★ 不入库 (gitignore) — 本地导出副本; 程序实际读 EtherCATRestore 下那份
├── EtherCATRestore/         # 多轴状态恢复控制台 + 运行期 config.deni 源目录
└── Properties/
```

## 编译运行

> **不要用 `dotnet build`**：本工程是老式 csproj（`ToolsVersion="4.0"`，没有 `Microsoft.Common.props` 导入），
> `dotnet build` 会报 CS0246。必须用 Visual Studio 或 `MSBuild.exe` 并指定 x64：
>
> ```powershell
> & "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe" `
>   .\STF-EC_ECam.csproj /restore /p:Configuration=Debug /p:Platform=x64
> ```
>
> MSBuild 路径按本机安装的 VS 版本调整；产物只有一份 `bin\Debug\`（Release 为 `bin\Release\`）。
>
> **构建依赖 `VMProtectSDK64.dll`**：同目录 `Directory.Build.targets` 契约会在 Build 后把它从
> `第三方运行库\VMProtectSDK64.dll`（随 git 入库）或回退路径 `Darra_EtherCAT_Drive\main\core\utils\VMProtectSDK64.dll` 复制到输出目录（`Darra.Core.dll` 静态依赖它，缺了启动就 `LoadLibrary` 126）。
> 首选那份二进制已入库，clone 后直接编译即可；两处都缺失时构建报「找不到 VMProtectSDK64.dll」并列出这两个路径。

1. 用 Visual Studio 打开 `STF-EC_ECam.csproj`（平台 x64），NuGet 还原 `Darra.EtherCAT.Master` 2.13.9。
2. **先导出 `config.deni` 放到 `EtherCATRestore/EtherCATRestore/`**（本仓不随附，见 [config.deni 用法](#configdeni-用法)）；换拓扑时重新导出覆盖它。
3. 编译，确认 `bin\Debug\EtherCATRestore\config.deni`、`Darra.Core.dll`（以及 `VMProtectSDK64.dll`，由同目录 `Directory.Build.targets` 契约从案例树自带的 `第三方运行库\` 自动复制）与 `STF_EC_ECam.exe` 存在。
4. 以**管理员权限**运行 `bin\Debug\STF_EC_ECam.exe`。
5. 按「操作步骤」连接 → 全部使能 → 挂载 → 启动凸轮。

> 依赖：Windows x64 测试机 / 现场机（开发机只编译），.NET Framework 4.7.2，官方安装器安装并绑定专用网卡，管理员权限。驱动只走官方安装器的静默安装 / 卸载流程，不要手拷 `.sys` 或手工 `netcfg` 绑卡。
