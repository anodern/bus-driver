using BusDriver.ConsoleHosts;
using BusDriver.Core.Vehicle.Input;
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
///
/// <para>Pedals behave like real pedals. A keyboard key is a digital switch, so it drives a
/// <see cref="KeyboardPedalRamp"/> that builds and releases travel gradually; a pedal key alone
/// stops short of full travel (no instant 0/1, no emergency braking from a key tap), while holding
/// <see cref="PedalBoostAction"/> ramps faster and allows 100%. Gamepad triggers keep their analog
/// value untouched.</para>
/// </summary>
public sealed class GodotVehicleInputSource : IVehicleInputSource {
    /// <summary>InputMap action that boosts keyboard pedal travel (default: Shift).</summary>
    public const string PedalBoostAction = "pedal_boost";

    /// <summary>Physical deadzone for the analog steering axis.</summary>
    public float AnalogDeadzone = 0.15f;

    /// <summary>Gamepad device index polled for the analog steering axis.</summary>
    public int GamepadDevice = 0;

    /// <summary>Raw trigger axis above which a pedal follows the gamepad value instead of the keyboard ramp.</summary>
    public float AnalogPedalDeadzone = 0.06f;

    /// <summary>InputMap strength above which a keyboard pedal key counts as held.</summary>
    public float DigitalPressThreshold = 0.05f;

    private readonly KeyboardPedalRamp _pedals = KeyboardPedalRamp.CreateDefault();

    /// <summary>Keyboard pedal ramp state; exposed for tests and debug readouts.</summary>
    public KeyboardPedalRamp Pedals => _pedals;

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
            _pedals.Reset();
            return;
        }

        bool boost = Godot.Input.IsActionPressed(PedalBoostAction);
        input.Throttle = ReadTriggerPedal(PedalAxis.Throttle, "throttle", JoyAxis.TriggerRight, boost, delta);
        input.Brake = ReadTriggerPedal(PedalAxis.Brake, "brake", JoyAxis.TriggerLeft, boost, delta);
        input.Clutch = ReadDigitalPedal(PedalAxis.Clutch, "clutch", boost, delta);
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
        commands.EngineStart |= Godot.Input.IsActionJustPressed("engine_start");
        commands.Horn |= Godot.Input.IsActionPressed("horn");
    }

    /// <summary>
    /// Pedals with a real analog trigger axis (throttle/brake). While the pad trigger is above the
    /// deadzone the gamepad value wins; otherwise the keyboard ramp takes over so keyboard and pad
    /// share the same pedal state machine.
    /// </summary>
    private float ReadTriggerPedal(PedalAxis axis, string action, JoyAxis joyAxis, bool boost, float delta) {
        float analogTravel = Mathf.Clamp(Godot.Input.GetJoyAxis(GamepadDevice, joyAxis), 0f, 1f);
        if (analogTravel > AnalogPedalDeadzone) {
            _pedals.TrackAnalog(axis, analogTravel);
            return _pedals.Value(axis);
        }
        return ReadDigitalPedal(axis, action, boost, delta);
    }

    /// <summary>Digital keyboard pedal (or a pad button mapped to the action) through the ramp.</summary>
    private float ReadDigitalPedal(PedalAxis axis, string action, bool boost, float delta) {
        bool pressed = Godot.Input.GetActionStrength(action) > DigitalPressThreshold;
        return _pedals.Step(axis, pressed, boost, delta);
    }
}
