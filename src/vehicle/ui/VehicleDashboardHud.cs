using Godot;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Vehicle;

/// <summary>
/// Modern dashboard overlay for a <see cref="VehicleController"/>: speedometer, tachometer with red
/// zone, gear, air-brake pressure bars, retarder stage, ABS/ASR/ESP/parking/low-air warning lamps and
/// the body-system status (doors, wipers, headlights, indicators).
///
/// <para><b>Usage.</b> Create it in a scene and point it at a vehicle:</para>
/// <code>
/// var dash = new VehicleDashboardHud { Name = "Dashboard", Target = vehicle };
/// AddChild(dash);
/// </code>
/// If <see cref="Target"/> is left unset the HUD acquires the first <see cref="VehicleController"/>
/// it can find in its own scene (parent/siblings), which mirrors how the old debug HUD is wired.
///
/// <para><b>Headless safety.</b> The gauges are drawn with plain <see cref="Control"/> primitives in
/// <see cref="_Draw"/> and the text uses built-in <see cref="Label"/> nodes — no font or texture
/// resources are loaded, so running the driving scenes with <c>--headless</c> (dynamics tests, smoke
/// runs) cannot fail on UI assets. The panel is centered at the bottom of the viewport and scales
/// down on narrow windows.</para>
/// </summary>
public partial class VehicleDashboardHud : CanvasLayer {
    /// <summary>Vehicle whose state is displayed.</summary>
    public VehicleController? Target;

    /// <summary>Latest snapshot; also readable by tests/code.</summary>
    public VehicleDashboardData Data { get; } = new();

    /// <summary>When false the warning-lamp row is hidden (used by cutscenes/cinematics).</summary>
    public bool ShowWarnings = true;

    /// <summary>When false the clutch/brake/throttle input module docked left of the panel is hidden.</summary>
    public bool ShowPedals = true;

    /// <summary>
    /// When true this instance is only a data feed: it skips the 880x270 panel and publishes
    /// <see cref="Data"/> from <see cref="Refresh"/>. Used by the corner gauge cluster so both HUDs
    /// share the exact same vehicle snapshot code.
    /// </summary>
    public bool DataOnly;

    private const int WarningCount = 12;
    private const float TargetRetrySeconds = 1f;

    /// <summary>Dim colour of a pedal percentage readout while the pedal is released.</summary>
    private static readonly Color PedalIdleLabelColor = new(0.55f, 0.62f, 0.7f);

    private Control _root = null!;
    private Control _panel = null!;
    private VehicleDashboardCanvas _canvas = null!;
    private VehiclePedalPanel _pedalPanel = null!;
    private Label _pedalClutchValue = null!;
    private Label _pedalBrakeValue = null!;
    private Label _pedalThrottleValue = null!;
    private Label _vehicleName = null!;
    private Label _statusDoors = null!;
    private Label _statusEnv = null!;
    private Label _speedValue = null!;
    private Label _speedUnit = null!;
    private Label _rpmValue = null!;
    private Label _rpmUnit = null!;
    private Label _gearCaption = null!;
    private Label _gearValue = null!;
    private Label _airCaption = null!;
    private Label _airValue = null!;
    private Label _brakeCaption = null!;
    private Label _brakeValue = null!;
    private Label _retCaption = null!;
    private Label _retValue = null!;
    private readonly Label[] _warnings = new Label[WarningCount];

    // Compact electrified-powertrain strip (bottom row of the panel; created but hidden on diesel).
    private Label _evSocValue = null!;
    private Label _evRangeValue = null!;
    private Label _evTemps = null!;
    private Label _evLimit = null!;
    private Label _evDrive = null!;
    private Label _evRegen = null!;
    private Label _evAux = null!;
    private Label _evCharger = null!;
    private Label _evMode = null!;
    private Label _evEngine = null!;
    private Control _evStrip = null!;

    private bool _built;
    private float _targetRetryTimer;
    private float _panelScale = 1f;

    public override void _Ready() {
        if (DataOnly) {
            Layer = -100;
            if (!TargetAlive()) {
                TryAcquireTarget();
            }
            Refresh();
            return;
        }

        // Draw above the 3D world and above the default debug HUD (layer 1).
        Layer = 10;
        BuildUi();
        _built = true;

        if (!TargetAlive()) {
            TryAcquireTarget();
        }

        Refresh();
        UpdateVisuals();
    }

    public override void _Process(double delta) {
        if (DataOnly) {
            if (!TargetAlive()) {
                Target = null;
                _targetRetryTimer -= (float)delta;
                if (_targetRetryTimer <= 0f) {
                    _targetRetryTimer = TargetRetrySeconds;
                    TryAcquireTarget();
                }
            }
            Refresh();
            return;
        }

        if (!_built) {
            return;
        }

        if (!TargetAlive()) {
            Target = null;
            _targetRetryTimer -= (float)delta;
            if (_targetRetryTimer <= 0f) {
                _targetRetryTimer = TargetRetrySeconds;
                TryAcquireTarget();
            }
        }

        Refresh();
        UpdateVisuals();
        UpdatePanelScale();
        _canvas.QueueRedraw();
        _pedalPanel?.QueueRedraw();
    }

    /// <summary>
    /// Pulls a fresh snapshot from <see cref="Target"/> into <see cref="Data"/> and returns it.
    /// Public so tests/scenes can sample the dashboard without relying on <see cref="_Process"/>.
    /// </summary>
    public VehicleDashboardData Refresh() {
        VehicleController? target = Target;
        if (target == null || !GodotObject.IsInstanceValid(target)) {
            Target = null;
            FillEmpty();
            return Data;
        }

        VehicleController vehicle = target;
        VehiclePreset? preset = vehicle.Preset;

        Data.VehicleName = preset?.DisplayName ?? vehicle.Name;

        // ---- Drivetrain ----
        Data.SpeedKmh = Safe(vehicle.SpeedKmh);
        Data.Reversing = Safe(vehicle.ForwardSpeed) < -0.2f;
        Data.SpeedGaugeMaxKmh = 120f;

        Powertrain? powertrain = vehicle.Powertrain;
        Data.EngineRpm = Safe(powertrain?.EngineRpm ?? 0f);
        EnginePreset? engine = preset?.Engine;
        Data.EngineMaxRpm = Mathf.Max(engine?.MaxRpm ?? 2200f, 100f);
        Data.EngineIdleRpm = Mathf.Clamp(engine?.IdleRpm ?? 600f, 0f, Data.EngineMaxRpm - 100f);
        Data.EngineRedlineRpm = Mathf.Lerp(Data.EngineIdleRpm, Data.EngineMaxRpm, 0.82f);

        int gear = powertrain?.Gear ?? 0;
        Data.Gear = gear;
        Data.GearLabel = GearText(gear);
        Data.Clutch = Safe(powertrain?.ClutchEngagement ?? 0f);
        Data.Throttle = Mathf.Clamp(Safe(vehicle.Input.Throttle), 0f, 1f);
        Data.Brake = Mathf.Clamp(Safe(vehicle.Input.Brake), 0f, 1f);
        // Raw clutch-pedal travel for the PEDALS module; Data.Clutch above stays the engagement.
        Data.ClutchPedal = Mathf.Clamp(Safe(vehicle.Input.Clutch), 0f, 1f);
        Data.Steer = Mathf.Clamp(Safe(vehicle.Input.Steer), -1f, 1f);
        Data.Handbrake = vehicle.Input.Handbrake > 0.5f;

        // ---- Brake system / air system ----
        DriverAidState aids = vehicle.Aids;
        BrakeSystemPreset? brakes = preset?.BrakeSystem;
        Data.AirNominalBar = Mathf.Max(brakes?.NominalPressureBar ?? 8f, 0.1f);
        Data.AirMaxServiceBar = Mathf.Max(brakes?.MaxServicePressureBar ?? 7.5f, 0.1f);
        Data.AirWarningBar = brakes?.MinimumWarningPressureBar ?? 4.5f;

        Data.BrakePressureBar = Safe(aids.BrakePressureBar);
        Data.ReservoirPressureBar = Safe(aids.ReservoirPressureBar);
        Data.LowPressureWarning = aids.LowPressureWarning;
        Data.ParkingBrake = aids.ParkingBrakeEngaged || Data.Handbrake;

        // ---- Auxiliary brakes ----
        Data.RetarderLevel = Mathf.Max(aids.RetarderLevel, 0);
        Data.RetarderLevelCount = Mathf.Max(aids.RetarderLevelCount, 1);
        Data.RetarderActive = aids.RetarderActive;
        Data.EngineBrakeActive = aids.EngineBrakeActive;

        // ---- Driving aids ----
        Data.AbsActive = aids.AbsActive;
        Data.AbsActivity = Safe(aids.AbsActivity);
        Data.AbsWheelCount = aids.AbsWheelCount;
        Data.TractionControlActive = aids.TractionControlActive;
        Data.TractionCutFraction = Safe(aids.TractionCutFraction);
        Data.StabilityControlActive = aids.StabilityControlActive;

        // ---- Doors ----
        VehicleDoorSystem? doors = vehicle.Doors;
        if (doors != null) {
            Data.Doors = doors.State;
            Data.DoorStatus = doors.StatusLine;
            Data.DoorOpenFraction = Mathf.Clamp(Safe(doors.OpenFraction), 0f, 1f);
            Data.DoorCanOpen = doors.CanOpen;
            Data.DoorCanDriveAway = doors.CanDriveAway;
            Data.DoorInterlockHint = doors.LastDeniedReason;
        }

        // ---- Wipers ----
        WiperSystem? wipers = vehicle.Wipers;
        if (wipers != null) {
            Data.Wipers = wipers.Mode;
            Data.WiperStatus = wipers.StatusLine;
            Data.WipersActive = wipers.IsWiping;
            Data.WiperSpeedFactor = Safe(wipers.SpeedFactor);
        }

        // ---- Lights / indicators ----
        VehicleLightSystem? lights = vehicle.Lights;
        if (lights != null) {
            Data.Headlights = lights.Mode;
            Data.HeadlightStatus = lights.StatusLine;
            Data.IndicatorLeft = lights.IndicatorLeft;
            Data.IndicatorRight = lights.IndicatorRight;
            Data.Hazard = lights.Hazard;
            Data.BrakeLightOn = lights.BrakeLightOn;
            Data.IndicatorPhase = Mathf.Clamp(Safe(lights.IndicatorPhase), 0f, 1f);
            Data.IndicatorBlinkOn = lights.BlinkOn;
            Data.ReverseLightsOn = lights.ReverseLightsOn;
        }

        // ---- Electrified powertrain (BEV / parallel hybrid) ----
        // Read-only: the authoritative end-of-step adapter state. Diesel stays on the original
        // values above and only gets the neutral defaults here.
        FillElectrified(vehicle, powertrain, gear);

        // ---- Physical transmission (AT/AMT/DCT/CVT/single-speed) ----
        // Published only by an adapter that owns a model result; absent on the legacy diesel path.
        FillTransmission(vehicle);

        return Data;
    }

