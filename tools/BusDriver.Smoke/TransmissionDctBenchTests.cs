using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;

namespace BusDriver.Smoke;

/// <summary>
/// D1 bench group for the physical dual-clutch transmission (docs/transmission-development-plan.md
/// §8.1 D1, §5.3): independent odd/even shafts and K1/K2 states, real synchroniser preselection and
/// timing, hand-over gating on measured readiness, adjacent power-on upshift continuity, same-shaft
/// 2→4 decoupling with the single-dog invariant, wrong-preselection/kickdown re-synchronisation,
/// direction/neutral gating and a 30 s energy/numerical stability run.
/// </summary>
public static class TransmissionDctBenchTests {
    private const float Dt = 1f / 60f;
    private const float FinalDrive = 4.6f;

    public static void Run(TransmissionBenchContext ctx) {
        ctx.Group = "D1";
        float preselectSeconds = TestIndependentShafts(ctx);
        float resyncSeconds = TestPreselectTiming(ctx);
        TestNotReadyBlocksHandover(ctx);
        TestAdjacentUpshiftDip(ctx);
        TestSameShaftJump(ctx);
        TestWrongPreselectKickdown(ctx);
        TestDirectionAndNeutral(ctx);
        TestOverSpeedAndCreep(ctx);
        TestThirtySecondStability(ctx);
        Console.WriteLine($"  [D1] shafts=odd/even independent; preselect={preselectSeconds * 1000:0}ms; " +
                          $"resync={resyncSeconds * 1000:0}ms; same-shaft 2->4 decoupled; " +
                          $"adjacent upshift dip <=50ms; 30s stable");
    }

    // ---------------------------------------------------------------------------------------
    // Dual shaft / dual clutch independent state + preselection of the idle shaft.
    // ---------------------------------------------------------------------------------------

