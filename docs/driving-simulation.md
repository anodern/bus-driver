# 车辆驾驶模拟系统（Realistic Driving Simulation）

> 面向开发者与后续 AI 智能体的驾驶系统说明。
> 技术栈：**Godot 4.8 beta1 + Jolt + C#（主工程 .NET 10，Godot.NET.Sdk/4.8.0-beta.1）**；实现位置 `src/vehicle/`。
> 状态：**Phase 2 功能层第一版（2026-10-20）**——输入抽象、真实轮胎/动力/制动/辅助、车辆功能与仪表、
> 无头动力学验收全部落地；物理层仍是"自定义刚体 + 逻辑轮"。

纯电 / 并联混动、VVVF 牵引程序与能量账本已实施（2026-10-25 设计、2026-11 落地）：设计边界见
[新能源动力系统设计](electrified-powertrain-design.md)，实现与验收见
[electrified-powertrain-impl.md](electrified-powertrain-impl.md)；未绑定 `config/powertrain/profiles.json`
的车辆仍走原版柴油链。

---

## 1. 定位

原版 Bus Driver (2007) 的驾驶手感是**街机化**的：转向直接、加速度夸张、几乎没有轮胎/传动/制动系统的
物理过程。本项目按用户要求**不以原版手感为对等目标**，而是做成**更真实、更有模拟性**的驾驶系统
（Simulation-first），并保留逐项可关的驾驶辅助与配置入口，方便后续做 Classic/原版模式对照。

设计原则：

| 原则 | 说明 |
|------|------|
| 物理优先 | 所有"手感"来自可测量的物理量（载荷、滑移、压力、转速、变矩器速比），而不是动画/曲线贴片 |
| 数据可调 | 每个子系统都有独立的 `*Preset` 资源（`.tres` 可覆盖），不把常量散落在代码里 |
| 输入可换 | `IVehicleInputSource` 抽象：键盘/手柄/方向盘/脚本回放/自动驾驶用同一套物理 |
| 视觉跟随逻辑 | 车门/雨刮/转向灯/刹车的**状态机是权威**，PMA 动画/灯光只是表现 |
| 无头可验收 | 关键行为（加速、制动、转向、换挡、缓助、门锁）都有 headless PASS/FAIL 回归 |

---

## 2. 架构与每帧流程

```
输入源 (IVehicleInputSource)
   │  Poll() → VehicleInputState（模拟量）+ VehicleCommandState（离散命令）
   ▼
VehicleController._PhysicsProcess
   1. 输入轮询；车门未关 → 油门清零（联锁）
   2. SteeringController.Update       → 各轮 SteerAngle（Ackermann、速度敏感、限速率）
   3. Electric/Hybrid.BeginStep       → HV/附件/温度 + 驱动/回收提案（柴油车无此步）
   4. Powertrain.Update               → 发动机 RPM/扭矩、变矩器、换挡、各驱动轮 MotorTorque
   5. BrakeController.Update          → 空气压力模型 → 各轮 BrakeTorque（含比例阀/驻车弹簧）
   6. Electric/Hybrid.BlendServiceBrakes → 摩擦制动与回收融合（柴油车无此步）
   7. VehicleDrivingSystems.Update    → ABS 逐轮调压、ASR 扭矩削减、ESC(可选)、缓速器、停车制动
   8. WheelController.Step × N        → 地面检测、悬架、轮胎力（载荷敏感/松弛/滚动阻力）、反作用扭矩
   9. Electric/Hybrid.CommitStep      → 按实际做功结算能量账本
  10. 防倾杆、纵向载荷转移俯仰、空气阻力
  11. 车门/雨刮/灯光状态机、遥测输出
  12. 消费边沿命令（Commands.ClearEdges）
```

对应文件：

| 子系统 | 主要文件 |
|--------|---------|
| 输入与命令 | `src/vehicle/input/`（`IVehicleInputSource`、`GodotVehicleInputSource`、`ScriptedInputSource`、`WheelInputSource`、`VehicleCommandState`） |
| 整车控制 | `src/vehicle/physics/VehicleController.cs`、`VehicleAxle.cs`、`VehicleInputState.cs` |
| 转向 | `physics/steering/SteeringController.cs` |
| 轮胎/悬架 | `physics/wheel/`（`WheelController`、`Spring`、`Damper`、`AdaptiveGroundDetection`）、`config/WheelPreset.cs`、`config/TireModelPreset.cs`、`config/FrictionPreset.cs` |
| 动力总成（legacy 回退） | `physics/powertrain/`（`Powertrain`、`EngineComponent`、`TorqueConverterComponent`、`TransmissionComponent`、`ClutchComponent`、`DifferentialComponent`）、`config/EnginePreset.cs`、`config/TransmissionPreset.cs` |
| 物理变速（现行） | `src/core/vehicle/transmission/`（AT/AMT/DCT/CVT/单速、C0/同步器/PID/能量账本）+ `config/transmission/catalog.json` |
| 电动化动力 | `physics/powertrain/ElectricPowertrain.cs`、`HybridPowertrain.cs`；`src/core/vehicle/powertrain/`（电池/电机/充电/热管理/VVVF）+ `config/powertrain/profiles.json` |
| 制动/辅助 | `physics/brakes/BrakeController.cs`、`physics/aids/`（`VehicleDrivingSystems`、`DriverAidState`）、`config/BrakeSystemPreset.cs`、`config/DrivingAidsPreset.cs` |
| 车辆功能 | `systems/`（`VehicleDoorSystem`、`WiperSystem`、`VehicleLightSystem`） |
| 仪表 | `ui/`（`VehicleDashboardData`、`VehicleDashboardHud`） |
| 整车预设 | `VehiclePreset.cs`、`AxlePreset`、`VehiclePresetFactory.cs`（代码内置 6×4 牵引车 / 半挂 / 城市巴士） |
| SII 桥接 | `VehiclePresetBuilder.cs`、`VehiclePhysicsBridge.cs`、`VehicleLoader.cs` |
| 声音 | `src/vehicle/audio/`（`VehicleAudioController`、`PlayerVehicleAudioSource`、`SiiVehicleSoundProfileBuilder`） |
| 相机 | `src/vehicle/camera/`（`VehicleMultiViewCamera`、`VehicleCameraProfile`、`VehicleCameraBounds`） |
| 车辆目录 | `src/vehicle/catalog/`（`VehicleCatalogService`、`VehicleConfigResolver`） |

---

## 3. 输入抽象与驾驶命令

### 3.1 `IVehicleInputSource`

```csharp
public interface IVehicleInputSource {
    string Name { get; }
    bool ProvidesAnalogSteering { get; }
    void Poll(VehicleInputState input, VehicleCommandState commands, float delta);
}
```

| 实现 | 用途 |
|------|------|
| `GodotVehicleInputSource` | 默认实现：键盘 + 手柄（InputMap action；左摇杆为模拟转向，扳机轴为油门/刹车） |
| `ScriptedInputSource` | 无头测试/回放/自动驾驶：直接写模拟量，`QueueCommand(...)` / `QueueShift(...)` 注入离散命令 |
| `WheelInputSource` | 方向盘/踏板/FFB 预留：外部后端写 `SteeringWheelAngleDegrees`/踏板，读取 `ForceFeedbackTorque`（由 `SteeringController.SelfAligningTorque` 回填） |

`VehicleController` 在 `ReadPlayerInput == true` 时每物理步 `Poll` 输入源；为兼容旧场景，若
`InputSource == null` 则回退到旧的直接读 `Input` 单例（`ReadInput()`），但新代码应显式指定输入源。

**键盘踏板渐变**（2026-11-01）：键盘只有数字按键，若直接把 action 强度写进
`Throttle/Brake/Clutch`，按下瞬间就是 0→1 的满油/急刹。`GodotVehicleInputSource` 现在通过
`KeyboardPedalRamp`（`src/core/vehicle/input/KeyboardPedalRamp.cs`，纯 C#、无 Godot 依赖）把数字
按键变成踏板行程：按住逐渐加深、松开逐渐回位，普通按键**不拉满**，按住 `pedal_boost`
（默认 Shift；原 `rapid_action` 挂车键改为 J）变化更快且可到 100%。默认标定（单位：行程/秒）：

