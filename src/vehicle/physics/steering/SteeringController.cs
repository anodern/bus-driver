using System.Collections.Generic;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Computes per-wheel steer angles with Ackermann geometry, speed-sensitive angle scaling and two
/// input models:
/// <list type="bullet">
/// <item><b>Analog</b> (gamepad stick / steering wheel / scripted): the steer input is followed
/// directly, with a speed-dependent slew limit so a flicked stick cannot snap the wheel.</item>
/// <item><b>Keyboard simulation</b> (ETS-style): hold A/D to wind the wheel toward a speed-dependent
/// target, auto-centre only while moving, faster counter-steer when reversing direction.</item>
/// </list>
/// The controller exposes the normalized wheel position for the HUD and a self-aligning torque
/// estimate for force-feedback wheels.
/// </summary>
public sealed class SteeringController {
    private readonly VehiclePreset _preset;
    private float _currentSteer; // normalized steering wheel position [-1..1]
    private float _selfAligningTorque;

    /// <summary>Normalized steering wheel position [-1..1], positive = right.</summary>
    public float CurrentSteer => _currentSteer;

    /// <summary>Estimated self-aligning torque at the steering wheel (Nm, positive = pulls to centre).</summary>
    public float SelfAligningTorque => _selfAligningTorque;

    public SteeringController(VehiclePreset preset) {
        _preset = preset;
    }

    /// <summary>
    /// Centres the steering-wheel state (steering wheel back to straight ahead). Used on respawn /
    /// teleport and by the headless test harness so a reset starts from a clean steering state
    /// instead of keeping the previous manoeuvre's wheel position.
    /// </summary>
    public void Reset() {
        _currentSteer = 0f;
        _selfAligningTorque = 0f;
    }

    public void Update(
        VehicleInputState input,
        bool analogSteering,
        float forwardSpeed,
        float speedMagnitude,
        List<VehicleAxle> axles,
        float dt) {
        if (dt < 1e-6f) {
            dt = 1e-6f;
        }

        float steerInput = ApplyDeadzone(input.Steer);

        if (analogSteering) {
            UpdateAnalog(steerInput, speedMagnitude, dt);
        } else if (_preset.SteeringMode == SteeringInputMode.KeyboardSimulation) {
            // Precedence: digital key holds first, then a scripted/AI partial axis, then auto-centre.
            // A real keyboard reports Steer = ±1 while a key is held (VehicleController.ReadInput /
            // GodotVehicleInputSource), so testing |Steer| first would route every key press through
            // the direct path and leave the keyboard model (wind-up, high-speed cap, auto-centre,
            // faster counter-steer) unreachable. The holds are the authoritative keyboard state.
            if (input.SteerLeft || input.SteerRight) {
                UpdateKeyboardSimulation(input.SteerLeft, input.SteerRight, speedMagnitude, dt);
            } else if (Mathf.Abs(steerInput) > 0.12f) {
                // Non-analog source that writes an axis without the digital holds (scripted tests, AI
                // drivers, steering-wheel drivers): follow the axis directly.
                UpdateDirect(steerInput, speedMagnitude, dt);
            } else {
                UpdateKeyboardSimulation(false, false, speedMagnitude, dt);
            }
        } else {
            UpdateDirect(steerInput, speedMagnitude, dt);
        }

        ApplyWheelAngles(forwardSpeed, axles);
        UpdateSelfAligningTorque(axles, speedMagnitude);
    }

    private float ApplyDeadzone(float steer) {
        float deadzone = Mathf.Clamp(_preset.SteerDeadzone, 0f, 0.5f);
        if (Mathf.Abs(steer) <= deadzone) {
            return 0f;
        }
        float sign = steer < 0f ? -1f : 1f;
        return sign * (Mathf.Abs(steer) - deadzone) / Mathf.Max(1f - deadzone, 1e-3f);
    }

