namespace BusDriver.Core.Game;

/// <summary>
/// Project-side holder for the retail mission-rating thresholds.
///
/// <para><b>Evidence (observed, 2026-11-12)</b>: the result unit builder <c>FUN_004e06e0</c>
/// (vtable <c>+0x40</c> of <c>base_mission_ctrl_u</c>, called from <c>0x4E2EB0</c>) registers four
/// flagged integers through <c>FUN_004e4890</c>: <c>{2, 20, 200, 2000}</c>, with value-object flags
/// <c>+0x18 = 0x237</c> and <c>+0x19 = 0x23</c> (docs/scoring-events-exe-recon.md §4.9).</para>
///
/// <para><b>Unknown</b>: the decompiled builder does not compare any score, and no reader of those
/// four entries has been located (no rating row in either retail result screenshot). Their unit and
/// ordering (per-mille? score tiers? per-category thresholds?) are therefore unknown. This type keeps
/// the observed constants and a single place for the mapping, but deliberately does <b>not</b>
/// evaluate a rating — <see cref="TryEvaluate"/> always returns false until a reader is evidenced.
/// Do not display a numeric rating or persist one based on this class.</para>
/// </summary>
public static class MissionRating {
    /// <summary>No rating has been determined (the retail mapping is unknown).</summary>
    public const int Unknown = -1;

    /// <summary>
    /// The four integers registered by <c>FUN_004e06e0</c>, in registration order. The semantics are
    /// unknown; the order is preserved exactly as decompiled.
    /// </summary>
    public static readonly int[] ObservedThresholds = [2, 20, 200, 2000];

    /// <summary>True only when the mapping from mission metrics to a rating is evidenced.</summary>
    public static bool MappingKnown => false;

    /// <summary>
    /// Returns false and <see cref="Unknown"/> today. Kept as the single seam so the rating can be
    /// wired once the reader of the retail result unit (and the compared metric) is evidenced.
    /// </summary>
    public static bool TryEvaluate(int totalScore, out int rating) {
        _ = totalScore;
        rating = Unknown;
        return false;
    }
}
