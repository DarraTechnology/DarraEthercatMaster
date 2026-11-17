# Ezi-SERVO2 CSP / PP 运动控制

基于 Darra EtherCAT Master 类库的 **FASTECH Ezi-SERVO2 伺服电机** 单轴运动控制案例，WinForms 界面，支持 **CSP** (周期同步位置) 与 **PP** (轮廓位置) 两种运动模式。

> 风格与同目录 STF-EC 多轴案例一致 (同一套 CiA 402 状态机 + PDO 控制线程 + 异步日志)，按 Ezi-SERVO2 的对象字典与 PDO 布局适配，聚焦**单轴 + 双模式**。

## 设备信息

| 项 | 值 |
|----|----|
| 厂商 | FASTECH |
| 型号 | Ezi-SERVO2 (EtherCAT) |
| 轴数 | 单轴 |
| 协议 | CoE (CiA 402, Profile 402) |
| ESI | `FASTECH_Ezi-SERVO2_EtherCAT.xml`（工作副本在本仓 `其他依赖文件/ESI/`，该目录被根 `.gitignore` 排除，**clone 后不存在**；请向厂家获取后导入主站 GUI） |
| 同步 | CSP: DC Sync0 1ms；PP: Free Run |
| 脉冲/圈 | 三级降级：① SDO 实读 CiA402 `0x608F:01/:02 × 0x6091:01/:02`，否则读厂商 `0x200C:00` Reference Resolution；② `ezi_axis.json` 手动配置；③ 未知（只显示原始 counts，拒绝角度换算与角度运动）。代码里没有写死的常量，界面与日志逐级标出来源 |
| SDK | NuGet `Darra.EtherCAT.Master` 2.13.9 (.NET Framework 4.7.2 / x64) |
| 接线 | PC 专用网卡（主站主口）→ Ezi-SERVO2 ECAT-IN；ECAT-OUT 接下一台 ECAT-IN。DENI 只声明一张网卡，**不启用冗余**，主站副口留空 |
| 运行机器 | 连接真实从站的 Windows x64 测试机或现场机；开发机只编译，不做总线运行测试 |

## 运动模式

### CSP (周期同步位置, Mode = 8)
- 主站每周期下发目标位置 (`0x607A`)，驱动器跟踪执行；点动 / 定位的轨迹由主站做位置插值。
- `0x6060 = 8` 由 DENI 里的 ESI InitCmd 在 `SO` 转换写入（CSP 的 PDO 映射里没有 `0x6060` / `0x6061`，所以 CSP 下读不到模式回显是正常的）。
- 需要 **DC Sync0 同步** (1 ms 周期)：连接时调 `slave.ConfigureDC(1000000)`（单位 **ns**），**返回 false 直接中止连接**（`slave.HasDC` 为假时提示"从站不支持 DC"），不降级继续跑——CSP 没有 DC Sync0 驱动器会报 E-073。
- CSP 连接时还把 `0x10F1:02`（同步错误计数器上限）写为 `65535`，放宽非实时主站的偶发丢帧容限；这是容错参数，不是同步成功的证明。

### PP (轮廓位置, Mode = 1)
- 驱动器内部生成运动轨迹，主站下发目标位置 (`0x607A`) + 轮廓速度 (`0x6081`)；`0x6060 = 1` 在 RxPDO `0x1601` 里逐周期下发。
- 使用 **Free Run** 同步：连接时写 `0x1C32:01 = 0` / `0x1C33:01 = 0` 关掉 SM 同步，**不要给 PP 开 DC**；同时把 `0x10F1:02` 写为 `65535`。
- PP 连接时写 `0x6067 = 10`（定位容差）。`0x2003 = 2`（**忽略硬件限位输入**）**默认不写**，只有显式要求时才写：命令行 `--disable-hardware-limits`，或 exe 同目录 `Ezi-SERVO2.pp.settings` 里写 `DisableHardwareLimits=true`。写它会关掉驱动器对 DI 限位的响应——上真机前必须确认硬接线急停 / STO / 机械限位仍然有效，不能把驱动限位当成安全回路。

## 为什么需要两份 config.deni (与 STF-EC 不同)

与 STF-EC (CSP / PP 共用一份 config) 不同：**Ezi-SERVO2 的 CSP 与 PP 使用不同的 PDO 映射** (CSP 用 `0x1600 / 0x1A00`，PP 用 `0x1601 / 0x1A01`)，因此本案例为两种模式各配一份 `config.deni`：

