using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// P4 headless acceptance tests for <see cref="InductionMotorVvvfModel"/> — the engine-independent
/// average induction-motor + simplified V/f drive model (docs/electrified-powertrain-impl.md §3.2/§3.4,
/// prompt contract for the selectable VVVF drive).
///
/// <para>Deterministic and free of Godot/IO/wall-clock/randomness. Checks: slip sign and electrical
/// frequency ordering at 1000 rpm motoring vs regen, standstill excitation, constant-V/f below base and
/// constant voltage + flux &lt; 1 above base, DC-bus voltage limiting, torque/regen boundary scales and
/// their interlocks, pull-out (breakdown-slip) derate, VVVF-only extra loss (iron + switching, zero when
/// HV off / paused), carrier modes (fixed / synchronous / segmented) with a slew limit, segmented-band
/// hysteresis, stator-current provenance (Estimated/Unavailable), load estimate, bit-exact determinism
/// and <c>Reset</c> reproducibility, hostile finite inputs/definitions, and allocation-free
/// <see cref="InductionMotorVvvfModel.Step"/>.</para>
///
/// Prints <c>VvvfDriveTests: N checks, M failures</c> plus one PASS/FAIL line; <c>Run</c> returns 0 for
/// PASS and 1 for FAIL.
/// </summary>
internal static class VvvfDriveTests {
    const float Dt = 1f / 60f;
    const float BusHigh = 1000f; // lifts the 0.45·bus cap above BaseVoltageV so pure V/f can be observed
    const float PeakTorqueNm = 2400f;
    const float PeakPowerKw = 250f;
    const int DefaultPolePairs = 4;
    const float DefaultBaseFrequencyHz = 140f;
    const float DefaultBaseVoltageV = 400f;
    const float RatedSlipAtFullTorque = 0.025f / 0.6f;

    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        TestConstructorContract();
        TestSlipAndElectricalFrequency();
        TestStandstillExcitation();
        TestVfBelowBaseAndFieldWeakening();
        TestDcBusVoltageLimit();
        TestTorqueScalesAndInterlocks();
        TestBreakdownSlipDerate();
        TestExtraLoss();
        TestExtraLossGates();
        TestCarrierModes();
        TestCarrierSlewLimit();
        TestSegmentedHysteresis();
        TestStatorCurrentProvenance();
        TestLoadEstimate();
        TestDeterminism();
        TestResetReproducibility();
        TestHostileInputs();
        TestHostileDefinition();
        TestStepAllocation();

        Console.WriteLine($"VvvfDriveTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("VvvfDriveTests PASS");
            return 0;
        }

