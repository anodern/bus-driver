# AT / AMT / DCT / CVT 变速系统开发方案

> 日期：2026-10-30。状态：**待实施设计**；本文没有修改运行代码，也没有宣称新增测试已通过。
> 基线：Godot 4.8 beta1、Godot.NET.Sdk/4.8.0-beta.1、.NET 10、Jolt；遵守根目录 `AGENTS.md`。
> 目标：让变速箱差异来自真实的动力路径、转动惯量、摩擦元件和控制过程，并接入现有柴油、P2 混动、BEV/VVVF 三条动力链。

## 1. 结论与范围

将 **动力来源 `PowertrainKind`**、**变速机构 `TransmissionKind`**、**换挡策略 `ShiftControlMode`** 分成三个维度。自动换挡不等于液力 AT；手动干预也不会把 AT 变成手动变速箱。VVVF 是电机控制方式，不是机械变速箱类型。

| 当前车辆 | 最终默认组合 | 本轮开发的可感知行为 |
|---|---|---|
| 未绑定新能源 profile 的柴油公交，如 remark1 / XMQ61271 | Diesel + PlanetaryAT | 液力起步、锁止、行星排约束、摩擦元件换挡重叠、发动机降扭与转速过渡 |
| bydbus2 | ParallelHybrid + AMT | C0 发动机启停解耦；独立换挡离合器控制；同步、选挡、断扭及重新接合 |
| bydbus1 | BatteryElectric + SingleSpeed | 固定减速器，保留现有能量/回收/联锁 |
| bydbus3 | BatteryElectric + SingleSpeed + ImVvvf | 固定减速器，保留牵引程序、物理频率与音频快照 |
| 开发用柴油测试预设 | Diesel + DCT / CVT / AMT | 在同一车辆底盘和发动机上对比机构差异 |

上述默认绑定是**项目选择**，不是对现实车辆出厂变速箱的认定。DCT、带式 CVT 必须具备完整可运行实现和测试预设，但不凭模型名称擅自绑定到现有公交。P2+DCT、P2+AT、P2+CVT 和多挡 BEV 留作扩展，不计入本轮验收；未经验证的组合须明确报错。

首版采用集中参数旋转动力学：轴、齿轮、行星排、湿/干式摩擦元件、简化执行器与热模型；不做齿面接触、齿轮 NVH、完整液压阀体、柔性带有限元和厂商 ECU 复刻。不能用转速动画或不同 `ShiftTime` 代替机构实现。

## 2. 已核对的仓库现状

以工作区源码为准，已有文档中“原版柴油链”“真实 AMT”等描述不能直接当成本轮完成依据。

| 位置 | 当前行为 | 必须处理的差距 |
|---|---|---|
| `src/vehicle/physics/powertrain/TransmissionComponent.cs` | `Gear` 立即切换；`CurrentRatio` 从数组取值；`IsShifting` 来自倒计时 | 选挡策略与机械执行混在一起；没有轴系/同步器/摩擦元件 |
| `Powertrain.cs` | 自动模式结合 `TorqueConverterEnabled` 决定变矩器；`IsShifting` 时传递扭矩清零 | 现有柴油是带变矩器的简化离散换挡，不是行星 AT 重叠换挡 |
| `ClutchComponent.cs` | 按车速、转速、油门计算 `Engagement`；换挡时为零 | 没有滑差闭环、执行器、实际容量和摩擦耗能 |
| `EngineComponent.cs` / `TorqueConverterComponent.cs` | 发动机主要平滑跟随目标转速；变矩器给目标转速及扭矩倍率/容量限制 | 要支持惯性相和离合器 PID，必须引入负载反作用下的转速积分 |
| `HybridPowertrain.cs` | 复用 `TransmissionComponent`，延后发布 `_engagedGear`，用 `_torqueRamp` 断扭，C0 用接合比例近似 | 尚无独立物理换挡离合器和同步器；共同轴速度仍有运动学指定 |
| `PowertrainStepTypes.cs` / `ElectrifiedPowertrainController.cs` | `ShiftInProgress` 在多处代表禁止驱动/回收 | 不能把未来 AT/DCT 的所有换挡阶段统一断扭 |
| `VehicleController.cs` | 新能源已有 BeginStep → 制动融合/辅助 → 车轮积分 → CommitStep | 新传动求解必须配合实际执行功结算，不能绕开 ABS/ASR 后的结果 |
| `VehiclePresetBuilder.cs` / `TransmissionData.cs` | SII 提供挡比、主减速比、转速限制等；BEV 会清除 `Preset.Transmission` | SII 数据不足以判断 AT/AMT/DCT/CVT，也不足以构造任意行星排 |
| `config/powertrain/profiles.json` | 按车绑定 BEV/P2；目录不接受柴油 profile；混动减速参考为 1.0 | 新增独立变速箱 catalog，避免强改新能源 schema |

