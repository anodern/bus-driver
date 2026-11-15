# 纯电与混动动力系统实施（P0 → P3）

> 日期：2026-10-25。状态：**P0–P3 已实现并验收**（见 §7 阶段记录；柴油基线保持 9/9，2026-10-28 变矩器模型改进后）。
> 上游设计：[electrified-powertrain-design.md](electrified-powertrain-design.md)（P0–P3 的阶段划分、参考数据流与取舍均以该文为准）。
> 本文件是实施契约与阶段看板：**新类型、字段名、调用顺序、验收命令以本文件为准**；实现与本文冲突时先改本文再改代码。
> 参考数据只作逻辑参考，不引入 OMSI 脚本解释器；静态分析原始记录只在本机忽略目录 `recon/omsi-*-findings.md`，本文不收录 DLC 脚本内容。

## 1. 分层与文件归属

| 层 | 位置 | 规则 |
|---|---|---|
| 核心模型（引擎无关） | `src/core/vehicle/powertrain/`，命名空间 `BusDriver.Core.Vehicle.Powertrain` | 禁止 `using Godot`；标量/数组/枚举；所有计时用传入 `dt`；可被 Smoke 工程直接链接测试 |
| 配置（Godot Resource） | `src/vehicle/physics/config/ElectrifiedPowertrainPreset.cs` | 只含配置，值复制成核心定义（`ToDefinition()`）；每台车运行时状态放在适配器，禁止共享 Resource 存 SOC/温度 |
| Godot 适配 | `src/vehicle/physics/powertrain/ElectricPowertrain.cs`、`HybridPowertrain.cs` | 复用现有 `DifferentialComponent`/`WheelController`/`BrakeController`；向车轮写驱动/回收扭矩；步末把**实际轮端作功**提交给核心模型 |
| 装配 | `VehiclePreset.Electrified` → `VehiclePresetFactory` / `VehicleLoader` / `VehiclePhysicsBridge` | 显式 profile；不得按文件名/声音/单挡比猜动力种类；legacy SII 合并后显式应用 |
| 消费者 | `src/vehicle/ui/`、`src/vehicle/systems/VehicleLightSystem.cs`、`src/vehicle/audio/`、`src/vehicle/physics/dev/VehicleTelemetry.cs` | 只读步末权威快照（`VehicleController.Electric` / `Hybrid` 的 Snapshot），不得反向决定扭矩或 SOC |

旧柴油链（`Powertrain`/`EngineComponent`/`TransmissionComponent`/`Converter`）保持原行为：`VehiclePreset.Electrified == null` 时**不创建**任何新能源对象，`VehicleController` 走原分支。纯电 profile 下 `Preset.Engine == null`、不创建柴油 `Powertrain`。

## 2. 单位与命名

- 统一：s、m/s、rad/s、N·m、kW、kWh、°C；SOC 为可用能量窗口的归一化值 [0,1]（仅显示/阈值用）。
- 扭矩必须标明测量轴：`MotorShaftTorqueNm`（电机轴）、`AxleInputTorqueNm`（桥输入）、`WheelTorqueNm`（单轮轮端）。适配器内部允许中间量，但跨层契约只出现这三种命名之一。
- 电能符号：**电池端以放电为正**。`P_terminal > 0` = 从直流母线取电（电池放电/充电机不足），`P_terminal < 0` = 母线有富余（回收/发电机/充电机）。
- 时间：`StepIndex` 单调递增 + 每步 `dt`；`dt <= 0` 只返回 proposal，不推进计时/能量（暂停语义）。

## 3. 核心契约（P0，`src/core/vehicle/powertrain/`）

以下签名是实现契约，Smoke 测试与 Godot 适配器都按此调用。允许增加只读诊断属性，不改已有签名。

### 3.1 枚举 `PowertrainEnums.cs`

```csharp
public enum PowertrainKind { Diesel = 0, BatteryElectric = 1, ParallelHybrid = 2 }
public enum HighVoltageState { Off, Precharging, Ready, Charging, Fault, Shutdown }
public enum EngineRunState { Off, Cranking, Running, Stopping }
public enum DriveSelector { Neutral, Drive, Reverse }
public enum HybridMode { Ready, ElectricLaunch, EngineStarting, EngineDrive, EngineAssist, EngineDriveCharge, Regeneration, AmtShift }

[Flags] public enum TorqueLimitReason {
    None = 0, RpmLimit = 1, PowerLimit = 2, SocHigh = 4, SocLow = 8, Cold = 16, Hot = 32,
    AbsActive = 64, AsrActive = 128, Airborne = 256, Interlock = 512, DirectionGate = 1024,
}
[Flags] public enum RegenLimitReason {
    None = 0, SpeedTooLow = 1, SocFull = 2, Cold = 4, Hot = 8, AbsActive = 16,
    Airborne = 32, NoMechanicalPath = 64, PowerLimit = 128, DirectionGate = 256,
}
```

### 3.2 定义类（纯数据，显式单位）

```csharp
public sealed class ElectricMotorDefinition {
    public string Id = "dev-central";       // 参数来源标签，随 profile 记录
    public float PeakTorqueNm = 2400f;      // motor shaft
    public float ContinuousTorqueNm = 1600f;
    public float PeakPowerKw = 250f;
    public float MaxSpeedRpm = 6000f;
    public float InertiaKgM2 = 1.2f;
    public float DriveEfficiency = 0.94f;   // motor+inverter, 驱动方向（DC→mech 乘它）
    public float RegenEfficiency = 0.92f;   // 回收方向（mech→DC 乘它）
    public float TorqueResponseTauSeconds = 0.08f;
    public float IdleElectronicsKw = 0.25f; // 控制器上电损耗（无扭矩也耗）
    public float StandstillLossKwAtPeak = 1.2f; // 零速大扭矩铜耗/逆变器损耗（∝(T/PeakT)²）
    public float ThermalCapacityKjPerKelvin = 40f;
    public float CoolingKwPerKelvin = 0.35f;
    public float AmbientTempC = 25f;
    public float DerateStartC = 100f;
    public float DerateEndC = 130f;         // 达到此温度可用扭矩/功率 = 0
    public float MaxRegenTorqueNm = 2400f;   // motor shaft
}

public sealed class BatteryDefinition {
    public string Id = "dev-pack";
    public float UsableCapacityKwh = 350f;  // 可用能量窗口
    public float InitialSoc = 0.90f;
    public float MinOperatingSoc = 0.05f;   // 能量策略边界（窗口外的保留量用能量表示）
    public float MaxOperatingSoc = 0.98f;
    public float MaxDischargePowerKw = 300f; // 电池端（DC）功率
    public float MaxChargePowerKw = 200f;
    public float DischargeEfficiency = 0.97f;
    public float ChargeEfficiency = 0.97f;
    public float ThermalCapacityKjPerKelvin = 2000f;
    public float CoolingKwPerKelvin = 0.6f;
    public float AmbientTempC = 25f;
    public float DischargeDerateStartC = 45f;
    public float DischargeDerateEndC = 60f;
    public float ChargeDerateStartC = 40f;
    public float ChargeDerateEndC = 55f;
    public float ChargeDerateStartLowC = 0f;   // 低温充电降额
    public float ChargeDerateEndLowC = 10f;
}

public sealed class HighVoltageDefinition {
    public float PrechargeSeconds = 0.7f;
    public float ReadySeconds = 1.0f;
    public float ShutdownSeconds = 0.3f;
    public float FaultResetSeconds = 3f;
    public float PlugEngageSeconds = 1.5f;
    public float PlugReleaseSeconds = 0.8f;
}

public sealed class AccessoryDefinition {
    public float SteadyLowVoltageKw = 0.6f;   // 低压负载 + DC-DC 等效
    public float PowerSteeringKw = 2.2f;
    public float HvacKw = 5.0f;
    public bool HvacAlwaysOn;
    public float CoolingFanBaseKw = 0.8f;
    public float CoolingFanPerKelvinKw = 0.06f; // 高于环境温度每 K 的风扇功率
    public float AirCompressorKw = 3.5f;      // 电动空压机电机侧（DC）
    public float CompressorOnPressureBar = 7.4f;  // 低于此压力请求补气
    public float CompressorOffPressureBar = 8.1f; // 达到此压力停机（迟滞）
    public bool CompressorRequiresHv = true;
}

public sealed class ElectricDrivetrainDefinition {
    public float ReductionRatio = 6.2f;        // motor → axle (fixed)
    public float DriveEfficiency = 0.96f;      // 减速器/差速器驱动方向
    public float RegenEfficiency = 0.95f;      // 回收方向
    public int DrivenAxleCount = 1;
    public float WheelRadiusM = 0.52f;
}

public sealed class TractionControlDefinition {
    public float MaxTorqueSlopeNmPerSecond = 8000f;
    public float CreepTorqueNm = 400f;         // D 挡低速蠕行（电机轴）
    public float CreepFullTorqueSpeedMs = 1.0f;
    public float CreepMaxSpeedMs = 3.5f;
    public float DirectionChangeMaxSpeedMs = 0.5f; // 超过则 D/R 切换不输出扭矩
    public float RegenCoastTorqueNm = 700f;    // 松电门回收（电机轴）
    public float RegenPedalTorqueNm = 2400f;   // 制动踏板映射到回收
    public float RegenBlendStartFraction = 0.0f;
    public float RegenBlendFullFraction = 0.7f;
    public float RegenMinSpeedMs = 1.5f;
    public float RegenFadeSpeedMs = 4.0f;      // 低于该速度按线性衰减
    public float MaxRegenPowerKw = 200f;
}

public sealed class ChargingDefinition {
    public float MaxChargePowerKw = 150f;
    public float PlugInSeconds = 2.0f;
    public float PlateauSoc = 0.8f;            // CC 到该 SOC 后开始下降
    public float CutoffSoc = 0.98f;
    public float TaperExponent = 1.6f;
}

public sealed class ElectricPowertrainDefinition {
    public PowertrainKind Kind = PowertrainKind.BatteryElectric;
    public ElectricMotorDefinition Motor = new();
    public BatteryDefinition Battery = new();
    public HighVoltageDefinition HighVoltage = new();
    public AccessoryDefinition Accessories = new();
    public ElectricDrivetrainDefinition Drivetrain = new();
    public TractionControlDefinition Traction = new();
    public ChargingDefinition Charging = new();
    public float BatteryMassKg = 2000f;        // 由装配层决定是否计入整车质量
    public float MotorMassKg = 350f;
    public string SourceNote = "project-dev-profile"; // 参数来源/标定说明，随快照输出
}
```

