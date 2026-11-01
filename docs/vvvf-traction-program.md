# VVVF 牵引程序（TP1–TP7）实现与验证记录

> 日期：2026-10-27。基线：`docs/vvvf-traction-program-design.md`（下一阶段设计）与 HEAD `d22b7b6` 的 VVVF 驱动/声音实现。
> 本文记录 **实际实现** 的接口、语义、运行/调参方法和验证证据。TP1–TP3 建立数据驱动程序/物理/声音链；TP4–TP7 增加 schema v2 调度轴、阶段独立调制、参考同步多脉冲/折角/单脉冲（SixStep）波形、低频独立 profile 和试听/波形证据。完整 FOC/电流环、SHE、真实磁通动力学、过调制/六步平均电压模型、逐开关电磁场仍不在范围内；不支持的能力配置会被**编译期拒绝**，不会被静默接受。
>
> 关联：[设计文档](vvvf-traction-program-design.md)、[现有 VVVF 驱动与声音](vvvf-drive-audio.md)、[电驱/混动实施记录](electrified-powertrain-impl.md)、[车辆声音总体设计](vehicle_audio_system_design.md)。

TP4–TP7 按 [两类典型调制程序后续开发方案](vvvf-modulation-development-plan.md) 实现：schema v2、显式调度轴、阶段独立调制、参考同步 21/15/9/5/3 图案、参考折角、统一 SixStep 终端、低频参考程序 A/B、HUD/试听/波形/磁链证据。实现范围、工程假设与未完成能力见 §9/§10；不以计划代替实测，也不把参考算法声称为厂商标定。

## 1. 交付范围

| 批次 | 交付 | 位置 |
|---|---|---|
| TP1 定义与执行器 | VFS 加载/校验/编译、任意长度阶段表、独立牵引/滑行/回收分支、入口分派、迟滞/Guard/最小驻留、唯一优先级、Reset、转换日志、同步捕获/锁定/失锁 | [`DriveProgramTypes.cs`](../src/core/vehicle/powertrain/DriveProgramTypes.cs)、[`TractionProgramDefinition.cs`](../src/core/vehicle/powertrain/TractionProgramDefinition.cs)、[`TractionProgramLoader.cs`](../src/core/vehicle/powertrain/TractionProgramLoader.cs)、[`TractionProgramController.cs`](../src/core/vehicle/powertrain/TractionProgramController.cs) |
| TP2 物理接入 | 纯候选点、程序命令驱动的载波、扩展电驱快照（阶段/同步/限制/电压利用率/工作区）、沿用 BeginStep/CommitStep 单次推进与单账本结算、旧配置兼容 | [`InductionMotorVvvfModel.cs`](../src/core/vehicle/powertrain/InductionMotorVvvfModel.cs)、[`ElectrifiedPowertrainController.cs`](../src/core/vehicle/powertrain/ElectrifiedPowertrainController.cs)、[`ElectricDriveTypes.cs`](../src/core/vehicle/powertrain/ElectricDriveTypes.cs)、[`PowertrainDefinitions.cs`](../src/core/vehicle/powertrain/PowertrainDefinitions.cs) |
| TP3 声音与演示 | 物理层 StageId/AcousticMapId/实际载波/同步/过渡状态传到音频；stage_maps 音色与 sample 域交叉；HUD；A/B 程序；WAV/频谱导出 | [`VvvfAudioProfile.cs`](../src/core/audio/VvvfAudioProfile.cs)、[`VvvfMotorSynth.cs`](../src/core/audio/VvvfMotorSynth.cs)、[`MotorSynthControl.cs`](../src/core/audio/MotorSynthControl.cs)、[`VehicleAudioContracts.cs`](../src/core/audio/VehicleAudioContracts.cs)、[`PlayerVehicleAudioSource.cs`](../src/vehicle/audio/PlayerVehicleAudioSource.cs)、[`VehicleAudioController.cs`](../src/vehicle/audio/VehicleAudioController.cs)、[`VehicleDebugHud.cs`](../src/vehicle/physics/dev/VehicleDebugHud.cs) |
| TP4 调度与低频 | schema v2、显式调度轴/单位/输入有效性、地速贯通、阶段独立调制合同、局部曲线、`step|slew|phase_boundary`、窄窗口/跨阈值重分派、独立低频 profile；v1/legacy 保持 | [`TractionProgramDefinition.cs`](../src/core/vehicle/powertrain/TractionProgramDefinition.cs)、[`TractionProgramLoader.cs`](../src/core/vehicle/powertrain/TractionProgramLoader.cs)、[`TractionProgramController.cs`](../src/core/vehicle/powertrain/TractionProgramController.cs)、[`DriveProgramTypes.cs`](../src/core/vehicle/powertrain/DriveProgramTypes.cs) |
| TP5 同步图案与单脉冲 | 命名参考同步 21/15/9/5/3 图案、共享电气相位、SixStep 平均电压能力/事件率/损耗/声音、B 七段 | [`ModulationReference.cs`](../src/core/vehicle/powertrain/ModulationReference.cs)、[`InductionMotorVvvfModel.cs`](../src/core/vehicle/powertrain/InductionMotorVvvfModel.cs) |
| TP6 折角与多级程序 | 参考折角模型/角度有效域/基波/事件/谐波/磁链、折角→SixStep 收敛、A 八段 | [`ModulationReference.cs`](../src/core/vehicle/powertrain/ModulationReference.cs)、[`InductionMotorVvvfModel.cs`](../src/core/vehicle/powertrain/InductionMotorVvvfModel.cs) |
| TP7 体验与证据 | 两程序独立滑行/回收开发策略、真实 Loader、HUD、试听/WAV/频谱/三相波形/磁链/时间线、整车回归 | [`VvvfProgramPreview.cs`](../tools/BusDriver.Smoke/VvvfProgramPreview.cs)、[`VvvfProgramTestScene.cs`](../src/vehicle/physics/dev/VvvfProgramTestScene.cs)、[`VehicleDebugHud.cs`](../src/vehicle/physics/dev/VehicleDebugHud.cs) |

旧演示：`dev_im_program_a`（6 阶段；牵引 3 段）与 `dev_im_program_b`（7 阶段；牵引 4 段）；车辆 `bydbus3`/profile `bydbus3-vvvf` 保持不变，作为 schema v1/legacy 基线。

新增两套**独立参考程序**（schema v2，带来源/假设标记）：

| 项 | 程序 A `reference_multisync_fold` | 程序 B `reference_async_curve_onepulse` |
|---|---|---|
| 来源 | 用户文本序列；阈值/折角为 `development_assumption` | 用户截图；段内线性插值为 `development_assumption` |
| 调度轴 | `electrical_hz_abs`（Hz） | `vehicle_speed_kph_abs`（纵向地速 km/h，不是电机 rpm 反推） |
| 牵引序列 | async 300 Hz → 同步 21/15/9/5/3 → 参考折角 → 单脉冲/方波（SixStep） | 0–3.3 km/h async 400；3.3–3.5 400→500；3.5–27.5 固定 500；27.5–27.8 175→388；27.8–33 388→350；33–44 同步 5 脉冲；44+ SixStep |
| 关键语义 | 入口阈值 14.5/20/30/45/65/90/105 Hz；折角 20°→0° 跨 90–105 Hz（开发假设） | 27.5 km/h 为**有意一步跳变** 500→175 Hz；半开区间精确边界；160 km/h 仅是截图范围，不解除车辆限速 |
| 绑定车辆/profile | `bydbus4.sii` / `bydbus4-vvvf-ref-a` | `bydbus5.sii` / `bydbus5-vvvf-ref-b` |

两 profile 使用独立低频电机定义（基频 85 Hz、基电压 400 V、Vdc 600 V、载波范围 150–1000 Hz），不全局修改旧 `2000–6000 Hz` 电机边界。运行时 `BUSDRIVER_DRIVE_PROGRAM=<id>` 可切换/覆盖，`=legacy` 关闭程序。

## 2. 分层与单一权威

- **物理层**（`src/core/vehicle/powertrain/`）唯一决定实车程序/阶段/载波/同步状态。程序命令只影响载波调制目标；转矩、能量、温度仍由现有 `ElectricMotorModel` + `CommitStep` 结算。
- **声音层**只消费 `ElectricDriveState.Program`（`StageId`/`AcousticMapId`/实际载波/同步/过渡），按阶段映射音色；不再运行另一套实车阶段表。`StateAuthority=false` 时（无物理快照）保持原有 profile 回退语义（Fixture/纯预听），不会反向影响物理。
- 运行工况（`ElectricOperatingMode`）、电机工作区（`ElectricPowerRegion`）、调制关系（`MotorCarrierRelation`）、同步状态（`SynchronizationState`）正交发布；`StageId` 不承担工况语义。
- `RealizedPowerFlow` 在 `CommitStep` 由**实际执行功**分类（驱动/曲轴功 = Discharging，回收/发电 = Charging），被联锁清零的回收请求不会显示为充电。

