using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

static class TerrainTransitionTests {
    public static int Run() {
        int failures = 0;
        failures += AssertEqual(16, TerrainTransitionResolver.GetTransitionColumns(0, true), "default trans");
        failures += AssertEqual(8, TerrainTransitionResolver.GetTransitionColumns((uint)MbdFile.Road.Flag.LeftTrans8, true), "trans8");
        failures += AssertEqual(4, TerrainTransitionResolver.GetTransitionColumns((uint)MbdFile.Road.Flag.LeftTrans4, true), "trans4");
        // 原版没有 32 列档位：两位都置位时按 8 处理。
        failures += AssertEqual(8, TerrainTransitionResolver.GetTransitionColumns(
            (uint)(MbdFile.Road.Flag.LeftTrans4 | MbdFile.Road.Flag.LeftTrans8), true), "trans8+4 -> 8");
        failures += AssertEqual(16, TerrainTransitionResolver.GetTransitionColumns(0, false), "default trans right");
        failures += AssertEqual(8, TerrainTransitionResolver.GetTransitionColumns((uint)MbdFile.Road.Flag.RightTrans8, false), "trans8 right");
        failures += AssertEqual(4, TerrainTransitionResolver.GetTransitionColumns((uint)MbdFile.Road.Flag.RightTrans4, false), "trans4 right");

        // 过渡终点列 k = 本段列数 − (16|8|4)，夹到 ≥ 1。
        // 列 0..k-1 做混合（列 0 = 完全后向邻段剖面），列 ≥ k 为纯本段剖面。
        failures += AssertEqual(4, TerrainTransitionResolver.GetTransitionEndColumn(8, 4), "k = 8-4");
        failures += AssertEqual(1, TerrainTransitionResolver.GetTransitionEndColumn(3, 16), "k clamp >=1");
        failures += AssertEqual(0, TerrainTransitionResolver.GetTransitionEndColumn(1, 16), "k no zone");
        failures += AssertEqual(0, TerrainTransitionResolver.GetTransitionEndColumn(8, 0), "k zero width");

        // 混合因子为 smoothstep（原版：t*t*3 - t*t*t*2），非线性。
        failures += AssertEqual(0f, TerrainTransitionResolver.GetEndBlendFactor(0, 8), "blend node");
        failures += AssertEqual(0.5f, TerrainTransitionResolver.GetEndBlendFactor(4, 8), "blend mid (smoothstep)");
        failures += AssertNear(0.15625f, TerrainTransitionResolver.GetEndBlendFactor(2, 8), "blend quarter");
        failures += AssertEqual(1f, TerrainTransitionResolver.GetEndBlendFactor(8, 8), "blend at k");
        failures += AssertEqual(1f, TerrainTransitionResolver.GetEndBlendFactor(12, 8), "blend past k");
        failures += AssertEqual(0f, TerrainTransitionResolver.SmoothStep(-1f), "smoothstep low clamp");
        failures += AssertEqual(1f, TerrainTransitionResolver.SmoothStep(2f), "smoothstep high clamp");
        failures += AssertEqual(5, TerrainTransitionResolver.ClampTransitionColumns(16, 5), "short transition clamp");
        failures += AssertEqual(0, TerrainTransitionResolver.ClampTransitionColumns(16, 0), "empty transition clamp");

        failures += AssertBoundaryContinuity();
        failures += AssertCoefTransition();
        failures += AssertNoiseAppliedInTransition();
        failures += AssertTransitionRowsKeepTheirTopology();

        Console.WriteLine(failures == 0
            ? "TerrainTransitionTests: PASS"
            : $"TerrainTransitionTests: FAIL ({failures})");
        return failures;
    }