### 3.3 步输入 / 提案 / 执行反馈 / 步末结果

```csharp
public struct PowertrainStepRequest {
    public long StepIndex;
    public float Dt;
    public float Throttle;                  // 0..1
    public float BrakePedal;                // 0..1
    public DriveSelector Selector;
    public bool ParkingBrakeEngaged;
    public bool DoorOpen;                   // 门未关闭（联锁）
    public bool ChargingPlugInserted;
    public bool PowerOnRequested;
    public bool PowerOffRequested;
    public bool Grounded;                   // 全车有接地（一拍延迟，来自上一物理步）
    public float ForwardSpeedMs;
    public float DrivenAxleAngularVelocityRadPerSec; // 驱动桥平均角速度，前进为正
    public bool AbsActive;
    public bool ShiftInProgress;
    public bool MechanicalPathEngaged;       // Kgear/C0 后的机械路径（混动；纯电 = 挡位啮合）
    public float AmbientTempC;
    public float ReservoirPressureBar;
    public bool CompressorPowerAvailable;   // 由调用方决定；纯电 = HV Ready
    public bool HvacOn;
    public bool Paused;                     // dt<=0，不推进
}

public sealed class PowertrainProposal {
    public long StepIndex;
    public float MotorTorqueNm;             // 提案：驱动正扭矩（电机轴），已含方向符号
    public float RegenTorqueNm;             // 提案：回收扭矩幅值（电机轴，>=0，方向由执行层按轮速取反）
    public float TargetMotorTorqueNm;
    public float MaxDriveTorqueNm;          // 当前可用边界（含温度/SOC/转速）
    public float MaxRegenTorqueNm;          // 当前可用回收边界（含温度/SOC/转速/ABS）
    public float MotorRpm;
    public float MotorAngularVelocityRadPerSec;
    public float BatterySoc;
    public float BatteryEnergyKwh;
    public float BatteryTempC;
    public float MotorTempC;
    public float AuxLoadKw;
    public float CompressorKw;
    public bool CompressorRunning;
    public bool DrivePermitted;
    public bool Ready;
    public HighVoltageState HvState;
    public TorqueLimitReason DriveLimit;
    public RegenLimitReason RegenLimit;
    public float ChargerPowerKw;            // 本步充电机可提供（DC）
}

public struct WheelExecutionFeedback {
    public int WheelIndex;
    public bool Driven;
    public float WheelAngularVelocityRadPerSec;
    public float MotorDriveWorkJ;           // 电机轴机械功（驱动方向，正）
    public float MotorRegenWorkJ;           // 电机轴机械功（回收方向，正=被电机吸收）
    public float FrictionBrakeWorkJ;        // 摩擦制动消耗的机械能（正）
    public float ParkingBrakeWorkJ;
    public float RollingResistanceWorkJ;
    public float ResidualJ;                 // 轮速校正/滑移等未归因残差（审计用）
    public float RealizedRegenTorqueNm;
    public float RealizedDriveTorqueNm;
}

public sealed class PowertrainExecution {
    public long StepIndex;
    public bool Airborne;
    public List<WheelExecutionFeedback> Wheels = new();
    public float MotorDriveWorkJ;           // 全车汇总（电机轴）
    public float MotorRegenWorkJ;
    public float MotorGeneratorWorkJ;       // P2：发电吸收（电机轴，正 = 吸收，经回收效率送入母线）
    public float MotorCrankWorkJ;           // P2：起动作功（电机轴，正 = 输出给发动机，经驱动效率取电）
    public float MotorSpeedRadPerSec;       // 步内平均电机角速度（用于零速损耗）
    public float AverageMotorTorqueNm;
}

public sealed class PowertrainStepResult {
    public long StepIndex;
    public bool Accepted;
    public HighVoltageState HvState;
    public bool Ready;
    public bool DrivePermitted;
    public float BatterySoc;
    public float BatteryEnergyKwh;
    public float BatteryTempC;
    public float MotorTempC;
    public float MotorRpm;
    public float MotorTorqueNm;
    public float MotorMechanicalPowerKw;    // 正 = 驱动对外作功；负 = 回收吸收
    public float MotorDcPowerKw;            // 正 = 从母线取电
    public float AuxPowerKw;
    public float CompressorPowerKw;
    public float ChargerPowerKw;
    public float GeneratorPowerKw;          // 混动：发电送入母线（正）
    public float CrankPowerKw;              // 混动：起动机取电（正 = 从母线取电）
    public float GeneratorWorkKwh;
    public float CrankWorkKwh;
    public float TerminalPowerKw;           // P_terminal
    public float BatteryStorePowerKw;       // 正 = 放电
    public float UnfulfilledDriveTorqueNm;
    public float UnfulfilledRegenTorqueNm;
    public float UnfulfilledEnergyKwh;
    public float RegenBrakeWorkKwh;
    public float DriveWorkKwh;
    public float LossKwh;
    public float EnergyResidualKwh;         // 审计：端子能量 − 机械功 − 消耗/存储
    public TorqueLimitReason DriveLimit;
    public RegenLimitReason RegenLimit;
    public float RangeKmEstimate;           // 最近平均能耗估算（0 表示不可用）
    public float DistanceTravelledM;
}
```

### 3.4 模型类（可独立实例化测试）

