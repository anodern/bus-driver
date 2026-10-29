# VVVF 牵引驱动程序设计

> 日期：2026-10-27。阅读基线：HEAD `d22b7b6` 及方案开始编写时的工作区代码。
> 状态：**TP1–TP3 历史设计**。这部分现已实现，实际接口及验收以 [实现记录](vvvf-traction-program.md) 为准；本文保留设计时的提案和后续能力，不代表所有字段及模式均已支持。新的 TP4–TP7 方案见 [两类典型调制程序后续开发方案](vvvf-modulation-development-plan.md)。
> 本轮只写文档；不修改驱动物理、音频、车辆绑定或运行配置，不复述既有测试为本轮结果。

关联文档：[现有 VVVF 驱动与声音实现](vvvf-drive-audio.md)、[电驱/混动实施记录](electrified-powertrain-impl.md)、[车辆声音总体设计](vehicle_audio_system_design.md)。

## 1. 目标与现状

目标是在现有平均 V/f 驱动与 VVVF 合成器之上，支持可配置的牵引、滑行、回收程序。程序可以包含任意合理数量的阶段，按运行状态与电气工作点切换，不按固定秒数播放预设旋律。

同一框架应能表达全程异步 PWM、分段载波、异步转同步、多个同步脉冲比等程序。过调制、六步及新的矢量控制策略作为后续能力，不列为首轮必须全部实现的功能。

### 1.1 已有代码与限制

| 实际位置 | 现有能力 | 本设计的接入点 |
|---|---|---|
| [`InductionMotorVvvfModel.cs`](../src/core/vehicle/powertrain/InductionMotorVvvfModel.cs) | 平均 V/f、转差估计、母线电压限制、磁通/转矩边界、额外损耗；`AdvanceCarrier/CarrierTarget/UpdateSegmentBand` 选择载波 | 将固定载波选择扩展为由程序控制器发出的命令；保留电机参数与物理计算 |
| [`PowertrainDefinitions.cs`](../src/core/vehicle/powertrain/PowertrainDefinitions.cs) `InductionMotorDefinition` | 一个 CarrierMode；固定低/中/高三段及阈值；同步脉冲比与斜率 | 电机固有参数、硬件边界与可更换程序分离；旧字段继续兼容 |
| [`ElectrifiedPowertrainController.cs`](../src/core/vehicle/powertrain/ElectrifiedPowertrainController.cs) | BeginStep 生成执行提案，CommitStep 按实际工作结算能量；VVVF 额外损耗已有接入 | 拥有或协调每辆车的程序运行状态，沿用单一能量账本 |
| [`ElectricDriveTypes.cs`](../src/core/vehicle/powertrain/ElectricDriveTypes.cs) `ElectricDriveState` | 发布频率、转差、电压、磁通、载波、调制、励磁、电流来源与损耗 | 增加程序/阶段、同步状态、转换原因、限制原因等只读遥测 |
| [`VvvfMotorSynth.cs`](../src/core/audio/VvvfMotorSynth.cs) | 电磁阶次、侧带、共振、工况包络；物理载波命令优先，缺失时用声音 Profile | 消费同一阶段结果；保留纯预听回退，不独立决定实车阶段 |
| [`VvvfAudioProfile.cs`](../src/core/audio/VvvfAudioProfile.cs)、[`config/audio/vvvf.json`](../config/audio/vvvf.json) | 声音侧可配置分段表、迟滞、斜率、声音参数 | 扩展为共享基础音色与按 AcousticMapId 选择的阶段音色映射 |
| [`MotorSynthControl.cs`](../src/core/audio/MotorSynthControl.cs)、[`VehicleAudioContracts.cs`](../src/core/audio/VehicleAudioContracts.cs) | 物理快照到纯 DSP 控制输入 | 传递阶段标识、过渡标识、载波来源与可用性，不引入音频对物理的反馈 |
| [`config/powertrain/profiles.json`](../config/powertrain/profiles.json) | `bydbus3-vvvf` 绑定 im_vvvf 驱动与 vvvf 声音；当前固定载波 4000 Hz | 增加可选 drive_program 引用；没有引用时沿用旧行为 |

当前物理侧的 SegmentedCarrier 是三段状态机；声音侧分段表可独立配置长度。实车传入有效载波命令时，修改声音 JSON 的 carrier.mode 不一定改变实际载波。因此，程序阶段必须有单一权威来源。

当前 SynchronousPwm 先求 `pulseRatio * electricalHz`，再经过载波上下限和斜率限制。这提供了同步载波的平均目标，但未保证全过程严格满足同步比，更没有实现开关脉冲级同步。迁移时必须区分旧近似与新程序的同步契约。

### 1.2 首轮交付范围

