# STF-EC 多轴步进驱动器 CSP/PP 运动控制

基于 Darra EtherCAT Master 类库的 **STF-EC 步进驱动器** *多轴* 运动控制案例，WinForms 界面，支持 **CSP** (周期同步位置) 和 **PP** (轮廓位置) 两种模式。

**轴数由 `config.deni` 里扫描到的从站数量决定** (`master.SlaveCount`)，界面按轴数自动生成总览表。**仓库不随附可用的 `config.deni`** —— 必须用主站 GUI 扫描你自己的 STF-EC 后导出（见下节「config.deni」）。

界面分三块：**轴总览表** (逐轴 驱动状态/状态字/错误码/实际位置/目标位置/速度/到位/使能, 可勾选) + **全局控制** (全部使能/去使能/故障复位/回零/急停, 作用于勾选轴) + **选定轴控制** (单轴 使能/点动/定位/回零)。

> 风格与同目录 `Ezi-SERVO2_CSP_PP` 案例一致 (同一套 CiA 402 状态机 + PDO 控制线程 + 异步日志)，按 STF-EC 的对象字典和 PDO 布局适配，并扩展为多轴。

## 设备信息

| 项 | 值 |
|----|----|
| 厂商 | Shanghai AMP&MOONS' Automation (鸣志) |
| VendorId | `0x00000168` |
| 型号 | STF-EC |
| ProductCode | `0x02` |
| 轴数 | 以 `config.deni` 扫描到的从站为准 (`master.SlaveCount`)，界面自动适配 |
| 协议 | CoE (CiA 402, Profile 402) |
| ESI | 厂商提供的 `AMA Stepper EtherCAT v3.1.6.xml`（**本仓未随附**；先在主站 GUI 导入 ESI，再扫描导出 DENI） |
| SDK | NuGet `Darra.EtherCAT.Master` **2.13.9**（.NET Framework 4.7.2 / x64） |
| 接线 | PC 专用网卡（主站主口）→ 从站 1 ECAT-IN → 从站 1 ECAT-OUT → 从站 2 ECAT-IN → …；导出 DENI 时只选一张网卡，**不启用冗余**，主站副口留空 |
| 运行机器 | 连接真实 STF-EC 从站的 Windows x64 测试机或现场机；开发机只编译 |

## 运动模式

### CSP (周期同步位置, Mode = 8)
- 主站每周期下发目标位置 (`0x607A`)，驱动器跟踪执行；点动/定位由主站做位置插值。
- 需要 DC Sync0 同步（周期取 `master.LoopCycle`，典型 1 ms），连接时 `if (slave.HasDC) slave.ConfigureDC(master.LoopCycle)` 启用（参数单位 **ns**）；配置失败即中止连接，不带着各轴不同步继续跑。

### PP (轮廓位置, Mode = 1)
- 驱动器内部生成运动轨迹，主站下发目标位置 (`0x607A`) + 轮廓速度 (`0x6081`)。
- 使用 Free Run 同步 (SM2/SM3 SyncType=0)，无需 DC Sync，适合点到点定位。

## DENI 的 PDO 支持哪些运行模式

`config.deni` 的默认 PDO 同时映射了 **目标位置 0x607A** 和 **目标速度 0x60FF**，加上完整的 控制字/状态字/模式字/实际位置/实际速度，所以这一份 PDO **不改映射** 即可驱动 CiA 402 的 **6 种模式** (由 `0x6060` 选择)：

| 模式 | 0x6060 | 关键 PDO 对象 | 本 PDO | 同步 |
|------|--------|---------------|--------|------|
| PP 轮廓位置 | 1 | 0x607A + 0x6081/0x6083/0x6084 | ✅ | Free Run |
| PV 轮廓速度 | 3 | 0x60FF + 0x6083/0x6084 | ✅ | Free Run |
| HM 回零 | 6 | 0x6040 bit4 + 0x6041；0x6098/0x6099/0x609A 经 SDO | ✅ | Free Run |
| CSP 周期同步位置 | 8 | 0x607A (每周期下发) | ✅ | DC Sync0 |
| CSV 周期同步速度 | 9 | 0x60FF (每周期下发) | ✅ | DC Sync0 |
| Q 厂商程序 | -1 | 0x6060=-1 + 0x6040 启动；0x2007 段号经 SDO | ✅ | Free Run |