```
EtherCATRestore/
├── CSP/EtherCATRestore/    # CSP 模式: config.deni (RxPDO 0x1600 / TxPDO 0x1A00) + 状态恢复控制台
└── PP/EtherCATRestore/     # PP  模式: config.deni (RxPDO 0x1601 / TxPDO 0x1A01) + 状态恢复控制台
```

运行时按所选模式加载对应目录下的 `config.deni`。仓库里随附的两份是**开发台架的导出件**（绑定了导出那台机的网卡名 / MAC 与从站拓扑），换到别的机器连不上是**预期**，不是配置写坏了。换成你现场的拓扑时，用 **Darra 主站 GUI** 扫描真实从站后**分别导出 CSP / PP 两份**覆盖 —— `config.deni` 不可手工编辑 (带 SHA-256 校验 + 逐字节 PDO/FMMU 启动指令，必须对应真实从站)。

## PDO 映射

| 模式 | RxPDO (输出) | TxPDO (输入) |
|------|-------------|-------------|
| CSP | `0x1600`: ControlWord + TargetPosition + PhysicalOutputs + TouchProbeFunction (**12 字节**) | `0x1A00`: StatusWord + PositionActualValue + DigitalInputs + ErrorCode + TouchProbeStatus + TouchProbe1/2 PositiveValue (**22 字节**) |
| PP | `0x1601`: ControlWord + TargetPosition + ProfileVelocity + ModesOfOperation (**11 字节**) | `0x1A01`: StatusWord + PositionActualValue + VelocityActualValue + DigitalInputs + ErrorCode + ModesOfOperationDisplay (**17 字节**) |

> 字段顺序与 `MainForm.cs` 中的 `CSP_Output / CSP_Input / PP_Output / PP_Input` 结构体逐字节对应；改了 PDO 分配必须同步改结构体。

## 对象字典索引 (CiA 402)

| 用途 | 索引 | 说明 |
|------|------|------|
| 控制字 | 0x6040 | 0x06 Shutdown → 0x07 Switch On → 0x0F Enable Operation（每步按 0x6041 实测状态推进）；故障复位走 **0x0006 → 0x0086**（bit7 上升沿 + bit2=1），不写 0x0080；PP 新设定点 bit4 |
| 状态字 | 0x6041 | 解析 CiA 402 驱动状态；bit10 到位，bit12 设定点应答 |
| 运行模式 | 0x6060 | CSP = 8 / PP = 1 |
| 目标位置 | 0x607A | 绝对 / 相对目标 |
| 实际位置 | 0x6064 | 反馈位置 |
| 实际速度 | 0x606C | 反馈速度 (PP 的 TxPDO) |
| 轮廓速度 | 0x6081 | PP 模式速度 |
| 错误码 | 0x603F | 驱动错误码 |

> `0x607A` 目标位置与 `0x6064` 实际位置使用**同一位置单位**（counts）；「脉冲/圈」只负责 counts ↔ 角度换算，不要给两者用不同的换算口径。

## 功能

- CiA 402 驱动状态机 (使能 / 去使能 / 故障复位)
- 绝对 / 相对位置运动
- 点动 (Jog) 控制 (松手即停)
- 回零 (目标位置 0)
- 实时状态显示 (StatusWord / 位置 / 速度 / 错误码)
- 异步日志系统 (避免高频 Invoke 卡 UI)

## 安全约定 (会真实驱动电机)

- 连接 / 上电后**不会自动运动**，目标位置初始化为当前实际位置。
- **必须用户显式点击「使能」** 才进入 OperationEnabled，之后才能运动。
- 点动**松手即停**。
- 软件 `0x6040 = 0` / 「去使能」只断输出，**不是安全回路**。硬接线急停、STO、正负限位和机械清场必须独立有效，不能省。

## 伺服启动易错点 (CiA 402 / PDO / DENI)

换任何 CiA 402 伺服从站时，先核对这三条，再谈运动：

### DENI
- `config.deni` **不可手工编辑**（SHA-256 + 逐字节 PDO/FMMU 启动指令），必须用主站 GUI 扫描真实从站后导出。
- **本例 CSP 与 PP 必须各用一份 DENI**：CSP 是 `0x1600/0x1A00`，PP 是 `0x1601/0x1A01`，混用会过程映像错位、进不了 OP。
- 换现场拓扑 = 分别重新导出两份覆盖；缺文件能开窗，点「连接」会失败。

