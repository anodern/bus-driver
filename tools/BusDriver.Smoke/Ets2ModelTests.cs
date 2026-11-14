using System;
using System.Collections.Generic;
using System.IO;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;

namespace BusDriver.Smoke;

/// <summary>
/// Headless tests for the new ETS2 1.50+ model containers (<c>.pmg</c> u32 magic
/// <c>0x506d6715</c>, <c>.pmd</c> u32 version 4) and the automat → material → tobj chain:
///  - decodes the coach-DLC MAN Lions 24 chassis shadow proxy, the shared steel front wheel and the
///    coach interior through <see cref="GameDataMount"/>'s ETS2 1.50 mount;
///  - asserts header counts, per-mesh geometry invariants (index range, finite positions, unit
///    normals, attribute array sizes), bounds plausibility and locator names;
///  - decodes every PMD (looks/variants/attrib visibility/material path table) and resolves every
///    material slot through its <c>/automat/*.mat</c> file to shader effect + <c>.tobj</c> sources;
///  - checks every automat and every texture source exists in the mounted VFS and decodes three
///    representative tobj payloads through <see cref="TobjTexture"/> (GDeflate texture pipeline).
/// Real-data sections are skipped when no ETS2 install is found (set <c>BUS_DRIVER_ETS2</c>).
/// </summary>
internal static class Ets2ModelTests {
    static int _checks;
    static int _failures;
    static string _ets2Root = "";

    // Coach-DLC MAN Lions 24 (dlc_bus.scs) chassis shadow proxy + interior, and the shared steel
    // front wheel (base_vehicle.scs). Paths are mounted-VFS paths (no leading slash).
    const string ChassisPmg = "vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmg";
    const string ChassisPmd = "vehicle/bus/man_lions_24/chassis/chs_121_4x2.pmd";
    const string WheelPmg = "vehicle/wheel/steel/front.pmg";
    const string WheelPmd = "vehicle/wheel/steel/front.pmd";
    const string InteriorPmg = "vehicle/bus/man_lions_24/interior/model/standard_121h4.pmg";
    const string InteriorPmd = "vehicle/bus/man_lions_24/interior/model/standard_121h4_int.pmd";

    public static int Run() {
        _checks = 0;
        _failures = 0;

        _ets2Root = FindEts2Install();
        if (_ets2Root.Length == 0) {
            Console.WriteLine("Ets2ModelTest SKIP (no ETS2 install found; set BUS_DRIVER_ETS2 to run).");
            return 0;
        }

        Console.WriteLine($"ETS2 install: {_ets2Root}");
        MountResult mount = GameDataMount.Resolve(_ets2Root);
        IVirtualFileSystem vfs = mount.Vfs;
        Check(vfs != null, "ETS2 mount produced a VFS");

        ChassisModel(vfs);
        WheelModel(vfs);
        InteriorModel(vfs);
        MaterialChainSamples(vfs);
        TextureSamples();

        Console.WriteLine($"Ets2ModelTest {(_failures == 0 ? "PASS" : "FAIL")} ({_checks} checks, {_failures} failed)");
        return _failures;
    }

    static string FindEts2Install() {
        string? env = Environment.GetEnvironmentVariable(GameDataMount.Ets2InstallVariable);
        if (!string.IsNullOrWhiteSpace(env)) {
            string? resolved = GameDataMount.ResolveEts2InstallRoot(env);
            if (resolved != null) {
                return resolved;
            }
        }

        const string Default = @"D:\Users\SteamLibrary\steamapps\common\Euro Truck Simulator 2";
        return GameDataMount.ResolveEts2InstallRoot(Default) ?? "";
    }

    // --- models ---------------------------------------------------------------------------------

