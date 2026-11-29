# 车辆物理与控制 — 开发者指南

> 面向人类开发者与其他 AI 智能体的快速上手文档。  
> 技术栈：**Godot 4.x + Jolt + C#**。设计参考 **NWH Vehicle Physics 2 / WheelController3D** 的逻辑轮方案。
> **2026-10-20 起驾驶层已升级为"真实模拟优先"**：输入抽象、载荷敏感轮胎、液力变矩器、气压制动 + ABS/ASR、
> 多挡缓速器、车门/雨刮/灯光状态机与仪表 HUD，详见 [driving-simulation.md](driving-simulation.md)。
> 本文档侧重物理层的坐标、悬架与轮胎实现。

---

## 1. 设计概览

本系统为重型商用车（6×4 牵引车、三轴半挂、城市巴士等）提供**自定义刚体 + 逻辑轮**物理，而非 Godot 内置 `VehicleBody3D`。

| 原则 | 说明 |
|------|------|
| 单刚体 | 整车只有一个 `RigidBody3D`（`VehicleController`），轮胎不参与独立刚体仿真 |
| 逻辑轮 | 每轮用射线/球体扫掠检测地面，在接触点施加悬架力与 Pacejka 摩擦 |
| 数据驱动 | 几何与调校集中在 `VehiclePreset` / `AxlePreset` / `WheelPreset` 等 Resource |
| 可桥接 SII | `VehiclePhysicsBridge` 从原版 `driveable_vehicle_data` 覆盖字段（含单位标定，见 driving-simulation.md §5.4） |
| 输入可换 | `IVehicleInputSource`（键盘/手柄/脚本/方向盘预留），`VehicleCommandState` 承载车门/灯光/雨刮等离散命令 |
| 驾驶辅助 | 空气制动压力模型、逐轮 ABS、ASR、多挡缓速器、排气制动（`DrivingAidsPreset` 可逐项关闭） |

**命名空间**：`BusDriver.Vehicle`（物理与控制）、`BusDriver.Core.fs.units`（SII 数据类型）。

---

## 2. 坐标与局部系约定

所有车辆相关局部坐标统一为：

| 轴 | 方向 |
|----|------|
| **+Z** | 车头前方 |
| **-X** | 右侧（物理/视觉右） |
| **+X** | 左侧（代码历史把 +X 命名为 "right"，见下注） |
| **+Y** | 向上 |

- 车轴位置：`AxlePreset.PositionZ`（相对车身原点，米）
- 悬架 mount 高度：`AxlePreset.MountHeight`
- 轮距：`AxlePreset.TrackWidth`（左右轮中心间距）
- 质心：`VehiclePreset.CenterOfMass`（相对车身原点偏移，**非世界坐标**）

**转向符号**：语义层 `SteerAngle > 0` 表示向右转（Ackermann/ESC/遥测都按这个语义书写）。实现上
`WheelController.GetSteeredBasis` 与轮视觉 `UpdateVisual` 用 **`-SteerAngle`** 绕 +Y 构造旋转：Godot
右手系里 +Y 正旋转把车头 +Z 转向 +X（视觉左侧），所以正 `SteerAngle` 必须取负角才是右转。2026-10-20
曾按“+Z 前向系正转=右转”改为直接使用正值，实测键盘按 A 却右转；2026-10-21 改回取负，动力学 T4
（steer=0.4）复跑 yaw −0.355 rad/s 确认右转。

> **坐标命名注意**：代码里 `+X` 沿用历史命名称“右”（`_L` 轮在 -X、`_R` 轮在 +X），但在 Godot 右手系中
> 车头朝 +Z、上为 +Y 时，视觉上的物理右侧是 **-X**（前 × 上 = -X；模型 `animated_model` 的车门也在 -X 侧）。
> 因此不要用“+X=右”去推导旋转方向，转向实现以本节为准。

**视觉轮顺序**：先 roll（绕 X），再 steer（绕 Y），即 `steer * roll`（与 NWH 一致）。

---

## 3. 目录结构

