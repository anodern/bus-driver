using System;
using System.IO;
using System.Linq;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Shared fixtures for the TP4-TP7 modulation acceptance tests and the TP7 audition preview:
/// reference-profile catalog access, schema-v2 program builders/loaders, controller/model input
/// helpers and independent pattern measurements.
///
/// <para>Everything is deterministic and headless. Only the committed <c>config/</c> tree is read,
/// through <see cref="DirectoryFs"/> (the same VFS contract the game uses).</para>
/// </summary>
internal static class ModulationTestSupport {
    public const float Dt = 1f / 60f;

    public const string ProgramA = "reference_multisync_fold";
    public const string ProgramB = "reference_async_curve_onepulse";

    /// <summary>Reference low-frequency profile hardware limits (carrier 150-1000 Hz, base 85 Hz).</summary>
    public static TractionProgramHardwareLimits RefLimits => new(150f, 1000f, 85f, 4);

    /// <summary>Reference profile ids introduced for programs A/B.</summary>
    public const string ProfileA = "bydbus4-vvvf-ref-a";
    public const string ProfileB = "bydbus5-vvvf-ref-b";

    static DirectoryFs? _vfs;
    static PowertrainProfileCatalog? _catalog;
    static string _catalogError = "";
    static bool _catalogAttempted;

    public static DirectoryFs? ConfigVfs() {
        if (_vfs != null) {
            return _vfs;
        }

        string? root = ProgramTestSupport.FindRepoRoot();
        if (root == null) {
            return null;
        }

        string config = Path.Combine(root, "config");
        if (!Directory.Exists(config)) {
            return null;
        }

        _vfs = new DirectoryFs(config);
        return _vfs;
    }

    /// <summary>Committed powertrain profile catalog (parsed through the config VFS text).</summary>
    public static PowertrainProfileCatalog? Catalog(out string error) {
        error = _catalogError;
        if (_catalogAttempted) {
            return _catalog;
        }

        _catalogAttempted = true;
        DirectoryFs? vfs = ConfigVfs();
        if (vfs == null) {
            _catalogError = "no repository config VFS";
            error = _catalogError;
            return null;
        }

        const string path = "powertrain/profiles.json";
        if (!vfs.Exists(path)) {
            _catalogError = "powertrain/profiles.json not found";
            error = _catalogError;
            return null;
        }

        string json = ProgramTestSupport.ReadVfsText(vfs, path);
        if (!PowertrainProfileCatalog.TryParse(json, path, out _catalog, out _catalogError)) {
            _catalog = null;
        }

        error = _catalogError;
        return _catalog;
    }

    public static PowertrainProfileBinding? BindingByProfileId(string profileId) {
        PowertrainProfileCatalog? catalog = Catalog(out _);
        return catalog?.Profiles.FirstOrDefault(profile => profile.Id == profileId);
    }

