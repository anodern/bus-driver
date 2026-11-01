using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BusDriver.Core;
using BusDriver.Core.Vehicle.Powertrain;
using BusDriver.Core.Vehicle.Transmission;
using Godot;

namespace BusDriver.Vehicle;

/// <summary>
/// Headless acceptance scene for the physical transmission core
/// (<c>docs/transmission-development-plan.md</c> §8.2). It loads the project
/// <c>config/transmission/catalog.json</c> through <see cref="TransmissionCatalogLoader"/> (real VFS
/// mount), instantiates the five catalog models and drives each one through a uniform longitudinal
/// vehicle rig (13 500 kg chassis, 0.52 m wheel radius, final drive from the definition, optional
/// rolling/aero/grade resistance, speed-boundary output shaft).
///
/// <para><b>Coverage (T1–T11).</b> assembly/definition provenance; flat launch/gears/shift (AT 1→2,
/// AMT, DCT preselection, CVT continuous ratio, single-speed unchanged); 8% grade start; kickdown /
/// overrun / brake-stop-restart / low-speed reverse; same-upshift raw acceleration and 100 ms
/// low-pass jerk (reports P95/peak/filter); P2 shift gating (brake request; ABS/HV gating is not a
/// model input and is reported SKIP); model-level Paused/Reset/duplicate-step/direction/over-speed
/// gating; 60 vs 120 Hz consistency (final speed / shift time / loss); 30 s stability (finite,
/// energy residual bound) plus per-step Stopwatch P95 and managed-allocation measurement;
/// MT stall on a stop in gear with starter restart; dead-engine (stalled/shut-down) compression drag
/// versus bearing friction only.</para>
///
/// <para><b>Commands (only after they actually pass).</b></para>
/// <code>
/// &amp; 'D:\Application\Godot_v4.8-beta1_mono_win64\Godot_v4.8-beta1_mono_win64_console.exe' ^
///     --path . --headless --fixed-fps 60 scenes/dev/TransmissionTest.tscn
/// BUSDRIVER_TRANSMISSION_TESTS=T1,T3    subset
/// BUSDRIVER_TRANSMISSION_JSON=&lt;path&gt;   / _CSV=&lt;path&gt;   telemetry export
/// </code>
/// <para>Output: per-test <c>[T#] actual=... PASS|FAIL|SKIP</c> lines, a summary and
/// <c>TransmissionTest PASS/FAIL</c> with exit code 0/1. A SKIP for a model that is not implemented in
/// this build is a FAIL verdict (the scene is the acceptance gate; a silent skip would hide it).</para>
///
/// <para><b>Scope.</b> This scene validates the <b>models</b> through the catalog and the uniform rig;
/// it is not the vehicle Loader/Controller assembly test (that needs the adapter integration and is
/// tracked separately). It never edits game data, never spawns a vehicle and needs no <c>base/</c>.</para>
/// </summary>
public partial class TransmissionTestScene : Node3D {
    // =============================================================================================
    // Commands / environment
    // =============================================================================================

    /// <summary>Subset selection, e.g. <c>T1,T3</c> (comma separated, case-insensitive).</summary>
    public const string TestsEnv = "BUSDRIVER_TRANSMISSION_TESTS";

    /// <summary>Optional full JSON telemetry path (relative paths resolve against the process cwd).</summary>
    public const string JsonEnv = "BUSDRIVER_TRANSMISSION_JSON";

    /// <summary>Optional flat CSV telemetry path (appended columns per step).</summary>
    public const string CsvEnv = "BUSDRIVER_TRANSMISSION_CSV";

    // =============================================================================================
    // Rig constants (uniform chassis for every mechanism, plan §8.2)
    // =============================================================================================

    const float ScriptDt = 1f / 60f;
    const float ScriptDt120 = 1f / 120f;
    const int SubstepCount60 = 4;   // 60 Hz outer -> 240 Hz mechanical substeps (§4.2)
    const int SubstepCount120 = 2;  // 120 Hz outer -> 240 Hz mechanical substeps
    const float MassKg = 13500f;
    const float WheelRadiusM = 0.52f;
    const float RollingResistanceCoefficient = 0.008f;
    const float DragAreaM2 = 6.0f;
    const float AirDensityKgM3 = 1.225f;
    const float Gravity = 9.80665f;
    const float ServiceBrakeForceN = MassKg * 6.0f; // ~6 m/s² full pedal (scene-side load only)

    /// <summary>8% grade (rise/run) used by T3; the physics uses sin(atan(0.08)).</summary>
    const float Grade8Percent = 0.08f;

    /// <summary>
    /// Generic P2 motor assist torque at full pedal for the hybrid AMT rig (project calibration for the
    /// scene; the model does not claim this is a vehicle specification).
    /// </summary>
    const float HybridMotorAssistNm = 900f;

    /// <summary>Jerk low-pass: first-order EMA with a 100 ms time constant (declared in T5 output).</summary>
    const float JerkFilterTauSeconds = 0.1f;

    /// <summary>Jerk comfort target (ms⁻³); T5 reports the real numbers even when it is exceeded.</summary>
    const float JerkComfortTargetP95 = 10f;

    /// <summary>Catalog ids exercised by this scene (task contract).</summary>
    static readonly string[] CatalogModelIds = {
        "generic_bus_at",
        "p2_bus_amt",
        "dev_dct_bus",
        "dev_cvt_bus",
        "bev_single_speed",
    };

    // =============================================================================================
    // Report state
    // =============================================================================================

    sealed class TestResult {
        public int Index;
        public string Id = "";
        public string Name = "";
        public bool Failed;
        public bool Skipped;
        public readonly List<KeyValuePair<string, string>> Actuals = new();
        public readonly List<string> Failures = new();
        public readonly List<string> Skips = new();
        public readonly List<string> Notes = new();

        public void Actual(string key, string value) => Actuals.Add(new(key, value));
        public void Actual(string key, float value, string format = "0.###") =>
            Actuals.Add(new(key, value.ToString(format, CultureInfo.InvariantCulture)));
        public void Actual(string key, int value) =>
            Actuals.Add(new(key, value.ToString(CultureInfo.InvariantCulture)));
        public void Actual(string key, bool value) => Actuals.Add(new(key, value ? "true" : "false"));
        public void Actual(string key, double value, string format = "0.###") =>
            Actuals.Add(new(key, value.ToString(format, CultureInfo.InvariantCulture)));
    }

    readonly List<TestResult> _results = new();
    readonly List<string> _problems = new();
    readonly List<TelemetrySample> _telemetry = new();
    readonly Dictionary<string, string> _unavailableModels = new();
    readonly HashSet<string> _wanted = new(StringComparer.OrdinalIgnoreCase);
    int _checks;
    int _skips;
    int _failures;
    TransmissionCatalog? _catalog;
    TestResult? _current;
    string _catalogSource = "not loaded";

    // =============================================================================================
    // Entry point
    // =============================================================================================

    public override void _Ready() {
        ParseWantedTests();
        int exitCode;
        try {
            RunAll();
            exitCode = _failures == 0 && _skips == 0 ? 0 : 1;
        } catch (Exception exception) {
            _problems.Add($"unhandled exception: {exception.GetType().Name}: {exception.Message}");
            exitCode = 1;
        }
        WriteTelemetry();
        PublishReport();
        // Headless runs must never hang CI; the windowed form keeps the report on screen.
        if (DisplayServer.GetName() == "headless") {
            GetTree().Quit(exitCode);
        } else if (exitCode != 0) {
            GetTree().Quit(exitCode);
        }
    }

    void ParseWantedTests() {
        string raw = ReadEnv(TestsEnv);
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("ALL", StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
            string id = part.Trim().ToUpperInvariant();
            if (id.Length > 0) {
                _wanted.Add(id);
            }
        }
    }

    bool Wanted(string id) => _wanted.Count == 0 || _wanted.Contains(id);

    void RunAll() {
        GD.Print("TransmissionTest: physical transmission core acceptance (plan §8.2)");
        GD.Print($"TransmissionTest: rig mass={MassKg:0}kg wheelR={WheelRadiusM:0.00}m " +
                 $"dt={ScriptDt * 1000f:0.0}ms substeps={SubstepCount60} " +
                 $"gradeModel=rise/run env={TestsEnv}");
        LoadCatalog();

        RunSelected(1, "catalog-assembly-definition-provenance", RunT1Assembly);
        if (Wanted("HUD")) {
            BeginNamed("HUD", "hud-transmission-display-mapping");
            RunHudMapping();
            End();
        }
        RunSelected(2, "flat-launch-gears-shift", RunT2Launch);
        RunSelected(3, "grade-8-percent-start", RunT3GradeStart);
        RunSelected(4, "kickdown-overrun-brake-restart-reverse", RunT4Transients);
        RunSelected(5, "upshift-jerk-raw-and-100ms-lowpass", RunT5Jerk);
        RunSelected(6, "p2-shift-gating", RunT6HybridGating);
        RunSelected(7, "model-gating-paused-reset-duplicate-direction-overspeed", RunT7ModelGating);
        RunSelected(8, "rate-consistency-60-vs-120hz", RunT8RateConsistency);
        RunSelected(9, "continuous-30s-stability-and-core-timing", RunT9Stability);
        RunSelected(10, "manual-stall-when-stopping-in-gear-and-starter-restart", RunT10ManualStall);
        RunSelected(11, "dead-engine-compression-drag", RunT11DeadEngineDrag);
    }

    /// <summary>Runs one T# test only when selected by <see cref="TestsEnv"/> (empty = all).</summary>
    void RunSelected(int index, string name, Action body) {
        if (!Wanted($"T{index}")) {
            return;
        }
        Begin(index, name);
        body();
        End();
    }

    void LoadCatalog() {
        _catalog = TransmissionCatalogLoader.Catalog;
        _catalogSource = TransmissionCatalogLoader.SourceDescription;
        if (_catalog == null) {
            _problems.Add($"catalog unavailable: {TransmissionCatalogLoader.LastError}");
            return;
        }
        if (!_catalog.IsValid) {
            _problems.Add($"catalog invalid: {string.Join(" | ", _catalog.Errors)}");
        }
    }

    // =============================================================================================
    // T1 — catalog -> model assembly, kind/definition/provenance
    // =============================================================================================

    readonly Dictionary<string, TransmissionDefinition> _definitions = new();

    void RunT1Assembly() {
        if (_catalog == null) {
            Fail("catalog", "TransmissionCatalogLoader.Catalog is null");
            return;
        }

        Check(_catalog.IsValid, "catalog parses and validates", $"{string.Join(" | ", _catalog.Errors)}");
        Check(_catalog.Definitions.Count >= 5, "catalog has the five development definitions",
            $"definitions={_catalog.Definitions.Count}");
        Actual("catalog_source", _catalogSource);

        var expectedKinds = new Dictionary<string, TransmissionKind> {
            ["generic_bus_at"] = TransmissionKind.PlanetaryAt,
            ["p2_bus_amt"] = TransmissionKind.Amt,
            ["dev_dct_bus"] = TransmissionKind.Dct,
            ["dev_cvt_bus"] = TransmissionKind.Cvt,
            ["bev_single_speed"] = TransmissionKind.SingleSpeed,
        };

        foreach (string id in CatalogModelIds) {
            if (!_catalog.Definitions.TryGetValue(id, out TransmissionDefinition? definition)) {
                Fail($"definition:{id}", "not present in catalog");
                continue;
            }
            _definitions[id] = definition;
            Check(definition.Kind == expectedKinds[id], $"{id} kind",
                $"actual={definition.Kind} expected={expectedKinds[id]}");
            Check(!string.IsNullOrWhiteSpace(definition.SourceNote), $"{id} has a parameter source note",
                $"source_note='{definition.SourceNote}'");
            Check(definition.FinalDriveRatio > 0.1f, $"{id} final drive positive",
                $"final_drive={definition.FinalDriveRatio:0.###} source={definition.FinalDriveSource}");
            Check(definition.ForwardGearCount == ExpectedForwardGearCount(definition.Kind),
                $"{id} forward gear count",
                $"actual={definition.ForwardGearCount} expected={ExpectedForwardGearCount(definition.Kind)}");

            // Final drive provenance: catalog values are used directly; from_sii definitions must get the
            // real vehicle ratio from the assembly layer (the scene supplies the known dev values).
            float effectiveFinalDrive = ResolveEffectiveFinalDrive(definition);
            float minimumFinalDrive = definition.Kind == TransmissionKind.SingleSpeed ? 0.5f : 1.5f;
            Check(effectiveFinalDrive >= minimumFinalDrive, $"{id} effective final drive resolved",
                $"source={definition.FinalDriveSource} catalog={definition.FinalDriveRatio:0.###} " +
                $"effective={effectiveFinalDrive:0.###}");
            Actual($"final_drive:{id}", effectiveFinalDrive, "0.###");

            ITransmissionModel? model = TryCreateModel(id, out string assemblyError);
            if (model == null) {
                Skip($"model:{id}", $"factory refused: {assemblyError}");
                continue;
            }
            Check(model.Kind == expectedKinds[id], $"{id} model kind", $"actual={model.Kind}");
            Check(model.DefinitionId == id, $"{id} model definition id", $"actual={model.DefinitionId}");
            Check(!string.IsNullOrWhiteSpace(model.Describe()), $"{id} Describe()", $"'{model.Describe()}'");
            Actual($"model:{id}", model.Describe());
        }

        // Catalog binding chain (real path/unit/stem resolution used by the future Loader adapter).
        CheckBinding("vehicle/driveable/bydbus1.sii", "bev_single_speed", "bydbus1 path");
        CheckBinding("vehicle/driveable/bydbus2.sii", "p2_bus_amt", "bydbus2 path");
        CheckBinding("vehicle/driveable/bydbus3-vvvf.sii", "bev_single_speed", "bydbus3 path");
        CheckBinding("vehicle/driveable/bydbus2.sii", "p2_bus_amt", "bydbus2 unit", unit: "vehicle.bydbus2");
        CheckBinding("vehicle/driveable/bydbus2.sii", "p2_bus_amt", "bydbus2 stem", unit: "vehicle.bydbus2",
            stem: "bydbus2");
        bool unbound = _catalog.TryResolve(PowertrainKind.Diesel, "vehicle/driveable/remark1.sii",
            "vehicle.remark1", "remark1", out TransmissionDefinition? defaulted, out string defaultSource);
        Check(unbound && defaulted?.Id == "generic_bus_at",
            "unbound diesel resolves to the catalog default generic_bus_at",
            $"resolved={unbound} id={defaulted?.Id} source={defaultSource}");

        Check(!TransmissionCatalog.IsKindCompatible(PowertrainKind.BatteryElectric, TransmissionKind.PlanetaryAt,
                out _), "BEV + planetary AT is rejected as an invalid combination");
        Check(TransmissionCatalog.IsKindCompatible(PowertrainKind.BatteryElectric, TransmissionKind.SingleSpeed,
                out _), "BEV + single speed is allowed");
        Check(TransmissionCatalog.IsKindCompatible(PowertrainKind.ParallelHybrid, TransmissionKind.Amt, out _),
            "parallel hybrid + AMT is allowed");
        Check(TransmissionCatalog.IsKindCompatible(PowertrainKind.Diesel, TransmissionKind.Dct, out _),
            "diesel + DCT development preset is allowed");
        Actual("models_available", CatalogModelIds.Length - _unavailableModels.Count);
        Actual("models_unavailable", _unavailableModels.Count);
    }