| 踏板 | 踩下速率 | 松开速率 | 普通上限 | 加速上限 | 加速倍率 |
|------|----------|----------|----------|----------|----------|
| 油门 `throttle` | 0.85 | 2.6 | 0.80 | 1.00 | ×2.5 |
| 刹车 `brake` | 1.10 | 2.8 | 0.65 | 1.00 | ×2.5 |
| 离合 `clutch` | 2.40 | 1.30 | 0.90 | 1.00 | ×2.5 |

离合"快踩慢放"：踩下 0.38 s 到 90%（换挡够快），松开 0.69 s 才回位（手动起步可以滑磨），
90% 已超过物理变速器的分离阈值（`PedalEngageThreshold` 0.35）。手柄扳机轴
（`JoyAxis.TriggerRight/Left`）超过 `AnalogPedalDeadzone`（0.06）时直接跟随真实模拟量、不经过
斜坡；调试控制台打开时斜坡 `Reset()`。`VehicleSystemsTest` S8 断言（渐变/封顶/加速满行程/松开
渐变/模拟直通/InputMap 绑定）共 17 项。

### 3.2 模拟量 `VehicleInputState` 与离散命令 `VehicleCommandState`

模拟量：`Throttle/Brake/Clutch/Steer/Handbrake`、键盘转向原始按键 `SteerLeft/SteerRight`、
换挡边沿 `ShiftUp/ShiftDown`、挂车 `TrailerAttachDetach`。

离散命令（边沿在帧末由 `Commands.ClearEdges()` 清除）：

| 字段 | 触发 | 行为 |
|------|------|------|
| `DoorToggle` | `T` / 手柄 Y | 车门开关（受联锁限制） |
| `LightsCycle` | `L` | 大灯 Off → LowBeam → HighBeam → Off |
| `IndicatorLeft/Right` | `[` / `]` | 左/右转向灯（互斥） |
| `HazardToggle` | `H` | 双闪 |
| `WiperCycle` | `P` | 雨刮 Off → 间歇 → 慢 → 快 → Off |
| `RetarderUp/Down` | `;` / `'` | 缓速器挡位 ±1 |
| `EngineBrakeToggle` | `E` | 排气/发动机制动开关 |
| `ParkingBrakeToggle` | `M` | 驻车制动开关（缺气时弹簧制动自动保持） |
| `EngineStart` | `I` | 起动机（手动挡熄火后：踩离合或空挡才接受） |
| `Horn` | `B` / 手柄 X | 喇叭（长按） |
| `Camera*` | `1`–`7`, `0` | 多视角相机（沿用原 action） |

### 3.3 转向手感

- **输入路由**（2026-10-29 修正）：非模拟输入在 `SteeringMode = KeyboardSimulation` 下按
  “**数字按键优先** → 无按键时的脚本/AI 轴 → 自动回正” 顺序处理。真实键盘按住 A/D 时同时给出
  `Steer=±1` 和 `SteerLeft/SteerRight`，旧实现先看 `|Steer|>0.12` 而把所有按键都送进直连路径，
  使整个键盘模型成为死代码；现在数字按住状态优先。
- **键盘模拟**（`KeyboardSimulation`）：按住 A/D 把方向盘**指数卷绕**到随车速降低的目标
  （`SteerKeyboardRate` 2.2/s 卷绕；目标 `lerp(SteerKeyboardMaxPosition 1.0 → HighSpeedCap 0.45,
  |v|/SteerKeyboardLowSpeedReference 20 m/s)`，即低速可到满舵、高速限到 45%）；松手只在
  `SteerAutoCenterMinSpeed`（0.4 m/s）以上回正（`SteerAutoCenter*`），停车时方向盘保持角度；
  反打方向更快（`SteerCountersteerRate` 4.5/s）。
  实测：静止按住 A 约 1.0 s 到 90% 舵量；45 km/h 时保持约 0.66（旧死代码路径恒为 1.0）。
- **模拟输入**（手柄/方向盘/脚本）：直接跟随，但按车速限制**转向速率**（`SteerRate` 低速 →
  `SteerHighSpeedRate` 高速），并在输入端做 `SteerDeadzone` 死区。
- **速度敏感前轮角**：`maxAngle = MaxSteerAngle × lerp(1, HighSpeedSteerFactor, (v/SteerSpeedReference)^SteerSpeedCurveExponent)`。
- **Ackermann 几何**：内轮取更大转角，按**轮座 X**（+X=物理左）判定，而不是节点名
  （代码预设 `_L` 在 −X、PMG 装载车在 +X）；`AxlePreset.SteerCoefficient` 支持后轮反相/辅助转向。
- **自回正力矩**：`SteeringController.SelfAligningTorque` 由前轮侧向力 × 气胎拖距估算，写入
  `WheelInputSource.ForceFeedbackTorque`（方向盘 FFB 预留给设备后端）。

---

## 4. 轮胎模型（`WheelController` + `TireModelPreset` + `FrictionPreset`）

| 特性 | 实现 | 物理依据 |
|------|------|---------|
| 载荷敏感摩擦 | `μ(Fz) = clamp(1 − LoadSensitivity·(Fz/NominalLoad − 1), MinLoadFactor, MaxLoadFactor)`，峰值力 = `D·μ·Fz·grip` | 轮胎接触斑不随载荷线性增长，重载时 μ 下降（转向/制动时载荷转移会真实改变抓地） |
| 侧向松弛长度 | 一阶滞后：`α̇ = (α_geo − α)·v / LateralRelaxationLength` | 轮胎力建立需要滚动一段距离，带来真实的转向迟滞与自稳定感 |
| 纵向松弛 | 同上，用于组合滑移权重 | 急加速/抱死时滑移力不会瞬间跳变 |
| 滚动阻力 | `F = Crr·(1+0.5·v/v_ref)·Fz`，力矩 = F·R | 原来为常数力矩；现在随载荷与车速变化 |
| Pacejka | 简化 Magic Formula `D·sin(C·atan(Bs − E(Bs − atan(Bs))))`；`FrictionPreset.Tarmac` 默认 D=0.95 | 干沥青重载轮胎 μ≈0.9–1.0，峰值滑移 ~12% |
| SII Pacejka 映射 | `a[1]≈1.37` 峰值 × 0.68 并夹取 0.55–1.05；B/C/E 使用标定形状 | 原版系数按 Prism3D 公式与滑移单位定义，不能逐字套用 |
| 摩擦圆 | 组合滑移耦合：合力=min(\|(F_fwd,F_side)\|, 摩擦极限)，方向取接触斑滑移速度 `-(v_fwd−ωR, v_side)`；低速同样生效（滑移速度 >0.01 m/s）；驱动工况下仍不削减纵向力（防"大油门推头"数值病态） | 滑动轮胎的摩擦力方向应沿滑移速度反向，而不是轮平面（大舵角锁死轮若沿轮平面会产生弯外分量） |
| 低速抓地 | 侧偏角 `atan2(v_side, max(|v_fwd|, 0.25))` + `sideForceClamp = m·loadFrac·|v_side|/dt` 黏着钳制 | 低速轮不再"没有侧向力"：起步即按转向几何转向，详见 §4.1 |
| 静摩擦（停车保持） | 接触斑锚点 + 弹性力：车身速度 <0.03 m/s 持续 4 帧后捕获；保持力上限 = 每轮摩擦极限（μFz），超出则锚点随接触斑滑动（动摩擦）；车身速度 >0.10 m/s 释放。四个车轮都参与（含转向前轴），仅被制动抱死的轮子才有纵向分量 | 真实轮胎静止时可无滑动传递切向力（stiction）：停住的巴士不再被残余力/侧推缓慢推走，且不会出现"只有后轴被拉住 → 绕后轴横摆"的假象 |
| ABS 低速退出 | 车速低于 `AbsMinSpeedMs`（2 m/s）后不再做滑移率调节，但**不瞬间恢复全压**：按 `AbsLowSpeedHandoffSeconds`（0.8 s）线性回压，避免制动力阶跃 | 旧实现到 2 m/s 一步恢复全压，实测减速度从 ~2 m/s² 跳到 ~7.5 m/s²，车身"像急刹一样"猛地下沉——这就是"S 键刹车快停下时点头、空格手刹却没有"的直接原因（手刹走独立驻车通道，不经过 ABS） |
| 遥测 | `SlipRatio`、`SlipAngleDegrees`、`LongitudinalForce`、`LateralForce`、`Load`、`RollingResistanceTorque` | HUD/无头断言使用 |

