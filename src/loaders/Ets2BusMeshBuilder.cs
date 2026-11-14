using System;
using System.Collections.Generic;
using System.Globalization;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.Vfs;
using Godot;

namespace BusDriver;

/// <summary>
/// Builds Godot geometry and materials for one ETS2 1.50+ accessory model
/// (<c>.pmd</c> material/variant table + sibling <c>.pmg</c> mesh container).
/// </summary>
/// <remarks>
/// <para>
/// The loader is intentionally a thin translation layer: parsing stays in <c>src/core/fs</c>
/// (<see cref="Ets2Pmd"/>, <see cref="Ets2Pmg"/>, <see cref="Ets2MaterialSet"/>), this class only
/// turns the parsed buffers into <see cref="ArrayMesh"/>/<see cref="MeshInstance3D"/> and
/// <see cref="StandardMaterial3D"/> approximations of the ETS2 <c>eut2.*</c> shaders.
/// </para>
/// <para>
/// Coordinate system: ETS2 model space is +X = right, +Y = up, +Z = <b>rear</b> (the coach nose is
/// at -Z). That is the same handedness as Godot, so vertex positions/normals are used as-is and the
/// model faces Godot's native forward (-Z); no axis swizzle is applied. Note this differs from the
/// project-wide vehicle convention (+Z = front) — dev scenes only, see <c>docs/ets2-bus-scene.md</c>.
/// </para>
/// <para>
/// UVs in ETS2 PMGs are texel-scaled (not 0..1): they are divided by the base texture dimensions
/// here, per material. Reflections (<c>texture_reflection</c> cubemaps) are not applied — Godot
/// <see cref="StandardMaterial3D"/> has no environment-map slot; those textures are skipped and
/// counted in <see cref="Ets2BusBuildContext.SkippedCubeTextures"/>.
/// </para>
/// </remarks>
public static class Ets2BusMeshBuilder {
    /// <summary>Diagnostic switch: print the automat/material/texture resolution to stdout.</summary>
    internal static readonly bool DebugMaterials =
        System.Environment.GetEnvironmentVariable("BUSDRIVER_ETS2_DEBUG_MATERIALS") is "1" or "true";

    /// <summary>Shared state for one composed vehicle: VFS handle, texture/material caches, options.</summary>
    public sealed class Ets2BusBuildContext {
        public Ets2BusBuildContext(IVirtualFileSystem vfs) {
            Vfs = vfs;
        }

        public IVirtualFileSystem Vfs { get; }

        /// <summary>Paint colour from the paint-job accessory (linear RGB), used by <c>eut2.paint</c> materials.</summary>
        public Vector3 PaintColor { get; set; } = Vector3.One;

        /// <summary>Multiply vertex colours into albedo when the PMG has them (ETS2 bakes AO/weights there).</summary>
        public bool UseVertexColors { get; set; } = true;

        /// <summary>Flip the V texture coordinate when normalising texel UVs (diagnostic switch).</summary>
        public bool FlipV { get; set; }

        /// <summary>Cube-map reflection textures seen but not applied (documented deviation, not an error).</summary>
        public int SkippedCubeTextures => _skippedCubeTextures.Count;

        public IReadOnlyCollection<string> SkippedCubeTexturePaths => _skippedCubeTextures;

        private readonly Dictionary<string, TextureLoad?> _textures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CachedMaterial> _materials = new(StringComparer.Ordinal);
        private readonly HashSet<string> _skippedCubeTextures = new(StringComparer.Ordinal);

        /// <summary>Finds the HashFS v2 archive layer that owns <paramref name="gamePath"/>.</summary>
        public HashFsV2Archive? FindArchive(string gamePath) {
            string normalized = NormalizePath(gamePath);
            return FindArchive(Vfs, normalized);
        }

        static HashFsV2Archive? FindArchive(IVirtualFileSystem vfs, string path) {
            switch (vfs) {
                case ScsArchiveFs scs when scs.HashFsV2 != null:
                    if (scs.HashFsV2.Exists(path)) {
                        return scs.HashFsV2;
                    }
                    return null;
                case CompositeFs composite:
                    foreach (IVirtualFileSystem layer in composite.Layers) {
                        HashFsV2Archive? found = FindArchive(layer, path);
                        if (found != null) {
                            return found;
                        }
                    }
                    return null;
                default:
                    return null;
            }
        }

