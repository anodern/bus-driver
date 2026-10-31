using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;

namespace BusDriver.Smoke;

/// <summary>
/// M1 bench for the physical AMT (docs/transmission-development-plan.md §8.1 M1):
/// shift phase order, measured synchroniser lock gate, real torque-interrupt windows, launch/crawl,
/// PID saturation recovery, clutch thermal derate, 30 s energy ledger, reverse and the P2 topology.
///
/// Acceptance for the interrupt window follows §4.3: inside the window the *drive path* must be open
/// (<see cref="TransmissionStepResult.PathConnected"/> false) and neither drive nor regen capacity may
/// exceed 1 N·m for at least 100 ms. The synchroniser cone reaction is a mechanically necessary
/// output-shaft torque (the input shaft's angular momentum has to go somewhere), so it is measured and
/// reported separately instead of being hidden — see <see cref="AmtModel.DebugSyncReactionOnOutput"/>,
/// whose development variant proves that the drive path itself contributes nothing in the window.
/// </summary>
public static class TransmissionAmtBenchTests {
    private const float Dt = 1f / 60f;
    private const float FinalDrive = 4.6f;
    private const float WheelRadius = 0.52f;
    private const float WindowCapacityLimitNm = 1f;
    private const float MinWindowSeconds = 0.100f;
    private const float LockRpm = 30f;

    private static readonly TransmissionPhase[] ExpectedOrder = {
        TransmissionPhase.Fill,
        TransmissionPhase.TorqueReduction,
        TransmissionPhase.ClutchOpen,
        TransmissionPhase.Disengage,
        TransmissionPhase.Synchronize,
        TransmissionPhase.Engage,
        TransmissionPhase.ClutchClose,
        TransmissionPhase.TorqueRestore,
    };

    public static void Run(TransmissionBenchContext ctx) {
        ctx.Group = "M1";
        var summary = new Summary();
        TestLifecycle(ctx);
        TestDriveScene(ctx, summary);
        TestSynchroTimeout(ctx);
        TestLaunch(ctx, summary);
        TestSaturationRecovery(ctx, summary);
        TestThermalDerate(ctx, summary);
        TestEnergyLedger(ctx, summary);
        TestReverse(ctx, summary);
        TestP2Topology(ctx, summary);
        TestManualClutch(ctx, summary);
        PrintSummary(summary);
    }

    // ---- definitions ----------------------------------------------------------------------------

    /// <summary>
    /// Bench AMT plus the project calibration of the C1 slip loop. The default catalogue PID gains
    /// (Kp 1.2 / Ki 3) leave the slip loop at zeta ~0.22 for this flywheel (J = 2.5 kg·m²) and ring for
    /// seconds; the bench uses the project launch calibration, tuned for a slip time constant of
    /// ~J/Kp = 0.1 s (the catalogue carries the same class of per-vehicle tuning).
    /// </summary>
    private static TransmissionDefinition AmtDefinition(bool hybrid = false) {
        TransmissionDefinition definition = TransmissionBench.Amt6Speed(hybrid);
        definition.Amt!.C1Pid = new PidDefinition {
            Kp = 25f,
            Ki = 12f,
            Kd = 1.5f,
            DerivativeFilterSeconds = 0.03f,
            IntegralLimitFraction = 0.6f,
        };
        return definition;
    }

    private sealed class Summary {
        public string PhaseOrder = "";
        public readonly List<string> UpWindows = new();
        public readonly List<string> DownWindows = new();
        public string LockGate = "";
        public string SyncReaction = "";
        public string Energy = "";
        public string Reverse = "";
        public string Launch = "";
        public string Thermal = "";
        public string Pid = "";
        public string P2 = "";
        public string Manual = "";
    }

    // ---- recorders ------------------------------------------------------------------------------

    private sealed class ShiftRecorder {
        public readonly List<string> Orders = new();
        private readonly List<TransmissionPhase> _phases = new();
        private TransmissionPhase _last = TransmissionPhase.Steady;
        private bool _active;

        public void Observe(TransmissionStepResult result) {
            TransmissionPhase phase = result.Phase;
            bool shifting = IsShiftPhase(phase);
            if (shifting) {
                if (!_active) {
                    _active = true;
                    _phases.Clear();
                    _phases.Add(phase);
                } else if (phase != _last) {
                    _phases.Add(phase);
                }
                _last = phase;
            } else if (_active) {
                _active = false;
                Orders.Add(string.Join(">", _phases));
                _phases.Clear();
            }
        }
    }

    private sealed class WindowRecorder {
        public readonly List<float> Seconds = new();
        public readonly List<int> Targets = new();
        public readonly List<int> FromGears = new();
        public readonly List<float> PeakAbsTorque = new();
        public readonly List<float> PeakJerk = new();
        public readonly List<TransmissionPhase> PeakPhase = new();
        public readonly List<bool> PathOpenWholeWindow = new();
        public readonly List<bool> CapacityWholeWindow = new();

        private bool _active;
        private float _time;
        private int _target;
        private int _from;
        private float _peak;
        private float _peakJerk;
        private float _prevTorque;
        private TransmissionPhase _peakPhase;
        private bool _pathOpen;
        private bool _capacityOk;
        private int _openSteps;

        public void Observe(TransmissionStepResult result, int engagedBefore) {
            bool open = !result.PathConnected
                        && result.DriveTorqueCapacityNm <= WindowCapacityLimitNm
                        && result.RegenTorqueCapacityNm <= WindowCapacityLimitNm;
            float jerk = MathF.Abs(result.OutputTorqueNm - _prevTorque) / Dt;
            if (open) {
                _openSteps++;
                // The step in which the clutch capacity reaches zero still carries the last of the
                // pre-shift torque; the interrupt window starts on the next (fully open) step.
                if (!_active && _openSteps >= 2) {
                    _active = true;
                    _time = 0f;
                    _peak = 0f;
                    _peakJerk = 0f;
                    _peakPhase = result.Phase;
                    _pathOpen = true;
                    _capacityOk = true;
                    _target = result.TargetGear;
                    _from = engagedBefore;
                }
                _time += Dt;
                float abs = MathF.Abs(result.OutputTorqueNm);
                if (abs > _peak) {
                    _peak = abs;
                    _peakPhase = result.Phase;
                }
                _peakJerk = MathF.Max(_peakJerk, jerk);
                _pathOpen &= !result.PathConnected;
                _capacityOk &= result.DriveTorqueCapacityNm <= WindowCapacityLimitNm
                                && result.RegenTorqueCapacityNm <= WindowCapacityLimitNm;
            } else {
                _openSteps = 0;
                if (_active) {
                    _active = false;
                    Seconds.Add(_time);
                    Targets.Add(_target);
                    FromGears.Add(_from);
                    PeakAbsTorque.Add(_peak);
                    PeakJerk.Add(_peakJerk);
                    PeakPhase.Add(_peakPhase);
                    PathOpenWholeWindow.Add(_pathOpen);
                    CapacityWholeWindow.Add(_capacityOk);
                }
            }
            _prevTorque = result.OutputTorqueNm;
        }
    }

    private sealed class DriveRun {
        public readonly ShiftRecorder Shifts = new();
        public readonly WindowRecorder Windows = new();
        public readonly List<float> LockSlipRpm = new();
        public readonly List<float> GateSlipRpm = new();
        public readonly List<int> Completed = new();
        public TransmissionFault FirstFault = TransmissionFault.None;
        public int FaultSteps;
        public bool Finite = true;
        public int Steps;
    }

    private static bool IsShiftPhase(TransmissionPhase phase) =>
        phase is TransmissionPhase.Fill or TransmissionPhase.TorqueReduction or TransmissionPhase.ClutchOpen
            or TransmissionPhase.Disengage or TransmissionPhase.Synchronize or TransmissionPhase.Engage
            or TransmissionPhase.ClutchClose or TransmissionPhase.TorqueRestore;

    private static TransmissionStepInput MakeInput(long step, TransmissionDirection direction, float throttle,
        float outputOmega, float outputInertia = 0f, float loadTorque = 0f) =>
        TransmissionBench.MakeInput(step, Dt, direction, throttle, outputOmega, outputInertia, loadTorque, 4,
            0f, TransmissionBench.OutputOmegaToSpeed(outputOmega, FinalDrive, WheelRadius));

    private static bool Finite(in TransmissionStepResult result) =>
        float.IsFinite(result.OutputTorqueNm) && float.IsFinite(result.EngineRpm)
        && float.IsFinite(result.EngineTorqueNm) && float.IsFinite(result.InputShaftRpm)
        && float.IsFinite(result.Ratio) && float.IsFinite(result.MotorRpm)
        && float.IsFinite(result.DriveTorqueCapacityNm) && float.IsFinite(result.RegenTorqueCapacityNm)
        && float.IsFinite(result.StepResidualJ);

    // ---- M1 lifecycle: pause / idempotent step / reset -----------------------------------------

