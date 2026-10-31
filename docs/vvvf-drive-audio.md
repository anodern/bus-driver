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
  Render 零分配、确定性；无 PWM 开关电压直接入声。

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

`config/audio/vvvf.json` 的 `acoustic_model=force_response_v1` 对 `ref_a_*`/`ref_b_*` 参考阶段启用
`MotorAcousticForceModel`：三相图案/解析源 → 复数等效电路电流/气隙场 → Maxwell 压力（和/差频、空间和/差阶次）
→ 固定结构模态；旧 dev/legacy 阶段仍走本文件 §2–§4 的 legacy_spectral。参数为工程参考值，不是厂家声纹；
独立验证命令 `--vvvf-acoustic-force-tests`，实施记录与旧/新匹配响度 WAV、分层频谱见
`docs/vvvf-traction-program.md` §9.8。

## 5. 近似与未验证边界

- **驱动**：平均 V/f、恒定参数、无磁饱和/温度对电阻/电感的影响、无 DC 母线电压动态（仅 SOC 缩放
  估计）、无 PWM 死区/谐波/开关纹波、无逐相电流环；滑差/转矩关系是归一化近似，不是电机
  datasheet 曲线。`StatorCurrentArms` 仅 `Estimated`（无电流传感器模型）。
- **声音**：generic 占位声纹，不是任何实车电机/逆变器录音；结构共振/阶次权重是听感标定，未做
  人工盲听或 SPL 标定。
- **未验证**：真实 `bydbus3` 车辆在 MapDrive/RouteDrive 中的人工听感与长时间驾驶（仅无头/窗口
  自动测试）；极端温度/低 SOC 下 VVVF 边界与声音的长期行为；多车/AI 交通使用 VVVF 声音（当前
  仍只有玩家车辆走音频控制器）。