        Console.WriteLine("VvvfDriveTests FAIL");
        return 1;
    }

    // -------------------------------------------------------------------------------------------
    // Constructor contract: null rejection, Definition identity and ctor equivalence.
    // -------------------------------------------------------------------------------------------
    static void TestConstructorContract() {
        bool threwForInduction = false;
        try {
            _ = new InductionMotorVvvfModel((InductionMotorDefinition)null!);
        } catch (ArgumentNullException) {
            threwForInduction = true;
        }

        Check(threwForInduction, "null InductionMotorDefinition throws ArgumentNullException");

        bool threwForMotor = false;
        try {
            _ = new InductionMotorVvvfModel((ElectricMotorDefinition)null!);
        } catch (ArgumentNullException) {
            threwForMotor = true;
        }

        Check(threwForMotor, "null ElectricMotorDefinition throws ArgumentNullException");

        bool threwForNullInductionMember = false;
        bool constructedWithNullInductionMember = false;
        InductionMotorVvvfModel? nullInductionModel = null;
        try {
            nullInductionModel = new InductionMotorVvvfModel(new ElectricMotorDefinition { Induction = null! });
            constructedWithNullInductionMember = true;
        } catch (ArgumentNullException) {
            threwForNullInductionMember = true;
        }

        Check(constructedWithNullInductionMember && !threwForNullInductionMember,
            "missing ElectricMotorDefinition.Induction falls back to a fresh default definition");
        Check(nullInductionModel != null && nullInductionModel.Definition != null &&
              nullInductionModel.Definition.PolePairs == DefaultPolePairs,
            "fallback induction definition carries the documented dev-profile parameters");

        InductionMotorDefinition induction = BuildInduction();
        var model = new InductionMotorVvvfModel(induction);
        Check(ReferenceEquals(model.Definition, induction), "Definition returns the supplied induction definition");

        // The induction-only ctor documents the dev-profile fallback references (2400 N·m / 250 kW),
        // which are exactly ElectricMotorDefinition's field defaults: both ctors must agree.
        var fallbackModel = new InductionMotorVvvfModel(BuildInduction());
        var exactModel = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        var a = Sample(fallbackModel, Dt, OmegaForRotorHz(1000f / 60f * DefaultPolePairs), 2400f, 0f, BusHigh);
        var b = Sample(exactModel, Dt, OmegaForRotorHz(1000f / 60f * DefaultPolePairs), 2400f, 0f, BusHigh);
        Check(SameOutputs(a, b), "induction-only ctor matches ElectricMotorDefinition default ratings");
    }

    // -------------------------------------------------------------------------------------------
    // Slip sign / electrical-frequency ordering at 1000 rpm: motoring f_e > f_rotor > regen f_e.
    // -------------------------------------------------------------------------------------------
    static void TestSlipAndElectricalFrequency() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        float omega = 1000f * MathF.PI / 30f; // 1000 rpm
        float rotorHz = 1000f / 60f * DefaultPolePairs; // 66.6667 Hz
        float fSynchronous = rotorHz; // slip = 0 at zero request
        float omegaZeroSlip = OmegaForRotorHz(fSynchronous);

        var idle = Sample(model, Dt, omegaZeroSlip, 0f, 0f, BusHigh);
        CheckNear(idle.state.ElectricalFrequencyHz, rotorHz, 0.02f,
            "zero request at 1000 rpm => f_e == f_rotor (slip 0)");
        CheckNear(idle.state.Slip, 0f, 1e-6f, "zero request => zero slip");

        var motoring = Sample(model, Dt, omega, PeakTorqueNm, 0f, BusHigh);
        CheckNear(motoring.state.Slip, RatedSlipAtFullTorque, 5e-4f,
            "full drive request => slip = RatedSlip/0.6 (positive)");
        Check(motoring.state.Slip > 0f, "motoring slip is positive");
        Check(motoring.state.ElectricalFrequencyHz > rotorHz,
            $"motoring f_e ({motoring.state.ElectricalFrequencyHz:G6}) > f_rotor ({rotorHz:G6})");
        CheckNear(motoring.state.ElectricalFrequencyHz, rotorHz / (1f - RatedSlipAtFullTorque), 0.02f,
            "motoring f_e = f_rotor/(1-slip)");

        var regen = Sample(model, Dt, omega, 0f, PeakTorqueNm, BusHigh);
        CheckNear(regen.state.Slip, -RatedSlipAtFullTorque, 5e-4f,
            "full regen request => equal-magnitude negative slip");
        Check(regen.state.Slip < 0f, "regen slip is negative");
        Check(regen.state.ElectricalFrequencyHz < rotorHz,
            $"regen f_e ({regen.state.ElectricalFrequencyHz:G6}) < f_rotor ({rotorHz:G6})");
        CheckNear(regen.state.ElectricalFrequencyHz, rotorHz / (1f + RatedSlipAtFullTorque), 0.02f,
            "regen f_e = f_rotor/(1-|slip|)");
        CheckNear(MathF.Abs(regen.state.Slip), MathF.Abs(motoring.state.Slip), 1e-6f,
            "motoring and regen slip magnitudes match at the same request");

        var halfLoad = Sample(model, Dt, omega, 0.5f * PeakTorqueNm, 0f, BusHigh);
        Check(halfLoad.state.Slip > 0f && halfLoad.state.Slip < motoring.state.Slip,
            "slip grows with torque demand (half load between 0 and full load)");
        Check(halfLoad.state.ElectricalFrequencyHz > rotorHz &&
              halfLoad.state.ElectricalFrequencyHz < motoring.state.ElectricalFrequencyHz,
            "motoring f_e ordering is monotonic in torque demand");

        Check(motoring.state.Available, "model state is Available");
        Check(motoring.state.Model == MotorDriveModel.ImVvvf, "state.Model == ImVvvf");
        Check(motoring.state.PolePairs == DefaultPolePairs, "state.PolePairs copied from the definition");
        Check(motoring.state.ExcitationEnabled, "HV ready + live dt => excitation enabled");
        CheckNear(motoring.DriveTorqueScale, 1f, 1e-3f,
            "base-speed full-drive torque scale is flux²·derate = 1");
    }

    // -------------------------------------------------------------------------------------------
    // Standstill: excitation frequency is non-zero (audio must not see a false 0 Hz) and V/f/flux stay
    // well-formed; with zero request the machine is de-fluxed to the documented lower clamp.
    // -------------------------------------------------------------------------------------------
    static void TestStandstillExcitation() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));

        var loaded = Sample(model, Dt, 0f, PeakTorqueNm, 0f, BusHigh);
        CheckNear(loaded.state.ElectricalFrequencyHz, RatedSlipAtFullTorque * DefaultBaseFrequencyHz, 0.02f,
            "standstill excitation f_e = |slip|·BaseFrequency");
        Check(loaded.state.ElectricalFrequencyHz > 0f, "standstill full request publishes a non-zero f_e");
        CheckNear(loaded.state.FluxPerUnit, 1f, 2e-3f, "standstill V/f keeps base flux");
        CheckNear(loaded.state.StatorVoltageV,
            DefaultBaseVoltageV * (loaded.state.ElectricalFrequencyHz / DefaultBaseFrequencyHz), 0.05f,
            "standstill stator voltage follows the linear V/f line");
        Check(loaded.state.ExcitationEnabled, "standstill with HV ready reports excitation enabled");

        var idle = Sample(model, Dt, 0f, 0f, 0f, BusHigh);
        Check(idle.state.ElectricalFrequencyHz == 0f, "standstill with no request has 0 Hz electrical frequency");
        CheckNear(idle.state.FluxPerUnit, 0.1f, 1e-4f, "zero-frequency flux sits on the documented 0.1 lower clamp");
        Check(float.IsFinite(idle.state.StatorVoltageV) && idle.state.StatorVoltageV >= 0f,
            "zero-request standstill voltage stays finite and non-negative");
    }

    // -------------------------------------------------------------------------------------------
    // V/f: linear below base frequency, constant base voltage + flux < 1 (field weakening) above it.
    // -------------------------------------------------------------------------------------------
    static void TestVfBelowBaseAndFieldWeakening() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));

        var at35 = Sample(model, Dt, OmegaForRotorHz(35f), 0f, 0f, BusHigh);
        var at70 = Sample(model, Dt, OmegaForRotorHz(70f), 0f, 0f, BusHigh);
        var at140 = Sample(model, Dt, OmegaForRotorHz(140f), 0f, 0f, BusHigh);
        var at210 = Sample(model, Dt, OmegaForRotorHz(210f), 0f, 0f, BusHigh);
        var at280 = Sample(model, Dt, OmegaForRotorHz(280f), 0f, 0f, BusHigh);

        CheckNear(at35.state.StatorVoltageV, DefaultBaseVoltageV * (35f / DefaultBaseFrequencyHz), 0.1f,
            "35 Hz: V = BaseVoltage·f_e/BaseFrequency");
        CheckNear(at70.state.StatorVoltageV, DefaultBaseVoltageV * (70f / DefaultBaseFrequencyHz), 0.1f,
            "70 Hz: V = BaseVoltage·f_e/BaseFrequency");
        CheckNear(at70.state.StatorVoltageV, 2f * at35.state.StatorVoltageV, 0.2f,
            "below base frequency V is linear in f_e (2× frequency => 2× voltage)");
        CheckNear(at140.state.StatorVoltageV, DefaultBaseVoltageV, 0.1f,
            "at base frequency V == BaseVoltage");
        CheckNear(at35.state.FluxPerUnit, 1f, 2e-3f, "below base frequency flux stays at 1 pu");
        CheckNear(at70.state.FluxPerUnit, 1f, 2e-3f, "constant V/f keeps flux at 1 pu");

        CheckNear(at210.state.StatorVoltageV, DefaultBaseVoltageV, 0.1f,
            "above base frequency voltage stays at BaseVoltage");
        CheckNear(at280.state.StatorVoltageV, DefaultBaseVoltageV, 0.1f,
            "further above base frequency voltage is still BaseVoltage (no voltage rise)");
        Check(at210.state.FluxPerUnit < 1f, "above base frequency flux drops below 1 pu (field weakening)");
        Check(at280.state.FluxPerUnit < at210.state.FluxPerUnit,
            "flux keeps falling with frequency above base");
        CheckNear(at210.state.FluxPerUnit, DefaultBaseFrequencyHz / 210f, 2e-3f,
            "field-weakening flux = BaseFrequency/f_e");
        CheckNear(at280.state.FluxPerUnit, DefaultBaseFrequencyHz / 280f, 2e-3f,
            "field-weakening flux = BaseFrequency/f_e at 280 Hz");
    }

    // -------------------------------------------------------------------------------------------
    // DC-bus voltage cap: V <= 0.45·bus (line-to-line RMS); invalid bus falls back to the nominal value.
    // -------------------------------------------------------------------------------------------
    static void TestDcBusVoltageLimit() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));

        var at70Bus500 = Sample(model, Dt, OmegaForRotorHz(70f), 0f, 0f, 500f);
        var at140Bus500 = Sample(model, Dt, OmegaForRotorHz(140f), 0f, 0f, 500f);
        CheckNear(at70Bus500.state.StatorVoltageV, 200f, 0.1f,
            "DC-bus cap does not clip a voltage below the limit (200 V < 0.45·500)");
        CheckNear(at140Bus500.state.StatorVoltageV, 0.45f * 500f, 0.1f,
            "stator voltage is capped at 0.45·DC bus");
        CheckNear(at140Bus500.state.FluxPerUnit, 225f / DefaultBaseVoltageV, 2e-3f,
            "DC-bus clipping reduces flux below 1 pu");

        var nanBus = Sample(model, Dt, OmegaForRotorHz(140f), 0f, 0f, float.NaN);
        var zeroBus = Sample(model, Dt, OmegaForRotorHz(140f), 0f, 0f, 0f);
        var negativeBus = Sample(model, Dt, OmegaForRotorHz(140f), 0f, 0f, -600f);
        CheckNear(nanBus.state.StatorVoltageV, 0.45f * 600f, 0.1f,
            "NaN DC bus falls back to DcBusNominalV for the voltage limit");
        CheckNear(zeroBus.state.StatorVoltageV, 0.45f * 600f, 0.1f,
            "zero DC bus falls back to DcBusNominalV for the voltage limit");
        CheckNear(negativeBus.state.StatorVoltageV, 0.45f * 600f, 0.1f,
            "negative DC bus falls back to DcBusNominalV for the voltage limit");
    }

    // -------------------------------------------------------------------------------------------
    // Torque/regen boundary scales: [0,1], flux²/field-weakening behavior and hard interlock gating.
    // -------------------------------------------------------------------------------------------
    static void TestTorqueScalesAndInterlocks() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        float omega70 = OmegaForRotorHz(70f);

        var basePoint = Sample(model, Dt, omega70, 1200f, 600f, BusHigh);
        CheckInUnitRange(basePoint.DriveTorqueScale, "drive torque scale");
        CheckInUnitRange(basePoint.RegenTorqueScale, "regen torque scale");
        CheckNear(basePoint.DriveTorqueScale, 1f, 1e-3f,
            "base-speed mid-load drive scale is 1 (knee below breakdown)");
        CheckNear(basePoint.RegenTorqueScale, 1f, 1e-3f,
            "base-speed mid-load regen scale is 1");

        // No request => zero slip, so f_e == 280 Hz exactly and flux = 140/280 = 0.5.
        var weakField = Sample(model, Dt, OmegaForRotorHz(280f), 0f, 0f, BusHigh);
        CheckNear(weakField.DriveTorqueScale, 0.25f, 2e-3f,
            "field weakening scales the drive boundary by flux² (0.5²)");
        CheckNear(weakField.RegenTorqueScale, 0.25f, 2e-3f,
            "field weakening scales the regen boundary by flux² (0.5²)");

        var airborne = Sample(model, Dt, omega70, PeakTorqueNm, 0f, BusHigh, grounded: false);
        Check(airborne.DriveTorqueScale == 0f && airborne.RegenTorqueScale == 0f,
            "airborne vehicle: both boundary scales are 0");
        var notPermitted = Sample(model, Dt, omega70, PeakTorqueNm, 0f, BusHigh, permitted: false);
        Check(notPermitted.DriveTorqueScale == 0f && notPermitted.RegenTorqueScale == 0f,
            "drive interlock: both boundary scales are 0");
        var noHv = Sample(model, Dt, omega70, PeakTorqueNm, 0f, BusHigh, hv: false);
        Check(noHv.DriveTorqueScale == 0f && noHv.RegenTorqueScale == 0f,
            "HV not ready: both boundary scales are 0");
        var paused = Sample(model, 0f, omega70, PeakTorqueNm, 0f, BusHigh);
        Check(paused.DriveTorqueScale == 0f && paused.RegenTorqueScale == 0f,
            "paused step (dt = 0): both boundary scales are 0");
        var hostileDt = Sample(model, float.NaN, omega70, PeakTorqueNm, 0f, BusHigh);
        Check(hostileDt.DriveTorqueScale == 0f && hostileDt.RegenTorqueScale == 0f,
            "NaN dt: both boundary scales are 0");

        // A grid of operating points must always stay inside [0,1].
        bool allInRange = true;
        for (int i = 0; i < 40; i++) {
            float omega = (i - 20) * 25f;
            float drive = (i % 5) * 700f;
            float regen = (i % 3) * 900f;
            var grid = Sample(model, Dt, omega, drive, regen, i % 2 == 0 ? 600f : BusHigh);
            if (!IsUnitRange(grid.DriveTorqueScale) || !IsUnitRange(grid.RegenTorqueScale)) {
                allInRange = false;
            }
        }

        Check(allInRange, "torque scales stay inside [0,1] over a hostile operating grid");
    }

    // -------------------------------------------------------------------------------------------
    // Pull-out slip: the boundary collapses as |slip| approaches BreakdownSlip.
    // -------------------------------------------------------------------------------------------
    static void TestBreakdownSlipDerate() {
        var induction = BuildInduction();
        induction.RatedSlip = 0.10f; // full request reaches BreakdownSlip -> torque collapse
        induction.BreakdownSlip = 0.16f;
        var model = new InductionMotorVvvfModel(BuildMotor(induction));
        float omega70 = OmegaForRotorHz(70f);

        var nearBreakdown = Sample(model, Dt, omega70, PeakTorqueNm, 0f, BusHigh);
        CheckNear(nearBreakdown.state.Slip, induction.BreakdownSlip, 1e-4f,
            "full request clamps |slip| to BreakdownSlip");
        CheckNear(nearBreakdown.DriveTorqueScale, 0f, 1e-4f,
            "at BreakdownSlip the drive boundary collapses to 0");
        Check(nearBreakdown.state.ElectricalFrequencyHz > 0f,
            "torque collapse still publishes a finite positive electrical frequency");

        var midLoad = Sample(model, Dt, omega70, 0.3f * PeakTorqueNm, 0f, BusHigh);
        Check(midLoad.state.Slip > 0f && midLoad.state.Slip < 0.5f * induction.BreakdownSlip,
            "mid load keeps slip below half of BreakdownSlip");
        Check(midLoad.DriveTorqueScale > nearBreakdown.DriveTorqueScale + 0.5f,
            "drive boundary is much larger below the pull-out slip than at it");
        Check(midLoad.RegenTorqueScale >= 0f && midLoad.RegenTorqueScale <= 1f,
            "regen boundary stays in range at the breakdown-slip configuration");
    }

    // -------------------------------------------------------------------------------------------
    // VVVF-only extra loss: iron scales with f^1.5·flux², switching with carrier·currentPu²; the
    // generic motor model keeps owning copper/conversion loss (no double counting here).
    // -------------------------------------------------------------------------------------------
    static void TestExtraLoss() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        var result = Sample(model, Dt, OmegaForRotorHz(70f), PeakTorqueNm, 0f, BusHigh);
        Check(result.ExtraLossKw >= 0f, "extra loss is non-negative");
        Check(result.state.ExtraLossKw == result.ExtraLossKw, "StepResult and state publish the same extra loss");
        float expected = ExpectedExtraLoss(result.state, 1f);
        CheckNear(result.ExtraLossKw, expected, 2e-3f,
            "extra loss matches iron + switching formula at full load");

        var noLoad = Sample(model, Dt, OmegaForRotorHz(70f), 0f, 0f, BusHigh);
        CheckNear(noLoad.ExtraLossKw,
            0.45f * MathF.Pow(70f / DefaultBaseFrequencyHz, 1.5f), 2e-3f,
            "no-load extra loss is iron loss only (switching scales with current)");
        Check(noLoad.ExtraLossKw < result.ExtraLossKw, "loaded extra loss exceeds no-load iron loss");

        var lowSpeed = Sample(model, Dt, OmegaForRotorHz(35f), PeakTorqueNm, 0f, BusHigh);
        Check(lowSpeed.ExtraLossKw < result.ExtraLossKw,
            "lower electrical frequency reduces the iron component of the extra loss");

        // Higher carrier at the same electrical operating point => higher switching loss. The carrier is
        // varied through the synchronous pulse ratio (CarrierNominalHz is both the fixed-mode target and
        // the loss reference, so raising it alone would cancel out in the loss formula).
        var normalCarrierInduction = BuildInduction();
        normalCarrierInduction.CarrierMode = MotorModulationMode.SynchronousPwm;
        normalCarrierInduction.SynchronousPulseRatio = 20f;
        var highCarrierInduction = BuildInduction();
        highCarrierInduction.CarrierMode = MotorModulationMode.SynchronousPwm;
        highCarrierInduction.SynchronousPulseRatio = 30f;
        var normalCarrierModel = new InductionMotorVvvfModel(BuildMotor(normalCarrierInduction));
        var highCarrierModel = new InductionMotorVvvfModel(BuildMotor(highCarrierInduction));
        var normalCarrier = WarmCarrier(normalCarrierModel, 200f, PeakTorqueNm);
        var highCarrier = WarmCarrier(highCarrierModel, 200f, PeakTorqueNm);
        Check(normalCarrier.state.CarrierFrequencyHz > 4000f &&
              normalCarrier.state.CarrierFrequencyHz < 5000f,
            $"pulse-ratio carrier at 20× lands between 4 and 5 kHz (actual={normalCarrier.state.CarrierFrequencyHz:G6})");
        CheckNear(highCarrier.state.CarrierFrequencyHz, 6000f, 1f,
            "pulse-ratio carrier clamps at CarrierMaxHz (30× would exceed 6 kHz)");
        float normalExpected = ExpectedExtraLoss(normalCarrier.state, 1f);
        float highExpected = ExpectedExtraLoss(highCarrier.state, 1f);
        CheckNear(normalCarrier.ExtraLossKw, normalExpected, 2e-3f,
            "switching loss scales linearly with the commanded carrier (normal carrier)");
        CheckNear(highCarrier.ExtraLossKw, highExpected, 2e-3f,
            "switching loss scales linearly with the commanded carrier (high carrier)");
        float currentPu = Math.Clamp(1f / MathF.Max(normalCarrier.state.FluxPerUnit, 0.05f), 0f, 1.5f);
        float expectedGain = 0.30f *
                             (highCarrier.state.CarrierFrequencyHz - normalCarrier.state.CarrierFrequencyHz) /
                             4000f * currentPu * currentPu;
        CheckNear(highCarrier.ExtraLossKw - normalCarrier.ExtraLossKw, expectedGain, 3e-3f,
            "raising only the carrier raises only the switching-loss share");
    }

    /// <summary>
    /// Extra loss the average model must report for a flux/current operating point (test-side mirror of
    /// the documented formula, using only the published state):
    /// iron = IronLoss·(f_e/Base)^1.5·flux², switching = SwitchingLoss·(carrier/CarrierNominal)·currentPu².
    /// </summary>
    static float ExpectedExtraLoss(in ElectricDriveState state, float torquePu) {
        float iron = 0.45f *
                     MathF.Pow(state.ElectricalFrequencyHz / DefaultBaseFrequencyHz, 1.5f) *
                     state.FluxPerUnit * state.FluxPerUnit;
        float currentPu = Math.Clamp(torquePu / MathF.Max(state.FluxPerUnit, 0.05f), 0f, 1.5f);
        float switching = 0.30f * (state.CarrierFrequencyHz / 4000f) * currentPu * currentPu;
        return iron + switching;
    }

    // -------------------------------------------------------------------------------------------
    // Extra loss is energy: zero when the HV bus is off or the step is paused / interlocked.
    // -------------------------------------------------------------------------------------------
    static void TestExtraLossGates() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        float omega70 = OmegaForRotorHz(70f);

        var noHv = Sample(model, Dt, omega70, PeakTorqueNm, 0f, BusHigh, hv: false);
        Check(noHv.ExtraLossKw == 0f, "HV not ready => extra loss 0");
        Check(noHv.state.ExtraLossKw == 0f, "HV not ready => state extra loss 0");
        Check(noHv.state.Modulation == MotorModulationMode.None, "HV not ready => modulation None");
        Check(noHv.state.CarrierFrequencyHz == 0f, "HV not ready => carrier frequency 0");
        Check(!noHv.state.ExcitationEnabled, "HV not ready => excitation disabled");

        var paused = Sample(model, 0f, omega70, PeakTorqueNm, 0f, BusHigh);
        Check(paused.ExtraLossKw == 0f, "dt = 0 => extra loss 0");
        Check(!paused.state.ExcitationEnabled, "dt = 0 => excitation disabled");
        Check(paused.state.Modulation == MotorModulationMode.FixedCarrier,
            "dt = 0 => frozen modulation mode is still reported (only HV-off reports None)");
        CheckInCarrierRange(paused.state, 2000f, 6000f, "dt = 0 frozen carrier");

        var notPermitted = Sample(model, Dt, omega70, PeakTorqueNm, 0f, BusHigh, permitted: false);
        Check(notPermitted.ExtraLossKw == 0f,
            "drive interlock => inverter not modulating, extra loss 0");
    }

    // -------------------------------------------------------------------------------------------
    // Carrier modes: fixed, synchronous pulse ratio and segmented bands all publish a carrier inside
    // [CarrierMinHz, CarrierMaxHz] and the modulation mode from the definition.
    // -------------------------------------------------------------------------------------------
    static void TestCarrierModes() {
        var fixedModel = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        var fixedResult = Sample(fixedModel, Dt, OmegaForRotorHz(70f), 0f, 0f, BusHigh);
        CheckNear(fixedResult.state.CarrierFrequencyHz, 4000f, 1f, "fixed mode carrier == CarrierNominalHz");
        Check(fixedResult.state.Modulation == MotorModulationMode.FixedCarrier,
            "fixed mode publishes FixedCarrier modulation");

        var syncInduction = BuildInduction();
        syncInduction.CarrierMode = MotorModulationMode.SynchronousPwm;
        syncInduction.SynchronousPulseRatio = 15f;
        var syncModel = new InductionMotorVvvfModel(BuildMotor(syncInduction));
        Sample(syncModel, Dt, OmegaForRotorHz(200f), 0f, 0f, BusHigh);
        for (int i = 0; i < 40; i++) {
            Sample(syncModel, Dt, OmegaForRotorHz(200f), 0f, 0f, BusHigh);
        }

        var syncHigh = Sample(syncModel, Dt, OmegaForRotorHz(200f), 0f, 0f, BusHigh);
        CheckNear(syncHigh.state.CarrierFrequencyHz, 3000f, 1f,
            "synchronous mode carrier == pulse ratio × f_e (15×200 Hz)");
        Check(syncHigh.state.Modulation == MotorModulationMode.SynchronousPwm,
            "synchronous mode publishes SynchronousPwm modulation");

        for (int i = 0; i < 60; i++) {
            Sample(syncModel, Dt, OmegaForRotorHz(60f), 0f, 0f, BusHigh);
        }

        var syncLow = Sample(syncModel, Dt, OmegaForRotorHz(60f), 0f, 0f, BusHigh);
        CheckNear(syncLow.state.CarrierFrequencyHz, 2000f, 1f,
            "synchronous carrier below range clamps to CarrierMinHz");
        CheckInCarrierRange(syncLow.state, 2000f, 6000f, "synchronous clamp");

        var segmentedInduction = BuildInduction();
        segmentedInduction.CarrierMode = MotorModulationMode.SegmentedCarrier;
        var segmentedModel = new InductionMotorVvvfModel(BuildMotor(segmentedInduction));

        var segmentedLow = WarmSegmented(segmentedModel, 20f, 40);
        CheckNear(segmentedLow.CarrierFrequencyHz, 2000f, 1f, "segmented low band carrier");
        Check(segmentedLow.Modulation == MotorModulationMode.SegmentedCarrier,
            "segmented mode publishes SegmentedCarrier modulation");
        CheckInCarrierRange(segmentedLow, 2000f, 6000f, "segmented low band");

        var segmentedMid = WarmSegmented(segmentedModel, 70f, 40);
        CheckNear(segmentedMid.CarrierFrequencyHz, 3200f, 1f, "segmented mid band carrier (70 Hz)");

        var segmentedHigh = WarmSegmented(segmentedModel, 150f, 60);
        CheckNear(segmentedHigh.CarrierFrequencyHz, 5000f, 1f, "segmented high band carrier (150 Hz)");
        CheckInCarrierRange(segmentedHigh, 2000f, 6000f, "segmented high band");
    }

    static ElectricDriveState WarmSegmented(InductionMotorVvvfModel model, float rotorHz, int steps) {
        ElectricDriveState state = default;
        for (int i = 0; i < steps; i++) {
            state = model.Step(Dt, OmegaForRotorHz(rotorHz), 0f, 0f, BusHigh, true, true, true).State;
        }

        return state;
    }

    /// <summary>Settle the slew-limited carrier for a fixed operating point and return the final result.</summary>
    static (float DriveTorqueScale, float RegenTorqueScale, float ExtraLossKw, ElectricDriveState state)
        WarmCarrier(InductionMotorVvvfModel model, float rotorHz, float driveRequestNm) {
        var result = model.Step(Dt, OmegaForRotorHz(rotorHz), driveRequestNm, 0f, BusHigh, true, true, true);
        for (int i = 1; i < 40; i++) {
            result = model.Step(Dt, OmegaForRotorHz(rotorHz), driveRequestNm, 0f, BusHigh, true, true, true);
        }

        return (result.DriveTorqueScale, result.RegenTorqueScale, result.ExtraLossKw, result.State);
    }

    // -------------------------------------------------------------------------------------------
    // Carrier slew: no step may change the carrier faster than CarrierSlewHzPerSecond·dt.
    // -------------------------------------------------------------------------------------------
    static void TestCarrierSlewLimit() {
        var induction = BuildInduction();
        induction.CarrierMode = MotorModulationMode.SynchronousPwm;
        induction.SynchronousPulseRatio = 15f;
        var model = new InductionMotorVvvfModel(BuildMotor(induction));

        float previous = model.Step(Dt, OmegaForRotorHz(200f), 0f, 0f, BusHigh, true, true, true)
            .State.CarrierFrequencyHz;
        float maxDelta = 6000f * Dt;
        float observedMax = 0f;
        bool carrierMoved = false;
        for (int i = 0; i < 120; i++) {
            float rotorHz = i % 2 == 0 ? 380f : 180f; // big alternating target jumps
            float carrier = model.Step(Dt, OmegaForRotorHz(rotorHz), 0f, 0f, BusHigh, true, true, true)
                .State.CarrierFrequencyHz;
            float delta = MathF.Abs(carrier - previous);
            observedMax = MathF.Max(observedMax, delta);
            carrierMoved |= delta > 1e-3f;
            previous = carrier;
        }

        Check(carrierMoved, "synchronous carrier actually moves with the fundamental frequency");
        Check(observedMax <= maxDelta + 1e-3f,
            $"carrier slew per 1/60 s step bounded by slew limit (max={observedMax:G6}, limit={maxDelta:G6})");

        float beforeFast = previous;
        float carrierFast = model.Step(0.005f, OmegaForRotorHz(60f), 0f, 0f, BusHigh, true, true, true)
            .State.CarrierFrequencyHz;
        Check(MathF.Abs(carrierFast - beforeFast) <= 6000f * 0.005f + 1e-3f,
            "carrier slew bound follows dt (0.005 s step)");

        float beforePause = carrierFast;
        float carrierPaused = model.Step(0f, OmegaForRotorHz(60f), 0f, 0f, BusHigh, true, true, true)
            .State.CarrierFrequencyHz;
        Check(SameBits(carrierPaused, beforePause),
            "paused step returns the current frozen carrier without advancing it");
        float afterPause = model.Step(Dt, OmegaForRotorHz(60f), 0f, 0f, BusHigh, true, true, true)
            .State.CarrierFrequencyHz;
        Check(MathF.Abs(afterPause - beforePause) <= 6000f * Dt + 1e-3f,
            "carrier resumes slew-limited after a paused step (state was frozen, not stepped)");
    }

    // -------------------------------------------------------------------------------------------
    // Segmented-carrier hysteresis: oscillation around an edge must not chatter; a band only changes
    // after the edge is crossed by more than SegmentHysteresisHz.
    // -------------------------------------------------------------------------------------------
    static void TestSegmentedHysteresis() {
        var induction = BuildInduction();
        induction.CarrierMode = MotorModulationMode.SegmentedCarrier;
        induction.SegmentEdgeLowHz = 45f;
        induction.SegmentEdgeHighHz = 110f;
        induction.SegmentHysteresisHz = 4f;
        var model = new InductionMotorVvvfModel(BuildMotor(induction));

        // Settle in the low band.
        var settledLow = WarmSegmented(model, 20f, 40);
        CheckNear(settledLow.CarrierFrequencyHz, 2000f, 1f,
            "segmented: settled in the low band before the hysteresis test");

        // Oscillate inside the hysteresis band around the low edge (45 ± 2 Hz): no chatter allowed.
        bool stayedLow = true;
        for (int i = 0; i < 60; i++) {
            float rotorHz = i % 2 == 0 ? 43f : 47f;
            float carrier = model.Step(Dt, OmegaForRotorHz(rotorHz), 0f, 0f, BusHigh, true, true, true)
                .State.CarrierFrequencyHz;
            if (MathF.Abs(carrier - 2000f) > 1e-3f) {
                stayedLow = false;
            }
        }

        Check(stayedLow, "segmented: ±2 Hz oscillation around the low edge does not switch bands");

        // Cross the edge by more than the hysteresis (47 -> 55 > 45 + 4): switch to the mid band.
        var switchedMid = WarmSegmented(model, 55f, 40);
        CheckNear(switchedMid.CarrierFrequencyHz, 3200f, 1f,
            "segmented: crossing +hysteresis switches to the mid band");

        // Oscillate around the low edge while in the mid band: the band must be held.
        bool heldMid = true;
        for (int i = 0; i < 60; i++) {
            float rotorHz = i % 2 == 0 ? 43f : 47f;
            float carrier = model.Step(Dt, OmegaForRotorHz(rotorHz), 0f, 0f, BusHigh, true, true, true)
                .State.CarrierFrequencyHz;
            if (MathF.Abs(carrier - 3200f) > 1e-3f) {
                heldMid = false;
            }
        }

        Check(heldMid, "segmented: mid band held while hovering inside the low-edge hysteresis window");

        // Cross below edgeLow - hysteresis (40 < 41): back to the low band.
        var backToLow = WarmSegmented(model, 40f, 40);
        CheckNear(backToLow.CarrierFrequencyHz, 2000f, 1f,
            "segmented: dropping below the low edge by hysteresis returns to the low band");

        // High edge: cross above edgeHigh + hysteresis (120 > 114) and expect the high band.
        WarmSegmented(model, 55f, 40);
        var switchedHigh = WarmSegmented(model, 120f, 60);
        CheckNear(switchedHigh.CarrierFrequencyHz, 5000f, 1f,
            "segmented: crossing the high edge by hysteresis selects the high band");

        // Inside the high-edge window the high band is held (no chatter back to mid).
        bool heldHigh = true;
        for (int i = 0; i < 60; i++) {
            float rotorHz = i % 2 == 0 ? 107f : 113f;
            float carrier = model.Step(Dt, OmegaForRotorHz(rotorHz), 0f, 0f, BusHigh, true, true, true)
                .State.CarrierFrequencyHz;
            if (MathF.Abs(carrier - 5000f) > 1e-3f) {
                heldHigh = false;
            }
        }

        Check(heldHigh, "segmented: high band held while hovering inside the high-edge hysteresis window");
    }

    static void CheckCarrierAt(InductionMotorVvvfModel model, float expectedHz, float tolerance,
                               string message) {
        float carrier = model.Step(Dt, OmegaForRotorHz(200f), 0f, 0f, BusHigh, true, true, true)
            .State.CarrierFrequencyHz;
        _ = carrier; // the probe step above would move the band; read a settled value from the caller instead
        _ = expectedHz;
        _ = tolerance;
        _ = message;
    }

    // -------------------------------------------------------------------------------------------
    // Stator-current provenance: Estimated when configured, Unavailable otherwise; clamp behavior.
    // -------------------------------------------------------------------------------------------
    static void TestStatorCurrentProvenance() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        var loaded = Sample(model, Dt, OmegaForRotorHz(70f), PeakTorqueNm, 0f, BusHigh);
        Check(loaded.state.CurrentProvenance == MotorCurrentProvenance.Estimated,
            "EstimateStatorCurrent=true publishes Estimated provenance");
        CheckNear(loaded.state.StatorCurrentArms, 420f, 0.5f,
            "full-load base-flux stator current == StatorCurrentReferenceArms");

        var noLoad = Sample(model, Dt, OmegaForRotorHz(70f), 0f, 0f, BusHigh);
        Check(noLoad.state.CurrentProvenance == MotorCurrentProvenance.Estimated,
            "Estimated provenance is independent of the load magnitude");
        CheckNear(noLoad.state.StatorCurrentArms, 0f, 1e-4f, "zero torque demand => zero estimated current");

        var weakField = Sample(model, Dt, OmegaForRotorHz(280f), PeakTorqueNm, 0f, BusHigh);
        CheckNear(weakField.state.StatorCurrentArms, 420f * 1.5f, 0.5f,
            "field weakening raises the normalized current to the 1.5 pu clamp");

        var induction = BuildInduction();
        induction.EstimateStatorCurrent = false;
        var unavailableModel = new InductionMotorVvvfModel(BuildMotor(induction));
        var unavailable = Sample(unavailableModel, Dt, OmegaForRotorHz(70f), PeakTorqueNm, 0f, BusHigh);
        Check(unavailable.state.CurrentProvenance == MotorCurrentProvenance.Unavailable,
            "EstimateStatorCurrent=false publishes Unavailable provenance");
        Check(unavailable.state.StatorCurrentArms == 0f,
            "Unavailable provenance publishes zero stator current");
    }

    // -------------------------------------------------------------------------------------------
    // Load01 = clamp(max(|T|/PeakTorque, |T·ω|/PeakPower), 0, 1).
    // -------------------------------------------------------------------------------------------
    static void TestLoadEstimate() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));

        var standstill = Sample(model, Dt, 0f, PeakTorqueNm, 0f, BusHigh);
        CheckNear(standstill.state.Load01, 1f, 1e-4f,
            "full torque at standstill => Load01 = 1 from the torque ratio");

        var midSpeed = Sample(model, Dt, 500f * MathF.PI / 30f, 0.5f * PeakTorqueNm, 0f, BusHigh);
        CheckNear(midSpeed.state.Load01, 0.5f, 5e-3f,
            "500 rpm + half torque => torque ratio dominates Load01");

        var highSpeed = Sample(model, Dt, 5000f * MathF.PI / 30f, 0.5f * PeakTorqueNm, 0f, BusHigh);
        CheckNear(highSpeed.state.Load01, 1f, 1e-4f,
            "high-speed mechanical power saturates Load01 at 1");

        var coasting = Sample(model, Dt, 3000f * MathF.PI / 30f, 0f, 0f, BusHigh);
        CheckNear(coasting.state.Load01, 0f, 1e-4f, "zero request => Load01 = 0");

        bool inRange = true;
        for (int i = 0; i < 30; i++) {
            float omega = (i - 15) * 90f;
            var point = Sample(model, Dt, omega, i * 120f, (i % 4) * 400f, BusHigh);
            if (!float.IsFinite(point.state.Load01) || point.state.Load01 < 0f || point.state.Load01 > 1f) {
                inRange = false;
            }
        }

        Check(inRange, "Load01 stays finite and inside [0,1]");
    }

    // -------------------------------------------------------------------------------------------
    // Determinism: two models fed the same input sequence produce bit-identical output streams.
    // -------------------------------------------------------------------------------------------
    static void TestDeterminism() {
        var firstInduction = BuildInduction();
        firstInduction.CarrierMode = MotorModulationMode.SynchronousPwm;
        var secondInduction = BuildInduction();
        secondInduction.CarrierMode = MotorModulationMode.SynchronousPwm;
        var first = new InductionMotorVvvfModel(BuildMotor(firstInduction));
        var second = new InductionMotorVvvfModel(BuildMotor(secondInduction));

        int mismatches = 0;
        for (int i = 0; i < 300; i++) {
            float omega = ((i % 17) - 8) * 400f;
            float drive = i % 3 == 0 ? PeakTorqueNm : (i % 5) * 300f;
            float regen = i % 7 == 0 ? 1800f : 0f;
            float bus = i % 4 == 0 ? 600f : 900f;
            bool hv = i % 11 != 0;
            bool permitted = i % 13 != 0;
            bool grounded = i % 9 != 0;
            float dt = i % 19 == 0 ? 0f : Dt;

            var a = Sample(first, dt, omega, drive, regen, bus, hv, permitted, grounded);
            var b = Sample(second, dt, omega, drive, regen, bus, hv, permitted, grounded);
            if (!SameOutputs(a, b)) {
                mismatches++;
            }
        }

        Check(mismatches == 0, $"same input sequence => bit-identical output (mismatches={mismatches})");
    }

    // -------------------------------------------------------------------------------------------
    // Reset(): a reset model reproduces the same stream and equals a freshly constructed model.
    // -------------------------------------------------------------------------------------------
    static void TestResetReproducibility() {
        var induction = BuildInduction();
        induction.CarrierMode = MotorModulationMode.SegmentedCarrier;
        var model = new InductionMotorVvvfModel(BuildMotor(induction));
        var fresh = new InductionMotorVvvfModel(BuildMotor(BuildSegmentedDefinition()));

        const int steps = 150;
        var firstRun = new ElectricDriveState[steps];
        var firstScales = new float[steps * 2];
        var secondRun = new ElectricDriveState[steps];
        var secondScales = new float[steps * 2];

        RunSequence(model, firstRun, firstScales);
        model.Reset();
        RunSequence(model, secondRun, secondScales);

        int mismatches = 0;
        for (int i = 0; i < steps; i++) {
            if (!SameState(firstRun[i], secondRun[i]) ||
                !SameBits(firstScales[2 * i], secondScales[2 * i]) ||
                !SameBits(firstScales[2 * i + 1], secondScales[2 * i + 1])) {
                mismatches++;
            }
        }

        Check(mismatches == 0, $"Reset reproduces the same state sequence (mismatches={mismatches})");

        var freshRun = new ElectricDriveState[steps];
        var freshScales = new float[steps * 2];
        RunSequence(fresh, freshRun, freshScales);
        int freshMismatches = 0;
        for (int i = 0; i < steps; i++) {
            if (!SameState(firstRun[i], freshRun[i]) ||
                !SameBits(firstScales[2 * i], freshScales[2 * i])) {
                freshMismatches++;
            }
        }

        Check(freshMismatches == 0,
            $"Reset model equals a freshly built model (mismatches={freshMismatches})");
    }

    static InductionMotorDefinition BuildSegmentedDefinition() {
        var induction = BuildInduction();
        induction.CarrierMode = MotorModulationMode.SegmentedCarrier;
        return induction;
    }

    static void RunSequence(InductionMotorVvvfModel model, ElectricDriveState[] states, float[] scales) {
        for (int i = 0; i < states.Length; i++) {
            float rotorHz = 15f + (i % 9) * 22f;
            float drive = (i % 4) * 600f;
            float regen = (i % 3) * 700f;
            var result = model.Step(Dt, OmegaForRotorHz(rotorHz), drive, regen, BusHigh, true, true, true);
            states[i] = result.State;
            scales[2 * i] = result.DriveTorqueScale;
            scales[2 * i + 1] = result.RegenTorqueScale;
        }
    }

    // -------------------------------------------------------------------------------------------
    // Hostile inputs: NaN/Inf/negative/zero-dt must never produce NaN/Inf or out-of-range outputs.
    // -------------------------------------------------------------------------------------------
    static void TestHostileInputs() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        bool finite = true;
        bool ranges = true;
        bool sawException = false;

        float[] dts = { float.NaN, 0f, -1f, float.PositiveInfinity, Dt, 1e-6f, 0.5f };
        float[] omegas = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -104.72f, 1e9f, 0f };
        float[] requests = { float.NaN, float.PositiveInfinity, -500f, 1e9f, 0f, PeakTorqueNm };

        try {
            for (int i = 0; i < 120; i++) {
                float dt = dts[i % dts.Length];
                float omega = omegas[(i / 2) % omegas.Length];
                float drive = requests[i % requests.Length];
                float regen = requests[(i + 3) % requests.Length];
                float bus = (i % 6) switch {
                    0 => float.NaN,
                    1 => -600f,
                    2 => 0f,
                    3 => 1e9f,
                    _ => 600f,
                };
                bool hv = i % 5 != 0;
                bool permitted = i % 7 != 0;
                bool grounded = i % 3 != 0;

                var result = Sample(model, dt, omega, drive, regen, bus, hv, permitted, grounded);
                if (!IsFinite(result)) {
                    finite = false;
                }

                if (!IsUnitRange(result.DriveTorqueScale) || !IsUnitRange(result.RegenTorqueScale) ||
                    !(result.ExtraLossKw >= 0f) ||
                    result.state.Slip < -1f || result.state.Slip > 1f ||
                    result.state.FluxPerUnit < 0.1f - 1e-4f || result.state.FluxPerUnit > 1.2f + 1e-4f ||
                    result.state.Load01 < 0f || result.state.Load01 > 1f ||
                    result.state.StatorCurrentArms < 0f) {
                    ranges = false;
                }
            }
        } catch (Exception) {
            sawException = true;
        }

        Check(!sawException, "hostile inputs never throw");
        Check(finite, "hostile inputs keep every published value finite");
        Check(ranges, "hostile inputs keep all published values inside their documented ranges");
    }

    // -------------------------------------------------------------------------------------------
    // Hostile definition: nonsense parameters must degrade to finite output rather than NaN/throw.
    // -------------------------------------------------------------------------------------------
    static void TestHostileDefinition() {
        var induction = new InductionMotorDefinition {
            PolePairs = -3,
            RatedSlip = float.NaN,
            BreakdownSlip = -1f,
            BaseFrequencyHz = 0f,
            BaseVoltageV = float.NaN,
            DcBusNominalV = -600f,
            IronLossKwAtBase = float.NaN,
            SwitchingLossKwAtNominalCarrier = -1f,
            CarrierNominalHz = float.NaN,
            CarrierMinHz = 6000f,
            CarrierMaxHz = 2000f,
            CarrierMode = MotorModulationMode.SegmentedCarrier,
            SynchronousPulseRatio = float.NaN,
            SegmentEdgeLowHz = 110f,
            SegmentEdgeHighHz = 45f,
            SegmentCarrierLowHz = float.NaN,
            SegmentCarrierMidHz = -1f,
            SegmentCarrierHighHz = float.NaN,
            SegmentHysteresisHz = float.NaN,
            CarrierSlewHzPerSecond = float.NaN,
            EstimateStatorCurrent = true,
            StatorCurrentReferenceArms = float.NaN,
        };

        bool finite = true;
        bool threw = false;
        try {
            var model = new InductionMotorVvvfModel(induction);
            for (int i = 0; i < 20; i++) {
                var result = model.Step(Dt, i * 100f, PeakTorqueNm, 0f, 600f, true, true, true);
                if (!IsFinite(result.State) || !IsUnitRange(result.DriveTorqueScale) ||
                    !IsUnitRange(result.RegenTorqueScale) || !(result.ExtraLossKw >= 0f)) {
                    finite = false;
                }
            }
        } catch (Exception) {
            threw = true;
        }

        Check(!threw, "hostile definition parameters do not throw");
        Check(finite, "hostile definition parameters still publish finite, in-range output");
    }

    // -------------------------------------------------------------------------------------------
    // Step must not allocate managed memory after construction (the result object is reused).
    // -------------------------------------------------------------------------------------------
    static void TestStepAllocation() {
        var model = new InductionMotorVvvfModel(BuildMotor(BuildInduction()));
        for (int i = 0; i < 16; i++) {
            model.Step(Dt, OmegaForRotorHz(60f), 1200f, 0f, BusHigh, true, true, true);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; i++) {
            model.Step(Dt, OmegaForRotorHz(20f + i % 240), (i % 5) * 500f, (i % 3) * 300f,
                       BusHigh, true, i % 7 != 0, true);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated <= 64, $"Step does not allocate managed memory (allocated={allocated} bytes)");
    }

    // -------------------------------------------------------------------------------------------
    // Definition builders (fresh instances; definitions are mutable plain data).
    // -------------------------------------------------------------------------------------------

    static InductionMotorDefinition BuildInduction() => new();

    static ElectricMotorDefinition BuildMotor(InductionMotorDefinition induction) => new() {
        PeakTorqueNm = PeakTorqueNm,
        ContinuousTorqueNm = 1600f,
        PeakPowerKw = PeakPowerKw,
        MaxRegenTorqueNm = PeakTorqueNm,
        Induction = induction,
    };

    /// <summary>Motor-shaft angular velocity (rad/s) that produces the given rotor mechanical frequency.</summary>
    static float OmegaForRotorHz(float rotorHz) => rotorHz * 2f * MathF.PI / DefaultPolePairs;

    /// <summary>Step the model and copy the published values out of the reused result instance.</summary>
    static (float DriveTorqueScale, float RegenTorqueScale, float ExtraLossKw, ElectricDriveState state) Sample(
        InductionMotorVvvfModel model, float dt, float omegaRadPerSec, float driveRequestNm,
        float regenRequestNm, float dcBusVoltageV, bool hv = true, bool permitted = true,
        bool grounded = true) {
        var result = model.Step(dt, omegaRadPerSec, driveRequestNm, regenRequestNm, dcBusVoltageV,
                                hv, permitted, grounded);
        return (result.DriveTorqueScale, result.RegenTorqueScale, result.ExtraLossKw, result.State);
    }

    // -------------------------------------------------------------------------------------------
    // Assertions / helpers
    // -------------------------------------------------------------------------------------------

    static bool IsFinite(
        (float DriveTorqueScale, float RegenTorqueScale, float ExtraLossKw, ElectricDriveState state) r) {
        return float.IsFinite(r.DriveTorqueScale) && float.IsFinite(r.RegenTorqueScale) &&
               float.IsFinite(r.ExtraLossKw) && IsFinite(r.state);
    }

    static bool IsFinite(in ElectricDriveState s) =>
        float.IsFinite(s.ElectricalFrequencyHz) && float.IsFinite(s.Slip) &&
        float.IsFinite(s.StatorVoltageV) && float.IsFinite(s.FluxPerUnit) &&
        float.IsFinite(s.CarrierFrequencyHz) && float.IsFinite(s.Load01) &&
        float.IsFinite(s.StatorCurrentArms) && float.IsFinite(s.ExtraLossKw);

    static bool IsUnitRange(float value) => float.IsFinite(value) && value >= 0f && value <= 1f;

    static void CheckInUnitRange(float value, string what) =>
        Check(IsUnitRange(value), $"{what} inside [0,1] (actual={value:G6})");

    static void CheckInCarrierRange(in ElectricDriveState state, float minHz, float maxHz, string what) =>
        Check(float.IsFinite(state.CarrierFrequencyHz) &&
              state.CarrierFrequencyHz >= minHz - 1e-3f && state.CarrierFrequencyHz <= maxHz + 1e-3f,
            $"{what}: carrier inside [{minHz:G6}, {maxHz:G6}] (actual={state.CarrierFrequencyHz:G6})");

    static bool SameOutputs(
        (float DriveTorqueScale, float RegenTorqueScale, float ExtraLossKw, ElectricDriveState state) a,
        (float DriveTorqueScale, float RegenTorqueScale, float ExtraLossKw, ElectricDriveState state) b) =>
        SameBits(a.DriveTorqueScale, b.DriveTorqueScale) &&
        SameBits(a.RegenTorqueScale, b.RegenTorqueScale) &&
        SameBits(a.ExtraLossKw, b.ExtraLossKw) &&
        SameState(a.state, b.state);

    static bool SameState(in ElectricDriveState a, in ElectricDriveState b) =>
        a.Available == b.Available &&
        a.Model == b.Model &&
        a.PolePairs == b.PolePairs &&
        a.Modulation == b.Modulation &&
        a.ExcitationEnabled == b.ExcitationEnabled &&
        a.CurrentProvenance == b.CurrentProvenance &&
        SameBits(a.ElectricalFrequencyHz, b.ElectricalFrequencyHz) &&
        SameBits(a.Slip, b.Slip) &&
        SameBits(a.StatorVoltageV, b.StatorVoltageV) &&
        SameBits(a.FluxPerUnit, b.FluxPerUnit) &&
        SameBits(a.CarrierFrequencyHz, b.CarrierFrequencyHz) &&
        SameBits(a.Load01, b.Load01) &&
        SameBits(a.StatorCurrentArms, b.StatorCurrentArms) &&
        SameBits(a.ExtraLossKw, b.ExtraLossKw);

    static bool SameBits(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    static void Check(bool condition, string message) {
        _checks++;
        if (condition) {
            return;
        }

        _failures++;
        Console.WriteLine($"VvvfDriveTests CHECK FAILED: {message}");
    }

    static void CheckNear(float actual, float expected, float tolerance, string message) {
        bool ok = float.IsFinite(actual) && MathF.Abs(actual - expected) <= tolerance;
        Check(ok, $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }
}