    static int AssertBoundaryContinuity() {
        var profileA = new TerrainProfile {
            height = [0f, 0f, 0f, 0f, 0f],
            step = [2f, 2f, 6f, 12f, 40f],
        };
        var profileB = new TerrainProfile {
            height = [0f, 0.15f, 1.2f, 3f, 8f],
            step = [2f, 2f, 6f, 12f, 40f],
        };

        var prevEnd = TerrainStripSampler.SampleCrossSection(profileA, 1f, 5);
        var nextStart = TerrainStripSampler.SampleCrossSection(
            profileB, 0.5f, 5, 0f, TerrainNoiseLevel.Percent0, TerrainCrossSectionFrame.None,
            profileA, 1f, 0f);

        float maxDelta = 0f;
        for (int i = 0; i < 5; i++) {
            maxDelta = MathF.Max(maxDelta, MathF.Abs(prevEnd[i].HeightY - nextStart[i].HeightY));
            maxDelta = MathF.Max(maxDelta, MathF.Abs(prevEnd[i].LateralDistance - nextStart[i].LateralDistance));
        }

        if (maxDelta > 0.001f) {
            Console.WriteLine($"  FAIL boundary continuity: maxDelta={maxDelta:F4}");
            return 1;
        }

        return 0;
    }

    static int AssertCoefTransition() {
        var profile = new TerrainProfile {
            height = [0f, -0.1f, -0.6f, -2f, -6f],
            step = [5f, 5f, 5f, 5f, 20f],
        };

        float at0 = TerrainStripSampler.SampleCrossSection(
            profile, 1.4f, 4, 0f, TerrainNoiseLevel.Percent0, TerrainCrossSectionFrame.None,
            profile, 2f, 0f, blendHeightOffsetMeters: 0f, blendTerrQuad: 4)[1].HeightY;

        float atMid = TerrainStripSampler.SampleCrossSection(
            profile, 1.4f, 4, 0f, TerrainNoiseLevel.Percent0, TerrainCrossSectionFrame.None,
            profile, 2f, 0.5f, blendHeightOffsetMeters: 0f, blendTerrQuad: 4)[1].HeightY;

        float atEnd = TerrainStripSampler.SampleCrossSection(
            profile, 1.4f, 4, 0f, TerrainNoiseLevel.Percent0, TerrainCrossSectionFrame.None,
            profile, 2f, 1f, blendHeightOffsetMeters: 0f, blendTerrQuad: 4)[1].HeightY;

        float expected0 = -0.6f * 2f;
        float expectedEnd = -0.6f * 1.4f;
        float expectedMid = expected0 + (expectedEnd - expected0) * 0.5f;

        int failures = 0;
        failures += AssertNear(expected0, at0, "coef trans start");
        failures += AssertNear(expectedMid, atMid, "coef trans mid");
        failures += AssertNear(expectedEnd, atEnd, "coef trans end");
        return failures;
    }

    static int AssertTransitionRowsKeepTheirTopology() {
        var prevProfile = new TerrainProfile {
            height = [0f, -0.3f, -1f, -4f],
            step = [5f, 5f, 5f, 20f],
        };
        var curProfile = new TerrainProfile {
            height = [0f, -0.1f, -0.6f, -2f, -6f, -30f],
            step = [5f, 5f, 5f, 5f, 20f, 30f],
        };

        var rows = TerrainStripSampler.SampleCrossSection(
            curProfile, 1.4f, 6, 0f, TerrainNoiseLevel.Percent0, TerrainCrossSectionFrame.None,
            prevProfile, 2f, 0f, blendHeightOffsetMeters: 0f, blendTerrQuad: 4);

        float row5Lat = rows[4].LateralDistance;
        float expectedLat = TerrainRowLayout.GetLateralOffset(prevProfile, 5);
        if (MathF.Abs(row5Lat - expectedLat) > 0.01f) {
            Console.WriteLine($"  FAIL transition row topology lateral: expected {expectedLat:F2}, got {row5Lat:F2}");
            return 1;
        }

        float prevOuterH = TerrainRowLayout.GetProfileHeight(prevProfile, 5) * 2f;
        if (MathF.Abs(rows[4].HeightY - prevOuterH) > 0.01f) {
            Console.WriteLine($"  FAIL transition row topology height: expected {prevOuterH:F2}, got {rows[4].HeightY:F2}");
            return 1;
        }

        return 0;
    }