```csharp
public sealed class BatteryModel {
    public BatteryModel(BatteryDefinition definition);
    public float Soc { get; }
    public float EnergyKwh { get; }        // 可用窗口内能量
    public float TemperatureC { get; }
    public float AvailableDischargePowerKw { get; }
    public float AvailableChargePowerKw { get; }
    public float TotalDischargedKwh { get; }
    public float TotalChargedKwh { get; }
    public float TotalLossKwh { get; }
    // 端子功率 >0 = 电池放电；返回实际兑现的端子功率（受能量窗口、SOC 策略、温度、功率上限）
    public float Step(float dt, float terminalPowerKw, out float storePowerKw, out float unfulfilledKwh);
    public bool TryApplyExternalEnergyKwh(float energyKwh, out float unfulfilledKwh); // 充电机/外部补能（正=入电）
    public void Reset(float soc, float temperatureC);
}

public sealed class ElectricMotorModel {
    public ElectricMotorModel(ElectricMotorDefinition definition);
    public float TemperatureC { get; }
    public float TorqueNm { get; }          // 当前电机轴扭矩
    public float SpeedRadPerSec { get; }
    public float MaxDriveTorqueNm { get; }
    public float MaxRegenTorqueNm { get; }
    // 返回本步可实现扭矩；driveRequest 正 = 驱动，regenRequest 正 = 回收幅值
    public void Step(float dt, float speedRadPerSec, float driveRequestNm, float regenRequestNm,
                     float derateFactor, out float driveTorqueNm, out float regenTorqueNm);
    public float MechanicalPowerKw(float torqueNm, float speedRadPerSec);
    public float DcPowerKw(float torqueNm, float speedRadPerSec); // 正 = 取电
    public float LossKw(float torqueNm, float speedRadPerSec);
    public void AddLossKj(float lossKj, float dt);
    public void Cool(float dt, float ambientTempC, float extraCoolingKw = 0f);
}

public sealed class HighVoltageController {
    public HighVoltageController(HighVoltageDefinition definition);
    public HighVoltageState State { get; }
    public float PrechargeFraction { get; }
    public bool Charging { get; }
    public void Step(float dt, bool powerOnRequested, bool powerOffRequested,
                     bool chargingPlugInserted, bool fault, bool paused);
    public void TriggerFault(string reason);
    public bool DrivePermitted => State == HighVoltageState.Ready;
}
```

`ElectrifiedPowertrainController`（BEV 门面）：

```csharp
public sealed class ElectrifiedPowertrainController {
    public ElectrifiedPowertrainController(ElectricPowertrainDefinition definition);
    public ElectricPowertrainDefinition Definition { get; }
    public BatteryModel Battery { get; }
    public ElectricMotorModel Motor { get; }
    public HighVoltageController Hv { get; }
    public PowertrainStepResult? LastResult { get; }
    public float EnergyKwh { get; }
    public float Soc { get; }
    public float DistanceTravelledM { get; }
    public float RangeKmEstimate { get; }

    // 阶段 1–2：HV/附件/温度/电机边界 + 驱动/回收提案。不扣驱动能量。
    public PowertrainProposal BeginStep(in PowertrainStepRequest request);
    // 阶段 5–6：执行反馈结算（按实际轮端作功），每个 StepIndex 只接受一次；重复/过期返回 Accepted=false。
    public PowertrainStepResult CommitStep(in PowertrainExecution execution);
    // 充电枪/外部补能单独入口（Charging 状态由 BeginStep 推进）
    public void ApplyExternalCharging(float dt, in PowertrainStepRequest request);
}
```

规则：

- `BeginStep` 内推进 HV 状态机、附件功率（空压机迟滞）、电机温度、充电机功率；**不**扣电。
- `CommitStep` 用 `MotorDriveWorkJ`/`MotorRegenWorkJ` 计算电机机械功率与 DC 侧功率，按 §4 结算电池能量；同一步重复调用返回 `Accepted=false` 且不重复扣电。
- 回收只在 `request.Grounded && MechanicalPathEngaged && !AbsActive` 且 SOC/温度允许时非零；`Airborne` 执行反馈中的回收作功必须为 0 且不产生回充。
- 回收方向由执行层按实际轮速取反（`T×ω ≤ 0`），核心只接受非负回收幅值。

### 3.5 混动（P2）契约

```csharp
public sealed class HybridDefinition : ElectricPowertrainDefinition {  // 复用电池/电机/HV/附件
    public float EngineIdleRpm = 600f;
    public float EngineStartRpm = 500f;
    public float EngineStartSeconds = 0.7f;
    public float EngineStopSeconds = 0.5f;
    public float EngineCrankTorqueNm = 700f;
    public float EngineInertiaKgM2 = 2.5f;
    public float C0CapacityNm = 1800f;
    public float SocStartEngineBelow = 0.55f;
    public float SocStopEngineAbove = 0.70f;
    public float SocForceStartBelow = 0.22f;
    public float MinEngineRunSeconds = 60f;
    public float MinEngineOffSeconds = 10f;
    public float EngineStartMinSpeedMs = 0f;      // 起动条件：车速低于该值可不看路面负载
    public float AssistSocFloor = 0.25f;
    public float ChargeSocCeiling = 0.85f;
    public float AmtShiftSeconds = 0.45f;
    public float AmtTorqueRampSeconds = 0.6f;
}

public enum HybridToggle { None = 0, StartEngine = 1, StopEngine = 2, Shift = 3 }

public struct HybridInput {
    public float dt; public float Throttle; public float BrakePedal;
    public float ForwardSpeedMs; public float DrivenAxleAngularVelocityRadPerSec;
    public float Soc; public float AuxLoadKw; public float ReservoirPressureBar;
    public bool Grounded; public bool AbsActive; public bool DoorOpen;
    public bool ChargingPlugInserted; public bool Parked; public bool HvacOn;
    public float MotorTempC; public float EngineRpm; public bool EngineRunning;
    public int MechanicalGear; public bool ShiftInProgress;
}

public sealed class HybridSupervisor {
    public HybridSupervisor(HybridDefinition definition);
    public HybridMode Mode { get; }
    public bool EngineStartRequested { get; }
    public bool EngineStopRequested { get; }
    public float EngineTorqueFraction { get; }   // 共同轴目标份额 [0,1]
    public float MotorAssistTorqueNm { get; }
    public float GeneratorTorqueNm { get; }      // 发电负载（电机轴，负=发电）
    public bool C0Engaged { get; }
    public float C0SlipTarget { get; }
    public bool AmtShiftRequested { get; }
    public void Step(in HybridInput input);
}
```

混动执行顺序：`HybridSupervisor.Step` → 发动机启停/共同轴扭矩分配 → C0 滑摩/接合 → AMT 断扭 → 轮端。起动反扭矩必须计入电机轴并扣实际作功能量；C0 分离仍允许电驱；`MechanicalPathEngaged == false` 时电机到轮端驱动/回收必须为 0。

## 4. 能量结算（唯一公式）

以电池端放电为正：

```
P_terminal = Σ P_motor_dc + P_aux + P_standstill − P_generator_dc − P_charger_dc
P_store    = P_terminal >= 0 ? P_terminal / η_discharge : P_terminal × η_charge
E_next     = E_now − P_store × dt / 3600
```

- 每个损耗只扣一次：电机/逆变器损耗在 `P_motor_dc` 与 `P_mech` 的差额里；减速器损耗在轮端 → 电机轴换算出；电池损耗在 `P_terminal → P_store` 的差额里；附件是真实负载。
- 先按功率/本步剩余能量边界裁剪并回报 `Unfulfilled*`，最后夹取只处理浮点误差。
- `EnergyResidualKwh` = 端子能量 − 机械功 − 损耗 − 电池存储变化，验收 |residual| ≤ 1e-6 kWh 量级。
- 回收只按**轮端实际执行的回收作功**入账；全车离地、ABS 介入退出、SOC 满、低温/过热、低速退出时不得凭提案回充。

## 5. Godot 集成契约（P1/P2）

### 5.1 `VehicleController` 每步顺序（新能源分支）

