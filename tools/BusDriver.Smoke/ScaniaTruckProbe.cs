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

        // Paint job accessory: the truck shop stores body colour in a paint_job SII unit.
        const string paintJobPath = "/def/vehicle/truck/scania.r/paint_job/color1.sii";
        PaintJobFile? paintJob = PaintJobFile.TryLoad(paintJobPath);
        string paintColorText = paintJob?.BaseColor is { } paintColor
            ? $"({paintColor.x:F4}, {paintColor.y:F4}, {paintColor.z:F4})"
            : "(none)";
        Console.WriteLine($"ScaniaTruckProbe: paint_job={paintJobPath} found={paintJob != null} " +
                          $"base_color={paintColorText}");
        Check(paintJob != null, $"paint job not found: {paintJobPath}");
        Check(paintJob?.BaseColor != null, "paint job has no base_color");
        if (paintJob?.BaseColor is { } color) {
            Check(color.x >= 0f && color.x <= 1f && color.y >= 0f && color.y <= 1f && color.z >= 0f && color.z <= 1f,
                $"base_color {paintColorText} outside 0..1");
        }

        // Collision body: truck.pmc holds the box collider set (v6, 5 boxes in the default look/variant).
        const string collisionPmcPath = "/vehicle/truck/scania_rcab_2009/truck.pmc";
        try {
            var pmc = new PmcFile(collisionPmcPath);
            Console.WriteLine($"ScaniaTruckProbe: pmc={collisionPmcPath} version={pmc.Version} boxes={pmc.Collisions.Length}");
            Check(pmc.Version == 6, $"PMC version {pmc.Version}, expected 6");
            Check(pmc.Collisions.Length == 5, $"PMC box count {pmc.Collisions.Length}, expected 5");
            int invalidBoxes = 0;
            foreach (PmcFile.PmcBlock block in pmc.Collisions) {
                if (!block.IsValid) {
                    invalidBoxes++;
                }
            }
            Check(invalidBoxes == 0, $"{invalidBoxes} PMC boxes have invalid sizes");
        } catch (Exception exception) {
            Check(false, $"PMC {collisionPmcPath}: {exception.GetType().Name}: {exception.Message}");
        }

        // Animation rigs: bone tables the wiper and interior clips drive.
        try {
            PmgBoneTable wiperBones = PmgBoneTable.Load("/vehicle/truck/scania_rcab_2009/wipers.pmg");
            Console.WriteLine($"ScaniaTruckProbe: wiper bones={wiperBones.Count}");
            Check(wiperBones.Count == 5, $"wiper bone count {wiperBones.Count}, expected 5");
        } catch (Exception exception) {
            Check(false, $"wipers.pmg bones: {exception.GetType().Name}: {exception.Message}");
        }

        try {
            PmgBoneTable interiorBones = PmgBoneTable.Load("/vehicle/truck/scania_rcab_2009/interior/anim.pmg");
            Console.WriteLine($"ScaniaTruckProbe: interior anim bones={interiorBones.Count}");
            Check(interiorBones.Count == 32, $"interior anim bone count {interiorBones.Count}, expected 32");
        } catch (Exception exception) {
            Check(false, $"interior/anim.pmg bones: {exception.GetType().Name}: {exception.Message}");
        }

        // Interior attachment: Scania interiors are authored around the driver's eye point and attach
        // at the truck PMG `interior` (LHD) / `interior1` (RHD) locators. Building the interior at the
        // model origin makes the shell poke out of the cab (observed in the dev scene).
        try {
            PmgFile.Locator? lhd = null;
            PmgFile.Locator? rhd = null;
            for (int i = 0; i < pmg.locators.Length; i++) {
                PmgFile.Locator locator = pmg.locators[i];
                if (locator.name.Text == "interior") {
                    lhd = locator;
                } else if (locator.name.Text == "interior1") {
                    rhd = locator;
                }
            }
            Check(lhd != null, "truck PMG has no 'interior' locator (LHD)");
            Check(rhd != null, "truck PMG has no 'interior1' locator (RHD)");
            if (lhd is { } left) {
                Console.WriteLine($"ScaniaTruckProbe: interior locator=({left.position.x:F3}, {left.position.y:F3}, {left.position.z:F3})");
                Check(left.position.y > 1.5f && left.position.y < 4.0f, $"interior locator height {left.position.y:F3} outside the cab");
                Check(MathF.Abs(left.position.x) > 0.1f, "interior locator sits on the centre line");
            }
            if (lhd is { } l && rhd is { } r) {
                Check(MathF.Abs(l.position.x + r.position.x) < 1e-3f, "LHD/RHD interior locators are not mirrored");
            }
        } catch (Exception exception) {
            Check(false, $"truck PMG interior locators: {exception.GetType().Name}: {exception.Message}");
        }

        // Road wheels: the truck PMG names one locator per wheel, and the accessory wheel units name
        // the models. Scania TDS does not ship the ETS2 `front_N.pmd` wheels, so the steel units are the
        // ones whose models resolve (and are what the dev scene builds).
        try {
            var wheelLocators = new Dictionary<string, PmgFile.Locator>(StringComparer.Ordinal);
            for (int i = 0; i < pmg.locators.Length; i++) {
                PmgFile.Locator locator = pmg.locators[i];
                string name = locator.name.Text;
                if (name.StartsWith("wheel_", StringComparison.Ordinal)) {
                    wheelLocators[name] = locator;
                }
            }

            foreach (string name in new[] { "wheel_f_0_0", "wheel_f_1_0", "wheel_r_0_0", "wheel_r_1_0" }) {
                Check(wheelLocators.ContainsKey(name), $"truck PMG has no '{name}' locator");
            }
            if (wheelLocators.TryGetValue("wheel_f_0_0", out PmgFile.Locator? frontLeft)
                && wheelLocators.TryGetValue("wheel_f_1_0", out PmgFile.Locator? frontRight)) {
                Console.WriteLine($"ScaniaTruckProbe: wheel_f=({frontLeft.position.x:F3}, {frontLeft.position.y:F3}, {frontLeft.position.z:F3})");
                Check(MathF.Abs(frontLeft.position.x + frontRight.position.x) < 1e-3f,
                    "front-left/right wheel locators are not mirrored");
                Check(frontLeft.position.y > 0.3f && frontLeft.position.y < 1.0f,
                    $"front wheel centre height {frontLeft.position.y:F3} is not near the axle");
            }

            foreach ((string defPath, string label) in new[] {
                         ("/def/vehicle/f_wheel/steel.sii", "front"),
                         ("/def/vehicle/r_wheel/steel.sii", "rear"),
                     }) {
                Check(GamePaths.Vfs.Exists(defPath), $"{label} wheel unit missing: {defPath}");
                var wheelDef = new DefReader(defPath);
                string? model = wheelDef.keys.TryGetValue("model", out string? rawModel)
                    ? GamePaths.NormalizeRelativePath(rawModel)
                    : null;
                Console.WriteLine($"ScaniaTruckProbe: {label} wheel model={model}");
                Check(model != null && GamePaths.Vfs.Exists(model), $"{label} wheel model missing: {model}");
            }
        } catch (Exception exception) {
            Check(false, $"truck PMG wheel locators: {exception.GetType().Name}: {exception.Message}");
        }

        // PMD variant masks: the truck model packs every cab/chassis variant. The truck definition
        // selects cabin a_cabin + chassis chs_4x2; their union keeps the shared base groups and hides the
        // other cab styles and the 6x2/6x4 chassis fenders the dev scene must not render.
        try {
            int cabinVariant = pmd.GetVariantIndex("a_cabin");
            int chassisVariant = pmd.GetVariantIndex("chs_4x2");
            Console.WriteLine($"ScaniaTruckProbe: variants a_cabin={cabinVariant} chs_4x2={chassisVariant} of {pmd.variantCount}");
            Check(cabinVariant >= 0, "truck PMD has no 'a_cabin' variant");
            Check(chassisVariant >= 0, "truck PMD has no 'chs_4x2' variant");

            foreach (string name in new[] { "chs_base", "cab_base", "cab_a", "cab_eu", "chs_4_2" }) {
                Check(IsGroupVisible(pmd, pmg, cabinVariant, chassisVariant, name),
                    $"group '{name}' should stay visible for a_cabin + chs_4x2");
            }
            foreach (string name in new[] { "cab_b", "cab_c", "chs_6_2_base", "chs_6_2", "chs_6_2_4", "cab_uk" }) {
                Check(!IsGroupVisible(pmd, pmg, cabinVariant, chassisVariant, name),
                    $"group '{name}' should be hidden by a_cabin + chs_4x2");
            }
        } catch (Exception exception) {
            Check(false, $"PMD variant masks: {exception.GetType().Name}: {exception.Message}");
        }

        Console.WriteLine(failures == 0
            ? "ScaniaTruckProbe: PASS"
            : $"ScaniaTruckProbe: FAIL ({failures} failed)");
        return failures == 0 ? 0 : 3;
    }

    /// <summary>Union semantics of the variant masks: visible when either selected variant shows the group.</summary>
    static bool IsGroupVisible(PmdFile pmd, PmgFile pmg, int cabinVariant, int chassisVariant, string groupName) {
        for (int i = 0; i < pmg.groupCount; i++) {
            if (string.Equals(pmg.groups[i].name.Text, groupName, StringComparison.OrdinalIgnoreCase)) {
                return pmd.IsGroupVisible(cabinVariant, i) || pmd.IsGroupVisible(chassisVariant, i);
            }
        }

        return false;
    }
}