```
src/vehicle/
├── VehiclePhysicsBridge.cs          # SII → VehiclePreset 桥接
├── VehiclePresetBuilder.cs          # 代码预设 + SII 覆盖（单位标定、质量/悬架缩放）
├── VehicleLoader.cs                 # SII 整车加载（PMG 视觉 + PMC 碰撞 + preset + 音频挂载）
├── VehicleCenterOfMassEstimator.cs  # 由视觉 AABB / 轮位估算质心（AutoCenterOfMass）
├── VehicleLights.cs                 # 灯光节点（大灯/尾灯/转向灯/倒车灯）
├── VehicleCoordinateFix.cs / AxleGeometry.cs / VehicleLoadLog.cs
├── TransmissionCatalogLoader.cs     # VFS 读 config/transmission/catalog.json
├── PowertrainProfileCatalogLoader.cs# VFS 读 config/powertrain/profiles.json + drive_programs
├── input/                           # 输入抽象与离散命令
│   ├── IVehicleInputSource.cs
│   ├── GodotVehicleInputSource.cs   # 键盘 + 手柄（模拟转向/扳机）
│   ├── ScriptedInputSource.cs       # 无头测试/回放/自动驾驶
│   ├── WheelInputSource.cs          # 方向盘/FFB 预留
│   └── VehicleCommandState.cs       # 车门/灯光/雨刮/缓速器/驻车命令
├── systems/                         # 车辆功能状态机
│   ├── VehicleDoorSystem.cs         # Closed/Opening/Open/Closing + 联锁 + PMA
│   ├── WiperSystem.cs               # Off/Intermittent/Slow/Fast
│   ├── VehicleLightSystem.cs        # 大灯/转向灯/双闪/刹车灯/倒车灯
│   └── dev/VehicleSystemsTestScene.cs
├── ui/                              # 仪表
│   ├── VehicleDashboardData.cs
│   ├── VehicleDashboardHud.cs
│   └── TransmissionDisplay.cs       # 物理变速 → 驾驶显示（D/N/R 契约）
├── camera/                          # 多视角相机 + 后视镜
│   ├── VehicleMultiViewCamera.cs
│   ├── VehicleMirrorRig.cs          # M2-23 后视镜：两块 SubViewport → ghud PIP（成本阶梯）
│   ├── VehicleCameraProfile.cs / VehicleCameraBounds.cs
│   └── dev/MirrorPerfProbe.cs       # BUSDRIVER_MIRROR_PERF=1 帧时 A/B
├── audio/                           # 车辆声音（P0 引擎/电机）
│   ├── VehicleAudioController.cs / PlayerVehicleAudioSource.cs
│   ├── SiiVehicleSoundProfileBuilder.cs
│   └── dev/VehicleAudioTestScene.cs
├── catalog/                         # 车辆目录 / 换车与动力解析
│   ├── VehicleCatalogService.cs
│   └── VehicleConfigResolver.cs
└── physics/
    ├── VehicleController.cs         # 根节点：RigidBody3D + 主循环 + 遥测
    ├── VehicleAxle.cs               # 运行时轴组（左右轮 + 防倾杆）
    ├── VehicleInputState.cs         # 归一化驾驶输入
    ├── VehiclePresetFactory.cs      # 代码内置默认预设（6×4 / 半挂 / 城市巴士 / 纯电 / 混动）
    ├── VehicleSpawnHelper.cs        # 静平衡生成高度
    ├── config/                      # Export Resource 预设
    │   ├── VehiclePreset.cs         # 整车（含 TireModel/BrakeSystem/DrivingAids/Electrified 引用）
    │   ├── AxlePreset.cs / WheelPreset.cs
    │   ├── EnginePreset.cs / TransmissionPreset.cs / FrictionPreset.cs
    │   ├── TireModelPreset.cs       # 载荷敏感/松弛长度/滚动阻力
    │   ├── BrakeSystemPreset.cs     # 气压制动系统
    │   ├── DrivingAidsPreset.cs     # ABS/ASR/ESC/缓速器/排气制动开关与参数
    │   └── ElectrifiedPowertrainPreset.cs / HybridPowertrainPreset.cs
    ├── wheel/                       # 单轮物理
    │   ├── WheelController.cs       # 核心：检测 / 悬架 / 轮胎（载荷敏感+松弛）/ 反作用扭矩
    │   ├── AdaptiveGroundDetection.cs / IGroundDetection.cs
    │   ├── Spring.cs / Damper.cs
    │   └── WheelHit.cs / WheelFrictionState.cs
    ├── steering/SteeringController.cs + SteeringInputMode.cs
    ├── brakes/BrakeController.cs    # bar 级气压模型 + 载荷感知分配 + 驻车弹簧
    ├── powertrain/                  # 驱动力分配（legacy 链 + 电动化）
    │   ├── Powertrain.cs / EngineComponent.cs / TorqueConverterComponent.cs   # legacy 回退链
    │   ├── TransmissionComponent.cs / ClutchComponent.cs                      # legacy 回退链
    │   ├── DifferentialComponent.cs / WheelComponent.cs / PowertrainComponent.cs
    │   └── ElectricPowertrain.cs / HybridPowertrain.cs                        # 纯电 / 并联混动
    ├── aids/                        # 电子辅助
    │   ├── VehicleDrivingSystems.cs # ABS/ASR/ESC/缓速器/停车制动
    │   └── DriverAidState.cs
    ├── trailer/
    │   ├── TrailerModule.cs         # 挂车 kingpin 标记
    │   └── TrailerHitchModule.cs    # 第五轮 + Generic6DOFJoint3D
    └── dev/                         # 调试场景与无头回归
        ├── WheelPhysicsTestScene.cs / TractorTrailerTestScene.cs
        ├── VehicleTestWorld.cs / VehicleDebugHud.cs / ChaseCamera.cs
        ├── VehicleDynamicsTestScene.cs   # T1–T14 无头动力学验收
        ├── VehicleTelemetry.cs           # 逐帧遥测/JSON/CSV
        ├── MapDriveTestScene.cs / VehicleLoadTestScene.cs
        ├── VehicleLowSpeedProbeScene.cs / VehicleRenderProbeScene.cs
        ├── TransmissionTestScene.cs / ElectrifiedPowertrainTestScene.cs
        └── VvvfProgramTestScene.cs
```

> 变速核心（AT/AMT/DCT/CVT/单速、C0/同步器/能量账本）在引擎无关层 `src/core/vehicle/transmission/`；
> 电动化模型（电池/电机/充电/热管理/VVVF 牵引程序）在 `src/core/vehicle/powertrain/`；数据在
> `config/transmission/catalog.json`、`config/powertrain/profiles.json`、`config/vehicle/driveable/*.sii`。

```text

scenes/dev/
├── WheelPhysicsTest.tscn            # 单节 6×4 测试 + 仪表 HUD + 追逐相机
├── TractorTrailerTest.tscn          # 牵引车 + 半挂
├── VehicleLoadTest.tscn             # SII 车辆 + 平坦测试场（LOAD_TEST_SELFTEST / stall）
├── VehicleLowSpeedProbe.tscn        # 低速转向/轮胎/制动人工探针（P1–P12）
├── VehicleRenderProbe.tscn          # 车辆渲染探针（截图用）
├── VehicleAudioTest.tscn            # 车辆声音无头回归（A1–A5）
├── TransmissionTest.tscn            # 物理变速无头验收（T1–T11）
├── ElectrifiedPowertrainTest.tscn   # 纯电/混动无头回归（E1–E14 / H1–H6）
├── VvvfProgramTest.tscn             # VVVF 牵引程序自检（TP1–TP7）
├── MapDriveTest.tscn                # bus1 默认流式（512/768 m）+ SII 巴士 + 仪表 HUD；BUSDRIVER_MAP_LOAD_ALL=1 才全图
├── VehicleDynamicsTest.tscn         # 无头动力学回归（T1–T14）
└── VehicleSystemsTest.tscn          # 无头车辆功能回归（默认 89 项；设 BUSDRIVER_DOOR_ANIM_SII 追加 S6 14 项 → 103）
```

---

## 4. 架构与每帧流程

```mermaid
flowchart TB
    subgraph input [输入]
        SRC[IVehicleInputSource.Poll]
        VI[VehicleInputState]
        CMD[VehicleCommandState]
    end

    subgraph vc [VehicleController._PhysicsProcess]
        R[轮询输入 + 车门联锁]
        S[SteeringController.Update]
        P[Powertrain.Update → MotorTorque]
        B[BrakeController.Update → BrakeTorque]
        A[VehicleDrivingSystems.Update<br/>ABS/ASR/ESC/缓速器]
        W[WheelController.Step × N]
        AR[VehicleAxle.ApplyAntiRollBar]
        D[ApplyAeroDrag + 重量转移]
        SY[车门/雨刮/灯光状态机 + 遥测]
    end

    SRC --> VI --> R --> S --> P --> B --> A --> W --> AR --> D --> SY
    SRC --> CMD --> A
    W --> RB[(RigidBody3D 力/力矩)]
```