    private static void TestLifecycle(TransmissionBenchContext ctx) {
        var model = new AmtModel(AmtDefinition());
        long step = 0;
        TransmissionStepInput input = MakeInput(step, TransmissionDirection.Drive, 0.5f, 0f);
        TransmissionStepResult first = model.Step(input);
        float rpm = first.EngineRpm;
        float inputOmega = model.InputOmegaRadPerSec;

        TransmissionStepInput paused = input;
        paused.Paused = true;
        paused.StepIndex = ++step;
        model.Step(paused);
        ctx.Near(model.Result.EngineRpm, rpm, 1e-4f, "M1 paused step does not advance the engine");
        ctx.Near(model.InputOmegaRadPerSec, inputOmega, 1e-5f, "M1 paused step does not advance the gearbox");

        TransmissionStepInput zeroDt = input;
        zeroDt.Dt = 0f;
        zeroDt.StepIndex = ++step;
        model.Step(zeroDt);
        ctx.Near(model.InputOmegaRadPerSec, inputOmega, 1e-5f, "M1 dt<=0 does not advance the gearbox");

        float beforeRepeat = model.InputOmegaRadPerSec;
        model.Step(input);
        ctx.Near(model.InputOmegaRadPerSec, beforeRepeat, 1e-5f, "M1 repeated step index is idempotent");

        model.Reset();
        model.Reset();
        ctx.Check(model.DogGear == 0, "M1 Reset releases every dog");
        ctx.Check(model.Result.EngagedGear == 0, "M1 Reset restores neutral");
        TransmissionStepResult afterReset = model.Step(MakeInput(++step, TransmissionDirection.Neutral, 0f, 0f));
        ctx.Check(afterReset.EngagedGear == 0 && afterReset.Phase == TransmissionPhase.Neutral,
            "M1 Reset leaves the box in neutral", $"gear={afterReset.EngagedGear} phase={afterReset.Phase}");
        ctx.Check(Finite(afterReset), "M1 Reset publishes finite telemetry");
    }

    // ---- M1 phase order / lock gate / interrupt windows ----------------------------------------

    private static void TestDriveScene(TransmissionBenchContext ctx, Summary summary) {
        DriveRun physical = RunDriveScene(new AmtModel(AmtDefinition()));
        var boundaryModel = new AmtModel(AmtDefinition()) { DebugSyncReactionOnOutput = false };
        DriveRun boundary = RunDriveScene(boundaryModel);

        ctx.Check(physical.Steps > 0 && physical.Shifts.Orders.Count >= 3,
            "M1 drive scene completed the shift sequence", $"orders={physical.Shifts.Orders.Count}");
        ctx.Check(physical.FirstFault == TransmissionFault.None,
            "M1 drive scene has no shift fault", $"fault={physical.FirstFault} steps={physical.FaultSteps}");
        ctx.Check(physical.Finite && boundary.Finite, "M1 drive scene stays finite (no NaN/Inf)");
        ctx.Check(physical.Completed.Count >= 3, "M1 drive scene reached at least three forward ranges",
            $"completed=[{string.Join(",", physical.Completed)}]");

        // Phase order: every completed shift must walk the full documented sequence.
        bool orderOk = physical.Shifts.Orders.Count > 0;
        foreach (string order in physical.Shifts.Orders) {
            string[] parts = order.Split('>');
            if (parts.Length != ExpectedOrder.Length) {
                orderOk = false;
                break;
            }
            for (int i = 0; i < parts.Length; i++) {
                if (parts[i] != ExpectedOrder[i].ToString()) {
                    orderOk = false;
                    break;
                }
            }
        }
        ctx.Check(orderOk,
            "M1 shift phases are Fill>TorqueReduction>ClutchOpen>Disengage>Synchronize>Engage>ClutchClose>TorqueRestore",
            $"orders=[{string.Join(" | ", physical.Shifts.Orders)}]");
        ctx.Check(boundary.Shifts.Orders.Count == physical.Shifts.Orders.Count,
            "M1 phase order does not depend on the synchroniser reaction reference",
            $"physical={physical.Shifts.Orders.Count} boundary={boundary.Shifts.Orders.Count}");
        summary.PhaseOrder = physical.Shifts.Orders.Count > 0 ? physical.Shifts.Orders[0] : "";

        // Lock gate: measured slip at the synchronise->engage decision and at the dog engagement.
        ctx.Check(physical.GateSlipRpm.Count >= 3, "M1 synchronise->engage decisions were observed",
            $"count={physical.GateSlipRpm.Count}");
        float worstGate = 0f;
        foreach (float slip in physical.GateSlipRpm) {
            worstGate = MathF.Max(worstGate, slip);
        }
        float worstDog = 0f;
        foreach (float slip in physical.LockSlipRpm) {
            worstDog = MathF.Max(worstDog, slip);
        }
        ctx.Check(worstGate <= LockRpm + 0.5f, "M1 synchronise completes only inside SynchroLockRpm",
            $"measured={worstGate:0.##}rpm limit={LockRpm:0.#}rpm");
        ctx.Check(worstDog <= LockRpm + 0.5f, "M1 dog engages only inside SynchroLockRpm",
            $"measured={worstDog:0.##}rpm limit={LockRpm:0.#}rpm");
        summary.LockGate = $"synchronise={worstGate:0.##}rpm dog={worstDog:0.##}rpm limit={LockRpm:0.#}rpm";

        // Interrupt windows: path open, drive/regen capacity <= 1 N.m, >= 100 ms.
        int upCount = 0;
        int downCount = 0;
        bool upHas2 = false;
        bool upHas3 = false;
        bool capacityClean = true;
        float boundaryPeak = 0f;
        float physicalPeak = 0f;
        float physicalJerk = 0f;
        bool syncPeakPhase = true;
        for (int i = 0; i < physical.Windows.Seconds.Count; i++) {
            int from = physical.Windows.FromGears[i];
            int target = physical.Windows.Targets[i];
            capacityClean &= physical.Windows.PathOpenWholeWindow[i]
                             && physical.Windows.CapacityWholeWindow[i];
            physicalPeak = MathF.Max(physicalPeak, physical.Windows.PeakAbsTorque[i]);
            physicalJerk = MathF.Max(physicalJerk, physical.Windows.PeakJerk[i]);
            boundaryPeak = MathF.Max(boundaryPeak, boundary.Windows.PeakAbsTorque[i]);
            if (physical.Windows.PeakAbsTorque[i] > 5f) {
                syncPeakPhase &= physical.Windows.PeakPhase[i] is TransmissionPhase.Synchronize
                    or TransmissionPhase.Engage;
            }
            bool isUp = target > from;
            if (isUp) {
                upCount++;
                upHas2 |= target == 2;
                upHas3 |= target == 3;
                summary.UpWindows.Add(DescribeWindow(physical.Windows, i, "up"));
            } else if (target < from) {
                downCount++;
                summary.DownWindows.Add(DescribeWindow(physical.Windows, i, "down"));
            }
            ctx.Check(physical.Windows.Seconds[i] >= MinWindowSeconds,
                $"M1 torque interrupt {from}->{target} lasts >= 100 ms",
                $"duration={physical.Windows.Seconds[i] * 1000:0}ms");
            ctx.Check(physical.Windows.PathOpenWholeWindow[i] && physical.Windows.CapacityWholeWindow[i],
                $"M1 interrupt window {from}->{target} keeps the path open with capacity <= 1 N.m",
                $"peak={physical.Windows.PeakAbsTorque[i]:0.#}Nm");
        }
        ctx.Check(upHas2 && upHas3, "M1 measured the 1-2 and 2-3 upshift interrupt windows",
            $"up={upCount} down={downCount}");
        ctx.Check(downCount >= 1, "M1 measured a downshift interrupt window", $"down={downCount}");
        ctx.Check(capacityClean, "M1 interrupt windows: PathConnected false and drive/regen capacity <= 1 N.m");

        // Reference probe: with the cone reaction referenced to the drivetrain boundary instead of the
        // gear pair, the window carries only the gearbox drag through the still-engaged dog
        // (~130-330 N.m of mechanical loss, no engine torque); the drive/regen capacity is zero in both
        // variants, which is what the §4.3 criterion is about.
        ctx.Check(boundaryPeak <= 400f,
            "M1 window carries no engine drive torque (reference probe limited to gearbox drag)",
            $"peak={boundaryPeak:0.##}Nm (drag only, capacity 0)");
        ctx.Check(physicalPeak > 5f, "M1 synchroniser reaction reaches the output shaft (reported, not hidden)",
            $"peak={physicalPeak:0.#}Nm");
        ctx.Check(syncPeakPhase, "M1 synchroniser reaction peaks while the cone is loaded",
            $"peak={physicalPeak:0.#}Nm");
        summary.SyncReaction =
            $"peak={physicalPeak:0}Nm jerk={physicalJerk:0}Nm/s (mechanically necessary cone reaction); " +
            $"boundary-reference probe peak={boundaryPeak:0.##}Nm";
        Console.WriteLine($"  [M1] window torque: synchroniser reaction peak={physicalPeak:0}Nm " +
                          $"jerk={physicalJerk:0}Nm/s; same window with the cone reaction referenced to the " +
                          $"boundary: peak={boundaryPeak:0.##}Nm");
    }

    private static string DescribeWindow(WindowRecorder windows, int index, string label) =>
        $"{label}:{windows.FromGears[index]}->{windows.Targets[index]}" +
        $":{windows.Seconds[index] * 1000:0}ms/peak={windows.PeakAbsTorque[index]:0}Nm/phase={windows.PeakPhase[index]}";

