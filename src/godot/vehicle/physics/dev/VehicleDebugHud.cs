using System.Text;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Minimal on-screen telemetry for a vehicle: speed, RPM, gear and per-wheel grounded / load / slip.
/// </summary>
public partial class VehicleDebugHud : CanvasLayer {
    public VehicleController Target;

    private Label _label;

    public override void _Ready() {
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
        sb.AppendLine("--- Wheels (grounded | load N | fSlip | sSlip) ---");
        foreach (VehicleAxle axle in Target.Axles) {
            sb.AppendLine(
                $"{axle.Preset.Name,-7} L[{Mark(axle.Left.IsGrounded)} {axle.Left.Load,7:0} {axle.Left.ForwardSlip,6:0.00} {axle.Left.SidewaysSlip,6:0.00}] " +
                $"R[{Mark(axle.Right.IsGrounded)} {axle.Right.Load,7:0} {axle.Right.ForwardSlip,6:0.00} {axle.Right.SidewaysSlip,6:0.00}]");
        }
        _label.Text = sb.ToString();
    }

    private static string Mark(bool grounded) => grounded ? "G" : "-";
}