    /// <summary>
    /// Read-only physical-transmission block. Data exists only after the vehicle publishes a step-end
    /// snapshot through <see cref="TransmissionDisplay"/>; the legacy diesel path publishes nothing, so
    /// its dashboard keeps the exact original behaviour. The normal HUD only consumes D/N/R + actual
    /// gear (CVT shows "D CVT"); target gear/phases/slip stay in the development HUD.
    /// </summary>
    private void FillTransmission(VehicleController vehicle) {
        ClearTransmissionFields();
        if (!TransmissionDisplay.TryGet(vehicle, out TransmissionDisplayState state)) {
            return;
        }

        Data.TransmissionAvailable = true;
        Data.TransmissionKindId = state.KindId;
        Data.TransmissionDefinitionId = state.DefinitionId;
        Data.TransmissionEngagedGear = state.EngagedGear;
        Data.TransmissionTargetGear = state.TargetGear;
        Data.TransmissionPreselectedGear = state.PreselectedGear;
        Data.TransmissionPhase = state.Phase.ToString();
        Data.TransmissionInputRpm = Safe(state.InputShaftRpm);
        Data.TransmissionSlipRpm = Safe(state.SlipRpm);
        Data.TransmissionTemperatureC = Safe(state.TemperatureC);
        Data.TransmissionInterruption = state.TorqueInterruptionActive;
        Data.TransmissionEnergyResidualJ = Safe((float)state.EnergyResidualJ);
        Data.TransmissionIsCvt = state.IsCvt;
        Data.TransmissionCvtRatio = Safe(state.CvtRatio);

        // The physical mechanism is authoritative for the gear slot: D/N/R + actual gear.
        Data.GearLabel = state.GearLabel();
        Data.Gear = state.DriverDirection == 0 || state.EngagedGear == 0
            ? 0
            : state.DriverDirection * Math.Abs(state.EngagedGear);
    }

    /// <summary>Resets the physical-transmission block to its unavailable (legacy) representation.</summary>
    private void ClearTransmissionFields() {
        Data.TransmissionAvailable = false;
        Data.TransmissionKindId = "";
        Data.TransmissionDefinitionId = "";
        Data.TransmissionEngagedGear = 0;
        Data.TransmissionTargetGear = 0;
        Data.TransmissionPreselectedGear = 0;
        Data.TransmissionPhase = "";
        Data.TransmissionInputRpm = 0f;
        Data.TransmissionSlipRpm = 0f;
        Data.TransmissionTemperatureC = 0f;
        Data.TransmissionInterruption = false;
        Data.TransmissionEnergyResidualJ = 0f;
        Data.TransmissionIsCvt = false;
        Data.TransmissionCvtRatio = 0f;
    }

    /// <summary>
    /// Fills the electrified-powertrain block from <see cref="VehicleController.Electric"/> or
    /// <see cref="VehicleController.Hybrid"/>. The step snapshot is used for the values that belong to
    /// one committed physics step (powers/limits/range); the live properties cover the state that can
    /// change in <c>BeginStep</c> (HV state, temperatures, SOC, engine run state). Diesel keeps
    /// everything neutral.
    /// </summary>
    private void FillElectrified(VehicleController vehicle, Powertrain? powertrain, int dieselGear) {
        // Start from neutral: Refresh() runs every frame on a Data object that survives a target
        // change, so stale EV values must never leak onto a diesel vehicle (or vice versa).
        ClearElectrifiedFields();

        ElectricPowertrain? electric = vehicle.Electric;

        if (electric != null) {
            Data.Electrified = true;
            Data.PowertrainKind = PowertrainKind.BatteryElectric;
            Data.MechanicalGear = 0;
            Data.EngineRunState = EngineRunState.Off;
            Data.MotorMaxRpm = Safe(electric.Definition?.Motor?.MaxSpeedRpm ?? 0f);

            // A BEV has no diesel gearbox: display the actual D/N/R selector (mirrored on the
            // controller) instead of the "N" the missing Powertrain would otherwise report.
            ApplySelectorGear(vehicle.Selector);

            Data.HighVoltageState = electric.HvState;
            Data.Ready = electric.Ready;
            Data.Charging = electric.Charging;
            Data.ChargePlugInserted = electric.ChargePlugInserted;
            Data.Soc = Mathf.Clamp(Safe(electric.Soc), 0f, 1f);
            Data.BatteryEnergyKwh = Safe(electric.EnergyKwh);
            Data.BatteryTempC = Safe(electric.BatteryTempC);
            Data.MotorTempC = Safe(electric.MotorTempC);
            Data.MotorRpm = Safe(electric.MotorRpm);
            Data.MotorTorqueNm = Safe(electric.MotorTorqueNm);
            Data.DrivePowerKw = Safe(electric.DrivePowerKw);
            Data.RegenPowerKw = Safe(electric.RegenPowerKw);
            Data.AuxPowerKw = Safe(electric.AuxPowerKw);
            Data.ChargerPowerKw = Safe(electric.ChargerPowerKw);
            Data.AvailableDrivePowerKw = Safe(electric.AvailableDrivePowerKw);
            Data.DriveLimitReason = electric.DriveLimit;
            Data.RegenLimitReason = electric.RegenLimit;
            Data.UnfulfilledDriveTorqueNm = Safe(electric.UnfulfilledDriveTorqueNm);
            Data.RangeKmEstimate = Safe(electric.RangeKmEstimate);
            Data.DistanceTravelledM = Safe(electric.DistanceTravelledM);
            Data.RegenBrakeActive = electric.BrakeLampActive;
            Data.RegenBrakeTorqueNm = Safe(electric.RegenBrakeTorqueNm);

            ApplyStepSnapshot(electric.Snapshot);
            return;
        }

        HybridPowertrain? hybrid = vehicle.Hybrid;
        if (hybrid != null) {
            Data.Electrified = true;
            Data.PowertrainKind = PowertrainKind.ParallelHybrid;
            Data.MotorMaxRpm = Safe(hybrid.Definition?.Motor?.MaxSpeedRpm ?? 0f);

            // Gear display: D/N/R selector for the driver, mechanical AMT gear kept separately
            // (the hybrid layout shows both, just like a real parallel-hybrid bus).
            ApplySelectorGear(hybrid.Selector);
            Data.MechanicalGear = hybrid.MechanicalGear;

            // Hybrid-specific engine / C0 / generator live state.
            Data.HybridMode = hybrid.Mode;
            Data.EngineRunState = hybrid.EngineState;
            Data.EngineRpm = Safe(hybrid.EngineRpm);
            Data.EngineTorqueNm = Safe(hybrid.EngineTorqueNm);
            Data.EnginePowerKw = Safe(hybrid.EnginePowerKw);
            Data.C0Engaged = hybrid.C0Engaged;
            Data.C0Slip = Safe(hybrid.C0Slip);
            Data.GeneratorPowerKw = Safe(hybrid.GeneratorPowerKw);
            Data.CrankPowerKw = Safe(hybrid.CrankPowerKw);
            Data.Clutch = hybrid.C0Engaged ? 1f : 0f;

            // Shared electric live state (same contract names as the BEV adapter).
            Data.HighVoltageState = hybrid.HvState;
            Data.Ready = hybrid.Ready;
            Data.Charging = hybrid.Charging;
            Data.ChargePlugInserted = hybrid.ChargePlugInserted;
            Data.Soc = Mathf.Clamp(Safe(hybrid.Soc), 0f, 1f);
            Data.BatteryEnergyKwh = Safe(hybrid.EnergyKwh);
            Data.BatteryTempC = Safe(hybrid.BatteryTempC);
            Data.MotorTempC = Safe(hybrid.MotorTempC);
            Data.MotorRpm = Safe(hybrid.MotorRpm);
            Data.MotorTorqueNm = Safe(hybrid.MotorTorqueNm);
            Data.DrivePowerKw = Safe(hybrid.DrivePowerKw);
            Data.RegenPowerKw = Safe(hybrid.RegenPowerKw);
            Data.AuxPowerKw = Safe(hybrid.AuxPowerKw);
            Data.ChargerPowerKw = Safe(hybrid.ChargerPowerKw);
            Data.AvailableDrivePowerKw = Safe(hybrid.AvailableDrivePowerKw);
            Data.DriveLimitReason = hybrid.DriveLimit;
            Data.RegenLimitReason = hybrid.RegenLimit;
            Data.UnfulfilledDriveTorqueNm = Safe(hybrid.UnfulfilledDriveTorqueNm);
            Data.RangeKmEstimate = Safe(hybrid.RangeKmEstimate);
            Data.DistanceTravelledM = Safe(hybrid.DistanceTravelledM);
            Data.RegenBrakeActive = hybrid.BrakeLampActive;
            Data.RegenBrakeTorqueNm = Safe(hybrid.RegenBrakeTorqueNm);

            ApplyStepSnapshot(hybrid.Snapshot);
            return;
        }

        // Diesel / trailer: exactly the original behaviour; only neutral EV values are published.
        Data.MechanicalGear = dieselGear;
        // Publish the real engine state instead of claiming "running": a manual bus can stall when the
        // driver stops in gear without the clutch, and the dashboard has to show that.
        Data.EngineRunState = powertrain != null ? powertrain.EngineState : EngineRunState.Off;
    }