> 参考 `docs/vehicle-physics.md` 了解悬架弹簧/阻尼、接触检测与坐标约定。

### 4.1 低速轮胎行为（2026-10-29 修复）

用户报告的两个低速缺陷及其根因：

1. **向左打方向停车后向右侧滑**：`WheelController` 的纵向力沿舵角方向施加，而摩擦圆在 `absForwardSpeed < 2` 时关闭；
   大舵角制动时纵向力 `F·sin δ` 直接变成弯外分量（左转 50° 锁死时实测前轴合力 ≈ −26 kN / 1.9 m/s² 向物理右）。
   另外停车位置保持的参考点会在车辆仍转动时被捕获，随后把（未转向的）后轴拽回旧位置，造成停住瞬间的反向横摆。
   修复：摩擦圆方向改用接触斑滑移速度且在低速保持有效；停车保持改为**静摩擦锚点**（见下）；
   近静止时滑移松弛状态快速泄放（10×）。
2. **起步推着前轮直走而不是左转**：侧偏角分母错误复用了纵向滑移率下限（60 Hz 下为 **5 m/s**），
   45° 舵角在 0.2 m/s 时算出的侧偏角只有 ~1.6°，前轮横向力 ~1 kN（峰值的 4%）。
   修复：侧偏角独立使用 `max(|v_forward|, 0.25 m/s)`；低速由 `sideForceClamp` 提供黏着约束。另修正 Ackermann
   内外轮按节点名分配（代码预设 `_L` 在 -X = 物理右，内轮角曾落在弯外轮上）与纵向重量转移俯仰符号。

**静摩擦（stiction，2026-10-29 追加）**：旧实现只有 anti-creep 位置保持——只作用于未转向的后轴、捕获延迟 18 帧、
保持力上限仅 4 m/s²·loadFrac，因此停住的巴士仍会被残余轮胎力/侧推缓慢推走，且只有后轴被拉住时会绕后轴横摆。
现改为每轮**接触斑锚点静摩擦**：

- 车身速度 < `0.03 m/s` 连续 4 帧（窗口内接触斑位移 <1 cm）→ 捕获锚点；
- 保持力 = 锚点误差 × `m_share/dt`，上限 = **每轮摩擦极限 μFz**；超过上限则锚点随接触斑滑动（动摩擦，不会弹回）；
- 车身速度 > `0.10 m/s` 释放，交回 Pacejka / 摩擦圆模型；
- **四个车轮都参与**（含转向前轴）；纵向分量只施加给被制动抱死的轮子（否则自由滚动的轮子会被"钉住"）。

实测（探针 P10，服务制动保持、四轮抱死）：4 kN 前轴侧推下停住的巴士位移 8.6 mm、横摆 2 mrad；
自动回归 T13 用 **12 kN**（约整车侧向抓地的 12%）侧推：新模型位移 19 mm / 横摆 5 mrad，
旧模型（只锚定后轴、上限 4 m/s²·loadFrac）41 mm / 13 mrad。注意：自由滚动的转向轮本来就能沿滚动方向
"让开"，因此静摩擦测试必须在制动/驻车（四轮抱死）状态下做，否则前轴侧推不是静摩擦失效而是正常的滚动。

回归与验收：

- `scenes/dev/VehicleDynamicsTest.tscn` 新增 **T10**（低速起步转向：0.5–2 m/s 内 kinematic ratio
  `|yaw|·轮距/(v·tan(平均前轮角))` ≥ 0.45，实测 0.88；Ackermann 内轮 > 外轮 ≥2°，实测 9.84°）、
  **T11**（左转 25 km/h 打满方向刹停：最小横摆率 > −0.02 rad/s，实测 −0.0079；停后车身横向漂移 <0.15 m，实测 −0.038 m）、
  **T12**（键盘转向模型：静止卷绕到 90% ≥0.5 s，实测 1.05 s；高速保持量需与随速目标
  `lerp(0.45,1.0,|v|/20)` 相差 ≤0.15，实测 0.78 vs 0.81 @25 km/h；旧直连路径卷绕 0.35 s、恒 1.0）与
  **T13**（停车静摩擦：驻车制动保持下 12 kN 前轴侧推，位移 <0.03 m、|yaw| <0.009 rad/s，实测 19 mm / 5 mrad）与
  **T14**（服务制动从 40 km/h 刹停：最大俯仰 <1.8°、俯仰角速度 <0.09 rad/s、停稳瞬间俯仰 <1.4°，实测 1.40° / 0.048 / 1.02°）。
  当前基线 **14/14 PASS**。
- 人工复现/逐轮遥测：`scenes/dev/VehicleLowSpeedProbe.tscn`（无头，约 60 s 仿真）跑 P1–P10 低速场景，另有
  **P11/P12** 从 40 km/h 分别用服务制动（S）与手刹（Space）刹停、逐帧记录俯仰/轴荷/悬架/ABS/静摩擦状态
  （`BSTOP,` 行 + `BSTOP_SUMMARY,`）。输出 `PROBE,` 逐轮 `slip/lat/lon/load/hold` 与
  `SUMMARY,` 每阶段位移/横摆/最大侧向力；`PROBE_VEHICLE=vehicle/driveable/remark1.sii` 可换真实 SII 车辆
  （加载 PMG 轴几何，验证 `_L` 在 +X 的装载路径）；`PROBE_ONLY_BRAKESTOP=1` 只跑 P11/P12。

### 4.2 制动停车时的"急刹式点头"（2026-10-30 修复）

**现象**：用 S（脚刹/服务制动）刹车、快停下的一瞬间车头会像急刹一样突然大幅下沉；用空格（手刹/弹簧驻车）没有。

**根因**（`docs/vehicle-physics.md` §11 有逐项行号）：

1. **S 与 Space 走的是两套制动**：S = 服务制动（全轮、气压、**受 ABS 调节**）；Space = 弹簧驻车（只有后轴、
   独立 `ParkingBrakeTorque` 通道、**不经 ABS**）。
2. **ABS 在 2 m/s 处"松手"太生硬**：ABS 在低速段一直把压力压在滑移目标附近（实测减速度只有 ~2 m/s²），
   车速降到 `AbsMinSpeedMs = 2 m/s`（7.2 km/h）时旧代码**一步恢复全压**，制动力/减速度阶跃到 ~7.5 m/s²。
   俯仰力矩（m·a·h）随之阶跃，车头在"快要停"时猛地下沉。手刹不经过 ABS，减速度恒定 ~4 m/s²，所以没有这个台阶。
3. **重量转移补充力矩把幅度翻倍**：接触力本身已产生真实轴荷转移，而 `PitchTransferGain = 1.0` 又额外叠加了
   一份完整 m·a·h 力矩（合计 ≈2× 物理转移）。实测在 40 km/h 全踩即将停住时前轴载荷从静态 ~62 kN 冲到 ~108 kN
   （后轴掉到 ~24 kN）、前悬架压缩近 10 cm——这就是"大幅下沉"的视觉来源，同时也会改变制动抓地/制动距离。

**修复**：

- `VehicleDrivingSystems.ApplyAbs` 新增低速**回压斜坡**：低于 `AbsMinSpeedMs` 后按
  `DrivingAidsPreset.AbsLowSpeedHandoffSeconds`（默认 0.8 s）线性恢复驾驶员全压，不再阶跃；
- `VehiclePreset.PitchTransferGain` 默认改为 **0（仅物理转移）**：接触力/悬架已经给出正确的点头量；需要夸张的
  视觉俯仰时由预设显式选 0.5（≈1.5×）或 1.0（≈2×），并接受额外的轴荷转移；
- `ApplyWeightTransferPitch` 的平滑纵向加速度无论增益是否为 0 都会更新（遥测/诊断可用）。

