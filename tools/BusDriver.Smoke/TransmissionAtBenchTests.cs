using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;

namespace BusDriver.Smoke;

/// <summary>AT bench group A1/A2: topology ratios, power-on shifts, converter lock-up, fault detection.</summary>
public static class TransmissionAtBenchTests {
    private const float Dt = 1f / 60f;

    public static void Run(TransmissionBenchContext ctx) {
        ctx.Group = "A1/A2";
        TestDerivedRatios(ctx);
        TestUpshiftSequence(ctx);
        TestConverterLockup(ctx);
        TestFaultDetection(ctx);
    }

    private static void TestDerivedRatios(TransmissionBenchContext ctx) {
        var model = new PlanetaryAtModel(TransmissionBench.At4Speed()) { DebugDisableSchedule = true };
        var expected = new Dictionary<int, float> { [1] = 2.800f, [2] = 1.5455f, [3] = 1.000f, [4] = 0.6970f, [-1] = -2.300f };
        foreach ((int gear, float expectedRatio) in expected) {
            ctx.Near(model.DerivedGearRatios[gear], expectedRatio, 0.01f, $"AT derived ratio gear {gear}");
        }
        foreach ((int gear, float expectedRatio) in expected) {
            model.DebugForceGear(gear);
            float sign = gear < 0 ? -1f : 1f;
            float outputOmega = 40f * sign;
            long step = 0;
            for (int frame = 0; frame < 180; frame++) {
                var input = TransmissionBench.MakeInput(step++, Dt,
                    gear < 0 ? TransmissionDirection.Reverse : TransmissionDirection.Drive,
                    0.3f, outputOmega, 0f, 0f, 4, 0f,
                    TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f));
                model.Step(input);
            }
            float actual = model.TurbineOmegaRadPerSec / outputOmega;
            if (gear == 1) {
            }
            ctx.Near(actual, expectedRatio, MathF.Max(0.02f, MathF.Abs(expectedRatio) * 0.01f),
                $"AT locked ratio gear {gear}");
        }
    }

    private static void TestUpshiftSequence(TransmissionBenchContext ctx) {
        var model = new PlanetaryAtModel(TransmissionBench.At4Speed());
        long step = 0;
        float outputOmega = 20f;
        int lastGear = 0;
        bool inShift = false;
        int shiftFromGear = 0;
        var completed = new List<int>();
        var recentTorques = new List<float>();
        float baseline = 0f;
        float dipSeconds = 0f;
        float maxDipSeconds = 0f;
        float maxDipForOneTwo = 0f;
        float maxDipForTwoThree = 0f;
        var dipByShift = new Dictionary<int, float>();
        int faultCount = 0;
        TransmissionFault firstFault = TransmissionFault.None;
        float maxOutputTorque = 0f;
        float minOutputTorque = float.PositiveInfinity;

        for (int frame = 0; frame < 30 * 60; frame++) {
            outputOmega = MathF.Min(20f + frame * 0.14f, 260f);
            float speed = TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f);
            var input = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Drive,
                0.85f, outputOmega, 0f, 0f, 4, 0f, speed);
            TransmissionStepResult result = model.Step(input);
            maxOutputTorque = MathF.Max(maxOutputTorque, result.OutputTorqueNm);
            minOutputTorque = MathF.Min(minOutputTorque, result.OutputTorqueNm);
            if (result.Fault != TransmissionFault.None) {
                faultCount++;
                if (firstFault == TransmissionFault.None) {
                    firstFault = result.Fault;
                }
            }

            bool shifting = result.Phase is TransmissionPhase.Fill or TransmissionPhase.TorqueTransfer
                or TransmissionPhase.InertiaPhase or TransmissionPhase.LockVerify;
            if (shifting && !inShift) {
                inShift = true;
                shiftFromGear = lastGear;
                baseline = 0f;
                int count = 0;
                foreach (float torque in recentTorques) {
                    baseline += torque;
                    count++;
                }
                baseline = count > 0 ? baseline / count : 0f;
                dipSeconds = 0f;
                maxDipSeconds = 0f;
            } else if (!shifting && inShift) {
                inShift = false;
                if (shiftFromGear == 1) {
                    maxDipForOneTwo = MathF.Max(maxDipForOneTwo, maxDipSeconds);
                } else if (shiftFromGear == 2) {
                    maxDipForTwoThree = MathF.Max(maxDipForTwoThree, maxDipSeconds);
                }
                dipByShift[shiftFromGear] = maxDipSeconds;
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

        ctx.Check(completed.Count >= 3, "AT upshift completed 3 power-on shifts",
            $"completed=[{string.Join(",", completed)}] firstFault={firstFault}");
        ctx.Check(completed.Contains(2) && completed.Contains(3) && completed.Contains(4),
            "AT reached gears 2-3-4", $"completed=[{string.Join(",", completed)}]");
        ctx.Check(faultCount == 0, "AT no shift fault in normal power-on run", $"fault={firstFault}");
        ctx.Check(maxOutputTorque > 1000f, "AT output torque delivered", $"max={maxOutputTorque:0}");
        ctx.Less(maxDipForOneTwo, 0.050f, "A2 1-2 output torque dip <= 50 ms");
        ctx.Less(maxDipForTwoThree, 0.050f, "A2 2-3 output torque dip <= 50 ms");
        Console.WriteLine($"  [AT] gears={string.Join(">", completed)} " +
                          $"dip12={maxDipForOneTwo * 1000:0}ms dip23={maxDipForTwoThree * 1000:0}ms " +
                          $"dip34={(dipByShift.TryGetValue(3, out float d34) ? d34 * 1000 : -1):0}ms " +
                          $"torque=[{minOutputTorque:0},{maxOutputTorque:0}]Nm");
    }

    private static void TestConverterLockup(TransmissionBenchContext ctx) {
        var model = new PlanetaryAtModel(TransmissionBench.At4Speed()) { DebugDisableSchedule = true };
        model.DebugForceGear(4);
        long step = 0;
        float outputOmega = 120f;
        float speed = TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f);
        for (int frame = 0; frame < 5 * 60; frame++) {
            var input = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Drive,
                0.5f, outputOmega, 0f, 0f, 4, 0f, speed);
            model.Step(input);
        }
        ctx.Check(model.ConverterLockedNow, "AT TCC locks at 0.5 throttle / 62 km/h equivalent",
            $"frac={model.ConverterLockupFraction:0.###} tccSlip={model.TccSlipOmega:0.###} " +
            $"eng={TransmissionMath.RadPerSecToRpm(model.EngineOmegaRadPerSec):0}rpm " +
            $"turb={TransmissionMath.RadPerSecToRpm(model.TurbineOmegaRadPerSec):0}rpm");
        float lockedEngineRpm = TransmissionMath.RadPerSecToRpm(model.EngineOmegaRadPerSec);

        model.DebugForceGear(1);
        for (int frame = 0; frame < 3 * 60; frame++) {
            var input = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Drive,
                0f, 0f, 0f, 0f, 4, 0f, 0f);
            model.Step(input);
        }
        ctx.Check(!model.ConverterLockedNow, "AT TCC releases near standstill",
            $"engine={lockedEngineRpm:0}rpm");
        float engineRpm = TransmissionMath.RadPerSecToRpm(model.EngineOmegaRadPerSec);
        ctx.Check(engineRpm is > 450f and < 800f, "AT engine returns to idle after stop", $"rpm={engineRpm:0}");
    }

    private static void TestFaultDetection(TransmissionBenchContext ctx) {
        // Flare: oncoming element capacity too low to pull the input speed down during the upshift.
        {
            var model = new PlanetaryAtModel(TransmissionBench.At4Speed()) {
                DebugOncomingScale = 0.35f,
                DebugOffgoingScale = 0f,
            };
            long step = 0;
            float outputOmega = 20f;
            TransmissionFault fault = TransmissionFault.None;
            bool injected = false;
            for (int frame = 0; frame < 20 * 60; frame++) {
                outputOmega = MathF.Min(20f + frame * 0.20f, 120f);
                var input = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Drive, 0.9f,
                    outputOmega, 0f, 0f, 4, 0f, TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f));
                TransmissionStepResult result = model.Step(input);
                if (!injected && result.Phase != TransmissionPhase.Steady
                    && result.Phase != TransmissionPhase.Neutral && result.TargetGear > 0) {
                    injected = true;
                }
                if (result.Fault != TransmissionFault.None) {
                    if (fault == TransmissionFault.None) fault = result.Fault;
                }
            }
            ctx.Check(injected, "AT flare injection reached a shift");
            ctx.Check(fault is TransmissionFault.Flare or TransmissionFault.LockTimeout,
                "AT detects injected flare (early hand-over)", $"fault={fault}");
        }

        // Tie-up: hold the offgoing element engaged while the oncoming element is applied.
        {
            var model = new PlanetaryAtModel(TransmissionBench.At4Speed());
            long step = 0;
            float outputOmega = 20f;
            TransmissionFault fault = TransmissionFault.None;
            bool injected = false;
            for (int frame = 0; frame < 20 * 60; frame++) {
                outputOmega = MathF.Min(20f + frame * 0.20f, 120f);
                var input = TransmissionBench.MakeInput(step++, Dt, TransmissionDirection.Drive, 0.9f,
                    outputOmega, 0f, 0f, 4, 0f, TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f));
                // Start the injection on the first shift only, after the fill phase began.
                TransmissionStepResult result = model.Step(input);
                if (!injected && result.Phase is TransmissionPhase.Fill or TransmissionPhase.TorqueTransfer
                    && result.TargetGear == 2) {
                    model.DebugHoldOffgoing = true;
                    injected = true;
                }
                if (result.Fault != TransmissionFault.None) {
                    if (fault == TransmissionFault.None) fault = result.Fault;
                }
            }
            ctx.Check(injected, "AT tie-up injection reached the 1-2 shift");
            ctx.Check(fault is TransmissionFault.TieUp or TransmissionFault.Flare or TransmissionFault.LockTimeout,
                "AT detects injected tie-up (late hand-over)", $"fault={fault}");
        }
    }
}
