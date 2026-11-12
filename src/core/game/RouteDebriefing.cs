namespace BusDriver.Core.Game;

/// <summary>Mission-completion summary (debriefing screen data).</summary>
public sealed class RouteDebriefing {
    public string MissionId = "";
    public bool TimetableAvailable;
    public int PassengersTransported;
    public float MissionTimeSeconds;
    public int DrivingBonusPoints;
    public int DrivingPenaltyPoints;
    public int TimeLimitBonus;
    /// <summary>
    /// Final mission score (mission_data+0x68 semantics: Σbonus − Σpenalty clamped to
    /// [−9999, 100000]); this is the value saved in the high-score row and shown as the result score,
    /// not the 0..1 quality score.
    /// </summary>
    public int FinalScore;
    public float DisplayedScore;
    public int DisplayedScorePercent;
    public int ArrivedStops;
    public int LateSegments;
    public int MileageBonusCount;

    // ---- P3 electrified energy summary (zero on diesel missions) --------------------------------
    /// <summary>True when the mission vehicle had an electrified powertrain (BEV or parallel hybrid).</summary>
    public bool Electrified;
    /// <summary>Battery SOC at the start of the tracked mission window, [0,1].</summary>
    public float EnergyStartSoc;
    /// <summary>Battery SOC at mission finish (before depot charging), [0,1].</summary>
    public float EnergyEndSoc;
    /// <summary>Battery terminal energy consumed while driving the mission, kWh.</summary>
    public float EnergyConsumedKwh;
    /// <summary>Regen mechanical work recovered at the motor shaft while driving, kWh.</summary>
    public float EnergyRegenKwh;
    /// <summary>Battery terminal energy charged (regen + charger) while driving, kWh.</summary>
    public float EnergyChargedKwh;
    /// <summary>Auxiliary load energy while driving, kWh.</summary>
    public float EnergyAuxKwh;
    /// <summary>Distance driven by the mission vehicle's electrified adapter, km (teleport-safe).</summary>
    public float EnergyDistanceKm;
    /// <summary>Average battery-terminal consumption per travelled km, kWh/km (0 when no travel).</summary>
    public float EnergyKwhPerKm;
    /// <summary>Energy accepted during the end-of-route depot charge, kWh (0 when not charged).</summary>
    public float DepotChargedKwh;
    /// <summary>True when the end-of-route depot charge completed.</summary>
    public bool DepotChargeCompleted;
    /// <summary>Sidecar session-save path written for this mission (empty when not saved).</summary>
    public string EnergySavePath = "";
    /// <summary>True when the mission restored energy from a previous session file.</summary>
    public bool EnergyRestored;

    public string[] Lines = [];
}