    private static DriveRun RunDriveScene(AmtModel model) {
        var run = new DriveRun();
        long step = 0;
        float omega = 8f;
        const int upFrames = 22 * 60;
        const int frames = 30 * 60;
        int lastGear = 0;
        float previousSlipRpm = 0f;
        int previousDog = 0;
        TransmissionPhase previousPhase = TransmissionPhase.Steady;
        var seenGears = new HashSet<int>();

        for (int frame = 0; frame < frames; frame++) {
            float throttle;
            if (frame < upFrames) {
                omega = MathF.Min(8f + frame * 0.10f, 120f);
                throttle = 0.85f;
            } else {
                omega = MathF.Max(omega - 0.15f, 6f);
                throttle = 0.10f;
            }
            int engagedBefore = lastGear;
            TransmissionStepResult result = model.Step(MakeInput(step++, TransmissionDirection.Drive, throttle, omega));
            run.Steps++;
            if (!Finite(result)) {
                run.Finite = false;
            }
            if (result.Fault != TransmissionFault.None) {
                run.FaultSteps++;
                if (run.FirstFault == TransmissionFault.None) {
                    run.FirstFault = result.Fault;
                }
            }
            run.Shifts.Observe(result);
            run.Windows.Observe(result, engagedBefore);

            // Measured slip at the decision boundaries: the gate the controller used.
            if (result.Phase == TransmissionPhase.Engage && previousPhase == TransmissionPhase.Synchronize) {
                run.GateSlipRpm.Add(previousSlipRpm);
            }
            if (model.DogGear != previousDog && model.DogGear != 0) {
                run.LockSlipRpm.Add(previousSlipRpm);
            }
            previousDog = model.DogGear;
            previousPhase = result.Phase;
            previousSlipRpm = TransmissionMath.RadPerSecToRpm(model.SynchroSlipRadPerSec);

            if (result.EngagedGear != lastGear) {
                if (result.EngagedGear > 0 && seenGears.Add(result.EngagedGear)) {
                    run.Completed.Add(result.EngagedGear);
                }
                lastGear = result.EngagedGear;
            }
        }
        return run;
    }

    // ---- M1 synchroniser capacity too low: never engage, time out ------------------------------

    private static void TestSynchroTimeout(TransmissionBenchContext ctx) {
        TransmissionDefinition definition = AmtDefinition();
        definition.Amt!.SynchroCapacityNm = 4f;      // the cone cannot pull the input shaft around
        definition.Amt.SynchroTimeoutSeconds = 0.30f;
        var model = new AmtModel(definition);
        long step = 0;
        float omega = 8f;
        TransmissionFault fault = TransmissionFault.None;
        bool engagedSecond = false;
        int engagedGearAtFault = -1;
        float minSlipRpm = float.PositiveInfinity;
        for (int frame = 0; frame < 25 * 60; frame++) {
            omega = MathF.Min(8f + frame * 0.10f, 80f);
            TransmissionStepResult result = model.Step(MakeInput(step++, TransmissionDirection.Drive, 0.85f, omega));
            if (model.DogGear == 2) {
                engagedSecond = true;
            }
            if (result.Phase == TransmissionPhase.Synchronize) {
                minSlipRpm = MathF.Min(minSlipRpm,
                    MathF.Abs(TransmissionMath.RadPerSecToRpm(model.SynchroSlipRadPerSec)));
            }
            if (fault == TransmissionFault.None && result.Fault != TransmissionFault.None) {
                fault = result.Fault;
                engagedGearAtFault = result.EngagedGear;
            }
        }
        ctx.Check(fault == TransmissionFault.SyncTimeout, "M1 weak synchroniser times out instead of engaging",
            $"fault={fault}");
        ctx.Check(!engagedSecond, "M1 weak synchroniser never locks the dog");
        ctx.Check(minSlipRpm > LockRpm, "M1 blocked engagement really was outside the speed window",
            $"minSlip={minSlipRpm:0}rpm limit={LockRpm:0}rpm");
        ctx.Check(engagedGearAtFault <= 1, "M1 shift fault drops to the safe state",
            $"engaged={engagedGearAtFault}");
        ctx.Check(model.DogGear == 0 && model.Result.DriveTorqueCapacityNm <= 1f,
            "M1 faulted box publishes no drive capacity and no dog",
            $"dog={model.DogGear} capacity={model.Result.DriveTorqueCapacityNm:0.#}Nm");
    }

    // ---- M1 launch / crawl ---------------------------------------------------------------------

    private static void TestLaunch(TransmissionBenchContext ctx, Summary summary) {
        float idle = TransmissionBench.BusEngine().IdleRpm;
        float stallFloor = idle * 0.7f;

        // (a) zero-pedal crawl against a stationary vehicle: bounded slip, no stall, creep torque.
        {
            var model = new AmtModel(AmtDefinition());
            long step = 0;
            float minRpm = float.PositiveInfinity;
            float maxSlipRpm = 0f;
            float maxTorque = 0f;
            bool finite = true;
            bool engaged = false;
            for (int frame = 0; frame < 4 * 60; frame++) {
                TransmissionStepResult result = model.Step(
                    MakeInput(step++, TransmissionDirection.Drive, 0f, 0f));
                finite &= Finite(result);
                engaged |= result.EngagedGear == 1;
                minRpm = MathF.Min(minRpm, result.EngineRpm);
                maxSlipRpm = MathF.Max(maxSlipRpm, MathF.Abs(TransmissionMath.RadPerSecToRpm(model.C1SlipRadPerSec)));
                maxTorque = MathF.Max(maxTorque, MathF.Abs(result.OutputTorqueNm));
            }
            ctx.Check(engaged, "M1 crawl engages first range");
            ctx.Check(finite, "M1 crawl publishes finite telemetry");
            ctx.Check(minRpm >= stallFloor, "M1 crawl does not stall the engine (rpm >= idle*0.7)",
                $"minRpm={minRpm:0} floor={stallFloor:0}");
            ctx.Check(maxSlipRpm <= 900f, "M1 crawl clutch slip is bounded", $"maxSlip={maxSlipRpm:0}rpm");
            ctx.Check(maxTorque >= 40f, "M1 crawl delivers creep torque", $"maxT={maxTorque:0}Nm");
            summary.Launch = $"crawl minRpm={minRpm:0} slip={maxSlipRpm:0}rpm creepT={maxTorque:0}Nm";
            Console.WriteLine($"  [M1] crawl: minRpm={minRpm:0} slip={maxSlipRpm:0}rpm creepT={maxTorque:0}Nm");
        }

        // (b) half-pedal launch against the reflected vehicle inertia.
        {
            var model = new AmtModel(AmtDefinition());
            float inertia = TransmissionBench.ReflectedVehicleInertia(13500f, WheelRadius, FinalDrive);
            long step = 0;
            float minRpm = float.PositiveInfinity;
            float slipAtEnd = 0f;
            bool finite = true;
            float maxOutputTorque = 0f;
            float maxStepDelta = 0f;
            float previousTorque = 0f;
            bool launchDone = false;
            const int frames = 8 * 60;
            for (int frame = 0; frame < frames; frame++) {
                float omega = model.OutputOmegaRadPerSec;
                TransmissionStepResult result = model.Step(MakeInput(step++, TransmissionDirection.Drive,
                    0.5f, omega, inertia, 0f));
                finite &= Finite(result);
                minRpm = MathF.Min(minRpm, result.EngineRpm);
                if (frame > frames - 90) {
                    slipAtEnd = MathF.Max(slipAtEnd,
                        MathF.Abs(TransmissionMath.RadPerSecToRpm(model.C1SlipRadPerSec)));
                }
                maxOutputTorque = MathF.Max(maxOutputTorque, result.OutputTorqueNm);
                if (!launchDone) {
                    maxStepDelta = MathF.Max(maxStepDelta, MathF.Abs(result.OutputTorqueNm - previousTorque));
                    // A gear change is a separate (shift) event, not part of the launch take-up.
                    launchDone = result.EngagedGear > 1 || result.TargetGear > 1;
                }
                previousTorque = result.OutputTorqueNm;
            }
            float finalOmega = model.OutputOmegaRadPerSec;
            ctx.Check(finite, "M1 launch publishes finite telemetry");
            ctx.Check(minRpm >= stallFloor, "M1 half-pedal launch never stalls the engine",
                $"minRpm={minRpm:0} floor={stallFloor:0}");
            ctx.Check(maxOutputTorque > 500f, "M1 half-pedal launch delivers drive torque",
                $"maxT={maxOutputTorque:0}Nm");
            ctx.Check(finalOmega > 5f, "M1 half-pedal launch accelerates the output from rest",
                $"omega={finalOmega:0.##}rad/s");
            ctx.Check(slipAtEnd <= 160f, "M1 launch slip converges once the vehicle is rolling",
                $"slip={slipAtEnd:0}rpm");
            ctx.Check(maxStepDelta < 4000f, "M1 launch output torque is continuous",
                $"maxStepDelta={maxStepDelta:0}Nm per {Dt * 1000:0.#}ms");
            summary.Launch += $"; launch minRpm={minRpm:0} outOmega={finalOmega:0.##}rad/s " +
                              $"maxT={maxOutputTorque:0}Nm slipEnd={slipAtEnd:0}rpm";
            Console.WriteLine($"  [M1] launch: outOmega={finalOmega:0.##}rad/s maxT={maxOutputTorque:0}Nm " +
                              $"minRpm={minRpm:0} slipEnd={slipAtEnd:0}rpm maxStep={maxStepDelta:0}Nm");
        }
    }

    // ---- M1 PID saturation recovery ------------------------------------------------------------