## 3. 配置：VFS 与 schema

程序文件通过 `GamePaths.Vfs` 读取：游戏相对路径 `powertrain/drive_programs/<id>.json`（项目 `config/` 为最低优先级只读层）。core 不引用 Godot、不做文件 IO（加载器只接收 `IVirtualFileSystem`）。

`motor.induction.drive_program` 在 `config/powertrain/profiles.json` 中声明；空/省略 = 旧行为：

```json
"induction": { "...": "...", "drive_program": "dev_im_program_a" }
```

### 3.1 程序 JSON（schema_version = 1）

完整示例见 [`dev_im_program_a.json`](../config/powertrain/drive_programs/dev_im_program_a.json)、[`dev_im_program_b.json`](../config/powertrain/drive_programs/dev_im_program_b.json)。要点：

| 键 | 语义 |
|---|---|
| `id` | 受限标识符（字母/数字/`_`/`-`/`.`，拒绝路径分隔符、盘符、URL、`..`），必须与文件名一致 |
| `control_strategy` / `waveform_family` / `modulation_region` / `idle_policy` | 首轮仅接受 `legacy_average_vf` / `legacy_average_pwm` / `linear` / `legacy_excitation`；其他值（SPWM/SVPWM/DPWM、overmodulation、six_step、FOC、其他 idle policy）**编译失败** |
| `curves.<id>` | `input=electrical_hz_abs`、`output_unit=hz`、`interpolation=linear_clamped`；2–64 点、x 严格升序、y≥0 |
| `stages[]` | `id`、`min_hold_seconds`、`acoustic_map`（缺省 = stage id）、`carrier` |
| `carrier.relation` | `asynchronous` 或 `synchronous`（平均载波关系；不声明逐开关相位同步） |
| `carrier.law` | 异步：`fixed`（`frequency_hz`）/`curve`（`curve`）/`piecewise`（`segments` + `hysteresis_hz`）；同步：省略或 `not_applicable`，用 `pulse_ratio` q |
| `branches.motoring/regenerating/coasting` | 三个分支都必须提供；`entry_regions` 用半开区间 `[min,max)`、`null` 上界 = +∞，必须无空洞/无重叠覆盖 `[0,∞)`；`transitions[]` 为类型化 AND Guard |
| `transitions[].priority` | 每个源阶段内唯一（同一源阶段可有多个不同优先级候选；数字小者先判） |
| `transitions[].when` | 至少一个边界：`electrical_hz_gte/lte`、`abs_rpm_gte/lte`、`load01_gte/lte`；OR 需求拆成多条转换 |
| `transitions[].guard_hold_seconds` | 条件**连续**成立时长；条件失效立即清零 |
| `transitions[].transition` | `stage_change`（缺省）/`synchronize`/`release_synchronization`/`change_pulse_ratio`/`carrier_change`，并与两侧载波关系做一致性校验 |
| `fallback_stage` | 必须有同步阶段时提供，且必须是异步阶段（调制失败/失锁安全回退） |
| `synchronization.capture_timeout_seconds` | 有界捕获超时（0,10] |
| `synchronization.frequency_ratio_tolerance` | 平均频率关系容差（不是脉冲相位声明） |
| `synchronization.lost_lock_policy` | `fallback_stage`（默认）或 `stay_limited` |
| `audio_transition_seconds` | 只供音频交叉；不驱动物理定时 |

编译期还会校验：重复 id、坏引用、入口空洞/重叠、分支缺失/重复、转换源不可达、同步转换与关系不一致、互反零驻留且 Guard 重叠的零时间循环（有回差/驻留的往返环合法）、固定/分段载波值超出硬件 `[carrier_min_hz, carrier_max_hz]`、同步入口/转换阈值映射到载波范围之外等。错误信息带 JSON 路径。

### 3.2 schema v2（参考程序）

`schema_version: 2` 在 v1 基础上增加：

| 键 | 语义 |
|---|---|
| `schedule.axis` | `electrical_hz_abs`（程序 A）或 `vehicle_speed_kph_abs`（程序 B，`abs(ForwardSpeedMs)×3.6`，明确为纵向地速） |
| `schedule.unit` / `entry_hysteresis` / `redispatch` | 单位必须与轴一致；`redispatch` 取 `none`（v1 兼容）或 `window`（严格窗口参考程序：以当前有效输入直接追到应到阶段，跳过被错过的窄阶段，每步至多一次分派；`entry_hysteresis` 仅作为退出噪声容差且必须小于最窄窗口一半） |
| `source` | `source_type`（`user_sequence`/`user_screenshot`/`development_assumption`）、已知/假设参数、算法版本、`vendor_calibrated`（本轮参考程序均为 `false`） |
| `stages[].modulation` | 阶段独立调制合同：`asynchronous_pwm`（carrier fixed/curve/piecewise）、`synchronous_pwm`（`pulse_number`）、`corner_fold`（`fold_angle_deg` 有效域 0–30°）、`six_step`；`single_pulse`/`square_wave`/`six_step` 统一规范化为同一 SixStep 执行器 |
| `stages[].carrier_transition` | `slew`（旧行为默认）/`step`（有意跳变，如 B 27.5）/`phase_boundary` |
| `curves.<id>.input` | v2 曲线输入轴必须与程序调度轴一致；B 的三段局部曲线分别绑定自己的起止点，固定段不生成额外扫频 |
| `branches.*.entry_regions[].schedule` | 半开区间 `[min,max)`，`null`=+∞；窗口覆盖无空洞/重叠；A 的阈值是 fixture，B 的边界来自截图 |
| guards | 新增 `schedule_gte/lte`（与 `electrical_hz_*`、`abs_rpm_*`、`load01_*` 同为类型化 AND） |

v1 保持原字段/默认值/载波限制/legacy 数值路径，通过编译适配为内部描述；v2 未实现的能力（未知 kind/algorithm、q=1 carrier-ratio 伪装单脉冲、折角 >30°、缺少 schedule/modulation、单位不匹配等）在加载编译期拒绝并带 JSON 路径。

### 3.3 硬件参数仍属于电机定义

极对数、额定电压、最大转速、载波范围、损耗标定留在 `motor.induction`（`PowertrainDefinitions.cs`），程序只提出受硬件约束的目标。运行期仍逐步钳位/斜率限制，静态校验不能替代运行时校验。

## 4. 程序控制器语义（TP1）

每车一个 `TractionProgramController`；编译后的 `CompiledTractionProgram` 由同车型共享且不可变，运行状态不写入共享定义。

1. **安全优先**：`HvReady=false` 或 `SafetyFault` 时不进入/推进阶段、不累计驻留/Guard、清除同步捕获，发布 `Disabled/Faulted` 且绝不报告 `Locked`；恢复后按入口重新分派（reason `Reentry`）。
2. **分支选择**：先由请求/踏板上下文选 `Motoring`（驱动/蠕行请求占优）、`Regenerating`（有回收请求且踩制动，或无转矩但踩制动）或 `Coasting`（无踏板的滑行回收也属于滑行上下文）；方向与能量流分开。
3. **入口分派**：初始化、Reset/传送/重生、牵引↔回收↔滑行切换、HV 恢复时按 `|f_e|` 直接进入合法入口（不逐帧走过低速阶段）。高速重投直接进入高阶段。
4. **正常步至多一次阶段转换**；候选按唯一 priority 排序，第一个满足“Guard 连续成立 + 源阶段最小驻留”的转换生效；Guard 失效清零。安全回退（同步失锁）可绕过驻留。
5. **同步状态机**：`NotApplicable → Capturing → Locked`；只有**实际已提交载波**满足 `|f_c/f_e − q| ≤ tol·q` 且未被钳位才报告 `Locked`；锁定后载波直接跟随 `q·f_e`（不再被独立斜率器破坏比例）。目标超出硬件范围 → `Limited`（绝不冒充精确 q）；捕获超时/失锁 → `Lost`，按 `lost_lock_policy` 回退到异步 `fallback_stage`（转换 kind `CaptureLost`，reason `SyncLost`）或保持 `Limited/Lost`。
6. **Reset/生命周期**：`Reset()` 清除驻留、Guard、同步捕获、转换事件与序号、阶段/分支；下一入口 reason = `Reset`。`RestoreSession`、车辆重生/传送/池复用调用同一路径。暂停（`Dt<=0`）不累计任何计时。
7. **转换日志**：固定容量 64 的有界环（无逐帧分配），记录仿真 step/程序时间、from/to、kind/reason、Guard 是否满足、是否被最小驻留阻挡、是否受载波钳位、同步状态、f_e/请求与实际载波；`TryDequeueTransition` 按需读取（Godot 层限频输出）。