    /// <summary>
    /// Maps the D/N/R selector onto the dashboard gear slot. Used by the BEV and hybrid adapters:
    /// neither has the legacy diesel gearbox that <c>Powertrain.Gear</c> reports.
    /// </summary>
    private void ApplySelectorGear(DriveSelector selector) {
        Data.Gear = selector switch {
            DriveSelector.Drive => 1,
            DriveSelector.Reverse => -1,
            _ => 0,
        };
        Data.GearLabel = selector switch {
            DriveSelector.Drive => "D",
            DriveSelector.Reverse => "R",
            _ => "N",
        };
    }

    /// <summary>
    /// Applies one committed physics step (never a proposal). The signed motor mechanical power is
    /// split into the drive (positive) and regen (magnitude) readouts, so the sign convention is
    /// taken from the adapter's energy ledger rather than re-derived from the torque.
    /// </summary>
    private void ApplyStepSnapshot(PowertrainStepResult? step) {
        if (step == null) {
            return;
        }

        Data.BatteryEnergyKwh = Safe(step.BatteryEnergyKwh);
        Data.MotorTorqueNm = Safe(step.MotorTorqueNm);
        float motorMechanicalKw = Safe(step.MotorMechanicalPowerKw);
        Data.DrivePowerKw = Mathf.Max(motorMechanicalKw, 0f);
        Data.RegenPowerKw = Mathf.Max(-motorMechanicalKw, 0f);
        Data.DriveLimitReason = step.DriveLimit;
        Data.RegenLimitReason = step.RegenLimit;
        Data.UnfulfilledDriveTorqueNm = Safe(step.UnfulfilledDriveTorqueNm);
        Data.RangeKmEstimate = Safe(step.RangeKmEstimate);
        Data.DistanceTravelledM = Safe(step.DistanceTravelledM);
    }

    /// <summary>Resets every electrified-powertrain field to its neutral (diesel / no vehicle) value.</summary>
    private void ClearElectrifiedFields() {
        Data.PowertrainKind = PowertrainKind.Diesel;
        Data.HighVoltageState = HighVoltageState.Off;
        Data.Electrified = false;
        Data.Ready = false;
        Data.Charging = false;
        Data.ChargePlugInserted = false;
        Data.Soc = 0f;
        Data.BatteryEnergyKwh = 0f;
        Data.BatteryTempC = 0f;
        Data.MotorTempC = 0f;
        Data.MotorRpm = 0f;
        Data.MotorMaxRpm = 0f;
        Data.MotorTorqueNm = 0f;
        Data.DrivePowerKw = 0f;
        Data.RegenPowerKw = 0f;
        Data.AuxPowerKw = 0f;
        Data.ChargerPowerKw = 0f;
        Data.AvailableDrivePowerKw = 0f;
        Data.DriveLimitReason = TorqueLimitReason.None;
        Data.RegenLimitReason = RegenLimitReason.None;
        Data.UnfulfilledDriveTorqueNm = 0f;
        Data.RangeKmEstimate = 0f;
        Data.DistanceTravelledM = 0f;
        Data.HybridMode = HybridMode.Ready;
        Data.EngineRunState = EngineRunState.Off;
        Data.MechanicalGear = 0;
        Data.RegenBrakeActive = false;
        Data.RegenBrakeTorqueNm = 0f;
        Data.EngineTorqueNm = 0f;
        Data.EnginePowerKw = 0f;
        Data.C0Engaged = false;
        Data.C0Slip = 0f;
        Data.GeneratorPowerKw = 0f;
        Data.CrankPowerKw = 0f;
    }

    private static string GearText(int gear) => gear switch {
        < 0 => "R",
        0 => "N",
        _ => gear.ToString(),
    };

    /// <summary>Clears the snapshot (no vehicle).</summary>
    private void FillEmpty() {
        Data.VehicleName = "";
        Data.SpeedKmh = 0f;
        Data.Reversing = false;
        Data.EngineRpm = 0f;
        Data.Gear = 0;
        Data.GearLabel = "N";
        Data.Clutch = 0f;
        Data.Throttle = 0f;
        Data.Brake = 0f;
        Data.ClutchPedal = 0f;
        Data.Steer = 0f;
        Data.Handbrake = false;
        Data.BrakePressureBar = 0f;
        Data.ReservoirPressureBar = 0f;
        Data.LowPressureWarning = false;
        Data.ParkingBrake = false;
        Data.RetarderLevel = 0;
        Data.RetarderActive = false;
        Data.EngineBrakeActive = false;
        Data.AbsActive = false;
        Data.AbsActivity = 0f;
        Data.AbsWheelCount = 0;
        Data.TractionControlActive = false;
        Data.TractionCutFraction = 0f;
        Data.StabilityControlActive = false;
        Data.Doors = DoorState.Closed;
        Data.DoorStatus = "Closed";
        Data.DoorOpenFraction = 0f;
        Data.DoorCanOpen = false;
        Data.DoorCanDriveAway = true;
        Data.DoorInterlockHint = "";
        Data.Wipers = WiperMode.Off;
        Data.WiperStatus = "Off";
        Data.WipersActive = false;
        Data.WiperSpeedFactor = 0f;
        Data.Headlights = HeadlightMode.Off;
        Data.HeadlightStatus = "Off";
        Data.IndicatorLeft = false;
        Data.IndicatorRight = false;
        Data.Hazard = false;
        Data.BrakeLightOn = false;
        Data.IndicatorPhase = 0f;
        Data.IndicatorBlinkOn = false;
        Data.ReverseLightsOn = false;
        ClearElectrifiedFields();
        ClearTransmissionFields();
    }

    // ---- target resolution --------------------------------------------------------------------

    private bool TargetAlive() => Target != null && GodotObject.IsInstanceValid(Target);

    /// <summary>
    /// Finds the vehicle when none was assigned: a direct vehicle parent, then the nearest
    /// <see cref="VehicleController"/> in the sibling subtree, then the whole scene.
    /// </summary>
    private void TryAcquireTarget() {
        if (TargetAlive()) {
            return;
        }

        Target = null;
        Node? parent = GetParent();
        if (parent is VehicleController direct) {
            Target = direct;
            return;
        }

        if (parent != null) {
            VehicleController? found = FindVehicle(parent, 0);
            if (found != null) {
                Target = found;
                return;
            }
        }

        Node? root = GetTree()?.Root;
        if (root != null) {
            Target = FindVehicle(root, 0);
        }
    }

    private static VehicleController? FindVehicle(Node node, int depth) {
        if (depth > 8) {
            return null;
        }

        foreach (Node child in node.GetChildren()) {
            if (child is VehicleController vehicle) {
                return vehicle;
            }

            VehicleController? nested = FindVehicle(child, depth + 1);
            if (nested != null) {
                return nested;
            }
        }

        return null;
    }

    // ---- UI construction ----------------------------------------------------------------------