    private static void TestSaturationRecovery(TransmissionBenchContext ctx, Summary summary) {
        var model = new AmtModel(AmtDefinition());
        long step = 0;
        const float throttle = 0.5f;
        const float outputOmega = 5f;
        float engineTargetRpm = 600f + throttle * MathF.Max(model.LaunchRpmCeiling - 600f, 0f);
        // Steady state of this scene: the input shaft is the first range's speed (locked to the
        // boundary), so the slip target is stationary.
        float slipTargetRpm = MathF.Max(220f, engineTargetRpm - TransmissionMath.RadPerSecToRpm(outputOmega * 6f));
        float SlipErrorRpm() =>
            MathF.Abs(TransmissionMath.RadPerSecToRpm(model.C1SlipRadPerSec) - slipTargetRpm);

        float tracked = 0f;
        for (int i = 0; i < 6 * 60; i++) {
            model.Step(MakeInput(step++, TransmissionDirection.Drive, throttle, outputOmega));
            if (i > 5 * 60) {
                tracked = MathF.Max(tracked, SlipErrorRpm());
            }
        }
        ctx.Check(tracked < 20f, "M1 slip PID holds the launch slip target", $"err={tracked:0.##}rpm");

        // Artificial hydraulic restriction: the actuator can only reach 6 % of the capacity for 2 s
        // (long enough to drive the engine to its rev limiter, i.e. maximum wind-up pressure).
        model.DebugC1CapacityLimit = 0.06f;
        float saturatedCapacity = 0f;
        for (int i = 0; i < 2 * 60; i++) {
            model.Step(MakeInput(step++, TransmissionDirection.Drive, throttle, outputOmega));
            saturatedCapacity = MathF.Max(saturatedCapacity, model.C1EffectiveCapacityNm);
        }
        float saturatedError = SlipErrorRpm();
        ctx.Check(saturatedCapacity <= 1800f * 0.06f + 2f,
            "M1 restricted actuator stays inside its capacity limit", $"capacity={saturatedCapacity:0.#}Nm");
        ctx.Check(saturatedError > 100f, "M1 restriction makes the slip target unreachable",
            $"err={saturatedError:0}rpm");

        // Release: within 0.5 s the loop must have recaptured the plant (the error is dominated by the
        // measured slip again, not by an integrator wound to its clamp).
        model.DebugC1CapacityLimit = 1f;
        float recapture = float.PositiveInfinity;
        float fullRecovery = float.PositiveInfinity;
        float recaptureFraction = 1f;
        bool finite = true;
        for (int i = 0; i < 3 * 60; i++) {
            TransmissionStepResult result = model.Step(
                MakeInput(step++, TransmissionDirection.Drive, throttle, outputOmega));
            finite &= Finite(result);
            float error = SlipErrorRpm();
            recaptureFraction = MathF.Min(recaptureFraction, error / MathF.Max(saturatedError, 1f));
            if (recaptureFraction <= 0.25f) {
                recapture = MathF.Min(recapture, (i + 1) * Dt);
            }
            if (error < 20f) {
                fullRecovery = MathF.Min(fullRecovery, (i + 1) * Dt);
            }
        }
        ctx.Check(finite, "M1 saturation recovery publishes finite telemetry");
        ctx.Check(recapture <= 0.5f, "M1 PID recaptures the plant within 0.5 s of the release",
            $"recapture={recapture:0.###}s fraction={recaptureFraction * 100:0.#}%");
        // The remaining settling time is the engine's spin-down through the clutch: with J = 2.5 kg·m²,
        // a ~1400 rpm slip and an 1800 N·m clutch the physical floor is J·dw/(T_clutch - T_engine) ~ 0.3 s,
        // so the full return to +-20 rpm is bounded by 0.8 s rather than the raw control action.
        ctx.Check(fullRecovery <= 0.8f, "M1 PID returns to the slip target after saturation",
            $"recovery={fullRecovery:0.###}s (physical spin-down floor ~0.3 s)");
        summary.Pid = $"tracked={tracked:0.##}rpm saturatedErr={saturatedError:0}rpm " +
                      $"capLimit={saturatedCapacity:0}Nm recapture={recapture:0.###}s recovery={fullRecovery:0.###}s";
        Console.WriteLine($"  [M1] PID: tracked={tracked:0.##}rpm saturatedErr={saturatedError:0}rpm " +
                          $"cap={saturatedCapacity:0}Nm recapture={recapture:0.###}s recovery={fullRecovery:0.###}s");
    }

    // ---- M1 clutch thermal derate --------------------------------------------------------------

    private static void TestThermalDerate(TransmissionBenchContext ctx, Summary summary) {
        TransmissionDefinition definition = AmtDefinition();
        // Bench acceleration: the same lumped thermal model with a smaller plate mass so the
        // over-temperature derate is reached inside a short run.
        definition.Amt!.ClutchThermalMassJPerK = 4000f;
        definition.Amt.ClutchCoolingWPerK = 30f;
        definition.Amt.ClutchMaxTemperatureC = 160f;
        var model = new AmtModel(definition);
        long step = 0;
        float startTemperature = model.C1TemperatureC;
        float maxTemperature = startTemperature;
        float derateFraction = 1f;
        bool overTemperature = false;
        bool finite = true;
        float maxHeat = 0f;
        for (int frame = 0; frame < 12 * 60; frame++) {
            TransmissionStepResult result = model.Step(
                MakeInput(step++, TransmissionDirection.Drive, 0.85f, 0f));
            finite &= Finite(result);
            maxHeat = MathF.Max(maxHeat, (float)result.Energy.HeatJ);
            maxTemperature = MathF.Max(maxTemperature, model.C1TemperatureC);
            if (model.C1TemperatureC > definition.Amt.ClutchMaxTemperatureC) {
                overTemperature = true;
                float commanded = MathF.Max(model.C1EffectiveCapacityNm, 1f);
                derateFraction = MathF.Min(derateFraction, commanded / 1800f);
            }
        }
        ctx.Check(finite, "M1 thermal run publishes finite telemetry");
        ctx.Check(maxTemperature > startTemperature + 10f, "M1 slipping clutch heats up",
            $"T={maxTemperature:0.#}C start={startTemperature:0.#}C");
        ctx.Check(maxTemperature > 25f, "M1 clutch temperature exceeds ambient", $"T={maxTemperature:0.#}C");
        ctx.Check(maxHeat > 0f, "M1 friction heat is booked in the ledger", $"heat={maxHeat / 1000:0.0}kJ");
        ctx.Check(maxTemperature < 900f, "M1 thermal model stays numerically sane", $"T={maxTemperature:0.#}C");
        ctx.Check(overTemperature, "M1 long slip reaches the over-temperature threshold",
            $"T={maxTemperature:0.#}C limit={definition.Amt.ClutchMaxTemperatureC:0}C");
        ctx.Check(!overTemperature || derateFraction < 0.95f, "M1 over-temperature derates the capacity",
            $"derate={(float.IsFinite(derateFraction) ? derateFraction * 100f : -1f):0}%");
        summary.Thermal = $"T={maxTemperature:0.#}C heat={maxHeat / 1000:0.0}kJ derate={derateFraction * 100f:0}%";
        Console.WriteLine($"  [M1] thermal: T={maxTemperature:0.#}C heat={maxHeat / 1000:0.0}kJ " +
                          $"derate={derateFraction * 100f:0}%");
    }

    // ---- M1 energy ledger ----------------------------------------------------------------------