实施前记录当前工作区差异与实测基线；不得覆盖已有未提交修改。既有 T1–T13、E/H、VVVF 数字仅是历史参考，不能当作本次实测结果。

## 3. 分层与数据设计

### 3.1 核心层和 Godot 层

新增纯 C# 目录 `src/core/vehicle/transmission/`，命名空间 `BusDriver.Core.Vehicle.Transmission`，禁止 `using Godot`。它被 Smoke 直接链接，不依赖游戏资源即可做合成台架测试。

建议按职责落文件，允许实现时合并小文件：

| 核心模块 | 职责 |
|---|---|
| `TransmissionDefinition` / `TransmissionCatalog` | 类型、拓扑、参数、绑定、解析和跨字段校验 |
| `TransmissionStepTypes` / `ITransmissionModel` | 每步输入、扭矩约束、执行结果、遥测、Reset |
| `RotationalShaft` / `RotationalConstraintSolver` | 转动惯量、齿轮/行星约束、有限容量摩擦约束 |
| `FrictionClutchModel` / `ClutchActuator` / `SlipPidController` | 滑摩/锁止、执行器、滑差控制、热与保护 |
| `ShiftScheduler` / `ShiftCoordinator` | 目标挡请求、迟滞、扭矩协调；不直接改机械状态 |
| `PlanetaryAtModel` / `AmtModel` / `DctModel` / `CvtModel` / `SingleSpeedModel` | 五种实际机构 |

Godot 层负责 Resource ↔ 纯数据转换、VFS 加载、车轮反馈、HUD/声音与场景：

- 新增 `src/vehicle/TransmissionCatalogLoader.cs` 和必要的 `physics/config/` 资源；所有运行时参数按车复制，不能写回共享 Resource。
- 改造现有 `Powertrain` / `HybridPowertrain` 接入核心模型；`ElectricPowertrain` 的 BEV 装配规则保留，SingleSpeed 用其现有 reduction 数据创建，不重新塞入柴油 `TransmissionPreset`。
- 保留 `EnginePreset` 的扭矩曲线，提取可在 core 求值的定义/采样表；发动机扭矩计算与转速积分分离。每条路径只有一个转速积分权威。
- `TransmissionPreset.Automatic` 拆成独立换挡控制模式；旧 `.tres` / SII 经一次转换适配，禁止用它推断最终物理机构。

### 3.2 配置与绑定

新建 `config/transmission/catalog.json`（独立 `schema_version: 1`），通过 `GamePaths.Vfs` 读取。建议含 `definitions`、`bindings`、`defaults` 三部分，定义与车辆映射分开。

| 字段组 | 必要内容 |
|---|---|
| 通用 | `id`、`kind`、`source_note`、惯量、额定扭矩、损失模型、方向切换阈值 |
| 传动边界 | 主减速比唯一来源、输入/输出轴定义、正反向效率、损失计量边界 |
| 调度 | `automatic/manual_request`、升降挡图、kickdown、驻留、降挡超速保护 |
| AT | 行星排齿数/连接图、摩擦元件表、各挡接合矩阵、允许换挡路径、变矩器与 TCC 参数 |
| AMT | 平行轴挡比、C1、同步器惯量/容量、选挡执行器、PID/滑差轨迹 |
| DCT | 奇偶挡轴映射、倒挡归属、K1/K2、同步器、预选时间、交接控制 |
| CVT | `ratio_min/max`、速比响应/速率限制、带夹紧力/传扭容量、起步装置、目标转速图 |
| SingleSpeed | 现有 BEV reduction 的显式引用；禁止重复包含主减 |

加载顺序：先按现有规则确定动力来源，再解析变速箱。建议优先级：显式测试/场景配置 > 车辆 path/unit/stem 绑定 > 该动力类型默认。VFS 文件覆盖顺序仍由现有挂载决定，不在 Loader 私建另一套 base/mod 查找。`BUSDRIVER_POWERTRAIN` 继续只控制动力来源。

