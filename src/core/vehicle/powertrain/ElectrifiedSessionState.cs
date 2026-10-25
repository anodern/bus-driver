using System;
using System.Text.Json;

namespace BusDriver.Core.Vehicle.Powertrain;

/// <summary>
/// Engine-independent serializable electrified-session snapshot (P3): energy/SOC, distance,
/// cumulative energy totals, pause flag and simulated time. JSON only — the core never touches the
/// file system; the route/save layer owns persistence.
///
/// Semantics: energy is authoritative on load (respawn keeps energy), distance is restored verbatim
/// (a teleport is not travel), and a schema-version mismatch is rejected with an explicit reason.
/// </summary>
public sealed class ElectrifiedSessionState {
    /// <summary>Current serialized schema version. Older/newer versions are rejected on load.</summary>
    public const int CurrentSchemaVersion = 1;

    static readonly JsonSerializerOptions JsonOptions = new() {
        WriteIndented = false,
    };

    /// <summary>Serialized schema version of this snapshot.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Battery energy inside the usable window, kWh.</summary>
    public float EnergyKwh { get; set; }

    /// <summary>Battery SOC inside the usable window, [0,1].</summary>
    public float Soc { get; set; }

    /// <summary>Cumulative simulated distance travelled, m.</summary>
    public float DistanceTravelledM { get; set; }

    /// <summary>Cumulative battery terminal energy discharged, kWh.</summary>
    public float TotalConsumedKwh { get; set; }

    /// <summary>Cumulative regen mechanical work at the motor shaft, kWh.</summary>
    public float TotalRegenKwh { get; set; }

    /// <summary>Cumulative battery terminal energy charged (regen/generator/charger), kWh.</summary>
    public float TotalChargedKwh { get; set; }

    /// <summary>Cumulative auxiliary load energy (excluding compressor), kWh.</summary>
    public float TotalAuxKwh { get; set; }

    /// <summary>Cumulative air-compressor energy, kWh.</summary>
    public float TotalCompressorKwh { get; set; }

    /// <summary>Whether the simulation was paused when the snapshot was taken.</summary>
    public bool Paused { get; set; }

    /// <summary>Simulated time at snapshot time, s (never wall-clock time).</summary>
    public float SimTimeSeconds { get; set; }

    /// <summary>Serialize to compact JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Deep copy of this snapshot.</summary>
    public ElectrifiedSessionState Clone() => new() {
        SchemaVersion = SchemaVersion,
        EnergyKwh = EnergyKwh,
        Soc = Soc,
        DistanceTravelledM = DistanceTravelledM,
        TotalConsumedKwh = TotalConsumedKwh,
        TotalRegenKwh = TotalRegenKwh,
        TotalChargedKwh = TotalChargedKwh,
        TotalAuxKwh = TotalAuxKwh,
        TotalCompressorKwh = TotalCompressorKwh,
        Paused = Paused,
        SimTimeSeconds = SimTimeSeconds,
    };

    /// <summary>
    /// Parse and validate a session snapshot. Returns false with a specific reason for empty/invalid
    /// JSON, unsupported schema versions and out-of-range values; never throws for bad input.
    /// </summary>
    public static bool TryFromJson(string? json, out ElectrifiedSessionState? state, out string error) {
        state = null;
        if (string.IsNullOrWhiteSpace(json)) {
            error = "empty session JSON";
            return false;
        }

        ElectrifiedSessionState? parsed;
        try {
            parsed = JsonSerializer.Deserialize<ElectrifiedSessionState>(json, JsonOptions);
        } catch (JsonException exception) {
            error = $"invalid session JSON: {exception.Message}";
            return false;
        }

        if (parsed == null) {
            error = "session JSON deserialized to null";
            return false;
        }

        if (parsed.SchemaVersion != CurrentSchemaVersion) {
            error = $"unsupported session schema version {parsed.SchemaVersion} " +
                    $"(expected {CurrentSchemaVersion})";
            return false;
        }

        if (!float.IsFinite(parsed.EnergyKwh) || parsed.EnergyKwh < 0f) {
            error = "session energy is not a finite non-negative value";
            return false;
        }

        if (!float.IsFinite(parsed.Soc) || parsed.Soc < 0f || parsed.Soc > 1f) {
            error = "session SOC is outside [0,1]";
            return false;
        }

        if (!float.IsFinite(parsed.DistanceTravelledM) || parsed.DistanceTravelledM < 0f) {
            error = "session distance is not a finite non-negative value";
            return false;
        }

        if (!IsFiniteNonNegative(parsed.TotalConsumedKwh) ||
            !IsFiniteNonNegative(parsed.TotalRegenKwh) ||
            !IsFiniteNonNegative(parsed.TotalChargedKwh) ||
            !IsFiniteNonNegative(parsed.TotalAuxKwh) ||
            !IsFiniteNonNegative(parsed.TotalCompressorKwh)) {
            error = "session energy totals must be finite and non-negative";
            return false;
        }

        if (!float.IsFinite(parsed.SimTimeSeconds) || parsed.SimTimeSeconds < 0f) {
            error = "session simulated time is not a finite non-negative value";
            return false;
        }

        state = parsed;
        error = "";
        return true;
    }

    /// <summary>Parse a session snapshot, throwing with the explicit reason when invalid.</summary>
    public static ElectrifiedSessionState FromJson(string? json) {
        if (!TryFromJson(json, out ElectrifiedSessionState? state, out string error)) {
            throw new InvalidOperationException(error);
        }

        return state!;
    }

    static bool IsFiniteNonNegative(float value) => float.IsFinite(value) && value >= 0f;
}