    private static void TestEnergyLedger(TransmissionBenchContext ctx, Summary summary) {
        // 30 s loaded run in speed-boundary mode: this is the mode the vehicle adapter uses, and the
        // only mode in which the shared base ledger closes (the inertia-output mode does not settle the
        // output body's own kinetic energy against the boundary work — the AT model shows the same
        // gap, so it is a base-class property, not an AMT one).
        var model = new AmtModel(AmtDefinition());
        long step = 0;
        bool finite = true;
        int gears = 0;
        int lastGear = 0;
        for (int frame = 0; frame < 30 * 60; frame++) {
            float outputOmega = MathF.Min(20f + frame * 0.10f, 200f);
            TransmissionStepResult result = model.Step(MakeInput(step++, TransmissionDirection.Drive,
                0.7f, outputOmega, 0f, -(150f + 4f * outputOmega)));
            finite &= Finite(result);
            if (result.EngagedGear != lastGear) {
                if (result.EngagedGear > 0) {
                    gears++;
                }
                lastGear = result.EngagedGear;
            }
        }
        TransmissionEnergyLedger ledger = model.Result.Energy;
        double input = Math.Abs(ledger.InputWorkJ);
        double residual = Math.Abs(ledger.ResidualJ);
        double limit = Math.Max(100d, input * 0.01d);
        ctx.Check(finite, "M1 30 s loaded run stays finite (no NaN/Inf)");
        ctx.Check(gears >= 2, "M1 30 s loaded run used several ranges", $"gears={gears}");
        ctx.Check(residual <= limit, "M1 30 s loaded energy residual within budget",
            $"residual={residual:0.#}J input={input:0}J limit={limit:0.#}J");
        ctx.Check(ledger.HeatJ >= 0d && ledger.ParasiticJ >= 0d, "M1 heat and parasitic losses are non-negative");
        summary.Energy = $"residual={ledger.ResidualJ:0.#}J input={ledger.InputWorkJ / 1000:0.0}kJ " +
                         $"limit={limit:0.#}J maxStep={ledger.MaxStepResidualJ:0.#}J " +
                         $"heat={ledger.HeatJ / 1000:0.0}kJ par={ledger.ParasiticJ / 1000:0.0}kJ";
        Console.WriteLine($"  [M1] energy: in={ledger.InputWorkJ / 1000:0.0}kJ out={ledger.OutputWorkJ / 1000:0.0}kJ " +
                          $"heat={ledger.HeatJ / 1000:0.0}kJ par={ledger.ParasiticJ / 1000:0.0}kJ " +
                          $"dErot={ledger.RotationalEnergyDeltaJ / 1000:0.00}kJ residual={ledger.ResidualJ:0.#}J " +
                          $"maxStep={ledger.MaxStepResidualJ:0.#}J");

        // No drive input: neutral, closed throttle. The engine idles (its governor balances the drag),
        // nothing may create energy and the ledger must stay closed.
        {
            var idle = new AmtModel(AmtDefinition());
            long idleStep = 0;
            for (int frame = 0; frame < 10 * 60; frame++) {
                idle.Step(MakeInput(idleStep++, TransmissionDirection.Neutral, 0f, 0f));
            }
            TransmissionEnergyLedger idleLedger = idle.Result.Energy;
            double created = idleLedger.RotationalEnergyDeltaJ + idleLedger.HeatJ + idleLedger.ParasiticJ;
            // Energy stored + dissipated can never exceed the mechanical work that actually entered.
            ctx.Check(created <= Math.Abs(idleLedger.InputWorkJ) + 50d,
                "M1 idle free run creates no energy",
                $"created={created:0.#}J input={idleLedger.InputWorkJ:0.#}J");
            ctx.Check(Math.Abs(idleLedger.ResidualJ) <= 50d, "M1 idle free run residual bounded",
                $"residual={idleLedger.ResidualJ:0.#}J numerical={idleLedger.NumericalJ:0.#}J");
            summary.Energy += $"; idleResidual={idleLedger.ResidualJ:0.#}J";
        }
    }

    // ---- M1 reverse ----------------------------------------------------------------------------

    private static void TestReverse(TransmissionBenchContext ctx, Summary summary) {
        var model = new AmtModel(AmtDefinition());
        long step = 0;
        float omega = 20f;
        bool finite = true;
        float maxStepDelta = 0f;
        float previousTorque = 0f;
        bool blockedWhileMoving = false;

        // Roll forward, select reverse while moving: the direction gate must open the path and refuse
        // the reversal until the vehicle has stopped.
        for (int frame = 0; frame < 4 * 60; frame++) {
            omega = MathF.Max(0f, 20f - frame * 0.25f);
            TransmissionStepResult result = model.Step(
                MakeInput(step++, TransmissionDirection.Reverse, 0.3f, omega));
            finite &= Finite(result);
            maxStepDelta = MathF.Max(maxStepDelta, MathF.Abs(result.OutputTorqueNm - previousTorque));
            previousTorque = result.OutputTorqueNm;
            if (omega > 5f && MathF.Abs(result.OutputTorqueNm) < 5f) {
                blockedWhileMoving = true;
            }
        }
        ctx.Check(blockedWhileMoving, "M1 reverse request while rolling delivers no torque");

        float minTorque = 0f;
        float ratioAtEnd = 0f;
        bool reverseEngaged = false;
        bool directionChangeDone = false;
        for (int frame = 0; frame < 6 * 60; frame++) {
            omega = MathF.Max(-30f, -frame * 0.12f);
            TransmissionStepResult result = model.Step(
                MakeInput(step++, TransmissionDirection.Reverse, 0.5f, omega));
            finite &= Finite(result);
            if (!directionChangeDone) {
                // The direction-change mechanism must not produce an instantaneous torque reversal;
                // once the reverse range is engaged this is measured as part of the launch instead.
                maxStepDelta = MathF.Max(maxStepDelta, MathF.Abs(result.OutputTorqueNm - previousTorque));
                directionChangeDone = result.EngagedGear == -1 && model.DogGear == -1;
            }
            previousTorque = result.OutputTorqueNm;
            minTorque = MathF.Min(minTorque, result.OutputTorqueNm);
            ratioAtEnd = result.Ratio;
            reverseEngaged |= result.EngagedGear == -1;
        }
        ctx.Check(finite, "M1 reverse run publishes finite telemetry");
        ctx.Check(reverseEngaged, "M1 reverse range engaged", $"gear={model.Result.EngagedGear}");
        ctx.Check(minTorque < -200f, "M1 reverse delivers negative output torque", $"minT={minTorque:0}Nm");
        ctx.Check(ratioAtEnd < -5f, "M1 reverse ratio is negative", $"ratio={ratioAtEnd:0.###}");
        ctx.Near(ratioAtEnd, -5.5f, 0.15f, "M1 reverse ratio magnitude");
        ctx.Check(maxStepDelta < 6000f, "M1 no instantaneous reverse torque step",
            $"maxStepDelta={maxStepDelta:0}Nm per {Dt * 1000:0.#}ms");
        ctx.Check(model.Result.C0Locked == false, "M1 diesel AMT reports no C0 lock");
        summary.Reverse = $"minT={minTorque:0}Nm ratio={ratioAtEnd:0.###} maxStep={maxStepDelta:0}Nm";
        Console.WriteLine($"  [M1] reverse: minT={minTorque:0}Nm ratio={ratioAtEnd:0.###} " +
                          $"maxStepDelta={maxStepDelta:0}Nm gear={model.Result.EngagedGear}");
    }

    // ---- M1 P2 hybrid topology interface -------------------------------------------------------

    private static void TestP2Topology(TransmissionBenchContext ctx, Summary summary) {
        var model = new AmtModel(AmtDefinition(hybrid: true));
        long step = 0;

        // Stop the engine: C0 must open so the motor can drive the wheels through C1 alone.
        for (int frame = 0; frame < 5 * 60; frame++) {
            TransmissionStepInput input = MakeInput(step++, TransmissionDirection.Neutral, 0f, 0f);
            input.EngineStopRequest = true;
            model.Step(input);
            if (model.Result.EngineState == EngineRunState.Off) {
                break;
            }
        }
        ctx.Check(model.Result.EngineState == EngineRunState.Off, "M1 P2 engine stop request reaches Off",
            $"state={model.Result.EngineState}");
        for (int frame = 0; frame < 60; frame++) {
            model.Step(MakeInput(step++, TransmissionDirection.Neutral, 0f, 0f));
        }
        ctx.Check(!model.Result.C0Locked, "M1 P2 C0 opens with the engine off");

        // Motor drives the common shaft through C1 (EV launch through the AMT). Torque is gated by the
        // mechanical path, exactly as a hybrid supervisor has to do while the shift opens C1.
        float driveTorque = 0f;
        for (int frame = 0; frame < 4 * 60; frame++) {
            TransmissionStepInput input = MakeInput(step++, TransmissionDirection.Drive, 0f, 0f);
            input.MotorTorqueNm = model.Result.PathConnected ? 300f : 0f;
            TransmissionStepResult result = model.Step(input);
            driveTorque = MathF.Max(driveTorque, result.OutputTorqueNm);
        }
        ctx.Check(driveTorque > 1000f, "M1 P2 motor drives the wheels through C1 with C0 open",
            $"T={driveTorque:0}Nm");
        ctx.Check(model.Result.C1Locked, "M1 P2 C1 locks for the electric launch");
        ctx.Check(model.Result.EngineState == EngineRunState.Off, "M1 P2 engine stays off during EV drive",
            $"state={model.Result.EngineState} rpm={model.Result.EngineRpm:0}");

        // Crank the engine with the motor through C0 in neutral (C1 open).
        bool running = false;
        bool motorSpun = false;
        for (int frame = 0; frame < 5 * 60; frame++) {
            TransmissionStepInput input = MakeInput(step++, TransmissionDirection.Neutral, 0f, 0f);
            input.MotorTorqueNm = 400f;
            input.EngineStartRequest = frame < 3;
            TransmissionStepResult result = model.Step(input);
            motorSpun |= result.MotorRpm > 100f;
            if (result.EngineState == EngineRunState.Running) {
                running = true;
                break;
            }
        }
        ctx.Check(running, "M1 P2 motor cranks the engine through C0",
            $"state={model.Result.EngineState} rpm={model.Result.EngineRpm:0}");
        EngineRunState crankState = model.Result.EngineState;
        bool crankC0 = model.Result.C0Locked;
        float crankRpm = model.Result.EngineRpm;
        ctx.Check(model.Result.C0Locked, "M1 P2 C0 closes to carry engine torque");
        ctx.Check(motorSpun, "M1 P2 motor speed telemetry is populated", $"motorRpm={model.Result.MotorRpm:0}");
        bool hasC0 = false;
        bool hasC1 = false;
        foreach (TransmissionElementState element in model.Result.Elements) {
            hasC0 |= element.Name == "C0";
            hasC1 |= element.Name == "C1";
        }
        ctx.Check(hasC0 && hasC1, "M1 P2 telemetry reports C0 and C1 separately", $"c0={hasC0} c1={hasC1}");

        // Motor speed limiter: with the mechanical path open (Kgear neutral, C1 open) an unloaded
        // common shaft must not be accelerated without bound, and it must stop reporting motor work
        // once the limit is reached (an adapter that asks for torque with the path open cannot keep
        // burning power into an unconnected machine).
        for (int frame = 0; frame < 5 * 60; frame++) {
            TransmissionStepInput stop = MakeInput(step++, TransmissionDirection.Neutral, 0f, 0f);
            stop.EngineStopRequest = true;
            model.Step(stop);
            if (model.Result.EngineState == EngineRunState.Off) {
                break;
            }
        }
        for (int frame = 0; frame < 30; frame++) {
            model.Step(MakeInput(step++, TransmissionDirection.Neutral, 0f, 0f));
        }
        float motorRpmMax = 0f;
        float motorWorkAtLimit = 0f;
        bool limiterFinite = true;
        for (int frame = 0; frame < 2 * 60; frame++) {
            TransmissionStepInput input = MakeInput(step++, TransmissionDirection.Neutral, 0f, 0f);
            input.MotorTorqueNm = 600f;
            TransmissionStepResult result = model.Step(input);
            limiterFinite &= Finite(result);
            motorRpmMax = MathF.Max(motorRpmMax, MathF.Abs(result.MotorRpm));
            if (frame > 90) {
                // After the spin-up the limiter must have cut the torque: no further motor work.
                motorWorkAtLimit = MathF.Max(motorWorkAtLimit, MathF.Abs(result.MotorWorkJ));
            }
        }
        ctx.Check(limiterFinite, "M1 P2 motor limiter publishes finite telemetry");
        ctx.Check(motorRpmMax <= 2200f * 1.2f, "M1 P2 motor speed stays inside its limit",
            $"maxRpm={motorRpmMax:0}");
        ctx.Check(motorWorkAtLimit <= 1f, "M1 P2 unloaded motor stops producing work at the limit",
            $"motorWork={motorWorkAtLimit:0.#}J");
        Console.WriteLine($"  [M1] P2 limiter: maxMotorRpm={motorRpmMax:0} work={motorWorkAtLimit:0.#}J");
        summary.P2 = $"driveT={driveTorque:0}Nm crank={crankState} c0={crankC0} " +
                    $"c1={model.Result.C1Locked} engineRpm={crankRpm:0}";
        Console.WriteLine($"  [M1] P2: driveT={driveTorque:0}Nm crankState={model.Result.EngineState} " +
                          $"c0={model.Result.C0Locked} c1={model.Result.C1Locked}");
    }