    private static float TestIndependentShafts(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        model.DebugForceGear(1);
        const float outputOmega = 25f;
        long step = 0;
        for (int frame = 0; frame < 180; frame++) {
            model.Step(Drive(step++, outputOmega, 0.5f));
        }

        ctx.Check(model.OddDogGear == 1, "D1 odd shaft carries gear 1", $"dog={model.OddDogGear}");
        ctx.Check(model.K1CapacityNm > 1000f, "D1 K1 closed and carrying capacity",
            $"K1={model.K1CapacityNm:0}");
        ctx.Check(model.K2CapacityNm <= 1f, "D1 K2 stays open while the odd shaft drives",
            $"K2={model.K2CapacityNm:0}");
        ctx.Near(model.OddShaftOmegaRadPerSec, 6.0f * outputOmega, 1.5f,
            "D1 odd shaft speed matches gear 1 ratio");
        ctx.Less(MathF.Abs(model.K1SlipRadPerSec), 5f, "D1 K1 is locked in steady drive",
            $"slip={model.K1SlipRadPerSec:0.###}");
        ctx.Check(model.PreselectReady && model.PreselectedGear == 2,
            "D1 idle even shaft preselects gear 2 and becomes ready",
            $"preselected={model.PreselectedGear} ready={model.PreselectReady}");
        ctx.Near(model.EvenShaftOmegaRadPerSec, 3.6f * outputOmega, 2f,
            "D1 preselected even shaft is synchronised to the gear 2 ratio");
        ctx.Less(MathF.Abs(model.PreselectSlipRadPerSec), TransmissionMath.RpmToRadPerSec(30f),
            "D1 preselection slip is inside the lock window",
            $"slip={model.PreselectSlipRadPerSec:0.###}");
        ctx.Check(model.EvenDogEngagedCount == 1 && model.OddDogEngagedCount == 1,
            "D1 one dog per shaft is engaged (odd 1, even 2)");
        ctx.Check(model.K1TemperatureC >= model.K2TemperatureC,
            "D1 clutch thermal states are independent",
            $"K1={model.K1TemperatureC:0.0}C K2={model.K2TemperatureC:0.0}C");
        ctx.Greater(model.Result.OutputTorqueNm, 500f, "D1 gear 1 delivers output torque",
            $"outT={model.Result.OutputTorqueNm:0}");

        bool oddPublished = false;
        bool evenPublished = false;
        foreach (TransmissionShaftState shaft in model.Result.Shafts) {
            if (shaft.Name == "odd_input") {
                oddPublished = true;
            }
            if (shaft.Name == "even_input") {
                evenPublished = true;
            }
        }
        ctx.Check(oddPublished && evenPublished, "D1 Result.Shafts publishes odd_input and even_input");

        // Reverse shaft mapping from the definition (ReverseShaft = 2 in the bench profile).
        model.DebugForceGear(-1);
        float reverseOutput = -20f;
        for (int frame = 0; frame < 90; frame++) {
            var input = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Reverse,
                0.3f, reverseOutput, 0f, 0f, 8, 0f,
                TransmissionBench.OutputOmegaToSpeed(reverseOutput, FinalDrive));
            model.Step(input);
        }
        ctx.Check(model.EvenDogGear == -1 && model.OddDogGear == 0,
            "D1 reverse range is engaged on the configured even shaft",
            $"odd={model.OddDogGear} even={model.EvenDogGear}");
        ctx.Near(model.Result.Ratio, -5.5f, 0.1f, "D1 reverse ratio is negative and correct",
            $"ratio={model.Result.Ratio:0.###}");
        return model.LastPreselectSeconds;
    }

    // ---------------------------------------------------------------------------------------
    // Preselection is a real measured synchronisation, not a timer.
    // ---------------------------------------------------------------------------------------

    private static float TestPreselectTiming(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        model.DebugForceGear(1);
        model.DebugPreselectGear(2);
        const float outputOmega = 25f;
        bool ready = false;
        float readySeconds = -1f;
        long step = 0;
        for (int frame = 0; frame < 300; frame++) {
            model.Step(Drive(step++, outputOmega, 0.5f));
            if (!ready && model.PreselectReady) {
                ready = true;
                readySeconds = (frame + 1) * Dt;
            }
        }

        ctx.Check(ready, "D1 preselection reaches PreselectedReady");
        ctx.Greater(readySeconds, 0.02f,
            "D1 preselection takes real synchronisation time", $"t={readySeconds * 1000:0}ms");
        ctx.Check(readySeconds < 2.0f, "D1 preselection completes in a bounded time",
            $"t={readySeconds * 1000:0}ms");
        ctx.Greater(model.LastPreselectSeconds, 0.02f,
            "D1 measured preselection duration is reported",
            $"last={model.LastPreselectSeconds * 1000:0}ms");
        ctx.Check(model.PreselectReady && model.PreselectedGear == 2,
            "D1 preselected gear is reported by the result",
            $"preselected={model.PreselectedGear}");
        return readySeconds;
    }

    // ---------------------------------------------------------------------------------------
    // Low synchroniser capacity: never ready => no hand-over is allowed.
    // ---------------------------------------------------------------------------------------

    private static void TestNotReadyBlocksHandover(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        model.DebugForceGear(1);
        model.DebugSynchroCapacityScale = 0.02f;
        const float outputOmega = 25f;
        long step = 0;
        for (int frame = 0; frame < 20; frame++) {
            model.Step(Drive(step++, outputOmega, 0.5f));
        }
        model.DebugRequestShift(2);

        bool handoverStarted = false;
        bool engagedChanged = false;
        for (int frame = 0; frame < 90; frame++) {
            TransmissionStepResult result = model.Step(Drive(step++, outputOmega, 0.5f));
            if (result.Phase is TransmissionPhase.TorqueReduction or TransmissionPhase.Handover
                or TransmissionPhase.ClutchOpen or TransmissionPhase.Disengage
                or TransmissionPhase.Synchronize or TransmissionPhase.Engage
                or TransmissionPhase.ClutchClose) {
                handoverStarted = true;
            }
            if (result.EngagedGear != 1) {
                engagedChanged = true;
            }
        }

        ctx.Check(!handoverStarted, "D1 not-ready preselection blocks the hand-over");
        ctx.Check(!engagedChanged && model.Result.EngagedGear == 1,
            "D1 old gear stays engaged while the oncoming shaft is not ready",
            $"gear={model.Result.EngagedGear}");
        ctx.Check(!model.PreselectReady && model.PreselectReady == false,
            "D1 low synchroniser capacity leaves PreselectedReady false");
        ctx.Check(model.Result.TargetGear == 2 && model.PreselectedGear == 2,
            "D1 target and preselected gear are reported",
            $"target={model.Result.TargetGear} preselected={model.PreselectedGear}");
        ctx.Greater(model.Result.DriveTorqueCapacityNm, 100f,
            "D1 old path still carries torque while waiting", $"cap={model.Result.DriveTorqueCapacityNm:0}");

        // Restoring synchroniser capacity lets the physical sync complete and the hand-over run.
        model.DebugSynchroCapacityScale = 1f;
        bool completed = false;
        for (int frame = 0; frame < 600; frame++) {
            TransmissionStepResult result = model.Step(Drive(step++, outputOmega, 0.5f));
            if (result.EngagedGear == 2) {
                completed = true;
                break;
            }
        }
        ctx.Check(completed, "D1 releasing the synchroniser allows the shift to complete",
            $"gear={model.Result.EngagedGear} phase={model.Result.Phase}");
    }

    // ---------------------------------------------------------------------------------------
    // Adjacent cross-shaft power-on upshifts: A2 continuity gate.
    // ---------------------------------------------------------------------------------------

    private static void TestAdjacentUpshiftDip(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        long step = 0;
        float outputOmega = 20f;
        int lastGear = 0;
        bool inShift = false;
        int shiftFromGear = 0;
        float baseline = 0f;
        float dipSeconds = 0f;
        float maxDipSeconds = 0f;
        var completed = new List<int>();
        var recentTorques = new List<float>();
        int faultCount = 0;
        TransmissionFault firstFault = TransmissionFault.None;
        float maxOutputTorque = 0f;
        float minOutputTorque = float.PositiveInfinity;

        for (int frame = 0; frame < 30 * 60; frame++) {
            outputOmega = MathF.Min(20f + frame * 0.14f, 260f);
            TransmissionStepResult result = model.Step(Drive(step++, outputOmega, 0.85f));
            maxOutputTorque = MathF.Max(maxOutputTorque, result.OutputTorqueNm);
            minOutputTorque = MathF.Min(minOutputTorque, result.OutputTorqueNm);
            if (result.Fault != TransmissionFault.None) {
                faultCount++;
                if (firstFault == TransmissionFault.None) {
                    firstFault = result.Fault;
                }
            }

            bool shifting = IsShiftPhase(result.Phase);
            if (shifting && !inShift) {
                inShift = true;
                shiftFromGear = lastGear;
                baseline = recentTorques.Count > 0 ? Average(recentTorques) : 0f;
                dipSeconds = 0f;
            } else if (!shifting && inShift) {
                inShift = false;
                if (shiftFromGear > 0) {
                    maxDipSeconds = MathF.Max(maxDipSeconds, dipSeconds);
                }
            }

            if (inShift && baseline > 100f && result.OutputTorqueNm < baseline * 0.10f) {
                dipSeconds += Dt;
                maxDipSeconds = MathF.Max(maxDipSeconds, dipSeconds);
            } else if (inShift) {
                dipSeconds = 0f;
            }

            if (!shifting) {
                recentTorques.Add(result.OutputTorqueNm);
                if (recentTorques.Count > 8) {
                    recentTorques.RemoveAt(0);
                }
            }

            if (result.EngagedGear != lastGear) {
                if (result.EngagedGear > 0) {
                    completed.Add(result.EngagedGear);
                }
                lastGear = result.EngagedGear;
                recentTorques.Clear();
            }
        }

        ctx.Check(completed.Count >= 2, "D1 adjacent upshifts completed",
            $"completed=[{string.Join(",", completed)}] fault={firstFault}");
        ctx.Check(completed.Contains(2) && completed.Contains(3),
            "D1 reached at least gears 2 and 3", $"completed=[{string.Join(",", completed)}]");
        ctx.Check(faultCount == 0, "D1 no shift fault in the normal power-on run", $"fault={firstFault}");
        ctx.Greater(maxOutputTorque, 1000f, "D1 upshift run delivers output torque",
            $"max={maxOutputTorque:0}");
        ctx.Less(maxDipSeconds, 0.050f, "D1 adjacent upshift torque dip <= 50 ms",
            $"dip={maxDipSeconds * 1000:0}ms baseline={baseline:0}");
        Console.WriteLine($"  [D1 handover] gears={string.Join(">", completed)} " +
                          $"dip={maxDipSeconds * 1000:0}ms torque=[{minOutputTorque:0},{maxOutputTorque:0}]Nm");
    }

    // ---------------------------------------------------------------------------------------
    // Same-shaft 2->4: real decoupling, one dog at a time, torque interruption allowed.
    // ---------------------------------------------------------------------------------------

    private static void TestSameShaftJump(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        model.DebugForceGear(2);
        const float outputOmega = 30f;
        long step = 0;
        for (int frame = 0; frame < 60; frame++) {
            model.Step(Drive(step++, outputOmega, 0.5f));
        }

        model.DebugRequestShift(4);
        bool sawOpen = false;
        bool sawDisengage = false;
        bool sawSync = false;
        bool sawEngage = false;
        bool sawDecoupled = false;
        int maxSameShaftDogs = 0;
        bool completed = false;
        float maxOutputTorque = 0f;

        for (int frame = 0; frame < 420; frame++) {
            TransmissionStepResult result = model.Step(Drive(step++, outputOmega, 0.5f));
            maxSameShaftDogs = Math.Max(maxSameShaftDogs,
                Math.Max(model.OddDogEngagedCount, model.EvenDogEngagedCount));
            maxOutputTorque = MathF.Max(maxOutputTorque, MathF.Abs(result.OutputTorqueNm));
            switch (result.Phase) {
                case TransmissionPhase.ClutchOpen:
                    sawOpen = true;
                    break;
                case TransmissionPhase.Disengage:
                    sawDisengage = true;
                    break;
                case TransmissionPhase.Synchronize:
                    sawSync = true;
                    break;
                case TransmissionPhase.Engage:
                    sawEngage = true;
                    break;
            }
            if (!sawDecoupled &&
                (result.Phase is TransmissionPhase.Synchronize or TransmissionPhase.Disengage) &&
                model.EvenDogEngagedCount == 0 && model.K2CapacityNm <= 5f) {
                sawDecoupled = true;
            }
            if (result.EngagedGear == 4 && result.Phase == TransmissionPhase.Steady) {
                completed = true;
                break;
            }
        }

        ctx.Check(sawOpen, "D1 same-shaft 2->4 opens the shaft clutch");
        ctx.Check(sawDisengage, "D1 same-shaft 2->4 disengages the old dog");
        ctx.Check(sawDecoupled, "D1 same-shaft 2->4 actually decouples before re-synchronising",
            $"sync={sawSync} K2={model.K2CapacityNm:0}");
        ctx.Check(sawSync, "D1 same-shaft 2->4 re-synchronises the target gear");
        ctx.Check(sawEngage, "D1 same-shaft 2->4 engages the new dog after synchronisation");
        ctx.Less((float)maxSameShaftDogs, 2f, "D1 never has two dogs engaged on the same shaft",
            $"maxDogs={maxSameShaftDogs}");
        ctx.Check(completed, "D1 same-shaft 2->4 completes",
            $"gear={model.Result.EngagedGear} phase={model.Result.Phase}");
        ctx.Check(model.EvenDogGear == 4 && model.OddDogGear == 0,
            "D1 only gear 4 is engaged after the same-shaft jump",
            $"odd={model.OddDogGear} even={model.EvenDogGear}");
        ctx.Greater(maxOutputTorque, 100f, "D1 same-shaft jump still delivers sporadic output torque",
            $"max={maxOutputTorque:0}");
    }

    // ---------------------------------------------------------------------------------------
    // Wrong preselection + kickdown: cancel, re-synchronise, ready time is really delayed.
    // ---------------------------------------------------------------------------------------

    private static void TestWrongPreselectKickdown(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        model.DebugForceGear(2);
        model.DebugPreselectGear(3);
        const float outputOmega = 30f;
        long step = 0;
        bool ready3 = false;
        for (int frame = 0; frame < 240; frame++) {
            model.Step(Drive(step++, outputOmega, 0.5f));
            if (model.PreselectReady && model.PreselectedGear == 3) {
                ready3 = true;
                break;
            }
        }
        ctx.Check(ready3, "D1 wrong preselection ready (gear 3 while driving in 2)");

        model.DebugPreselectGear(0);
        model.DebugRequestShift(1);
        bool canceled = false;
        bool handoverBeforeReady = false;
        float resyncSeconds = -1f;
        bool completed = false;
        for (int frame = 0; frame < 420; frame++) {
            TransmissionStepResult result = model.Step(Drive(step++, outputOmega, 0.5f));
            if (!canceled && !model.PreselectReady) {
                canceled = true;
            }
            if (canceled && !model.PreselectReady &&
                result.Phase is TransmissionPhase.TorqueReduction or TransmissionPhase.Handover) {
                handoverBeforeReady = true;
            }
            if (canceled && resyncSeconds < 0f && model.PreselectReady &&
                model.PreselectedGear == 1) {
                resyncSeconds = (frame + 1) * Dt;
            }
            if (result.EngagedGear == 1 && result.Phase == TransmissionPhase.Steady) {
                completed = true;
                break;
            }
        }

        ctx.Check(canceled, "D1 kickdown cancels the wrong preselection");
        ctx.Check(resyncSeconds > 0.02f,
            "D1 kickdown re-synchronisation takes real time", $"resync={resyncSeconds:0.###}s");
        ctx.Check(!handoverBeforeReady, "D1 hand-over never starts before the target is ready");
        ctx.Check(completed, "D1 kickdown completes gear 1 after the re-synchronisation",
            $"gear={model.Result.EngagedGear} phase={model.Result.Phase}");
        ctx.Check(model.Result.Fault == TransmissionFault.None, "D1 kickdown has no shift fault",
            $"{model.Result.Fault}");
        Console.WriteLine($"  [D1 kickdown] canceled=true resync={resyncSeconds * 1000:0}ms " +
                          $"state gear={model.Result.EngagedGear} phase={model.Result.Phase}");
    }

    // ---------------------------------------------------------------------------------------
    // Direction gate and neutral open the physical path.
    // ---------------------------------------------------------------------------------------

    private static void TestDirectionAndNeutral(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        model.DebugForceGear(1);
        long step = 0;
        const float outputOmega = 20f;
        for (int frame = 0; frame < 30; frame++) {
            model.Step(Drive(step++, outputOmega, 0.5f));
        }

        var reverseInput = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Reverse,
            0.3f, outputOmega, 0f, 0f, 8, 0f,
            TransmissionBench.OutputOmegaToSpeed(outputOmega, FinalDrive));
        TransmissionStepResult direction = model.Step(reverseInput);
        ctx.Check(direction.Phase == TransmissionPhase.DirectionChange,
            "D1 direction change while rolling opens the path",
            $"phase={direction.Phase}");
        ctx.Check(direction.EngagedGear == 0 && direction.DriveTorqueCapacityNm < 1f,
            "D1 direction change delivers no drive torque",
            $"gear={direction.EngagedGear} cap={direction.DriveTorqueCapacityNm:0}");

        // Neutral keeps both clutches open and the path disconnected.
        var neutralInput = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Neutral,
            0.4f, 0f, 0f, 0f, 8, 0f, 0f);
        TransmissionStepResult neutral = model.Step(neutralInput);
        ctx.Check(neutral.Phase == TransmissionPhase.Neutral && neutral.EngagedGear == 0,
            "D1 neutral disconnects the path",
            $"phase={neutral.Phase} gear={neutral.EngagedGear}");
        ctx.Less(MathF.Abs(neutral.OutputTorqueNm), 5f, "D1 neutral output torque ~0",
            $"T={neutral.OutputTorqueNm:0.#}");
    }

    // ---------------------------------------------------------------------------------------
    // Over-speed downshift rejection and low-speed creep through the same physical model.
    // ---------------------------------------------------------------------------------------

    private static void TestOverSpeedAndCreep(TransmissionBenchContext ctx) {
        // Forced gear 2 at a high output speed: gear 1 would spin the engine beyond its limit.
        DctModel model = NewModel();
        model.DebugForceGear(2);
        model.DebugDisableSchedule = true;
        long step = 0;
        const float highOutputOmega = 60f;
        for (int frame = 0; frame < 30; frame++) {
            model.Step(Drive(step++, highOutputOmega, 0.3f));
        }
        float engineRpmBefore = model.Result.EngineRpm;
        model.DebugRequestShift(1);
        bool shiftStarted = false;
        for (int frame = 0; frame < 30; frame++) {
            TransmissionStepResult result = model.Step(Drive(step++, highOutputOmega, 0.3f));
            if (result.Phase is TransmissionPhase.TorqueReduction or TransmissionPhase.Handover
                or TransmissionPhase.ClutchOpen or TransmissionPhase.Disengage
                or TransmissionPhase.Synchronize) {
                shiftStarted = true;
            }
        }
        ctx.Check(!shiftStarted && model.Result.EngagedGear == 2,
            "D1 over-speed downshift request is rejected",
            $"gear={model.Result.EngagedGear} rpm={engineRpmBefore:0}");
        ctx.Less(engineRpmBefore, 2300f, "D1 engine stays below the over-speed limit in gear 2",
            $"rpm={engineRpmBefore:0}");

        // Low-speed creep: launch from standstill with the output inertia (vehicle) mode.
        DctModel creepModel = NewModel();
        long creepStep = 0;
        float reflectedInertia = TransmissionBench.ReflectedVehicleInertia(13500f, 0.52f, FinalDrive);
        float outputOmega = 0f;
        float maxOutputOmega = 0f;
        bool finite = true;
        for (int frame = 0; frame < 5 * 60; frame++) {
            var input = TransmissionBench.MakeInput(creepStep++, Dt, TransmissionDirection.Drive,
                0.2f, outputOmega, reflectedInertia, 0f, 8, 0f,
                TransmissionBench.OutputOmegaToSpeed(outputOmega, FinalDrive));
            TransmissionStepResult result = creepModel.Step(input);
            outputOmega = creepModel.OutputShaftOmegaRadPerSec;
            maxOutputOmega = MathF.Max(maxOutputOmega, outputOmega);
            if (!float.IsFinite(outputOmega) || !float.IsFinite(result.OutputTorqueNm)) {
                finite = false;
            }
        }
        ctx.Check(finite, "D1 creep run stays finite");
        ctx.Greater(maxOutputOmega, 1f, "D1 low-speed creep moves the output through the launch clutch",
            $"omega={maxOutputOmega:0.###}rad/s");
        ctx.Less(creepModel.Result.EngineRpm, 2300f, "D1 creep keeps the engine below its limit",
            $"rpm={creepModel.Result.EngineRpm:0}");
    }



    private static void TestThirtySecondStability(TransmissionBenchContext ctx) {
        DctModel model = NewModel();
        long step = 0;
        bool finite = true;
        string firstNonFinite = "";
        float outputOmega = 20f;
        float maxAbsRatio = 0f;
        float maxAbsTorque = 0f;

        for (int frame = 0; frame < 30 * 60; frame++) {
            outputOmega = MathF.Min(20f + frame * 0.08f, 220f);
            float throttle = 0.35f + 0.35f * (0.5f + 0.5f * MathF.Sin(frame * 0.02f));
            TransmissionStepResult result = model.Step(Drive(step++, outputOmega, throttle));
            if (!finite) {
                continue;
            }
            float[] values = {
                result.OutputTorqueNm, result.Ratio, model.EngineOmegaRadPerSec,
                model.OddShaftOmegaRadPerSec, model.EvenShaftOmegaRadPerSec,
                model.OutputShaftOmegaRadPerSec, model.K1CapacityNm, model.K2CapacityNm,
                model.K1TemperatureC, model.K2TemperatureC,
            };
            for (int i = 0; i < values.Length; i++) {
                if (!float.IsFinite(values[i])) {
                    finite = false;
                    firstNonFinite = $"frame={frame} index={i} value={values[i]}";
                    break;
                }
            }
            maxAbsRatio = MathF.Max(maxAbsRatio, MathF.Abs(result.Ratio));
            maxAbsTorque = MathF.Max(maxAbsTorque, MathF.Abs(result.OutputTorqueNm));
        }

        ctx.Check(finite, "D1 30 s run stays finite (no NaN/Inf)", firstNonFinite);
        ctx.Less(maxAbsRatio, 12f, "D1 30 s run keeps a sane input/output ratio",
            $"maxRatio={maxAbsRatio:0.##}");
        ctx.Greater(maxAbsTorque, 100f, "D1 30 s run delivers torque", $"maxT={maxAbsTorque:0}");

        TransmissionEnergyLedger ledger = model.Result.Energy;
        double inputWork = Math.Abs(ledger.InputWorkJ);
        double residual = Math.Abs(ledger.ResidualJ);
        double limit = Math.Max(100d, inputWork * 0.01d);
        ctx.Check(residual <= limit, "D1 30 s energy residual within budget",
            $"residual={residual:0.#}J input={inputWork:0}J limit={limit:0.#}J");
        Console.WriteLine($"  [D1 energy] input={ledger.InputWorkJ / 1000:0.0}kJ " +
                          $"out={ledger.OutputWorkJ / 1000:0.0}kJ heat={ledger.HeatJ / 1000:0.0}kJ " +
                          $"par={ledger.ParasiticJ / 1000:0.00}kJ num={ledger.NumericalJ / 1000:0.00}kJ " +
                          $"dErot={ledger.RotationalEnergyDeltaJ / 1000:0.0}kJ res={ledger.ResidualJ:0.#}J");

        // Pause must not advance any integrator.
        long lastExecuted = step - 1;
        float oddBefore = model.OddShaftOmegaRadPerSec;
        float evenBefore = model.EvenShaftOmegaRadPerSec;
        var pausedInput = Drive(step++, 100f, 0.5f);
        pausedInput.Paused = true;
        model.Step(pausedInput);
        ctx.Near(model.OddShaftOmegaRadPerSec, oddBefore, 1e-6f, "D1 paused step freezes the odd shaft");
        ctx.Near(model.EvenShaftOmegaRadPerSec, evenBefore, 1e-6f, "D1 paused step freezes the even shaft");

        // Repeated step index is idempotent and does not double-book energy.
        double workBefore = model.Result.Energy.InputWorkJ;
        float omegaBefore = model.OddShaftOmegaRadPerSec;
        var repeatInput = Drive(lastExecuted, 100f, 0.6f);
        model.Step(repeatInput);
        ctx.Near(model.OddShaftOmegaRadPerSec, omegaBefore, 1e-6f,
            "D1 repeated step index does not advance the model");
        ctx.Near((float)model.Result.Energy.InputWorkJ, (float)workBefore, 1e-3f,
            "D1 repeated step index does not double-book energy");

        // Reset is repeatable and leaves a working model.
        model.Reset();
        model.Reset();
        TransmissionStepResult afterReset = model.Step(Drive(step++, 10f, 0.2f));
        ctx.Check(afterReset.StepIndex == step - 1 && float.IsFinite(afterReset.OutputTorqueNm),
            "D1 Reset is repeatable and the model still runs",
            $"step={afterReset.StepIndex} outT={afterReset.OutputTorqueNm:0.#}");
    }

    // ---------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------

    private static DctModel NewModel() => new(TransmissionBench.Dct6Speed());

    private static TransmissionStepInput Drive(long step, float outputOmega, float throttle,
                                               int substeps = 8) {
        return TransmissionBench.MakeInput(step, Dt, TransmissionDirection.Drive, throttle,
            outputOmega, 0f, 0f, substeps, 0f,
            TransmissionBench.OutputOmegaToSpeed(outputOmega, FinalDrive));
    }

    private static bool IsShiftPhase(TransmissionPhase phase) => phase is
        TransmissionPhase.TorqueReduction or TransmissionPhase.Handover
        or TransmissionPhase.ClutchOpen or TransmissionPhase.Disengage
        or TransmissionPhase.Synchronize or TransmissionPhase.Engage
        or TransmissionPhase.ClutchClose or TransmissionPhase.TorqueRestore;

    private static float Average(List<float> values) {
        float sum = 0f;
        foreach (float value in values) {
            sum += value;
        }
        return values.Count > 0 ? sum / values.Count : 0f;
    }
}