### 4.1 `VehicleController` 主循环（`_PhysicsProcess`）

1. **读输入**（`ReadPlayerInput == true` 时）：`InputSource.Poll(Input, Commands, dt)`；无 InputSource 时回退旧 `ReadInput()`
2. **车门联锁**：`Doors.IsOpenOrMoving` 时油门清零（开门不能起步）
3. **转向**：`SteeringController` 写各轮 `SteerAngle`（Ackermann、速度敏感、速率限制）
4. **清零** 所有轮 `MotorTorque`，再跑 **Powertrain**（发动机/变矩器/换挡）分配驱动扭矩
5. **制动**：`BrakeController`（气压模型、比例阀、驻车弹簧）写各轮 `BrakeTorque`
6. **驾驶辅助**：`VehicleDrivingSystems` 逐轮 ABS 调压、ASR 扭矩削减、缓速器/停车制动
7. **全离地时**强制 `MotorTorque = 0`（防止空中空转落地冲击）
8. **每轮** `WheelController.Step(...)`：接地 → 悬架 → 轮胎（载荷敏感/松弛/滚动阻力）→ 反作用扭矩
9. **防倾杆**：各 `VehicleAxle.ApplyAntiRollBar`（压缩侧受力向上）
10. **空气阻力**：`ApplyAeroDrag`；**纵向重量转移俯仰**：`ApplyWeightTransferPitch`
11. 汇总 `_combinedLoad`、`_groundedWheelCount`（供下一帧使用）
12. **车辆功能层**：车门/雨刮/灯光状态机；**遥测**：`SpeedKmh/YawRate/LatAccel/Roll/Pitch`
13. 消费边沿输入：`ShiftUp/Down`、`Commands.ClearEdges()`

> **电动化车辆**（`Preset.Electrified` 非空）在上述柴油流程上多三步钩子：`Electric/Hybrid.BeginStep`
> （HV/附件/温度 + 驱动/回收提案，在建压与摩擦制动之前）→ `BlendServiceBrakes`（摩擦制动与回收融合，
> 在驾驶辅助之前）→ `CommitStep`（轮步进之后结算能量账本），见 `VehicleController.cs:640-641,658-659,678-679`。

### 4.2 `WheelController.Step` 内部

1. `FindHitPoint` — `AdaptiveGroundDetection.WheelCast`
2. `UpdateSpringAndDamper` — 弹簧长度、smoothstep 力曲线、阻尼；**力施加在接触点** `_hit.Point`
3. `UpdateHitVariables` — 接触点速度、纵向/横向方向
4. `UpdateFriction` — 载荷敏感 μ、松弛后的 Pacejka 纵向/横向、低速黏着钳制、静摩擦锚点、摩擦圆、滚动阻力
5. `ApplyChassisTorque` — 轮角加速度反作用扭矩（接地 + 上限 2500 Nm）
6. `UpdateVisual` — 子节点 Visual 的 roll + steer

### 4.3 低速轮胎行为（2026-10-29 修复）

低速（0–5 km/h）曾经几乎没有转向能力，并伴随“刹停后向弯外滑”。根因与修法：

| 缺陷 | 旧行为 | 现值 |
|------|--------|------|
| 侧偏角分母 | 复用纵向滑移率下限 `Clamp(1.5·dt/0.005,1.5,10)`，60 Hz 下 = **5 m/s**；45° 舵角在 0.2 m/s 时被压成 ~1.6°，前轮横向力只有 ~1 kN（满载 26 kN 的 4%） | 侧偏角独立用 `max(|v_forward|, 0.25 m/s)`；低速由 `sideForceClamp` 提供“本步消除侧滑”的黏着约束，起步即能按转向几何转向（T10） |
| 摩擦圆方向 | 只用滑移率/侧偏角归一化值算方向，且 `absForwardSpeed>2` 以下关闭；大舵角制动时纵向力沿轮平面产生巨大弯外分量 | 方向取真实接触斑滑移速度、低速也生效；大舵角锁死轮近似沿速度反方向摩擦（T11） |
| Ackermann 内外轮 | 按节点名分配；代码预设 `_L` 在 -X（物理右），内轮角落到了外轮 | 按轮座 X 分配（+X=物理左），两种装载路径都正确 |
| 停车位置保持 | 速度 <0.12 m/s 立即捕获参考点（可能仍在转弯），随后后轴被拉回旧位置 → 停住后横向拽车、反向横摆；只作用于未转向后轴、上限仅 4 m/s²·loadFrac | 升级为**静摩擦锚点**：车身速度 <0.03 m/s 连续 4 帧捕获；四轮参与（含转向前轴）；保持力上限 μFz，超限锚点随接触斑滑动；车身速度 >0.10 m/s 释放（T13） |
| 纵向重量转移 | 符号相反：加速点头、制动抬头（制动时前轴卸载） | `pitchTorque = −m·a·h·gain`（加速抬头/制动点头） |

调参入口：`TireModelPreset.LateralRelaxationLength`（力建立距离）、`WheelPreset.FrictionCircleStrength/Shape`（摩擦圆强度与方向权重）、
`VehiclePreset.PitchTransferGain`（俯仰转移强度）、静摩擦常数 `WheelController.StaticFriction*`
（捕获/释放车速、4 帧捕获窗口、1 cm 窗口位移）。回归：`scenes/dev/VehicleDynamicsTest.tscn` 的 T10–T13；人工复现/遥测：`scenes/dev/VehicleLowSpeedProbe.tscn`（见 `docs/driving-simulation.md` §4.1）。

---

## 5. 核心类型速查