    // ---- M1 manual (MT): driver clutch pedal, no schedule, pedal-gated shifts -------------------

    /// <summary>Manual (MT) variant of the AMT: same mechanics, C1 driven by the clutch pedal, no schedule.</summary>
    private static TransmissionDefinition ManualDefinition() {
        TransmissionDefinition definition = AmtDefinition();
        definition.Kind = TransmissionKind.Manual;
        definition.Amt!.ManualClutch = true;
        definition.Amt.ClutchPedalFreeCapacityFraction = 1f;
        definition.Amt.ClutchPedalEngageThreshold = 0.35f;
        definition.Amt.ClutchPedalBitePoint = 0.10f;
        definition.Schedule.Mode = ShiftControlMode.Manual;
        return definition;
    }

    private static TransmissionStepInput MakeManualInput(long step, TransmissionDirection direction,
        float throttle, float clutchPedal, float outputOmega, float outputInertia = 0f, float loadTorque = 0f,
        bool manualUp = false, bool manualDown = false) {
        TransmissionStepInput input = TransmissionBench.MakeInput(step, Dt, direction, throttle, outputOmega,
            outputInertia, loadTorque, 4, 0f,
            TransmissionBench.OutputOmegaToSpeed(outputOmega, FinalDrive, WheelRadius), 25f, manualUp,
            manualDown);
        input.ClutchPedal = clutchPedal;
        return input;
    }

