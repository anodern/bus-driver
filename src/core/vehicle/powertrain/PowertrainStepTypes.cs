using System.Collections.Generic;

namespace BusDriver.Core.Vehicle.Powertrain;

// Per-step data contracts (docs/electrified-powertrain-impl.md §3.3).
//
// Sign conventions:
//   Battery terminal power: positive = discharge from the DC bus.
//   Motor torque: proposal field positive = drive, and carries the direction sign (negative in
//   reverse). Regen proposal is a non-negative magnitude; the execution layer applies it against
//   the actual wheel rotation so that T × ω ≤ 0 always holds.
//   Mechanical work in the execution feedback is positive in both the "drive" and "regen"
//   buckets; the bucket itself defines the direction.

/// <summary>Everything the controller needs for one simulation step.</summary>
public struct PowertrainStepRequest {
    /// <summary>Monotonic simulation step index. Repeated indices are idempotent.</summary>
    public long StepIndex;

    /// <summary>Step duration in seconds. <c>&lt;= 0</c> is a paused step: no timer/energy advance.</summary>
    public float Dt;

    /// <summary>Drive pedal, [0,1].</summary>
    public float Throttle;

    /// <summary>Brake pedal, [0,1].</summary>
    public float BrakePedal;

    /// <summary>Driver-commanded direction.</summary>
    public DriveSelector Selector;

    /// <summary>Parking brake engaged (disables creep; does not by itself forbid drive).</summary>
    public bool ParkingBrakeEngaged;

    /// <summary>Any door not closed (drive interlock).</summary>
    public bool DoorOpen;

    /// <summary>Charging plug physically inserted (drive interlock, enables Charging state).</summary>
    public bool ChargingPlugInserted;

    /// <summary>Power-on demand (key on / HV enable).</summary>
    public bool PowerOnRequested;

    /// <summary>Power-off demand.</summary>
    public bool PowerOffRequested;

    /// <summary>Whole-vehicle ground contact, one physics step delayed (comes from the previous step).</summary>
    public bool Grounded;

    /// <summary>Vehicle forward speed, m/s (positive forward).</summary>
    public float ForwardSpeedMs;

    /// <summary>Mean driven-axle angular velocity, rad/s (positive forward).</summary>
    public float DrivenAxleAngularVelocityRadPerSec;

    /// <summary>ABS is active on a driven axle this step (forbids regen there).</summary>
    public bool AbsActive;

    /// <summary>Mechanical shift in progress (AMT; forbids torque through the path).</summary>
    public bool ShiftInProgress;

    /// <summary>Mechanical path engaged (BEV: gear engaged; hybrid: Kgear/C0 path).</summary>
    public bool MechanicalPathEngaged;

    /// <summary>Ambient temperature, °C.</summary>
    public float AmbientTempC;

    /// <summary>Reservoir pressure feedback for the air compressor hysteresis, bar.</summary>
    public float ReservoirPressureBar;

    /// <summary>Caller's view of compressor power availability (BEV: HV READY).</summary>
    public bool CompressorPowerAvailable;

    /// <summary>HVAC request.</summary>
    public bool HvacOn;

    /// <summary>Explicit pause flag; equivalent to <c>Dt &lt;= 0</c>.</summary>
    public bool Paused;

    /// <summary>
    /// P2 hybrid adapter path: when true, <c>BeginStep</c> uses the manual torque requests below
    /// instead of the BEV pedal/creep/regen shaping. HV/thermal/interlock/boundary gating still applies.
    /// </summary>
    public bool ManualTorqueControl;

    /// <summary>Manual drive torque magnitude at the motor shaft, N·m (&gt;= 0; sign from Selector).</summary>
    public float ManualDriveTorqueNm;

    /// <summary>Manual regen torque magnitude at the motor shaft, N·m (&gt;= 0).</summary>
    public float ManualRegenTorqueNm;
}

/// <summary>BeginStep output: actuator proposals plus the authority snapshot they were derived from.</summary>
public sealed class PowertrainProposal {
    /// <summary>Step index this proposal belongs to.</summary>
    public long StepIndex;

    /// <summary>Proposed drive torque at the motor shaft, N·m; positive drive, signed for reverse.</summary>
    public float MotorTorqueNm;

    /// <summary>Proposed regen torque magnitude at the motor shaft, N·m; always &gt;= 0.</summary>
    public float RegenTorqueNm;

    /// <summary>Raw (pre torque-response, post limit) drive target at the motor shaft, N·m.</summary>
    public float TargetMotorTorqueNm;

    /// <summary>Currently achievable drive torque boundary, N·m (temperature/SOC/speed included).</summary>
    public float MaxDriveTorqueNm;

    /// <summary>Currently achievable regen torque boundary, N·m (temperature/SOC/speed/ABS included).</summary>
    public float MaxRegenTorqueNm;