8. **调度轴/窗口（v2）**：入口区间与 Guard 使用编译后的调度轴值；`vehicle_speed_kph_abs` 使用真实纵向地速，输入不可用时不把缺少值当 0 km/h（发布 `ScheduleInputValid=false` 并保持/回退）。参考程序 B 的窄窗口（0.2/0.3 km/h）不依赖通用 `min_hold`；窗口重分派每步至多一次，从 60→0.1 或 0.1→60 km/h 直接落到应到阶段，不逐帧播放已错过阶段。
9. **请求阶段 vs 实际执行阶段**：发布 `RequestedStageId`、`StageId`、`StageDivergenceReason`；固定波形电压/磁通不兼容时，安全回退到声明的 carrier-PWM `fallback_stage`，不兼容步零转矩、原因可见，并有 0.5 s 有界重试保持，避免每步来回跳。
10. **相位与锁定分级**：v2 同步/折角/SixStep 的图案事件来自共享 `ElectricalPhaseRad`（按有符号 f_e 与仿真 dt 积分，倒车为负）；`SynchronizationState.Locked` 仍只表示平均 `f_c=q·f_e`，`PatternLock` 单独表示参考图案相位锚定。折角/SixStep 的 `CarrierAvailable=false` 不等于停机。
11. **carrier 跳变**：阶段 `carrier_transition=step` 时物理模型直接到达目标（B 27.5 的 500→175 Hz 一步完成），不再被独立斜率器抹平；音频只做增益/音色去点击，不把有意跳变拉成长扫频。
12. **窄阶段/跨阈值**：窗口参考程序不要求通用驻留；显式转换路径仍保留 v1 的“每步至多一次普通转换”和有界 priority 规则。

## 5. 物理接入（TP2）

每步顺序（与设计 §6 一致）：

```
需求/踏板/联锁 → 纯候选点 InductionMotorVvvfModel.EstimateOperatingPoint（不推进状态）
→ TractionProgramController.BeginStep（分支/阶段/同步/转换，返回 DriveProgramCommand）
→ InductionMotorVvvfModel.Step(..., in command)（钳位/斜率/载波跟踪，转矩边界与损耗）
→ ObserveImplementation（以实际载波判定 Locked/Limited/Lost、电压利用率、工作区）
→ BeginStep 提案
→ 轮求解实际功 → CommitStep（唯一能量结算 + RealizedPowerFlow）
```

- 载波权威唯一：程序有效时忽略 `InductionMotorDefinition.CarrierMode`（旧字段仍保留给无程序路径）；程序阶段可表达 fixed / curve / piecewise（复用分段滞回）/ synchronous。
- 新快照字段：`ElectricDriveState.Program`（完整 `DriveProgramState`）+ `PowerRegion`/`RotationDirection`/`RequestedCarrierHz`/`CarrierLimited`/`RequestedPulseRatio`/`ResolvedPulseRatio`/`VoltageRequestV`/`AvailableVoltageV`/`VoltageUtilizationAvailable`/`VoltageUtilization`。`VoltageUtilization = 未限幅 V/f 需求 / 当前可用电压`，可 >1，分母无效时给 unavailable，不钳成 1。
- **能量单账本**：程序不新增结算路径；VVVF 额外损耗仍只在 `CommitStep` 计入一次，`EnergyResidualKwh` 门禁保持既有口径。
- **兼容**：无 `drive_program` 的 generic / im_vvvf（固定/同步/分段）路径数值与迁移前一致；显式引用加载失败 → `DriveProgramStatus.InvalidFallback` + 保留旧载波路径并告警，绝不静默声称 Loaded。旧同步模式继续标记 `SynchronizationState.LegacyApproximation`，不改变旧行为。

### 5.1 v2 参考调制执行（TP5/TP6）

- `ModulationReference` 提供不可变 `ModulationPattern`：阶段调制 kind/算法、脉冲数、每桥臂/每周期的实测脉冲与边沿数、最小状态宽度、基波比、谐波族、归一化开关状态段（一整个电气周期），以及折角表的 β/基波/谐波/边沿。构建器：SixStep 120°、sine-triangle 同步 q、参考零矢量折角、异步参考能力；全部在加载/编译期完成，每步只读缓存。
- **同步多脉冲**：参考 sine-triangle 比较器（相位锁定，载波式参考 q·f_e），21/15/9/5/3 的实测脉冲/边沿分别 21/15/9/5/3 与 42/30/18/10/6（每桥臂每周期），总边沿 6q；q 本身不是波形，图案状态段/谐波由同一比较器导出。低 q（3）是粗比较器参考，基波略高于理想线性上限，已记录而**不声明为过调制支持**。
- **SixStep/单脉冲/方波**：统一 120° 导通两电平图案，无三角载波；每桥臂 2 边沿/周期、三桥臂 6 边沿；基波线间 RMS/Vdc 数值验证 ≈ sqrt(6)/π=0.7797。`single_pulse`/`square_wave`/`six_step` 别名编译为同一 pattern id/segments/metrics。
- **折角**：`polar_zero_vector_corner_fold_v1` 在每次换相角插入零矢量折角区间，β∈[0,30°]；β→0 收敛到同一 SixStep 执行器（状态段/基波/事件数一致）。由同一图案数值积分得到基波、谐波、事件率和理想磁链；实现图案的归一化 γ 随 β 单调下降（实测 β=0/5/10/15/20° → 1.0000/0.9238/0.8454/0.7654/0.6842，**不声称等于**公开 em 关系 `2cosβ−1`，因为零矢量折角几何不同）。折角与 sync3 即使事件率接近也是不同图案/谐波。
- **电压口径**：v2 新模式统一用**基波线间 RMS**。异步/同步参考能力 ratio 由图案实测并限制在理想线性上限 sqrt(3)/(2sqrt2)≈0.6124；SixStep 固定 sqrt(6)/π·Vdc，不为了满足低 V/f 而任意缩小幅值；折角固定 γ(β)·Vdc。旧 `0.45×Vdc` 路径只在 schema v1/legacy 保留。
- **兼容与回退**：固定波形在该工作点导致过磁通（raw flux > 1.2 pu）时发布 `VoltageDemandIncompatible`、该步转矩边界为 0，按声明 `fallback_stage` 安全回退并保持 0.5 s 有界重试；不伪造低幅值 SixStep，不绕过 HV/门/ABS/机械/热/电池限制。
- **损耗**：铁耗=旧基项×(1+0.25×图案谐波畸变)，开关损耗按实际每桥臂边沿率折算等效载波（异步/同步与旧公式一致；SixStep 边沿率=2·fe 每桥臂，故 0 Hz carrier 仍非零损耗），仍只经 `CommitStep` 单账本结算。实测 A/B 各 420 提交步 `max|EnergyResidual|=3.5e-11 kWh`。
- **相位**：模型按有符号 f_e 连续积分 `ElectricalPhaseRad`（倒车为负），图案状态/事件率/理想波形均从该相位重建；60 Hz 物理循环不采样门极，完整周期可跨物理步/一步多周期仍按相位与 dt 计算。物理 tick 与音频 block 独立（见 §9）。

## 6. 声音映射（TP3）

- `config/audio/vvvf.json` 新增 `stage_maps`（按 `AcousticMapId` 索引）：可覆盖阶次/权重、转差/载波边带权重、纹理、共振增益、drive/coast/regen 增益与 `transition_seconds`。缺失的 map 回退到公共音色并给出一次诊断，不改变物理程序、不视为电驱故障。
- 物理权威：`MotorSynthControl.StateAuthority=true` 时不再用 profile 的 `carrier.mode` 回退；`ProgramActive && CarrierAvailable=false` 的合法无载波阶段输出**0 Hz 目标**，不会假回退 4000 Hz。`StateAuthority=false`（Fixture/旧快照）保留原回退。
- 阶段切换只切换音色 bank：**不 Reset** 合成器，相位/滤波器/噪声状态连续；参数在 sample 域交叉（默认用 `audio_transition_seconds` / map `transition_seconds`），输出仍经既有软/硬限幅。音频开关、采样率、block 大小不影响物理。

### 6.1 v2 图案声学（TP5/TP6）

> 本节记录已有电压谱近似及其数值验收，不能视为电机真实声压谱或听感已经验证。针对单脉冲／3 脉冲／折角听感问题，后续采用 [电磁力与结构响应声学改造方案（VA1–VA4）](vvvf-acoustic-force-development-plan.md)；该方案已按 VA1–VA4 实施工程参考模型（见 §9.8）；历史测试中的“fe 为主峰”等约束只作为 legacy_spectral 回归，不作为新模型的物理依据。

