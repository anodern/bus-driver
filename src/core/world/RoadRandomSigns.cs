using System;
using System.Collections.Generic;
using BusDriver.Core.fs;

namespace BusDriver.Core.world;

/// <summary>
/// Third sign source: the random street furniture generated along ordinary city roads from the
/// <c>random_signs</c> pool in <c>sign.def</c>.
///
/// <para>The engine only fills roads that pass every one of these checks:</para>
/// <list type="bullet">
/// <item><c>CityRoad</c> flag set (0x00080000), and the editor's "no random objects" flag clear
/// (0x00002000);</item>
/// <item>neither side has the two mutually exclusive sidewalk flags set at once
/// (left 0x00000300, right 0x00000C00);</item>
/// <item>both sides carry a paved sidewalk material (sidewalk index != 7 and &lt; 10);</item>
/// </list>
///
/// <para>Each qualifying road receives 3–5 objects: a random type from the pool, a random position
/// along the segment, a random side and a lateral offset just outside the kerb
/// (<c>1.8 m + rand·2 m</c> beyond the pavement edge). The layout is deterministic per road origin
/// (small LCG) so the map looks the same on every load.</para>
/// </summary>
public static class RoadRandomSigns {
    public const uint CityRoadFlag = 0x00080000;
    public const uint NoRandomSignFlag = 0x00002000;
    const uint LeftSidewalkPair = 0x00000300;
    const uint RightSidewalkPair = 0x00000C00;
    const float KerbReach = 1.0f;
    const uint LcgModulus = 0x222C0;

    /// <summary>True when the road receives random street furniture.</summary>
    public static bool Applies(MbdFile.Road road) {
        uint flag = road.flag;
        if ((flag & CityRoadFlag) == 0 || (flag & NoRandomSignFlag) != 0) {
            return false;
        }
        if ((flag & LeftSidewalkPair) == LeftSidewalkPair || (flag & RightSidewalkPair) == RightSidewalkPair) {
            return false;
        }
        return IsPavedSidewalk(road.dataLeft.sidewalk) && IsPavedSidewalk(road.dataRight.sidewalk);
    }

    static bool IsPavedSidewalk(ushort sidewalk) => sidewalk != 7 && sidewalk < 10;

    /// <summary>Street furniture instances of one road (empty when the road does not qualify).</summary>
    public static IEnumerable<SignInstance> Enumerate(MbdFile.Road road, uint originIndex) {
        if (!Applies(road)) {
            yield break;
        }
        var pool = SignDefLoader.RandomSigns;
        if (pool.Count == 0) {
            yield break;
        }

        var look = RoadDefLoader.GetLook(road.roadNum);
        float pavementHalf = look.roadSize + look.roadOffset;
        uint seed = Seed(originIndex);
        int count = 3 + (int)(Next(ref seed) % 3);

        for (int i = 0; i < count; i++) {
            uint signNum = pool[(int)(Next(ref seed) % (uint)pool.Count)];
            float posCoef = Next(ref seed) / (float)LcgModulus;
            bool leftSide = (Next(ref seed) & 1u) != 0;
            float extra = 1.8f + 2f * (Next(ref seed) / (float)LcgModulus);
            float sidewalk = leftSide ? road.SidewalkWidthL : road.SidewalkWidthR;
            float outer = MathF.Max(0f, sidewalk - 1f);
            float lateral = pavementHalf + KerbReach + MathF.Min(extra, outer + 1f);
            yield return new SignInstance {
                SignNum = signNum,
                Offset = leftSide ? -lateral : lateral,
                PosCoef = posCoef,
                Height = 0.01f * (leftSide ? road.dataLeft.height : road.dataRight.height),
                Rotation = 0f,
                Flag = 0u,
                Data = null,
            };
        }
    }

    static uint Seed(uint originIndex) => (originIndex * 0x9E3779B1u + 0x12345u) % LcgModulus;

    static uint Next(ref uint seed) {
        seed = (seed * 0xF25u + 0x7385u) % LcgModulus;
        return seed;
    }
}
