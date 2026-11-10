# 车辆声音系统技术设计

> 日期：2026-10-25。基于工作区代码阅读、挂载数据只读清点、本机 GodotSharp 4.8.0-beta.1 API 文档及官方资料核对。
> 性质：架构与实施方案；本文中的新接口、目录、配置和伪代码均为建议，**本轮未实现声音系统、未修改车辆物理**。
> 基线：阅读时 HEAD 为 `a4a1eff`，工作区另有未提交的交通、场景及文档修改；现状以当时磁盘文件为准。本文未复跑动力学或音频性能测试，既有文档的 PASS 不作为本轮测试结果。

## 阅读导航与推荐决策

- A：代码与数据现状；B：架构、输入契约及事件；C：不同动力拓扑；D：全部声源选型表。
- E：电机/VVVF 合成；F：Godot/C#、缓冲、空间音频与资源加载；G：AI 性能；H：素材制作；I：实施阶段；J：风险与决策。
- 推荐主线：**物理状态快照 → 声学模型 → 采样/合成播放 → 空间与总线混音**。玩家与 AI 使用不同适配器，共用后两层。
- 内燃机以 RPM × 燃烧负载二维采样为主体，少量阶次合成补充；电机/VVVF/齿轮以有限频率族的连续相位合成为主体；车门、制动排气、开关等以事件采样为主体。
- 首选现有 C#/.NET 10 + Godot 原生 AudioStream/AudioBus。只有基准证明合成或主线程喂缓冲成为瓶颈，才迁移纯 DSP 核到 GDExtension；不引入重量级音频中间件。
- 电驱、SOC、混动能量管理、发动机启停、热管理目前没有权威状态。定义可选能力并默认关闭相关声源；预听使用明确标记的脚本遥测，不能伪装成已实现的车辆功能。

## A. 项目现状分析

### A.1 工程、场景与装配入口

| 实际位置 | 已确认的实现 | 对声音系统的影响 |
|---|---|---|
| [`project.godot`](../project.godot)、[`Bus Driver.csproj`](../Bus%20Driver.csproj) | features 4.8/C#；SDK `Godot.NET.Sdk/4.8.0-beta.1`；`net10.0`；Jolt Physics；主场景 `scenes/ui/UiRoot.tscn`（M0 起）；自动加载 `GameBootstrap` → `DebugConsole` → `L10n` | 以实际配置为准，不能照旧说明假定还存在 `G` 自动加载；无需改框架或物理引擎 |
| [`src/autoload/GameBootstrap.cs`](../src/autoload/GameBootstrap.cs)、[`src/core/GamePaths.cs`](../src/core/GamePaths.cs) | 启动挂载 VFS，支持 mods/base 数据 | 所有运行时声音文件、车型声音配置通过 `GamePaths.Vfs` 获取 |
| [`src/vehicle/VehicleLoader.cs`](../src/vehicle/VehicleLoader.cs) `LoadFromSii` | SII → 模型/物理预设 → `VehicleController` 入树 → `VisualBody`、灯光、PMA、车轮、碰撞及相机配置 | 建议在装配结束时显式附加音频控制器；不在构造函数内依赖尚未完成的模型/动画 |
| [`VehiclePresetBuilder.cs`](../src/vehicle/VehiclePresetBuilder.cs)、[`physics/config/VehiclePreset.cs`](../src/vehicle/physics/config/VehiclePreset.cs) | SII 覆盖代码默认值；预设为 Godot Resource，内含 Engine/Transmission/Axles/BrakeSystem/DrivingAids 等 | 新增独立声音 Profile；物理预设最多增可选 Profile 标识，避免把 DSP 参数混入物理参数 |
| [`physics/VehicleController.cs`](../src/vehicle/physics/VehicleController.cs) | 单个 `RigidBody3D` + 多个逻辑轮；持有 Powertrain、Brakes、Doors、Wipers、Lights、Aids；挂车无动力总成 | 用组合式子节点接入；不能按 `VehicleBody3D` 轮节点 API 设计 |
| [`scenes/dev/VehicleLoadTest.tscn`](../scenes/dev/VehicleLoadTest.tscn)、[`MapDriveTest.tscn`](../scenes/dev/MapDriveTest.tscn) | 场景脚本动态装配车辆；后者通过 `TrafficMapAttachment` 接入交通 | 测试入口是装配脚本，不应假定所有巴士来自同一个预制 `.tscn` |
| [`src/vehicle/ui/VehicleDashboardData.cs`](../src/vehicle/ui/VehicleDashboardData.cs) | 仪表快照，含 RPM/挡位/气压/辅助系统/门状态 | 可借鉴数据契约，但 HUD 是消费者且缺扭矩、轮胎及轴状态，不作为声音输入的权威来源 |

当前主程序集只编译 `src/**/*.cs`；`tools/` 是独立工程。新纯数据与 DSP 可放 `src/core/audio/`，命名空间 `BusDriver.Core.Audio`，不得引用 Godot；节点、Resource、VFS 到 AudioStream 的转换放 `src/vehicle/audio/` 或 `src/audio/`，遵循现有 Godot 侧命名空间习惯。现有 `src/core/fs/units/` 有历史上的 Godot 耦合，不借本任务扩大或全面修复它。

本机本轮 `dotnet --version` 为 `10.0.100-rc.2.25502.107`；这是执行环境 SDK 版本，与工程的 `net10.0` 目标及 Godot.NET.Sdk 版本分别记录，不能混称为同一个版本号。

参考项目已有说明：[驾驶模拟](driving-simulation.md)、[车辆物理](vehicle-physics.md)、[VFS](vfs.md)、[AI 交通现状](ai-traffic-status.md)。本方案以源代码复核结果覆盖过时注释。

### A.2 已有音频代码与资源：必须区分四种状态

1. **节点存在但未形成系统**（2026-11-10 更新）：原 `ui.tscn` 原型（未配置 stream 的 `AudioStreamPlayer`）与 `test.gd` 已随 M0 删除。`src/audio/AudioWorld.cs` 现已通过 `AudioServer` 运行时创建 `Vehicles` bus（`EnsureVehiclesBus()`，send 到 `Master`），但仓库仍无 `default_bus_layout.tres`、无声音管理器；音频选项接真实总线（`Master`/`Music`/`SFX`）列在 `docs/ui-development-plan.md` M1。
2. **旧声组解析已实现（2026-10-28）**：[`SoundData.cs`](../src/core/fs/units/SoundData.cs)、[`SoundEngineData.cs`](../src/core/fs/units/SoundEngineData.cs)、[`SoundGroupData.cs`](../src/core/fs/units/SoundGroupData.cs) 的 `Init()` 已读取 `name/looped/min_frequency/max_frequency/min_rpm/max_rpm` 及同文件相对引用；`SoundEngineData.MaxFrequency` 键名已修正为 `max_frequency`。注意 `SiiNunit.LinkNodes()` 仍只调 `Init()`，不会因 `[UnitValue]` 自动填字段。
3. **车辆引用已接通（2026-10-28）**：[`DriveableVehicleData.cs`](../src/core/fs/units/DriveableVehicleData.cs) 的 `sdataExt/sdataInt` 已改为 `SoundGroupData`，并由 [`SiiSoundGroupResolver.cs`](../src/core/fs/SiiSoundGroupResolver.cs) 跨文件解析 `def/vehicle/sound/*.sii`；`VehicleLoader` 把该声组编译成每车 `CompiledVehicleAudioProfile`（`LoadedFromSii`）。`sdata_int` 仍只解析不使用（发行数据为空组，且无车内传递阶段）。
4. **本机有素材，仓库未分发**：本轮用临时 .NET 10 只读探针链接现有 `GamePaths`/VFS 源码，在临时目录运行，未增加仓库工具。`GamePaths.Vfs.EnumerateFiles("")` 清点得到 **140 个 `.ogg`，未见 `.wav/.mp3`**。例：`sound/vehicle/ext/idle_old.ogg`、`tick_new.ogg`、`low_old.ogg`、`sound/vehicle/ext/door_open1.ogg`、`door_close1.ogg`、`bus_horn_v3.ogg`、`sound/ai/aihorn0.ogg`；另有 `sound/vehicle/byd/idle_byd.ogg` 等本机内容。`git ls-files` 未列出受版本控制的 WAV/Ogg/MP3。该数量仅描述本机当时挂载集合，可能包含 mod，不能推广为所有用户的数据包。

VFS 抽查 `vehicle/driveable/remark1.sii` 可见 `sdata_ext: sound.old.ext`、`sdata_int: sound.0.int`；`def/vehicle/sound/old-ext.sii` 等定义包含 `idle/tick/low/high`、`name/looped/min_frequency/max_frequency/min_rpm/max_rpm`。这些旧频率参数是待核对的播放配置，**不能直接解释成 Hz、真实录制 RPM、负载层或电机电气频率**。未试听、未解码审计、未验证循环点，也未验证许可；文件名含 byd 不能证明已有纯电动力学或可靠的某厂商声纹。现已按车辆 `sdata_ext` 选择对应声组，但“选对组”不等于“声纹标定”：增益公式仍是原版代码常量。

[`src/core/fs/MoverDefLoader.cs`](../src/core/fs/MoverDefLoader.cs) 已保存 `SoundPath/SoundDistance`，世界 mover 的存在不等于其声音已播放。车辆音频资产缓存将来可供 mover 复用，但本次不把世界环境音系统纳入实施范围。

### A.3 物理与设备参数核对表

标记：**直接**＝当前求解器/状态机已有输出；**推导**＝可从当前输出计算，但必须说明口径；**缺失**＝需要将来的动力/设备模块提供。量纲统一使用 m/s、rad/s、rpm、N·m、W、bar、A、0..1；bar 在输入边界保留，进入 SI 设备模型时显式转换。

| 需求 | 现有来源与实际含义 | 可用性/限制 |
|---|---|---|
| 速度、倒车、加速度 | `VehicleController.ForwardSpeed`、`SpeedKmh`、`LongitudinalAcceleration/LateralAcceleration`、`YawRate`；底盘 `LinearVelocity` | 直接；ForwardSpeed 带符号，SpeedKmh 是速度向量长度；相对风速缺失，只能默认静风推导风噪 |
| 逐轮转速与轴荷 | `GetWheels()` → `WheelController.Rpm/AngularVelocity/Load/IsGrounded/Radius`，`Axles` | 直接；保留每轮，不能只拿车速反推轮速，否则漏掉空转和抱死 |
| 轮胎滑移、力、接地点 | `SlipRatio/SlipAngleDegrees/LongitudinalForce/LateralForce/Hit/LastAppliedNormal` | 直接；`WheelHit` 有 Collider/ColliderId，没有材料/湿度 ID |
| 悬架运动 | `SpringLength/SpringCompression/SpringState/IsSuspensionAtLimit` | 直接；悬架速度、法向冲量可做限幅差分估计，尚无权威车身异响事件 |
| 发动机 RPM | `Powertrain.Engine.Rpm` / `EngineRpm`，`EnginePreset.IdleRpm/MaxRpm` | 直接；现有发动机构造即怠速，Update 将 RPM 限制在怠速以上，没有 Off/Cranking/Stalled 状态 |
| 发动机扭矩与负载 | `EngineComponent.OutputTorque/DriveTorque/DragTorque/GovernorTorque/ExhaustBrakeTorque`；`EnginePreset.GetTorqueAtRpm()` | 扭矩直接；燃烧负载、反拖强度、功率是不同的派生量，见 C.1；没有燃油流量、进气压力、缸压 |
| 油门、刹车、离合踏板 | `VehicleController.Input.Throttle/Brake/Clutch/Handbrake` | 直接，且油门可能已被门联锁清零；原始踏板与有效油门未来可分开，声音优先绑定有效输出 |
| 挡位、换挡 | `Powertrain.Transmission.Gear/IsShifting/CurrentRatio/TotalRatio/Efficiency` | 直接；`Gear=-1/0/1..N`；没有公开换挡进度、目标挡及各离合器压力 |
| 离合器/变矩器 | `Clutch.Engagement`；`Converter.Enabled/SpeedRatio/TorqueMultiplier/DragFactor/LockupFactor/IsLocked` | 直接；自动挡 `Powertrain.ClutchEngagement` 只是换挡通断近似，不代表锁止率；实际使用还须检查 Automatic 与 TorqueConverterEnabled |
| 轴转速与传递扭矩 | 总传动比、驱动轮、差速器分配代码 | 部分推导；通用基类 `PowertrainComponent.AngularVelocity` 并非所有部件都更新，不能把它当各轴遥测；`transmittedTorque/wheelTorque/turbineRpm` 是 `Powertrain.Update()` 局部量 |
| 差速器 | `DifferentialComponent.Type/AverageAngularVelocity/Distribute()`；轴 PowerBias | 已实现 Open/Locked/LimitedSlip，内部 `_axleDiffs` 未公开；无齿数、啮合刚度、轴承或齿面状态 |
| 服务气压/储气压力 | `Brakes.BrakePressureBar/ReservoirPressureBar/AirBrakesEnabled/LowPressureWarning` | 直接；声音应从 Brakes 读最终值，不经 HUD 二次抄写 |
| 驻车制动 | `ParkingBrakeRequested/SpringBrakeFraction/ParkingBrakeEngaged`，Input.Handbrake | 直接；请求与缺压抱死区分，不能只听按键 |
| ABS/ASR/缓速器 | `Aids.AbsActive/AbsActivity/AbsWheelCount/TractionCutFraction/RetarderLevel/RetarderActive`；实际排气制动看 `Powertrain.EngineBrakeActive` | 直接活动摘要；ABS 每轮阀模式、缓速器类型/轴速/单独实际力矩未公开。Aids 与引擎求解有顺序延迟，摘要不保证与当帧实际排气制动力矩完全一致 |
| 空压机 | `BrakeController.UpdateAirSystem()` 每步用 CompressorRate 向额定压力恢复 | **已有简化补气，没有启停状态机**；当前即使无动力仍补气，无 cut-in/cut-out、卸荷/干燥器/流量，不应播放“真实启停”假象 |
| 门、雨刷、灯与喇叭 | `Doors.State/OpenFraction/DurationSeconds`；`Wipers.Mode/IsWiping/SpeedFactor`；`Lights.BlinkOn/ReverseLightsOn`；`Commands.Horn` | 状态直接；门是统一服务门状态，未拆多门执行器；雨刷精确相位/换向事件未公开；Horn 是持续命令，还没有气路消耗模型 |
| 电机、逆变器、再生制动 | 当前 Powertrain 固定构造 Engine/Clutch/Transmission/Converter | 缺失；`WheelController.MotorTorque` 是施加在轮上的驱动扭矩，**名称不能证明存在牵引电机** |
| SOC、母线电压、电流、能量管理、混动模式 | 未找到相应动力/电池模块 | 缺失；不得用刹车输入冒充再生扭矩、用时间冒充 SOC |
| 涡轮、冷却风扇、HVAC、助力泵、热管理 | 未见 boost、temperature、fan speed、设备 Duty 输出 | 缺失；可选 Equipment provider；无状态默认关闭 |
| 路面与天气 | Road/Terrain 碰撞层、FrictionPreset；NoWeather 仅区域登记 | 没有统一路面材质/湿度/环境声学输入。低摩擦预设不是湿路判据，碰撞层也不是路面材质 |
| 相机与听者 | `VehicleMultiViewCamera.Mode/Target`，`CameraProfile` 有 SII Driver/Cabin 等 | 驾驶室/外部/自由视角已有；枚举没有 Passenger/Cabin 实际模式，也没有声音 ListenerContext；结算停靠相机还可能绕过多视角相机 |