- 声音仍不选实车阶段：`MotorSynthControl/ElectricMotorAudioFrame` 增加 `Pattern`、`ModulationKind`、`ElectricalPhaseRad`、`PhaseAnchored`、`FoldAngleRad`、`PulseNumber`、`EdgesPerLegHz`、`CarrierStep`、`ActualFundamentalV`、`VoltageDemandV`、`PatternLock` 等只读字段。
- 同步 PWM：载波相位直接由共享电气相位构造（`φ_c=q·φ_e`，q 取请求脉冲比/图案标称），不再独立平滑 fc/fe 破坏关系；边带变为 `(q±k)·f_e`。
- SixStep/折角：移除独立载波频带，按**实际开关线电压波形**重建声音：以图案傅里叶级数的 1 次基波（真实 `f_e` 音高）+ 5/7/11/13… 奇次谐波（各自相位）为主，再叠很低电平的 6/12/18 倍力矩力波（由 `(5,7)/(11,13)/(17,19)` 对的几何平均幅度与相位差得到），并通过 1.8 kHz 一阶低通去掉开关波形过尖的高次边沿。这样单脉冲是低频基波+少量边沿的“嗡嗡”声，而不是纯 6·f_e 正弦/蚊音；谐波有相位关系，不会全部峰值对齐造成尖刺。**无 carrier 不等于静音**，不会回退 4000 Hz，仍受纹理/共振/限幅与 stage_maps 增益控制。折角 β 在控制块间按 20 ms 平滑连续变化，不是固定 EQ 切换；图案/音色 bank 切换有 ≤12 ms 的去点击增益凹口（不是相位 Reset）。
- 异步 B 跳变：`CarrierStep` 在下一渲染 block 直接吸附目标（500→175 Hz 首块到达），增益/音色交叉只用于去点击；slew 路径仅用于旧配置/未标记 step 的阶段。
- 相位锚定采用有界逐样本修正（不 `Reset()`、不跳相），是平均/参考图案级渲染，不声称开关级相位同步。Render 无托管分配；跨 block 128/512/1024 对同一控制序列逐样本一致（见 §9）。
- 新增 19 个参考阶段 stage_maps（共 28 个 map）；参考 map 的 `orders` 使用 `[6,12,18,24,30,36]`，`carrier_sideband_weight` 提高到 0.80–0.88，`carrier_noise_weight`/`texture_gain` 调低，避免 1/2/3 阶低频主音；新增可选 `order_family_gain`（缺省继承 1.0）把力波族压在开关载波之下。旧 9 个 dev map 不写该字段，历史音色语义保持不变。
- 实测（Goertzel/FFT）：A async300 carrier/low ≈ **50 dB**、peak **300 Hz**；B async500 ≈ **60 dB**、peak **500 Hz**；SixStep fe=100 时 **peak = f_e（约 100 Hz）**，H(f_e)≈0.092、H(5f_e)≈0.025、H(6f_e)≈0.018，稳态 RMS≈0.092、peak≈0.156；预览真实 map 下 RMS≈0.120、peak≈0.235，频谱质心≈149 Hz，>1 kHz 能量≈1.7%（低通前约 14%）——不再像纯 6·f_e 正弦/蚊音。fold 稳态 peak≈**f_e（约 110 Hz）**，质心≈169 Hz，>1 kHz≈1.7%。B jump peak **175.8 Hz**。预览工具现在也把真实 `Pattern/FoldAngle/PhaseAnchored/ElectricalPhase` 喂给合成器，WAV 与游戏内一致。

## 7. HUD、日志与试听

- **VVVF 车辆默认打开** `VehicleDebugHud`（MapDrive/RouteDrive/VehicleLoad 开发场景）：只要车辆为 `MotorDriveModel.ImVvvf`/有牵引程序/VVVF 音频后端就自动显示；`BUSDRIVER_DEBUG_HUD=0` 强制关闭，`=1` 强制所有车辆打开。柴油/generic 保持旧的默认关闭行为。
- **HUD 分两块（2026-11-01）**：为避免全量调试信息盖住画面，调试 HUD 拆成两个独立 UI 块：
  - **主块（VVVF 常显）**：只放一眼要看懂的重点——程序 id/状态、Branch/Stage、OperatingMode/PowerFlow/PowerRegion、ModulationKind/算法/PatternId/PatternLock/SynchronizationState、脉冲数/三桥臂边沿率（同步时）、折角（折角时）、载波请求→实际（含 LIMITED 与 CarrierRelation/Law/Transition）、`f_e`、电气相位、电压需求/能力/实际与利用率、`ModulationIndex`/`ModulationLimit`/`VoltageIncompatible`、Transition 序号与原因、SafetyOverride、电机 rpm/扭矩/机械与直流功率/限值/续航；
  - **详情块**：保留原逐轮全量转储（速度/档位/踏板/传动/相机/音频/`MotorAudio`/程序全部字段/各轮 Load/Slip）。VVVF 车辆默认收起，按 **`F3`** 切换；`BUSDRIVER_DEBUG_HUD_DETAIL=1` 让它默认展开。柴油/generic 行为不变（原全量 HUD 常显）。
- 转换日志：物理层有界环（仿真 step/程序时间、from/to、kind/reason、Guard 是否满足、是否被最小驻留阻挡、载波/同步），适配器每步仅在确实发生转换时排空并计数，不会逐物理帧写盘。设置 `BUSDRIVER_DRIVE_PROGRAM_LOG=1` 时每条转换打印一次 `[DriveProgram] ...`（自然按转换频率限频）；`ElectricPowertrain.DriveProgramTransitionCount` / `TryDequeueDriveProgramTransition` 供 HUD/工具读取。
- 试听/波形证据：`dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-preview [--program <id>]` 使用真实选中 profile/program（不是硬编码 2000–6000 Hz/645 V/140 Hz）渲染。选择：`--program` > `BUSDRIVER_DRIVE_PROGRAM` > 默认 `reference_multisync_fold`；支持 `reference_async_curve_onepulse`，旧 `dev_im_program_a` 仍可用。固定物理 tick（1/120 s，独立于音频 block 256/480），输出到 `artifacts/vvvf-program/`（`BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR` 可覆盖）：
  `*_preview.wav`、`*_spectrum.csv`、`*_timeline.csv`、`*_waveform.csv`（Sa/Sb/Sc/Vab/Vbc/Vca/phase，理想参考）、`*_flux.csv`（理想 ∫V 磁链轨迹，注明无 R/饱和）、`*_waveform.svg`、`*_flux.svg`。时间线含每 tick 的轴值、fe、requested/effective stage、pattern/kind/pulses/edges/carrier/fold/voltage/limit/acoustic map/mode，用于核对 B 的 27.5 跳变与 A 的八段。WAV 可直接用系统播放器试听；波形/磁链是理想图案参考，不是开关级电磁仿真。
- A/B 切换（无需重新编译 C#，重建车辆即可）：

```powershell
$env:BUSDRIVER_DRIVE_PROGRAM = "dev_im_program_b"   # profile A -> 程序 B
$env:BUSDRIVER_DRIVE_PROGRAM = "legacy"             # 关闭程序，旧固定载波基线
dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-preview
```

## 8. 运行与调参

### 8.1 验证入口

```powershell
dotnet build "Bus Driver.csproj"
dotnet run --project tools/BusDriver.Smoke -- --vvvf-modulation-tests            # TP4-TP6 schema/图案/电压/能量
dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-tests               # TP1 加载/编译/控制器
dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-integration-tests   # TP2 真实控制器+能量
dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-audio-tests         # legacy TP3-TP6 音频 stage_maps/图案
dotnet run --project tools/BusDriver.Smoke -- --vvvf-acoustic-force-tests        # VA1-VA4 电磁力/结构响应（独立验证）
dotnet run --project tools/BusDriver.Smoke -- --vvvf-acoustic-compare            # 两套完整程序旧/新 WAV/频谱/时间线
dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-preview             # WAV/频谱/波形/磁链
dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-preview --program reference_async_curve_onepulse
dotnet run --project tools/BusDriver.Smoke -- --vvvf-drive-tests                 # 既有 134
dotnet run --project tools/BusDriver.Smoke -- --vvvf-audio-tests                 # 既有 83
dotnet run --project tools/BusDriver.Smoke -- --vvvf-integration-tests           # 既有 137
dotnet run --project tools/BusDriver.Smoke -- --powertrain-tests                 # 既有 3921
dotnet run --project tools/BusDriver.Smoke -- --electric-audio-tests

$godot = 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe'
& $godot --path . --headless --fixed-fps 60 scenes/dev/VvvfProgramTest.tscn
& $godot --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn
& $godot --path . --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn
& $godot --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& $godot --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
```

手动可驾驶演示：运行 `scenes/dev/MapDriveTest.tscn`，反引号控制台执行 `vehicle bydbus3`（profile `bydbus3-vvvf`，程序 A）；HUD 电机行显示程序/阶段/同步/载波；`BUSDRIVER_DRIVE_PROGRAM=dev_im_program_b` 切换 B。

### 8.2 常用调参点

