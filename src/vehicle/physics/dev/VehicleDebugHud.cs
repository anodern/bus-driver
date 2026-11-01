using System.Text;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Dev-only vehicle telemetry, split into two independent UI blocks so the full dump never covers the
/// driving view:
/// <list type="bullet">
/// <item><b>Primary block</b> — compact one-glance traction summary. VVVF vehicles only: program/stage,
/// waveform/pattern, carrier / f_e, voltage utilization and the motor operating point. Always visible.</item>
/// <item><b>Detail block</b> — the complete per-frame dump (wheels, camera, audio, every program field).
/// VVVF vehicles start with it hidden and toggle it with <c>F3</c> (or start shown with
/// <c>BUSDRIVER_DEBUG_HUD_DETAIL=1</c>); diesel/generic vehicles keep the legacy always-on behaviour.</item>
/// </list>
/// A red suspension-limit warning stays above both blocks. The HUD is read-only: it never feeds anything
/// back into the vehicle.
/// </summary>
public partial class VehicleDebugHud : CanvasLayer {
    public VehicleController Target;
    public VehicleMultiViewCamera Camera;

    private VBoxContainer _column = null!;
    private Label _warning = null!;
    private PanelContainer _primaryPanel = null!;
    private Label _primaryLabel = null!;
    private PanelContainer _detailPanel = null!;
    private Label _detailLabel = null!;

    private bool _isVvvf;
    private bool _showDetail;

    /// <summary>Detail block starts visible when <c>BUSDRIVER_DEBUG_HUD_DETAIL=1</c>.</summary>
    private static bool DetailRequestedByEnvironment() {
        string? setting = System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_HUD_DETAIL");
        return !string.IsNullOrWhiteSpace(setting) && setting.Trim() == "1";
    }

    /// <summary>
    /// True when the vehicle uses the VVVF induction drive/program/audio path. These vehicles turn on
    /// the debug telemetry by default so the physical program/stage/carrier state is visible while
    /// driving; diesel/generic vehicles keep the old opt-in behaviour.
    /// </summary>
    public static bool IsVvvfVehicle(VehicleController? vehicle) {
        if (vehicle == null) {
            return false;
        }

        ElectricPowertrain? electric = vehicle.Electric;
        if (electric != null) {
            if (electric.Definition.Motor.DriveModel == MotorDriveModel.ImVvvf) {
                return true;
            }

            if (electric.TractionProgram != null) {
                return true;
            }
        }

        ElectrifiedPowertrainPreset? preset = vehicle.Preset?.Electrified;
        if (preset == null) {
            return false;
        }

        return preset.DriveModel == MotorDriveModel.ImVvvf
               || preset.TractionProgram != null
               || preset.AudioModel == MotorAudioModel.Vvvf;
    }

    /// <summary>
    /// Debug HUD visibility policy: <c>BUSDRIVER_DEBUG_HUD=1</c> forces it on, <c>=0</c> forces it off;
    /// otherwise VVVF vehicles default to on and other vehicles stay off.
    /// </summary>
    public static bool ShouldAutoShow(VehicleController? vehicle) {
        string? setting = System.Environment.GetEnvironmentVariable("BUSDRIVER_DEBUG_HUD");
        if (!string.IsNullOrWhiteSpace(setting)) {
            if (setting.Trim() == "0") {
                return false;
            }

            if (setting.Trim() == "1") {
                return true;
            }
        }

        return IsVvvfVehicle(vehicle);
    }

