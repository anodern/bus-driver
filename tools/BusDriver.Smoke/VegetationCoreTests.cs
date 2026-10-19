using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using BusDriver.Core.world;

namespace BusDriver.Smoke;

/// <summary>
/// Headless regression tests for the engine-free vegetation core: def parsing, MT19937, the
/// world-anchored 25x25 pattern and the band-clipping planner (synthetic 150 m road).
/// Run with <c>--vegetation-tests</c> (or as part of the default smoke group).
/// </summary>
internal static class VegetationCoreTests {
    static int _failed;

    public static int Run() {
        _failed = 0;
        // Respect an already mounted base (default smoke group / custom base argument), otherwise
        // auto-discover it (standalone --vegetation-tests from the repo root).
        if (!GamePaths.ValidateBase(out _)) {
            GamePaths.MountGameData();
            if (!GamePaths.ValidateBase(out _)) {
                Console.WriteLine("VegetationCoreTests: base not found");
                return 1;
            }
        }

        TestDefLoader();
        TestMt19937();
        TestPattern();
        TestPlanner();

        Console.WriteLine(_failed == 0 ? "VegetationCoreTests PASS" : $"VegetationCoreTests FAIL ({_failed})");
        return _failed == 0 ? 0 : 1;
    }

    static void Check(bool condition, string message) {
        if (condition) {
            return;
        }

        _failed++;
        Console.WriteLine("  FAIL: " + message);
    }

    static void TestDefLoader() {
        int before = _failed;
        VegetationDefLoader.EnsureLoaded();
        var def = VegetationDefLoader.Def;

        Check(def.Models.Length == 47, $"vegetation model_count = {def.Models.Length}, expected 47");
        Check(def.Schemes.Length == 31, $"vegetation scheme_count = {def.Schemes.Length}, expected 31");

        bool modelsOk = true;
        foreach (var model in def.Models) {
            if (string.IsNullOrWhiteSpace(model.Path) || !model.Path.StartsWith("/model/vegetation/")) {
                modelsOk = false;
            }
        }

        Check(modelsOk, "all vegetation model paths must be non-empty /model/vegetation/*.pmd paths");

        var spruce1 = VegetationDefLoader.GetScheme(2);
        Check(spruce1 != null, "scheme2 (spruce1) missing");
        if (spruce1 != null) {
            Check(spruce1.Name == "spruce1", $"scheme2 name = '{spruce1.Name}', expected 'spruce1'");
            Check(spruce1.ModelIndices.Length == 8, $"scheme2 model count = {spruce1.ModelIndices.Length}, expected 8");
            int[] expectedModels = [5, 6, 7, 8, 17, 18, 19, 20];
            bool modelsMatch = spruce1.ModelIndices.Length == expectedModels.Length;
            if (modelsMatch) {
                for (int i = 0; i < expectedModels.Length; i++) {
                    modelsMatch &= spruce1.ModelIndices[i] == expectedModels[i];
                }
            }

            Check(modelsMatch, $"scheme2 models = [{string.Join(',', spruce1.ModelIndices)}], expected [5,6,7,8,17,18,19,20]");
            Check(NearlyEqual(spruce1.RoadOffMin, 10.2f), $"scheme2 road_off_min = {spruce1.RoadOffMin}, expected 10.2");
            Check(NearlyEqual(spruce1.RoadOffMax, 100f), $"scheme2 road_off_max = {spruce1.RoadOffMax}, expected 100");
            Check(NearlyEqual(spruce1.WrapSize, 450f), $"scheme2 wrap_size = {spruce1.WrapSize}, expected 450");
            Check(spruce1 is { Variation: true, Shadows: true, Collide: true, Sort: true },
                "scheme2 flags must all be true");
        }

        var bush = VegetationDefLoader.GetScheme(6);
        Check(bush != null, "scheme6 (bush1) missing");
        if (bush != null) {
            Check(!bush.Shadows, "scheme6 shadows must be false");
            Check(NearlyEqual(bush.WrapSize, 400f), $"scheme6 wrap_size = {bush.WrapSize}, expected 400");
            Check(NearlyEqual(bush.RoadOffMin, 15.2f) && NearlyEqual(bush.RoadOffMax, 50f),
                $"scheme6 road_off = {bush.RoadOffMin}/{bush.RoadOffMax}, expected 15.2/50");
        }

        var swamp = VegetationDefLoader.GetScheme(15);
        Check(swamp != null, "scheme15 (oak_swamp) missing");
        if (swamp != null) {
            Check(NearlyEqual(swamp.WrapSize, 1300f), $"scheme15 wrap_size = {swamp.WrapSize}, expected 1300");
            Check(swamp.ModelIndices.Length == 7, $"scheme15 model count = {swamp.ModelIndices.Length}, expected 7");
        }

        bool allResolve = true;
        for (ushort tree = 0; tree < 31; tree++) {
            var scheme = VegetationDefLoader.GetScheme(tree);
            if (scheme == null || string.IsNullOrEmpty(scheme.Name) || scheme.ModelIndices.Length == 0) {
                allResolve = false;
            }
        }

        Check(allResolve, "all scheme indices 0..30 must resolve with a name and at least one model");
        Check(VegetationDefLoader.GetScheme(0xFFFF) == null, "tree 0xFFFF must resolve to null");
        Check(VegetationDefLoader.GetScheme(31) == null, "tree 31 must resolve to null");
        Check(VegetationDefLoader.GetScheme(1000) == null, "tree 1000 must resolve to null");
        Check(VegetationDefLoader.GetModelPath(0) == "/model/vegetation/trees_green/oak1.pmd",
            $"model0 path = '{VegetationDefLoader.GetModelPath(0)}'");
        Check(VegetationDefLoader.GetModelPath(46) == "/model/vegetation/trees_green/spruce4b_s.pmd",
            $"model46 path = '{VegetationDefLoader.GetModelPath(46)}'");
        Check(VegetationDefLoader.GetModelPath(-1) == null, "model -1 must resolve to null");
        Check(VegetationDefLoader.GetModelPath(47) == null, "model 47 must resolve to null");

        Console.WriteLine(_failed == before
            ? "VegetationCoreTests def: PASS (47 models / 31 schemes)"
            : "VegetationCoreTests def: FAIL");
    }

