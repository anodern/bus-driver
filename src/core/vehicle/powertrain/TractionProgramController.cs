using System;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// TP1 runtime executor for one compiled traction program. One instance per vehicle: the shared
/// <see cref="CompiledTractionProgram"/> is immutable, all branch/stage/residency/guard/sync/transition
/// state lives here (never in the shared definition).
///
/// <para><b>Determinism</b>: only the caller-supplied <c>dt</c> and inputs advance state. No wall
/// clock, randomness, IO, reflection, expression evaluation or per-step allocation (the transition log
/// is a pre-allocated ring; strings reference the compiled program).</para>
///
/// <para><b>Ordering per physics step</b> (design §6): the candidate electrical point is passed in,
/// this controller decides branch/stage/synchronization and returns a
/// <see cref="DriveProgramCommand"/>, the physical motor model executes it, then
/// <see cref="ObserveImplementation"/> records the resolved carrier / voltage utilization / working
/// region. Safety/interlock gating always wins: a disabled or unsafe step never advances residency or
/// guard timers and never claims a locked synchronization.</para>
/// </summary>
public sealed class TractionProgramController {
    /// <summary>Bounded transition-log capacity (oldest events are overwritten).</summary>
    public const int TransitionLogCapacity = 64;

    const float Epsilon = 1e-4f;
    const float BranchTorqueEpsilonNm = 1e-3f;
    const float IdleRpmThreshold = 20f;

    readonly CompiledTractionProgram _program;
    readonly TractionTransitionEvent[] _events = new TractionTransitionEvent[TransitionLogCapacity];
    readonly float[] _guardSeconds;

    DriveProgramState _state;
    DriveProgramCommand _command;
    int _branchIndex = -1;
    int _stageIndex = -1;
    float _stageHoldSeconds;
    float _captureSeconds;
    float _programTimeSeconds;
    float _transitionElapsed;
    float _transitionDuration;
    uint _sequence;
    long _stepIndex;
    bool _initialized;
    bool _wasEnabled;
    bool _pendingSyncFallback;
    bool _pendingVoltageFallback;
    bool _syncFallbackThisStep;
    int _requestedStageIndex = -1;
    float _scheduleValue;
    bool _scheduleValid;
    float _foldAngleRad;
    float _voltageRetryHoldSeconds;
    string? _divergenceReason;
    bool _resetRequested;
    int _eventHead;
    int _eventCount;

    /// <summary>
    /// Create a controller for a compiled program. <paramref name="statusMessage"/> is the one-shot
    /// load/validation note published in the snapshot (e.g. a Limited reason); it is never assembled
    /// per step.
    /// </summary>
    public TractionProgramController(CompiledTractionProgram program, string? statusMessage = null) {
        _program = program ?? throw new ArgumentNullException(nameof(program));
        _guardSeconds = new float[program.Transitions.Length];
        _state = new DriveProgramState {
            Status = DriveProgramStatus.Loaded,
            ProgramId = program.Id,
            ProgramRevision = program.Revision,
            StatusMessage = statusMessage,
            BranchIndex = -1,
            StageIndex = -1,
            OperatingMode = ElectricOperatingMode.Disabled,
            RequestedOperatingMode = ElectricOperatingMode.Disabled,
        };
    }

    /// <summary>Shared compiled program (immutable configuration).</summary>
    public CompiledTractionProgram Program => _program;

    /// <summary>Latest published program state (read-only copy; safe to retain).</summary>
    public DriveProgramState State => _state;

    /// <summary>Latest command (diagnostics/tests).</summary>
    public DriveProgramCommand Command => _command;

    /// <summary>True once a stage has been dispatched.</summary>
    public bool IsInitialized => _initialized;

    /// <summary>Current stage index (-1 before the first dispatch).</summary>
    public int StageIndex => _stageIndex;

    /// <summary>Current branch index (-1 before the first dispatch).</summary>
    public int BranchIndex => _branchIndex;

    /// <summary>Number of queued transition-log events.</summary>
    public int PendingTransitionCount => _eventCount;