    private void BuildUi() {
        _root = new Control {
            Name = "DashboardRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _root.AnchorRight = 1f;
        _root.AnchorBottom = 1f;
        _root.OffsetRight = 0f;
        _root.OffsetBottom = 0f;
        AddChild(_root);

        _panel = new Control {
            Name = "Panel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _panel.AnchorLeft = 0.5f;
        _panel.AnchorRight = 0.5f;
        _panel.AnchorTop = 1f;
        _panel.AnchorBottom = 1f;
        _panel.OffsetLeft = -DashboardLayout.PanelWidth * 0.5f;
        _panel.OffsetRight = DashboardLayout.PanelWidth * 0.5f;
        _panel.OffsetTop = -DashboardLayout.PanelHeight - DashboardLayout.BottomMargin;
        _panel.OffsetBottom = -DashboardLayout.BottomMargin;
        _root.AddChild(_panel);

        _canvas = new VehicleDashboardCanvas {
            Name = "Gauges",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Data = Data,
        };
        _canvas.AnchorRight = 1f;
        _canvas.AnchorBottom = 1f;
        _canvas.OffsetRight = 0f;
        _canvas.OffsetBottom = 0f;
        _panel.AddChild(_canvas);

        var nameColor = new Color(0.72f, 0.8f, 0.92f);
        var dimColor = new Color(0.58f, 0.64f, 0.74f);
        var valueColor = new Color(0.95f, 0.97f, 1f);
        var rpmColor = new Color(1f, 0.68f, 0.3f);
        var accent = new Color(0.45f, 0.85f, 1f);

        _vehicleName = MakeLabel(_panel, new Vector2(22f, 6f), new Vector2(320f, 18f),
            "", 14, nameColor);
        _statusDoors = MakeLabel(_panel, new Vector2(22f, 26f), new Vector2(280f, 16f),
            "", 11, dimColor);
        _statusEnv = MakeLabel(_panel, new Vector2(DashboardLayout.PanelWidth - 302f, 26f),
            new Vector2(280f, 16f), "", 11, dimColor, HorizontalAlignment.Right);

        // Gear block in the middle column.
        _gearCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 60f, 20f),
            new Vector2(120f, 14f), "GEAR", 10, dimColor, HorizontalAlignment.Center);
        _gearValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 60f, 34f),
            new Vector2(120f, 52f), "N", 44, valueColor, HorizontalAlignment.Center);

        // Speed / RPM digital readouts (inside the gauges).
        _speedValue = MakeLabel(_panel, new Vector2(90f, 174f), new Vector2(120f, 34f),
            "0", 30, valueColor, HorizontalAlignment.Center);
        _speedUnit = MakeLabel(_panel, new Vector2(90f, 208f), new Vector2(120f, 16f),
            "km/h", 11, dimColor, HorizontalAlignment.Center);
        _rpmValue = MakeLabel(_panel, new Vector2(DashboardLayout.PanelWidth - 210f, 174f),
            new Vector2(120f, 34f), "0", 26, rpmColor, HorizontalAlignment.Center);
        _rpmUnit = MakeLabel(_panel, new Vector2(DashboardLayout.PanelWidth - 210f, 208f),
            new Vector2(120f, 16f), "rpm", 11, dimColor, HorizontalAlignment.Center);

        // Warning lamps: 6 x 2 grid under the gear (the last four are the electrified-powertrain
        // lamps and stay dark on a diesel vehicle).
        string[] warningTexts = {
            "ABS", "ASR", "ESP", "PARK", "LOW AIR", "DOORS",
            "RETARD", "ENG BRK", "READY", "CHARGE", "DERATE", "REGEN",
        };
        for (int i = 0; i < WarningCount; i++) {
            int column = i % DashboardLayout.WarningColumns;
            int row = i / DashboardLayout.WarningColumns;
            var label = MakeLabel(_panel,
                new Vector2(DashboardLayout.WarningX + column * DashboardLayout.WarningStep,
                    DashboardLayout.WarningTopY + row * DashboardLayout.WarningRowStep),
                new Vector2(DashboardLayout.WarningWidth, 18f),
                warningTexts[i], 9, WarningColor(i), HorizontalAlignment.Center);
            label.Visible = false;
            _warnings[i] = label;
        }

        // Air-brake pressure bars + retarder stage.
        _airCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 138f, 158f), new Vector2(36f, 18f),
            "AIR", 10, dimColor);
        _airValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX + 72f, 158f), new Vector2(76f, 18f),
            "--", 10, accent, HorizontalAlignment.Right);
        _brakeCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 138f, 182f), new Vector2(36f, 18f),
            "BRK", 10, dimColor);
        _brakeValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX + 72f, 182f), new Vector2(76f, 18f),
            "--", 10, accent, HorizontalAlignment.Right);
        _retCaption = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX - 138f, 206f), new Vector2(36f, 18f),
            "RET", 10, dimColor);
        _retValue = MakeLabel(_panel, new Vector2(DashboardLayout.CenterX + 72f, 206f), new Vector2(76f, 18f),
            "0/3", 10, accent, HorizontalAlignment.Right);

        // Electrified-powertrain strip (bottom row of the panel). It is created for every vehicle but
        // stays hidden unless an EV/hybrid adapter is present, so the diesel dashboard is unchanged.
        _evStrip = new Control {
            Name = "ElectrifiedStrip",
            Position = new Vector2(0f, DashboardLayout.EvStripTop),
            Size = new Vector2(DashboardLayout.PanelWidth, DashboardLayout.EvStripHeight),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        _panel.AddChild(_evStrip);

        var evGreen = new Color(0.45f, 0.95f, 0.6f);
        var evCyan = new Color(0.4f, 0.85f, 1f);
        var evAmber = new Color(1f, 0.75f, 0.3f);
        var evDim = new Color(0.56f, 0.62f, 0.7f);
        _evSocValue = MakeLabel(_evStrip, new Vector2(180f, 0f), new Vector2(170f, 16f), "", 10, evGreen);
        _evRangeValue = MakeLabel(_evStrip, new Vector2(360f, 0f), new Vector2(110f, 16f), "", 10, evCyan);
        _evTemps = MakeLabel(_evStrip, new Vector2(480f, 0f), new Vector2(200f, 16f), "", 9, evDim);
        _evLimit = MakeLabel(_evStrip, new Vector2(690f, 0f), new Vector2(168f, 16f), "", 9, evAmber,
            HorizontalAlignment.Right);
        _evDrive = MakeLabel(_evStrip, new Vector2(22f, 20f), new Vector2(150f, 16f), "", 10, evGreen);
        _evRegen = MakeLabel(_evStrip, new Vector2(180f, 20f), new Vector2(150f, 16f), "", 10, evCyan);
        _evAux = MakeLabel(_evStrip, new Vector2(340f, 20f), new Vector2(110f, 16f), "", 9, evDim);
        _evCharger = MakeLabel(_evStrip, new Vector2(455f, 20f), new Vector2(110f, 16f), "", 9, evCyan);
        _evMode = MakeLabel(_evStrip, new Vector2(575f, 20f), new Vector2(283f, 16f), "", 9, valueColor);
        // Hybrid-only third line: engine / C0 / generator / crank detail (hidden on BEV + diesel).
        _evEngine = MakeLabel(_evStrip, new Vector2(22f, 31f), new Vector2(836f, 13f), "", 8,
            new Color(1f, 0.8f, 0.45f));
        _evEngine.Visible = false;

        // Pedal input module ("PEDALS"): docked to the left of the panel, bottom-aligned and a child
        // of the panel so it scales with it. Drawing the three bars is the canvas' job; the captions
        // and live percentages are ordinary Labels. Existing dashboard layout is untouched.
        _pedalPanel = new VehiclePedalPanel {
            Name = "PedalPanel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Position = DashboardLayout.PedalPanelPosition,
            Size = new Vector2(DashboardLayout.PedalPanelWidth, DashboardLayout.PedalPanelHeight),
            Data = Data,
        };
        _panel.AddChild(_pedalPanel);

        MakeLabel(_pedalPanel, new Vector2(0f, 8f), new Vector2(DashboardLayout.PedalPanelWidth, 14f),
            "PEDALS", 9, dimColor, HorizontalAlignment.Center);

        Color[] pedalColors = {
            VehiclePedalPanel.ClutchColor, VehiclePedalPanel.BrakeColor, VehiclePedalPanel.ThrottleColor,
        };
        string[] pedalCaptions = { "CLT", "BRK", "THR" };
        string[] pedalValueNames = { "ClutchValue", "BrakeValue", "ThrottleValue" };
        var pedalValues = new Label[3];
        for (int i = 0; i < pedalValues.Length; i++) {
            float barX = DashboardLayout.PedalBarLeft
                         + i * (DashboardLayout.PedalBarWidth + DashboardLayout.PedalBarGap);
            Color pedalColor = pedalColors[i];
            MakeLabel(_pedalPanel, new Vector2(barX, DashboardLayout.PedalCaptionY),
                new Vector2(DashboardLayout.PedalBarWidth, 12f), pedalCaptions[i], 8,
                new Color(pedalColor.R, pedalColor.G, pedalColor.B, 0.8f), HorizontalAlignment.Center);
            pedalValues[i] = MakeLabel(_pedalPanel,
                new Vector2(barX + DashboardLayout.PedalBarWidth * 0.5f - 20f,
                    DashboardLayout.PedalValueY),
                new Vector2(40f, 14f), "0%", 9, PedalIdleLabelColor, HorizontalAlignment.Center);
            pedalValues[i].Name = pedalValueNames[i];
        }
        _pedalClutchValue = pedalValues[0];
        _pedalBrakeValue = pedalValues[1];
        _pedalThrottleValue = pedalValues[2];
    }

    private static Label MakeLabel(
        Control parent,
        Vector2 position,
        Vector2 size,
        string text,
        int fontSize,
        Color color,
        HorizontalAlignment alignment = HorizontalAlignment.Left) {
        var label = new Label {
            Text = text,
            Position = position,
            Size = size,
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        label.AddThemeConstantOverride("outline_size", Mathf.Max(2, fontSize / 6));
        parent.AddChild(label);
        return label;
    }

    private static Color WarningColor(int index) => index switch {
        0 or 1 or 2 => new Color(1f, 0.75f, 0.2f),  // ABS / ASR / ESP
        3 or 4 => new Color(1f, 0.35f, 0.3f),       // PARK / LOW AIR
        5 => new Color(1f, 0.55f, 0.25f),           // DOORS
        6 or 7 => new Color(0.4f, 0.9f, 0.95f),     // RETARD / ENG BRK
        8 => new Color(0.4f, 1f, 0.55f),            // READY
        9 => new Color(0.45f, 0.8f, 1f),            // CHARGE
        10 => new Color(1f, 0.6f, 0.2f),            // DERATE
        _ => new Color(0.5f, 1f, 0.8f),             // REGEN
    };

    private void UpdatePanelScale() {
        Vector2 viewportSize = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280f, 720f);
        float scale = viewportSize.X <= 1f ? 1f : Mathf.Clamp(viewportSize.X / 1280f, 0.72f, 1.15f);
        // The pedal module hangs in the left margin, so the scaled panel plus that module must still
        // fit the viewport. The panel itself stays centred (unchanged); only the scale is capped, so
        // the module never leaves the screen (needs viewport width >= 2 * (604 * 0.55 + margin)).
        float halfWidth = DashboardLayout.PanelWidth * 0.5f;
        if (ShowPedals) {
            halfWidth += DashboardLayout.PedalPanelWidth + DashboardLayout.PedalPanelGap;
        }
        if (viewportSize.X > 1f && halfWidth > 1f) {
            float fit = (viewportSize.X * 0.5f - DashboardLayout.ViewportMargin) / halfWidth;
            scale = Mathf.Min(scale, Mathf.Max(fit, 0.55f));
        }
        if (Mathf.IsEqualApprox(scale, _panelScale)) {
            return;
        }

        _panelScale = scale;
        _panel.PivotOffset = new Vector2(DashboardLayout.PanelWidth * 0.5f, DashboardLayout.PanelHeight);
        _panel.Scale = new Vector2(scale, scale);
    }

    // ---- per-frame visual update --------------------------------------------------------------

    private void UpdateVisuals() {
        bool alive = TargetAlive();

        SetText(_vehicleName, alive ? Data.VehicleName : "NO VEHICLE");

        // Body-system status line.
        string doorState = Data.DoorStatus.ToUpperInvariant();
        SetText(_statusDoors, $"DOORS: {doorState}");
        _statusDoors.AddThemeColorOverride("font_color", Data.DoorsClosed
            ? new Color(0.55f, 0.78f, 0.62f)
            : new Color(1f, 0.72f, 0.28f));

        string indicatorState = Data.Hazard ? "HAZARD"
            : Data.IndicatorLeft ? "LEFT"
            : Data.IndicatorRight ? "RIGHT"
            : "";
        string env = $"WIPERS: {ShortWiper(Data.Wipers)}   LIGHTS: {ShortLights(Data.Headlights)}";
        if (indicatorState.Length > 0) {
            env += $"   {indicatorState}";
        }
        if (Data.TransmissionAvailable) {
            // Development detail stays compact here: mechanism + phase (target gear goes to the
            // debug HUD / telemetry). The big gear slot already shows D/N/R + actual gear.
            string phase = Data.TransmissionPhase is "" or "Steady" ? "" : $" {Data.TransmissionPhase}";
            env += $"   {Data.TransmissionKindId.ToUpperInvariant()}{phase}";
        }
        bool stalled = Data.EngineRunState == EngineRunState.Stalled;
        if (stalled) {
            env += "   ENGINE STALLED";
        }
        SetText(_statusEnv, env);
        _statusEnv.AddThemeColorOverride("font_color", stalled
            ? new Color(1f, 0.45f, 0.35f)
            : new Color(0.58f, 0.64f, 0.74f));

        // Gear.
        SetText(_gearValue, Data.GearLabel);
        _gearValue.AddThemeColorOverride("font_color",
            Data.TransmissionAvailable && Data.TransmissionInterruption
                ? new Color(1f, 0.72f, 0.28f) // torque interrupt: amber, like a shift indicator
                : Data.Gear switch {
                    < 0 => new Color(1f, 0.4f, 0.35f),
                    0 => new Color(0.72f, 0.78f, 0.86f),
                    _ => new Color(0.95f, 0.97f, 1f),
                });

        // Digital readouts. On a BEV the right-hand gauge is a motor-speed gauge: the value and the
        // scale caption come from the motor, never from a (nonexistent) diesel engine. A hybrid keeps
        // the engine tachometer (it has a real combustion engine) and shows the motor in the EV strip.
        SetText(_speedValue, Mathf.RoundToInt(Data.SpeedKmh).ToString());
        bool motorGauge = Data.IsBatteryElectric;
        SetText(_rpmValue, Mathf.RoundToInt(motorGauge ? Data.MotorRpm : Data.EngineRpm).ToString());
        SetText(_rpmUnit, motorGauge ? "motor rpm" : Data.IsHybrid ? "engine rpm" : "rpm");
        _rpmValue.AddThemeColorOverride("font_color",
            motorGauge ? new Color(0.5f, 0.9f, 1f) : new Color(1f, 0.68f, 0.3f));

        // Warning lamps.
        SetWarning(0, Data.AbsActive);
        SetWarning(1, Data.TractionControlActive);
        SetWarning(2, Data.StabilityControlActive);
        SetWarning(3, Data.ParkingBrake);
        SetWarning(4, Data.LowPressureWarning);
        SetWarning(5, !Data.DoorsClosed);
        SetWarning(6, Data.RetarderActive || Data.RetarderLevel > 0);
        SetWarning(7, Data.EngineBrakeActive);
        SetWarning(8, Data.Electrified && Data.Ready);
        SetWarning(9, Data.Electrified && Data.Charging);
        SetWarning(10, Data.Electrified && Data.DriveLimitReason != TorqueLimitReason.None);
        SetWarning(11, Data.Electrified && Data.RegenBrakeActive);

        // Air-brake / retarder readouts.
        SetText(_airValue, Data.ReservoirPressureBar > 0.01f
            ? $"{Data.ReservoirPressureBar:0.0} bar"
            : "--");
        SetText(_brakeValue, Data.BrakePressureBar > 0.01f
            ? $"{Data.BrakePressureBar:0.0} bar"
            : Data.Brake > 0.01f ? $"{Data.Brake * 100f:0}%" : "--");
        SetText(_retValue, $"{Data.RetarderLevel}/{Mathf.Max(Data.RetarderLevelCount, 1)}");

        UpdateElectrifiedStrip();
        UpdatePedalBars();
    }

    /// <summary>
    /// Updates the "PEDALS" module from the raw pedal travel. The vertical bar fills are drawn by
    /// <see cref="VehiclePedalPanel"/>; this method only switches visibility and the percentage text.
    /// </summary>
    private void UpdatePedalBars() {
        if (_pedalPanel == null) {
            return;
        }
        if (_pedalPanel.Visible != ShowPedals) {
            _pedalPanel.Visible = ShowPedals;
        }
        if (!ShowPedals) {
            return;
        }

        SetPedalValue(_pedalClutchValue, Data.ClutchPedal, VehiclePedalPanel.ClutchColor);
        SetPedalValue(_pedalBrakeValue, Data.Brake, VehiclePedalPanel.BrakeColor);
        SetPedalValue(_pedalThrottleValue, Data.Throttle, VehiclePedalPanel.ThrottleColor);
    }

    private static void SetPedalValue(Label label, float value, Color color) {
        float clamped = Mathf.Clamp(Safe(value), 0f, 1f);
        SetText(label, $"{Mathf.RoundToInt(clamped * 100f)}%");
        label.AddThemeColorOverride("font_color", clamped > 0.005f ? color : PedalIdleLabelColor);
    }

    /// <summary>Updates the compact EV/hybrid strip (hidden while the vehicle is diesel/trailer).</summary>
    private void UpdateElectrifiedStrip() {
        if (_evStrip == null) {
            return;
        }

        bool show = Data.Electrified;
        if (_evStrip.Visible != show) {
            _evStrip.Visible = show;
        }
        if (!show) {
            return;
        }

        SetText(_evSocValue, $"BATT {Data.SocPercent:0}%  {Data.BatteryEnergyKwh:0.0} kWh");
        SetText(_evRangeValue, Data.RangeKmEstimate > 0.5f
            ? $"RNG {Data.RangeKmEstimate:0} km"
            : "RNG -- km");
        SetText(_evTemps, $"BAT {Data.BatteryTempC:0}°C  MOT {Data.MotorTempC:0}°C");
        SetText(_evLimit, LimitText(Data.DriveLimitReason, Data.RegenLimitReason));
        SetText(_evDrive, $"DRIVE {Mathf.Max(Data.DrivePowerKw, 0f):0.0} kW");
        SetText(_evRegen, Data.RegenPowerKw > 0.05f
            ? $"REGEN -{Data.RegenPowerKw:0.0} kW"
            : "REGEN 0.0 kW");
        SetText(_evAux, $"AUX {Data.AuxPowerKw:0.0} kW");
        SetText(_evCharger, Data.Charging || Data.ChargerPowerKw > 0.05f
            ? $"CHG {Data.ChargerPowerKw:0.0} kW"
            : "CHG --");
        SetText(_evMode, ModeLine());

        // Hybrid-only third line: the combustion-engine side of the common shaft (engine tachometer
        // above already shows the engine rpm; this line adds torque/power, C0 and generator/crank).
        bool hybrid = Data.IsHybrid;
        if (_evEngine.Visible != hybrid) {
            _evEngine.Visible = hybrid;
        }
        if (hybrid) {
            SetText(_evEngine, EngineLine());
        }
    }

    /// <summary>
    /// Signed power convention: <c>DRIVE</c> shows the motor's positive mechanical power, <c>REGEN</c>
    /// the absorbed power as a negative number. Both come from the adapter's committed step ledger.
    /// </summary>
    private string ModeLine() {
        string plug = Data.ChargePlugInserted ? " · PLUG IN" : "";
        if (Data.IsHybrid) {
            return $"MODE {Data.HybridMode} · MOTOR {Mathf.RoundToInt(Data.MotorRpm)} rpm"
                   + $" · {Data.MotorTorqueNm:0} Nm{plug}";
        }
        return $"MOTOR {Mathf.RoundToInt(Data.MotorRpm)} rpm · {Data.MotorTorqueNm:0} Nm"
               + $" · {HighVoltageText(Data.HighVoltageState)}{plug}";
    }

    /// <summary>
    /// Hybrid-only engine line (row 3 of the strip): run-state, rpm, shaft torque/power, AMT gear, C0
    /// clutch state and the generator/crank electrical loads. Values are copied from the adapter's
    /// step-end snapshot; the consumer never derives torque or SOC from them.
    /// </summary>
    private string EngineLine() {
        // C0Slip is the adapter's normalized engagement slip (0 = locked, 1 = fully open), not rpm.
        string c0 = Data.C0Engaged
            ? "C0 LOCKED"
            : Data.C0Slip > 0.02f ? $"C0 SLIP {Data.C0Slip * 100f:0}%" : "C0 OPEN";
        string generator = Data.GeneratorPowerKw > 0.05f ? $" · GEN {Data.GeneratorPowerKw:0.0} kW" : "";
        string crank = Data.CrankPowerKw > 0.05f ? $" · CRANK {Data.CrankPowerKw:0.0} kW" : "";
        return $"ENGINE {Data.EngineRunState} {Mathf.RoundToInt(Data.EngineRpm)} rpm"
               + $" · {Data.EngineTorqueNm:0} Nm · {Data.EnginePowerKw:0.0} kW"
               + $" · G{Data.MechanicalGear} · {c0}{generator}{crank}";
    }

    private static string HighVoltageText(HighVoltageState state) => state switch {
        HighVoltageState.Precharging => "PRECHARGE",
        HighVoltageState.Ready => "HV READY",
        HighVoltageState.Charging => "HV CHARGING",
        HighVoltageState.Fault => "HV FAULT",
        HighVoltageState.Shutdown => "HV OFF",
        _ => "HV OFF",
    };

    /// <summary>Most relevant active torque/regen limit for the strip (flags are shown compactly).</summary>
    private static string LimitText(TorqueLimitReason drive, RegenLimitReason regen) {
        if (drive == TorqueLimitReason.None && regen == RegenLimitReason.None) {
            return "LIMIT --";
        }

        string driveText = drive switch {
            TorqueLimitReason.None => "",
            TorqueLimitReason.PowerLimit => "POWER",
            TorqueLimitReason.RpmLimit => "RPM",
            TorqueLimitReason.SocLow => "SOC LOW",
            TorqueLimitReason.SocHigh => "SOC HIGH",
            TorqueLimitReason.Cold => "COLD",
            TorqueLimitReason.Hot => "HOT",
            TorqueLimitReason.AsrActive => "ASR",
            TorqueLimitReason.Interlock => "INTERLOCK",
            TorqueLimitReason.DirectionGate => "DIR GATE",
            _ => "DERATE",
        };
        string regenText = regen switch {
            RegenLimitReason.None => "",
            RegenLimitReason.SocFull => "REGEN SOC FULL",
            RegenLimitReason.SpeedTooLow => "REGEN LOW SPD",
            RegenLimitReason.AbsActive => "REGEN ABS",
            RegenLimitReason.Cold => "REGEN COLD",
            RegenLimitReason.Hot => "REGEN HOT",
            RegenLimitReason.NoMechanicalPath => "REGEN NO PATH",
            RegenLimitReason.PowerLimit => "REGEN POWER",
            _ => "REGEN LIMIT",
        };

        if (driveText.Length == 0) {
            return $"LIMIT {regenText}";
        }
        string suffix = regenText.Length > 0 ? "+REGEN" : "";
        return $"LIMIT {driveText}{suffix}";
    }

    private void SetWarning(int index, bool on) {
        Label? label = _warnings[index];
        if (label == null) {
            return;
        }

        bool visible = on && ShowWarnings;
        if (label.Visible != visible) {
            label.Visible = visible;
        }
    }

    private static void SetText(Label label, string text) {
        if (label == null || label.Text == text) {
            return;
        }

        label.Text = text;
    }

    private static string ShortWiper(WiperMode mode) => mode switch {
        WiperMode.Off => "OFF",
        WiperMode.Intermittent => "INT",
        WiperMode.Slow => "SLOW",
        _ => "FAST",
    };

    private static string ShortLights(HeadlightMode mode) => mode switch {
        HeadlightMode.Off => "OFF",
        HeadlightMode.LowBeam => "LOW",
        _ => "HIGH",
    };

    /// <summary>Replaces NaN/inf telemetry (a physics solver blow-up) with a safe value.</summary>
    private static float Safe(float value) => float.IsFinite(value) ? value : 0f;
}