    static void TestMt19937() {
        int before = _failed;

        // Reference MT19937 test vector (mt19937ar.c, seed 5489). Note: the 4th output is
        // 0xD5C31F79 (= 3586334585); the task text's 0xD5C58BEB is a typo (verified against the
        // canonical 10000th output 4123659995 below).
        var rng = new Mt19937(5489);
        uint[] expected = [0xD091BB5C, 0x22AE9EF6, 0xE7E1FAEE, 0xD5C31F79];
        bool firstFour = true;
        for (int i = 0; i < expected.Length; i++) {
            uint actual = rng.NextUInt();
            firstFour &= actual == expected[i];
            if (actual != expected[i]) {
                Console.WriteLine($"    mt seed5489 [{i}] = 0x{actual:X8}, expected 0x{expected[i]:X8}");
            }
        }

        Check(firstFour, "MT19937 seed 5489 first four outputs must match the reference vector");

        rng = new Mt19937(5489);
        for (int i = 0; i < 9999; i++) {
            rng.NextUInt();
        }

        Check(rng.NextUInt() == 4123659995u, "MT19937 seed 5489 10000th output must be 4123659995");

        // Cross-check against the original engine's observed model draws (report §11):
        // scheme2's first 12 model picks (index into its 8-model list) for seed 221778.
        rng = new Mt19937(221778);
        int[] expectedPicks = [4, 5, 2, 6, 4, 5, 0, 1, 0, 3, 3, 4];
        bool picksMatch = true;
        for (int i = 0; i < expectedPicks.Length; i++) {
            picksMatch &= rng.NextBelow(8) == (uint)expectedPicks[i];
        }

        Check(picksMatch, "MT19937 seed 221778 NextBelow(8) first 12 draws must match the original engine sequence");

        rng = new Mt19937(221778);
        bool rangeOk = true;
        for (int i = 0; i < 1000; i++) {
            rangeOk &= rng.NextBelow(8) < 8;
        }

        Check(rangeOk, "NextBelow(8) must stay in [0, 8)");
        Check(new Mt19937(1).NextBelow(1) == 0, "NextBelow(1) must always be 0");

        Console.WriteLine(_failed == before ? "VegetationCoreTests mt19937: PASS" : "VegetationCoreTests mt19937: FAIL");
    }

