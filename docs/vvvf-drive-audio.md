# 可选 VVVF（异步电机 + 简化 V/f）电驱与声音

> 2026-10-26。本文记录 P4 新增的 **可选择驱动模型与声音后端**：`drive_model=generic|im_vvvf`、
> `audio_model=generic|vvvf`。动力拓扑仍是 `battery_electric` / `parallel_hybrid`，VVVF 不是新的能源
> 类型。所有数值为项目开发用平均模型标定，**不是**电机厂家数据或实测声纹。

可配置的牵引/滑行/回收程序、阶段调度与按阶段音色映射已实现（TP1–TP3，2026-10-27）：设计见 [VVVF 牵引驱动程序设计](vvvf-traction-program-design.md)，实际接口/语义/运行调参与验证记录见 [VVVF 牵引程序（TP1–TP3）实现与验证记录](vvvf-traction-program.md)。本文 §1–§8 记录的既有 generic/VVVF 固定/同步/分段载波行为与验收口径保持不变（无 `drive_program` 时即 legacy 路径）。

## 1. 选择与运行

2026-10-31 声学后续设计：[从电压图案到电磁力与结构响应](vvvf-acoustic-force-development-plan.md)，优先处理单脉冲、3 脉冲和折角的听感；本次为设计文档，尚未替换运行后端。

下一轮调制能力扩展见 [两类典型调制程序后续开发方案（TP4–TP7，尚未实现）](vvvf-modulation-development-plan.md)：以多级同步＋折角＋方波、异步曲线＋5 脉冲＋1 脉冲为典型；方波与 1 脉冲统一为 SixStep。

配置在 VFS 最低优先级层 `config/`：

- `config/powertrain/profiles.json`
  - `bydbus1-bev`：`motor.drive_model=generic`、`audio_model=generic`（保持不变）
  - `bydbus2-hybrid`：并联混动（保持不变）
  - `bydbus3-vvvf`：`kind=battery_electric`、`motor.drive_model=im_vvvf`、`audio_model=vvvf`、
    `motor.induction.*` 为 V/f 参数；绑定 `vehicle/driveable/bydbus3.sii`
- `config/vehicle/driveable/bydbus3.sii`：复用 bydbus 车身的增量 BEV 定义（Loader 会像 bydbus1 一样
  去掉 legacy 发动机/变速箱）
- `config/audio/vvvf.json`：VVVF 合成器参数（载波模式/阶次/共振/牵引-回收响应/零速行为/限幅）

运行方式：

```powershell
# 真实 Loader 装配链 + VVVF 电驱 + VVVF 音频
#   开发场景 MapDriveTest / RouteDriveTest 中使用控制台：
#     vehicle bydbus3
# 或在任务/车辆选择处选择 BYD Bus 3 (VVVF Induction)

# A/B：同一车辆强制切换声音后端（不改变物理）
$env:BUSDRIVER_AUDIO_MODEL = 'vvvf'      # 或 'generic'
# 去掉环境变量则按 profile 的 audio_model

# 诊断
#   VehicleDebugHud 的 "MotorAudio:" 行：backend/source/drive/f_e/carrier/mode/rpm/load/fill/underruns
#   控制器 debug report：rpm/load/gain/f_e/carrier/slip/flux/excitation/current provenance/underruns
```

## 2. 驱动物理近似（`src/core/vehicle/powertrain/InductionMotorVvvfModel.cs`）

- **平均模型，无电磁场/逐开关仿真**。所有电气量是估计值，通过 `ElectricDriveState` 随
  `PowertrainProposal.Drive` / `PowertrainStepResult.Drive` 发布（`Available/Model/PolePairs/
  ElectricalFrequencyHz/Slip/StatorVoltageV/FluxPerUnit/CarrierFrequencyHz/Modulation/
  ExcitationEnabled/Load01/StatorCurrentArms/CurrentProvenance/ExtraLossKw`）。
- **转差/频率**：`f_rotor = |ω|·p/(2π)`；`Tq = clamp(max(driveRequest,regenRequest)/PeakTorque,0,1)`；
  `|slip| = clamp(RatedSlip·(Tq/0.6), 0, BreakdownSlip)`，驱动为正、回收为负；
  `f_e = f_rotor/(1−slip)`，零速附近按 `|slip|·BaseFrequency·blend` 叠加励磁混合项（保证低速/零速
  有可解释的电气频率，而不是凭空静音或持续鸣叫）。
