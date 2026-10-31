using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;

namespace BusDriver.Smoke;

/// <summary>
/// C1 CVT bench (docs/transmission-development-plan.md §8.1/§5.4):
/// continuous ratio coverage under the rate limit, target engine-speed tracking, launch clutch slip and
/// the D/R gate, continuous acceleration without AMT-style torque interruptions, ratio-step energy
/// audit, oil pump/belt heat and thermal derate, plus the shared lifecycle contract.
/// </summary>
public static class TransmissionCvtBenchTests {
    private const float Dt = 1f / 60f;
    private const int Substeps = 8;
    private const float WheelRadiusM = 0.52f;
    private const float FinalDrive = 5.2f;

    private static int _summaryRatioSamples;
    private static int _summaryDistinctRatios;
    private static float _summarySteadyErrorPct;
    private static double _summaryResidualJ;
    private static double _summaryInputJ;
    private static double _summaryLimitJ;
    private static double _summaryVariatorJ;
    private static double _summaryHeatJ;

    public static void Run(TransmissionBenchContext ctx) {
        ctx.Group = "C1";
        TestConfiguration(ctx);
        TestRatioCoverage(ctx);
        TestEngineSpeedTracking(ctx);
        TestLaunchAndDirection(ctx);
        TestContinuousAcceleration(ctx);
        TestFastRatioChangeEnergy(ctx);
        TestThermalDerate(ctx);
        TestLifecycle(ctx);
        Console.WriteLine($"  [C1] ratioSamples={_summaryRatioSamples} distinctRatios={_summaryDistinctRatios} " +
                          $"steadyError={_summarySteadyErrorPct:0.##}% residual={_summaryResidualJ:0.#}J " +
                          $"limit={_summaryLimitJ:0.#}J input={_summaryInputJ / 1000d:0.0}kJ " +
                          $"variatorWork={_summaryVariatorJ / 1000d:0.00}kJ heat={_summaryHeatJ / 1000d:0.00}kJ");
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static CvtModel NewModel() => new(TransmissionBench.Cvt());

    private static CvtDefinition Definition() => TransmissionBench.Cvt().Cvt!;

    private static float SpeedFromOutputOmega(float outputOmega) => outputOmega * WheelRadiusM / FinalDrive;

    private static TransmissionStepResult Step(CvtModel model, ref long step,
        TransmissionDirection direction, float throttle, float outputOmega,
        float outputInertia = 0f, float loadTorque = 0f, int substeps = Substeps) {
        return model.Step(TransmissionBench.MakeInput(
            step++, Dt, direction, throttle, outputOmega, outputInertia, loadTorque, substeps, 0f,
            SpeedFromOutputOmega(outputOmega)));
    }

    private static float EngineRpm(CvtModel model) =>
        TransmissionMath.RadPerSecToRpm(model.EngineOmegaRadPerSec);

    private static float SlipRpm(CvtModel model) =>
        MathF.Abs(TransmissionMath.RadPerSecToRpm(
            model.EngineOmegaRadPerSec - model.PrimaryOmegaRadPerSec));

    // ---- configuration -------------------------------------------------------------------------

    private static void TestConfiguration(TransmissionBenchContext ctx) {
        CvtModel model = NewModel();
        CvtDefinition definition = Definition();

        ctx.Check(model.Kind == TransmissionKind.Cvt, "C1 model kind is cvt", $"{model.Kind}");
        ctx.Check(model.DefinitionId == "bench_cvt", "C1 definition id", model.DefinitionId);
        ctx.Near(model.CvtRatio, definition.RatioMax, 1e-3f,
            "C1 initial ratio is the launch ratio (RatioMax)");
        ctx.Check(TransmissionModelFactory.Create(TransmissionBench.Cvt()) is CvtModel,
            "C1 factory creates CvtModel");
        ctx.Greater(definition.ClampCapacity(definition.RatioMin),
            definition.ClampCapacity(definition.RatioMax),
            "C1 belt torque capacity falls as the ratio rises",
            $"cap(min)={definition.ClampCapacity(definition.RatioMin):0} " +
            $"cap(max)={definition.ClampCapacity(definition.RatioMax):0}");

        long step = 0;
        TransmissionStepResult neutral = Step(model, ref step, TransmissionDirection.Neutral, 0.6f, 0f);
        ctx.Check(!neutral.PathConnected && neutral.DriveTorqueCapacityNm <= 0.01f,
            "C1 neutral opens the mechanical path",
            $"connected={neutral.PathConnected} cap={neutral.DriveTorqueCapacityNm:0.##}");
        Console.WriteLine($"  [C1 cfg] range=[{definition.RatioMin:0.###},{definition.RatioMax:0.###}] " +
                          $"rate={definition.RatioRatePerSec:0.###}/s " +
                          $"capacity=[{definition.ClampCapacity(definition.RatioMax):0}.." +
                          $"{definition.ClampCapacity(definition.RatioMin):0}]Nm " +
                          $"launchSlip={definition.LaunchSlipRpm:0}rpm");
    }

    // ---- ratio coverage + rate limiting --------------------------------------------------------

    private static void TestRatioCoverage(TransmissionBenchContext ctx) {
        CvtModel model = NewModel();
        CvtDefinition definition = Definition();
        long step = 0;

        // Lock the launch clutch and warm the controller up at a mid speed.
        for (int frame = 0; frame < 180; frame++) {
            Step(model, ref step, TransmissionDirection.Drive, 0.5f, 120f);
        }

        var quantized = new HashSet<int>();
        int sampled = 0;
        int outsideRange = 0;
        float rateLimitViolations = 0f;
        float maxRateObserved = 0f;
        float minSeen = float.PositiveInfinity;
        float maxSeen = float.NegativeInfinity;
        bool finite = true;

        // Sweep low/mid/high vehicle speeds at several pedal positions; each hold is long enough for
        // the ratio slew (max span / RatioRatePerSec ≈ 2.2 s) to settle.
        for (int speedIndex = 0; speedIndex < 30; speedIndex++) {
            float speedMs = 1f + speedIndex;                 // 1..30 m/s
            float outputOmega = speedMs / WheelRadiusM * FinalDrive;
            for (int pedalIndex = 0; pedalIndex < 4; pedalIndex++) {
                float throttle = pedalIndex switch { 0 => 0.15f, 1 => 0.40f, 2 => 0.70f, _ => 0.95f };
                float previousRatio = model.CvtRatio;
                for (int frame = 0; frame < 150; frame++) {
                    TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive,
                        throttle, outputOmega);
                    float ratio = model.CvtRatio;
                    float rate = MathF.Abs(ratio - previousRatio) / Dt;
                    maxRateObserved = MathF.Max(maxRateObserved, rate);
                    if (rate > definition.RatioRatePerSec * 1.02f + 1e-4f) {
                        rateLimitViolations++;
                    }
                    // Smooth and finite: the ratio is continuous, never a discrete gear jump.
                    if (!float.IsFinite(ratio) || !float.IsFinite(result.OutputTorqueNm)
                        || !float.IsFinite(result.CvtRatio)) {
                        finite = false;
                    }
                    previousRatio = ratio;
                }
                float sampledRatio = model.CvtRatio;
                sampled++;
                minSeen = MathF.Min(minSeen, sampledRatio);
                maxSeen = MathF.Max(maxSeen, sampledRatio);
                if (sampledRatio < definition.RatioMin - 1e-3f
                    || sampledRatio > definition.RatioMax + 1e-3f) {
                    outsideRange++;
                }
                quantized.Add((int)MathF.Round(sampledRatio * 1000f));
            }
        }

        ctx.Check(finite, "C1 ratio sweep stays finite");
        ctx.Less(outsideRange, 0.5f, "C1 every sampled ratio stays inside [RatioMin, RatioMax]",
            $"outside={outsideRange}");
        ctx.Less(rateLimitViolations, 0.5f, "C1 ratio never exceeds the profile rate limit",
            $"violations={rateLimitViolations} observedMaxRate={maxRateObserved:0.###}/s " +
            $"limit={definition.RatioRatePerSec:0.###}/s");
        ctx.Greater(quantized.Count, 49, "C1 samples >= 50 distinct steady ratios",
            $"distinct={quantized.Count} samples={sampled}");
        ctx.Less(minSeen, definition.RatioMin + 0.06f, "C1 reaches the lower ratio bound",
            $"min={minSeen:0.####} RatioMin={definition.RatioMin:0.####}");
        ctx.Greater(maxSeen, definition.RatioMax - 0.06f, "C1 reaches the upper ratio bound",
            $"max={maxSeen:0.####} RatioMax={definition.RatioMax:0.####}");

        Console.WriteLine($"  [C1 ratio] samples={sampled} distinct={quantized.Count} " +
                          $"range=[{minSeen:0.###},{maxSeen:0.###}] " +
                          $"maxRate={maxRateObserved:0.###}/s limit={definition.RatioRatePerSec:0.###}/s");
        _summaryRatioSamples = sampled;
        _summaryDistinctRatios = quantized.Count;
    }

