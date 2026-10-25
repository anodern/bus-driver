using BusDriver.ConsoleHosts;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Default input source: keyboard + analog gamepad through the project InputMap.
///
/// <para>Steering mixes two models. When the left stick is outside the deadzone the source reports
/// <see cref="ProvidesAnalogSteering"/> and writes the raw axis position (direct steering); otherwise
/// it reports the keyboard holds in <see cref="VehicleInputState.SteerLeft"/>/<see cref="SteerRight"/>
/// so the ETS-style keyboard filter in <see cref="SteeringController"/> can take over. This keeps
/// keyboard and pad usable without a settings menu.</para>
/// </summary>
public sealed class GodotVehicleInputSource : IVehicleInputSource {
    /// <summary>Physical deadzone for the analog steering axis.</summary>
    public float AnalogDeadzone = 0.15f;

    /// <summary>Gamepad device index polled for the analog steering axis.</summary>
    public int GamepadDevice = 0;

    public string Name => "Keyboard + Gamepad";
    public bool ProvidesAnalogSteering { get; private set; }

    public void Poll(VehicleInputState input, VehicleCommandState commands, float delta) {
        // Defense in depth: while the debug console is open it owns the keyboard. The vehicle
        // controller already skips polling, but other call sites (debug tools, future AI drivers)
        // must not latch the console's typing as driving input either.
        if (ConsoleInputLock.Active) {
            input.Throttle = 0f;
            input.Brake = 0f;
            input.Clutch = 0f;
            input.Handbrake = 0f;
            input.Steer = 0f;
            input.SteerLeft = false;
            input.SteerRight = false;
            input.ShiftUp = false;
            input.ShiftDown = false;
            input.TrailerAttachDetach = false;
            commands.ClearEdges();
            commands.Horn = false;
            ProvidesAnalogSteering = false;
            return;
        }

        input.Throttle = Godot.Input.GetActionStrength("throttle");
        input.Brake = Godot.Input.GetActionStrength("brake");
        input.Clutch = Godot.Input.GetActionStrength("clutch");
        input.Handbrake = Godot.Input.GetActionStrength("handbrake");

        float analogSteer = Godot.Input.GetJoyAxis(GamepadDevice, JoyAxis.LeftX);
        if (Mathf.Abs(analogSteer) > AnalogDeadzone) {
            ProvidesAnalogSteering = true;
            input.Steer = Mathf.Clamp(analogSteer, -1f, 1f);
            input.SteerLeft = false;
            input.SteerRight = false;
        } else {
            ProvidesAnalogSteering = false;
            bool left = Godot.Input.GetActionStrength("steer_left") > 0.01f;
            bool right = Godot.Input.GetActionStrength("steer_right") > 0.01f;
            input.SteerLeft = left;
            input.SteerRight = right;
            input.Steer = (right ? 1f : 0f) - (left ? 1f : 0f);
        }

        if (Godot.Input.IsActionJustPressed("gear_up")) {
            input.ShiftUp = true;
        }
        if (Godot.Input.IsActionJustPressed("gear_down")) {
            input.ShiftDown = true;
        }
        if (Godot.Input.IsActionJustPressed("rapid_action")) {
            input.TrailerAttachDetach = true;
        }

        commands.DoorToggle |= Godot.Input.IsActionJustPressed("door_toggle");
        commands.LightsCycle |= Godot.Input.IsActionJustPressed("lights_cycle");
        commands.IndicatorLeft |= Godot.Input.IsActionJustPressed("indicator_left");
        commands.IndicatorRight |= Godot.Input.IsActionJustPressed("indicator_right");
        commands.HazardToggle |= Godot.Input.IsActionJustPressed("hazard_lights");
        commands.WiperCycle |= Godot.Input.IsActionJustPressed("wiper_cycle");
        commands.RetarderUp |= Godot.Input.IsActionJustPressed("retarder_up");
        commands.RetarderDown |= Godot.Input.IsActionJustPressed("retarder_down");
        commands.EngineBrakeToggle |= Godot.Input.IsActionJustPressed("engine_brake_toggle");
        commands.ParkingBrakeToggle |= Godot.Input.IsActionJustPressed("parking_brake_toggle");
        commands.Horn |= Godot.Input.IsActionPressed("horn");
    }
}