### PDO
- C# 结构体 `StructLayout(Sequential, Pack=1)` 字段顺序必须与 DENI 条目 **逐字节一致**。改了映射必须同步改结构体。
- **CSP 必须 DC Sync0**；不开会报同步错误（Ezi-SERVO2 为 E-073）。**PP 必须 Free Run**，不要给 PP 开 DC。
- CSP 的 Rx/Tx PDO 里**没有** `0x6060` / `0x6061`：CSP 模式由 DENI 的 ESI InitCmd（`SO` 阶段写 `0x6060 = 08`）建立，运行时读不到模式回显属正常；PP 的 `0x6060 = 1` 在 RxPDO 里逐周期下发。
- PP 新设定点靠控制字 **bit4 上升沿**（`0x0F → 0x1F → 0x0F`，等待 `0x6041` bit12 应答）；不要把 CSP「每周期写 0x607A」的时序套到 PP。

### CiA 402
- 控制字 `0x6040`：`0x06 Shutdown → 0x07 Switch On → 0x0F Enable Operation`，每步按 `0x6041` 实测状态推进。**故障复位按 CiA 402-2 T15 走 bit7 上升沿且保持 bit2（Enable Voltage）：PDO 回调先发 `0x0006`，下一拍再发 `0x0086`。** SDK 明确禁止单独写 `0x0080`（bit2 低有效，会顺带 QuickStop）。状态字用掩码 `0x6F`/`0x4F` 解析：`(sw & 0x4F) == 0x40` = SwitchOnDisabled，`(sw & 0x6F) == 0x21 / 0x23 / 0x27` = ReadyToSwitchOn / SwitchedOn / OperationEnabled，`(sw & 0x6F) == 0x07` = QuickStopActive，`(sw & 0x4F) == 0x08` = Fault；不要拿原始整数当状态。
- 连接后 **不要自动使能**。目标位置必须先等于实际位置，否则一使能就跳变。
- **WKC 口径**：`expected` 是配置期固定真值，`actual` 如实读。`actual < expected` = 有从站没响应：报警并逐轴定位，**不要**下调 expected、不要停 OP。WKC=0 也不等于线缆断了（帧发出去没从 A 口回来才说明链路通，问题在接收侧）。

## 用到的 SDK API (Darra EtherCAT Master 类库)

| 类别 | API |
|------|-----|
| 主站构建 | `var r = new DarraEtherCAT().SetENI(deni).EnableAutoStartup().Build();` — `Build()` 返回 `BuildResult`，取 `r.Success` / `r.Message` / `r.Master`（案例即按此判失败并清理） |
| 网卡覆盖 | `.SetNetwork(primaryName, redundantName)`（可选；本案例不调用，网卡由 DENI 声明） |
| 状态转换 | `master.SetState(EcState.PreOp / SafeOp / OP)`，返回 `bool`；另有 `SetState(state, out string error)` |
| DC 同步 | `slave.HasDC` / `slave.ConfigureDC(1000000)`（参数单位 **ns**，1 ms = `1000000`） |
| SDO | `slave.CoE.SDOWrite(index, subIndex, byte[])` / `slave.CoE.SDORead(index, subIndex)` |
| PDO 映射 | `slave.PDO.InputsMapping<T>()` 返回 `ref readonly T`（只读）/ `slave.PDO.OutputsMapping<T>()` 返回 `ref T`（可写）；进 OP / SafeOp 后**映射一次**并在周期内复用，不要每拍重新映射 |
| 事件 | `master.Events.StateChanged / SlaveStateChanged / EmergencyEventDetailed / SlaveOffline / SlaveOnline / PDOFrameLoss`；周期回调 `master.Events.ProcessDataCyclicSync` |
| 中止 / 关闭 | `DarraEtherCAT.Abort()`（静态）/ `master.Close()` |

## 项目结构

```
Ezi-SERVO2_CSP_PP/
├── MainForm.cs              # 主窗体业务逻辑 (CSP/PP 结构体 + CiA 402 状态机 + PDO 周期回调)
├── MainForm.Designer.cs     # 控件字段声明 (InitializeComponent 转调 BuildUi)
├── MainForm.resx            # 窗体资源
├── Program.cs               # 程序入口 (--ui-audit 走无窗布局自检)
├── Ezi-SERVO2 Test.csproj   # .NET Framework 4.7.2 (x64), NuGet Darra.EtherCAT.Master 2.13.9
├── Ui/
│   ├── MainForm.Layout.cs   # 界面搭建 (1280×840 卡片式布局 + 控件工厂调用)
│   ├── MainForm.Audit.cs    # 程序化布局自检，末行 RESULT: PASS / FAIL
│   ├── CardPanel.cs         # 圆角卡片容器
│   └── UiStyles.cs          # 字体 / 配色 / 控件工厂
├── EtherCATRestore/
│   ├── CSP/EtherCATRestore/ # CSP 模式: config.deni + 状态恢复控制台
│   └── PP/EtherCATRestore/  # PP  模式: config.deni + 状态恢复控制台
└── Properties/
```