    /// <summary>Motor shaft speed, rpm.</summary>
    public float MotorRpm;

    /// <summary>Motor shaft angular velocity, rad/s (positive forward).</summary>
    public float MotorAngularVelocityRadPerSec;

    /// <summary>Battery SOC inside the usable window, [0,1].</summary>
    public float BatterySoc;

    /// <summary>Battery energy inside the usable window, kWh.</summary>
    public float BatteryEnergyKwh;

    /// <summary>Battery pack temperature, °C.</summary>
    public float BatteryTempC;

    /// <summary>Motor/inverter temperature, °C.</summary>
    public float MotorTempC;

    /// <summary>Auxiliary load excluding the compressor, kW.</summary>
    public float AuxLoadKw;

    /// <summary>Air compressor electric load, kW.</summary>
    public float CompressorKw;

    /// <summary>Whether the air compressor is running.</summary>
    public bool CompressorRunning;

    /// <summary>Whether traction torque may currently be produced.</summary>
    public bool DrivePermitted;

    /// <summary>HV READY.</summary>
    public bool Ready;

    /// <summary>High-voltage state after this step's state-machine advance.</summary>
    public HighVoltageState HvState;

    /// <summary>Reasons the drive boundary is reduced.</summary>
    public TorqueLimitReason DriveLimit;

    /// <summary>Reasons the regen boundary is reduced.</summary>
    public RegenLimitReason RegenLimit;

    /// <summary>Charger power available this step at the DC bus, kW (&gt;= 0).</summary>
    public float ChargerPowerKw;

    /// <summary>Electrical drive state of this step (average model; <c>Available=false</c> for generic).</summary>
    public ElectricDriveState Drive;
}

/// <summary>Per-wheel executed energy/force feedback, produced by the wheel solver (P1 adapter).</summary>
public struct WheelExecutionFeedback {
    /// <summary>Wheel index in the vehicle.</summary>
    public int WheelIndex;

    /// <summary>True when this wheel is on a driven axle.</summary>
    public bool Driven;

    /// <summary>Mean wheel angular velocity this step, rad/s.</summary>
    public float WheelAngularVelocityRadPerSec;

    /// <summary>Mechanical work at the motor shaft in the drive direction, J (positive).</summary>
    public float MotorDriveWorkJ;

    /// <summary>Mechanical work at the motor shaft in the regen direction, J (positive = absorbed).</summary>
    public float MotorRegenWorkJ;

    /// <summary>Friction brake work, J (positive).</summary>
    public float FrictionBrakeWorkJ;

    /// <summary>Parking brake work, J (positive).</summary>
    public float ParkingBrakeWorkJ;

    /// <summary>Rolling resistance work, J (positive).</summary>
    public float RollingResistanceWorkJ;

    /// <summary>Unattributed residual work (wheel speed correction / slip), J (audit only).</summary>
    public float ResidualJ;

    /// <summary>Realized regen torque magnitude at the wheel, N·m.</summary>
    public float RealizedRegenTorqueNm;

    /// <summary>Realized drive torque at the wheel, N·m (signed by the wheel solver).</summary>
    public float RealizedDriveTorqueNm;
}

/// <summary>Step-execution feedback consumed by <see cref="ElectrifiedPowertrainController.CommitStep"/>.</summary>
public sealed class PowertrainExecution {
    /// <summary>Step index; must match the step begun by <c>BeginStep</c> and be strictly increasing.</summary>
    public long StepIndex;

    /// <summary>Whole vehicle airborne this step (all regen and drive work must be zero).</summary>
    public bool Airborne;

    /// <summary>Per-wheel feedback (diagnostics; energy settlement uses the motor-shaft totals).</summary>
    public List<WheelExecutionFeedback> Wheels = new();

    /// <summary>Total actual drive work over all driven wheels at the motor shaft, J (positive).</summary>
    public float MotorDriveWorkJ;

    /// <summary>Total actual regen work over all driven wheels at the motor shaft, J (positive = absorbed).</summary>
    public float MotorRegenWorkJ;

    /// <summary>
    /// P2 hybrid: motor shaft mechanical work absorbed by the generator function this step, J
    /// (positive = absorbed). Converted to DC with the regen efficiency and fed to the bus.
    /// </summary>
    public float MotorGeneratorWorkJ;

    /// <summary>
    /// P2 hybrid: motor shaft mechanical work delivered to crank the engine through C0 this step, J
    /// (positive = delivered). Settled as a DC draw through the drive efficiency.
    /// </summary>
    public float MotorCrankWorkJ;

    /// <summary>Step-mean motor angular velocity, rad/s (used for standstill loss and audit).</summary>
    public float MotorSpeedRadPerSec;

