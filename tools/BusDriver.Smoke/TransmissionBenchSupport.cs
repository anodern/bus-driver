using System;
using System.Collections.Generic;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;

namespace BusDriver.Smoke;

/// <summary>Assertion sink for the transmission benches (shared by all model groups).</summary>
public sealed class TransmissionBenchContext {
    public int Checks;
    public int Failures;
    public readonly List<string> FailureDetails = new();
    public string Group = "";

    public void Check(bool condition, string name, string detail = "") {
        Checks++;
        if (!condition) {
            Failures++;
            string message = string.IsNullOrEmpty(Group) ? name : $"{Group}/{name}";
            if (!string.IsNullOrEmpty(detail)) {
                message += $" :: {detail}";
            }
            FailureDetails.Add(message);
            Console.WriteLine($"  FAIL {message}");
        }
    }

    public void Near(float actual, float expected, float tolerance, string name, string detail = "") {
        Check(MathF.Abs(actual - expected) <= tolerance, name,
            string.IsNullOrEmpty(detail)
                ? $"actual={actual:0.####} expected={expected:0.####} tol={tolerance:0.####}"
                : $"{detail} actual={actual:0.####} expected={expected:0.####} tol={tolerance:0.####}");
    }

    public void Less(float actual, float limit, string name, string detail = "") {
        Check(actual < limit, name,
            string.IsNullOrEmpty(detail) ? $"actual={actual:0.####} limit<{limit:0.####}" : detail);
    }

    public void Greater(float actual, float limit, string name, string detail = "") {
        Check(actual > limit, name,
            string.IsNullOrEmpty(detail) ? $"actual={actual:0.####} limit>{limit:0.####}" : detail);
    }

    public void Fail(string name, string detail = "") {
        Check(false, name, detail);
    }
}

/// <summary>Programmatic definitions + input builders shared by the transmission benches.</summary>
public static class TransmissionBench {
    public static EngineDefinition BusEngine(float maxTorque = 1600f) => new() {
        Id = "bench_bus_diesel",
        MaxTorqueNm = maxTorque,
        IdleRpm = 600f,
        MaxRpm = 2200f,
        PeakTorqueRpm = 1200f,
        IdleTorqueFraction = 0.55f,
        MaxRpmTorqueFraction = 0.70f,
        InertiaKgM2 = 2.5f,
        FrictionTorqueNm = 60f,
        BrakingCoeffNmPerRadPerSec = 0.9f,
        IdleCreepTorqueNm = 34f,
        IdleGovernorGainNmPerRpm = 3f,
        ExhaustBrakeTorqueNm = 420f,
        CrankingDragTorqueNm = 140f,
    };

    private static TransmissionDefinition Common(string id, TransmissionKind kind) => new() {
        Id = id,
        Kind = kind,
        DisplayName = id,
        InputInertiaKgM2 = 0.30f,
        OutputInertiaKgM2 = 0.10f,
        Efficiency = 0.93f,
        ReverseEfficiency = 0.90f,
        ParasiticTorqueNm = 6f,
        FinalDriveRatio = 6.0f,
        FinalDriveSource = FinalDriveSource.Catalog,
        Engine = BusEngine(),
        Schedule = new ShiftScheduleDefinition {
            Mode = ShiftControlMode.Automatic,
            UpshiftRpm = 1700f,
            DownshiftRpm = 950f,
            UpshiftThrottleBoostRpm = 450f,
            DownshiftThrottleBoostRpm = 100f,
            KickdownThrottle = 0.75f,
            KickdownDownshiftRpm = 1100f,
            PostShiftBanSeconds = 1.0f,
            MinUpshiftSpeedMs = 1.0f,
        },
    };