新增调试覆盖可命名 `BUSDRIVER_TRANSMISSION=at|amt|dct|cvt|single_speed`；它选择预定义测试配置，必须经过组合/额定值校验。BEV 被强制 AT 等未实现组合明确失败，不得静默变回柴油或忽略覆盖。重载/换车时输出最终动力类型、机构、定义 id、绑定来源、校验结论。

无绑定柴油最终使用明确的 `generic_bus_at`；bydbus2 绑定 `p2_bus_amt`；两种 BEV 解析为 SingleSpeed。未知类型、重复绑定、引用缺失、NaN/无穷、非正惯量、非法效率、齿数/连接错误、DCT 同轴多挡刚性接合、CVT 范围倒置均拒绝加载。明确错误不能伪装成“未绑定”。

### 3.3 SII 挡比与真实行星 AT 的迁移

AMT/DCT 可沿用经校验的 SII 齿比，但 DCT 还需要明确轴映射。AT 的挡比必须由具体拓扑和接合矩阵推导，**任意 8 个比例不能直接套入某个 4/6AT 拓扑**。

首个物理 AT 台架选用公开说明的双行星排 CR-CR 4AT 架构，完整求解其前进挡、倒挡和空挡。它只是可验证的通用项目原型；挡比关系与连接约束参考 [MathWorks CR-CR 4AT 文档](https://www.mathworks.com/help/sdl/ref/4speedcrcr.html)。

迁移分两步：

1. P3 先完成原型 AT，并与旧链显式 A/B。此时可以保留 `LegacyDiscrete` **临时迁移模式**，日志必须明确；不能把它命名为 PlanetaryAT，也不能据此宣布 AT 完成。
2. P3 结束前发布可驱动默认公交的 `generic_bus_at`，允许采用上述 4AT 的项目标定；为默认公交显式选择合适主减、变矩器与换挡图并验证起步/爬坡/最高车速。若旧 SII 挡比不兼容，日志写清新定义接管齿比，SII 原值仅保留为来源记录。其主减采用 catalog 的明确值或显式 `from_sii`，二选一。最终正常默认路径移除 LegacyDiscrete，旧文件只通过配置转换进入新模型。

这可能改变挡数、换挡点与加速成绩，是公开的模拟升级；不能为了贴合旧 T2 数值伪造不满足行星约束的挡比。以后增加通用 6AT/8AT 应另有拓扑、接合矩阵和验收，不在本轮假定已经具备。

## 4. 公共物理基础与执行契约

### 4.1 符号、状态、能量

- 核心统一 SI：rad/s、N·m、kg·m²、s、J、W；rpm 和 kW 只在明确边界转换。
- 轮轴正角速度代表前进；倒挡传动比带负号。发动机通常保持正转，电机按配置可双向转动；禁止用 `Abs` 抹掉功率方向。
- 区分驾驶员 D/N/R、`RequestedGear`、`TargetGear`、`EngagedGear`、实际摩擦元件状态。DCT 增加两轴 `SelectedGear`/`PreselectedGear`；CVT 的 D/R 不伪装成连续切整数挡。
- 轴动力学为 `J·dω/dt = ΣT`。滑摩时独立轴转速由反作用扭矩积分；只有实际锁止约束成立时才允许运动学关联，不能每帧硬设为 `wheelOmega × ratio`。
- 摩擦元件两端滑差 `Δω=ωa−ωb`，作用于 a 的扭矩必须反对滑差；`Pheat=−Ta·Δω≥0`。容量取决于实际压力/行程、摩擦系数、温度和几何。
- 近零滑差用静摩擦约束求解所需保持扭矩；小于静摩擦容量才保持锁止，超过后重新滑摩。锁止捕获需含惯性耗散，不能设零滑差同时漏掉损失。
- 账本边界为输入轴到变速箱输出轴（主减另记且仅一次）：`Ein + Eactuator − Eout − Eheat − Eparasitic − ΔErot = residual`。输入/输出机械功用同一有符号端口约定；温度储能由热账本计算，不重复扣除热损。

变矩器用速比相关容量与扭矩比图计算泵/涡轮扭矩；发动机承受泵轮负载，TCC 为独立有限容量摩擦路径。变矩器允许增扭，但不得增功；被动稳态域满足 `Tt·ωt ≤ Tp·ωp`。反拖/超越工况单独定义，不能把正驱动图无条件外推。

### 4.2 求解器与物理步

60 Hz 外层步长保持不变。核心建议初始 240 Hz 子步（60 Hz 下 4 次），参数化并做收敛测试；齿轮用约束求解，离合器用有界冲量/隐式方法，避免高刚度弹簧显式积分。独立控制器均使用真实子步 `dt`，不能每个外层帧多次消费换挡边沿。

60/120 Hz 对照必须由测试场景在初始化前设置并记录 `Engine.PhysicsTicksPerSecond`（或对应 project setting），仅修改 `--fixed-fps` 不能充当物理 tick 率变化的证据；物理 tick 与渲染帧率应分别记录，见 [Godot 固定物理步说明](https://docs.godotengine.org/en/latest/tutorials/physics/interpolation/physics_interpolation_introduction.html)。

车轮角速度目前由 `WheelController.Step` 独占积分。P1 必须先交付轴—车轮边界，禁止让 core 与 WheelController 同时积分同一个车轮惯量。可采用“预测负载 → 传动子步 → 辅助限幅 → 轮端执行 → 有界校正”，但须通过加载惯量台架与全车收敛门槛；不通过则调整为共享旋转约束/轮端子步，不能用平滑掩盖发散。

建议每步契约：

1. `Prepare`：冻结输入和本步索引，推进控制状态，产生可实现的输入扭矩/轮端驱动与回收边界；不提交能量。
2. `Execute`：整车统一做制动融合、ABS/ASR/ESC/门锁/驻车/离地门控，执行车轮积分并回传实际角位移、端口扭矩/功和限制原因。
3. `Commit`：按实际执行量结算轴惯性、离合热、变矩器损失与电池能量；模型预测被辅助削减时，要重算内部反作用与输入做功，不能只缩放能量数字。校正超预算必须打出失败诊断。

一次物理步只提交一次；重复 Commit 幂等，暂停/`dt≤0` 不推进积分和定时器，Reset 清除积分、热初始态、换挡请求、预选挡和累积账本。运行时失败进入定义好的可控降扭/分离状态并记录原因，不能发布 NaN 或把车轮强行归零。

### 4.3 替换“正在换挡就禁止扭矩”

`IsShifting` 仅作状态展示。新增方向/路径级别的 `DriveTorqueCapacity`、`RegenTorqueCapacity`、`PathConnected`、`TorqueInterruptionActive` 和目标输入轴转速/允许输入扭矩。

审计 `PowertrainStepRequest`、`ElectrifiedPowertrainController`、`HybridSupervisor`、各 Adapter、制动融合与 HUD 所有 `ShiftInProgress` 用法；AT/DCT 交叠期间路径可能可用，AMT 同步阶段才必须断开。现有 H4 应继续证明 bydbus2 的实际断扭窗口，而不是把整个控制序列误标为零扭矩阶段。

## 5. 五种机构的实施要求

### 5.1 PlanetaryAT：行星排和换挡重叠

模型显式包含泵轮、涡轮、TCC、行星排连接节点、摩擦离合器/制动器与输出轴。单行星排满足 `Ns·ωs + Nr·ωr = (Ns+Nr)·ωc`；齿轮扭矩/反作用由约束求解，不能只验证转速关系。

用真实接合矩阵描述各挡，换挡控制根据具体 power-on/off 与升/降挡选择顺序，不强行套同一压力曲线。典型带动力升挡序列：

`Steady → Fill → TorqueTransfer → InertiaPhase → LockVerify → Steady`

- Fill：接合元件充油延迟、压力响应、接触点，释放元件仍传扭。
- TorqueTransfer：有控制地转移承载能力；请求发动机降扭，释放/接合容量允许重叠。
- InertiaPhase：输入轴向新挡同步目标过渡，利用轴惯量、滑差闭环与实际容量确定完成时间。
- LockVerify：滑差和保持扭矩均满足约束才确认新挡；失败超时进入降扭/安全分离。

实现 flare（承载不足导致输入轴异常上冲）与 tie-up（冲突约束造成内耗/制动）的检测、遥测及保护；测试应主动注入过早/过晚交接证明能检测。禁止同时把两个互不兼容的挡位刚性锁死。TCC 与换挡控制协调：按工况维持受控滑差或解锁，不能机械地“每次换挡断开所有动力”。

驾驶上应表现为可控扭矩波动与连续转速变化；正常带动力相邻升挡通常保持输出，但不承诺所有工况都无断扭，也不靠给旧/新齿比做线性插值模拟行星换挡。

### 5.2 AMT：独立离合器、同步和 PID

柴油 AMT 拓扑：`Engine → C1 → gearbox input → synchronized gear pair → output`。

bydbus2 明确采用本项目的 P2+AMT 拓扑：

```text
Engine ─ C0 ─ motor/common shaft ─ C1 ─ AMT input/gear pair ─ final drive ─ wheels
                 ↑ P2 motor
```

**C0 是发动机断开/起动离合器，C1 是独立 AMT 换挡/起步离合器，Kgear 表示挡位路径。** 三者分开建模和遥测。纯电起步允许 C0 打开、C1 锁止、电机从零转速驱动；发动机加入由 C0 同步接合。换挡需要共同轴卸载、C1 分离和挡位路径同步，不能只开 C0 就声称电机路径也已断开。当前单 P2 电机在 C1 前，路径打开时不能在轮端填扭；C1 分离后仍可在 C0 路径拖动发动机，但必须经过 HV/电池/电机限值。

换挡序列：`Drive → TorqueReduction → ClutchOpen → Disengage → Synchronize → Engage → ClutchClose → TorqueRestore`。同步器具有有限摩擦容量与转速差门槛；只有旧挡卸载/脱开、目标齿轮同步到阈值内，才允许啮合。计时器只约束最小执行时间和超时，不能替代成功判据。

PID 控制 C1 的目标滑差轨迹：

```text
slip = omega_common - omega_gearbox_input
e = slip - slip_target
capacity_command = feedforward + Kp*e + Ki*integral(e) + Kd*filtered_derivative(e)
```

上式为正向接合分支的容量调节；正/负滑差和反拖需显式分支，容量只能非负，实际摩擦方向由滑差决定。禁止对所有方向直接套 `e` 导致越滑越松。控制量经过执行器行程/压力映射、速度限制、迟滞、接触点及温度容量限制。

先调 PI，再根据测量噪声加入滤波 D；提供前馈、积分限幅/反算抗饱和、状态切换的无扰切换及暂停冻结。抗饱和跟踪应使用**执行器实际达到的控制量**，包含限速和保护结果，见 [PID 抗饱和参考](https://www.mathworks.com/help/simulink/slref/anti-windup-control-using-a-pid-controller.html)。PID、滑差轨迹和怠速/补油控制不能互相争抢发动机转速权威。

坡道起步、蠕行、低速倒车、堵转发热均需验收。驻坡由制动系统保持；不能无限滑磨离合器当驻车制动。默认柴油 AT 与 P2 AMT 的可验证性优先，柴油 AMT 另作合成标定对比预设。

### 5.3 DCT：双输入轴和真实预选挡

显式建模 `Engine → K1 → odd shaft` 与 `Engine → K2 → even shaft` 两条路径，汇合输出；K1/K2 各有惯量、容量、执行器、滑差和热。倒挡在哪条轴由配置指定。

当前驱动轴保持在挡；空闲轴在自身离合器打开时，经同步器和选挡执行器完成下一挡预选。只有 `PreselectedReady` 才能开始正常交接。双离合预选与交接的工程依据见 [MathWorks DCT 说明](https://www.mathworks.com/help/sdl/ug/automatic-transmission-with-a-dual-clutch.html)。

- 相邻异轴升挡：空闲轴同步/预选 → 发动机协调 → K1/K2 扭矩交接 → 转速同步 → 新轴锁止 → 旧轴离合器打开后允许重选。
- 错误预选/kickdown：先取消空闲轴预选，再实际同步目标挡；存在额外延迟，不能瞬时变成 Ready。
- 同轴跳挡如 2→4：首版采用明确卸载、分离、脱挡、同步、重接，允许断扭；禁止伪造两个同轴挡同时接合或一律宣称无动力中断。
- 两路径瞬时输出由各自实际摩擦扭矩与各自齿比汇总，并计入惯量/损失；不能把总发动机扭矩完整复制到两边。
- 不兼容的两路可同时滑摩，不能同时刚性锁止。低速爬行、反拖、起步热保护也经过同一物理模型。

### 5.4 CVT：连续机械速比

本轮实现带/链式机械 CVT 的集中参数等效模型，采用显式起步离合器和独立方向机构；动力分流 e-CVT 不在本轮范围。带式 CVT 的带轮/带速与转矩边界可参考 [MathWorks CVT 模型](https://www.mathworks.com/help/autoblks/ref/continuouslyvariabletransmission.html)，本文具体控制器为项目设计。

定义 `r=ωprimary/ωsecondary`，主减单独处理。无滑动时带速满足 `Rprimary·ωprimary=Rsecondary·ωsecondary`；速比由带轮几何/执行器产生，存在范围、响应、速率和承载限制。

控制器根据油门/目标功率/车速选择目标发动机转速，再产生目标速比；无 BSFC 图时仅使用明确标注的“经济转速开发图”，不得声称求得真实最低油耗点。踩深油门应提高目标转速和功率，轻负荷降低；速比变化连续，不周期性伪造 AMT 式断扭。

必须包含输入/输出惯量、夹紧力相关传扭容量、带滑损耗、油泵/执行器损耗、热和保护。变速比时正确处理输入惯性（无滑动时 `dωin/dt = r·dωout/dt + dr/dt·ωout`），不能只改倍率、硬设 RPM 并漏记惯性能量。静止时由起步离合器解耦，不用 `ωtarget / 0`；倒车由方向机构实现，不把正速比范围瞬时跳成负数。模拟阶梯挡可后续增加，不能替代连续速比验收。

### 5.5 SingleSpeed：纯电回归保护

保留现有 bydbus1/bydbus3 的固定 reduction、双向效率、最大电机转速和电机制动回收。D/R 为电机方向门控，方向变更仍受车速门槛限制；不新增假换挡、变矩器或柴油离合器。

若核心统一接口，SingleSpeed 只提供该固定传动路径与容量，不重复结算现有 `ElectrifiedPowertrainController` 的机械损失。VVVF 的 rotor/electrical Hz、滑差、载波、阶段程序和音频仍来自实际电机物理快照，不能以“新变速箱目标转速”覆盖。

## 6. 混动、制动与表现集成

P2 的 C0、C1、共同轴和发动机都进入同一旋转/功率边界；发动机起动能量包括曲轴动能变化和拖曳损失，电机承受反扭矩。回收经实际已连接路径送回 P2 电机；C0 打开不必禁回收，C1/Kgear 断开则禁止轮端回收。AMT 断路期间摩擦制动补足请求，ABS/ASR 的最终门控优先。

特别检查现有 `HybridPowertrain.CommitStep`：驱动/起动/发电仍含轴扭矩乘平均轴速的估算，而回收读取轮端账本。新实现必须明确发动机/电机/轴惯量各自的实际做功，不能将混合来源的轮端驱动功全部算作电池消耗，也不能在 ASR 削减后照付完整的请求功率。

正常 HUD 仅显示 D/N/R、实际挡位或 CVT、动力/回收；开发 HUD/CSV 才显示目标挡、预选挡、阶段、轴速、滑差、容量、PID 项、TCC、温度、扭矩中断和能量残差。CVT 正常显示 `D` 或 `CVT`，连续倍率属于调试信息。

柴油音效读取真实发动机 RPM/负载，换挡声音来自实际阶段事件；原有混动/电动音频快照保留。不得用音调变化掩盖物理转速不连续。现有控制台/输入 D/N/R 和手动升降挡需明确适配，方向请求不能绕过低速门槛。

## 7. 实施顺序与阶段退出条件

每阶段交付可编译实现、配置、自动测试和实测记录；后续阶段建立在前阶段验收之上。时间取决于 P1 的耦合求解难度，本方案不预设几天完成。

| 阶段 | 工作 | 必须交付/退出条件 |
|---|---|---|
| P0 基线与契约 | 当前测试实跑、记录 telemetry；catalog/schema、类型与边界定义 | 无 Godot 核心、非法组合/配置测试；已有默认行为在切换前有基线 |
| P1 物理底座 | 轴系/约束/摩擦/执行器/热、发动机反作用、轮端执行反馈 | 台架能量守恒/被动性、静摩擦保持/脱锁、60/120 Hz 收敛；这是阻断后续的硬门槛 |
| P2 AMT 与 P2 | 完整 AMT + C1 PID/同步器；bydbus2 C0/能量/回收接入 | 合成柴油 AMT 台架、P2 EV 起步/起机、真实断扭、PID 饱和恢复、H 系列回归 |
| P3 行星 AT 与默认迁移 | CR-CR 原型、AT 控制、变矩器/TCC、默认公交标定 | 正确拓扑、重叠交接、故障检测；remark1/XMQ61271 Loader 真装配与动力学通过，正常默认路径已迁移 |
| P4 DCT | 双轴/预选/交接/错选/同轴跳挡 | 预选成功与失败均有不同实测轨迹；无重复扭矩/冲突锁止 |
| P5 CVT | 机械连续变速、容量/起步/热/损失 | 连续倍率、恒目标转速加速、快速速比变更惯性能量审计 |
| P6 整车收口 | HUD/音频/控制台、全类型同底盘对比、文档与清理 | 全部新增与既有相关回归通过；交付 CSV/JSON、参数来源和剩余限制 |

## 8. 验收设计与量化门槛

以下是**项目首轮工程门槛**，不是厂商实车指标。P0 记录旧成绩；P1 冻结测量口径；P2–P6 若门槛调整必须说明物理依据与前后曲线，禁止为通过而静默放宽。

### 8.1 核心台架（无需 Godot/base）

新增 `tools/BusDriver.Smoke/TransmissionCoreTests.cs` 和入口 `--transmission-tests`。建议分组而非追求固定断言数量：

| 组 | 必测行为及初始门槛 |
|---|---|
| G0 配置/生命周期 | 各类型绑定、非法组合、主减唯一性；暂停不推进，Reset 可重复，重复 Commit 不重复做功 |
| G1 守恒/被动性 | 无外源空载自由旋转 60 s 不增能；稳态齿轮速比相对误差 <0.1%；离合热与被动损失非负 |
| G2 能量 | 30 s 带载工况累计残差 ≤ `max(100 J, 1% × Σabs(端口输入功))`；无输入工况单独按初始储能与绝对误差判断，禁止拿大输入抵消局部增能 |
| G3 离合器 | 滑摩方向正确；锁止捕获/过载脱锁；恒定可达负载下 0.5 s 内把目标附近滑差误差收敛到 20 rpm；不可达请求不得积分失控，解除饱和后 0.5 s 内恢复 |
| A1 AT | 每个前进/倒挡接合矩阵推导的速比正确；power-on/off 升降挡；TCC 独立控制；主动注入 flare/tie-up 可检测且无发散 |
| A2 AT 交叠 | 固定输入/负载的正常相邻带动力升挡，在交接窗口输出扭矩低于换挡前均值 10% 的连续时间 ≤50 ms；不得靠输出端补虚拟扭矩通过 |
| M1 AMT | 卸载→脱挡→同步→接合顺序正确；目标同步差 <30 rpm 且满足容量约束才啮合；实际断扭窗口 ≥100 ms，窗内输出驱动/回收均 ≤1 N·m；起步/反拖/热保护 |
| D1 DCT | 双轴状态和预选耗时真实；未 Ready 不交接；同轴跳挡必须经历解耦；正常预选相邻带动力升挡沿用 A2 连续中断门槛 |
| C1 CVT | 覆盖完整有效速比范围，始终受速率限制；中间至少采样 50 个不同稳定倍率；同一目标转速工况内发动机稳态误差 ≤5%；速比快速变更仍通过 G2 |
| S1 BEV | SingleSpeed 固定倍率、不发布换挡；逆转与回收方向正确、不重复主减/损失 |
| N1 数值 | 外层 60/120 Hz（控制子步一致）下，同工况末速度、换挡完成时间和累计损失差异分别 ≤3%、50 ms、5%；必要时再以更小子步验证收敛 |

能量还须检查每次换挡前后和单次离合接合窗口，不能只看全程正负残差抵消；所有类型必须测试低速、倒车、负载突变、超速拒绝和扭矩容量不足。热保护首版至少产生可解释降额/分离，不能只画温度。

### 8.2 Godot 整车与 Loader

新增 `scenes/dev/TransmissionTest.tscn` 和 `src/vehicle/physics/dev/TransmissionTestScene.cs`，使用脚本输入、统一底盘与发动机、可控平地/坡道和载荷；输出 `TransmissionTest PASS/FAIL` 与退出码 0/1。建议新增 `BUSDRIVER_TRANSMISSION_TESTS` 子集选择及 `_JSON/_CSV` 遥测路径，均须实际实现后才写成可用命令。

必须覆盖：

1. 默认柴油、bydbus2、bydbus1、bydbus3 的真实 VFS→Loader→Controller 装配，断言最终实例类型和参数来源。DCT/CVT 用显式开发预设，至少一次经新 catalog 的绑定链完成装配。
2. 平地与 8% 坡道起步、半油门与全油门升挡、kickdown、收油反拖、刹停再起步、低速倒车。蠕行/坡起不能持续无界发热，也不能倒挡瞬时反向冲击。
3. AT/AMT/DCT 的相同升挡场景记录原始加速度及 100 ms 低通后的 jerk；舒适标定初始目标 `P95 |jerk|≤10 m/s³`，必须同时报告滤波方式、峰值及轴端扭矩，不能只看过滤后的一个数字。
4. P2 换挡时请求制动、ABS 介入/退出、HV 断开、C0 起机；确认电池只按实际电机做功结算，机械路径打开时摩擦制动及时补足。
5. 车门联锁、驻车、离地门控、ASR 降扭、换车/重置/路线切换；计划外 torque cut 不能破坏轴状态与能量账本。
6. 60/120 Hz 一致性和连续运行稳定性；在实施机器记录 CPU/分配，单车新传动核心首轮预算 P95 <0.5 ms/60 Hz 物理步、预热后每步 0 B 托管分配。记录硬件与构建配置，超预算先剖析，不删物理状态假通过。

新增后必跑既有 `VehicleDynamicsTest` T1–T13、`ElectrifiedPowertrainTest` E1–E14/H1–H6、`VvvfProgramTest`、`VehicleSystemsTest` 及相关 Smoke。T2 加速等确因 AT 齿比/机构改变时，独立记录新旧轨迹与标定解释；保持刹车、转向、锁止、安全联锁和能量语义，不为过测扩大所有阈值。额外实跑 MapDrive/RouteDrive 换车装配与基本驾驶，避免台架通过但实际 Loader 仍用旧链。

### 8.3 命令与证据

实施前可用命令：

```powershell
dotnet build 'Bus Driver.csproj'
dotnet run --project tools/BusDriver.Smoke -- --powertrain-tests
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn
```

新增后要求提供：

```powershell
dotnet run --project tools/BusDriver.Smoke -- --transmission-tests
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/TransmissionTest.tscn
```

CSV/JSON 至少包含时间、步索引、动力/机构/定义 id、请求/实际/预选挡、阶段、各轴角速度、实际扭矩、各离合滑差/容量/控制量/温度、TCC、CVT 速比/目标/变化率、ABS/ASR、原始/滤波 jerk、端口功、轴储能、损失与残差。每个失败保留最小重现场景和错误窗口。区分合成台架与真实 SII 数据测试；缺少 base 或引擎时标为未运行，不得以核心单测代替整车 PASS。

新增 `.cs`/场景遵循现有组织方式；Godot 生成的 `.uid` 必须保留提交。运行记录存入项目既有可忽略输出目录，不将原版资源或大型逐帧数据入库。

## 9. 最终交付与完成定义

交付五种模型、统一接口、配置/绑定、真实 Loader 接入、HUD/音频适配、核心和场景验收及可复现实测记录。完成后同步 `docs/driving-simulation.md`、`docs/electrified-powertrain-impl.md`、`docs/vehicle-physics.md`、`config/README.md`，并新增实现记录 `docs/transmission-impl.md`；本文仍保留为设计依据。

只有同时满足以下条件才算完成：默认柴油运行物理 AT；bydbus2 运行物理 AMT 且 C0/C1/Kgear 独立；DCT/CVT 各有能经配置加载的完整开发预设；两种 BEV 保持 SingleSpeed；新增数值/能量门槛与既有相关回归通过；没有以 LegacyDiscrete 或不同计时常量冒充实现。

公开资料仅支撑机构和控制原则，本文的类名、参数接口、开发顺序与数值门槛均为结合当前代码提出的工程设计。未经厂家资料/实测标定，不宣称复刻特定 Allison、ZF、Voith 或 BYD 变速系统；不需要分析原版 exe 才能开展本方案。若另行需要原版取证，按 `AGENTS.md` 的 REA CLI 流程执行。

## 10. 可直接交给 dsh 的短提示词

```text
在 D:\Code\Godot\bus-driver 按 docs/transmission-development-plan.md 逐阶段完成 P0–P6，遵守 AGENTS.md，保留未提交修改。实现物理 AT/AMT/DCT/CVT 与 BEV 单速，完成方案规定的车辆绑定、能量/制动集成、HUD 和测试。不得用计时断扭或转速插值冒充机构。每阶段编译、验收并记录证据，保护现有 VVVF/回收/联锁，保留 .uid；持续推进至全部交付完成，如实报告失败或缺失验证。
```