```
1. 输入/门联锁（现有）
2. Electric.BeginStep(request)            // HV/附件/温度/电机边界/驱动与回收提案
3. diesel: _powertrain.Update(...)        // 旧分支不变；纯电不创建
4. _brakes.Update(..., compressorAvailable: Electric.CompressorRunning)  // 气压 + 电动空压机
5. Electric.BlendBrakes(...)              // 按轴荷/分工把回收叠加到驱动轮，摩擦制动相应减少
6. DrivingSystems.Update(...)             // ABS/ASR；ABS 介入的驱动轮先退出回收
7. 全车离地清零驱动（现有）
8. foreach wheel.Step(...)                // 执行 + 记录分来源作功反馈
9. Electric.CommitStep(wheel feedback)    // 实际作功 → 电机轴功 → AC/DC/电池；发布快照
10. 反倾杆/重量转移/气动/遥测/灯光/音频（现有）
```

`Electric` 与旧 `Powertrain` 互斥；`VehicleController` 暴露 `public ElectricPowertrain? Electric { get; }` 与 `public HybridPowertrain? Hybrid { get; }`（P2）。消费者统一先读 `Electric?.Snapshot`，再退回旧 `Powertrain`。

### 5.2 轮端账本（`WheelController` 窄扩展）

- 新增 `public float RegenTorque`（>=0，独立于 `BrakeTorque`）；执行时合成阻转扭矩 = `BrakeTorque + RegenTorque`。
- 新增执行反馈：`ExecutedRegenTorque`、`ExecutedDriveTorque`、`RegenWorkJ`、`DriveWorkJ`、`FrictionBrakeWorkJ`、`ParkingBrakeWorkJ`、`RollingResistanceWorkJ`、`ResidualWorkJ`。
- 作功按步内实际角位移计算（`Work = ∫T·dθ`）；过零截断时按请求比例分摊到摩擦/回收/驻车来源；轮速校正/滑移产生的差额记入 `ResidualWorkJ`，**不得**成为回充来源。
- 全车离地时驱动/回收扭矩必须为 0，反馈作功也为 0。

### 5.3 制动与 ABS

- 摩擦制动仍是 `BrakeTorque`；回收是独立账本，首版经 `RegenTorque` 进入同一轮求解器，不塞进 `MotorTorque`。
- 回收只在驱动轴、`MechanicalPathEngaged`、非 ABS 介入时可用；ABS 介入的驱动轮本步 `RegenTorque = 0`，由 ABS 调节的摩擦通道接管，**不得**事后补回被禁止的摩擦制动力。
- 回收在低速平滑退出、零速前归零；倒车/溜车方向回收必须满足 `T×ω ≤ 0`，不得跨零速变成驱动。
- 制动协调记录：目标制动力、回收实际、摩擦实际、接管 jerk（遥测输出，验收看量级）。

### 5.4 电动空压机

- `BrakeController` 新增 `SetCompressorPowerAvailable(bool)`、`CompressorActive`、`CompressorPowerKw`；气压低于 `CompressorOnPressureBar` 且供电可用才运行补气，达到 `CompressorOffPressureBar` 停机；无 HV/低压时不再补气，已储气仍可用，失压由弹簧驻车处理。
- 空压机功率计入附件负载（由 `Electric.BeginStep` 统一扣电），不得「只补气不耗电」。

### 5.5 仪表/遥测/灯光/声音（只读）

`VehicleDashboardData` 新增：`PowertrainKind`、`HighVoltageState`、`Ready`、`Charging`、`Soc`、`BatteryEnergyKwh`、`BatteryTempC`、`MotorTempC`、`MotorRpm`、`MotorTorqueNm`、`DrivePowerKw`、`RegenPowerKw`、`AuxPowerKw`、`ChargerPowerKw`、`AvailableDrivePowerKw`、`DriveLimitReason`、`RegenLimitReason`、`UnfulfilledDriveTorqueNm`、`RangeKmEstimate`、`HybridMode`、`EngineRunState`、`MechanicalGear`。
- 刹车灯：`Lights` 在 `Input.Brake`/手刹之外，读实际回收制动效果（`Electric.BrakeLampActive`，由回收实际扭矩/减速度决定，策略显式）；自然滑行减速不点灯。
- 声音：纯电不播放柴油怠速（现有 Loader 已按 `Preset.Engine != null` 挂载，纯电 profile 必须 `Engine == null`）；P3 增加电机层，读取步末电机转速/扭矩。

### 5.6 Godot 适配器 API（消费者与验收场景依赖这些名字）

```csharp
namespace BusDriver.Vehicle;

/// <summary>BEV adapter: owns the core ElectrifiedPowertrainController + axle differentials.
/// One instance per vehicle. Created by VehicleController when Preset.Electrified != null and Kind == BatteryElectric.</summary>
public sealed class ElectricPowertrain {
    public ElectricPowertrain(VehiclePreset preset, IReadOnlyList<VehicleAxle> axles);

    public ElectricPowertrainDefinition Definition { get; }
    public PowertrainStepResult? Snapshot { get; }   // last accepted CommitStep result

    // ---- live state (safe to read every frame by HUD/telemetry/lights/audio) ----
    public bool Ready { get; }
    public HighVoltageState HvState { get; }
    public bool Charging { get; }
    public float Soc { get; }
    public float EnergyKwh { get; }
    public float BatteryTempC { get; }
    public float MotorTempC { get; }
    public float MotorRpm { get; }
    public float MotorTorqueNm { get; }
    public float DrivePowerKw { get; }          // motor mechanical, positive = driving
    public float RegenPowerKw { get; }          // motor mechanical, positive = absorbing
    public float AuxPowerKw { get; }
    public float ChargerPowerKw { get; }
    public float AvailableDrivePowerKw { get; }
    public float RangeKmEstimate { get; }
    public float DistanceTravelledM { get; }
    public TorqueLimitReason DriveLimit { get; }
    public RegenLimitReason RegenLimit { get; }
    public float UnfulfilledDriveTorqueNm { get; }
    public bool CompressorRunning { get; }
    public float CompressorPowerKw { get; }
    public bool BrakeLampActive { get; }        // actual regen braking effect (not mere coasting)
    public float RegenBrakeTorqueNm { get; }    // applied regen at the driven axle(s), Nm at wheels
    public bool ChargePlugInserted { get; }
    public bool PowerOnRequested { get; }

    public void SetChargePlugInserted(bool inserted);
    public void SetPowerRequested(bool on);
    /// <summary>Resets runtime state (SOC reset to InitialSoc, temps to ambient, timers cleared).</summary>
    public void Reset();

    // ---- called by VehicleController in the documented order ----
    public void BeginStep(VehicleController vehicle, float dt);
    public void BlendServiceBrakes(VehicleController vehicle, float dt); // after BrakeController, before DrivingSystems
    public void CommitStep(VehicleController vehicle, float dt);          // after every wheel.Step
}

/// <summary>P2: parallel AMT hybrid adapter (engine + motor on the common shaft, C0 + AMT).</summary>
public sealed class HybridPowertrain {
    public HybridPowertrain(VehiclePreset preset, IReadOnlyList<VehicleAxle> axles);
    public HybridDefinition Definition { get; }
    public PowertrainStepResult? Snapshot { get; }

    // ---- hybrid-specific live state ----
    public HybridMode Mode { get; }
    public EngineRunState EngineState { get; }
    public bool EngineRunning { get; }
    public float EngineRpm { get; }
    public float EngineTorqueNm { get; }
    public float EnginePowerKw { get; }
    public int MechanicalGear { get; }
    public bool C0Engaged { get; }
    public float C0Slip { get; }
    public float GeneratorPowerKw { get; }
    public float CrankPowerKw { get; }

    // ---- shared live state (same names as ElectricPowertrain) ----
    public DriveSelector Selector { get; }
    public bool Ready { get; }
    public HighVoltageState HvState { get; }
    public bool Charging { get; }
    public float Soc { get; }
    public float EnergyKwh { get; }
    public float BatteryTempC { get; }
    public float MotorTempC { get; }
    public float MotorRpm { get; }
    public float MotorTorqueNm { get; }
    public float DrivePowerKw { get; }
    public float RegenPowerKw { get; }
    public float AuxPowerKw { get; }
    public float ChargerPowerKw { get; }
    public float AvailableDrivePowerKw { get; }
    public float RangeKmEstimate { get; }
    public float DistanceTravelledM { get; }
    public TorqueLimitReason DriveLimit { get; }
    public RegenLimitReason RegenLimit { get; }
    public float UnfulfilledDriveTorqueNm { get; }
    public bool CompressorRunning { get; }
    public float CompressorPowerKw { get; }
    public bool BrakeLampActive { get; }
    public float RegenBrakeTorqueNm { get; }
    public bool ChargePlugInserted { get; }
    public bool PowerOnRequested { get; }

    public void SetChargePlugInserted(bool inserted);
    public void SetPowerRequested(bool on);
    /// <summary>Debug/test hook: clamp and set the battery SOC (0..1) and reseed the core battery state.</summary>
    public void SetBatterySoc(float soc);
    /// <summary>Debug/test hook: force the mechanical gear (0 = neutral) for C0/Kgear path tests.</summary>
    public void SetMechanicalGear(int gear);
    public void Reset();
    public void BeginStep(VehicleController vehicle, float dt);
    public void BlendServiceBrakes(VehicleController vehicle, float dt);
    public void CommitStep(VehicleController vehicle, float dt);
}
```