**实测**（40 km/h 全踩服务制动到停稳，探针 P11）：

| 车型 | 最大俯仰 | 最大俯仰角速度 | 停稳瞬间俯仰 |
|------|----------|----------------|--------------|
| CityBus2Axle | 2.46° → **1.40°** | 0.103 → **0.048 rad/s** | 1.92° → **1.02°** |
| XMQ61271 | 1.32° → **0.64°** | 0.107 → **0.048 rad/s** | — |
| remark1 | 0.45° → **0.12°** | 0.056 → **0.021 rad/s** | — |

手刹（Space）对照：CityBus 1.62°→1.10°（只是同比例去掉夸张量，没有台阶）。回归 T14；T3 制动距离
17.21 m→**16.49 m**（去掉双倍轴荷转移后回到物理量级）。

---

## 5. 动力总成

> **2026-10-31 起**：柴油/混动/纯电的变速由**物理变速系统**（`src/core/vehicle/transmission/`）接管；
> 本节 §5.2/§5.3 描述的是装配失败时的 **legacy 回退链**（`TransmissionComponent` + `TorqueConverterComponent`），
> 现行行为与验收见 §5.4 与文末、[transmission-impl.md](transmission-impl.md)。§5.1 的发动机/排气制动仍适用于柴油与混动。

### 5.1 发动机（`EnginePreset` / `EngineComponent`）

- 重型柴油机外特性：怠速 55% → 峰值 (`PeakTorqueRpm`) 100% → 额定 70%，两段 smoothstep 连续可导；
  也可用 `TorqueCurve` 完全自定义。
- 摩擦 + 泵气损失：`EngineFrictionTorque + EngineBrakingCoeff·ω`（收油拖曳）。
- 怠速调速器（比例增益）+ `IdleCreepTorque`：自动挡怠速蠕行的物理来源（默认 34 Nm，经变矩器放大）。
- **排气制动**：`ExhaustBrakeTorque`（默认 420 Nm），`EngineBrakeToggle` 开关，收油且转速高于怠速时出力，
  `Aids.EngineBrakeActive` 反映状态。

### 5.2 液力变矩器（`TorqueConverterComponent`）

- 失速扭矩比 `ConverterStallTorqueRatio`（2.2）、容量因子 `ConverterCapacityFactor`
  （0.035 Nm/(rad/s)²，封顶低转速传递扭矩）。
- **失速转速**不再硬编码：`ConverterStallSolveFromEngineCurve`（默认开）用“发动机外特性 × 油门 =
  C·ω²”求平衡，`ConverterStallRpm`（1800）只作为无曲线时的回退；换更大扭矩的发动机时失速转速自动上移，
  不会在 1800 rpm 削扭。
- **解锁目标转速**：失速平衡点 + 随涡轮转速连续上升的滑差项（`ConverterSlipRisePerTurbineRpm`，
  默认 0.12），并过渡到 `涡轮转速 / 有效耦合点`；因此没有“精确转速平台”，滑差比随负载连续变化。
- 3 工况：失速区（扭矩放大）→ 滑差区（抛物线衰减到 1）→ 耦合区（≈1，`ConverterCouplingPoint` 默认 0.90）。
- **锁止离合器**：`ConverterLockupSpeedRatio`（默认 0.80）、`ConverterLockupMinSpeed`（默认 6 m/s
  ≈ 21.6 km/h，旧值 12 m/s ≈ 43 km/h）、涡轮转速 ≥ 1.5×怠速、油门 < `ConverterLockupMaxThrottle`（0.9）
  时一阶锁止；带速比/车速释放迟滞（`ConverterLockupReleaseRatioDrop` / `ConverterLockupReleaseSpeedDrop`），
  锁止后消除巡航滑差；解锁时倒拖扭矩按速比衰减（停车不"拽车"）。
- 换挡判断同时参考发动机转速（解锁时发动机领先涡轮，见 §5.3），避免“发动机已到限速器但涡轮还没到升挡点”
  导致的切扭死锁。
- 自动挡忽略离合踏板（由变矩器承担起步滑差）；手动挡仍走 `ClutchComponent`。

### 5.3 变速箱与换挡规律（`TransmissionPreset` / `TransmissionComponent`）

- 自动换挡点随油门开度变化：升挡 `UpshiftRpm → +UpshiftThrottleBoostRpm`（1700→2100），
  降挡 `DownshiftRpm → +DownshiftThrottleBoostRpm`（950→1250），`ThrottleShiftCurve` 控制经济性倾向。
- **Kickdown**：油门 >0.75 且转速 <1350 rpm 时强制降 1 挡（超车/爬坡）。
- **坡度/载荷迟滞**：纵向加速度修正升/降挡点（±60/50 rpm per m/s²）；`UpshiftDownshiftGapRpm` +
  `PostShiftBan` + "换挡后转速不得越界"双向校验，消除换挡循环。
- **升挡后转速校验**：`rpmInNextGear` 的下限从 `downRpm + gap/2` 放宽为 `downRpm + max(25, gap*0.1)`。
  旧值在 1→2 这种大传动比跨度下会把升挡推到发动机限速器之后（发动机切扭、车速反降 → 永远够不到升挡转速）；
  放宽后仍保留小迟滞，不会产生升/降挡循环。
- 无头验收中 0–50 km/h 只出现 **1 次升挡**、0 次抖动（`VehicleDynamicsTest` T2，2026-11-26 复跑），
  最长“转速平段”0.03 s。

### 5.4 手动挡熄火与起动（物理变速 `CoreEngine`）

物理变速模型接管柴油/混动车后，手动挡（`TransmissionKind.Manual`，与 AMT 同一平行轴/同步器/dog 机构，
仅 C1 容量由离合踏板控制）带有真实发动机生命周期：

- **熄火判定**（`EngineDefinition.StallRpm`，默认 350 rpm；`StallSeconds` 默认 0.10 s）：
  带挡滑行/刹停时，若发动机转速被传动系拖到 350 rpm 以下并持续 0.10 s，状态进入 `EngineRunState.Stalled`，
  油门、怠速调速器、排气制动全部失效——怠速调速器只在 `Running` 状态工作，**不会**像旧链那样
  在 0 rpm 时注入怠速扭矩把熄火的车“重新拉回怠速”。熄火后发动机只剩摩擦/泵气拖曳（`DeadEngineTorque`）。
- **熄火后的阻力**（`EngineDefinition.MotoringTorqueNm`，默认 240 N·m；`MotoringReferenceRpm` 默认 1000 rpm）：
  `DeadEngineTorque` 不再只算 60 N·m 摩擦，而是 `FrictionTorqueNm + MotoringTorqueNm × clamp(rpm/reference, 0, 1.8)`，
  按被传动系拖动的转速施加泵气/压缩阻力——336 rpm 约 141 N·m、1200 rpm 约 348 N·m、静止为 0
  （`Off/Stopping/Stalled` 三态共用），因此熄火带挡滑行比空挡滑行明显更快减速，静止后不再有残余扭矩。
- **熄火后不能向车轮注入扭矩（静止防抖）**：物理变速的输出轴是“给定转速边界”（`OutputInertiaKgM2 = 0`
  时 `OutputBody.SpeedBoundary = true`），边界本身不消耗能量。熄火后驾驶员仍挂着挡、松离合停车时，
  边界会把发动机强行拖到指令转速，并把反作用扭矩灌进车轮（实测变速箱输出 ±8k–18k N·m、后轮转速瞬态
  60 rad/s），形成“车蠕动→拖着熄火的发动机来回转→ASR 误判打滑并每帧制动/削扭”的粘滑极限环：
  转速表抖动、ASR 灯闪烁、车轮原地抽搐。`AmtModel` 现在只在**手动挡且发动机非 `Running/Cranking`** 时
  把发布给车轮的输出扭矩夹到 `DeadEngineDragTorqueNm(rpm) × 齿比 × 效率`——死机最多只能吸收自身拖曳扭矩，
  不可能推动车轮；发动机仍会被车轮正常拖动（推车/溜车拖转），稳态滑行时夹紧值正好等于真实拖曳，
  所以不影响熄火带挡滑行的减速。`VehicleLoadTest` 的 `SELFTEST=stall` 回归（见下）覆盖该场景。