    static void ChassisModel(IVirtualFileSystem vfs) {
        if (!CheckModelFiles(vfs, "chassis", ChassisPmg, ChassisPmd)) {
            return;
        }

        Ets2Pmg pmg = Ets2Pmg.Load(vfs, ChassisPmg);
        CheckEqual(pmg.MagicNumber, Ets2Pmg.Magic, "chassis pmg: magic 0x506d6715");
        CheckEqual(pmg.FormatVersion, (byte)0x15, "chassis pmg: version 0x15");
        CheckEqual(pmg.MeshCount, 1, "chassis pmg: mesh count");
        CheckEqual(pmg.GroupCount, 1, "chassis pmg: group count");
        CheckEqual(pmg.BoneCount, 0, "chassis pmg: bone count");
        CheckEqual(pmg.LocatorCount, 16, "chassis pmg: locator count");
        CheckEqual(pmg.TotalVertices, 20, "chassis pmg: vertex count");
        CheckEqual(pmg.TotalIndices, 54, "chassis pmg: index count");
        CheckEqual(pmg.TotalTriangles, 18, "chassis pmg: triangle count");
        Check(pmg.Bound.IsFinite, "chassis pmg: bounds are finite");
        Check(Math.Abs(pmg.Bound.DiagonalSize - 8.4648f) < 0.01f,
              $"chassis pmg: bound diagonal ~8.4648 (got {pmg.Bound.DiagonalSize})");
        CheckModelEqual(pmg, "chassis pmg");

        Ets2PmgMesh mesh = pmg.Meshes[0];
        CheckEqual(mesh.MaterialIndex, 0, "chassis pmg: mesh material index");
        CheckEqual(mesh.VertexStride, 28, "chassis pmg: mesh stride 28 (pos/normal/color)");
        Check(!mesh.HasUvs, "chassis pmg: mesh has no UV set");
        Check(mesh.HasColors, "chassis pmg: mesh has vertex colors");

        bool namedLocator = pmg.LocatorNameBlock.Length > 0 && ContainsAscii(pmg.LocatorNameBlock, "wheel.particles");
        Check(namedLocator, "chassis pmg: locator name block contains \"wheel.particles\"");
        Check(pmg.FindLocator("wheel.particles") != null, "chassis pmg: FindLocator(\"wheel.particles\")");

        Ets2Pmd pmd = Ets2Pmd.Load(vfs, ChassisPmd);
        CheckEqual(pmd.Version, Ets2Pmd.ExpectedVersion, "chassis pmd: version 4");
        CheckEqual(pmd.MaterialCount, 1, "chassis pmd: material count");
        CheckEqual(pmd.LookCount, 1, "chassis pmd: look count");
        CheckEqual(pmd.VariantCount, 1, "chassis pmd: variant count (attribValueSize/4)");
        CheckEqual(pmd.MeshCount, 1, "chassis pmd: mesh count");
        CheckEqual(pmd.GroupCount, 1, "chassis pmd: group count");
        CheckEqual(pmd.MaterialSlotCount, 1, "chassis pmd: material slot count");
        CheckEqual(pmd.Problems.Count, 0, "chassis pmd: no structural problems");
        CheckEqual(pmd.GetLookName(0), "default", "chassis pmd: look[0] name");
        Check(pmd.GetLookIndex("default") == 0, "chassis pmd: GetLookIndex(\"default\")");
        CheckEqual(pmd.GetMaterialPath(0, 0), "/automat/cd/cdf5f847400443ac.mat", "chassis pmd: material path[0,0]");
        Check(pmd.IsGroupVisible(0, 0), "chassis pmd: group 0 visible in variant 0");
        Check(pmd.MaterialPaths.Length == 1 && pmd.MaterialPaths[0].StartsWith("/automat/", StringComparison.Ordinal),
              "chassis pmd: material path is an /automat/ path");

        Ets2MaterialSet materials = Ets2MaterialSet.Resolve(vfs, ChassisPmd, pmd);
        CheckEqual(materials.SlotCount, 1, "chassis materials: slot count");
        CheckEqual(materials.ResolvedSlotCount, 1, "chassis materials: all slots resolved");
        CheckEqual(materials.MissingAutomats.Count, 0, "chassis materials: no missing automats");
        CheckEqual(materials.MissingTextures.Count, 0, "chassis materials: no missing textures");
        CheckEqual(materials.Effects.Count, 1, "chassis materials: one effect");
        Check(materials.Effects[0] == "eut2.fakeshadow.rfx", $"chassis materials: effect eut2.fakeshadow.rfx (got {materials.Effects[0]})");
        Check(materials.Get(0, 0)?.Automat?.IsShadowEffect == true, "chassis materials: automat is a shadow effect");
    }