`HybridPowertrainPreset`（Godot Resource，`ElectrifiedPowertrainPreset` 的子类，`Kind = ParallelHybrid`）：基类字段 + 发动机/C0/SOC 阈值/AMT 字段（与核心 `HybridDefinition` 同名），`ToHybridDefinition()`、`Validate(out error)`（含基类校验）。

`EngineComponent`（P2 扩展，柴油路径默认行为不变）：`EngineRunState RunState`（柴油=Running 语义）、`RequestStart()`/`RequestStop()`、`StepHybrid(throttle, targetRpm, dt)`（Off → Cranking（曲轴被拖转，输出=拖曳/摩擦）→ Running（原外特性逻辑）→ Stopping（断油降转）→ Off），C0 滑摩/接合与起动反扭矩由 `HybridPowertrain` 计算并通过执行反馈结算能量。

`VehicleController` additions:

```csharp
public ElectricPowertrain? Electric { get; private set; }
public HybridPowertrain? Hybrid { get; private set; }
public bool IsElectrified => Electric != null || Hybrid != null;
/// <summary>D/N/R selector (EV adapter). Tests/gameplay may set it directly; the adapter also moves it
/// from Input.ShiftUp (toward D) / Input.ShiftDown (toward R) edges. A Drive<->Reverse change above the
/// profile's direction-change speed must not produce torque (the traction controller gates it).</summary>
public DriveSelector Selector { get; set; }
/// <summary>true = cabin HVAC load requested (forwarded into PowertrainStepRequest.HvacOn;
/// profile Accessories.HvacAlwaysOn forces it on regardless).</summary>
public bool HvacOn { get; set; }
public void SetChargePlugInserted(bool inserted);        // forwards to Electric/Hybrid
public void SetPowertrainPowerRequested(bool on);        // forwards (HV power on/off request)
```

- `_Ready` creates `Hybrid` when `Preset.Electrified != null && Preset.Electrified.Kind == ParallelHybrid` (requires `Preset.Engine != null`), `Electric` when `Kind == BatteryElectric`; invalid profile → `GD.PushError` and no powertrain (never silently diesel).
- Diesel branch unchanged when `Preset.Electrified == null`.
- `VehiclePreset.Mass` includes the profile masses added once by the assembly layer (loader/factory), not by the adapter.

### 5.7 车型装配

- `VehiclePreset` 新增 `[Export] public ElectrifiedPowertrainPreset Electrified;`。
- `ElectrifiedPowertrainPreset`（Godot Resource）只含与核心定义同名的可导出字段 + `ToDefinition()` + `Validate(out string error)`（缺电池/电机参数报配置错误，不静默降级柴油）。
- 开发替代车：`VehiclePresetFactory.BatteryElectricCityBus2Axle()`、`VehiclePresetFactory.ParallelHybridCityBus2Axle()`；`VehicleLoader.LoadFromSii(..., ElectrifiedPowertrainPreset? electrified = null)` 在 legacy 合并后显式应用并校验。
- `VehicleLoader`/`VehiclePhysicsBridge` 两条装配路径都必须能带上 profile；`MapDriveTestScene`/`RouteDriveTestScene` 通过 `BUSDRIVER_POWERTRAIN=bev|hybrid|diesel` 选择开发 profile（默认柴油，显式日志）。
- 纯电 profile：`Preset.Engine = null`，不创建柴油 `Powertrain`/变矩器/离合；`Transmission` 仅作为固定减速比占位语义，实际减速比来自 `Drivetrain.ReductionRatio`。
- 电池质量：profile 的 `BatteryMassKg` 计入整车质量一次（装配层加到 `Preset.Mass`），不得与现有车身质量重复。

### 5.8 数据驱动车型配置（config/ 覆盖层，P3 追加）

除 Inspector/代码 profile 外，动力类型现在可以**从数据文件按车辆绑定**，无需改代码或环境变量。base 游戏数据保持只读、原版 SII 定义不被修改。

- **挂载**：`GameDataMount` 把项目 `config/` 目录作为**最低优先级** VFS 层挂入（base 与 mods 优先；同路径冲突时游戏数据胜出）。目录发现顺序：`GamePaths.ConfigPathOverride`（GameBootstrap 设为 `res://config`）→ `BUS_DRIVER_CONFIG` → `./config` → `{exe}/config` → `{exe}/../config`；都不存在时行为与以前完全一致。
- **目录布局**：
  - `config/powertrain/profiles.json`：动力 profile 目录（JSON，核心解析、无 IO）。
  - `config/vehicle/driveable/*.sii`：可选的**增量**车辆定义（例如 `bydbus2.sii` 复用 bydbus 车身）。
- **绑定优先级**（`VehicleLoader.TryResolveElectrifiedProfile`）：调用方显式传入的 profile（开发场景 / `BUSDRIVER_POWERTRAIN`）＞ 目录绑定（`vehicle_path` ＞ `vehicle_unit` ＞ `vehicle_stem`）＞ 无绑定 → 原版柴油链。绑定只影响列出的车辆；其他车辆与以前逐字节一致。
- **目录 JSON 结构**（`schema_version: 1`；snake_case；允许 `//` 注释与尾逗号）：
  ```json
  {"schema_version":1,"profiles":[
    {"id":"bydbus1-bev","kind":"battery_electric",
     "vehicle_path":"vehicle/driveable/bydbus1.sii","vehicle_unit":"vehicle.bydbus1","vehicle_stem":"bydbus1",
     "display_name":"BYD Bus 1 (Battery Electric)","source_note":"...",
     "motor":{"peak_torque_nm":2200,"peak_power_kw":250,"max_speed_rpm":6000},
     "battery":{"usable_capacity_kwh":350,"initial_soc":0.90,"max_discharge_power_kw":300,"max_charge_power_kw":200},
     "drivetrain":{"reduction_ratio":6.2},"traction":{"...":0},"charging":{"...":0},
     "battery_mass_kg":2000,"motor_mass_kg":350},
    {"id":"bydbus2-hybrid","kind":"parallel_hybrid","vehicle_path":"vehicle/driveable/bydbus2.sii",
     "display_name":"BYD Bus 2 (Parallel Hybrid)", "...": "definition fields (同上)",
     "engine_idle_rpm":600,"engine_start_rpm":500,"engine_start_seconds":0.7,"engine_stop_seconds":0.5,
     "engine_crank_torque_nm":550,"engine_inertia_kg_m2":2.5,"c0_capacity_nm":1200,
     "soc_start_engine_below":0.35,"soc_stop_engine_above":0.55,"soc_force_start_below":0.15,
     "min_engine_run_seconds":45,"min_engine_off_seconds":10,"engine_start_min_speed_ms":0,
     "assist_soc_floor":0.25,"charge_soc_ceiling":0.70,"amt_shift_seconds":0.45,"amt_torque_ramp_seconds":0.6}
  ]}
  ```
  省略的字段保留核心定义的标定默认值；每个 profile 必须有非空 `id`、`kind`（`battery_electric`/`parallel_hybrid`）和至少一个绑定键；同一绑定键/同一 id 重复是配置错误（不做 first-wins）。`display_name` 覆盖装配层自动追加的 `[BEV]`/`[HYBRID]` 名称。