两个容易误判的实现细节：

- `WheelController` 注释写的 SlipRatio 公式与实现符号不同；当前实际是 **`(contactForwardSpeed - AngularVelocity * Radius) / clampedAbsForwardSpeed`**（约第 475 行），前进制动通常为正、驱动空转通常为负。适配器以实现与回归为准；合成强度大多用绝对滑移能量，同时保留原符号用于诊断。
- 车辆 +Z 前、-X 物理右；但若干历史轮/横向字段仍把 +X 写作 right。声源挂点按真实坐标定义，不复用误导性的 `_L/_R` 名称。AI 渲染根的前方是 **-Z**，不能直接复制玩家挂点坐标，详见 F.4。

### A.4 玩家与 AI 是两条不同状态链

玩家：`VehicleController._PhysicsProcess()` 依次执行输入/门联锁、Powertrain、Brakes、DrivingSystems、轮求解、底盘力、门/雨刷/灯、UpdateTelemetry，然后清掉边沿输入。`CanSleep=false` 是当前底盘设置；仍要设计声音虚拟化与未来休眠行为。

AI：[`src/traffic/TrafficDirector.cs`](../src/traffic/TrafficDirector.cs) 在 `_Process()` 累积时间，默认以 `TickRate=30` 调 `TrafficWorld.Tick()`。[`VehicleStore`](../src/core/traffic/simulation/VehicleStore.cs) 是 SoA，已有 Speed/Accel/Position/Forward/WheelAngle；[`PoseSnapshot`](../src/core/traffic/simulation/TrafficTypes.cs) 有 Id/Generation/位置/方向/速度/轮角，但没有 Accel、发动机、挡位或踏板。渲染用 [`TrafficRenderPool`](../src/traffic/TrafficRenderPool.cs) 插值并复用节点；近处有 [`TrafficPhysicsShell`](../src/traffic/TrafficPhysicsShell.cs)，事故后 Jolt 接管，仍不是玩家动力总成。

已有交通 `Events` 只覆盖 Spawned/Retired/Incident 等生命周期，不是车辆设备声音事件总线；`Events/Poses` 是当次发布窗口，不能留给工作线程长期引用。slot 会 swap-remove，必须使用 `TrafficId`（Id+Generation），并结合 WorldEpoch 避免世界重建串车。玩家侧未发现统一设备事件系统，P0 可在每物理帧比较权威状态；不新增全局通用事件框架。

**兼容路线**：AI 输入适配器直接取得真实速度/加速度和生命周期；只有明确启用 `EstimatedTrafficPowertrain` 时，才以车型齿比、轮半径、加速度/阻力负载估计形成声音专用转速/负载，标记为 Estimated，绝不回写交通仿真。没有车型参数则使用低细节交通噪声床，不伪造 PMSM/混动模式。事故接管后停止沿车道速度外推，以壳速度播放碰撞/滚动；发动机是否停机没有状态则保留或淡出，不编造熄火。

## B. 总体架构与状态契约

### B.1 模块关系与数据流

```mermaid
flowchart LR
    VC[VehicleController / Powertrain / Brakes / Systems] --> PA[PlayerVehicleAudioSource]
    TW[TrafficDirector / TrafficWorld / PhysicsShell] --> TA[TrafficVehicleAudioSource]
    FUT[未来 Electric / Hybrid / Equipment providers] --> PA
    PA --> SNAP[带时间与有效性的状态快照 + 有序事件]
    TA --> SNAP
    CAM[当前相机 / 占用车辆 / 环境] --> LC[ListenerContext]
    PROFILE[VFS Profile + 素材缓存] --> CTRL[VehicleAudioController]
    SNAP --> MODEL[声学参数模型：Engine / ElectricDrive / Mechanical / Equipment]
    MODEL --> PLAN[AcousticFrame / VoicePlan]
    PLAN --> CTRL
    LC --> CTRL
    LOD[AudioWorld：预算 / LOD / 声音池] --> CTRL
    CTRL --> SAMP[循环采样 / 一次性声音]
    CTRL --> DSP[纯 C# DSP → PCM 缓冲]
    DSP --> GEN[AudioStreamGeneratorPlayback]
    SAMP --> PLAYER[2D / 3D 播放层]
    GEN --> PLAYER
    PLAYER --> BUS[分类总线 / 车内传递 / 限幅]
    BUS --> OUT[AudioServer / 输出设备]
```

三层严格单向：物理/设备负责状态与模式；声学层将状态转为频率、增益、事件包络；播放层负责资源、缓冲、空间和预算。声音模块不访问输入设备、不请求换挡、不修改刹车压力、不替代车辆 ECU。

| 建议模块/目录 | 职责与边界 | 首次阶段 |
|---|---|---|
| `src/core/audio/`：契约、`EngineAudioModel`、`ElectricDriveAudioModel`、`MechanicalAudioModel`、DSP 基元 | 纯 C#，只接收数值；ElectricDrive 内组合 MotorOrderBank 与 InverterBank，初期不分别建 Node | P0 契约/Engine；P1 电驱 |
| `src/vehicle/audio/PlayerVehicleAudioSource` | 在整车步末从现有对象复制数值，创建状态转换事件 | P0 |
| `src/traffic/TrafficVehicleAudioSource` | 从已提交交通状态、资产车型与壳姿态抽取；显式声音代理可选 | P0 生命周期接口；P4 完整接入 |
| `VehicleAudioController : Node3D` | 一辆可发声车辆的组合器；拥有模型实例、播放器句柄，处理 Profile/LOD/启停与销毁 | P0 |
| `VehicleAudioProfile : Resource` + DTO/Validator | 编辑器参数作者界面；运行时校验、编译为不可变数值配置；无 per-vehicle 播放状态 | P0 |
| `EquipmentAudioModel` + 可选设备 provider | 通用设备 Running/Duty/Rpm/transition → loop/one-shot；不是每种设备一个场景脚本 | P2 |
| `src/audio/AudioWorld : Node` | 场景级唯一音频服务：ListenerContext、voice 预算/对象池、资产缓存、统计与共享 buses | P0 简版；P4 分级 |
| `VehicleAudioDebug` / 音频开发场景 | 输入来源、频率族、增益、欠载、LOD、独奏与回放；不依赖 HUD 更新频率 | P0 起 |

`AudioLODManager` 初期作为 AudioWorld 内的策略类，不另建全局单例。Tire/Brake/Transmission 初期可为 MechanicalAudioModel 的独立子模型，无需机械地创建十几种 Godot Node。达到独立测试/不同更新频率需要时再拆类。

### B.2 输入契约：按组件实例扩展，不按动力种类复制框架

以下为结构示意，不是已存在接口。每个数值都需要 Validity；未知不等于 0，Disabled 不等于未知。

```csharp
enum ValueOrigin : byte { Unavailable, Simulated, Derived, Estimated, Fixture }
enum AudioSourceKind : byte { PlayerVehicle, TrafficVehicle, Preview }
readonly record struct AudioValue(float Value, ValueOrigin Origin);
readonly record struct AudioEntityKey(
    AudioSourceKind Kind, int WorldEpoch, int Id, int Generation);

// 纯数据；数组/容器在初始化时定长分配，发布后只读至消费确认。
struct VehicleAudioFrame {
    AudioEntityKey Key;
    ulong PhysicsSequence;
    double SimulationTimeSeconds;
    AudioValue ForwardSpeedMs, LongitudinalAccelMs2;
    AudioValue EffectiveThrottle01, ServiceBrake01;
    // 定长视图：多个引擎/电机/发电机/传动轴/车轴/设备；不要每帧 new。
    EngineFrame[] Engines;
    ElectricMachineFrame[] Machines;
    ShaftFrame[] Shafts;
    WheelAudioFrame[] Wheels;
    BrakeAudioFrame Brakes;
    EquipmentFrame[] Equipment;
    DrivetrainFlags OperatingFlags;
}

interface IVehicleAudioSource {
    // 在权威求解结束、主线程读取。destination 为调用方拥有的可复用存储。
    bool TryCapture(ref VehicleAudioFrame destination);
    int DrainEvents(Span<VehicleAudioEvent> destination);
}
```

| 子帧 | 建议核心字段 | 权威性规则 |
|---|---|---|
| EngineFrame | ComponentId、State、Rpm、DriveTorque、GovernorTorque、NetTorque、DragTorque、ExhaustBrakeTorque、可用扭矩上限 | 当前兼容 State=Running，来源 Derived/LegacyAlwaysRunning；Start/Stop 事件直到状态提供后才启用 |
| ElectricMachineFrame | ComponentId、Role（Traction/Generator）、MachineKind、机械 RPM/扭矩、电气频率、转矩/励磁电流、DriveEnabled、InverterMode、DcBusVoltage、RegenActual | 每字段可缺失；多个牵引电机及独立发电机均可注册；未知电流不要填“0 A” |
| ShaftFrame | ShaftId、Rpm、SignedTorque、Connected、Gear、IsShifting、ShiftPhase（可缺）、ConverterLockup、速比、齿轮对配置 ID | 明确输入/输出轴及力矩位置，不能混用轮端和曲轴力矩 |
| WheelAudioFrame | WheelId、Driven/Grounded、Rpm、LoadN、滑移率/滑移角、接触纵横速度、摩擦力、SpringLength、SurfaceId | 当前接触局部速度未公开，可暂由底盘点速度投影近似并标 Derived；车辆运动地面时不能当精确值 |
| BrakeAudioFrame | 气室/储气压力、驻车实际比例、ABS activity；可选摩擦/再生/缓速实际力矩、阀阶段、流量 | 当前轮 BrakeTorque 含基础、缓速及辅助修正，不能当纯摩擦制动耗能 |
| EquipmentFrame | EquipmentId/Kind、Available、Commanded/Running、Duty01、Rpm、可选温度/供压、TransitionSequence | 运行状态归设备模块；声音只读，不因温度未知自行随机启停 |
| DrivetrainFlags | EngineRunning、ElectricTraction、EngineToGenerator、EngineToWheels、Assist、Regen、Charging 等可并存标志 | 不能用单一枚举覆盖混动中同时存在的能流；拓扑存 Profile，实际能流来自车辆控制 |

空间位置不进入逐样本 DSP：适配器在 Godot 主线程绑定 `ComponentId → Node3D/局部挂点`。世界纯数据用现有 `BusDriver.Core.Vec3`，经 [`FsVec.ToGodot`](../src/FsVec.cs) 进入 Godot；`FsVec` 是转换类，不是可实例化坐标结构。反向复制若需要应增加同一转换边界的命名方法，禁止在声学模型中混用 Vector3/Vec3。

EntityKey 必须包含来源域，避免玩家 ID、交通 serial 和预听实例碰撞；WorldEpoch 来自对应世界/注册器。不要用可回收的 Godot 节点名或数组 slot 代替稳定身份。

### B.3 采集时序、事件及同步所有权

推荐在 `VehicleController._PhysicsProcess` 的 `UpdateTelemetry()` 之后、清边沿命令之前增加一个**只读步末通知**（或调用注入的 snapshot sink）。先采集到持有的双/三缓冲，再发布 sequence。单独子节点 `_PhysicsProcess` 的树顺序不足以保证采到同一物理步；未改通知前只能显式配置处理顺序并用 sequence 验证。物理已经使用部分上一帧轮状态求驱动，这是当前求解口径，声音不能承诺消除该延迟。

只采最终状态：Doors.Opening/Closing 的转换触发音效，失败的 DoorToggle 不触发开门声；Gear/IsShifting 变化触发换挡，不从按键推断自动换挡；Horn 保留持续态与松开边沿；灯用 BlinkOn 转换，雨刷用 IsWiping 与未来相位事件。P0 对每步状态做有限差分足够；将来同一步内有多个转换时由子系统提供有序事件。

事件建议：`EntityKey + ComponentId + Sequence + SimulationTime + Kind + scalar payload`。每辆车用有界队列，事件生产者只在仿真提交处；持续声读快照，瞬态读事件。初始化先建立基准，不能把“当前门已开/发动机已运行”当作刚打开/刚启动；重生、传送、世界重置显式设置 discontinuity，丢弃过期事件。

队列满时合并重复阀噪/碰撞微事件，保留高优先级起止/报警，记录 overflow；持续态定期校正，丢失 HornOff 也不能导致喇叭永久鸣响。声音虚拟化不积累旧瞬态，重新可听时只恢复当前 loop。设备状态有最小驻留与迟滞的责任在设备控制器；声学层另有去抖门限，防止数值噪声反复触发。

主线程 → DSP 工作线程使用有界 SPSC 环形队列或有消费确认的三缓冲，`Volatile/Interlocked` 发布索引；不能只交换一个可变对象引用后立刻改其中数组，也不能写满后覆盖仍在读的槽。纯 DSP 的相位、噪声种子、滤波器延迟线归一个生成线程所有。P0 同线程生成，无需提前引入并发复杂度。

## C. 各动力类型与传动模型

### C.1 柴油/汽油内燃机

**状态**：未来由动力层发布 `Off → Cranking → Firing → Running → Stopping`，另有 FailedStart/Stalled。起动机先播放起动循环，点火时与启动尾段交叠，进入稳定循环；熄火跟随实际燃烧关闭和 RPM 衰减。当前模型没有这些状态，P0 从 Running 初始化，不播放开场起动或自动停机。声音不能在视觉上“熄火”后仍让物理继续驱动。

将燃烧与净输出分开，建议声学派生量：

```text
Tcomb = max(0, DriveTorque + GovernorTorque)             [N·m]
Lcomb = clamp(Tcomb / max(Tavailable(Rpm), ε), 0, 1)     [燃烧负载代理]
Loverrun = clamp(max(0, -OutputTorque) / TdragReference, 0, 1)
Lexhaust = clamp(ExhaustBrakeTorque / TexhaustReference, 0, 1)
Pshaft = OutputTorque * (2π * Rpm / 60)                 [W，带符号]
```

这是现有简化柴油机的**声学代理**，不是燃油质量流量。不能用 `abs(OutputTorque)` 同时增强燃烧层：下坡反拖时净扭矩很大且为负，但燃烧负载可能很低。怠速的 GovernorTorque 补偿了损失，不能因为踏板为零就把发动机静音。换挡阶段当前只切断传递扭矩，未模拟燃油削减；声音跟随真实 RPM/DriveTorque，不凭 IsShifting 硬造断火。

推荐把录音按 RPM 与 Lcomb 标定，选择邻近 2 个 RPM × 2 个负载角点混音，最多 4 个主体 loop 活跃。各层有参考 RPM、有效覆盖、循环点、测量位置、独立标定增益；`PitchScale = actualRpm / referenceRpm` 只在邻近区间使用，建议以约 ±2–4 半音作为素材覆盖检查起点，具体范围试听决定，不能拿一段怠速拉满全部转速。负载不只是音量：高负载增加燃烧脉冲/进排气，松油门降低燃烧层并显露机械、齿轮与反拖层。