- **音频**：柴油音效帧的 `State` 改为发布真实 `EngineRunState`（熄火是 `Off`），熄火后油门/调速/排气制动
  的音频输入一并归零；`EngineAudioModel` 在 `Off` 时把**所有**声部目标增益强制为 0（包括原版“底噪”
  这类 Constant 增益层），只保留各层自身响应时间做淡出，所以熄火后声音自然消失、不再继续播怠速轰鸣；
  重新起机后各层按同样响应恢复。
- **起动机**（`StarterTorqueNm`，默认 700 N·m）：按 `engine_start`（默认 **I** 键）请求起动；
  起动只在**踩下离合（踏板 ≥ 0.6）或空挡**时被接受，状态 `Stalled/Off → Cranking`，
  起动机在转速低于 `StartRpm`（420 rpm）期间持续加扭，达到 `StartSeconds`（0.7 s）且越过
  `StartRpm` 后转为 `Running`。P2 混动用 C0 后的牵引电机拖动曲轴，不使用 12 V 起动机。
- **HUD**：柴油路径不再恒定发布 `Running`，而是发布真实 `EngineRunState`；熄火时状态栏显示
  `ENGINE STALLED`（琥珀/红色）。`TransmissionDisplay` 与音效映射同步（`Stalled` 视为 `Off`）。
- 验收：`TransmissionTest` T10（`xmq6127_mt`，12 checks）——带挡刹停熄火（熄火转速 167 rpm < 350）、
  熄火后松刹车 3 s 转速不回升（`max 9 rpm` < 0.6×怠速）、踩油门 1.5 s 不复燃、踩离合按起动键
  起机到怠速以上（2318 rpm）、咬合点起步 3.34 m/s 且不再熄火；T11（`xmq6127_mt`，9 checks）——
  死机拖曳 336 rpm 141 N·m（= `DeadEngineDragTorqueNm`，> 1.5×摩擦）、1200 rpm 348 N·m、
  静止 0 N·m，带挡滑行 2.5 s 内从 0.50 m/s 拖停（0.33 m，最小速度 0.00 m/s）且全程保持 `Stalled`，
  明显短于空挡（离合踩下）滑行的 0.97 m/0.29 m/s，滑行全程输出扭矩均不超过死机拖曳上限（无边界灌扭）。
  整车层 `VehicleLoadTest`（`BUSDRIVER_LOAD_TEST_SELFTEST=stall` + MT SII，240 帧采样）复现用户报告的
  “熄火带挡原地停车”：发动机保持 `Stalled`、`rpm_max 14.2`、车轮角速度 ≤ 0.014 rad/s、ASR 0 帧/0 次翻转、
  车速 ≤ 0.02 m/s。音频侧 `VehicleAudioTest` A3 `dead-engine-silent`（88 checks）验证熄火后所有声部增益
  归零、重新起机后恢复。

### 5.5 SII 标定（`VehiclePresetBuilder`）

原版 SII 数值单位与 Prism3D 内部单位不同，直接当 Nm 用会得到 100–1e9 的荒谬值。当前映射含注释常量：

| 字段 | 映射 | remark1 实测 |
|------|------|-------------|
| `engine_data.torque` | `clamp(650 + 3.2×legacy, 800, 3200) Nm`；>5000 视为占位并夹取 | 110 → 1002 Nm |
| `transmission_data.ratios` | `ratios[0]` 为倒挡幅值，正值 ≥2 个才覆盖；`differential_ratio∈[1.5,8]`、`rpm_limit∈[1200,3200]` 才采用 | 6 挡、final 2.8 |
| `brakes_data.torque` | `clamp(torque×22, 10000, 30000) Nm` | 1000 → 22000 Nm/轮 |
| `brakes_data.balance` | `FrontBrakeShare = clamp(balance, 0.25, 0.8)` | 0.65 |
| `chasis_data` | `CdA = clamp(cdrag×frontal_area×0.1, 4, 12) m²`；`Crr = clamp(ccr×0.00016, 0.005, 0.02)` | CdA 10、Crr 0.008 |

---

## 6. 制动系统与驾驶辅助

### 6.1 气压制动（`BrakeSystemPreset` / `BrakeController`）

制动踏板是**压力命令（bar）**而不是扭矩：

- 储气筒 `NominalPressureBar=8`、工作压力 `MaxServicePressureBar=7.5`；apply 14 bar/s、release 9 bar/s；
  空压机 0.4 bar/s（建压消耗、低压报警 4.5 bar）。
- 轴分配：`FrontBrakeShare` + 载荷感知比例阀（后轴实际/额定轴荷修正），轮端扭矩 =
  2×轴份额×压力比×`MaxBrakeTorque`×轴系数。
- **弹簧驻车制动**（fail-safe）：气压不足时自动抱死；`ParkingBrakeToggle` 控制，`Aids.ParkingBrakeEngaged` 反映。
- 挂车：均分制动、由牵引车信号驱动（虚拟气路），`Update` 签名与旧版兼容。

### 6.2 ABS / ASR / ESC / 缓速器（`VehicleDrivingSystems` + `DrivingAidsPreset`）

| 系统 | 行为 | 关键参数 | 状态输出 |
|------|------|---------|---------|
| ABS（逐轮） | 目标滑移 0.12±0.04，卸压 28 bar/s / 回压 7 bar/s，检测 `SlipRatio` 或由 `AngularVelocity/R` 反推等效滑移 | `AbsSlipTarget`、`AbsCycleRateHz` | `Aids.AbsActive/AbsActivity/AbsWheelCount` |
| ASR | 驱动轮滑移 >0.15 时削减扭矩（最多 70%）并对空转轮加制动 | `TractionSlipTarget`、`TractionTorqueCut` | `Aids.TractionControlActive/TractionCutFraction` |
| ESC（默认关） | yaw 误差 → 外侧前轮制动（符号按 +Y=右转推导，启用前需实测） | `StabilityGain` | `Aids.StabilityControlActive` |
| 缓速器 | 3 挡，总制动扭矩 2600 Nm，2→15 m/s 线性衰减；`;`/`'` 调挡 | `RetarderLevels/MaxTorque` | `Aids.RetarderLevel/RetarderActive` |
| 排气制动 | 见 §5.1 | `ExhaustBrakeTorque` | `Aids.EngineBrakeActive` |

全部辅助可单项关闭；关闭后只剩纯机械制动/传动行为（用于 A/B 对照）。

---

## 7. 车辆功能层

### 7.1 车门（`VehicleDoorSystem`）

状态机 `Closed → Opening → Open → Closing`，`OpenFraction` 0..1 权威输出。

- **联锁**：`CanOpen` = 车速 <0.5 m/s 且（手刹 >0.5 或 `Aids.ParkingBrakeEngaged`）；
  车门未关（`IsOpenOrMoving`）时 `VehicleController` 把油门清零——**开门不能起步**。
- **调试模式（无联锁）**：`VehicleController.DebugNoDoorInterlock`（Inspector）或环境变量
  `BUSDRIVER_DEBUG_NO_DOOR_INTERLOCK=1`。开启后 `CanOpen`/`CanDriveAway` 恒真、`ClampThrottle` 直通、
  `VehicleController` 不再清油门——**开门也能起步**（调线路/做镜头时用，勿用于正式玩法）。
- 动画：优先用车辆 SII 的 `door_open`/`door_close` PMA（时长取 `Pma.Duration`，可中途反向续播），
  缺失时用固定 1.0 s 计时；动画与逻辑解耦，纯代码车辆也能工作。
  - **骨骼要求**：`animated_model` 必须带 PMG 骨骼表构建（`VehicleModelGeometry` 会把 `PmgBoneTable` 传给
    `PmgMeshBuilder.BuildWithReport`），`PmaAnimationPlayer` 才能复用 `PmaRig` 并驱动真实车门网格；
    否则动画只转一个空 rig。
  - **不自动播放**：`VehicleAnimationSet` 绑定 PMA 时传 `autoPlay:false`，rig 保持网格绑定的"关门"姿态
    （`door_close` 的第 0 帧是开门姿态，若在绑定时应用第 0 帧，车一生成门就是开的）。
  - **保持末帧**：Godot `AnimationPlayer.Stop()` 默认 `keep_state:false` 会把被动画属性回卷到播放前的值
    （门会在 ramp 结束瞬间弹回关闭）。`VehicleDoorSystem.StopActiveAnimation` 先 `ApplyFrame(末帧)` 再
    `Stop(true)`，开门/关门结束后姿态保持。
  - **只渲染玩家组**：PMD 的 `traffic` 组是 AI 交通用的简化车身（含关闭的车门）。可驾驶车辆加载时
    由 `VehicleModelGeometry.HideAiOnlyGroups` 隐藏该组；否则开门时动画车门旁会多出一扇静止的关门
    （2026-10-23 反馈修复：`traffic` 组不参与玩家车辆视觉）。
