namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>Top-level powertrain topology declared by a vehicle profile.</summary>
public enum PowertrainKind {
    Diesel = 0,
    BatteryElectric = 1,
    ParallelHybrid = 2,
}

/// <summary>High-voltage contactor / plug state machine states (P0: BEV).</summary>
public enum HighVoltageState {
    Off,
    Precharging,
    Ready,
    Charging,
    Fault,
    Shutdown,
}

/// <summary>Engine run state (P2 hybrid; never used by the BEV facade in P0).</summary>
public enum EngineRunState {
    Off,

    /// <summary>Starter motor is cranking the engine (no combustion yet).</summary>
    Cranking,

    /// <summary>Engine is firing and making torque.</summary>
    Running,

    /// <summary>Engine was switched off by command and is spinning down.</summary>
    Stopping,

    /// <summary>
    /// Engine died because it was dragged below its stall speed (a manual-gearbox driver stopped in
    /// gear without pressing the clutch, or let the clutch out under too much load). A stalled engine
    /// makes no torque and the idle governor cannot revive it; the starter has to crank it again.
    /// </summary>
    Stalled,
}

/// <summary>Driver-commanded direction. Mechanical gear selection is separate (P2).</summary>
public enum DriveSelector {
    Neutral,
    Drive,
    Reverse,
}

/// <summary>Parallel-hybrid operating mode (P2 supervisor; enum lives here for shared contracts).</summary>
public enum HybridMode {
    Ready,
    ElectricLaunch,
    EngineStarting,
    EngineDrive,
    EngineAssist,
    EngineDriveCharge,
    Regeneration,
    AmtShift,
}

/// <summary>One-shot hybrid command from the adapter (P2).</summary>
public enum HybridToggle {
    None = 0,
    StartEngine = 1,
    StopEngine = 2,
    Shift = 3,
}

/// <summary>Depot charging state machine (P3).</summary>
public enum DepotChargingState {
    /// <summary>Not charging (no plug, not parked / stopped, or charger unavailable).</summary>
    Idle,

    /// <summary>Plug inserted, waiting for the plug-in session delay.</summary>
    PluggingIn,

    /// <summary>Charge power flowing towards the target SOC.</summary>
    Charging,

    /// <summary>Target SOC reached; charger off, plug may stay inserted.</summary>
    Complete,

    /// <summary>Departure requested: charge power stopped, waiting for unplug/release.</summary>
    Departing,
}

/// <summary>Why the available drive torque is below the unrestricted motor boundary.</summary>
[Flags]
public enum TorqueLimitReason {
    None = 0,
    RpmLimit = 1,
    PowerLimit = 2,
    SocHigh = 4,
    SocLow = 8,
    Cold = 16,
    Hot = 32,
    AbsActive = 64,
    AsrActive = 128,
    Airborne = 256,
    Interlock = 512,
    DirectionGate = 1024,
}

/// <summary>Why regen torque is below the unrestricted regen boundary.</summary>
[Flags]
public enum RegenLimitReason {
    None = 0,
    SpeedTooLow = 1,
    SocFull = 2,
    Cold = 4,
    Hot = 8,
    AbsActive = 16,
    Airborne = 32,
    NoMechanicalPath = 64,
    PowerLimit = 128,
    DirectionGate = 256,
}