    static void TestPattern() {
        int before = _failed;
        var pattern = VegetationPattern.Shared;
        const float wrap = 450f;
        var points = new List<Vec3>();
        pattern.QueryQuad(
            new Vec3(0f, 0f, 0f),
            new Vec3(wrap, 0f, 0f),
            new Vec3(0f, 0f, wrap),
            new Vec3(wrap, 0f, wrap),
            wrap,
            points);

        Check(points.Count == VegetationPattern.PointCount,
            $"full-tile pattern query returned {points.Count} points, expected {VegetationPattern.PointCount}");

        bool positionsOk = true;
        bool heightsOk = true;
        bool coverageOk = points.Count == VegetationPattern.PointCount;
        var occupied = new bool[VegetationPattern.PointCount];
        foreach (var point in points) {
            if (point.y != 0f) {
                heightsOk = false;
            }

            double u = point.x / (double)wrap;
            double v = point.z / (double)wrap;
            if (u < 0.0 || u >= 1.0 || v < 0.0 || v >= 1.0) {
                positionsOk = false;
                continue;
            }

            int cellX = (int)Math.Floor(u * VegetationPattern.CellsPerSide + 1e-3);
            int cellZ = (int)Math.Floor(v * VegetationPattern.CellsPerSide + 1e-3);
            if (cellX < 0 || cellX >= VegetationPattern.CellsPerSide
                || cellZ < 0 || cellZ >= VegetationPattern.CellsPerSide) {
                coverageOk = false;
                continue;
            }

            int cell = cellX * VegetationPattern.CellsPerSide + cellZ;
            if (occupied[cell]) {
                coverageOk = false;
            }

            occupied[cell] = true;
        }

        Check(positionsOk, "pattern points must lie in the unit square [0,1) x [0,1)");
        Check(heightsOk, "pattern points must have y = 0 before band height interpolation");
        Check(coverageOk, "pattern must contain exactly one point per 25x25 grid cell");

        var again = new List<Vec3>();
        pattern.QueryQuad(
            new Vec3(0f, 0f, 0f),
            new Vec3(wrap, 0f, 0f),
            new Vec3(0f, 0f, wrap),
            new Vec3(wrap, 0f, wrap),
            wrap,
            again);
        bool deterministic = again.Count == points.Count;
        for (int i = 0; deterministic && i < points.Count; i++) {
            deterministic &= again[i].x == points[i].x
                && again[i].y == points[i].y
                && again[i].z == points[i].z;
        }

        Check(deterministic, "pattern queries must be deterministic");

        // Optional density sanity check: 625 points / wrap^2 over a large band (+-30%).
        const float densityWrap = 450f;
        var dense = new List<Vec3>();
        pattern.QueryQuad(
            new Vec3(1000f, 0f, 1000f),
            new Vec3(1100f, 0f, 1000f),
            new Vec3(1000f, 0f, 1100f),
            new Vec3(1100f, 0f, 1100f),
            densityWrap,
            dense);
        float expected = VegetationPattern.PointCount * 100f * 100f / (densityWrap * densityWrap);
        Check(dense.Count >= expected * 0.7f && dense.Count <= expected * 1.3f,
            $"100x100 band count = {dense.Count}, expected ~{expected:F1} (+-30%)");

        Console.WriteLine(_failed == before
            ? "VegetationCoreTests pattern: PASS (625 stratified points)"
            : "VegetationCoreTests pattern: FAIL");
    }