    private void UpdateAnalog(float steerInput, float speed, float dt) {
        float speedT = Mathf.Clamp(speed / Mathf.Max(_preset.SteerSpeedReference, 0.1f), 0f, 1f);
        float slewDegrees = Mathf.Lerp(
            Mathf.Max(_preset.SteerRate, 1f),
            Mathf.Max(_preset.SteerHighSpeedRate, 1f),
            speedT);
        float maxStep = slewDegrees / Mathf.Max(_preset.MaxSteerAngle, 1f) * dt;
        _currentSteer = Mathf.MoveToward(_currentSteer, Mathf.Clamp(steerInput, -1f, 1f), maxStep);
    }

    private void UpdateDirect(float steerInput, float speed, float dt) {
        float speedT = Mathf.Clamp(speed / Mathf.Max(_preset.SteerSpeedReference, 0.1f), 0f, 1f);
        float rateDegrees = Mathf.Lerp(
            Mathf.Max(_preset.SteerRate, 1f),
            Mathf.Max(_preset.SteerHighSpeedRate, 1f),
            speedT);
        float rateNorm = rateDegrees / Mathf.Max(_preset.MaxSteerAngle, 1f);
        _currentSteer = Mathf.MoveToward(_currentSteer, Mathf.Clamp(steerInput, -1f, 1f), rateNorm * dt);
    }

    private void UpdateKeyboardSimulation(bool steerLeft, bool steerRight, float speed, float dt) {
        bool left = steerLeft;
        bool right = steerRight;

        // +1 = right turn (D), -1 = left turn (A), consistent with the direct/analog paths.
        if (left && !right) {
            SteerTowardHoldTarget(-1f, speed, dt);
        } else if (right && !left) {
            SteerTowardHoldTarget(+1f, speed, dt);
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
        // Non-linear speed reduction: the tyre angle falls away quickly above walking speed and
        // then settles on the high-speed cap. Exponent 1 reproduces the legacy linear curve.
        float exponent = Mathf.Max(_preset.SteerSpeedCurveExponent, 0.1f);
        float speedFactor = Mathf.Lerp(1f, _preset.HighSpeedSteerFactor, Mathf.Pow(speedT, exponent));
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

                // The inner wheel of the turn must take the larger angle. Physical side: +X is the
                // vehicle's LEFT (right-handed frame, +Z forward / -X right), so a left turn
                // (angle < 0) has its inner wheel on +X and a right turn has it on -X. The wheel node
                // *names* are not a reliable side indicator (code-built presets put "_L" at -X,
                // while PMG-aligned loaded vehicles put it at +X), so the actual mount X is used.
                float innerSideX = angle > 0f ? -1f : 1f;
                bool leftWheelIsInner = axle.Left.Position.X * innerSideX > 0f;
                if (leftWheelIsInner) {
                    axle.Left.SteerAngle = sign * inner;
                    axle.Right.SteerAngle = sign * outer;
                } else {
                    axle.Right.SteerAngle = sign * inner;
                    axle.Left.SteerAngle = sign * outer;
                }
            } else {
                axle.Left.SteerAngle = angle;
                axle.Right.SteerAngle = angle;
            }
        }
    }

    /// <summary>
    /// Self-aligning torque estimate: the front tyres' lateral force acting behind the steering
    /// axis (pneumatic trail + caster) pushes the wheel back to centre. Used as force-feedback
    /// torque on a physical wheel; a small value at speed also tells the HUD how loaded the front is.
    /// </summary>
    private void UpdateSelfAligningTorque(List<VehicleAxle> axles, float speedMagnitude) {
        float lateralForce = 0f;
        foreach (VehicleAxle axle in axles) {
            if (!axle.Preset.IsSteering) {
                continue;
            }
            lateralForce += axle.Left.LateralForce + axle.Right.LateralForce;
        }

        // Pneumatic trail ~0.06 m plus a speed-dependent centring component.
        float trail = 0.06f;
        float baseTorque = -lateralForce * trail;
        float centring = _currentSteer * Mathf.Clamp(speedMagnitude, 0f, 30f) * 2f;
        _selfAligningTorque = Mathf.Clamp(baseTorque + centring, -60f, 60f);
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
