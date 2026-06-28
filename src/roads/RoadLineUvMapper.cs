using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver;

public enum RoadLineKind {
    EdgeWhite,
    EdgeYellow,
    LaneDash,
    CenterSingle,
    CenterDouble,
}

public readonly struct RoadLineStrip {
    public readonly float LateralOffset;
    public readonly RoadLineKind Kind;

    public RoadLineStrip(float lateralOffset, RoadLineKind kind) {
        LateralOffset = lateralOffset;
        Kind = kind;
    }
}

/// <summary>
/// Builds thin (10 cm) road marking strips at def-driven lateral positions.
/// lines.dds is 128×256 with 8 horizontal atlas columns (U band width = 0.125).
/// </summary>
public static class RoadLineUvMapper {
    /// <summary>Half-width of each marking strip in meters (total width = 10 cm).</summary>
    public const float StripHalfWidth = 0.05f;

    /// <summary>V tiling along road (half of road surface 0.25 → dash length ×2).</summary>
    public const float LineVCoordFactor = 0.125f;

    // Column centers for lines.dds (128 px wide, 8 columns).
    const float UCol1 = 0.1875f;   // solid white
    const float UCol2 = 0.3125f;   // white dash style 0
    const float UCol3 = 0.4375f;   // white dash style 1
    const float UCol4 = 0.5625f;   // white dash style 2
    const float UCol5 = 0.6875f;   // yellow single
    const float UCol6 = 0.8125f;   // yellow double / solid yellow edge

    const float UBandStep = 0.125f;

    public static bool ShouldGenerateLines(RoadLookData look) => look.HasLineMarkings();

    public static IReadOnlyList<RoadLineStrip> CollectStrips(RoadLookData look) {
        if (look.oneWay) {
            return CollectOneWayStrips(look);
        }
        return CollectTwoWayStrips(look);
    }

    static IReadOnlyList<RoadLineStrip> CollectTwoWayStrips(RoadLookData look) {
        var strips = new List<RoadLineStrip>();

        CollectSideStrips(strips, look, isLeft: true);
        CollectCenterStrips(strips, look);
        CollectSideStrips(strips, look, isLeft: false);

        return strips;
    }

    /// <summary>
    /// Per-side lane markings. Controlled by <see cref="RoadLookData.whiteStyle"/>:
    /// 2=city (dashed incl. before empty shoulder), 1=hw (solid outer edge), 0=dashes only.
    /// </summary>
    static void CollectSideStrips(List<RoadLineStrip> strips, RoadLookData look, bool isLeft) {
        int laneCount = isLeft ? look.laneCountLeft : look.laneCountRight;
        if (laneCount <= 0) {
            return;
        }

        float sign = isLeft ? -1f : 1f;
        float inner = look.roadOffset;

        if (look.whiteStyle >= 2) {
            AppendCityShoulderMarks(strips, inner, look.roadSize, laneCount, signed: true, sign);
        } else if (look.whiteStyle == 1) {
            AppendHwShoulderMarks(strips, inner, look.roadSize, laneCount, signed: true, sign);
        } else {
            AppendLaneDashesOnly(strips, inner, look.roadSize, laneCount, signed: true, sign);
        }
    }

    static void CollectCenterStrips(List<RoadLineStrip> strips, RoadLookData look) {
        if (look.roadOffset > 0.1f && look.centerLine > 0) {
            var centerKind = look.doubleWLine ? RoadLineKind.CenterDouble : RoadLineKind.CenterSingle;
            strips.Add(new RoadLineStrip(-look.roadOffset, centerKind));
            strips.Add(new RoadLineStrip(+look.roadOffset, centerKind));
        } else if (look.centerLine > 0 && look.roadOffset <= 0.1f) {
            strips.Add(new RoadLineStrip(0f, look.doubleWLine ? RoadLineKind.CenterDouble : RoadLineKind.CenterSingle));
        }
    }

