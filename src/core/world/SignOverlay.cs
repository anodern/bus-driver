using System;
using BusDriver.Core.fs;

namespace BusDriver.Core.world;

/// <summary>Kind of text/image plate attached to a navigation sign board.</summary>
public enum SignOverlayKind {
    /// <summary>City name plate (<c>/model/sign/overlay/city.pmd</c>).</summary>
    City,
    /// <summary>Second city-name plate variant (<c>city2</c> slot; no shipped model uses it).</summary>
    City2,
    /// <summary>Highway shield plate (<c>road.pmd</c>).</summary>
    Road,
    /// <summary>Compass direction plate (<c>dir.pmd</c>).</summary>
    Dir,
    /// <summary>Lane arrow plate (<c>arrow.pmd</c>).</summary>
    Arrow,
}

/// <summary>
/// Overlay plate rules for navigation sign models.
///
/// The navigation models carry one PMG locator per overlay slot. The locator's full name (from the
/// PMG name block, not the 8-byte token) is the SII unit name of the slot, e.g. <c>sign.city1_0</c>
/// (<c>model_type</c> 0 = city, <c>board_index</c> 0). The board index selects which of the three
/// per-instance sub-records supplies the plate content:
/// <code>
/// board sub-record:  u64 route-shield token | u64 city token | u64 second city token
/// </code>
/// The plate model look is then the PMD look whose token equals that sub-record token. Direction
/// plates take their look from the sign record flag bits instead (no token).
/// </summary>
public static class SignOverlay {
    public const string CityPmd = "/model/sign/overlay/city.pmd";
    public const string RoadPmd = "/model/sign/overlay/road.pmd";
    public const string DirPmd = "/model/sign/overlay/dir.pmd";
    public const string ArrowPmd = "/model/sign/overlay/arrow.pmd";

    /// <summary>
    /// Parses a locator name such as <c>sign.city1_2</c> into its overlay kind and board index.
    /// Returns false for locator names that are not overlay slots.
    /// </summary>
    public static bool TryParseLocatorName(string name, out SignOverlayKind kind, out int boardIndex) {
        kind = default;
        boardIndex = 0;
        if (string.IsNullOrEmpty(name) || !name.StartsWith("sign.", StringComparison.Ordinal)) {
            return false;
        }

        int underscore = name.LastIndexOf('_');
        if (underscore < 0 || underscore == name.Length - 1) {
            return false;
        }
        string typeName = name.Substring("sign.".Length, underscore - "sign.".Length);
        if (!int.TryParse(name.Substring(underscore + 1), out boardIndex) || boardIndex < 0 || boardIndex > 2) {
            return false;
        }

        switch (typeName) {
            case "city1": kind = SignOverlayKind.City; return true;
            case "city2": kind = SignOverlayKind.City2; return true;
            case "road": kind = SignOverlayKind.Road; return true;
            case "dir": kind = SignOverlayKind.Dir; return true;
            case "arrow": kind = SignOverlayKind.Arrow; return true;
            default: return false;
        }
    }

    /// <summary>PMD that carries the plate geometry and texture for an overlay kind.</summary>
    public static string PmdPathFor(SignOverlayKind kind) => kind switch {
        SignOverlayKind.Road => RoadPmd,
        SignOverlayKind.Dir => DirPmd,
        SignOverlayKind.Arrow => ArrowPmd,
        _ => CityPmd,
    };

    public static MbdFile.SignData.SignSubData SubDataFor(MbdFile.SignData sign, int boardIndex) => boardIndex switch {
        0 => sign.data1,
        1 => sign.data2,
        _ => sign.data3,
    };

    /// <summary>
    /// The board sub-record token that supplies content for an overlay kind: route shield, city, or
    /// second city token. Arrow and direction plates do not use a token (their look comes from flags).
    /// </summary>
    public static ulong ContentTokenFor(SignOverlayKind kind, MbdFile.SignData sign, int boardIndex) {
        var sub = SubDataFor(sign, boardIndex);
        return kind switch {
            SignOverlayKind.Road => sub.road,
            SignOverlayKind.City => sub.text1.Value,
            SignOverlayKind.City2 => sub.text2.Value,
            _ => 0,
        };
    }

    /// <summary>
    /// Per-board 2-bit code stored in <see cref="MbdFile.SignData.flag"/> (bits 0-1 board 1,
    /// 2-3 board 2, 4-5 board 3). Decoding: 0 = no arrow plate, 1 = left, 2 = right, 3 = straight.
    /// </summary>
    public static int ArrowCode(MbdFile.SignData sign, int boardIndex) {
        int shift = boardIndex * 2;
        return (int)((sign.flag >> shift) & 0x3);
    }

    /// <summary>
    /// Per-board 4-bit direction code stored in <see cref="MbdFile.SignData.flag"/> (bits 8-11 board 1,
    /// 12-15 board 2, 16-19 board 3). Decoding: 0 = none, 1 = north, 2 = east, 3 = south, 4 = west.
    /// </summary>
    public static int DirCode(MbdFile.SignData sign, int boardIndex) {
        int shift = 8 + boardIndex * 4;
        return (int)((sign.flag >> shift) & 0xF);
    }

    /// <summary>Direction PMD look index (<c>north=0, east=1, south=2, west=3</c>), or -1 for no plate.</summary>
    public static int DirLook(MbdFile.SignData sign, int boardIndex) {
        int code = DirCode(sign, boardIndex);
        return code is >= 1 and <= 4 ? code - 1 : -1;
    }

    /// <summary>Arrow PMD look index (<c>left=0, right=1, straight=2</c>), or -1 for no plate.</summary>
    public static int ArrowLook(MbdFile.SignData sign, int boardIndex) => ArrowCode(sign, boardIndex) switch {
        1 => 0,
        2 => 1,
        3 => 2,
        _ => -1,
    };

    /// <summary>Look index in <paramref name="pmd"/> whose token name equals <paramref name="token"/>; -1 when absent.</summary>
    public static int FindLookByToken(PmdFile pmd, ulong token) {
        if (token == 0) {
            return -1;
        }
        for (int i = 0; i < pmd.looks.Length; i++) {
            if (pmd.looks[i].Value == token) {
                return i;
            }
        }
        return -1;
    }
}