    /// <summary>Step-mean actual motor shaft torque, N·m (positive drive, negative regen).</summary>
    public float AverageMotorTorqueNm;
}

/// <summary>Authoritative end-of-step snapshot produced by <see cref="ElectrifiedPowertrainController.CommitStep"/>.</summary>
public sealed class PowertrainStepResult {
    /// <summary>Step index this result belongs to.</summary>
    public long StepIndex;

    /// <summary>False for duplicate/stale/mismatched commits; no energy was settled in that case.</summary>
    public bool Accepted;

    /// <summary>High-voltage state at the end of the step.</summary>
    public HighVoltageState HvState;

    /// <summary>HV READY at the end of the step.</summary>
    public bool Ready;

    /// <summary>Whether traction torque was permitted this step.</summary>
    public bool DrivePermitted;

    /// <summary>Battery SOC inside the usable window, [0,1].</summary>
    public float BatterySoc;

    /// <summary>Battery energy inside the usable window, kWh.</summary>
    public float BatteryEnergyKwh;

    /// <summary>Battery pack temperature, °C.</summary>
    public float BatteryTempC;

    /// <summary>Motor/inverter temperature, °C.</summary>
    public float MotorTempC;

    /// <summary>Motor shaft speed, rpm.</summary>
    public float MotorRpm;

    /// <summary>Actual motor shaft torque, N·m (positive drive, negative regen).</summary>
    public float MotorTorqueNm;

    /// <summary>
    /// Motor shaft mechanical power, kW; positive = net delivering work to loads (wheels, engine
    /// crank) and negative = net absorbing (regen, generator).
    /// </summary>
    public float MotorMechanicalPowerKw;

    /// <summary>
    /// Motor + inverter DC power, kW; positive = drawn from the DC bus, negative = feeding the bus
    /// (generator/regen greater than the bus load). Includes idle electronics and standstill loss.
    /// </summary>
    public float MotorDcPowerKw;

    /// <summary>Auxiliary load excluding compressor, kW.</summary>
    public float AuxPowerKw;

    /// <summary>Air compressor load, kW.</summary>
    public float CompressorPowerKw;

    /// <summary>Charger DC power accepted this step, kW (&gt;= 0).</summary>
    public float ChargerPowerKw;

    /// <summary>Generator DC power fed into the bus this step, kW (&gt;= 0; 0 for the BEV facade).</summary>
    public float GeneratorPowerKw;

    /// <summary>Engine-crank DC power drawn through the motor drive this step, kW (&gt;= 0).</summary>
    public float CrankPowerKw;

    /// <summary>Battery terminal power, kW; positive = discharge.</summary>
    public float TerminalPowerKw;

    /// <summary>Battery stored-power flow, kW; positive = discharge.</summary>
    public float BatteryStorePowerKw;

    /// <summary>Drive torque requested by the proposal but not realized, N·m.</summary>
    public float UnfulfilledDriveTorqueNm;

    /// <summary>Regen torque requested by the proposal but not realized, N·m.</summary>
    public float UnfulfilledRegenTorqueNm;

    /// <summary>Terminal energy demand that the battery/charger could not settle, kWh.</summary>
    public float UnfulfilledEnergyKwh;

    /// <summary>Actual regen braking work, kWh (motor shaft).</summary>
    public float RegenBrakeWorkKwh;

    /// <summary>Actual drive work, kWh (motor shaft).</summary>
    public float DriveWorkKwh;

    /// <summary>Actual generator work absorbed at the motor shaft, kWh (positive).</summary>
    public float GeneratorWorkKwh;

    /// <summary>Actual engine-crank work delivered at the motor shaft, kWh (positive).</summary>
    public float CrankWorkKwh;

    /// <summary>All energy consumed by conversion/accessory/battery losses this step, kWh.</summary>
    public float LossKwh;

    /// <summary>
    /// Ledger audit: battery depletion minus mechanical work minus all losses plus charger input, kWh.
    /// Zero (within float noise) whenever no boundary clamping occurred; equals the uncovered
    /// energy when the battery or charger clipped a request.
    /// </summary>
    public float EnergyResidualKwh;

    /// <summary>Drive limit reasons reported by the proposal.</summary>
    public TorqueLimitReason DriveLimit;

    /// <summary>Regen limit reasons reported by the proposal.</summary>
    public RegenLimitReason RegenLimit;

    /// <summary>Recent-consumption range estimate, km (0 = unavailable, e.g. insufficient distance).</summary>
    public float RangeKmEstimate;

    /// <summary>Distance travelled this step, m (non-negative).</summary>
    public float DistanceTravelledM;

    /// <summary>Electrical drive state of this step (average model; <c>Available=false</c> for generic).</summary>
    public ElectricDriveState Drive;
}
