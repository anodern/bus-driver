using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>Input for one call of <see cref="ElectricTractionController.Compute"/>.</summary>
public struct TractionInput {
    /// <summary>Step duration, s. <c>&lt;= 0</c> freezes the torque slew state.</summary>
    public float Dt;

    /// <summary>Drive pedal, [0,1].</summary>
    public float Throttle;

    /// <summary>Brake pedal, [0,1].</summary>
    public float BrakePedal;

    /// <summary>Driver-commanded direction.</summary>
    public DriveSelector Selector;

    /// <summary>Authority gate from the facade (HV READY, door closed, plug absent, path engaged).</summary>
    public bool DrivePermitted;

    /// <summary>Parking brake engaged (disables creep).</summary>
    public bool ParkingBrakeEngaged;

    /// <summary>Whole-vehicle ground contact.</summary>
    public bool Grounded;

    /// <summary>Mechanical torque path engaged.</summary>
    public bool MechanicalPathEngaged;

    /// <summary>ABS active on a driven axle (forbids regen).</summary>
    public bool AbsActive;

    /// <summary>Shift in progress (torque interrupt).</summary>
    public bool ShiftInProgress;

    /// <summary>Vehicle forward speed, m/s.</summary>
    public float ForwardSpeedMs;

    /// <summary>Driven-axle mean angular velocity, rad/s.</summary>
    public float DrivenAxleAngularVelocityRadPerSec;

    /// <summary>Available drive torque at the motor shaft, N·m (motor, SOC and temperature limits applied).</summary>
    public float MaxDriveTorqueNm;

    /// <summary>Available regen torque at the motor shaft, N·m (motor, SOC and temperature limits applied).</summary>
    public float MaxRegenTorqueNm;

    /// <summary>Fixed motor → axle reduction ratio.</summary>
    public float ReductionRatio;

    /// <summary>Regen power limit at the motor shaft, kW.</summary>
    public float MaxRegenPowerKw;
}

/// <summary>Result of one traction-shaping call.</summary>
public struct TractionOutput {
    /// <summary>Drive torque at the motor shaft, N·m; signed (negative in reverse).</summary>
    public float MotorTorqueNm;

    /// <summary>Regen torque magnitude at the motor shaft, N·m (&gt;= 0).</summary>
    public float RegenTorqueNm;

    /// <summary>Unshaped (pre slew-rate) drive target, N·m; signed.</summary>
    public float TargetMotorTorqueNm;

    /// <summary>Reasons the drive output is below the raw pedal demand.</summary>
    public TorqueLimitReason DriveLimit;

    /// <summary>Reasons the regen output is below the raw demand.</summary>
    public RegenLimitReason RegenLimit;
}

/// <summary>
/// Pure BEV pedal shaping: throttle → torque, D creep, coast/brake regen blending, D/R direction
/// gates and torque slew limiting. Engine-independent, deterministic, no shared state.
/// </summary>
public sealed class ElectricTractionController {
    const float PedalEpsilon = 1e-3f;

    readonly TractionControlDefinition _definition;
    readonly float _reductionRatio;
    float _limitedDriveTorqueNm;

    public ElectricTractionController(TractionControlDefinition definition, float reductionRatio) {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _reductionRatio = reductionRatio > 0f ? reductionRatio : 1f;
    }

    /// <summary>Last slew-limited drive torque magnitude, N·m.</summary>
    public float LimitedDriveTorqueNm => _limitedDriveTorqueNm;

    /// <summary>Reset the slew state (respawn / teleport).</summary>
    public void Reset() {
        _limitedDriveTorqueNm = 0f;
    }

