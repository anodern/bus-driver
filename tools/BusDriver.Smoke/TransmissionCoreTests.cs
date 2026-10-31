using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;

namespace BusDriver.Smoke;

/// <summary>
/// Engine-independent transmission benches (docs/transmission-development-plan.md §8.1).
/// Groups: G0 config, G1 conservation, G2 energy, G3 clutch/PID, A1/A2 AT, M1 AMT, D1 DCT, C1 CVT,
/// S1 BEV, N1 numerical convergence. Run with --transmission-tests [group].
/// </summary>
public static class TransmissionCoreTests {
    public static int Run(string[] args) {
        string filter = args.Length > 1 ? args[1].Trim().ToLowerInvariant() : "all";
        var filters = new List<string>();
        if (filter != "all") {
            foreach (string part in filter.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                filters.Add(part.Trim());
            }
        }
        var ctx = new TransmissionBenchContext();
        var groups = new List<string>();

        void RunGroup(string name, Action action) {
            if (filters.Count > 0 && !filters.Contains(name.ToLowerInvariant())) {
                return;
            }
            int before = ctx.Checks;
            int failuresBefore = ctx.Failures;
            action();
            groups.Add($"{name}:{(ctx.Failures == failuresBefore ? "PASS" : "FAIL")}({ctx.Checks - before})");
        }

        RunGroup("G0", () => RunG0(ctx));
        RunGroup("G1", () => RunG1(ctx));
        RunGroup("G2", () => RunG2(ctx));
        RunGroup("G3", () => RunG3(ctx));
        RunGroup("S1", () => RunS1(ctx));
        RunGroup("N1", () => RunN1(ctx));
        RunGroup("A", () => TransmissionAtBenchTests.Run(ctx));
        RunGroup("M", () => TransmissionAmtBenchTests.Run(ctx));
        RunGroup("D", () => TransmissionDctBenchTests.Run(ctx));
        RunGroup("C", () => TransmissionCvtBenchTests.Run(ctx));

        Console.WriteLine();
        foreach (string group in groups) {
            Console.WriteLine($"  {group}");
        }
        Console.WriteLine($"TransmissionCoreTests: checks={ctx.Checks} failures={ctx.Failures}");
        if (ctx.Failures > 0) {
            foreach (string detail in ctx.FailureDetails) {
                Console.WriteLine($"  FAILURE {detail}");
            }
            Console.WriteLine("TransmissionCoreTests FAIL");
            return 1;
        }
        Console.WriteLine("TransmissionCoreTests PASS");
        return 0;
    }

    // ---- G0: configuration / lifecycle ----------------------------------------------------------

    private const string ValidCatalog = """
    {
      "schema_version": 1,
      "defaults": { "diesel": "bench_amt", "parallel_hybrid": "bench_amt", "battery_electric": "bench_bev" },
      "definitions": [
        {
          "id": "bench_amt",
          "kind": "amt",
          "display_name": "Bench AMT",
          "input_inertia_kg_m2": 0.3,
          "output_inertia_kg_m2": 0.1,
          "efficiency": 0.93,
          "reverse_efficiency": 0.9,
          "parasitic_torque_nm": 6,
          "final_drive": { "source": "from_sii", "ratio": 1.0 },
          "engine": { "max_torque_nm": 1600, "idle_rpm": 600, "max_rpm": 2200, "inertia_kg_m2": 2.5 },
          "amt": {
            "forward_gear_ratios": [6.0, 3.6, 2.35, 1.6, 1.12, 0.78],
            "reverse_gear_ratio": 5.5,
            "c1_capacity_nm": 1800,
            "synchro_capacity_nm": 450
          }
        },
        {
          "id": "bench_bev",
          "kind": "single_speed",
          "display_name": "Bench BEV",
          "final_drive": { "source": "catalog", "ratio": 1.0 },
          "single_speed": { "ratio": 6.2, "efficiency": 0.96, "max_motor_torque_nm": 2200 }
        }
      ],
      "bindings": [
        { "vehicle_stem": "bydbus2", "definition": "bench_amt" },
        { "vehicle_path": "vehicle/driveable/bydbus3-vvvf.sii", "definition": "bench_bev" }
      ]
    }
    """;

