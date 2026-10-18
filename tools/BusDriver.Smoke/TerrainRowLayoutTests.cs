using BusDriver.Core.fs;
using BusDriver.Core.terrain;

namespace BusDriver.Smoke;

static class TerrainRowLayoutTests {
    public static int Run() {
        int failures = 0;
        failures += AssertEqual(100, TerrainRowLayout.GetRowWidthAt(14), "row15 width");
        failures += AssertEqual(100, TerrainRowLayout.GetRowWidthAt(20), "far row width");
        failures += AssertEqual(357f, TerrainRowLayout.GetCumulativeOffset(15), "cumulative offset row15");
        failures += AssertEqual(15, TerrainRowLayout.CalculateQuadRows(355f), "rows for 355m");
        failures += AssertEqual(8, TerrainRowLayout.ResolveRowCount(8), "terrQuad row count");
        failures += AssertEqual(0, PrefabTerrainNodeMapping.MapPddNodeToPrefabSlot(1, 3, 1), "prefab anchor slot");
        failures += AssertEqual(1, PrefabTerrainNodeMapping.MapPddNodeToPrefabSlot(1, 3, 2), "prefab next slot");
        failures += AssertEqual(2, PrefabTerrainNodeMapping.MapPddNodeToPrefabSlot(1, 3, 0), "prefab wrapped slot");
        failures += AssertEqual(2, PrefabTerrainNodeMapping.GetTerrainEdgeEndNode(0, 3), "prefab edge wrapped end");
        failures += AssertEqual(1, PrefabTerrainNodeMapping.GetTerrainEdgeEndNode(2, 3), "prefab edge previous end");

        var upSlowly = new BusDriver.Core.fs.TerrainProfile {
            step = [2f, 2f, 6f, 12f, 40f],
            height = [0f, 0.15f, 1.2f, 3f, 8f, 16f],
        };
        failures += AssertEqual(62f, TerrainRowLayout.GetLateralOffset(upSlowly, 5), "profile.step row5");
        failures += AssertEqual(0.15f, TerrainRowLayout.GetProfileHeight(upSlowly, 1), "profile height row1 follows anchor height0");
        failures += AssertEqual(8f, TerrainRowLayout.GetProfileHeight(upSlowly, 5) * 0.5f, "up slowly h*coef row5");

        var downRock = new BusDriver.Core.fs.TerrainProfile {
            step = [5f, 5f, 5f, 5f, 20f, 30f],
            height = [0f, -0.1f, -0.6f, -2f, -6f, -30f],
        };
        failures += AssertEqual(-30f, TerrainRowLayout.GetProfileHeight(downRock, 5), "down rock row5 after anchor height0");

        var segmentRoad = new MbdFile.Road { tangent = 150.96f, flag = (uint)MbdFile.Road.Flag.HalfRoadStep };
        failures += AssertEqual(31, TerrainColumnLayout.ComputeSegmentCount(segmentRoad), "segment count 5 m (ceil)");
        segmentRoad.flag = 0;
        failures += AssertEqual(11, TerrainColumnLayout.ComputeSegmentCount(segmentRoad), "segment count 15 m (ceil)");
        segmentRoad.tangent = 7.4f;
        failures += AssertEqual(0, TerrainColumnLayout.ComputeSegmentCount(segmentRoad), "segment count below half step");
        segmentRoad.tangent = 7.5f;
        failures += AssertEqual(1, TerrainColumnLayout.ComputeSegmentCount(segmentRoad), "segment count at half step");

        // Prefab 邻居地形块下标：后向 左=本节点/右=下一节点；前向 右=本节点/左=下一节点。
        failures += AssertEqual(0, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(0, 3, true, false), "prefab back left");
        failures += AssertEqual(1, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(0, 3, false, false), "prefab back right");
        failures += AssertEqual(2, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(2, 3, true, false), "prefab back left wrap");
        failures += AssertEqual(0, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(2, 3, false, false), "prefab back right wrap");
        failures += AssertEqual(0, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(0, 3, false, true), "prefab fwd right");
        failures += AssertEqual(1, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(0, 3, true, true), "prefab fwd left");
        failures += AssertEqual(2, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(2, 3, false, true), "prefab fwd right slot2");
        failures += AssertEqual(0, RoadTerrainAdjacency.ResolvePrefabTerrainBlockIndex(2, 3, true, true), "prefab fwd left wrap");

        Console.WriteLine(failures == 0
            ? "TerrainRowLayoutTests: PASS"
            : $"TerrainRowLayoutTests: FAIL ({failures})");
        return failures;
    }

    static int AssertEqual(float expected, float actual, string name) {
        if (MathF.Abs(expected - actual) > 0.01f) {
            Console.WriteLine($"  FAIL {name}: expected {expected}, got {actual}");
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
}
