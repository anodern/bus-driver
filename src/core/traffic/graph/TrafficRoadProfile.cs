using System;

namespace BusDriver.Core.traffic.graph;

/// <summary>
/// Frozen per-road-look traffic profile (impl-plan §2.2/§4, P1 evidence in docs/ai-traffic-p1-graph.md).
/// <para>
/// Evidence chain (2026-10-24 M1 audit of <c>/map/bus1.mbd</c>):
/// 1. <c>RoadDefLoader.GetLook(roadNum)</c> gives <c>roadSize</c>, <c>roadOffset</c>,
///    <c>laneCountLeft/Right</c>, <c>oneWay</c> for every road look.
/// 2. Lane centres were measured from the PDD prefab port geometry: for all 1099 port attachments the
///    longitudinal and height residual versus the MBD node is 0.002 m / 0.000 m, and the lateral
///    offsets are exact multiples of 4.5 m measured from <c>roadOffset</c> (e.g. look 4:
///    ±4.50/±9.00/±13.50 with roadOffset 2.25). This fixes <see cref="LaneWidth"/> = 4.5 m and
///    centre_k = roadOffset + 4.5*(k+0.5).
/// 3. Two-way looks: <c>lanesPerSide == laneCountLeft</c> for all ten two-way looks (1/3 lanes observed
///    directly). One-way looks: <c>lanesPerSide == ceil(laneCountLeft/2)</c> because both directions
///    share one pavement and the observed offsets straddle the centreline (look 1: ±2.25, look 3:
///    ±2.25/±6.75, look 23: ±2.25/±6.75).
/// 4. Travel direction: for two-way looks the PDD port evidence is unambiguous about sides — ports that
///    leave/enter at the road end node always attach on the +lateral (right) side, ports at the start
///    node on the -lateral side — i.e. right-hand traffic: +lateral lanes travel start→end. One-way
///    looks have no side asymmetry, so the per-road travel direction is inferred at bake time from the
///    port match counts (see <see cref="TrafficGraphBuilder"/>); a one-way road without port evidence is
///    baked as AI-forbidden instead of guessed.
/// </para>
/// </summary>
public readonly struct TrafficRoadProfile {
    public readonly uint LookId;
    /// <summary>Lanes per side of the centreline (0 = road carries no traffic).</summary>
    public readonly int LanesPerSide;
    /// <summary>Lane width in metres (4.5 m for every look, measured).</summary>
    public readonly float LaneWidth;
    /// <summary>True when both sides carry the same travel direction.</summary>
    public readonly bool OneWay;
    /// <summary>Speed limit (m/s) — documented class default, NOT read from game data (none exists).</summary>
    public readonly float SpeedLimit;
    /// <summary>False when the profile is not backed by sufficient port evidence; such roads get no lanes.</summary>
    public readonly bool Verified;
    public readonly string Notes;

    public TrafficRoadProfile(uint lookId, int lanesPerSide, bool oneWay, float speedLimit, bool verified, string notes) {
        LookId = lookId;
        LanesPerSide = lanesPerSide;
        LaneWidth = TrafficRoadProfiles.LaneWidth;
        OneWay = oneWay;
        SpeedLimit = speedLimit;
        Verified = verified;
        Notes = notes;
    }
}

/// <summary>Frozen look table for the 28 road looks of <c>road.def</c> (17 used by the map).</summary>
public static class TrafficRoadProfiles {
    /// <summary>Measured lane width for every road look (see class remarks of <see cref="TrafficRoadProfile"/>).</summary>
    public const float LaneWidth = 4.5f;

    /// <summary>Urban default limit 50 km/h. Documented default: the game data has no speed limit field.</summary>
    public const float CitySpeedLimit = 13.888889f;

    /// <summary>Highway default limit 80 km/h. Documented default: the game data has no speed limit field.</summary>
    public const float HighwaySpeedLimit = 22.222223f;