    static void WheelModel(IVirtualFileSystem vfs) {
        if (!CheckModelFiles(vfs, "wheel", WheelPmg, WheelPmd)) {
            return;
        }

        Ets2Pmg pmg = Ets2Pmg.Load(vfs, WheelPmg);
        CheckEqual(pmg.MagicNumber, Ets2Pmg.Magic, "wheel pmg: magic 0x506d6715");
        CheckEqual(pmg.MeshCount, 8, "wheel pmg: mesh count");
        CheckEqual(pmg.GroupCount, 2, "wheel pmg: group count");
        CheckEqual(pmg.LocatorCount, 1, "wheel pmg: locator count");
        CheckEqual(pmg.TotalVertices, 3610, "wheel pmg: vertex count");
        CheckEqual(pmg.TotalIndices, 8640, "wheel pmg: index count");
        CheckEqual(pmg.TotalTriangles, 2880, "wheel pmg: triangle count");
        CheckModelEqual(pmg, "wheel pmg");

        // Wheel meshes alternate the two looks through the mesh look hint (0,0,1,1,0,0,1,1); the
        // first four meshes are the source geometry and the second four the mirrored wheel side.
        bool hintsMatchLooks = true;
        for (int i = 0; i < pmg.Meshes.Length; i++) {
            hintsMatchLooks &= pmg.Meshes[i].LookHint == (uint)((i / 2) % 2);
        }
        Check(hintsMatchLooks, "wheel pmg: mesh look hints alternate 0,0,1,1,0,0,1,1");
        CheckEqual(pmg.Meshes[0].VertexStride, 28, "wheel pmg: mesh[0] stride 28");
        CheckEqual(pmg.Meshes[2].VertexStride, 36, "wheel pmg: mesh[2] stride 36 (with UV set)");
        Check(pmg.Meshes[2].HasUvs, "wheel pmg: mesh[2] has UVs");
        Check(pmg.Meshes[0].FormatFlags == 0xFFFFFFFFu, $"wheel pmg: mesh[0] format flags 0xffffffff (got 0x{pmg.Meshes[0].FormatFlags:x8})");
        CheckEqual(pmg.Groups[0].MeshId, 0, "wheel pmg: group[0] mesh id");
        CheckEqual(pmg.Groups[1].MeshId, 4, "wheel pmg: group[1] mesh id (mirrored side)");

        Ets2Pmd pmd = Ets2Pmd.Load(vfs, WheelPmd);
        CheckEqual(pmd.Version, Ets2Pmd.ExpectedVersion, "wheel pmd: version 4");
        CheckEqual(pmd.MaterialCount, 4, "wheel pmd: material count");
        CheckEqual(pmd.LookCount, 2, "wheel pmd: look count");
        CheckEqual(pmd.VariantCount, 2, "wheel pmd: variant count (attribValueSize/4)");
        CheckEqual(pmd.GroupCount, 2, "wheel pmd: group count");
        CheckEqual(pmd.Problems.Count, 0, "wheel pmd: no structural problems");
        CheckEqual(pmd.GetLookName(0), "default", "wheel pmd: look[0] name");
        CheckEqual(pmd.GetLookName(1), "black", "wheel pmd: look[1] name");
        CheckEqual(pmd.GetVariantName(0), "right", "wheel pmd: variant[0] name");
        CheckEqual(pmd.GetVariantName(1), "left", "wheel pmd: variant[1] name");
        Check(pmd.GetVariantIndex("right") == 0 && pmd.GetVariantIndex("left") == 1, "wheel pmd: variant name lookup");
        CheckEqual(pmd.MaterialPaths.Length, 8, "wheel pmd: material path table (2 looks * 4 materials)");
        CheckEqual(pmd.GetMaterialPath(0, 0), "/automat/01/011c1ae8d506336f.mat", "wheel pmd: path[0,0]");
        CheckEqual(pmd.GetMaterialPath(0, 2), "/automat/0d/0da81050a17592c3.mat", "wheel pmd: path[0,2]");
        CheckEqual(pmd.GetMaterialPath(1, 2), "/automat/c0/c03f361462c575a5.mat", "wheel pmd: path[1,2] (look 1)");

        // The visibility attribute drives the left/right wheel side: right variant shows group 0 etc.
        Check(pmd.IsGroupVisible(0, 0) != pmd.IsGroupVisible(1, 0), "wheel pmd: group 0 visibility flips between variants");
        Check(pmd.IsGroupVisible(0, 1) != pmd.IsGroupVisible(1, 1), "wheel pmd: group 1 visibility flips between variants");
        Check(pmd.IsGroupVisible(0, 0) == !pmd.IsGroupVisible(1, 0), "wheel pmd: group 0 hidden on the other variant");
        CheckEqual(pmd.AttribCount, 2, "wheel pmd: attribute count");
        Check(pmd.AttribDefs.Length == 2 && pmd.AttribDefs[0].Name.Text == "visible", "wheel pmd: attribute[0] is \"visible\"");

        Ets2MaterialSet materials = Ets2MaterialSet.Resolve(vfs, WheelPmd, pmd);
        CheckEqual(materials.SlotCount, 8, "wheel materials: slot count (2 looks * 4 materials)");
        CheckEqual(materials.ResolvedSlotCount, 8, "wheel materials: all slots resolved");
        CheckEqual(materials.MissingAutomats.Count, 0, "wheel materials: no missing automats");
        CheckEqual(materials.MissingTextures.Count, 0, "wheel materials: no missing textures");
        CheckEqual(materials.DistinctTextureCount, 3, "wheel materials: 3 distinct tobj sources");
        Check(materials.Effects.Contains("eut2.dif.spec.rfx"), "wheel materials: effect eut2.dif.spec.rfx");
        Check(materials.Effects.Contains("eut2.shadowonly.rfx"), "wheel materials: effect eut2.shadowonly.rfx");
        Check(materials.Effects.Contains("eut2.fakeshadow.rfx"), "wheel materials: effect eut2.fakeshadow.rfx");
        Check(materials.TextureCount == 6, $"wheel materials: 6 texture references (got {materials.TextureCount})");
        Ets2MaterialTexture? frontNew = FindTexture(materials, "front_new.tobj");
        Check(frontNew != null && frontNew.Exists, "wheel materials: front_new.tobj resolves in the VFS");
    }

