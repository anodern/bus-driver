using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Distributes service-brake and handbrake torque to the wheels, with a first-order air-brake
/// build-up lag. For trailers the applied pressure is driven by the towing vehicle.
/// </summary>
public sealed class BrakeController {
    private readonly VehiclePreset _preset;

    /// <summary>Smoothed brake pressure [0..1] after the air-system lag.</summary>
    public float Pressure { get; private set; }

    public BrakeController(VehiclePreset preset) {
        _preset = preset;
    }

    /// <summary>
    /// Applies brakes to all axles.
    /// </summary>
    /// <param name="brakeInput">Commanded service-brake [0..1].</param>
    /// <param name="handbrakeInput">Commanded hand/park brake [0..1].</param>
    /// <param name="axles">Runtime axles.</param>
    /// <param name="dt">Physics delta.</param>
    public void Update(float brakeInput, float handbrakeInput, List<VehicleAxle> axles, float dt) {
        float target = Mathf.Clamp(brakeInput, 0f, 1f);
        float tau = Mathf.Max(_preset.BrakeResponseTime, 1e-3f);
        // First-order lag toward the commanded pressure.
        Pressure = Mathf.Lerp(Pressure, target, 1f - Mathf.Exp(-dt / tau));

        float hb = Mathf.Clamp(handbrakeInput, 0f, 1f);

        foreach (VehicleAxle axle in axles) {
            float service = Pressure * _preset.MaxBrakeTorque * axle.Preset.BrakeCoefficient;
            float park = hb * _preset.HandbrakeTorque * axle.Preset.HandbrakeCoefficient;
            float torque = service + park;
            axle.Left.BrakeTorque = torque;
            axle.Right.BrakeTorque = torque;
        }
    }
}