| 想改的行为 | 修改位置 | 注意 |
|---|---|---|
| 阶段序列/阈值/回差 | 程序 JSON 的 `entry_regions` + `transitions.when` | 上下行阈值要留回差；priority 每个源阶段内唯一 |
| 换段抖振 | `min_hold_seconds`（源阶段驻留）与 `guard_hold_seconds`（条件连续时间） | 两者语义不同；安全回退不受驻留阻挡 |
| 同步捕获过快/失败 | `synchronization.capture_timeout_seconds`、`carrier_slew_hz_per_second`（电机定义） | q·f_e 必须在 `[carrier_min_hz, carrier_max_hz]`；锁定后载波直接跟随 f_e |
| 高速进入哪个段 | 分支 `entry_regions` | 入口必须覆盖 `[0,∞)` 且无重叠 |
| 低速载波形状 | `curves` 曲线点 + 阶段 `carrier.law=curve` | x 严格升序、`linear_clamped` 端点钳位 |
| 分段载波 | 阶段 `carrier.law=piecewise` + `segments` + `hysteresis_hz` | 复用模型分段状态机，阶段切换时重置频段 |
| 音色差异 | `config/audio/vvvf.json` 的 `stage_maps` + 程序阶段 `acoustic_map` | 只改声音；缺失 map 回退公共音色并告警 |
| 过渡时长 | 程序 `audio_transition_seconds` 或 map `transition_seconds` | 只影响音频交叉，不改变物理转换时长 |
| 调度轴/窗口 | 程序 JSON `schedule.axis/unit/redispatch/entry_hysteresis` + `entry_regions[].schedule` | v2 轴必须与曲线 `input` 一致；窗口半开区间无空洞；B 窄窗口不使用通用驻留 |
| 新模式波形 | stage `modulation.kind/algorithm`（async/sync pulse/corner_fold/six_step） | `single_pulse/square_wave/six_step` 同义；未实现算法编译拒绝；q=1 carrier-ratio 不允许伪装单脉冲 |
| 折角 | `modulation.fold_angle_deg` 有效域 [0,30] | β→0 收敛 SixStep；折角与 sync3 不是同一模式 |
| 有意跳变 | `carrier_transition=step`（如 B 27.5） | 物理一步到位，音频只做去点击，不拉长扫频 |
| 电压能力/回退 | 电机定义 + 波形能力；程序 `fallback_stage` | SixStep/折角幅值由 Vdc/β 决定，不伪造低幅值；过磁通显式回退 |
| 低频 profile | `profiles.json` 的 `motor.induction.base_frequency_hz/base_voltage_v/carrier_*` | 参考 profile 独立（85 Hz/150–1000 Hz），不全局改旧电机边界 |
| 关闭程序做基线 | profile 去掉 `drive_program` 或 `BUSDRIVER_DRIVE_PROGRAM=legacy` | 旧固定/同步/分段载波行为不变 |

修改 JSON 后**不需要重新编译 C#**：VFS 每次加载/重建车辆时重新读取；程序 id 变化或文件内容变化会产生新的 `ProgramRevision`（JSON 的 FNV-1a），HUD 可见。损坏/不支持的配置只降级为 `InvalidFallback` + 旧载波路径并告警，不会带病执行。

## 9. 验证记录

> 本轮（2026-10-27）实际运行结果。环境：Windows，.NET `10.0.100-rc.2`，Godot `4.8-beta1` mono console；工作区未提交（全部为 working tree 修改，未 commit / push）。§9.1–§9.6 为 TP1–TP3 的记录；TP4–TP7 的最终计数、证据与外部 H3 失败见 §9.7。下面只记录实际跑出的 PASS/FAIL、计数与采到的数值；未运行的真实声卡听感/延迟单独在 §9.6 标注。

### 9.1 构建

| 命令 | 结果 |
|---|---|
| `dotnet build "Bus Driver.csproj"` | **0 errors**（既有 warning 未新增错误） |
| `dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj` | **0 errors** |

### 9.2 新增专项测试

| 命令 | 结果 |
|---|---|
| `dotnet run --project tools/BusDriver.Smoke -- --vvvf-program-tests`（TP1） | **443 checks, 0 failures, PASS** |
| `--vvvf-program-integration-tests`（TP2 真实控制器） | **102 checks, 0 failures, PASS** |
| `--vvvf-program-audio-tests`（TP3 音频 stage_maps/权威） | **115 checks, 0 failures, PASS** |
| `--vvvf-program-preview`（程序 A，WAV/频谱） | **29 checks, 0 failures, PASS** |
| `BUSDRIVER_DRIVE_PROGRAM=dev_im_program_b --vvvf-program-preview` | **27 checks, 0 failures, PASS** |

TP1 覆盖：两套程序经真实 `DirectoryFs(config)`+VFS 加载（A=6 阶段/6 转换，B=7/8，B 牵引入口 4 段，revision 不同）；非法 id 在访问 VFS 前拒绝（throwing VFS 访问计数=0）；`ResolveProgramId` 的 override/legacy/none/off/disabled；文件缺失/无 VFS/id 不匹配/空文件/超大/坏 JSON → `InvalidFallback`；能力/结构校验（SPWM/SVPWM/overmodulation/six_step/FOC/disabled idle 拒绝，重复 id/坏引用/入口空洞重叠/重复 priority（同源不同 priority 合法）/空 Guard/同步回退/硬件载波范围/互反零驻留循环等）；控制器初始入口按工作点直接选段（0 Hz 与 300 Hz 分别直达低/高段）、滑行重投直达、每步至多一次转换、上下行回差无抖动、min_hold、Guard 清零、priority 与并列确定、转换日志环（64 容量/字段/程序时间）、Reset/Reset-Reentry-BranchChange 原因、暂停位精确冻结、安全优先（HV off/SafetyFault 不推进且不 Locked，恢复入口重投）、同步 Capturing→Locked、越界 `Limited`→CaptureLost/SyncLost 回退、`stay_limited` 保持阶段与 Limited、捕获超时 Lost 回退、分段载波滞回、曲线端点钳位、实例隔离、确定性，以及 warm-up 后 2000 步每步程序选择/发布无稳态托管分配（`GC.GetAllocatedBytesForCurrentThread` 门槛 8 KB 实测通过）。

TP2 覆盖：真实 `ElectrifiedPowertrainController` 执行程序 A：`traction_async → traction_sync15 → traction_sync9`，锁定步 `SynchronizationState=Locked` 且 `|q_res−q_req| ≤ tol·q`，载波在 [2000,6000] Hz；低母线高速 `VoltageUtilization>1` 时仍如实发布（不钳成 1）；制动→regen 分支、松踏板→coast 分支、倒车保持程序激活且 `RotationDirection=Reverse` 且不伪造回收；程序 B override 后走 4 段牵引分支；90 个提交步 `|EnergyResidual| ≤ 1e-5`、电池下降、regen 提交 `RealizedPowerFlow=Charging`/驱动提交 `Discharging`、程序损耗与 legacy 同账本比较无双计；无程序 legacy/泛型/`InvalidFallback` 兼容；车门/插枪/离地/换挡/ABS 零转矩 + `SafetyOverride` + 安全模式，HV off 后不再 Locked；重复 BeginStep 幂等、暂停重复 Commit 仅接受一次、`ResetDriveProgram` 后 reason=Reset、两次运行逐位一致。

### 9.3 既有回归（同一最终工作树）

| 命令 / 场景 | 结果 |
|---|---|
| `--vvvf-drive-tests` | **134 checks, 0 failures, PASS** |
| `--vvvf-audio-tests` | **137 checks, 0 failures, PASS** |
| `--vvvf-integration-tests` | **137 checks, 0 failures, PASS** |
| `--electric-audio-tests` | **20 checks, 0 failures, PASS** |
| `--powertrain-tests` | **3921 checks, 0 failures, PASS** |
| `scenes/dev/ElectrifiedPowertrainTest.tscn`（headless） | **PASS**（E1–E14 + H1–H6，20/20；E14 已改为程序感知：`drive_program_loaded=true, id=dev_im_program_a, stage=traction_async`，实际 `f_e=42.62 Hz`、载波 2710.3 Hz、音频帧 `audio_electrics=true`） |
| `scenes/dev/VehicleAudioTest.tscn` | **PASS (83 checks, 0 skipped)** |
| `scenes/dev/VehicleDynamicsTest.tscn` | **PASS（8/8）** |
| `scenes/dev/VehicleSystemsTest.tscn` | **PASS (40 checks)** |
| `scenes/dev/VvvfProgramTest.tscn`（程序 A，`BUSDRIVER_VVVF_PROGRAM_SELFTEST=1`） | **PASS, 76 checks / 0 failures** |
| 同上 `BUSDRIVER_DRIVE_PROGRAM=dev_im_program_b` | **PASS, 82 checks / 0 failures** |
| 同上 `BUSDRIVER_DRIVE_PROGRAM=legacy` | **PASS, 31 checks / 0 failures / 2 skipped**（程序未加载、旧 4000 Hz 固定载波、状态 `Legacy` 而非 `Loaded`） |

### 9.4 真实执行/加载链证据（非音色脚本）