    /// <summary>
    /// Clear all runtime state: branch/stage dispatch, residency, guard timers, synchronization
    /// capture, transition log and sequence. The compiled program is untouched. Call on teleport,
    /// respawn, session restore and vehicle-pool reuse (between physics steps, never inside one).
    /// </summary>
    public void Reset() {
        _branchIndex = -1;
        _stageIndex = -1;
        _stageHoldSeconds = 0f;
        _captureSeconds = 0f;
        _programTimeSeconds = 0f;
        _transitionElapsed = 0f;
        _transitionDuration = 0f;
        _sequence = 0u;
        _stepIndex = 0L;
        _initialized = false;
        _wasEnabled = false;
        _pendingSyncFallback = false;
        _pendingVoltageFallback = false;
        _syncFallbackThisStep = false;
        _requestedStageIndex = -1;
        _scheduleValue = 0f;
        _scheduleValid = false;
        _foldAngleRad = 0f;
        _voltageRetryHoldSeconds = 0f;
        _divergenceReason = null;
        _resetRequested = true;
        _eventHead = 0;
        _eventCount = 0;
        Array.Clear(_guardSeconds);
        _state = new DriveProgramState {
            Status = DriveProgramStatus.Loaded,
            ProgramId = _program.Id,
            ProgramRevision = _program.Revision,
            StatusMessage = _state.StatusMessage,
            BranchIndex = -1,
            StageIndex = -1,
            OperatingMode = ElectricOperatingMode.Disabled,
            RequestedOperatingMode = ElectricOperatingMode.Disabled,
            TransitionKind = TractionTransitionKind.None,
            TransitionReason = TractionTransitionReason.None,
        };
        _command = default;
    }

    /// <summary>
    /// Advance the program state one physics step and return the modulation command for the physical
    /// motor model. Called once per <c>BeginStep</c>; a paused step (<c>Dt &lt;= 0</c>) or a
    /// disabled/unsafe step freezes timers and transitions.
    /// </summary>
    public DriveProgramCommand BeginStep(in DriveProgramInput input) {
        _stepIndex = input.StepIndex;
        _syncFallbackThisStep = false;
        float dt = float.IsFinite(input.Dt) && input.Dt > 0f ? input.Dt : 0f;
        bool live = dt > 0f;
        bool enabled = input.HvReady && !input.SafetyFault;

        AdvanceTransitionProgress(live ? dt : 0f);
        ComputeScheduleValue(in input, out _scheduleValue, out _scheduleValid);

        if (!enabled) {
            // Disabled / faulted: upstream safety is authoritative. Do not dispatch entry, do not
            // accumulate residency/guard time, never claim a synchronization lock.
            _wasEnabled = false;
            _captureSeconds = 0f;
            ResetGuardTimers();
            _state.SynchronizationState = SynchronizationState.NotApplicable;
            _state.SafetyOverride = true;
            _state.RequestedOperatingMode = input.SafetyFault
                ? ElectricOperatingMode.Faulted
                : ElectricOperatingMode.Disabled;
            _state.OperatingMode = _state.RequestedOperatingMode;
            _state.StepIndex = _stepIndex;
            _state.ProgramTimeSeconds = _programTimeSeconds;
            _state.CarrierAvailable = false;
            _state.CarrierLimited = false;
            _state.ResolvedCarrierHz = 0f;
            _state.ExcitationEnabled = false;
            _state.RotationDirection = RotationFromRpm(input.MechanicalRpm);
            PublishScheduleState(input);
            _command = BuildCommand(input, enabled: false);
            return _command;
        }

        if (live) {
            _programTimeSeconds += dt;
            if (_voltageRetryHoldSeconds > 0f) {
                _voltageRetryHoldSeconds = MathF.Max(0f, _voltageRetryHoldSeconds - dt);
            }
        }

        if (_stepIndex >= 0) {
            _state.StepIndex = _stepIndex;
        }

        if (_pendingSyncFallback) {
            _pendingSyncFallback = false;
            ApplyExecutionFallback(TractionTransitionKind.CaptureLost,
                                   TractionTransitionReason.SyncLost,
                                   "SynchronizationLost", in input);
        }

        if (_pendingVoltageFallback) {
            _pendingVoltageFallback = false;
            ApplyExecutionFallback(TractionTransitionKind.SafetyFallback,
                                   TractionTransitionReason.VoltageDemandIncompatible,
                                   "VoltageDemandIncompatible", in input);
        }

        TractionBranchKind requestedBranch = SelectBranch(in input);
        bool reentry = !_wasEnabled;
        _wasEnabled = true;

        if (!_initialized || reentry || _branchIndex != (int)requestedBranch) {
            TractionTransitionReason reason = !_initialized
                ? (_resetRequested ? TractionTransitionReason.Reset : TractionTransitionReason.InitialEntry)
                : _branchIndex != (int)requestedBranch
                    ? TractionTransitionReason.BranchChange
                    : TractionTransitionReason.Reentry;
            TractionTransitionKind kind = !_initialized
                ? TractionTransitionKind.Initialize
                : TractionTransitionKind.BranchEntry;
            if (_initialized && reentry && _branchIndex == (int)requestedBranch) {
                reason = TractionTransitionReason.Reentry;
                kind = TractionTransitionKind.Initialize;
            }

            DispatchEntry(requestedBranch, kind, reason, in input);
            _resetRequested = false;
        } else if (live) {
            if (!TryWindowRedispatch(in input)) {
                AdvanceStageResidencyAndTransitions(dt, in input);
            }
        }

        UpdateSynchronization(dt, live, in input);
        PublishState(in input, enabled: true);
        _command = BuildCommand(in input, enabled: true);
        return _command;
    }