| 类型 | 职责 |
|------|------|
| `VehicleController` | 根 `RigidBody3D`；持有 Preset、轴列表、Powertrain、输入源/命令/辅助状态、遥测与车辆功能 |
| `VehiclePreset` | 整车：质量、碰撞盒、轴数组、发动机/变速箱、转向/制动参数、TireModel/BrakeSystem/DrivingAids |
| `AxlePreset` | 单轴几何 + 是否转向/驱动/制动系数/防倾杆 |
| `WheelPreset` | 半径、宽度、悬架行程、弹簧/阻尼、Pacejka 刚度与 grip |
| `TireModelPreset` | 载荷敏感 μ、侧向/纵向松弛长度、滚动阻力系数 |
| `BrakeSystemPreset` | 气压制动：储气筒/建压/释放/低压报警/比例阀/驻车弹簧 |
| `DrivingAidsPreset` | ABS/ASR/ESC/排气制动/缓速器的开关与目标参数 |
| `WheelController` | 单逻辑轮节点（`Node3D` 子节点，非刚体） |
| `VehicleAxle` | 运行时：`Left` + `Right` + `Preset` |
| `Powertrain` | 发动机 RPM 由轮速反推；经变矩器、档比、差速器分到驱动轴（legacy 回退链） |
| `ElectricPowertrain` / `HybridPowertrain` | 纯电 / 并联混动：核心层控制器 + 回收融合 + 能量账本（`Hybrid` 内含 C0 与 AMT） |
| `ElectrifiedPowertrainPreset` / `HybridPowertrainPreset` | 电动化 profile（电池/电机/充电/热管理/C0） |
| `TransmissionCatalogLoader` / `PowertrainProfileCatalogLoader` | 经 `GamePaths.Vfs` 读 `config/transmission` 与 `config/powertrain` |
| `VehicleCatalogService` | 车辆目录 / 换车与动力解析（`vehicle list`、车辆选择 UI） |
| `VehicleCenterOfMassEstimator` | 由视觉 AABB / 轮位估算质心（`AutoCenterOfMass`） |
| `VehicleAudioController` / `PlayerVehicleAudioSource` | 车辆引擎/电机声（`VehicleLoader` 加载时自动挂载） |
| `TorqueConverterComponent` | 液力变矩器：失速扭矩比/容量因子/锁止离合器/倒拖衰减；失速转速由发动机曲线与容量因子解平衡，解锁目标随涡轮连续上升（无固定平台），锁止默认 SR≥0.80、车速≥6 m/s |
| `VehicleDrivingSystems` | 电子辅助：ABS/ASR/ESC/缓速器/停车制动 |
| `DriverAidState` | 辅助系统实时状态（HUD/遥测/测试读取） |
| `VehicleInputState` | 油门/制动/离合/转向/手刹/换挡/挂接 的共享状态 |
| `VehicleCommandState` | 车门/灯光/雨刮/转向灯/缓速器/驻车等离散命令 |
| `IVehicleInputSource` | 输入抽象：键盘+手柄 / 脚本 / 方向盘（预留） |
| `VehicleDoorSystem` / `WiperSystem` / `VehicleLightSystem` | 车辆功能状态机 |
| `VehicleDashboardHud` / `VehicleDashboardData` | 仪表 HUD 与快照数据 |
| `TrailerHitchModule` | 牵引车第五轮；`Generic6DofJoint3D` 耦合 |
| `TrailerModule` | 挂车 kingpin 位置；挂接状态 |
| `VehiclePhysicsBridge` | 加载 SII，合并到 `VehiclePreset`，可选生成 `VehicleController` |
| `VehicleSpawnHelper` | 按 ~35% 压缩计算静平衡高度，避免自由落体激发悬架 |

---

## 6. 快速使用

### 6.1 最简：代码生成单车

```csharp
using BusDriver.Vehicle;
using Godot;

var tractor = new VehicleController {
    Name = "Tractor",
    Preset = VehiclePresetFactory.Tractor6x4(),
    ReadPlayerInput = true,
    AutoBuild = true,  // 默认 true：自动建碰撞盒 + 轮
};
parent.AddChild(tractor);
VehicleSpawnHelper.PlaceAtRest(tractor);  // 强烈建议：贴地静止生成
```

### 6.2 牵引车 + 半挂

参考 `TractorTrailerTestScene.cs`：

1. 创建牵引车 `VehicleController`，`Preset = Tractor6x4()`，`ReadPlayerInput = true`
2. 创建挂车 `VehicleController`，`Preset = SemiTrailer()`，`ReadPlayerInput = false`
3. 两车均 `VehicleSpawnHelper.PlaceAtRest`
4. 挂车添加子节点 `TrailerModule`（设置 `KingpinOffset`）
5. 牵引车添加 `TrailerHitchModule`（`AttachmentOffset`、`AttachOnReady = true`）
6. `hitch.CoupleTo(trailerModule)` — 若 `AttachOnReady`，由 hitch 在 `_Ready` 延迟挂接

**挂接键**：`rapid_action`（默认 J；原 Shift 改为键盘踏板加速 `pedal_boost`）切换挂/脱。

### 6.3 使用 .tres 预设

在编辑器中创建 `VehiclePreset` Resource，赋给 `VehicleController.Preset`。  
`AutoBuild = true` 时根据 `Axles` 自动生成轮与箱体碰撞体。

### 6.4 从 SII 加载整车

推荐入口 `VehicleLoader.LoadFromSii`（PMG 视觉网格 + PMC 碰撞 + `VehiclePreset` 桥接）：

```csharp
var vehicle = VehicleLoader.LoadFromSii(
    "/vehicle/bus/bus1.sii",
    parent,
    groundY: 0f,
    readPlayerInput: true);
VehicleSpawnHelper.PlaceAtRest(vehicle);
```

或在场景中添加 `VehiclePhysicsBridge`（`SpawnVehicle = true` 时内部调用 `VehicleLoader`）：

| Export | 说明 |
|--------|------|
| `VehicleSiiPath` | SII 文件路径 |
| `BasePreset` | 可选基础 `.tres`；为空则用 `Tractor6x4` / `SemiTrailer` |
| `IsTrailer` | 无 BasePreset 时选挂车默认 |
| `SpawnVehicle` | `_Ready` 时自动生成子 `VehicleController` |

`BuildPreset()` 可被外部调用；SII 可覆盖：轮质量、发动机扭矩、档比、制动扭矩、阻力、Pacejka 摩擦等。

### 6.5 手动控制输入（AI / 回放 / 自动化）

推荐用 `ScriptedInputSource` 接管输入（保留物理与辅助系统，确定性可复现）：

```csharp
var scripted = new ScriptedInputSource { Throttle = 0.8f, Steer = -0.3f };
vehicle.InputSource = scripted;
vehicle.ReadPlayerInput = true;
scripted.QueueCommand(c => c.DoorToggle = true);   // 离散命令（下一物理步生效）
scripted.QueueShift(+1);                           // 手动换挡
```