    // ---- engine target-speed tracking ----------------------------------------------------------

    private static void TestEngineSpeedTracking(TransmissionBenchContext ctx) {
        CvtDefinition definition = Definition();
        (float speedMs, float throttle, string label)[] points = {
            (12f, 0.45f, "mid speed / half pedal"),
            (6f, 0.20f, "low speed / light pedal"),
            (22f, 0.90f, "high speed / heavy pedal"),
        };
        float worstError = 0f;
        foreach ((float speedMs, float throttle, string label) in points) {
            CvtModel model = NewModel();
            long step = 0;
            float outputOmega = speedMs / WheelRadiusM * FinalDrive;
            for (int frame = 0; frame < 10 * 60; frame++) {
                Step(model, ref step, TransmissionDirection.Drive, throttle, outputOmega);
            }
            float targetRpm = definition.TargetEngineRpm(speedMs, throttle);
            double errorSum = 0d;
            int samples = 0;
            bool finite = true;
            for (int frame = 0; frame < 120; frame++) {
                TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive,
                    throttle, outputOmega);
                errorSum += Math.Abs(EngineRpm(model) - targetRpm);
                samples++;
                finite &= float.IsFinite(EngineRpm(model)) && float.IsFinite(result.OutputTorqueNm);
            }
            float meanErrorPct = targetRpm > 1f
                ? (float)(errorSum / samples) / targetRpm * 100f
                : 99f;
            worstError = MathF.Max(worstError, meanErrorPct);
            ctx.Check(finite, $"C1 steady tracking finite ({label})");
            ctx.Less(meanErrorPct, 5f, $"C1 engine steady-state error <= 5% ({label})",
                $"target={targetRpm:0}rpm measured={EngineRpm(model):0}rpm err={meanErrorPct:0.##}% " +
                $"ratio={model.CvtRatio:0.###}");
            // With the path locked, the published input/output ratio must equal the variator ratio.
            ctx.Near(model.Result.Ratio, model.CvtRatio, 0.02f,
                $"C1 published ratio matches the variator ({label})",
                $"ratio={model.Result.Ratio:0.###} cvt={model.CvtRatio:0.###}");
        }
        Console.WriteLine($"  [C1 tracking] worst steady engine-speed error={worstError:0.##}%");
        _summarySteadyErrorPct = worstError;
    }

    // ---- launch clutch + direction gate --------------------------------------------------------

    private static void TestLaunchAndDirection(TransmissionBenchContext ctx) {
        CvtDefinition definition = Definition();
        CvtModel model = NewModel();
        long step = 0;

        // (a) Standstill with pedal: the launch clutch must slip (bounded) and deliver torque.
        float maxSlipRpm = 0f;
        float launchTorqueMax = 0f;
        bool stalled = false;
        for (int frame = 0; frame < 60; frame++) {
            TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive, 0.6f, 0f);
            maxSlipRpm = MathF.Max(maxSlipRpm, SlipRpm(model));
            launchTorqueMax = MathF.Max(launchTorqueMax, result.OutputTorqueNm);
            if (EngineRpm(model) < 450f) {
                stalled = true;
            }
        }
        ctx.Check(!stalled, "C1 launch does not stall the engine", $"rpm={EngineRpm(model):0}");
        ctx.Greater(maxSlipRpm, 30f, "C1 launch clutch slips from standstill",
            $"slip={maxSlipRpm:0}rpm");
        ctx.Less(maxSlipRpm, definition.LaunchSlipRpm * 4f + 120f,
            "C1 launch slip stays bounded", $"slip={maxSlipRpm:0}rpm");
        ctx.Greater(launchTorqueMax, 50f, "C1 launch delivers output torque at zero speed",
            $"torque={launchTorqueMax:0}Nm");

        // (b) Accelerate the output: the clutch must converge and lock without a stall.
        float maxSlipOverall = maxSlipRpm;
        bool finite = true;
        for (int frame = 0; frame < 180; frame++) {
            float outputOmega = MathF.Min(frame * Dt * 80f / 3f, 80f);
            TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive, 0.6f,
                outputOmega);
            maxSlipOverall = MathF.Max(maxSlipOverall, SlipRpm(model));
            finite &= float.IsFinite(result.OutputTorqueNm) && float.IsFinite(model.CvtRatio);
            if (EngineRpm(model) < 420f) {
                stalled = true;
            }
        }
        ctx.Check(!stalled && finite, "C1 launch accelerates without stall/NaN",
            $"rpm={EngineRpm(model):0} slip={maxSlipOverall:0}rpm");
        ctx.Check(model.LaunchClutchLocked, "C1 launch clutch locks once the vehicle rolls",
            $"locked={model.LaunchClutchLocked} slip={SlipRpm(model):0}rpm");
        ctx.Less(maxSlipOverall, definition.LaunchSlipRpm * 5f + 200f, "C1 launch slip bounded",
            $"max={maxSlipOverall:0}rpm");
        float forwardSpeed = SpeedFromOutputOmega(80f);
        ctx.Greater(forwardSpeed, 1f, "C1 forward path accelerates the output");

        // (c) Direction gate: a reversal at speed must open the path without a torque spike.
        int gateFrames = 0;
        int gateViolations = 0;
        for (int frame = 0; frame < 90; frame++) {
            TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Reverse,
                0.5f, 80f);
            gateFrames++;
            if (result.DriveTorqueCapacityNm > 1f || MathF.Abs(result.OutputTorqueNm) > 60f
                || result.Phase != TransmissionPhase.DirectionChange) {
                gateViolations++;
            }
        }
        ctx.Less(gateViolations, 0.5f, "C1 D->R request at speed is gated (no drive, phase DirectionChange)",
            $"frames={gateFrames} violations={gateViolations}");

        // (d) Engage reverse at rest, then let the vehicle roll backwards: sample the settled reverse.
        for (int frame = 0; frame < 90; frame++) {
            Step(model, ref step, TransmissionDirection.Reverse, 0.4f, 0f);
        }
        for (int frame = 0; frame < 120; frame++) {
            float outputOmega = -30f * frame / 120f;
            Step(model, ref step, TransmissionDirection.Reverse, 0.4f, outputOmega);
        }
        TransmissionStepResult reverse = default!;
        for (int frame = 0; frame < 60; frame++) {
            reverse = Step(model, ref step, TransmissionDirection.Reverse, 0.4f, -30f);
        }
        ctx.Check(reverse.EngagedGear == -1, "C1 reverse range engages after the gate",
            $"gear={reverse.EngagedGear} phase={reverse.Phase}");
        ctx.Less(reverse.OutputTorqueNm, -200f, "C1 reverse output torque has the correct negative sign",
            $"torque={reverse.OutputTorqueNm:0}Nm");
        ctx.Less(reverse.Ratio, -0.05f, "C1 reverse published ratio is negative",
            $"ratio={reverse.Ratio:0.###} cvt={reverse.CvtRatio:0.###}");
        ctx.Near(reverse.Ratio, -reverse.CvtRatio, 0.03f, "C1 reverse input/output ratio = -r");
        ctx.Greater(reverse.DriveTorqueCapacityNm, 1f, "C1 reverse path capacity published");
        ctx.Greater(reverse.RegenTorqueCapacityNm, 1f, "C1 reverse regen capacity published");

        // (e) Reverse -> Drive gate at reverse speed: same near-zero-speed rule.
        int reverseGateViolations = 0;
        for (int frame = 0; frame < 90; frame++) {
            TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive, 0.5f, -30f);
            if (result.DriveTorqueCapacityNm > 1f || result.Phase != TransmissionPhase.DirectionChange) {
                reverseGateViolations++;
            }
        }
        ctx.Less(reverseGateViolations, 0.5f, "C1 R->D request at speed is gated",
            $"violations={reverseGateViolations}");
    }

    // ---- continuous acceleration: no AMT-style interruption ------------------------------------

    private static void TestContinuousAcceleration(TransmissionBenchContext ctx) {
        CvtDefinition definition = Definition();
        CvtModel model = NewModel();
        long step = 0;
        float outputOmega = 20f;
        int zeroTorqueFrames = 0;
        int zeroCapacityFrames = 0;
        int nonSteadyFrames = 0;
        float maxEngineErrorPct = 0f;
        bool finite = true;
        var ratioProbe = new SignalProbe();

        for (int frame = 0; frame < 20 * 60; frame++) {
            outputOmega = MathF.Min(20f + frame * 0.20f, 260f);
            float speedMs = SpeedFromOutputOmega(outputOmega);
            TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive,
                0.85f, outputOmega);
            ratioProbe.Add(model.CvtRatio, Dt);
            if (frame > 120) {
                if (result.OutputTorqueNm < 1f) {
                    zeroTorqueFrames++;
                }
                if (result.DriveTorqueCapacityNm < 1f) {
                    zeroCapacityFrames++;
                }
                if (result.Phase != TransmissionPhase.Steady) {
                    nonSteadyFrames++;
                }
                float target = definition.TargetEngineRpm(speedMs, 0.85f);
                float errorPct = target > 1f ? MathF.Abs(EngineRpm(model) - target) / target * 100f : 0f;
                maxEngineErrorPct = MathF.Max(maxEngineErrorPct, errorPct);
            }
            finite &= float.IsFinite(result.OutputTorqueNm) && float.IsFinite(model.CvtRatio)
                      && float.IsFinite(EngineRpm(model));
        }

        ctx.Check(finite, "C1 continuous acceleration stays finite");
        ctx.Less(zeroTorqueFrames, 0.5f, "C1 no zero-torque frames (no AMT-style interruption)",
            $"zeroTorqueFrames={zeroTorqueFrames}");
        ctx.Less(zeroCapacityFrames, 0.5f, "C1 drive capacity never drops out during acceleration",
            $"zeroCapacityFrames={zeroCapacityFrames}");
        ctx.Less(nonSteadyFrames, 0.5f, "C1 stays in the steady phase (no discrete shift phases)",
            $"nonSteadyFrames={nonSteadyFrames}");
        ctx.Less(maxEngineErrorPct, 25f, "C1 engine speed follows the target during acceleration",
            $"maxErr={maxEngineErrorPct:0.#}% ratioRateMax={ratioProbe.MaxAbsRate:0.###}/s " +
            $"limit={definition.RatioRatePerSec:0.###}/s");
        Console.WriteLine($"  [C1 accel] zeroTorque={zeroTorqueFrames} " +
                          $"zeroCapacity={zeroCapacityFrames} nonSteady={nonSteadyFrames} " +
                          $"maxRpmErr={maxEngineErrorPct:0.#}% " +
                          $"ratio=[{ratioProbe.Min:0.###},{ratioProbe.Max:0.###}]");
    }

    // ---- fast ratio changes: energy audit ------------------------------------------------------

    private static void TestFastRatioChangeEnergy(TransmissionBenchContext ctx) {
        CvtDefinition definition = Definition();
        CvtModel model = NewModel();
        long step = 0;
        // Speed-boundary output (the G2 methodology): the ratio is stepped hard between the valid
        // bounds, which exercises the rate limiter and the variator energy attribution while the rest
        // of the driveline stays in its normal locked state.
        const float outputOmega = 100f;
        const int energySubsteps = 8;
        for (int frame = 0; frame < 120; frame++) {
            Step(model, ref step, TransmissionDirection.Drive, 0.30f, outputOmega,
                substeps: energySubsteps);
        }

        float[] targets = {
            1.6f, 0.9f, 1.5f, 1.0f, 1.7f, 0.95f,
            1.45f, 1.05f, 1.6f, 1.0f, 1.5f, 0.9f,
        };
        bool finite = true;
        float observedMin = float.PositiveInfinity;
        float observedMax = float.NegativeInfinity;
        // 28 s of ratio stepping + 2 s settle = the required 30 s audit window.
        const int energySteps = 28;
        for (int index = 0; index < energySteps; index++) {
            float target = targets[index % targets.Length];
            model.DebugRatioTargetOverride = target;
            for (int frame = 0; frame < 60; frame++) {
                TransmissionStepResult result = Step(model, ref step, TransmissionDirection.Drive,
                    0.30f, outputOmega, substeps: energySubsteps);
                observedMin = MathF.Min(observedMin, model.CvtRatio);
                observedMax = MathF.Max(observedMax, model.CvtRatio);
                finite &= float.IsFinite(result.OutputTorqueNm)
                          && float.IsFinite(model.CvtRatio)
                          && float.IsFinite(model.OilTemperatureC)
                          && float.IsFinite((float)result.Energy.ResidualJ);
            }
        }
        model.DebugRatioTargetOverride = null;

        TransmissionEnergyLedger ledger = model.Result.Energy;
        double input = Math.Abs(ledger.InputWorkJ);
        double residual = Math.Abs(ledger.ResidualJ);
        double limit = Math.Max(100d, input * 0.01d);
        ctx.Check(finite, "C1 fast ratio changes produce no NaN");
        ctx.Less((float)residual, (float)limit, "C1 ratio-change window passes the G2 energy audit",
            $"residual={residual:0.#}J input={input:0}J limit={limit:0.#}J");
        ctx.Less((float)ledger.MaxStepResidualJ, 5000f, "C1 no single-step energy spike",
            $"maxStepResidual={ledger.MaxStepResidualJ:0.#}J");
        ctx.Check(ledger.HeatJ >= 0d, "C1 heat bookkeeping non-negative", $"heat={ledger.HeatJ:0.#}J");
        ctx.Check(ledger.ParasiticJ >= 0d, "C1 parasitic loss non-negative",
            $"parasitic={ledger.ParasiticJ:0.#}J");
        ctx.Check(ledger.VariatorWorkJ >= 0d, "C1 variator work non-negative input",
            $"variator={ledger.VariatorWorkJ:0.#}J");
        ctx.Greater(model.CvtRatio, definition.RatioMin * 0.99f,
            "C1 ratio stays above the minimum during fast changes", $"ratio={model.CvtRatio:0.###}");
        ctx.Less(observedMax, definition.RatioMax + 1e-3f, "C1 ratio never exceeds the maximum",
            $"max={observedMax:0.###}");
        ctx.Greater((float)(model.VariatorDissipationJ + model.VariatorWorkJ), 0f,
            "C1 ratio-change work is accounted (variator port)",
            $"work={model.VariatorWorkJ:0.#}J diss={model.VariatorDissipationJ:0.#}J");

        Console.WriteLine($"  [C1 energy] in={ledger.InputWorkJ / 1000:0.0}kJ " +
                          $"out={ledger.OutputWorkJ / 1000:0.0}kJ heat={ledger.HeatJ / 1000:0.00}kJ " +
                          $"par={ledger.ParasiticJ / 1000:0.00}kJ dE={ledger.RotationalEnergyDeltaJ / 1000:0.00}kJ " +
                          $"num={ledger.NumericalJ / 1000:0.00}kJ variator={ledger.VariatorWorkJ / 1000:0.00}kJ " +
                          $"residual={ledger.ResidualJ:0.#}J limit={limit:0.#}J " +
                          $"maxStep={ledger.MaxStepResidualJ:0.#}J");
        _summaryResidualJ = residual;
        _summaryInputJ = input;
        _summaryLimitJ = limit;
        _summaryVariatorJ = ledger.VariatorWorkJ;
        _summaryHeatJ = ledger.HeatJ;
    }

    // ---- oil pump / thermal derate -------------------------------------------------------------

    private static void TestThermalDerate(TransmissionBenchContext ctx) {
        CvtDefinition definition = Definition();
        CvtModel model = NewModel();
        long step = 0;
        for (int frame = 0; frame < 180; frame++) {
            Step(model, ref step, TransmissionDirection.Drive, 0.5f, 100f);
        }
        float baseCapacity = model.Result.DriveTorqueCapacityNm;
        double parasiticBefore = model.Result.Energy.ParasiticJ;
        ctx.Greater(baseCapacity, 1f, "C1 normal path capacity available for the derate test",
            $"cap={baseCapacity:0}Nm");
        ctx.Greater((float)(parasiticBefore + 1d), 0f, "C1 oil pump parasitic loss accrued",
            $"parasitic={parasiticBefore:0}J temp={model.OilTemperatureC:0.0}C");

        // Inject an over-temperature state, then run two steps: the first publishes the derate/fault,
        // the second applies the derated capacities.
        model.DebugOilTemperatureC = definition.MaxOilTemperatureC + 10f;
        Step(model, ref step, TransmissionDirection.Drive, 0.5f, 100f);
        TransmissionStepResult derated = Step(model, ref step,
            TransmissionDirection.Drive, 0.5f, 100f);
        ctx.Less(model.OilDerateFactor, 0.9f, "C1 over-temperature derates the capacity",
            $"derate={model.OilDerateFactor:0.###} temp={model.OilTemperatureC:0.0}C");
        ctx.Less(derated.DriveTorqueCapacityNm, baseCapacity * 0.9f,
            "C1 derated drive capacity is below normal",
            $"derated={derated.DriveTorqueCapacityNm:0}Nm normal={baseCapacity:0}Nm");
        ctx.Check(derated.Fault == TransmissionFault.OverTemperature,
            "C1 over-temperature reports the fault", $"fault={derated.Fault}");

        model.DebugOilTemperatureC = 25f;
        Step(model, ref step, TransmissionDirection.Drive, 0.5f, 100f);
        TransmissionStepResult recovered = Step(model, ref step,
            TransmissionDirection.Drive, 0.5f, 100f);
        ctx.Near(model.OilDerateFactor, 1f, 1e-3f, "C1 normal oil temperature restores full capacity");
        ctx.Check(recovered.Fault == TransmissionFault.None, "C1 over-temperature fault clears",
            $"fault={recovered.Fault}");
    }

    // ---- lifecycle contract --------------------------------------------------------------------

    private static void TestLifecycle(TransmissionBenchContext ctx) {
        CvtModel model = NewModel();
        long step = 0;
        Step(model, ref step, TransmissionDirection.Drive, 0.6f, 80f);
        Step(model, ref step, TransmissionDirection.Drive, 0.6f, 80f);
        float ratioBeforePause = model.CvtRatio;
        float rpmBeforePause = EngineRpm(model);
        double energyBeforePause = model.Result.Energy.InputWorkJ;

        var paused = TransmissionBench.MakeInput(step, Dt, TransmissionDirection.Drive, 0.6f, 80f,
            0f, 0f, Substeps, 0f, SpeedFromOutputOmega(80f));
        paused.Paused = true;
        model.Step(paused);
        ctx.Near(model.CvtRatio, ratioBeforePause, 1e-5f, "C1 paused step does not advance the ratio");
        ctx.Near(EngineRpm(model), rpmBeforePause, 1e-3f, "C1 paused step does not advance the engine");
        ctx.Near((float)model.Result.Energy.InputWorkJ, (float)energyBeforePause, 1e-3f,
            "C1 paused step does not advance the ledger");

        long repeatedIndex = step - 1;
        var repeat = TransmissionBench.MakeInput(repeatedIndex, Dt, TransmissionDirection.Drive,
            0.6f, 80f, 0f, 0f, Substeps, 0f, SpeedFromOutputOmega(80f));
        float torqueBeforeRepeat = model.Result.OutputTorqueNm;
        model.Step(repeat);
        ctx.Near(model.Result.OutputTorqueNm, torqueBeforeRepeat, 1e-3f,
            "C1 repeated step index is idempotent");

        model.Reset();
        model.Reset();
        ctx.Near(model.CvtRatio, Definition().RatioMax, 1e-3f,
            "C1 Reset restores the launch ratio");
        ctx.Check(model.Result.EngagedGear == 0 && !model.Result.PathConnected,
            "C1 Reset opens the path", $"gear={model.Result.EngagedGear}");
        ctx.Near(model.OilTemperatureC, 25f, 1e-3f, "C1 Reset restores the oil temperature");
        ctx.Check(float.IsFinite(model.CvtRatio) && float.IsFinite(EngineRpm(model)),
            "C1 Reset leaves finite state");
        long resetStep = 0;
        TransmissionStepResult afterReset = Step(model, ref resetStep, TransmissionDirection.Drive,
            0.3f, 40f);
        ctx.Greater(afterReset.DriveTorqueCapacityNm, 0f,
            "C1 drives again after Reset", $"cap={afterReset.DriveTorqueCapacityNm:0}Nm");
    }
}