    /// <summary>Find the profile that references <paramref name="programId"/> in its induction config.</summary>
    public static PowertrainProfileBinding? BindingByProgram(string programId) {
        PowertrainProfileCatalog? catalog = Catalog(out _);
        if (catalog == null) {
            return null;
        }

        return catalog.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.Definition.Motor.Induction?.DriveProgram, programId,
                          StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>VFS program path for an id (game-relative; the loader rejects malformed ids first).</summary>
    public static string ProgramPath(string programId) => TractionProgramLoader.VfsPathFor(programId);

    /// <summary>Load a reference/dev program with the hardware limits of its owning profile.</summary>
    public static CompiledTractionProgram? LoadProgram(string programId, out DriveProgramStatus status,
                                                       out string message) {
        DirectoryFs? vfs = ConfigVfs();
        if (vfs == null) {
            status = DriveProgramStatus.InvalidFallback;
            message = "no repository config VFS";
            return null;
        }

        TractionProgramHardwareLimits limits = LimitsFor(programId);
        return TractionProgramLoader.Load(vfs, programId, limits, out status, out message);
    }

    /// <summary>Hardware limits for a program: its owning profile's induction definition, else RefLimits.</summary>
    public static TractionProgramHardwareLimits LimitsFor(string programId) {
        PowertrainProfileBinding? binding = BindingByProgram(programId);
        TractionProgramHardwareLimits limits =
            TractionProgramHardwareLimits.FromInduction(binding?.Definition.Motor.Induction);
        if (limits.Provided) {
            return limits;
        }

        return programId is "dev_im_program_a" or "dev_im_program_b"
            ? ProgramTestSupport.Limits
            : RefLimits;
    }

    public static string? ProgramText(string programId) {
        DirectoryFs? vfs = ConfigVfs();
        if (vfs == null) {
            return null;
        }

        string path = ProgramPath(programId);
        return vfs.Exists(path) ? ProgramTestSupport.ReadVfsText(vfs, path) : null;
    }

    public static CompiledTractionProgram? LoadProgramText(string? text, string expectedId,
                                                           out DriveProgramStatus status,
                                                           out string message) {
        return TractionProgramLoader.LoadFromText(text, ProgramPath(expectedId), expectedId,
            LimitsFor(expectedId), out status, out message);
    }

    /// <summary>Compile an author-form definition with the reference limits.</summary>
    public static bool TryCompile(TractionProgramDefinition definition, out CompiledTractionProgram? program,
                                  out string error) =>
        ProgramTestSupport.TryCompile(definition, RefLimits, out program, out error);

    // ---------------------------------------------------------------------------------------------
    // Reference induction / motor / vehicle definitions (values from the committed profiles)
    // ---------------------------------------------------------------------------------------------

    public static InductionMotorDefinition RefInduction(float nominalCarrierHz = 300f) => new() {
        PolePairs = 4,
        RatedSlip = 0.025f,
        BreakdownSlip = 0.16f,
        BaseFrequencyHz = 85f,
        BaseVoltageV = 400f,
        DcBusNominalV = 600f,
        CarrierNominalHz = nominalCarrierHz,
        CarrierMinHz = 150f,
        CarrierMaxHz = 1000f,
        CarrierMode = MotorModulationMode.FixedCarrier,
        SynchronousPulseRatio = 5f,
        SegmentEdgeLowHz = 30f,
        SegmentEdgeHighHz = 70f,
        SegmentCarrierLowHz = 200f,
        SegmentCarrierMidHz = 400f,
        SegmentCarrierHighHz = 700f,
        SegmentHysteresisHz = 3f,
        CarrierSlewHzPerSecond = 4000f,
        EstimateStatorCurrent = true,
        StatorCurrentReferenceArms = 420f,
        IronLossKwAtBase = 0.45f,
        SwitchingLossKwAtNominalCarrier = 0.30f,
    };

    public static ElectricMotorDefinition RefMotor(float nominalCarrierHz = 300f) => new() {
        PeakTorqueNm = 2200f,
        ContinuousTorqueNm = 1500f,
        PeakPowerKw = 250f,
        MaxSpeedRpm = 6000f,
        MaxRegenTorqueNm = 2200f,
        DriveModel = MotorDriveModel.ImVvvf,
        Induction = RefInduction(nominalCarrierHz),
    };

    public static InductionMotorVvvfModel RefModel(float nominalCarrierHz = 300f) =>
        new(RefMotor(nominalCarrierHz));

    /// <summary>Build a program-backed electric-powertrain definition (uses the committed profile values).</summary>
    public static ElectricPowertrainDefinition DefinitionFor(string programId,
                                                             CompiledTractionProgram? program,
                                                             DriveProgramStatus status,
                                                             string statusMessage = "") {
        PowertrainProfileBinding? binding = BindingByProgram(programId);
        ElectricPowertrainDefinition definition;
        if (binding != null) {
            definition = binding.Definition;
        } else {
            definition = new ElectricPowertrainDefinition {
                Kind = PowertrainKind.BatteryElectric,
                SourceNote = "modulation-test-fallback",
                Motor = RefMotor(programId == ProgramA ? 300f : 400f),
                Battery = new BatteryDefinition { UsableCapacityKwh = 350f, InitialSoc = 0.9f },
                Drivetrain = new ElectricDrivetrainDefinition { ReductionRatio = 6.2f, WheelRadiusM = 0.52f },
                Traction = new TractionControlDefinition {
                    RegenCoastTorqueNm = 700f,
                    RegenPedalTorqueNm = 2200f,
                    RegenMinSpeedMs = 1.5f,
                    RegenFadeSpeedMs = 4f,
                    MaxRegenPowerKw = 200f,
                    CreepTorqueNm = 400f,
                },
                Charging = new ChargingDefinition(),
            };
        }

        definition.TractionProgram = program;
        definition.TractionProgramStatus = status;
        definition.TractionProgramStatusMessage = statusMessage;
        return definition;
    }

    // ---------------------------------------------------------------------------------------------
    // Controller / model driving helpers
    // ---------------------------------------------------------------------------------------------

    /// <summary>Controller input with an explicit schedule value and an explicit electrical point.</summary>
    public static DriveProgramInput Input(long step, float electricalHz, float scheduleValue,
                                          TractionScheduleAxis axis, float dt = Dt,
                                          bool hvReady = true, float driveNm = 500f,
                                          float regenNm = 0f, float brakePedal = 0f,
                                          bool drivePermitted = true, bool grounded = true,
                                          bool mechanicalPath = true, bool absActive = false,
                                          bool shiftInProgress = false, bool safetyFault = false,
                                          float dcBusVoltageV = 600f, float load01 = 0.4f,
                                          float mechanicalRpm = 1000f,
                                          float previousResolvedCarrierHz = 0f) => new() {
        StepIndex = step,
        Dt = dt,
        ElectricalHz = electricalHz,
        MotoringRequestNm = driveNm,
        RegeneratingRequestNm = regenNm,
        Load01 = load01,
        BrakePedal01 = brakePedal,
        PreviousResolvedCarrierHz = previousResolvedCarrierHz,
        VehicleSpeedKphAbs = axis == TractionScheduleAxis.VehicleSpeedKphAbs ? scheduleValue : 0f,
        VehicleSpeedValid = axis == TractionScheduleAxis.VehicleSpeedKphAbs,
        MechanicalRpm = mechanicalRpm,
        DcBusVoltageV = dcBusVoltageV,
        BaseFrequencyHz = 85f,
        CarrierMinHz = 150f,
        CarrierMaxHz = 1000f,
        MaxSpeedRadPerSec = 6000f * 2f * MathF.PI / 60f,
        HvReady = hvReady,
        DrivePermitted = drivePermitted,
        Grounded = grounded,
        MechanicalPathEngaged = mechanicalPath,
        AbsActive = absActive,
        ShiftInProgress = shiftInProgress,
        SafetyFault = safetyFault,
    };

    /// <summary>Electrical frequency for a given motor shaft speed and slip estimate.</summary>
    public static float ElectricalHzFor(float motorOmegaRadPerSec, float slip,
                                        int polePairs = 4) {
        float rotorHz = MathF.Abs(motorOmegaRadPerSec) * polePairs / (2f * MathF.PI);
        return rotorHz / MathF.Max(0.05f, 1f - slip);
    }

    /// <summary>Motor shaft speed (rad/s) that produces a rotor mechanical frequency target.</summary>
    public static float OmegaForRotorHz(float rotorHz, int polePairs = 4) =>
        rotorHz * 2f * MathF.PI / polePairs;

    /// <summary>Step controller + model in the real BeginStep → Step → Observe order.</summary>
    public static ElectricDriveState StepModel(InductionMotorVvvfModel model,
                                               TractionProgramController controller,
                                               in DriveProgramInput input, float motorOmegaRadPerSec,
                                               float driveNm, float regenNm, float dcBusVoltageV,
                                               bool hvReady = true, bool drivePermitted = true,
                                               bool grounded = true) {
        DriveProgramCommand command = controller.BeginStep(input);
        InductionMotorVvvfModel.StepResult result = model.Step(Dt, motorOmegaRadPerSec, driveNm,
            regenNm, dcBusVoltageV, hvReady, drivePermitted, grounded, command);
        controller.ObserveImplementation(result.State, paused: false);
        return result.State;
    }

    // ---------------------------------------------------------------------------------------------
    // Schema-v2 author-form builders (mutation base fixtures for validation tests)
    // ---------------------------------------------------------------------------------------------

    public static TractionStageDefinition V2Async(string id, float carrierHz,
                                                  CarrierTransitionKind transition = CarrierTransitionKind.Step,
                                                  float minHoldSeconds = 0f) => new() {
        Id = id,
        MinHoldSeconds = minHoldSeconds,
        AcousticMap = id,
        CarrierTransition = transition,
        Modulation = new TractionStageModulationDefinition {
            Kind = "asynchronous_pwm",
            Algorithm = "sine_triangle_async_v1",
            Carrier = new TractionCarrierDefinition {
                Relation = MotorCarrierRelation.Asynchronous,
                Law = MotorCarrierLaw.Fixed,
                FrequencyHz = carrierHz,
            },
        },
    };

    public static TractionStageDefinition V2AsyncCurve(string id, string curveId,
                                                      CarrierTransitionKind transition =
                                                          CarrierTransitionKind.Step) => new() {
        Id = id,
        AcousticMap = id,
        CarrierTransition = transition,
        Modulation = new TractionStageModulationDefinition {
            Kind = "asynchronous_pwm",
            Algorithm = "sine_triangle_async_v1",
            Carrier = new TractionCarrierDefinition {
                Relation = MotorCarrierRelation.Asynchronous,
                Law = MotorCarrierLaw.Curve,
                Curve = curveId,
            },
        },
    };

    public static TractionStageDefinition V2Sync(string id, int pulses,
                                                 CarrierTransitionKind transition =
                                                     CarrierTransitionKind.PhaseBoundary) => new() {
        Id = id,
        AcousticMap = id,
        CarrierTransition = transition,
        Modulation = new TractionStageModulationDefinition {
            Kind = "synchronous_pwm",
            Algorithm = "sine_triangle_sync_v1",
            PulseNumber = pulses,
        },
    };

    public static TractionStageDefinition V2SixStep(string id, string kind = "six_step",
                                                    string algorithm = "six_step_reference_v1") => new() {
        Id = id,
        AcousticMap = id,
        CarrierTransition = CarrierTransitionKind.PhaseBoundary,
        Modulation = new TractionStageModulationDefinition {
            Kind = kind,
            Algorithm = algorithm,
        },
    };

    public static TractionStageDefinition V2Fold(string id, float startDeg, float endDeg,
                                                 string algorithm = "polar_em_reference_v1") => new() {
        Id = id,
        AcousticMap = id,
        CarrierTransition = CarrierTransitionKind.PhaseBoundary,
        Modulation = new TractionStageModulationDefinition {
            Kind = "corner_fold",
            Algorithm = algorithm,
            FoldAngleStartDeg = startDeg,
            FoldAngleEndDeg = endDeg,
        },
    };

    /// <summary>
    /// Minimal valid schema-v2 program on the reference limits: async400 → sync5 → six_step, plus
    /// independent regen/coast async stages. Entry regions are on the electrical-frequency axis.
    /// </summary>
    public static TractionProgramDefinition V2BaseDefinition() {
        var definition = new TractionProgramDefinition {
            SchemaVersion = 2,
            Id = "mod_test_program",
            FallbackStage = "m_async",
            AudioTransitionSeconds = 0.08f,
            Schedule = new TractionScheduleDefinition {
                Axis = TractionScheduleAxis.ElectricalHzAbs,
                Unit = "Hz",
                EntryHysteresis = 0f,
                Redispatch = TractionRedispatchMode.Window,
            },
            Source = new TractionSourceMetadataDefinition {
                SourceType = "development_assumption",
                KnownParameters = "test fixture",
                AssumptionParameters = "test fixture",
                AlgorithmVersion = "test",
                VendorCalibrated = false,
            },
            Synchronization = new TractionSynchronizationDefinition {
                CaptureTimeoutSeconds = 0.3f,
                FrequencyRatioTolerance = 0.002f,
                LostLockFallsBack = true,
            },
        };
        definition.Stages.Add(V2Async("m_async", 400f));
        definition.Stages.Add(V2Sync("m_sync5", 5));
        definition.Stages.Add(V2SixStep("m_sixstep"));
        definition.Stages.Add(V2Async("r_async", 400f));
        definition.Stages.Add(V2Async("c_async", 400f));
        definition.Branches.Add(ProgramTestSupport.Branch(TractionBranchKind.Motoring,
            new[] {
                ProgramTestSupport.Entry(0f, 33f, "m_async"),
                ProgramTestSupport.Entry(33f, 44f, "m_sync5"),
                ProgramTestSupport.Entry(44f, float.PositiveInfinity, "m_sixstep"),
            }));
        definition.Branches.Add(ProgramTestSupport.Branch(TractionBranchKind.Regenerating,
            new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "r_async") }));
        definition.Branches.Add(ProgramTestSupport.Branch(TractionBranchKind.Coasting,
            new[] { ProgramTestSupport.Entry(0f, float.PositiveInfinity, "c_async") }));
        return definition;
    }

    /// <summary>Replace the motoring branch entry regions of a v2 definition.</summary>
    public static void SetV2Motoring(TractionProgramDefinition definition,
                                     params TractionEntryRegionDefinition[] entries) {
        definition.Branches[0] = ProgramTestSupport.Branch(TractionBranchKind.Motoring, entries);
    }

    // ---------------------------------------------------------------------------------------------
    // Independent numerical reference measurements (tests must not only trust the implementation)
    // ---------------------------------------------------------------------------------------------

    /// <summary>Numerical mean of a line-to-line normalized waveform over one electrical cycle.</summary>
    public static float NumericalMean(ModulationPattern pattern, int samples = 4096) {
        double sum = 0.0;
        for (int i = 0; i < samples; i++) {
            float phase = 2f * MathF.PI * (i + 0.5f) / samples;
            sum += pattern.LineToLineVab(phase);
        }

        return (float)(sum / samples);
    }

    /// <summary>Numerical fundamental line-to-line RMS / Vdc via quadrature over one cycle.</summary>
    public static float NumericalFundamentalRms(ModulationPattern pattern, int samples = 16384) {
        double cos = 0.0;
        double sin = 0.0;
        for (int i = 0; i < samples; i++) {
            float phase = 2f * MathF.PI * (i + 0.5f) / samples;
            float value = pattern.LineToLineVab(phase);
            cos += value * MathF.Cos(phase);
            sin += value * MathF.Sin(phase);
        }

        double peak = 2.0 * Math.Sqrt((cos / samples) * (cos / samples) +
                                      (sin / samples) * (sin / samples));
        return (float)(peak / Math.Sqrt(2.0));
    }

    /// <summary>Line-to-line flux (∫ V dθ, in Vdc·rad) over one cycle from the exported segments.</summary>
    public static float IntegratedLineToLineFlux(ModulationPattern pattern) {
        double flux = 0.0;
        foreach (ModulationStateSegment segment in pattern.Segments) {
            float span = segment.EndRad - segment.StartRad;
            if (span < 0f) {
                span += 2f * MathF.PI;
            }

            flux += ((segment.PhaseA ? 1f : 0f) - (segment.PhaseB ? 1f : 0f)) * span;
        }

        return (float)flux;
    }

    /// <summary>Flux trajectory sample (∫ Vab dθ, ∫ Vbc dθ) at an angle inside one electrical cycle.</summary>
    public static (float PsiAb, float PsiBc) FluxAtAngle(ModulationPattern pattern, float phaseRad) {
        float target = phaseRad % (2f * MathF.PI);
        if (target < 0f) {
            target += 2f * MathF.PI;
        }

        double psiAb = 0.0;
        double psiBc = 0.0;
        foreach (ModulationStateSegment segment in pattern.Segments) {
            float start = segment.StartRad;
            float end = segment.EndRad;
            if (end <= start) {
                end += 2f * MathF.PI;
            }

            float span = MathF.Min(end, target) - start;
            if (span <= 0f) {
                continue;
            }

            float vab = (segment.PhaseA ? 1f : 0f) - (segment.PhaseB ? 1f : 0f);
            float vbc = (segment.PhaseB ? 1f : 0f) - (segment.PhaseC ? 1f : 0f);
            psiAb += vab * span;
            psiBc += vbc * span;
        }

        return ((float)psiAb, (float)psiBc);
    }

    /// <summary>Flux trajectory closure error over one full electrical cycle.</summary>
    public static float FluxClosureError(ModulationPattern pattern) {
        (float ab, float bc) = FluxAtAngle(pattern, 2f * MathF.PI - 1e-4f);
        return MathF.Max(MathF.Abs(ab), MathF.Abs(bc));
    }
}