        internal TextureLoad? LoadTexture(string source, out bool cube) {
            cube = false;
            string path = NormalizePath(source);
            if (_textures.TryGetValue(path, out TextureLoad? cached)) {
                cube = cached?.IsCube ?? false;
                return cached;
            }

            HashFsV2Archive? archive = FindArchive(path);
            if (archive == null) {
                _textures[path] = null;
                return null;
            }

            if (!TobjTexture.TryLoadTexture(archive, path, out TobjTextureResult result, out string error)) {
                _textures[path] = null;
                return null;
            }

            if (result.Info.IsCube) {
                cube = true;
                _skippedCubeTextures.Add(path);
                _textures[path] = new TextureLoad { IsCube = true, Path = path, Info = result.Info };
                return _textures[path];
            }

            if (result.Faces.Length == 0) {
                _textures[path] = null;
                return null;
            }

            ImageTexture? texture = DdsTextureFactory.CreateTexture(result.Faces[0], path);
            if (texture == null) {
                _textures[path] = null;
                return null;
            }

            var loaded = new TextureLoad {
                Texture = texture,
                IsCube = false,
                Path = path,
                Width = result.Info.Width,
                Height = result.Info.Height,
                Info = result.Info,
            };
            if (System.Environment.GetEnvironmentVariable("BUSDRIVER_ETS2_DUMP_TEXTURES") is "1" or "true") {
                string dumpDir = System.Environment.GetEnvironmentVariable("BUSDRIVER_ETS2_DUMP_TEXTURES_DIR") ?? "user://ets2textures";
                dumpDir = ProjectSettings.GlobalizePath(dumpDir);
                DirAccess.MakeDirRecursiveAbsolute(dumpDir);
                string fileName = path.Replace('/', '_');
                GD.Print($"[ets2-tex] {path} {result.Info.Width}x{result.Info.Height} mips={result.Info.MipMapCount} " +
                         $"cube={result.Info.IsCube} dxgi={result.Info.DxgiFormat} flags=0x{result.Info.FormatFlags:X} " +
                         $"selector=0x{result.Info.FormatSelector:X} format={result.Faces[0].Format}");
                texture.GetImage().SavePng($"{dumpDir}/{fileName}.png");
            }
            _textures[path] = loaded;
            return loaded;
        }

        internal CachedMaterial GetOrCreateMaterial(string pmdPath, int look, int materialIndex,
            Ets2MaterialSlot? slot, string effect, out bool missing) {
            missing = slot == null;
            string key = string.Concat(pmdPath, "|", look.ToString(CultureInfo.InvariantCulture), "|",
                materialIndex.ToString(CultureInfo.InvariantCulture), "|", effect);
            if (_materials.TryGetValue(key, out CachedMaterial cached)) {
                return cached;
            }

            CachedMaterial built = BuildMaterial(slot, effect);
            _materials[key] = built;
            return built;
        }

