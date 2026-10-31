using System.Text;
using BusDriver.Core.Vehicle.Powertrain;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Minimal on-screen telemetry for a vehicle: speed, RPM, gear and per-wheel grounded / load / slip.
/// Shows a warning when any wheel hits suspension travel limits.
/// </summary>
public partial class VehicleDebugHud : CanvasLayer {
    public VehicleController Target;
    public VehicleMultiViewCamera Camera;

    private Label _label;
    private Label _warning;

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
        _warning = new Label {
            Position = new Vector2(16, 16),
            Theme = null,
            Visible = false,
        };
        _warning.AddThemeColorOverride("font_color", new Color(1f, 0.35f, 0.2f));
        _warning.AddThemeColorOverride("font_outline_color", Colors.Black);
        _warning.AddThemeConstantOverride("outline_size", 5);
        AddChild(_warning);

        _label = new Label {
            Position = new Vector2(16, 16),
            Theme = null,
        };
        _label.AddThemeColorOverride("font_color", Colors.White);
        _label.AddThemeColorOverride("font_outline_color", Colors.Black);
        _label.AddThemeConstantOverride("outline_size", 4);
        AddChild(_label);
    }

    public override void _Process(double delta) {
        if (Target == null || _label == null) {
            return;
        }

        UpdateSuspensionWarning();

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
        _label.Text = sb.ToString();
        _label.Position = new Vector2(16, _warning.Visible ? _warning.Size.Y + 20f : 16f);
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