**唯一不支持**：轮廓扭矩 PT (Mode=4) —— 需要映射 **0x6071 Target torque** (本 PDO 未映)，且仅 **StepSERVO (SSDC)** 才有扭矩模式，STF 纯步进的 `0x6502 Supported drive modes` 不含扭矩位。

> 本示例界面默认提供 **CSP / PP** 两种 (最常用)。要跑 PV/CSV/HM/Q，只需把 `0x6060` 写成对应值 + 走相应控制时序，**PDO 不用改、config.deni 不用重导**。

## 为什么只有一份 config.deni

与 Ezi-SERVO2 (CSP/PP 用两份 config) 不同：**STF-EC 的默认 PDO 分配同时包含 CSP 与 PP 需要的全部对象**，所以 **CSP/PP 共用同一份 config.deni**，模式在运行时切换：

- CSP：连接时 `if (slave.HasDC) slave.ConfigureDC(master.LoopCycle)` 启用 Sync0（参数单位 **ns**，周期直接取 `master.LoopCycle`，典型 1000000 ns = 1 ms），`Modes of Operation (0x6060)` = 8；同时把 `0x10F1:02`（同步错误计数器上限）写为 `65535`。
- PP：连接时写 `0x1C32:1 = 0` / `0x1C33:1 = 0` 切 Free Run，`0x6060` = 1；同样把 `0x10F1:02` 写为 `65535`。

`0x6060` (运行模式) 在 RxPDO 0x1600 中，每周期由 PDO 直接下发，无需额外 SDO。

## config.deni（必须用 GUI 扫描后自行导出）

**仓库不随附 `config.deni`**：它是「某一台机器 + 当次拓扑」的导出件，和具体网卡、从站一一绑定，不能当通用配置用。

- 导出件里带 `deni:Interface`（该机网卡的 `\Device\NPF_{GUID}`）、`InterfaceMAC`、`MachineName`，以及每台从站的 PhysAddr / VID / PID / 逐字节 PDO·FMMU 启动指令 + SHA256 校验。
- SDK 选卡顺序是 MAC → 网卡名 → 网卡描述 → 从站数探测，所以换机器时网卡这一层有兜底；但**从站拓扑（型号、数量、顺序、PDO 分配）必须真的对得上**，否则进不了 OP。
- 因此：**用 Darra 主站 GUI 扫描你自己现场的从站后导出**，不能手工编写，也不要指望别人的导出件直接跑你的设备。

