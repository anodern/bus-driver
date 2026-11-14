using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;

/// <summary>
/// Loads the Scania TDS (2012) truckshop cabin model through the VFS and reports what the versioned
/// PMD/PMG parsers decoded. A smoke-level proof that the 0x12 PMG record layout is read correctly.
/// </summary>
internal static class ScaniaTruckProbe {
    const string DefaultInstall = @"I:\SteamLibrary\steamapps\common\Scania Truck Driving Simulator";
    const string TruckPmd = "/vehicle/truck/scania_rcab_2009/truck.pmd";

    public static int Run(string[] args) {
        string install = args.Length > 1 && !string.IsNullOrWhiteSpace(args[1])
            ? args[1]
            : Environment.GetEnvironmentVariable("BUS_DRIVER_SCANIA") ?? DefaultInstall;

        if (!Directory.Exists(install)) {
            Console.WriteLine($"ScaniaTruckProbe: skip (install not found: {install})");
            return 0;
        }

        int failures = 0;
        void Check(bool condition, string message) {
            if (!condition) {
                failures++;
                Console.WriteLine($"  FAIL {message}");
            }
        }

        try {
            GamePaths.MountGameData(install);
        } catch (Exception exception) {
            Console.WriteLine($"ScaniaTruckProbe: FAIL mount {exception.GetType().Name}: {exception.Message}");
            return 2;
        }

        PmdFile pmd;
        try {
            pmd = new PmdFile(TruckPmd);
        } catch (Exception exception) {
            Console.WriteLine($"ScaniaTruckProbe: FAIL read {TruckPmd}: {exception.GetType().Name}: {exception.Message}");
            return 2;
        }

        PmgFile pmg = pmd.pmgFile;
        Console.WriteLine($"ScaniaTruckProbe: pmd v{pmd.version} materials={pmd.materialCount} looks={pmd.lookCount} " +
                          $"meshes={pmd.meshCount} variants={pmd.variantCount} groups={pmd.groupCount} paths={pmd.matPath?.Length ?? 0}");
        Console.WriteLine($"ScaniaTruckProbe: pmg v0x{pmg.version:x2} meshes={pmg.meshCount} groups={pmg.groupCount} " +
                          $"bones={pmg.boneCount} locators={pmg.locatorCount}");

        long triangles = 0;
        long vertices = 0;
        var materialHistogram = new SortedDictionary<int, int>();
        int meshesWithoutVerts = 0;
        for (int i = 0; i < pmg.meshCount; i++) {
            PmgFile.Mesh mesh = pmg.meshes[i];
            triangles += mesh.triangleCount;
            vertices += mesh.vertsCount;
            if (mesh.vertex == null || mesh.vertex.Length != mesh.vertsCount) {
                meshesWithoutVerts++;
            }
            materialHistogram.TryGetValue(mesh.material, out int count);
            materialHistogram[mesh.material] = count + 1;
        }

        Console.WriteLine($"ScaniaTruckProbe: triangles={triangles} vertices={vertices}");
        Console.WriteLine("ScaniaTruckProbe: materials=" +
                          string.Join(",", new List<string>(System.Linq.Enumerable.Select(materialHistogram,
                              pair => $"{pair.Key}:{pair.Value}"))));

        Check(pmg.version == 0x12, $"PMG version is 0x{pmg.version:x2}, expected 0x12");
        Check(pmg.meshCount == 51, $"PMG mesh count {pmg.meshCount}, expected 51");
        Check(pmg.meshCount == (int)pmd.meshCount, "PMD/PMG mesh counts differ");
        Check(pmg.groupCount == (int)pmd.groupCount, "PMD/PMG group counts differ");
        Check(pmg.meshCount == 51 && pmg.meshes[51 - 1] != null, "last mesh record missing");
        Check(meshesWithoutVerts == 0, $"{meshesWithoutVerts} meshes decoded without vertex arrays");
        Check(triangles > 0 && vertices > 0, "no geometry decoded");
        Check(materialHistogram.Count >= 10, $"only {materialHistogram.Count} distinct material slots used");
        foreach (var pair in materialHistogram) {
            Check(pair.Key >= 0 && pair.Key < (int)pmd.materialCount,
                $"mesh material index {pair.Key} outside 0..{pmd.materialCount - 1}");
        }

        int expectedPaths = (int)(pmd.lookCount * pmd.materialCount);
        Check((pmd.matPath?.Length ?? 0) >= expectedPaths,
            $"material path count {pmd.matPath?.Length ?? 0} < looks*materials {expectedPaths}");
        int automatPaths = 0;
        for (int i = 0; i < expectedPaths && pmd.matPath != null && i < pmd.matPath.Length; i++) {
            if (pmd.matPath[i].StartsWith("/automat/", StringComparison.Ordinal) &&
                pmd.matPath[i].EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) {
                automatPaths++;
            }
        }
        Check(automatPaths == expectedPaths, $"{automatPaths}/{expectedPaths} material paths look like /automat/*.mat");

        // Every other Scania PMG must use the same 0x12 record layout (LOD, wiper skin, interior, AI car).
        string[] extraPmdPaths = {
            "/vehicle/truck/scania_rcab_2009/lod_02.pmd",
            "/vehicle/truck/scania_rcab_2009/wipers.pmd",
            "/vehicle/truck/scania_rcab_2009/interior/model.pmd",
            "/vehicle/ai/bmw5/ai.pmd",
        };
        foreach (string extraPath in extraPmdPaths) {
            try {
                var extraPmd = new PmdFile(extraPath);
                PmgFile extraPmg = extraPmd.pmgFile;
                int badMaterial = 0;
                int missingVerts = 0;
                for (int i = 0; i < extraPmg.meshCount; i++) {
                    PmgFile.Mesh mesh = extraPmg.meshes[i];
                    if (mesh.material < 0 || mesh.material >= (int)extraPmd.materialCount) {
                        badMaterial++;
                    }
                    if (mesh.vertex == null || mesh.vertex.Length != mesh.vertsCount) {
                        missingVerts++;
                    }
                }
                Console.WriteLine($"ScaniaTruckProbe: extra {extraPath} pmd v{extraPmd.version} pmg v0x{extraPmg.version:x2} " +
                                  $"meshes={extraPmg.meshCount} bones={extraPmg.boneCount} materials={extraPmd.materialCount}");
                Check(extraPmg.version == 0x12, $"{extraPath}: PMG version 0x{extraPmg.version:x2}, expected 0x12");
                Check(extraPmg.meshCount > 0, $"{extraPath}: no meshes");
                Check(badMaterial == 0, $"{extraPath}: {badMaterial} mesh material indices out of range");
                Check(missingVerts == 0, $"{extraPath}: {missingVerts} meshes without vertex arrays");
            } catch (Exception exception) {
                Check(false, $"{extraPath}: {exception.GetType().Name}: {exception.Message}");
            }
        }

        Console.WriteLine(failures == 0
            ? "ScaniaTruckProbe: PASS"
            : $"ScaniaTruckProbe: FAIL ({failures} failed)");
        return failures == 0 ? 0 : 3;
    }
}