    /// <summary>
    /// CR-CR 4AT (MathWorks topology): C2=R1=OUT, R2=C1=X. Input clutches A: IN-S2, B: IN-X,
    /// R: IN-S1; brakes C: S1-ground, D: X-ground.
    /// Ranges: 1=A+D, 2=A+C, 3=A+B, 4=B+C, R=R+D. Teeth P1 (40/92, 30/54) give
    /// 2.800 / 1.5455 / 1.000 / 0.697, reverse -2.300.
    /// </summary>
    public static TransmissionDefinition At4Speed() {
        TransmissionDefinition definition = Common("bench_crcr_4at", TransmissionKind.PlanetaryAt);
        definition.InputInertiaKgM2 = 0.35f;
        definition.FinalDriveRatio = 5.0f;
        definition.Planetary = new PlanetaryDefinition {
            InputNode = "IN",
            OutputNode = "OUT",
            Gearsets = new List<PlanetaryGearsetDefinition> {
                new() { Id = "ipg", SunNode = "S1", RingNode = "R1", CarrierNode = "C1", SunTeeth = 40, RingTeeth = 92 },
                new() { Id = "opg", SunNode = "S2", RingNode = "R2", CarrierNode = "C2", SunTeeth = 30, RingTeeth = 54 },
            },
            FixedConnections = new List<PlanetaryConnection> {
                new("C2", "R1"),
                new("C2", "OUT"),
                new("R2", "C1"),
            },
            Elements = new List<PlanetaryElementDefinition> {
                new() { Id = "A", Type = PlanetaryElementType.Clutch, NodeA = "IN", NodeB = "S2", CapacityNm = 1600f, FillSeconds = 0.08f, RampSeconds = 0.10f },
                new() { Id = "B", Type = PlanetaryElementType.Clutch, NodeA = "IN", NodeB = "C1", CapacityNm = 1600f, FillSeconds = 0.08f, RampSeconds = 0.10f },
                new() { Id = "R", Type = PlanetaryElementType.Clutch, NodeA = "IN", NodeB = "S1", CapacityNm = 1700f, FillSeconds = 0.08f, RampSeconds = 0.10f },
                new() { Id = "C", Type = PlanetaryElementType.Brake, NodeA = "S1", CapacityNm = 1500f, FillSeconds = 0.08f, RampSeconds = 0.10f },
                new() { Id = "D", Type = PlanetaryElementType.Brake, NodeA = "C1", CapacityNm = 2100f, FillSeconds = 0.08f, RampSeconds = 0.10f },
            },
            Gears = new List<PlanetaryGearDefinition> {
                new() { Index = 1, Elements = new List<string> { "A", "D" } },
                new() { Index = 2, Elements = new List<string> { "A", "C" } },
                new() { Index = 3, Elements = new List<string> { "A", "B" } },
                new() { Index = 4, Elements = new List<string> { "B", "C" } },
            },
            Reverse = new PlanetaryGearDefinition { Index = -1, Elements = new List<string> { "R", "D" } },
            Converter = new ConverterDefinition {
                StallTorqueRatio = 2.2f,
                CouplingPoint = 0.90f,
                CapacityFactor = 0.040f,
                LockupCapacityNm = 2600f,
                LockupMinSpeedMs = 6f,
            },
        };
        return definition;
    }

    public static TransmissionDefinition Amt6Speed(bool hybrid = false) {
        TransmissionDefinition definition = Common("bench_amt_6", TransmissionKind.Amt);
        definition.FinalDriveRatio = 4.6f;
        definition.Amt = new AmtDefinition {
            ForwardGearRatios = new List<float> { 6.0f, 3.6f, 2.35f, 1.6f, 1.12f, 0.78f },
            ReverseGearRatio = 5.5f,
            C1CapacityNm = 1800f,
            LaunchSlipRpm = 220f,
            LockSlipRpm = 35f,
            SynchroCapacityNm = 450f,
            SynchroLockRpm = 30f,
            ClutchOpenSeconds = 0.12f,
            ClutchCloseSeconds = 0.18f,
            DisengageSeconds = 0.06f,
            EngageSeconds = 0.08f,
            HasC0 = hybrid,
            MotorOnCommonShaft = hybrid,
        };
        return definition;
    }