    static void TestPlanner() {
        int before = _failed;
        var scheme = VegetationDefLoader.GetScheme(2);
        Check(scheme != null, "scheme2 missing, cannot run planner test");
        if (scheme == null) {
            Console.WriteLine("VegetationCoreTests planner: FAIL");
            return;
        }

        // Plain terrain profile (profile 0): rows 0, 2, 4, 10, 22, 62 m, flat (height 0).
        var profile = TerrainDefLoader.GetProfile(0);
        float[] expectedRows = [0f, 2f, 4f, 10f, 22f, 62f];
        int rowCount = 5;
        var rows = new float[rowCount + 1];
        bool profileOk = true;
        for (int r = 0; r <= rowCount; r++) {
            rows[r] = TerrainRowLayout.GetLateralOffset(profile, r);
            profileOk &= NearlyEqual(rows[r], expectedRows[r]);
        }

        Check(profileOk, $"terrain profile row laterals = [{string.Join(',', rows)}], expected [0,2,4,10,22,62]");

        // Straight 150 m road along +X: 11 vertex columns at 15 m spacing (10 column bands).
        const float startX = 1000f;
        const float columnSpacing = 15f;
        const int columnCount = 11;
        var columns = new Vec3[columnCount][];
        for (int i = 0; i < columnCount; i++) {
            var column = new Vec3[rowCount + 1];
            for (int r = 0; r <= rowCount; r++) {
                column[r] = new Vec3(startX + columnSpacing * i, 0f, rows[r]);
            }

            columns[i] = column;
        }

        var instances = new List<VegetationInstance>();
        var shadowQuads = new List<VegetationShadowQuad>();
        VegetationPlanner.Plan(
            scheme,
            columns,
            rowCount,
            VegetationPattern.Shared,
            new Mt19937(221778),
            instances,
            shadowQuads);

        Console.WriteLine($"  planner synthetic: {instances.Count} instances, {shadowQuads.Count} shadow quads"
            + " (original-data worked example = 26 instances)");
        Check(instances.Count >= 20 && instances.Count <= 40,
            $"synthetic planner instance count = {instances.Count}, expected 20..40 (~26 with original pattern table)");

        // Determinism: identical inputs + fresh equally-seeded rng -> identical output.
        var instances2 = new List<VegetationInstance>();
        var shadowQuads2 = new List<VegetationShadowQuad>();
        VegetationPlanner.Plan(
            scheme,
            columns,
            rowCount,
            VegetationPattern.Shared,
            new Mt19937(221778),
            instances2,
            shadowQuads2);
        Check(SameInstances(instances, instances2), "planner must be deterministic for equal inputs and rng state");
        Check(SameShadowQuads(shadowQuads, shadowQuads2), "planner shadow quads must be deterministic");

        // Instance payload sanity.
        var validModels = new HashSet<int>(scheme.ModelIndices);
        bool modelOk = true;
        bool tintOk = true;
        bool normalOk = true;
        bool flatOk = true;
        bool lateralOk = true;
        bool xOk = true;
        var bandsWithPoints = new HashSet<(int Column, int RowBand)>();
        foreach (var instance in instances) {
            modelOk &= validModels.Contains(instance.ModelIndex);
            tintOk &= instance.Tint is >= 100 and <= 255;
            float normalLengthSquared = instance.Normal.x * instance.Normal.x
                + instance.Normal.y * instance.Normal.y
                + instance.Normal.z * instance.Normal.z;
            normalOk &= NearlyEqual(normalLengthSquared, 1f, 1e-3f) && instance.Normal.y > 0f;
            flatOk &= MathF.Abs(instance.Position.y) < 1e-4f;

            // Clipped band laterals must respect road_off_min (10.2 m) and stay within the profile.
            lateralOk &= instance.Position.z >= scheme.RoadOffMin - 1e-3f;
            lateralOk &= instance.Position.z <= 62f + 1e-3f;
            xOk &= instance.Position.x >= startX - 1e-3f && instance.Position.x <= startX + columnSpacing * (columnCount - 1) + 1e-3f;

            int columnIndex = (int)MathF.Floor((instance.Position.x - startX) / columnSpacing);
            int rowBand = instance.Position.z <= 22f + 1e-3f ? 3 : 4;
            bandsWithPoints.Add((columnIndex, rowBand));
        }

        Check(modelOk, "all instance model indices must come from the scheme's model list");
        Check(tintOk, "all instance tint values must be in 100..255");
        Check(normalOk, "instance normals must be normalised and point up");
        Check(flatOk, "all instance heights must be 0 on flat terrain");
        Check(lateralOk, "all instance laterals must respect the clipped road_off band");
        Check(xOk, "all instance x positions must stay within the road strip");
        Check(instances.Count > 0, "planner must produce at least one instance");

        // scheme2 has shadows=true: one shadow quad per band that received points.
        Check(shadowQuads.Count == bandsWithPoints.Count,
            $"shadow quad count = {shadowQuads.Count}, expected {bandsWithPoints.Count} (bands with points)");

        bool shadowFlatOk = true;
        foreach (var quad in shadowQuads) {
            shadowFlatOk &= MathF.Abs(quad.P0.y) < 1e-4f && MathF.Abs(quad.P1.y) < 1e-4f
                && MathF.Abs(quad.P2.y) < 1e-4f && MathF.Abs(quad.P3.y) < 1e-4f;
            shadowFlatOk &= NearlyEqual(quad.P0.x, quad.P2.x, 1e-3f) && NearlyEqual(quad.P1.x, quad.P3.x, 1e-3f);
            shadowFlatOk &= NearlyEqual(quad.P0.z, quad.P1.z, 1e-3f) && NearlyEqual(quad.P2.z, quad.P3.z, 1e-3f);
            shadowFlatOk &= quad.P0.z >= scheme.RoadOffMin - 1e-3f;
        }

        Check(shadowFlatOk, "shadow quads must be the clipped, flat band quads");

        // shadows=false: same instances, no shadow quads.
        var noShadowScheme = new VegetationScheme {
            Name = scheme.Name,
            ModelIndices = scheme.ModelIndices,
            RoadOffMin = scheme.RoadOffMin,
            RoadOffMax = scheme.RoadOffMax,
            WrapSize = scheme.WrapSize,
            Variation = scheme.Variation,
            Shadows = false,
            Collide = scheme.Collide,
            Sort = scheme.Sort,
        };
        var noShadowInstances = new List<VegetationInstance>();
        var noShadowQuads = new List<VegetationShadowQuad>();
        VegetationPlanner.Plan(
            noShadowScheme,
            columns,
            rowCount,
            VegetationPattern.Shared,
            new Mt19937(221778),
            noShadowInstances,
            noShadowQuads);
        Check(noShadowQuads.Count == 0, "scheme with shadows=false must not emit shadow quads");
        Check(SameInstances(instances, noShadowInstances), "shadows flag must not change generated instances");

        // Degenerate inputs must not throw.
        var emptyColumns = new List<Vec3[]>();
        var emptyInstances = new List<VegetationInstance>();
        var emptyQuads = new List<VegetationShadowQuad>();
        VegetationPlanner.Plan(scheme, emptyColumns, rowCount, VegetationPattern.Shared, new Mt19937(1),
            emptyInstances, emptyQuads);
        VegetationPlanner.Plan(scheme, columns, 0, VegetationPattern.Shared, new Mt19937(1),
            emptyInstances, emptyQuads);
        Check(emptyInstances.Count == 0 && emptyQuads.Count == 0, "degenerate planner inputs must produce no instances");

        Console.WriteLine(_failed == before ? "VegetationCoreTests planner: PASS" : "VegetationCoreTests planner: FAIL");
    }