    static void InteriorModel(IVirtualFileSystem vfs) {
        if (!CheckModelFiles(vfs, "interior", InteriorPmg, InteriorPmd)) {
            return;
        }

        Ets2Pmg pmg = Ets2Pmg.Load(vfs, InteriorPmg);
        CheckEqual(pmg.MeshCount, 5, "interior pmg: mesh count");
        CheckEqual(pmg.GroupCount, 2, "interior pmg: group count");
        CheckEqual(pmg.LocatorCount, 32, "interior pmg: locator count");
        Check(pmg.TotalVertices > 50000, $"interior pmg: > 50000 vertices (got {pmg.TotalVertices})");
        Check(pmg.TotalTriangles > 40000, $"interior pmg: > 40000 triangles (got {pmg.TotalTriangles})");
        CheckModelEqual(pmg, "interior pmg");

        Ets2Pmd pmd = Ets2Pmd.Load(vfs, InteriorPmd);
        CheckEqual(pmd.Version, Ets2Pmd.ExpectedVersion, "interior pmd: version 4");
        CheckEqual(pmd.MaterialCount, 44, "interior pmd: material count");
        CheckEqual(pmd.LookCount, 1, "interior pmd: look count");
        CheckEqual(pmd.VariantCount, 1, "interior pmd: variant count");
        CheckEqual(pmd.MaterialSlotCount, 44, "interior pmd: material slot count");
        CheckEqual(pmd.Problems.Count, 0, "interior pmd: no structural problems");
        Check(pmd.GetLookName(0) == "default", "interior pmd: look[0] is \"default\"");

        Ets2MaterialSet materials = Ets2MaterialSet.Resolve(vfs, InteriorPmd, pmd);
        CheckEqual(materials.SlotCount, 44, "interior materials: slot count");
        CheckEqual(materials.ResolvedSlotCount, 44, "interior materials: all slots resolved");
        CheckEqual(materials.MissingAutomats.Count, 0, "interior materials: no missing automats");
        CheckEqual(materials.MissingTextures.Count, 0, "interior materials: no missing textures");
        CheckEqual(materials.DistinctTextureCount, 41, "interior materials: 41 distinct tobj sources");
        CheckEqual(materials.Effects.Count, 13, "interior materials: 13 distinct effects");
        Check(materials.Effects.Contains("eut2.dif.spec.a.rfx"), "interior materials: effect eut2.dif.spec.a.rfx");
        Check(materials.Effects.Contains("eut2.dif.lum.rfx"), "interior materials: effect eut2.dif.lum.rfx");
        Check(materials.Effects.Contains("eut2.glass.rfx"), "interior materials: effect eut2.glass.rfx");
        Check(materials.TextureCount > 40, $"interior materials: > 40 texture references (got {materials.TextureCount})");
    }