也可以关闭 `ReadPlayerInput` 后直接写 `vehicle.Input`（会绕过输入源，但仍走物理/辅助）：

```csharp
vehicle.ReadPlayerInput = false;
vehicle.Input.Throttle = 0.8f;
vehicle.Input.Brake = 0f;
vehicle.Input.Steer = -0.3f;   // 左负右正
vehicle.Input.Clutch = 0f;     // 0=接合, 1=分离
vehicle.Input.Handbrake = 0f;
vehicle.Input.ShiftUp = true;  // 边沿，帧末会被清零
```

挂车制动由 `TrailerHitchModule` 每帧从牵引车 `Input.Brake/Handbrake` 复制。

---

## 7. 输入映射（project.godot）

| Action | 默认键 | 用途 |
|--------|--------|------|
| `throttle` | W（或手柄 RT 轴） | 油门 [0..1] |
| `brake` | S（或手柄 LT 轴） | 脚刹 [0..1] |
| `clutch` | Tab | 离合 [0..1]，1=分离（自动挡变矩器接管） |
| `steer_left` / `steer_right` | A / D（或左摇杆 X 轴 ±1） | 转向 = right − left；摇杆为模拟量 |
| `gear_up` / `gear_down` | PageUp / PageDown | 手动换挡边沿 |
| `handbrake` | Space | 手刹/驻车 |
| `rapid_action` | J | 挂车挂接/分离（原 Shift，让位给 `pedal_boost`） |
| `pedal_boost` | Shift | 键盘踏板加速：变化更快且允许踩到 100%（详见 [driving-simulation.md §3.1](driving-simulation.md)） |
| `door_toggle` | T（手柄 Y） | 车门开关（联锁：停稳+手刹才能开，开门不能起步；调试模式 `BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1` 可关闭） |
| `lights_cycle` | L | 大灯 Off → Low → High → Off |
| `indicator_left` / `indicator_right` | [ / ] | 左/右转向灯 |
| `hazard_lights` | H | 双闪 |
| `wiper_cycle` | P | 雨刮 Off → 间歇 → 慢 → 快 → Off |
| `horn` | B（手柄 X） | 喇叭 |
| `retarder_up` / `retarder_down` | ; / ' | 缓速器挡位 ±1 |
| `engine_brake_toggle` | E | 排气/发动机制动开关 |
| `parking_brake_toggle` | M | 驻车制动开关 |
| `engine_start` | I | 起动机：手动挡熄火后踩离合（踏板 ≥0.6）或空挡才接受；柴油/天然气发动机状态机 `Stalled → Cranking → Running` |
| `camera_first`…`camera_start` | 1–7、0 | 多视角相机切换 |
| `mirror_toggle` | F9 | 后视镜覆盖开关（默认关；会话内 `g_show_mirrors`，不落盘；转向灯会自动按侧开镜） |

> 键盘踏板不是开关：`throttle`/`brake`/`clutch` 的 action 强度先经过
> `KeyboardPedalRamp`（`src/core/vehicle/input/KeyboardPedalRamp.cs`），按住逐渐加深、松开逐渐
> 回位，普通按键封顶（油门 0.80 / 刹车 0.65 / 离合 0.90），按住 `pedal_boost`（Shift）更快且
> 可到 100%；手柄扳机轴仍直通模拟量。标定与验收（S8 17 项）见
> [driving-simulation.md §3.1](driving-simulation.md)。

---

## 8. 调试场景

| 场景 | 脚本 | 内容 |
|------|------|------|
| `scenes/dev/WheelPhysicsTest.tscn` | `WheelPhysicsTestScene` | 单节 6×4 + 地面/坡道/路缘 + 仪表 HUD + 追逐相机 |
| `scenes/dev/TractorTrailerTest.tscn` | `TractorTrailerTestScene` | 6×4 + 三轴半挂 + 自动挂接 |
| `scenes/dev/VehicleLoadTest.tscn` | `VehicleLoadTestScene` | 平面测试场 + SII 车辆 + 仪表 HUD |
| `scenes/dev/MapDriveTest.tscn` | `MapDriveTestScene` | `bus1` 默认按范围流式加载（512/768 m，出生区块预加载后才生成车辆）；`BUSDRIVER_MAP_LOAD_ALL=1` 才全图 + SII 巴士在道路碰撞上驾驶 + 仪表 HUD |
| `scenes/dev/VehicleDynamicsTest.tscn` | `VehicleDynamicsTestScene` | **无头动力学回归**：T1 静止 / T2 0–50 加速 / T3 50–0 制动+ABS / T4 稳态转向 / T5 阶跃转向 / T6 缓速器 / T7 蠕行 / T8 手刹 / T9 变矩器锁止 / T10 低速起步转向 / T11 左转刹停 / T12 键盘转向模型 / T13 停车静摩擦 / T14 服务制动点头；exit 0/1 |
| `scenes/dev/VehicleSystemsTest.tscn` | `VehicleSystemsTestScene` | **无头功能回归**：车门联锁 / 雨刮 / 灯光 / 刹车灯 / HUD 一致性（含 PEDALS 踏板模块、`VehicleInfoCard` 角落仪表、倒挡 `GearLabel=R`）/ 调试无联锁 S7 / 键盘踏板渐变 S8 / 后视镜 S9（24 项：默认隐藏、转向灯按侧、双闪两镜、F9 会话内覆盖且不落盘、autoexec 回放旧配置不重开、暂停/结算抑制），默认 89 项断言（2026-11-29 实测）；设 `BUSDRIVER_DOOR_ANIM_SII` 追加 S6 车门 PMA 动画 14 项（共 103）；`BUSDRIVER_DOOR_ANIM_DEBUG/CAPTURE` 可选；exit 0/1 |

其它车辆域无头场景：`TransmissionTest`（物理变速 T1–T11）、`ElectrifiedPowertrainTest`（纯电/混动 E/H）、
`VvvfProgramTest`（VVVF 牵引程序）、`VehicleAudioTest`（车辆声音 A1–A5）、`VehicleLowSpeedProbe`（人工低速探针），
断言数与开关以 `AGENTS.md` 对应行为准。MapDriveTest 额外调试变量：`BUSDRIVER_MAP_VEHICLE`、`BUSDRIVER_MAP_YAW`、
`BUSDRIVER_MAP_SPAWN_POS`、`BUSDRIVER_MAP_AUTODRIVE`、`BUSDRIVER_MAP_VEHICLE_GI_DISABLED`、`BUSDRIVER_MAP_CAPTURE(_FRAMES)`、
`BUSDRIVER_BENCH_STREAMING`、`BUSDRIVER_BENCH_QUIT`（完整清单见 `docs/material-shader-contract.md`、
`docs/performance-benchmark.md`）。

