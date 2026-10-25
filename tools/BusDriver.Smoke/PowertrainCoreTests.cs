using System;
using System.Collections.Generic;
using System.Reflection;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// Headless acceptance tests for the engine-independent electrified powertrain core
/// (<c>src/core/vehicle/powertrain/</c>): P0 energy/HV/motor contracts (§6.1 items 1-5), P2 hybrid
/// supervisor + crank/generator settlement, P3 charging/session/thermal/depot operations, and the
/// data-driven profile catalog (JSON bindings + validation + resolution).
///
/// Real assertions only; no DLC data, no Godot, no file IO. Prints the check/failure counts and a
/// single PASS/FAIL line; <c>Run</c> returns 0 for PASS and 1 for FAIL.
/// </summary>
internal static class PowertrainCoreTests {
    const float Dt60 = 1f / 60f;
    static int _checks;
    static int _failures;

    public static int Run() {
        _checks = 0;
        _failures = 0;

        TestRateIndependence();
        TestEnergyLedgerClosure();
        TestSocAndTemperatureBounds();
        TestMotorAndTractionBoundaries();
        TestHighVoltageAndCommitProtocol();
        TestRegenSettlementWithAbs();
        TestHybridSupervisorHysteresis();
        TestHybridSupervisorModesAndShift();
        TestHybridEnergyPaths();
        TestChargingModel();
        TestSessionState();
        TestThermalAmbient();
        TestDepotCharging();
        TestPowertrainProfileCatalog();

        Console.WriteLine($"PowertrainCoreTests: {_checks} checks, {_failures} failures");
        if (_failures == 0) {
            Console.WriteLine("PowertrainCoreTests PASS");
            return 0;
        }

        Console.WriteLine("PowertrainCoreTests FAIL");
        return 1;
    }

    // ---------------------------------------------------------------------------------------
    // §6.1 item 1: constant-power charge/discharge at 30/60/120 Hz and mixed dt.
    // ---------------------------------------------------------------------------------------

    static void TestRateIndependence() {
        const double durationSeconds = 10.0;
        const float dischargePowerKw = 120f;
        float expectedStoredKwh = (float)(dischargePowerKw / 0.97 * durationSeconds / 3600.0);
        float initialEnergy = 0.8f * 100f;

        float at30 = RunConstantPower(1f / 30f, durationSeconds, dischargePowerKw, out double terminal30);
        float at60 = RunConstantPower(1f / 60f, durationSeconds, dischargePowerKw, out double terminal60);
        float at120 = RunConstantPower(1f / 120f, durationSeconds, dischargePowerKw, out double terminal120);
        float mixed = RunMixedPower(durationSeconds, dischargePowerKw, out double terminalMixed);
        float expectedEnergy = initialEnergy - expectedStoredKwh;

        CheckNear(at30, expectedEnergy, 2e-4f, "30 Hz discharge energy matches kW·s → kWh conversion");
        CheckNear(at60, at30, 2e-5f, "60 Hz discharge energy equals 30 Hz");
        CheckNear(at120, at30, 2e-5f, "120 Hz discharge energy equals 30 Hz");
        CheckNear(mixed, at30, 2e-5f, "mixed-dt discharge energy equals fixed 60 Hz");
        CheckNear((float)terminal30, (float)(dischargePowerKw * durationSeconds / 3600.0), 1e-4f,
            "30 Hz terminal energy equals P × t");
        CheckNear((float)terminalMixed, (float)(dischargePowerKw * durationSeconds / 3600.0), 1e-4f,
            "mixed-dt terminal energy equals P × t");

        // Charging uses the charge efficiency of the same model (0.93 in RateBattery()).
        const double chargeSeconds = 6.0;
        const float chargePowerKw = 80f;
        float charge30 = RunConstantPower(1f / 30f, chargeSeconds, -chargePowerKw, out _);
        float charge60 = RunConstantPower(1f / 60f, chargeSeconds, -chargePowerKw, out _);
        float charge120 = RunConstantPower(1f / 120f, chargeSeconds, -chargePowerKw, out _);
        float expectedChargeEnergy = 0.8f * 100f + (float)(chargePowerKw * 0.93 * chargeSeconds / 3600.0);
        CheckNear(charge30, expectedChargeEnergy, 2e-4f, "30 Hz charge energy matches charge efficiency");
        CheckNear(charge60, charge30, 2e-5f, "60 Hz charge energy equals 30 Hz");
        CheckNear(charge120, charge30, 2e-5f, "120 Hz charge energy equals 30 Hz");

        // Paused steps never advance energy.
        var paused = new BatteryModel(RateBattery());
        float before = paused.EnergyKwh;
        float accepted = paused.Step(0f, 100f, out float store, out float unfulfilled);
        Check(accepted == 0f && store == 0f && unfulfilled == 0f, "dt=0 returns zero terminal/store power");
        CheckNear(paused.EnergyKwh, before, 1e-6f, "dt=0 does not change battery energy");
        paused.Step(-1f, 100f, out _, out _);
        CheckNear(paused.EnergyKwh, before, 1e-6f, "negative dt does not change battery energy");
    }

    static BatteryDefinition RateBattery() => new() {
        UsableCapacityKwh = 100f,
        InitialSoc = 0.8f,
        MinOperatingSoc = 0.05f,
        MaxOperatingSoc = 0.98f,
        MaxDischargePowerKw = 1000f,
        MaxChargePowerKw = 1000f,
        DischargeEfficiency = 0.97f,
        ChargeEfficiency = 0.93f,
        ThermalCapacityKjPerKelvin = 10_000_000f,
        CoolingKwPerKelvin = 0f,
    };

    static float RunConstantPower(float dt, double durationSeconds, float terminalPowerKw,
                                  out double terminalEnergyKwh) {
        var battery = new BatteryModel(RateBattery());
        double elapsed = 0.0;
        terminalEnergyKwh = 0.0;
        int guard = 0;
        while (elapsed < durationSeconds - 1e-9 && guard++ < 1_000_000) {
            float step = (float)Math.Min(dt, durationSeconds - elapsed);
            float actual = battery.Step(step, terminalPowerKw, out _, out float unfulfilled);
            CheckInline(unfulfilled < 1e-9f, "linear-region constant power request is fully settled");
            terminalEnergyKwh += actual * step / 3600.0;
            elapsed += step;
        }

        return battery.EnergyKwh;
    }

    static float RunMixedPower(double durationSeconds, float terminalPowerKw,
                               out double terminalEnergyKwh) {
        var battery = new BatteryModel(RateBattery());
        float[] pattern = { 1f / 30f, 1f / 60f, 1f / 120f, 1f / 120f, 1f / 60f, 1f / 30f };
        double elapsed = 0.0;
        terminalEnergyKwh = 0.0;
        int index = 0;
        int guard = 0;
        while (elapsed < durationSeconds - 1e-9 && guard++ < 1_000_000) {
            float step = (float)Math.Min(pattern[index++ % pattern.Length], durationSeconds - elapsed);
            float actual = battery.Step(step, terminalPowerKw, out _, out _);
            terminalEnergyKwh += actual * step / 3600.0;
            elapsed += step;
        }

        return battery.EnergyKwh;
    }

    // ---------------------------------------------------------------------------------------
    // §6.1 item 2: drive + regen + accessories + charging + generator ledger closure.
    // ---------------------------------------------------------------------------------------

    static void TestEnergyLedgerClosure() {
        var definition = TestDefinition();
        definition.Accessories.CompressorRequiresHv = false;

        var controller = new ElectrifiedPowertrainController(definition);
        long step = AdvanceToReady(controller, Dt60, 1);

        var request = BaseRequest(step, Dt60);
        request.Throttle = 0.5f;
        request.ForwardSpeedMs = 8f;
        request.DrivenAxleAngularVelocityRadPerSec = 8f / definition.Drivetrain.WheelRadiusM;
        request.ReservoirPressureBar = 7.0f;

        var proposal = controller.BeginStep(request);
        Check(proposal.Ready, "HV is READY before the driving ledger step");
        Check(proposal.CompressorRunning && proposal.CompressorKw > 0f,
            "compressor runs from low reservoir pressure and consumes power");
        Check(proposal.AuxLoadKw > 0f, "accessory load is non-zero while READY");

        var execution = new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = 1500f,
            MotorRegenWorkJ = 500f,
            MotorSpeedRadPerSec = 95f,
            AverageMotorTorqueNm = 150f,
        };

        var result = controller.CommitStep(execution);
        Check(result.Accepted, "first commit for a begun step is accepted");
        CheckNear(result.DriveWorkKwh, 1500f / 3.6e6f, 1e-9f, "drive work settles from actual wheel feedback");
        CheckNear(result.RegenBrakeWorkKwh, 500f / 3.6e6f, 1e-9f,
            "regen work settles from actual wheel feedback");
        CheckNear(result.EnergyResidualKwh, 0f, 1e-6f,
            "drive+regen+accessories+compressor ledger closes (residual ~ 0)");
        Check(result.TerminalPowerKw > 0f, "net terminal power is a discharge during drive");
        Check(result.BatteryStorePowerKw > 0f, "battery store power is a discharge during drive");
        Check(result.LossKwh > 0f, "conversion + accessory losses are accounted");
        Check(result.MotorDcPowerKw > 0f, "motor DC power is positive while driving");
        Check(result.AuxPowerKw > 0f && result.CompressorPowerKw > 0f,
            "auxiliary and compressor powers are reported");
        Check(result.GeneratorPowerKw == 0f, "BEV facade reports zero generator power");

        // A plugged charging step: same ledger with charger energy as an additional source.
        var chargeRequest = BaseRequest(step + 1, Dt60);
        chargeRequest.ChargingPlugInserted = true;
        chargeRequest.ReservoirPressureBar = 7.0f;
        long chargeStep = step + 1;
        PowertrainProposal chargeProposal = new();
        for (int i = 0; i < 600; i++) {
            chargeRequest.StepIndex = chargeStep;
            chargeProposal = controller.BeginStep(chargeRequest);
            if (chargeProposal.ChargerPowerKw > 0f) {
                break;
            }

            chargeStep++;
        }

        Check(chargeProposal.HvState == HighVoltageState.Charging,
            "plug insertion moves the HV state machine to Charging");
        Check(chargeProposal.ChargerPowerKw > 0f, "charger power becomes available after plug-in delay");
        Check(!chargeProposal.Ready && !chargeProposal.DrivePermitted,
            "charging forbids drive authority");

        var chargingExecution = new PowertrainExecution {
            StepIndex = chargeStep,
            MotorDriveWorkJ = 800f,
            MotorRegenWorkJ = 300f,
            MotorSpeedRadPerSec = 60f,
            AverageMotorTorqueNm = 100f,
        };
        var chargingResult = controller.CommitStep(chargingExecution);
        Check(chargingResult.Accepted, "charging ledger commit is accepted");
        Check(chargingResult.ChargerPowerKw > 0f, "charger DC power is settled in the charging step");
        CheckNear(chargingResult.EnergyResidualKwh, 0f, 1e-6f,
            "drive+regen+aux+compressor+charger ledger closes (residual ~ 0)");

