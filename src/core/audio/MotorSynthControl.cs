using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// 一帧电机声学控制量：由步末 <see cref="ElectricMotorAudioFrame"/> 映射而来，传递到具体合成后端。
/// 这是纯控制数据，不允许反向写物理量。转速带符号（倒车为负），基频/载波用幅值。
/// </summary>
public struct MotorSynthControl {
    /// <summary>电机轴转速 rpm，带符号（负 = 倒车）。</summary>
    public float Rpm;
    /// <summary>负载 0..1。</summary>
    public float Load01;
    /// <summary>定子电气频率 Hz（≥0，含转差；不可用时为 0）。</summary>
    public float ElectricalFrequencyHz;
    /// <summary>转差标幺（正=驱动，负=回收）。</summary>
    public float Slip;
    /// <summary>定子电压 V RMS。</summary>
    public float StatorVoltageV;
    /// <summary>磁通标幺。</summary>
    public float FluxPerUnit;
    /// <summary>载波/开关频率 Hz（0 = 无调制模型）。</summary>
    public float CarrierFrequencyHz;
    /// <summary>调制方式。</summary>
    public MotorModulationMode Modulation;
    /// <summary>逆变器使能（HV 闭合且无故障）。</summary>
    public bool Enabled;
    /// <summary>励磁状态（零速时可产生低电平磁化音）。</summary>
    public bool ExcitationEnabled;
    /// <summary>当前驱动。</summary>
    public bool Driving;
    /// <summary>当前回收。</summary>
    public bool Regenerating;
    /// <summary>当前滑行（无驱动/无回收，但有转速）。</summary>
    public bool Coasting;
    /// <summary>极对数（0 = 未知）。</summary>
    public int PolePairs;
    /// <summary>电流来源。</summary>
    public MotorCurrentProvenance CurrentProvenance;
    /// <summary>定子电流估计 A RMS（仅 CurrentProvenance != Unavailable 时使用）。</summary>
    public float StatorCurrentArms;

    // ---------------------------------------------------------------------------------------------
    // TP1-TP3 drive-program / stage / carrier-authority control (docs/vvvf-traction-program-design.md
    // §2, §5.3, §6). All defaults are inert (false/null/0) so legacy, generic, diesel and hybrid paths
    // are bit-for-bit unchanged. The physical layer is the only authority: the audio layer uses these
    // fields to pick a timbre bank and to decide whether a 0-Hz carrier is legal or merely missing.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Observable drive-program status of the step (<see cref="DriveProgramStatus.Legacy"/> when the
    /// legacy carrier definition runs). Only <see cref="DriveProgramStatus.Loaded"/> implies
    /// <see cref="ProgramActive"/>.
    /// </summary>
    public DriveProgramStatus ProgramStatus;

    /// <summary>Active stage id (shared immutable string, may be null).</summary>
    public string StageId;

    /// <summary>
    /// Acoustic map id published by the physical stage (may be null/empty). The synth maps it to a
    /// timbre bank from the profile's <c>stage_maps</c>; it never selects a real-vehicle stage.
    /// </summary>
    public string AcousticMapId;

    /// <summary>Active stage index (informational; 0 with no program).</summary>
    public int StageIndex;

    /// <summary>
    /// True when a loaded drive program is executing. With <see cref="StateAuthority"/> this is what
    /// makes <see cref="CarrierAvailable"/> authoritative instead of "derive a carrier from profile".
    /// </summary>
    public bool ProgramActive;

    /// <summary>
    /// True when the physical layer published an authoritative modulation state (im_vvvf model) rather
    /// than the audio layer having to guess. When false the legacy profile carrier fallback runs exactly
    /// as before (audition-only / no electrical snapshot).
    /// </summary>
    public bool StateAuthority;

    /// <summary>
    /// True when the inverter is legally modulating. This is the distinction between a legal 0-Hz /
    /// no-carrier program stage and a missing value: with authority a false value means "no carrier",
    /// never "fall back to the configured 4000 Hz".
    /// </summary>
    public bool CarrierAvailable;

    /// <summary>Carrier relation of the active stage (asynchronous / synchronous / not applicable).</summary>
    public MotorCarrierRelation CarrierRelation;

    /// <summary>Synchronization state of the active stage (Locked only when an exact average ratio holds).</summary>
    public SynchronizationState SynchronizationState;

    /// <summary>True when the requested carrier was clamped by the hardware carrier range.</summary>
    public bool CarrierLimited;

    /// <summary>Requested (unclamped) carrier, Hz; 0 when not applicable.</summary>
    public float RequestedCarrierHz;

    /// <summary>Requested synchronous pulse ratio q (0 for asynchronous stages).</summary>
    public float RequestedPulseRatio;

    /// <summary>Resolved carrier / electrical frequency (0 when unavailable).</summary>
    public float ResolvedPulseRatio;

    /// <summary>Effective operating mode (Disabled/ExcitedIdle/Motoring/Coasting/Regenerating/Faulted).</summary>
    public ElectricOperatingMode OperatingMode;