    const string City = "city look: lane centres measured from PDD ports, 2-way=RHT, speed=documented class default";
    const string Highway = "hw look: lane centres measured from PDD ports, 2-way=RHT, speed=documented class default";
    const string Weak = " (weak port sample, cross-checked with laneCount)";
    const string Unused = "unused by bus1.mbd - no traffic lanes";

    static readonly TrafficRoadProfile[] Table = [
        // look, lanesPerSide, oneWay, speed, verified, notes
        new(0, 0, false, 0f, false, Unused),
        new(1, 1, true, CitySpeedLimit, true, City + " one-way: 2 lanes total (±2.25)"),
        new(2, 1, false, CitySpeedLimit, true, City + " 2 lanes total (±4.50, 226 samples)"),
        new(3, 2, true, CitySpeedLimit, true, City + " one-way: 4 lanes total (±2.25/±6.75)"),
        new(4, 3, false, CitySpeedLimit, true, City + " 6 lanes total (±4.50/±9.00/±13.50, 446 samples)"),
        new(5, 3, false, HighwaySpeedLimit, true, Highway + " 6 lanes total (99 samples)"),
        new(6, 0, false, 0f, false, Unused),
        new(7, 0, false, 0f, false, Unused),
        new(8, 0, false, 0f, false, Unused),
        new(9, 1, false, HighwaySpeedLimit, true, Highway + " 2 lanes total (18 samples)"),
        new(10, 1, true, CitySpeedLimit, true, City + " one-way: 2 lanes total, only -2.25 observed" + Weak),
        new(11, 0, false, 0f, false, Unused),
        new(12, 0, false, 0f, false, Unused),
        new(13, 0, false, 0f, false, Unused),
        new(14, 1, true, CitySpeedLimit, true, City + " one-way: 2 lanes total (±2.25, 4 samples)"),
        new(15, 1, false, CitySpeedLimit, true, City + " 2 lanes total (±4.50, 12 samples)"),
        new(16, 1, true, CitySpeedLimit, true, City + " one-way: 2 lanes total, -2.25 dominant" + Weak),
        new(17, 0, false, 0f, false, Unused),
        new(18, 3, false, HighwaySpeedLimit, true, Highway + " 6 lanes total (48 samples)"),
        new(19, 1, false, HighwaySpeedLimit, true, Highway + " 2 lanes total (2 samples)" + Weak),
        new(20, 1, false, HighwaySpeedLimit, true, Highway + " 2 lanes total (20 samples)"),
        new(21, 0, false, 0f, false, Unused),
        new(22, 1, true, CitySpeedLimit, true, City + " one-way: 2 lanes total (±2.25, 12 samples)"),
        new(23, 2, true, CitySpeedLimit, true, City + " one-way: 4 lanes total (±2.25/±6.75, 24 samples)" + Weak),
        new(24, 1, false, CitySpeedLimit, true, City + " 2 lanes total (±4.50, 58 samples)"),
        new(25, 1, false, CitySpeedLimit, true, City + " 2 lanes total (2 samples)" + Weak),
        new(26, 0, false, 0f, false, Unused),
        new(27, 0, false, 0f, false, Unused),
    ];

    /// <summary>All 28 known looks (index = look id).</summary>
    public static ReadOnlySpan<TrafficRoadProfile> All => Table;

    /// <summary>Number of looks that carry traffic lanes.</summary>
    public static int VerifiedCount {
        get {
            int n = 0;
            for (int i = 0; i < Table.Length; i++) {
                if (Table[i].Verified && Table[i].LanesPerSide > 0) {
                    n++;
                }
            }

            return n;
        }
    }

    /// <summary>Looks that exist in the map but are deliberately disabled.</summary>
    public static int DisabledCount => Table.Length - VerifiedCount;

    public static bool TryGet(uint lookId, out TrafficRoadProfile profile) {
        if (lookId < Table.Length) {
            profile = Table[lookId];
            return true;
        }

        profile = default;
        return false;
    }

    /// <summary>Profile for a look id; disabled/unknown looks return a zero profile.</summary>
    public static TrafficRoadProfile Get(uint lookId) => lookId < Table.Length ? Table[lookId] : default;
}