/// <summary>Fixed pixel layout shared by the HUD labels and the custom-drawn gauge canvas.</summary>
internal static class DashboardLayout {
    public const float PanelWidth = 880f;
    public const float PanelHeight = 270f;
    public const float BottomMargin = 18f;

    /// <summary>Free gap kept between the dashboard group and the viewport edges when scaling.</summary>
    public const float ViewportMargin = 12f;

    public const float CenterX = PanelWidth * 0.5f;

    public static readonly Vector2 SpeedCenter = new(150f, 150f);
    public static readonly Vector2 RpmCenter = new(PanelWidth - 150f, 150f);
    public const float GaugeRadius = 100f;

    /// <summary>Gauge arc start angle (screen degrees, 0 = +X, clockwise) and total sweep.</summary>
    public const float GaugeStartDegrees = 145f;

    public const float GaugeSweepDegrees = 250f;

    /// <summary>Warning-lamp grid: origin, column count/pitch (6 x 2, the last four lamps are EV).</summary>
    public const float WarningX = CenterX - 138f;

    public const float WarningStep = 46f;

    public const float WarningWidth = 42f;

    public const float WarningTopY = 104f;

    public const float WarningRowStep = 22f;

    public const int WarningColumns = 6;

    // ---- Electrified-powertrain strip (bottom row of the panel) ----
    public const float EvStripTop = 224f;

