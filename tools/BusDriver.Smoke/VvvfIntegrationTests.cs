using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// VVVF drive integration acceptance: catalog binding, controller torque/energy path, electrical
/// snapshot, regen/reverse semantics and ledger closure. Engine-independent; no file IO in src/core
/// (this tool reads the committed config catalog only for validation).
/// </summary>
internal static class VvvfIntegrationTests {
    const float Dt = 1f / 60f;
    static int _checks;
    static int _failures;
    static string _suite = "";

    public static int Run() {
        _checks = 0;
        _failures = 0;
        Console.WriteLine("== VVVF integration acceptance ==");
        RunCase("catalog-vvvf-profile", CatalogVvvfProfile);
        RunCase("vvvf-drive-state", VvvfDriveState);
        RunCase("vvvf-energy-closure", VvvfEnergyClosure);
        RunCase("vvvf-regen-state", VvvfRegenState);
        RunCase("vvvf-reverse-signed-rpm", VvvfReverseSignedRpm);
        RunCase("generic-passthrough", GenericPassthrough);
        RunCase("vvvf-determinism", VvvfDeterminism);

        Console.WriteLine($"VvvfIntegrationTests: {_checks} checks, {_failures} failures");
        bool pass = _failures == 0;
        Console.WriteLine(pass ? "VvvfIntegrationTests PASS" : "VvvfIntegrationTests FAIL");
        return pass ? 0 : 1;
    }

    static void RunCase(string name, Action body) {
        _suite = name;
        int before = _failures;
        try {
            body();
        } catch (Exception e) {
            _failures++;
            Console.WriteLine($"[{name}] EXCEPTION {e.GetType().Name}: {e.Message}");
        }

        Console.WriteLine($"[{name}] {(_failures == before ? "PASS" : "FAIL")}");
    }

