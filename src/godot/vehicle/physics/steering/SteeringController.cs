using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Computes per-wheel steer angles with optional Ackermann geometry and speed-sensitive scaling.
/// Supports ETS2-style keyboard steering (hold to turn, auto-center only while moving).
/// </summary>
public sealed class SteeringController {
    private readonly VehiclePreset _preset;
    private float _currentSteer; // normalized wheel position, roughly [-1..1]

    public float CurrentSteer => _currentSteer;

    public SteeringController(VehiclePreset preset) {
        _preset = preset;
    }

    public void Update(
        float analogSteer,
        float steerLeft,
        float steerRight,
        float forwardSpeed,
        float speedMagnitude,
        List<VehicleAxle> axles,
        float dt,
        bool useKeyboardInput) {
        if (dt < 1e-6f) {
            dt = 1e-6f;
        }

        if (_preset.SteeringMode == SteeringInputMode.KeyboardSimulation && useKeyboardInput) {
            if (Mathf.Abs(analogSteer) > 0.12f) {
                UpdateDirect(analogSteer, dt);
            } else {
                UpdateKeyboardSimulation(steerLeft, steerRight, speedMagnitude, dt);
            }
        } else {
            UpdateDirect(analogSteer, dt);
        }

        ApplyWheelAngles(forwardSpeed, axles);
    }

    private void UpdateDirect(float steerInput, float dt) {
        float rateNorm = _preset.SteerRate / Mathf.Max(_preset.MaxSteerAngle, 1f);
        _currentSteer = Mathf.MoveToward(_currentSteer, Mathf.Clamp(steerInput, -1f, 1f), rateNorm * dt);
    }

    private void UpdateKeyboardSimulation(float steerLeft, float steerRight, float speed, float dt) {
        bool left = steerLeft > 0.01f;
        bool right = steerRight > 0.01f;

        if (left && !right) {
            SteerTowardHoldTarget(+1f, speed, dt);
        } else if (right && !left) {
            SteerTowardHoldTarget(-1f, speed, dt);
        } else if (!left && !right) {
            ApplyAutoCenter(speed, dt);
        }

        float maxPos = _preset.SteerKeyboardMaxPosition;
        _currentSteer = Mathf.Clamp(_currentSteer, -maxPos, maxPos);
    }

    private void SteerTowardHoldTarget(float direction, float speed, float dt) {
        float target = HoldTarget(direction, speed);
        float rate = _currentSteer * direction < 0f
            ? _preset.SteerCountersteerRate
            : _preset.SteerKeyboardRate;
        _currentSteer = MoveExpToward(_currentSteer, target, rate, dt);
    }

    private float HoldTarget(float direction, float speed) {
        float absSpeed = Mathf.Abs(speed);
        float lowCap = _preset.SteerKeyboardMaxPosition;
        float highCap = _preset.SteerKeyboardHighSpeedCap;
        float refSpeed = Mathf.Max(_preset.SteerKeyboardLowSpeedReference, 0.1f);

        if (absSpeed >= refSpeed) {
            return direction * highCap;
        }

        float t = absSpeed / refSpeed;
        float cap = Mathf.Lerp(lowCap, highCap, t);
        return direction * cap;
    }

    private void ApplyAutoCenter(float speed, float dt) {
        if (Mathf.Abs(_currentSteer) < 1e-4f) {
            _currentSteer = 0f;
            return;
        }

        float minSpeed = _preset.SteerAutoCenterMinSpeed;
        if (speed < minSpeed) {
            return;
        }

        float divisor = Mathf.Max(_preset.SteerAutoCenterDivisor, 1f);
        float t = Mathf.Clamp(speed / divisor * 60f * dt, 0f, 1f);
        _currentSteer = Mathf.Lerp(_currentSteer, 0f, t);
    }

    private static float MoveExpToward(float current, float target, float rate, float dt) {
        float alpha = 1f - Mathf.Exp(-rate * dt);
        return Mathf.Lerp(current, target, alpha);
    }

    private void ApplyWheelAngles(float forwardSpeed, List<VehicleAxle> axles) {
        float speedT = Mathf.Clamp(Mathf.Abs(forwardSpeed) / Mathf.Max(_preset.SteerSpeedReference, 0.1f), 0f, 1f);
        float speedFactor = Mathf.Lerp(1f, _preset.HighSpeedSteerFactor, speedT);
        float maxAngle = _preset.MaxSteerAngle * speedFactor;
        float baseAngle = _currentSteer * maxAngle;

        float wheelbase = EstimateWheelbase(axles);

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
                float inner = Mathf.RadToDeg(Mathf.Atan(wheelbase * tanA / (wheelbase - 0.5f * track * tanA)));
                float outer = Mathf.RadToDeg(Mathf.Atan(wheelbase * tanA / (wheelbase + 0.5f * track * tanA)));
                float sign = Mathf.Sign(angle);
                if (angle > 0f) {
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

    private static float EstimateWheelbase(List<VehicleAxle> axles) {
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

        if (steerCount > 0 && drivenCount > 0) {
            return Mathf.Max(Mathf.Abs(steerZ / steerCount - drivenZ / drivenCount), 0.5f);
        }
        return 3.6f;
    }
}
