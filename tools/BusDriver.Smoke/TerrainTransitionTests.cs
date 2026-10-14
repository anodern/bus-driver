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
        failures += AssertEqual(32, TerrainTransitionResolver.GetTransitionColumns(
            (uint)(MbdFile.Road.Flag.LeftTrans4 | MbdFile.Road.Flag.LeftTrans8), true), "trans32");

        failures += AssertEqual(0f, TerrainTransitionResolver.GetStartBlendFactor(0, 8), "start blend node");
        failures += AssertEqual(0.5f, TerrainTransitionResolver.GetStartBlendFactor(4, 8), "start blend mid");
        failures += AssertEqual(1f, TerrainTransitionResolver.GetStartBlendFactor(8, 8), "start blend end");
        failures += AssertEqual(1f, TerrainTransitionResolver.GetStartBlendFactor(12, 8), "start blend past");
        failures += AssertEqual(5, TerrainTransitionResolver.ClampTransitionColumns(16, 5), "short transition clamp");
        failures += AssertEqual(0, TerrainTransitionResolver.ClampTransitionColumns(16, 0), "empty transition clamp");

        failures += AssertBoundaryContinuity();
        failures += AssertCoefTransition();
        failures += AssertNoiseDisabledInTransition();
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
            profileB, 0.5f, 5, 0f, TerrainNoiseLevel.Percent0, 0, 0,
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
            profile, 1.4f, 4, 0f, TerrainNoiseLevel.Percent0, 1, 0,
            profile, 2f, 0f, blendHeightOffsetMeters: 0f, blendTerrQuad: 4)[1].HeightY;

        float atMid = TerrainStripSampler.SampleCrossSection(
            profile, 1.4f, 4, 0f, TerrainNoiseLevel.Percent0, 1, 4,
            profile, 2f, 0.5f, blendHeightOffsetMeters: 0f, blendTerrQuad: 4)[1].HeightY;

        float atEnd = TerrainStripSampler.SampleCrossSection(
            profile, 1.4f, 4, 0f, TerrainNoiseLevel.Percent0, 1, 8,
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
            curProfile, 1.4f, 6, 0f, TerrainNoiseLevel.Percent0, 0, 0,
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

    static int AssertNoiseDisabledInTransition() {
        var profile = new TerrainProfile {
            height = [0f, 1f],
            step = [5f, 5f],
        };

        float withNoise = TerrainStripSampler.SampleCrossSection(
            profile, 1f, 2, 0f, TerrainNoiseLevel.Percent100, noiseSeed: 42, columnIndex: 3)[1].HeightY;

        float inTransition = TerrainStripSampler.SampleCrossSection(
            profile, 1f, 2, 0f, TerrainNoiseLevel.Percent100, noiseSeed: 42, columnIndex: 3,
            profile, 1f, 0.5f)[1].HeightY;

        if (MathF.Abs(withNoise - 1f) < 0.001f) {
            Console.WriteLine("  FAIL noise: expected perturbation outside transition");
            return 1;
        }

        if (MathF.Abs(inTransition - 1f) > 0.001f) {
            Console.WriteLine($"  FAIL noise in transition: expected 1.0, got {inTransition:F3}");
            return 1;
        }

        return 0;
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