- **车辆 SII 覆盖**：`config/vehicle/driveable/bydbus2.sii` 是标准 `SiiNunit` 文档（`driveable_vehicle_data` + `engine_data` + `transmission_data`，共 3 个单元），复用 bydbus 的 PMD/PMC/wheel/camera 资源，只提供混动专用的发动机与 6 挡 AMT 传动。base 文件不变；原版游戏不读取本项目 `config/`，所以原版逻辑不受影响；模组/工具可按原版 SII 语法读取该文件。
  - **SII 解析兼容注意**：旧版扫描器用「body 花括号前最后一个 `:`」推导 unit 类名，注释会被拼进类名（有注释的 unit 头直接变成 unknown class，`vehicle/driveable/velven1.sii` 即因此加载失败）。2026-11-15 起 `SiiNunit` 按 SCS 标准（`#`、`//`、`/* ... */`，字符串外任意位置；`@include` 预处理器）先做词法剥离/展开再解析，`SiiNunit {` 与 unit 之间、两个 unit 之间以及行尾的注释都不再影响类名/字段。回归：`--sii-parser-tests`（含注释、include、velven1 实文件）与 `--mission-tests`/`--save-tests`/`--route-session-tests`。
- **绑定/验证失败行为**：目录缺失/无法读取 → 仅打印一行日志，车辆继续走柴油；目录 JSON 非法/某个 profile 非法 → 打印 id 限定的配置错误（`catalog '<source>': profile '<id>': ...`），**不绑定**（车辆回退柴油，但错误是显式可见的）；如果目录有效但某车辆的 runtime preset 校验失败，则该车辆加载直接失败（绝不静默柴油）。
- **选择方式**：调试控制台 `vehicle list` 会列出 config 覆盖层里的 `bydbus2`，`vehicle bydbus1` / `vehicle bydbus2` 切换即可；MapDrive/RouteDrive 通过任务/控制台选择车辆时自动按目录绑定；`BUSDRIVER_POWERTRAIN=diesel|bev|hybrid` 仍可强制覆盖目录（调试用）。
- **与原版逻辑的兼容边界**：基础 SII 文件的读取/合并路径未改（`SiiNunit`、`VehiclePresetBuilder` 的 legacy 标定、柴油 `Powertrain`）；`config/` 是纯增量层且优先级最低；未绑定车辆行为不变（回归 `VehicleDynamicsTest` 8/8、`VehicleSystemsTest` 40 checks 保持）。

### 5.9 可选择的 VVVF 电驱与声音（P4）

动力拓扑仍是 `battery_electric` / `parallel_hybrid`；VVVF 只是**驱动模型 + 声音后端**的选择，不是新能源类型。两个维度独立：

- `motor.drive_model`：`generic`（既有 PMSM 类效率模型）或 `im_vvvf`（异步电机 + 简化平均 V/f）。
- `audio_model`：`generic`（既有 `ElectricMotorFallbackSynth`）或 `vvvf`（`VvvfMotorSynth`）。

**配置位置**：`config/powertrain/profiles.json`（VFS 最低优先级层）。`bydbus1-bev` / `bydbus2-hybrid` 保持 generic；新增 `bydbus3-vvvf` 绑定 `config/vehicle/driveable/bydbus3.sii`（复用 bydbus 车身），`drive_model=im_vvvf`、`audio_model=vvvf`、`motor.induction.*` 为平均模型参数。

**驱动物理近似**（`src/core/vehicle/powertrain/InductionMotorVvvfModel.cs`，全部为估计量）：
- f_rotor = |ω|·p/(2π)；滑差 |slip| = clamp(RatedSlip·(Tq/0.6), 0, BreakdownSlip)，驱动为正、回收为负；f_e = f_rotor/(1−slip)（零速附近叠加励磁混合项，保证低速/零速可闻状态）。
- V/f：低于基频 V = Vbase·f_e/fbase；高于基频 V = Vbase（弱磁）；再受估算 DC 母线（0.80–1.10×标称，SOC 轻微缩放）的 0.45 倍上限约束；fluxPu = (V/f_e)/(Vbase/fbase)，钳位。
- 转矩边界 = flux² × 拉出转矩降额（knee 至 BreakdownSlip 线性降到 0），只缩放 `ElectricMotorModel` 的边界/请求；转矩响应、效率、温度、电池结算仍走既有单账本。
- 额外损耗 = 铁耗（∝ f_e^1.5·flux²）+ 开关损耗（∝ carrier/carrier_nominal·currentPu²），进入 `CommitStep` 的 `LossKwh`、终端功率请求和电机热质量；**没有第二份能量账本，也不重复计铜耗**。
- 快照：`PowertrainProposal/Result.Drive` 提供 `ElectricDriveState`（模型、极对数、f_e、slip、电压、磁通、载波、调制、励磁、Load01、电流 + 来源标签、ExtraLossKw）。音频关闭不影响任何驱动物理结果（模型只读配置）。

**声音近似**（`src/core/audio/VvvfMotorSynth.cs` + `config/audio/vvvf.json`）：
- 阶次族（电磁阶次 + 滑差边带）、载波带（f_c ± k·f_e + 带限噪声）、2–4 个结构共振（双二阶带通）、宽带纹理；相位连续、增益/载波平滑、0.45·Fs 抗混叠、软/硬限幅、Render 零分配、确定性。
- 载波模式：固定 / 同步脉冲比 / 分段载波（带迟滞状态机 + 载波斜率限制）；模式与频率来自物理快照，声音不反过来决定载波。
- 牵引/滑行/回收使用不同增益与阶次/边带权重；零速由 `Enabled`/`ExcitationEnabled` 决定（励磁时低电平磁化嗡鸣，关闭时淡出到精确静音），倒车使用 |rpm|（修复既有 generic 合成器倒车静音 bug）。
- 选择优先级：环境变量 `BUSDRIVER_AUDIO_MODEL=generic|vvvf`（调试 A/B）> 车辆 profile 的 `audio_model` > generic；VFS 路径 `audio/vvvf.json`，缺失/非法时用内置默认并记录状态。

**A/B 预听**：`vehicle bydbus1`（generic 电驱+generic 声音）↔ `vehicle bydbus3`（im_vvvf + vvvf 声音）；同一车辆可设 `BUSDRIVER_AUDIO_MODEL=vvvf|generic` 强制切换声音后端。调试显示：`VehicleDebugHud` 的 `MotorAudio:` 行与控制器 debug report（backend/source/drive/f_e/carrier/modulation/slip/flux/excitation/current provenance/underruns/fill%）。

**验收**：`--vvvf-drive-tests`（134 checks）、`--vvvf-audio-tests`（137 checks，含 Goertzel/FFT 频谱、WAV/CSV 导出）、`--vvvf-integration-tests`（137 checks，catalog→controller→snapshot→energy ledger）、`--electric-audio-tests`（20）、`--powertrain-tests`（3921）全部 PASS；`ElectrifiedPowertrainTest` 20/20（E1–E14），E14 = `bydbus3` 配置绑定 + 实际行驶 + 电气快照 + 音频帧；`VehicleAudioTest` 81/81（headless+windowed）。WAV/频谱默认导出到 `recon/vvvf-audio/`（gitignored，`BUSDRIVER_VVVF_ARTIFACT_DIR` 可覆盖）。

## 6. 验收命令与阶段看板

### 6.1 P0

```powershell
dotnet run --project tools/BusDriver.Smoke -- --powertrain-tests   # 新增核心测试，PASS + exit 0
dotnet run --project tools/BusDriver.Smoke                         # 原 Smoke 不回归
dotnet build "Bus Driver.csproj"                                   # 主工程编译（核心层无 Godot）
```