    public const float EvStripHeight = 44f;

    public static readonly Vector2 EvSocBarPosition = new(22f, 229f);
    public static readonly Vector2 EvSocBarSize = new(150f, 10f);
    public const float EvSocBarWarningFraction = 0.15f;

    public static readonly Vector2 LeftArrowCenter = new(42f, 74f);
    public static readonly Vector2 RightArrowCenter = new(PanelWidth - 42f, 74f);

    public static readonly Vector2 AirCaptionPosition = new(CenterX - 138f, 158f);
    public static readonly Vector2 AirBarPosition = new(CenterX - 102f, 164f);
    public static readonly Vector2 BrakeBarPosition = new(CenterX - 102f, 188f);
    public static readonly Vector2 RetarderBarPosition = new(CenterX - 102f, 210f);
    public const float BarWidth = 172f;
    public const float BarHeight = 8f;

    // ---- Pedal input module (docked left of the panel, bottom-aligned, scales with the panel) ----
    public const float PedalPanelWidth = 152f;
    public const float PedalPanelHeight = 214f;
    public const float PedalPanelGap = 12f;

    /// <summary>Panel-local position of the module (negative X = hanging in the left margin).</summary>
    public static readonly Vector2 PedalPanelPosition =
        new(-(PedalPanelWidth + PedalPanelGap), PanelHeight - PedalPanelHeight);