    public TractionOutput Compute(in TractionInput input) {
        var output = new TractionOutput();
        float maxDrive = float.IsFinite(input.MaxDriveTorqueNm) ? MathF.Max(0f, input.MaxDriveTorqueNm) : 0f;
        float maxRegen = float.IsFinite(input.MaxRegenTorqueNm) ? MathF.Max(0f, input.MaxRegenTorqueNm) : 0f;
        float speed = float.IsFinite(input.ForwardSpeedMs) ? input.ForwardSpeedMs : 0f;
        float absSpeed = MathF.Abs(speed);

        bool grounded = input.Grounded;
        bool mechanical = input.MechanicalPathEngaged;
        bool shifting = input.ShiftInProgress;
        bool absActive = input.AbsActive;
        bool forward = input.Selector == DriveSelector.Drive;
        bool reverse = input.Selector == DriveSelector.Reverse;
        bool neutral = input.Selector == DriveSelector.Neutral;
        bool directionAllowed = forward
            ? speed >= -MathF.Max(0f, _definition.DirectionChangeMaxSpeedMs)
            : reverse && speed <= MathF.Max(0f, _definition.DirectionChangeMaxSpeedMs);

        if (!input.DrivePermitted) {
            output.DriveLimit |= TorqueLimitReason.Interlock;
        }

        if (!grounded) {
            output.DriveLimit |= TorqueLimitReason.Airborne;
            output.RegenLimit |= RegenLimitReason.Airborne;
        }

        if (!mechanical) {
            output.DriveLimit |= TorqueLimitReason.Interlock;
            output.RegenLimit |= RegenLimitReason.NoMechanicalPath;
        }

        if (shifting) {
            output.DriveLimit |= TorqueLimitReason.Interlock;
            output.RegenLimit |= RegenLimitReason.NoMechanicalPath;
        }

        if (!neutral && !directionAllowed) {
            output.DriveLimit |= TorqueLimitReason.DirectionGate;
            output.RegenLimit |= RegenLimitReason.DirectionGate;
        }

        bool tractionPath = input.DrivePermitted && grounded && mechanical && !shifting && !neutral;

        // ---- Drive demand: pedal plus D-range creep, then slew limiting. ----
        float rawDriveMagnitude = 0f;
        if (tractionPath && directionAllowed) {
            float throttle = Math.Clamp(input.Throttle, 0f, 1f);
            rawDriveMagnitude = throttle * maxDrive;

            if (forward && throttle <= PedalEpsilon && input.BrakePedal <= PedalEpsilon &&
                !input.ParkingBrakeEngaged && absSpeed < _definition.CreepMaxSpeedMs) {
                float creep = absSpeed <= _definition.CreepFullTorqueSpeedMs
                    ? MathF.Max(0f, _definition.CreepTorqueNm)
                    : MathF.Max(0f, _definition.CreepTorqueNm) *
                      (_definition.CreepMaxSpeedMs - absSpeed) /
                      MathF.Max(1e-3f, _definition.CreepMaxSpeedMs - _definition.CreepFullTorqueSpeedMs);
                rawDriveMagnitude = MathF.Max(rawDriveMagnitude, MathF.Min(creep, maxDrive));
            }
        }

        output.TargetMotorTorqueNm = reverse ? -rawDriveMagnitude : rawDriveMagnitude;

        if (input.Dt > 0f && float.IsFinite(input.Dt)) {
            float maxDelta = MathF.Max(0f, _definition.MaxTorqueSlopeNmPerSecond) * input.Dt;
            float desired = MathF.Min(rawDriveMagnitude, maxDrive);
            float delta = Math.Clamp(desired - _limitedDriveTorqueNm, -maxDelta, maxDelta);
            _limitedDriveTorqueNm += delta;
        }

        _limitedDriveTorqueNm = Math.Clamp(_limitedDriveTorqueNm, 0f, maxDrive);
        float appliedDrive = MathF.Min(_limitedDriveTorqueNm, maxDrive);
        output.MotorTorqueNm = reverse ? -appliedDrive : appliedDrive;

        // ---- Regen demand: coast blend and brake-pedal blend, faded out at low speed. ----
        if (!neutral && maxRegen > 0f) {
            bool regenDirectionAllowed = forward ? speed > 0f : reverse && speed < 0f;
            if (absActive) {
                output.RegenLimit |= RegenLimitReason.AbsActive;
            } else if (!grounded) {
                output.RegenLimit |= RegenLimitReason.Airborne;
            } else if (!mechanical || shifting) {
                output.RegenLimit |= RegenLimitReason.NoMechanicalPath;
            } else if (!regenDirectionAllowed) {
                // Never regen across zero speed or against the selected direction: a regen torque
                // applied opposite to the actual rotation can only decelerate, never accelerate.
                output.RegenLimit |= RegenLimitReason.DirectionGate;
                output.RegenLimit |= RegenLimitReason.SpeedTooLow;
            } else if (absSpeed < _definition.RegenMinSpeedMs) {
                output.RegenLimit |= RegenLimitReason.SpeedTooLow;
            } else {
                float fade = absSpeed < _definition.RegenFadeSpeedMs
                    ? (absSpeed - _definition.RegenMinSpeedMs) /
                      MathF.Max(1e-3f, _definition.RegenFadeSpeedMs - _definition.RegenMinSpeedMs)
                    : 1f;
                fade = Math.Clamp(fade, 0f, 1f);

                float throttle = Math.Clamp(input.Throttle, 0f, 1f);
                float brake = Math.Clamp(input.BrakePedal, 0f, 1f);
                float coast = throttle <= 0.02f && brake <= 0.02f
                    ? MathF.Max(0f, _definition.RegenCoastTorqueNm)
                    : 0f;
                float pedal = 0f;
                if (brake > 0f) {
                    float blendRange = _definition.RegenBlendFullFraction - _definition.RegenBlendStartFraction;
                    float blend = blendRange > 1e-6f
                        ? Math.Clamp((brake - _definition.RegenBlendStartFraction) / blendRange, 0f, 1f)
                        : 1f;
                    pedal = MathF.Max(0f, _definition.RegenPedalTorqueNm) * blend;
                }

                float request = MathF.Max(coast, pedal) * fade;
                float motorSpeed = MathF.Abs(input.DrivenAxleAngularVelocityRadPerSec) * _reductionRatio;
                if (motorSpeed > 1e-3f && _definition.MaxRegenPowerKw > 0f) {
                    float powerLimitNm = MathF.Max(0f, _definition.MaxRegenPowerKw) * 1000f / motorSpeed;
                    if (powerLimitNm < request) {
                        output.RegenLimit |= RegenLimitReason.PowerLimit;
                        request = powerLimitNm;
                    }
                }

                if (request > maxRegen) {
                    output.RegenLimit |= RegenLimitReason.PowerLimit;
                    request = maxRegen;
                }

                output.RegenTorqueNm = MathF.Max(0f, request);
            }
        }

        return output;
    }
}