        CachedMaterial BuildMaterial(Ets2MaterialSlot? slot, string effect) {
            var info = new CachedMaterial { Effect = effect, Slot = slot };
            if (slot?.Automat == null) {
                info.Material = new StandardMaterial3D {
                    AlbedoColor = new Color(0.85f, 0.15f, 0.85f), // magenta = missing automat, easy to spot
                    Metallic = 0.0f,
                    Roughness = 0.8f,
                };
                return info;
            }

            string lower = effect.ToLowerInvariant();
            bool glass = lower.Contains("glass");
            bool paint = !glass && lower.Contains("paint");
            bool lum = !glass && (lower.Contains(".lum") || lower.Contains("lamp") || lower.Contains("light"));

            var material = new StandardMaterial3D {
                Metallic = 0.0f,
                Roughness = 0.6f,
                VertexColorUseAsAlbedo = UseVertexColors && !glass && !lum,
                VertexColorIsSrgb = true,
            };

            // Base / diffuse texture.
            Ets2AutomatTexture? baseTexture = FindTextureBySlot(slot, "texture_base")
                ?? FindTextureContaining(slot, "base");
            if (baseTexture == null && !glass) {
                baseTexture = FirstNonNormalTexture(slot);
            }

            TextureLoad? baseLoad = null;
            if (baseTexture != null) {
                baseLoad = LoadTexture(baseTexture.Source, out bool isCube);
                if (isCube) {
                    baseLoad = null;
                } else if (baseLoad?.Texture != null) {
                    material.AlbedoTexture = baseLoad.Texture;
                    info.Textured = true;
                    info.BaseTexturePath = baseLoad.Path;
                }
            }

            // Normal map (ETS2 tiled normal maps; only the first set is used).
            Ets2AutomatTexture? normalTexture = FindTextureContaining(slot, "nmap")
                ?? FindTextureContaining(slot, "normal");
            if (normalTexture != null) {
                TextureLoad? normalLoad = LoadTexture(normalTexture.Source, out bool normalCube);
                if (!normalCube && normalLoad?.Texture != null) {
                    // Godot's normal maps are OpenGL-style (+Y up); ETS2 DDS normal maps are typically
                    // DirectX-style (+Y down), so the green channel is flipped by inverting the Y scale.
                    material.NormalEnabled = true;
                    material.NormalTexture = normalLoad.Texture;
                    material.NormalScale = 1.0f;
                    info.Textured = true;
                }
            }

            // Specular/shininess from the automat -> perceptual roughness approximation.
            float shininess = ParseFloat(slot.Automat.GetParameter("shininess"), 20.0f);
            float roughness = glass ? 0.05f : Mathf.Clamp(1.0f - shininess / 110.0f, 0.12f, 0.9f);

            if (glass) {
                material.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
                material.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
                material.Roughness = 0.05f;
                material.MetallicSpecular = 0.6f;
                material.AlbedoColor = new Color(0.72f, 0.80f, 0.85f, baseLoad?.Texture != null ? 0.55f : 0.28f);
                material.DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled;
            } else if (lum) {
                material.EmissionEnabled = true;
                material.Emission = new Color(1.0f, 0.94f, 0.82f);
                material.EmissionEnergyMultiplier = 1.6f;
                if (baseLoad?.Texture != null) {
                    material.EmissionTexture = baseLoad.Texture;
                    material.AlbedoTexture = baseLoad.Texture;
                }
                material.Roughness = 0.35f;
            } else if (paint) {
                material.AlbedoColor = new Color(PaintColor.X, PaintColor.Y, PaintColor.Z);
                material.Roughness = 0.38f;
                material.Metallic = 0.15f;
                if (baseLoad?.Texture == null) {
                    info.Textured = false;
                }
            } else {
                material.Roughness = roughness;
                material.Metallic = 0.05f;
            }

            info.Material = material;
            if (baseLoad is { Width: > 0, Height: > 0 }) {
                info.UvScale = new Vector2(1.0f / baseLoad.Width, 1.0f / baseLoad.Height);
                info.FlipV = FlipV;
            }
            if (DebugMaterials) {
                var slots = new List<string>();
                foreach (Ets2AutomatTexture texture in slot.Automat?.Textures ?? new List<Ets2AutomatTexture>()) {
                    slots.Add($"{texture.Slot}={texture.Source}");
                }
                GD.Print($"[ets2-mat] {slot.AutomatPath} effect={effect} paint={paint} glass={glass} lum={lum} " +
                         $"textured={info.Textured} base={(baseLoad?.Path ?? "<none>")} " +
                         $"slots=[{string.Join("; ", slots)}]");
            }
            return info;
        }

        static Ets2AutomatTexture? FindTextureBySlot(Ets2MaterialSlot slot, string name) {
            foreach (Ets2AutomatTexture texture in slot.Automat?.Textures ?? new List<Ets2AutomatTexture>()) {
                if (string.Equals(texture.Slot, name, StringComparison.OrdinalIgnoreCase)) {
                    return texture;
                }
            }
            return null;
        }

        static Ets2AutomatTexture? FindTextureContaining(Ets2MaterialSlot slot, string fragment) {
            foreach (Ets2AutomatTexture texture in slot.Automat?.Textures ?? new List<Ets2AutomatTexture>()) {
                if (texture.Slot.Contains(fragment, StringComparison.OrdinalIgnoreCase)) {
                    return texture;
                }
            }
            return null;
        }

        static Ets2AutomatTexture? FirstNonNormalTexture(Ets2MaterialSlot slot) {
            foreach (Ets2AutomatTexture texture in slot.Automat?.Textures ?? new List<Ets2AutomatTexture>()) {
                string slotName = texture.Slot.ToLowerInvariant();
                if (slotName.Contains("nmap") || slotName.Contains("normal") || slotName.Contains("reflection")) {
                    continue;
                }
                return texture;
            }
            return null;
        }

        static float ParseFloat(string text, float fallback) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
    }