    public const float PedalBarWidth = 28f;
    public const float PedalBarGap = 12f;

    /// <summary>Module-local X of the first (clutch) lane; the module is 3 lanes + 2 gaps wide.</summary>
    public const float PedalBarLeft = (PedalPanelWidth - (PedalBarWidth * 3f + PedalBarGap * 2f)) * 0.5f;

    public const float PedalBarTop = 40f;
    public const float PedalBarBottom = 166f;
    public const float PedalCaptionY = 170f;
    public const float PedalValueY = 182f;
}

/// <summary>
/// Custom-drawn "PEDALS" module docked to the left of the dashboard panel: a rounded plate with three
/// vertical bars showing the raw clutch / brake / throttle pedal travel (the fill grows from the
/// bottom). Lanes run left-to-right like a pedal box: clutch, brake, throttle.
///
/// <para>Only drawing lives here — the captions and live percentages are <see cref="Label"/> nodes
/// created by <see cref="VehicleDashboardHud"/>, so the module stays headless-safe like the rest of
/// the dashboard (plain <see cref="Control"/> primitives, no imported font/texture assets).</para>
/// </summary>
internal partial class VehiclePedalPanel : Control {
    /// <summary>Snapshot to render (owned by the HUD and refreshed every frame).</summary>
    public VehicleDashboardData Data = null!;

    public static readonly Color ClutchColor = new(0.45f, 0.85f, 1f);
    public static readonly Color BrakeColor = new(1f, 0.45f, 0.35f);
    public static readonly Color ThrottleColor = new(0.45f, 0.95f, 0.6f);

    private static readonly Color TrackColor = new(1f, 1f, 1f, 0.07f);
    private static readonly Color TrackBorderColor = new(1f, 1f, 1f, 0.16f);
    private static readonly Color GridColor = new(1f, 1f, 1f, 0.10f);

    private StyleBoxFlat? _plateStyle;

    public override void _Ready() {
        var style = new StyleBoxFlat {
            BgColor = new Color(0.045f, 0.055f, 0.075f, 0.88f),
            BorderColor = new Color(1f, 1f, 1f, 0.08f),
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            CornerRadiusTopLeft = 16,
            CornerRadiusTopRight = 16,
            CornerRadiusBottomLeft = 16,
            CornerRadiusBottomRight = 16,
        };
        _plateStyle = style;
    }

    public override void _Draw() {
        if (Data == null) {
            Data = new VehicleDashboardData();
        }

        DrawPlate();
        DrawPedalBar(0, Mathf.Clamp(Data.ClutchPedal, 0f, 1f), ClutchColor);
        DrawPedalBar(1, Mathf.Clamp(Data.Brake, 0f, 1f), BrakeColor);
        DrawPedalBar(2, Mathf.Clamp(Data.Throttle, 0f, 1f), ThrottleColor);
    }

    private void DrawPlate() {
        var rect = new Rect2(Vector2.Zero, Size);
        if (_plateStyle != null) {
            DrawStyleBox(_plateStyle, rect);
        } else {
            DrawRect(rect, new Color(0.045f, 0.055f, 0.075f, 0.88f));
        }

        // Thin accent trim on the top edge, matching the main panel's "glass cockpit" look.
        DrawLine(new Vector2(16f, 2f), new Vector2(Size.X - 16f, 2f),
            new Color(0.4f, 0.8f, 1f, 0.30f), 1.5f, true);
    }

    /// <summary>Draws one pedal lane: track, 25/50/75% guides and the bottom-up fill with a bright cap.</summary>
    private void DrawPedalBar(int index, float value, Color color) {
        float x = DashboardLayout.PedalBarLeft
                  + index * (DashboardLayout.PedalBarWidth + DashboardLayout.PedalBarGap);
        float height = DashboardLayout.PedalBarBottom - DashboardLayout.PedalBarTop;
        var track = new Rect2(new Vector2(x, DashboardLayout.PedalBarTop),
            new Vector2(DashboardLayout.PedalBarWidth, height));

        DrawRect(track, TrackColor);
        for (int i = 1; i < 4; i++) {
            float y = track.Position.Y + track.Size.Y * i / 4f;
            DrawLine(new Vector2(track.Position.X, y), new Vector2(track.End.X, y), GridColor, 1f, true);
        }

        if (value > 0.001f) {
            float innerTop = track.Position.Y + 1f;
            float innerBottom = track.End.Y - 1f;
            float fillHeight = Mathf.Max((innerBottom - innerTop) * value, 2f);
            var fill = new Rect2(new Vector2(track.Position.X + 1f, innerBottom - fillHeight),
                new Vector2(track.Size.X - 2f, fillHeight));
            DrawRect(fill, new Color(color.R, color.G, color.B, 0.82f));
            // Bright cap so the current travel reads even at a distance / on a low-contrast backdrop.
            DrawLine(new Vector2(fill.Position.X, fill.Position.Y),
                new Vector2(fill.End.X, fill.Position.Y),
                new Color(color.R, color.G, color.B, 0.95f), 2f, true);
        }

        DrawRect(track, TrackBorderColor, false, 1f);
    }
}

/// <summary>
/// Custom-drawn part of the dashboard: panel background, both gauge dials with ticks/needles, the
/// air-pressure bars, retarder segments and the turn-indicator arrows. All drawing uses
/// <see cref="Control"/> primitives so nothing depends on imported assets (headless-safe).
/// </summary>
internal partial class VehicleDashboardCanvas : Control {
    /// <summary>Snapshot to render (owned by the HUD and refreshed every frame).</summary>
    public VehicleDashboardData Data = null!;

    private StyleBoxFlat? _panelStyle;

    private static readonly Color SpeedAccent = new(0.36f, 0.83f, 1f);
    private static readonly Color RpmAccent = new(1f, 0.62f, 0.25f);
    private static readonly Color MotorGaugeAccent = new(0.42f, 0.9f, 1f);
    private static readonly Color ChargingColor = new(0.45f, 0.8f, 1f);

    /// <summary>Fraction of the motor-speed scale where the "limit" (red) zone starts on a BEV.</summary>
    private const float MotorGaugeRedlineFraction = 0.9f;
    private static readonly Color RedlineColor = new(1f, 0.28f, 0.24f, 0.75f);
    private static readonly Color TrackColor = new(1f, 1f, 1f, 0.10f);
    private static readonly Color TickColor = new(1f, 1f, 1f, 0.45f);
    private static readonly Color DimTickColor = new(1f, 1f, 1f, 0.18f);
    private static readonly Color IndicatorLitColor = new(1f, 0.66f, 0.12f, 0.98f);
    private static readonly Color IndicatorDimColor = new(1f, 1f, 1f, 0.13f);
    private static readonly Color RetarderColor = new(0.4f, 0.88f, 0.95f);
    private static readonly Color RetarderIdleColor = new(1f, 1f, 1f, 0.12f);
    private static readonly Color ReservoirColor = new(0.45f, 0.85f, 1f);
    private static readonly Color BrakeBarColor = new(1f, 0.45f, 0.35f);

    public override void _Ready() {
        _panelStyle = new StyleBoxFlat {
            BgColor = new Color(0.045f, 0.055f, 0.075f, 0.88f),
            BorderColor = new Color(1f, 1f, 1f, 0.08f),
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            BorderWidthLeft = 1,
            BorderWidthRight = 1,
            CornerRadiusTopLeft = 20,
            CornerRadiusTopRight = 20,
            CornerRadiusBottomLeft = 20,
            CornerRadiusBottomRight = 20,
        };
    }