混音权重先保证连续覆盖与归一化，再决定交叉形式：不相关录音可用等功率交叉；相位锁定且高度相关的循环用等幅交叉或相关性修正，避免中点增益鼓包。不同层统一转速参考/燃烧周期标记；4 个角点不能每帧 seek，不能当作独立随机相位的同一个发动机反复重启。

燃烧阶次用于补充，不替代主要录音。四冲程、均匀点火的 N 缸机，平均点火事件频率为：

```text
f_rot = Rpm / 60
f_fire = N * Rpm / 120                    [四冲程]
f_fire = N * Rpm / 60                     [二冲程]
```

例如六缸四冲程 600 rpm 的平均点火事件率是 30 Hz；声谱不只 30 Hz，而包含多阶谐波、半阶次及结构滤波。点火顺序、夹角、各缸脉冲强度、排气支管分组影响 720° 周期的脉冲排列和音色；只有缸数不能推出真实音色。Profile 可描述 `CycleDegrees/CylinderCount/FiringAngles/BankRouting/PulseShape`；未知顺序使用标记为 generic 的均匀事件，不宣称车型复刻。

怠速不稳用录音中保留的纹理和有限带宽、低幅度随机调幅/调频表达，属于声学微扰；不能写回 Engine.Rpm，也不能每物理帧随机换 pitch。明显失火、熄火需要动力层状态。进气/排气共用曲轴时间基准但使用不同脉冲形状与录音；涡轮转速/增压不存在时，允许可关闭、有限滞后的“负载驱动涡轮声代理”，标 Estimated，不把它当真实 boost。柴油机不能默认播放汽油节气门泄压阀声。

| 方法 | 真实性/边界 | 工程与运行成本 | 决策 |
|---|---|---|---|
| 单循环 + 全范围变调 | 邻近转速尚可；全范围共振、燃烧纹理与音高一起缩放，明显失真 | 制作/CPU 低 | 只作 P0 缺资源回退或远处 AI |
| RPM/Load 多层循环 | 原车辨识度高，工况切片质量决定上限 | 录音/循环制作中高；CPU 随活跃声部和解码格式增加 | **主方案** |
| 曲轴同步颗粒/周期拼接 | 可连续重排燃烧周期，减少大幅变调；不等于随机粒子撒播 | 需要周期检测、相位对齐、重叠窗；CPU/调参中高 | P3 特定车型试验，先离线验证 |
| 阶次/脉冲列 + 滤波共振 | 转速响应自然，可少素材；容易合成器化，非平稳燃烧细节不足 | 有限阶数时中低；越多共振/缸脉冲越贵 | 补充层、电气/机械共用基元 |
| 谱分析后重合成 + 噪声残差 | 可保留车型谱包络并连续调制，便于电驱/齿轮 | 先做离线参数拟合；运行成本由部分音数控制 | 电驱主线，内燃机后续增强 |
| 完整燃烧/进排气气动网络、在线神经生成、全车有限元声辐射 | 可以研究，但输入资料、标定、实时性和可维护性代价大 | 高，且结果未必优于好录音 | 当前不投入 |