        // Drivetrain conversion helpers apply the direction-specific efficiency exactly once.
        var drivetrain = definition.Drivetrain;
        CheckNear(PowertrainConversions.WheelWorkToMotorShaftWorkJ(drivetrain, false, 960f),
            1000f, 1e-3f, "drive drivetrain conversion divides by drive efficiency");
        CheckNear(PowertrainConversions.WheelWorkToMotorShaftWorkJ(drivetrain, true, 1000f),
            950f, 1e-3f, "regen drivetrain conversion multiplies by regen efficiency");
        CheckNear(PowertrainConversions.MotorShaftWorkToWheelWorkJ(drivetrain, false, 1000f),
            960f, 1e-3f, "motor→wheel drive conversion uses drive efficiency");
        CheckNear(PowertrainConversions.MotorShaftWorkToWheelWorkJ(drivetrain, true, 1000f),
            1000f / 0.95f, 1e-3f, "motor→wheel regen conversion divides by regen efficiency");
    }

    // ---------------------------------------------------------------------------------------
    // §6.1 item 3: SOC window, cold/hot derates, unfulfilled reporting (no free energy).
    // ---------------------------------------------------------------------------------------

    static void TestSocAndTemperatureBounds() {
        // --- Lower SOC boundary: no drive authority, no free mechanical output. ---
        var emptyDefinition = TestDefinition();
        emptyDefinition.Battery.InitialSoc = emptyDefinition.Battery.MinOperatingSoc;
        var emptyController = new ElectrifiedPowertrainController(emptyDefinition);
        long emptyStep = AdvanceToReady(emptyController, Dt60, 1);
        var emptyRequest = BaseRequest(emptyStep, Dt60);
        emptyRequest.Throttle = 1f;
        emptyRequest.ForwardSpeedMs = 5f;
        emptyRequest.DrivenAxleAngularVelocityRadPerSec = 5f / emptyDefinition.Drivetrain.WheelRadiusM;
        var emptyProposal = emptyController.BeginStep(emptyRequest);
        Check(emptyProposal.MaxDriveTorqueNm == 0f, "no available drive torque at the lower SOC boundary");
        Check((emptyProposal.DriveLimit & TorqueLimitReason.SocLow) != 0,
            "lower SOC boundary is reported as SocLow");

        var emptyExecution = new PowertrainExecution {
            StepIndex = emptyStep,
            MotorDriveWorkJ = 2000f,
            MotorSpeedRadPerSec = 90f,
            AverageMotorTorqueNm = 0f,
        };
        var emptyResult = emptyController.CommitStep(emptyExecution);
        Check(emptyResult.Accepted, "boundary commit is accepted");
        Check(emptyResult.UnfulfilledEnergyKwh > 0f,
            "battery boundary clipping reports unfulfilled terminal energy");
        CheckNear(emptyResult.BatteryEnergyKwh, 0.05f * 100f, 1e-3f,
            "battery energy does not fall below the lower operating boundary");

        // --- Upper SOC boundary: no regen authority, no over-charge. ---
        var fullDefinition = TestDefinition();
        fullDefinition.Battery.InitialSoc = fullDefinition.Battery.MaxOperatingSoc;
        var fullController = new ElectrifiedPowertrainController(fullDefinition);
        long fullStep = AdvanceToReady(fullController, Dt60, 1);
        var fullRequest = BaseRequest(fullStep, Dt60);
        fullRequest.BrakePedal = 0.5f;
        fullRequest.ForwardSpeedMs = 8f;
        fullRequest.DrivenAxleAngularVelocityRadPerSec = 8f / fullDefinition.Drivetrain.WheelRadiusM;
        var fullProposal = fullController.BeginStep(fullRequest);
        Check(fullProposal.MaxRegenTorqueNm == 0f, "no regen torque at the upper SOC boundary");
        Check((fullProposal.RegenLimit & RegenLimitReason.SocFull) != 0,
            "upper SOC boundary is reported as SocFull");

        var fullExecution = new PowertrainExecution {
            StepIndex = fullStep,
            MotorRegenWorkJ = 1000f,
            MotorSpeedRadPerSec = 90f,
            AverageMotorTorqueNm = -600f,
        };
        var fullResult = fullController.CommitStep(fullExecution);
        Check(fullResult.Accepted, "upper-boundary commit is accepted");
        Check(fullResult.UnfulfilledEnergyKwh > 0f, "refused charge energy is reported as unfulfilled");
        CheckNear(fullResult.BatteryEnergyKwh, 0.98f * 100f, 1e-3f,
            "battery energy does not exceed the upper operating boundary");

        // --- Cold charge derate: below 0 °C no charge power, request reported unfulfilled. ---
        var coldBattery = new BatteryModel(RateBattery());
        coldBattery.Reset(0.5f, -5f);
        Check(coldBattery.AvailableChargePowerKw == 0f, "charge power is zero when the pack is cold");
        float coldEnergyBefore = coldBattery.EnergyKwh;
        float coldAccepted = coldBattery.Step(Dt60, -50f, out float coldStore, out float coldUnfulfilled);
        Check(coldAccepted == 0f && coldStore == 0f, "cold pack accepts no charge terminal power");
        CheckNear(coldUnfulfilled, 50f * Dt60 / 3600f, 1e-9f,
            "cold charge refusal reports the exact unfulfilled energy");
        CheckNear(coldBattery.EnergyKwh, coldEnergyBefore, 1e-6f, "cold pack energy does not increase");

        // --- Hot discharge derate: at the derate end temperature no discharge power. ---
        var hotBattery = new BatteryModel(RateBattery());
        hotBattery.Reset(0.6f, 60f);
        Check(hotBattery.AvailableDischargePowerKw == 0f, "discharge power is zero when the pack is hot");
        float hotEnergyBefore = hotBattery.EnergyKwh;
        float hotAccepted = hotBattery.Step(Dt60, 100f, out _, out float hotUnfulfilled);
        Check(hotAccepted == 0f, "hot pack delivers no discharge terminal power");
        Check(hotUnfulfilled > 0f, "hot discharge refusal is reported as unfulfilled");
        CheckNear(hotBattery.EnergyKwh, hotEnergyBefore, 1e-6f, "hot pack energy does not decrease");

        // --- Partial derate factors are monotonic and bounded. ---
        var warmBattery = new BatteryModel(RateBattery());
        warmBattery.Reset(0.6f, 52.5f);
        float warmPower = warmBattery.AvailableDischargePowerKw;
        CheckNear(warmPower, 500f, 1e-3f, "mid hot derate gives half discharge power");
        var coolBattery = new BatteryModel(RateBattery());
        coolBattery.Reset(0.5f, 5f);
        Check(coolBattery.AvailableChargePowerKw > 0f &&
              coolBattery.AvailableChargePowerKw < 1000f,
            "mid cold derate gives partial charge power");

        // --- External charging energy clamps to the upper operating window and reports leftovers. ---
        var externalBattery = new BatteryModel(RateBattery());
        externalBattery.Reset(0.97f, 25f);
        bool fullyAccepted = externalBattery.TryApplyExternalEnergyKwh(2f, out float externalUnfulfilled);
        Check(!fullyAccepted, "external energy above the operating window is not fully accepted");
        CheckNear(externalBattery.EnergyKwh, 98f, 1e-4f, "external charge stops at the upper window");
        Check(externalUnfulfilled > 0f, "external charge leftovers are reported");
        CheckNear(externalBattery.TotalLossKwh, (1f / 0.93f) * 0.07f, 1e-4f,
            "external charge loss is counted once");

        // --- Motor hot derate: available torque shrinks and reaches zero, never negative/free. ---
        var motor = new ElectricMotorModel(new ElectricMotorDefinition());
        motor.SetSpeed(0f);
        float coldMax = motor.MaxDriveTorqueNm;
        Check(coldMax > 0f && float.IsFinite(coldMax), "cold motor has a finite zero-speed torque boundary");
        motor.AddLossKj(3600f, 1f); // 3600 kJ / 40 kJ·K⁻¹ = +90 K → 115 °C
        CheckNear(motor.TemperatureC, 115f, 1e-3f, "motor loss heats the winding model");
        float hotMax = motor.MaxDriveTorqueNm;
        Check(hotMax > 0f && hotMax < coldMax, "hot motor derates available torque");
        CheckNear(motor.TemperatureDerateFactor, 0.5f, 1e-3f, "motor derate factor is linear in temperature");
        motor.AddLossKj(10_000f, 1f);
        Check(motor.TemperatureDerateFactor == 0f && motor.MaxDriveTorqueNm == 0f,
            "motor at the derate end temperature has no torque authority");
    }

    // ---------------------------------------------------------------------------------------
    // §6.1 item 4: zero speed, overspeed, direction efficiencies, standstill loss, regen at zero.
    // ---------------------------------------------------------------------------------------

    static void TestMotorAndTractionBoundaries() {
        var motor = new ElectricMotorModel(new ElectricMotorDefinition());
        motor.SetSpeed(0f);
        float zeroSpeedMax = motor.MaxDriveTorqueNm;
        Check(float.IsFinite(zeroSpeedMax) && zeroSpeedMax > 0f,
            "zero-speed drive boundary is finite (no P/ω singularity)");

        for (int i = 0; i < 100; i++) {
            motor.Step(0.02f, 0f, 1000f, 0f, 1f, out float drive, out float regen);
            CheckInline(regen == 0f, "no regen torque at standstill");
            CheckInline(float.IsFinite(drive), "torque response stays finite at standstill");
        }

        CheckNear(motor.TorqueNm, 1000f, 1f, "torque response approaches a finite standstill request");

        float maxSpeedRad = motor.MaxSpeedRadPerSec;
        motor.SetSpeed(maxSpeedRad * 1.1f);
        Check(motor.MaxDriveTorqueNm == 0f, "overspeed beyond MaxSpeedRpm has zero drive torque");
        Check(motor.MaxRegenTorqueNm == 0f, "overspeed beyond MaxSpeedRpm has zero regen torque");
        motor.SetSpeed(maxSpeedRad * 0.8f);
        Check(motor.MaxDriveTorqueNm > 0f && motor.MaxDriveTorqueNm < 2400f,
            "high-speed power limit derates below peak torque");

        // Forward (drive) and reverse (regen) energy directions use different efficiencies.
        const float torque = 1000f;
        const float speed = 100f;
        float driveMechanical = motor.MechanicalPowerKw(torque, speed);
        float driveLoss = motor.LossKw(torque, speed);
        float driveDc = motor.DcPowerKw(torque, speed);
        CheckNear(driveMechanical, 100f, 1e-4f, "T × ω / 1000 gives 100 kW at 1000 N·m / 100 rad/s");
        CheckNear(driveLoss, 100f * (1f / 0.94f - 1f), 1e-3f, "drive loss uses drive efficiency");
        CheckNear(driveDc, driveMechanical + driveLoss, 1e-3f, "DC power = mechanical + loss while driving");
        Check(driveDc > driveMechanical, "driving draws more DC power than the mechanical output");

        float regenMechanical = motor.MechanicalPowerKw(-torque, speed);
        float regenLoss = motor.LossKw(-torque, speed);
        float regenDc = motor.DcPowerKw(-torque, speed);
        CheckNear(regenMechanical, -100f, 1e-4f, "regen mechanical power is negative");
        CheckNear(regenLoss, 100f * (1f - 0.92f), 1e-3f, "regen loss uses regen efficiency");
        CheckNear(regenDc, -92f, 1e-3f, "regen DC power is the mechanical energy times regen efficiency");
        Check(-regenDc < -regenMechanical, "regen returns less DC energy than the shaft absorbs");
        CheckNear(motor.DcPowerKw(-torque, -speed), driveDc, 1e-3f,
            "reverse driving (negative T and ω) uses the drive efficiency again");

        // Standstill holding loss: torque at zero speed still drains the pack and heats the motor.
        CheckNear(motor.StandstillLossKw(2400f, 0f), 1.2f, 1e-4f,
            "standstill loss at peak torque equals the configured value");
        Check(motor.StandstillLossKw(0f, 0f) == 0f, "zero torque at standstill has no standstill loss");

        var definition = TestDefinition();
        var controller = new ElectrifiedPowertrainController(definition);
        long step = AdvanceToReady(controller, Dt60, 1);
        float startEnergy = controller.EnergyKwh;
        PowertrainProposal lastProposal = new();
        for (int i = 0; i < 30; i++) {
            step++;
            var request = BaseRequest(step, Dt60);
            request.ForwardSpeedMs = 0f;
            request.DrivenAxleAngularVelocityRadPerSec = 0f;
            lastProposal = controller.BeginStep(request);
            var execution = new PowertrainExecution {
                StepIndex = step,
                MotorDriveWorkJ = 0f,
                MotorRegenWorkJ = 0f,
                MotorSpeedRadPerSec = 0f,
                AverageMotorTorqueNm = lastProposal.MotorTorqueNm,
            };
            controller.CommitStep(execution);
        }

        var holding = controller.LastResult!;
        Check(lastProposal.MotorTorqueNm > 0f, "closed-throttle D creep requests holding torque");
        Check(holding.LossKwh > 0f, "standstill holding consumes energy (loss ledger)");
        Check(holding.TerminalPowerKw > 0f, "standstill holding draws terminal power");
        Check(holding.MotorMechanicalPowerKw == 0f, "standstill holding produces no mechanical power");
        Check(controller.EnergyKwh < startEnergy, "standstill holding depletes the battery");

        // Regen direction gates: no regen at zero speed and never against the selected direction.
        var traction = new ElectricTractionController(new TractionControlDefinition(), 6.2f);
        var input = new TractionInput {
            Dt = Dt60,
            Selector = DriveSelector.Drive,
            DrivePermitted = true,
            Grounded = true,
            MechanicalPathEngaged = true,
            ReductionRatio = 6.2f,
            MaxDriveTorqueNm = 2400f,
            MaxRegenTorqueNm = 2400f,
            MaxRegenPowerKw = 200f,
            BrakePedal = 0.5f,
        };

        input.ForwardSpeedMs = 0f;
        input.DrivenAxleAngularVelocityRadPerSec = 0f;
        Check(traction.Compute(input).RegenTorqueNm == 0f, "regen is zero at zero speed (no crossing)");

        input.ForwardSpeedMs = -0.5f;
        input.DrivenAxleAngularVelocityRadPerSec = -0.5f / 0.52f;
        var rollingBack = traction.Compute(input);
        Check(rollingBack.RegenTorqueNm == 0f, "D-range regen is zero while rolling backwards");
        Check((rollingBack.RegenLimit & RegenLimitReason.DirectionGate) != 0,
            "rolling backwards in D reports the regen direction gate");

        input.Selector = DriveSelector.Reverse;
        input.ForwardSpeedMs = 0.5f;
        input.DrivenAxleAngularVelocityRadPerSec = 0.5f / 0.52f;
        Check(traction.Compute(input).RegenTorqueNm == 0f, "R-range regen is zero while moving forward");

        input.Selector = DriveSelector.Drive;
        input.ForwardSpeedMs = 2f;
        input.DrivenAxleAngularVelocityRadPerSec = 2f / 0.52f;
        float forwardRegen = traction.Compute(input).RegenTorqueNm;
        Check(forwardRegen > 0f, "brake pedal requests regen above the minimum speed");
        Check(forwardRegen < 2400f, "regen request is bounded below the raw pedal torque");

        input.Selector = DriveSelector.Reverse;
        input.ForwardSpeedMs = -2f;
        input.DrivenAxleAngularVelocityRadPerSec = -2f / 0.52f;
        Check(traction.Compute(input).RegenTorqueNm > 0f,
            "reverse motion in R requests regen in the braking direction");

        // D/R drive direction and the direction-change speed gate.
        input.BrakePedal = 0f;
        input.Throttle = 0.5f;
        input.ForwardSpeedMs = 0f;
        input.DrivenAxleAngularVelocityRadPerSec = 0f;
        input.Selector = DriveSelector.Reverse;
        Check(traction.Compute(input).MotorTorqueNm < 0f,
            "reverse selector produces a negative drive torque proposal");
        input.Selector = DriveSelector.Drive;
        input.ForwardSpeedMs = -1f;
        input.DrivenAxleAngularVelocityRadPerSec = -1f / 0.52f;
        var blockedDirection = traction.Compute(input);
        Check(blockedDirection.MotorTorqueNm == 0f,
            "direction-change speed gate forbids drive torque while rolling the other way");
        Check((blockedDirection.DriveLimit & TorqueLimitReason.DirectionGate) != 0,
            "direction gate is reported in the drive limit reasons");
    }

    // ---------------------------------------------------------------------------------------
    // §6.1 item 5: dt-driven HV/charging/interlock timing and duplicate commit rejection.
    // ---------------------------------------------------------------------------------------

    static void TestHighVoltageAndCommitProtocol() {
        // Precharge + ready delay must depend on simulated time only (same result at 30/60/120 Hz).
        // The Off → Precharging transition itself consumes the first step, then 1.7 s must elapse.
        Check(!IsReadyAfter(1f / 30f, 51) && IsReadyAfter(1f / 30f, 52),
            "READY timing at 30 Hz matches PrechargeSeconds + ReadySeconds");
        Check(!IsReadyAfter(1f / 60f, 102) && IsReadyAfter(1f / 60f, 103),
            "READY timing at 60 Hz matches PrechargeSeconds + ReadySeconds");
        Check(!IsReadyAfter(1f / 120f, 204) && IsReadyAfter(1f / 120f, 205),
            "READY timing at 120 Hz matches PrechargeSeconds + ReadySeconds");

        // Paused / dt = 0 steps freeze the precharge timer.
        var frozen = new ElectrifiedPowertrainController(new ElectricPowertrainDefinition());
        var frozenRequest = new PowertrainStepRequest {
            StepIndex = 1,
            Dt = 0f,
            PowerOnRequested = true,
            AmbientTempC = 25f,
            MechanicalPathEngaged = true,
            Grounded = true,
        };
        frozen.BeginStep(frozenRequest);
        Check(frozen.Hv.State == HighVoltageState.Off && frozen.Hv.PrechargeFraction == 0f,
            "a paused power-on request does not start precharge");

        frozenRequest.StepIndex = 2;
        frozenRequest.Dt = 0.1f;
        frozen.BeginStep(frozenRequest);
        Check(frozen.Hv.State == HighVoltageState.Precharging,
            "power-on with positive dt enters Precharging");
        frozenRequest.StepIndex = 3;
        frozen.BeginStep(frozenRequest);
        float fraction = frozen.Hv.PrechargeFraction;
        Check(fraction > 0f, "precharge advances with positive dt");
        frozenRequest.StepIndex = 4;
        frozenRequest.Dt = 0f;
        frozen.BeginStep(frozenRequest);
        CheckNear(frozen.Hv.PrechargeFraction, fraction, 1e-6f,
            "dt = 0 does not advance the precharge timer");
        frozenRequest.StepIndex = 5;
        frozenRequest.Dt = 0.1f;
        frozen.BeginStep(frozenRequest);
        Check(frozen.Hv.PrechargeFraction > fraction, "positive dt resumes the precharge timer");

        // Repeating the same StepIndex must not double-advance timers or torque response.
        var idempotent = new ElectrifiedPowertrainController(new ElectricPowertrainDefinition());
        var idempotentRequest = new PowertrainStepRequest {
            StepIndex = 1,
            Dt = 0.1f,
            PowerOnRequested = true,
            AmbientTempC = 25f,
            MechanicalPathEngaged = true,
            Grounded = true,
        };
        idempotent.BeginStep(idempotentRequest);
        idempotentRequest.StepIndex = 2;
        var firstProposal = idempotent.BeginStep(idempotentRequest);
        float firstFraction = idempotent.Hv.PrechargeFraction;
        Check(firstFraction > 0f, "second precharge step advances the timer");
        var repeatedProposal = idempotent.BeginStep(idempotentRequest);
        Check(ReferenceEquals(firstProposal, repeatedProposal),
            "repeated BeginStep for the same StepIndex returns the cached proposal");
        CheckNear(idempotent.Hv.PrechargeFraction, firstFraction, 1e-6f,
            "repeated BeginStep does not double-advance the precharge timer");

        // Charging state machine: plug engage delay and charger power after the session delay.
        var chargeDefinition = new ElectricPowertrainDefinition();
        chargeDefinition.HighVoltage.PrechargeSeconds = 0.1f;
        chargeDefinition.HighVoltage.ReadySeconds = 0.1f;
        chargeDefinition.HighVoltage.PlugEngageSeconds = 0.2f;
        chargeDefinition.HighVoltage.PlugReleaseSeconds = 0.1f;
        chargeDefinition.Charging.PlugInSeconds = 0.3f;
        var charging = new ElectrifiedPowertrainController(chargeDefinition);
        var chargingRequest = new PowertrainStepRequest {
            StepIndex = 1,
            Dt = 0.05f,
            PowerOnRequested = true,
            ChargingPlugInserted = true,
            AmbientTempC = 25f,
            MechanicalPathEngaged = true,
            Grounded = true,
            CompressorPowerAvailable = true,
            ReservoirPressureBar = 8.2f,
        };
        bool sawChargingState = false;
        bool sawEngaged = false;
        bool sawChargerPower = false;
        bool engagedBeforePower = false;
        for (int i = 0; i < 400; i++) {
            chargingRequest.StepIndex = i + 1;
            var proposal = charging.BeginStep(chargingRequest);
            if (proposal.HvState == HighVoltageState.Charging) {
                sawChargingState = true;
                if (charging.Hv.Charging) {
                    sawEngaged = true;
                    if (proposal.ChargerPowerKw <= 0f) {
                        engagedBeforePower = true;
                    } else {
                        sawChargerPower = true;
                    }
                }
            }
        }

        Check(sawChargingState && sawEngaged && sawChargerPower,
            "charging reaches plug-engaged and charger-power states");
        Check(engagedBeforePower, "charger power respects the charging session delay");
        Check(charging.Hv.State == HighVoltageState.Charging, "state stays Charging while plugged");

        // Charging plug interlock: no drive authority while charging.
        var chargingDriveRequest = BaseRequest(500, Dt60);
        chargingDriveRequest.ChargingPlugInserted = true;
        chargingDriveRequest.Throttle = 1f;
        chargingDriveRequest.ForwardSpeedMs = 5f;
        chargingDriveRequest.DrivenAxleAngularVelocityRadPerSec = 5f / 0.52f;
        var chargingDriveProposal = charging.BeginStep(chargingDriveRequest);
        Check(!chargingDriveProposal.DrivePermitted && chargingDriveProposal.MotorTorqueNm == 0f,
            "charging plug interlock removes drive authority and torque");

        // Door interlock: open door removes torque and reports Interlock.
        var doorController = new ElectrifiedPowertrainController(TestDefinition());
        long doorStep = AdvanceToReady(doorController, Dt60, 1);
        var doorRequest = BaseRequest(doorStep, Dt60);
        doorRequest.DoorOpen = true;
        doorRequest.Throttle = 1f;
        doorRequest.ForwardSpeedMs = 5f;
        doorRequest.DrivenAxleAngularVelocityRadPerSec = 5f / 0.52f;
        var doorProposal = doorController.BeginStep(doorRequest);
        Check(!doorProposal.DrivePermitted && doorProposal.MotorTorqueNm == 0f,
            "open door interlock removes drive torque");
        Check((doorProposal.DriveLimit & TorqueLimitReason.Interlock) != 0,
            "open door reports the Interlock drive limit");

        // Parking brake disables creep; releasing it restores creep demand.
        var parkController = new ElectrifiedPowertrainController(TestDefinition());
        long parkStep = AdvanceToReady(parkController, Dt60, 1);
        var parkRequest = BaseRequest(parkStep, Dt60);
        parkRequest.ParkingBrakeEngaged = true;
        var parkedProposal = parkController.BeginStep(parkRequest);
        Check(parkedProposal.TargetMotorTorqueNm == 0f, "parking brake disables D creep");
        parkRequest.StepIndex = parkStep + 1;
        parkRequest.ParkingBrakeEngaged = false;
        var creepProposal = parkController.BeginStep(parkRequest);
        Check(creepProposal.TargetMotorTorqueNm > 0f, "released parking brake requests D creep");

        // Fault latch and reset are dt-driven; shutdown reaches Off after ShutdownSeconds.
        var hv = new HighVoltageController(new HighVoltageDefinition());
        hv.TriggerFault("test fault");
        Check(hv.State == HighVoltageState.Fault, "TriggerFault immediately latches Fault");
        hv.Step(1f, false, false, false, false, false);
        Check(hv.State == HighVoltageState.Fault, "fault remains latched during FaultResetSeconds");
        hv.Step(2f, false, false, false, false, false);
        Check(hv.State == HighVoltageState.Off, "fault clears to Off after FaultResetSeconds");

        var shutdown = new HighVoltageController(new HighVoltageDefinition());
        for (int i = 0; i < 103; i++) {
            shutdown.Step(Dt60, true, false, false, false, false);
        }

        Check(shutdown.State == HighVoltageState.Ready, "HV controller reaches READY before power-down");
        shutdown.Step(Dt60, true, true, false, false, false);
        Check(shutdown.State == HighVoltageState.Shutdown, "power-off request enters Shutdown");
        for (int i = 0; i < 20; i++) {
            shutdown.Step(Dt60, true, true, false, false, false);
        }

        Check(shutdown.State == HighVoltageState.Off, "Shutdown reaches Off after ShutdownSeconds");

        // Plug release: Charging clears to READY after PlugReleaseSeconds while power stays on.
        var release = new HighVoltageController(new HighVoltageDefinition());
        for (int i = 0; i < 103; i++) {
            release.Step(Dt60, true, false, false, false, false);
        }

        Check(release.State == HighVoltageState.Ready, "HV controller is READY before plug insertion");
        release.Step(0.05f, true, false, true, false, false);
        Check(release.State == HighVoltageState.Charging, "plug insertion enters Charging");
        int engageSteps = 0;
        while (!release.Charging && engageSteps < 100) {
            release.Step(0.05f, true, false, true, false, false);
            engageSteps++;
        }

        Check(release.Charging, "plug engage delay is dt-driven");
        int releaseSteps = 0;
        while (release.State == HighVoltageState.Charging && releaseSteps < 100) {
            release.Step(0.05f, true, false, false, false, false);
            releaseSteps++;
        }

        Check(release.State == HighVoltageState.Ready && releaseSteps == 16,
            "plug release returns to READY after exactly PlugReleaseSeconds");

        // Overspeed and reverse direction at the proposal level.
        var speedDefinition = TestDefinition();
        var speedController = new ElectrifiedPowertrainController(speedDefinition);
        long speedStep = AdvanceToReady(speedController, Dt60, 1);
        var overspeedRequest = BaseRequest(speedStep, Dt60);
        float maxMotorSpeedRad = speedDefinition.Motor.MaxSpeedRpm * MathF.PI / 30f;
        overspeedRequest.ForwardSpeedMs = 40f;
        overspeedRequest.DrivenAxleAngularVelocityRadPerSec =
            maxMotorSpeedRad * 1.1f / speedDefinition.Drivetrain.ReductionRatio;
        overspeedRequest.Throttle = 1f;
        var overspeedProposal = speedController.BeginStep(overspeedRequest);
        Check(overspeedProposal.MaxDriveTorqueNm == 0f && overspeedProposal.MotorTorqueNm == 0f,
            "overspeed has zero drive authority at the proposal level");
        Check((overspeedProposal.DriveLimit & TorqueLimitReason.RpmLimit) != 0,
            "overspeed is reported as RpmLimit");

        var reverseDefinition = TestDefinition();
        var reverseController = new ElectrifiedPowertrainController(reverseDefinition);
        long reverseStep = AdvanceToReady(reverseController, Dt60, 1);
        PowertrainProposal reverseProposal = new();
        for (int i = 0; i < 30; i++) {
            reverseStep++;
            var reverseRequest = BaseRequest(reverseStep, Dt60);
            reverseRequest.Selector = DriveSelector.Reverse;
            reverseRequest.Throttle = 0.5f;
            reverseRequest.ForwardSpeedMs = -1f;
            reverseRequest.DrivenAxleAngularVelocityRadPerSec = -1f / 0.52f;
            reverseProposal = reverseController.BeginStep(reverseRequest);
        }

        Check(reverseProposal.MotorTorqueNm < 0f && reverseProposal.TargetMotorTorqueNm < 0f,
            "reverse selector yields a negative motor shaft torque proposal");

        // Duplicate commit rejection: no second energy deduction, LastResult preserved.
        var commitController = new ElectrifiedPowertrainController(TestDefinition());
        long commitStep = AdvanceToReady(commitController, Dt60, 1);
        var commitRequest = BaseRequest(commitStep, Dt60);
        commitRequest.Throttle = 0.5f;
        commitRequest.ForwardSpeedMs = 6f;
        commitRequest.DrivenAxleAngularVelocityRadPerSec = 6f / 0.52f;
        commitController.BeginStep(commitRequest);
        var commitExecution = new PowertrainExecution {
            StepIndex = commitStep,
            MotorDriveWorkJ = 1200f,
            MotorSpeedRadPerSec = 70f,
            AverageMotorTorqueNm = 200f,
        };
        var accepted = commitController.CommitStep(commitExecution);
        Check(accepted.Accepted, "first commit is accepted");
        float energyAfterFirst = commitController.EnergyKwh;
        float tempAfterFirst = commitController.Motor.TemperatureC;
        var duplicate = commitController.CommitStep(commitExecution);
        Check(!duplicate.Accepted, "duplicate CommitStep for the same StepIndex is rejected");
        CheckNear(commitController.EnergyKwh, energyAfterFirst, 1e-9f,
            "duplicate commit does not deduct energy a second time");
        CheckNear(commitController.Motor.TemperatureC, tempAfterFirst, 1e-9f,
            "duplicate commit does not advance motor temperature");
        Check(commitController.LastResult!.StepIndex == commitStep &&
              commitController.LastResult!.Accepted,
            "LastResult remains the last accepted step");

        var staleExecution = new PowertrainExecution { StepIndex = commitStep - 1 };
        Check(!commitController.CommitStep(staleExecution).Accepted, "stale commit is rejected");

        var mismatchExecution = new PowertrainExecution { StepIndex = commitStep + 10 };
        Check(!commitController.CommitStep(mismatchExecution).Accepted,
            "commit for a step that was not begun is rejected");

        // Paused steps accept a commit but never advance energy/timers.
        var pausedController = new ElectrifiedPowertrainController(TestDefinition());
        long pausedStep = AdvanceToReady(pausedController, Dt60, 1);
        var pausedRequest = BaseRequest(pausedStep, Dt60);
        pausedRequest.Dt = 0f;
        pausedRequest.Paused = true;
        pausedController.BeginStep(pausedRequest);
        float pausedEnergyBefore = pausedController.EnergyKwh;
        var pausedExecution = new PowertrainExecution {
            StepIndex = pausedStep,
            MotorDriveWorkJ = 5000f,
            MotorSpeedRadPerSec = 90f,
            AverageMotorTorqueNm = 300f,
        };
        var pausedResult = pausedController.CommitStep(pausedExecution);
        Check(pausedResult.Accepted, "paused step commit is accepted");
        Check(pausedResult.DriveWorkKwh == 0f && pausedResult.LossKwh == 0f,
            "paused step settles no energy");
        CheckNear(pausedController.EnergyKwh, pausedEnergyBefore, 1e-9f,
            "paused step does not advance battery energy");
        Check(!pausedController.CommitStep(pausedExecution).Accepted,
            "duplicate paused commit is rejected");

        // External charging path: applied once and not double-counted by CommitStep.
        var externalController = new ElectrifiedPowertrainController(chargeDefinition);
        var externalRequest = new PowertrainStepRequest {
            StepIndex = 1,
            Dt = 0.05f,
            PowerOnRequested = true,
            ChargingPlugInserted = true,
            AmbientTempC = 25f,
            MechanicalPathEngaged = true,
            Grounded = true,
            CompressorPowerAvailable = true,
            ReservoirPressureBar = 8.2f,
        };
        long externalStep = 1;
        PowertrainProposal externalProposal = new();
        for (int i = 0; i < 400; i++) {
            externalRequest.StepIndex = externalStep;
            externalProposal = externalController.BeginStep(externalRequest);
            if (externalProposal.ChargerPowerKw > 0f) {
                break;
            }

            externalStep++;
        }

        Check(externalProposal.ChargerPowerKw > 0f, "external charging test reaches charger power");
        float externalEnergyBefore = externalController.EnergyKwh;
        externalController.ApplyExternalCharging(externalRequest.Dt, externalRequest);
        float externalEnergyOnce = externalController.EnergyKwh;
        Check(externalEnergyOnce > externalEnergyBefore,
            "ApplyExternalCharging adds energy to the battery");
        externalController.ApplyExternalCharging(externalRequest.Dt, externalRequest);
        CheckNear(externalController.EnergyKwh, externalEnergyOnce, 1e-9f,
            "repeated ApplyExternalCharging for the same step is idempotent");
        var externalExecution = new PowertrainExecution {
            StepIndex = externalStep,
            MotorDriveWorkJ = 0f,
            MotorRegenWorkJ = 0f,
            MotorSpeedRadPerSec = 0f,
            AverageMotorTorqueNm = 0f,
        };
        var externalResult = externalController.CommitStep(externalExecution);
        Check(externalResult.Accepted, "commit after external charging is accepted");
        CheckNear(externalResult.EnergyResidualKwh, 0f, 1e-6f,
            "external charging ledger closes without double-counting the charger");
    }

    // ---------------------------------------------------------------------------------------
    // Regen settlement must trust executed work: a whole-vehicle ABS latch only affects the
    // proposal, never the energy settled from real per-wheel regen work.
    // ---------------------------------------------------------------------------------------

    static void TestRegenSettlementWithAbs() {
        var definition = TestDefinition();
        var controller = new ElectrifiedPowertrainController(definition);
        long step = AdvanceToReady(controller, Dt60, 1);

        var request = BaseRequest(step, Dt60);
        request.BrakePedal = 1f;
        request.Throttle = 0f;
        request.ForwardSpeedMs = 10f;
        request.DrivenAxleAngularVelocityRadPerSec = 10f / definition.Drivetrain.WheelRadiusM;
        request.AbsActive = true;
        var proposal = controller.BeginStep(request);
        Check(proposal.RegenTorqueNm == 0f, "ABS proposal reports zero regen torque");
        Check((proposal.RegenLimit & RegenLimitReason.AbsActive) != 0,
            "ABS proposal reports the AbsActive limit");

        float energyBefore = controller.EnergyKwh;
        var execution = new PowertrainExecution {
            StepIndex = step,
            MotorRegenWorkJ = 1000f,
            MotorSpeedRadPerSec = 120f,
            AverageMotorTorqueNm = -100f,
        };
        var result = controller.CommitStep(execution);
        Check(result.Accepted, "ABS-step commit is accepted");
        CheckNear(result.RegenBrakeWorkKwh, 1000f / 3.6e6f, 1e-9f,
            "executed regen work settles even while the whole-vehicle ABS flag is latched");
        Check(controller.EnergyKwh > energyBefore,
            "settled regen energy charges the battery under ABS");
        CheckNear(result.EnergyResidualKwh, 0f, 1e-6f, "ABS regen settlement ledger closes");
        Check(result.TerminalPowerKw < 0f, "settled regen makes the net terminal power negative");

        step++;
        controller.BeginStep(BaseRequest(step, Dt60));
        float airborneBefore = controller.EnergyKwh;
        var airborneExecution = new PowertrainExecution {
            StepIndex = step,
            MotorRegenWorkJ = 2000f,
            MotorSpeedRadPerSec = 120f,
            AverageMotorTorqueNm = -100f,
            Airborne = true,
        };
        var airborneResult = controller.CommitStep(airborneExecution);
        Check(airborneResult.Accepted && airborneResult.RegenBrakeWorkKwh == 0f,
            "airborne regen work is still discarded at settlement");
        Check(controller.EnergyKwh <= airborneBefore,
            "airborne regen does not charge the battery");

        step++;
        var noPathRequest = BaseRequest(step, Dt60);
        noPathRequest.MechanicalPathEngaged = false;
        controller.BeginStep(noPathRequest);
        float noPathBefore = controller.EnergyKwh;
        var noPathExecution = new PowertrainExecution {
            StepIndex = step,
            MotorRegenWorkJ = 2000f,
            MotorSpeedRadPerSec = 120f,
            AverageMotorTorqueNm = -100f,
        };
        var noPathResult = controller.CommitStep(noPathExecution);
        Check(noPathResult.Accepted && noPathResult.RegenBrakeWorkKwh == 0f,
            "regen work without a mechanical path is still discarded at settlement");
        Check(controller.EnergyKwh <= noPathBefore,
            "no-path regen does not charge the battery");
    }

    // ---------------------------------------------------------------------------------------
    // P2 hybrid supervisor: SOC hysteresis with minimum run/off timers, no start/stop chatter.
    // ---------------------------------------------------------------------------------------

    sealed class HybridTrace {
        public int StartEdges;
        public int StopEdges;
        public float FireTime = -1f;
        public float StopRequestTime = -1f;
        public float OffTime = -1f;
        public float RestartTime = -1f;
        public float OffSecondsAtRestart = -1f;
    }

    static HybridTrace RunHybridTrace(HybridSupervisor supervisor, float dt, float totalSeconds,
                                      Func<double, float> socAt) {
        var trace = new HybridTrace();
        double time = 0.0;
        bool previousStart = false;
        bool previousStop = false;
        bool wasRunning = false;
        int steps = (int)MathF.Round(totalSeconds / dt);
        for (int i = 0; i < steps; i++) {
            var input = HybridStep(dt, socAt(time));
            supervisor.Step(input);
            if (supervisor.EngineStartRequested && !previousStart) {
                trace.StartEdges++;
                if (trace.OffTime >= 0f && trace.RestartTime < 0f) {
                    trace.RestartTime = (float)time;
                    trace.OffSecondsAtRestart = supervisor.EngineOffSeconds;
                }
            }

            if (supervisor.EngineStopRequested && !previousStop) {
                trace.StopEdges++;
                if (trace.StopRequestTime < 0f) {
                    trace.StopRequestTime = (float)time;
                }
            }

            if (supervisor.EngineRunning && trace.FireTime < 0f) {
                trace.FireTime = (float)time;
            }

            if (wasRunning && !supervisor.EngineRunning && trace.OffTime < 0f) {
                trace.OffTime = (float)time;
            }

            previousStart = supervisor.EngineStartRequested;
            previousStop = supervisor.EngineStopRequested;
            wasRunning = supervisor.EngineRunning;
            time += dt;
        }

        return trace;
    }

    static void TestHybridSupervisorHysteresis() {
        var definition = new HybridDefinition {
            MinEngineRunSeconds = 60f,
            MinEngineOffSeconds = 10f,
        };
        var supervisor = new HybridSupervisor(definition);
        var trace = RunHybridTrace(supervisor, Dt60, 330f, time => {
            if (time < 1.0) {
                return 0.50f;
            }

            if (time < 70.0) {
                return 0.72f;
            }

            if (time < 190.0) {
                return 0.68f;
            }

            if (time < 260.0) {
                return 0.54f;
            }

            return 0.60f;
        });

        Check(trace.StartEdges == 2,
            $"supervisor starts the engine exactly twice over 330 s of SOC movement (actual={trace.StartEdges})");
        Check(trace.StopEdges == 1,
            $"supervisor stops the engine exactly once (actual={trace.StopEdges})");
        Check(trace.FireTime >= 0f && trace.FireTime <= 1.5f,
            $"engine fires inside the crank + C0 ramp window (fireTime={trace.FireTime:F2} s)");
        Check(trace.StopRequestTime - trace.FireTime >= 59.5f,
            $"minimum engine run time is respected (ran={trace.StopRequestTime - trace.FireTime:F2} s)");
        Check(trace.RestartTime > trace.OffTime,
            "engine restarts only after the low-SOC trigger following the stop");
    }

    static void TestHybridSupervisorMinTimers() {
        var definition = new HybridDefinition {
            MinEngineRunSeconds = 60f,
            MinEngineOffSeconds = 10f,
        };

        // Normal SOC-driven restart: the off timer delays the restart by MinEngineOffSeconds.
        var traceSlow = RunHybridTrace(new HybridSupervisor(definition), Dt60, 130f,
            time => time < 1.0 ? 0.50f : time < 62.0 ? 0.75f : 0.50f);
        Check(traceSlow.FireTime >= 0f && traceSlow.StopRequestTime - traceSlow.FireTime >= 59.5f,
            "minimum engine run time delays the SOC-driven stop");
        Check(traceSlow.OffTime >= 0f && traceSlow.RestartTime > traceSlow.OffTime,
            "engine restarts after the SOC drop once the off timer allows it");
        Check(traceSlow.RestartTime - traceSlow.OffTime >= 9.5f,
            $"minimum engine-off time is enforced (waited={traceSlow.RestartTime - traceSlow.OffTime:F2} s)");
        Check(traceSlow.OffSecondsAtRestart >= 10f,
            $"off timer accumulated before restart (offSeconds={traceSlow.OffSecondsAtRestart:F2})");

        // Forced start below the SOC floor overrides the off timer.
        var traceForced = RunHybridTrace(new HybridSupervisor(definition), Dt60, 130f,
            time => time < 1.0 ? 0.50f : time < 62.0 ? 0.75f : 0.20f);
        Check(traceForced.OffTime >= 0f && traceForced.RestartTime > traceForced.OffTime,
            "forced start below the SOC floor restarts the engine");
        Check(traceForced.RestartTime - traceForced.OffTime < 1.5f,
            $"forced start overrides the min-off timer (waited={traceForced.RestartTime - traceForced.OffTime:F2} s)");
    }

    // ---------------------------------------------------------------------------------------
    // P2 hybrid supervisor: modes, generator load / traction share, forced stop, AMT shift.
    // ---------------------------------------------------------------------------------------

    static void TestHybridSupervisorModesAndShift() {
        var chargeSupervisor = new HybridSupervisor(new HybridDefinition());
        for (int i = 0; i < 240; i++) {
            chargeSupervisor.Step(HybridStep(Dt60, 0.20f, 0.8f));
        }

        Check(chargeSupervisor.EngineRunning, "low SOC starts and runs the engine");
        Check(chargeSupervisor.Mode == HybridMode.EngineDriveCharge,
            $"low SOC runs EngineDriveCharge (mode={chargeSupervisor.Mode})");
        Check(chargeSupervisor.C0Engaged && chargeSupervisor.C0SlipTarget <= 0.001f,
            "C0 is engaged once the start sequence completes");
        Check(chargeSupervisor.GeneratorTorqueNm < 0f,
            $"charge mode applies a generator load at the motor shaft (torque={chargeSupervisor.GeneratorTorqueNm:F0})");
        CheckNear(chargeSupervisor.EngineTorqueFraction, 0.4f, 0.02f,
            "generator load reduces the engine traction share");
        float chargeFraction = chargeSupervisor.EngineTorqueFraction;

        var assistSupervisor = new HybridSupervisor(new HybridDefinition());
        for (int i = 0; i < 240; i++) {
            var input = HybridStep(Dt60, 0.90f, 0.8f);
            if (i == 0) {
                input.Toggle = HybridToggle.StartEngine;
            }

            assistSupervisor.Step(input);
        }

        Check(assistSupervisor.Mode == HybridMode.EngineAssist,
            $"high SOC + high pedal runs EngineAssist (mode={assistSupervisor.Mode})");
        Check(assistSupervisor.GeneratorTorqueNm == 0f, "assist mode has no generator load");
        Check(assistSupervisor.MotorAssistTorqueNm > 0f, "assist mode requests motor torque");
        Check(chargeFraction < assistSupervisor.EngineTorqueFraction,
            "charge demand reduces the engine torque share available to traction");

        var stopInput = HybridStep(Dt60, 0.90f, 0.8f);
        stopInput.Toggle = HybridToggle.StopEngine;
        assistSupervisor.Step(stopInput);
        Check(assistSupervisor.EngineStopRequested, "StopEngine toggle requests an engine stop");
        for (int i = 0; i < 60; i++) {
            assistSupervisor.Step(HybridStep(Dt60, 0.90f, 0.8f));
        }

        Check(!assistSupervisor.EngineRunning, "engine stops after EngineStopSeconds");

        var shiftSupervisor = new HybridSupervisor(new HybridDefinition());
        for (int i = 0; i < 180; i++) {
            var input = HybridStep(Dt60, 0.60f, 0.3f, 0f, 5f);
            if (i == 0) {
                input.Toggle = HybridToggle.StartEngine;
            }

            shiftSupervisor.Step(input);
        }

        Check(shiftSupervisor.EngineRunning && shiftSupervisor.C0Engaged,
            "engine is running and C0 engaged before the AMT shift");
        var shiftInput = HybridStep(Dt60, 0.60f, 0.3f, 0f, 5f);
        shiftInput.Toggle = HybridToggle.Shift;
        shiftSupervisor.Step(shiftInput);
        Check(shiftSupervisor.AmtShiftRequested && shiftSupervisor.Mode == HybridMode.AmtShift,
            "Shift toggle enters the AMT torque-interrupt mode");
        Check(shiftSupervisor.EngineTorqueFraction == 0f && !shiftSupervisor.C0Engaged,
            "AMT shift cuts engine torque and opens C0");
        int shiftSteps = (int)MathF.Ceiling(0.45f / Dt60) + 2;
        for (int i = 0; i < shiftSteps; i++) {
            shiftSupervisor.Step(HybridStep(Dt60, 0.60f, 0.3f, 0f, 5f));
        }

        Check(shiftSupervisor.Mode != HybridMode.AmtShift && !shiftSupervisor.AmtShiftRequested,
            "AMT shift completes after AmtShiftSeconds");
        Check(shiftSupervisor.C0Engaged, "C0 re-engages after the AMT shift");

        var idleShift = new HybridSupervisor(new HybridDefinition());
        var idleShiftInput = HybridStep(Dt60, 0.60f, 0f, 0f, 0f);
        idleShiftInput.Toggle = HybridToggle.Shift;
        idleShift.Step(idleShiftInput);
        Check(!idleShift.AmtShiftRequested && idleShift.Mode != HybridMode.AmtShift,
            "Shift command is ignored while the engine is off");
    }

    // ---------------------------------------------------------------------------------------
    // P2 hybrid energy paths through the existing ledger: crank, generator, manual torque gating.
    // ---------------------------------------------------------------------------------------

    static void TestHybridEnergyPaths() {
        var definition = HybridTestDefinition();
        var controller = new ElectrifiedPowertrainController(definition);
        long step = AdvanceToReady(controller, Dt60, 1);

        // --- Crank: motor shaft work delivered to the engine is a DC draw through drive efficiency.
        controller.BeginStep(ManualHybridRequest(step, Dt60, 0f, 0f, 0f, 0f));
        float crankEnergyBefore = controller.EnergyKwh;
        var crankExecution = new PowertrainExecution {
            StepIndex = step,
            MotorCrankWorkJ = 350f,
            MotorSpeedRadPerSec = 30f,
            AverageMotorTorqueNm = 700f,
        };
        var crankResult = controller.CommitStep(crankExecution);
        Check(crankResult.Accepted, "hybrid crank step commit is accepted");
        float expectedCrankPowerKw = (350f / 0.94f) * 3600f / (3.6e6f * Dt60);
        CheckNear(crankResult.CrankPowerKw, expectedCrankPowerKw, 0.05f,
            "crank work is settled as a DC draw through the drive efficiency");
        CheckNear(crankResult.CrankWorkKwh, 350f / 3.6e6f, 1e-9f, "crank mechanical work is reported");
        Check(crankResult.GeneratorPowerKw == 0f, "crank-only step has no generator output");
        CheckNear(crankResult.EnergyResidualKwh, 0f, 1e-6f, "crank energy ledger closes");
        Check(crankResult.TerminalPowerKw > 0f && crankResult.BatteryStorePowerKw > 0f,
            "cranking draws terminal power from the battery");
        Check(controller.EnergyKwh < crankEnergyBefore, "crank work depletes battery energy");
        Check(!controller.CommitStep(crankExecution).Accepted, "duplicate hybrid commit is rejected");

        // --- Generator: absorbed shaft work is fed into the DC bus and charges the battery.
        step++;
        controller.BeginStep(ManualHybridRequest(step, Dt60, 0f, 0f, 8f, 8f / 0.52f));
        float generatorEnergyBefore = controller.EnergyKwh;
        var generatorExecution = new PowertrainExecution {
            StepIndex = step,
            MotorGeneratorWorkJ = 1500f,
            MotorSpeedRadPerSec = 300f,
            AverageMotorTorqueNm = -5f,
        };
        var generatorResult = controller.CommitStep(generatorExecution);
        float expectedGeneratorPowerKw = 1500f * 0.92f * 3600f / (3.6e6f * Dt60);
        CheckNear(generatorResult.GeneratorPowerKw, expectedGeneratorPowerKw, 0.05f,
            "generator work feeds the DC bus through the regen efficiency");
        CheckNear(generatorResult.GeneratorWorkKwh, 1500f / 3.6e6f, 1e-9f,
            "generator mechanical work is reported");
        Check(generatorResult.TerminalPowerKw < 0f,
            "generator load makes the net terminal power negative (bus fed)");
        Check(generatorResult.BatteryStorePowerKw < 0f,
            "generator load produces a net battery charge (negative store power)");
        Check(controller.EnergyKwh > generatorEnergyBefore, "generator energy charges the battery");
        CheckNear(generatorResult.EnergyResidualKwh, 0f, 1e-6f, "generator energy ledger closes");

        // --- Combined drive + regen + crank + generator closure.
        step++;
        controller.BeginStep(ManualHybridRequest(step, Dt60, 0f, 0f, 8f, 8f / 0.52f));
        var combinedExecution = new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = 500f,
            MotorRegenWorkJ = 100f,
            MotorCrankWorkJ = 300f,
            MotorGeneratorWorkJ = 400f,
            MotorSpeedRadPerSec = 120f,
            AverageMotorTorqueNm = 40f,
        };
        var combinedResult = controller.CommitStep(combinedExecution);
        Check(combinedResult.Accepted, "combined hybrid energy step is accepted");
        CheckNear(combinedResult.EnergyResidualKwh, 0f, 1e-6f,
            "drive+regen+crank+generator ledger closes (residual ~0)");
        Check(combinedResult.CrankPowerKw > 0f && combinedResult.GeneratorPowerKw > 0f,
            "crank and generator powers are reported together");
        CheckNear(combinedResult.DriveWorkKwh, 500f / 3.6e6f, 1e-9f, "drive work reported in combined step");
        CheckNear(combinedResult.RegenBrakeWorkKwh, 100f / 3.6e6f, 1e-9f,
            "regen work reported in combined step");

        // --- Manual torque path: limits, interlock and Kgear/ABS gating.
        step++;
        var manualRequest = ManualHybridRequest(step, Dt60, 800f, 0f, 8f, 8f / 0.52f);
        var manualProposal = controller.BeginStep(manualRequest);
        Check(manualProposal.MotorTorqueNm > 0f, "manual torque control produces a drive proposal");
        Check(manualProposal.MotorTorqueNm <= manualProposal.MaxDriveTorqueNm + 1e-3f,
            "manual drive torque respects the available boundary");
        CheckNear(manualProposal.TargetMotorTorqueNm, 800f, 1e-3f, "manual drive target is honored");
        var manualExecution = new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = 1000f,
            MotorSpeedRadPerSec = 95f,
            AverageMotorTorqueNm = manualProposal.MotorTorqueNm,
        };
        var manualResult = controller.CommitStep(manualExecution);
        CheckNear(manualResult.EnergyResidualKwh, 0f, 1e-6f, "manual torque ledger closes");

        step++;
        var kgearOpenRequest = ManualHybridRequest(step, Dt60, 800f, 1000f, 8f, 8f / 0.52f);
        kgearOpenRequest.MechanicalPathEngaged = false;
        var kgearOpenProposal = controller.BeginStep(kgearOpenRequest);
        Check(!kgearOpenProposal.DrivePermitted, "open Kgear removes drive permission");
        Check(kgearOpenProposal.MotorTorqueNm == 0f && kgearOpenProposal.RegenTorqueNm == 0f,
            "open Kgear forbids motor drive and regen torque");
        float kgearEnergyBefore = controller.EnergyKwh;
        var kgearExecution = new PowertrainExecution {
            StepIndex = step,
            MotorRegenWorkJ = 5000f,
            MotorSpeedRadPerSec = 95f,
            AverageMotorTorqueNm = -500f,
        };
        var kgearResult = controller.CommitStep(kgearExecution);
        Check(kgearResult.Accepted, "open-Kgear commit is accepted");
        Check(kgearResult.RegenBrakeWorkKwh == 0f,
            "regen work is not booked without a mechanical path (no free recharge)");
        Check(controller.EnergyKwh <= kgearEnergyBefore + 1e-6f,
            "open Kgear does not charge the battery from rejected regen work");

        step++;
        var doorRequest = ManualHybridRequest(step, Dt60, 800f, 0f, 8f, 8f / 0.52f);
        doorRequest.DoorOpen = true;
        var doorProposal = controller.BeginStep(doorRequest);
        Check(doorProposal.MotorTorqueNm == 0f && !doorProposal.DrivePermitted,
            "door interlock removes manual drive torque");

        step++;
        var absRequest = ManualHybridRequest(step, Dt60, 0f, 1000f, 8f, 8f / 0.52f);
        absRequest.AbsActive = true;
        var absProposal = controller.BeginStep(absRequest);
        Check(absProposal.RegenTorqueNm == 0f &&
              (absProposal.RegenLimit & RegenLimitReason.AbsActive) != 0,
            "ABS interlock removes manual regen torque");

        step++;
        var manualRegenRequest = ManualHybridRequest(step, Dt60, 0f, 1000f, 8f, 8f / 0.52f);
        var manualRegenProposal = controller.BeginStep(manualRegenRequest);
        Check(manualRegenProposal.RegenTorqueNm > 0f, "manual regen torque is proposed");
        var manualRegenExecution = new PowertrainExecution {
            StepIndex = step,
            MotorRegenWorkJ = 2000f,
            MotorSpeedRadPerSec = 95f,
            AverageMotorTorqueNm = -manualRegenProposal.RegenTorqueNm,
        };
        var manualRegenResult = controller.CommitStep(manualRegenExecution);
        Check(manualRegenResult.TerminalPowerKw < 0f,
            "manual regen makes the net terminal power negative");
        CheckNear(manualRegenResult.EnergyResidualKwh, 0f, 1e-6f, "manual regen ledger closes");

        step++;
        var oversizedRequest = ManualHybridRequest(step, Dt60, 99999f, 99999f, 8f, 8f / 0.52f);
        var oversizedProposal = controller.BeginStep(oversizedRequest);
        Check(oversizedProposal.MotorTorqueNm <= oversizedProposal.MaxDriveTorqueNm + 1e-3f &&
              oversizedProposal.RegenTorqueNm <= oversizedProposal.MaxRegenTorqueNm + 1e-3f,
            "manual torque requests are clamped to the authority boundaries");
    }

    // ---------------------------------------------------------------------------------------
    // P3 charging model: CC-CV taper, temperature derate, session timer, rate consistency.
    // ---------------------------------------------------------------------------------------

    static void TestChargingModel() {
        var batteryDefinition = ChargingBatteryDefinition();
        var chargingDefinition = TestChargingDefinition();
        var model = new ChargingModel(chargingDefinition, batteryDefinition);

        CheckNear(model.CurvePowerKw(0.40f), 200f, 1e-3f,
            "charging curve is constant-current below the plateau");
        CheckNear(model.CurvePowerKw(0.80f), 200f, 1e-3f,
            "charging curve keeps full power at the plateau SOC");
        float at82 = model.CurvePowerKw(0.82f);
        float at90 = model.CurvePowerKw(0.90f);
        float at94 = model.CurvePowerKw(0.94f);
        Check(at82 < 200f && at90 < at82 && at94 < at90 && at94 > 0f,
            "charging curve tapers monotonically after the plateau");
        float expected90 = 200f * MathF.Pow((0.98f - 0.90f) / (0.98f - 0.80f), 1.6f);
        CheckNear(at90, expected90, 1e-3f,
            "taper follows ((Cutoff-SOC)/(Cutoff-Plateau))^TaperExponent");
        Check(model.CurvePowerKw(0.98f) == 0f && model.CurvePowerKw(0.99f) == 0f,
            "charging curve is zero at and beyond the cutoff SOC");

        var battery = new BatteryModel(batteryDefinition);
        var chargeRun = new ChargingModel(chargingDefinition, batteryDefinition);
        chargeRun.StepSession(1f, true, true, false);
        Check(chargeRun.SessionReady, "charging session becomes ready after PlugInSeconds");
        float simulatedSeconds = 0f;
        float plateauSeconds = -1f;
        bool anyUnfulfilled = false;
        int guard = 0;
        while (chargeRun.CurvePowerKw(battery.Soc) > 1.0f && guard++ < 1_000_000) {
            var applied = chargeRun.ApplyToBattery(battery, 0.1f);
            anyUnfulfilled |= applied.UnfulfilledEnergyKwh > 0f;
            simulatedSeconds += 0.1f;
            if (plateauSeconds < 0f && battery.Soc >= chargingDefinition.PlateauSoc) {
                plateauSeconds = simulatedSeconds;
            }
        }

        Check(!anyUnfulfilled, "full-charge step is not clipped before the cutoff");
        Check(battery.Soc > 0.97f && battery.Soc < chargingDefinition.CutoffSoc + 1e-3f,
            $"full charge approaches the cutoff SOC (soc={battery.Soc:F4})");
        Check(plateauSeconds > 0f, "CC plateau completion time is recorded");
        float expectedPlateauSeconds = (0.30f * 50f) / (200f * 0.97f) * 3600f;
        CheckNear(plateauSeconds, expectedPlateauSeconds, 3f,
            "CC plateau time matches energy / power");
        Check(simulatedSeconds > plateauSeconds * 1.1f,
            $"taper adds substantial time after the plateau ({simulatedSeconds - plateauSeconds:F0} s)");
        CheckNear(battery.EnergyKwh, battery.Soc * 50f, 1e-3f,
            "charged energy matches SOC times capacity");

        var derateBattery = new BatteryModel(batteryDefinition);
        derateBattery.Reset(0.5f, -5f);
        Check(model.TemperatureDerateFactor(-5f) == 0f,
            "charge derate is zero when the pack is cold");
        Check(model.ComputePowerKw(0.5f, -5f, derateBattery.AvailableChargePowerKw) == 0f,
            "cold pack accepts no charger power");
        derateBattery.Reset(0.5f, 5f);
        CheckNear(model.TemperatureDerateFactor(5f), 0.5f, 1e-3f, "cold charge derate is linear");
        CheckNear(model.ComputePowerKw(0.5f, 5f, derateBattery.AvailableChargePowerKw), 125f, 1e-2f,
            "cold charge power is derated by the battery temperature factor");
        derateBattery.Reset(0.5f, 47.5f);
        CheckNear(model.TemperatureDerateFactor(47.5f), 0.5f, 1e-3f, "hot charge derate is linear");
        derateBattery.Reset(0.5f, 60f);
        Check(model.TemperatureDerateFactor(60f) == 0f,
            "charge derate is zero when the pack is hot");
        Check(model.ComputePowerKw(0.5f, 60f, derateBattery.AvailableChargePowerKw) == 0f,
            "hot pack accepts no charger power");

        var nearFull = new BatteryModel(batteryDefinition);
        nearFull.Reset(0.975f, 25f);
        var nearFullCharge = new ChargingModel(chargingDefinition, batteryDefinition);
        nearFullCharge.StepSession(1f, true, true, false);
        float energyBeforeClip = nearFull.EnergyKwh;
        var clipped = nearFullCharge.ApplyToBattery(nearFull, 3600f);
        Check(clipped.AcceptedPowerKw > 0f && clipped.AcceptedPowerKw < clipped.RequestedPowerKw,
            "near-full battery accepts less than the requested charge power");
        Check(clipped.UnfulfilledEnergyKwh > 0f,
            "battery charge clipping reports unfulfilled energy");
        Check(nearFull.EnergyKwh > energyBeforeClip && nearFull.Soc <= 0.98f,
            "near-full charging stays inside the upper operating window");

        const double chargeSeconds = 120.0;
        float energy30 = RunChargingAtRate(1f / 30f, chargeSeconds, batteryDefinition, chargingDefinition,
                                           out float accepted30, out float maxUnfulfilled30);
        float energy60 = RunChargingAtRate(1f / 60f, chargeSeconds, batteryDefinition, chargingDefinition,
                                           out float accepted60, out float maxUnfulfilled60);
        float energy120 = RunChargingAtRate(1f / 120f, chargeSeconds, batteryDefinition, chargingDefinition,
                                            out float accepted120, out float maxUnfulfilled120);
        float energyMixed = RunMixedCharging(chargeSeconds, batteryDefinition, chargingDefinition,
                                             out float acceptedMixed, out float maxUnfulfilledMixed);
        CheckNear(energy60, energy30, 2e-5f, "60 Hz charge energy equals 30 Hz");
        CheckNear(energy120, energy30, 2e-5f, "120 Hz charge energy equals 30 Hz");
        CheckNear(energyMixed, energy30, 2e-5f, "mixed-dt charge energy equals fixed rate");
        CheckNear(accepted30, 200f * (float)chargeSeconds / 3600f, 1e-3f,
            "accepted charger energy equals P × t");
        CheckNear(accepted60, accepted30, 1e-3f, "60 Hz accepted charge energy equals 30 Hz");
        CheckNear(accepted120, accepted30, 1e-3f, "120 Hz accepted charge energy equals 30 Hz");
        CheckNear(acceptedMixed, accepted30, 1e-3f, "mixed-dt accepted charge energy equals 30 Hz");
        CheckNear(energy30, 0.4f * 50f + accepted30 * 0.97f, 1e-3f,
            "stored energy equals accepted terminal energy × charge efficiency");
        Check(maxUnfulfilled30 < 1e-9f && maxUnfulfilled60 < 1e-9f &&
              maxUnfulfilled120 < 1e-9f && maxUnfulfilledMixed < 1e-9f,
            "CC-region charging has no unfulfilled energy at any rate");

        // The BEV facade now computes charger power through the same ChargingModel.
        var controller = new ElectrifiedPowertrainController(TestDefinition());
        long step = AdvanceToReady(controller, Dt60, 1);
        var chargerRequest = BaseRequest(step, Dt60);
        chargerRequest.ChargingPlugInserted = true;
        long chargerStep = step;
        PowertrainProposal proposal = new();
        for (int i = 0; i < 600; i++) {
            chargerRequest.StepIndex = chargerStep;
            proposal = controller.BeginStep(chargerRequest);
            if (proposal.ChargerPowerKw > 0f) {
                break;
            }

            chargerStep++;
        }

        Check(proposal.ChargerPowerKw > 0f, "facade charger power becomes available after plug-in");
        float expectedFacadePower = controller.ChargingModel.ComputePowerKw(
            controller.Soc, controller.Battery.TemperatureC, controller.Battery.AvailableChargePowerKw);
        CheckNear(proposal.ChargerPowerKw, expectedFacadePower, 1e-3f,
            "facade charger power is computed by ChargingModel");
        CheckNear(proposal.ChargerPowerKw, controller.ChargingModel.CurvePowerKw(controller.Soc), 1e-3f,
            "facade charger power matches the CC-CV curve in the linear region");
        CheckNear(controller.ChargingSessionSeconds, controller.ChargingModel.SessionSeconds, 1e-6f,
            "facade exposes the ChargingModel session timer");
    }

    // ---------------------------------------------------------------------------------------
    // P3 session snapshot: JSON round-trip, pause freeze, teleport/respawn semantics.
    // ---------------------------------------------------------------------------------------

    static void TestSessionState() {
        var state = new ElectrifiedSessionState {
            EnergyKwh = 42.5f,
            Soc = 0.85f,
            DistanceTravelledM = 1234.5f,
            TotalConsumedKwh = 10.25f,
            TotalRegenKwh = 2.5f,
            TotalChargedKwh = 3.75f,
            TotalAuxKwh = 1.2f,
            TotalCompressorKwh = 0.3f,
            Paused = true,
            SimTimeSeconds = 987.5f,
        };
        string json = state.ToJson();
        Check(!string.IsNullOrEmpty(json) && json.Contains("\"SchemaVersion\":1", StringComparison.Ordinal),
            "session JSON contains the schema version");
        Check(ElectrifiedSessionState.TryFromJson(json, out var parsed, out string error),
            $"session JSON round-trips ({error})");
        Check(parsed != null &&
              parsed.SchemaVersion == ElectrifiedSessionState.CurrentSchemaVersion &&
              parsed.EnergyKwh == state.EnergyKwh && parsed.Soc == state.Soc &&
              parsed.DistanceTravelledM == state.DistanceTravelledM &&
              parsed.TotalConsumedKwh == state.TotalConsumedKwh &&
              parsed.TotalRegenKwh == state.TotalRegenKwh &&
              parsed.TotalChargedKwh == state.TotalChargedKwh &&
              parsed.TotalAuxKwh == state.TotalAuxKwh &&
              parsed.TotalCompressorKwh == state.TotalCompressorKwh &&
              parsed.Paused && parsed.SimTimeSeconds == state.SimTimeSeconds,
            "session round-trip preserves every field");
        Check(state.Clone().ToJson() == json, "session clone serializes identically");

        string badVersionJson = json.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":99");
        Check(!ElectrifiedSessionState.TryFromJson(badVersionJson, out _, out string versionError) &&
              versionError.Contains("99") && versionError.Contains("schema"),
            $"schema version mismatch is rejected with a reason ({versionError})");
        Check(!ElectrifiedSessionState.TryFromJson("{not json", out _, out string malformedError) &&
              malformedError.Contains("invalid session JSON"),
            "malformed session JSON is rejected with a reason");
        Check(!ElectrifiedSessionState.TryFromJson("", out _, out string emptyError) &&
              emptyError.Contains("empty"), "empty session JSON is rejected with a reason");
        Check(!ElectrifiedSessionState.TryFromJson(
                  json.Replace("\"Soc\":0.85", "\"Soc\":1.5"), out _, out string socError) &&
              socError.Contains("SOC"), "out-of-range SOC is rejected with a reason");

        var controller = new ElectrifiedPowertrainController(TestDefinition());
        long step = AdvanceToReady(controller, Dt60, 1);
        DriveStep(controller, ref step, 8f, 1000f);
        DriveStep(controller, ref step, 8f, 1000f);
        var snapshot = controller.CaptureSession(12.5f, paused: false);
        Check(snapshot.EnergyKwh > 0f && snapshot.DistanceTravelledM > 0f &&
              snapshot.TotalConsumedKwh > 0f && snapshot.TotalAuxKwh > 0f,
            "session snapshot captures accrued energy/distance/totals");
        float energyAtPause = controller.EnergyKwh;
        float distanceAtPause = controller.DistanceTravelledM;
        float regenAtPause = controller.TotalRegenKwh;
        float auxAtPause = controller.TotalAuxKwh;
        float compressorAtPause = controller.TotalCompressorKwh;

        step++;
        var pausedRequest = BaseRequest(step, Dt60);
        pausedRequest.Dt = 0f;
        pausedRequest.Paused = true;
        pausedRequest.ForwardSpeedMs = 20f;
        pausedRequest.DrivenAxleAngularVelocityRadPerSec = 20f / 0.52f;
        controller.BeginStep(pausedRequest);
        var pausedResult = controller.CommitStep(new PowertrainExecution {
            StepIndex = step,
            MotorDriveWorkJ = 5000f,
            MotorSpeedRadPerSec = 200f,
            AverageMotorTorqueNm = 300f,
        });
        Check(pausedResult.Accepted, "paused commit is accepted");
        CheckNear(controller.EnergyKwh, energyAtPause, 1e-9f, "pause freezes battery energy");
        CheckNear(controller.DistanceTravelledM, distanceAtPause, 1e-9f, "pause freezes distance");
        CheckNear(controller.TotalRegenKwh, regenAtPause, 1e-9f, "pause freezes the regen total");
        CheckNear(controller.TotalAuxKwh, auxAtPause, 1e-9f, "pause freezes the aux total");
        CheckNear(controller.TotalCompressorKwh, compressorAtPause, 1e-9f,
            "pause freezes the compressor total");
        var pausedSnapshot = controller.CaptureSession(13.0f, paused: true);
        Check(pausedSnapshot.Paused && pausedSnapshot.EnergyKwh == snapshot.EnergyKwh,
            "paused session snapshot preserves energy and the pause flag");

        // The Paused flag (not only dt = 0) freezes state-machine timers too.
        var timerController = new ElectrifiedPowertrainController(new ElectricPowertrainDefinition());
        var timerRequest = new PowertrainStepRequest {
            StepIndex = 1,
            Dt = 0.1f,
            PowerOnRequested = true,
            AmbientTempC = 25f,
            MechanicalPathEngaged = true,
            Grounded = true,
        };
        timerController.BeginStep(timerRequest);
        timerRequest.StepIndex = 2;
        timerController.BeginStep(timerRequest);
        float prechargeBefore = timerController.Hv.PrechargeFraction;
        var pausedTimerRequest = timerRequest;
        pausedTimerRequest.StepIndex = 3;
        pausedTimerRequest.Paused = true;
        timerController.BeginStep(pausedTimerRequest);
        CheckNear(timerController.Hv.PrechargeFraction, prechargeBefore, 1e-6f,
            "paused flag freezes HV state-machine timers");

        DriveStep(controller, ref step, 8f, 1000f);
        Check(controller.EnergyKwh < energyAtPause, "resumed simulation continues energy use");

        var reload = new ElectrifiedPowertrainController(TestDefinition());
        reload.RestoreSession(snapshot);
        CheckNear(reload.EnergyKwh, snapshot.EnergyKwh, 1e-4f,
            "respawn restores the saved energy");
        CheckNear(reload.DistanceTravelledM, snapshot.DistanceTravelledM, 1e-3f,
            "restore keeps the saved distance (teleport adds no distance)");
        CheckNear(reload.TotalConsumedKwh, snapshot.TotalConsumedKwh, 1e-4f,
            "restore keeps the consumed energy total");
        CheckNear(reload.TotalRegenKwh, snapshot.TotalRegenKwh, 1e-4f,
            "restore keeps the regen total");
        CheckNear(reload.TotalChargedKwh, snapshot.TotalChargedKwh, 1e-4f,
            "restore keeps the charged total");
        CheckNear(reload.TotalAuxKwh, snapshot.TotalAuxKwh, 1e-4f,
            "restore keeps the aux total");
        CheckNear(reload.TotalCompressorKwh, snapshot.TotalCompressorKwh, 1e-4f,
            "restore keeps the compressor total");
        float distanceAfterRestore = reload.DistanceTravelledM;
        var reloadCapture = reload.CaptureSession(20f, paused: false);
        CheckNear(reloadCapture.DistanceTravelledM, distanceAfterRestore, 1e-3f,
            "teleport/reload round-trip adds no distance");
        CheckNear(reloadCapture.EnergyKwh, reload.EnergyKwh, 1e-5f,
            "reloaded session keeps energy stable across capture");

        bool versionRejected = false;
        string restoreError = "";
        try {
            reload.RestoreSession(new ElectrifiedSessionState { SchemaVersion = 99 });
        } catch (ArgumentException exception) {
            versionRejected = true;
            restoreError = exception.Message;
        }

        Check(versionRejected && restoreError.Contains("schema version"),
            "RestoreSession rejects an unsupported schema version with a reason");
    }

    // ---------------------------------------------------------------------------------------
    // P3 thermal/ambient: cold cabin + battery heaters, hot pack derate and fan load.
    // ---------------------------------------------------------------------------------------

    static void TestThermalAmbient() {
        var definition = TestDefinition();

        var coldController = new ElectrifiedPowertrainController(definition);
        long coldStep = AdvanceToReady(coldController, Dt60, 1);
        var coldRequest = BaseRequest(coldStep, Dt60);
        coldRequest.AmbientTempC = -10f;
        coldRequest.HvacOn = true;
        coldRequest.Throttle = 0.5f;
        coldRequest.ForwardSpeedMs = 8f;
        coldRequest.DrivenAxleAngularVelocityRadPerSec = 8f / 0.52f;
        var coldProposal = coldController.BeginStep(coldRequest);
        Check(coldProposal.AuxLoadKw >=
              definition.Accessories.HvacHeatingKw + definition.Accessories.BatteryHeaterKw,
            "cold ambient adds cabin-heater and battery-heater loads");

        var warmController = new ElectrifiedPowertrainController(definition);
        long warmStep = AdvanceToReady(warmController, Dt60, 1);
        var warmRequest = BaseRequest(warmStep, Dt60);
        warmRequest.AmbientTempC = 25f;
        warmRequest.HvacOn = true;
        warmRequest.Throttle = 0.5f;
        warmRequest.ForwardSpeedMs = 8f;
        warmRequest.DrivenAxleAngularVelocityRadPerSec = 8f / 0.52f;
        var warmProposal = warmController.BeginStep(warmRequest);
        Check(coldProposal.AuxLoadKw > warmProposal.AuxLoadKw + 1.5f,
            "cold ambient auxiliary load is clearly higher than a temperate ambient");

        var coldResult = coldController.CommitStep(new PowertrainExecution {
            StepIndex = coldStep,
            MotorDriveWorkJ = 1000f,
            MotorSpeedRadPerSec = 95f,
            AverageMotorTorqueNm = 100f,
        });
        var warmResult = warmController.CommitStep(new PowertrainExecution {
            StepIndex = warmStep,
            MotorDriveWorkJ = 1000f,
            MotorSpeedRadPerSec = 95f,
            AverageMotorTorqueNm = 100f,
        });
        Check(coldResult.AuxPowerKw > warmResult.AuxPowerKw + 1.5f,
            "cold step reports the higher auxiliary power in the ledger");
        CheckNear(coldResult.EnergyResidualKwh, 0f, 1e-6f,
            "cold heater load keeps the energy ledger closed");
        CheckNear(warmResult.EnergyResidualKwh, 0f, 1e-6f,
            "temperate step energy ledger stays closed");

        var coldRangeController = new ElectrifiedPowertrainController(definition);
        long coldRangeStep = AdvanceToReady(coldRangeController, Dt60, 1);
        var coldRange = DriveForRange(coldRangeController, coldRangeStep, 720, -10f, hvacOn: true);
        var warmRangeController = new ElectrifiedPowertrainController(definition);
        long warmRangeStep = AdvanceToReady(warmRangeController, Dt60, 1);
        var warmRange = DriveForRange(warmRangeController, warmRangeStep, 720, 25f, hvacOn: true);
        Check(coldRange.energyUsed > warmRange.energyUsed,
            "cold ambient consumes more energy over the same drive");
        Check(coldRange.rangeKm > 0f && warmRange.rangeKm > 0f &&
              coldRange.rangeKm < warmRange.rangeKm,
            "cold ambient reduces the range estimate");
        Check(coldRange.maxResidual <= 1e-6f && warmRange.maxResidual <= 1e-6f,
            "thermal loads keep every step's energy residual ~0");

        var normalController = new ElectrifiedPowertrainController(definition);
        long normalStep = AdvanceToReady(normalController, Dt60, 1);
        var normalRequest = BaseRequest(normalStep, Dt60);
        normalRequest.Throttle = 1f;
        normalRequest.ForwardSpeedMs = 8f;
        normalRequest.DrivenAxleAngularVelocityRadPerSec = 8f / 0.52f;
        var normalProposal = normalController.BeginStep(normalRequest);

        var hotController = new ElectrifiedPowertrainController(definition);
        long hotStep = AdvanceToReady(hotController, Dt60, 1);
        hotController.Battery.Reset(0.8f, 55f);
        var hotRequest = BaseRequest(hotStep, Dt60);
        hotRequest.Throttle = 1f;
        hotRequest.ForwardSpeedMs = 8f;
        hotRequest.DrivenAxleAngularVelocityRadPerSec = 8f / 0.52f;
        var hotProposal = hotController.BeginStep(hotRequest);
        Check(hotProposal.MaxDriveTorqueNm < normalProposal.MaxDriveTorqueNm * 0.7f,
            "hot pack derates the available drive torque");
        Check(hotProposal.AuxLoadKw > normalProposal.AuxLoadKw,
            "hot pack increases the cooling fan load");
        Check((hotProposal.DriveLimit & TorqueLimitReason.Hot) != 0,
            "hot pack derate is reported as Hot");
    }

    // ---------------------------------------------------------------------------------------
    // P3 depot charging state machine.
    // ---------------------------------------------------------------------------------------

    static void TestDepotCharging() {
        var batteryDefinition = ChargingBatteryDefinition();
        var chargingDefinition = TestChargingDefinition();
        chargingDefinition.PlugInSeconds = 0.5f;
        chargingDefinition.MaxChargePowerKw = 100f;

        var battery = new BatteryModel(batteryDefinition);
        battery.Reset(0.30f, 25f);
        var model = new ChargingModel(chargingDefinition, batteryDefinition);
        var depot = new DepotChargingController(model);
        var input = new DepotChargingInput {
            Parked = true,
            Stopped = true,
            ParkingBrakeEngaged = true,
            ChargingPlugInserted = true,
            ChargerPowerAvailable = true,
            HvReady = true,
            TargetSoc = 0.60f,
        };

        float dt = 1f / 30f;
        double time = 0;
        bool sawPluggingIn = false;
        int guard = 0;
        while (depot.State != DepotChargingState.Complete && guard++ < 200_000) {
            var result = depot.Step(dt, battery, input);
            time += dt;
            if (result.State == DepotChargingState.PluggingIn) {
                sawPluggingIn = true;
            }
        }

        Check(sawPluggingIn, "depot charging observes the plug-in session delay state");
        Check(depot.State == DepotChargingState.Complete, "depot charging reaches Complete at target SOC");
        CheckNear(battery.Soc, 0.60f, 5e-3f, "depot charging reaches the target SOC");
        CheckNear(battery.EnergyKwh, 0.60f * 50f, 0.3f, "depot charge amount matches the target");
        float expectedSeconds = (0.30f * 50f) / (100f * 0.97f) * 3600f;
        CheckNear((float)time, expectedSeconds, 5f, "depot charge time matches energy / power");
        Check(depot.DriveInhibited && depot.PlugConnected,
            "depot charging inhibits drive while the plug is inserted");

        var completeStep = depot.Step(dt, battery, input);
        Check(completeStep.State == DepotChargingState.Complete &&
              completeStep.AcceptedPowerKw == 0f,
            "Complete keeps the charger off even while the plug remains inserted");

        input.ChargingPlugInserted = false;
        var unplugResult = depot.Step(dt, battery, input);
        Check(unplugResult.State == DepotChargingState.Idle && !unplugResult.DriveInhibited,
            "unplugging after Complete returns to Idle and clears the drive inhibit");

        // Departure stops charging safely while the plug still inhibits drive.
        var departureBattery = new BatteryModel(batteryDefinition);
        var departureDepot = new DepotChargingController(
            new ChargingModel(chargingDefinition, batteryDefinition));
        var departureInput = input;
        departureInput.ChargingPlugInserted = true;
        departureInput.TargetSoc = 0.90f;
        for (int i = 0; i < 120; i++) {
            departureDepot.Step(dt, departureBattery, departureInput);
        }

        Check(departureDepot.State == DepotChargingState.Charging,
            "depot is charging before the departure request");
        departureInput.DepartureRequested = true;
        var departing = departureDepot.Step(dt, departureBattery, departureInput);
        Check(departing.State == DepotChargingState.Departing && !departing.Charging &&
              departing.AcceptedPowerKw == 0f,
            "departure request stops charge power safely");
        Check(departureDepot.DriveInhibited,
            "departure keeps the plug interlock until the plug is released");
        float departureEnergy = departureBattery.EnergyKwh;
        for (int i = 0; i < 30; i++) {
            departureDepot.Step(dt, departureBattery, departureInput);
        }

        CheckNear(departureBattery.EnergyKwh, departureEnergy, 1e-5f,
            "no energy is accepted while departing");
        departureInput.ChargingPlugInserted = false;
        Check(departureDepot.Step(dt, departureBattery, departureInput).State ==
              DepotChargingState.Idle, "unplug completes the departure to Idle");

        // Charger power loss stops charging safely.
        var lostBattery = new BatteryModel(batteryDefinition);
        var lostDepot = new DepotChargingController(new ChargingModel(chargingDefinition, batteryDefinition));
        var lostInput = input;
        lostInput.ChargingPlugInserted = true;
        for (int i = 0; i < 120; i++) {
            lostDepot.Step(dt, lostBattery, lostInput);
        }

        Check(lostDepot.State == DepotChargingState.Charging, "depot charging before supply loss");
        lostInput.ChargerPowerAvailable = false;
        var lostResult = lostDepot.Step(dt, lostBattery, lostInput);
        Check(lostResult.State == DepotChargingState.Idle && lostResult.AcceptedPowerKw == 0f,
            "charger supply loss stops charging safely");

        // Preconditions: not parked/stopped/brake-engaged never charges.
        var idleBattery = new BatteryModel(batteryDefinition);
        var idleDepot = new DepotChargingController(new ChargingModel(chargingDefinition, batteryDefinition));
        var idleInput = input;
        idleInput.ChargingPlugInserted = true;
        idleInput.Parked = false;
        var idleResult = idleDepot.Step(dt, idleBattery, idleInput);
        Check(idleResult.State == DepotChargingState.Idle && idleResult.AcceptedPowerKw == 0f,
            "depot charging requires parked + stopped + parking brake preconditions");
        Check(idleResult.DriveInhibited,
            "a plugged vehicle still inhibits drive even when charging is not possible");
    }

    // ---------------------------------------------------------------------------------------
    // Data-driven powertrain profile catalog: JSON bindings, validation and resolution.
    // ---------------------------------------------------------------------------------------

    static void TestPowertrainProfileCatalog() {
        const string ValidCatalog = """
        {
          // comments and trailing commas are allowed by the catalog parser
          "schema_version": 1,
          "profiles": [
            {
              "id": "bydbus1-bev",
              "kind": "battery_electric",
              "vehicle_path": "/vehicle\\driveable\\bydbus1.sii",
              "vehicle_unit": "vehicle.bydbus1",
              "vehicle_stem": "bydbus1",
              "display_name": "BYD Bus 1 (BEV)",
              "source_note": "config/vehicles.json",
              "motor": { "peak_torque_nm": 9999.0, "continuous_torque_nm": 1500.0 },
              "battery": { "usable_capacity_kwh": 123.0 },
              "battery_mass_kg": 2200.0,
              "motor_mass_kg": 380.0,
            },
            {
              "id": "bydbus2-hybrid",
              "kind": "parallel_hybrid",
              "vehicle_path": "vehicle/driveable/bydbus2.sii",
              "vehicle_stem": "bydbus2",
              "display_name": "BYD Bus 2 (Parallel Hybrid)",
              "battery": { "usable_capacity_kwh": 42.0 },
              "c0_capacity_nm": 1234.0,
              "engine_start_rpm": 510.0,
            },
          ],
        }
        """;

        Check(PowertrainProfileCatalog.TryParse(ValidCatalog, "vehicles.json",
                  out PowertrainProfileCatalog? catalog, out string parseError),
            $"valid BEV+hybrid catalog parses ({parseError})");
        if (catalog == null) {
            CheckInline(false, "catalog must not be null after a successful parse");
            return;
        }

        Check(catalog.SourceName == "vehicles.json" && catalog.Profiles.Count == 2,
            "catalog exposes its source name and both profiles");
        PowertrainProfileBinding bev = catalog.Profiles[0];
        PowertrainProfileBinding hybrid = catalog.Profiles[1];

        Check(bev.Id == "bydbus1-bev" && bev.Kind == PowertrainKind.BatteryElectric,
            "BEV profile id and binding kind parse");
        Check(bev.VehiclePath == "vehicle/driveable/bydbus1.sii",
            $"vehicle_path is normalized (actual='{bev.VehiclePath}')");
        Check(bev.VehicleUnit == "vehicle.bydbus1" && bev.VehicleStem == "bydbus1",
            "binding unit/stem parse");
        Check(bev.DisplayName == "BYD Bus 1 (BEV)", "display_name parses");
        Check(bev.SourceNote == "config/vehicles.json", "explicit source_note is kept");
        Check(bev.Hybrid == null && bev.Definition is ElectricPowertrainDefinition,
            "BEV profile uses a plain ElectricPowertrainDefinition");
        CheckNear(bev.Definition.Motor.PeakTorqueNm, 9999f, 1e-3f,
            "motor peak_torque_nm override deserializes into the definition");
        CheckNear(bev.Definition.Motor.ContinuousTorqueNm, 1500f, 1e-3f,
            "second motor field override deserializes");
        CheckNear(bev.Definition.Battery.UsableCapacityKwh, 123f, 1e-3f,
            "battery usable_capacity_kwh override deserializes");
        CheckNear(bev.Definition.BatteryMassKg, 2200f, 1e-3f, "battery_mass_kg parses");
        CheckNear(bev.Definition.MotorMassKg, 380f, 1e-3f, "motor_mass_kg parses");
        CheckNear(bev.Definition.Motor.PeakPowerKw, 250f, 1e-6f,
            "omitted motor field keeps its definition default (peak_power_kw)");
        CheckNear(bev.Definition.Motor.MaxSpeedRpm, 6000f, 1e-6f,
            "omitted motor field keeps its definition default (max_speed_rpm)");
        CheckNear(bev.Definition.Traction.CreepTorqueNm, 400f, 1e-6f,
            "omitted nested section keeps its definition default (traction.creep_torque_nm)");
        Check(bev.Definition.Kind == PowertrainKind.BatteryElectric,
            "definition kind is overridden from the binding kind");

        Check(hybrid.Kind == PowertrainKind.ParallelHybrid && hybrid.Hybrid != null,
            "hybrid profile uses a HybridDefinition");
        HybridDefinition hybridDefinition = hybrid.Hybrid!;
        CheckNear(hybridDefinition.C0CapacityNm, 1234f, 1e-3f,
            "hybrid c0_capacity_nm override deserializes");
        CheckNear(hybridDefinition.EngineStartRpm, 510f, 1e-3f,
            "hybrid engine_start_rpm override deserializes");
        CheckNear(hybridDefinition.EngineIdleRpm, 600f, 1e-6f,
            "omitted hybrid field keeps its definition default (engine_idle_rpm)");
        CheckNear(hybridDefinition.MinEngineRunSeconds, 60f, 1e-6f,
            "omitted hybrid field keeps its definition default (min_engine_run_seconds)");
        CheckNear(hybridDefinition.Battery.UsableCapacityKwh, 42f, 1e-3f,
            "hybrid base battery override deserializes through inheritance");
        CheckNear(hybridDefinition.Motor.PeakTorqueNm, 2400f, 1e-6f,
            "hybrid base motor keeps its definition default");
        Check(hybridDefinition.Kind == PowertrainKind.ParallelHybrid,
            "hybrid definition kind is set from the binding kind");
        Check(hybrid.SourceNote == "config: vehicles.json",
            $"empty source_note defaults to config: <sourceName> (actual='{hybrid.SourceNote}')");
        Check(hybrid.Definition.SourceNote == hybrid.SourceNote,
            "definition source note mirrors the effective binding note");

        Check(catalog.TryResolve("vehicle/driveable/bydbus2.sii", null, null,
                  out PowertrainProfileBinding? byPath, out string resolveError) &&
              byPath != null && byPath.Id == "bydbus2-hybrid",
            $"resolve by path ({resolveError})");
        Check(catalog.TryResolve(null, "VEHICLE.BYDBUS1", null, out var byUnit, out _) &&
              byUnit != null && byUnit.Id == "bydbus1-bev",
            "resolve by unit is case-insensitive");
        Check(catalog.TryResolve(null, null, "bydbus2", out var byStem, out _) &&
              byStem != null && byStem.Id == "bydbus2-hybrid",
            "resolve by stem");
        Check(catalog.TryResolve("\\vehicle\\driveable\\bydbus1.sii", null, null,
                  out var normalized, out _) &&
              normalized != null && normalized.Id == "bydbus1-bev",
            "resolve normalizes backslashes and the leading separator");
        Check(catalog.TryResolve("vehicle/driveable/bydbus2.sii", "vehicle.bydbus1", "bydbus1",
                  out var precedence, out _) &&
              precedence != null && precedence.Id == "bydbus2-hybrid",
            "path takes precedence over unit and stem");
        Check(catalog.TryResolve("vehicle/driveable/unknown.sii", "vehicle.bydbus1", null,
                  out var fallbackUnit, out _) &&
              fallbackUnit != null && fallbackUnit.Id == "bydbus1-bev",
            "unmatched path falls through to the unit key");
        Check(catalog.TryResolve("vehicle/driveable/diesel.sii", "vehicle.diesel", "diesel",
                  out var noMatch, out string noMatchError) &&
              noMatch == null && noMatchError.Length == 0,
            "unconfigured diesel vehicle resolves to null without error");
        Check(catalog.TryResolve("", "  ", null, out var emptyKeys, out _) && emptyKeys == null,
            "empty binding keys resolve to null");

        Check(!TryParseCatalog(CatalogJson("", ""), out _, out string missingSchema) &&
              missingSchema.Contains("schema_version"),
            $"missing schema_version is rejected ({missingSchema})");
        Check(!TryParseCatalog(CatalogJson(BevProfile("p1", "vehicle/p1.sii"),
                                           "\"schema_version\":2,"), out _, out string wrongSchema) &&
              wrongSchema.Contains("schema_version") && wrongSchema.Contains("2"),
            $"wrong schema_version is rejected ({wrongSchema})");
        Check(!TryParseCatalog("{}", out _, out string emptyRoot) &&
              emptyRoot.Contains("schema_version"),
            $"empty root object is rejected ({emptyRoot})");
        Check(!TryParseCatalog("{ \"schema_version\": 1, ", out _, out string malformed) &&
              malformed.Contains("invalid JSON"),
            $"malformed JSON is rejected ({malformed})");
        Check(!TryParseCatalog("", out _, out string blank) && blank.Contains("empty"),
            $"blank catalog JSON is rejected ({blank})");
        Check(!TryParseCatalog(CatalogJson(""), out _, out string noProfiles) &&
              noProfiles.Contains("no profiles"),
            $"empty profile list is rejected ({noProfiles})");

        Check(!TryParseCatalog(CatalogJson(BevProfile("dup", "vehicle/a.sii") + "," +
                                           BevProfile("dup", "vehicle/b.sii")),
                  out _, out string duplicateId) &&
              duplicateId.Contains("duplicate profile id") && duplicateId.Contains("dup"),
            $"duplicate profile id is rejected ({duplicateId})");
        Check(!TryParseCatalog(CatalogJson(BevProfile("a", "vehicle/x.sii") + "," +
                                           BevProfile("b", "VEHICLE/X.SII")),
                  out _, out string duplicateBinding) &&
              duplicateBinding.Contains("vehicle_path") && duplicateBinding.Contains("a") &&
              duplicateBinding.Contains("b"),
            $"duplicate binding key is rejected case-insensitively ({duplicateBinding})");

        Check(!TryParseCatalog(CatalogJson(
                  "{\"id\":\"diesel-1\",\"kind\":\"diesel\",\"vehicle_path\":\"vehicle/d.sii\"}"),
                  out _, out string dieselKind) &&
              dieselKind.Contains("diesel-1") && dieselKind.Contains("diesel"),
            $"diesel kind is rejected ({dieselKind})");
        Check(!TryParseCatalog(CatalogJson(
                  "{\"id\":\"steam-1\",\"kind\":\"steam\",\"vehicle_path\":\"vehicle/s.sii\"}"),
                  out _, out string unknownKind) &&
              unknownKind.Contains("steam-1") && unknownKind.Contains("steam"),
            $"unknown kind is rejected ({unknownKind})");
        Check(!TryParseCatalog(CatalogJson(
                  "{\"kind\":\"battery_electric\",\"vehicle_path\":\"vehicle/n.sii\"}"),
                  out _, out string missingId) && missingId.Contains("non-empty id"),
            $"missing profile id is rejected ({missingId})");
        Check(!TryParseCatalog(CatalogJson(
                  "{\"id\":\"no-binding\",\"kind\":\"battery_electric\"}"),
                  out _, out string noBinding) &&
              noBinding.Contains("no-binding") && noBinding.Contains("binding key"),
            $"profile without any binding key is rejected ({noBinding})");

        CheckInvalidProfile(
            BevProfile("bad-motor", "vehicle/m.sii", "\"motor\":{\"peak_torque_nm\":0}"),
            "bad-motor", "peak_torque_nm", "zero motor peak torque");
        CheckInvalidProfile(
            BevProfile("bad-battery", "vehicle/b.sii", "\"battery\":{\"usable_capacity_kwh\":0}"),
            "bad-battery", "usable_capacity_kwh", "zero battery capacity");
        CheckInvalidProfile(
            BevProfile("bad-soc-window", "vehicle/s.sii",
                       "\"battery\":{\"min_operating_soc\":0.9,\"max_operating_soc\":0.5}"),
            "bad-soc-window", "operating_soc", "inverted SOC operating window");
        CheckInvalidProfile(
            BevProfile("bad-initial-soc", "vehicle/i.sii",
                       "\"battery\":{\"initial_soc\":0.99,\"max_operating_soc\":0.98}"),
            "bad-initial-soc", "initial_soc", "initial SOC outside the operating window");
        CheckInvalidProfile(
            BevProfile("bad-efficiency", "vehicle/e.sii",
                       "\"battery\":{\"charge_efficiency\":1.2}"),
            "bad-efficiency", "charge_efficiency", "efficiency outside (0,1]");
        CheckInvalidProfile(
            BevProfile("bad-drivetrain", "vehicle/d.sii",
                       "\"drivetrain\":{\"reduction_ratio\":0}"),
            "bad-drivetrain", "reduction_ratio", "zero reduction ratio");
        CheckInvalidProfile(
            BevProfile("bad-mass", "vehicle/mass.sii", "\"battery_mass_kg\":-1"),
            "bad-mass", "battery_mass_kg", "negative mass");
        CheckInvalidProfile(
            HybridProfile("bad-c0", "vehicle/hy.sii", "\"c0_capacity_nm\":0"),
            "bad-c0", "c0_capacity_nm", "zero hybrid C0 capacity");
        CheckInvalidProfile(
            HybridProfile("bad-hybrid-start", "vehicle/h2.sii", "\"engine_start_rpm\":0"),
            "bad-hybrid-start", "engine_start_rpm", "zero hybrid start rpm");
        CheckInvalidProfile(
            HybridProfile("bad-hybrid-thresholds", "vehicle/h3.sii",
                          "\"soc_force_start_below\":0.60,\"soc_start_engine_below\":0.55"),
            "bad-hybrid-thresholds", "soc_force_start_below", "inverted hybrid SOC thresholds");

        bool threw = false;
        string thrownMessage = "";
        try {
            PowertrainProfileCatalog.Parse("{ \"schema_version\": 1, ", "vehicles.json");
        } catch (InvalidOperationException exception) {
            threw = true;
            thrownMessage = exception.Message;
        }

        Check(threw && thrownMessage.Contains("invalid JSON"),
            "Parse throws InvalidOperationException with the parse error");

        // Defensive ambiguity handling in TryResolve: normal parsing rejects duplicate keys, so build
        // an ambiguous catalog only through the private constructor to exercise the guard.
        if (TryParseCatalog(CatalogJson(BevProfile("left", "vehicle/l.sii",
                                                   "\"vehicle_stem\":\"amb\"")),
                            out PowertrainProfileCatalog? left, out _) &&
            TryParseCatalog(CatalogJson(BevProfile("right", "vehicle/r.sii",
                                                   "\"vehicle_stem\":\"amb\"")),
                            out PowertrainProfileCatalog? right, out _) &&
            left != null && right != null) {
            ConstructorInfo? constructor = typeof(PowertrainProfileCatalog).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
                types: new[] { typeof(string), typeof(IReadOnlyList<PowertrainProfileBinding>) },
                modifiers: null);
            Check(constructor != null, "catalog private constructor available for ambiguity test");
            if (constructor != null) {
                var merged = new List<PowertrainProfileBinding>(left.Profiles) { right.Profiles[0] };
                var mergedCatalog = (PowertrainProfileCatalog?)constructor.Invoke(
                    new object[] { "merged", merged });
                Check(mergedCatalog != null &&
                      !mergedCatalog.TryResolve(null, null, "amb", out _, out string ambiguityError) &&
                      ambiguityError.Contains("ambiguous vehicle_stem") &&
                      ambiguityError.Contains("left") && ambiguityError.Contains("right"),
                    "multiple matches at the winning precedence are rejected as ambiguous");
            }
        } else {
            CheckInline(false, "single-profile catalogs needed for the ambiguity test failed to parse");
        }
    }

    // ---------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------

    static ElectricPowertrainDefinition TestDefinition() {
        var definition = new ElectricPowertrainDefinition();
        definition.Battery.UsableCapacityKwh = 100f;
        definition.Battery.InitialSoc = 0.8f;
        definition.Battery.ThermalCapacityKjPerKelvin = 1_000_000f;
        definition.HighVoltage.PrechargeSeconds = 0.1f;
        definition.HighVoltage.ReadySeconds = 0.1f;
        definition.HighVoltage.PlugEngageSeconds = 0.1f;
        definition.HighVoltage.PlugReleaseSeconds = 0.1f;
        definition.Charging.PlugInSeconds = 0.1f;
        return definition;
    }

    static PowertrainStepRequest BaseRequest(long stepIndex, float dt) => new() {
        StepIndex = stepIndex,
        Dt = dt,
        Selector = DriveSelector.Drive,
        PowerOnRequested = true,
        Grounded = true,
        MechanicalPathEngaged = true,
        CompressorPowerAvailable = true,
        ReservoirPressureBar = 8.2f,
        AmbientTempC = 25f,
    };

    static string CatalogJson(string profilesJson, string schemaField = "\"schema_version\":1,") =>
        "{" + schemaField + "\"profiles\":[" + profilesJson + "]}";

    static string BevProfile(string id, string path, string extraFields = "") {
        string json = "{\"id\":\"" + id + "\",\"kind\":\"battery_electric\"" +
                      ",\"vehicle_path\":\"" + path + "\"";
        if (extraFields.Length > 0) {
            json += "," + extraFields;
        }

        return json + "}";
    }

    static string HybridProfile(string id, string path, string extraFields = "") {
        string json = "{\"id\":\"" + id + "\",\"kind\":\"parallel_hybrid\"" +
                      ",\"vehicle_path\":\"" + path + "\"";
        if (extraFields.Length > 0) {
            json += "," + extraFields;
        }

        return json + "}";
    }

    static bool TryParseCatalog(string json, out PowertrainProfileCatalog? catalog, out string error) =>
        PowertrainProfileCatalog.TryParse(json, "vehicles.json", out catalog, out error);

    static void CheckInvalidProfile(string profileJson, string expectedId, string expectedField,
                                    string label) {
        bool parsed = TryParseCatalog(CatalogJson(profileJson), out _, out string error);
        Check(!parsed && error.Contains(expectedId, StringComparison.Ordinal) &&
              error.Contains(expectedField, StringComparison.Ordinal),
            $"{label} is rejected with the profile id and field ({error})");
    }

    static HybridDefinition HybridTestDefinition() {
        var definition = new HybridDefinition {
            MinEngineRunSeconds = 60f,
            MinEngineOffSeconds = 10f,
        };
        definition.Battery.UsableCapacityKwh = 100f;
        definition.Battery.InitialSoc = 0.6f;
        definition.Battery.ThermalCapacityKjPerKelvin = 1_000_000f;
        definition.HighVoltage.PrechargeSeconds = 0.1f;
        definition.HighVoltage.ReadySeconds = 0.1f;
        definition.HighVoltage.PlugEngageSeconds = 0.1f;
        definition.HighVoltage.PlugReleaseSeconds = 0.1f;
        definition.Charging.PlugInSeconds = 0.1f;
        definition.Accessories.CompressorRequiresHv = false;
        return definition;
    }

    static PowertrainStepRequest ManualHybridRequest(long stepIndex, float dt, float driveTorqueNm,
                                                     float regenTorqueNm, float speedMs,
                                                     float axleRadPerSec) => new() {
        StepIndex = stepIndex,
        Dt = dt,
        Selector = DriveSelector.Drive,
        ManualTorqueControl = true,
        ManualDriveTorqueNm = driveTorqueNm,
        ManualRegenTorqueNm = regenTorqueNm,
        Throttle = 0.3f,
        PowerOnRequested = true,
        Grounded = true,
        MechanicalPathEngaged = true,
        CompressorPowerAvailable = true,
        ReservoirPressureBar = 8.2f,
        AmbientTempC = 25f,
        ForwardSpeedMs = speedMs,
        DrivenAxleAngularVelocityRadPerSec = axleRadPerSec,
    };

    static HybridInput HybridStep(float dt, float soc, float throttle = 0f, float brake = 0f,
                                  float speedMs = 0f) => new() {
        dt = dt,
        Soc = soc,
        Throttle = throttle,
        BrakePedal = brake,
        ForwardSpeedMs = speedMs,
        DrivenAxleAngularVelocityRadPerSec = speedMs / 0.52f,
        Grounded = true,
        MechanicalGear = 3,
        ReservoirPressureBar = 8.2f,
        AuxLoadKw = 2f,
        HvacOn = false,
    };

    static BatteryDefinition ChargingBatteryDefinition() => new() {
        UsableCapacityKwh = 50f,
        InitialSoc = 0.50f,
        MinOperatingSoc = 0.05f,
        MaxOperatingSoc = 0.98f,
        MaxDischargePowerKw = 300f,
        MaxChargePowerKw = 250f,
        DischargeEfficiency = 0.97f,
        ChargeEfficiency = 0.97f,
        ThermalCapacityKjPerKelvin = 10_000_000f,
        CoolingKwPerKelvin = 0f,
    };

    static ChargingDefinition TestChargingDefinition() => new() {
        MaxChargePowerKw = 200f,
        PlugInSeconds = 0.1f,
        PlateauSoc = 0.80f,
        CutoffSoc = 0.98f,
        TaperExponent = 1.6f,
    };

    static float RunChargingAtRate(float dt, double seconds, BatteryDefinition batteryDefinition,
                                   ChargingDefinition chargingDefinition, out float acceptedKwh,
                                   out float maxUnfulfilledKwh) {
        var battery = new BatteryModel(batteryDefinition);
        battery.Reset(0.40f, 25f);
        var model = new ChargingModel(chargingDefinition, batteryDefinition);
        model.StepSession(1f, true, true, false);
        double elapsed = 0.0;
        acceptedKwh = 0f;
        maxUnfulfilledKwh = 0f;
        int guard = 0;
        while (elapsed < seconds - 1e-9 && guard++ < 1_000_000) {
            float step = (float)Math.Min(dt, seconds - elapsed);
            var applied = model.ApplyToBattery(battery, step);
            acceptedKwh += applied.AcceptedEnergyKwh;
            maxUnfulfilledKwh = MathF.Max(maxUnfulfilledKwh, applied.UnfulfilledEnergyKwh);
            elapsed += step;
        }

        return battery.EnergyKwh;
    }

    static float RunMixedCharging(double seconds, BatteryDefinition batteryDefinition,
                                  ChargingDefinition chargingDefinition, out float acceptedKwh,
                                  out float maxUnfulfilledKwh) {
        var battery = new BatteryModel(batteryDefinition);
        battery.Reset(0.40f, 25f);
        var model = new ChargingModel(chargingDefinition, batteryDefinition);
        model.StepSession(1f, true, true, false);
        float[] pattern = { 1f / 30f, 1f / 60f, 1f / 120f, 1f / 120f, 1f / 60f, 1f / 30f };
        double elapsed = 0.0;
        acceptedKwh = 0f;
        maxUnfulfilledKwh = 0f;
        int index = 0;
        int guard = 0;
        while (elapsed < seconds - 1e-9 && guard++ < 1_000_000) {
            float step = (float)Math.Min(pattern[index++ % pattern.Length], seconds - elapsed);
            var applied = model.ApplyToBattery(battery, step);
            acceptedKwh += applied.AcceptedEnergyKwh;
            maxUnfulfilledKwh = MathF.Max(maxUnfulfilledKwh, applied.UnfulfilledEnergyKwh);
            elapsed += step;
        }

        return battery.EnergyKwh;
    }

    static void DriveStep(ElectrifiedPowertrainController controller, ref long stepIndex,
                          float speedMs, float driveWorkJ) {
        stepIndex++;
        var request = BaseRequest(stepIndex, Dt60);
        request.Throttle = 0.5f;
        request.ForwardSpeedMs = speedMs;
        request.DrivenAxleAngularVelocityRadPerSec = speedMs / 0.52f;
        var proposal = controller.BeginStep(request);
        controller.CommitStep(new PowertrainExecution {
            StepIndex = stepIndex,
            MotorDriveWorkJ = driveWorkJ,
            MotorSpeedRadPerSec = speedMs / 0.52f * 6.2f,
            AverageMotorTorqueNm = MathF.Max(0f, proposal.MotorTorqueNm),
        });
    }

    static (float energyUsed, float maxResidual, float rangeKm) DriveForRange(
        ElectrifiedPowertrainController controller, long stepIndex, int steps, float ambientC,
        bool hvacOn) {
        float startEnergy = controller.EnergyKwh;
        float maxResidual = 0f;
        for (int i = 0; i < steps; i++) {
            stepIndex++;
            var request = BaseRequest(stepIndex, Dt60);
            request.AmbientTempC = ambientC;
            request.HvacOn = hvacOn;
            request.Throttle = 0.5f;
            request.ForwardSpeedMs = 10f;
            request.DrivenAxleAngularVelocityRadPerSec = 10f / 0.52f;
            var proposal = controller.BeginStep(request);
            var result = controller.CommitStep(new PowertrainExecution {
                StepIndex = stepIndex,
                MotorDriveWorkJ = 2000f,
                MotorSpeedRadPerSec = 10f / 0.52f * 6.2f,
                AverageMotorTorqueNm = MathF.Max(0f, proposal.MotorTorqueNm),
            });
            maxResidual = MathF.Max(maxResidual, MathF.Abs(result.EnergyResidualKwh));
        }

        return (startEnergy - controller.EnergyKwh, maxResidual, controller.RangeKmEstimate);
    }

    static long AdvanceToReady(ElectrifiedPowertrainController controller, float dt, long stepIndex) {
        var request = BaseRequest(stepIndex, dt);
        for (int i = 0; i < 10_000; i++) {
            request.StepIndex = stepIndex;
            controller.BeginStep(request);
            if (controller.Hv.State == HighVoltageState.Ready) {
                return stepIndex + 1;
            }

            stepIndex++;
        }

        return stepIndex + 1;
    }

    static bool IsReadyAfter(float dt, int steps) {
        var controller = new ElectrifiedPowertrainController(new ElectricPowertrainDefinition());
        var request = new PowertrainStepRequest {
            StepIndex = 1,
            Dt = dt,
            PowerOnRequested = true,
            AmbientTempC = 25f,
            MechanicalPathEngaged = true,
            Grounded = true,
        };
        for (int i = 0; i < steps; i++) {
            request.StepIndex = i + 1;
            controller.BeginStep(request);
        }

        return controller.Hv.State == HighVoltageState.Ready;
    }

    static void CheckInline(bool condition, string message) {
        if (condition) {
            _checks++;
        } else {
            _checks++;
            _failures++;
            Console.WriteLine($"PowertrainCoreTests CHECK FAILED: {message}");
        }
    }

    static void Check(bool condition, string message) => CheckInline(condition, message);

    static void CheckNear(float actual, float expected, float tolerance, string message) {
        bool ok = MathF.Abs(actual - expected) <= tolerance;
        CheckInline(ok, $"{message} (actual={actual:G9}, expected={expected:G9}, tol={tolerance:G3})");
    }
}