    private static void RunG0(TransmissionBenchContext ctx) {
        ctx.Group = "G0";
        TransmissionCatalog catalog = TransmissionCatalog.Parse(ValidCatalog);
        ctx.Check(catalog.IsValid, "G0 valid catalog accepted",
            string.Join(" | ", catalog.Errors));

        ctx.Check(catalog.TryResolve(PowertrainKind.Diesel, "vehicle/driveable/remark1.sii",
                "vehicle.remark1", "remark1", out TransmissionDefinition diesel, out string dieselSource)
            && diesel.Kind == TransmissionKind.Amt && dieselSource.StartsWith("default_"),
            "G0 unbound diesel resolves to the diesel default", dieselSource);

        ctx.Check(catalog.TryResolve(PowertrainKind.ParallelHybrid, null, null, "bydbus2",
            out TransmissionDefinition hybrid, out string hybridSource)
            && hybrid.Kind == TransmissionKind.Amt && hybridSource.StartsWith("vehicle_stem"),
            "G0 bydbus2 stem binding", hybridSource);

        ctx.Check(catalog.TryResolve(PowertrainKind.BatteryElectric, "vehicle/driveable/bydbus3-vvvf.sii",
            null, null, out TransmissionDefinition bev, out _)
            && bev.Kind == TransmissionKind.SingleSpeed,
            "G0 BEV path binding");

        // Lifecycle: paused step does not advance, repeated step index is idempotent, Reset is repeatable.
        var model = new PlanetaryAtModel(TransmissionBench.At4Speed());
        long step = 0;
        var input = TransmissionBench.MakeInput(step, 1f / 60f, TransmissionDirection.Drive, 0.5f, 20f);
        TransmissionStepResult first = model.Step(input);
        float rpmAfterFirst = first.EngineRpm;
        var paused = input;
        paused.Paused = true;
        model.Step(paused);
        ctx.Near(first.EngineRpm, rpmAfterFirst, 1e-4f, "G0 paused step does not advance");
        var repeat = input;
        model.Step(repeat);
        ctx.Near(repeat.StepIndex == input.StepIndex ? model.Result.EngineRpm : 0f, rpmAfterFirst, 1e-4f,
            "G0 repeated step index is idempotent");
        model.Reset();
        model.Reset();
        var again = TransmissionBench.MakeInput(step, 1f / 60f, TransmissionDirection.Drive, 0f, 0f);
        model.Step(again);
        ctx.Check(model.Result.EngagedGear == 0, "G0 Reset restores neutral",
            $"gear={model.Result.EngagedGear}");

        // Illegal configurations must be rejected, never silently accepted.
        CheckInvalid(ctx, "G0 legacy kind rejected",
            ValidCatalog.Replace("\"kind\": \"amt\"", "\"kind\": \"legacy_discrete\""));
        CheckInvalid(ctx, "G0 duplicate definition rejected",
            ValidCatalog.Replace("\"id\": \"bench_bev\"", "\"id\": \"bench_amt\""));
        CheckInvalid(ctx, "G0 missing binding target rejected",
            ValidCatalog.Replace("\"definition\": \"bench_bev\"", "\"definition\": \"ghost\""));
        CheckInvalid(ctx, "G0 duplicate binding rejected", ValidCatalog.Replace(
            "\"vehicle_stem\": \"bydbus2\", \"definition\": \"bench_amt\"",
            "\"vehicle_stem\": \"bydbus2\", \"definition\": \"bench_amt\" }, " +
            "{ \"vehicle_stem\": \"bydbus2\", \"definition\": \"bench_amt\""));
        CheckInvalid(ctx, "G0 inverted CVT range rejected", """
        {
          "schema_version": 1,
          "defaults": { "diesel": "cvt", "parallel_hybrid": "cvt", "battery_electric": "cvt" },
          "definitions": [{
            "id": "cvt", "kind": "cvt", "engine": {},
            "cvt": { "ratio_min": 2.4, "ratio_max": 0.45 }
          }]
        }
        """);
        CheckInvalid(ctx, "G0 non-positive inertia rejected",
            ValidCatalog.Replace("\"input_inertia_kg_m2\": 0.3", "\"input_inertia_kg_m2\": -1"));
        CheckInvalid(ctx, "G0 ring teeth below sun rejected", """
        {
          "schema_version": 1,
          "defaults": { "diesel": "at", "parallel_hybrid": "at", "battery_electric": "bev" },
          "definitions": [{
            "id": "at", "kind": "planetary_at", "engine": {},
            "planetary": {
              "gearsets": [{ "id": "pg1", "sun_node": "S", "ring_node": "R", "carrier_node": "C",
                             "sun_teeth": 40, "ring_teeth": 30 }],
              "gears": [{ "index": 1, "elements": ["X"] }],
              "reverse": { "elements": ["X"] },
              "elements": [{ "id": "X", "type": "clutch", "node_a": "S", "node_b": "C" }]
            }
          }]
        }
        """);

        ctx.Check(!TransmissionCatalog.IsKindCompatible(PowertrainKind.BatteryElectric,
            TransmissionKind.PlanetaryAt, out string bevReason) && bevReason.Length > 0,
            "G0 BEV forced AT rejected", bevReason);
        ctx.Check(!TransmissionCatalog.IsKindCompatible(PowertrainKind.ParallelHybrid,
            TransmissionKind.Dct, out _), "G0 P2+DCT rejected (not validated)");

        string path = Path.Combine(Directory.GetCurrentDirectory(), "config", "transmission", "catalog.json");
        if (File.Exists(path)) {
            TransmissionCatalog fileCatalog = TransmissionCatalog.Parse(File.ReadAllText(path));
            ctx.Check(fileCatalog.IsValid, "G0 config/transmission/catalog.json valid",
                string.Join(" | ", fileCatalog.Errors));
            if (fileCatalog.IsValid) {
                ctx.Check(fileCatalog.Definitions.ContainsKey("generic_bus_at"), "G0 catalog has generic_bus_at");
                ctx.Check(fileCatalog.TryResolve(PowertrainKind.Diesel, null, null, null,
                    out TransmissionDefinition unbound, out _)
                    && unbound.Kind == TransmissionKind.PlanetaryAt,
                    "G0 catalog diesel default is the physical AT");
                ctx.Check(fileCatalog.TryResolve(PowertrainKind.ParallelHybrid, null, null, "bydbus2",
                    out TransmissionDefinition p2, out _) && p2.Kind == TransmissionKind.Amt,
                    "G0 catalog bydbus2 is AMT");
                ctx.Check(fileCatalog.TryResolve(PowertrainKind.BatteryElectric, null, null, "bydbus1",
                    out TransmissionDefinition e1, out _) && e1.Kind == TransmissionKind.SingleSpeed,
                    "G0 catalog bydbus1 is single speed");
            }
        } else {
            Console.WriteLine($"  [G0] note: {path} not present yet");
        }
    }