    /// <summary>
    /// Record the resolved implementation after the motor model executed the command. Fills the
    /// physical resolved-carrier / voltage-utilization / working-region / direction fields and
    /// downgrades a claimed lock when the model reports a clamped carrier.
    /// </summary>
    public void ObserveImplementation(in ElectricDriveState drive, bool paused) {
        if (!_initialized) {
            _state.PowerRegion = drive.PowerRegion;
            _state.RotationDirection = drive.RotationDirection;
            _state.SynchronizationState = drive.Program.SynchronizationState;
            return;
        }

        _state.ResolvedCarrierHz = MathF.Max(0f, Fin(drive.CarrierFrequencyHz));
        _state.RequestedCarrierHz = MathF.Max(0f, Fin(drive.RequestedCarrierHz));
        _state.CarrierAvailable = drive.Modulation != MotorModulationMode.None;
        _state.CarrierLimited = drive.CarrierLimited;
        _state.RequestedPulseRatio = MathF.Max(0f, Fin(drive.RequestedPulseRatio));
        _state.ResolvedPulseRatio = MathF.Max(0f, Fin(drive.ResolvedPulseRatio));
        _state.VoltageRequestV = MathF.Max(0f, Fin(drive.VoltageRequestV));
        _state.AvailableVoltageV = MathF.Max(0f, Fin(drive.AvailableVoltageV));
        _state.VoltageUtilizationAvailable = drive.VoltageUtilizationAvailable;
        _state.VoltageUtilization = drive.VoltageUtilizationAvailable
            ? Fin(drive.VoltageUtilization)
            : 0f;
        _state.PowerRegion = drive.PowerRegion;
        _state.RotationDirection = drive.RotationDirection;
        _state.ExcitationEnabled = drive.ExcitationEnabled;

        if (paused || _stageIndex < 0 || _stageIndex >= _program.Stages.Length) {
            return;
        }

        TractionStage stage = _program.Stages[_stageIndex];
        if (stage.IsNewModulation) {
            // Copy the physical modulation snapshot produced from the executed waveform. Identity
            // fields (program/stage/transition) stay owned by the controller. Only v2 stages copy
            // these; schema-v1 stages keep the legacy carrier state fields below unchanged.
            DriveProgramState physical = drive.Program;
            _state.CarrierAvailable = physical.CarrierAvailable;
            _state.CarrierLimited = physical.CarrierLimited;
            _state.RequestedCarrierHz = physical.RequestedCarrierHz;
            _state.ResolvedCarrierHz = physical.ResolvedCarrierHz;
            _state.RequestedPulseRatio = physical.RequestedPulseRatio;
            _state.ResolvedPulseRatio = physical.ResolvedPulseRatio;
            _state.VoltageRequestV = physical.VoltageRequestV;
            _state.AvailableVoltageV = physical.AvailableVoltageV;
            _state.VoltageUtilizationAvailable = physical.VoltageUtilizationAvailable;
            _state.VoltageUtilization = physical.VoltageUtilization;
            _state.ModulationKind = physical.ModulationKind;
            _state.Pattern = physical.Pattern;
            _state.PatternId = physical.PatternId;
            _state.ModulationAlgorithm = physical.ModulationAlgorithm;
            _state.PatternLock = physical.PatternLock;
            _state.PulseNumber = physical.PulseNumber;
            _state.EdgesPerLegPerCycle = physical.EdgesPerLegPerCycle;
            _state.EdgesPerLegHz = physical.EdgesPerLegHz;
            _state.TotalEdgesHz = physical.TotalEdgesHz;
            _state.ElectricalPhaseRad = physical.ElectricalPhaseRad;
            _state.FoldAngleRad = physical.FoldAngleRad;
            _state.VoltageDemandV = physical.VoltageDemandV;
            _state.AvailableFundamentalV = physical.AvailableFundamentalV;
            _state.ActualFundamentalV = physical.ActualFundamentalV;
            _state.ModulationIndex = physical.ModulationIndex;
            _state.ModulationLimit = physical.ModulationLimit;
            _state.VoltageIncompatible = physical.VoltageIncompatible;
            _state.CarrierTransition = physical.CarrierTransition;

            _state.SynchronizationState = physical.SynchronizationState;
            if (physical.VoltageIncompatible &&
                _program.FallbackStageIndex >= 0 && _program.FallbackStageIndex != _stageIndex) {
                _pendingVoltageFallback = true;
                _state.StageDivergenceReason = "VoltageDemandIncompatible";
            }

            return;
        }

        if (!stage.IsSynchronous) {
            // A synchronization fallback that happened in this step is reported as Lost/Limited for the
            // step it happened in (honest "what went wrong"); the next step is a normal async stage.
            if (!_syncFallbackThisStep) {
                _state.SynchronizationState = SynchronizationState.NotApplicable;
            }

            return;
        }

        // Lock status is decided from the *executed* carrier, not from the one-step-lagged prediction:
        // promote a bounded capture to Locked only when the committed average ratio is inside the
        // declared tolerance, and demote immediately when a clamped carrier proves it is not.
        bool withinTolerance = !drive.CarrierLimited && drive.CarrierFrequencyHz > 0.1f &&
                               _program.PulseRatioWithinTolerance(_state.ResolvedPulseRatio,
                                                                  stage.PulseRatio);
        if (withinTolerance) {
            _state.SynchronizationState = SynchronizationState.Locked;
            _captureSeconds = 0f;
        } else if (drive.CarrierLimited) {
            _state.SynchronizationState = SynchronizationState.Limited;
        } else if (_state.SynchronizationState == SynchronizationState.Locked) {
            _state.SynchronizationState = SynchronizationState.Lost;
            _pendingSyncFallback = true;
        }
    }

