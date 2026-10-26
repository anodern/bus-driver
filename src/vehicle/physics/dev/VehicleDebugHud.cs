using System.Text;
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
        sb.AppendLine("--- Wheels (G=ground | load N | cmp% | fSlip | sSlip) ---");
        foreach (VehicleAxle axle in Target.Axles) {
            sb.AppendLine(
                $"{axle.Preset.Name,-7} L[{Mark(axle.Left)} {axle.Left.Load,7:0} {CompressionPct(axle.Left),4} {axle.Left.ForwardSlip,6:0.00} {axle.Left.SidewaysSlip,6:0.00}] " +
                $"R[{Mark(axle.Right)} {axle.Right.Load,7:0} {CompressionPct(axle.Right),4} {axle.Right.ForwardSlip,6:0.00} {axle.Right.SidewaysSlip,6:0.00}]");
        }
        _label.Text = sb.ToString();
        _label.Position = new Vector2(16, _warning.Visible ? _warning.Size.Y + 20f : 16f);
    }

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