- 可加载、校验并执行的任意长度阶段表，支持独立牵引/滑行/回收分支。
- 复用现有固定、分段、同步载波能力，增加跨模式切换、迟滞、驻留、入口选择与原因追踪。
- 支持同步模式的捕获/锁定/失锁表达，避免被钳位后仍报告精确同步。
- 同一物理程序状态驱动声音，并提供阶段 A/B 回放、遥测与频谱证据。
- 保留 generic、旧无程序 VVVF 配置及未绑定车型行为；不重建电池、HV、车辆轮求解或能量账本。

首轮不以完整 FOC、电磁场、逐开关波形、过调制或六步仿真为开工条件。未支持能力在配置中必须被校验拒绝并明确降级，不能仅改枚举/音色便标记为已实现。

## 2. 分层表达：工况、工作区、调制和音色

不把所有组合做成单个巨大枚举，采用正交状态：

| 层 | 建议内容 | 权威来源 |
|---|---|---|
| 运行工况 OperatingMode | Disabled、ExcitedIdle、Motoring、Coasting、Regenerating、Faulted | HV/联锁、牵引需求、实际执行与设备状态 |
| 电机工作区 PowerRegion | LowSpeedCompensation、ConstantFlux、FieldWeakening、HighSpeedLimited | 电气模型的实现工作点和电压/电流边界 |
| 驱动控制策略 ControlStrategy | 首轮沿用 LegacyAverageVf；以后可加具有实际模型支持的闭环 V/f/FOC 等 | 可执行的物理策略实例，不随意按音色切换 |
| 调制程序 Program/Stage | 异步固定或曲线载波、同步脉冲比阶段及切换规则 | 物理层 TractionProgramController |
| 声学映射 AcousticMap | 阶次/侧带权重、噪声、共振、瞬态和过渡参数 | 声音 Profile，只读取阶段结果 |

例如“回收 + 弱磁 + 同步 PWM + 某回收音色”是合法组合。倒车是旋转/行驶方向，不是回收模式；温度降额、低 SOC、ABS 等限制原因也不应无限扩展 StageId。

运行工况同时区分 RequestedOperatingMode 与 RealizedPowerFlow。控制器进入回收请求分支，不等于电池/ABS/机械路径允许了实际回收；实际转矩/功率为零时不能仍以满负载播放再生声。

## 3. 典型运行阶段与工作区

| 阶段/状态 | 行为 | 配置或状态输入 | 首轮处理 |
|---|---|---|---|
| Disabled / Faulted | 禁止牵引或退出逆变器；故障安全优先 | 现有 HV、联锁、故障与机械路径 | 复用上游权威状态，不重复建立 HV 状态机 |
| ExcitedIdle | READY 后按策略保持或撤去励磁 | 励磁许可、停车/空挡策略、待机损耗 | 复用现有平均励磁；不得声称已有真实磁通建立过程 |
| PreFlux（可选） | 输出转矩前建立磁通 | 目标磁通、时间常数、完成判据 | 后续物理扩展；时间只是模型过程，不是音效脚本 |
| LowSpeedCompensation | 低速电压补偿、转差/电流/转矩斜率限制 | 电压补偿曲线、负载、转差边界 | 首轮保留现有模型口径，可作为后续策略挂点 |
| ConstantFlux | 恒磁通下可用最大扭矩相对稳定 | V/f 曲线、磁通/电流目标 | 工作区按实现电压和磁通判断，不由 StageId 强行宣告 |
| FieldWeakening | 电压受限后降低磁通，扩展转速范围 | 当前 Vdc、所需电压、可用电压、功率边界 | 复用现有物理；报告实际限制原因 |
| HighSpeedLimited | 更高转速下进一步受电流、转差、热及机械限制 | 高速转矩包络、最大转速 | 可选细分，不预设所有车型都有独立第二弱磁区 |
| Coasting | 保持、降低或释放励磁；允许快速重投牵引 | 保持时间、磁通衰减、重新励磁策略 | 首轮明确保持/关闭策略；新增磁通动力学另行实现 |
| Regenerating | 吸收机械功并向母线供能 | 实际回收能力、电池限充、ABS、低速淡出 | 沿用现有制动融合；程序只调制允许的电驱输出 |
| ControlledShutdown | 撤去转矩/励磁并停调制 | 安全等级、断电、恢复条件 | 故障不受最小驻留时间阻挡；声音尾音不保持物理输出 |