    /// <summary>Texture cache entry for a resolved <c>.tobj</c>.</summary>
    internal sealed class TextureLoad {
        public ImageTexture? Texture;
        public bool IsCube;
        public string Path = "";
        public int Width;
        public int Height;
        public TobjImageInfo? Info;
    }

    internal sealed class CachedMaterial {
        public StandardMaterial3D Material = null!;
        public Ets2MaterialSlot? Slot;
        public string Effect = "";
        public bool Textured;
        public string BaseTexturePath = "";
        /// <summary>UV scale that converts ETS2 texel-space UVs to 0..1 (1/width, 1/height).</summary>
        public Vector2 UvScale = Vector2.One;
        /// <summary>True when V should be flipped when converting texel-space UVs.</summary>
        public bool FlipV;
    }

    /// <summary>Description of one model to build.</summary>
    public sealed class Ets2ModelRequest {
        /// <summary>PMD path in the mounted VFS (leading slash optional).</summary>
        public string PmdPath = "";
        /// <summary>PMD look name (case-insensitive); empty = look 0.</summary>
        public string Look = "";
        /// <summary>PMD variant names that must be visible (union); empty = do not filter groups.</summary>
        public IReadOnlyList<string> Variants = Array.Empty<string>();
        /// <summary>Node name prefix for the built part (e.g. "cabin").</summary>
        public string PartName = "part";
        /// <summary>Keep the shadow-pass meshes instead of skipping them (debug).</summary>
        public bool IncludeShadowMeshes;
    }

    /// <summary>Result of building one accessory model.</summary>
    public sealed class Ets2ModelBuild {
        public string PmdPath = "";
        public string PmgPath = "";
        public string PartName = "";
        public Node3D? Root;
        public int LookIndex = -1;
        public string LookName = "";
        public List<string> VariantNames { get; } = new();
        public int Groups;
        public int VisibleGroups;
        public int MeshInstances;
        public int ShadowMeshInstances;
        public int Triangles;
        public int MaterialSlots;
        public int TexturedMaterials;
        public int MissingMaterials;
        public int MissingTextures;
        public int SkippedCubeTextures;
        public Aabb Bounds;
        public bool HasBounds;
        /// <summary>Bone rig of a skinned PMG (doors/wiper/shade); null for rigid models.</summary>
        public Ets2PmaPlayer? Rig;
        /// <summary>PMG bone count (0 for rigid models).</summary>
        public int Bones;
        /// <summary>Mesh instances produced by the rigid per-bone split of skinned meshes.</summary>
        public int RigidMeshInstances;
        /// <summary>Triangles whose vertices were dominated by different bones (rigid split seam).</summary>
        public int CrossBoneTriangles;
        public Dictionary<string, Transform3D> Locators { get; } = new(StringComparer.Ordinal);
        public List<string> Warnings { get; } = new();
        public List<string> Errors { get; } = new();
        public string? Error;

        public bool Succeeded => Error == null && MeshInstances > 0;
    }

    /// <summary>Builds one accessory model. Never throws; failures land in <see cref="Ets2ModelBuild.Error"/>.</summary>
    public static Ets2ModelBuild Build(Ets2BusBuildContext context, Ets2ModelRequest request) {
        var build = new Ets2ModelBuild {
            PmdPath = NormalizePath(request.PmdPath),
            PartName = request.PartName,
        };
        try {
            BuildCore(context, request, build);
        } catch (Exception exception) {
            build.Error = $"{exception.GetType().Name}: {exception.Message}";
            build.Errors.Add(build.Error);
        }
        return build;
    }