    /// <summary>Working region derived from the implemented electrical operating point.</summary>
    public ElectricPowerRegion PowerRegion;

    /// <summary>Kind of the last published program transition (None = no transition).</summary>
    public TractionTransitionKind TransitionKind;

    /// <summary>Progress of the published transition [0,1] (informational; the synth uses its own envelope).</summary>
    public float TransitionProgress;

    /// <summary>
    /// Program-declared audio crossfade duration for the published transition, s. 0 = unset (the
    /// acoustic map's <c>transition_seconds</c> or the synth default 0.08 s is used).
    /// </summary>
    public float AudioTransitionSeconds;

    // ---------------------------------------------------------------------------------------------
    // TP4-TP7 reference modulation control (docs/vvvf-modulation-development-plan.md §5, §6, §8).
    // The physical layer owns the executed pattern / phase anchor / voltage capability; the synth only
    // renders it. All defaults are inert (LegacyCarrier / null / false / 0) so the legacy carrier path
    // (schema v1, generic, diesel, hybrid, audition fixtures) stays bit-for-bit unchanged.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Normalized modulation kind of the effective stage. <see cref="ModulationKind.LegacyCarrier"/>
    /// keeps the old profile-carrier path; the reference patterns are rendered from <see cref="Pattern"/>.
    /// </summary>
    public ModulationKind ModulationKind;

    /// <summary>
    /// Shared immutable reference modulation pattern of the effective stage (null = legacy carrier).
    /// Never mutated or owned by the audio layer.
    /// </summary>
    public ModulationPattern? Pattern;

    /// <summary>
    /// Shared electrical phase anchor, rad [0, 2π), derived by the physical layer from signed f_e and
    /// simulation time. The synth reconstructs its own continuous phase from the simulation clock and
    /// applies only bounded corrections toward this anchor (never a Reset).
    /// </summary>
    public float ElectricalPhaseRad;

    /// <summary>
    /// True when the pattern events are derived from <see cref="ElectricalPhaseRad"/> (phase-anchored).
    /// False keeps the audio phase free-running (audition / average-only reliability).
    /// </summary>
    public bool PhaseAnchored;

    /// <summary>Actual fold angle of a corner-fold stage, rad (0 for other modes / six-step terminal).</summary>
    public float FoldAngleRad;

    /// <summary>
    /// Actual high pulses per bridge leg per full electrical cycle (1 = single pulse / six-step
    /// terminal; 0 = asynchronous carrier mode). Also used as the synchronous carrier pulse ratio q.
    /// </summary>
    public int PulseNumber;

    /// <summary>Actual switching edge rate per bridge leg, Hz (SixStep: 2·|f_e|; not a triangular carrier).</summary>
    public float EdgesPerLegHz;

    /// <summary>
    /// True when the stage requests an intentional asynchronous carrier step (program B 500 → 175 Hz).
    /// The synth then steps the carrier target at the control boundary instead of slewing it.
    /// </summary>
    public bool CarrierStep;

    /// <summary>Actual fundamental line-to-line RMS voltage used for flux/torque, V (0 = unavailable).</summary>
    public float ActualFundamentalV;

    /// <summary>Fundamental line-line RMS capability of the executed modulation, V (0 = unavailable).</summary>
    public float AvailableFundamentalV;

    /// <summary>Unclamped fundamental line-line RMS voltage demand, V (0 = unavailable).</summary>
    public float VoltageDemandV;

    /// <summary>Actual modulation index (ActualFundamentalV / AvailableFundamentalV; 0 = unavailable).</summary>
    public float ModulationIndex;

    /// <summary>Phase-lock evidence level of the active pattern (distinct from average carrier locking).</summary>
    public PatternLockState PatternLock;

    /// <summary>
    /// Simulation timestamp of this snapshot, seconds. The audio clock uses it to correct the
    /// predicted oscillator phase at the exact same point instead of adding the physical phase on
    /// top of an already-integrated phase. Negative/NaN = unavailable (free-running audio clock).
    /// </summary>
    public float ControlTimeSeconds;

    /// <summary>Vehicle ground speed, km/h (abs; 0 = unavailable). Used only by the actuator layer.</summary>
    public float SpeedKph;
}

/// <summary>
/// 电机声合成后端的统一接口。实现必须是确定性的、无分配（Render 内）、可 Reset 相位/滤波状态；
/// 控制值可在任意 block 边界更新，跨 block 相位连续。
/// </summary>
public interface IMotorSynth {
    /// <summary>写入本 block 的控制量（采样域内部自行平滑，避免阶跃）。</summary>
    void SetControl(in MotorSynthControl control);

    /// <summary>渲染 2 声道交错样本（长度必须为偶数）。不得分配托管内存。</summary>
    void Render(Span<float> interleavedStereo);

    /// <summary>清空相位/滤波器/噪声状态（重生、传送、恢复播放时用）。</summary>
    void Reset();
}
