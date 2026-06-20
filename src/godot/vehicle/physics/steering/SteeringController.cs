using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Computes per-wheel steer angles with optional Ackermann geometry and speed-sensitive scaling.
/// Operates on the axles registered by the <see cref="VehicleController"/>.
/// </summary>
public sealed class SteeringController {
    private readonly VehiclePreset _preset;
    private float _currentSteer; // smoothed steering wheel position [-1..1]

    public float CurrentSteer => _currentSteer;

    public SteeringController(VehiclePreset preset) {
        _preset = preset;
    }

    /// <summary>
    /// Updates steer angles for all steering axles.
    /// </summary>
    /// <param name="steerInput">Raw steering input [-1..1].</param>
    /// <param name="forwardSpeed">Signed forward speed, m/s (for speed-sensitive steering).</param>
    /// <param name="axles">Runtime axle list.</param>
    /// <param name="dt">Physics delta.</param>
    public void Update(float steerInput, float forwardSpeed, List<VehicleAxle> axles, float dt) {
        // Slew the steering wheel toward the input.
        float rateNorm = _preset.SteerRate / Mathf.Max(_preset.MaxSteerAngle, 1f);
        _currentSteer = Mathf.MoveToward(_currentSteer, Mathf.Clamp(steerInput, -1f, 1f), rateNorm * dt);

        // Speed sensitive reduction.
        float speedT = Mathf.Clamp(Mathf.Abs(forwardSpeed) / Mathf.Max(_preset.SteerSpeedReference, 0.1f), 0f, 1f);
        float speedFactor = Mathf.Lerp(1f, _preset.HighSpeedSteerFactor, speedT);
        float maxAngle = _preset.MaxSteerAngle * speedFactor;
        float baseAngle = _currentSteer * maxAngle;

        // Find wheelbase for Ackermann: distance from steering axle to the average of non-steering axles.
        float steerZ = 0f;
        int steerCount = 0;
        float drivenZ = 0f;
        int drivenCount = 0;
        foreach (VehicleAxle axle in axles) {
            if (axle.Preset.IsSteering) {
                steerZ += axle.Preset.PositionZ;
                steerCount++;
            } else {
                drivenZ += axle.Preset.PositionZ;
                drivenCount++;
            }
        }
        float wheelbase = 3.6f;
        if (steerCount > 0 && drivenCount > 0) {
            wheelbase = Mathf.Abs(steerZ / steerCount - drivenZ / drivenCount);
            wheelbase = Mathf.Max(wheelbase, 0.5f);
        }

        foreach (VehicleAxle axle in axles) {
            if (!axle.Preset.IsSteering) {
                axle.Left.SteerAngle = 0f;
                axle.Right.SteerAngle = 0f;
                continue;
            }

            float angle = baseAngle * axle.Preset.SteerCoefficient;
            if (_preset.UseAckermann && Mathf.Abs(angle) > 0.01f) {
                float track = Mathf.Max(axle.Preset.TrackWidth, 0.1f);
                float rad = Mathf.DegToRad(Mathf.Abs(angle));
                float tanA = Mathf.Tan(rad);
                // Inner wheel turns more than the outer wheel.
                float inner = Mathf.RadToDeg(Mathf.Atan(wheelbase * tanA / (wheelbase - 0.5f * track * tanA)));
                float outer = Mathf.RadToDeg(Mathf.Atan(wheelbase * tanA / (wheelbase + 0.5f * track * tanA)));
                float sign = Mathf.Sign(angle);
                if (angle > 0f) {
                    // Turning right: right wheel is inner.
                    axle.Right.SteerAngle = sign * inner;
                    axle.Left.SteerAngle = sign * outer;
                } else {
                    axle.Left.SteerAngle = sign * inner;
                    axle.Right.SteerAngle = sign * outer;
                }
            } else {
                axle.Left.SteerAngle = angle;
                axle.Right.SteerAngle = angle;
            }
        }
    }
}