    static void BuildCore(Ets2BusBuildContext context, Ets2ModelRequest request, Ets2ModelBuild build) {
        string pmdPath = build.PmdPath;
        if (pmdPath.Length == 0) {
            build.Error = "PMD path is empty";
            return;
        }

        if (!context.Vfs.Exists(pmdPath)) {
            build.Error = $"PMD not found in mounted VFS: {pmdPath}";
            return;
        }

        build.PmgPath = PmgPathFor(pmdPath);
        Ets2Pmd pmd = Ets2Pmd.Load(context.Vfs, pmdPath);
        build.LookIndex = request.Look.Length > 0 ? pmd.GetLookIndex(request.Look) : 0;
        if (build.LookIndex < 0) {
            build.Warnings.Add($"look '{request.Look}' not in PMD ({string.Join(",", LookNames(pmd))}); using look 0");
            build.LookIndex = 0;
        }
        build.LookName = pmd.GetLookName(build.LookIndex);

        List<int> variantIndices = new();
        foreach (string variantName in request.Variants) {
            int index = pmd.GetVariantIndex(variantName);
            if (index < 0) {
                build.Warnings.Add($"variant '{variantName}' not in PMD ({string.Join(",", VariantNames(pmd))})");
            } else {
                variantIndices.Add(index);
                build.VariantNames.Add(pmd.GetVariantName(index));
            }
        }
        if (variantIndices.Count == 0) {
            build.Warnings.Add("no variant selected; all PMG groups are visible");
        }

        if (!context.Vfs.Exists(build.PmgPath)) {
            build.Error = $"PMG not found in mounted VFS: {build.PmgPath}";
            return;
        }

        Ets2Pmg pmg = Ets2Pmg.Load(context.Vfs, build.PmgPath);
        Ets2MaterialSet materialSet = Ets2MaterialSet.Resolve(context.Vfs, pmdPath, pmd);
        build.MaterialSlots = materialSet.SlotCount;

        var root = new Node3D { Name = request.PartName };
        build.Root = root;

        // Skinned models (doors, wiper, windscreen shade) get a bone rig with the PMG bind pose. The
        // rig is also the playback driver: callers attach a PMA clip through Ets2PmaPlayer.SetClip.
        if (pmg.BoneCount > 0) {
            build.Bones = pmg.BoneCount;
            build.Rig = Ets2PmaPlayer.CreateRig(pmg);
            root.AddChild(build.Rig);
        }

        bool filterGroups = variantIndices.Count > 0 && pmd.GroupCount == pmg.GroupCount && pmg.GroupCount > 1;
        build.Groups = pmg.GroupCount;
        var groupNodes = new Node3D[pmg.GroupCount];

        for (int groupIndex = 0; groupIndex < pmg.Groups.Length; groupIndex++) {
            Ets2PmgGroup group = pmg.Groups[groupIndex];
            bool visible = !filterGroups || IsGroupVisibleForAnyVariant(pmd, variantIndices, groupIndex);
            if (!visible) {
                continue;
            }
            build.VisibleGroups++;

            var groupNode = new Node3D { Name = SafeNodeName($"{groupIndex}_{GroupName(group)}") };
            root.AddChild(groupNode);
            groupNodes[groupIndex] = groupNode;

            for (int offset = 0; offset < group.MeshCount; offset++) {
                int meshIndex = group.MeshId + offset;
                if (meshIndex < 0 || meshIndex >= pmg.Meshes.Length) {
                    build.Warnings.Add($"group {groupIndex} references mesh {meshIndex} outside 0..{pmg.Meshes.Length - 1}");
                    continue;
                }

                Ets2PmgMesh mesh = pmg.Meshes[meshIndex];
                Ets2MaterialSlot? slot = materialSet.Get(build.LookIndex, mesh.MaterialIndex);
                string effect = slot?.Effect ?? "";
                bool shadow = slot?.Automat?.IsShadowEffect == true
                    || effect.Contains("shadow", StringComparison.OrdinalIgnoreCase);
                if (shadow && !request.IncludeShadowMeshes) {
                    build.ShadowMeshInstances++;
                    continue;
                }

                CachedMaterial? material = context.GetOrCreateMaterial(pmdPath, build.LookIndex,
                    mesh.MaterialIndex, slot, effect, out bool missingMaterial);
                if (missingMaterial) {
                    build.MissingMaterials++;
                }
                if (material?.Textured == true) {
                    build.TexturedMaterials++;
                }
                if (slot != null) {
                    CountMissingTextures(slot, build);
                }

                (Vec3 min, Vec3 max) = mesh.ComputePositionBounds();
                var meshAabb = new Aabb(ToVector3(min), ToVector3(max) - ToVector3(min));
                if (build.HasBounds) {
                    build.Bounds = build.Bounds.Merge(meshAabb);
                } else {
                    build.Bounds = meshAabb;
                    build.HasBounds = true;
                }

                // Skinned meshes are split per dominant bone and parented under the bone nodes with
                // the inverse bind transform; the bone node then supplies the animated pose.
                if (build.Rig != null && build.Bones > 0 && mesh.IsSkinned) {
                    int splitInstances = AddRigidBoneMeshes(mesh, material, context, build, pmg, meshIndex);
                    if (splitInstances > 0) {
                        build.RigidMeshInstances += splitInstances;
                        build.MeshInstances += splitInstances;
                        build.Triangles += mesh.TriangleCount;
                        continue;
                    }
                }

                ArrayMesh? arrayMesh = BuildArrayMesh(mesh, material, context);
                if (arrayMesh == null) {
                    build.Warnings.Add($"mesh {meshIndex}: no drawable geometry");
                    continue;
                }

                var instance = new MeshInstance3D {
                    Name = SafeNodeName($"mesh{meshIndex}"),
                    Mesh = arrayMesh,
                };
                if (material?.Material != null) {
                    instance.MaterialOverride = material.Material;
                }
                groupNode.AddChild(instance);
                build.MeshInstances++;
                build.Triangles += mesh.TriangleCount;
            }
        }

        // Locators: named attachment points (wheels, interior, lights...). The PMG stores the
        // rotation as a quaternion whose raw component order is (w, x, y, z); the parser exposes
        // 'RotationXyzw' for the conventional (x, y, z, w) order used by Godot's Quaternion.
        foreach (Ets2PmgLocator locator in pmg.Locators) {
            string name = locator.FullName.Length > 0 ? locator.FullName : locator.Name.Text;
            if (string.IsNullOrEmpty(name)) {
                continue;
            }
            Vec4 rotation = locator.RotationXyzw;
            var quaternion = new Quaternion(rotation.x, rotation.y, rotation.z, rotation.w);
            build.Locators[name] = new Transform3D(
                new Basis(quaternion).Scaled(Vector3.One * locator.Scale),
                ToVector3(locator.Position));
        }

        build.SkippedCubeTextures = context.SkippedCubeTextures;
    }

