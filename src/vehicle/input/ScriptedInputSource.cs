using System;
using System.Collections.Generic;

namespace BusDriver.Vehicle;

/// <summary>
/// Deterministic input source for headless dynamics tests, replays and cutscenes: the owning code
/// writes the analog values directly and queues discrete commands that are delivered on the next
/// poll. No Godot <c>Input</c> calls, so the same test runs identically headless and windowed.
/// </summary>
public sealed class ScriptedInputSource : IVehicleInputSource {
    public string Name => "Scripted";

    // Analog state (public so tests can change it between physics steps).
    public float Throttle;
    public float Brake;
    public float Clutch;
    public float Steer;
    public float Handbrake;
    public bool AnalogSteering = true;

    public bool ProvidesAnalogSteering => AnalogSteering;

    private readonly Queue<Action<VehicleCommandState>> _commands = new();

    /// <summary>Queues a discrete command action to be applied on the next poll (edge).</summary>
    public void QueueCommand(Action<VehicleCommandState> command) {
        if (command != null) {
            _commands.Enqueue(command);
        }
    }

    /// <summary>Convenience: queues a shift request (positive = up, negative = down) for the next poll.</summary>
    public void QueueShift(int direction) {
        if (direction > 0) {
            _pendingShiftUp = true;
        } else if (direction < 0) {
            _pendingShiftDown = true;
        }
    }

    private bool _pendingShiftUp;
    private bool _pendingShiftDown;

    public void Poll(VehicleInputState input, VehicleCommandState commands, float delta) {
        input.Throttle = Throttle;
        input.Brake = Brake;
        input.Clutch = Clutch;
        input.Handbrake = Handbrake;
        input.Steer = Steer;
        input.SteerLeft = Steer < -0.5f && !AnalogSteering;
        input.SteerRight = Steer > 0.5f && !AnalogSteering;

        if (_pendingShiftUp) {
            input.ShiftUp = true;
            _pendingShiftUp = false;
        }
        if (_pendingShiftDown) {
            input.ShiftDown = true;
            _pendingShiftDown = false;
        }

        while (_commands.Count > 0) {
            _commands.Dequeue()(commands);
        }
    }
}