    private static void TestManualClutch(TransmissionBenchContext ctx, Summary summary) {
        float pullAwayMinRpm = 0f;
        float pullAwayEndSlip = 0f;
        float pullAwayTemperature = 0f;
        int manualRejected = 0;
        float manualWindow = 0f;
        float manualBiteSlip = 0f;
        float manualBiteTemperature = 0f;
        float manualReverseTorque = 0f;
        float manualReverseRatio = 0f;
        // --- configuration plumbing: kind, factory, catalog, compatibility ------------------------
        ctx.Check(TransmissionKindIds.ToId(TransmissionKind.Manual) == "manual"
                  && TransmissionKindIds.TryParse("mt", out TransmissionKind parsedMt)
                  && parsedMt == TransmissionKind.Manual
                  && TransmissionKindIds.TryParse("manual", out TransmissionKind parsedManual)
                  && parsedManual == TransmissionKind.Manual,
            "M1 manual: kind id/parse ('manual', 'mt')");
        ctx.Check(TransmissionModelFactory.IsPhysical(TransmissionKind.Manual),
            "M1 manual: factory reports the kind as physical");
        ctx.Check(TransmissionModelFactory.Create(ManualDefinition()) is AmtModel,
            "M1 manual: factory builds the physical model");

        const string catalogJson = """
        {
          "schema_version": 1,
          "defaults": { "diesel": "mt_bus", "parallel_hybrid": "amt_bus", "battery_electric": "bev" },
          "definitions": [
            {
              "id": "mt_bus", "kind": "manual", "display_name": "MT bus",
              "input_inertia_kg_m2": 0.3,
              "engine": { "max_torque_nm": 1600, "idle_rpm": 600, "max_rpm": 2200, "inertia_kg_m2": 2.5 },
              "manual": {
                "forward_gear_ratios": [6.0, 3.6, 2.35, 1.6, 1.12, 0.78],
                "reverse_gear_ratio": 5.5,
                "c1_capacity_nm": 1800,
                "synchro_capacity_nm": 450,
                "clutch_pedal_engage_threshold": 0.4
              }
            },
            {
              "id": "amt_bus", "kind": "amt", "display_name": "AMT bus",
              "engine": { "max_torque_nm": 1600, "idle_rpm": 600, "max_rpm": 2200, "inertia_kg_m2": 2.5 },
              "amt": { "forward_gear_ratios": [6.0, 3.6], "reverse_gear_ratio": 5.5 }
            },
            {
              "id": "mt_amtblock", "kind": "manual", "display_name": "MT (amt block)",
              "engine": { "max_torque_nm": 1600, "idle_rpm": 600, "max_rpm": 2200, "inertia_kg_m2": 2.5 },
              "amt": { "forward_gear_ratios": [6.0, 3.6], "reverse_gear_ratio": 5.5 }
            },
            {
              "id": "bev", "kind": "single_speed", "display_name": "BEV",
              "final_drive": { "source": "catalog", "ratio": 1.0 },
              "single_speed": { "ratio": 6.2 }
            }
          ]
        }
        """;
        TransmissionCatalog catalog = TransmissionCatalog.Parse(catalogJson);
        ctx.Check(catalog.IsValid, "M1 manual: catalog with a manual definition is valid",
            string.Join(" | ", catalog.Errors));
        bool parsedOk = catalog.Definitions.TryGetValue("mt_bus", out TransmissionDefinition mt)
                        && mt.Kind == TransmissionKind.Manual
                        && mt.Amt != null && mt.Amt.ManualClutch
                        && mt.Amt.GearCount == 6
                        && mt.ForwardGearCount == 6
                        && MathF.Abs(mt.Amt.ClutchPedalEngageThreshold - 0.4f) < 1e-4f
                        && mt.Engine != null;
        ctx.Check(parsedOk, "M1 manual: 'manual' block parsed as a manual definition");
        // The plain 'amt' block is accepted for a manual kind as well (and forces the driver clutch).
        ctx.Check(catalog.Definitions.TryGetValue("mt_amtblock", out TransmissionDefinition mt2)
                  && mt2.Kind == TransmissionKind.Manual && mt2.Amt != null && mt2.Amt.ManualClutch,
            "M1 manual: 'amt' block accepted for the manual kind");
        TransmissionCatalog c0Catalog = TransmissionCatalog.Parse("""
        {
          "schema_version": 1,
          "definitions": [{
            "id": "mt_bad", "kind": "manual", "display_name": "MT with C0",
            "engine": { "max_torque_nm": 1600, "idle_rpm": 600, "max_rpm": 2200, "inertia_kg_m2": 2.5 },
            "manual": { "forward_gear_ratios": [6.0, 3.6], "reverse_gear_ratio": 5.5,
                        "has_c0": true, "motor_on_common_shaft": true }
          }]
        }
        """);
        ctx.Check(!c0Catalog.IsValid, "M1 manual: MT + P2 C0 configuration rejected");
        ctx.Check(TransmissionCatalog.IsKindCompatible(PowertrainKind.Diesel, TransmissionKind.Manual, out _),
            "M1 manual: diesel + manual is a validated combination");
        ctx.Check(!TransmissionCatalog.IsKindCompatible(PowertrainKind.ParallelHybrid, TransmissionKind.Manual,
                out string hybridReason) && hybridReason.Contains("manual", StringComparison.OrdinalIgnoreCase),
            "M1 manual: P2 hybrid + manual rejected explicitly", hybridReason);
        ctx.Check(!TransmissionCatalog.IsKindCompatible(PowertrainKind.BatteryElectric, TransmissionKind.Manual,
                out _), "M1 manual: battery-electric + manual rejected");

        // --- pull away: pedal release + throttle, no creep assist ---------------------------------
        float stallFloor = TransmissionBench.BusEngine().IdleRpm * 0.7f;
        {
            var model = new AmtModel(ManualDefinition());
            float inertia = TransmissionBench.ReflectedVehicleInertia(13500f, WheelRadius, FinalDrive);
            long step = 0;
            for (int i = 0; i < 30; i++) {
                model.Step(MakeManualInput(step++, TransmissionDirection.Neutral, 0f, 1f, 0f, inertia));
            }
            bool engaged = false;
            for (int i = 0; i < 150 && !engaged; i++) {
                TransmissionStepResult result = model.Step(MakeManualInput(step++,
                    TransmissionDirection.Drive, 0f, 1f, model.OutputOmegaRadPerSec, inertia));
                engaged = result.EngagedGear == 1;
            }
            ctx.Check(engaged, "M1 manual: first range engages with the clutch depressed");
            ctx.Check(!model.Result.PathConnected && model.Result.DriveTorqueCapacityNm <= 1f,
                "M1 manual: pedal held down keeps the drive path open",
                $"cap={model.Result.DriveTorqueCapacityNm:0.#}Nm");

            // Release the pedal progressively (the driver slips the clutch) at half throttle.
            float minRpm = float.PositiveInfinity;
            float maxSlipRpm = 0f;
            float maxTorque = 0f;
            float startTemperature = model.C1TemperatureC;
            bool finite = true;
            const int releaseFrames = 150;
            for (int i = 0; i < 5 * 60; i++) {
                float pedal = i < releaseFrames ? 1f - i / (float)releaseFrames : 0f;
                TransmissionStepResult result = model.Step(MakeManualInput(step++,
                    TransmissionDirection.Drive, 0.5f, pedal, model.OutputOmegaRadPerSec, inertia));
                finite &= Finite(result);
                minRpm = MathF.Min(minRpm, result.EngineRpm);
                maxSlipRpm = MathF.Max(maxSlipRpm, MathF.Abs(TransmissionMath.RadPerSecToRpm(model.C1SlipRadPerSec)));
                maxTorque = MathF.Max(maxTorque, result.OutputTorqueNm);
            }
            float finalOmega = model.OutputOmegaRadPerSec;
            float endSlip = MathF.Abs(TransmissionMath.RadPerSecToRpm(model.C1SlipRadPerSec));
            ctx.Check(finite, "M1 manual: pull away publishes finite telemetry");
            ctx.Check(minRpm >= stallFloor, "M1 manual: pull away does not stall the engine",
                $"minRpm={minRpm:0} floor={stallFloor:0}");
            ctx.Check(maxTorque > 500f, "M1 manual: pull away delivers drive torque", $"maxT={maxTorque:0}Nm");
            ctx.Check(finalOmega > 2f, "M1 manual: pull away accelerates the output from rest",
                $"omega={finalOmega:0.##}rad/s");
            ctx.Check(endSlip <= 160f, "M1 manual: clutch takes up once the pedal is released",
                $"slip={endSlip:0}rpm");
            ctx.Check(model.C1TemperatureC > startTemperature + 0.5f,
                "M1 manual: slipping the clutch heats it",
                $"T={model.C1TemperatureC:0.#}C start={startTemperature:0.#}C");
            pullAwayMinRpm = minRpm;
            pullAwayEndSlip = endSlip;
            pullAwayTemperature = model.C1TemperatureC;
            Console.WriteLine($"  [M1 manual] pull away: minRpm={minRpm:0} outOmega={finalOmega:0.##}rad/s " +
                              $"maxT={maxTorque:0}Nm maxSlip={maxSlipRpm:0}rpm endSlip={endSlip:0}rpm " +
                              $"T={model.C1TemperatureC:0.#}C");
        }

        // --- pedal-gated shifts, no schedule, manual up/down --------------------------------
        {
            var model = new AmtModel(ManualDefinition());
            long step = 0;
            const TransmissionDirection dir = TransmissionDirection.Drive;
            const float omega = 20f;
            for (int i = 0; i < 180 && model.Result.EngagedGear != 1; i++) {
                model.Step(MakeManualInput(step++, dir, 0f, 1f, omega));
            }
            ctx.Check(model.Result.EngagedGear == 1, "M1 manual: 1st engaged before the shift sequence");

            // Release the clutch so the drive is connected.
            for (int i = 0; i < 90; i++) {
                float pedal = MathF.Max(0f, 1f - i / 45f);
                model.Step(MakeManualInput(step++, dir, 0.4f, pedal, omega));
            }
            ctx.Check(model.Result.PathConnected && model.C1EffectiveCapacityNm > 1000f,
                "M1 manual: released pedal connects the drive",
                $"cap={model.C1EffectiveCapacityNm:0}Nm path={model.Result.PathConnected}");

            // An upshift request with the clutch engaged must be refused, not executed.
            int rejectedBefore = model.RejectedShiftRequests;
            TransmissionStepResult refused = model.Step(
                MakeManualInput(step++, dir, 0.4f, 0f, omega, 0f, 0f, manualUp: true));
            ctx.Check(model.Result.EngagedGear == 1 && model.RejectedShiftRequests == rejectedBefore + 1,
                "M1 manual: upshift refused while the clutch is engaged",
                $"gear={model.Result.EngagedGear} rejected={model.RejectedShiftRequests}");
            ctx.Check(refused.TargetGear == 0 && refused.Phase == TransmissionPhase.Steady,
                "M1 manual: refused request starts no shift", $"target={refused.TargetGear} phase={refused.Phase}");

            // No automatic upshift: hold the engine well above the AMT upshift threshold.
            int gearBeforeAuto = model.Result.EngagedGear;
            int autoFrames = 0;
            for (int i = 0; i < 3 * 60; i++) {
                TransmissionStepResult result = model.Step(
                    MakeManualInput(step++, dir, 0.85f, 0f, 45f));
                if (result.TargetGear != 0 || result.EngagedGear != gearBeforeAuto) {
                    autoFrames++;
                }
            }
            ctx.Check(autoFrames == 0 && model.Result.EngagedGear == gearBeforeAuto,
                "M1 manual: no automatic upshift with the engine above the schedule threshold",
                $"gear={model.Result.EngagedGear} shiftFrames={autoFrames}");

            // Pedal down, then lever edge: the shift runs the full physical sequence.
            for (int i = 0; i < 30; i++) {
                model.Step(MakeManualInput(step++, dir, 0.4f, MathF.Min(1f, i / 12f), omega));
            }
            var recorderManual = new ShiftRecorder();
            bool shiftStarted = false;
            float window = 0f;
            float windowPeak = 0f;
            bool windowCapacity = true;
            bool leftShift = false;
            for (int i = 0; i < 4 * 60; i++) {
                bool up = i == 2;
                TransmissionStepResult result = model.Step(
                    MakeManualInput(step++, dir, 0.4f, 1f, omega, 0f, 0f, manualUp: up));
                recorderManual.Observe(result);
                shiftStarted |= IsShiftPhase(result.Phase);
                bool open = !result.PathConnected && result.DriveTorqueCapacityNm <= WindowCapacityLimitNm
                            && result.RegenTorqueCapacityNm <= WindowCapacityLimitNm;
                if (open) {
                    window += Dt;
                    windowPeak = MathF.Max(windowPeak, MathF.Abs(result.OutputTorqueNm));
                    windowCapacity &= result.DriveTorqueCapacityNm <= WindowCapacityLimitNm;
                }
                if (shiftStarted && !IsShiftPhase(result.Phase)) {
                    leftShift = true;
                }
                if (leftShift && result.EngagedGear == 2) {
                    break;
                }
            }
            ctx.Check(shiftStarted, "M1 manual: pedal down accepts the upshift request");
            ctx.Check(model.Result.EngagedGear == 2, "M1 manual: 1-2 upshift completed",
                $"gear={model.Result.EngagedGear}");
            ctx.Check(recorderManual.Orders.Count == 1
                      && recorderManual.Orders[0] == string.Join(">", ExpectedOrder),
                "M1 manual: shift walks Fill>TorqueReduction>ClutchOpen>Disengage>Synchronize>Engage>ClutchClose>TorqueRestore",
                $"orders=[{string.Join(" | ", recorderManual.Orders)}]");
            ctx.Check(window >= MinWindowSeconds && windowCapacity,
                "M1 manual: pedal-down shift has a real >=100 ms torque interrupt",
                $"window={window * 1000:0}ms peak={windowPeak:0}Nm");

            // 2 -> 3 and back 3 -> 2 with the pedal (one lever edge per settled shift).
            bool ManualShiftTo(int target, bool up) {
                // Release the drive first so the next lever edge arrives at a settled gearbox.
                for (int i = 0; i < 60; i++) {
                    model.Step(MakeManualInput(step++, dir, 0.4f, 1f, omega));
                }
                bool edgeSent = false;
                bool phaseSeen = false;
                for (int i = 0; i < 5 * 60; i++) {
                    bool edge = !edgeSent && i == 2;
                    edgeSent |= edge;
                    TransmissionStepResult result = model.Step(MakeManualInput(step++, dir, 0.4f, 1f, omega,
                        0f, 0f, manualUp: edge && up, manualDown: edge && !up));
                    phaseSeen |= IsShiftPhase(result.Phase);
                    if (phaseSeen && !IsShiftPhase(result.Phase) && result.EngagedGear == target) {
                        return true;
                    }
                }
                return false;
            }
            bool twoToThree = ManualShiftTo(3, true);
            ctx.Check(twoToThree, "M1 manual: 2-3 manual upshift completed",
                $"gear={model.Result.EngagedGear}");
            bool threeToTwo = ManualShiftTo(2, false);
            ctx.Check(threeToTwo, "M1 manual: 3-2 manual downshift completed",
                $"gear={model.Result.EngagedGear}");
            ctx.Check(model.Result.EngagedGear == 2 && MathF.Abs(model.Result.Ratio - 3.6f) < 0.5f,
                "M1 manual: 2nd range ratio is engaged", $"ratio={model.Result.Ratio:0.###}");
            manualRejected = model.RejectedShiftRequests;
            manualWindow = window;
            Console.WriteLine($"  [M1 manual] pedal gate: rejected={model.RejectedShiftRequests} " +
                              $"shiftWindow={window * 1000:0}ms windowPeak={windowPeak:0}Nm " +
                              $"orders=[{string.Join(" | ", recorderManual.Orders)}] gear={model.Result.EngagedGear}");

            // Partial engagement: the pedal in the bite band slips, heats and stays bounded.
            var bite = new AmtModel(ManualDefinition());
            long biteStep = 0;
            for (int i = 0; i < 180 && bite.Result.EngagedGear != 1; i++) {
                bite.Step(MakeManualInput(biteStep++, TransmissionDirection.Drive, 0f, 1f, 0f));
            }
            float biteTemp = bite.C1TemperatureC;
            float biteMaxSlip = 0f;
            float biteMaxTorque = 0f;
            bool biteFinite = true;
            for (int i = 0; i < 4 * 60; i++) {
                TransmissionStepResult result = bite.Step(
                    MakeManualInput(biteStep++, TransmissionDirection.Drive, 1f, 0.27f, 0f));
                biteFinite &= Finite(result);
                biteMaxSlip = MathF.Max(biteMaxSlip,
                    MathF.Abs(TransmissionMath.RadPerSecToRpm(bite.C1SlipRadPerSec)));
                biteMaxTorque = MathF.Max(biteMaxTorque, MathF.Abs(result.OutputTorqueNm));
            }
            ctx.Check(biteFinite, "M1 manual: partial engagement publishes finite telemetry");
            ctx.Check(biteMaxSlip is > 100f and < 4000f, "M1 manual: partial engagement slip stays bounded",
                $"maxSlip={biteMaxSlip:0}rpm");
            ctx.Check(bite.C1TemperatureC > biteTemp + 5f, "M1 manual: partial engagement heats the clutch",
                $"T={bite.C1TemperatureC:0.#}C start={biteTemp:0.#}C");
            ctx.Check(bite.C1EffectiveCapacityNm is > 100f and < 1700f,
                "M1 manual: bite pedal maps to a bounded capacity",
                $"cap={bite.C1EffectiveCapacityNm:0}Nm torque={biteMaxTorque:0}Nm");
            manualBiteSlip = biteMaxSlip;
            manualBiteTemperature = bite.C1TemperatureC;
            Console.WriteLine($"  [M1 manual] bite: slip={biteMaxSlip:0}rpm T={bite.C1TemperatureC:0.#}C " +
                              $"(start {biteTemp:0.#}C) cap={bite.C1EffectiveCapacityNm:0}Nm " +
                              $"torque={biteMaxTorque:0}Nm");

            // Reverse: selected with the pedal, then released for a negative output torque.
            var reverse = new AmtModel(ManualDefinition());
            long reverseStep = 0;
            for (int i = 0; i < 30; i++) {
                reverse.Step(MakeManualInput(reverseStep++, TransmissionDirection.Neutral, 0f, 1f, 0f));
            }
            bool reverseEngaged = false;
            for (int i = 0; i < 180 && !reverseEngaged; i++) {
                TransmissionStepResult result = reverse.Step(MakeManualInput(reverseStep++,
                    TransmissionDirection.Reverse, 0f, 1f, -10f));
                reverseEngaged = result.EngagedGear == -1;
            }
            ctx.Check(reverseEngaged, "M1 manual: reverse engages with the clutch depressed");
            float minTorque = 0f;
            float reverseRatio = 0f;
            bool reverseFinite = true;
            for (int i = 0; i < 2 * 60; i++) {
                float pedal = MathF.Max(0f, 1f - i / 40f);
                TransmissionStepResult result = reverse.Step(MakeManualInput(reverseStep++,
                    TransmissionDirection.Reverse, 0.5f, pedal, -10f));
                reverseFinite &= Finite(result);
                minTorque = MathF.Min(minTorque, result.OutputTorqueNm);
                reverseRatio = result.Ratio;
            }
            ctx.Check(reverseFinite, "M1 manual: reverse publishes finite telemetry");
            ctx.Check(minTorque < -200f, "M1 manual: reverse delivers negative output torque",
                $"minT={minTorque:0}Nm");
            ctx.Check(reverseRatio < -5f, "M1 manual: reverse ratio is negative", $"ratio={reverseRatio:0.###}");
            manualReverseTorque = minTorque;
            manualReverseRatio = reverseRatio;
            Console.WriteLine($"  [M1 manual] reverse: minT={minTorque:0}Nm ratio={reverseRatio:0.###} " +
                              $"gear={reverse.Result.EngagedGear}");
        }

        // --- 15 s manual driving with up/down shifts: energy ledger and finite telemetry -----------
        {
            var model = new AmtModel(ManualDefinition());
            long step = 0;
            float omega = 10f;
            bool finite = true;
            int shifts = 0;
            TransmissionPhase previousPhase = TransmissionPhase.Steady;
            for (int frame = 0; frame < 15 * 60; frame++) {
                omega = MathF.Min(10f + frame * 0.05f, 60f);
                float pedal = 0f;
                bool up = false;
                bool down = false;
                // Manually shift around every ~2.5 s: press the clutch for 0.4 s around the edge.
                int cycle = frame % 150;
                if (cycle < 24) {
                    pedal = 1f;
                    up = cycle == 3;
                    down = cycle == 3 && model.Result.EngagedGear >= 3;
                }
                TransmissionStepResult result = model.Step(MakeManualInput(step++,
                    TransmissionDirection.Drive, 0.7f, pedal, omega, 0f, -(150f + 4f * omega), up, down));
                finite &= Finite(result);
                if (IsShiftPhase(result.Phase) && !IsShiftPhase(previousPhase)) {
                    shifts++;
                }
                previousPhase = result.Phase;
            }
            TransmissionEnergyLedger ledger = model.Result.Energy;
            double input = Math.Abs(ledger.InputWorkJ);
            double residual = Math.Abs(ledger.ResidualJ);
            double limit = Math.Max(100d, input * 0.01d);
            ctx.Check(finite, "M1 manual: 15 s manual driving stays finite (no NaN/Inf)");
            ctx.Check(shifts >= 2, "M1 manual: manual driving completed several shifts", $"shifts={shifts}");
            ctx.Check(residual <= limit, "M1 manual: 15 s manual driving energy residual within budget",
                $"residual={residual:0.#}J input={input:0}J limit={limit:0.#}J");
            ctx.Check(model.Result.EngagedGear >= 1, "M1 manual: a range is engaged after the run",
                $"gear={model.Result.EngagedGear}");
            summary.Manual = $"gear={model.Result.EngagedGear} shifts={shifts} " +
                             $"residual={ledger.ResidualJ:0.#}J input={ledger.InputWorkJ / 1000:0.0}kJ " +
                             $"rejected={model.RejectedShiftRequests}";
            Console.WriteLine($"  [M1 manual] summary: pullAway(minRpm={pullAwayMinRpm:0}, " +
                              $"endSlip={pullAwayEndSlip:0}rpm, T={pullAwayTemperature:0.#}C) " +
                              $"pedalGate(rejected={manualRejected}, window={manualWindow * 1000:0}ms) " +
                              $"bite(slip={manualBiteSlip:0}rpm, T={manualBiteTemperature:0.#}C) " +
                              $"reverse(T={manualReverseTorque:0}Nm, ratio={manualReverseRatio:0.###}) " +
                              $"drive(gear={model.Result.EngagedGear}, shifts={shifts}, " +
                              $"residual={ledger.ResidualJ:0.#}J, input={ledger.InputWorkJ / 1000:0.0}kJ)");
        }
    }

    // ---- summary -------------------------------------------------------------------------------

    private static void PrintSummary(Summary summary) {
        Console.WriteLine($"  [M1] phases={summary.PhaseOrder}");
        Console.WriteLine($"  [M1] lockGate: {summary.LockGate}");
        Console.WriteLine($"  [M1] windows(up): {string.Join(", ", summary.UpWindows)}");
        Console.WriteLine($"  [M1] windows(down): {string.Join(", ", summary.DownWindows)}");
        Console.WriteLine($"  [M1] syncReaction: {summary.SyncReaction}");
        Console.WriteLine($"  [M1] launch: {summary.Launch}");
        Console.WriteLine($"  [M1] pid: {summary.Pid}");
        Console.WriteLine($"  [M1] thermal: {summary.Thermal}");
        Console.WriteLine($"  [M1] energy: {summary.Energy}");
        Console.WriteLine($"  [M1] reverse: {summary.Reverse}");
        Console.WriteLine($"  [M1] p2: {summary.P2}");
        Console.WriteLine($"  [M1 manual] {summary.Manual}");
    }
}