- `VvvfProgramTest`（程序 A）实测阶段行：`sweep[0] f_e=80.0 stage=traction_async sync=NotApplicable f_c=3200/3200 Hz`；`sweep[1] f_e=209.5 stage=traction_sync15 sync=Locked q=15->15 f_c=3142.2/3142.2 Hz`；`sweep[2] f_e=317.6 stage=traction_sync9 sync=Locked q=9->9 f_c=2858.3/2858.3 Hz`；回收阶段 `regen_async branch=regenerating mode=Regenerating flow=Charging`；滑行阶段 `coast_hold branch=coasting mode=Coasting`；Reset 后高速重投直接 `traction_sync9`（reason `Reset`，无低速阶段逐帧穿越）；572 次提交 `max|EnergyResidual|=1.763e-11 kWh`（门限 1e-5），`CommitStep` 拒绝重复提交 0 次；同一物理快照喂给真实 `VvvfMotorSynth`：`rms async=0.08756 sync=0.07268`、`map=traction_sync9`、`blend=1.00`、`switches=2`、实际载波 2858.3 Hz 跟随物理值（不是 legacy 4 kHz 回退）。
- 程序 B（4 段牵引分支）：`b_traction_async_low(40 Hz)→b_traction_async_mid(115 Hz)→b_traction_sync15(Locked q15, 199.7 Hz)→b_traction_sync9(Locked q9, 307.8 Hz)`，回收 `b_regen_async`、滑行 `b_coast`；656 次提交 `max|EnergyResidual|=3.488e-11 kWh`；B 只配置了 3 个 stage map，实际触发 **missing-map fallback=true**（回退公共音色、不中断、不伪造 4 kHz）。
- 真实加载链（Godot，`GamePaths.Vfs` 挂载 `config/`）：E14 `catalog_loaded=true`、`catalog_vvvf=true`、`drive_program_loaded=true`、`drive_program_id=dev_im_program_a`；`VvvfProgramTest` B/legacy 的 override 也经同一 VFS loader，证明 A/B/关闭三条路径端到端生效。
- 旧配置兼容：legacy 场景 `legacy carrier 4000 Hz modulation FixedCarrier`、`profile.program_not_loaded PASS status=Legacy`、`controller.DriveProgram=null`；程序未加载时不会报告 `Loaded`。
- 运行期转换日志（E14 真实车辆适配器，`BUSDRIVER_DRIVE_PROGRAM_LOG=1`）实测输出：
  `[DriveProgram] BYD Bus 3 (VVVF Induction) step=102 t=0.017s ->coast_hold Initialize/InitialEntry fe=0.0Hz fc=0->0Hz guard=False minHoldBlocked=False limited=False sync=NotApplicable`、
  `[DriveProgram] ... step=103 ... coast_hold->traction_async BranchEntry/BranchChange fe=0.4Hz fc=3000->3900Hz ...`
  （转换只在真实发生时打印一次，不逐物理帧输出；适配器同时累计 `DriveProgramTransitionCount`。）

### 9.5 试听/频谱产物（本地，gitignored）

`artifacts/vvvf-program/`（`artifacts/` 已 gitignore；`BUSDRIVER_VVVF_PROGRAM_ARTIFACT_DIR` 可覆盖目录并自动创建）：

| 文件 | 内容 |
|---|---|
| `vvvf_program_dev_im_program_a_preview.wav` | 624000 frames / 13.000 s / 2,496,044 B，PCM 2ch 48 kHz 16-bit；peak 0.3649、rms 0.07997、阶段边界最大样本步进 0.0780（限幅器/连续性校验通过），6 次 stage-map 交叉 |
| `vvvf_program_dev_im_program_a_spectrum.csv` / `_timeline.csv` | 6 个频谱窗口 + 6 阶段时间线（async→sync15→sync9→coast→regen_sync9→regen_async） |
| `vvvf_program_dev_im_program_b_preview.wav` / `_spectrum.csv` / `_timeline.csv` | 同格式；peak 0.3316、rms 0.07839、边界步进 0.0620；7 阶段时间线含 B 的 4 段牵引分支；missing-map fallback=true |

### 9.6 明确未验证 / 限制

- **真实声卡实时听感、实际缓冲欠载/延迟**未在本轮 headless 运行中证明；headless 验证的是确定性样本、频谱、连续性与缓冲统计（`VehicleAudioTest` 的 83 项与 `--vvvf-program-audio-tests` 的数值/频谱断言）。试听请用系统播放器打开 §9.5 的 WAV。
- 过调制、完整 FOC/电流环、SHE、逐开关 PWM 相位、电磁场、真实磁通动力学未实现（未支持的调制 kind/algorithm 会在编译期拒绝）；TP5 的 SixStep/折线参考已实现为**平均物理 + 理想图案参考**，`Locked` 仍只声明平均载波关系，`PatternLock=PhaseAnchored` 只声明图案由共享相位构造。
- 声音交叉时长是按音频层独立配置的包络，不是物理转换时长；不将其视为物理验证。
- 未提交/未推送：本轮全部为 working tree 修改。


### 9.8 VA1–VA4 电磁力—结构响应模型（2026-10-31，R1–R8 修订）

**状态**：代码与数值验证已完成；**未做真人听感验收、未用厂家录音/锤击试验标定**，不能称为厂商声纹或声压级标定。旧 `legacy_spectral` 保留为对照，声学估计不回写动力/能量。

**链路**（`src/core/audio/MotorAcousticForceModel.cs`）：

```text
实际三相开关段（含折角实际 beta）/ 异步三相比较器网格
→ 三相复电压的 Clarke/对称分量：正序、反序、零序剔除
→ 共同 V/I/磁链基值的复数等效电路响应
→ 有符号时空 Maxwell 压力（时间/空间和差、复数共轭）
→ 按空间阶次/固定固有频率的结构模态
→ 直达项 + 模态辐射 → 音频
```

**R1–R8 修复**

| 项 | 实现与回归 |
|---|---|
| R1 相序/空间阶次 | 从实际 `Segments`（折角用 `FillCornerFoldSegments` 无分配构造实际 beta）做复数三相 DFT；正/反序由对称分量提取，不再用 `h mod 6` 猜；场空间阶次为带符号 `p·h`。单测独立 16k 点 DFT 验证 q=5 h7 为正≈0.00752/负≈0.32277，且 h3 非零旋转分量。 |
| R2 有符号时空力 | `B=cos(4θ−t)+0.2cos(4θ+5t)` 注入回归：模型给出 `(m0,f6)=0.2`、`(m8,f4)=0.2`，错误 `(m0,f4)/(m8,f6)` ≈1e-16；允许并测试空间阶次 0 呼吸模态。 |
| R3 共同基准 | 极/电流/磁链使用同一参考基值，删除逐谐波 `1/(ωLm)` 归一化；B5/B7 模型 1.95978 对独立同基电路 1.95978；降低定子电压会降低场幅。 |
| R4 撤励磁 | 区分缺失输入与有效 0：`ExcitationEnabled=false` / `FluxPerUnit=0` / 定子电压 0 时不再生成新谱，仅保留结构模态尾音；缺失（NaN）磁通不当作有效零。 |
| R5 共享相位/连续谱线 | 消费 `ElectricalPhaseRad/PhaseAnchored`，用 10 ms 有界相位锚点平滑；力谱以带符号 `(f,m)` 为稳定键，相位按 key 继承；动态 128/512 block 逐样本一致。 |
| R6 复数合并/裁剪 | 同一 `(f,m)` 先复数相加，再按空间/频率结构权重裁到 32 分量；相反场在 `MaxComponents=1` 下合并为零，输出 RMS=0。 |
| R7 异步源 | 用实际 `fc/fe` 的采样三相比较器 + 有界双频网格替代固定五条边带；验证载波区、`fc±fe`、fc/fe 变化与分量数。仍是参考比较器/网格近似，不是完整异步 PWM 数值谱。 |
| R8 验证/交付 | `--vvvf-acoustic-force-tests` **50 checks / 0 failures**；新增独立三相 DFT、二维 B² 投影、共同基电路、模态频响、撤励磁、共享相位、相消、异步网格、零分配/动态 block 回归；`--vvvf-acoustic-compare` 生成 A/B 完整程序的 legacy/force WAV、匹配响度 WAV、频谱/时间线。 |

**参考参数（工程假设，不是实测标定）**：Rs=0.012 Ω、Rr=0.010 Ω、Ls=Lr=0.12 mH、Lm=8 mH、p=4；`field_scale=120`、`reference_line_voltage_v=400`、`force_gain=3.0`、`direct_gain=0.10`、最多 32 个力分量；结构模态空间阶次/频率 0@160、8@320、16@780、24@1600 Hz，固定不随 StageId 追踪。空间阶次采用 winding bank（p·{1,5,7} 槽，高次只保留主槽）与差和阶次（见 §9.9），未建偏心、饱和或完整绕组模型。

**验证**：`--vvvf-acoustic-force-tests` **50/0 PASS**；`--vvvf-program-audio-tests` 237/0（legacy 主峰规则明确标为 legacy-only）；`--vvvf-program-preview` A **32/0**、B **44/0**；Godot `VvvfProgramTest` 313/0；`--vvvf-audio-tests` 137/0、`--electric-audio-tests` 20/0、`--powertrain-tests` 3921/0；SetControl+Render 0 B 分配、128/512 block 一致。主峰不再强制为 fe 或 6fe；2/3fe 的旧规则只保留在 legacy 回归。