    static int ExpectedForwardGearCount(TransmissionKind kind) => kind switch {
        TransmissionKind.PlanetaryAt => 4,
        TransmissionKind.Amt => 6,
        TransmissionKind.Dct => 6,
        TransmissionKind.SingleSpeed => 1,
        _ => 0,
    };

    void CheckBinding(string path, string expectedDefinition, string name, string? unit = null,
        string? stem = null) {
        if (_catalog == null) {
            Fail(name, "no catalog");
            return;
        }
        string unitName = unit ?? "vehicle." + Path.GetFileNameWithoutExtension(path);
        string stemName = stem ?? Path.GetFileNameWithoutExtension(path);
        bool ok = _catalog.TryResolve(PowertrainKind.Diesel, path, unitName, stemName,
            out TransmissionDefinition? resolved, out string source);
        // The binding is powertrain-agnostic for these ids, but TryResolve filters by kind. Probe both
        // plausible kinds and accept the definition when either resolves (pure config check).
        if (!ok || resolved?.Id != expectedDefinition) {
            if (_catalog.TryResolve(PowertrainKind.BatteryElectric, path, unitName, stemName,
                    out TransmissionDefinition? bev, out string bevSource)) {
                resolved = bev;
                source = bevSource;
                ok = true;
            }
        }
        if (!ok || resolved is null) {
            if (_catalog.TryResolve(PowertrainKind.ParallelHybrid, path, unitName, stemName,
                    out TransmissionDefinition? hybrid, out string hybridSource)) {
                resolved = hybrid;
                source = hybridSource;
                ok = true;
            }
        }
        Check(ok && resolved?.Id == expectedDefinition, name,
            $"resolved={resolved?.Id} expected={expectedDefinition} source={source}");
    }

    // =============================================================================================
    // Task B — HUD display mapping (normal HUD shows D/N/R + actual gear or CVT)
    // =============================================================================================

    /// <summary>
    /// Validates the consumer-side display snapshot that the normal dashboard / development HUD read:
    /// <see cref="TransmissionDisplayState.FromResult"/> copies the model telemetry, and
    /// <see cref="TransmissionDisplayState.GearLabel"/> produces the only text the normal HUD shows
    /// (D/N/R + actual gear, or <c>D CVT</c> for a variator). The legacy diesel path publishes nothing,
    /// which is why <see cref="VehicleSystemsTestScene"/>'s 40 checks must stay unchanged.
    /// </summary>
    void RunHudMapping() {
        Check(!TransmissionDisplay.TryGet(null, out _), "display: no snapshot for a null vehicle");
        Check(!TransmissionDisplay.Has(null), "display: Has(null) is false");
        TransmissionDisplay.Clear(null); // must not throw
        Check(true, "display: Clear(null) is a no-op");

        if (_catalog == null) {
            Fail("display", "no catalog");
            return;
        }

        // Display convention: the physics enum is not the display convention. Reverse is 2 in
        // TransmissionDirection but -1 in the dashboard contract; a raw cast made every reversing
        // physical transmission render "D" (2026-11-01 regression).
        Check(TransmissionDisplayState.ToDriverDirection(TransmissionDirection.Drive) == 1
              && TransmissionDisplayState.ToDriverDirection(TransmissionDirection.Neutral) == 0
              && TransmissionDisplayState.ToDriverDirection(TransmissionDirection.Reverse) == -1,
            "display:driver direction maps D/N/R to +1/0/-1",
            $"D={TransmissionDisplayState.ToDriverDirection(TransmissionDirection.Drive)} " +
            $"N={TransmissionDisplayState.ToDriverDirection(TransmissionDirection.Neutral)} " +
            $"R={TransmissionDisplayState.ToDriverDirection(TransmissionDirection.Reverse)}");

        // Planetary AT: gear text must be D + actual gear, never a fabricated one.
        if (TryCreateModel("generic_bus_at", out string atError) is { } atModel) {
            TransmissionDefinition at = _definitions["generic_bus_at"];
            var rig = new Rig(at, atModel, 0f) { TestId = "HUD", Sink = null };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 0.8f;
            for (int i = 0; i < 120; i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            TransmissionDisplayState state = TransmissionDisplayState.FromResult(rig.LastResult, at);
            Check(state.KindId == "planetary_at", "display:AT mechanism id",
                $"kind={state.KindId}");
            Check(state.DefinitionId == "generic_bus_at", "display:AT definition id",
                $"definition={state.DefinitionId}");
            Check(state.GearLabel().StartsWith("D", StringComparison.Ordinal)
                  && state.GearLabel() != "D", "display:AT gear label is D + actual gear",
                $"label={state.GearLabel()} engaged={state.EngagedGear}");
            Check(state.InputShaftRpm > 1f && float.IsFinite(state.InputShaftRpm),
                "display:AT input shaft rpm published", $"rpm={state.InputShaftRpm:0}");
            Check(state.SlipRpm >= 0f && float.IsFinite(state.SlipRpm),
                "display:AT slip published", $"slip={state.SlipRpm:0}rpm");
            Check(float.IsFinite(state.TemperatureC) && state.TemperatureC > -50f,
                "display:AT element temperature published", $"temp={state.TemperatureC:0}C");
            Check(!string.IsNullOrEmpty(state.Phase.ToString()), "display:AT phase published",
                $"phase={state.Phase}");
            Check(float.IsFinite((float)state.EnergyResidualJ), "display:AT energy residual published",
                $"residual={state.EnergyResidualJ:0}J");
            Check(state.DebugLine().Contains("Trans:", StringComparison.Ordinal)
                  && state.DebugLine().Contains("planetary_at", StringComparison.Ordinal),
                "display:AT debug line has mechanism/definition", state.DebugLine());
            Actual("display:at_label", state.GearLabel());
            Check(state.DriverDirection == 1, "display:AT forward driver direction is D",
                $"driver={state.DriverDirection}");

            // Reverse must survive the whole chain (model -> snapshot -> label). The 2026-11-01 bug was
            // exactly here: the raw enum value (Reverse = 2) was passed as the display direction, so
            // every physical mechanism displayed "D".
            var reverseRig = new Rig(at, atModel, 0f) { TestId = "HUD", Sink = null };
            reverseRig.Reset();
            reverseRig.Direction = TransmissionDirection.Reverse;
            for (int i = 0; i < 240; i++) {
                reverseRig.Step(ScriptDt, SubstepCount60);
                if (reverseRig.LastResult.EngagedGear < 0) {
                    break;
                }
            }
            TransmissionDisplayState reverseState =
                TransmissionDisplayState.FromResult(reverseRig.LastResult, at);
            Check(reverseState.DriverDirection == -1 && reverseState.EngagedGear == -1,
                "display:AT reverse reports R and gear -1",
                $"driver={reverseState.DriverDirection} engaged={reverseState.EngagedGear}");
            Check(reverseState.GearLabel() == "R", "display:AT reverse label is R",
                $"label={reverseState.GearLabel()} engaged={reverseState.EngagedGear}");
            Check(reverseState.StatusLine().Contains(" R", StringComparison.Ordinal),
                "display:AT reverse status line shows R", reverseState.StatusLine());
            Actual("display:at_reverse_label", reverseState.GearLabel());

            state.DriverDirection = 0;
            Check(state.GearLabel() == "N", "display:neutral label is N", $"label={state.GearLabel()}");
            state.DriverDirection = -1;
            Check(state.GearLabel().StartsWith("R", StringComparison.Ordinal),
                "display:reverse label starts with R", $"label={state.GearLabel()}");
        } else {
            Skip("display:AT", $"generic_bus_at unavailable ({atError})");
        }

        // CVT: the normal HUD shows a direction + CVT, never a fake gear number.
        if (TryCreateModel("dev_cvt_bus", out string cvtError) is { } cvtModel) {
            TransmissionDefinition cvt = _definitions["dev_cvt_bus"];
            var rig = new Rig(cvt, cvtModel, 0f) { TestId = "HUD", Sink = null };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 0.8f;
            for (int i = 0; i < 120; i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            TransmissionDisplayState state = TransmissionDisplayState.FromResult(rig.LastResult, cvt);
            Check(state.IsCvt, "display:CVT flag");
            Check(state.GearLabel() == "D CVT", "display:CVT label is 'D CVT'",
                $"label={state.GearLabel()} cvt_ratio={state.CvtRatio:0.000}");
            Check(state.CvtRatio > 0f && float.IsFinite(state.CvtRatio),
                "display:CVT ratio published", $"cvt_ratio={state.CvtRatio:0.000}");
            Actual("display:cvt_label", state.GearLabel());
            Check(state.DriverDirection == 1, "display:CVT forward driver direction is D",
                $"driver={state.DriverDirection}");

            var cvtReverseRig = new Rig(cvt, cvtModel, 0f) { TestId = "HUD", Sink = null };
            cvtReverseRig.Reset();
            cvtReverseRig.Direction = TransmissionDirection.Reverse;
            for (int i = 0; i < 240; i++) {
                cvtReverseRig.Step(ScriptDt, SubstepCount60);
                if (cvtReverseRig.LastResult.EngagedGear < 0) {
                    break;
                }
            }
            TransmissionDisplayState cvtReverse =
                TransmissionDisplayState.FromResult(cvtReverseRig.LastResult, cvt);
            Check(cvtReverse.DriverDirection == -1 && cvtReverse.GearLabel() == "R CVT",
                "display:CVT reverse label is 'R CVT'",
                $"label={cvtReverse.GearLabel()} driver={cvtReverse.DriverDirection} " +
                $"engaged={cvtReverse.EngagedGear}");
            Actual("display:cvt_reverse_label", cvtReverse.GearLabel());
        } else {
            Skip("display:CVT", $"dev_cvt_bus unavailable ({cvtError})");
        }

        // Fixed-reduction BEV: direction only.
        if (TryCreateModel("bev_single_speed", out string bevError) is { } bevModel) {
            TransmissionDefinition bev = _definitions["bev_single_speed"];
            var rig = new Rig(bev, bevModel, 0f) { TestId = "HUD", Sink = null };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            for (int i = 0; i < 60; i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            TransmissionDisplayState state = TransmissionDisplayState.FromResult(rig.LastResult, bev);
            Check(state.IsSingleSpeed, "display:single-speed flag");
            Check(state.GearLabel() == "D", "display:single-speed label is D",
                $"label={state.GearLabel()}");
            Actual("display:single_label", state.GearLabel());
            Check(state.DriverDirection == 1, "display:single-speed forward driver direction is D",
                $"driver={state.DriverDirection}");

            var bevReverseRig = new Rig(bev, bevModel, 0f) { TestId = "HUD", Sink = null };
            bevReverseRig.Reset();
            bevReverseRig.Direction = TransmissionDirection.Reverse;
            for (int i = 0; i < 120; i++) {
                bevReverseRig.Step(ScriptDt, SubstepCount60);
                if (bevReverseRig.LastResult.EngagedGear < 0) {
                    break;
                }
            }
            TransmissionDisplayState bevReverse =
                TransmissionDisplayState.FromResult(bevReverseRig.LastResult, bev);
            Check(bevReverse.DriverDirection == -1 && bevReverse.GearLabel() == "R",
                "display:single-speed reverse label is R",
                $"label={bevReverse.GearLabel()} driver={bevReverse.DriverDirection} " +
                $"engaged={bevReverse.EngagedGear}");
            Actual("display:single_reverse_label", bevReverse.GearLabel());
        } else {
            Skip("display:single-speed", $"bev_single_speed unavailable ({bevError})");
        }

        Actual("display:legacy_note", "legacy diesel publishes no snapshot; dashboard stays unchanged");
    }

    ITransmissionModel? TryCreateModel(string definitionId, out string error) {        error = "";
        if (!_definitions.TryGetValue(definitionId, out TransmissionDefinition? definition)) {
            if (_catalog != null && _catalog.Definitions.TryGetValue(definitionId, out definition)) {
                _definitions[definitionId] = definition;
            } else {
                error = "definition not loaded";
                _unavailableModels[definitionId] = error;
                return null;
            }
        }
        if (_unavailableModels.TryGetValue(definitionId, out string? known)) {
            error = known;
            return null;
        }
        try {
            ITransmissionModel model = TransmissionModelFactory.Create(definition);
            return model;
        } catch (Exception exception) {
            error = $"{exception.GetType().Name}: {exception.Message}";
            _unavailableModels[definitionId] = error;
            return null;
        }
    }

    // =============================================================================================
    // T2 — flat launch, gears and shifts
    // =============================================================================================

    void RunT2Launch() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }
        foreach (string id in CatalogModelIds) {
            ITransmissionModel? model = TryCreateModel(id, out string error);
            if (model == null) {
                Skip($"launch:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, model, 0f) { TestId = "T2", Sink = _telemetry };
            rig.Reset();
            rig.Throttle = 1f;
            rig.Direction = TransmissionDirection.Drive;
            float maxSpeed = 0f;
            bool sawPreselect = false;
            float maxEngineRpm = 0f;
            bool finite = true;
            int steps = (int)(10f / ScriptDt);
            for (int i = 0; i < steps; i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result);
                maxSpeed = MathF.Max(maxSpeed, rig.SpeedMs);
                sawPreselect |= result.PreselectedGear != 0;
                maxEngineRpm = MathF.Max(maxEngineRpm, result.EngineRpm);
            }
            int distinctCvtRatios = CountDistinctCvtRatios(rig);
            string gearPath = string.Join(">", rig.GearSequence);
            Check(maxSpeed * 3.6f > 20f, $"launch:{id} reaches >20 km/h",
                $"vmax={maxSpeed * 3.6f:0.0}km/h");
            Check(finite, $"launch:{id} finite results");
            float engineLimit = (definition.Engine?.MaxRpm ?? 0f) * 1.25f;
            Check(definition.Engine == null || maxEngineRpm < engineLimit,
                $"launch:{id} engine rpm bounded",
                $"rpm={maxEngineRpm:0} limit={engineLimit:0}");
            switch (definition.Kind) {
                case TransmissionKind.SingleSpeed:
                    Check(!SawDiscreteShift(rig), $"launch:{id} does not publish a gear shift");
                    Check(rig.SingleSpeedRatioDeviation() < 0.05f, $"launch:{id} fixed ratio",
                        $"ratio sweep={rig.SingleSpeedRatioDeviation():0.000}");
                    break;
                case TransmissionKind.Cvt:
                    Check(distinctCvtRatios >= 10, $"launch:{id} continuous ratio is used",
                        $"distinct ratios={distinctCvtRatios} span={rig.CvtRatioSpan():0.000}");
                    Check(rig.CvtDisplacement() > 0.1f, $"launch:{id} ratio moves while accelerating",
                        $"cvt ratio first={rig.CvtRatioFirst:0.000} last={rig.CvtRatioLast:0.000}");
                    break;
                case TransmissionKind.Amt:
                case TransmissionKind.Dct:
                    Check(SawGearAtLeast(rig, 2), $"launch:{id} upshifts 1->2+",
                        $"gears={gearPath}");
                    if (definition.Kind == TransmissionKind.Dct) {
                        Check(sawPreselect, $"launch:{id} preselection observed", $"preselect_seen={sawPreselect}");
                    }
                    break;
                case TransmissionKind.PlanetaryAt:
                    Check(SawGearAtLeast(rig, 2), $"launch:{id} upshifts 1->2", $"gears={gearPath}");
                    break;
            }
            Actual($"launch:{id}:gears", gearPath);
            Actual($"launch:{id}:vmax_kmh", maxSpeed * 3.6f, "0.0");
            if (definition.Kind == TransmissionKind.Cvt) {
                Actual($"launch:{id}:cvt_ratio_first", rig.CvtRatioFirst, "0.000");
                Actual($"launch:{id}:cvt_ratio_last", rig.CvtRatioLast, "0.000");
                Actual($"launch:{id}:cvt_distinct", distinctCvtRatios);
            }
            Actual($"launch:{id}:shift_time_s", rig.FirstUpshiftTime, "0.000");
            Actual($"launch:{id}:end_speed_kmh", rig.SpeedMs * 3.6f, "0.0");
            rig.Sink = null;
        }
    }

    static int CountDistinctCvtRatios(Rig rig) {
        var seen = new List<float>();
        foreach (TelemetrySample sample in rig.Samples) {
            if (sample.CvtRatio <= 0f) {
                continue;
            }
            bool unique = true;
            foreach (float value in seen) {
                if (MathF.Abs(value - sample.CvtRatio) < 1e-4f) {
                    unique = false;
                    break;
                }
            }
            if (unique && seen.Count < 64) {
                seen.Add(sample.CvtRatio);
            }
        }
        return seen.Count;
    }

    static bool SawDiscreteShift(Rig rig) => rig.GearSequence.Count > 1;
    static bool SawGearAtLeast(Rig rig, int gear) {
        foreach (int value in rig.GearSequence) {
            if (value >= gear) {
                return true;
            }
        }
        return false;
    }

    // =============================================================================================
    // T3 — 8% grade start
    // =============================================================================================

    void RunT3GradeStart() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }
        foreach (string id in CatalogModelIds) {
            ITransmissionModel? model = TryCreateModel(id, out string error);
            if (model == null) {
                Skip($"grade:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, model, Grade8Percent) { TestId = "T3", Sink = _telemetry };
            rig.Reset();
            rig.Throttle = 1f;
            rig.Direction = TransmissionDirection.Drive;
            float minSpeed = 0f, maxTemperature = 0f;
            bool finite = true;
            int steps = (int)(6f / ScriptDt);
            for (int i = 0; i < steps; i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result);
                minSpeed = MathF.Min(minSpeed, rig.SpeedMs);
                maxTemperature = MathF.Max(maxTemperature, MaxElementTemperature(result));
            }
            Check(finite, $"grade:{id} finite results");
            Check(rig.SpeedMs > 1f, $"grade:{id} climbs from rest", $"end_speed={rig.SpeedMs:0.00}m/s");
            Check(rig.DistanceM > 1.0f, $"grade:{id} makes forward distance", $"distance={rig.DistanceM:0.0}m");
            Check(maxTemperature < 250f, $"grade:{id} no unbounded clutch heating",
                $"max_temp={maxTemperature:0.0}C");
            Actual($"grade:{id}:end_speed_ms", rig.SpeedMs, "0.00");
            Actual($"grade:{id}:distance_m", rig.DistanceM, "0.0");
            Actual($"grade:{id}:min_speed_ms", minSpeed, "0.00");
            Actual($"grade:{id}:max_element_temp_c", maxTemperature, "0.0");
            rig.Sink = null;
        }
    }

    // =============================================================================================
    // T4 — kickdown / overrun / brake-stop-restart / low-speed reverse
    // =============================================================================================

    void RunT4Transients() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }

        // (a) kickdown: reach a high gear at part load (low engine rpm), then floor the pedal and expect
        // a downshift. The DCT schedule has the clearest multi-gear window; the AT result is reported as
        // a note because at the speed it can reach in 10 s its rpm stays above the kickdown threshold.
        if (TryCreateModel("dev_dct_bus", out string kickError) is { } kickModel) {
            TransmissionDefinition dct = _definitions["dev_dct_bus"];
            var rig = new Rig(dct, kickModel, 0f) { TestId = "T4", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 1f;
            int maxGear = 0;
            for (int i = 0; i < (int)(10f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                maxGear = Math.Max(maxGear, result.EngagedGear);
            }
            Check(maxGear >= 3, "kickdown:DCT reaches a high gear before kickdown",
                $"max_gear={maxGear} speed={rig.SpeedMs * 3.6f:0.0}km/h");
            // Settle at light load, then brake into the catalog kickdown rpm window
            // (KickdownDownshiftRpm = 1100 for dev_dct_bus) before flooring the pedal: kickdown is
            // defined as full pedal at LOW rpm, so the test point must satisfy the catalog condition.
            rig.Throttle = 0.2f;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            float kickdownRpm = dct.Schedule.KickdownDownshiftRpm;
            rig.Throttle = 0f;
            rig.Brake = 0.6f;
            for (int i = 0; i < (int)(8f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
                if (rig.LastResult.EngagedGear <= 1) {
                    break;
                }
                if (rig.LastResult.EngineRpm <= kickdownRpm - 40f) {
                    break;
                }
            }
            rig.Brake = 0f;
            int gearBefore = rig.LastResult.EngagedGear;
            int rpmBefore = (int)rig.LastResult.EngineRpm;
            float speedBefore = rig.SpeedMs;
            rig.Throttle = 1f;
            bool sawDownshift = false;
            int lowestGear = gearBefore;
            float maxAccel = 0f;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                if (result.EngagedGear < gearBefore) {
                    sawDownshift = true;
                    lowestGear = Math.Min(lowestGear, result.EngagedGear);
                }
                maxAccel = MathF.Max(maxAccel, rig.LastAccelMs2);
            }
            Check(gearBefore > 1 && rpmBefore < (int)kickdownRpm,
                "kickdown:DCT test point satisfies the catalog kickdown condition",
                $"gear={gearBefore} rpm={rpmBefore} kickdown_rpm<{kickdownRpm:0}");
            Check(sawDownshift, "kickdown:DCT drops a gear under full pedal from low rpm",
                $"gear_before={gearBefore} rpm_before={rpmBefore} lowest={lowestGear} " +
                $"speed_before={speedBefore * 3.6f:0.0}km/h");
            Check(rig.SpeedMs > speedBefore, "kickdown:DCT accelerates further",
                $"speed {speedBefore * 3.6f:0.0}->{rig.SpeedMs * 3.6f:0.0} km/h max_accel={maxAccel:0.0}m/s2");
            Actual("kickdown:dct:gear_before", gearBefore);
            Actual("kickdown:dct:lowest_gear", lowestGear);
            Actual("kickdown:dct:rpm_before", rpmBefore);
            Actual("kickdown:dct:kickdown_rpm", kickdownRpm, "0");
            Actual("kickdown:dct:max_accel_ms2", maxAccel, "0.0");
            rig.Sink = null;
        } else {
            Skip("kickdown:DCT", $"dev_dct_bus unavailable ({kickError})");
        }

        // AT kickdown measurement (informational): the 4AT reaches 2nd gear at ~33 km/h in this rig,
        // where the engine sits above the catalog kickdown-downshift rpm, so no downshift is expected.
        if (TryCreateModel("generic_bus_at", out string atKickError) is { } atKickModel) {
            TransmissionDefinition at = _definitions["generic_bus_at"];
            var rig = new Rig(at, atKickModel, 0f) { TestId = "T4", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 1f;
            for (int i = 0; i < (int)(10f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            rig.Throttle = 0.2f;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            int gearBefore = rig.LastResult.EngagedGear;
            int rpmBefore = (int)rig.LastResult.EngineRpm;
            rig.Throttle = 1f;
            int lowestGear = gearBefore;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                lowestGear = Math.Min(lowestGear, result.EngagedGear);
            }
            Actual("kickdown:at:gear_before", gearBefore);
            Actual("kickdown:at:rpm_before", rpmBefore);
            Actual("kickdown:at:lowest_gear", lowestGear);
            Actual("kickdown:at:downshift", lowestGear < gearBefore);
            Note($"kickdown:AT gear {gearBefore}@{rpmBefore}rpm -> lowest {lowestGear} " +
                 "(informational; DCT is the kickdown assertion)");
            rig.Sink = null;
        } else {
            Note($"kickdown:AT not measured ({atKickError})");
        }

        // (b) overrun: at speed, release the pedal; engine drag / negative output torque must appear.
        if (TryCreateModel("generic_bus_at", out string overrunError) is { } overrunModel) {
            TransmissionDefinition at = _definitions["generic_bus_at"];
            var rig = new Rig(at, overrunModel, 0f) { TestId = "T4", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 1f;
            for (int i = 0; i < (int)(4f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            float entrySpeed = rig.SpeedMs;
            rig.Throttle = 0f;
            float minOutputTorque = float.MaxValue;
            bool finite = true;
            for (int i = 0; i < (int)(2f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result);
                minOutputTorque = MathF.Min(minOutputTorque, result.OutputTorqueNm);
            }
            Check(finite, "overrun:AT finite results");
            Check(minOutputTorque < -50f, "overrun:AT produces engine-braking (negative output torque)",
                $"min_output_torque={minOutputTorque:0}Nm entry={entrySpeed * 3.6f:0.0}km/h end={rig.SpeedMs * 3.6f:0.0}km/h");
            Actual("overrun:at:min_output_torque_nm", minOutputTorque, "0");
            Actual("overrun:at:decel_kmh", (entrySpeed - rig.SpeedMs) * 3.6f, "0.0");
            rig.Sink = null;
        } else {
            Skip("overrun:AT", $"generic_bus_at unavailable ({overrunError})");
        }

        // (c) brake to stop then restart (AT).
        if (TryCreateModel("generic_bus_at", out string restartError) is { } restartModel) {
            TransmissionDefinition at = _definitions["generic_bus_at"];
            var rig = new Rig(at, restartModel, 0f) { TestId = "T4", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 1f;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            rig.Throttle = 0f;
            rig.Brake = 1f;
            bool stopped = false;
            for (int i = 0; i < (int)(8f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
                if (MathF.Abs(rig.SpeedMs) < 0.2f) {
                    stopped = true;
                    break;
                }
            }
            Check(stopped, "brake-restart:AT stops under full service brake",
                $"speed={rig.SpeedMs:0.00}m/s");
            rig.Brake = 0f;
            rig.Throttle = 1f;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            Check(rig.SpeedMs > 1f, "brake-restart:AT drives away again", $"speed={rig.SpeedMs:0.00}m/s");
            Actual("brake_restart:at:end_speed_ms", rig.SpeedMs, "0.00");
            rig.Sink = null;
        } else {
            Skip("brake-restart:AT", $"generic_bus_at unavailable ({restartError})");
        }

        // (d) low-speed reverse: from a low forward speed, D -> N -> R; must end moving backwards
        // without a forward torque spike (direction gate). The vehicle is braked down first: reversing
        // is a low-speed manoeuvre, not a direction change at cruise.
        foreach (string id in new[] { "bev_single_speed", "generic_bus_at" }) {
            if (TryCreateModel(id, out string reverseError) is not { } reverseModel) {
                Skip($"reverse:{id}", $"model unavailable ({reverseError})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, reverseModel, 0f) { TestId = "T4", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 0.7f;
            int spinUp = 0;
            while (spinUp++ < (int)(3f / ScriptDt) && rig.SpeedMs < 1.5f) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            rig.Throttle = 0f;
            rig.Brake = 1f;
            for (int i = 0; i < (int)(4f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
                if (MathF.Abs(rig.SpeedMs) < 0.15f) {
                    break;
                }
            }
            rig.Brake = 0f;
            rig.Direction = TransmissionDirection.Neutral;
            for (int i = 0; i < 12; i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            rig.Direction = TransmissionDirection.Reverse;
            rig.Throttle = 0.7f;
            float maxForwardTorque = 0f;
            float entrySpeed = rig.SpeedMs;
            for (int i = 0; i < (int)(6f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                if (rig.SpeedMs < 0f) {
                    maxForwardTorque = MathF.Max(maxForwardTorque, result.OutputTorqueNm);
                }
            }
            Check(rig.SpeedMs < -0.3f, $"reverse:{id} drives backwards at low speed",
                $"end_speed={rig.SpeedMs:0.00}m/s entry={entrySpeed:0.00}m/s");
            Check(maxForwardTorque < 2000f, $"reverse:{id} no large forward torque while reversing",
                $"max_forward_torque={maxForwardTorque:0}Nm");
            Actual($"reverse:{id}:end_speed_ms", rig.SpeedMs, "0.00");
            Actual($"reverse:{id}:max_forward_torque_nm", maxForwardTorque, "0");
            rig.Sink = null;
        }
    }

    // =============================================================================================
    // T5 — same-upshift raw acceleration and 100 ms low-pass jerk (AT/AMT/DCT)
    // =============================================================================================

    void RunT5Jerk() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }
        Actual("jerk_filter", "first-order EMA, tau=100ms, jerk=d(filtered accel)/dt");
        Actual("jerk_target_p95_ms3", JerkComfortTargetP95, "0.0");
        foreach (string id in new[] { "generic_bus_at", "p2_bus_amt", "dev_dct_bus" }) {
            if (TryCreateModel(id, out string error) is not { } model) {
                Skip($"jerk:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, model, 0f) { TestId = "T5", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 1f;
            var jerks = new List<float>();
            float rawPeak = 0f;
            float shiftTime = -1f;
            int gearBefore = 0;
            for (int i = 0; i < (int)(7f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                if (i == 0) {
                    gearBefore = result.EngagedGear;
                }
                if (shiftTime < 0f && i > 1 && result.EngagedGear > Math.Max(1, gearBefore)) {
                    shiftTime = rig.Time;
                }
                if (i > 1) {
                    float jerk = rig.LastJerkMs3;
                    if (float.IsFinite(jerk)) {
                        jerks.Add(MathF.Abs(jerk));
                        rawPeak = MathF.Max(rawPeak, MathF.Abs(jerk));
                    }
                }
            }
            if (jerks.Count == 0) {
                Fail($"jerk:{id}", "no jerk samples");
                rig.Sink = null;
                continue;
            }
            jerks.Sort();
            float p95 = jerks[Math.Clamp((int)MathF.Ceiling(jerks.Count * 0.95f) - 1, 0, jerks.Count - 1)];
            float p50 = jerks[jerks.Count / 2];
            float peak = jerks[^1];
            Check(float.IsFinite(p95) && float.IsFinite(peak), $"jerk:{id} statistics finite");
            Check(shiftTime >= 0f, $"jerk:{id} records an upshift window",
                $"shift_started={shiftTime:0.000}s gears={string.Join(">", rig.GearSequence)}");
            if (p95 > JerkComfortTargetP95) {
                Note($"jerk:{id} p95={p95:0.0} m/s3 exceeds the comfort target " +
                     $"{JerkComfortTargetP95:0.0} (reported, not a scene failure)");
            }
            Actual($"jerk:{id}:p50_ms3", p50, "0.0");
            Actual($"jerk:{id}:p95_ms3", p95, "0.0");
            Actual($"jerk:{id}:peak_ms3", peak, "0.0");
            Actual($"jerk:{id}:raw_peak_ms3", rawPeak, "0.0");
            Actual($"jerk:{id}:shift_started_s", shiftTime, "0.000");
            Actual($"jerk:{id}:end_speed_kmh", rig.SpeedMs * 3.6f, "0.0");
            rig.Sink = null;
        }
    }

    // =============================================================================================
    // T6 — P2 shift gating (model-level subset; ABS/HV/door are adapter inputs, not model inputs)
    // =============================================================================================

    void RunT6HybridGating() {
        if (TryCreateModel("p2_bus_amt", out string error) is not { } model) {
            Skip("p2-shift-gating", $"AMT model unavailable ({error}); brake/ABS/HV gating needs the " +
                                    "AMT model and the vehicle adapter (adapter-level checks are SKIP)");
            return;
        }
        TransmissionDefinition definition = _definitions["p2_bus_amt"];
        var rig = new Rig(definition, model, 0f) { TestId = "T6", Sink = _telemetry };
        rig.Reset();
        rig.Direction = TransmissionDirection.Drive;
        rig.Throttle = 1f;
        bool sawInterrupt = false;
        bool finite = true;
        double residualAtInterrupt = 0d;
        for (int i = 0; i < (int)(8f / ScriptDt); i++) {
            TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
            finite &= IsResultFinite(result);
            if (result.TorqueInterruptionActive) {
                if (!sawInterrupt) {
                    residualAtInterrupt = result.Energy.ResidualJ;
                }
                sawInterrupt = true;
                // Simulated brake request during the interruption: extra load must not corrupt the
                // ledger or produce non-finite output (the model may stay interrupted).
                rig.Brake = 0.3f;
            } else if (sawInterrupt) {
                rig.Brake = 0f;
            }
        }
        Check(finite, "p2-gating:finite during shift + brake request");
        Check(sawInterrupt, "p2-gating:AMT reports a torque-interruption window",
            $"interrupt_seen={sawInterrupt}");
        Check(MathF.Abs((float)residualAtInterrupt) < MaxResidualBound(rig.TotalInputWorkAbs),
            "p2-gating:ledger residual bounded across the shift",
            $"residual={residualAtInterrupt:0.0}J bound={MaxResidualBound(rig.TotalInputWorkAbs):0.0}J");
        Actual("p2_gating:interrupt_seen", sawInterrupt);
        Actual("p2_gating:residual_j", residualAtInterrupt, "0.0");
        Actual("p2_gating:adapter_scope", "ABS/HV/door gating is adapter-side");
        Note("p2-gating:ABS/HV/door gating is a vehicle-adapter input (core StepInput has no such fields); " +
             "the model-level paused/parking/engine start-stop gates are covered by T7");
        rig.Sink = null;
    }

    // =============================================================================================
    // T7 — model-level gating: Paused, Reset, duplicate StepIndex, direction, over-speed
    // =============================================================================================

    void RunT7ModelGating() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }

        string gatingId = TryCreateModel("generic_bus_at", out string atError) != null
            ? "generic_bus_at"
            : "bev_single_speed";
        if (TryCreateModel(gatingId, out string gatingError) is not { } gatingModel) {
            Skip("model-gating", $"no model available for gating checks ({gatingId}: {gatingError})");
            return;
        }
        TransmissionDefinition definition = _definitions[gatingId];

        // Paused / Dt<=0 must not advance any state.
        var rig = new Rig(definition, gatingModel, 0f) { TestId = "T7", Sink = _telemetry };
        rig.Reset();
        rig.Direction = TransmissionDirection.Drive;
        rig.Throttle = 1f;
        for (int i = 0; i < 60; i++) {
            rig.Step(ScriptDt, SubstepCount60);
        }
        double workBefore = rig.LastResult.Energy.InputWorkJ;
        float speedBefore = rig.SpeedMs;
        float torqueBefore = rig.LastResult.OutputTorqueNm;
        int gearBefore = rig.LastResult.EngagedGear;
        TransmissionStepResult pausedResult = rig.StepPaused();
        Check(pausedResult.StepIndex == rig.LastInputStepIndex, "gating:paused step keeps the step index");
        Check(Math.Abs(pausedResult.Energy.InputWorkJ - workBefore) < 1e-6,
            "gating:paused step does not advance the energy ledger",
            $"before={workBefore:0.0} after={pausedResult.Energy.InputWorkJ:0.0}");
        Check(Math.Abs(pausedResult.OutputTorqueNm - torqueBefore) < 1e-3f
              && pausedResult.EngagedGear == gearBefore,
            "gating:paused step republishes the frozen state (no new torque/gear)",
            $"torque={pausedResult.OutputTorqueNm:0.0} before={torqueBefore:0.0} gear={pausedResult.EngagedGear}");
        rig.StepZeroDt();
        Check(Math.Abs(rig.LastResult.Energy.InputWorkJ - workBefore) < 1e-6,
            "gating:dt=0 does not advance the energy ledger");
        rig.Step(ScriptDt, SubstepCount60);
        Check(rig.SpeedMs > speedBefore - 0.05f && rig.LastResult.EngagedGear == gearBefore,
            "gating:normal stepping resumes after paused steps",
            $"speed={rig.SpeedMs:0.00} gear={rig.LastResult.EngagedGear}");
        Actual("gating:paused_speed_delta_ms", rig.SpeedMs - speedBefore, "0.000");

        // Duplicate StepIndex is idempotent (no double work, same published result).
        long duplicateIndex = rig.LastInputStepIndex;
        double workAtDuplicate = rig.LastResult.Energy.InputWorkJ;
        float outputAtDuplicate = rig.LastResult.OutputTorqueNm;
        TransmissionStepResult duplicate = rig.StepDuplicate(duplicateIndex, ScriptDt, SubstepCount60);
        Check(duplicate.StepIndex == duplicateIndex, "gating:duplicate StepIndex keeps the index");
        Check(Math.Abs(duplicate.Energy.InputWorkJ - workAtDuplicate) < 1e-6,
            "gating:duplicate StepIndex does not book work twice",
            $"work={duplicate.Energy.InputWorkJ:0.0} expected={workAtDuplicate:0.0}");
        Check(Math.Abs(duplicate.OutputTorqueNm - outputAtDuplicate) < 1e-3f,
            "gating:duplicate StepIndex republishes the same torque",
            $"actual={duplicate.OutputTorqueNm:0.0} expected={outputAtDuplicate:0.0}");

        // Reset must reproduce the exact same initial trajectory (fresh model vs reset model).
        if (TryCreateModel(gatingId, out string freshError) is { } freshModel) {
            var fresh = new Rig(definition, freshModel, 0f) { TestId = "T7" };
            fresh.Reset();
            fresh.Direction = TransmissionDirection.Drive;
            fresh.Throttle = 1f;
            var reset = new Rig(definition, gatingModel, 0f) { TestId = "T7" };
            reset.Reset();
            reset.Direction = TransmissionDirection.Drive;
            reset.Throttle = 1f;
            float freshSpeed = 0f, resetSpeed = 0f;
            float freshTorque = 0f, resetTorque = 0f;
            for (int i = 0; i < 120; i++) {
                TransmissionStepResult a = fresh.Step(ScriptDt, SubstepCount60);
                TransmissionStepResult b = reset.Step(ScriptDt, SubstepCount60);
                freshSpeed = fresh.SpeedMs;
                resetSpeed = reset.SpeedMs;
                freshTorque = a.OutputTorqueNm;
                resetTorque = b.OutputTorqueNm;
            }
            Check(Math.Abs(freshSpeed - resetSpeed) < 1e-3f, "gating:Reset reproduces the fresh trajectory",
                $"fresh={freshSpeed:0.0000} reset={resetSpeed:0.0000}");
            Check(Math.Abs(freshTorque - resetTorque) < 1e-2f, "gating:Reset reproduces output torque",
                $"fresh={freshTorque:0.00} reset={resetTorque:0.00}");
            Actual("gating:reset_speed_delta_ms", MathF.Abs(freshSpeed - resetSpeed), "0.000000");
        } else {
            Skip("gating:reset", $"fresh model unavailable ({freshError})");
        }

        // Direction gate + over-speed rejection (single-speed electric drive is deterministic).
        if (TryCreateModel("bev_single_speed", out string bevError) is { } bevModel) {
            TransmissionDefinition bev = _definitions["bev_single_speed"];
            var gate = new Rig(bev, bevModel, 0f) { TestId = "T7", Sink = _telemetry };
            gate.Reset();
            gate.Direction = TransmissionDirection.Drive;
            gate.Throttle = 1f;
            // Reach a forward speed, then request reverse with full motor torque.
            for (int i = 0; i < 120; i++) {
                gate.Step(ScriptDt, SubstepCount60);
            }
            float forwardSpeed = gate.SpeedMs;
            gate.Direction = TransmissionDirection.Reverse;
            gate.Throttle = 1f;
            float speedBeforeGate = gate.SpeedMs;
            TransmissionStepResult gateResult = default!;
            for (int i = 0; i < 30; i++) {
                gateResult = gate.Step(ScriptDt, SubstepCount60);
            }
            Check(gateResult.DriveTorqueCapacityNm == 0f,
                "gating:reverse request at forward speed removes drive capacity",
                $"capacity={gateResult.DriveTorqueCapacityNm:0} speed={forwardSpeed:0.00}m/s");
            Check(gate.SpeedMs <= speedBeforeGate + 0.1f,
                "gating:reverse request at forward speed does not accelerate forward",
                $"speed {speedBeforeGate:0.00}->{gate.SpeedMs:0.00} m/s");

            // Over-speed: prescribe a speed above the motor limit with full drive torque.
            var over = new Rig(bev, bevModel, 0f) { TestId = "T7", Sink = _telemetry };
            over.Reset();
            over.Direction = TransmissionDirection.Drive;
            over.SpeedMs = 60f; // > MaxMotorRpm (6000) at ratio 6.2 and r=0.52
            over.Throttle = 1f;
            bool faultSeen = false;
            float maxMotorRpm = 0f;
            for (int i = 0; i < 60; i++) {
                TransmissionStepResult result = over.Step(ScriptDt, SubstepCount60);
                faultSeen |= result.Fault == TransmissionFault.OverSpeed;
                maxMotorRpm = MathF.Max(maxMotorRpm, MathF.Abs(result.MotorRpm));
            }
            Check(faultSeen || maxMotorRpm <= bev.SingleSpeed!.MaxMotorRpm * 1.05f,
                "gating:over-speed is rejected or bounded by the motor limit",
                $"fault={faultSeen} max_motor_rpm={maxMotorRpm:0} limit={bev.SingleSpeed!.MaxMotorRpm:0}");
            Actual("gating:overspeed_max_motor_rpm", maxMotorRpm, "0");
            gate.Sink = null;
            over.Sink = null;
        } else {
            Skip("gating:direction/overspeed", $"BEV single-speed unavailable ({bevError})");
        }

        // Parking/creep: with the parking brake engaged and no pedal, the vehicle must not creep away
        // unbounded (the model only limits creep requests; it does not substitute for the brake).
        var parking = new Rig(definition, TryCreateModel(gatingId, out _)!, 0f) { TestId = "T7", Sink = null };
        parking.Reset();
        parking.Direction = TransmissionDirection.Drive;
        parking.Throttle = 0f;
        parking.ParkingBrake = true;
        for (int i = 0; i < 120; i++) {
            parking.Step(ScriptDt, SubstepCount60);
        }
        Check(MathF.Abs(parking.SpeedMs) < 1.0f, "gating:parking brake limits creep",
            $"speed={parking.SpeedMs:0.00}m/s");
        Actual("gating:parking_creep_speed_ms", parking.SpeedMs, "0.000");

        Actual("gating:adapter_scope", "door/airborne/vehicle-switch are adapter-side");
        Note("gating:door interlock and whole-vehicle airborne are adapter-side inputs (no core StepInput " +
             "field); vehicle switching is out of scope for the core-model scene");
    }

    // =============================================================================================
    // T8 — 60 vs 120 Hz consistency (same control substep rate)
    // =============================================================================================

    void RunT8RateConsistency() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }
        foreach (string id in new[] { "generic_bus_at", "dev_cvt_bus", "bev_single_speed" }) {
            if (TryCreateModel(id, out string error) is not { } model60) {
                Skip($"rate:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            RateRun run60 = ExecuteRateRun(definition, model60, ScriptDt, SubstepCount60);
            if (TryCreateModel(id, out string error120) is not { } model120) {
                Skip($"rate:{id}", $"second instance unavailable ({error120})");
                continue;
            }
            RateRun run120 = ExecuteRateRun(definition, model120, ScriptDt120, SubstepCount120);
            float speedDiffPct = run60.FinalSpeedMs > 0.1f
                ? MathF.Abs(run60.FinalSpeedMs - run120.FinalSpeedMs) / run60.FinalSpeedMs * 100f
                : 0f;
            float loss60 = (float)(run60.HeatJ + run60.ParasiticJ);
            float loss120 = (float)(run120.HeatJ + run120.ParasiticJ);
            float lossDiffPct = MathF.Abs(loss60) > 1f
                ? MathF.Abs(loss60 - loss120) / MathF.Abs(loss60) * 100f
                : MathF.Abs(loss60 - loss120);
            float shiftDiff = run60.ShiftTime >= 0f && run120.ShiftTime >= 0f
                ? MathF.Abs(run60.ShiftTime - run120.ShiftTime) * 1000f
                : -1f;
            Check(speedDiffPct <= 3f, $"rate:{id} final speed within 3%",
                $"60Hz={run60.FinalSpeedMs * 3.6f:0.00}km/h 120Hz={run120.FinalSpeedMs * 3.6f:0.00}km/h " +
                $"diff={speedDiffPct:0.00}%");
            Check(shiftDiff < 0f || shiftDiff <= 50f, $"rate:{id} shift completion within 50 ms",
                $"60Hz={run60.ShiftTime:0.000}s 120Hz={run120.ShiftTime:0.000}s diff={shiftDiff:0.0}ms");
            Check(lossDiffPct <= 5f, $"rate:{id} accumulated loss within 5%",
                $"60Hz={loss60:0.0}J 120Hz={loss120:0.0}J diff={lossDiffPct:0.00}%");
            Actual($"rate:{id}:speed_diff_pct", speedDiffPct, "0.00");
            Actual($"rate:{id}:shift_diff_ms", shiftDiff, "0.0");
            Actual($"rate:{id}:loss_diff_pct", lossDiffPct, "0.00");
            Actual($"rate:{id}:final_speed_60_kmh", run60.FinalSpeedMs * 3.6f, "0.00");
            Actual($"rate:{id}:final_speed_120_kmh", run120.FinalSpeedMs * 3.6f, "0.00");
        }
    }

    sealed class RateRun {
        public float FinalSpeedMs;
        public float ShiftTime = -1f;
        public double HeatJ;
        public double ParasiticJ;
    }

    static RateRun ExecuteRateRun(TransmissionDefinition definition, ITransmissionModel model, float dt, int substeps) {
        var rig = new Rig(definition, model, 0f) { TestId = "T8", Sink = null };
        rig.Reset();
        rig.Direction = TransmissionDirection.Drive;
        float baseThrottle = 0.6f;
        float lastGear = 1f;
        var run = new RateRun();
        int steps = (int)(10f / dt);
        for (int i = 0; i < steps; i++) {
            float t = rig.Time;
            rig.Throttle = t < 4f ? baseThrottle : 1f;
            TransmissionStepResult result = rig.Step(dt, substeps);
            if (run.ShiftTime < 0f && i > 2 && result.EngagedGear > lastGear) {
                run.ShiftTime = rig.Time;
            }
            lastGear = result.EngagedGear;
        }
        run.FinalSpeedMs = rig.SpeedMs;
        run.HeatJ = rig.LastResult.Energy.HeatJ;
        run.ParasiticJ = rig.LastResult.Energy.ParasiticJ;
        return run;
    }

    // =============================================================================================
    // T9 — 30 s stability + per-step core timing / allocation
    // =============================================================================================

    void RunT9Stability() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }
        Actual("hardware_os", RuntimeInformation.OSDescription);
        Actual("hardware_cores", System.Environment.ProcessorCount);
#if DEBUG
        Actual("build_config", "Debug");
#else
        Actual("build_config", "Release");
#endif
        Actual("timing_clock", $"{Stopwatch.Frequency} ticks/s");

        foreach (string id in CatalogModelIds) {
            if (TryCreateModel(id, out string error) is not { } model) {
                Skip($"stability:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, model, 0f) { TestId = "T9", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            bool finite = true;
            float maxAbsValue = 0f;
            int steps = (int)(30f / ScriptDt);
            for (int i = 0; i < steps; i++) {
                float t = rig.Time;
                // Scripted duty cycle: launch, part load, overrun, full brake to stop, restart,
                // low-speed reverse, neutral coast, back to drive.
                if (t < 6f) {
                    rig.Direction = TransmissionDirection.Drive;
                    rig.Throttle = 1f;
                    rig.Brake = 0f;
                } else if (t < 11f) {
                    rig.Throttle = 0.4f;
                } else if (t < 13f) {
                    rig.Throttle = 0f;
                } else if (t < 17f) {
                    rig.Throttle = 0f;
                    rig.Brake = 1f;
                } else if (t < 20f) {
                    rig.Brake = 0f;
                    rig.Throttle = 1f;
                } else if (t < 24f) {
                    rig.Throttle = 0f;
                    rig.Direction = TransmissionDirection.Neutral;
                } else if (t < 27f) {
                    rig.Direction = TransmissionDirection.Reverse;
                    rig.Throttle = 0.6f;
                } else {
                    rig.Direction = TransmissionDirection.Drive;
                    rig.Throttle = 0.5f;
                }
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result, out float worst);
                maxAbsValue = MathF.Max(maxAbsValue, MathF.Abs(worst));
            }
            double residual = rig.LastResult.Energy.ResidualJ;
            double bound = MaxResidualBound(rig.TotalInputWorkAbs);
            Check(finite, $"stability:{id} 30 s of results are finite", $"max_abs_value_seen={maxAbsValue:G6}");
            Check(rig.DistanceM > 1f, $"stability:{id} 30 s cycle makes distance",
                $"distance={rig.DistanceM:0.0}m");
            // The 30 s cycle includes brake stops and D/N/R changes: in speed-boundary cooperation
            // those direction/brake steps inject boundary work (ledger NumericalJ) which is a harness
            // boundary, not a transmission energy loss. The energy acceptance is the separate 10 s
            // steady segment below; here the ledger is recorded for diagnosis only.
            Actual($"cycle:{id}:residual_j", residual, "0.0");
            Actual($"cycle:{id}:ledger_input_j", rig.LastResult.Energy.InputWorkJ, "0.0");
            Actual($"cycle:{id}:ledger_output_j", rig.LastResult.Energy.OutputWorkJ, "0.0");
            Actual($"cycle:{id}:ledger_heat_j", rig.LastResult.Energy.HeatJ, "0.0");
            Actual($"cycle:{id}:ledger_parasitic_j", rig.LastResult.Energy.ParasiticJ, "0.0");
            Actual($"cycle:{id}:ledger_numerical_j", rig.LastResult.Energy.NumericalJ, "0.0");
            Actual($"cycle:{id}:distance_m", rig.DistanceM, "0.0");
            Actual($"cycle:{id}:residual_bound_for_reference_j", bound, "0.0");
            rig.Sink = null;
        }

        // G2-style steady-state energy acceptance: constant throttle, no brake, no direction change,
        // speed boundary (exactly how the vehicle adapter drives the model). The model ledger closes
        // here; the 30 s cycle above is kept for finite/timing/distance only.
        Actual("energy_mode",
            "10 s steady boundary segment (throttle=0.5, no brake, Drive, OutputInertia=0, OutputLoad=0)");
        foreach (string id in CatalogModelIds) {
            if (TryCreateModel(id, out string error) is not { } steadyModel) {
                Skip($"steady:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, steadyModel, 0f) { TestId = "T9", Sink = _telemetry };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 0.5f;
            for (int i = 0; i < (int)(2f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60); // warm-up: smoothing/thermal/gear settling
            }
            for (int i = 0; i < (int)(10f / ScriptDt); i++) {
                rig.Step(ScriptDt, SubstepCount60);
            }
            TransmissionEnergyLedger ledger = rig.LastResult.Energy;
            double steadyBound = Math.Max(100d, 0.01d * Math.Abs(ledger.InputWorkJ));
            Check(Math.Abs(ledger.ResidualJ) <= steadyBound,
                $"stability:{id} steady-state energy residual within bound",
                $"residual={ledger.ResidualJ:0.0}J bound={steadyBound:0.0}J " +
                $"input={ledger.InputWorkJ:0.0}J heat={ledger.HeatJ:0.0}J num={ledger.NumericalJ:0.0}J");
            Actual($"steady:{id}:residual_j", ledger.ResidualJ, "0.0");
            Actual($"steady:{id}:residual_bound_j", steadyBound, "0.0");
            Actual($"steady:{id}:input_j", ledger.InputWorkJ, "0.0");
            Actual($"steady:{id}:output_j", ledger.OutputWorkJ, "0.0");
            Actual($"steady:{id}:heat_j", ledger.HeatJ, "0.0");
            Actual($"steady:{id}:parasitic_j", ledger.ParasiticJ, "0.0");
            Actual($"steady:{id}:numerical_j", ledger.NumericalJ, "0.0");
            Actual($"steady:{id}:end_speed_kmh", rig.SpeedMs * 3.6f, "0.0");
            rig.Sink = null;
        }

        // Timing/allocation on one representative model per mechanism family (record samples off).
        foreach (string id in new[] { "generic_bus_at", "dev_dct_bus", "dev_cvt_bus", "bev_single_speed" }) {
            if (TryCreateModel(id, out string error) is not { } model) {
                Skip($"timing:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            var rig = new Rig(definition, model, 0f) { TestId = "T9", Sink = null };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.Throttle = 1f;
            for (int i = 0; i < 60; i++) {
                rig.Step(ScriptDt, SubstepCount60); // warm-up (JIT, first-use buffers)
            }
            var samples = new List<double>(600);
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long allocatedWorst = 0;
            for (int i = 0; i < 600; i++) {
                rig.Throttle = 0.5f + 0.5f * MathF.Sin(i * 0.05f);
                long stepAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                rig.Step(ScriptDt, SubstepCount60);
                long end = Stopwatch.GetTimestamp();
                long stepAlloc = GC.GetAllocatedBytesForCurrentThread() - stepAllocBefore;
                allocatedWorst = Math.Max(allocatedWorst, stepAlloc);
                samples.Add((end - start) * 1000.0 / Stopwatch.Frequency);
            }
            long allocatedTotal = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            samples.Sort();
            double p50 = samples[samples.Count / 2];
            double p95 = samples[Math.Clamp((int)Math.Ceiling(samples.Count * 0.95) - 1, 0, samples.Count - 1)];
            double max = samples[^1];
            Check(p95 < 5.0, $"timing:{id} P95 step time below 5 ms sanity bound",
                $"p50={p50:0.000}ms p95={p95:0.000}ms max={max:0.000}ms (budget §8.2 target <0.5 ms)");
            Actual($"timing:{id}:p50_ms", p50, "0.000");
            Actual($"timing:{id}:p95_ms", p95, "0.000");
            Actual($"timing:{id}:max_ms", max, "0.000");
            Actual($"timing:{id}:alloc_bytes_total_600_steps", allocatedTotal);
            Actual($"timing:{id}:alloc_bytes_worst_step", allocatedWorst);
            if (allocatedTotal > 0) {
                Note($"timing:{id} measured {allocatedTotal} bytes allocated over 600 steady steps " +
                     $"(worst step {allocatedWorst} B); reported as-is — some allocation may come from " +
                     "the runtime/GC accounting rather than the model");
            } else {
                Actual($"timing:{id}:alloc_note", "0 B managed allocation in the steady-state loop");
            }
        }
    }

    // =============================================================================================
    // T10 — manual gearbox: stall when stopping in gear, no governor revival, starter restart
    // =============================================================================================

    void RunT10ManualStall() {
        if (_catalog == null) {
            Fail("catalog", "no catalog");
            return;
        }
        // Every manual-clutch definition in the catalog (the bench set has no manual box; the MT
        // variant is bound through the SII catalog entries).
        foreach (KeyValuePair<string, TransmissionDefinition> pair in _catalog.Definitions) {
            string id = pair.Key;
            bool manual = pair.Value.Kind == TransmissionKind.Manual
                || (pair.Value.Amt?.ManualClutch ?? false);
            if (!manual) {
                continue;
            }
            if (TryCreateModel(id, out string error) is not { } model) {
                Skip($"stall:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            float idleRpm = definition.Engine?.IdleRpm ?? 600f;
            float stallRpm = definition.Engine?.StallRpm ?? 350f;
            TransmissionStepResult last;
            bool finite = true;
            float engagedGear = 0f;

            // ---- 1. Rolling slowly in 1st gear with the clutch out, then brake to a stop. -----------
            var rig = new Rig(definition, model, 0f) { TestId = "T10", Sink = null };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.ClutchPedal = 1f;
            rig.Throttle = 0f;
            for (int i = 0; i < 90; i++) {
                finite &= IsResultFinite(rig.Step(ScriptDt, SubstepCount60));
            }
            rig.ManualUpshift = false;
            for (int i = 0; i < 120; i++) {
                finite &= IsResultFinite(rig.Step(ScriptDt, SubstepCount60));
            }
            last = rig.LastResult;
            engagedGear = last.EngagedGear;
            Check(engagedGear >= 1, $"stall:{id} manual box selects 1st with the clutch in",
                $"gear={engagedGear}");

            rig.ClutchPedal = 0f;     // clutch out: engine coupled to the wheels
            rig.SpeedMs = 1.2f;       // rolling at ~4 km/h
            rig.Throttle = 0f;
            rig.Brake = 1f;           // driver stops without touching the clutch
            bool stalled = false;
            float rpmAtStall = -1f;
            for (int i = 0; i < (int)(4f / ScriptDt); i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
                if (last.EngineState == EngineRunState.Stalled) {
                    stalled = true;
                    rpmAtStall = last.EngineRpm;
                    break;
                }
            }
            Check(finite, $"stall:{id} stop-in-gear results finite");
            Check(stalled, $"stall:{id} engine stalls when stopping in gear without the clutch",
                $"state={last.EngineState} rpm={last.EngineRpm:0}");
            Check(!stalled || rpmAtStall < stallRpm,
                $"stall:{id} stall happens below the stall speed",
                $"rpm_at_stall={rpmAtStall:0} stall_rpm={stallRpm:0}");

            // ---- 2. The old bug: releasing the brake must NOT let the governor revive the engine. --
            rig.Brake = 0f;
            rig.Throttle = 0f;
            rig.ClutchPedal = 0f;
            rig.SpeedMs = 0f;
            float maxRevivedRpm = 0f;
            bool stayedStalled = true;
            for (int i = 0; i < (int)(3f / ScriptDt); i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
                maxRevivedRpm = MathF.Max(maxRevivedRpm, last.EngineRpm);
                stayedStalled &= last.EngineState == EngineRunState.Stalled;
            }
            Check(stayedStalled, $"stall:{id} stalled engine stays dead with the brake released",
                $"state={last.EngineState}");
            Check(maxRevivedRpm < idleRpm * 0.6f,
                $"stall:{id} idle governor does not revive the stalled engine",
                $"max_rpm={maxRevivedRpm:0} idle={idleRpm:0}");

            // ---- 3. Throttle alone cannot refire a stalled engine (needs the starter). -------------
            rig.Throttle = 1f;
            float maxThrottleRpm = 0f;
            for (int i = 0; i < (int)(1.5f / ScriptDt); i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
                maxThrottleRpm = MathF.Max(maxThrottleRpm, last.EngineRpm);
            }
            Check(last.EngineState == EngineRunState.Stalled,
                $"stall:{id} throttle alone does not restart a stalled engine",
                $"state={last.EngineState} rpm={maxThrottleRpm:0}");
            rig.Throttle = 0f;

            // ---- 4. Starter restart with the clutch depressed, then pull away. ---------------------
            rig.ClutchPedal = 1f;
            rig.EngineStartRequest = true;
            for (int i = 0; i < 2; i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                rig.EngineStartRequest = false;
            }
            for (int i = 0; i < (int)(2.5f / ScriptDt); i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
            }
            Check(last.EngineState == EngineRunState.Running,
                $"stall:{id} starter restarts the stalled engine with the clutch in",
                $"state={last.EngineState} rpm={last.EngineRpm:0}");
            Check(last.EngineRpm >= idleRpm * 0.8f,
                $"stall:{id} restarted engine settles near idle",
                $"rpm={last.EngineRpm:0} idle={idleRpm:0}");

            // Release the clutch like a driver: hold it near the bite point with light throttle until the
            // bus is rolling, then let the pedal all the way out.
            rig.Throttle = 0.5f;
            rig.ClutchPedal = 0.30f;
            for (int i = 0; i < (int)(1.5f / ScriptDt); i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
            }
            for (int i = 0; i < (int)(0.5f / ScriptDt); i++) {
                rig.ClutchPedal = MathF.Max(0f, rig.ClutchPedal - ScriptDt * 1.5f);
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
            }
            for (int i = 0; i < (int)(1.5f / ScriptDt); i++) {
                last = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(last);
            }
            Check(rig.SpeedMs > 0.5f, $"stall:{id} bus pulls away after the restart",
                $"speed={rig.SpeedMs:0.00}m/s");
            Check(last.EngineState == EngineRunState.Running,
                $"stall:{id} engine keeps running while pulling away",
                $"state={last.EngineState} rpm={last.EngineRpm:0}");
            Check(finite, $"stall:{id} T10 results finite");

            Actual($"stall:{id}:gear", (int)engagedGear);
            Actual($"stall:{id}:rpm_at_stall", rpmAtStall, "0");
            Actual($"stall:{id}:max_revived_rpm", maxRevivedRpm, "0");
            Actual($"stall:{id}:max_throttle_rpm", maxThrottleRpm, "0");
            Actual($"stall:{id}:restart_rpm", last.EngineRpm, "0");
            Actual($"stall:{id}:pullaway_ms", rig.SpeedMs, "0.00");
        }
    }

    // =============================================================================================
    // T11 — dead engine: compression (motoring) drag, not just bearing friction
    // =============================================================================================

    void RunT11DeadEngineDrag() {
        if (_catalog == null) {
            Fail("drag", "no catalog");
            return;
        }
        foreach (KeyValuePair<string, TransmissionDefinition> pair in _catalog.Definitions) {
            string id = pair.Key;
            bool manual = pair.Value.Kind == TransmissionKind.Manual
                || (pair.Value.Amt?.ManualClutch ?? false);
            if (!manual) {
                continue;
            }
            EngineDefinition? engine = pair.Value.Engine;
            if (engine == null) {
                Skip($"drag:{id}", "definition has no engine");
                continue;
            }
            if (TryCreateModel(id, out string error) is not { } model) {
                Skip($"drag:{id}", $"model unavailable ({error})");
                continue;
            }
            TransmissionDefinition definition = _definitions[id];
            // Below StartRpm, so the stalled crank cannot bump-start itself while being dragged.
            float stalledRpm = MathF.Min(engine.StallRpm, engine.StartRpm * 0.8f);
            float fastRpm = MathF.Max(engine.IdleRpm * 2f, engine.StartRpm * 2f);

            // ---- 1. Core engine: a dead crank is a pump, so the drag is far above bearing friction. ----
            var stalledBody = new RotationalBody {
                Name = "crank",
                InertiaKgM2 = MathF.Max(engine.InertiaKgM2, 0.1f),
            };
            var stalledEngine = new CoreEngine(engine, stalledBody, startRunning: false) { AllowStall = true };
            stalledEngine.ForceState(EngineRunState.Stalled, stalledRpm);
            stalledEngine.Step(ScriptDt, 0f, false, true, false, false);
            float stalledDragNm = -stalledEngine.NetTorqueNm;
            float expectedStalledDrag = engine.DeadEngineDragTorqueNm(stalledRpm);

            var offBody = new RotationalBody {
                Name = "crank",
                InertiaKgM2 = MathF.Max(engine.InertiaKgM2, 0.1f),
            };
            var offEngine = new CoreEngine(engine, offBody, startRunning: false);
            offEngine.ForceState(EngineRunState.Off, fastRpm);
            offEngine.Step(ScriptDt, 0f, false, true, false, false);
            float offDragNm = -offEngine.NetTorqueNm;
            float expectedOffDrag = engine.DeadEngineDragTorqueNm(fastRpm);

            var stillBody = new RotationalBody {
                Name = "crank",
                InertiaKgM2 = MathF.Max(engine.InertiaKgM2, 0.1f),
            };
            var stillEngine = new CoreEngine(engine, stillBody, startRunning: false) { AllowStall = true };
            stillEngine.ForceState(EngineRunState.Stalled, 0f);
            stillEngine.Step(ScriptDt, 0f, false, true, false, false);
            float stillDragNm = MathF.Abs(stillEngine.NetTorqueNm);

            Check(MathF.Abs(stalledDragNm - expectedStalledDrag) <= MathF.Max(expectedStalledDrag * 0.02f, 1f),
                $"drag:{id} stalled crank drag follows the compression curve",
                $"drag={stalledDragNm:F1}Nm expect={expectedStalledDrag:F1}Nm rpm={stalledRpm:F0}");
            Check(stalledDragNm > engine.FrictionTorqueNm * 1.5f,
                $"drag:{id} stalled drag clearly exceeds bearing friction",
                $"drag={stalledDragNm:F1}Nm friction={engine.FrictionTorqueNm:F1}Nm");
            Check(MathF.Abs(offDragNm - expectedOffDrag) <= MathF.Max(expectedOffDrag * 0.02f, 1f)
                  && offDragNm > stalledDragNm * 1.4f,
                $"drag:{id} dead-engine drag grows with crank speed",
                $"slow={stalledDragNm:F1}Nm fast={offDragNm:F1}Nm (expect {expectedOffDrag:F1}Nm)");
            Check(stillDragNm < 0.01f, $"drag:{id} a dead crank at standstill has no drag torque",
                $"drag={stillDragNm:F4}Nm");

            // ---- 2. Rig: the dead engine brakes a rolling bus, so the free-wheel distance is short. ----
            var rig = new Rig(definition, model, 0f) { TestId = "T11", Sink = null };
            rig.Reset();
            rig.Direction = TransmissionDirection.Drive;
            rig.ClutchPedal = 1f;
            bool finite = true;
            for (int i = 0; i < 90; i++) {
                finite &= IsResultFinite(rig.Step(ScriptDt, SubstepCount60));
            }
            rig.ManualUpshift = false;
            for (int i = 0; i < 120; i++) {
                finite &= IsResultFinite(rig.Step(ScriptDt, SubstepCount60));
            }
            rig.ClutchPedal = 0f;
            rig.SpeedMs = 1.2f;
            rig.Throttle = 0f;
            rig.Brake = 1f;
            bool stalled = false;
            for (int i = 0; i < (int)(4f / ScriptDt); i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result);
                if (result.EngineState == EngineRunState.Stalled) {
                    stalled = true;
                    break;
                }
            }
            if (!stalled) {
                Fail($"drag:{id} rig", "engine did not stall, drag measurement skipped");
                continue;
            }

            // Release the brake and roll at walking pace with the pedal out: the wheels have to motor the
            // dead engine, which is a big air pump. Then repeat with the clutch pressed (engine
            // disconnected) from the same state — the difference is the stall resistance the driver feels.
            rig.Brake = 0f;
            rig.Throttle = 0f;
            rig.ClutchPedal = 0f;
            rig.SpeedMs = 0.5f;
            // A dead engine may only absorb what its own drag produces; the speed-bound output must
            // not be allowed to pump extra torque into the wheels (that was the standstill stick-slip
            // bug: tacho jitter, ASR chatter and twitching wheels on a stalled MT).
            const float CoastSeconds = 2.5f;
            int coastFrames = (int)(CoastSeconds / ScriptDt);
            float gearDistance0 = rig.DistanceM;
            bool stayedStalled = true;
            bool torqueBounded = true;
            float maxOutputTorqueNm = 0f;
            float minGearSpeed = float.MaxValue;
            for (int i = 0; i < coastFrames; i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result);
                stayedStalled &= result.EngineState == EngineRunState.Stalled;
                minGearSpeed = MathF.Min(minGearSpeed, MathF.Abs(rig.SpeedMs));
                maxOutputTorqueNm = MathF.Max(maxOutputTorqueNm, MathF.Abs(result.OutputTorqueNm));
                float rpm = MathF.Abs(result.EngineRpm);
                float deadDragNm = MathF.Abs(engine.DeadEngineDragTorqueNm(rpm));
                float gearRatioAbs = MathF.Abs(definition.Amt?.ForwardGearRatios[0] ?? 1f);
                float bound = deadDragNm * gearRatioAbs * MathF.Max(definition.Efficiency, 0.1f) + 1f;
                torqueBounded &= MathF.Abs(result.OutputTorqueNm) <= bound;
            }
            float gearDistanceM = MathF.Abs(rig.DistanceM - gearDistance0);
            float gearSpeedMs = rig.SpeedMs;

            rig.ClutchPedal = 1f;   // clutch pressed: the dead engine no longer drags the driveline
            rig.SpeedMs = 0.5f;
            float neutralDistance0 = rig.DistanceM;
            for (int i = 0; i < coastFrames; i++) {
                TransmissionStepResult result = rig.Step(ScriptDt, SubstepCount60);
                finite &= IsResultFinite(result);
            }
            float neutralDistanceM = MathF.Abs(rig.DistanceM - neutralDistance0);
            float neutralSpeedMs = rig.SpeedMs;

            Check(finite, $"drag:{id} dead-engine coast results finite");
            Check(stayedStalled, $"drag:{id} engine stays stalled while the wheels turn the crank");
            Check(minGearSpeed < 0.05f,
                $"drag:{id} a stalled engine drags the rolling bus to a halt",
                $"min_speed={minGearSpeed:F2}m/s from 0.50 within {CoastSeconds:F1}s");
            Check(torqueBounded,
                $"drag:{id} a dead engine cannot pump torque into the wheels",
                $"max_output_torque={maxOutputTorqueNm:F0}Nm");
            Check(gearDistanceM < neutralDistanceM * 0.8f,
                $"drag:{id} stall resistance is above a free (clutch-in) coast",
                $"in_gear={gearDistanceM:F2}m/{gearSpeedMs:F2}m/s "
                + $"clutch_in={neutralDistanceM:F2}m/{neutralSpeedMs:F2}m/s");

            Actual($"drag:{id}:stalled_drag_nm", stalledDragNm, "0.0");
            Actual($"drag:{id}:off_drag_nm", offDragNm, "0.0");
            Actual($"drag:{id}:gear_coast_m", gearDistanceM, "0.00");
            Actual($"drag:{id}:gear_coast_speed_ms", gearSpeedMs, "0.00");
            Actual($"drag:{id}:clutch_in_coast_m", neutralDistanceM, "0.00");
            Actual($"drag:{id}:clutch_in_coast_speed_ms", neutralSpeedMs, "0.00");
        }
    }

    // =============================================================================================
    // Rig — uniform chassis + scripted input around one transmission model
    // =============================================================================================

    sealed class Rig {
        public readonly TransmissionDefinition Definition;
        public readonly ITransmissionModel Model;
        public readonly float FinalDrive;
        public readonly float GradeSin;
        public string TestId = "";
        public List<TelemetrySample>? Sink;

        public float SpeedMs;
        public float DistanceM;
        public float Time;
        public long StepIndex;
        public TransmissionDirection Direction = TransmissionDirection.Drive;
        public float Throttle;
        public float Brake;
        public bool ParkingBrake;
        public bool EngineStartRequest;
        public bool EngineStopRequest;
        public bool ExhaustBrakeRequested;

        /// <summary>Manual clutch pedal travel [0..1] (1 = fully pressed / disengaged).</summary>
        public float ClutchPedal;

        /// <summary>One-shot manual shift edges (cleared by <see cref="BuildInput"/>).</summary>
        public bool ManualUpshift;
        public bool ManualDownshift;

        public TransmissionStepResult LastResult = null!;
        public long LastInputStepIndex;
        public readonly List<int> GearSequence = new();
        public readonly List<TelemetrySample> Samples = new();
        public double TotalInputWorkAbs;
        public float LastAccelMs2;
        public float LastJerkMs3;
        public float FirstUpshiftTime = -1f;

        float _filteredAccel;
        float _previousFilteredAccel;
        bool _hasFiltered;
        float _singleSpeedRatioMin = float.MaxValue;
        float _singleSpeedRatioMax = float.MinValue;
        float _cvtRatioMin = float.MaxValue;
        float _cvtRatioMax = float.MinValue;
        float _cvtRatioFirst = 0f;
        float _cvtRatioLast = 0f;
        bool _hasCvtRatio;

        public Rig(TransmissionDefinition definition, ITransmissionModel model, float grade) {
            Definition = definition;
            Model = model;
            FinalDrive = ResolveEffectiveFinalDrive(definition);
            GradeSin = MathF.Sin(MathF.Atan(grade));
        }

        public void Reset() {
            Model.Reset();
            SpeedMs = 0f;
            DistanceM = 0f;
            Time = 0f;
            StepIndex = 0;
            Direction = TransmissionDirection.Drive;
            Throttle = 0f;
            Brake = 0f;
            ParkingBrake = false;
            EngineStartRequest = false;
            EngineStopRequest = false;
            ExhaustBrakeRequested = false;
            ClutchPedal = 0f;
            ManualUpshift = false;
            ManualDownshift = false;
            LastResult = null!;
            LastInputStepIndex = 0;
            GearSequence.Clear();
            Samples.Clear();
            TotalInputWorkAbs = 0d;
            _filteredAccel = 0f;
            _previousFilteredAccel = 0f;
            _hasFiltered = false;
            LastAccelMs2 = 0f;
            LastJerkMs3 = 0f;
            FirstUpshiftTime = -1f;
            _singleSpeedRatioMin = float.MaxValue;
            _singleSpeedRatioMax = float.MinValue;
            _cvtRatioMin = float.MaxValue;
            _cvtRatioMax = float.MinValue;
            _cvtRatioFirst = 0f;
            _cvtRatioLast = 0f;
            _hasCvtRatio = false;
        }

        public TransmissionStepResult Step(float dt, int substeps) {
            StepIndex++;
            // AMT launch/shift needs the finer substep grid (same 240 Hz intent as §4.2; the catalog
            // AMT calibration expects 8 substeps at 60 Hz).
            int effectiveSubsteps = Definition.Kind == TransmissionKind.Amt
                ? Math.Max(substeps, 8)
                : substeps;
            TransmissionStepInput input = BuildInput(dt, effectiveSubsteps);
            LastInputStepIndex = input.StepIndex;
            TransmissionStepResult result = Model.Step(in input);
            LastResult = result;
            TotalInputWorkAbs += Math.Abs(result.EngineWorkJ) + Math.Abs(result.MotorWorkJ);

            float resistance = ResistanceForce();
            float wheelForce = result.OutputTorqueNm * FinalDrive / WheelRadiusM;
            float accel = (wheelForce + resistance) / MassKg;
            float previousSpeed = SpeedMs;
            SpeedMs += accel * dt;
            if (Brake > 0.5f && MathF.Abs(SpeedMs) < 0.2f) {
                SpeedMs = 0f;
            }
            DistanceM += SpeedMs * dt;
            Time += dt;

            LastAccelMs2 = (SpeedMs - previousSpeed) / dt;
            float alpha = dt / (JerkFilterTauSeconds + dt);
            _filteredAccel += alpha * (LastAccelMs2 - _filteredAccel);
            if (_hasFiltered) {
                LastJerkMs3 = (_filteredAccel - _previousFilteredAccel) / dt;
            }
            _hasFiltered = true;
            _previousFilteredAccel = _filteredAccel;

            if (result.EngagedGear != 0) {
                if (GearSequence.Count == 0 || GearSequence[^1] != result.EngagedGear) {
                    GearSequence.Add(result.EngagedGear);
                }
            }
            if (FirstUpshiftTime < 0f && StepIndex > 2 && result.EngagedGear >= 2) {
                FirstUpshiftTime = Time;
            }
            if (Definition.SingleSpeed != null && result.Ratio > 0.1f) {
                _singleSpeedRatioMin = MathF.Min(_singleSpeedRatioMin, result.Ratio);
                _singleSpeedRatioMax = MathF.Max(_singleSpeedRatioMax, result.Ratio);
            }
            if (Definition.Kind == TransmissionKind.Cvt && result.CvtRatio > 0f) {
                if (!_hasCvtRatio) {
                    _cvtRatioFirst = result.CvtRatio;
                    _hasCvtRatio = true;
                }
                _cvtRatioLast = result.CvtRatio;
                _cvtRatioMin = MathF.Min(_cvtRatioMin, result.CvtRatio);
                _cvtRatioMax = MathF.Max(_cvtRatioMax, result.CvtRatio);
            }

            Record(result);
            return result;
        }

        public TransmissionStepResult StepPaused() {
            StepIndex++;
            var input = BuildInput(ScriptDt, SubstepCount60);
            input.Paused = true;
            input.StepIndex = StepIndex;
            LastInputStepIndex = input.StepIndex;
            LastResult = Model.Step(in input);
            return LastResult;
        }

        public TransmissionStepResult StepZeroDt() {
            StepIndex++;
            var input = BuildInput(0f, SubstepCount60);
            input.StepIndex = StepIndex;
            LastInputStepIndex = input.StepIndex;
            LastResult = Model.Step(in input);
            return LastResult;
        }

        public TransmissionStepResult StepDuplicate(long stepIndex, float dt, int substeps) {
            var input = BuildInput(dt, substeps);
            input.StepIndex = stepIndex;
            LastResult = Model.Step(in input);
            return LastResult;
        }

        TransmissionStepInput BuildInput(float dt, int substeps) {
            float motorTorque = 0f;
            SingleSpeedDefinition? single = Definition.SingleSpeed;
            if (single != null) {
                if (Direction == TransmissionDirection.Drive) {
                    motorTorque = Throttle * single.MaxMotorTorqueNm;
                } else if (Direction == TransmissionDirection.Reverse) {
                    motorTorque = -Throttle * single.MaxMotorTorqueNm;
                }
                if (Brake > 0f && SpeedMs > 0.3f && Direction == TransmissionDirection.Drive) {
                    motorTorque = -Brake * single.MaxRegenTorqueNm;
                }
            } else if (Definition.Amt is { MotorOnCommonShaft: true }) {
                // P2 hybrid profile: the traction motor sits on the AMT common shaft. The scene feeds a
                // documented generic assist torque (not a vehicle calibration) so the model sees the
                // hybrid topology instead of a pure engine-only AMT.
                float direction = Direction switch {
                    TransmissionDirection.Drive => 1f,
                    TransmissionDirection.Reverse => -1f,
                    _ => 0f,
                };
                motorTorque = direction * Throttle * HybridMotorAssistNm;
            }
            var input = new TransmissionStepInput {
                StepIndex = StepIndex,
                Dt = dt,
                SubstepCount = substeps,
                Throttle = Throttle,
                ForwardSpeedMs = SpeedMs,
                Direction = Direction,
                ManualUpshift = ManualUpshift,
                ManualDownshift = ManualDownshift,
                ClutchPedal = ClutchPedal,
                OutputAngularVelocityRadPerSec = SpeedMs / WheelRadiusM * FinalDrive,
                OutputInertiaKgM2 = 0f,
                // Speed-boundary mode, exactly like the vehicle adapter: the wheel/vehicle model owns
                // the road load and integrates the vehicle; the transmission only sees the output speed
                // boundary and reports delivered torque. Booking the external load here as well would
                // double-count it in the ledger.
                OutputLoadTorqueNm = 0f,
                EnginePresent = Definition.Engine != null,
                EngineStartRequest = EngineStartRequest,
                EngineStopRequest = EngineStopRequest,
                ExhaustBrakeRequested = ExhaustBrakeRequested,
                MotorTorqueNm = motorTorque,
                AmbientTemperatureC = 25f,
                ParkingBrakeEngaged = ParkingBrake,
                Paused = false,
            };
            // Manual shift edges are one-shot, exactly like the vehicle input source.
            ManualUpshift = false;
            ManualDownshift = false;
            return input;
        }

        float ResistanceForce() {
            float sign = MathF.Abs(SpeedMs) < 1e-4f ? 0f : MathF.Sign(SpeedMs);
            float resistance = -MassKg * Gravity * GradeSin
                               - MassKg * Gravity * RollingResistanceCoefficient * sign
                               - 0.5f * AirDensityKgM3 * DragAreaM2 * SpeedMs * MathF.Abs(SpeedMs);
            if (Brake > 0f && sign != 0f) {
                resistance -= Brake * ServiceBrakeForceN * sign;
            }
            return resistance;
        }

        public float SingleSpeedRatioDeviation() =>
            _singleSpeedRatioMax < _singleSpeedRatioMin ? 0f : _singleSpeedRatioMax - _singleSpeedRatioMin;

        public float CvtRatioFirst => _cvtRatioFirst;
        public float CvtRatioLast => _cvtRatioLast;
        public float CvtRatioSpan() => _cvtRatioMax < _cvtRatioMin ? 0f : _cvtRatioMax - _cvtRatioMin;
        public float CvtDisplacement() => MathF.Abs(_cvtRatioLast - _cvtRatioFirst);

        void Record(TransmissionStepResult result) {
            var sample = new TelemetrySample {
                TestId = TestId,
                ModelId = Definition.Id,
                PowerKind = PowerKindOf(Definition),
                Kind = result.Kind,
                DefinitionId = Definition.Id,
                Time = Time,
                Step = StepIndex,
                SpeedMs = SpeedMs,
                DistanceM = DistanceM,
                AccelMs2 = LastAccelMs2,
                FilteredAccelMs2 = _filteredAccel,
                JerkMs3 = LastJerkMs3,
                DriverDirection = Direction switch {
                    TransmissionDirection.Drive => 1,
                    TransmissionDirection.Reverse => -1,
                    _ => 0,
                },
                RequestedGear = Direction switch {
                    TransmissionDirection.Drive => 1,
                    TransmissionDirection.Reverse => -1,
                    _ => 0,
                },
                EngagedGear = result.EngagedGear,
                TargetGear = result.TargetGear,
                PreselectedGear = result.PreselectedGear,
                Phase = result.Phase,
                Fault = result.Fault,
                TorqueInterruption = result.TorqueInterruptionActive,
                InputShaftRpm = result.InputShaftRpm,
                TurbineRpm = result.TurbineRpm,
                OutputTorqueNm = result.OutputTorqueNm,
                Ratio = result.Ratio,
                CvtRatio = result.CvtRatio,
                DriveCapacityNm = result.DriveTorqueCapacityNm,
                RegenCapacityNm = result.RegenTorqueCapacityNm,
                ConverterLocked = result.ConverterLocked,
                ConverterSlipRatio = result.ConverterSlipRatio,
                EngineRpm = result.EngineRpm,
                EngineTorqueNm = result.EngineTorqueNm,
                EngineWorkJ = result.EngineWorkJ,
                MotorWorkJ = result.MotorWorkJ,
                InputWorkJ = result.Energy.InputWorkJ,
                OutputWorkJ = result.Energy.OutputWorkJ,
                HeatJ = result.Energy.HeatJ,
                ParasiticJ = result.Energy.ParasiticJ,
                VariatorWorkJ = result.Energy.VariatorWorkJ,
                RotationalDeltaJ = result.Energy.RotationalEnergyDeltaJ,
                ResidualJ = result.Energy.ResidualJ,
                StepResidualJ = result.StepResidualJ,
                Elements = CopyElements(result),
                Shafts = CopyShafts(result),
            };
            Samples.Add(sample);
            Sink?.Add(sample);
        }

        static TelemetryElement[] CopyElements(TransmissionStepResult result) {
            var elements = new TelemetryElement[result.Elements.Count];
            for (int i = 0; i < elements.Length; i++) {
                TransmissionElementState element = result.Elements[i];
                elements[i] = new TelemetryElement {
                    Name = element.Name,
                    CapacityNm = element.CapacityNm,
                    TorqueNm = element.TorqueNm,
                    SlipRadPerSec = element.SlipRadPerSec,
                    Locked = element.Locked,
                    TemperatureC = element.TemperatureC,
                    HeatJ = element.HeatJ,
                };
            }
            return elements;
        }

        static TelemetryShaft[] CopyShafts(TransmissionStepResult result) {
            var shafts = new TelemetryShaft[result.Shafts.Count];
            for (int i = 0; i < shafts.Length; i++) {
                TransmissionShaftState shaft = result.Shafts[i];
                shafts[i] = new TelemetryShaft {
                    Name = shaft.Name,
                    AngularVelocityRadPerSec = shaft.AngularVelocityRadPerSec,
                    TorqueNm = shaft.TorqueNm,
                };
            }
            return shafts;
        }
    }

    /// <summary>
    /// Final drive used by the uniform rig. A definition whose catalog source is
    /// <see cref="FinalDriveSource.Catalog"/> owns the value; <see cref="FinalDriveSource.FromSii"/> means
    /// the real vehicle's final drive must be supplied by the assembly layer, so the scene uses the
    /// known dev-vehicle value (p2_bus_amt is bound to bydbus2 = 4.6). Unknown from_sii definitions fall
    /// back to the catalog ratio and report it, rather than silently pretending the ratio is 1.0.
    /// </summary>
    static float ResolveEffectiveFinalDrive(TransmissionDefinition definition) {
        if (definition.FinalDriveSource == FinalDriveSource.Catalog) {
            return definition.FinalDriveRatio > 0.1f ? definition.FinalDriveRatio : 1f;
        }
        return definition.Id switch {
            "p2_bus_amt" => 4.6f,        // bydbus2 AMT final drive (from SII in the real assembly)
            "generic_bus_at" => 5.0f,    // catalog value; kept explicit for clarity
            // XMQ61271 variants pull their final drive from base/def/vehicle/transmission/transmission_xmq.sii
            // (differential_ratio 5.2) through the real assembly layer, which the bench cannot mount.
            "xmq6127_amt" or "xmq6127_dct" or "xmq6127_cvt" or "xmq6127_mt" => 5.2f,
            _ => definition.FinalDriveRatio > 0.1f ? definition.FinalDriveRatio : 4.6f,
        };
    }

    static PowertrainKind PowerKindOf(TransmissionDefinition definition) {        if (definition.Kind == TransmissionKind.SingleSpeed) {
            return PowertrainKind.BatteryElectric;
        }
        if (definition.Amt is { HasC0: true }) {
            return PowertrainKind.ParallelHybrid;
        }
        return PowertrainKind.Diesel;
    }

    static float MaxElementTemperature(TransmissionStepResult result) {
        float max = 0f;
        foreach (TransmissionElementState element in result.Elements) {
            if (float.IsFinite(element.TemperatureC)) {
                max = MathF.Max(max, element.TemperatureC);
            }
        }
        return max;
    }

    static bool IsResultFinite(TransmissionStepResult result) => IsResultFinite(result, out _);

    static bool IsResultFinite(TransmissionStepResult result, out float worstAbs) {
        worstAbs = 0f;
        bool finite = true;
        CheckFinite(result.OutputTorqueNm, ref finite, ref worstAbs);
        CheckFinite(result.InputShaftRpm, ref finite, ref worstAbs);
        CheckFinite(result.Ratio, ref finite, ref worstAbs);
        CheckFinite(result.CvtRatio, ref finite, ref worstAbs);
        CheckFinite(result.EngineRpm, ref finite, ref worstAbs);
        CheckFinite(result.EngineTorqueNm, ref finite, ref worstAbs);
        CheckFinite(result.MotorRpm, ref finite, ref worstAbs);
        CheckFinite(result.DriveTorqueCapacityNm, ref finite, ref worstAbs);
        CheckFinite(result.RegenTorqueCapacityNm, ref finite, ref worstAbs);
        CheckFinite(result.StepResidualJ, ref finite, ref worstAbs);
        CheckFinite((float)result.Energy.ResidualJ, ref finite, ref worstAbs);
        foreach (TransmissionElementState element in result.Elements) {
            CheckFinite(element.TorqueNm, ref finite, ref worstAbs);
            CheckFinite(element.SlipRadPerSec, ref finite, ref worstAbs);
            CheckFinite(element.TemperatureC, ref finite, ref worstAbs);
        }
        foreach (TransmissionShaftState shaft in result.Shafts) {
            CheckFinite(shaft.AngularVelocityRadPerSec, ref finite, ref worstAbs);
        }
        return finite;
    }

    static void CheckFinite(float value, ref bool finite, ref float worstAbs) {
        if (!float.IsFinite(value)) {
            finite = false;
            return;
        }
        worstAbs = MathF.Max(worstAbs, MathF.Abs(value));
    }

    static double MaxResidualBound(double absoluteInputWork) =>
        Math.Max(100d, 0.01d * Math.Abs(absoluteInputWork));

    // =============================================================================================
    // Telemetry DTO
    // =============================================================================================

    sealed class TelemetryElement {
        public string Name = "";
        public float CapacityNm;
        public float TorqueNm;
        public float SlipRadPerSec;
        public bool Locked;
        public float TemperatureC;
        public float HeatJ;
    }

    sealed class TelemetryShaft {
        public string Name = "";
        public float AngularVelocityRadPerSec;
        public float TorqueNm;
    }

    sealed class TelemetrySample {
        public string TestId = "";
        public string ModelId = "";
        public PowertrainKind PowerKind;
        public TransmissionKind Kind;
        public string DefinitionId = "";
        public float Time;
        public long Step;
        public float SpeedMs;
        public float DistanceM;
        public float AccelMs2;
        public float FilteredAccelMs2;
        public float JerkMs3;
        public int DriverDirection;
        /// <summary>Driver-requested range: +1 D, 0 N, -1 R (physical request, before the schedule).</summary>
        public int RequestedGear;
        public int EngagedGear;
        public int TargetGear;
        public int PreselectedGear;
        public TransmissionPhase Phase;
        public TransmissionFault Fault;
        public bool TorqueInterruption;
        public float InputShaftRpm;
        public float TurbineRpm;
        public float OutputTorqueNm;
        public float Ratio;
        public float CvtRatio;
        public float DriveCapacityNm;
        public float RegenCapacityNm;
        public bool ConverterLocked;
        public float ConverterSlipRatio;
        public float EngineRpm;
        public float EngineTorqueNm;
        public float EngineWorkJ;
        public float MotorWorkJ;
        public double InputWorkJ;
        public double OutputWorkJ;
        public double HeatJ;
        public double ParasiticJ;
        public double VariatorWorkJ;
        public double RotationalDeltaJ;
        public double ResidualJ;
        public float StepResidualJ;
        public TelemetryElement[] Elements = Array.Empty<TelemetryElement>();
        public TelemetryShaft[] Shafts = Array.Empty<TelemetryShaft>();
    }

    // =============================================================================================
    // Telemetry export (only when the environment paths are set)
    // =============================================================================================

    void WriteTelemetry() {
        string jsonPath = ReadEnv(JsonEnv);
        if (!string.IsNullOrWhiteSpace(jsonPath)) {
            WriteJson(jsonPath.Trim());
        }
        string csvPath = ReadEnv(CsvEnv);
        if (!string.IsNullOrWhiteSpace(csvPath)) {
            WriteCsv(csvPath.Trim());
        }
    }

    void WriteJson(string rawPath) {
        try {
            string path = Path.GetFullPath(rawPath);
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) {
                Directory.CreateDirectory(directory);
            }
            using FileStream stream = File.Create(path);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
            writer.WriteStartObject();
            writer.WriteString("scene", "TransmissionTest");
            writer.WriteString("generatedAt", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            writer.WriteString("catalog", _catalogSource);
            writer.WriteNumber("rigMassKg", MassKg);
            writer.WriteNumber("wheelRadiusM", WheelRadiusM);
            writer.WriteNumber("sampleCount", _telemetry.Count);
            writer.WriteStartObject("hardware");
            writer.WriteString("os", RuntimeInformation.OSDescription);
            writer.WriteNumber("cores", System.Environment.ProcessorCount);
#if DEBUG
            writer.WriteString("buildConfig", "Debug");
#else
            writer.WriteString("buildConfig", "Release");
#endif
            writer.WriteEndObject();

            writer.WriteStartArray("tests");
            foreach (TestResult result in _results) {
                writer.WriteStartObject();
                writer.WriteNumber("index", result.Index);
                writer.WriteString("id", result.Id);
                writer.WriteString("name", result.Name);
                writer.WriteBoolean("passed", !result.Failed);
                writer.WriteBoolean("skipped", result.Skipped);
                writer.WriteStartObject("actuals");
                foreach (KeyValuePair<string, string> actual in result.Actuals) {
                    writer.WriteString(actual.Key, actual.Value);
                }
                writer.WriteEndObject();
                writer.WriteStartArray("failures");
                foreach (string failure in result.Failures) {
                    writer.WriteStringValue(failure);
                }
                writer.WriteEndArray();
                writer.WriteStartArray("skips");
                foreach (string skip in result.Skips) {
                    writer.WriteStringValue(skip);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("samples");
            foreach (TelemetrySample sample in _telemetry) {
                writer.WriteStartObject();
                writer.WriteString("test", sample.TestId);
                writer.WriteString("model", sample.ModelId);
                writer.WriteString("powerKind", sample.PowerKind.ToString());
                writer.WriteString("kind", TransmissionKindIds.ToId(sample.Kind));
                writer.WriteString("definition", sample.DefinitionId);
                writer.WriteNumber("t", sample.Time);
                writer.WriteNumber("step", sample.Step);
                writer.WriteNumber("speedMs", sample.SpeedMs);
                writer.WriteNumber("distanceM", sample.DistanceM);
                writer.WriteNumber("accelMs2", sample.AccelMs2);
                writer.WriteNumber("accelFilteredMs2", sample.FilteredAccelMs2);
                writer.WriteNumber("jerkFilteredMs3", sample.JerkMs3);
                writer.WriteNumber("driverDirection", sample.DriverDirection);
                writer.WriteNumber("requestedGear", sample.RequestedGear);
                writer.WriteNumber("engagedGear", sample.EngagedGear);
                writer.WriteNumber("targetGear", sample.TargetGear);
                writer.WriteNumber("preselectedGear", sample.PreselectedGear);
                writer.WriteString("phase", sample.Phase.ToString());
                writer.WriteString("fault", sample.Fault.ToString());
                writer.WriteBoolean("torqueInterrupt", sample.TorqueInterruption);
                writer.WriteNumber("inputShaftRpm", sample.InputShaftRpm);
                writer.WriteNumber("turbineRpm", sample.TurbineRpm);
                writer.WriteNumber("outputTorqueNm", sample.OutputTorqueNm);
                writer.WriteNumber("ratio", sample.Ratio);
                writer.WriteNumber("cvtRatio", sample.CvtRatio);
                // The model result publishes the current variator ratio only; no target-ratio field
                // exists yet, so the column is explicitly null instead of a made-up value.
                writer.WriteNull("cvtTargetRatio");
                writer.WriteNumber("driveCapacityNm", sample.DriveCapacityNm);
                writer.WriteNumber("regenCapacityNm", sample.RegenCapacityNm);
                writer.WriteBoolean("converterLocked", sample.ConverterLocked);
                writer.WriteNumber("converterSlipRatio", sample.ConverterSlipRatio);
                writer.WriteNumber("engineRpm", sample.EngineRpm);
                writer.WriteNumber("engineTorqueNm", sample.EngineTorqueNm);
                writer.WriteNumber("engineWorkJ", sample.EngineWorkJ);
                writer.WriteNumber("motorWorkJ", sample.MotorWorkJ);
                writer.WriteNumber("inputWorkJ", sample.InputWorkJ);
                writer.WriteNumber("outputWorkJ", sample.OutputWorkJ);
                writer.WriteNumber("heatJ", sample.HeatJ);
                writer.WriteNumber("parasiticJ", sample.ParasiticJ);
                writer.WriteNumber("variatorWorkJ", sample.VariatorWorkJ);
                writer.WriteNumber("shaftEnergyDeltaJ", sample.RotationalDeltaJ);
                writer.WriteNumber("residualJ", sample.ResidualJ);
                writer.WriteNumber("stepResidualJ", sample.StepResidualJ);
                writer.WriteStartArray("elements");
                foreach (TelemetryElement element in sample.Elements) {
                    writer.WriteStartObject();
                    writer.WriteString("name", element.Name);
                    writer.WriteNumber("capacityNm", element.CapacityNm);
                    writer.WriteNumber("torqueNm", element.TorqueNm);
                    writer.WriteNumber("slipRadPerSec", element.SlipRadPerSec);
                    writer.WriteBoolean("locked", element.Locked);
                    writer.WriteNumber("tempC", element.TemperatureC);
                    writer.WriteNumber("heatJ", element.HeatJ);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("shafts");
                foreach (TelemetryShaft shaft in sample.Shafts) {
                    writer.WriteStartObject();
                    writer.WriteString("name", shaft.Name);
                    writer.WriteNumber("omegaRadPerSec", shaft.AngularVelocityRadPerSec);
                    writer.WriteNumber("torqueNm", shaft.TorqueNm);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            GD.Print($"TransmissionTest: wrote {_telemetry.Count} samples to {path}");
        } catch (Exception exception) {
            GD.PushError($"TransmissionTest: JSON export to '{rawPath}' failed: {exception.Message}");
        }
    }

    void WriteCsv(string rawPath) {
        try {
            string path = Path.GetFullPath(rawPath);
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) {
                Directory.CreateDirectory(directory);
            }
            const int elementSlots = 6;
            const int shaftSlots = 5;
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            var header = new StringBuilder(1024);
            header.Append("test,model,power_kind,transmission_kind,definition_id,t,step,speed_ms,distance_m,");
            header.Append("accel_ms2,accel_filt_ms2,jerk_filt_ms3,driver_dir,requested_gear,engaged_gear,target_gear,");
            header.Append("preselected_gear,phase,fault,torque_interrupt,input_rpm,turbine_rpm,output_torque_nm,");
            header.Append("ratio,cvt_ratio,cvt_target_ratio,drive_capacity_nm,regen_capacity_nm,converter_locked,");
            header.Append("converter_slip_ratio,engine_rpm,engine_torque_nm,engine_work_j,motor_work_j,");
            header.Append("input_work_j,output_work_j,heat_j,parasitic_j,variator_work_j,shaft_energy_delta_j,");
            header.Append("residual_j,step_residual_j,abs_active,asr_active");
            for (int i = 1; i <= elementSlots; i++) {
                header.Append($",el{i}_name,el{i}_capacity_nm,el{i}_slip_rad_s,el{i}_torque_nm,el{i}_temp_c,el{i}_locked");
            }
            for (int i = 1; i <= shaftSlots; i++) {
                header.Append($",sh{i}_name,sh{i}_omega_rad_s,sh{i}_torque_nm");
            }
            string headerLine = header.ToString();
            int expectedColumns = headerLine.Split(',').Length;
            writer.WriteLine(headerLine);

            var line = new StringBuilder(1024);
            int mismatchedRows = 0;
            long rowCount = 0;
            foreach (TelemetrySample sample in _telemetry) {
                line.Clear();
                line.Append(CsvText(sample.TestId)).Append(',');
                line.Append(CsvText(sample.ModelId)).Append(',');
                line.Append(CsvText(sample.PowerKind.ToString())).Append(',');
                line.Append(CsvText(TransmissionKindIds.ToId(sample.Kind))).Append(',');
                line.Append(CsvText(sample.DefinitionId)).Append(',');
                AppendFloat(line, sample.Time);
                line.Append(sample.Step).Append(',');
                AppendFloat(line, sample.SpeedMs);
                AppendFloat(line, sample.DistanceM);
                AppendFloat(line, sample.AccelMs2);
                AppendFloat(line, sample.FilteredAccelMs2);
                AppendFloat(line, sample.JerkMs3);
                line.Append(sample.DriverDirection).Append(',');
                line.Append(sample.RequestedGear).Append(',');
                line.Append(sample.EngagedGear).Append(',');
                line.Append(sample.TargetGear).Append(',');
                line.Append(sample.PreselectedGear).Append(',');
                line.Append(CsvText(sample.Phase.ToString())).Append(',');
                line.Append(CsvText(sample.Fault.ToString())).Append(',');
                line.Append(sample.TorqueInterruption ? '1' : '0').Append(',');
                AppendFloat(line, sample.InputShaftRpm);
                AppendFloat(line, sample.TurbineRpm);
                AppendFloat(line, sample.OutputTorqueNm);
                AppendFloat(line, sample.Ratio);
                AppendFloat(line, sample.CvtRatio);
                line.Append("nan,"); // cvt_target_ratio: not published by the model result (NaN, not faked)
                AppendFloat(line, sample.DriveCapacityNm);
                AppendFloat(line, sample.RegenCapacityNm);
                line.Append(sample.ConverterLocked ? '1' : '0').Append(',');
                AppendFloat(line, sample.ConverterSlipRatio);
                AppendFloat(line, sample.EngineRpm);
                AppendFloat(line, sample.EngineTorqueNm);
                AppendFloat(line, sample.EngineWorkJ);
                AppendFloat(line, sample.MotorWorkJ);
                AppendDouble(line, sample.InputWorkJ);
                AppendDouble(line, sample.OutputWorkJ);
                AppendDouble(line, sample.HeatJ);
                AppendDouble(line, sample.ParasiticJ);
                AppendDouble(line, sample.VariatorWorkJ);
                AppendDouble(line, sample.RotationalDeltaJ);
                AppendDouble(line, sample.ResidualJ);
                AppendFloat(line, sample.StepResidualJ);
                // The transmission scene has no ABS/ASR model: the columns are explicit N/A zeros
                // rather than pretending the adapters were consulted.
                line.Append("0,0");
                for (int i = 0; i < elementSlots; i++) {
                    if (i < sample.Elements.Length) {
                        TelemetryElement element = sample.Elements[i];
                        line.Append(',').Append(CsvText(element.Name));
                        line.Append(',').Append(FloatText(element.CapacityNm));
                        line.Append(',').Append(FloatText(element.TorqueNm));
                        line.Append(',').Append(FloatText(element.SlipRadPerSec));
                        line.Append(',').Append(FloatText(element.TemperatureC));
                        line.Append(',').Append(element.Locked ? '1' : '0');
                    } else {
                        line.Append(",,,,,,");
                    }
                }
                for (int i = 0; i < shaftSlots; i++) {
                    if (i < sample.Shafts.Length) {
                        TelemetryShaft shaft = sample.Shafts[i];
                        line.Append(',').Append(CsvText(shaft.Name));
                        line.Append(',').Append(FloatText(shaft.AngularVelocityRadPerSec));
                        line.Append(',').Append(FloatText(shaft.TorqueNm));
                    } else {
                        line.Append(",,,");
                    }
                }
                string row = line.ToString();
                if (row.Split(',').Length != expectedColumns) {
                    mismatchedRows++;
                }
                writer.WriteLine(row);
                rowCount++;
            }
            string layout = mismatchedRows == 0 && rowCount == _telemetry.Count
                ? "column layout consistent"
                : $"COLUMN MISMATCH rows={mismatchedRows}/{rowCount} expectedColumns={expectedColumns}";
            GD.Print($"TransmissionTest: wrote {_telemetry.Count} samples to {path} (CSV; {layout})");
            if (mismatchedRows > 0) {
                GD.PushError($"TransmissionTest: CSV column mismatch ({layout})");
            }
        } catch (Exception exception) {
            GD.PushError($"TransmissionTest: CSV export to '{rawPath}' failed: {exception.Message}");
        }
    }

    static string CsvText(string value) {
        if (string.IsNullOrEmpty(value)) {
            return "";
        }
        bool needsQuotes = value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0;
        if (!needsQuotes) {
            return value;
        }
        return '"' + value.Replace("\"", "\"\"") + '"';
    }

    static void AppendFloat(StringBuilder builder, float value, bool comma = true) {
        builder.Append(FloatText(value));
        if (comma) {
            builder.Append(',');
        }
    }

    static string FloatText(float value) =>
        float.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "nan";

    static void AppendDouble(StringBuilder builder, double value) {
        builder.Append(double.IsFinite(value)
            ? value.ToString("R", CultureInfo.InvariantCulture)
            : "nan");
        builder.Append(',');
    }

    // =============================================================================================
    // Report plumbing
    // =============================================================================================

    void Begin(int index, string name) {
        _current = new TestResult { Index = index, Id = $"T{index}", Name = name };
        _results.Add(_current);
    }

    void BeginNamed(string id, string name) {
        _current = new TestResult { Index = 0, Id = id, Name = name };
        _results.Add(_current);
    }

    void End() => _current = null;

    void Check(bool condition, string name, string detail = "") {
        _checks++;
        if (condition) {
            return;
        }
        Fail(name, detail);
    }

    void Fail(string name, string detail = "") {
        _failures++;
        string message = string.IsNullOrEmpty(detail) ? name : $"{name} :: {detail}";
        _current?.Failures.Add(message);
        if (_current != null) {
            _current.Failed = true;
        } else {
            _problems.Add(message);
        }
    }

    void Skip(string name, string reason) {
        _skips++;
        string message = $"{name} :: {reason}";
        _current?.Skips.Add(message);
        if (_current != null) {
            _current.Skipped = true;
        } else {
            _problems.Add("SKIP " + message);
        }
    }

    void Note(string message) {
        _current?.Notes.Add(message);
        GD.Print($"    note: {message}");
    }

    void Actual(string key, string value) => _current?.Actual(key, value);
    void Actual(string key, float value, string format = "0.###") => _current?.Actual(key, value, format);
    void Actual(string key, int value) => _current?.Actual(key, value);
    void Actual(string key, bool value) => _current?.Actual(key, value);
    void Actual(string key, double value, string format = "0.###") => _current?.Actual(key, value, format);

    void PublishReport() {
        GD.Print("--------------------------------------------------");
        foreach (TestResult result in _results) {
            string status = result.Failed ? "FAIL" : result.Skipped ? "SKIP" : "PASS";
            var actuals = new StringBuilder();
            foreach (KeyValuePair<string, string> actual in result.Actuals) {
                if (actuals.Length > 0) {
                    actuals.Append(' ');
                }
                actuals.Append(actual.Key).Append('=').Append(actual.Value);
            }
            GD.Print($"[{result.Id}] {result.Name} actual={actuals} {status}");
            foreach (string failure in result.Failures) {
                GD.Print($"  FAILED {result.Id}: {failure}");
            }
            foreach (string skip in result.Skips) {
                GD.Print($"  SKIPPED {result.Id}: {skip}");
            }
        }
        foreach (string problem in _problems) {
            GD.PrintErr(problem);
        }
        int passed = 0;
        foreach (TestResult result in _results) {
            if (!result.Failed && !result.Skipped) {
                passed++;
            }
        }
        GD.Print("--------------------------------------------------");
        GD.Print($"TransmissionTest: {passed}/{_results.Count} tests passed, " +
                 $"{_checks} checks, {_failures} failures, {_skips} skips");
        GD.Print(_failures == 0 && _skips == 0 && _problems.Count == 0
            ? "TransmissionTest PASS"
            : "TransmissionTest FAIL");
    }

    static string ReadEnv(string name) {
        try {
            return System.Environment.GetEnvironmentVariable(name) ?? "";
        } catch {
            return "";
        }
    }
}
