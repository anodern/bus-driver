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

    /// <summary>
    /// When true the engine can stall: if the load drags it below
    /// <see cref="EngineDefinition.StallRpm"/> for <see cref="EngineDefinition.StallSeconds"/> it dies
    /// instead of being kept alive by the idle governor. Manual-gearbox models enable this (a driver
    /// who stops in gear without the clutch drags the engine to a stop); automatics leave it off.
    /// </summary>
    public bool AllowStall;

    /// <summary>
    /// True for a diesel without an integrated starter/generator: the starter motor turns the crank
    /// during <see cref="EngineRunState.Cranking"/> instead of the P2 motor through C0.
    /// </summary>
    public bool StarterAssist = true;

    /// <summary>True for the single substep in which the engine stalled (one-shot event flag).</summary>
    public bool JustStalled { get; private set; }

    private float _crankTimer;
    private float _stallTimer;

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
        _stallTimer = 0f;
        JustStalled = false;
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
            JustStalled = false;
            _stallTimer = 0f;
            return;
        }

        JustStalled = false;

        if (stopRequest && State is EngineRunState.Running or EngineRunState.Cranking) {
            State = EngineRunState.Stopping;
        }
        if (startRequest && State is EngineRunState.Off or EngineRunState.Stopping or EngineRunState.Stalled) {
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
                // Shut-down engine being turned by the wheels: compression drag only, it cannot be
                // turned backwards by a drag torque.
                torque = DeadEngineTorque();
                break;
            case EngineRunState.Cranking:
                _crankTimer += dt;
                torque = -Definition.CrankingDragTorqueNm - DragTorqueNm;
                // The starter motor turns the crank up to the firing speed (diesel without ISG); the
                // torque is cut once the crank is above StartRpm so it does not over-speed.
                if (StarterAssist && rpm < Definition.StartRpm) {
                    torque += Definition.StarterTorqueNm;
                }
                if (_crankTimer >= Definition.StartSeconds && rpm >= Definition.StartRpm) {
                    State = EngineRunState.Running;
                }
                break;
            case EngineRunState.Stopping:
                // Fuel is already cut: the engine is still turning on compression work alone.
                torque = DeadEngineTorque();
                if (rpm < Definition.StopRpm) {
                    State = EngineRunState.Off;
                    Body.Omega = 0f;
                    torque = 0f;
                    DragTorqueNm = 0f;
                }
                break;
            case EngineRunState.Stalled:
                // A stalled engine that the wheels drag back above the firing speed refires (bump
                // start), exactly like a diesel with the ignition on that is towed in gear.
                if (AllowStall && rpm >= Definition.StartRpm) {
                    State = EngineRunState.Running;
                    _stallTimer = 0f;
                    goto default;
                }
                // Dead engine: no combustion, no idle governor. It is still a big air pump, so whatever
                // keeps the crank turning (the wheels through the closed clutch) has to overcome the
                // compression drag — that is the resistance a driver feels right after a stall. It stays
                // stalled until the starter cranks it again; it never self-revives at zero rpm.
                torque = DeadEngineTorque();
                break;
            default:
                // A loaded engine that is dragged below stall speed dies. This is the manual-gearbox
                // behaviour when a driver rolls to a stop in gear without pressing the clutch: the
                // wheels drive the engine through the closed clutch faster than the governor can
                // recover, so combustion stops instead of the engine being pulled back up to idle.
                if (AllowStall && rpm < Definition.StallRpm) {
                    _stallTimer += dt;
                    if (_stallTimer >= Definition.StallSeconds) {
                        State = EngineRunState.Stalled;
                        _stallTimer = 0f;
                        JustStalled = true;
                        torque = DeadEngineTorque();
                        break;
                    }
                } else {
                    _stallTimer = 0f;
                }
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

    /// <summary>
    /// Drag torque of a dead (stalled / shut-down) engine: friction plus compression work, so a crank
    /// that the wheels keep turning is a real load on the driveline. The crank can reach exactly zero
    /// rpm (no reverse rotation from drag alone).
    /// </summary>
    private float DeadEngineTorque() {
        DragTorqueNm = Definition.DeadEngineDragTorqueNm(Rpm);
        if (Body.Omega <= 0.5f) {
            Body.Omega = 0f;
            DragTorqueNm = 0f;
            return 0f;
        }
        return -DragTorqueNm;
    }
}