核心测试覆盖（`tools/BusDriver.Smoke/PowertrainCoreTests.cs`，必须全过）：

1. 同一时长恒功率放电/充电在 30/60/120 Hz 与混合 dt 下能量一致（边界：SOC/能量夹取关闭的线性区）。
2. 驱动 + 回收 + 附件 + 充电 + 发电机共同结算；损耗只扣一次；`EnergyResidualKwh` ≈ 0。
3. SOC 上下界/低温/过热降额：无免费输出、无超额入电，`Unfulfilled*` 与实际一致。
4. 零速有限扭矩、超速降扭、正反向效率、静止保持耗电；回收不跨零速加速。
5. HV/充电/门/驻车互锁按仿真 dt 推进；重复 `CommitStep` 被拒绝且不重复扣电。

P0 不包含混动执行模型：`HybridSupervisor` 与混动用例在 P2 加入（见 6.3）。

### 6.2 P1

```powershell
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn   # 柴油 9/9 不回归
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
```

`ElectrifiedPowertrainTest`（`BUSDRIVER_ELECTRIC_TESTS=T1,T2` 跑子集；`BUSDRIVER_ELECTRIC_JSON/CSV` 导遥测；输出 `ElectrifiedPowertrainTest PASS/FAIL` 与 exit 0/1）覆盖：

- E1 BEV 前进加速/最高速/倒车；D/R 安全切换（高速切换无扭矩冲击）。
- E2 制动融合：同一 pedal 下目标减速度/实际减速度/接管 jerk、SOC 回收方向与能量、ABS 介入时回收退出。
- E3 低速回收退出（<1.5 m/s 平滑归零，停稳由摩擦/驻车接管）、倒车回收、坡上倒溜不跨零加速。
- E4 离地门控：整车离地时无驱动/回收，落地后恢复；全车离地不凭提案回充。
- E5 HV/充电/门/驻车联锁：充电插枪时驱动禁止；READY 前无扭矩；开门断油门；驻车保持。
- E6 气压不足 + 电动空压机补气耗电；关闭 HV 后不补气、储气消耗、弹簧驻车。
- E7 附件负载对 SOC 的方向/量级（HVAC/转向/空压机）。
- E8 HUD/遥测/刹车灯/音频读同一快照（纯电无柴油怠速）。
- E9 MapDrive/RouteDrive 装配路径能加载 BEV profile（可用 `BUSDRIVER_POWERTRAIN=bev` 只验证装配与 READY，不跑完整线路）。

### 6.3 P2

- 核心：`HybridSupervisor`（§3.5）+ 核心测试补充：SOC/速度阈值往返无启停/换挡抖动（带最小运行/停机时间）；起动请求、发电负载、C0/Kgear 分离语义对可用驱动/回收的约束。
- `ElectrifiedPowertrainTest` 增加 H1–H6（纯电起步→发动机接合、起动反扭矩/耗能、助力/充电、AMT 换挡断扭、SOC 阈值不抖动、C0/Kgear 分离语义），输出并入同一 PASS/FAIL 或新 `HybridPowertrainTest.tscn`（二选一，文档记录）。
- 回归：T1–T8、VehicleSystemsTest、Smoke 全绿。

### 6.4 P3

- 核心（`task-9`）：`ChargingModel` CC-CV/taper + 温度降额；`ElectrifiedSessionState` 往返序列化（暂停/传送/重生/读档语义）；冷/热环境 HVAC 加热/电池加热/风扇负载；`DepotChargingController` 场站补能状态机；核心测试（充电时间/曲线、30/60/120 Hz 能量一致、环境热负载、存档往返、场站补能）。
- Godot 装配（bev-integration）：`ElectricPowertrain` 必须在充电状态调用 `ApplyExternalCharging` 结算能量（P1 只做了驱动联锁，未入电）；`HybridPowertrain` 同样；`SetChargePlugInserted` + `DepotChargingController` 接线；`VehicleDashboardHud` 显示充电功率/预计充满时间/温度限功率原因。
- 线路层（bev-integration）：`RouteDriveController` 每 tick 从权威快照累计 `EnergyConsumedKwh/RegenKwh/ChargedKwh/SocStart/SocEnd/DistanceKm`（里程用适配器 `DistanceTravelledM`，传送不计）；终点/回库停稳+驻车后自动插枪补能（`BUSDRIVER_ROUTE_DEPOT_CHARGE=0` 可关，默认开启，目标 SOC 可配置），补能完成后可自动拔枪；`RouteDebriefing` 增加能量摘要行；`ElectrifiedSessionState` 写入/读取存档目录 sidecar（`BUSDRIVER_SAVE_DIR`/`BUSDRIVER_ROUTE_ENERGY_SAVE`），读档恢复电量、累计量与距离；`BUSDRIVER_ROUTE_SELFTEST=1` 断言能量累计>0、存档往返、场站补能改变 SOC。
- 声音（hud-ui）：核心 `ElectricMotorFallbackSynth`（电机转速→基频/阶次、扭矩→负载，确定性、预分配）；`VehicleAudioFrame` 增加电机子帧；`PlayerVehicleAudioSource` 从步末快照填充；`VehicleAudioController` 在 BEV/混动上创建电机声部（BEV 不创建柴油声部），发动机 Off/Starting 事件与纯电无怠速；`VehicleLoader` 的音频挂载条件改为 `Engine != null || Electrified != null`（由 bev-integration 改 loader，hud-ui 只改音频）。
- 验收命令：核心 `--powertrain-tests` + Smoke；`ElectrifiedPowertrainTest` 增加 P3 用例（充电-插枪充入电量/高 SOC 限功率/温度降额/场站补能）；`VehicleDynamicsTest` 8/8、`VehicleSystemsTest` PASS、`RouteDriveTest` 自检 PASS。

## 7. 阶段记录

- [x] P0 核心模型 + 核心测试 — `dotnet run --project tools/BusDriver.Smoke -- --powertrain-tests` → `PowertrainCoreTests: 3770 checks, 0 failures / PASS`（2026-10-25，核心层无 Godot 依赖，原 Smoke 不回归）；提交 `966dfd9`
- [x] P1 可驾驶纯电（适配器、制动账本、空压机、仪表/遥测、Loader、场景验收）— 2026-10-25：
  `scenes/dev/ElectrifiedPowertrainTest.tscn`（`--headless --fixed-fps 60`）→ `ElectrifiedPowertrainTest: 9/9 cases passed / PASS`，exit 0；E1 0–50 km/h 10.47 s / 79.7 m / 307.5 kW；E2 50→0 18.89 m / 5.03 m/s² / 回收 0.0458 kWh（share 0.113）/ 接管 jerk 34.8 m/s³（ABS 事件单独 324.6，低速锁死 1.55）；E3 回收 4.0→1.5 m/s 淡出到 0，倒车 −4.77→−1.02 m/s 回收 30.6 kW 不跨零；E4 离地 72 帧零扭矩/零回充；E5 预充/充电枪/门/坡道驻车联锁；E6 电动空压机补气耗电与 HV 关闭后停止；E7 HVAC/转向/空压机附件账本；E8 HUD/灯光/音频同一快照、纯电无柴油怠速；E9 真实 Loader 装配链。
  柴油回归不变：`VehicleDynamicsTest` 8/8 PASS，`VehicleSystemsTest` PASS（40 checks）；`BUSDRIVER_POWERTRAIN=bev` 的 MapDrive `MapStreamTest PASS` 与 RouteDrive `RouteDriveTest PASS`；提交 `a6c77d1`。