放到这里（源目录，编译时由 csproj 通配符复制到 `bin\Debug\EtherCATRestore\`）：

```
STF-EC_CSP_PP/
└── EtherCATRestore/EtherCATRestore/config.deni   ← 放这里
```

改完 DENI 后要**重新编译**（或手动复制到 `bin\Debug\EtherCATRestore\`），因为主程序运行时读的是 `bin\Debug\EtherCATRestore\config.deni`。**轴数变了界面会自动适配**，无需改代码。

导出时保持 STF-EC **默认 PDO 分配**:
- RxPDO (`0x1C12`) = `0x1600 + 0x1601 + 0x1602 + 0x1603` = **29 字节**
- TxPDO (`0x1C13`) = `0x1A00 + 0x1A01 + 0x1A02 + 0x1A03` = **35 字节** (含 4 个 Touch Probe 位置值)

> 若改了 PDO 分配，必须同步修改 `MainForm.cs` 中的 `STF_Output` / `STF_Input` 结构体，使字段顺序逐字节对应。

## PDO 映射 (STF-EC 默认, CSP/PP 共用)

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

> **TxPDO 共 35 字节** —— 0x1A03 还映了 4 个 Touch Probe 位置值 (0x60BA~0x60BD)，`STF_Input` 已按此排列。
> 注意 0x1A00 中 **错误码在前、状态字在后**，结构体 `STF_Input` 已照此排列。不要按「状态字总在最前」的习惯去对结构体。

## 对象字典索引 (CiA 402)

| 用途 | 索引 | 说明 |
|------|------|------|
| 控制字 | 0x6040 | 0x06 Shutdown → 0x07 Switch On → 0x0F Enable Operation（按 0x6041 实测状态逐步推进）；**本案例故障复位发 0x0080（bit7）**，标准写法见下方说明；PP 新设定点 bit4 (0x1F) |
| 状态字 | 0x6041 | 解析 CiA402 驱动状态；bit10 到位，bit12 设定点应答 |
| 运行模式 | 0x6060 | 本例 CSP=8 / PP=1 (经 RxPDO 下发); PDO 同样支持 PV=3 / HM=6 / CSV=9 / Q=-1, 见上「运行模式」 |
| 目标位置 | 0x607A | 绝对/相对目标 |
| 实际位置 | 0x6064 | 反馈位置 |
| 实际速度 | 0x606C | 反馈速度 |
| 轮廓速度 | 0x6081 | PP 模式速度 |
| 轮廓加/减速度 | 0x6083 / 0x6084 | PP 模式加减速 |
| 错误码 | 0x603F | 驱动错误码 |
| 同步误差计数上限 | 0x10F1:02 | 非实时主站放宽到 65535 容忍偶发丢帧 |

## 功能

- 连接 / 断开 (Build 后从 Init 起：PreOp（PDO 重映 + 同步配置）→ SafeOp（尺寸自检）→ OP), 一次连接全部轴
- **多轴总览表**: 逐轴实时 驱动状态 / 状态字 / 错误码 / 实际位置 / 目标位置 / 速度 / 到位 / 使能; Fault 或非零错误码红字标记
- **全局控制** (作用于勾选轴, 未勾选 = 全部轴): 全部使能 / 全部去使能 / 全部故障复位 / 全部回零 / 全部急停
- **选定轴控制** (点击总览表选行): 单轴 CiA 402 使能 (0x06 → 0x07 → 0x0F) / 去使能 / 故障复位 (本案例发 0x80；标准可改 0x0006 → 0x0086)
- 点动 Jog：按住正转/反转，松手即停 (作用于选定轴)
- 定位：输入角度，选绝对/相对运行 (作用于选定轴)；回零 (目标位置 0)
- CSP 步/周期、PP 轮廓速度 **逐轴独立** 缓存可调
- 异步日志系统 (避免高频 Invoke 卡 UI)

## 安全约定 (会真实驱动电机)

- 连接/上电后 **不会自动运动**，目标位置初始化为当前实际位置。
- **必须用户显式点击「使能」** 才进入 OperationEnabled，之后才能运动。
- 点动 **松手即停**。
- **软件急停 / 去使能不替代安全回路**：硬接线急停、STO、正负限位和机械清场必须独立有效。首次上电先空载、低速、小行程确认方向与急停。

## 伺服启动易错点 (CiA 402 / PDO / DENI)

换任何 CiA 402 伺服从站时，先核对这三条，再谈运动：

### DENI
- `config.deni` **不可手工编辑**，必须用主站 GUI 扫描真实从站后导出。缺文件或 VID/PID/地址/PDO 不符会进不了 OP。
- **仓库不带 DENI**：没有 `bin\Debug\EtherCATRestore\config.deni` 时点「连接」会明确弹「配置文件不存在」并给出完整路径，不会拿默认值静默凑合。
- **本驱动默认 PDO 已含 CSP 与 PP 全部对象**，两种模式共用一份 DENI，运行时切 `0x6060` 即可。不要按「一模式一份 DENI」去拆（那是 Ezi-SERVO2 那种 PDO 分配不同的机型）。

### PDO
- 结构体字段顺序必须与 DENI 条目逐字节一致。RxPDO 29 / TxPDO 35 字节；**0x1A00 错误码在前、状态字在后**。
- 不少 CiA 402 驱动出厂默认 RxPDO 短于 ESI 完整映射。本例 PreOp 经 CoE 把 `0x1C12`/`0x1C13` **重映成完整 4+4**，否则结构体对不上、任何模式都映射失败。
- 连接时用 `OutputsByteCount` / `InputsByteCount` 与 `Marshal.SizeOf` 自检，尺寸对不上就是映射错了，不要硬跑。
- **CSP 必须 DC Sync0**；**PP 必须 Free Run**。运动量走 PDO，不要再对同一对象另走 SDO。

### CiA 402
- 控制字 `0x6040`：`0x06 → 0x07 → 0x0F`，每步按 `0x6041` 实测状态推进；**本案例故障复位发 `0x0080`**，若驱动器要求 bit2 保持 1，按标准改成 `0x0006 → 0x0086` 上升沿。状态字掩码：`(sw & 0x6F) == 0x27` = OperationEnabled，`(sw & 0x4F) == 0x08` = Fault。PP 新设定点靠 bit4 上升沿。
- 连接后 **不要自动使能**。未使能时目标位置 = 实际位置。
- WKC 实测小于期望 = 有从站没响应：报警并按 `IsLost` 定位，**不要**停 OP、不要改期望 WKC、不要去使能还在响应的轴。WKC=0 也不等于线缆断了。

## 用到的 SDK API (Darra EtherCAT Master 类库)

| 类别 | API |
|------|-----|
| 主站构建 | `var r = new DarraEtherCAT().SetENI(deni).EnableAutoStartup().Build();` — `Build()` 返回 `BuildResult`（`Success` / `Message` / `Master`），案例取 `r.Master` |
| 网卡覆盖 | `.SetNetwork(name, null)` (可选, 默认用 DENI 中网口) |
| 周期 | `master.LoopCycle`（**uint 纳秒**，PDO 交换周期）：案例用它配 DC Sync0、换算界面「脉冲/秒」、换算 PP 超时，不写死 1 ms |
| 状态转换 | `master.SetState(EcState.PreOp / SafeOp / OP)` 返回 `bool`，案例逐级检查失败即中止并关闭主站 |
| DC 同步 | `slave.HasDC` / `slave.ConfigureDC(master.LoopCycle)`（单位 **ns**） |
| SDO 读写 | `slave.CoE.SDOWrite(idx, sub, bytes)` / `slave.CoE.SDORead(idx, sub)`；案例用带 `out SdoWriteResult` / `out SdoReadResult` 的重载逐条核对 abort/WKC |
| PDO 映射 | `slave.PDO.InputsMapping<T>()` 返回 `ref readonly T`（只读）/ `slave.PDO.OutputsMapping<T>()` 返回 `ref T`（可写）。两者都是 0 拷贝；**掉线守卫只在「取 ref 那一刻」生效**（离线抛 `PdoInputStaleException`），所以案例每拍取一次 ref，并在取之前先看 `slave.IsLost` |
| 掉线判定 | `slave.IsLost`（唯一真值入口）。掉线时本轴不读旧输入、不更新输出，强制去使能；恢复后需人工重新使能 |
| 事件 | `master.Events.StateChanged / SlaveStateChanged / EmergencyEventDetailed / SlaveOffline / SlaveOnline / PDOFrameLoss / ProcessDataCyclicSync` |
| 中止/关闭 | `DarraEtherCAT.Abort()` / `master.Close()`（案例先退订 `ProcessDataCyclicSync` 再关，避免 native 释放后回调访问 `Slaves`） |

## 项目结构

```
STF-EC_CSP_PP/
├── MainForm.cs              # 主窗体 (STF_Output/STF_Input 结构体 + CiA 402 状态机 + PDO 控制回调)
├── MainForm.Designer.cs     # 界面布局
├── Program.cs               # 程序入口 (--ui-audit 时只跑程序化布局自检)
├── STF-EC_CSP_PP.csproj     # .NET Framework 4.7.2 (x64), NuGet Darra.EtherCAT.Master 2.13.9
├── Ui/                      # 布局 / 样式 / 布局自检 (MainForm.Layout / MainForm.Audit / UiStyles / CardPanel)
├── EtherCATRestore/
│   └── EtherCATRestore/     # 独立的多轴状态恢复控制台 (net8.0, 直接引 NuGet SDK)
│       ├── Program.cs
│       ├── EtherCATRestore.csproj
│       ├── run.bat          # 可选便捷包装 (存在就直接双击; 没有就用 dotnet run)
│       ├── 把GUI导出的config.deni放这里.txt
│       └── config.deni      # ← 你自己导出的 DENI 放这里 (仓库不带); 编译时复制到 bin\Debug\EtherCATRestore\
└── Properties/
```

## 依赖

- .NET Framework 4.7.2 (x64)
- NuGet 包 `Darra.EtherCAT.Master` **2.13.9** (含 native `Darra.Core.dll`，编译时自动复制)
- 你自己导出的 `config.deni`（**仓库不提供**）：放到 `EtherCATRestore/EtherCATRestore/`，编译时复制到 `bin\Debug\EtherCATRestore\`，必须随程序一起部署
- 官方安装器安装的 DarraRT_Eth 协议驱动 + 已绑定专用网卡（网卡裸帧由 NDIS 驱动完成，不再依赖 Npcap / WinPcap）；不要手拷 `.sys` 或手工 `netcfg` 绑卡
- Windows x64 测试机 / 现场机（开发机只编译），管理员权限运行

## 编译运行

> **不要用 `dotnet build`**：本工程是老式 csproj（`ToolsVersion="4.0"`，没有 `Microsoft.Common.props` 导入），
> `dotnet build` 会报 CS0246。必须用 Visual Studio 或 `MSBuild.exe` 并指定 x64：
>
> ```powershell
> & "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe" `
>   .\STF-EC_CSP_PP.csproj /restore /p:Configuration=Debug /p:Platform=x64
> ```
>
> MSBuild 路径按本机安装的 VS 版本调整；产物只有一份 `bin\Debug\`（Release 为 `bin\Release\`）。

1. 用 Visual Studio 打开 `STF-EC_CSP_PP.csproj` (平台目标固定 x64，native DLL 仅 x64)。
2. **先准备 DENI**：用主站 GUI 扫描你自己的 STF-EC，导出 `config.deni`，放到 `EtherCATRestore/EtherCATRestore/config.deni`（仓库不带这个文件，缺它点「连接」会明确报错）。
3. 编译，确认输出目录 `bin\Debug\` 下生成了 `EtherCATRestore\config.deni`、`Darra.Core.dll` 与 `STF_EC_CSP_PP.exe`（exe 名用下划线，是工程程序集名）。
4. 以 **管理员权限** 运行 `bin\Debug\STF_EC_CSP_PP.exe`。
5. 选择模式 (CSP / PP) → 「连接」→ 总览表出现各轴 → 「全部使能」或选某轴「使能」→ 定位 / 点动。

## 状态恢复控制台 (EtherCATRestore)

`EtherCATRestore/EtherCATRestore/` 是一个不依赖 WinForms 的最小控制台示例：加载同一份 DENI，逐级推到 PreOp → SafeOp → OP，然后每 1 秒打印一次各轴状态字 / 错误码 / 实际位置（只读，不驱动电机）。

```powershell
# 方式一: 直接跑 (需要 .NET 8 SDK)
dotnet run --project .\EtherCATRestore\EtherCATRestore\EtherCATRestore.csproj

# 方式二: 跑编译好的 exe; DENI 默认读 exe 同目录, 也可用第一个参数指定
.\EtherCATRestore\EtherCATRestore\bin\Debug\net8.0-windows\EtherCATRestore.exe [config.deni 路径]
```

`run.bat` 是同目录的便捷包装（目录里有就直接双击，没有就用上面的 `dotnet run`）。循环里逐轴先判 `slave.IsLost`、再捕获 `PdoInputStaleException`：单轴掉线 / 输入映像陈旧只把该轴标出来，不中断其它轴打印，也不把陈旧值当实时值。

> 提示：脉冲/角度换算的 counts/圈**由驱动器提供，代码里没有常量可改**。连接时逐轴 SDO 实读 `0x2604:00`（STF-EC Steps per Rev），读不到再试 `0x608F:01`（CiA 402 编码器分辨率）。两者都读不到 = CPR 未知：位置列只显示原始计数并标注「CPR 未知」，角度类运动命令直接拒绝（不会猜 10000 折算）。改细分或电子齿轮比 `0x6091`（负值 = 反向）后重连即可，由驱动器把新值反映到上面两个对象。