    public static TransmissionDefinition Dct6Speed() {
        TransmissionDefinition definition = Common("bench_dct_6", TransmissionKind.Dct);
        definition.FinalDriveRatio = 4.6f;
        definition.Dct = new DctDefinition {
            OddGearRatios = new List<float> { 6.0f, 2.35f, 1.12f },
            EvenGearRatios = new List<float> { 3.6f, 1.6f, 0.78f },
            ReverseGearRatio = 5.5f,
            ReverseShaft = 2,
            K1CapacityNm = 1900f,
            K2CapacityNm = 1900f,
            SynchroCapacityNm = 400f,
        };
        return definition;
    }

    public static TransmissionDefinition Cvt() {
        TransmissionDefinition definition = Common("bench_cvt", TransmissionKind.Cvt);
        definition.FinalDriveRatio = 5.2f;
        definition.Cvt = new CvtDefinition {
            RatioMin = 0.45f,
            RatioMax = 2.4f,
            RatioRatePerSec = 0.9f,
            CapacityNm = 1500f,
            CapacityAtMaxRatioFraction = 0.65f,
            LaunchClutchCapacityNm = 1700f,
            DirectionClutchCapacityNm = 1400f,
            PrimaryInertiaKgM2 = 0.35f,
            SecondaryInertiaKgM2 = 0.25f,
            OilPumpTorqueNm = 25f,
            TargetRpmMin = 750f,
            TargetRpmMax = 2100f,
            TargetRpmPedalBoost = 800f,
        };
        return definition;
    }

    public static TransmissionDefinition SingleSpeedBev() {
        TransmissionDefinition definition = Common("bench_bev_single", TransmissionKind.SingleSpeed);
        definition.Engine = null;
        definition.FinalDriveRatio = 6.2f;
        definition.ParasiticTorqueNm = 0f;
        definition.SingleSpeed = new SingleSpeedDefinition {
            Ratio = 6.2f,
            Efficiency = 0.96f,
            RegenEfficiency = 0.95f,
            MaxMotorTorqueNm = 2200f,
            MaxRegenTorqueNm = 2200f,
            MaxMotorRpm = 6000f,
            ReductionIncludesFinalDrive = true,
        };
        return definition;
    }

    /// <summary>Builds a step input with sensible bench defaults.</summary>
    public static TransmissionStepInput MakeInput(
        long step,
        float dt,
        TransmissionDirection direction = TransmissionDirection.Drive,
        float throttle = 0f,
        float outputOmega = 0f,
        float outputInertia = 0f,
        float loadTorque = 0f,
        int substeps = 4,
        float motorTorque = 0f,
        float forwardSpeed = 0f,
        float ambientC = 25f,
        bool manualUp = false,
        bool manualDown = false) {
        return new TransmissionStepInput {
            StepIndex = step,
            Dt = dt,
            SubstepCount = substeps,
            Throttle = throttle,
            ForwardSpeedMs = forwardSpeed,
            Direction = direction,
            ManualUpshift = manualUp,
            ManualDownshift = manualDown,
            OutputAngularVelocityRadPerSec = outputOmega,
            OutputInertiaKgM2 = outputInertia,
            OutputLoadTorqueNm = loadTorque,
            AmbientTemperatureC = ambientC,
            EnginePresent = true,
            MotorTorqueNm = motorTorque,
        };
    }

    /// <summary>Vehicle-like load reflecting the bus mass at a given final drive/wheel radius.</summary>
    public static float ReflectedVehicleInertia(float massKg = 13500f, float wheelRadiusM = 0.52f,
        float finalDrive = 6.0f) {
        return massKg * wheelRadiusM * wheelRadiusM / (finalDrive * finalDrive);
    }

    public static float SpeedToOutputOmega(float speedMs, float finalDrive = 6.0f, float wheelRadiusM = 0.52f) {
        return speedMs / wheelRadiusM * finalDrive;
    }

    public static float OutputOmegaToSpeed(float outputOmega, float finalDrive = 6.0f, float wheelRadiusM = 0.52f) {
        return outputOmega * wheelRadiusM / finalDrive;
    }
}