**产物（本地 gitignored）**：`artifacts/vvvf-acoustic/` 的 `async|sync3|fold|sixstep_{legacy,force_raw,force_matched}.wav` 与 `*_layers.csv`（电压/电流/磁场/力 + 旧/新 final 频谱）；`artifacts/vvvf-acoustic/compare/<program>/` 为两套完整程序的 legacy/force WAV、`comparison.csv`、匹配响度 WAV、逐阶段频谱和时间线。生成：`BUSDRIVER_VVVF_FORCE_EXPORT=1 dotnet run --project tools/BusDriver.Smoke -- --vvvf-acoustic-force-tests`、`dotnet run ... -- --vvvf-acoustic-compare`。实测 A（fold）legacy RMS 0.10412 / force 0.12412 / gain 0.839 / 匹配峰值 0.356；B legacy 0.09677 / force 0.08644 / gain 1.120 / 匹配峰值 0.672。匹配为标量 RMS 匹配，B 的匹配峰值超过 16-bit 满幅并会在 WAV 写入时截断；`comparison.csv` 保留原始/匹配 RMS 与峰值，不逐帧压缩。

**已知限制**：无完整 FOC/电流环/开关暂态/有限元/实测声压；异步是采样比较器 + 有界双频网格；结构模态/空间耦合/R/L 参数为工程参考；未验证真人听感；测试 PASS 不等于听感改善。

### 9.7 TP4–TP7 验证记录（2026-10-28，同一最终工作树）

**构建**：`dotnet build "Bus Driver.csproj"` 与 `dotnet build tools/BusDriver.Smoke/BusDriver.Smoke.csproj` 均 0 errors。

| 命令/场景 | 结果 |
|---|---|
| `--vvvf-modulation-tests`（TP4–TP6 专项：v2 加载/编译、别名、B/A 表、图案数学、折角收敛、电压/损耗/能量、相位/块独立、分配） | **826 checks / 0 failures PASS** |
| `--vvvf-program-tests`（TP1） | **443 / 0 PASS** |
| `--vvvf-program-integration-tests`（TP2） | **102 / 0 PASS** |
| `--vvvf-program-audio-tests`（TP3+TP5/6 音频，试听调音后） | **237 / 0 PASS**；async carrier/低频能量比 30–60 dB，SixStep/折角峰在 6·fe 力波族，B jump 175.8 Hz |
| `--vvvf-drive-tests` | **134 / 0 PASS** |
| `--vvvf-audio-tests` | **137 / 0 PASS** |
| `--vvvf-integration-tests` | **137 / 0 PASS** |
| `--electric-audio-tests` | **20 / 0 PASS** |
| `--powertrain-tests` | **3921 / 0 PASS** |
| `--vvvf-program-preview`（A 默认） | **32 / 0 PASS**；WAV 588000 frames/12.25 s/2,352,044 B，peak 0.5952、rms 0.16134、边界最大步进 0.2026，10 阶段时间线 |
| `--vvvf-program-preview --program reference_async_curve_onepulse`（B） | **44 / 0 PASS**；WAV 796800 frames/16.60 s/3,187,244 B，peak 0.5999、rms 0.13903、边界 0.1075，9 阶段/1992 tick；含 400/450@3.4/500/175@27.5/281.5@27.65/369@30.4/350.073@32.99/sync5/sixstep |
| `VvvfProgramTest.tscn` 默认（旧 dev A + 参考 A/B） | **PASS 313 checks/0** |
| 同上 `BUSDRIVER_DRIVE_PROGRAM=dev_im_program_b` | **PASS 319/0** |
| 同上 `BUSDRIVER_DRIVE_PROGRAM=legacy` | **PASS 268/0（2 skips）** |
| `ElectrifiedPowertrainTest.tscn` | **19/20 PASS**；E14 真实 Loader 绑定 bydbus3 老程序 PASS；**H3 hybrid brake-lamp FAIL（见下）** |
| `VehicleDynamicsTest.tscn` | **PASS（T1–T9）** |
| `VehicleAudioTest.tscn` | **PASS（87 checks）** |
| `VehicleSystemsTest.tscn` | **PASS（40 checks）** |

**关键实测证据**

- B 表：27.499→async500/500 Hz；27.500→jump/175 Hz（一步、`CarrierTransition=Step`、无中间斜坡）；27.65→281.5；27.80→388；30.4→369；32.99→350.07；33.0→sync5（carrier=5·fe）；44.0→SixStep（carrier unavailable，pulses=1，edges/leg=2/cycle，loss>0）。约 160 km/h 仅程序区间覆盖，不解除车辆限速。
- A：14.5/20/30/45/65/90/105 Hz fixture 八段依次到达；折角 20°→0.013° 后进 SixStep；`fold(beta=0)` 的 segments/基波/边沿与 SixStep 执行器一致；实测 γ 表 β=0/5/10/15/20°→1.0000/0.9238/0.8454/0.7654/0.6842（不声明等于 2cosβ−1）。
- SixStep 基波：存储 0.779754、独立分段积分 0.779697，理想 sqrt(6)/π=0.7796959；每桥臂 2 边沿/周期、三桥臂 6；直流≈0、半波反称、理想磁链闭合。
- 同步 q：pulses 21/15/9/5/3，每桥臂边沿 42/30/18/10/6（总 6q），最小脉宽>0；q=3 是粗比较器参考（基波 0.6721，高于理想线性上限但低于 SixStep），明确记录而不称为过调制。
- 电压/能量：SixStep 实际基波=ratio·Vdc（不缩小）；低母线/低 fe 过磁通→`VoltageDemandIncompatible`、不兼容步转矩=0、显式回退且 0.5 s 内不重试、超时恰好 1 次重试；真实控制器 A/B 各 420 提交步 `max|EnergyResidual|=3.5e-11 kWh`；SixStep 在 carrier=0 时开关损耗仍非零。
- 相位/块独立：倒车相位为负；一次 1/30 s 与两次 1/60 s 相位在容差内一致；音频 block 128/512/1024 对同一控制序列逐样本一致；预览物理 tick 1/120 s 在音频 block 256/480 下时间线/状态一致。
- 分配：调制路径 warm-up 后 2000 步托管分配 **0 bytes**；Render 0 bytes。
- 真实 Loader：`PowertrainProfileCatalog` 解析 5 个 profile；`bydbus4-vvvf-ref-a`→`reference_multisync_fold`、`bydbus5-vvvf-ref-b`→`reference_async_curve_onepulse` 均 `Loaded`；`GamePaths.Vfs` 场景验证 source metadata `vendor_calibrated=false`。
- HUD：`VehicleDebugHud` 编译通过并显示上述 TP4–TP7 字段；headless 不渲染，视觉确认仍需窗口运行（见 §9.6 的真实声卡/视觉边界）。

**已知的外部回归失败（非本轮 VVVF 改动）**

- `ElectrifiedPowertrainTest` 的 **H3**（hybrid regen brake lamp）在同一工作树持续失败：`brake_lamp_from_hybrid_regen=false`，`charge_seen` 等其余 H3 遥测/HUD/音频子项通过。该失败不涉及 VVVF 程序路径（hybrid 为 generic 电机、无 `drive_program`），工作树同时存在另一批未提交的 `TorqueConverterComponent`/`TransmissionPreset`/`Powertrain` 改动，时间上与本轮并行；本轮未修改这些文件或 hybrid 制动灯逻辑。交付记录如实保留该 19/20，不把它算作 VVVF 通过。若需要，应在外部队列单独定位/修复该 hybrid 变矩器/制动灯改动。
- 一次 `ElectrifiedPowertrainTest` 运行在并发构建替换程序集时触发 Godot interop 崩溃（`0xC000001D`）；重建后仅 H3 复现，判断为构建竞态，最终门禁应串行化“构建→长场景”。

### 9.9 低速失声/高速低频化修复（2026-11-02，R9）

**复现**：`artifacts/vvvf-acoustic-regression-20261101/RegressionProbe.csproj` 显示 2fe 包络在 3 Hz/s 扫频时 target fraction 0.565398、块末 -4.95 dB；SixStep 只有 h1 主导低频力；低 fe 异步载波区能量近零。用户试听报告“低速几乎无声、高速只剩低沉振动”。

**R9 修复（`src/core/audio/MotorAcousticForceModel.cs`）**

