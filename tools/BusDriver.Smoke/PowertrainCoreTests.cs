using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Smoke;

/// <summary>
/// Headless P0 acceptance tests for the engine-independent electrified powertrain core
/// (<c>src/core/vehicle/powertrain/</c>). Covers docs/electrified-powertrain-impl.md §6.1 items 1-5:
/// rate-independent energy settlement, multi-source ledger closure, SOC/temperature bounds with
/// unfulfilled reporting, motor boundary/efficiency/standstill/regen-direction behaviour, and the
/// dt-driven HV/charging/interlock state machine plus duplicate-commit rejection.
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
