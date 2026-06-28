# 车辆物理与控制 — 开发者指南

> 面向人类开发者与其他 AI 智能体的快速上手文档。  
> 技术栈：**Godot 4.x + Jolt + C#**。设计参考 **NWH Vehicle Physics 2 / WheelController3D** 的逻辑轮方案。

---

## 1. 设计概览

本系统为重型商用车（6×4 牵引车、三轴半挂等）提供**自定义刚体 + 逻辑轮**物理，而非 Godot 内置 `VehicleBody3D`。

| 原则 | 说明 |
|------|------|
| 单刚体 | 整车只有一个 `RigidBody3D`（`VehicleController`），轮胎不参与独立刚体仿真 |
| 逻辑轮 | 每轮用射线/球体扫掠检测地面，在接触点施加悬架力与 Pacejka 摩擦 |
| 数据驱动 | 几何与调校集中在 `VehiclePreset` / `AxlePreset` / `WheelPreset` 等 Resource |
| 可桥接 SII | `VehiclePhysicsBridge` 从原版 `driveable_vehicle_data` 覆盖部分预设字段 |

**命名空间**：`BusDriver.Vehicle`（物理与控制）、`BusDriver.Core.fs.units`（SII 数据类型）。

---

## 2. 坐标与局部系约定

所有车辆相关局部坐标统一为：

| 轴 | 方向 |
|----|------|
| **+Z** | 车头前方 |
| **+X** | 右侧 |
| **+Y** | 向上 |

- 车轴位置：`AxlePreset.PositionZ`（相对车身原点，米）
- 悬架 mount 高度：`AxlePreset.MountHeight`
- 轮距：`AxlePreset.TrackWidth`（左右轮中心间距）
- 质心：`VehiclePreset.CenterOfMass`（相对车身原点偏移，**非世界坐标**）

**转向符号**：`SteerAngle > 0` 表示向右转。Godot 绕 +Y 正旋转与期望相反，故 `WheelController` 内部对 steer 取负。

**视觉轮顺序**：先 roll（绕 X），再 steer（绕 Y），即 `steer * roll`（与 NWH 一致）。

---

## 3. 目录结构

```
src/vehicle/
├── VehiclePhysicsBridge.cs          # SII → VehiclePreset 桥接
└── physics/
    ├── VehicleController.cs         # 根节点：RigidBody3D + 主循环
    ├── VehicleAxle.cs               # 运行时轴组（左右轮 + 防倾杆）
    ├── VehicleInputState.cs         # 归一化驾驶输入
    ├── VehiclePresetFactory.cs      # 代码内置默认预设（6×4 / 半挂）
    ├── VehicleSpawnHelper.cs        # 静平衡生成高度
    ├── config/                      # Export Resource 预设
    │   ├── VehiclePreset.cs
    │   ├── AxlePreset.cs
    │   ├── WheelPreset.cs
    │   ├── EnginePreset.cs
    │   ├── TransmissionPreset.cs
    │   └── FrictionPreset.cs
    ├── wheel/                       # 单轮物理
    │   ├── WheelController.cs       # 核心：检测 / 悬架 / 摩擦
    │   ├── AdaptiveGroundDetection.cs
    │   ├── Spring.cs / Damper.cs
    │   └── WheelHit.cs / WheelFrictionState.cs
    ├── steering/SteeringController.cs
    ├── brakes/BrakeController.cs
    ├── powertrain/                  # 发动机 → 离合器 → 变速箱 → 差速器 → 轮
    │   ├── Powertrain.cs
    │   ├── EngineComponent.cs
    │   ├── ClutchComponent.cs
    │   ├── TransmissionComponent.cs
    │   ├── DifferentialComponent.cs
    │   └── WheelComponent.cs
    ├── trailer/
    │   ├── TrailerModule.cs         # 挂车 kingpin 标记
    │   └── TrailerHitchModule.cs    # 第五轮 + Generic6DOFJoint3D
    └── dev/                           # 调试场景辅助
        ├── WheelPhysicsTestScene.cs
        ├── TractorTrailerTestScene.cs
        ├── VehicleTestWorld.cs
        ├── VehicleDebugHud.cs
        └── ChaseCamera.cs

scenes/dev/
├── WheelPhysicsTest.tscn            # 单节 6×4 测试
└── TractorTrailerTest.tscn          # 牵引车 + 半挂
```

---

## 4. 架构与每帧流程