- 查询：`CanOpen`、`CanClose`、`CanDriveAway`、`LastDeniedReason`、`ClampThrottle()`，供后续线路玩法使用。

### 7.2 雨刮（`WiperSystem`）

`Off → Intermittent → Slow → Fast → Off`，`SpeedFactor` 0/0.25/0.6/1；有 `wipers` PMA 时驱动动画并
调 `AnimationPlayer.SpeedScale`，间歇模式"扫一次 + 停 2.5 s"，无动画时固定 sweep 计时。

### 7.3 灯光（`VehicleLightSystem`）

- 大灯三档（Off/Low/High）：Low = 沿用 `VehicleLights` 原始能量/射程；High = ×1.8 能量 / ×1.35 射程；Off 隐藏。
- 尾灯随 `Brake/Handbrake` 线性增亮（`BrakeLightOn`），倒车灯由倒挡或负车速点亮。
- 转向灯/双闪：在 `VehicleLights` 根下幂等创建 4 盏琥珀灯 + 2 盏倒车灯，1.5 Hz 方波，`IndicatorPhase` 输出。
- 夜间不回归：加载时若 `MaterialGlobals.LampsOn` 已点亮大灯，系统自动采用 LowBeam 而非关灯。

---

## 8. 仪表与调试 HUD

- `VehicleDashboardHud`（`CanvasLayer`，MapDriveTest / VehicleLoadTest / WheelPhysicsTest 已挂载）：
  速度表 0–120 km/h、转速表（红区）、挡位 N/R/D1..（倒挡标签为 `R`，CVT 为 `R CVT`）、AIR/BRK 压力条、RET 缓速器挡、ABS/ASR/ESP/PARK/
  LOW AIR/DOORS/RETARDER/ENG BRK 警示灯、左右转向箭头+双闪、DOORS/WIPERS/LIGHTS 状态行。
  纯 `Control`/`_Draw`，无字体/贴图依赖，headless 安全；`Data` 每帧刷新可供测试读取。
  面板左侧另有 `PEDALS` 输入模块（`VehiclePedalPanel`，面板子节点、随面板一起缩放）：CLT/BRK/THR 三条
  竖条自下而上填充**踏板原始输入量**并显示实时百分比（`Data.ClutchPedal`/`Brake`/`Throttle`）；
  注意 `Data.Clutch` 仍是离合**接合度**，与踏板行程 `Data.ClutchPedal` 语义不同。`ShowPedals=false`
  可隐藏该模块。踏板模块存在性/数值与百分比文本由 `VehicleSystemsTest` S5 断言。
  挡位标签只经 `TransmissionDisplayState.ToDriverDirection` 换算（物理枚举 `Neutral=0/Drive=1/Reverse=2`
  → 显示契约 `0/+1/-1`），因此 AT/AMT/DCT/CVT/单速 BEV/MT/混动全部一致：倒挡显示 `R`（CVT 为 `R CVT`），
  `Data.Gear` 为负值；`FromResult` 不再接受裸枚举，避免再次把 `Reverse=2` 当成 D。
- `VehicleInfoCard`（`src/ui/Vehicle/`，V5 起常显的角落仪表卡）挂载于 `MapDriveTest` / `RouteDriveTest`，
  与 `VehicleDashboardHud` 共用同一 `VehicleDashboardData` 快照；`VehicleSystemsTest` S5 含 3 项断言。
  样式与布局见 [ui-hud-advisor-v5-impl.md](ui-hud-advisor-v5-impl.md)。
- `VehicleMirrorRig`（`src/vehicle/camera/`，CanvasLayer 8）在 HUD 左右下角画两块后视 PIP：
  **默认关闭**（`g_show_mirrors=0`），F9 覆盖两镜、左/右转向灯只开对应侧、双闪开两镜；暂停/结算/
  菜单期间隐藏并停渲染。镜内使用专用瘦身 Environment（see §8 与
  [vehicle-mirrors.md](vehicle-mirrors.md)），成本与截图见该文档。
- `VehicleDebugHud`（`BUSDRIVER_DEBUG_HUD=1` 打开）：逐轮 load/slip/grounded、相机模式等开发者数据。
- `VehicleTelemetry`（`src/vehicle/physics/dev/VehicleTelemetry.cs`）：每物理帧采样（速度/加速度/yaw/
  roll/pitch/steer/rpm/gear/各轮 load+slip+grounded/ABS/TC/缓速器/驻车），可导出 JSON 摘要 + 全量样本 + CSV。

---

## 9. 无头验收（headless regression）

### 9.1 动力学 `scenes/dev/VehicleDynamicsTest.tscn`

```powershell
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
```

- 代码内置 `CityBus2Axle`（无 base 数据依赖）、4000 m 平地、`ScriptedInputSource` 确定性输入；
  每项测试前传送回原点、清速度、回 1 挡/空挡、等 1 s 稳定。
- **`--fixed-fps 60` 必须**：让物理按固定步长快进而不等实时；全部 14 项仿真约 6–7 s 跑完（不含引擎启动）。
- 退出前 `GC.Collect(); GC.WaitForPendingFinalizers()`：规避 Godot C# `Godot.Collections.Array`
  退出期 finalizer 崩溃（否则 PASS 也可能以非 0 退出码结束）。
- 历史基线（2026-10-20，升级前 Godot 4.6.3，13.5 t 城市巴士，干沥青；不作为 4.8 复测结果）：

| 测试 | 内容 | 实测 | 阈值 |
|------|------|------|------|
| T1 | 空挡静止 5 s | 位移 0.059 m、倾角 0.49° | 位移 ≤0.2 m、倾角 ≤1° |
| T2 | 全油门 0→50 km/h | 10.83 s / 98.3 m / 2 次升挡 / RPM 726–2174 | 8–20 s、≤8 次、无抖动 |
| T3 | 50→0 km/h 全力制动 | 16.53 m、ABS 触发、滑移峰值 0.344 | 14–25 m、横向 ≤2 m、ABS 证据 |
| T4 | 30 km/h 稳态转向 0.4 | yaw −0.355 rad/s（右转 = 负 yaw）、横向位移 −35.2 m、半径≈23.5 m、roll 2.66°、四轮接地 | yaw 符号正确（右转 < 0）、roll ≤10° |
| T5 | 40 km/h 阶跃转向 0.8 | 转向到达 0.517 s、roll 4.76°、yaw 0.747 | 到达 ≤0.75 s、roll ≤11.5° |
| T6 | 50 km/h 缓速器 3 挡 vs 滑行 | 0.708 vs 0.428 m/s² | 0.4–1.5 且快 ≥0.2 m/s² |
| T7 | D 挡怠速蠕行 3 s | 0.247 m/s、0 次换挡 | ≤3 m/s、≤2 次换挡 |
| T8 | 20 km/h 手刹 | 5 s 内停住、无横滑 | 降速 >70%、横向 ≤3 m |

- **当前基线（2026-11-26 复跑，Godot 4.8 beta1，14/14 PASS）**：