    public override void _Draw() {
        if (Data == null) {
            Data = new VehicleDashboardData();
        }

        DrawPanelBackground();

        float speedFraction = Mathf.Clamp(Data.SpeedKmh / Mathf.Max(Data.SpeedGaugeMaxKmh, 1f), 0f, 1f);
        DrawGauge(DashboardLayout.SpeedCenter, speedFraction, SpeedAccent, 0f);

        // Right-hand gauge: diesel tachometer, or the motor-speed gauge on a battery-electric bus.
        // A BEV must never pretend to have a diesel engine, so the whole scale (value + red zone)
        // switches to the motor limit; the text labels are switched in UpdateVisuals().
        bool motorGauge = Data.IsBatteryElectric;
        float gaugeMax = motorGauge ? Mathf.Max(Data.MotorMaxRpm, 1f) : Mathf.Max(Data.EngineMaxRpm, 1f);
        float gaugeValue = motorGauge ? Data.MotorRpm : Data.EngineRpm;
        float rpmFraction = Mathf.Clamp(gaugeValue / gaugeMax, 0f, 1f);
        float redlineFraction = motorGauge
            ? MotorGaugeRedlineFraction
            : Mathf.Clamp(Data.EngineRedlineRpm / gaugeMax, 0f, 1f);
        DrawGauge(DashboardLayout.RpmCenter, rpmFraction,
            motorGauge ? MotorGaugeAccent : RpmAccent, redlineFraction);

        DrawIndicatorArrow(DashboardLayout.LeftArrowCenter, left: true,
            lit: Data.IndicatorBlinkOn && (Data.Hazard || Data.IndicatorLeft));
        DrawIndicatorArrow(DashboardLayout.RightArrowCenter, left: false,
            lit: Data.IndicatorBlinkOn && (Data.Hazard || Data.IndicatorRight));

        var airRect = new Rect2(DashboardLayout.AirBarPosition,
            new Vector2(DashboardLayout.BarWidth, DashboardLayout.BarHeight));
        var brakeRect = new Rect2(DashboardLayout.BrakeBarPosition,
            new Vector2(DashboardLayout.BarWidth, DashboardLayout.BarHeight));
        DrawBar(airRect, Mathf.Clamp(Data.ReservoirPressureBar / Mathf.Max(Data.AirNominalBar, 0.1f), 0f, 1f),
            ReservoirColor);
        float brakeFraction = Data.BrakePressureBar > 0.01f
            ? Data.BrakePressureBar / Mathf.Max(Data.AirMaxServiceBar, 0.1f)
            : Data.Brake;
        DrawBar(brakeRect, Mathf.Clamp(brakeFraction, 0f, 1f), BrakeBarColor);

        var retarderRect = new Rect2(DashboardLayout.RetarderBarPosition,
            new Vector2(DashboardLayout.BarWidth, DashboardLayout.BarHeight + 4f));
        DrawRetarderSegments(retarderRect, Data.RetarderLevel, Data.RetarderLevelCount);

        if (Data.Electrified) {
            DrawElectrifiedStrip();
        }

        DrawDivider(new Vector2(DashboardLayout.CenterX - 168f, 24f));
        DrawDivider(new Vector2(DashboardLayout.CenterX + 168f, 24f));
    }

    /// <summary>
    /// SOC bar of the electrified-powertrain strip (its numeric text lives in Labels). The bar turns
    /// amber/red as the usable window empties; a small dot marks an active charge transfer.
    /// </summary>
    private void DrawElectrifiedStrip() {
        var rect = new Rect2(DashboardLayout.EvSocBarPosition, DashboardLayout.EvSocBarSize);
        float soc = Mathf.Clamp(Data.Soc, 0f, 1f);
        Color fill = soc <= DashboardLayout.EvSocBarWarningFraction
            ? new Color(1f, 0.38f, 0.3f)
            : soc <= 0.3f
                ? new Color(1f, 0.75f, 0.25f)
                : new Color(0.35f, 0.95f, 0.55f);
        DrawBar(rect, soc, fill);

        // Battery terminal nub so the bar reads as a pack rather than a generic gauge.
        float nubHeight = rect.Size.Y * 0.45f;
        DrawRect(new Rect2(rect.Position + new Vector2(rect.Size.X + 1f, (rect.Size.Y - nubHeight) * 0.5f),
            new Vector2(3f, nubHeight)), new Color(1f, 1f, 1f, 0.25f));

        if (Data.Charging) {
            DrawCircle(rect.Position + new Vector2(-10f, rect.Size.Y * 0.5f), 3.5f, ChargingColor);
        }
    }

    private void DrawPanelBackground() {
        var rect = new Rect2(Vector2.Zero, new Vector2(DashboardLayout.PanelWidth, DashboardLayout.PanelHeight));
        if (_panelStyle != null) {
            DrawStyleBox(_panelStyle, rect);
        } else {
            DrawRect(rect, new Color(0.045f, 0.055f, 0.075f, 0.88f));
        }

        // Thin accent lines top/bottom for the "glass cockpit" look.
        DrawLine(new Vector2(30f, 2f), new Vector2(DashboardLayout.PanelWidth - 30f, 2f),
            new Color(0.4f, 0.8f, 1f, 0.35f), 1.5f, true);
        DrawLine(new Vector2(30f, DashboardLayout.PanelHeight - 2f),
            new Vector2(DashboardLayout.PanelWidth - 30f, DashboardLayout.PanelHeight - 2f),
            new Color(0.4f, 0.8f, 1f, 0.12f), 1f, true);
    }

    private void DrawDivider(Vector2 top) {
        DrawLine(top, top + new Vector2(0f, DashboardLayout.PanelHeight - 52f),
            new Color(1f, 1f, 1f, 0.06f), 1f, true);
    }

    /// <summary>Draws one 250° gauge: background track, red zone, value arc, ticks and needle.</summary>
    private void DrawGauge(Vector2 center, float fraction, Color accent, float redlineFraction) {
        const float radius = DashboardLayout.GaugeRadius;
        float start = Mathf.DegToRad(DashboardLayout.GaugeStartDegrees);
        float end = Mathf.DegToRad(DashboardLayout.GaugeStartDegrees + DashboardLayout.GaugeSweepDegrees);
        fraction = Mathf.Clamp(fraction, 0f, 1f);

        // Slight inner glow so the dial reads as a physical instrument.
        DrawCircle(center, radius + 8f, new Color(1f, 1f, 1f, 0.02f));
        DrawArc(center, radius, start, end, 72, TrackColor, 9f, true);

        if (redlineFraction > 0.01f && redlineFraction < 1f) {
            float redStart = start + (end - start) * redlineFraction;
            DrawArc(center, radius, redStart, end, 32, RedlineColor, 9f, true);
        }

        if (fraction > 0.002f) {
            float valueEnd = start + (end - start) * fraction;
            DrawArc(center, radius, start, valueEnd, 72, accent, 9f, true);
        }

        // Ticks: 12 divisions, every third one longer/brighter.
        const int divisions = 12;
        for (int i = 0; i <= divisions; i++) {
            float angle = start + (end - start) * i / divisions;
            var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            bool major = i % 3 == 0;
            float inner = major ? radius - 15f : radius - 8f;
            DrawLine(center + dir * inner, center + dir * (radius - 2f),
                major ? TickColor : DimTickColor, major ? 2f : 1f, true);
        }

        // Needle + hub.
        float needleAngle = start + (end - start) * fraction;
        var needleDir = new Vector2(Mathf.Cos(needleAngle), Mathf.Sin(needleAngle));
        DrawLine(center + needleDir * 10f, center + needleDir * (radius - 20f), accent, 3f, true);
        DrawCircle(center, 6f, new Color(0.85f, 0.9f, 1f, 0.9f));
        DrawCircle(center, 3f, new Color(0.08f, 0.1f, 0.14f));
    }

    private void DrawBar(Rect2 rect, float fraction, Color fill) {
        DrawRect(rect, new Color(1f, 1f, 1f, 0.09f));
        if (fraction > 0.001f) {
            DrawRect(new Rect2(rect.Position, new Vector2(rect.Size.X * fraction, rect.Size.Y)), fill);
        }

        DrawRect(rect, new Color(1f, 1f, 1f, 0.16f), false, 1f);
    }

    private void DrawRetarderSegments(Rect2 rect, int level, int levelCount) {
        int count = Mathf.Clamp(levelCount, 1, 6);
        float gap = 3f;
        float segmentWidth = (rect.Size.X - gap * (count - 1)) / count;
        for (int i = 0; i < count; i++) {
            var segment = new Rect2(
                rect.Position + new Vector2(i * (segmentWidth + gap), 0f),
                new Vector2(segmentWidth, rect.Size.Y));
            DrawRect(segment, i < level ? RetarderColor : RetarderIdleColor);
        }
    }

    private void DrawIndicatorArrow(Vector2 center, bool left, bool lit) {
        Color color = lit ? IndicatorLitColor : IndicatorDimColor;
        if (lit) {
            DrawCircle(center, 20f, new Color(1f, 0.6f, 0.1f, 0.12f));
        }

        const float halfHeight = 13f;
        const float gap = 3f;
        const float tip = 13f;
        const float tail = 12f;
        Vector2[] points = left
            ? new[] {
                center + new Vector2(-tip, 0f),
                center + new Vector2(4f, -halfHeight),
                center + new Vector2(4f, -gap),
                center + new Vector2(tail, -gap),
                center + new Vector2(tail, gap),
                center + new Vector2(4f, gap),
                center + new Vector2(4f, halfHeight),
            }
            : new[] {
                center + new Vector2(tip, 0f),
                center + new Vector2(-4f, -halfHeight),
                center + new Vector2(-4f, -gap),
                center + new Vector2(-tail, -gap),
                center + new Vector2(-tail, gap),
                center + new Vector2(-4f, gap),
                center + new Vector2(-4f, halfHeight),
            };
        DrawColoredPolygon(points, color);
    }
}