    // --- shared assertions ----------------------------------------------------------------------

    static bool CheckModelFiles(IVirtualFileSystem vfs, string label, string pmgPath, string pmdPath) {
        bool ok = Check(vfs.Exists(pmgPath), $"{label}: {pmgPath} exists in VFS");
        ok &= Check(vfs.Exists(pmdPath), $"{label}: {pmdPath} exists in VFS");
        return ok;
    }

    /// <summary>Per-mesh geometry invariants: array sizes, index range, finite positions, unit normals, bounds.</summary>
    static void CheckModelEqual(Ets2Pmg pmg, string label) {
        CheckEqual(pmg.Meshes.Length, pmg.MeshCount, $"{label}: mesh array size");
        CheckEqual(pmg.Groups.Length, pmg.GroupCount, $"{label}: group array size");
        CheckEqual(pmg.Bones.Length, pmg.BoneCount, $"{label}: bone array size");
        CheckEqual(pmg.Locators.Length, pmg.LocatorCount, $"{label}: locator array size");
        CheckEqual(pmg.Problems.Count, 0, $"{label}: no structural problems");
        int expectedVertexBytes = 0;
        foreach (Ets2PmgMesh m in pmg.Meshes) {
            expectedVertexBytes += m.VertexStride * m.VertexCount;
        }
        CheckEqual(pmg.VertexSize, expectedVertexBytes, $"{label}: vertex block size == sum(stride * verts)");

        int triangleSum = 0;
        bool allIndicesInRange = true;
        bool allPositionsFinite = true;
        bool allNormalsUnit = true;
        bool allBoundsPlausible = true;
        bool allAttributeSizesMatch = true;

        foreach (Ets2PmgMesh mesh in pmg.Meshes) {
            string meshLabel = $"{label}: mesh[{mesh.Index}]";
            allAttributeSizesMatch &= mesh.Positions.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.Normals.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.Uvs.Length == 0 || mesh.Uvs.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.Colors.Length == 0 || mesh.Colors.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.Tangents.Length == 0 || mesh.Tangents.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.Uv2.Length == 0 || mesh.Uv2.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.Uv3.Length == 0 || mesh.Uv3.Length == mesh.VertexCount;
            allAttributeSizesMatch &= mesh.BoneIndices.Length == 0 || mesh.BoneIndices.Length == mesh.VertexCount * 4;
            allAttributeSizesMatch &= mesh.BoneWeights.Length == 0 || mesh.BoneWeights.Length == mesh.VertexCount * 4;

            if (mesh.IndexCount == 0 || mesh.IndexCount % 3 != 0) {
                allIndicesInRange = false;
            }
            foreach (ushort index in mesh.Indices) {
                if (index >= mesh.VertexCount) {
                    allIndicesInRange = false;
                    break;
                }
            }
            foreach (Vec3 position in mesh.Positions) {
                if (!float.IsFinite(position.x) || !float.IsFinite(position.y) || !float.IsFinite(position.z) ||
                    Math.Abs(position.x) > 10000f || Math.Abs(position.y) > 10000f || Math.Abs(position.z) > 10000f) {
                    allPositionsFinite = false;
                    break;
                }
            }
            foreach (Vec3 normal in mesh.Normals) {
                float length = MathF.Sqrt(normal.x * normal.x + normal.y * normal.y + normal.z * normal.z);
                if (length < 0.9f || length > 1.1f) {
                    allNormalsUnit = false;
                    break;
                }
            }
            (Vec3 min, Vec3 max) = mesh.ComputePositionBounds();
            float diagonal = MathF.Sqrt(
                (max.x - min.x) * (max.x - min.x) +
                (max.y - min.y) * (max.y - min.y) +
                (max.z - min.z) * (max.z - min.z));
            if (!(diagonal > 0.001f) || !float.IsFinite(diagonal)) {
                allBoundsPlausible = false;
            }
            if (!mesh.Bound.IsFinite) {
                allBoundsPlausible = false;
            }
            triangleSum += mesh.TriangleCount;
        }

        Check(allAttributeSizesMatch, $"{label}: attribute arrays match vertex counts");
        Check(allIndicesInRange, $"{label}: every index < vertex count (u16, flat)");
        Check(allPositionsFinite, $"{label}: all positions finite and within +/-10000");
        Check(allNormalsUnit, $"{label}: all normals unit length");
        Check(allBoundsPlausible, $"{label}: per-mesh computed and stored bounds plausible");
        CheckEqual(triangleSum, pmg.TotalTriangles, $"{label}: triangle sum");
    }