| 项 | 实现 |
|---|---|
| 稳定谱线身份 | `PackKey(temporalOrder, sourceA, sourceB, spatial)`；图案源以时间谐波组合为身份（h1 自力 t=-2，h5+h7 t=-12），异步源以 `(k,n)` 网格和差为身份；频率不再参与 key。 |
| 身份分流 | 仅实际走 `AnalyzeSegments` 的图案/折角用时间谐波身份；`AnalyzeAsync` 保留 `(k,n)`。此前用 `Pattern != null` 会把异步也比较器图案误当同步图案。 |
| 低速源窗 | `samples=8192`，`windowSeconds=max(8/fc,min(0.5,4/max(0.25,fe)))`，使低 fe 的 `fc±2fe` 边带可分；上限 0.5 s 防停转拖死更新。 |
| 亚 1 Hz 源场 | `AddField` 阈值从 1 Hz 降到 0.05 Hz：亚 1 Hz 场本身不可听，但与载波的交叉项（`fc±fe`）是低速 PWM 声；输出力仍由 `MinFrequencyHz=20` 过滤。 |
| 低调制载波 | `carrierModulation=max(modulation,0.06)` 仅用于比较器边带，保留窄脉冲载波激励；基波仍用实际 V/f 电压。该 floor 为工程假设，未实测标定。 |
| 结构耦合 | 每个力按 `1/(1+0.6·|modeSpatial−forceSpatial|)` 分到所有模态并保留直达项，避免只剩单一低频模态。 |

**逐阶段（A，legacy→force RMS / ΔdB；完整表见 `artifacts/vvvf-acoustic-fix-20261102/per_stage_analysis.txt`）**：async300 0.03731→0.05052 +2.63；sync21 0.04232→0.21304 +14.04；sync15 0.04594→0.24954 +14.70；sync9 0.06570→0.21157 +10.16；sync5 0.11229→0.21910 +5.81；sync3 0.13218→0.24766 +5.45；fold 0.09143→0.25242 +8.82；SixStep 0.10100→0.24029 +7.53；coast 0.04971→0.08816 +4.98；regen 0.14588→0.15507 +0.53。B：起步 async400 0.03016→0.00284（-20.5 dB，1 s 仍偏轻）、ramp_up -15.9 dB；async500 起 +6.4/+5.3/+4.5/+4.9/+8.4/+6.9/0.0 dB。A SixStep 99.8% 能量 <300 Hz、主峰 240 Hz，1.2–1.6 kHz 啸叫消失但整体偏低沉。原始 RMS A/B 0.1996/0.1718 对 legacy 0.1044/0.0971（+5.6/+5.0 dB）；匹配增益 A 0.522952、B 0.565077，匹配峰值 0.254/0.336，无截断。

**测试**：`--vvvf-acoustic-force-tests` **57/0 PASS**（新增低 fe async 可闻、400 Hz 起步载波线、3 Hz/s 扫频包络、SixStep 中高频、Render 零分配）；`--vvvf-program-preview` A 32/0、B 44/0；`--vvvf-audio-tests` 137/0、`--electric-audio-tests` 20/0、`--vvvf-modulation-tests` 826/0；Godot `VvvfProgramTest` 313/0、`VehicleAudioTest` 87/0、`ElectrifiedPowertrainTest` PASS。

**产物（本地 gitignored）**：`artifacts/vvvf-acoustic-fix-20261102/` 的 `{A,B}_{legacy,force_raw,force_matched,force_initial}.wav`、`per_stage_analysis.txt`、`initial_vs_r9.txt`、`timeline.csv`、`summary.csv`；整段 RMS 匹配，不逐帧压缩。`force_initial` 是 R9 前模型同一轨迹的 WAV，可直接 A/B 对比。

**未解决**：B 起步 fe≈0.2 Hz 前 1 s 仍比 legacy 轻约 20 dB（力谱只有 2fc 与弱 `fc±fe`，结构/载波声压未标定）；sync21/15 偏响 +14 dB；SixStep 高频偏低；所有参数/模态为工程假设，缺真人听感与实测标定。

### 9.10 视频参照相位/后端与 B 制动表（2026-11-01）

按 `docs/vvvf-video-reference-analysis.md` 拆分“视频参照声”和“实验电磁力模型”，不再让 force 后端自动接管所有参考阶段。

**相位时钟（P1）**：删除 `Render` 每样本 `_phaseAnchorOffset*TemporalOrder` 叠加。`Update` 用带时间戳的
`ControlTimeSeconds` 在音频时钟（`_audioTimeSeconds`）上预测每根谱线相位，只施加 ±0.6 rad 有界修正；
`_oscPhase` 按**有符号**频率自由推进（负序反向），`Reset` 清零音频时钟与修正。修复了独立探针中的
DC 占比 99.85%、AC RMS 掉 20–25 dB、主峰锁 240 Hz/控制率的问题。`TestContinuousPhaseClocking` 在
48 kHz、120/60 Hz 控制下覆盖 SixStep fe=10/100、sync5 fe=16：AC>5e-3、|DC|/RMS≈1e-9、无控制率线；
60/120 Hz 的 AC 一致。

**显式后端**：`config/audio/vvvf.json` 全局回到 `legacy_spectral`，stage map 的 `backend` 显式选择：
`ref_a_*`→`force_response_v1`（折角实验）；`ref_va_*`→`reference_pwm_line`（A 视频）；`ref_b_*`→
`reference_pwm_actuator`（B 视频）。新增 `VvvfPwmLineSynth`：同步/折角/SixStep 从图案段取线电压 U−V，
异步为三相正弦 vs 自由运行三角载波，4× 子采样、DC 阻断、3.5 kHz 低通；B 另有 1.24·km/h 的独立
Actuator 层（1/2/3/5/7 谐波、1.2 kHz 低通），Off 只关逆变器。A 视频使用独立 `reference_video_a`
（14.5/20/30/50/105 Hz 为开发映射，非视频实测，不含折角）；`ref_va_coast` inverter gain 0。

**B 制动表**：0–3.3 km/h 仅 Actuator（`ref_b_coast`，inverter gain 0）；3.3–3.5、3.5–27.5 为
`ref_b_async500`；27.5–27.8 `ref_b_jump`（牵引的 500→175 Hz 单步不变）；27.8–33 `ref_b_taper`；
33–44 `ref_b_sync5`；44+ `ref_b_sixstep`；coast 用仅 Actuator 的 `ref_b_coast_async`。真实 controller
断言覆盖 0.5/3.2999/3.3/10/27.49/27.5/27.8/33/44 km/h 与 `ref_b_coast` 的 backend/gain。

**测试与预览（当前工作树）**：`--vvvf-acoustic-force-tests` **80/0**；`--vvvf-program-audio-tests`
**235/0**；`--vvvf-modulation-tests` **845/0**；`--vvvf-audio-tests` **137/0**；
`--electric-audio-tests` **20/0**；`--vvvf-program-preview` A 视频 **32/0**、B **44/0**、
A 折角实验 **32/0**。A 视频 rms 0.1155/peak 0.2365、8 次切换；B rms 0.1148/peak 0.2465、13 次切换。
B preview 时间线保留 27.5 km/h `taper→jump→async500` 单步；`ref_b_coast_async` 为制动低速 Off 段。

**产物（本地 gitignored）**：`artifacts/vvvf-program/vvvf_program_reference_video_a_{preview.wav,timeline.csv,spectrum.csv}`
与 `..._reference_async_curve_onepulse_*`；逐阶段 RMS/频带
`artifacts/vvvf-video-reference-fix/{A_video,B_video}_per_stage.csv`。B 制动/Off 的完整驾驶闭环与
A/B 真人听感仍未验证；27.5 km/h 跳变只做了表格/数值测试，未盲听爆音。

## 10. 已知限制 / 后续能力

- 未实现：真实预励磁/磁通动力学、完整 FOC/闭环 Vf、电流环、SHE 求解器、过调制/DPWM、逐开关 PWM 相位同步、电磁场/饱和/精确电磁转矩、运行时热更（reload 在完整步边界交换）。SixStep 与折角是**平均物理 + 理想开关图案/事件参考**，不是逐开关电磁仿真。
- `Locked` 只声明**平均载波频率关系**（`f_c = q·f_e`），不声明开关脉冲相位同步；v2 `PatternLock=PhaseAnchored` 只声明图案由共享电气相位构造。同步阶段不把钳位后的载波标为精确 q。
- 旧 schema v1/legacy 仍使用 `0.45·Vdc` 近似；v2 新模式使用基波线间 RMS 口径（异步/同步参考≤0.6124、SixStep sqrt(6)/π、折角 γ(β)），不是全局替换；低母线/过磁通过磁通显式回退，不伪造幅值。
- 参考程序 A 的入口阈值/折角轨迹与 B 的段内线性插值均为**工程开发假设**；A/B 都不是 ONIX/厂商标定，参考图案/折角算法是公开原理的命名参考实现。160 km/h 仅截图范围，不改变车辆限速。
- q=3 同步参考是粗 sine-triangle 比较器图案，基波略高于理想线性上限；作为参考图案记录，不声明支持过调制。
- 声音的相位锚定是有界修正而非跳相/Reset；SixStep/折角音色由图案谐波估计，不把电压谱等同真实声压；真实声卡听感/延迟未在 headless 证明。
- 声音交叉时长/预览 tick 是声学/证据配置，不是物理转换时长；WAV/波形/磁链/频谱是本地验证产物，不入库，也不复制游戏声音素材。