    /// <summary>
    /// 原版对该处**无条件**加噪声：
    /// 噪声项位于剖面混合分支之外，
    /// 故过渡混合期间也必须出现同样的按世界坐标查表的位移。
    /// </summary>
    static int AssertNoiseAppliedInTransition() {
        var profile = new TerrainProfile {
            height = [0f, 1f, 2f],
            step = [5f, 5f, 5f],
        };

        // 第 3 行（rowOneBased = 3）的横向距离 = step[0..2] 之和 = 15。
        const float row3Lateral = 15f;
        float anchorX = FindNoisyAnchor(row3Lateral);
        var frame = new TerrainCrossSectionFrame {
            Anchor = new Vec3(anchorX, 0f, 7f),
            LateralDir = new Vec3(1f, 0f, 0f),
            LateralSign = 1f,
        };

        var outside = TerrainStripSampler.SampleCrossSection(
            profile, 1f, 3, 0f, TerrainNoiseLevel.Percent100, frame);

        // 过渡中：混合后高度为 2f + (2f - 2f) * w = 2f（两段剖面相同），噪声应额外叠加。
        var inTransition = TerrainStripSampler.SampleCrossSection(
            profile, 1f, 3, 0f, TerrainNoiseLevel.Percent100, frame,
            profile, 1f, 0.5f);

        // 原版只对横断面索引 > 1 的顶点加噪声：前两行（路缘/人行道）位移恒为 0。
        for (int i = 0; i < 2; i++) {
            if (MathF.Abs(outside[i].HeightY - (i + 1)) > 0.001f) {
                Console.WriteLine($"  FAIL noise row rule: row {i + 1} expected {i + 1}, got {outside[i].HeightY:F4}");
                return 1;
            }
        }

        float expected = 2f + TerrainNoiseSampler.Sample(
            TerrainNoiseLevel.Percent100, anchorX + row3Lateral, 7f);
        if (MathF.Abs(expected - 2f) < 0.001f) {
            Console.WriteLine("  FAIL noise: expected perturbation outside transition");
            return 1;
        }

        if (MathF.Abs(outside[2].HeightY - expected) > 0.001f) {
            Console.WriteLine($"  FAIL noise row3: expected {expected:F4}, got {outside[2].HeightY:F4}");
            return 1;
        }

        // 过渡混合期间同样加噪声（原版无条件施加）：row3 = 2f + 同一个表值。
        if (MathF.Abs(inTransition[2].HeightY - expected) > 0.001f) {
            Console.WriteLine(
                $"  FAIL noise in transition: expected {expected:F4}, got {inTransition[2].HeightY:F4}");
            return 1;
        }

        return 0;
    }

    /// <summary>找一个使该行世界坐标处表值明显非零的锚点 X（表是确定性哈希场，扫描即可）。</summary>
    static float FindNoisyAnchor(float lateral) {
        for (int x = 0; x < 4096; x++) {
            if (MathF.Abs(TerrainNoiseSampler.SampleTable(x + lateral, 7f)) > 0.05f) {
                return x;
            }
        }

        return 0f;
    }

    static int AssertNear(float expected, float actual, string name) {
        if (MathF.Abs(expected - actual) > 0.01f) {
            Console.WriteLine($"  FAIL {name}: expected {expected:F3}, got {actual:F3}");
            return 1;
        }

        return 0;
    }

    static int AssertEqual(int expected, int actual, string name) {
        if (expected != actual) {
            Console.WriteLine($"  FAIL {name}: expected {expected}, got {actual}");
            return 1;
        }

        return 0;
    }

    static int AssertEqual(float expected, float actual, string name) {
        if (MathF.Abs(expected - actual) > 0.001f) {
            Console.WriteLine($"  FAIL {name}: expected {expected}, got {actual}");
            return 1;
        }

        return 0;
    }
}