“恒扭矩区”指最大可用扭矩近似稳定，不是固定输出扭矩；弱磁区常有近似恒功率范围，但其范围受电机与驱动能力限制。现有 `flux² * derate` 与既有功率限制组合后，不保证精确恒功率，不为了符合名称而修改遥测。V/f 的低速补偿与弱磁背景参见 [Imperix 技术说明](https://imperix.com/doc/implementation/vf-control-induction-machine)。

**电压口径先统一**：当前定子电压声明为线电压 RMS，母线利用率使用 `0.45 * Vdc`。应单独保存未限幅 VoltageRequest 与 AvailableVoltage，并明确线/相、RMS/峰值、基波与母线的区别。例：按当前近似，600 V 母线仅提供 270 V 的定子电压上限，400 V/140 Hz 的 V/f 斜率在约 94.5 Hz 已触及该上限（此例未计 SOC 修正）。不能仅到配置的 140 Hz 才标记电压限制。

首轮可以保留 0.45 的既有近似并记录来源；不得只把它改成一个“更响”的系数。新增波形利用率模型须同时验证电压、电机边界、损耗与能量，不把 SPWM/SVPWM 的不同电压口径混为同一标定。

## 4. 调制模式与程序序列

### 4.1 调制描述拆成不同轴

| 配置轴 | 候选值 | 规则 |
|---|---|---|
| WaveformFamily | LegacyAveragePwm；后续 SPWM/SVPWM/DPWM/SixStep 等 | 首轮只发布有平均模型支持的能力；不声称已有真实脉冲波形 |
| CarrierRelation | Asynchronous、Synchronous、NotApplicable | 同步模式有脉冲比/锁定约束；六步不伪装成普通高频载波 |
| CarrierLaw | Fixed、Curve、Piecewise；后续 SpreadSpectrum | 分段属于频率规律，不与同步关系混成一个枚举 |
| ModulationRegion | Linear；后续 Overmodulation、SixStep | 由所需电压及支持能力确定，不单按车速强制切换 |

SPWM/SVPWM/DPWM 是调制方法，V/f/FOC 是驱动控制策略，两者不可互相替代。过调制与六步会影响电压利用率及波形，不是单独替换音色；六步不能仅用 `pulse_ratio=1` 冒充。参见 [MathWorks 过调制说明](https://www.mathworks.com/help/mcb/ref/overmodulation.html)。

### 4.2 可表达的示例程序

```text
程序 A：全程异步
  异步低速载波曲线 → 异步中速固定载波 → 异步高速载波曲线

程序 B：异步转同步（首轮演示重点）
  异步起步 → 同步捕获 → 同步脉冲比 N1 → 同步脉冲比 N2

程序 C：以后支持的扩展
  异步 → 多个同步阶段 → 过调制 → 可选六步
```

并非所有公交车都需要同步或六步。同步脉冲比及阈值由具体程序配置和能力校验决定；不能宣称某个 21/15/9 等序列适合全部车型。

牵引与回收独立配置，允许不同的阶段、阈值、回差和音色。回收从当前工作点进入对应阶段，不倒放牵引历史。滑行后重投时按当前工作点选择可进入阶段，也不强制从最低阶段走完整个序列。

## 5. 程序控制器与切换规则

### 5.1 建议类型与所有权

新增纯 C# 类型放 `src/core/vehicle/powertrain/`，命名可在实施时按现有风格调整：

| 类型 | 责任 |
|---|---|
| TractionProgramDefinition | VFS JSON 的纯数据作者形式；引用曲线、阶段、分支、转换 |
| CompiledTractionProgram | 校验后的不可变数值/索引表，可按程序共享 |
| TractionProgramController | 每辆车独立实例，维护活动分支、StageId、驻留与同步捕获状态 |
| DriveProgramInput | 当前需求、候选电气点、上一步实现状态、HV/联锁及限制 |
| DriveProgramCommand | 本步控制/调制目标；不含声音波形，不直接改电池或轮胎 |
| DriveProgramState | 实际解析后的只读程序/阶段/过渡/原因信息 |

Godot Resource 如需提供作者界面，导出同一数据契约即可；程序执行和解析不依赖 Godot。程序数组/LUT 只在加载编译时分配，每步选择不使用动态脚本、反射或表达式 eval。

### 5.2 有限、确定的转换规则

1. **安全优先**：现有故障、HV 失效、ABS/回收限制等立即生效，不等待普通阶段驻留或声音过渡。
2. **分支选择**：先选牵引/滑行/回收上下文，再选分支内阶段；方向与能量流分开。
3. **上下行回差**：显式配置升阶段和降阶段条件，例如上行 160 Hz、下行 150 Hz。不要在同一阈值两边反复跳变。
4. **最小驻留与持续判据**：分别提供源阶段最小停留和 Guard 必须持续成立的时间，避免语义混淆；均使用仿真 dt，暂停不累计。
5. **唯一优先级**：每个源阶段的候选转换有明确且唯一的 priority；相同条件不依赖 JSON 遍历顺序碰运气。首轮使用类型化 AND 条件，有 OR 需求时拆成明确的转换项。
6. **入口选择**：每个分支定义不重叠的 entry_regions。初始化、重生、分支切换、大幅工作点改变时，直接选择合法入口；无覆盖/有歧义在编译时拒绝。
7. **正常步至多一次阶段转换**：防止一个 tick 连续遍历循环图。分支重选/瞬移用入口分派，不通过逐帧经过中间阶段拖延到错误区间。
8. **能力与边界校验**：同步 q、允许载波范围、电压利用率和已实现策略必须同时合法；不合法时执行声明的安全回退并发布限制原因。
9. **重置语义**：Reset 清除驻留、Guard 计时与同步捕获；恢复存档是否保留阶段明确版本化，不能保存共享配置上的运行状态。

Guard 可使用 |fe|、|rpm|、负载、VoltageUtilization、母线/温度、请求或实际功率方向及现有权限。不能用单纯车速或“从起步开始的绝对时间”决定一切。

### 5.3 严格同步与过渡

新程序区分 `NotApplicable / Capturing / Locked / Limited / Lost` 等同步状态。请求关系为 `fc = q * |fe|`；只有在允许范围内满足该关系的输出才报告 Locked。锁定后的载波跟随 fe，不再用一个独立、追不上的载波斜率器破坏同步比。

当前旧模式经过钳位/斜率后可能偏离 q，应继续按旧近似兼容，或报告 LegacyApproximation，不能悄悄改变旧配置并让旧测试失去意义。新程序同步条件无法满足时，应保持合法异步阶段或进入显式 Limited 状态，而不是钳位后仍报告精确 q。

需要捕获时先进入有界 Capturing 过程，再在模型允许的条件下锁定；脉冲级相位同步尚未模拟时，说明是平均载波关系锁定。声音可以用共享电气相位构造相关频率族，但不能以声音相位正确证明物理开关脉冲已经正确。

过渡至少区分：载波连续跟踪、允许的离散目标改变、同步捕获、音色 bank 交叉。始终要求增益/波形连续，不要求所有真实载波目标变化都被磨成慢扫频。实际转矩和损耗仍受物理约束；声音交叉时长不作为实际驱动转换时长。

## 6. 求解顺序、快照与声音

```mermaid
flowchart LR
    INPUT[需求 / HV / 联锁 / 执行反馈] --> POINT[候选电气点：纯计算]
    POINT --> PROGRAM[程序分支 / 阶段 / 模式选择]
    PROGRAM --> MOTOR[平均电机模型 + 硬件与能量约束]
    MOTOR --> PROPOSAL[BeginStep 执行提案]
    PROPOSAL --> WHEELS[现有轮求解与实际工作反馈]
    WHEELS --> COMMIT[CommitStep：唯一能量结算]
    COMMIT --> STATE[已提交程序与电驱快照]
    STATE --> AUDIO[阶段音色映射 + VvvfMotorSynth]
    STATE --> DEBUG[HUD / 转换日志 / 回放]
```

候选计算只计算频率/电压等工作点，不推进温度、相位、Guard、驻留或能量。程序状态每物理步推进一次，电机模型每步推进一次，CommitStep 每步结算一次。不得为了选阶段重复调用有状态 Step 并推进两次 dt。

模式选择会影响可用电压或损耗时：候选点选出程序命令，模型再投影到允许范围；若命令不可实现，输出 Limited/安全回退和实际值，不在同一帧无界递归重新选择。PowerRegion 由实现工作点判定，与 StageId 解耦。

BeginStep 发布的是意图/提案；CommitStep 保留实际执行结果。请求转矩形成的电气估计须注明 RequestBased；用执行反馈更新负载/功流标签时，不再次推进程序计时或重复计算结算。ABS 禁止回收、缺压/联锁、车轮离地、机械路径断开等仍服从现有规则。

建议新增或嵌入已有快照的字段：

| 字段组 | 内容 |
|---|---|
| 身份/时序 | ProgramId、ProgramRevision、BranchId、StageId、StepIndex、TransitionSequence |
| 工况 | RequestedOperatingMode、RealizedPowerFlow、RotationDirection、PowerRegion |
| 转换 | FromStage、ToStage、TransitionKind、Progress、TransitionReason、LimitReason |
| 调制 | WaveformFamily、CarrierRelation、CarrierLaw、ModulationRegion、RequestedPulseRatio、SynchronizationState |
| 实现量 | TargetCarrierHz、ResolvedCarrierHz、ElectricalFrequencyHz、VoltageRequest、AvailableVoltage、VoltageUtilization |
| 声学 | AcousticMapId、相关输入可用性/来源、ExcitationEnabled |

字符串 ID 在加载时编译为索引；热路径使用小型值对象/只读结构，不每步拼接文本。HUD/日志按需格式化。VoltageUtilization 定义为**未限幅电压需求/当前可用电压**，可大于 1；分母无效时给 unavailable，不用除零或钳成 1 掩盖限制。

声音层消费 StageId/AcousticMapId、实际调制及电气状态，按阶段调整频率族与包络，不再运行另一套实车阶段表。新程序有效时，即使 fc=0/NotApplicable，也不能因零值自动回退成 4000 Hz；必须显式传递 StateAuthority/CarrierAvailable，区分合法无载波与缺失输入。

旧音频配置的 carrier 表保留为 legacy/纯预听回退。缺少物理阶段信息时可在 Fixture 模式运行同一个纯程序控制器，并标注来源；不能让音频配置改写实车程序。切换 StageId 不 Reset 整个 synth，保持电气/载波相位、有限 bank 交叉及滤波器状态。声音开关、音色修改、输出采样率和音频 block 大小不得影响程序状态或动力输出。

## 7. 配置结构与完整示例

### 7.1 配置分工与 VFS 路径

| 配置 | 内容 | 加载规则 |
|---|---|---|
| `config/powertrain/profiles.json` | 车辆绑定、电机与硬件参数；拟增 `motor.induction.drive_program` 程序 ID | 继续由现有动力配置链通过 VFS 读取 |
| 拟增 `config/powertrain/drive_programs/<id>.json` | 程序分支、阶段、入口范围、转换 Guard、控制曲线和声学映射 ID | 游戏相对路径为 `powertrain/drive_programs/<id>.json`；不能直接读物理 config 路径 |
| `config/audio/vvvf.json` 或后续按车型引用的音色 Profile | 公共阶次/共振/残差；拟增按 AcousticMapId 索引的 stage_maps | 音频侧 VFS 读取；不存实车程序转换规则 |

电机极对数、额定电压、最大转速、载波允许范围和损耗标定留在电机/硬件定义中；不能把它们随每个声音阶段任意覆盖。程序曲线只能提出受硬件边界约束的目标。

程序 ID 必须是受限标识符，加载器统一形成 VFS 相对路径，拒绝 URL、盘符、绝对路径和 `..`。程序定义编译后共享，运行状态逐车隔离。旧配置没有 drive_program 时，不尝试猜测一个新程序。

### 7.2 示例程序

下面是**拟议 schema** 的完整 JSON 示例，不是当前解析器可直接加载的配置，也不是某厂商标定。`entry_regions` 使用 `[min, max)` 半开区间，`null` 上界表示正无穷；频率取绝对值。它展示三个牵引阶段、两个回收阶段和一个滑行阶段；项目可以增减阶段，不限定三段。

该示例保留 LegacyAverageVf/平均 PWM 物理策略。同步入口 160 Hz、q=15 得到 2400 Hz；同步入口 260 Hz、q=9 得到 2340 Hz，可在当前 2000–6000 Hz 载波范围内工作。后续转速、降阶段回差或低母线条件仍需运行时边界检查。

```json
{
  "schema_version": 1,
  "id": "dev_im_program_a",
  "control_strategy": "legacy_average_vf",
  "waveform_family": "legacy_average_pwm",
  "modulation_region": "linear",
  "idle_policy": "legacy_excitation",
  "curves": {
    "async_carrier": {
      "input": "electrical_hz_abs",
      "output_unit": "hz",
      "interpolation": "linear_clamped",
      "points": [[0, 2000], [60, 3000], [160, 4000]]
    }
  },
  "stages": [
    {
      "id": "traction_async",
      "carrier": { "relation": "asynchronous", "law": "curve", "curve": "async_carrier" },
      "min_hold_seconds": 0.15,
      "acoustic_map": "traction_async"
    },
    {
      "id": "traction_sync15",
      "carrier": { "relation": "synchronous", "pulse_ratio": 15 },
      "min_hold_seconds": 0.15,
      "acoustic_map": "traction_sync15"
    },
    {
      "id": "traction_sync9",
      "carrier": { "relation": "synchronous", "pulse_ratio": 9 },
      "min_hold_seconds": 0.15,
      "acoustic_map": "traction_sync9"
    },
    {
      "id": "regen_async",
      "carrier": { "relation": "asynchronous", "law": "fixed", "frequency_hz": 3200 },
      "min_hold_seconds": 0.10,
      "acoustic_map": "regen_async"
    },
    {
      "id": "regen_sync9",
      "carrier": { "relation": "synchronous", "pulse_ratio": 9 },
      "min_hold_seconds": 0.10,
      "acoustic_map": "regen_sync9"
    },
    {
      "id": "coast_hold",
      "carrier": { "relation": "asynchronous", "law": "fixed", "frequency_hz": 3000 },
      "min_hold_seconds": 0,
      "acoustic_map": "coast"
    }
  ],
  "branches": {
    "motoring": {
      "entry_regions": [
        { "electrical_hz": [0, 160], "stage": "traction_async" },
        { "electrical_hz": [160, 260], "stage": "traction_sync15" },
        { "electrical_hz": [260, null], "stage": "traction_sync9" }
      ],
      "transitions": [
        { "from": "traction_async", "to": "traction_sync15", "priority": 1,
          "when": { "electrical_hz_gte": 160 }, "guard_hold_seconds": 0.05,
          "transition": "synchronize" },
        { "from": "traction_sync15", "to": "traction_async", "priority": 1,
          "when": { "electrical_hz_lte": 150 }, "guard_hold_seconds": 0.05,
          "transition": "release_synchronization" },
        { "from": "traction_sync15", "to": "traction_sync9", "priority": 2,
          "when": { "electrical_hz_gte": 260 }, "guard_hold_seconds": 0.05,
          "transition": "change_pulse_ratio" },
        { "from": "traction_sync9", "to": "traction_sync15", "priority": 1,
          "when": { "electrical_hz_lte": 250 }, "guard_hold_seconds": 0.05,
          "transition": "change_pulse_ratio" }
      ]
    },
    "regenerating": {
      "entry_regions": [
        { "electrical_hz": [0, 260], "stage": "regen_async" },
        { "electrical_hz": [260, null], "stage": "regen_sync9" }
      ],
      "transitions": [
        { "from": "regen_async", "to": "regen_sync9", "priority": 1,
          "when": { "electrical_hz_gte": 260 }, "guard_hold_seconds": 0.05,
          "transition": "synchronize" },
        { "from": "regen_sync9", "to": "regen_async", "priority": 1,
          "when": { "electrical_hz_lte": 250 }, "guard_hold_seconds": 0.05,
          "transition": "release_synchronization" }
      ]
    },
    "coasting": {
      "entry_regions": [{ "electrical_hz": [0, null], "stage": "coast_hold" }],
      "transitions": []
    }
  },
  "fallback_stage": "traction_async",
  "synchronization": {
    "capture_timeout_seconds": 0.30,
    "frequency_ratio_tolerance": 0.002,
    "lost_lock_policy": "fallback_stage"
  },
  "audio_transition_seconds": 0.08
}
```

补充语义约定：

- priority 数字越小优先级越高，同一源阶段不可重复。示例上下行 Guard 互斥，但实现仍必须确定优先级。
- `min_hold_seconds` 限制普通离开当前阶段；`guard_hold_seconds` 是该转换条件连续成立时长，条件失效即清零。
- `audio_transition_seconds` 只供已发布转换的音频包络使用，不驱动本体定时。后续可以移至声学映射配置，程序与音色版本同时声明。
- `fallback_stage` 是载波调制失败时的异步模式回退，不把运行工况改成牵引，不增加转矩需求，不突破上游联锁；声学映射应服从当前实际工况。
- 同步捕获是否支持、捕获超时行为及单位均需明确；`frequency_ratio_tolerance` 只表明平均频率关系容差，不能据此声称脉冲相位已锁定。
- ExcitedIdle/Disabled/Faulted 不走牵引入口。既有励磁策略与安全命令负责这些状态；idle_policy 未支持的值须拒绝。
- 超出曲线定义域按显式 linear_clamped 规则处理，然后再做硬件边界限制；不能外推到无限载波或隐式补最后一段。

声学 stage_maps 可以分别配置 drive/coast/regen 的部分音和侧带权重、残差增益、有限共振与交叉时间。缺失映射时回退到公共音色并给出一次诊断，不改变物理程序，也不把声音读取失败当成电驱故障。

### 7.3 程序校验与故障处理

加载编译时至少校验：

- schema 版本、唯一程序/阶段 ID、合法路径、曲线/阶段/分支引用均可解析。
- 数值有限、单位明确、曲线横坐标有序、频率/时间/脉冲比取值合法；限制阶段和点数，避免恶意配置无界消耗。
- entry_regions 在允许频率域无空洞、无重叠；转换 from/to 属于同一合法分支，目标可达，普通转换无无条件零时长循环。
- 不同阶段可形成带回差的正常往返环；不能因为图有环就禁止降阶段，也不能放任一个 tick 无限循环。
- 所有控制/调制能力已有实现；过调制/SixStep/FOC 等未支持能力不得因字段能反序列化就被接受。
- 同步比对应的预期区间与硬件频率范围兼容；候选工况仍需逐步约束，静态校验不能替代运行时校验。
- 缺少、损坏或不支持的显式程序引用有可观察的状态：`Legacy / Loaded / InvalidFallback / Limited` 等；初次无有效程序时回到已验证旧配置并警告，不能悄悄声称目标程序已加载。

运行时以硬件/能量/安全边界优先。输入不可信或安全条件失效时立即采取现有安全输出；普通载波关系无法实现则使用已声明回退并记录原因。阶段表不能覆盖 HV、ABS、过温、电池限功率、机械路径、离地与行驶方向联锁。

## 8. 旧配置迁移、运行调参与状态管理

### 8.1 兼容策略

没有 drive_program 时，现有 generic 和 im_vvvf 路径继续工作，旧 FixedCarrier/SynchronousPwm/SegmentedCarrier 的数值和迁移前含义保留；新正交描述通过适配层提供，避免重编号破坏旧配置/遥测。

旧分段字段可在离线迁移或显式启用迁移时编译成阶段表，但要保留其原先每步换段、迟滞和斜率语义并单测。新程序严格同步与旧近似同步必须分开标识，不能默认把旧程序数值行为改掉。

首次在开发 profile 显式绑定新程序或使用独立开发变体，保留 `bydbus1` generic、`bydbus2` hybrid 和旧 `bydbus3` 基线用于 A/B；具体绑定以实施时已有选择入口为准，不擅自给全部车型套同一程序。

### 8.2 调参与调试

首轮需做到更改 VFS 程序文件后重建车辆即可生效，不需要重新编译 C#。音色与程序分别选择，支持同程序换音色、同音色换程序的对照。

HUD/报告至少显示：程序与版本、请求/实际工况、工作区、阶段、目标/实现载波、同步比和状态、fe、母线/所需/可用电压、磁通、电流来源、实际扭矩/功率、转换原因/限制原因、音频 map、缓冲/欠载。

转换日志使用仿真 step/time，记录 from/to、触发 Guard、实际输入、是否被最小驻留阻挡及最终结果。限频输出；按需保存 CSV/JSON，不能每物理帧无条件写盘。提供阶段锁定/扫频等预听操作时标记为 Fixture，仅影响实验；实车调试覆盖若会改变物理，必须通过驱动控制入口且在日志中显式标明。

后续可增加运行时 reload：在 VFS 加载、校验并编译新定义成功后，于下一完整物理步边界交换，不在 BeginStep 与 CommitStep 中间换版本。无效新版本保留上一有效定义。若当前 StageId 仍合法，可保留必要状态；否则重新入口分派，声音做包络交接。不可变定义有版本号，不能修改所有车辆共享的运行状态。

Reset、传送、场景销毁与车辆池复用时清除程序运行状态、Guard 计时、转换事件及同步捕获；异步加载结果带车辆身份/版本，不得应用到已回收实例。暂停冻结仿真时间；声音淡停或恢复不能重算/推进驱动程序。

## 9. 实施顺序与现有模块改动

| 批次 | 开发任务 | 可验收产物 |
|---|---|---|
| TP1：定义与执行器 | 纯数据 schema/VFS 加载/编译、分支入口、任意长度阶段表、Guard、优先级、迟滞/驻留/Reset | 无 Godot 的程序回放测试，至少两个不同序列，无须复制控制器代码 |
| TP2：物理接入 | 在现有 BeginStep 内加入纯候选点与程序选择；平均模型消费命令；扩展快照/同步状态/限制原因 | 新程序可选，旧 profile 基线保留，实际执行和 CommitStep 单次结算 |
| TP3：声音与车辆演示 | 传递 StageId/AcousticMapId、共享物理载波权威、阶段 bank 过渡、HUD、开发 profile A/B | 一辆可驾驶车辆、牵引/回收/滑行切换轨迹、可试听 WAV 与频谱 |
| 后续能力 | 真实预励磁过程、磁通动态、过调制/六步平均电压模型、闭环 V/f/FOC、运行时热更编辑器 | 各能力独立实现、声明和验收，不以预留枚举替代完成 |

首轮交付为 TP1–TP3，包含固定、曲线/分段、同步阶段组合。平均载波频率关系与实际开关脉冲模型分别表述；不要求首轮构建完整电磁/电流环仿真。

预期接入清单：

- `src/core/vehicle/powertrain/`：新增程序定义/编译器/控制器；修改 `PowertrainDefinitions`、`ElectricDriveTypes`、`ElectrifiedPowertrainController` 和 `InductionMotorVvvfModel` 的必要接入点。
- [`PowertrainProfileCatalog.cs`](../src/core/vehicle/powertrain/PowertrainProfileCatalog.cs)、[`ElectrifiedPowertrainPreset.cs`](../src/vehicle/physics/config/ElectrifiedPowertrainPreset.cs) 及混动配置复制链：保留并转交可选程序引用，防止从 catalog 到 Resource 再到 core 时丢字段。
- [`PlayerVehicleAudioSource.cs`](../src/vehicle/audio/PlayerVehicleAudioSource.cs)、[`VehicleAudioController.cs`](../src/vehicle/audio/VehicleAudioController.cs)、MotorSynthControl/VehicleAudioContracts：增加快照字段和音色映射，保留仅音频后端覆盖的既有语义。
- `VvvfAudioProfile/VvvfMotorSynth`：读取阶段声学参数；消除新程序路径的重复实车选段，保留 legacy/Fixture 回退。
- [`VehicleDebugHud.cs`](../src/vehicle/physics/dev/VehicleDebugHud.cs)、音频测试场景与配置目录：提供诊断、回放、选择与演示。
- `tools/BusDriver.Smoke/` 与现有电驱开发场景：增加有意义的程序和集成测试；继续 net10.0，不为本功能引入旧框架或重量级中间件。

## 10. 验收矩阵

以下均是待实施门禁，本文没有执行这些新测试，不把现有报告中的 PASS 当作新功能验证。

| 项目 | 验收要求 |
|---|---|
| 多阶段/多程序 | 至少两种不同配置程序，至少一个分支超过三段；在同一执行器运行，不新增专用车型控制类 |
| 入口 | 初始化、高速重投、传送和牵引/回收切换直接进入合法阶段；不逐帧误走所有低速阶段 |
| 迟滞/驻留 | 阈值附近往返不抖动；上/下行门限各自生效；Guard 断开清计时；暂停不累计 |
| 安全优先 | 故障/断 HV 等不等待 min_hold；ABS、低 SOC/高 SOC 限充、离地及机械断开不被程序绕过 |
| 同步 | 合法锁定区满足声明容差；捕获/失锁/钳位有正确状态和原因；不把被限幅载波称为精确 q |
| 工况与符号 | 正反转均有牵引/回收；不能用 RPM 或轴转矩的单一正负号替代真实功流语义 |
| 电压/工作区 | 发布未限幅需求与可用电压；低母线下提前电压受限可观察，PowerRegion 不仅按固定 fe 门限伪造 |
| 单次推进/能量 | 重复/暂停 step 幂等，无候选计算推进状态；沿用实际工作结算，损耗不重复计入，残差达到既有集成门禁 |
| 兼容 | 无程序 generic/旧 VVVF 配置与既有基线一致；迁移改变行为必须单独标记并给证据 |
| 音频一致 | StageId、模式、carrier 与物理发布一致；合法无载波不触发假 4 kHz 回退；声音关闭或换后端不改变动力轨迹 |
| DSP 连续 | 阶段/脉冲比切换没有相位重置或异常峰值；部分音带限，边界/高频变化做频谱与试听核对 |
| 配置错误 | 重复 ID/坏引用/入口空洞/歧义/不支持模式/非法数值有明确诊断与回退，不报告 Loaded 成功 |
| 多车/生命周期 | 共享定义不串运行状态；Reset、车辆销毁/重生、场景切换无旧阶段/旧声音事件残留 |
| 性能 | 每步程序选择、Render 无持续托管分配；阶段数量有上限，普通转换有界，不创建逐车/逐帧 Task |

建议实施后运行既有入口，并新增程序专项入口（新入口名称由实现确定）：

```powershell
dotnet build "Bus Driver.csproj"
dotnet run --project tools/BusDriver.Smoke -- --vvvf-drive-tests
dotnet run --project tools/BusDriver.Smoke -- --vvvf-audio-tests
dotnet run --project tools/BusDriver.Smoke -- --vvvf-integration-tests
dotnet run --project tools/BusDriver.Smoke -- --electric-audio-tests
dotnet run --project tools/BusDriver.Smoke -- --powertrain-tests

$godotAudioProgramExe = 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe'
& $godotAudioProgramExe --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn
& $godotAudioProgramExe --path . --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn
& $godotAudioProgramExe --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn
& $godotAudioProgramExe --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn
```

实际 case/check 数以运行结果为准。无头验证状态、事件、数值和集成；真实欠载/延迟/音色与模式切换听感需有声实时运行，不用 Dummy 或加速仿真证明。WAV/CSV/谱图导出为本地验证产物；遵循既有 recon/或 gitignored 产物目录规范，不复制未经授权的游戏声音素材入库。

## 11. 决策摘要与开发提示词

核心选择是：**保留现有平均电驱和声音后端，将程序决策集中到物理层的有状态执行器，阶段表与音色映射分离，通过唯一快照连接。** 第一轮完成 TP1–TP3；真实磁通动态、过调制/六步和新闭环控制属于后续能力。

可交给 dsh 的提示词：

```text
请在 D:\Code\Godot\bus-driver 中，按照 docs/vvvf-traction-program-design.md 实现 TP1–TP3。

先阅读 AGENTS.md、该设计文档、docs/vvvf-drive-audio.md 和实际代码，然后直接开发并验证。

新增数据驱动的牵引程序定义与控制器，支持任意合理数量的阶段、独立牵引/滑行/回收分支、入口选择、迟滞、驻留、优先级、Reset 和原因追踪。复用现有固定/分段/同步能力，保留 generic 与旧无程序 VVVF 配置。

程序由物理层统一执行，沿用 BeginStep/CommitStep 单次推进与能量结算。明确同步捕获/锁定/失锁，不能把钳位后的载波冒充精确脉冲比；安全联锁优先。

把 StageId、AcousticMapId、实现载波及过渡状态传到音频层；声音只做映射与连续过渡，不再独立选择实车阶段。提供两套可切换程序、至少一个分支超过三段的演示、HUD/日志及 WAV/频谱证据。

配置通过 GamePaths.Vfs 读取，core 不引用 Godot，保留现有修改和 .uid。本轮不要求完整 FOC、过调制、六步或电磁场仿真；不支持能力必须明确拒绝或降级。

完成构建、新增专项测试及既有电驱/VVVF/音频/柴油回归。区分真实执行、试听与待验证项，不编造结果。交付代码、运行/调参方法和验证记录，不擅自提交或推送。
```
