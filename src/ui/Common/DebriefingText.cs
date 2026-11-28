using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core.Game;

namespace BusDriver.UI;

/// <summary>
/// Localized mission-debriefing lines (M5, docs/ui-development-plan.md §5): the result panel used to
/// print the English <see cref="RouteDebriefing.Lines"/> baked by the gameplay layer; this helper
/// rebuilds the same information from the structured fields through the <c>ui_debrief_*</c> keys so
/// all 12 shipped locales render the block (i18n data supplies the translations, the English fallbacks
/// below keep a missing row harmless).
///
/// <para>Layout follows the observed retail result screen (docs/scoring-parity-report.md §6): a
/// passengers row (count + points), a punctuality row (percent + points), driving bonus and penalty
/// rows (event count + points) and a total-score row; electrified missions append the two energy
/// lines. Line order is stable so callers can rely on it (self-tests assert 5 / 7 lines).</para>
/// </summary>
public static class DebriefingText {
    // ---- i18n keys (English fallbacks are inline; i18n/ui/<locale>.csv carries the translations) ----
    public const string KeyPassengers = "ui_debrief_passengers";
    public const string KeyPunctuality = "ui_debrief_punctuality";
    public const string KeyDrivingBonus = "ui_debrief_driving_bonus";
    public const string KeyDrivingPenalty = "ui_debrief_driving_penalty";
    public const string KeyTotal = "ui_debrief_total";
    public const string KeyEnergy = "ui_debrief_energy";
    public const string KeyEnergySoc = "ui_debrief_energy_soc";

    // ---- S2 scoring breakdown rows (result panel, one row per source family) --------------------
    public const string KeyBreakdownCollision = "ui_debrief_breakdown_collision";
    public const string KeyBreakdownViolation = "ui_debrief_breakdown_violation";
    public const string KeyBreakdownLate = "ui_debrief_breakdown_late";
    public const string KeyBreakdownWrongStop = "ui_debrief_breakdown_wrong_stop";
    public const string KeyBreakdownMileage = "ui_debrief_breakdown_mileage";
    public const string KeyBreakdownTime = "ui_debrief_breakdown_time";
    public const string KeyBreakdownSkipped = "ui_debrief_breakdown_skipped";

    public const string FallbackPassengers = "Passengers transported: {0} ({1} points)";
    public const string FallbackPunctuality = "Punctuality: {0}% ({1} points)";
    public const string FallbackDrivingBonus = "Driving bonus: {0} ({1} points)";
    public const string FallbackDrivingPenalty = "Driving penalty: {0} ({1})";
    public const string FallbackTotal = "Total score: {0}";
    public const string FallbackEnergy = "Energy: {0} kWh consumed, {1} kWh regen, {2} kWh charged";
    public const string FallbackEnergySoc = "SOC {0} -> {1} over {2} km ({3} kWh/km)";
    public const string FallbackBreakdownCollision = "Collisions: {0} ({1})";
    public const string FallbackBreakdownViolation = "Traffic violations: {0} ({1})";
    public const string FallbackBreakdownLate = "Late segments: {0} ({1})";
    public const string FallbackBreakdownWrongStop = "Wrong stops: {0} ({1})";
    public const string FallbackBreakdownMileage = "Mileage bonus: {0} awards ({1})";
    public const string FallbackBreakdownTime = "Time limit: {0}";
    public const string FallbackBreakdownSkipped = "Skipped stops: {0}, left behind: {1} ({2})";

    /// <summary>Placeholder for a breakdown row whose score source is unavailable.</summary>
    public const string BreakdownNotAvailable = "n/a";

    /// <summary>Number of scoring-breakdown rows (collision, violation, late, wrong stop, mileage, time, skipped stops).</summary>
    public const int BreakdownLineCount = 7;

    /// <summary>Placeholder used when the route data has no planned mission duration.</summary>
    public const string PlannedNotAvailable = "n/a";

    /// <summary>Number of lines for a diesel mission (four observed rows + total).</summary>
    public const int DieselLineCount = 5;

    /// <summary>
    /// Number of lines for a diesel prison mission: the observed prison controller omits the
    /// passengers row, leaving punctuality / driving bonus / driving penalty + total.
    /// </summary>
    public const int PrisonDieselLineCount = 4;

    /// <summary>Prison lines plus the two energy lines for electrified missions.</summary>
    public const int PrisonElectrifiedLineCount = 6;

    /// <summary>Number of lines for an electrified (BEV / hybrid) mission.</summary>
    public const int ElectrifiedLineCount = 7;

    /// <summary>Builds the debriefing lines without route context (planned time becomes "n/a").</summary>
    public static string[] BuildLines(RouteDebriefing? debriefing) => BuildLines(debriefing, route: null);

