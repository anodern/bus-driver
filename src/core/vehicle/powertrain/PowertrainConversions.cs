using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Unit-safe conversions between the wheel end and the motor shaft. The drivetrain efficiency is
/// applied exactly once per direction, which is where the gearbox/differential loss is accounted:
/// drive direction <c>wheel work = motor work × η</c>, regen direction
/// <c>motor work = wheel work × η</c>. The Godot adapter must use these helpers instead of applying
/// its own efficiency factor, otherwise the loss would be counted twice.
/// </summary>
public static class PowertrainConversions {
    const float MinEfficiency = 1e-4f;

    /// <summary>Drive-direction (motor → wheel) efficiency, clamped to (0,1].</summary>
    public static float DriveEfficiency(ElectricDrivetrainDefinition definition) =>
        Math.Clamp(definition.DriveEfficiency, MinEfficiency, 1f);

    /// <summary>Regen-direction (wheel → motor) efficiency, clamped to (0,1].</summary>
    public static float RegenEfficiency(ElectricDrivetrainDefinition definition) =>
        Math.Clamp(definition.RegenEfficiency, MinEfficiency, 1f);

    /// <summary>Motor shaft work from wheel work. <paramref name="regenDirection"/> selects η.</summary>
    public static float WheelWorkToMotorShaftWorkJ(ElectricDrivetrainDefinition definition,
                                                   bool regenDirection, float wheelWorkJ) {
        if (!float.IsFinite(wheelWorkJ) || wheelWorkJ <= 0f) {
            return 0f;
        }

        float eta = regenDirection ? RegenEfficiency(definition) : DriveEfficiency(definition);
        return regenDirection ? wheelWorkJ * eta : wheelWorkJ / eta;
    }

    /// <summary>Wheel work from motor shaft work. <paramref name="regenDirection"/> selects η.</summary>
    public static float MotorShaftWorkToWheelWorkJ(ElectricDrivetrainDefinition definition,
                                                   bool regenDirection, float motorShaftWorkJ) {
        if (!float.IsFinite(motorShaftWorkJ) || motorShaftWorkJ <= 0f) {
            return 0f;
        }

        float eta = regenDirection ? RegenEfficiency(definition) : DriveEfficiency(definition);
        return regenDirection ? motorShaftWorkJ / eta : motorShaftWorkJ * eta;
    }

    /// <summary>
    /// Total wheel torque over all driven wheels from a motor shaft torque magnitude, including the
    /// reduction ratio, driven axle count and drivetrain efficiency.
    /// </summary>
    public static float MotorShaftTorqueToWheelTorqueNm(ElectricDrivetrainDefinition definition,
                                                         bool regenDirection, float motorShaftTorqueNm) {
        if (!float.IsFinite(motorShaftTorqueNm)) {
            return 0f;
        }

        float eta = regenDirection ? RegenEfficiency(definition) : DriveEfficiency(definition);
        return motorShaftTorqueNm * MathF.Max(0f, definition.ReductionRatio) *
               Math.Max(0, definition.DrivenAxleCount) * eta;
    }

    /// <summary>Motor shaft torque from the total wheel torque over all driven wheels.</summary>
    public static float WheelTorqueToMotorShaftTorqueNm(ElectricDrivetrainDefinition definition,
                                                         bool regenDirection, float wheelTorqueNm) {
        if (!float.IsFinite(wheelTorqueNm)) {
            return 0f;
        }

        float eta = regenDirection ? RegenEfficiency(definition) : DriveEfficiency(definition);
        float denominator = MathF.Max(1e-4f, MathF.Max(0f, definition.ReductionRatio) *
                                             Math.Max(1, definition.DrivenAxleCount) * eta);
        return wheelTorqueNm / denominator;
    }

    /// <summary>Motor shaft angular velocity from driven-axle angular velocity, rad/s.</summary>
    public static float AxleAngularVelocityToMotorAngularVelocity(ElectricDrivetrainDefinition definition,
                                                                  float axleAngularVelocityRadPerSec) =>
        axleAngularVelocityRadPerSec * MathF.Max(0f, definition.ReductionRatio);

    /// <summary>Motor shaft angular velocity from vehicle forward speed, rad/s.</summary>
    public static float VehicleSpeedToMotorAngularVelocity(ElectricDrivetrainDefinition definition,
                                                            float forwardSpeedMs) {
        float radius = definition.WheelRadiusM;
        if (!(radius > 0f) || !float.IsFinite(forwardSpeedMs)) {
            return 0f;
        }

        return forwardSpeedMs / radius * MathF.Max(0f, definition.ReductionRatio);
    }

    /// <summary>Angular velocity to rpm.</summary>
    public static float RadPerSecToRpm(float angularVelocityRadPerSec) =>
        angularVelocityRadPerSec * 60f / (2f * MathF.PI);
}