| 测试 | 内容 | 实测 | 阈值 |
|------|------|------|------|
| T1 | 空挡静止 5 s | 位移 0.003 m、倾角 0.49° | 位移 ≤0.2 m、倾角 ≤1° |
| T2 | 全油门 0→50 km/h | **11.67 s / 107.1 m / 1 次升挡 / RPM 622–2160 / 最长平段 0.03 s** | 8–20 s、≤8 次、无抖动、平段 ≤0.4 s |
| T3 | 50→0 km/h 全力制动 | 16.59 m、ABS 触发、滑移峰值 0.316 | 14–25 m、横向 ≤2 m、ABS 证据 |
| T4 | 30 km/h 稳态转向 0.4 | yaw −0.354 rad/s、横向 −35.08 m、roll 2.72°、四轮接地 | yaw 符号正确（右转 < 0）、roll ≤10° |
| T5 | 40 km/h 阶跃转向 0.8 | 转向到达 0.517 s、roll 5.11°、yaw 0.749 | 到达 ≤0.75 s、roll ≤11.5° |
| T6 | 50 km/h 缓速器 3 挡 vs 滑行 | 0.724 vs 0.458 m/s² | 0.4–1.5 且快 ≥0.2 m/s² |
| T7 | D 挡怠速蠕行 3 s | 1.729 m/s、0 次换挡 | ≤3 m/s、≤2 次换挡 |
| T8 | 20 km/h 手刹 | 5 s 内停住、无横滑 | 降速 >70%、横向 ≤3 m |
| T9 | 变矩器锁止 | 0.5 油门锁止于 **22.4 km/h**（SR 1.000，1 挡）、刹停后释放（0.00）、全油门不锁止 | 锁止 12–40 km/h、SR ≥0.78、停车释放、WOT 不锁 |
| T10 | 低速起步转向 | kinematic ratio 0.990、Ackermann 内外差 9.76° | ratio ≥0.45、内轮 > 外轮 ≥2° |
| T11 | 左转刹停 | 最小 yaw −0.0079 rad/s、停后横向漂移 −0.025 m | 最小 yaw >−0.02、漂移 <0.15 m |
| T12 | 键盘转向模型 | 静止卷绕 1.050 s 到 90%、高速保持 0.733（目标 0.745） | ≥0.5 s、误差 ≤0.15 |
| T13 | 停车静摩擦 | 12 kN 前轴侧推位移 19.7 mm、\|yaw\| 5 mrad | <0.03 m、\|yaw\| <0.009 rad/s |
| T14 | 服务制动刹停点头 | 最大俯仰 1.37°、角速度 0.051 rad/s、停稳瞬间 1.06° | <1.8°、<0.09 rad/s、<1.4° |

> T13 位移受跑次影响（2026-11-26 两次：19.7 / 20.1 mm），阈值不变。

- 环境变量：`BUSDRIVER_DYNAMICS_TESTS=T2,T3` 跑子集；`BUSDRIVER_DYNAMICS_JSON/_CSV=<path>` 导出遥测。

### 9.2 车辆功能 `scenes/dev/VehicleSystemsTest.tscn`

```powershell
...console.exe --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
```

默认 **89 项断言**（2026-11-29 实测，含 S9 后视镜 24 项）：车门联锁（行驶中拒绝开门、停稳+驻车可开、开门油门清零、开门不能起步、关门恢复）；
雨刮 4 档；灯光三档/转向灯/双闪/闪烁相位；刹车灯；HUD 数据与系统状态一致（S5 含 `VehicleInfoCard`
角落仪表 3 项：控件树、共享快照、跟随换车；`PEDALS` 踏板模块 4 项：节点存在、行程随脚本输入、
百分比文本、回到怠速；以及挂倒挡后 `GearLabel=R`、`Gear=-1` 的挡位槽断言）；
调试无联锁模式 S7（`CanOpen`/`CanDriveAway`/油门直通/车实际起步/恢复联锁后油门再次清零）；
键盘踏板渐变 S8 17 项（见 §3.1：渐变/普通封顶/加速满行程/松开加速后回落到普通上限/松开渐变回零/
刹车不拉满/离合仍分离/模拟直通/重置/`pedal_boost` 与 `rapid_action` 绑定 + 真实输入源的渐进/封顶/
加速/松开）。
后视镜 S9 24 项（`VehicleMirrorRig`）：默认隐藏、左/右转向灯只开对应侧、双闪开两镜、F9 会话内覆盖（不落盘）、autoexec 回放旧配置不能重开
两镜、取消回落、`HalfRes`/`Alternate` 行为、车宽取 AABB、朝后视向、`FlipH` 近似、层级、
暂停/结算抑制、主相机不变；镜内专用 Environment 瘦身与 perf 见 [vehicle-mirrors.md](vehicle-mirrors.md)。

**S6 车门动画回归**（需要 base 数据，默认跳过）：

```powershell
$env:BUSDRIVER_DOOR_ANIM_SII='/vehicle/driveable/remark1.sii'
...console.exe --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
```

S6 额外 14 项断言（含 S6 时总计 **103 项**，2026-11-29 实测）：SII 车辆声明 `door_open`/`door_close`；`traffic` 组已在可驾驶车辆上隐藏；`animated_model`
构出 `PmaRig` 骨骼层级并被动画复用（17 bones）；绑定后动画保持 idle（不再自播放）；停稳+驻车开门被接受；
ramp 由 PMA 驱动（时长 0.92 s）；可见车门网格确实位移；`Open` 后姿态保持（铰链骨 ~90° 不弹回）；
关门后恢复约 0°。可选：`BUSDRIVER_DOOR_ANIM_DEBUG=1` 打印轨道/骨骼/蒙皮诊断；
`BUSDRIVER_DOOR_ANIM_CAPTURE=<png 前缀>`（去掉 `--headless`）按 phase 截图
（`closed/opening/open/closing/closed-again` × `side/front/close/threequarter`）；
`BUSDRIVER_DOOR_ANIM_HIDE=1` 额外截一张隐藏 AnimatedParts 的对照图。

### 9.3 其它车辆域无头回归

| 场景 | 内容 | 开关/说明 |
|------|------|-----------|
| `TransmissionTest.tscn` | 物理变速 T1–T11（装配/起步/坡起/kickdown/jerk/P2/暂停/60-120 Hz/稳定/熄火/拖曳） | `BUSDRIVER_TRANSMISSION_TESTS`、`_JSON/_CSV`；`docs/transmission-impl.md` |
| `ElectrifiedPowertrainTest.tscn` | 纯电 E1–E14 + 混动 H1–H6（回收/充电/热管理/配置绑定/VVVF） | `BUSDRIVER_ELECTRIC_TESTS`、`_JSON/_CSV`；`docs/electrified-powertrain-impl.md` |
| `VvvfProgramTest.tscn` | VVVF 牵引程序 TP1–TP7（VFS 加载→调度→调制/声学映射） | `BUSDRIVER_VVVF_PROGRAM_SELFTEST`；`docs/vvvf-traction-program.md` |
| `VehicleAudioTest.tscn` | 车辆声音 A1–A5（总线/引擎/电机/熄火静音） | `docs/vehicle-audio-p0.md` |
| `VehicleLoadTest.tscn` | SII 车辆装配 + 手动挡熄火原地停车（`stall`） | `BUSDRIVER_LOAD_TEST_SELFTEST`；见 §5.4 |
| `VehicleLowSpeedProbe.tscn` | 人工低速探针 P1–P12（逐帧 CSV） | `PROBE_VEHICLE`、`PROBE_ONLY_BRAKESTOP`；见 §4.1/§4.2 |

断言数以 `AGENTS.md` 对应行为准（§9.1/§9.2 为 2026-11-26 复跑）。

其它既有回归：`dotnet run --project tools/BusDriver.Smoke`（核心层）、`SignPhysicsTest`、`SignIdleAudit`、
`VegetationAudit`（世界层）。

---

## 10. 调参指南（新车型 / 手感）

1. **先几何**：`AxlePreset.PositionZ/MountHeight/TrackWidth` 与 `VehicleSpawnHelper.ComputeRestBodyY`
   自洽（车身原点高度 = `radius + 静弹簧长度 − MountHeight`；`BodyColliderOffset` 让箱底高于轮胎
   接地点）。SII 车辆由 PMG locator 覆盖轮位。
2. **轮胎**：`TireModelPreset`（载荷敏感、松弛长度、滚动阻力）+ `WheelPreset`（半径/宽度/悬架/弹簧/阻尼/
   `ForwardGrip`/`SidewaysGrip`）+ `FrictionPreset`（BCDE）。μ 由 `D` 决定：干沥青 0.9–1.0。
