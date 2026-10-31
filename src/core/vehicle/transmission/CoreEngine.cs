using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Vehicle.Transmission;

/// <summary>
/// Engine runtime for the transmission models: turns the pedal/state into a signed crankshaft
/// torque and lets the rotational solver integrate the flywheel speed (no kinematic speed
/// following). The diesel and hybrid paths share it; a hybrid may switch it Off/Cranking/Running.
/// </summary>
public sealed class CoreEngine {
    public readonly EngineDefinition Definition;
    public RotationalBody Body;

    public EngineRunState State = EngineRunState.Running;
    public float NetTorqueNm;
    public float DriveTorqueNm;
    public float DragTorqueNm;
    public float GovernorTorqueNm;
    public float ExhaustTorqueNm;

    /// <summary>External torque-shaping factor used by the shift controller during a hand-over.</summary>
    public float TorqueScale = 1f;

    private float _crankTimer;

    public CoreEngine(EngineDefinition definition, RotationalBody body, bool startRunning) {
        Definition = definition;
        Body = body;
        State = startRunning ? EngineRunState.Running : EngineRunState.Off;
        if (startRunning) {
            Body.Omega = TransmissionMath.RpmToRadPerSec(definition.IdleRpm);
        } else {
            Body.Omega = 0f;
        }
        _crankTimer = 0f;
    }

    public float Rpm => TransmissionMath.RadPerSecToRpm(Body.Omega);

    public void RequestStart() {
        if (State is EngineRunState.Cranking or EngineRunState.Running) {
            return;
        }
        State = EngineRunState.Cranking;
        _crankTimer = 0f;
    }

    public void RequestStop() {
        if (State is EngineRunState.Stopping or EngineRunState.Off) {
            return;
        }
        State = EngineRunState.Stopping;
    }

    public void ForceState(EngineRunState state, float rpm = 0f) {
        State = state;
        _crankTimer = 0f;
        Body.Omega = TransmissionMath.RpmToRadPerSec(rpm);
        NetTorqueNm = DriveTorqueNm = DragTorqueNm = GovernorTorqueNm = ExhaustTorqueNm = 0f;
    }

    public void Reset(bool startRunning) {
        ForceState(startRunning ? EngineRunState.Running : EngineRunState.Off,
            startRunning ? Definition.IdleRpm : 0f);
    }

    /// <summary>Computes this substep's crankshaft torque and writes it to the body.</summary>
    public void Step(float dt, float throttle, bool exhaustRequested, bool present,
        bool startRequest, bool stopRequest) {
        if (!present) {
            State = EngineRunState.Off;
            Body.Omega = 0f;
            NetTorqueNm = DriveTorqueNm = DragTorqueNm = GovernorTorqueNm = ExhaustTorqueNm = 0f;
            Body.ExternalTorque = 0f;
            return;
        }

        if (stopRequest && State is EngineRunState.Running or EngineRunState.Cranking) {
            State = EngineRunState.Stopping;
        }
        if (startRequest && State is EngineRunState.Off or EngineRunState.Stopping) {
            RequestStart();
        }

        float idle = Definition.IdleRpm;
        float max = MathF.Max(Definition.MaxRpm, idle + 1f);
        float pedal = Math.Clamp(throttle, 0f, 1f);
        float rpm = Rpm;
        DriveTorqueNm = 0f;
        GovernorTorqueNm = 0f;
        ExhaustTorqueNm = 0f;
        DragTorqueNm = Definition.DragTorqueNm(rpm);
        float torque;

        switch (State) {
            case EngineRunState.Off:
                // Spin-down friction only; the engine cannot be turned backwards by a drag torque.
                torque = -DragTorqueNm;
                if (Body.Omega <= 0.5f) {
                    Body.Omega = 0f;
                    torque = 0f;
                    DragTorqueNm = 0f;
                }
                break;
            case EngineRunState.Cranking:
                _crankTimer += dt;
                torque = -Definition.CrankingDragTorqueNm - DragTorqueNm;
                if (_crankTimer >= Definition.StartSeconds && rpm >= Definition.StartRpm) {
                    State = EngineRunState.Running;
                }
                break;
            case EngineRunState.Stopping:
                torque = -DragTorqueNm;
                if (rpm < Definition.StopRpm) {
                    State = EngineRunState.Off;
                    Body.Omega = 0f;
                    torque = 0f;
                    DragTorqueNm = 0f;
                }
                break;
            default:
                DriveTorqueNm = pedal * Definition.EvaluateFullLoadTorqueNm(rpm) * Math.Clamp(TorqueScale, 0f, 1.5f);
                if (exhaustRequested && pedal < 0.06f && rpm > idle * 1.15f) {
                    float rpmFactor = Math.Clamp((rpm - idle) / MathF.Max(max - idle, 1f), 0.25f, 1f);
                    ExhaustTorqueNm = Definition.ExhaustBrakeTorqueNm * rpmFactor;
                }
                if (pedal < 0.1f && rpm < idle * 1.2f) {
                    float governor = DragTorqueNm + Definition.IdleCreepTorqueNm
                                     + MathF.Max(0f, idle - rpm) * Definition.IdleGovernorGainNmPerRpm;
                    GovernorTorqueNm = Math.Clamp(governor, 0f, Definition.MaxTorqueNm * 0.35f);
                }
                torque = DriveTorqueNm + GovernorTorqueNm - DragTorqueNm - ExhaustTorqueNm;
                if (rpm >= max - 1f) {
                    torque = MathF.Min(torque, 0f);
                }
                break;
        }

        NetTorqueNm = torque;
        Body.ExternalTorque = torque;
    }

    /// <summary>Clamps a non-driven engine body so it cannot be turned backwards by drag alone.</summary>
    public void ClampReverseRotation() {
        if (Body.Omega < 0f) {
            Body.Omega = 0f;
        }
    }
}