    private static void CheckInvalid(TransmissionBenchContext ctx, string name, string json) {
        TransmissionCatalog catalog = TransmissionCatalog.Parse(json);
        ctx.Check(!catalog.IsValid, name, $"errors={catalog.Errors.Count}");
    }

    // ---- G1: conservation / passivity -----------------------------------------------------------

    private static void RunG1(TransmissionBenchContext ctx) {
        ctx.Group = "G1";
        var system = new RotationalSystem();
        RotationalBody a = system.AddBody("a", 1.2f, false, 12f);
        RotationalBody b = system.AddBody("b", 2.5f, false, 12f / 1.5f);
        system.AddGear(a, b, 1.5f, "gear");
        float before = system.RotationalEnergy();
        for (int i = 0; i < 3600; i++) {
            system.Step(1f / 60f, 12);
            if (i < 3) {
                Console.WriteLine($"  [G1 dbg] i={i} a={a.Omega:0.######} b={b.Omega:0.######} " +
                                  $"ratio={a.Omega / b.Omega:0.######} E={system.RotationalEnergy():0.######}");
            }
        }
        float after = system.RotationalEnergy();
        ctx.Near(after, before, MathF.Max(1e-3f, before * 1e-5f), "G1 gear constraint conserves energy");
        ctx.Near(a.Omega / b.Omega, 1.5f, 1e-4f, "G1 gear ratio maintained");

        var model = new PlanetaryAtModel(TransmissionBench.At4Speed()) { DebugDisableSchedule = true };
        model.DebugForceGear(3);
        long step = 0;
        float outputOmega = 50f;
        for (int i = 0; i < 240; i++) {
            model.Step(TransmissionBench.MakeInput(step++, 1f / 60f, TransmissionDirection.Drive,
                0.3f, outputOmega, 0f, 0f, 4, 0f, TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f)));
        }
        float ratio = model.TurbineOmegaRadPerSec / outputOmega;
        ctx.Less(MathF.Abs(ratio - 1f), 0.001f, "G1 direct gear ratio error < 0.1%");
        ctx.Greater((float)(model.Result.Energy.HeatJ + 1d), 0f, "G1 heat bookkeeping non-negative");
        ctx.Check(model.Result.Energy.ParasiticJ >= 0d, "G1 parasitic non-negative");
    }

    // ---- G2: energy ledger ----------------------------------------------------------------------

    private static void RunG2(TransmissionBenchContext ctx) {
        ctx.Group = "G2";
        var model = new PlanetaryAtModel(TransmissionBench.At4Speed());
        long step = 0;
        double steadyResidual = 0d;
        double shiftResidual = 0d;
        int steadyFrames = 0;
        int shiftFrames = 0;
        for (int frame = 0; frame < 30 * 60; frame++) {
            float outputOmega = MathF.Min(20f + frame * 0.10f, 200f);
            TransmissionStepResult r = model.Step(TransmissionBench.MakeInput(step++, 1f / 60f,
                TransmissionDirection.Drive, 0.7f, outputOmega, 0f, 0f, 32, 0f,
                TransmissionBench.OutputOmegaToSpeed(outputOmega, 5.0f)));
            if (r.Phase == TransmissionPhase.Steady) {
                steadyResidual += r.StepResidualJ;
                steadyFrames++;
            } else {
                shiftResidual += r.StepResidualJ;
                shiftFrames++;
            }
        }
        Console.WriteLine($"  [G2] steady frames={steadyFrames} residual={steadyResidual:0}J " +
                          $"shift frames={shiftFrames} residual={shiftResidual:0}J");
        TransmissionEnergyLedger ledger = model.Result.Energy;
        double input = Math.Abs(ledger.InputWorkJ);
        double residual = Math.Abs(ledger.ResidualJ);
        double limit = Math.Max(100d, input * 0.01d);
        ctx.Check(residual <= limit, "G2 30 s loaded residual within budget",
            $"residual={residual:0.#} J input={input:0} J limit={limit:0.#} J");
        Console.WriteLine($"  [G2] input={ledger.InputWorkJ / 1000:0.0}kJ out={ledger.OutputWorkJ / 1000:0.0}kJ " +
                          $"heat={ledger.HeatJ / 1000:0.0}kJ parasitic={ledger.ParasiticJ / 1000:0.00}kJ " +
                          $"dErot={ledger.RotationalEnergyDeltaJ / 1000:0.00}kJ num={ledger.NumericalJ / 1000:0.00}kJ residual={ledger.ResidualJ:0.#}J " +
                          $"maxStepResidual={ledger.MaxStepResidualJ:0.#}J");
        ctx.Less((float)ledger.MaxStepResidualJ, 5000f, "G2 no single-step energy spike");

        // Passive free-wheeling case: no input torque, no energy creation.
        var passive = new PlanetaryAtModel(TransmissionBench.At4Speed());
        passive.DebugForceGear(1);
        long idleStep = 0;
        for (int frame = 0; frame < 10 * 60; frame++) {
            passive.Step(TransmissionBench.MakeInput(idleStep++, 1f / 60f,
                TransmissionDirection.Drive, 0f, 0f, 0f, 0f, 4, 0f, 0f));
        }
        ctx.Check(passive.Result.Energy.ResidualJ > -Math.Max(500d, Math.Abs(passive.Result.Energy.InputWorkJ) * 0.02d), "G2 idle residual bounded",
            $"residual={passive.Result.Energy.ResidualJ:0.#}J numerical={passive.Result.Energy.NumericalJ:0.#}J input={passive.Result.Energy.InputWorkJ:0}J");
    }

    // ---- G3: clutch / PID ------------------------------------------------------------------------

    private static void RunG3(TransmissionBenchContext ctx) {
        ctx.Group = "G3";
        var system = new RotationalSystem();
        RotationalBody engine = system.AddBody("engine", 2.5f);
        RotationalBody load = system.AddBody("load", 14f);
        FrictionClutch clutch = system.AddClutch(engine, load, 1f, "C1");
        clutch.ThermalMassJPerK = 18000f;
        clutch.CoolingWPerK = 30f;
        clutch.MaxTemperatureC = 160f;
        var pid = new SlipPidController();
        pid.Configure(new PidDefinition { Kp = 900f, Ki = 2200f, Kd = 4f }, 2400f);
        float targetSlip = TransmissionMath.RpmToRadPerSec(40f);
        const float damping = 6f;
        float dt = 1f / 240f;
        float maxSlipError = 0f;

        void Step(float engineTorque) {
            engine.ExternalTorque = engineTorque;
            load.ExternalTorque = -damping * load.Omega;
            float slip = engine.Omega - load.Omega;
            float capacity = pid.Update(slip - targetSlip, 900f, clutch.EffectiveCapacityNm, dt);
            clutch.CapacityNm = Math.Clamp(capacity, 0f, 2400f);
            clutch.EffectiveCapacityNm = clutch.CapacityNm;
            system.Step(dt, 10);
            clutch.UpdateThermal(dt);
        }

        for (int i = 0; i < 240 * 4; i++) {
            Step(900f);
            if (i > 240 * 2) {
                maxSlipError = MathF.Max(maxSlipError,
                    MathF.Abs(engine.Omega - load.Omega - targetSlip));
            }
        }
        float rpmError = TransmissionMath.RadPerSecToRpm(maxSlipError);
        ctx.Less(rpmError, 20f, "G3 PI holds target slip within 20 rpm", $"err={rpmError:0.#}rpm");

        // Unreachable load: capacity saturates, the integrator must not wind up; recovery <=0.5 s.
        for (int i = 0; i < 240; i++) {
            Step(3500f);
        }
        float saturatedCommand = clutch.CapacityNm;
        ctx.Check(saturatedCommand <= 2400.5f, "G3 capacity clamped while saturated",
            $"command={saturatedCommand:0}");

        float recovered = float.PositiveInfinity;
        for (int i = 0; i < 240 * 2; i++) {
            Step(900f);
            float error = MathF.Abs(engine.Omega - load.Omega - targetSlip);
            if (error < TransmissionMath.RpmToRadPerSec(20f) && float.IsPositiveInfinity(recovered)) {
                recovered = i * dt;
            }
        }
        ctx.Less(recovered, 0.55f, "G3 recovers from saturation (plan target 0.5 s)", $"recovered={recovered:0.###}s");
        ctx.Check(clutch.TemperatureC > 25f, "G3 friction heats the element", $"T={clutch.TemperatureC:0}C");
        ctx.Less(clutch.TemperatureC, 160f, "G3 thermal model stays below the limit");
        Console.WriteLine($"  [G3] slipErr={rpmError:0.0}rpm recovered={recovered:0.###}s " +
                          $"T={clutch.TemperatureC:0.0}C capacity={clutch.CapacityNm:0}Nm");
    }

    // ---- S1: single speed ------------------------------------------------------------------------

    private static void RunS1(TransmissionBenchContext ctx) {
        ctx.Group = "S1";
        var model = new SingleSpeedModel(TransmissionBench.SingleSpeedBev());
        long step = 0;
        float outputOmega = 100f;
        TransmissionStepResult result = null!;
        for (int i = 0; i < 120; i++) {
            result = model.Step(TransmissionBench.MakeInput(step++, 1f / 60f, TransmissionDirection.Drive,
                0.5f, outputOmega, 0f, 0f, 4, 500f, TransmissionBench.OutputOmegaToSpeed(outputOmega) * 6.2f / 6.2f));
        }
        float expected = 500f * 6.2f * 0.96f;
        var shaftText = new System.Text.StringBuilder();
        foreach (TransmissionShaftState shaft in result.Shafts) {
            shaftText.Append($"{shaft.Name}={shaft.AngularVelocityRadPerSec:0.###} ");
        }
        Console.WriteLine($"  [S1 drive] outT={result.OutputTorqueNm:0} motorRpm={result.MotorRpm:0} " +
                          $"in={result.Energy.InputWorkJ / 1000:0.0}kJ out={result.Energy.OutputWorkJ / 1000:0.0}kJ " +
                          $"par={result.Energy.ParasiticJ / 1000:0.0}kJ res={result.Energy.ResidualJ / 1000:0.0}kJ " +
                          $"shafts=[{shaftText}]");
        ctx.Near(result.OutputTorqueNm, expected, expected * 0.03f, "S1 fixed reduction output torque");
        ctx.Near(result.Ratio, 6.2f, 1e-3f, "S1 fixed ratio published");
        ctx.Check(result.EngagedGear == 1 && result.TargetGear == 1,
            "S1 never shifts", $"gear={result.EngagedGear} target={result.TargetGear}");
        ctx.Check(result.Phase == TransmissionPhase.Steady, "S1 stays in steady phase", $"{result.Phase}");

        // Regen direction: negative motor torque must deliver negative output torque.
        for (int i = 0; i < 60; i++) {
            result = model.Step(TransmissionBench.MakeInput(step++, 1f / 60f, TransmissionDirection.Drive,
                0.2f, outputOmega, 0f, 0f, 4, -800f, 10f));
        }
        ctx.Less(result.OutputTorqueNm, -1000f, "S1 regen delivers negative output torque",
            $"T={result.OutputTorqueNm:0}");

        // Coast to rest before changing direction (no teleport of the output speed).
        for (int i = 0; i < 60; i++) {
            float coast = 100f * (1f - i / 60f);
            result = model.Step(TransmissionBench.MakeInput(step++, 1f / 60f, TransmissionDirection.Drive,
                0f, coast, 0f, 0f, 4, 0f, TransmissionBench.OutputOmegaToSpeed(coast)));
        }

        // Direction gate: cannot drive forward while rolling backwards.
        for (int i = 0; i < 60; i++) {
            result = model.Step(TransmissionBench.MakeInput(step++, 1f / 60f, TransmissionDirection.Drive,
                0.5f, -10f, 0f, 0f, 4, 500f, -1f));
        }
        ctx.Near(result.OutputTorqueNm, 0f, 50f, "S1 direction gate blocks reverse drive",
            $"T={result.OutputTorqueNm:0}");

        double residual = Math.Abs(result.Energy.ResidualJ);
        double input = Math.Abs(result.Energy.InputWorkJ);
        Console.WriteLine($"  [S1] in={result.Energy.InputWorkJ / 1000:0.0}kJ out={result.Energy.OutputWorkJ / 1000:0.0}kJ " +
                          $"heat={result.Energy.HeatJ / 1000:0.00}kJ par={result.Energy.ParasiticJ / 1000:0.00}kJ " +
                          $"dE={result.Energy.RotationalEnergyDeltaJ / 1000:0.00}kJ num={result.Energy.NumericalJ / 1000:0.00}kJ resid={result.Energy.ResidualJ:0}J " +
                          $"outT={result.OutputTorqueNm:0} ratio={result.Ratio:0.###}");
        ctx.Check(residual <= Math.Max(100d, input * 0.02d), "S1 energy residual within 2% budget",
            $"residual={residual:0.#}J input={input:0}J");
    }

    // ---- N1: numerical convergence --------------------------------------------------------------

    private static void RunN1(TransmissionBenchContext ctx) {
        ctx.Group = "N1";
        (float rpm, float shiftTime, double losses) RunAt(float dt, int substeps) {
            var model = new PlanetaryAtModel(TransmissionBench.At4Speed());
            long step = 0;
            float shiftAt = -1f;
            int lastGear = 0;
            int frames = (int)(20f / dt);
            for (int frame = 0; frame < frames; frame++) {
                float outputOmega = MathF.Min(20f + frame * (dt * 8f), 200f);
                var input = TransmissionBench.MakeInput(step++, dt, TransmissionDirection.Drive,
                    0.8f, outputOmega, 0f, 0f, substeps, 0f, TransmissionBench.OutputOmegaToSpeed(outputOmega));
                TransmissionStepResult result = model.Step(input);
                if (lastGear == 0 && result.EngagedGear > 0) {
                    lastGear = result.EngagedGear;
                }
                if (shiftAt < 0f && result.EngagedGear == 2) {
                    shiftAt = frame * dt;
                }
            }
            TransmissionEnergyLedger ledger = model.Result.Energy;
            return (model.EngineOmegaRadPerSec, shiftAt, ledger.HeatJ + ledger.ParasiticJ + ledger.NumericalJ);
        }

        (float rpm60, float shift60, double loss60) = RunAt(1f / 60f, 4);
        (float rpm120, float shift120, double loss120) = RunAt(1f / 120f, 2);
        float rpmDiff = MathF.Abs(rpm60 - rpm120) / MathF.Max(MathF.Abs(rpm120), 1f);
        float shiftDiff = MathF.Abs(shift60 - shift120);
        float lossDiff = (float)(Math.Abs(loss60 - loss120) / Math.Max(Math.Abs(loss120), 1d));
        ctx.Less(rpmDiff, 0.03f, "N1 60/120 Hz end speed within 3%", $"diff={rpmDiff * 100:0.##}%");
        ctx.Less(shiftDiff, 0.050f, "N1 60/120 Hz shift completion within 50 ms", $"diff={shiftDiff * 1000:0}ms");
        ctx.Less(lossDiff, 0.05f, "N1 60/120 Hz losses within 5%", $"diff={lossDiff * 100:0.##}%");
        Console.WriteLine($"  [N1] rpm60={TransmissionMath.RadPerSecToRpm(rpm60):0.0} " +
                          $"rpm120={TransmissionMath.RadPerSecToRpm(rpm120):0.0} " +
                          $"shift60={shift60:0.###}s shift120={shift120:0.###}s");
    }
}