    static void MaterialChainSamples(IVirtualFileSystem vfs) {
        // Every automat slot of the three target PMDs resolves (aggregate assertion on top of the
        // per-model checks above) — this is the M4 loader contract.
        foreach ((string label, string pmdPath) in new[] { ("chassis", ChassisPmd), ("wheel", WheelPmd), ("interior", InteriorPmd) }) {
            Ets2MaterialSet set = Ets2MaterialSet.Resolve(vfs, pmdPath);
            Check(set.AllAutomatsResolved, $"{label}: all automats resolve in VFS");
            Check(set.AllTexturesResolved, $"{label}: all material textures resolve in VFS");
            bool pathsWellFormed = true;
            foreach (Ets2MaterialSlot slot in set.Slots) {
                pathsWellFormed &= slot.AutomatVfsPath.StartsWith("automat/", StringComparison.OrdinalIgnoreCase) &&
                                   slot.AutomatVfsPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
                if (slot.Automat != null) {
                    pathsWellFormed &= slot.Automat.Effect.Length > 0 && slot.Automat.Problems.Count == 0;
                }
            }
            Check(pathsWellFormed, $"{label}: automat paths are automat/*.mat and every automat parsed cleanly");
        }
    }

    static void TextureSamples() {
        // End-to-end proof that the material chain's tobj sources decode through the committed
        // HashFS v2 + GDeflate texture pipeline (owned by the texture milestone, used here read-only).
        CheckTextureDecodes("dlc_bus.scs", "vehicle/bus/man_lions_24/interior/curtains_blue_difspec.tobj", "interior tobj");
        CheckTextureDecodes("base_vehicle.scs", "vehicle/wheel/steel/front_new.tobj", "wheel tobj");
        CheckTextureDecodes("base_share.scs", "material/environment/interior_reflection.tobj",
                            "environment tobj");
    }

    static void CheckTextureDecodes(string archiveName, string vfsPath, string label) {
        string archivePath = Path.Combine(_ets2Root, archiveName);
        if (!Check(File.Exists(archivePath), $"{label}: archive {archiveName} exists")) {
            return;
        }

        using var archive = new HashFsV2Archive(archivePath);
        bool loaded = TobjTexture.TryLoadTexture(archive, vfsPath, out TobjTextureResult? texture, out string error);
        Check(loaded && texture != null, $"{label}: TryLoadTexture({vfsPath}) ({error})");
        if (texture == null) {
            return;
        }
        Check(texture.Info.Width > 0 && texture.Info.Height > 0,
              $"{label}: decoded size {texture.Info.Width}x{texture.Info.Height}");
        Check(texture.Faces.Length == (texture.Info.IsCube ? 6 : 1), $"{label}: face count matches cube flag");
        Check(texture.Dds.Length > 128, $"{label}: DDS payload reconstructed ({texture.Dds.Length} bytes)");
    }

    // --- helpers --------------------------------------------------------------------------------

    static Ets2MaterialTexture? FindTexture(Ets2MaterialSet set, string suffix) {
        foreach (Ets2MaterialSlot slot in set.Slots) {
            foreach (Ets2MaterialTexture texture in slot.Textures) {
                if (texture.VfsPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
                    return texture;
                }
            }
        }
        return null;
    }

    static bool ContainsAscii(byte[] block, string text) {
        for (int i = 0; i + text.Length <= block.Length; i++) {
            bool match = true;
            for (int j = 0; j < text.Length; j++) {
                if (block[i + j] != (byte)text[j]) {
                    match = false;
                    break;
                }
            }
            if (match) {
                return true;
            }
        }
        return false;
    }

    static bool Check(bool condition, string label) {
        _checks++;
        if (!condition) {
            _failures++;
            Console.WriteLine($"FAIL {label}");
        }
        return condition;
    }

    static void CheckEqual<T>(T actual, T expected, string label) {
        _checks++;
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) {
            _failures++;
            Console.WriteLine($"FAIL {label}: expected {expected}, got {actual}");
        }
    }
}