- [x] P2 并联 AMT 混动（启停、模式、共同轴、发电、换挡断扭）— 2026-10-25：
  `scenes/dev/ElectrifiedPowertrainTest.tscn` → `ElectrifiedPowertrainTest: 15/15 cases passed / PASS`（E1–E9 + H1–H6）：H1 纯电起步 1.20 s / 23.2 kW（发动机 Off/rpm0）→ 曲轴 54.9 kW 拖到 594 rpm / 0.70 s 起机 → C0 滑摩接合、jerk 115 m/s³；H2 起动 46.2 kW / 0.00608 kWh、轮端扭矩 0 Nm、无免费转速；H3 发电 47.0 kW（SOC 回升）、助力电机 207.8 kW、HUD/遥测/音频快照一致；H4 AMT 断扭 0 Nm/0 kW、档位 1→2、恢复 31.6 kW、jerk 136 m/s³；H5 SOC 迟滞 2 次启停、最短停留 11.18 s、无计时器违规；H6 C0 断开纯电起步（90 帧、29.6 kW、engine rpm 0）、Kgear 空挡轮端驱动/回收均为 0、恢复后驱动回来。柴油 8/8、VehicleSystems 40 checks、`BUSDRIVER_POWERTRAIN=hybrid` 的 RouteDrive/MapDrive 装配链 PASS。
- [x] P3 运营细化（充电曲线、热管理、场站补能、线路能耗/存档、声音）— 2026-10-25：
  - 核心（`d05b8ad`）：ChargingModel（CC-CV/taper+温度降额+插枪计时）、ElectrifiedSessionState（版本化 JSON 往返、暂停冻结、传送不计距离、重生保电量、CaptureSession/RestoreSession + 累计量）、冷环境 HVAC 加热/电池加热负载、DepotChargingController（Idle/PluggingIn/Charging/Complete/Departing，目标 SOC，插入时禁止驱动）；`--powertrain-tests` 3861 checks PASS。
  - Godot：两适配器在插枪+HV Charging 时每步调用一次 `ApplyExternalCharging` 结算能量（CommitStep 排除充电机避免双计）；场站补能由 DepotChargingController 独立结算并抑制适配器自身充电结算；`SetAmbientTemperature`、`Electric.SetBatterySoc`、`CaptureSession/RestoreSession` 钩子；`VehicleController` 暴露 `SupportsCharging/ChargingModel/Battery/ElectrifiedSoc/Total*Kwh/CaptureElectrifiedSession/RestoreElectrifiedSession`。
  - 线路：RouteDriveController 逐 tick 累计消耗/回收/充电/附件电量、SOC 起止、适配器里程（传送不计）、kWh/km，RouteDebriefing 增加能量摘要；终点停稳+驻车后自动插枪补能（`BUSDRIVER_ROUTE_CHARGE_TARGET` 默认 0.90，`BUSDRIVER_ROUTE_DEPOT_CHARGE=0` 关闭）并自动拔枪；`<saveDir>/<mission>.energy.json` sidecar 存档/读档（`BUSDRIVER_ROUTE_ENERGY_LOAD=1`），读档恢复电量/累计量/距离。
  - 声音（`5f583a7`）：`ElectricMotorFallbackSynth`（确定性、预分配、0 rpm 静音）、`ElectricMotorAudioFrame`、BEV 仅电机声部（无柴油怠速/回退引擎声）、混动引擎层+电机层、Loader 对 `Engine!=null || Electrified!=null` 挂载；`--electric-audio-tests` 20 checks PASS。
  - 验收：`ElectrifiedPowertrainTest` 17/17 PASS（E1–E9、E10 充电：充入 0.2397 kWh vs 积分 0.2500、taper 4.46 kW≈3% CC、拔枪 READY 可行驶；E11 −5°C 附件 +2.25 kW / SOC 降 1.26×、55°C DriveLimit=Hot；H1–H6）；`RouteDriveTest BUSDRIVER_ROUTE_SELFTEST=1` PASS（行驶 0.016 km/耗 0.157 kWh、传送距离增量 0、场站补能 +0.703 kWh/SOC 0.8995→0.9014、存档往返 315.488129 kWh）；`BUSDRIVER_POWERTRAIN=bev|hybrid` 的 RouteDrive/MapDrive 装配链 PASS。
  - 数据驱动车型配置（P3 追加，见 §5.8）：`config/` 作为最低优先级 VFS 层；`config/powertrain/profiles.json` 把 `bydbus1.sii` 绑定为纯电（`bydbus1-bev`）、`config/vehicle/driveable/bydbus2.sii`（增量 SII，复用 bydbus 车身 + 小排量发动机 + 6 挡 AMT）绑定为并联混动（`bydbus2-hybrid`）；未绑定车辆保持原版柴油链。验收：`ElectrifiedPowertrainTest` 扩到 **19/19 PASS**（新增 E12 配置纯电：catalog 2 profiles、DisplayName "BYD Bus 1 (Battery Electric)"、Electric/Powertrain==null、234 kW、0→17.1 km/h、SOC 降；E13 配置混动 + 原版链对照：Hybrid!=null、engine 1610 Nm、6 挡 AMT、DisplayName "BYD Bus 2 (Parallel Hybrid)"、EV 起步→594 rpm 起机、109 kW；remark1 无绑定仍为柴油 Powertrain 600 rpm）；`VehicleSiiLibrary` 通过 VFS 看到 bydbus1/bydbus2；基座缺失时按 skipped 计 PASS。回归：RouteDrive 自检 PASS、柴油 8/8、VehicleSystems 40 checks。
  - 可选 VVVF 电驱 + 声音（P4，见 §5.9 与 `docs/vvvf-drive-audio.md`）：`bydbus3-vvvf` 走真实 Loader 绑定；`ElectrifiedPowertrainTest` **20/20 PASS**（E14：DisplayName "BYD Bus 3 (VVVF Induction)"、Electric/Powertrain==null、DriveModel=ImVvvf、AudioModel=Vvvf、行驶 234 kW / 0→17 km/h、快照 f_e/carrier/slip/current provenance、音频帧选中 VVVF）；`--vvvf-drive-tests` 134、`--vvvf-audio-tests` 137、`--vvvf-integration-tests` 137、`--electric-audio-tests` 20、`--powertrain-tests` 3921 checks 全 PASS；`VehicleAudioTest` 81/81（headless+WASAPI）、`VehicleDynamicsTest` 8/8、`VehicleSystemsTest` 40。
  - 柴油液力变矩器模型改进（2026-10-28，见 `docs/driving-simulation.md` §5.2）：解锁目标不再硬夹固定 1800 rpm 平台；失速转速由发动机外特性 × 油门与容量因子 C·ω² 解平衡（`ConverterStallRpm` 仅回退），目标随涡轮转速按 `ConverterSlipRisePerTurbineRpm=0.12` 连续上升并过渡到耦合点 0.90；锁止默认降为 SR≥0.80、车速≥6 m/s（≈21.6 km/h，旧值 43 km/h），带释放迟滞；换挡判断纳入发动机转速并放宽升挡后 rpm 校验（修复“发动机到限速器但涡轮未到升挡点”的切扭死锁）。验收：`VehicleDynamicsTest` **9/9 PASS**（新增 T9 变矩器锁止：0.5 油门 23.7 km/h 锁止/SR 0.901、刹停释放、WOT 不锁止；T2 12.55 s / 114.7 m / 2 次升挡 / 最长平段 0.00 s；T3 16.45 m；T6 0.707 vs 0.429 m/s²），`VehicleSystemsTest` 40 checks PASS。
- 回归基线：每次阶段收尾运行 §6 对应命令并记录 PASS 输出；柴油 T1–T9 基线 9/9（2026-10-28 复跑）。

> 2026-10-31：纯电/混动的机械变速路径已换成物理核心 `src/core/vehicle/transmission/`：
> BEV → `SingleSpeedModel`（`bev_single_speed`，固定 6.2 减速比，模型输出扭矩/功直接结算）、
> P2 混动 → `AmtModel`（Engine—C0—共同轴—C1—AMT，C0/C1/Kgear 独立容量与遥测，断扭窗口由实测能力给出）。
> `ElectrifiedPowertrainTest` 现为 **20/20 PASS**（E1–E14 + H1–H6），柴油 `VehicleDynamicsTest` **14/14**。
> 实现、能量边界与限制见 [transmission-impl.md](transmission-impl.md)；上文 `TransmissionComponent` 近似仅保留为 legacy 回退。