采样、加法、颗粒与滤波组合是已有音频研究中的路线；参见 [AES：Engine Sound Synthesis System](https://aes.org/publications/elibrary-page/?id=22623)。上表成本是本项目的定性工程判断，没有本机声部数性能实测。

### C.2 纯电、无轨及燃料电池

纯电按组件组合：牵引电机阶次层 + 逆变器频率族 + 减速齿轮 + 风扇/泵等设备 + 独立 AVAS。电机机械转速决定旋转阶次，电气频率/模式决定电磁与开关音，实际转矩/电流决定激励强度。停车时电机可能零转速但有励磁/保持转矩，也可能完全失能；DriveEnabled/ControlMode 决定，不能简单以车速为零全部关闭。滑行、牵引、再生使用不同幅度曲线；不是把驱动录音倒放。

当前无电驱动力学：P1 可以用 Fixture 轨迹验证 E 节 DSP，并提供未来电驱适配器；实车场景只有接入权威 MotorFrame 后才能验收“纯电车辆声音跟随物理”。若仅做预听，调试面板和导出元数据须标为预听输入，不向现有柴油车自动挂接一套假电机。

无轨电车沿用牵引机器/逆变器组件，增接触网/集电杆事件接口；燃料电池车沿用电驱，燃料电池空压机、氢循环泵、DC/DC 与冷却是独立设备。均不能从牵引电机 RPM 反推这些设备 RPM，燃料电池输出功率也不等于瞬时车轮功率。

### C.3 混动：拓扑、实际能流与独立声源

| 拓扑/工况 | 必要权威输入 | 声音行为 |
|---|---|---|
| 串联：电池纯电 | engine off、牵引 MotorFrame、SOC/EMS 实际模式 | 仅电驱与设备；SOC 只用于显示/校验，不由声音决定发动机是否启动 |
| 串联：发动机带发电机 | EngineFrame、GeneratorFrame、牵引 MotorFrame、EngineToGenerator | 发动机可在停车充电时高负载定速；发电机与牵引电机是不同 ComponentId；两者声源可同时独立变化 |
| 并联：发动机直驱 | 实际机械耦合/离合器、发动机与轮轴速度、挡位/转矩 | 发动机 RPM 由动力层给出；耦合锁定时可用传动约束做诊断，不能在声音里强制同步 |
| 并联：共同驱动/电机补扭 | EngineFrame、MotorFrame、耦合状态、实际 torque split | 两动力声源按各自负载混音，换挡电机补扭时可以保持电驱声，不整体静音 |
| 并联：滑行停机/自动重启 | engine lifecycle + clutch/open + 机器实际状态 | 发动机启停过渡独立于轮噪、电机；回转中的非燃烧发动机需区分 motored 与 firing |
| 串并联：拓扑切换 | 实际连接边/离合器、engine/generator/traction shaft states | 拓扑切换只更新声源状态和传递路径，不重复创建整个音频控制器 |
| 行星功率分流/e-CVT | 发动机、MG1、MG2 实际速度与转矩、行星连接定义 | 三个旋转体分别发声；不能用传统固定挡位换挡采样模拟 e-CVT，也不能仅从车速反推发动机 RPM |
| 再生 + 摩擦制动 | 每个机器实际电磁力矩、轴速、实际摩擦/缓速分配 | 电机再生层随实际吸收功率变化；电池限充、低速退出后电机层减弱、摩擦层接替；刹车踏板不等于已回收能量 |
| SOC 低触发充电/高 SOC 限制再生 | 电池/EMS 发布的实际控制结果 | 声音仅反映介入/限扭结果；不自行实现 SOC 阈值、功率平衡或发动机运行策略 |

Profile 保存组件拓扑和安装位置，例如 `engine0 → generator0`、`battery0 → inverter0 → traction0 → reduction0`；每条边可携带机械连接类型。运行帧描述活动状态。无需为 SeriesHybridAudioController/ParallelHybridAudioController 复制通用逻辑。

行星机构若未来动力层提供齿数与 shaft assignment，可用 `Ns*ωs + Nr*ωr = (Ns+Nr)*ωc` 检查行星约束；它只有一个速度约束，不能在缺少其他机器状态时据此唯一决定全部转速。声音不负责求能量管理或行星动力学。

### C.4 机械传动与道路运动

齿轮啸叫以轴转频和齿数为依据：`f_mesh = |shaftRpm| * toothCount / 60`，再叠加啮合倍频、轴转频侧带及固定结构共振。齿数/轴对应关系当前缺失，Profile 的 `MeshOrder` 可作有来源标签的声学拟合值，不能把总减速比直接当齿数。传动损失/壳体辐射和扭矩方向分别控制幅度；驱动与反拖按 `P=T*ω` 或明确的 power-flow 状态判别，**倒车时不能只用 Torque 的正负判断再生/反拖**。

手动挡使用实际 Clutch.Engagement、轴滑差和 IsShifting；自动挡使用 Converter.SpeedRatio/LockupFactor 与换挡状态，容量受限时不能把曲轴扭矩当作下游齿轮负载。AMT/DCT 的多个离合器与 ShiftPhase 当前不存在，先留可选 TransmissionFrame 扩展；缺少离合器压力时只播通用小幅机械转换声，不假定齿轮打齿。液力变矩器可用泵/涡轮滑差与实际传递负载驱动宽带层，但没有液压压力/油温时不合成“空化故障”。

P0/P1 允许轮端扭矩和总传动比形成标 Derived 的齿轮负载代理；如需精细换挡、锁止和反拖啸叫，应让 Powertrain 步末额外公布已有局部计算结果（`turbineRpm/transmittedTorque/wheelTorque`），不再解一遍不同的传动系统。对纯电保留显著的减速器高频层，不依靠不存在的发动机掩蔽；避免把同一啸叫同时放进电机 loop 和齿轮合成层。

轮噪：每轮接地开关 × 负载曲线 × 接触速度曲线 × 路面谱模板；滑移尖叫优先用耗散功率代理 `max(0, -Fcontact·Vslip)`（明确向量方向后计算），无完整接触速度时退化为 `Fz * |Vslip|` 的非物理幅度代理。近零速滑移率分母保护会产生大值，必须叠加接地、最小速度/滑移速度与载荷门控；锁死滑行时轮 RPM=0 仍应有轮胎摩擦声，不能仅看轮转速。

风噪可用相对空气速度的幂律幅度曲线与滤波噪声，不把空气阻力的 v² 直接宣称为声压规律；静风默认、风速来源与曲线系数均写入 Profile。悬架事件从限位状态进入、压缩速度/载荷跃变产生有阈值/冷却/能量上限的冲击；不把每一帧载荷抖动都当坑洼。车内前/中/后位置通过不同传递函数与局部车身共振体现，不能整车复制同一套满音量 loop。

## D. 声源技术方案总表

成本列只表示**同等一个声源下的相对复杂度**：低＝短采样或少数 loop/滤波噪声；中＝多层解码/有限谐波；高＝颗粒或大量部分音/复杂滤波。真实成本须按 G 节实测。P0→P4 为阶段，不意味着状态缺失时也播放。素材栏“建议”均非已确认现有素材质量。

| 声音 | 触发/物理输入 | 推荐技术 | 建议素材/参数 | 成本 | 优先级/当前依赖 |
|---|---|---|---|---|---|
| 起动机、点火、熄火 | 引擎生命周期、RPM、燃烧 enable | 起止瞬态 + 可循环起动段 + 淡入运行层 | 独立 start/stop/failed start | 低 | P2；需启停状态 |
| 怠速及轻微不稳 | RPM、Tcomb、Running | 稳态采样 + 有限慢调制 | 怠速内/外、燃烧周期 | 低中 | P0；不模拟物理失火 |
| 发动机全转速/负载 | RPM、Lcomb、净扭矩 | RPM/Load 二维采样 + 少量阶次 | 多 RPM、多负载 dry loops | 中 | P0 简层→P1 完整 |
| 柴油燃烧敲击/机械声 | 点火阶次、RPM、燃烧负载 | 脉冲/阶次 + 采样纹理 | 燃烧/机械尽量分离 | 中 | P1/P3 |
| 进气、排气 | RPM、燃烧负载/反拖 | 独立位置循环/脉冲滤波 | intake/exhaust，避免与主体重复 | 中 | P1 |
| 涡轮/废气旁通 | 实际 turbo RPM/boost；否则显式估计 | 窄带 + 滤波噪声/采样 | spool 曲线，正确发动机类型 | 中 | P2/P3；状态缺失可关 |
| 加载突变/松油门 | dL/dt、Lcomb、RPM | 连续层权重/包络响应，少量瞬态 | on/off load 参考录音 | 低 | P1 |
| 排气/发动机制动 | 实际 ExhaustBrakeTorque、RPM | 特征采样 + 点火/机械阶次调制 | exhaust brake 与普通反拖分别录 | 中 | P1；不是仅开关 |
| PMSM 牵引/巡航 | 机器实际 RPM/扭矩/DriveEnabled | 电磁阶次合成 + 录音残差 | 极对数、幅度面、共振 | 中 | P1 Fixture；实车依赖电驱 |
| IM/ASM | 机械 RPM、定子频率/转差、转矩 | 独立电气/机械相位合成 | slip 输入或标记估计曲线 | 中 | P1/P2；同上 |
| VVVF/PWM | 定子频率、载波、模式、电流/负载 | 载波侧带族 + 模式交叉 | 模式表、谱分析参数 | 中 | P1/P3 |
| 再生制动电磁声 | 实际负机械功率、机器 mode | 独立 regen 幅度谱面 | 牵引/回收分别标定 | 中 | P1 Fixture/P2 实车 |
| 发电机/混动启停 | Generator RPM/torque + Engine lifecycle | 机器模型复用 + 引擎独立混音 | 发电机声纹、启停录音 | 中 | P2；EMS 依赖 |
| 手动/AMT/DCT 换挡 | Gear/ShiftPhase/Clutch actual | 短机械声 + 连续扭矩/RPM 响应 | 挡位机构与接合瞬态 | 低 | P1 手动；P2 其他需数据 |
| 自动换挡/变矩器/锁止 | IsShifting、泵涡轮滑差、Lockup、负载 | 低幅纹理/宽带 + 事件；无 RPM 假曲线 | converter/lockup 录音 | 低中 | P1；精细输出需公布局部量 |
| 减速器/主减/差速器啸叫 | 每轴 RPM/转矩、啮合阶次、功流方向 | 有限阶次/侧带 + 壳体共振 | 齿数或拟合 MeshOrder、drive/coast 面 | 中 | P1；电驱重点 |
| 传动轴/轴承纹理 | 轴转速、负载 | 阶次 + 微弱采样/噪声 | 轴阶次、机械背景 | 低 | P2/P3；不默认故障 |
| 轮胎滚动 | 接地、接触速度、Fz | 路面分层噪声/循环 + 速度滤波 | tarmac/concrete/gravel 等 | 低中 | P1；先 UnknownSurface |
| 湿路/积水 | SurfaceId、真实 wetness/water event | 涉水瞬态 + 独立湿路宽带 | 湿路/飞溅素材 | 低 | P2/P3；无天气时禁用 |
| 驱动打滑/锁轮/侧滑尖叫 | 接地、Fz、相对滑移/摩擦耗能 | 噪声/窄带/采样混合 | 轮胎/路面 slip 素材 | 中 | P1；近零速门控 |
| 风与车身气动 | 相对风速、视角、门窗开度 | 速度相关滤波噪声 + 车窗录音 | 高频谱面、buffeting 参数 | 低中 | P1 简版/P3 |
| 悬架颠簸/限位/车厢异响 | 弹簧压缩速度、限位进入、法向冲击 | 能量驱动短采样 + 少量模态余振 | bump/rebound/rattle 多变体 | 低中 | P1/P2；事件代理需标定 |
| 碰撞、擦碰 | 权威接触冲量/持续滑擦 | 材料与能量分级采样 | metal/soft/scratch | 低中 | P2；需接触事件适配 |
| 气制动阀建压 | 实际压力上升/未来流量 | 短阀声 + 幅度包络噪声 | apply/valve | 低 | P2；压力差分代理 |
| 服务制动释放 | 气室压力下降、未来 exhaust mass flow | 排气采样/噪声，累计压降决定能量 | short/long release | 低 | P2；低压异常要区分 |
| 驻车施加/释放 | SpringBrakeFraction/实际气路阶段 | 分离 apply/release 瞬态 | park on/off | 低 | P2；按实际状态 |
| 摩擦制动嘶声/尖叫 | 实际摩擦力矩、轮速、温度（可选） | 采样 + 窄带共振/噪声 | brake rub/squeal | 中 | P2；无热状态不随机热衰退 |
| ABS 阀/制动振动 | AbsActivity、未来逐轮阀模式 | 低幅颗粒脉冲/短样本，受 activity 门控 | 本车型气制动阀声 | 低 | P2；不套用乘用车液压泵常响 |
| 液力/电涡流缓速器 | 实际类型、轴速、level/torque | 独立啸叫/流体噪声/冷却层 | 各类型参数/录音 | 低中 | P2；现仅通用 retarder 摘要 |
| 空压机加载/卸荷 | 设备 Running/Loaded、RPM、储气压力 | 工作循环 + 启停/卸荷瞬态 | compressor load/unload/purge | 低 | P2；先补权威状态 |
| 储气/干燥器泄放 | 阀事件、排出流量/压差 | 单次排气 + 可持续噪声包络 | purge/relief | 低 | P2；未有阀模型则静音 |
| 发动机冷却风扇/水泵 | 实际 RPM/duty、温控状态 | 叶频谐波 + 宽带/loop | 叶片数、风扇谱 | 低中 | P2；需设备状态 |
| 电机/逆变器冷却 | 泵/风扇独立 duty/RPM | 设备模型复用 | 各泵/风扇录音 | 低 | P2；不绑车速 |
| 电池热管理 | 热管理控制、泵/压缩机状态 | 设备模型复用 | battery loop/pump | 低 | P2/P3；需温控 provider |
| 空调压缩机、鼓风机 | HVAC command + actual RPM/duty | 开关瞬态 + 循环/叶频 | cabin blower / roof AC | 低中 | P2 |
| 液压/转向助力泵 | 泵 RPM、实际助力需求/压力 | 滤波噪声 + 谐波 | unloaded/loaded pump | 低 | P2；转角不是液压压力 |
| 电动/气动车门 | Doors.State/OpenFraction/Duration | move loop/一次性行程 + 开闭止挡声 | electric/pneumatic 分型 | 低 | P0 基础→P2 设备 |
| 雨刷、继电器、开关 | IsWiping、未来 sweep phase、BlinkOn | 事件/短 loop，按实际相位 | sweep/reversal/relay | 低 | P1/P2 |
| 喇叭 | Commands.Horn/未来气喇叭 actual | attack/sustain/release 采样 | horn、独立车外挂点 | 低 | P0；当前不扣储气 |
| 倒车提示/低气压报警 | 实际挡位/运行条件/LowPressureWarning | 状态门控节律采样 | reverse beeper、报警 | 低 | P1/P2 |
| AVAS | DriveReady、实际行驶方向、低速使能状态 | 配置化录音/谐波，独立外部声源 | 自制且许可明确的警示音 | 低 | P2；缺 DriveReady 不自动假定 |
| 无轨集电/燃料电池设备 | 接触事件、空气压缩机/循环泵实际状态 | 瞬态采样/设备模型 | 对应车辆独立素材 | 低中 | 后续扩展 |

气路的两个阶段必须区分：

- **兼容现状**：没有空压机状态时默认不播放启停/干燥器泄放。若为预听选择“压力不足即补气”的声音代理，应按当前补气行为驱动，标 Estimated，不能宣称真实调压器，更不能反向改变储气压力。
- **完整 P2**：在 `BrakeController` 所属仿真/设备层增加压缩机控制状态：低于 cut-in 加载、高于 cut-out 卸荷，有迟滞、驱动可用条件及可选干燥器事件。原来固定补气项改为消费该设备的实际补气输出，**避免新旧两份补气叠加**。由物理/设备测试验收后声音只读 Loaded/Rpm/Flow；不把控制器放进 AuxiliaryAudioController。

同样，压力下降不总是“踩刹车松开”：储气供应不足也会使实际压力下降。P0 可用压力差分、制动目标变化、驻车状态做保守声学代理；P2 应公布阀释放流量/阶段，才可精确决定排气能量。压降 dP 不是流量或排气质量，不能标成 kg/s。

## E. 电机与 VVVF 程序化合成

### E.1 物理关系、可估计量与不可逆推量

设机械转速 `n_m` 为带符号 rpm，极对数 p 为正整数：

```text
f_m = n_m / 60                              [机械转频 Hz]
ω_m = 2π f_m                                [rad/s]
P_mech = T_em * ω_m                          [W]
PMSM: f_e,signed = p * f_m                   [同步运行的电气频率]
IM:   f_e,signed = p * f_m + f_slip,signed    [定子基波频率]
```

机械功率正负在统一轴坐标下判定牵引/发电；低转速 `ω≈0` 时优先用动力层 OperatingMode，不因功率趋零把大电流启动段静音。听觉频率常用绝对值，但积分保留有符号相位，不在过零时重置。

PMSM 的机械/电气同步不代表声压主频就是 f_e，也不表示零扭矩无电磁噪声。IM 的 `f_e = p*f_m` 只在忽略转差时成立；应优先接收定子频率/转差。若缺失但已具备 IM 转矩，可选 `f_slip_est = clamp(k_slip*T_em/FluxProxy², ±limit)` 的标定估计，并平滑、限制适用范围；没有可验证 flux/slip 参数时不呈现为物理精确。不能为省事把全部 IM 都当 PMSM。[MathWorks 的 IM 模型](https://www.mathworks.com/help/mcb/ref/inductionmotor.html) 明确区分电气速度与转差速度。

线性 dq 模型中 PMSM 转矩关系可写为：

```text
T_em = (3/2) * p * [ ψ_pm * i_q + (L_d - L_q) * i_d * i_q ]
```

已知 ψ_pm 且近似表贴机 `Ld≈Lq`、`id≈0` 时，可以 `iq_est = T / (1.5*p*ψ_pm)`；IPMSM、弱磁、高速、饱和工况不能由转矩唯一得到电流。转矩常数还须统一峰值/RMS、相/线口径；Profile 未给出合法口径时只用归一化负载，**不要输出假 A 值**。详见 [PMSM 转矩估计模型](https://www.mathworks.com/help/mcb/ref/pmsmtorqueestimator.html)。本系统不求 dq 电流环，也不从 SOC 估电流。

### E.2 从电气激励到可听声音的近似

真实链条是电压/PWM → 电流及磁场谐波 → Maxwell 应力/电磁力 → 定转子/壳体结构振动 → 空气声/车体传递。磁压力具有近似 `B²/(2μ0)` 的量级关系，会产生磁场频率的和差、空间阶次选择与结构模态耦合；声压并不等于逆变器电压波形。槽数、极数、绕组、结构和安装均影响哪些阶次可听。

本方案只拟合**能在录音与状态关系中识别的有限频率族**，不宣称完成电磁仿真，也不规定所有 PMSM 都有同一“6 倍频”。SVPWM 侧带与结构响应之间的关系可参考 [Qiu 等的侧带电流与振声研究](https://ietresearch.onlinelibrary.wiley.com/doi/full/10.1049/iet-pel.2019.0661)；论文具体电机的阶次不可照搬给全部公交车。

```text
旋转/电磁族： f_j = | a_j*f_e + b_j*f_m |          （a/b 可含经验阶次）
开关相关族： f_j = | k_j*f_c + l_j*f_e + m_j*f_m |
模态层：     固定 f_res,r 与 Q_r，响应上述激励/带限噪声

A_j = Gain_j * Map_j(|n_m|, Load01, Mode)
      * CurrentEnvelope_j * DriveEnableEnvelope * AntiAliasGain_j
y_exc[n] = Σ A_j[n] * sin(φ_j[n]) + BandLimitedNoise[n]
y_out = BodyTransfer( Σ Resonator_r(y_exc) + DryPath(y_exc) )
```

这些频率族是通用参数表达式，**并非每个整数 k/l/m 都有物理能量**。只启用辨认到的部分音并限制数量。幅度 Map 来自录音/标定，可对牵引、滑行、再生分别定义；低负载保留有证据的磁化/机械残差，不把全部阶次乘 T 导致零扭矩断音。定子结构峰是固定 Hz，不随转速整体变调。高 Q 共振限制增益并按采样率校验稳定性，不把一个假设共振设成无穷尖峰。

### E.3 PWM/VVVF：建议频率族重合成，不直接播放开关波

“VVVF”描述可变电压/可变频率供电，不是一段固定的电车旋律。现代 FOC、V/f、SPWM、SVPWM、DPWM、同步脉冲比与随机 PWM 的波形谱不同；声音 Profile 应描述**可听行为**与证据，不能从一段视频推断厂商完整控制算法。

| 表达方式 | 可行性与问题 | 采用范围 |
|---|---|---|
| 直接在 48 kHz 用 sin 与三角载波比较生成 0/1 开关电压 | 边沿不带限、强混叠；电压也不是声压，容易刺耳且错误 | 不作为运行方案 |
| 少量 `k*fc ± l*fe` 频率族合成 | 参数透明、天然连续，可控制部分音数量与 Nyquist 边界 | **主方案**，以谱标定幅度 |
| 分析录音的窄带分量重合成 + 宽带残差 | 可留辨识度、模式切换与噪声感；需要高质量分析 | P3 车型声纹 |
| 过采样开关/电流近似 + 滤波/结构响应 + 降采样 | 可研究特定调制纹理；需要抗混叠与足够中间带宽，仍不是完整电磁模型 | 仅离线对照或少量玩家原型，基准后决定 |

一个 InverterMode 表项建议包含：ModeId/证据、进入/退出 fe 与负载区域、驻留时间、CarrierLaw、侧带表、noise bandwidth、牵引/再生增益、transition duration。CarrierLaw 可选：

- `FixedCarrier`：fc 固定或按温度/负载缓慢变化。
- `SynchronousCarrier`：fc = q × |fe|，q 为配置的脉冲比；q 的切换是模式转换事件，不全域强套。
- `PiecewiseCarrier`：通过采样的曲线/分段表连续或有意阶跃变化，切换有迟滞。
- `SpreadCarrier`：fc 上叠加有界、有频带与相关时间的随机过程，或把选定谱峰展宽；不是每采样无约束随机频率。
- `PulsePatternFamily`：以测得模式对应不同侧带表；DPWM/过调制/六步等名字仅作元数据，有证据才采用。

随机调制改变频谱分布可参考 [Wen 等 Random SVPWM 研究](https://arxiv.org/abs/2302.08053)。本项目用受控频率抖动/谱展宽做声学近似，不实现论文的控制器。

**纯示意配置**（不是现有车辆、厂商默认值或已测结果）：

```json
{
  "schemaVersion": 1,
  "id": "generic_pmsm_preview",
  "inputPolicy": "fixture_only_until_powertrain_provider",
  "machine": { "kind": "PMSM", "polePairs": 4 },
  "inverter": {
    "modes": [
      { "id": "low", "enterFeHz": 0, "exitFeHz": 80,
        "carrierLaw": "fixed", "carrierHz": 2400 },
      { "id": "high", "enterFeHz": 70, "exitFeHz": 600,
        "carrierLaw": "synchronous", "pulseRatio": 15 }
    ],
    "modeSelector": "directional_hysteresis",
    "transitionSeconds": 0.08,
    "sidebands": [
      { "carrierOrder": 1, "electricalOrder": -2, "gainDb": -24 },
      { "carrierOrder": 1, "electricalOrder": 2, "gainDb": -24 },
      { "carrierOrder": 2, "electricalOrder": -1, "gainDb": -30 }
    ]
  },
  "resonances": [{ "hz": 1500, "q": 3, "gainDb": 2 }]
}
```

模式表必须定义清楚：例如 low→high 在上行 fe≥80，high→low 在下行 fe≤70；数字范围只是示意，不以列表重叠区任意挑选。若未来车辆发布真实 ModeId，选择权归动力控制器，声音表只映射模式，不再独立切一次模式。

### E.4 相位、模式过渡、共振和抗混叠

维护共享基相位 `φ_m/φ_e/φ_c`，每采样积分：

```text
φ[n+1] = wrap(φ[n] + 2π * f[n] / Fs)
φ_j = a_j*φ_e + b_j*φ_m + k_j*φ_c + offset_j
z[n] = z[n-1] + (1-exp(-1/(Fs*τ))) * (target[n]-z[n-1])
```

RPM/电流/增益/模式权重在采样域插值和平滑，不是每 60 Hz 给正弦跳一次频率。φ 采用 double 累加并 wrap，输出可 float。新部分音从零增益淡入，旧部分音淡出；模式切换时保留两个 bank 的连续相位并交叉 20–150 ms 作为调参起点（示例，不是必须值），再回收旧 bank。真实电气模式可导致音高跳阶，不必把 fc 假装物理连续，但波形幅度包络必须连续。高度相关 bank 的交叉避免 +3 dB；不同模式不能重复播放同一个启动瞬态。

每条分量用 `|f_j|` 检查带宽。在 `0.40*Fs .. 0.45*Fs` 设平滑衰减护栏，超过上界不生成；具体护栏留给重采样/滤波过渡带。Nyquist `Fs/2` 是理论上限，不是可随便贴着生成的工作点。**裁掉 fc 不等于裁掉全部侧带**，应逐分量检查；高于可听带的 fc 与 fe 的差频仍可能落入可听带。低频过零处保持有符号相位，再平滑频率族增益，避免 abs 相位造成翻折。

若启用 FM/AM/软饱和等非线性，新增侧带同样必须计入带宽；只限制输入正弦频率不能保证输出无混叠。优先使用带限部分音、噪声预滤波；必要时 2×/4× 等过采样作为测试候选，并用降采样低通验证，不承诺某倍率普遍足够。最终峰值保护不能替代抗混叠。

滤波器建议有限数量的 biquad/模态共振与噪声整形；Profile 校验 `0<f_res<0.45Fs`、Q/增益范围、有限系数。频率/Q 变化慢时限制速率；大跨度换滤波器采用两组稳定滤波器输出交叉，避免直接插值系数穿过不稳定区域。没有实测共振时先用少量温和峰，不堆大量虚构模态。

### E.5 能否程序化及如何证明

**可以实时程序化**：电气/机械阶次、开关侧带、模式切换与壳体共振适合低维连续参数化；C# 可生成有限部分音的 PCM。它能随 RPM/负载自然变化，但真实车型音色仍取决于录音与结构标定；“公式正确”不等于“听起来就是该车”。

验收输入至少包括：匀加速、恒速加负载、牵引→滑行→再生、低速大转矩、零速失能、倒车、IM 转差变化、跨模式阈值往返、高速部分音越过抗混叠带。导出 WAV/状态 CSV，用 STFT 检查阶次斜率、固定模态峰、切换瞬态及折返混叠；对比同条件录音，分别评估频谱轨迹与盲听辨识。所有示例只称 generic 或 fitted，不冒称精确还原未公开 PWM 策略。

## F. Godot / C# 落地、缓冲与空间声音

### F.1 当前版本 API 核对与边界

本机 `C:/Users/anodern/.nuget/packages/godotsharp/4.8.0-beta.1/lib/net10.0/GodotSharp.xml` 已核对下表成员。它证明该 SDK 的绑定存在，**不证明本轮已经运行声音实验**。网页使用官方 latest 作为行为说明，该网页会变化；实施时仍以锁定版本的绑定、引擎源码和小型运行探针为准，不能直接把 latest 的新增 API 当项目现成能力。

| API/能力 | 本轮核对结论 | 用法与限制 |
|---|---|---|
| `AudioStreamGenerator.MixRate/MixRateMode/BufferLength` | 4.8 beta1 绑定存在；MixRateMode 有 Output/Input/Custom | 显式指定合成采样率，不依赖隐含默认；BufferLength 是容量/延迟取舍，不是处理回调周期 |
| `AudioStreamGeneratorPlayback.PushBuffer(Vector2[])` 及 `PushBuffer(ReadOnlySpan<Vector2>)` | 两个重载存在 | 用预分配 block 批量提交，Span 切片避免尾块 new 数组；仍须实测跨托管边界成本 |
| `GetFramesAvailable()/CanPushBuffer()/GetSkips()/ClearBuffer()` | 存在 | Available 是**可写空位**，不是已排队音频帧；Skips 是当前播放以来欠载次数，重播会重置 |
| `AudioStreamPlayer3D.GetStreamPlayback()/HasStreamPlayback()` | 存在 | Stream=Generator 后 Play，再等待 playback 就绪；不能在尚未实例化时取回并强转空对象 |
| `VolumeDb/PitchScale/Bus/MaxDistance/AttenuationModel/UnitSize/MaxPolyphony` | 存在 | 空间衰减/最终音量与播放管理；MaxPolyphony 是单个 player 的限制，不是全世界声音预算 |
| `AttenuationFilterCutoffHz/AttenuationFilterDb/EmissionAngle...` | 存在 | 逐源距离/方向滤波可用；不等于通用的逐源自定义 AudioEffect 插槽 |
| `DopplerTracking` | Player3D、Camera3D、AudioListener3D 均有绑定 | 源和实际听者均需跟踪；跟随相机与 AI 插值的更新域不同，见 F.4 |
| `AudioStreamWav.LoadFromBuffer(byte[]/ReadOnlySpan<byte>, Dictionary)` | 存在 | 输入是完整 WAV 容器；不能把 WAV 头直接塞进 Data 当裸 PCM |
| `AudioStreamOggVorbis.LoadFromBuffer(byte[]/ReadOnlySpan<byte>)`、MP3 同类方法 | 存在 | 可从 VFS 字节创建，不必调用物理路径 LoadFromFile |
| LowPassFilter、EQ6、Reverb、HardLimiter、Capture、Record、SpectrumAnalyzer | 相应类型存在 | 用作总线处理/开发诊断；选择 `AudioEffectHardLimiter`，旧 `AudioEffectLimiter` 已弃用 |
| 自定义 `AudioStreamPlayback._mix`、`AudioEffectInstance._process` | 原始 PCM 指针回调不提供可用的 C# 重写路径；本机 XML 也未给出对应 PCM 回调绑定 | 不能设计一个普通 C# AudioEffect 子类直接接管音频线程 PCM；需要 GDExtension/native |
| `AudioServer.GetMixRate/GetTimeSinceLastMix/GetOutputLatency` | 存在 | 输出采样率/时钟诊断；GetOutputLatency 不宜逐帧查询；没有在本机绑定中发现可直接调用的 `GetCpuUsage` |

生成器/提交语义参见 [AudioStreamGenerator](https://docs.godotengine.org/en/stable/classes/class_audiostreamgenerator.html) 与 [GeneratorPlayback](https://docs.godotengine.org/en/latest/classes/class_audiostreamgeneratorplayback.html)；原生回调限制参见 [AudioStreamPlayback](https://docs.godotengine.org/en/latest/classes/class_audiostreamplayback.html) 与 [AudioEffectInstance](https://docs.godotengine.org/en/latest/classes/class_audioeffectinstance.html)。这些限制决定首版使用“C# 生成 → 环形缓冲 → 引擎混音”，不是托管音频回调。

`AudioEffectCapture` 将总线音频复制到环形缓冲供应用读取，**不会替换原总线内容**。捕获→C#→Generator 再播放会增加额外缓冲与延迟，不是透明、零延迟的逐源 DSP 插件；本方案只用它做测量/录音或经过设计的离线分析。[Capture 官方说明](https://docs.godotengine.org/en/latest/classes/class_audioeffectcapture.html)

### F.2 生成器时钟、缓冲和线程

**采样率**：开发预设以 48 kHz 为候选；启动读取 `AudioServer.GetMixRate()`，可令 Generator 的 Custom rate 与之相同，或明确固定为 48 kHz 并让播放层重采样。DSP 的 Fs 必须是生成 PCM 的 rate，不能用图形 FPS/物理 FPS，也不能在 44.1 kHz 设备上仍错误用 48 kHz 相位步长。切换输出设备或采样率后，按新 Fs 重新编译滤波器、缓冲阈值并软重启，不在旧缓冲中途改变速率造成变调。

**P0 所有权**：主线程读取状态、生成少量玩家 PCM、PushBuffer；Godot 音频线程仅消费内部缓冲。循环采样由引擎原生播放。每个合成源一个 playback；合成内部谐波数增加不等于创建更多节点。位置不同、混音总线不同的源不可随意合并成同一 Generator（E.4 的相位组可共享，PCM 输出位置不可共享）。

合成源自身 `PitchScale` 保持 1，转速已经进入 DSP 频率，不能再乘一次 RPM 比值；多普勒由空间播放层独立施加。采样源才使用参考 RPM 的有限 PitchScale。两条路径需分别测试过零、倒车与消费水位。

**容量和水位**：候选 BufferLength 约 100–160 ms，稳态目标排队约 40–80 ms，block 256/512/1024 帧作为基准组合；这些是待验证起点，不是已测推荐硬指标。容量需覆盖可容忍停顿，但每次填满整个容量会放大控制延迟。初次 playback 就绪、尚未提交音频时读取 Available，记录真实容量帧 C；不要假定 `BufferLength*Fs` 与内部实际容量完全相等。

```text
free = playback.GetFramesAvailable()
queued ≈ C - free
want = clamp(targetQueued - queued, 0, free)
每轮处理 min(want, blockSize)，并设每渲染帧生成时间上限
```

queued 是观察时刻的近似，音频线程仍在消费；提交前再次 CanPushBuffer，失败保留已生成 block 等待提交，不能重复推进相位或静默丢块。Doppler/PitchScale 会改变消费速率，按实际水位闭环补充；queued/Fs 只是内容时间估计，不是外部设备的精确输出延迟。起播时填充水位、设置短淡入，并记录首轮不可避免的 warm-up，不把初始化欠载与稳态混为一谈。

**控制插值**：仿真帧有 SimulationTime 和 Sequence，音频有递增 generatedSampleIndex。用相同起点的时间映射把旧/新状态放进音频控制时间线；可以引入一个物理步的已知延迟，用相邻已发布帧插值，再加采样域一阶平滑。已经排队的样本不能修改，不应每物理帧 ClearBuffer 追最新状态。无未来状态时持有最新值并平滑；可选限幅外推最多一个物理间隔，标为预测且不能越过 Off/Shift/Disconnect 等离散事件。

频率可用 5–30 ms、负载/幅度 10–80 ms 等时间常数作为试听起点；怠速/换挡/踏板骤变不能被多层重复平滑拖成数百毫秒。滞后预算包括：输入/物理等待 + 控制插值 + PCM 排队 + 引擎混音 + 驱动输出。`GetOutputLatency()` 只覆盖其中一部分，不能宣称它是总响应延迟。[AudioServer](https://docs.godotengine.org/en/latest/classes/class_audioserver.html)

快照/可选 provider 带更新时间与最大可接受 age；超过约定时限就标记 stale，限制外推并软降级/淡出相应源，不能永远用最后一次高转矩状态发声。重获有效状态时平滑恢复；不存在的值与暂时陈旧的值在调试输出中分开。

**事件对齐**：生成器内部事件可按同一 sample cursor 安排包络；原生播放器的 Play 在主线程调用，不能据此承诺与生成器做到样本级同步。P0 记录两路径的实际延迟，使用视觉可接受的近似对齐；若某车型确需缸脉冲/短瞬态样本精确一致，在纯 DSP 内从已解码 PCM 混合该瞬态，计入预算。暂停/倍速需显式音频策略：仿真暂停冻结或淡停；不默认跟 `Engine.TimeScale` 误变调；重播按时间线重置而不是倒灌事件。

**无分配热路径**：预分配 Vector2 block、模型状态、事件数组、滤波器、noise RNG；不在每样本做 LINQ、字符串、日志、对象创建或文件 I/O。不要为每次提交创建 Packed 数组包装；Span 重载仍有引擎侧拷贝，应测量。以有限数量 wavetable/递推振荡器优化三角函数前，先测 Math.Sin 的成本和数值误差；噪声随机种子固定，便于回归。

**P4 工作线程**：若主线程生成不达标，使用固定数目长期 DSP workers，在预分配池内按 voice/block 调度，不为每车每帧 Task.Run，不每车建线程。workers 只读不可变参数/PCM，不访问 VehicleController、Node、Resource、VFS 或 AudioServer；生成到有界 PCM ready 队列，由主线程统一提交。主线程喂缓冲仍可能受场景加载卡顿影响；若此时欠载依然达不到目标，才迁移到原生音频回调。原生回调禁止分配、锁等待、日志、解码/磁盘 I/O、场景 API，控制输入使用预分配无阻塞缓冲。[Godot 线程安全边界](https://docs.godotengine.org/en/latest/tutorials/performance/thread_safe_apis.html)

伪代码只展示播放生命周期和批量提交，不表示全部类已定义：

```csharp
// 主线程初始化；profile/DSP/素材已校验并预分配。
var generator = new AudioStreamGenerator {
    MixRateMode = AudioStreamGenerator.AudioStreamGeneratorMixRate.Custom,
    MixRate = selectedSampleRate,
    BufferLength = 0.12f  // 待基准调参
};
player.Stream = generator;
player.Play();
// 后续 _Process 等待 player.HasStreamPlayback()；获取后缓存 playback。
playback = (AudioStreamGeneratorPlayback)player.GetStreamPlayback();
capacityFrames = playback.GetFramesAvailable(); // 尚未写入的初始化窗口

// 主线程 _Process：pending block 持有到提交成功，模型只推进一次。
if (pendingCount == 0 && NeedMoreFrames(capacityFrames, playback)) {
    pendingCount = ChooseBlockCount(playback.GetFramesAvailable(), block.Length);
    dsp.Render(block.AsSpan(0, pendingCount), controlTimeline);
}
if (pendingCount > 0 && playback.CanPushBuffer(pendingCount)
    && playback.PushBuffer(block.AsSpan(0, pendingCount))) {
    pendingCount = 0;
}
// 在帧预算内重复；追踪 Skips 的增量。初始/失败/暂停/销毁由外层状态机处理。
```

### F.3 Profile、VFS 和资源失败

作者配置沿用 Resource 习惯，但运行时统一走 VFS，避免 ZIP/mod 被 `ResourceLoader.Load("base/...")` 绕开：

```text
编辑器 VehicleAudioProfile.tres（只作为作者输入）
    → 导出/验证为纯 JSON DTO + 音频文件 + metadata
    → 放入 VFS 数据包 audio/vehicles/<profileId>/profile.json
    → GamePaths.Vfs.OpenRead → JSON 校验 → 不可变 RuntimeProfile
    → Godot 侧构造 AudioStream；纯 DSP 仅取得数值/已解码 PCM
```

这同时支持配置文件与 Godot Resource 作者界面，P0 先实现 JSON 一条运行链即可；不为初版开发 VFS 专用 ResourceLoader。若以后支持运行时 `.tres`，也必须通过经验证的 VFS 适配器与依赖解析，不作为绕过“游戏资源走 VFS”的例外。项目随包声音同样由现有挂载层提供；若 base 缺失时还需提供独立自制音频包，应显式设计新的 VFS 底层挂载并单测优先级，不能悄悄从任意路径读回退文件。

推荐 Profile 字段：SchemaVersion、ProfileId、ComponentGraph、InputRequirements/缺失策略、SourceBindings、EngineBlendGrids、Machine/InverterBanks、TransmissionMeshOrders、TireSurfaceMap、EquipmentDefinitions、InteriorTransfer、Distance/LODPolicy、GainCalibration、SampleManifest/许可与来源。曲线先烘焙成数值 LUT，再交给工作线程；不在 DSP 线程调用 Godot Curve.Sample。配置热更在主线程完成，验证成功后于 block 边界交换版本，旧 bank 淡出再释放。

校验必查：唯一组件 ID；组件/挂点引用；单位；有限数值；RPM/Load 网格覆盖且有序；参考 RPM>0；极对数为正；模式迟滞/驻留合法；谐波数量上限；Fs 对应共振范围；增益上下界；采样路径存在、循环点在解码帧数内、声道与采样率一致；外部/内部录音重复关系；资源许可字段。非法 Profile 保留上一有效版本或静音，给一次诊断，不每帧报错。

资源加载示意（初始化阶段，非热路径）：

```csharp
string path = GamePaths.NormalizeRelativePath(samplePath);
if (!GamePaths.Vfs.Exists(path)) return MissingSample(path);
using var input = GamePaths.Vfs.OpenRead(path);
using var bytes = new MemoryStream();
input.CopyTo(bytes);
// 由经过验证的格式分派；示例为 Ogg。
AudioStream stream = AudioStreamOggVorbis.LoadFromBuffer(bytes.ToArray());
// WAV 用 AudioStreamWav.LoadFromBuffer；完成解码/循环元数据校验后才入缓存。
```

WAV loader 区分容器与裸 PCM；Ogg 用 Vorbis loader。循环设置来自 sidecar/验证后的旧配置；不能修改共享 stream 的 Loop/Pitch 等元数据影响其他车辆。默认共享不可变编码/解码资源，每个 playback 与 DSP 状态独立；必要的实例设置放播放器或复制轻量资源 wrapper。缓存 key 包含规范化 VFS 路径、导入/解码选项及资产版本；mod 重挂载时版本失效，不能仅按文件名继续用旧声。

短重复采样优先 PCM WAV，长录音/残差视解码预算选 Ogg；旧版 Ogg 可先直接播放，实测大量解码成本后，对**有权限的资源**做离线 PCM 资产或有上限的解码缓存。运行时不要每台车分别读文件/解码整段；预解码也不是零成本且需内存上限。支持格式与运行时加载见 [AudioStreamWAV](https://docs.godotengine.org/en/latest/classes/class_audiostreamwav.html) 和 [导入音频素材](https://docs.godotengine.org/en/latest/tutorials/assets_pipeline/importing_audio_samples.html)。

没有主循环时：仅在 Profile 明确允许时使用 generic 合成回退，并标明音色不精确；否则静音该组件，其他门/喇叭继续工作。缺失电驱状态即使存在电机录音也不能自动启动电驱声。失效路径负缓存与限频日志避免反复 VFS 搜索；场景载入异步结果带 EntityKey/asset version，旧车已销毁则丢弃结果。

### F.4 场景组织、挂点与空间声学

建议运行树（大多数播放节点按预算懒创建，并非每辆车全量常驻）：

```text
MapDriveTest / RouteDriveTest
├─ AudioWorld                         场景级服务、缓存、listener/LOD/voices
├─ ActiveCamera / AudioListener3D      由唯一 ListenerContext 选择
├─ PlayerVehicle : VehicleController
│  ├─ CollisionShape3D / VisualBody / Wheels...   现有
│  └─ VehicleAudio : VehicleAudioController
│     ├─ EngineMount / ExhaustMount / TractionMount / CompressorMount
│     │  └─ AudioStreamPlayer3D...     需要时取池中 voice
│     ├─ AxleMounts / DoorMounts...
│     └─ CabinStructure : AudioStreamPlayer       可选车内结构传播层
└─ TrafficAudioRoot
   └─ 临时可听 AI voice roots...       绑定 TrafficId，不依赖高模是否存在
```

引擎、排气口、电机、空压机、门、轮轴有独立挂点；同位置、同总线且同 LOD 的合成谐波才合并到同一 PCM stem。挂点先在**车辆物理局部坐标**定义，优先使用经验证模型 locator，否则按 Profile 明确配置；不能按轮名猜左右。玩家物理 +Z 前/-X 右，而 AI visual root -Z 前，适配器根据已知 root basis 做一次安装坐标转换；禁止又继承模型修正再绕 Y 转 π 一次。验证车头、排气口、车门与播放声像一致。

**听者状态**：新 `ListenerContext` 包括 ActiveCamera/Listener、OccupiedVehicleKey、InteriorZone（Exterior/Driver/PassengerFront/Middle/Rear）、当地位置、门窗有效开度、环境 ID、瞬移标志。相机是 Cockpit 不一定足以判“人在该车内”，自由相机碰巧飞进车厢也不必自动占用车辆；用明确占用/区域规则和可调 override。当前 Passenger 视角尚未实现，需新增相机模式/座位锚点与占用绑定；不能把 CameraProfile.Cabin 数据存在当作完整乘客视角。

默认引擎从当前 Camera3D 听音，可用显式 AudioListener3D 覆盖。方案通过 AudioWorld 跟踪实际当前相机，包含 RouteDriveTest 的停靠/调试相机切换。一个 viewport 同时只使用一个目标听者；不为每辆车 MakeCurrent。[AudioListener3D](https://docs.godotengine.org/en/latest/classes/class_audiolistener3d.html)

**车内外传递**：先保留物理位置的 3D 主声源，按 listener 属于哪辆车、舱段、门窗开度调整空气传播增益/频谱；驾驶室、前中后部使用不同传递参数。补充低频车体结构传播时使用低声像宽度的独立 cabin stem。若有内外分别录制的主声音，交叉替换同一逻辑源，而不是把两份整车录音满音量叠加；内录已含壳体染色，不再施加第二遍同样 EQ。

门开度可用当前 OpenFraction；目前所有服务门共享一个值，只能全门近似。窗户未有状态，默认“无可动窗/固定关闭”，开窗效果留可选 WindowStateProvider，不把车门开度冒充车窗。车内结构共振使用少量 EQ/模态峰；P3 的录制脉冲响应/离线卷积是候选研究，不假定已存在内置通用卷积器或车型 IR。

**距离**：Player3D 提供衰减、方向性、滤波与 MaxDistance；按声源实测相对声级标定 UnitSize/增益/最大距离，不能所有设备无限传播。MaxDistance 可减少引擎混音，但不保证停止 C# 生成或缓存占用；Hide/Visible=false 不会停止音频。[AudioStreamPlayer3D](https://docs.godotengine.org/en/latest/classes/class_audiostreamplayer3d.html)

**遮挡**：Godot 普通 3D 播放不会自动完成墙体隔声/射线遮挡。主线程对最高优先级声源做限频射线/区域判定，排除自身车体，考虑道路/建筑与门口路径，缓存结果并平滑增益/低通。射线二值结果只代表遮挡代理，不是声传播解；车体本身隔声用 listener/vehicle 传递模型，避免自身车身把自车全部声源判成室外墙后。隧道/车库可用环境区/Area3D 加共享混响，但当前 NoWeather 区不是已实现的声学区。

**多普勒**：只让播放层处理一次，不在合成频率和 PitchScale 再手算一次。自车内部声源通常关闭 Doppler，避免跟车相机滤波/位移噪声引起假调频；观察其他车开启。更新在 `_PhysicsProcess` 的挂点用 PhysicsStep，在 `_Process` 插值移动的 AI root 和相机用 IdleStep，源/听者按各自位置更新时间配置。切换相机、传送、LOD root 迁移时淡出/重建跟踪基准，必须用运行探针验证，不能假设任意切换 Doppler enum 都能无条件清空历史速度。

生成器每 playback 有独立读指针与队列。把同一个 AudioStreamGenerator Resource 同时给内部/外部播放器，**不会自动得到相同相位或同一输出缓冲**。首版优先单一位置主源 + 车内传递；确需两种输出时，使用同一控制时间线独立渲染/预录 stem 并统计双倍开销，或生产共享 PCM block 后显式复制到各 playback。多普勒导致消费速率不同，双队列必须各自处理水位与恢复；不能共享一个可变 playback 状态。

### F.5 AudioBus 与逐车辆控制的职责

推荐固定数量 buses，不为每辆 AI 创建完整总线树；总线链路必须无环且符合 Godot send 顺序：

```text
OwnEngine / OwnElectric / OwnTransmission / OwnTires / OwnEquipment
    → OwnAirborne（当前占用车辆的车内/车外传递） → Vehicles → SFX → Master
OwnStructure（车厢结构与内录专用处理） ───────────────→ Vehicles
TrafficPowertrain / TrafficRolling / TrafficEquipment
    → ExternalVehicles（听者在车内时的公共车体隔声） → Vehicles
UI / Speech / Music → 对应独立上级 → Master
```

| 位置 | 负责内容 | 不应承担 |
|---|---|---|
| AudioBus / AudioWorld | 分类音量、mute、总动态范围、少量公共 EQ/低通/混响、Master HardLimiter、调试录音 | 每辆 AI 独立转矩/门状态、每个声源的精确遮挡 |
| VehicleAudioController | 各组件增益、RPM/负载混音、speaker 位置/方向/衰减、监听归属、逐源遮挡代理、LOD/释放 | ECU、SOC、空压机控制算法 |
| 纯 DSP/AcousticModel | 阶次/侧带、相位、滤波器、包络、录音层权重 | 读场景树、物理查询、调 AudioServer |

车内当前“Own”槽仅属于 OccupiedVehicle，换乘时重新路由并交叉，而不是给每辆巴士建同样 buses。上图按空间路径分组；需要同时控制“全部电机/全部轮噪”等跨树类别时，由 AudioWorld 将统一类别增益乘到相应 leaf bus/voice 参数，不能假定一条 bus 能任意多重继承两个上级。总线 effects 作用于混合后信号，不能在 TrafficPowertrain bus 改滤波来表示某一辆车被墙挡住，影响同 bus 的其他车。

固定共享 bus 参数由 AudioWorld 单点写入，车型 Profile 不直接覆盖共享 effect。逐源特殊滤波优先在已合成 stem 中处理；采样源首版用播放器衰减滤波/预制 dry-muffled 变体做近似，只有少量玩家专用路径可分配独立 bus。复杂逐源 DSP 需求达到可测收益时再评估 native 后端。

音量计算优先在线性域平滑增益，`VolumeDb = 20*log10(max(gain, ε))`；保留显式 silent 状态避免 log(0)。限制器放 Master 保护峰值，不用于补偿所有采样过响；建议开发混音先保留约 6–12 dB 叠加余量，最终 ceiling 如 -1 dBFS 是项目可选目标，不是声压 SPL 标定。内外切换、开门、声源启停、Profile 热更均有短包络，不能直接 0↔1。Godot 总线处理与 limiter 能力见 [Audio buses](https://docs.godotengine.org/en/latest/tutorials/audio/audio_buses.html)、[LowPassFilter](https://docs.godotengine.org/en/latest/classes/class_audioeffectlowpassfilter.html)、[HardLimiter](https://docs.godotengine.org/en/latest/classes/class_audioeffecthardlimiter.html)。

### F.6 生命周期、休眠与取消

控制器建议状态：Unbound → Loading → Priming → Audible ↔ Virtualized → Releasing → Disposed；独立于底盘 Sleep。停在站内的运行发动机/风扇即使底盘休眠也可发声，静音 LOD 即使车辆还在动也应停止高成本生成。挂车不创建引擎 bank，但保留轮胎/制动/铰接机械声。

正常回收先短淡出再释放 voice/worker/缓存引用；紧急场景销毁无法等待多帧时立即取消任务并停止，不遗留持有旧 GodotObject 的 worker。`_ExitTree` 注销服务、断开通知、使 EntityKey 失效、停止 player、取消待加载和待提交 block，再回收状态；不在主线程 Join 一个可能等待主线程的 worker。声音池重用前清 playback、stop-loop、相位/包络、bus、挂点、事件游标、Doppler/遮挡历史，防止下一辆车继承喇叭或刚才的排气。

区块卸载/AI Retired/WorldEpoch 变化及时注销声音；音频 voice 不应反过来长期持有世界区块/模型。虚拟化继续低频跟踪必要控制与相位时间，不生成不可听 PCM，返回时淡入当前状态。采样循环 phase seek 的精度、Ogg seek 成本与 Generator 恢复差异须测试；无缝不能靠把队列清空来保证。暂停后可选择淡停再重建水位，不把旧排队音频延迟播出。

## G. 大世界交通与性能方案

### G.1 声音 LOD 不等同于渲染/物理 LOD

下表是**建议档位**。距离阈值、同时发声车辆数、声部上限全部配置化，并在最低目标设备上标定；没有测试就不承诺“可同时支持 N 辆”。当前 TrafficDirector.MaxVehicles 默认 120 只是交通人口政策，TrafficRenderPool 的 70/220 m 和物理壳的 60/90 m 也不是已经验证的声音边界。

| 档位 | 输入/模型 | 播放与生成 | 控制频率建议 | 降级原则 |
|---|---|---|---|---|
| L0 玩家/占用车辆 | 完整现有遥测及已接入的设备；未来独立多机器 | 完整主体/设备/轮轴，有限谐波与多层采样 | 物理步采集；每 block 音频平滑 | 保留主要动力、喇叭与必要操作反馈；有全局预算保留槽 |
| L1 附近重要 AI | 真实交通状态 + 可选显式动力代理 | 主要动力/滚动/喇叭；合并同位置部件，减少阶次/采样角点 | 仿真 tick 采集，必要时中间控制插值 | 按可听度与重要性授予少量 Generator 配额 |
| L2 中距离 AI | 简化转速/负载与姿态 | 1 个主要 pass-by/动力混合 stem，轮噪可合并；优先原生采样 | 候选 10–15 Hz 控制，采样仍连续 | 不逐车开完整逆变器合成、ABS 阀和所有设备 |
| L3 远处/不可听/超预算 | 只保留句柄、当前状态与必要逻辑时间 | 虚拟化、淡停或静音；可选共享远景交通床 | 低频状态/生命周期检查 | 不生成逐车 PCM，不堆不可听 loop |

L1/L2 的 Hz 是控制更新起点，不是音频采样率。远景交通床是感知层的统计环境声，只能明确作为可选背景，与近车淡交接，不称为每辆车的真实声音。声音事件是否排队/被听到由可听性预算决定，不影响物理/交通结果。

### G.2 预算、调度与池化

定义不同预算而不是一个“车辆数”：

```text
B_voices       = 总活跃播放声部（含一次性、交叉过渡）
B_generators   = 活跃 PCM playback 数
B_partials     = 每采样参与的总部分音数
B_decode       = 同时压缩解码数/解码时间目标
B_pcmBytes     = 已解码共享 PCM + 私有缓冲总上限
B_occlusion    = 每帧/秒遮挡查询上限
B_events       = 每帧可启动瞬态及每车速率上限
```

全局 score 由预测听觉能量、距离/遮挡、占用车辆优先级、喇叭/碰撞优先级及当前持有 voice 的迟滞奖励组成。可听度可用衰减后 dB 估计，不用“摄像机可见”代替，镜头背后的车同样可听。只对候选区域做排序，阈值附近设进入/退出不同门槛和最小持有时间，避免每帧抢占。

分配次序：玩家必要反馈 → 高优先级近车瞬态 → 可听近车动力 → 中距循环 → 装饰设备。抢占先减少不显著部分音/相邻负载层，再减少设备，最后淡停车辆；跨 LOD 约 100–300 ms 的过渡可作为起点。过渡需要新旧 voice 暂时共存，**必须预留过渡预算**，否则 B_voices 用满时无法兑现平滑交叉。超预算时优先短淡出旧实例再启新，记录截断，不瞬间增加无界声部。

Generator 归还池时 Stop 并停止生产 PCM；音量降到 -100 dB、节点隐藏、离开 MaxDistance 都不能当作“C# DSP 已停止”的证据。短一次性 voice 按类型/空间形式复用，设置每车冷却和全局并发，拒绝重复微碰撞事件。池有高水位和闲置上限，不能因一次交通高峰永久保存几百个容量很大的 Generator 缓冲。

Loop 共享不可变 AudioStream，playback 独立；PCM/分析数据按车型引用计数并以 LRU 控制。内存粗算：`seconds * Fs * channels * bytesPerSample`；例如 48 kHz 单声道 16-bit PCM 约 96 kB/s，转为 float 为 192 kB/s，立体声再翻倍，另加引擎对象/缓冲/编码原件。缓存并不会消除每个 Ogg playback 的解码成本；是否预解码需实际对比。

AI 音频生命周期由 TrafficDirector 的 CarState/Retired/WorldEpoch 管理，在 `TickOnce()` 成功提交并 `SyncCars` 得到最终壳/渲染姿态后发布音频视图。现在没有公开车型/音频快照通知，P4 增加只读提交通知或专用抓取方法；不要为了获取私有 CarState 而让声音层反射私有字段。可复用 `World.Poses/Events`，但需在其有效窗口复制必要数据；Accel 从当前 VehicleStore 在主线程按稳定 ID 取或作为新音频视图字段。

AI 的声音 root 独立于模型高低 LOD，位置跟随同一最终插值/壳姿态，避免声源停留在 30 Hz 目标位置造成多普勒抖动。渲染根被池化、模型隐藏、壳不存在时，仍可使用轻量 voice root；不能缓存 slot 或把已回收视觉节点作为永久身份。

若启用 AI 内燃机声音代理，至少使用有状态的挡位选择/换挡驻留、轮半径/齿比约束，以及 `F_demand ≈ m*a + F_roll + F_aero + m*g*sin(grade)` 的需求负载估计，再经传动效率换算轴转矩；质量、坡度、变矩器滑差不可得时标记估计/假设（如平路）。这仍不是实际燃油/发动机仿真，尤其无法仅凭减速度区分摩擦制动、滑行和再生；不据此伪造混动启停/电机电流。代理只服务 LOD 声学，未来有真实遥测时以平滑交接替换。

### G.3 CPU 成本与后端取舍

有限正弦/滤波噪声合成约随 `Fs × activePartials/filters` 线性增长；多层循环约随活跃播放/解码数增长；Player3D 数量还增加空间混音、节点更新与声部管理。把 30 个谐波放进一个 Generator 可以减少节点/提交，但不会把 30 个振荡器的计算变成 1 个。将不同位置全部并为一个声源会牺牲空间信息，不能作为无代价优化。

优先序：禁用不可听生成 → LOD 减少声部/部分音 → 批量 PushBuffer/消除 GC → 共享资源和受限缓存 → 离线烘焙中距离声纹 → 固定 workers → 基准证明后采用 native DSP。降低采样率可以省 CPU，但必须重新带限；22.05 kHz 的合成无法保留 15 kHz 逆变器特征，不能一刀切降采样后声称音色不变。

| 后端 | 优点 | 局限/引入条件 |
|---|---|---|
| 原生采样 Player3D | 无托管逐样本计算，资源/空间播放简单 | 多层解码/节点仍有成本；状态变化粒度及音高跨度有限 |
| C# 主线程 Generator | 与当前技术栈一致，模型易测，最小工程复杂度 | 主线程卡顿可欠载，采样计算占帧预算；P0 首选 |
| C# workers + 主线程提交 | DSP 计算与仿真解耦，可保持纯 C# 实现 | 主线程提交仍受阻；取消/队列/调度复杂，需实测收益 |
| GDExtension AudioStream/AudioEffect | 原生音频回调、批处理/SIMD，可消除部分托管跨界与提交依赖 | C++ ABI/打包/4.8 beta 兼容、线程实时性要求更高；只迁移已稳定 DSP 内核 |
| 第三方完整中间件 | 有成熟制作/声部工具的可能收益 | 新运行时、许可、集成/发布成本；目前未证明 Godot 不足，不采用 |

### G.4 可重复性能与听觉基准

本节全部是**将来实施的基准计划**，不是本轮结果。

1. 建独立 VehicleAudioLab：固定输入轨迹，支持 solo engine/electric/gear/tire，精确控制 Fs、block、部分音数、播放器/编码格式和监听路径；区分 JIT/首解码的冷启动与稳态。
2. 参数矩阵：候选生成器 1/4/8…按预算逐步增加；谐波数 8/16/32…；PCM/Ogg；多层数量；44.1/48 kHz；block 256/512/1024；不同 BufferLength/targetQueued；开/关 DSP、空间、遮挡、总线 effects。数字是实验点，非承诺容量。
3. 集成场景：玩家驾驶 + 正常交通人口，再做近距密集、人为高人口、AI 穿行、相机高速移动与停靠/自由视角切换；记录真正可听车数/声部数，不能拿总车数当活跃生成器数。使用与交通政策一致的随机种子/路线。
4. 每组预热后记录至少数分钟，重复多轮并保存硬件、音频驱动/缓冲、设备采样率、引擎/SDK commit、Debug/Release、GC 设置、交通与区块设置。测冷启动、区块装配、shader/模型加载、缓存淘汰、主线程短暂停顿；有声实时跑，不用加速仿真代替。
5. 主线程 `Stopwatch` 分离 Capture/AcousticModel/Render/PushBuffer/Spatial；worker 分离等待与生成；用 .NET/OS profiler 观察 GC 与 native AudioServer 混音/解码线程。不要编造不存在的 AudioServer.GetCpuUsage API。
6. 指标：每段耗时 p50/p95/p99/max、每秒分配/GC pause、Skips 增量、target/actual queued、声音响应延迟、活跃/虚拟/抢占/截断 counts、峰值/RMS/削波样本、CPU 与内存；输出 CSV/JSON 与对应音频捕获。

预算讨论起点：最低目标机器上稳态主线程音频开销争取不超过帧预算的约 5–10%，固定 DSP workers 的 p99 生成时间显著小于其供给的音频时长（例如 <25–40%），并留混音/其他线程余量。总声音输入响应先以可配置、实测的约 100–150 ms 上限作原型讨论，P1 应根据实际驾驶感受收紧；这些值均须项目确定最低配置后签收，不是达到的性能或通用人体阈值。

最低质量门禁：预热后正常基准 `Skips` 增量为 0；稳定 profile 切换不产生 NaN/Inf/异常峰值；无热路径持续分配；资源/线程数回到稳定基线。刻意超过缓冲长度的停顿允许欠载，但应平滑恢复、统计故障并触发降级，而不是承诺任意停顿都无爆音。降低 LOD/密度后的场景必须与原来的物理/交通状态哈希一致，证明声音不干预仿真。

**无头测试的边界**：`--headless --fixed-fps 60` 适合契约、事件和动力学回归；dummy 输出/加速时间不代表真实声卡消费时钟，不能证明无欠载、低延迟、多普勒或听觉质量。音频性能与听感需真实输出驱动、实时时间与渲染场景，录制数据与系统 loopback 配合；本轮没有做这些测量。

## H. 音频素材与声纹制作规范

### H.1 录制计划和元数据

先取得车辆/录制许可并制定安静工况，避免人员靠近转动部件、热排气或行驶路径。建议设备能力而非指定采购型号：支持 24-bit、48 kHz 的录音机/音频接口，足够动态余量的麦克风与防风罩；电驱高频研究可考虑 96 kHz 原始录制，但最终运行采样率和可听带宽仍另行决定。手机可作初步参考，自动增益、降噪、风噪和有损转码会影响幅度标定。

推荐录点：发动机舱/进气/排气各一个可控近场点，电机/逆变器/减速器分别尽量隔离，车外前/后/侧固定距离 pass-by，驾驶员耳位、车厢前/中/后内部点。结构接触式传感器可用于识别模态，输出不直接当空气声播放；车内立体声用于空间/混响参考，定位部件尽量录单声道 dry 源。保留距离、方向、安装方式、舱门状态、录音增益，不能把多个距离录音各自归一化后直接比较响度。

| 目标 | 建议工况 | 同步记录 |
|---|---|---|
| 内燃机二维图 | 稳态怠速；多个 RPM × 空载/部分/高负载；升/降转；松油门/排气制动；起停 | 实测 RPM、转矩/负载来源、档位、温度/风扇、麦位；安全设施允许的试验工况 |
| 电机/VVVF | 缓慢加速、恒速变负载、再生、失能滑行、倒车、模式阈值往返 | 机械 RPM、可获得的电气频率/电流/torque、DriveEnabled；缺失字段明确未知 |
| 机械传动 | 驱动/反拖各挡、锁止/解锁、换挡、同车速不同负载 | 各轴速/挡位/转矩口径；尽可能隔离发动机掩蔽 |
| 气路/设备 | 建压、释放、驻车施放；压缩机完整加载/卸荷周期；单独风扇/HVAC/门/雨刷 | 压力/阀事件/设备实际状态/温度与时间轴 |
| 轮胎/环境 | 同车速多路面、干湿、稳态滚动与有限滑移、颠簸 | 路面/含水条件、车速、轮胎与载荷；风速/背景交通 |

原始录音与遥测用同一触发/时间参考；无同步接口时可录显示仪表的视频作时间对齐参考，并记录误差。OBD/CAN 等输入只在有授权及可用接口时使用；不能假设能够访问车辆内部控制算法。每段保留未处理原件、剪辑版本、处理链与软件版本，原件不被降噪结果覆盖。

### H.2 分析与参数提取

流程：原始信号检查 → 去直流/必要高通 → 谨慎去背景噪声 → 对齐遥测 → 时频/阶次分析 → 分解 tone/noise/transient → 拟合 Profile → 合成回放 → 对照测量与盲听 → 导出资产。

工具可用 Audacity 观察波形/谱图、做切片与交叉，Python 的 NumPy/SciPy 做可重复分析。STFT 可使用 `scipy.signal.ShortTimeFFT`，稳态 PSD 用 Welch，重采样用带抗混叠滤波的 resample_poly；实施时锁定工具版本。参见 [SciPy ShortTimeFFT](https://docs.scipy.org/doc/scipy/reference/generated/scipy.signal.ShortTimeFFT.html)、[SciPy Signal](https://docs.scipy.org/doc/scipy/reference/signal.html)、[Audacity Spectrogram](https://manual.audacityteam.org/man/spectrogram_view.html)。分析工具不是游戏运行依赖。

- 时间窗由任务决定：48 kHz 下 4096 点的频率栅格约 11.7 Hz、窗长约 85 ms，8192 点约 5.86 Hz/171 ms；模式瞬态用短窗、低频/怠速用长窗，多分辨率交叉。补零只细化频率采样，不凭空提高真实分辨率。
- 有转速时画 order map：`order = f / (RPM/60)`，分离跟转速斜线与固定 Hz 共振；加速时可按机械角重采样做阶次跟踪。无真实 RPM 的音频不能只靠一条谱线唯一确定 p、槽数和全部转速。
- 电驱先找近似旋转阶次，再找固定/分段载波族与侧带间隔，观察负载/再生时幅度变化和 mode jump；选择多个工况联合拟合，避免把齿轮啸叫、风扇叶频或视频音乐当逆变器声。
- 峰频轨迹拟合 a/b/k/l/m；幅度按 RPM/负载/模式生成平滑 LUT，结构峰用有限 Q 的共振拟合；非谐波部分保留带限 noise/residual，瞬态独立切片。参数同时记录来源与置信度。
- 只根据声学关系推导可观察特征，不能把“固定谱峰”直接命名为某型号 IGBT 控制算法。机械基础频率和电气频率在有些录音里不可辨识，保留多个候选模型并用新工况验证。
- 公开视频优先用固定机位/已知行驶方向/无音乐片段；移动拍摄的 Doppler、自动增益和平台编码会污染频率/响度。缺少校准时只拟合相对谱形/轨迹，不能声称绝对 SPL、真实电流或 PWM 源码已还原。

有条件时比较同一车辆不同麦位，识别空气声与结构传播；录音有风扇/路噪串入时，不把串音作为电机固定谐波存进所有工况。离线源分离/降噪可辅助分析，但应回听金属伪影并保留原件，不能认为模型输出就是无误的独立部件录音。

### H.3 切片、循环、响度与格式

循环制作顺序：选 RPM/负载稳定段 → 对齐完整燃烧/旋转周期 → 比较首尾电平、斜率与谱包络 → 重叠交叉 → 多次连续播放及极限 pitch 回听。零交叉本身不保证首尾导数/音色一致，也不消除低频相位跳变；短循环会显露重复纹理，应保存多变体或更长的非周期残差。相邻发动机层的周期标记尽量一致，避免 crossfade 时拍频/梳状滤波。

仅以归零淡出再淡入拼循环会产生周期性抽吸；推荐保留连续周期、用相位对齐或针对不相关残差的交叠窗。颗粒合成使用满足 overlap-add 条件的窗口/归一化，检查变化粒度时增益是否恒定。正弦、齿轮和 VVVF 合成不重置相位；所有启停/模式/LOD 都使用包络。

原始母带保留 24-bit PCM WAV，运行短循环/瞬态优先 16-bit PCM WAV、单声道定位源；最终采样率通常 48 kHz，但按资产可听带宽/设备测试决定。长车内 ambience/残差可用 Ogg Vorbis，品质与解码数量实测后确定；MP3 不是精密循环首选，编码延迟/填充需验证。FLAC 可作离线归档，不假定 Godot 本项目已经支持直接导入 FLAC。

loop start/end 一律写**解码后的采样帧索引**和原采样率，不写模糊毫秒；Ogg 时间/loop offset 与 WAV loop 帧口径需在加载器统一，重采样后换算索引。不要对每个 loop 各自拉到相同峰值而丢失工况相对响度；sidecar 保留 reference RMS/LUFS、peak、标定增益、测量位置、相关性/相位标记。引擎输出 dBFS 与真实 dB SPL 是不同体系，无声学标定不声称 0 dBFS 对应某车外声压。

### H.4 目录、命名与来源清单

下列是拟议结构，目录名与旧 `/sound/vehicle/...` 素材通过 manifest 引用共存；不移动用户 base：

```text
audio_authoring/                         离线工作区，原件按许可决定是否入库
  <vehicleId>/raw/processed/analysis/
  <vehicleId>/VehicleAudioProfile.tres    作者界面，非运行时绕过 VFS 的入口

VFS 数据包根/
  audio/vehicles/<profileId>/
    profile.json
    samples/
      vehid__engine__ext_rear__rpm1200__load070__drive__loop01.wav
      vehid__gear__ext_axle__rpm1800__load040__coast__loop01.wav
      vehid__brake__ext_front__release__oneshot01.wav
      vehid__door__int_front__close__oneshot01.wav
    metadata/<sampleId>.json
    analysis/motor_orders.csv
    analysis/inverter_modes.json
    LICENSES.md
  audio/shared/<surface-or-device>/...
```

metadata 至少记录：sampleId、来源哈希、录制/授权主体、源 URL/许可证明、录制日期与车型版本、组件/位置/距离、采样率/声道/帧数、RPM/负载及其来源、循环点、处理链、响度/peak、置信度、允许的修改/商业使用/分发条件与署名。Profile 的 generic/estimated/fitted 级别与资产状态分别保存；重合成模型同样记录数据来源，不能因输出变成参数就删除来源记录。

原游戏/mod 资产保持用户提供，不因本机可读就复制提交或随项目再分发。公开视频“可观看”不等于可截取、修改和随游戏发布；项目分发使用明确许可/自录授权素材，未知许可仅登记引用与待确认状态，不纳入发布包。CC 素材按实际版本逐项确认署名、改编及商业条件，不能把 NC/ND 等限制忽略；相关核对入口见 [Creative Commons 官方 FAQ](https://creativecommons.org/faq/)。这是一套项目资产准入流程，不替代具体权利审查。

### H.5 缺少厂商资料时的可行还原路线

1. 收集合法可用录音、有限铭牌参数（功率/极对数/传动比等）和明确的运行片段；来源/不确定性先登记。
2. 用已知 RPM/速度/齿比约束辨认转频；没有轮胎有效半径或锁定关系时，车速反推也标 Estimated，不把它当测量。
3. 从多次加速/再生中提取可重复频率轨迹、模式切换区、宽带比例与固定共振；只建立这些声学特征。
4. 用低维 generic 模型先匹配“轨迹/音色随工况的变化”，再逐步拟合车型参数；无法辨识的内部控制策略保留 Unknown，不补故事。
5. 与未参与拟合的录音工况对照，再做同响度盲听；输出 fitted Profile、谱图、误差与局限，而不是“百分百复刻”结论。

## I. 分阶段实施计划与验收

依赖关系：`P0 契约/播放 → P1 声源完善 → P2 有权威状态的混动与设备 → P3 车型/空间标定 → P4 规模化收尾`。**基本全局声部上限、生命周期和性能统计从 P0 就做**，P4 是精细化与基准收尾，不是等全功能堆完才开始限制成本。电驱/混动/启停/设备的动力实现是独立前置工作，不算声音模块已经实现。

### P0：可用的柴油车辆声音闭环

开发任务与模块：

- 实现纯数据契约、PlayerVehicleAudioSource、步末只读发布、事件初始基准；音频开关不影响物理。
- 实现 AudioWorld 简版、VehicleAudioController、VFS JSON Profile/样本加载与共享缓存、基本 buses/voice 上限/释放。
- 先用有权使用的少量 idle/低高 RPM loop 跟随真实 Engine.Rpm 与燃烧负载，门/喇叭走权威状态。旧声组已实现适配（`sdata_ext` → `sound_group_data` → 四层 profile，见 [`vehicle-audio-p0.md`](vehicle-audio-p0.md) §10）；仍保留 VFS JSON profile 作为手动/调试来源。
- 做一个最小 C# Generator 单音/有限阶次后端，用实际 SDK 确认 PushBuffer、水位/Skips/暂停/销毁；生成器探针不是虚构电驱实车。
- 提供独奏/音量/来源标签/缓冲水位调试面板与声音全禁用模式。

依赖：当前物理遥测已经足够，需一套许可明确的最小素材；可先使用 generic 自制音和本地用户数据预听，两类来源明确区分。

交付：一辆现有 SII 柴油巴士可怠速、加速、空挡拉转、自动换挡、松油门、开关门、按住/释放喇叭并听到对应声音；没有声源时优雅降级；文档所述 API/缓冲通过运行探针验证。

验收：空挡原地升 RPM 会变调，车辆下坡增速而发动机状态不变时不盲目跟车速升调；怠速零踏板仍有声；门联锁拒绝不播开门；按键/自动换挡只产生对应一次转换；销毁/重生无悬挂 voice，缺素材不崩溃；稳态有声运行记录 Skips 和延迟并达到约定门禁。现有 VehicleDynamicsTest/VehicleSystemsTest 复跑作为物理行为保持的门禁，**实施后再记录结果**。

### P1：内燃机、电驱、传动与路噪

开发任务与模块：RPM/Load 完整 blend grid；进排气/反拖/排气制动；MechanicalAudioModel 的齿轮/变矩器/轮胎/风噪；必要时公开已计算的传动轴速/传递扭矩；SurfaceId 未接通前明确 Unknown；E 节 PMSM/IM/VVVF bank、抗混叠和牵引/再生幅度面。

依赖：P0；更完整素材与侧带参数。电驱 DSP 先用可回放 Fixture 验证，实车电驱验收另依赖动力层 ElectricMachine provider，不能用 fixture 冒充实车结果。

交付：柴油动力与传动、轮胎独立可听；generic 电驱预听与输出 WAV/谱图；可选择适配真实电驱数据。纯模型单测/回放工具仍为 net10.0，优先复用现有无头测试风格，必要时新增轻量音频测试工具，不引入旧目标框架。

验收：转速不变提高负载改变谱/层；反拖不增加错误燃烧层；锁轮车仍有滑擦声，低速无滑移率尖叫；变矩器锁止声跟实际 Lockup；恒速牵引→再生谱幅变化正确；频率轨迹、模式交叉、频带裁剪无 NaN/明显折返谱线与尖峰；与关声音时物理遥测一致。抗混叠自动分析与听测均保留样本，阈值由基准信号定义。

### P2：混动、气制动与辅助设备

开发任务与模块：组件图/多机器混音；引擎生命周期、实际混动能流接口；制动气路阀事件/摩擦与再生分配；设备 provider、空压机 hysteresis/Loaded 与干燥器事件；风扇/HVAC/泵/门/雨刷/报警/AVAS。声音侧使用通用 EquipmentAudioModel，物理侧补状态各自独立评审和测试。

依赖：P1；**EMS、电池/电驱、发动机启停、设备控制器需真实实现或显式 Fixture**。在这些前置完成前，只可交付相应预听与接口测试，不把 P2 全功能标完成。气路控制从旧固定补气迁移时保持既有制动回归，不能只为声音改变制动力学却无验收。

交付：串联/并联/功率分流输入回放，已有真实 provider 的车型进行游戏内接线；制动/门/设备按实际状态发声；无 provider 功能静音并显示缺失原因。

验收：串联停车充电仍有发动机与发电机；纯电行驶发动机保持停止；并联换挡补扭时电机可继续；SOC 导致的声音变化只在 EMS 真切换后发生；储气压力越过 cut-in/out 只在设备状态转换时启停，无固定计时随机启动；压气供给不叠加；摩擦/再生不能双重计算制动能量；机型差异缺状态不臆造。

### P3：空间声学与车型声纹

开发任务与模块：ListenerContext 完整接入驾驶/乘客/外部/自由/停靠视角；门窗传递与有限遮挡/混响；内外录音分路；录音分析/阶次拟合/声纹参数导入；可选一款发动机颗粒化验证，不作为所有车型依赖。

依赖：P1/P2 的稳定契约与录音资产；乘客/窗户/环境区尚需对应功能提供者。

交付：至少一款有证据的内燃机 fitted Profile、一款有证据的电驱 fitted Profile，以及它们的录音来源/谱图/拟合局限；不同舱位和门开闭有连续听觉差异。

验收：前后挂点与声像一致；自由相机和 Route 停靠相机不遗留旧听者；AI 通过时 Doppler 只计算一次，传送无假高速扫频；自车隔声不会滤掉整个外部总线中的某一辆无关车；同逻辑内外 stem 无重复增益/明显梳状变化；素材循环/模式/视角切换通过频谱和盲听复核。AVAS 仅作为模拟设计，此阶段不宣称满足任一地区实车认证要求。

### P4：AI 规模化、声音 LOD 和性能定型

开发任务与模块：TrafficVehicleAudioSource 的稳定 ID/epoch/最终姿态接入；显式标记的 AI 动力声音代理；全局优先级、虚拟化、过渡预留、缓存/LRU/对象池；固定 DSP workers 仅在需要时实现；完成 G.4 矩阵，必要时作 native 小范围对照。

依赖：P0 已有基本预算，P1/P2 模型可裁减，P3 识别度与传递配置可烘焙。

交付：针对最低目标硬件的音频预算/LOD 配置与可重复报告，报告总交通数、可听车数、声部/Generator/部分音数及全部成本；native 与 C# 选择有数据支持。

验收：正常目标场景稳态欠载为零；瞬态/LOD 竞争受上限控制且交叉无明显断声；高负载依既定次序降级；世界重建/slot swap/事故接管/区块回收无串车或幽灵声；多次场景切换后缓存、线程、voice 数无增长趋势；有/无声音时交通状态哈希及动力学回归一致。没有最低目标硬件测量就不发布“支持上千辆完整合成”的结论。

### 各阶段共同测试边界

| 层 | 必要验证 | 能证明什么/不能证明什么 |
|---|---|---|
| 纯 C# 契约/DSP | 单位/有效性、恒转速频率、转矩方向、模式迟滞、相位跨块、滤波稳定、队列所有权、固定种子回放 | 数值正确；不能证明音色像实车 |
| Godot headless 逻辑 | 接口时序、门联锁/事件、销毁/重生/epoch、AI ID、音频开关对物理无影响 | 状态一致；不能证明真实驱动延迟/无爆音 |
| 有声 Godot 集成 | 稳态/卡顿水位、Skips、总线峰值、相机/Doppler/遮挡、缓存与池 | 此硬件/配置下实际行为；不能外推其他设备容量 |
| 离线音频/盲听 | 频谱、循环点、切换瞬态、响度一致、同工况声纹对照 | 声学/感知质量；不能倒推厂商私有控制算法 |

## J. 风险、权衡与待验证决策

### J.1 主要风险登记

| 风险 | 影响 | 推荐控制与验证 |
|---|---|---|
| 看字段名称就认定状态存在 | MotorTorque 被当电机扭矩、sound unit 被当已解析，架构建立在假前提上 | 维持 A 节证据表；每功能声明输入能力/来源/缺失策略 |
| 物理负载与声学负载混淆 | 下坡/空挡/怠速声音错误，混动整体随速度变调 | Engine 用 Drive+Governor，机械层用净功流；多机器独立，写场景回放验收 |
| 空压机音效自己做控制 | 两套气压规则、不一致启停、错误制动力 | 物理/设备单一权威；迁移旧补气只做一次，回归先行 |
| 4.8 beta API/行为变动 | 绑定/原生 ABI、运行时加载、生成缓冲策略变化 | 锁版本，本机绑定+运行探针；本轮仅确认绑定，native 扩展推迟 |
| 主线程加载导致 Generator 欠载 | 卡顿、断声、增大 buffer 后驾驶延迟过高 | 控水位、LOD/预算、预加载；workers 解决计算，native 才可能解决提交依赖 |
| 无抗混叠 PWM/非线性处理 | 刺耳折返音与高转速异常扫频 | 不直接播开关波；分量带限，必要时过采样并用谱检测 |
| 全部循环 PitchScale | 共振随音高乱跑、负载缺失、AI 同质化 | 有限 pitch 区间/二维 grid；电驱和齿轮合成；工况素材补齐 |
| 多 loop/模式相位与总响度 | 拍频、梳状滤波、交叉鼓包、爆音 | 周期标记、相关性交叉、连续相位/包络；不要每帧 seek/clear |
| 使用共享 bus 做单车滤波 | 一辆车遮挡影响全部同类 | 世界公共路径留 bus，逐源状态留 controller/DSP，固定少量专用路径 |
| AI 动力学不足却要求“真实” | 假 RPM/混动/设备行为 | 代理显式 Estimated、低细节回退；需要更真实时由 AI 仿真提供最小动力遥测，非声音暗改 |
| 池化/世界重建身份混乱 | 旧声音跟新车、ghost horn、资源泄漏 | 来源域+WorldEpoch+Id+Generation、生命周期通知、取消/清状态与长期切场景测试 |
| 录音来源/观测不足 | 车型辨识度不足、伪造厂商控制或分发问题 | generic/fitted 标签、保留证据/许可、未观测参数 Unknown，不作绝对还原承诺 |
| 空间与单位符号错误 | 排气口/门声左右反、负转矩判断错误 | 玩家/AI basis 单独适配、FsVec 边界、P=Tω 与倒车回归 |
| 音频性能报告口径不一致 | 把 headless/静音或总交通数当真实可听容量 | 记录实时输出、活跃声部、Fs/block/编码与硬件，分冷暖、p99 与最坏情况 |

### J.2 当前推荐最终选型

| 决策 | 选择 | 理由/重审条件 |
|---|---|---|
| 动力绑定 | 步末只读适配器 + 有效性/来源标签 + 有序事件 | 最小侵入现有求解器，未来多机器不需复制声音框架 |
| 内燃机主声 | RPM/Load 分层采样，有限阶次补充 | 原车纹理好、风险可控；P3 再评估颗粒化是否有可听收益 |
| 电机/VVVF | C# 带限阶次/侧带 bank + 共振 + 录音残差 | 可连续且可辨识，参数规模可控；不做完整 PWM 电磁仿真 |
| 机械/设备 | 齿轮阶次混合，门/阀/开关真实采样与状态包络 | 支持电驱暴露齿轮声与设备独立启停，避免随机声音脚本 |
| 播放 | Godot Player3D + Generator + 固定共享 buses | 当前 SDK 足够做首版；不预先引入中间件 |
| 配置/素材 | Godot Resource 作者界面，导出 VFS JSON/manifest；运行时 VFS buffer loader | 保留 mod/ZIP 与项目约束；不绕过 GamePaths.Vfs |
| DSP 线程 | P0 主线程少量生成，性能需要时固定 workers | 先测控制延迟/跨界成本；native 作为有证据的后续后端 |
| AI | 真实交通状态 + 可选显式声音代理 + 独立 LOD/预算 | 与现有 SoA/池化/事故壳架构兼容，音频容量不绑定全交通数量 |
| 空间 | 3D 位置主源、明确 listener 占用、少量内外传递/结构层 | 不声称自动车厢声场/射线声传播；P3 再标定 |

### J.3 开工前和原型中必须关闭的不确定项

1. 用锁定 4.8 beta1 有声探针确认生成器初始容量、Span PushBuffer 分配、Play 后 playback 就绪时序、Doppler/Pitch 对消费速度、场景 pause/回收后的状态；本机 XML 不能替代这些测试。
2. 审计本机旧 Ogg 的解码/循环/时长/响度、SII includes/unit 引用与频率参数语义；不需要为本设计逆向原版 exe。若未来确需原版行为取证，按项目 REA CLI 流程，事实入 docs、原始证据留 recon。
3. 选定最低目标 CPU/声卡驱动/输出延迟，明确主线程/DSP/解码/内存与响应预算；在此之前播放器数和 AI 上限保持可调。
4. 确定电驱/混动/启停/空压机等权威状态的独立实现责任，已完成与 Fixture 分开验收；声音方案不自动承诺这些物理功能已排期。
5. 确定第一款有授权的柴油素材与 generic 电驱预听参数，建立来源清单；无法取得车型录音时先接受 generic 音色，避免为未知 OEM 算法投入不可验证工作。

### J.4 下一阶段最应该实施的任务

**先做 P0 的“现有柴油车状态到声音”的完整小闭环**：PlayerVehicleAudioSource 的步末快照、VFS Profile/少量 loop、VehicleAudioController、基础混音与全局 voice 上限，再用一个 Generator 探针核对缓冲/延迟。它能同时验证时序、资源、播放和生命周期，并立即改善当前可驾驶车辆。

之后推进 P1 的电机/VVVF Fixture 合成实验；只有状态 provider 接通才挂到实车。不要以实现所有混动动力学、重写车辆系统或先引入原生音频框架作为 P0 的开工条件。

未来实际会触及的现有模块限于：`VehicleController` 的只读步末发布；`VehicleLoader/VehiclePresetBuilder` 的可选音频装配/映射；必要的 `Powertrain` 局部遥测公开；`VehicleMultiViewCamera` 和其他相机的 listener 通知；`TrafficDirector` 生命周期/最终快照接入；P2 `BrakeController` 所属设备状态；P1/P3 道路碰撞材质登记。主体新增于纯音频目录，**本轮这些模块均未修改**。

## 资料与核对记录

仓库证据见 A 节逐项链接，Godot 绑定证据为 F.1 指定的本机 SDK XML。外部资料在正文相关结论旁直接链接，核对日期均为 2026-10-25；网页版本未锁定的行为须在当前 SDK 实测后采用。

本轮已完成：代码/场景/配置阅读；受控音频文件与播放调用搜索；VFS 只读素材计数及少量 SII 关键字段抽查；SDK 音频成员与官方行为边界核对；形成本文。未完成且不冒称完成：音频解码/试听、车辆声音实现、电驱/设备仿真实现、声卡运行测试、CPU/车辆数量基准及真实声纹拟合。