    static bool IsGroupVisibleForAnyVariant(Ets2Pmd pmd, IReadOnlyList<int> variantIndices, int groupIndex) {
        // A model is composed with the union of the requested variants (ETS2 shows a group when at
        // least one selected variant marks it visible), unlike Pmd/IsGroupVisible's "all" helper.
        foreach (int variant in variantIndices) {
            if (pmd.IsGroupVisible(variant, groupIndex)) {
                return true;
            }
        }
        return false;
    }

    static void CountMissingTextures(Ets2MaterialSlot slot, Ets2ModelBuild build) {
        foreach (Ets2MaterialTexture texture in slot.Textures) {
            if (!texture.Exists) {
                build.MissingTextures++;
            }
        }
    }

    static IEnumerable<string> LookNames(Ets2Pmd pmd) {
        foreach (Token token in pmd.Looks) {
            yield return token.Text;
        }
    }

    static IEnumerable<string> VariantNames(Ets2Pmd pmd) {
        foreach (Token token in pmd.Variants) {
            yield return token.Text;
        }
    }

    static string GroupName(Ets2PmgGroup group) {
        string text = group.Name.Text;
        return text.Length > 0 ? text : "group";
    }

    static string SafeNodeName(string name) {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char character in name) {
            builder.Append(char.IsLetterOrDigit(character) || character is '_' or '-' ? character : '_');
        }
        string result = builder.ToString();
        return result.Length == 0 ? "node" : result;
    }

    /// <summary>
    /// Splits a skinned PMG mesh into one <see cref="MeshInstance3D"/> per dominant bone. Each vertex
    /// is assigned to the bone with the largest of its four inline weights (all shipped coach door /
    /// wiper / shade meshes are fully rigid, one bone per vertex), triangles are grouped by their
    /// majority bone, the vertex positions stay in model space, and the instance's local transform is
    /// the inverse bind matrix — so a bone node at its bind pose renders the original mesh exactly.
    /// </summary>
    /// <returns>Number of instances created; 0 when the mesh has to fall back to a single rigid mesh.</returns>
    static int AddRigidBoneMeshes(Ets2PmgMesh mesh, CachedMaterial? material, Ets2BusBuildContext context,
        Ets2ModelBuild build, Ets2Pmg pmg, int meshIndex) {
        Ets2PmaPlayer? rig = build.Rig;
        if (rig == null || mesh.VertexCount <= 0 || mesh.Indices.Length < 3) {
            return 0;
        }
        if (mesh.BoneIndices.Length < mesh.VertexCount * 4 || mesh.BoneWeights.Length < mesh.VertexCount * 4) {
            return 0;
        }
        int boneCount = pmg.Bones.Length;
        var dominant = new int[mesh.VertexCount];
        for (int vertex = 0; vertex < mesh.VertexCount; vertex++) {
            int best = -1;
            int bestWeight = 0;
            for (int influence = 0; influence < 4; influence++) {
                int weight = mesh.BoneWeights[vertex * 4 + influence];
                int bone = mesh.BoneIndices[vertex * 4 + influence];
                if (weight > bestWeight) {
                    bestWeight = weight;
                    best = bone;
                }
            }
            if (bestWeight <= 0 || best < 0 || best >= boneCount || best >= rig.BoneNodes.Count) {
                return 0;
            }
            dominant[vertex] = best;
        }

        int triangleCount = mesh.Indices.Length / 3;
        var groups = new SortedDictionary<int, List<int>>();
        for (int triangle = 0; triangle < triangleCount; triangle++) {
            int a = mesh.Indices[triangle * 3];
            int b = mesh.Indices[triangle * 3 + 1];
            int c = mesh.Indices[triangle * 3 + 2];
            if (a >= dominant.Length || b >= dominant.Length || c >= dominant.Length) {
                return 0;
            }
            int bone = dominant[a];
            if (dominant[b] != bone || dominant[c] != bone) {
                // Majority vote; the seam stays attached to one bone (rigid split, no skin blending).
                build.CrossBoneTriangles++;
                bone = dominant[b] == dominant[c] ? dominant[b] : bone;
            }
            if (!groups.TryGetValue(bone, out List<int>? list)) {
                list = new List<int>();
                groups[bone] = list;
            }
            list.Add(triangle);
        }

        int created = 0;
        foreach (KeyValuePair<int, List<int>> group in groups) {
            int bone = group.Key;
            ArrayMesh? subMesh = BuildArrayMeshSubset(mesh, material, context, group.Value, out int triangles);
            if (subMesh == null || triangles == 0) {
                continue;
            }
            Node3D boneNode = rig.BoneNodes[bone];
            var instance = new MeshInstance3D {
                Name = SafeNodeName($"bone{bone}_mesh{meshIndex}"),
                Mesh = subMesh,
                Transform = Ets2PmaPlayer.RowMajorToTransform(pmg.Bones[bone].TransformReversed),
            };
            if (material?.Material != null) {
                instance.MaterialOverride = material.Material;
            }
            boneNode.AddChild(instance);
            created++;
        }
        return created;
    }

    /// <summary>Builds an <see cref="ArrayMesh"/> from a subset of a mesh's triangles (rigid split).</summary>
    static ArrayMesh? BuildArrayMeshSubset(Ets2PmgMesh mesh, CachedMaterial? material,
        Ets2BusBuildContext context, IReadOnlyList<int> triangles, out int triangleCount) {
        triangleCount = 0;
        if (triangles.Count == 0) {
            return null;
        }

        var remap = new int[mesh.VertexCount];
        Array.Fill(remap, -1);
        var used = new List<int>(triangles.Count * 3);
        var indices = new List<int>(triangles.Count * 3);
        foreach (int triangle in triangles) {
            for (int corner = 0; corner < 3; corner++) {
                int vertex = mesh.Indices[triangle * 3 + corner];
                if (remap[vertex] < 0) {
                    remap[vertex] = used.Count;
                    used.Add(vertex);
                }
                indices.Add(remap[vertex]);
            }
        }
        if (used.Count == 0) {
            return null;
        }

        var vertices = new Vector3[used.Count];
        var normals = new Vector3[used.Count];
        bool hasNormals = mesh.Normals.Length == mesh.VertexCount;
        bool hasUvs = mesh.Uvs.Length == mesh.VertexCount;
        Vector2 uvScale = material?.UvScale ?? Vector2.One;
        float vSign = material?.FlipV == true ? -1.0f : 1.0f;
        bool texelSpace = hasUvs && UsesTexelSpaceUvs(mesh.Uvs);
        Vector2 scale = texelSpace ? new Vector2(uvScale.X, uvScale.Y * vSign) : new Vector2(1.0f, vSign);
        var uvs = new Vector2[used.Count];
        for (int i = 0; i < used.Count; i++) {
            int source = used[i];
            vertices[i] = ToVector3(mesh.Positions[source]);
            normals[i] = hasNormals ? ToVector3(mesh.Normals[source]) : Vector3.Up;
            if (hasUvs) {
                uvs[i] = new Vector2(mesh.Uvs[source].x * scale.X, mesh.Uvs[source].y * scale.Y);
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
        if (mesh.HasColors && mesh.Colors.Length == mesh.VertexCount) {
            var colors = new Color[used.Count];
            for (int i = 0; i < used.Count; i++) {
                colors[i] = ToColor(mesh.Colors[used[i]]);
            }
            arrays[(int)Mesh.ArrayType.Color] = colors;
        }

        var arrayMesh = new ArrayMesh();
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        triangleCount = indices.Count / 3;
        return arrayMesh;
    }

    /// <summary>Builds one PMG mesh into an <see cref="ArrayMesh"/> with per-material UV normalisation.</summary>
    static ArrayMesh? BuildArrayMesh(Ets2PmgMesh mesh, CachedMaterial? material, Ets2BusBuildContext context) {
        if (mesh.Positions.Length == 0 || mesh.Indices.Length == 0) {
            return null;
        }

        var vertices = new Vector3[mesh.Positions.Length];
        for (int i = 0; i < vertices.Length; i++) {
            vertices[i] = ToVector3(mesh.Positions[i]);
        }

        var normals = new Vector3[vertices.Length];
        if (mesh.Normals.Length == vertices.Length) {
            for (int i = 0; i < normals.Length; i++) {
                normals[i] = ToVector3(mesh.Normals[i]);
            }
        } else {
            for (int i = 0; i < normals.Length; i++) {
                normals[i] = Vector3.Up;
            }
        }

        Vector2 uvScale = material?.UvScale ?? Vector2.One;
        float vSign = material?.FlipV == true ? -1.0f : 1.0f;
        var uvs = new Vector2[vertices.Length];
        if (mesh.Uvs.Length == vertices.Length) {
            // ETS2 stores UVs in two different spaces: body/`tsnmapuv` materials use texel-space
            // coordinates (0..texture size), while some smaller models (wheels, decals) already
            // store normalized 0..1 UVs. Detect per mesh instead of dividing everything by the
            // texture size (which collapsed the wheel UVs into a single texel -> solid green).
            bool texelSpace = UsesTexelSpaceUvs(mesh.Uvs);
            Vector2 scale = texelSpace
                ? new Vector2(uvScale.X, uvScale.Y * vSign)
                : new Vector2(1.0f, vSign);
            for (int i = 0; i < uvs.Length; i++) {
                uvs[i] = new Vector2(mesh.Uvs[i].x * scale.X, mesh.Uvs[i].y * scale.Y);
            }
        }

        var indices = new int[mesh.Indices.Length];
        for (int i = 0; i < indices.Length; i++) {
            indices[i] = mesh.Indices[i];
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        if (mesh.HasColors && mesh.Colors.Length == vertices.Length) {
            var colors = new Color[vertices.Length];
            for (int i = 0; i < colors.Length; i++) {
                colors[i] = ToColor(mesh.Colors[i]);
            }
            arrays[(int)Mesh.ArrayType.Color] = colors;
        }

        var arrayMesh = new ArrayMesh();
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return arrayMesh;
    }

    /// <summary>
    /// Heuristic: ETS2 body meshes store UVs in texel space (values well above 1), while wheels,
    /// glass and small decals store normalized UVs. Treat anything above this threshold as texel space.
    /// </summary>
    static bool UsesTexelSpaceUvs(Vec2[] uvs) {
        const float normalizedLimit = 1.02f;
        foreach (Vec2 uv in uvs) {
            if (Mathf.Abs(uv.x) > normalizedLimit || Mathf.Abs(uv.y) > normalizedLimit) {
                return true;
            }
        }
        return false;
    }

    static Color ToColor(uint value) {
        // ETS2 stores vertex colours as 0xAARRGGBB (same packing as the classic PMG loader).
        float a = ((value >> 24) & 0xFF) / 255.0f;
        float r = ((value >> 16) & 0xFF) / 255.0f;
        float g = ((value >> 8) & 0xFF) / 255.0f;
        float b = (value & 0xFF) / 255.0f;
        return new Color(r, g, b, a);
    }

    static Vector3 ToVector3(Vec3 value) => new(value.x, value.y, value.z);

    /// <summary>Normalises a game path for the VFS (forward slashes, no leading slash).</summary>
    public static string NormalizePath(string path) {
        if (string.IsNullOrEmpty(path)) {
            return "";
        }
        string normalized = path.Replace('\\', '/').Trim();
        return normalized.TrimStart('/');
    }

    static string PmgPathFor(string pmdPath) =>
        pmdPath.EndsWith(".pmd", StringComparison.OrdinalIgnoreCase)
            ? string.Concat(pmdPath.AsSpan(0, pmdPath.Length - 4), ".pmg")
            : pmdPath + ".pmg";
}