```mermaid
flowchart TB
    subgraph input [输入]
        VI[VehicleInputState]
    end

    subgraph vc [VehicleController._PhysicsProcess]
        R[ReadInput 可选]
        S[SteeringController.Update]
        P[Powertrain.Update → MotorTorque]
        B[BrakeController.Update → BrakeTorque]
        W[WheelController.Step × N]
        AR[VehicleAxle.ApplyAntiRollBar]
        D[ApplyAeroDrag]
    end

    VI --> R --> S --> P --> B --> W --> AR --> D
    W --> RB[(RigidBody3D 力/力矩)]
```

### 4.1 `VehicleController` 主循环（`_PhysicsProcess`）

1. **读输入**（`ReadPlayerInput == true` 时）：填充 `Input`（`VehicleInputState`）
2. **转向**：`SteeringController` 写各轮 `SteerAngle`
3. **清零** 所有轮 `MotorTorque`，再跑 **Powertrain** 分配驱动扭矩
4. **制动**：`BrakeController` 写各轮 `BrakeTorque`
5. **全离地时**强制 `MotorTorque = 0`（防止空中空转落地冲击）
6. **每轮** `WheelController.Step(...)`：接地 → 悬架 → 摩擦 → 反作用扭矩
7. **防倾杆**：各 `VehicleAxle.ApplyAntiRollBar`
8. **空气阻力**：`ApplyAeroDrag`
9. 汇总 `_combinedLoad`、`_groundedWheelCount`（供下一帧使用）
10. 消费边沿输入：`ShiftUp/Down`、`TrailerAttachDetach`

### 4.2 `WheelController.Step` 内部

1. `FindHitPoint` — `AdaptiveGroundDetection.WheelCast`
2. `UpdateSpringAndDamper` — 弹簧长度、smoothstep 力曲线、阻尼；**力施加在接触点** `_hit.Point`
3. `UpdateHitVariables` — 接触点速度、纵向/横向方向
4. `UpdateFriction` — Pacejka 纵向/横向、摩擦圆、anti-creep
5. `ApplyChassisTorque` — 轮角加速度反作用扭矩（接地 + 上限 2500 Nm）
6. `UpdateVisual` — 子节点 Visual 的 roll + steer

---

## 5. 核心类型速查

| 类型 | 职责 |
|------|------|
| `VehicleController` | 根 `RigidBody3D`；持有 Preset、轴列表、Powertrain、输入 |
| `VehiclePreset` | 整车：质量、碰撞盒、轴数组、发动机/变速箱、转向/制动参数 |
| `AxlePreset` | 单轴几何 + 是否转向/驱动/制动系数/防倾杆 |
| `WheelPreset` | 半径、宽度、悬架行程、弹簧/阻尼、Pacejka 刚度与 grip |
| `WheelController` | 单逻辑轮节点（`Node3D` 子节点，非刚体） |
| `VehicleAxle` | 运行时：`Left` + `Right` + `Preset` |
| `Powertrain` | 引擎 RPM 由轮速反推；扭矩经离合器、档比、差速分到驱动轴 |
| `VehicleInputState` | 油门/制动/离合/转向/手刹/换挡/挂接 的共享状态 |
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

**挂接键**：`rapid_action`（默认 Shift）切换挂/脱。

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

关闭 `ReadPlayerInput`，直接写 `vehicle.Input`：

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
| `throttle` | W | 油门 [0..1] |
| `brake` | S | 脚刹 [0..1] |
| `clutch` | Ctrl | 离合 [0..1]，1=分离 |
| `steer_left` / `steer_right` | A / D | 转向 = right − left |
| `gear_up` / `gear_down` | = / - | 手动换挡边沿 |
| `handbrake` | Space | 手刹 |
| `rapid_action` | Shift | 挂车挂接/分离 |

---

## 8. 调试场景

| 场景 | 脚本 | 内容 |
|------|------|------|
| `scenes/dev/WheelPhysicsTest.tscn` | `WheelPhysicsTestScene` | 单节 6×4 + 地面/坡道/路缘 + HUD + 追逐相机 |
| `scenes/dev/TractorTrailerTest.tscn` | `TractorTrailerTestScene` | 6×4 + 三轴半挂 + 自动挂接 |
| `scenes/dev/VehicleLoadTest.tscn` | `VehicleLoadTestScene` | 平面测试场 + SII 车辆 |
| `scenes/dev/MapDriveTest.tscn` | `MapDriveTestScene` | 全图 `bus1.mbd` + SII 巴士在道路碰撞上驾驶 |