    /// <summary>
    /// Builds the six (diesel) or eight (electrified) debriefing lines. <paramref name="route"/> is
    /// only used for the planned mission duration (<see cref="RouteDefinition.TotalPlannedSeconds"/>,
    /// when the route has a timetable); pass <c>null</c> when it is not available and the line reports
    /// <see cref="PlannedNotAvailable"/>.
    /// </summary>
    public static string[] BuildLines(RouteDebriefing? debriefing, RouteDefinition? route) {
        if (debriefing is null) {
            return Array.Empty<string>();
        }

        var lines = new List<string>(ElectrifiedLineCount);

        // Observed original result panel (docs/scoring-parity-report.md §6): four rows with the
        // count/percent on the left and the points on the right, then the total score row. The
        // prison controller omits the passengers row (three rows + total).
        if (!IsPrison(debriefing)) {
            lines.Add(Format(KeyPassengers, FallbackPassengers,
                Integer(debriefing.PassengersTransported),
                Integer(debriefing.PassengersPoints)));
        }

        lines.Add(Format(KeyPunctuality, FallbackPunctuality,
            Integer(debriefing.PunctualityScore),
            Integer(debriefing.PunctualityPoints)));

        lines.Add(Format(KeyDrivingBonus, FallbackDrivingBonus,
            Integer(debriefing.DrivingBonusCount),
            Integer(debriefing.DrivingBonusPoints)));

        lines.Add(Format(KeyDrivingPenalty, FallbackDrivingPenalty,
            Integer(debriefing.DrivingPenaltyCount),
            Integer(debriefing.DrivingPenaltyPoints)));

        lines.Add(Format(KeyTotal, FallbackTotal, Integer(debriefing.TotalScore)));

        if (debriefing.Electrified) {
            lines.Add(Format(KeyEnergy, FallbackEnergy,
                Fixed(debriefing.EnergyConsumedKwh, 1),
                Fixed(debriefing.EnergyRegenKwh, 1),
                Fixed(debriefing.EnergyChargedKwh, 1)));

            lines.Add(Format(KeyEnergySoc, FallbackEnergySoc,
                Percent(debriefing.EnergyStartSoc),
                Percent(debriefing.EnergyEndSoc),
                Fixed(debriefing.EnergyDistanceKm, 1),
                Fixed(debriefing.EnergyKwhPerKm, 2)));
        }

        return lines.ToArray();
    }

    /// <summary>
    /// Builds the seven scoring-breakdown rows (S2): collisions, traffic violations, late segments,
    /// wrong stops, mileage awards, the time-limit bonus and skipped stops / capacity left-behind.
    /// Every row is always present so the panel layout is stable; a row with no events reports
    /// <c>0 (+0)</c>, and the time row reports <see cref="BreakdownNotAvailable"/> when the route has
    /// no timetable.
    /// </summary>
    public static string[] BuildBreakdownLines(RouteDebriefing? debriefing) {
        if (debriefing is null) {
            return Array.Empty<string>();
        }

        return [
            Format(KeyBreakdownCollision, FallbackBreakdownCollision,
                Integer(debriefing.CollisionCount), Signed(debriefing.CollisionPoints)),
            Format(KeyBreakdownViolation, FallbackBreakdownViolation,
                Integer(debriefing.ViolationCount), Signed(debriefing.ViolationPoints)),
            Format(KeyBreakdownLate, FallbackBreakdownLate,
                Integer(debriefing.LateSegments), Signed(debriefing.LateSegmentPoints)),
            Format(KeyBreakdownWrongStop, FallbackBreakdownWrongStop,
                Integer(debriefing.WrongStopCount), Signed(debriefing.WrongStopPoints)),
            Format(KeyBreakdownMileage, FallbackBreakdownMileage,
                Integer(debriefing.MileageBonusCount), Signed(debriefing.MileageBonusPoints)),
            Format(KeyBreakdownTime, FallbackBreakdownTime,
                debriefing.TimetableAvailable ? Signed(debriefing.PunctualityPoints) : BreakdownNotAvailable),
            Format(KeyBreakdownSkipped, FallbackBreakdownSkipped,
                Integer(debriefing.SkippedStopCount),
                Integer(debriefing.LeftBehindPassengers),
                Signed(debriefing.SkippedStopPoints + debriefing.LeftBehindPoints)),
        ];
    }

    /// <summary>True when the debriefing is an electrified one (two extra energy lines).</summary>
    public static bool IsElectrified(RouteDebriefing? debriefing) => debriefing?.Electrified == true;

    /// <summary>True for prison routes, whose observed result panel omits the passengers row.</summary>
    public static bool IsPrison(RouteDebriefing? debriefing) =>
        debriefing?.ControllerKind == MissionControllerKind.Prison;

    /// <summary>Expected number of lines for the given debriefing.</summary>
    public static int ExpectedLineCount(RouteDebriefing? debriefing) {
        if (IsPrison(debriefing)) {
            return IsElectrified(debriefing) ? PrisonElectrifiedLineCount : PrisonDieselLineCount;
        }
        return IsElectrified(debriefing) ? ElectrifiedLineCount : DieselLineCount;
    }

    // ---------------------------------------------------------------- formatting

    static string Format(string key, string fallback, params object[] arguments) =>
        string.Format(CultureInfo.InvariantCulture, Tr(key, fallback), arguments);

    static string Tr(string key, string fallback) => UiL10n.Tr(key, fallback);

    static string Integer(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Formats a signed points value as <c>+N</c> / <c>-N</c> / <c>0</c>.</summary>
    static string Signed(int value) => value > 0
        ? "+" + value.ToString(CultureInfo.InvariantCulture)
        : value.ToString(CultureInfo.InvariantCulture);

    static string Fixed(float value, int decimals) {
        if (float.IsNaN(value) || float.IsInfinity(value)) {
            return "0";
        }

        return value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    static string Percent(float value) {
        if (float.IsNaN(value) || float.IsInfinity(value)) {
            return "0";
        }

        return Integer((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 100f, MidpointRounding.AwayFromZero));
    }
}