- **V/f 与弱磁**：`f_e≤BaseFrequency` 时 `V=BaseVoltage·f_e/BaseFrequency`；之上保持
  `V=BaseVoltage`；再受估算母线电压的 `0.45·Vdc` 上限约束。`fluxPu=(V/f_e)/(Vbase/fbase)` 钳位
  `[0.1,1.2]`。
- **转矩边界**：`scale = flux² · pull-out derate`（knee 到 `BreakdownSlip` 线性降到 0），只缩放
  既有 `ElectricMotorModel` 的请求/边界；转矩响应、效率、温度与电池结算仍走原有单链。
- **损耗**：只加 VVVF 特有的铁耗（`∝ f_e^1.5·flux²`）与开关损耗（`∝ carrier/carrier_nominal·
  currentPu²`），进入 `CommitStep` 的 `LossKwh`、终端功率请求和电机热质量；**不重复计铜耗，不建立
  第二份能量账本**。`--vvvf-integration-tests` 断言每步 `|EnergyResidualKwh| ≤ 1e-5`，且 VVVF 的
  累计损耗大于同工况 generic。
- **音频关闭不影响物理**：驱动模型与声音后端完全解耦；`BUSDRIVER_AUDIO_MODEL` 只影响音频控制器。

## 3. 声音近似（`src/core/audio/VvvfMotorSynth.cs`）

- 输入 `MotorSynthControl`（带符号 rpm、Load01、f_e、slip、V、flux、carrier、modulation、Enabled/
  Excitation、Driving/Regenerating/Coasting、极对数、电流+provenance）。
- 组成：电磁阶次族（profile 权重）与滑差边带（`f_e·(1±|slip|)`）；载波带（`f_c ± k·f_e` + 带限
  噪声）；2–4 个结构共振（双二阶带通，由阶次信号驱动）；低电平宽带纹理。
- 载波：固定 / 同步（`ratio·f_e`）/ 分段（3 段 + ±hysteresis 状态机 + 斜率限制）；模式/频率来自
  物理快照或（无快照时）profile；**声音不反向决定载波**。
- 牵引/滑行/回收：不同增益与阶次/边带权重（regens 的 HF 侧带能量显著更高），不是只改音量。
- 零速：`Enabled && ExcitationEnabled` → 低电平磁化嗡鸣；`!Enabled` → 淡出到**精确静音**。
- 倒车：generic 合成器已修复既有“负 rpm 被钳到 0 → 静音”的 bug；VVVF 使用 `|rpm|` 生成阶次，
  −2000 rpm 与 +2000 rpm 逐样本一致（可闻）。
- 质量：相位连续（跨 block 拆分逐样本一致）、增益/频率平滑、0.45·Fs 抗混叠、软/硬限幅、
  Render 零分配、确定性。旧 `legacy_spectral` 与电磁力模型不把 PWM 开关电压直接入声；视频参照
  后端显式渲染带限 PWM 线电压，见 §4.2。

## 4. 验收与证据

```powershell
dotnet build "Bus Driver.csproj"
dotnet build tools/BusDriver.Smoke
dotnet run --project tools/BusDriver.Smoke -- --vvvf-drive-tests        # 134 checks
dotnet run --project tools/BusDriver.Smoke -- --vvvf-audio-tests        # 137 checks
dotnet run --project tools/BusDriver.Smoke -- --vvvf-integration-tests  # 137 checks
dotnet run --project tools/BusDriver.Smoke -- --electric-audio-tests    # 20 checks（generic 兼容）
dotnet run --project tools/BusDriver.Smoke -- --powertrain-tests         # 3921 checks
& 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' `
  --path . --headless --fixed-fps 60 scenes/dev/ElectrifiedPowertrainTest.tscn   # 20/20（含 E14）