    static bool SameInstances(List<VegetationInstance> a, List<VegetationInstance> b) {
        if (a.Count != b.Count) {
            return false;
        }

        for (int i = 0; i < a.Count; i++) {
            if (a[i].Position.x != b[i].Position.x
                || a[i].Position.y != b[i].Position.y
                || a[i].Position.z != b[i].Position.z
                || a[i].Normal.x != b[i].Normal.x
                || a[i].Normal.y != b[i].Normal.y
                || a[i].Normal.z != b[i].Normal.z
                || a[i].ModelIndex != b[i].ModelIndex
                || a[i].Tint != b[i].Tint) {
                return false;
            }
        }

        return true;
    }

    static bool SameShadowQuads(List<VegetationShadowQuad> a, List<VegetationShadowQuad> b) {
        if (a.Count != b.Count) {
            return false;
        }

        for (int i = 0; i < a.Count; i++) {
            if (!SameVec(a[i].P0, b[i].P0) || !SameVec(a[i].P1, b[i].P1)
                || !SameVec(a[i].P2, b[i].P2) || !SameVec(a[i].P3, b[i].P3)) {
                return false;
            }
        }

        return true;
    }

    static bool SameVec(Vec3 a, Vec3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

    static bool NearlyEqual(float a, float b, float epsilon = 1e-3f) => MathF.Abs(a - b) <= epsilon;
}