无头回归运行方式见 [driving-simulation.md §9](driving-simulation.md#9-无头验收headless-regression)；
`BUSDRIVER_DEBUG_HUD=1` 强制打开逐轮调试 HUD（`=0` 强制关闭；默认 VVVF 车辆打开、柴油/generic 关闭）。

`VehicleTestWorld.BuildEnvironment(parent)` 创建：400×400 地面、坡道、路缘、若干凸起、定向光与天空。

`VehicleDebugHud` 分两个独立 UI 块（详见 [vvvf-traction-program.md §7](vvvf-traction-program.md#7-hud日志与试听)）：VVVF 车辆常显紧凑的**主块**（程序/阶段、波形/载波、`f_e`、电压利用率、电机工作点），原逐轮全量转储收进**详情块**，默认收起、`F3` 切换（`BUSDRIVER_DEBUG_HUD_DETAIL=1` 默认展开）；柴油/generic 仍常显原全量 HUD。绑定 `Target` 为 `VehicleController`。
`VehicleDashboardHud` 是面向玩家的仪表（速度/转速/挡位/气压/缓速器/ABS/ASR/车门/灯光状态）。

---

## 9. 预设与调校

### 9.1 内置预设（`VehiclePresetFactory`）

| 工厂方法 | 说明 |
|----------|------|
| `Tractor6x4()` | 8000 kg；前转向轴 + 2 驱动后轴；6 轮 |
| `SemiTrailer()` | 15000 kg；3 轴无驱动；`IsTrailer = true` |
| `CityBus2Axle()` | 13500 kg；前转向 + 后驱动 2 轴城市巴士（1600 Nm、5 挡自动、final 5.0、45° 转向、气压制动 + ABS/ASR/缓速器）；车身原点约 0.95 m 高；质心由 `AutoCenterOfMass` 按视觉包围盒/轮位估算（`CenterOfMassHeightRatio = 0.42`） |
| `BatteryElectricCityBus2Axle()` / `ParallelHybridCityBus2Axle()` | 纯电 / 并联混动版本（配合 `ElectrifiedPowertrainPreset`）；MapDrive/RouteDrive 经 `ResolveDevElectrifiedProfile()` 按 `BUSDRIVER_POWERTRAIN` 选动力 |

所有工厂方法都会附上 `TireModelPreset` / `BrakeSystemPreset` / `DrivingAidsPreset`（`ApplySimulationPresets`），
也可用 `.tres` 覆盖。电动化预设、目录绑定与 `config/powertrain/profiles.json` 的选择规则见
[electrified-powertrain-impl.md](electrified-powertrain-impl.md)；完整驾驶系统调参见 [driving-simulation.md §10](driving-simulation.md#10-调参指南新车型--手感)。

### 9.2 关键调校字段

**整车 `VehiclePreset`**

- `Mass`, `CenterOfMass` — 质量与质心（质心偏后/偏低更稳）
- `AutoCenterOfMass`（默认 true）、`CenterOfMassHeightRatio`（0.42）、`CenterOfMassLongitudinalRatio`（0.42）— 加载时由视觉 AABB / 轮位自动估算质心（`VehicleCenterOfMassEstimator`）；`AutoCenterOfMass = false` 时用预设值
- `BodyColliderExtents/Offset` — 自动碰撞盒；**底面应高于轮胎接地点**，避免箱体先触地
- `MaxSteerAngle`, `SteerRate`, `HighSpeedSteerFactor`, `SteerSpeedCurveExponent`, `SteerHighSpeedRate` — 转向
- `MaxBrakeTorque`, `BrakeResponseTime` — 制动力矩（气压模型在 `BrakeSystemPreset`）
- `DragArea` — 二次空气阻力
- `TireModel`, `BrakeSystem`, `DrivingAids` — 真实驾驶子系统资源（可为空 = 用默认）
- `Electrified` — 纯电/并联混动 profile（`ElectrifiedPowertrainPreset` / `HybridPowertrainPreset`，为空 = 柴油）

**单轴 `AxlePreset`**

- `IsSteering`, `SteerCoefficient`, `IsPowered`, `PowerBias`
- `Differential`：`Open` / `LimitedSlip` / `Locked`
- `BrakeCoefficient`, `HandbrakeCoefficient`
- `AntiRollBarForce` — 防倾杆刚度（注意实现符号：**压缩侧受力向上**）

**单轮 `WheelPreset`**

- `Radius`, `Width`, `SuspensionTravel`
- `SpringMaxForce` — 建议约为该轮静态载荷的 **2~2.5 倍**
- `DamperBumpSlow/Fast`, `DamperReboundSlow/Fast` — 重型车 **BumpFast ≥ BumpSlow** 更利于吸收落地冲击
- `ForwardStiffness/Grip`, `SidewaysStiffness/Grip`, `FrictionCircleStrength`
- `LoadRating`，滚动阻力由 `TireModelPreset.RollingResistanceCoefficient` 控制（旧 `RollingResistanceTorque` 仅作回退）

**变速箱 `TransmissionPreset`**

- `Automatic = true` 时自动升降档；`TorqueConverterEnabled` 控制液力变矩器（自动挡默认启用）
- `UpshiftRpm`, `DownshiftRpm`, `MinUpshiftSpeed`, `PostShiftBan` — 防止空转虚高换挡
- `ConverterStallTorqueRatio/StallRpm/CapacityFactor/LockupMinSpeed` — 起步与巡航特性
- 换挡 RPM 取 `min(轮端RPM, 路速RPM)`（`Powertrain.Update`）

### 9.3 生成高度

```csharp
float y = VehicleSpawnHelper.ComputeRestBodyY(preset, groundY: 0f);
VehicleSpawnHelper.PlaceAtRest(vehicle, groundY: 0f);
```

切勿从高处自由落体生成；否则悬架与箱体碰撞体会产生剧烈俯仰振荡。

---

## 10. 挂接关节（TrailerHitchModule）

- 关节类型：`Generic6DofJoint3D`
- **平移**：三轴锁定（kingpin 点重合）
- **旋转**：Yaw 自由（半挂）；Pitch 限制 `PitchLimit`；Roll 锁定
- `UseHingeJoint = true` 时 Yaw 也锁定（铰接巴士等）
- 挂接时若速度 < 1 m/s，**清零**双方速度，避免耦合冲击
- `AddExclusion` / `RemoveExclusion` 在挂接后互斥双方 RID，避免轮 cast 打到对方车体

---

## 11. 实现细节（修改代码前必读）

| 主题 | 位置 | 说明 |
|------|------|------|
| 质心世界坐标 | `VehicleController._PhysicsProcess` | `com = Transform.Origin + Basis * CenterOfMassLocal` |
| 转向 Basis | `WheelController.GetSteeredBasis` | **`-SteerAngle` 绕 +Y**（右手系 +Y 正旋转=左转，取负后 `SteerAngle>0`=右转）；轮视觉 `UpdateVisual` 同样取负 |
| 悬架施力点 | `WheelController.UpdateSpringAndDamper` | 接触点 `_hit.Point`，非 mount |
| 弹簧曲线 | `Spring.EvaluateForceFactor` | 默认 smoothstep，非线性 |
| 轮胎载荷敏感 | `WheelController.ResolveLoadSensitivity` | `μ(Fz)` 线性衰减，峰值力 = D·μ·Fz·grip |
| 轮胎松弛 | `WheelController.UpdateSlipRelaxation` | 侧向/纵向一阶滞后（松弛长度 m）；近静止时快速泄放残余滑移（10×），避免停车后残力继续推车 |
| 滚动阻力 | `WheelController.ResolveRollingResistanceTorque` | Crr·Fz·(1+0.5·v/vref)，不再用常数力矩 |
| 低速侧偏角 | `WheelController.UpdateFriction` | `atan2(v_side, max(|v_forward|, 0.25 m/s))`；**不得**沿用纵向 5 m/s 滑移率下限（2026-10-29 修复：旧值把 45° 舵角的低速侧偏角压到 ~1°，前轮几乎不出侧向力，起步推头） |
| 低速抓地 | `sideForceClamp = m·loadFrac·|v_side|/dt` | 低速时把轮胎力限制为“本步内消除侧滑所需冲量”，等价于黏着约束（滚动/滑移区） |
| 静止静摩擦 | `WheelController` 静摩擦锚点 | 车身速度 <0.03 m/s 连续 4 帧（窗口位移 <1 cm）捕获接触斑锚点；保持力上限 = 每轮 μFz，超限则锚点随接触斑滑动（动摩擦、不弹回）；四轮参与（含转向前轴），纵向分量仅对抱死轮；车身速度 >0.10 m/s 释放 |
| 摩擦圆 | `WheelController.UpdateFriction` | 方向取**接触斑滑移速度** `-(v_fwd−ωR, v_side)`（不再用滑移率/侧偏角两种单位混算的角度）；低速（滑移速度 >0.01 m/s）同样生效；合力上限 = 摩擦极限；大油门时仍不削减纵向驱动力（防数值病态） |
| Ackermann 内外轮 | `SteeringController.ApplyWheelAngles` | 内轮取更大转角，按**轮座 X 坐标**判定（+X = 物理左；`_L` 节点在代码预设里是 -X、PMG 装载车是 +X，不能按名字） |
| 键盘转向模型 | `SteeringController.Update` | 数字按键优先：真实键盘按住 A/D 时 `Steer=±1` 且 `SteerLeft/Right=true`，先判断按键（ETS 卷绕/高速上限/回正），否则才用脚本轴直连（2026-10-29 修复前按键恒走直连、键盘模型为死代码） |
| 纵向重量转移 | `VehicleController.ApplyWeightTransferPitch` | 绕 +X 正力矩 = 车头下沉，故 `pitchTorque = −m·a·h·gain`（加速抬头、制动点头）；旧符号相反（制动时反而给前轴卸载）。接触力本身已产生真实轴荷转移，gain 是**额外叠加**量：**默认 0 = 仅物理转移**；>0 才夸张视觉俯仰（0.5≈1.5×、1.0≈2×），同时会真实增加轴荷转移/改变制动抓地（2026-10-30 由默认 1.0 改为 0，见 driving-simulation.md §4.2） |
| ABS 低速退出 | `VehicleDrivingSystems.ApplyAbs` | 低于 `AbsMinSpeedMs`（2 m/s）不再做滑移率调节，但按 `DrivingAidsPreset.AbsLowSpeedHandoffSeconds`（默认 0.8 s）线性回压；**不得**一步恢复全压（旧行为使减速度 2→7.5 m/s² 阶跃，S 键刹停时车头猛点、手刹却没有） |
| 反作用扭矩 | `ApplyChassisTorque` | 仅接地；上限 2500 Nm/轮 |
| 整车阻尼 | `VehicleController.ConfigureBody` | **必须 `Linear/AngularDampMode = Replace`**；Combine 会叠加项目默认 0.1，把极速锁在 ~30 km/h |
| 防倾杆符号 | `VehicleAxle.ApplyAntiRollBar` | 压缩侧（弹簧更短）受力**向上**；旧符号相反会放大侧倾 |
| 空中驱动 | `VehicleController` | `_groundedWheelCount == 0` 时 MotorTorque=0 |
| 离合/变矩器 | `ClutchComponent` / `TorqueConverterComponent` | 自动挡由变矩器滑差承担起步；手动挡仍用离合器 |
| 接地检测 | `AdaptiveGroundDetection` | 单球快路径 + 多采样 fallback；默认 mask = `WorldPhysicsLayers.VehicleGroundMask`（road \| terrain） |
| 输入源 | `VehicleController.InputSource` | 每物理步 `Poll`；null 时回退旧 `ReadInput()` |
| 车门联锁 | `VehicleController._PhysicsProcess` | `Doors.IsOpenOrMoving` 且 `!Doors.InterlockDisabled` → 油门清零；调试模式见 `DebugNoDoorInterlock` / `BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1` |

---

## 12. 扩展指南

### 添加新车型

1. 复制并修改 `VehiclePresetFactory` 中的工厂方法，或新建 `.tres`
2. 按 `+Z` 前向填写各 `AxlePreset` 的 `PositionZ` / `MountHeight` / `TrackWidth`
3. 标记 `IsSteering` / `IsPowered` 轴
4. 用 `WheelPhysicsTest` 验证转向、驱动、制动
5. 调 `SpringMaxForce` 与阻尼直至落地不弹跳

### 自定义轮视觉

- `VehicleController.WheelVisualScene` — 每轮实例化的 PackedScene
- 或 `AutoBuild` 默认圆柱 mesh
- Visual 是 `WheelController` 子节点，由 `UpdateVisual` 驱动，**不要**给 Visual 加 Collider

### 禁用自动构建

`AutoBuild = false`，手动在场景树中放置成对的 `WheelController`，`CollectExistingWheels` 按顺序两两配轴。

### 与原版数据对齐

优先走 `VehiclePhysicsBridge` + SII；几何（轴位、轮半径）仍需在 `VehiclePreset` 中手工对齐或后续扩展 SII 解析。

---

## 13. 常见问题

| 现象 | 可能原因 | 处理 |
|------|----------|------|
| 落地车头反复弹跳 | 生成过高、弹簧过硬、箱体先触地 | `PlaceAtRest`；降 `SpringMaxForce`；抬高 `BodyColliderOffset` |
| 转向方向反了 | Steer 符号/转向 Basis | `SteerAngle>0` 语义=右转，但实现必须 `-SteerAngle`（Godot +Y 正旋转是左转）；2026-10-21 按键盘 A/D 实测修正，若再反常先复跑动力学 T4 |
| 极速上不去（~30 km/h 封顶） | `LinearDamp` 与项目默认 0.1 叠加 | 用 `DampMode.Replace`（见 §11） |
| 加硬防倾杆反而更倾 | `ApplyAntiRollBar` 符号 | 压缩侧受力应向上（见 §11） |
| 开门后车不走 | 车门联锁 | 关门或检查 `Doors.IsOpenOrMoving`；这是设计行为 |
| 满舵动力弱、档位居高不下 | 空转 RPM 虚高 | 已用路速 RPM 限制换挡；检查 `MinUpshiftSpeed` |
| 空中轮子狂转落地弹飞 | 空中仍给 MotorTorque | 已全接地清零；检查自定义代码是否绕过 |
| 挂接瞬间猛晃 | 空中挂接 + 速度匹配 | 静止生成；挂接时低速清零速度 |
| 轮 cast 打到挂车/牵引车 | 未 exclusion | 挂接后 `AddExclusion` |
| 制动距离过短/抱死 | 气压模型/比例阀/轮胎 μ | 检查 `BrakeSystemPreset` 压力与 `FrontBrakeShare`、`FrictionPreset.D`；ABS 应出现 `Aids.AbsActive` |
| 怠速蠕行太强/太弱 | `EnginePreset.IdleCreepTorque` | 默认 34 Nm ≈ 缓慢蠕行；增大到 60–80 Nm 可更强 |
| 低速（<5 km/h）打方向不转、前轮像被推着直走 | 低速侧偏角被滑移率下限压小 | 见 §11「低速侧偏角」；复跑动力学 `T10`（低速起步转向，kinematic ratio ≥0.45） |
| 打足方向刹停后车身向弯外（如左转后向右）滑 | 制动纵向力沿舵角方向、或停车保持被中途捕获 | 见 §11「摩擦圆」「静止静摩擦」；复跑动力学 `T11`（左转刹停不出现反向横摆） |
| 停住的巴士被侧推/残余力慢慢推走，或只有车尾被拉住而车头绕后轴摆 | 无真正静摩擦 / 静摩擦只作用于后轴 | 见 §11「静止静摩擦」（四轮接触斑锚点 + μFz 上限）；复跑动力学 `T13`（制动保持下 12 kN 前轴侧推位移 <0.03 m、|yaw| <0.009 rad/s；旧模型 41 mm / 13 mrad） |
| 键盘 A/D 没有"方向盘卷绕/高速限角"手感，一按就到满舵 | 键盘输入 `Steer=±1` 被优先送进直连路径 | 见 §11「键盘转向模型」；复跑动力学 `T12`（静止卷绕 1.05 s 到 90%，高速保持量贴近随速目标；旧直连 0.35 s、恒 1.0） |
| 用 S（脚刹）快停下时车头像急刹一样突然大幅下沉，空格（手刹）却没有 | ABS 在 2 m/s 处一步恢复全压（减速度阶跃）+ 俯仰补充力矩把轴荷转移翻倍 | 见 §11「ABS 低速退出」「纵向重量转移」与 `docs/driving-simulation.md` §4.2；复跑动力学 `T14`；确认 `PitchTransferGain = 0`（默认） |

---

## 14. 相关源码入口（按阅读顺序）

1. `VehicleController.cs` — 总控、输入源、功能层与遥测
2. `WheelController.cs` — 单轮物理核心（轮胎/悬架/载荷敏感）
3. `VehiclePresetFactory.cs` — 默认数值参考
4. `VehicleLoader.cs` — SII 整车加载（PMG + PMC + preset）
5. `Powertrain.cs` / `TorqueConverterComponent.cs`（legacy 回退）与 `src/core/vehicle/transmission/`、`ElectricPowertrain.cs` / `HybridPowertrain.cs` — 动力链
6. `BrakeController.cs` / `VehicleDrivingSystems.cs` — 气压制动与 ABS/ASR/缓速器
7. `MapDriveTestScene.cs` — 真实地图驾驶示例
8. `TractorTrailerTestScene.cs` — 组合用法示例
9. `VehiclePhysicsBridge.cs` — SII 集成
10. `src/vehicle/input/` / `src/vehicle/systems/` / `src/vehicle/ui/` / `src/vehicle/audio/` / `src/vehicle/camera/` / `src/vehicle/catalog/` — 输入、车辆功能、仪表、声音、相机与车辆目录
11. `VehicleDynamicsTestScene.cs` / `VehicleSystemsTestScene.cs` — 无头回归

---

*文档版本与代码同步至 2026-11-26（电动化动力链/车辆声音/多视角相机/车辆目录并入；T1–T14、
`VehicleSystemsTest` 默认 89 项（S6 时 103）、坐标 -X=右 校正）；若 API 变更请优先以源码 XML 注释为准。
驾驶系统设计/调参/验收细节见 [driving-simulation.md](driving-simulation.md)。*

> 2026-10-31：动力链变速箱部分已迁移到物理核心 `src/core/vehicle/transmission/`（AT/AMT/DCT/CVT/单速、
> 约束求解与能量账本），柴油默认 CR-CR 4AT；本文档中旧的 `TransmissionComponent`/`TorqueConverterComponent`
> 描述仅适用于 legacy 回退路径。实现与验收见 [transmission-impl.md](transmission-impl.md)。