    static void Check(bool condition, string message) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"  FAIL [{_suite}] {message}");
        }
    }

    static void CheckNear(float actual, float expected, float tolerance, string message) {
        Check(float.IsFinite(actual) && MathF.Abs(actual - expected) <= tolerance,
            $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }

    // ------------------------------------------------------------------ cases

    static void CatalogVvvfProfile() {
        string? path = FindRepoRoot() is { } root
            ? Path.Combine(root, "config", "powertrain", "profiles.json")
            : null;
        Check(path != null && File.Exists(path), $"catalog file exists ({path})");
        if (path == null || !File.Exists(path)) {
            return;
        }

        string json = File.ReadAllText(path);
        bool parsed = PowertrainProfileCatalog.TryParse(json, "config/powertrain/profiles.json",
                                                        out PowertrainProfileCatalog? catalog,
                                                        out string error);
        Check(parsed, $"catalog parses ({error})");
        if (!parsed || catalog == null) {
            return;
        }

        Check(catalog.Profiles.Count == 5, $"catalog has 5 profiles (count={catalog.Profiles.Count})");
        PowertrainProfileBinding? generic = catalog.Profiles.FirstOrDefault(p => p.Id == "bydbus1-bev");
        PowertrainProfileBinding? hybrid = catalog.Profiles.FirstOrDefault(p => p.Id == "bydbus2-hybrid");
        PowertrainProfileBinding? vvvf = catalog.Profiles.FirstOrDefault(p => p.Id == "bydbus3-vvvf");
        Check(generic != null && generic.Definition.Motor.DriveModel == MotorDriveModel.Generic,
            "bydbus1-bev keeps the generic drive model");
        Check(generic != null && generic.Definition.AudioModel == MotorAudioModel.Generic,
            "bydbus1-bev keeps the generic sound backend");
        Check(hybrid != null && hybrid.Kind == PowertrainKind.ParallelHybrid,
            "bydbus2-hybrid stays a parallel hybrid");
        Check(vvvf != null, "bydbus3-vvvf profile exists");
        if (vvvf == null) {
            return;
        }

        Check(vvvf.Kind == PowertrainKind.BatteryElectric, "VVVF profile is a battery-electric topology");
        Check(vvvf.Definition.Motor.DriveModel == MotorDriveModel.ImVvvf, "VVVF profile selects im_vvvf");
        Check(vvvf.Definition.AudioModel == MotorAudioModel.Vvvf, "VVVF profile selects the vvvf audio backend");
        Check(vvvf.VehicleStem == "bydbus3", "VVVF profile is bound to the bydbus3 stem");
        Check(vvvf.Definition.Motor.Induction.PolePairs == 4, "induction pole pairs parsed from JSON");
        CheckNear(vvvf.Definition.Motor.Induction.BaseFrequencyHz, 140f, 1e-3f,
            "induction base frequency parsed");
        Check(vvvf.Definition.Motor.Induction.CarrierMode == MotorModulationMode.FixedCarrier,
            "induction carrier mode parsed");
        Check(vvvf.Definition.Motor.PeakTorqueNm > 0f && vvvf.Definition.Motor.PeakPowerKw > 0f,
            "VVVF profile keeps motor ratings for normalization");
    }

    static void VvvfDriveState() {
        var controller = NewController();
        long step = AdvanceToReady(controller, 1);
        var request = BaseRequest(step);
        request.Throttle = 0.4f;
        request.ForwardSpeedMs = 5f;
        request.DrivenAxleAngularVelocityRadPerSec = 5f / controller.Definition.Drivetrain.WheelRadiusM;

        PowertrainProposal proposal = controller.BeginStep(request);
        ElectricDriveState drive = proposal.Drive;
        Check(drive.Available, "VVVF proposal publishes an available drive state");
        Check(drive.Model == MotorDriveModel.ImVvvf, "drive state model is ImVvvf");
        Check(drive.PolePairs == 4, $"drive state pole pairs (actual={drive.PolePairs})");
        Check(drive.ElectricalFrequencyHz > 0f, $"electrical frequency published ({drive.ElectricalFrequencyHz:F2} Hz)");
        Check(drive.Slip > 0f, $"motoring slip is positive ({drive.Slip:F4})");
        Check(drive.StatorVoltageV > 0f, "stator voltage estimate is positive");
        Check(drive.FluxPerUnit > 0f, "flux estimate is positive");
        Check(drive.CarrierFrequencyHz >= 2000f - 1e-3f && drive.CarrierFrequencyHz <= 6000f + 1e-3f,
            $"carrier stays inside the configured band ({drive.CarrierFrequencyHz:F1} Hz)");
        Check(drive.Modulation is MotorModulationMode.FixedCarrier or MotorModulationMode.SynchronousPwm
              or MotorModulationMode.SegmentedCarrier, "modulation mode published");
        Check(drive.ExcitationEnabled, "inverter reports excitation while HV is closed");
        Check(drive.Load01 > 0f && drive.Load01 <= 1f, $"load normalized ({drive.Load01:F3})");
        Check(drive.CurrentProvenance == MotorCurrentProvenance.Estimated,
            "stator current published as Estimated");
        Check(drive.StatorCurrentArms > 0f, "stator current estimate is positive");
        Check(drive.ExtraLossKw >= 0f, "VVVF extra loss is non-negative");
        Check(proposal.MaxDriveTorqueNm > 0f && proposal.MaxDriveTorqueNm <= 2200f + 1e-3f,
            "VVVF-scaled drive boundary stays within the motor limit");
    }

    static void VvvfEnergyClosure() {
        var vvvf = NewController();
        var generic = NewController(generic: true);
        long step = AdvanceToReady(vvvf, 1);
        AdvanceToReady(generic, 1);
        double vvvfLoss = 0.0;
        double genericLoss = 0.0;
        double lastBattery = vvvf.Battery.EnergyKwh;
        bool decreasing = true;
        bool residualOk = true;

        for (int i = 0; i < 60; i++) {
            float speed = 5f + i * 0.1f;
            var request = BaseRequest(step);
            request.Throttle = 0.5f;
            request.ForwardSpeedMs = speed;
            request.DrivenAxleAngularVelocityRadPerSec = speed / vvvf.Definition.Drivetrain.WheelRadiusM;
            PowertrainProposal proposal = vvvf.BeginStep(request);
            var execution = ExecutionFromProposal(step, Dt, proposal);
            PowertrainStepResult result = vvvf.CommitStep(execution);
            vvvfLoss += result.LossKwh;
            if (!result.Accepted || result.EnergyResidualKwh > 1e-5f || result.EnergyResidualKwh < -1e-5f) {
                residualOk = false;
            }

            if (result.BatteryEnergyKwh > lastBattery + 1e-9) {
                decreasing = false;
            }

            lastBattery = result.BatteryEnergyKwh;

            var genericRequest = BaseRequest(step);
            genericRequest.Throttle = 0.5f;
            genericRequest.ForwardSpeedMs = speed;
            genericRequest.DrivenAxleAngularVelocityRadPerSec = speed / generic.Definition.Drivetrain.WheelRadiusM;
            PowertrainProposal genericProposal = generic.BeginStep(genericRequest);
            PowertrainStepResult genericResult = generic.CommitStep(
                ExecutionFromProposal(step, Dt, genericProposal));
            genericLoss += genericResult.LossKwh;
            step++;
        }

        Check(residualOk, "every committed VVVF step closes the energy ledger (|residual| <= 1e-5)");
        Check(decreasing, "battery energy decreases monotonically while driving");
        Check(vvvfLoss > genericLoss, $"VVVF model adds extra losses to the single ledger " +
                                     $"(vvvf={vvvfLoss:F6} kWh, generic={genericLoss:F6} kWh)");
        Check(vvvfLoss > 0f, "VVVF loss is accounted in LossKwh");
    }

    static void VvvfRegenState() {
        var controller = NewController();
        long step = AdvanceToReady(controller, 1);
        float speed = 10f;

        var brake = BaseRequest(step);
        brake.BrakePedal = 0.8f;
        brake.Throttle = 0f;
        brake.ForwardSpeedMs = 10f;
        brake.DrivenAxleAngularVelocityRadPerSec = 10f / controller.Definition.Drivetrain.WheelRadiusM;
        PowertrainProposal proposal = controller.BeginStep(brake);
        var probeTraction = new ElectricTractionController(controller.Definition.Traction,
            controller.Definition.Drivetrain.ReductionRatio);
        TractionOutput probeOut = probeTraction.Compute(new TractionInput {
            Dt = Dt,
            Throttle = 0f,
            BrakePedal = 0.8f,
            Selector = DriveSelector.Drive,
            DrivePermitted = true,
            Grounded = true,
            MechanicalPathEngaged = true,
            ForwardSpeedMs = 10f,
            DrivenAxleAngularVelocityRadPerSec = 10f / controller.Definition.Drivetrain.WheelRadiusM,
            MaxDriveTorqueNm = 2200f,
            MaxRegenTorqueNm = 1677f,
            ReductionRatio = controller.Definition.Drivetrain.ReductionRatio,
            MaxRegenPowerKw = 200f,
        });
        Check(proposal.RegenTorqueNm > 0f,
            $"brake command produces a regen proposal (regen={proposal.RegenTorqueNm:F1} " +
            $"probe={probeOut.RegenTorqueNm:F1} target={proposal.TargetMotorTorqueNm:F1} " +
            $"limit={proposal.RegenLimit} drive={proposal.MotorTorqueNm:F1} " +
            $"permitted={proposal.DrivePermitted} ready={proposal.Ready} " +
            $"motorTorque={controller.Motor.TorqueNm:F1} " +
            $"probeLimits={probeOut.RegenLimit})");
        Check(proposal.Drive.Slip < 0f || proposal.Drive.Slip == 0f,
            $"regen slip is not motoring-positive ({proposal.Drive.Slip:F5})");
        Check(proposal.Drive.ElectricalFrequencyHz > 0f, "regen publishes an electrical frequency");
        Check(proposal.Drive.Load01 >= 0f && proposal.Drive.Load01 <= 1f, "regen load normalized");
    }

    static void VvvfReverseSignedRpm() {
        var controller = NewController();
        long step = AdvanceToReady(controller, 1);
        var request = BaseRequest(step);
        request.Selector = DriveSelector.Reverse;
        request.Throttle = 0.5f;
        request.ForwardSpeedMs = -2f;
        request.DrivenAxleAngularVelocityRadPerSec = -2f / controller.Definition.Drivetrain.WheelRadiusM;
        PowertrainProposal proposal = controller.BeginStep(request);
        Check(proposal.MotorRpm < 0f, $"reverse proposal keeps signed rpm ({proposal.MotorRpm:F1})");
        Check(proposal.MotorTorqueNm < 0f, "reverse drive torque is signed negative");
        Check(proposal.Drive.Available && proposal.Drive.ElectricalFrequencyHz >= 0f,
            "electrical frequency magnitude stays non-negative in reverse");
        Check(proposal.Drive.PolePairs > 0, "reverse snapshot keeps pole pairs");
    }

    static void GenericPassthrough() {
        var controller = NewController(generic: true);
        long step = AdvanceToReady(controller, 1);
        var request = BaseRequest(step);
        request.Throttle = 0.5f;
        request.ForwardSpeedMs = 5f;
        request.DrivenAxleAngularVelocityRadPerSec = 5f / controller.Definition.Drivetrain.WheelRadiusM;
        PowertrainProposal proposal = controller.BeginStep(request);
        Check(proposal.Drive.Available, "generic drive still publishes a drive state");
        Check(proposal.Drive.Model == MotorDriveModel.Generic, "generic model is not mislabelled as VVVF");
        Check(proposal.Drive.ElectricalFrequencyHz == 0f, "generic model publishes no electrical frequency");
        Check(proposal.Drive.CurrentProvenance == MotorCurrentProvenance.Unavailable,
            "generic model marks current unavailable");
        Check(proposal.Drive.ExtraLossKw == 0f, "generic model adds no VVVF loss");
    }

    static void VvvfDeterminism() {
        var a = NewController();
        var b = NewController();
        long stepA = AdvanceToReady(a, 1);
        long stepB = AdvanceToReady(b, 1);
        for (int i = 0; i < 30; i++) {
            var reqA = BaseRequest(stepA);
            reqA.Throttle = 0.45f;
            reqA.ForwardSpeedMs = 4f + i * 0.2f;
            reqA.DrivenAxleAngularVelocityRadPerSec = reqA.ForwardSpeedMs / a.Definition.Drivetrain.WheelRadiusM;
            var reqB = BaseRequest(stepB);
            reqB.Throttle = reqA.Throttle;
            reqB.ForwardSpeedMs = reqA.ForwardSpeedMs;
            reqB.DrivenAxleAngularVelocityRadPerSec = reqA.DrivenAxleAngularVelocityRadPerSec;
            PowertrainProposal pa = a.BeginStep(reqA);
            PowertrainProposal pb = b.BeginStep(reqB);
            Check(pa.Drive.ElectricalFrequencyHz == pb.Drive.ElectricalFrequencyHz,
                $"deterministic electrical frequency at step {i}");
            Check(pa.MotorTorqueNm == pb.MotorTorqueNm, $"deterministic torque at step {i}");
            PowertrainStepResult ra = a.CommitStep(ExecutionFromProposal(stepA, Dt, pa));
            PowertrainStepResult rb = b.CommitStep(ExecutionFromProposal(stepB, Dt, pb));
            CheckNear(ra.BatteryEnergyKwh, rb.BatteryEnergyKwh, 1e-7f,
                $"deterministic battery energy at step {i}");
            stepA++;
            stepB++;
        }
    }

    // ------------------------------------------------------------------ helpers

    static ElectricPowertrainDefinition DifferentDefinition(bool generic) {
        var definition = new ElectricPowertrainDefinition {
            Kind = PowertrainKind.BatteryElectric,
            SourceNote = "vvvf-integration-test",
            Motor = new ElectricMotorDefinition {
                PeakTorqueNm = 2200f,
                ContinuousTorqueNm = 1500f,
                PeakPowerKw = 250f,
                MaxSpeedRpm = 6000f,
                DriveModel = generic ? MotorDriveModel.Generic : MotorDriveModel.ImVvvf,
                Induction = new InductionMotorDefinition {
                    PolePairs = 4,
                    RatedSlip = 0.025f,
                    BreakdownSlip = 0.16f,
                    BaseFrequencyHz = 140f,
                    BaseVoltageV = 400f,
                    DcBusNominalV = 600f,
                    CarrierMode = MotorModulationMode.FixedCarrier,
                    CarrierNominalHz = 4000f,
                    CarrierMinHz = 2000f,
                    CarrierMaxHz = 6000f,
                    SynchronousPulseRatio = 15f,
                    SegmentEdgeLowHz = 45f,
                    SegmentEdgeHighHz = 110f,
                    SegmentCarrierLowHz = 2000f,
                    SegmentCarrierMidHz = 3200f,
                    SegmentCarrierHighHz = 5000f,
                    SegmentHysteresisHz = 4f,
                },
            },
            Battery = new BatteryDefinition {
                UsableCapacityKwh = 350f,
                InitialSoc = 0.9f,
            },
            Drivetrain = new ElectricDrivetrainDefinition { ReductionRatio = 6.2f, WheelRadiusM = 0.52f },
            Traction = new TractionControlDefinition {
                RegenCoastTorqueNm = 700f,
                RegenPedalTorqueNm = 2200f,
                RegenMinSpeedMs = 1.5f,
                RegenFadeSpeedMs = 4.0f,
                MaxRegenPowerKw = 200f,
                CreepTorqueNm = 400f,
            },
            Charging = new ChargingDefinition(),
        };
        return definition;
    }

    static ElectrifiedPowertrainController NewController(bool generic = false) =>
        new(DifferentDefinition(generic));

    static PowertrainStepRequest BaseRequest(long step) => new() {
        StepIndex = step,
        Dt = Dt,
        PowerOnRequested = true,
        Selector = DriveSelector.Drive,
        Grounded = true,
        MechanicalPathEngaged = true,
        ReservoirPressureBar = 8.0f,
        CompressorPowerAvailable = true,
        AmbientTempC = 25f,
    };

    static long AdvanceToReady(ElectrifiedPowertrainController controller, long step) {
        for (int i = 0; i < 600; i++) {
            var request = BaseRequest(step);
            PowertrainProposal proposal = controller.BeginStep(request);
            controller.CommitStep(new PowertrainExecution { StepIndex = step });
            if (proposal.Ready) {
                return step + 1;
            }

            step++;
        }

        Check(false, "HV did not become READY within 600 steps");
        return step;
    }

    static PowertrainExecution ExecutionFromProposal(long step, float dt, PowertrainProposal proposal) {
        float omega = proposal.MotorAngularVelocityRadPerSec;
        float torque = proposal.MotorTorqueNm;
        float mechanicalJ = torque * omega * dt;
        return new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = MathF.Max(0f, mechanicalJ),
            MotorRegenWorkJ = MathF.Max(0f, -mechanicalJ),
            MotorSpeedRadPerSec = omega,
            AverageMotorTorqueNm = torque,
        };
    }

    static string? FindRepoRoot() {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }) {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent) {
                if (File.Exists(Path.Combine(dir.FullName, "project.godot"))) {
                    return dir.FullName;
                }
            }
        }

        return null;
    }
}