    /// <summary>Dequeue the oldest transition-log event (bounded ring).</summary>
    public bool TryDequeueTransition(out TractionTransitionEvent item) {
        if (_eventCount == 0) {
            item = default;
            return false;
        }

        item = _events[_eventHead];
        _eventHead = (_eventHead + 1) % _events.Length;
        _eventCount--;
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Branch / stage selection
    // ---------------------------------------------------------------------------------------------

    static TractionBranchKind SelectBranch(in DriveProgramInput input) {
        bool braking = input.BrakePedal01 > 0.02f;
        float drive = MathF.Max(0f, Fin(input.MotoringRequestNm));
        float regen = MathF.Max(0f, Fin(input.RegeneratingRequestNm));

        if (drive > BranchTorqueEpsilonNm && drive >= regen) {
            return TractionBranchKind.Motoring;
        }

        if (regen > BranchTorqueEpsilonNm) {
            // Coast regen (no brake demand) is a coasting context; brake-pedal regen is the
            // independent regenerating branch. Direction and power flow stay orthogonal.
            return braking ? TractionBranchKind.Regenerating : TractionBranchKind.Coasting;
        }

        if (braking) {
            return TractionBranchKind.Regenerating;
        }

        if (drive > BranchTorqueEpsilonNm) {
            return TractionBranchKind.Motoring;
        }

        return TractionBranchKind.Coasting;
    }

    void DispatchEntry(TractionBranchKind kind, TractionTransitionKind transitionKind,
                       TractionTransitionReason reason, in DriveProgramInput input) {
        int branchIndex = (int)kind;
        TractionBranch branch = _program.GetBranch(kind);
        int previousStage = _stageIndex;
        float selectionValue = _scheduleValid ? _scheduleValue : MathF.Abs(Fin(input.ElectricalHz));
        int stageIndex = branch.ResolveEntryStage(selectionValue);

        _branchIndex = branchIndex;
        _stageIndex = stageIndex;
        _requestedStageIndex = stageIndex;
        _divergenceReason = null;
        _stageHoldSeconds = 0f;
        _captureSeconds = 0f;
        ResetGuardTimers();

        RecordTransition(previousStage, stageIndex, transitionKind, reason, guardSatisfied: false,
                         blockedByMinHold: false, carrierLimited: false, in input);
        _initialized = true;
    }

    void AdvanceStageResidencyAndTransitions(float dt, in DriveProgramInput input) {
        if (_branchIndex < 0 || _stageIndex < 0) {
            return;
        }

        TractionBranch branch = _program.Branches[_branchIndex];
        TractionStage current = _program.Stages[_stageIndex];
        _stageHoldSeconds += dt;

        float electricalHz = MathF.Abs(Fin(input.ElectricalHz));
        float absRpm = MathF.Abs(Fin(input.MechanicalRpm));
        float load = Math.Clamp(Fin(input.Load01), 0f, 1f);

        // Guard timers: only transitions leaving the current stage can matter, but all timers are
        // cheap and resetting on stage change keeps the semantics obvious. Transitions are ordered by
        // priority at compile time; the first *eligible* transition wins (deterministic).
        bool anyGuardSatisfied = false;
        bool blockedByMinHold = false;
        TractionTransition? chosen = null;
        for (int i = 0; i < branch.TransitionIndices.Length; i++) {
            int index = branch.TransitionIndices[i];
            TractionTransition transition = _program.Transitions[index];
            if (transition.FromStage != _stageIndex) {
                _guardSeconds[index] = 0f;
                continue;
            }

            bool satisfied = transition.Guard.IsSatisfied(electricalHz, _scheduleValue, absRpm, load);
            if (!satisfied) {
                _guardSeconds[index] = 0f;
                continue;
            }

            anyGuardSatisfied = true;
            _guardSeconds[index] += dt;
            if (chosen != null) {
                continue;
            }

            bool holdElapsed = _stageHoldSeconds + Epsilon >= current.MinHoldSeconds;
            bool guardElapsed = _guardSeconds[index] + Epsilon >= transition.GuardHoldSeconds;
            if (!holdElapsed) {
                blockedByMinHold = true;
                continue;
            }

            if (guardElapsed) {
                chosen = transition;
            }
        }

        if (chosen == null) {
            _ = anyGuardSatisfied;
            _ = blockedByMinHold;
            return;
        }

        ApplyTransition(chosen, in input);
    }

    void ApplyTransition(TractionTransition transition, in DriveProgramInput input) {
        int fromStage = _stageIndex;
        _stageIndex = transition.ToStage;
        _requestedStageIndex = transition.ToStage;
        _divergenceReason = null;
        _stageHoldSeconds = 0f;
        _captureSeconds = 0f;
        ResetGuardTimers();
        RecordTransition(fromStage, transition.ToStage, transition.Kind,
                         TractionTransitionReason.GuardSatisfied, guardSatisfied: true,
                         blockedByMinHold: false, carrierLimited: false, in input);
    }

    /// <summary>
    /// Declared safe execution fallback for synchronization loss or an incompatible fixed waveform.
    /// Safety/fixed-waveform fallbacks bypass normal residency, but still only change the modulation
    /// stage; torque/energy safety remains upstream.
    /// </summary>
    void ApplyExecutionFallback(TractionTransitionKind kind, TractionTransitionReason reason,
                                string divergenceReason, in DriveProgramInput input) {
        int fallback = _program.FallbackStageIndex;
        if (fallback < 0 || fallback == _stageIndex) {
            return;
        }

        _syncFallbackThisStep = true;
        int fromStage = _stageIndex;
        _stageIndex = fallback;
        _stageHoldSeconds = 0f;
        _captureSeconds = 0f;
        ResetGuardTimers();
        _divergenceReason = divergenceReason;
        if (reason == TractionTransitionReason.VoltageDemandIncompatible) {
            // Do not bounce straight back into the same fixed-waveform stage on the next lookahead.
            _voltageRetryHoldSeconds = 0.5f;
        }
        RecordTransition(fromStage, fallback, kind, reason, guardSatisfied: false,
                         blockedByMinHold: false, carrierLimited: _state.CarrierLimited, in input);
    }

    // ---------------------------------------------------------------------------------------------
    // Synchronization state machine (average carrier relation, not per-switch phase)
    // ---------------------------------------------------------------------------------------------

    void UpdateSynchronization(float dt, bool live, in DriveProgramInput input) {
        if (_stageIndex < 0 || _stageIndex >= _program.Stages.Length) {
            _state.SynchronizationState = SynchronizationState.NotApplicable;
            return;
        }

        TractionStage stage = _program.Stages[_stageIndex];
        if (stage.IsNewModulation) {
            // v2 patterns are generated from the shared electrical phase anchor; they do not need the
            // legacy average-carrier capture. The model reports the actual phase-lock evidence and any
            // carrier-range limitation, which ObserveImplementation copies into the snapshot.
            _captureSeconds = 0f;
            if (!live) {
                return;
            }

            _state.SynchronizationState = stage.IsSynchronous
                ? SynchronizationState.Locked
                : SynchronizationState.NotApplicable;
            return;
        }

        if (!stage.IsSynchronous) {
            _captureSeconds = 0f;
            _state.SynchronizationState = SynchronizationState.NotApplicable;
            return;
        }

        if (!live) {
            return;
        }

        float electricalHz = MathF.Abs(Fin(input.ElectricalHz));
        float minHz = Fin(input.CarrierMinHz);
        float maxHz = Fin(input.CarrierMaxHz);
        float q = stage.PulseRatio;
        float target = q * electricalHz;
        bool limited = target < minHz - 0.5f || target > maxHz + 0.5f;

        // Bounded capture uses the carrier actually resolved on the previous step: entering a
        // synchronous stage from an asynchronous carrier must first slew to q*f_e; only then is the
        // average relation claimed locked. A clamped target can never lock.
        float previousCarrier = MathF.Max(0f, Fin(input.PreviousResolvedCarrierHz));
        float actualRatio = previousCarrier > 0.1f && electricalHz > 0.1f
            ? previousCarrier / electricalHz
            : 0f;
        bool withinTolerance = !limited && actualRatio > 0f &&
                               _program.PulseRatioWithinTolerance(actualRatio, q);

        // An executed lock is trusted here; it is demoted by ObserveImplementation from the actual
        // committed carrier. Only a not-yet-locked stage runs the bounded capture timer.
        if (_state.SynchronizationState == SynchronizationState.Locked) {
            _captureSeconds = 0f;
            return;
        }

        if (withinTolerance) {
            _captureSeconds = 0f;
            _state.SynchronizationState = SynchronizationState.Locked;
            return;
        }

        _captureSeconds += dt;
        bool timeout = _captureSeconds >= MathF.Max(0.0001f, _program.CaptureTimeoutSeconds);
        _state.SynchronizationState = limited
            ? SynchronizationState.Limited
            : SynchronizationState.Capturing;

        if (timeout) {
            _captureSeconds = 0f;
            _state.SynchronizationState = limited
                ? SynchronizationState.Limited
                : SynchronizationState.Lost;
            if (_program.LostLockFallsBack && _program.FallbackStageIndex >= 0) {
                ApplyExecutionFallback(TractionTransitionKind.CaptureLost,
                                       TractionTransitionReason.SyncLost,
                                       "SynchronizationLost", in input);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Publication
    // ---------------------------------------------------------------------------------------------

    void PublishState(in DriveProgramInput input, bool enabled) {
        bool safetyOverride = !input.DrivePermitted || !input.Grounded ||
                              !input.MechanicalPathEngaged || input.AbsActive || input.ShiftInProgress;
        TractionBranchKind branchKind = _branchIndex >= 0 ? (TractionBranchKind)_branchIndex
                                                          : TractionBranchKind.Coasting;
        ElectricOperatingMode requested = !enabled
            ? ElectricOperatingMode.Disabled
            : branchKind switch {
                TractionBranchKind.Motoring => ElectricOperatingMode.Motoring,
                TractionBranchKind.Regenerating => ElectricOperatingMode.Regenerating,
                _ => MathF.Abs(Fin(input.MechanicalRpm)) > IdleRpmThreshold
                    ? ElectricOperatingMode.Coasting
                    : ElectricOperatingMode.ExcitedIdle,
            };

        ElectricOperatingMode effective = requested;
        if (enabled && safetyOverride) {
            effective = MathF.Abs(Fin(input.MechanicalRpm)) > IdleRpmThreshold
                ? ElectricOperatingMode.Coasting
                : ElectricOperatingMode.ExcitedIdle;
        }

        _state.Status = DriveProgramStatus.Loaded;
        _state.ProgramId = _program.Id;
        _state.ProgramRevision = _program.Revision;
        _state.BranchIndex = _branchIndex;
        _state.StageIndex = _stageIndex;
        _state.BranchId = _branchIndex >= 0 ? _program.Branches[_branchIndex].Id : null;
        _state.StageId = _stageIndex >= 0 ? _program.Stages[_stageIndex].Id : null;
        _state.AcousticMapId = _stageIndex >= 0 ? _program.Stages[_stageIndex].AcousticMapId : null;
        _state.StepIndex = _stepIndex;
        _state.ProgramTimeSeconds = _programTimeSeconds;
        _state.RequestedOperatingMode = requested;
        _state.OperatingMode = effective;
        _state.SafetyOverride = enabled && safetyOverride;
        _state.TransitionSequence = _sequence;
        // Informational programme crossfade duration for the audio layer only; never drives physics.
        _state.AudioTransitionSeconds = _program.AudioTransitionSeconds;
        _state.CarrierSource = enabled ? CarrierCommandSource.Program : CarrierCommandSource.None;
        PublishScheduleState(in input);
        _state.RequestedStageId = _requestedStageIndex >= 0 && _requestedStageIndex < _program.Stages.Length
            ? _program.Stages[_requestedStageIndex].Id
            : null;
        if (_stageIndex >= 0) {
            TractionStage stage = _program.Stages[_stageIndex];
            _state.CarrierRelation = stage.Relation;
            _state.CarrierLaw = stage.Law;
            _state.CarrierTransition = stage.CarrierTransition;
            _state.ModulationKind = stage.Pattern.Kind;
            _state.Pattern = stage.Pattern;
            _state.PatternId = stage.Pattern.PatternId;
            _state.ModulationAlgorithm = stage.Pattern.Algorithm;
            _state.PulseNumber = stage.Pattern.PulsesPerCycle;
            _state.EdgesPerLegPerCycle = stage.Pattern.EdgesPerLegPerCycle;
            _state.FoldAngleRad = ComputeFoldAngle(stage);
            _state.PatternLock = stage.Pattern.Kind is ModulationKind.LegacyCarrier
                ? PatternLockState.AverageOnly
                : PatternLockState.PhaseAnchored;
        }

        _state.StageDivergenceReason = _divergenceReason;
    }

    /// <summary>Schedule axis value for this step and its validity (never treat missing as 0).</summary>
    void ComputeScheduleValue(in DriveProgramInput input, out float value, out bool valid) {
        if (_program.ScheduleAxis == TractionScheduleAxis.VehicleSpeedKphAbs) {
            valid = input.VehicleSpeedValid && float.IsFinite(input.VehicleSpeedKphAbs);
            value = valid ? MathF.Max(0f, input.VehicleSpeedKphAbs) : 0f;
            return;
        }

        valid = float.IsFinite(input.ElectricalHz);
        value = valid ? MathF.Abs(input.ElectricalHz) : 0f;
    }

    void PublishScheduleState(in DriveProgramInput input) {
        _state.SchemaVersion = _program.SchemaVersion;
        _state.ScheduleAxis = _program.ScheduleAxis;
        _state.ScheduleUnit = _program.ScheduleUnit;
        _state.ScheduleValue = _scheduleValue;
        _state.ScheduleInputValid = _scheduleValid;
    }

    /// <summary>v2 strict-window programs: catch up to the stage for the current schedule value.</summary>
    bool TryWindowRedispatch(in DriveProgramInput input) {
        if (_program.RedispatchMode != TractionRedispatchMode.Window || !_scheduleValid ||
            _branchIndex < 0 || _stageIndex < 0) {
            return false;
        }

        TractionBranch branch = _program.Branches[_branchIndex];
        float hysteresis = _program.EntryHysteresis;
        if (hysteresis > 0f) {
            // Enter a new window at the exact half-open boundary; the configured hysteresis only
            // prevents leaving the current window for noise excursions. It is validated at compile
            // time to stay below half of the narrowest region so it can never swallow a 0.2/0.3 window.
            for (int r = 0; r < branch.EntryRegions.Length; r++) {
                TractionEntryRegion region = branch.EntryRegions[r];
                if (region.StageIndex != _stageIndex) {
                    continue;
                }

                if (_scheduleValue >= region.MinElectricalHz - hysteresis &&
                    _scheduleValue < region.MaxElectricalHz + hysteresis) {
                    return false;
                }

                break;
            }
        }

        int desired = branch.ResolveEntryStage(_scheduleValue);
        if (desired < 0 || desired == _stageIndex) {
            return false;
        }

        TractionStage desiredStage = _program.Stages[desired];
        if (_voltageRetryHoldSeconds > 0f && (desiredStage.IsSixStep || desiredStage.IsCornerFold)) {
            // A fixed-waveform stage just reported an incompatible operating point; keep the safe
            // carrier fallback for a bounded retry interval instead of oscillating every step.
            return false;
        }

        // v2 reference windows are exact half-open intervals: a value on the boundary already belongs
        // to the next stage. The configured entry hysteresis is intentionally not allowed to swallow a
        // 0.2/0.3-unit narrow window (validated at compile time); catch-up must not replay skipped
        // stages one physics frame at a time.
        int fromStage = _stageIndex;
        _stageIndex = desired;
        _requestedStageIndex = desired;
        _divergenceReason = null;
        _stageHoldSeconds = 0f;
        _captureSeconds = 0f;
        ResetGuardTimers();
        RecordTransition(fromStage, desired, TractionTransitionKind.Redispatch,
                         TractionTransitionReason.OperatingPointChange, guardSatisfied: false,
                         blockedByMinHold: false, carrierLimited: false, in input);
        return true;
    }

    /// <summary>Corner-fold angle from the stage's entry-region position in the schedule axis.</summary>
    float ComputeFoldAngle(TractionStage stage) {
        if (!stage.IsCornerFold) {
            return 0f;
        }

        float min = stage.FoldRangeMin;
        float max = stage.FoldRangeMax;
        float t;
        if (float.IsFinite(max) && max > min + 1e-6f) {
            t = Math.Clamp((_scheduleValue - min) / (max - min), 0f, 1f);
        } else {
            t = 0f;
        }

        return stage.FoldAngleStartRad + (stage.FoldAngleEndRad - stage.FoldAngleStartRad) * t;
    }

    DriveProgramCommand BuildCommand(in DriveProgramInput input, bool enabled) {
        var command = new DriveProgramCommand {
            Active = _initialized,
            StageIndex = _stageIndex,
            BranchIndex = _branchIndex,
            CarrierHardwareAvailable = enabled,
            SynchronizationState = _state.SynchronizationState,
            AudioTransitionSeconds = _program.AudioTransitionSeconds,
        };

        if (!_initialized || _stageIndex < 0 || _stageIndex >= _program.Stages.Length) {
            command.Active = false;
            return command;
        }

        TractionStage stage = _program.Stages[_stageIndex];
        command.CarrierRelation = stage.Relation;
        command.CarrierLaw = stage.Law;
        command.Pattern = stage.Pattern;
        command.CarrierTransition = stage.CarrierTransition;
        command.ScheduleValue = _scheduleValue;
        command.FoldAngleRad = ComputeFoldAngle(stage);
        _foldAngleRad = command.FoldAngleRad;
        float electricalHz = MathF.Abs(Fin(input.ElectricalHz));
        float scheduleValue = _scheduleValid ? _scheduleValue : electricalHz;

        switch (stage.Relation) {
            case MotorCarrierRelation.Synchronous:
                command.PulseRatio = stage.PulseRatio;
                command.RequestedCarrierHz = stage.PulseRatio * electricalHz;
                break;
            case MotorCarrierRelation.Asynchronous:
                switch (stage.Law) {
                    case MotorCarrierLaw.Piecewise:
                        command.SegmentMaxElectricalHz = stage.SegmentMaxElectricalHz;
                        command.SegmentCarrierHz = stage.SegmentCarrierHz;
                        command.SegmentHysteresisHz = stage.SegmentHysteresisHz;
                        command.RequestedCarrierHz = float.NaN;
                        break;
                    default:
                        command.RequestedCarrierHz = _program.EvaluateAsyncCarrierTarget(
                            _stageIndex, scheduleValue);
                        break;
                }

                break;
        }

        return command;
    }

    // ---------------------------------------------------------------------------------------------
    // Transition progress / log helpers
    // ---------------------------------------------------------------------------------------------

    void AdvanceTransitionProgress(float dt) {
        if (_state.TransitionKind == TractionTransitionKind.None) {
            _state.TransitionProgress = 0f;
            return;
        }

        _transitionElapsed += dt;
        float duration = _transitionDuration;
        _state.TransitionProgress = duration > 1e-4f
            ? Math.Clamp(_transitionElapsed / duration, 0f, 1f)
            : 1f;
    }

    void RecordTransition(int fromStage, int toStage, TractionTransitionKind kind,
                          TractionTransitionReason reason, bool guardSatisfied, bool blockedByMinHold,
                          bool carrierLimited, in DriveProgramInput input) {
        _sequence++;
        _state.TransitionSequence = _sequence;
        _state.TransitionKind = kind;
        _state.TransitionReason = reason;
        _state.FromStageId = fromStage >= 0 && fromStage < _program.Stages.Length
            ? _program.Stages[fromStage].Id
            : null;
        _state.ToStageId = toStage >= 0 && toStage < _program.Stages.Length
            ? _program.Stages[toStage].Id
            : null;
        _state.TransitionProgress = 0f;
        _transitionElapsed = 0f;
        _transitionDuration = kind == TractionTransitionKind.None
            ? 0f
            : MathF.Max(0f, _program.AudioTransitionSeconds);

        var entry = new TractionTransitionEvent {
            StepIndex = _stepIndex,
            ProgramTimeSeconds = _programTimeSeconds,
            FromStageId = _state.FromStageId,
            ToStageId = _state.ToStageId,
            Kind = kind,
            Reason = reason,
            GuardSatisfied = guardSatisfied,
            BlockedByMinHold = blockedByMinHold,
            CarrierLimited = carrierLimited,
            SynchronizationState = _state.SynchronizationState,
            ElectricalHz = MathF.Abs(Fin(input.ElectricalHz)),
            ScheduleValue = _scheduleValue,
            PatternId = _state.PatternId,
            ModulationKind = _state.ModulationKind,
            VoltageIncompatible = _state.VoltageIncompatible,
            RequestedCarrierHz = Fin(_state.RequestedCarrierHz),
            ResolvedCarrierHz = Fin(_state.ResolvedCarrierHz),
        };

        if (_eventCount == _events.Length) {
            _eventHead = (_eventHead + 1) % _events.Length;
            _eventCount--;
        }

        int tail = (_eventHead + _eventCount) % _events.Length;
        _events[tail] = entry;
        _eventCount++;
    }

    void ResetGuardTimers() {
        for (int i = 0; i < _guardSeconds.Length; i++) {
            _guardSeconds[i] = 0f;
        }
    }

    static RotationDirection RotationFromRpm(float rpm) {
        if (!float.IsFinite(rpm) || MathF.Abs(rpm) < 1f) {
            return RotationDirection.Standstill;
        }

        return rpm > 0f ? RotationDirection.Forward : RotationDirection.Reverse;
    }

    static float Fin(float value) => float.IsFinite(value) ? value : 0f;
}
