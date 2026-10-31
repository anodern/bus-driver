using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Fixed-ratio electric drive (single speed). There is no gearbox, clutch or converter: the motor
/// torque acts through one reduction, the output shaft is rigidly tied to the motor, and the model
/// only reports the mechanical path capacity. Direction is an electrical gate, not a gear change.
/// </summary>
public sealed class SingleSpeedModel : TransmissionModelBase {
    private readonly SingleSpeedDefinition _single;
    private RotationalBody _motor = null!;
    private RotationalBody _output = null!;
    private float _appliedMotorTorque;
    private float _lastMotorOmega;

    public SingleSpeedModel(TransmissionDefinition definition) : base(definition) {
        _single = definition.SingleSpeed
                  ?? throw new TransmissionConfigurationException($"{definition.Id}: missing single_speed block");
        Kind = TransmissionKind.SingleSpeed;
        Initialize();
    }

    protected override void Build() {
        _motor = System.AddBody("motor", MathF.Max(Definition.InputInertiaKgM2, 0.05f));
        _output = System.AddBody("output", MathF.Max(Definition.OutputInertiaKgM2, 0.05f));
        OutputBody = _output;
        System.AddGear(_motor, _output, _single.Ratio, "reduction");
    }

    protected override void ResetModel() {
        _appliedMotorTorque = 0f;
        _lastMotorOmega = 0f;
    }

    protected override void AlignInitialState(in TransmissionStepInput input) {
        _motor.Omega = _single.Ratio * input.OutputAngularVelocityRadPerSec;
    }

    protected override void BeginOuterStep(in TransmissionStepInput input) {
        float outputOmega = _output.Omega;
        float directionSign = input.Direction switch {
            TransmissionDirection.Drive => 1f,
            TransmissionDirection.Reverse => -1f,
            _ => 0f,
        };

        float torque = input.MotorTorqueNm;
        if (directionSign == 0f) {
            // Neutral: motor cannot push the vehicle (the HV path is opened by the adapter), but a
            // free-spinning motor is not a brake either.
            _appliedMotorTorque = 0f;
        } else if (MathF.Abs(outputOmega) > 0.4f && MathF.Sign(outputOmega) != directionSign
                   && MathF.Sign(torque) == directionSign) {
            // Direction gate: never drive against the current rolling direction.
            _appliedMotorTorque = 0f;
        } else {
            _appliedMotorTorque = torque;
        }

        float motorRpm = MathF.Abs(TransmissionMath.RadPerSecToRpm(_motor.Omega));
        if (motorRpm > _single.MaxMotorRpm) {
            _appliedMotorTorque = 0f;
            RaiseFault(TransmissionFault.OverSpeed,
                $"motor {motorRpm:0} rpm above {_single.MaxMotorRpm:0} rpm");
        }

        Result.Phase = directionSign == 0f ? TransmissionPhase.Neutral : TransmissionPhase.Steady;
    }

    protected override void PrepareSubstep(float dt) {
        // Recompute the motor target speed from the (boundary) output each substep, then apply the
        // measured motor torque. The gear constraint enforces the fixed ratio.
        _lastMotorOmega = _motor.Omega;
        _motor.ExternalTorque = _appliedMotorTorque;
        _output.ExternalTorque = Input.OutputLoadTorqueNm;
        float loss = Definition.ParasiticTorqueNm
                     + (1f - _single.Efficiency) * MathF.Abs(_appliedMotorTorque);
        ApplyDragTorque(_motor, loss, dt);
    }

    protected override void AfterSubstep(float dt) {
        // Over-speed protection: the electrical drive must not over-rev; capacity goes to zero and
        // the fault is reported (the adapter then removes the torque request).
        float rpm = MathF.Abs(TransmissionMath.RadPerSecToRpm(_motor.Omega));
        if (rpm > _single.MaxMotorRpm * 1.02f) {
            RaiseFault(TransmissionFault.OverSpeed, $"motor over-speed {rpm:0} rpm");
        }
    }

    protected override void PublishResult() {
        Result.EngagedGear = Input.Direction == TransmissionDirection.Neutral ? 0 : 1;
        Result.TargetGear = Result.EngagedGear;
        Result.Ratio = _single.Ratio;
        Result.CvtRatio = 0f;
        Result.MotorRpm = TransmissionMath.RadPerSecToRpm(_motor.Omega);
        Result.C1Locked = true;
        Result.TorqueInterruptionActive = Input.Direction == TransmissionDirection.Neutral;
        PublishShaft(_motor, _appliedMotorTorque);
        PublishShaft(_output);
        Result.Elements.Add(new TransmissionElementState {
            Name = "fixed_reduction",
            CapacityNm = _single.MaxMotorTorqueNm,
            TorqueNm = _appliedMotorTorque,
            SlipRadPerSec = 0f,
            Locked = true,
            TemperatureC = Input.AmbientTemperatureC,
        });
    }

    protected override float InputShaftOmega() => _motor.Omega;

    protected override float MotorShaftOmega() => _motor.Omega;

    protected override float MotorTorque() => _appliedMotorTorque;

    protected override float ComputeDriveTorqueCapacity() {
        if (Input.Direction != TransmissionDirection.Drive) {
            return 0f;
        }
        return _single.MaxMotorTorqueNm * _single.Ratio * _single.Efficiency;
    }

    protected override float ComputeRegenTorqueCapacity() {
        if (Input.Direction == TransmissionDirection.Neutral) {
            return 0f;
        }
        return _single.MaxRegenTorqueNm * _single.Ratio * _single.RegenEfficiency;
    }

    protected override bool ComputePathConnected() => true;
}