    public override void _Ready() {
        _showDetail = DetailRequestedByEnvironment();
        _isVvvf = IsVvvfVehicle(Target);

        _column = new VBoxContainer {
            Name = "HudColumn",
            Position = new Vector2(16, 16),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _column.AddThemeConstantOverride("separation", 6);
        AddChild(_column);

        _warning = CreateLabel(new Color(1f, 0.35f, 0.2f), 5);
        _warning.Name = "SuspensionWarning";
        _warning.Visible = false;
        _column.AddChild(_warning);

        _primaryPanel = new PanelContainer {
            Name = "PrimaryBlock",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
            Visible = false,
        };
        _primaryPanel.AddThemeStyleboxOverride("panel",
            PanelStyle(new Color(0.03f, 0.08f, 0.14f, 0.78f), new Color(0.25f, 0.65f, 0.95f, 0.70f)));
        _primaryLabel = CreateLabel(Colors.White, 4);
        _primaryLabel.Name = "PrimaryText";
        _primaryLabel.AddThemeFontSizeOverride("font_size", 14);
        _primaryPanel.AddChild(_primaryLabel);
        _column.AddChild(_primaryPanel);

        _detailPanel = new PanelContainer {
            Name = "DetailBlock",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
        };
        _detailPanel.AddThemeStyleboxOverride("panel",
            PanelStyle(new Color(0f, 0f, 0f, 0.55f), new Color(1f, 1f, 1f, 0.18f)));
        _detailLabel = CreateLabel(Colors.White, 4);
        _detailLabel.Name = "DetailText";
        _detailPanel.AddChild(_detailLabel);
        _column.AddChild(_detailPanel);

        ApplyBlockVisibility();
    }

    public override void _Process(double delta) {
        if (Target == null || _detailLabel == null) {
            return;
        }

        bool vvvf = IsVvvfVehicle(Target);
        if (vvvf != _isVvvf) {
            _isVvvf = vvvf;
            ApplyBlockVisibility();
        }

        UpdateSuspensionWarning();

        if (_isVvvf) {
            _primaryLabel.Text = NormalizeLines(BuildPrimaryText());
        }

        if (DetailVisible) {
            _detailLabel.Text = NormalizeLines(BuildDetailText());
        }
    }

    /// <summary>
    /// Godot's <see cref="Label"/> treats a Windows <c>\r\n</c> pair as two line breaks, so the
    /// <see cref="StringBuilder.AppendLine()"/> default newline would insert a blank line after every
    /// telemetry row. Normalize to <c>\n</c> so the block stays compact (this alone halves its height).
    /// </summary>
    private static string NormalizeLines(string text) {
        return text.ReplaceLineEndings("\n");
    }

    /// <summary><c>F3</c> toggles the detail block on VVVF vehicles; other vehicles keep the legacy dump.</summary>
    public override void _UnhandledInput(InputEvent @event) {
        if (!_isVvvf || @event is not InputEventKey key || !key.Pressed || key.Echo) {
            return;
        }

        if (key.PhysicalKeycode != Key.F3 && key.Keycode != Key.F3) {
            return;
        }

        _showDetail = !_showDetail;
        ApplyBlockVisibility();
        GetViewport().SetInputAsHandled();
    }

    private bool DetailVisible => !_isVvvf || _showDetail;

    private void ApplyBlockVisibility() {
        if (_primaryPanel == null || _detailPanel == null) {
            return;
        }

        _primaryPanel.Visible = _isVvvf;
        _detailPanel.Visible = DetailVisible;
    }

    /// <summary>
    /// Compact VVVF traction summary: the handful of fields that identify what the inverter is doing
    /// (program/stage, modulation pattern, carrier, f_e, voltage utilization, motor operating point).
    /// The full field list stays in the detail block.
    /// </summary>
    private string BuildPrimaryText() {
        DriveProgramState program = default;
        ElectricDriveState drive = default;
        PowertrainStepResult snapshot = default;
        bool haveSnapshot = false;
        bool haveAdapter = false;
        if (Target.Electric != null) {
            haveAdapter = true;
            program = Target.Electric.DriveProgramState;
            if (Target.Electric.Snapshot is { } electricSnapshot) {
                snapshot = electricSnapshot;
                drive = electricSnapshot.Drive;
                haveSnapshot = true;
            }
        } else if (Target.Hybrid != null) {
            haveAdapter = true;
            program = Target.Hybrid.DriveProgramState;
            if (Target.Hybrid.Snapshot is { } hybridSnapshot) {
                snapshot = hybridSnapshot;
                drive = hybridSnapshot.Drive;
                haveSnapshot = true;
            }
        }

        var sb = new StringBuilder();
        string name = string.IsNullOrEmpty(Target.Preset?.DisplayName) ? "VVVF" : Target.Preset.DisplayName;
        string hv = haveSnapshot ? snapshot.HvState.ToString() : "-";
        string soc = haveSnapshot ? $"{snapshot.BatterySoc * 100f:0}%" : "n/a";
        sb.AppendLine($"{name} VVVF | {Target.ForwardSpeed * 3.6f,5:0.0} km/h | HV {hv} | SOC {soc} | " +
                      $"thr {Target.Input.Throttle:0.00} brk {Target.Input.Brake:0.00}");

        bool programActive = haveAdapter && (program.HasStage || program.Status != DriveProgramStatus.Legacy);
        if (programActive) {
            string id = string.IsNullOrEmpty(program.ProgramId) ? "(none)" : program.ProgramId;
            string branch = string.IsNullOrEmpty(program.BranchId) ? "-" : program.BranchId;
            string stage = string.IsNullOrEmpty(program.StageId) ? "-" : program.StageId;
            sb.AppendLine($"Program: {id} | {program.Status} | {branch}[{program.BranchIndex}] -> " +
                          $"{stage}[{program.StageIndex}] | {program.OperatingMode}/{program.RealizedPowerFlow}/" +
                          $"{program.PowerRegion}/{program.RotationDirection} | t {program.ProgramTimeSeconds:0.00}s");
            var waveform = new StringBuilder($"Waveform: {program.ModulationKind} | {program.ModulationAlgorithm} | " +
                                             $"pattern {Disp(program.PatternId)} | lock {program.PatternLock} | " +
                                             $"sync {program.SynchronizationState}");
            if (program.CarrierRelation == MotorCarrierRelation.Synchronous) {
                waveform.Append($" | q {program.ResolvedPulseRatio:0.##} | pulses {program.PulseNumber} | " +
                                $"edges {program.TotalEdgesHz:0}/s");
            }

            if (program.ModulationKind == ModulationKind.CornerFold) {
                waveform.Append($" | fold {program.FoldAngleRad * 180f / MathF.PI:0.0} deg");
            }

            sb.AppendLine(waveform.ToString());
            string carrier = program.CarrierAvailable
                ? $"req {program.RequestedCarrierHz:0} -> res {program.ResolvedCarrierHz:0} Hz" +
                  (program.CarrierLimited ? " LIMITED" : "")
                : "n/a";
            sb.AppendLine($"Carrier: {carrier} | {program.CarrierRelation}/{program.CarrierLaw} | " +
                          $"transition {program.CarrierTransition} | " +
                          $"f_e {(drive.Available ? $"{drive.ElectricalFrequencyHz:0.0} Hz" : "n/a")} | " +
                          $"phase {program.ElectricalPhaseRad:0.00} rad");
            string utilization = program.VoltageUtilizationAvailable
                ? $"{program.VoltageUtilization:0.00}"
                : "n/a";
            sb.AppendLine($"Voltage: demand {program.VoltageDemandV:0}/cap {program.AvailableFundamentalV:0}/" +
                          $"actual {program.ActualFundamentalV:0} V LL RMS | util {utilization} | " +
                          $"MI {program.ModulationIndex:0.000} | limit {program.ModulationLimit} | " +
                          $"incompatible {program.VoltageIncompatible}");
            string transition = program.TransitionSequence > 0
                ? $"{program.TransitionKind} #{program.TransitionSequence} k={program.TransitionProgress:0.00} " +
                  $"({Disp(program.FromStageId)} -> {Disp(program.ToStageId)}, {program.TransitionReason})"
                : "none yet";
            sb.AppendLine($"Transition: {transition} | safety override {program.SafetyOverride}");
        } else if (haveAdapter) {
            sb.AppendLine($"Program: legacy | modulation {drive.Modulation} | " +
                          $"carrier {drive.CarrierFrequencyHz:0} Hz | " +
                          $"f_e {(drive.Available ? $"{drive.ElectricalFrequencyHz:0.0} Hz" : "n/a")} | " +
                          $"V {drive.StatorVoltageV:0}/{drive.AvailableVoltageV:0} | " +
                          $"util {(drive.VoltageUtilizationAvailable ? $"{drive.VoltageUtilization:0.00}" : "n/a")}");
        } else {
            sb.AppendLine("Program: no powertrain adapter");
        }

        if (haveSnapshot) {
            // Round near-zero away from "-0 rpm" when the rotor is at standstill.
            float motorRpm = MathF.Abs(snapshot.MotorRpm) < 0.5f ? 0f : snapshot.MotorRpm;
            sb.AppendLine($"Motor: {motorRpm:0} rpm | {snapshot.MotorTorqueNm:0} N·m | " +
                          $"{snapshot.MotorMechanicalPowerKw:0.0} kW mech / {snapshot.MotorDcPowerKw:0.0} kW dc | " +
                          $"limit {snapshot.DriveLimit}/{snapshot.RegenLimit} | " +
                          $"range {snapshot.RangeKmEstimate:0.0} km");
        }

        sb.AppendLine(_showDetail ? "[F3] hide detail block" : "[F3] show detail block");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Full per-frame telemetry dump (the legacy HUD content).</summary>
    private string BuildDetailText() {
        var sb = new StringBuilder();
        float kmh = Target.ForwardSpeed * 3.6f;
        sb.AppendLine($"{Target.Preset?.DisplayName}");
        sb.AppendLine($"Speed: {kmh,6:0.0} km/h");
        if (Target.Powertrain != null) {
            string gear = Target.Powertrain.Gear switch {
                < 0 => "R",
                0 => "N",
                _ => Target.Powertrain.Gear.ToString(),
            };
            sb.AppendLine($"RPM:   {Target.Powertrain.EngineRpm,6:0} | Gear: {gear} | Clutch: {Target.Powertrain.ClutchEngagement:0.00}");
        }
        sb.AppendLine($"Throttle {Target.Input.Throttle:0.00}  Brake {Target.Input.Brake:0.00}  Steer {Target.Input.Steer:+0.00;-0.00}");
        AppendTransmissionLine(sb);
        if (Camera != null) {
            sb.AppendLine($"Camera: {Camera.GetModeLabel()} [1-7,0=Free]");
            sb.AppendLine(Camera.GetProfileStatusLine());
        }
        VehicleAudioController audio = VehicleAudioController.Find(Target);
        if (audio != null) {
            sb.AppendLine($"Audio: {audio.StateName} | voices {audio.ActiveVoiceCount} | " +
                          $"rpm {audio.EngineRpm:0} | gain {audio.LastEngineGain:0.000} | " +
                          $"pitch {audio.LastEnginePitch:0.00} | horn {(audio.IsHornPlaying ? "on" : "off")}");
            if (audio.MotorLayerCapable) {
                sb.AppendLine($"MotorAudio: {audio.MotorAudioBackend} ({audio.MotorAudioBackendSource}) | " +
                              $"drive {audio.MotorDriveModelKind} | f_e {audio.MotorElectricalFrequencyHz:0} Hz | " +
                              $"carrier {audio.MotorCarrierFrequencyHz:0} Hz | {audio.MotorModulation} | " +
                              $"rpm {audio.MotorRpm:0} load {audio.MotorLoad01:0.00} | " +
                              $"fill {(int)(audio.MotorBufferFill01 * 100f)}% | underruns {audio.MotorVoiceUnderruns}");
            }
        }
        AppendDriveProgramLines(sb, audio);
        sb.AppendLine("--- Wheels (G=ground | load N | cmp% | fSlip | sSlip) ---");
        foreach (VehicleAxle axle in Target.Axles) {
            sb.AppendLine(
                $"{axle.Preset.Name,-7} L[{Mark(axle.Left)} {axle.Left.Load,7:0} {CompressionPct(axle.Left),4} {axle.Left.ForwardSlip,6:0.00} {axle.Left.SidewaysSlip,6:0.00}] " +
                $"R[{Mark(axle.Right)} {axle.Right.Load,7:0} {CompressionPct(axle.Right),4} {axle.Right.ForwardSlip,6:0.00} {axle.Right.SidewaysSlip,6:0.00}]");
        }
        return sb.ToString().TrimEnd();
    }

    private static Label CreateLabel(Color color, int outlineSize) {
        var label = new Label {
            Theme = null,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        label.AddThemeConstantOverride("outline_size", outlineSize);
        return label;
    }

    private static StyleBoxFlat PanelStyle(Color background, Color border) {
        var style = new StyleBoxFlat {
            BgColor = background,
            BorderColor = border,
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6,
        };
        style.SetContentMarginAll(8f);
        return style;
    }

    /// <summary>
    /// Physical-transmission line (docs/transmission-development-plan.md §6/§8): mechanism, definition,
    /// gear/target/preselected, phase, input rpm, slip, temperature, torque interrupt and energy
    /// residual. Read-only from <see cref="TransmissionDisplay"/>; absent on the legacy diesel path or
    /// before the adapter publishes its first step-end snapshot (the line is simply not printed).
    /// </summary>
    private void AppendTransmissionLine(StringBuilder sb) {
        if (!TransmissionDisplay.TryGet(Target, out TransmissionDisplayState transmission)) {
            return;
        }
        sb.AppendLine(transmission.DebugLine());
    }

    /// <summary>
    /// Traction-program (TP1/TP2) diagnostics. The <b>physical</b> layer is the authority, so the
    /// state is read from the vehicle snapshot (<c>Electric/Hybrid.Snapshot.Drive.Program</c>); the
    /// audio controller's mirrored properties are only a fallback for the short window before the
    /// first committed step / when no adapter is attached. Read-only, dev HUD only — it never feeds
    /// anything back into the powertrain.
    /// </summary>
    private void AppendDriveProgramLines(StringBuilder sb, VehicleAudioController audio) {
        DriveProgramState program = default;
        ElectricDriveState drive = default;
        bool haveAdapter = false;
        if (Target.Electric != null) {
            program = Target.Electric.DriveProgramState;
            drive = Target.Electric.Snapshot?.Drive ?? default;
            haveAdapter = true;
        } else if (Target.Hybrid != null) {
            program = Target.Hybrid.DriveProgramState;
            drive = Target.Hybrid.Snapshot?.Drive ?? default;
            haveAdapter = true;
        }

        if (haveAdapter && (program.HasStage || program.Status != DriveProgramStatus.Legacy)) {
            string id = string.IsNullOrEmpty(program.ProgramId) ? "(none)" : program.ProgramId;
            sb.AppendLine($"Program: {id} | {program.Status} | schema v{program.SchemaVersion} | " +
                          $"rev 0x{program.ProgramRevision:X8} | step {program.StepIndex} | " +
                          $"t {program.ProgramTimeSeconds:0.000}s | audio xfade {program.AudioTransitionSeconds:0.00}s");
            if (!string.IsNullOrEmpty(program.StatusMessage)) {
                sb.AppendLine($"  status: {program.StatusMessage}");
            }
            // TP4: schedule authority. The axis value is what the program schedules on; a missing input
            // is published as invalid (never silently treated as 0 Hz / 0 km/h).
            sb.AppendLine($"  Schedule: axis {program.ScheduleAxis} | value {program.ScheduleValue:0.###} " +
                          $"{Disp(program.ScheduleUnit)} | input valid {program.ScheduleInputValid}");
            sb.AppendLine($"  Branch/Stage: {(string.IsNullOrEmpty(program.BranchId) ? "-" : program.BranchId)}" +
                          $"[{program.BranchIndex}] -> " +
                          $"{(string.IsNullOrEmpty(program.StageId) ? "-" : program.StageId)}[{program.StageIndex}] | " +
                          $"acoustic map {Disp(program.AcousticMapId)}");
            sb.AppendLine($"  Requested->Effective: {Disp(program.RequestedStageId)} -> " +
                          $"{Disp(program.StageId)} | divergence " +
                          $"{Disp(program.StageDivergenceReason)}");
            sb.AppendLine($"  Mode: req {program.RequestedOperatingMode} -> {program.OperatingMode} | " +
                          $"flow {program.RealizedPowerFlow} | region {program.PowerRegion} | " +
                          $"rot {program.RotationDirection} | safety override {program.SafetyOverride}");
            // TP5/TP6: executed reference modulation. CarrierAvailable=false is a legal SixStep/corner-fold
            // state (the inverter is still excited and the event rate is still published).
            sb.AppendLine($"  Waveform: {program.ModulationKind} | pattern {Disp(program.PatternId)} | " +
                          $"{program.ModulationAlgorithm}" +
                          (program.Pattern != null ? $" | ref {program.Pattern.PatternId}" : "") +
                          $" | lock {program.PatternLock}");
            sb.AppendLine($"  Events: pulses {program.PulseNumber}/cycle/leg | " +
                          $"edges {program.EdgesPerLegPerCycle}/cycle/leg, " +
                          $"{program.EdgesPerLegHz:0.#}/leg/s, total {program.TotalEdgesHz:0.#}/s | " +
                          $"phase {program.ElectricalPhaseRad:0.000} rad | " +
                          $"fold {program.FoldAngleRad * 180f / MathF.PI:0.0} deg");
            sb.AppendLine($"  Carrier: req {program.RequestedCarrierHz:0.#} -> res {program.ResolvedCarrierHz:0.#} Hz" +
                          $"{(program.CarrierLimited ? " LIMITED" : "")} | {program.CarrierRelation}/{program.CarrierLaw}" +
                          $" | transition {program.CarrierTransition} | avail {program.CarrierAvailable} | " +
                          $"src {program.CarrierSource} | " +
                          $"q req {program.RequestedPulseRatio:0.##} -> res {program.ResolvedPulseRatio:0.###} | " +
                          $"sync {program.SynchronizationState}");
            sb.AppendLine($"  Electrical: f_e {(drive.Available ? $"{drive.ElectricalFrequencyHz:0.0} Hz" : "n/a")} | " +
                          $"V req {program.VoltageRequestV:0} / avail {program.AvailableVoltageV:0} V" +
                          (program.VoltageUtilizationAvailable
                              ? $" | util {program.VoltageUtilization:0.00}"
                              : " | util n/a") +
                          $" | excitation {program.ExcitationEnabled}");
            sb.AppendLine($"  Fundamental: demand {program.VoltageDemandV:0} / capability " +
                          $"{program.AvailableFundamentalV:0} / actual {program.ActualFundamentalV:0} V " +
                          $"(LL RMS) | MI {program.ModulationIndex:0.000} | limit {program.ModulationLimit} | " +
                          $"incompatible {program.VoltageIncompatible} | drive loss " +
                          $"{drive.ExtraLossKw:0.00} kW");
            sb.AppendLine($"  Transition: {program.TransitionKind}" +
                          (program.TransitionSequence > 0
                              ? $" #{program.TransitionSequence} k={program.TransitionProgress:0.00} " +
                                $"({Disp(program.FromStageId)} -> {Disp(program.ToStageId)}, {program.TransitionReason})"
                              : " (none yet)"));
            return;
        }

        // Fallback: the audio layer mirrors the last published program frame (§6). Properties are
        // read defensively: the audio controller may be absent, or its backend may not publish them.
        if (audio == null || !audio.MotorProgramActive) {
            return;
        }
        sb.AppendLine($"ProgramAudio: {audio.MotorProgramId ?? "(none)"} | {audio.MotorProgramStatus} | " +
                      $"branch {Disp(audio.MotorBranchId)} | stage {Disp(audio.MotorStageId)} | " +
                      $"map {Disp(audio.MotorAcousticMapId)} | sync {audio.MotorSyncState} | " +
                      $"{audio.MotorCarrierRelation} carrier " +
                      $"{(audio.MotorCarrierAvailable ? $"{audio.MotorCarrierFrequencyHz:0} Hz" : "n/a")}" +
                      $"{(audio.MotorCarrierLimited ? " LIMITED" : "")} | q {audio.MotorRequestedPulseRatio:0.##} | " +
                      $"mode {audio.MotorOperatingMode} | region {audio.MotorPowerRegion} | " +
                      $"util {audio.MotorVoltageUtilization:0.00} | blend {audio.MotorAcousticMapBlend01:0.00} | " +
                      $"transition {audio.MotorTransitionKind} k={audio.MotorTransitionProgress:0.00}");
        // TP5/TP6 audio mirror: executed pattern / event / voltage state as published to the synth. Only
        // used before the first committed snapshot exists; the snapshot lines above are authoritative.
        sb.AppendLine($"  WaveformAudio: {audio.MotorModulationKind} | pattern " +
                      $"{Disp(audio.MotorPatternId ?? audio.MotorPatternIdInUse)} | lock " +
                      $"{audio.MotorPatternLock} | pulses {audio.MotorPulseNumber} | " +
                      $"edges {audio.MotorEdgesPerLegHz:0.#}/leg/s | " +
                      $"fold {audio.MotorFoldAngleRad * 180f / MathF.PI:0.0} deg | " +
                      $"phase {audio.MotorElectricalPhaseRad:0.000} rad | " +
                      $"carrier transition {audio.MotorCarrierTransition} | " +
                      $"V state demand {audio.MotorVoltageDemandV:0} -> actual " +
                      $"{audio.MotorActualFundamentalV:0} / capability {audio.MotorAvailableFundamentalV:0} | " +
                      $"limit {audio.MotorModulationLimit} | incompatible {audio.MotorVoltageIncompatible}");
    }

    private static string Disp(string? value) => string.IsNullOrEmpty(value) ? "-" : value;

    private void UpdateSuspensionWarning() {
        if (_warning == null) {
            return;
        }

        var lines = new StringBuilder();
        foreach (VehicleAxle axle in Target.Axles) {
            AppendLimitLine(lines, axle.Preset.Name, "L", axle.Left);
            AppendLimitLine(lines, axle.Preset.Name, "R", axle.Right);
        }

        if (lines.Length == 0) {
            _warning.Visible = false;
            _warning.Text = "";
            return;
        }

        _warning.Visible = true;
        _warning.Text = "⚠ 悬架极限\n" + lines.ToString().TrimEnd();
    }

    private static void AppendLimitLine(StringBuilder sb, string axleName, string side, WheelController wheel) {
        if (!wheel.IsSuspensionAtLimit) {
            return;
        }
        string kind = wheel.SpringState switch {
            Spring.ExtensionState.BottomedOut => "压到底",
            Spring.ExtensionState.OverExtended => "拉满(离地)",
            _ => "极限",
        };
        sb.AppendLine($"  {axleName} {side}: {kind} ({wheel.SpringCompression * 100f:0}%)");
    }

    private static string Mark(WheelController wheel) {
        if (wheel.IsSuspensionAtLimit) {
            return "!";
        }
        return wheel.IsGrounded ? "G" : "-";
    }

    private static string CompressionPct(WheelController wheel) =>
        $"{wheel.SpringCompression * 100f,3:0}%";
}