## 依赖

- Windows x64 测试机 / 现场机（开发机只编译，不跑总线）
- .NET Framework 4.7.2 (x64)
- NuGet 包 `Darra.EtherCAT.Master` 2.13.9（含原生 `Darra.Core.dll`，编译时自动复制）
- 官方安装器安装的 DarraRT_Eth 协议驱动 + 已绑定专用网卡（不要手拷 `.sys` / 手工 `netcfg` 绑卡）
- 对应模式的 `config.deni`（从主站 GUI 扫描 Ezi-SERVO2 导出，必须随程序部署）
- 管理员权限运行（网卡裸帧收发）

## 编译运行

> **不要用 `dotnet build`**：本工程是老式 csproj（`ToolsVersion="4.0"`，没有 `Microsoft.Common.props` 导入），
> `dotnet build` 会报 CS0246。必须用 Visual Studio 或 `MSBuild.exe` 并指定 x64：
>
> ```powershell
> & "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe" `
>   ".\Ezi-SERVO2 Test.csproj" /restore /p:Configuration=Debug /p:Platform=x64
> ```
>
> MSBuild 路径按本机安装的 VS 版本调整；产物只有一份 `bin\Debug\`（Release 为 `bin\Release\`）。

1. 用 Visual Studio 打开 `Ezi-SERVO2 Test.csproj`（平台目标固定 x64，原生 DLL 仅 x64），NuGet 还原 `Darra.EtherCAT.Master` 2.13.9。
2. 确认 `EtherCATRestore/CSP/EtherCATRestore/` 或 `EtherCATRestore/PP/EtherCATRestore/` 下有正确的 `config.deni` 与状态恢复控制台文件。
3. 编译，确认 `bin\Debug\CSP\EtherCATRestore\config.deni` 或 `bin\Debug\PP\EtherCATRestore\config.deni`（按所选模式）与 `bin\Debug\Darra.Core.dll` 存在。
4. 以**管理员权限**运行 `bin\Debug\Darra_EtherCAT_Test.exe`。注意输出 exe 名是工程历史程序集名 `Darra_EtherCAT_Test`，不是目录名。
5. 选择模式 (CSP / PP) → 「连接」（Init → PreOp → SafeOp → OP）→ 「使能」→ 定位 / 点动。

> 提示：脉冲 / 角度换算的 counts/圈**由驱动器提供，代码里没有常量可改**，连接时按固定顺序三级降级，每级都写日志、界面也标出来源：
>
> 1. **实读**：先按 CiA402 算 `(0x608F:01/0x608F:02) × (0x6091:01/0x6091:02)`。Ezi-SERVO2 的 ESI 里**没有声明** `0x608F`/`0x6091`（对象表见 `其他依赖文件/ESI/FASTECH_Ezi-SERVO2_EtherCAT.xml`），因此这一步预期返回 abort（若某版本驱动器补实现了这两个对象，会直接采用）；接着读厂商对象 **`0x200C:00` Reference Resolution**（UDINT，参考单位/电机转，ESI 默认 10000），它直接就是 `0x607A`/`0x6064` 用的位置单位。`0x2005:00` Encoder resolution 只做交叉核对（参考分辨率被改过时两者会不等，以 `0x200C` 为准），不拿它顶替 CPR。
> 2. **手动配置**：驱动器不报告位置单位时，用 exe 同目录的 `ezi_axis.json` 填 `{"countsPerRev": <每转计数>}`（整数，1 ≤ 值 < 1e8）。生效后界面与日志标 `[手动配置]`。文件不存在或填 `null` 就跳过这一级。
> 3. **未知**：以上都没有 ⇒ CPR 未知，界面只显示原始 counts，拒绝一切角度换算与角度运动（仍可按 counts 点动 / 回零），日志提示填写 `ezi_axis.json` 或改用 counts 运动。
>
> 绝不猜默认值兜底。改细分 / 电子齿轮比 / 参考分辨率后重连即可。