& ... --path . --headless --fixed-fps 60 scenes/dev/VehicleAudioTest.tscn        # 81/81
& ... --path . --headless --fixed-fps 60 scenes/dev/VehicleDynamicsTest.tscn     # 8/8
& ... --path . --headless --fixed-fps 60 scenes/dev/VehicleSystemsTest.tscn      # 40 checks
```

关键证据（本轮实测）：

- `--vvvf-drive-tests`：滑差符号/频率排序、V/f 线性与弱磁/母线钳位、拉出转矩降额、额外损耗公式与
  门控、三种载波 + 迟滞/斜率、电流 provenance、确定性、Reset、NaN/Inf 输入。
- `--vvvf-audio-tests`：确定性/零分配、0 rpm 静音 vs 励磁嗡鸣、倒车可闻且与正转一致、分段载波
  迟滞无抖动、跨 block 相位连续、Goertzel/FFT 频谱断言（f_e、2f_e、3f_e、滑差边带、载波
  `f_c±k·f_e`）、牵引 vs 回收频谱差异（HF 能量比 0.027 vs 0.120）；导出 WAV/CSV。
- `--vvvf-integration-tests`：`config/powertrain/profiles.json` 三 profile 解析、bydbus3 绑定、
  控制器产生电气快照、驱动/回收/倒车符号、每步能量残差、VVVF 额外损耗进入单账本、确定性。
- `ElectrifiedPowertrainTest` E14：真实 VFS + Loader 加载 `bydbus3.sii`，DisplayName
  “BYD Bus 3 (VVVF Induction)”、无柴油发动机、`DriveModel=ImVvvf`、`AudioModel=Vvvf`、行驶
  （234 kW / 0→17 km/h）、快照 f_e=42.6 Hz / carrier=4000 Hz / slip=0.0417 / current=Estimated、
  音频帧选中 VVVF 并发布电气量。
- `VehicleAudioTest` 81/81（headless + WASAPI）：新增 A8 组（diesel generic backend、env override、
  非法 env 回退、合成 VVVF BEV 端到端、启动时 env 覆盖），真实总线峰值仍为 −1 dBFS。

**WAV/频谱**（48 kHz 16-bit stereo，gitignored，可试听）：

`recon/vvvf-audio/`
- `vvvf-drive-1900rpm.wav` / `.spectrum.csv`
- `vvvf-regen.wav` / `.spectrum.csv`
- `vvvf-carrier-segmented.wav` / `.spectrum.csv`
- `vvvf-excitation-hum-standstill.wav`

可用 `BUSDRIVER_VVVF_ARTIFACT_DIR=<dir>` 改变导出目录。

## 4.1 VA1–VA4 电磁力—结构响应（参考程序）

`ref_a_*` 实验阶段（`reference_multisync_fold`）显式使用 `backend=force_response_v1`，启用
`MotorAcousticForceModel`：三相图案/解析源 → 复数等效电路电流/气隙场 → Maxwell 压力（和/差频、空间和/差阶次）
→ 固定结构模态；实际三相段提取正/反序、winding bank（p·{1,5,7}）空间阶次、共同磁链基值、撤励磁门控、共享相位和复数合并/裁剪；
异步源为实际 `fc/fe` 的采样三相比较器 + 有界双频网格。旧 dev/legacy 阶段仍走本文件 §2–§4 的 legacy_spectral。
R9 后谱线身份改用时间谐波组合/异步 `(k,n)`，低速保留亚 1 Hz 源场以生成 `fc±fe`，源窗自适应到 0.5 s；
B 起步 fe≈0.2 Hz 的前 1 s 仍明显比 legacy 轻，SixStep 高频成分偏低，均有待实测标定。该模型是实验/诊断用途，
不再自动接管 `ref_a_`/`ref_b_`；A 视频与 B 视频走 §4.2 的 PWM 后端。
参数为工程参考值，不是厂家声纹；独立验证 `--vvvf-acoustic-force-tests`（80/0，含 PWM 与连续相位），
完整程序旧/新对照 `--vvvf-acoustic-compare`，实施记录与匹配响度 WAV、逐阶段数据见
`docs/vvvf-traction-program.md` §9.9–§9.10。

## 4.2 视频参照 PWM 后端（A/B）

`config/audio/vvvf.json` 保留全局 `acoustic_model=legacy_spectral`，由每个 stage map 的 `backend` 显式选择：

| 参照 | 程序 / 阶段 map | 后端 | 听感层 |
|---|---|---|---|
| A 实验折角 | `reference_multisync_fold` / `ref_a_*` | `force_response_v1` | 电磁力模型（§4.1） |
| A 视频 | `reference_video_a` / `ref_va_*` | `reference_pwm_line` | 带限 PWM 线电压 + DC 阻断 + 3.5 kHz 低通 |
| B 视频 | `reference_async_curve_onepulse` / `ref_b_*` | `reference_pwm_actuator` | 同上 + 独立 Actuator 层（1.24·km/h 参照音高，1/2/3/5/7 谐波，1.2 kHz 低通） |

- **相位时钟**：不再把控制块原始电气相位叠加到已积分谐波相位。每个 `Update` 用带时间戳的快照
  `ControlTimeSeconds` 在音频时钟上预测相位，只施加 ±0.6 rad 有界修正；振荡器按**有符号**频率自由推进，
  负序反向。载波/电气相位独立，阶段切换和载波跳频不清电机相位。`Reset` 清零音频时钟。
- **PWM 线电压**：同步/折角/SixStep 优先从 `ModulationPattern` 段查 `PhaseA/B/C` 取线电压 U−V；
  异步用三相正弦 vs 自由运行三角载波比较器，4× 子采样、过采样平均、DC 阻断、3.5 kHz 低通。
- **A 视频**：`reference_video_a` 单独配置（14.5/20/30/50/105 Hz 为开发映射，非视频实测）；不含折角；
  `ref_va_coast` 的逆变器增益为 0，断流阶段稳态静音。
- **B 制动表**：0–3.3 km/h 仅 Actuator（`ref_b_coast`，inverter gain 0）、3.3–3.5 / 3.5–27.5 为
  `ref_b_async500`、27.5–27.8 `ref_b_jump`（保留牵引 500→175 Hz 单步）、27.8–33 `ref_b_taper`、
  33–44 `ref_b_sync5`、44+ `ref_b_sixstep`；coast 用仅 Actuator 的 `ref_b_coast_async`。
- **验证**：`--vvvf-acoustic-force-tests` 80/0（含 PWM 线/执行器、no-DC、Off 静音、零分配、连续相位
  60/120 Hz）；`--vvvf-program-audio-tests` 235/0；`--vvvf-modulation-tests` 845/0（含 B 制动表真实
  controller 断言）；`--vvvf-audio-tests` 137/0；`--vvvf-program-preview` A 视频 32/0、B 44/0。
  A 视频预览 8 次阶段切换、rms 0.1155、peak 0.2365；B 13 次、rms 0.1148、peak 0.2465。
- **产物**（本地 gitignored）：`artifacts/vvvf-program/vvvf_program_reference_video_a_*`、
  `..._reference_async_curve_onepulse_*` 的 WAV、timeline、spectrum、waveform/flux CSV/SVG；
  逐阶段 RMS/频带另存 `artifacts/vvvf-video-reference-fix/{A_video,B_video}_per_stage.csv`。
- **未验证**：A 的阶段阈值与 B 的 27.5 km/h 跳变仅由表格/数值测试确认，未做真人听感；Actuator 频谱是
  按视频谐波包络的工程拟合，不是 OTOTETSU 或厂商采样；27.5 跳变与断流是否有可闻爆音未盲听。

## 5. 近似与未验证边界

- **驱动**：平均 V/f、恒定参数、无磁饱和/温度对电阻/电感的影响、无 DC 母线电压动态（仅 SOC 缩放
  估计）、无 PWM 死区/谐波/开关纹波、无逐相电流环；滑差/转矩关系是归一化近似，不是电机
  datasheet 曲线。`StatorCurrentArms` 仅 `Estimated`（无电流传感器模型）。
- **声音**：generic 占位声纹，不是任何实车电机/逆变器录音；结构共振/阶次权重是听感标定，未做
  人工盲听或 SPL 标定。视频参照 PWM 层只复现模拟器线电压/执行器声的工程近似，不是第三方生成器或
  OTOTETSU 的逐样本复制。
- **未验证**：真实 `bydbus3` 车辆在 MapDrive/RouteDrive 中的人工听感与长时间驾驶（仅无头/窗口
  自动测试）；极端温度/低 SOC 下 VVVF 边界与声音的长期行为；多车/AI 交通使用 VVVF 声音（当前
  仍只有玩家车辆走音频控制器）。
