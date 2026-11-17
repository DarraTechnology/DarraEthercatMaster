# Darra EtherCAT Master — 官方示例

**[下载安装包（Windows x64，含主站驱动）](https://download.darra.xyz/ethercat/client/Darra-EtherCAT-Setup.exe)** · [官网 / 文档](https://ethercat.darra.xyz/) · [English](README.md) —— Darra EtherCAT Master SDK 的九个真机可运行示例。

这里的每个工程都真的去扫描总线、把 CiA 402 驱动器推进 OP、周期性收发 PDO。没有模拟器，没有桩代码，也没有那种只打印一个数字的示例。

---

## 为什么用这套示例

| 平时你会遇到的问题 | 这里给你的东西 |
|---|---|
| 第一台电机转起来之前，得先自己写主站和内核驱动 | 一个安装包：运行时 + 内核实时驱动 + GUI + SDK，装完就能上总线 |
| 每种语言的绑定各是一套 API、语义还不一样 | 六种 SDK —— C / C++ / C# / Java / Python / Rust，共用同一个 C 核心，调用方式、状态机、诊断口径全部一致 |
| 示例代码只在作者自己的台架上跑得通 | 九个工程，带真实 PDO 映射、CiA 402 状态机、校准说明和报警处理，每个都有自己的 README |
| 看到 `WKC = 0` 却不知道是哪个从站的问题 | 逐从站的 AL 状态 + 原因码、链路 / 端口状态、WKC、DC 同步、分级报警 |

---

## 快速开始

1. **装。** 在 Windows x64 上运行 [Darra-EtherCAT-Setup.exe](https://download.darra.xyz/ethercat/client/Darra-EtherCAT-Setup.exe)，它会装好运行时、驱动和 GUI。提示重启就重启。
2. **给主站一块专用网卡。** 在 Darra GUI 里把主站协议绑定到接驱动器的那块网卡上 —— 不要用上网那块。把这块网卡的 RSS、中断节流、节能选项全部关掉。
3. **扫描并导出。** 在 GUI 里扫描总线，从站会按菊花链顺序出现。导出 `config.deni` —— 它固化了网卡、从站拓扑以及逐字节的 PDO / FMMU 启动指令，不能手工编辑。
4. **编译一个示例。** 用 Visual Studio 2022 打开 `Windows/CSharp/Ezi-SERVO2_CSP_PP/Ezi-SERVO2 Test.csproj`（平台选 **x64**）。NuGet 会自动还原 `Darra.EtherCAT.Master`（若还原找不到所引用的版本，见[已知限制](#已知限制)）；`VMProtectSDK64.dll` 由 `Directory.Build.targets` 从仓库里已跟踪的那份拷到输出目录。
5. **以管理员身份运行**（裸以太网帧需要提权），把你的 `.deni` 放到该示例 README 指定的位置，然后 **连接 → 使能 → 动**。

> 这是真总线。没有显式使能之前不会有任何运动；目标位置初始化为当前实际位置，不会跳变；点动是松手即停。

---

## 示例清单

九个工程全部是 **C# / .NET Framework 4.7.2 / Windows x64** 的 WinForms 程序；`FurutaPendulum` 和 `RobotToolChanger` 另外提供无头 CLI 模式，与 UI 共用同一套控制层。

| 示例 | 设备 | 演示内容 | 难度 |
|---|---|---|---|
| [Ezi-SERVO2_CSP_PP](Windows/CSharp/Ezi-SERVO2_CSP_PP/) | Ezi-SERVO2 伺服（FASTECH） | 单轴 CiA 402：状态机、点动、绝对 / 相对定位、回零 | 入门 |
| [HCFA_X3E_QuarterTurn](Windows/CSharp/HCFA_X3E_QuarterTurn/) | 禾川 X3E（参考机型） | 标准伺服启动顺序：连接（SafeOp）→ 使能（`06→07→0F` 进 OP）→ **500 µs** 周期下 250 ms 转 1/4 圈 | 入门\* |
| [STF-EC_CSP_PP](Windows/CSharp/STF-EC_CSP_PP/) | STF-EC 步进（鸣志 MOONS'） | 多轴 CSP + PP；界面按实际扫描到的从站数自适应 | 进阶 |
| [STF-EC_SyncAxis](Windows/CSharp/STF-EC_SyncAxis/) | STF-EC 步进（鸣志 MOONS'） | 电子齿轮：虚拟主轴 + 逐轴齿比，1:1 同步 | 进阶 |
| [STF-EC_ECam](Windows/CSharp/STF-EC_ECam/) | STF-EC 步进（鸣志 MOONS'） | 电子凸轮：正弦 / 摆线 / 直线曲线 + 逐轴相位偏移，组停报警 | 高级 |
| [Panasonic_CNC_Interpolation](Windows/CSharp/Panasonic_CNC_Interpolation/) | 松下 MINAS A6B | G01 直线与 G02/G03 圆弧插补、梯形 / S 曲线加减速、前瞻、2D 路径预览 | 高级 |
| [Panasonic_ConveyorSync](Windows/CSharp/Panasonic_ConveyorSync/) | 松下 MINAS A6B | 传送带主从同步、Touch Probe 物料跟踪、飞行抓取 | 高级 |
| [FurutaPendulum](Windows/CSharp/FurutaPendulum/) | 广成 GCAN-8200 MDP 耦合器 + GC1602 计数切片 + CiA 402 步进 | 旋转倒立摆：能量起摆 → 双环 PID 平衡，周期 **500 µs**；闭环用的编码器与轴在同一条总线上 | 高级 |
| [RobotToolChanger](Windows/CSharp/RobotToolChanger/) | 六轴 CiA 402 机械臂 + 可插拔工具模块 | 逐模块身份校验（VID/PID/REV/SN + CoE `0x1018`），模块掉线或 WKC 不足会闭锁安全联锁 | 高级 |

\* `HCFA_X3E_QuarterTurn` 是仓内 DEV/SOURCE 工程：它用 `ProjectReference` 引用 SDK 源码树并需要 `/p:DarraCoreManifest=...`，所以干净克隆下来是编译不过的。详见[已知限制](#已知限制)。

**覆盖的运动模式**：CSP（每个总线周期下发一次目标位置）、PP（驱动器内部生成轮廓）、电子凸轮、电子齿轮、多轴插补、主从物料跟踪。每个示例的 README 都写清了它的 PDO 布局、用到的 SDK 调用以及校准方法。

---

## 示例背后的 SDK

### 协议

| 类别 | 支持情况 |
|---|---|
| 邮箱协议 | CoE (SDO)、FoE（固件升级）、EoE（以太网隧道）、SoE、AoE、VoE |
| 应用层协议 | CiA 402（伺服 / 步进）、CiA 401（数字与模拟 I/O）、MDP（模块化设备） |
| 功能安全 | FSoE（Safety over EtherCAT） |
| 周期数据 | PDO 结构体直接映射、DC 分布式时钟（Sync0 / Sync1） |

### 可靠性与诊断

| 类别 | 支持情况 |
|---|---|
| 拓扑 | 线型、Mode 2 双网卡线缆冗余环网、热插拔检测与自动恢复 |
| 状态控制 | Init / PreOp / SafeOp / OP 完整状态机，失败自动回滚 |
| 配置 | ENI / DENI 导入导出、ESI 管理、状态切换前自动下发 SDO |
| 诊断 | 逐从站 AL 状态 + 原因码、链路与端口状态、WKC、DC 同步、分级报警 |

### 支持语言

一个 C 核心，六种绑定，语义一致。

| 语言 | 最低版本 | 入口 |
|---|---|---|
| C | C99 | `ethercat.h` 函数式 API |
| C++ | C++17 | RAII 类封装 |
| C# | .NET Framework 4.7.2 / .NET 6+ | `DarraEtherCAT` 类 |
| Java | JDK 11+ | `EtherCATMaster` 类（JNA） |
| Python | 3.8+ | `EtherCATMaster` 类（ctypes） |
| Rust | 1.70+ | `EtherCATMaster` struct（FFI） |

C# 包已发布在 NuGet：[Darra.EtherCAT.Master](https://www.nuget.org/packages/Darra.EtherCAT.Master)。

---

## 常见问题

**总线扫了，但一个从站都没有。**
帧从端口发出后没有原路返回，说明链路是通的 —— 问题几乎总在接收侧：主站协议没有真正绑到这块网卡，或者网卡把非 IP 帧丢了。检查 GUI 里的绑定，关掉网卡的 RSS / 中断节流 / 节能，并确认用的是一块专用网卡而不是共享的或 USB 网卡。

**某个从站停在 SafeOp，进不了 OP。**
别猜，直接看它的 AL 状态码。主站会给出逐从站的原因；常见的是 PDO 映射与 ESI 不一致、启动 SDO 缺失，或 DC 参数和驱动器对不上。

**cyclic WKC 一直是 0。**
先查周期时间。有些驱动器（示例里的禾川 X3E 就是）在 1 ms 下不应答，必须用 **500 µs**。再确认工作计数器期望值和实际配置的 PDO 数量对得上。

**提示"拒绝访问"或网卡打不开。**
以管理员身份运行；确认没有别的进程（另一个主站、抓包模式下的 Wireshark）占着这块网卡。

**必须用某个品牌的网卡吗？**
不需要，但必须是 Darra 驱动支持的真实 PCIe / USB 以太网控制器，而且专用于 EtherCAT —— 不要和 Windows 网络共用。

---

## 目录结构

```
Windows/CSharp/
├── Directory.Build.targets         # 共享构建契约（负责拷 VMProtect 运行库）
├── 第三方运行库/                    # Darra.Core.dll 依赖的 VMProtect 运行库
├── HCFA_X3E_QuarterTurn/           # 参考机型伺服启动，500 µs
├── Ezi-SERVO2_CSP_PP/              # 单轴伺服，CSP + PP
├── STF-EC_CSP_PP/                  # 多轴步进，CSP + PP
├── STF-EC_ECam/                    # 多轴电子凸轮
├── STF-EC_SyncAxis/                # 多轴电子齿轮
├── Panasonic_CNC_Interpolation/    # 多轴 CNC 轨迹插补
├── Panasonic_ConveyorSync/         # 传送带主从同步 + 物料跟踪
├── FurutaPendulum/                 # 旋转倒立摆：MDP 计数切片 + CSP 步进
└── RobotToolChanger/               # 六轴工具快换，带闭锁安全联锁
```

各示例通用的部分 —— 接线、装驱动、配置驱动器、导出 `config.deni`、校准（脉冲当量、软限位、齿比、抓取区）—— 统一写在 `COMMISSIONING.md`。

---

## 已知限制

- **工程里钉的 NuGet 版本比公网新。** 各工程引用 `Darra.EtherCAT.Master` 2.13.14 / 2.13.16，而 nuget.org 目前最高只到 **2.13.2**。在新包发布前，要么把 `PackageReference` 的版本降到公网已有的版本，要么把 NuGet 指向 SDK 的本地包目录；否则还原会报 `NU1101`。
- **目前只支持 Windows x64。** Linux 运行时仍在开发中，尚未发布。
- **`HCFA_X3E_QuarterTurn` 无法从干净克隆编译。** 它作为默认机型的参考保留，但通过 `ProjectReference` 引用 SDK 源码树并需要 `/p:DarraCoreManifest=...`。想上手请从基于 NuGet 的示例开始。
- **各示例自己的 README 是中文。** 本文件与 `COMMISSIONING.md` 提供中英两版。
- **部分示例带了台架用的 `config.deni`。** 它绑定的是我们台架的网卡、MAC 和从站顺序，在你机器上用不了 —— 请始终用 GUI 导出你自己的那份。
- **`bin/` 目录里是更早 SDK 版本的 Debug 产物。** 保留自上一版发布，请从源码重新编译，不要直接运行。

---

## 链接

- **下载（Windows x64，含驱动）：** <https://download.darra.xyz/ethercat/client/Darra-EtherCAT-Setup.exe>
- **官网与文档：** <https://ethercat.darra.xyz/>
- **C# SDK（NuGet）：** <https://www.nuget.org/packages/Darra.EtherCAT.Master>
- **部署与校准指南：** [COMMISSIONING.md](COMMISSIONING.md)

这些示例是 Darra EtherCAT Master SDK 的参考代码。它们不能替代硬接线急停、STO，也不能替代驱动器厂商要求的调试流程。