`VehicleTestWorld.BuildEnvironment(parent)` 创建：400×400 地面、坡道、路缘、若干凸起、定向光与天空。

`VehicleDebugHud` 显示：速度、档位、RPM、接地轮数、各轮 Load/Slip 等（绑定 `Target` 为 `VehicleController`）。

---

## 9. 预设与调校

### 9.1 内置预设（`VehiclePresetFactory`）

| 工厂方法 | 说明 |
|----------|------|
| `Tractor6x4()` | 8000 kg；前转向轴 + 2 驱动后轴；6 轮 |
| `SemiTrailer()` | 15000 kg；3 轴无驱动；`IsTrailer = true` |

### 9.2 关键调校字段

**整车 `VehiclePreset`**

- `Mass`, `CenterOfMass` — 质量与质心（质心偏后/偏低更稳）
- `BodyColliderExtents/Offset` — 自动碰撞盒；**底面应高于轮胎接地点**，避免箱体先触地
- `MaxSteerAngle`, `SteerRate`, `HighSpeedSteerFactor` — 转向
- `MaxBrakeTorque`, `BrakeResponseTime` — 气压制动滞后
- `DragArea` — 简单二次阻力

**单轴 `AxlePreset`**

- `IsSteering`, `SteerCoefficient`, `IsPowered`, `PowerBias`
- `Differential`：`Open` / `LimitedSlip` / `Locked`
- `BrakeCoefficient`, `HandbrakeCoefficient`
- `AntiRollBarForce`

**单轮 `WheelPreset`**

- `Radius`, `Width`, `SuspensionTravel`
- `SpringMaxForce` — 建议约为该轮静态载荷的 **2~2.5 倍**
- `DamperBumpSlow/Fast`, `DamperReboundSlow/Fast` — 重型车 **BumpFast ≥ BumpSlow** 更利于吸收落地冲击
- `ForwardStiffness/Grip`, `SidewaysStiffness/Grip`, `FrictionCircleStrength`

**变速箱 `TransmissionPreset`**

- `Automatic = true` 时自动升降档
- `UpshiftRpm`, `DownshiftRpm`, `MinUpshiftSpeed`, `PostShiftBan` — 防止空转虚高换挡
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
| 转向 Basis | `WheelController.GetSteeredBasis` | steer 角取负 |
| 悬架施力点 | `WheelController.UpdateSpringAndDamper` | 接触点 `_hit.Point`，非 mount |
| 弹簧曲线 | `Spring.EvaluateForceFactor` | 默认 smoothstep，非线性 |
| 摩擦圆 | `WheelController.UpdateFriction` | 大油门时不削减纵向驱动力 |
| 反作用扭矩 | `ApplyChassisTorque` | 仅接地；上限 2500 Nm/轮 |
| 空中驱动 | `VehicleController` | `_groundedWheelCount == 0` 时 MotorTorque=0 |
| 离合器 | `ClutchComponent` | 低速/正常行驶快速接合 |
| 接地检测 | `AdaptiveGroundDetection` | 单球快路径 + 多采样 fallback；默认 mask = `WorldPhysicsLayers.VehicleGroundMask`（road \| terrain） |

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
| 转向方向反了 | Steer 符号 | 已内置取负；检查输入 Steer 符号 |
| 满舵动力弱、档位居高不下 | 空转 RPM 虚高 | 已用路速 RPM 限制换挡；检查 `MinUpshiftSpeed` |
| 空中轮子狂转落地弹飞 | 空中仍给 MotorTorque | 已全接地清零；检查自定义代码是否绕过 |
| 挂接瞬间猛晃 | 空中挂接 + 速度匹配 | 静止生成；挂接时低速清零速度 |
| 轮 cast 打到挂车/牵引车 | 未 exclusion | 挂接后 `AddExclusion` |

---

## 14. 相关源码入口（按阅读顺序）

1. `VehicleController.cs` — 总控与生命周期  
2. `WheelController.cs` — 单轮物理核心  
3. `VehiclePresetFactory.cs` — 默认数值参考  
4. `VehicleLoader.cs` — SII 整车加载（PMG + PMC + preset）  
5. `Powertrain.cs` — 驱动链  
6. `MapDriveTestScene.cs` — 真实地图驾驶示例  
7. `TractorTrailerTestScene.cs` — 组合用法示例  
8. `VehiclePhysicsBridge.cs` — SII 集成  

---

*文档版本与代码同步至 2026-06-28；若 API 变更请优先以源码 XML 注释为准。*