3. **动力**：`EnginePreset.MaxTorque/PeakTorqueRpm`、`TransmissionPreset` 挡比+主减速比+换挡点/变矩器。
   城市巴士参考：13.5 t、1600 Nm、5 挡（3.36/2.0/1.42/1.0/0.75）、final 5.0。
4. **制动/辅助**：`BrakeSystemPreset` 压力/比例；`DrivingAidsPreset` 开关与目标滑移。
5. **转向**：`MaxSteerAngle`、`HighSpeedSteerFactor`、`SteerSpeedReference`、`SteerSpeedCurveExponent`、
   `SteerRate`/`SteerHighSpeedRate`、键盘模式各字段。
6. **底盘**：`PitchTransferGain`（俯仰重量转移）、`AxlePreset.AntiRollBarForce`（防倾杆，注意符号：
   **压缩侧受力向上**）、`DragArea`。
7. 每次调参后跑 `VehicleDynamicsTest`（14 项）+ `VehicleSystemsTest`（默认 89 项，S6 门动画需 base 时再加 14 项）
   防止回归。

### 10.1 已修正的历史坑（重要）

| 问题 | 根因 | 现象 |
|------|------|------|
| 极速上不去 | `LinearDamp=0.05` 与项目默认 0.1 **叠加**成 0.15，阻尼力随速度吃掉驱动力 | 约 30 km/h 后加速停止；同时 yaw 被阻尼。修复：`DampMode.Replace` + 0.01/0.05 |
| 按 A 却右转 | `WheelController` 转向 basis 与轮视觉使用了 `+SteerAngle`（Godot 右手系里绕 +Y 正旋转是**左**转） | 2026-10-20 曾按“+Z 前向系正转=右转”改成正值，结果键盘 A 右转；2026-10-21 修正为 `-SteerAngle`（语义仍是 `SteerAngle>0`=右转），动力学 T4 复跑 yaw −0.355 rad/s 确认 |
| 加硬防倾杆反而更倾 | `VehicleAxle.ApplyAntiRollBar` 符号反了（压缩侧被向下压） | 侧倾放大、极限抓地下降。修复：压缩侧向上、伸展侧向下 |
| 开门/关门看不到动画 | ① `animated_model` 未带骨骼表构建，PMA 只转空 rig；② 绑定时自动播放 + 应用第 0 帧（`door_close` 第 0 帧是开门姿态）；③ ramp 结束时 `AnimationPlayer.Stop()` 把门弹回关闭 | 车门静止/生成即半开/开门后瞬间闭合。修复：骨骼表构建 + `autoPlay:false` + 结束 `ApplyFrame(末帧)` & `Stop(true)` |
| 代码巴士悬空/箱体先着地 | `CityBus2Axle.MountHeight=0.75` 与车体原点高度不自洽 | 轮子悬空、靠箱体滑行。修复：MountHeight 负值 + CoM/碰撞盒重标 |
| 开门时门旁多一扇静止的门 | PMD `traffic` 组（AI 交通简化车身，含关闭的车门）与 `vis` 组一起被渲染 | 动画门打开后露出另一扇静态关门。修复：可驾驶车辆隐藏 `traffic` 组（`VehicleModelGeometry.HideAiOnlyGroups`），S6 新增断言（2026-10-23） |

---

## 11. 已知差距与后续

- **后视镜**（M2-23）：已实现 `VehicleMirrorRig`（两块 SubViewport → 原版 ghud PIP，PIP y 锚点按
  批准上移；相机位姿/FOV/FlipH 为 APPROX）。**默认关闭**（会话级 `g_show_mirrors=0`，F9 不落盘），优先级
  F9 覆盖 > 左/右转向灯（只开对应侧）> 双闪（两镜）> 关闭；镜内每相机使用瘦身后处理 Environment
  （关 SDFGI/SSAO/SSIL/SSR/glow/体积雾/DOF，`Far=300`），1080p 行驶 Full 约 0.42 ms、默认
  `Alternate` 约 0.23 ms。见 [vehicle-mirrors.md](vehicle-mirrors.md)；仍未做逐车型镜面外壳遮挡，
  `HalfRes`/`Full`/`Off` 可通过 `rig.Quality` 切换。
- **方向盘设备后端**：`WheelInputSource` 接口/FFB 扭矩已预留，尚未接 HID/DirectInput。
- **手柄实机验证**：InputMap 已加摇杆/扳机/按钮映射，未用实物手柄验收（M2-41）。
- **Classic/原版手感切换**（M2-44）：当前 Simulation-first，未做"原版手感"开关；如需要可把
  `DrivingAidsPreset` 全关 + 降低轮胎 μ/转向敏感度作为 Arcade 预设。
- **ESC** 默认关闭，符号/增益需实车标定后再启用。
- **挂车气路**：挂车使用虚拟空压机常充，未与牵引车储气筒耦合。
- **SII 质量**：`driveable_vehicle_data` 不含整备质量，质量仍用代码预设（电动化 profile 会再加电池/电机质量增量）；
  质心已由 `AutoCenterOfMass` 从视觉 AABB / 轮位估算（`VehicleCenterOfMassEstimator`），无需手填。
- **蠕行标定**：默认 34 Nm 经物理变速/变矩器产生怠速蠕行，3 s 实测约 1.7 m/s（T7 阈值 ≤3 m/s）；要更强可增大
  `EnginePreset.IdleCreepTorque`。
- **音频**：车辆引擎/电机声已接（`VehicleAudioController`，`VehicleLoader.cs:113` 加载时自动挂载，
  `VehicleAudioTest` A1–A5）；制动/缓速器/风噪层仍未覆盖（Phase 4 剩余）。

---

## 12. 相关文档

| 文档 | 说明 |
|------|------|
| [vehicle-physics.md](vehicle-physics.md) | 车辆物理层：坐标、悬架、轮胎、挂接、调试场景 |
| [roadmap.md](roadmap.md) | Phase 2 车辆里程碑与验收状态 |
| [parity-checklist.md](parity-checklist.md) | 对等验收清单（M2 车辆项） |
| [vehicle-route-driving-design.md](vehicle-route-driving-design.md) | 线路驾驶/站点玩法设计 |
| [transmission-impl.md](transmission-impl.md) | 物理变速系统（AT/AMT/DCT/CVT/单速、熄火/起动机） |
| [electrified-powertrain-impl.md](electrified-powertrain-impl.md) | 纯电/并联混动、VVVF、能量账本 |
| [vehicle-audio-p0.md](vehicle-audio-p0.md) | 车辆声音（引擎/电机/总线） |
| [vvvf-traction-program.md](vvvf-traction-program.md) | VVVF 牵引程序与声学 |
| [vehicle-selection-design-and-development.md](vehicle-selection-design-and-development.md) | 车辆目录与选择 UI |
| [ets2-coach-drive.md](ets2-coach-drive.md) | ETS2 客车在 bus1 上驾驶 |

## 物理变速系统（2026-10-31）

§5.2/§5.3 描述的旧“变矩器 + 离散挡位/计时断扭”已被**物理变速系统**取代：`src/core/vehicle/transmission/`
（直接约束求解、有界容量摩擦元件、行星排/同步器/PID/能量账本）与 `config/transmission/catalog.json`；
柴油默认 `generic_bus_at`（CR-CR 4AT + 变矩器/TCC）、bydbus2 为 P2 AMT、bydbus1/3/4/5 为单速（3 为 dev 程序，
4/5 为参考 VVVF A/B）、DCT/CVT 为显式开发预设。
实现、台架/整车验收数字与已知限制见 [transmission-impl.md](transmission-impl.md)；旧 `TransmissionComponent` 仅作为
装配失败时的明确 legacy 回退保留。

手动挡另有真实熄火/起动机生命周期：带挡不踩离合停车会被传动系**拖熄火**（`EngineRunState.Stalled`），
怠速调速器只在 `Running` 下工作、不会把 0 rpm 的发动机拉回怠速；熄火后按 `engine_start`（默认 I）
在踩离合或空挡时由起动机重新起动。详见 §5.4。