    /// <summary>
    /// One-way: city shoulder layout (dashed before empty lane), no yellow lines.
    /// Uses city layout when whiteStyle>=2, otherwise same city rules for all one-way roads.
    /// </summary>
    static IReadOnlyList<RoadLineStrip> CollectOneWayStrips(RoadLookData look) {
        var strips = new List<RoadLineStrip>();
        int lanes = look.laneCountLeft;
        float outer = look.roadSize;

        float rangeMin;
        float rangeMax;
        if (look.laneCountRight == 0 && lanes > 0) {
            rangeMin = -outer;
            rangeMax = 0f;
        } else if (lanes == 0 && look.laneCountRight > 0) {
            lanes = look.laneCountRight;
            rangeMin = 0f;
            rangeMax = outer;
        } else {
            lanes = Math.Max(lanes, 1);
            rangeMin = -outer;
            rangeMax = outer;
        }

        float span = rangeMax - rangeMin;
        if (look.whiteStyle == 1) {
            AppendHwShoulderMarks(strips, rangeMin, span, lanes, signed: false, sign: 1f);
        } else {
            AppendCityShoulderMarks(strips, rangeMin, span, lanes, signed: false, sign: 1f);
        }

        return strips;
    }

    /// <summary>City (whiteStyle>=2): dashed at every boundary incl. driving|empty; no outer edge line.</summary>
    static void AppendCityShoulderMarks(
        List<RoadLineStrip> strips,
        float origin,
        float span,
        int laneCount,
        bool signed,
        float sign) {
        if (laneCount <= 0 || span < 1e-4f) {
            return;
        }

        int slots = laneCount + 1;
        float laneWidth = span / slots;
        for (int i = 1; i <= laneCount; i++) {
            float offset = origin + i * laneWidth;
            strips.Add(new RoadLineStrip(signed ? sign * Math.Abs(offset) : offset, RoadLineKind.LaneDash));
        }
    }

    /// <summary>Highway (whiteStyle==1): dashed between lanes; solid white at outer edge.</summary>
    static void AppendHwShoulderMarks(
        List<RoadLineStrip> strips,
        float origin,
        float span,
        int laneCount,
        bool signed,
        float sign) {
        if (laneCount <= 0 || span < 1e-4f) {
            return;
        }

        float laneWidth = span / laneCount;
        for (int i = 1; i < laneCount; i++) {
            float offset = origin + i * laneWidth;
            strips.Add(new RoadLineStrip(signed ? sign * Math.Abs(offset) : offset, RoadLineKind.LaneDash));
        }

        float outer = origin + span;
        strips.Add(new RoadLineStrip(signed ? sign * Math.Abs(outer) : outer, RoadLineKind.EdgeWhite));
    }

    /// <summary>whiteStyle==0: dashed between driving lanes only.</summary>
    static void AppendLaneDashesOnly(
        List<RoadLineStrip> strips,
        float origin,
        float span,
        int laneCount,
        bool signed,
        float sign) {
        if (laneCount <= 1 || span < 1e-4f) {
            return;
        }

        float laneWidth = span / laneCount;
        for (int i = 1; i < laneCount; i++) {
            float offset = origin + i * laneWidth;
            strips.Add(new RoadLineStrip(signed ? sign * Math.Abs(offset) : offset, RoadLineKind.LaneDash));
        }
    }

    public static float GetAtlasU(RoadLineKind kind, RoadLookData look) {
        return kind switch {
            RoadLineKind.EdgeWhite => UCol1,
            // UCol5 is empty in lines.dds; yellow markings use UCol6.
            RoadLineKind.EdgeYellow => UCol6,
            RoadLineKind.LaneDash => GetWhiteDashU(look),
            RoadLineKind.CenterSingle => UCol5,
            RoadLineKind.CenterDouble => UCol6,
            _ => UCol2,
        };
    }

    static float GetWhiteDashU(RoadLookData look) {
        // When whiteStyle is 0 (common on one-way), fall back to centerLine for dash variant.
        int style = look.whiteStyle > 0 ? look.whiteStyle : look.centerLine;
        float u = style switch {
            1 => UCol3,
            2 => UCol4,
            _ => UCol2,
        };
        if (look.useWhiteHalf && style > 0) {
            u -= UBandStep;
        }
        return u;
    }
}
