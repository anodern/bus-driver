using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.world;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Godot-side renderer for generated vegetation instances (see docs/vegetation-generation.md §5/§7).
///
/// <para><b>Batching.</b> The planner emits one flat <see cref="VegetationInstance"/> list per road side /
/// prefab section; the renderer groups it per model index and emits exactly one
/// <see cref="MultiMeshInstance3D"/> per model (47 models max for the shipped data, ~16k instances map).
/// There is no per-instance node, so the streaming chunk manager can attach thousands of billboards per
/// chunk cheaply.</para>
///
/// <para><b>Billboards.</b> The shipped models are single planar meshes in the model XY plane (z == 0,
/// AABB depth 0) whose world-space size is baked into the vertices; the instance record carries only a
/// world position, so each MultiMesh instance transform is "identity basis + world position" and
/// <c>shaders/vegetation_billboard.gdshader</c> expands the plane into a yaw-only camera-facing quad.
/// Per-instance grey tint (the original <c>0xAARRGGBB</c> colour) travels through the MultiMesh custom
/// data. Model meshes and billboard materials are loaded once and cached statically by PMD path.</para>
///
/// <para><b>Fake shadow.</b> The original darkens the terrain band's vertex colours by 0.86 (§5.4); the
/// port approximates it with one unshaded, alpha-blended black quad per world band quad lifted a few cm
/// above the terrain (see <see cref="AttachShadowQuads"/>).</para>
///
/// <para>All methods are main-thread only (they create Godot resources/nodes).</para>
/// </summary>
public static class VegetationRenderer {
    public const string BillboardShaderPath = "res://shaders/vegetation_billboard.gdshader";

    /// <summary>Alpha scissor of the original vegetation cutout (alpha_ref 0.5).</summary>
    public const float BillboardAlphaScissor = 0.5f;

    /// <summary>Fake-shadow quad opacity: 1 - 0.86 (the original band darkening factor).</summary>
    public const float ShadowAlpha = 0.14f;

    /// <summary>How far shadow quads are lifted above the terrain to avoid z-fighting.</summary>
    public const float ShadowLift = 0.03f;

    /// <summary>
    /// Dev-scene diagnostic switch: print one <c>VEGETATION_RENDER_LOAD ...</c> line per model the first
    /// time it is loaded (source material class, bound albedo atlas, tint). Off by default (the shipped data
    /// has 47 models; the one-time lines are useful when validating data/material wiring).
    /// </summary>
    public static bool VerboseLogging { get; set; }

    sealed class ModelAssets {
        public Mesh Mesh = null!;
        public ShaderMaterial Material = null!;
    }

    /// <summary>PMD path -> loaded model assets, or <c>null</c> when that model must be skipped.</summary>
    static readonly Dictionary<string, ModelAssets?> ModelCache = new(StringComparer.Ordinal);

    /// <summary>Warn-once keys (a broken model must not spam one warning per instance).</summary>
    static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    static Shader? _billboardShader;
    static bool _billboardShaderFailed;

    /// <summary>
    /// Groups <paramref name="instances"/> by model, builds one <see cref="MultiMesh"/> per model under a new
    /// child <see cref="Node3D"/> of <paramref name="parent"/> and returns that node. Instance positions are
    /// world-space; they are converted into the parent's local space with <paramref name="parentWorld"/>
    /// (pass <c>parent.GlobalTransform</c>, or <c>parent.Transform</c> when not inside the tree yet).
    /// Returns <c>null</c> when there is nothing to render (empty list, out-of-range model indices, or every
    /// referenced model failed to load).
    /// </summary>
    public static Node3D? Attach(
        Node3D parent,
        Transform3D parentWorld,
        IReadOnlyList<VegetationInstance> instances,
        VegetationDef def,
        string name = "vegetation") {
        if (parent == null || instances == null || instances.Count == 0 || def?.Models == null
            || def.Models.Length == 0) {
            return null;
        }

        // Group in first-seen model order (sorted by model index for a deterministic node/batch order).
        var groups = new SortedDictionary<int, List<VegetationInstance>>();
        foreach (VegetationInstance instance in instances) {
            if (instance.ModelIndex < 0 || instance.ModelIndex >= def.Models.Length) {
                WarnOnce($"model-index:{instance.ModelIndex}",
                    $"VegetationRenderer: instance model index {instance.ModelIndex} is outside 0..{def.Models.Length - 1}; skipped.");
                continue;
            }

            if (!groups.TryGetValue(instance.ModelIndex, out List<VegetationInstance>? group)) {
                group = new List<VegetationInstance>();
                groups.Add(instance.ModelIndex, group);
            }

            group.Add(instance);
        }

        if (groups.Count == 0) {
            return null;
        }

        Transform3D worldToLocal = parentWorld.AffineInverse();
        Node3D? root = null;

        foreach (KeyValuePair<int, List<VegetationInstance>> pair in groups) {
            int modelIndex = pair.Key;
            List<VegetationInstance> group = pair.Value;
            string pmdPath = def.Models[modelIndex]?.Path ?? "";
            ModelAssets? assets = GetModelAssets(pmdPath);
            if (assets == null) {
                continue;
            }

            root ??= new Node3D { Name = name };

            var multiMesh = new MultiMesh {
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                UseCustomData = true,
                Mesh = assets.Mesh,
            };
            multiMesh.InstanceCount = group.Count;

            for (int i = 0; i < group.Count; i++) {
                VegetationInstance instance = group[i];
                var worldTransform = new Transform3D(Basis.Identity, FsVec.ToGodot(instance.Position));
                multiMesh.SetInstanceTransform(i, worldToLocal * worldTransform);

                // Original colour record is 0xAARRGGBB with R=G=B=Tint -> a plain grey multiplier.
                float tint = instance.Tint / 255f;
                multiMesh.SetInstanceCustomData(i, new Color(tint, tint, tint, 1f));
            }

            var multiMeshInstance = new MultiMeshInstance3D {
                Name = $"veg_{modelIndex}_{PathStem(pmdPath)}",
                Multimesh = multiMesh,
                MaterialOverride = assets.Material,
                // The original renders fake ground shadows instead of real shadow maps for vegetation;
                // keeping billboards out of the shadow pass also keeps 16k instances cheap.
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            };
            root.AddChild(multiMeshInstance);
        }

        if (root == null) {
            return null;
        }

        parent.AddChild(root);
        return root;
    }

    /// <summary>
    /// Fake-shadow approximation: builds one <see cref="ArrayMesh"/> containing 4 vertices + 2 triangles per
    /// world band quad (world -> parent-local, lifted <see cref="ShadowLift"/> metres along +Y) and returns
    /// the new child <see cref="Node3D"/> of <paramref name="parent"/>. The quads are unshaded, cull-disabled
    /// black with alpha≈0.14, i.e. the original 0.86 terrain-vertex-colour darkening without touching the
    /// terrain mesh. Returns <c>null</c> for an empty list.
    /// </summary>
    public static Node3D? AttachShadowQuads(
        Node3D parent,
        Transform3D parentWorld,
        IReadOnlyList<VegetationShadowQuad> quads,
        string name = "vegetation_shadows") {
        if (parent == null || quads == null || quads.Count == 0) {
            return null;
        }

        // VegetationShadowQuad corner order follows VegetationPlanner / the original band:
        //   P0 = (column i,   row j)      P1 = (column i+1, row j)
        //   P2 = (column i,   row j+1)    P3 = (column i+1, row j+1)
        // i.e. a "Z" order, not a ring -> triangles (P0,P1,P2) and (P1,P3,P2).
        int quadCount = quads.Count;
        var vertices = new Vector3[quadCount * 4];
        var normals = new Vector3[quadCount * 4];
        var indices = new int[quadCount * 6];
        Transform3D worldToLocal = parentWorld.AffineInverse();
        Vector3 worldLift = Vector3.Up * ShadowLift;

        for (int q = 0; q < quadCount; q++) {
            VegetationShadowQuad quad = quads[q];
            int v = q * 4;
            vertices[v + 0] = worldToLocal * (FsVec.ToGodot(quad.P0) + worldLift);
            vertices[v + 1] = worldToLocal * (FsVec.ToGodot(quad.P1) + worldLift);
            vertices[v + 2] = worldToLocal * (FsVec.ToGodot(quad.P2) + worldLift);
            vertices[v + 3] = worldToLocal * (FsVec.ToGodot(quad.P3) + worldLift);
            normals[v + 0] = Vector3.Up;
            normals[v + 1] = Vector3.Up;
            normals[v + 2] = Vector3.Up;
            normals[v + 3] = Vector3.Up;

            int i = q * 6;
            indices[i + 0] = v + 0;
            indices[i + 1] = v + 1;
            indices[i + 2] = v + 2;
            indices[i + 3] = v + 1;
            indices[i + 4] = v + 3;
            indices[i + 5] = v + 2;
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.Index] = indices;

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);

        var material = new StandardMaterial3D {
            ResourceName = "vegetation_fake_shadow",
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            AlbedoColor = new Color(0f, 0f, 0f, ShadowAlpha),
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            NoDepthTest = false,
            DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly,
        };

        var root = new Node3D { Name = name };
        root.AddChild(new MeshInstance3D {
            Name = "quads",
            Mesh = mesh,
            MaterialOverride = material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        parent.AddChild(root);
        return root;
    }

    // ------------------------------------------------------------------------------------------
    // Model / material loading (untiled static cache: 47 PMDs + 6 automat materials, loaded once).
    // ------------------------------------------------------------------------------------------

    static ModelAssets? GetModelAssets(string pmdPath) {
        if (string.IsNullOrWhiteSpace(pmdPath)) {
            return null;
        }

        if (ModelCache.TryGetValue(pmdPath, out ModelAssets? cached)) {
            return cached;
        }

        ModelAssets? assets = BuildModelAssets(pmdPath);
        ModelCache[pmdPath] = assets;
        return assets;
    }

    /// <summary>
    /// Loads one vegetation model through the normal model loader, keeps its <see cref="Mesh"/> and the
    /// albedo texture/colour of its material, then frees the throw-away node tree.
    /// Missing PMD/PMG/mesh/material is reported once and cached as "skip this model" (never throws).
    /// </summary>
    static ModelAssets? BuildModelAssets(string pmdPath) {
        if (LoadBillboardShader() == null) {
            return null; // warn-once already done by the loader
        }

        Node3D? built = null;
        try {
            built = PmgMeshBuilder.Build(pmdPath, 0, null, false, false);
            MeshInstance3D? meshInstance = FindFirstMeshInstance(built);
            Mesh? mesh = meshInstance?.Mesh;
            if (meshInstance == null || mesh == null) {
                WarnOnce($"mesh:{pmdPath}",
                    $"VegetationRenderer: '{pmdPath}' produced no visual MeshInstance3D; model skipped.");
                return null;
            }

            if (mesh.GetSurfaceCount() == 0) {
                WarnOnce($"surface:{pmdPath}",
                    $"VegetationRenderer: mesh of '{pmdPath}' has no surfaces; model skipped.");
                return null;
            }

            Material? sourceMaterial = meshInstance.MaterialOverride;
            if (sourceMaterial == null && mesh is ArrayMesh arrayMesh) {
                sourceMaterial = arrayMesh.SurfaceGetMaterial(0);
            }

            if (sourceMaterial == null) {
                WarnOnce($"material:{pmdPath}",
                    $"VegetationRenderer: '{pmdPath}' has no material; model skipped.");
                return null;
            }

            if (!TryExtractAlbedo(sourceMaterial, out Texture2D? albedoTexture, out Color albedoColor)
                || albedoTexture == null) {
                WarnOnce($"albedo:{pmdPath}",
                    $"VegetationRenderer: '{pmdPath}' material '{sourceMaterial.ResourceName}' has no albedo texture; model skipped.");
                return null;
            }

            // Vegetation materials (bus.dif.a.asmooth.fx) use `tint` as an albedo multiplier when the
            // .mat defines it: e.g. bush/leaf/desert/snow automat materials carry tint 0.7 (only the
            // oak/spruce green materials have no tint). MaterialConverter does not fold it in for the
            // cutout family, so apply it here to match the original shading.
            albedoColor = ApplyMaterialTint(sourceMaterial, albedoColor, pmdPath);

            var billboardMaterial = new ShaderMaterial {
                ResourceName = $"vegetation_billboard:{pmdPath}",
                Shader = _billboardShader!,
            };
            billboardMaterial.SetShaderParameter("albedo_texture", albedoTexture);
            billboardMaterial.SetShaderParameter("albedo_color", albedoColor);
            billboardMaterial.SetShaderParameter("alpha_scissor", BillboardAlphaScissor);
            billboardMaterial.SetShaderParameter("tint_strength", 1f);
            billboardMaterial.SetShaderParameter("brightness", 1f);

            if (VerboseLogging) {
                // One line per model (first load only): source material class, bound atlas and tint.
                GD.Print($"VEGETATION_RENDER_LOAD model='{pmdPath}' source_mat={sourceMaterial.GetType().Name} " +
                         $"('{sourceMaterial.ResourceName}') texture='{albedoTexture.ResourceName}' " +
                         $"{albedoTexture.GetWidth()}x{albedoTexture.GetHeight()} " +
                         $"albedo_color=({albedoColor.R:F2},{albedoColor.G:F2},{albedoColor.B:F2})");
            }

            return new ModelAssets {
                Mesh = mesh,
                Material = billboardMaterial,
            };
        } catch (Exception e) {
            // Missing files are the expected failure (vegetation model paths are data-driven).
            WarnOnce($"build:{pmdPath}",
                $"VegetationRenderer: '{pmdPath}' could not be built ({e.Message}); model skipped.");
            return null;
        } finally {
            // The source node tree is disposable: the cache keeps the Mesh/Material resources alive.
            built?.Free();
        }
    }

    /// <summary>
    /// Reads the albedo inputs out of whichever material profile the loader produced:
    /// Modern = <see cref="ShaderMaterial"/> with <c>albedo_texture</c> + <c>albedo_tint</c> (linear),
    /// Classic = <see cref="StandardMaterial3D"/> with AlbedoTexture + AlbedoColor (sRGB).
    /// </summary>
    static bool TryExtractAlbedo(Material material, out Texture2D? texture, out Color color) {
        texture = null;
        color = Colors.White;

        switch (material) {
            case ShaderMaterial shaderMaterial: {
                texture = ReadTexture(shaderMaterial, "albedo_texture");
                // MaterialConverter uses `albedo_tint`; keep `albedo_color` as an alias for hand-written
                // materials. Both deltas are linear multipliers from the .mat data.
                bool hasColor = TryReadColor(shaderMaterial, "albedo_color", out Color parsed);
                if (!hasColor) {
                    hasColor = TryReadColor(shaderMaterial, "albedo_tint", out parsed);
                }

                if (hasColor) {
                    color = parsed;
                }

                return texture != null;
            }

            case StandardMaterial3D standardMaterial:
                texture = standardMaterial.AlbedoTexture;
                // StandardMaterial3D takes its colour as sRGB; the .mat diffuse value the loader encoded
                // with LinearToSrgb() is recovered by converting back.
                color = standardMaterial.AlbedoColor.SrgbToLinear();
                return texture != null;

            default:
                return false;
        }
    }

    /// <summary>
    /// Folds the .mat <c>tint</c> multiplier into the billboard albedo. Vegetation materials are
    /// <c>bus.dif.a.asmooth.fx</c> cutouts where <c>tint</c> (when present) multiplies the texture;
    /// the Modern cutout family in <see cref="MaterialConverter"/> keeps it out of albedo_color, so
    /// the renderer recovers it from the material file named by the source material.
    /// </summary>
    static Color ApplyMaterialTint(Material sourceMaterial, Color albedo, string pmdPath) {
        string matPath = sourceMaterial.ResourceName;
        if (string.IsNullOrWhiteSpace(matPath)
            || !matPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) {
            return albedo;
        }

        try {
            MatFile mat = Cache.LoadMat(matPath);
            if (mat.tint is { Length: >= 3 }) {
                albedo = new Color(
                    albedo.R * mat.tint[0],
                    albedo.G * mat.tint[1],
                    albedo.B * mat.tint[2],
                    albedo.A);
            }
        } catch (Exception e) {
            WarnOnce($"tint:{pmdPath}",
                $"VegetationRenderer: '{pmdPath}' material tint '{matPath}' could not be read ({e.Message}); " +
                "using the untinted albedo.");
        }

        return albedo;
    }

    static Texture2D? ReadTexture(ShaderMaterial material, string parameter) {        Variant value = material.GetShaderParameter(parameter);
        return value.VariantType == Variant.Type.Object ? value.As<Texture2D>() : null;
    }

    static bool TryReadColor(ShaderMaterial material, string parameter, out Color color) {
        Variant value = material.GetShaderParameter(parameter);
        if (value.VariantType == Variant.Type.Color) {
            color = value.AsColor();
            return true;
        }

        color = Colors.White;
        return false;
    }

    static Shader? LoadBillboardShader() {
        if (_billboardShader != null) {
            return _billboardShader;
        }

        if (_billboardShaderFailed) {
            return null;
        }

        _billboardShader = GD.Load<Shader>(BillboardShaderPath);
        if (_billboardShader == null) {
            _billboardShaderFailed = true;
            WarnOnce("shader",
                $"VegetationRenderer: shader '{BillboardShaderPath}' could not be loaded; vegetation is not rendered.");
        }

        return _billboardShader;
    }

    static MeshInstance3D? FindFirstMeshInstance(Node node) {
        if (node is MeshInstance3D { Mesh: not null } meshInstance) {
            return meshInstance;
        }

        foreach (Node child in node.GetChildren()) {
            MeshInstance3D? found = FindFirstMeshInstance(child);
            if (found != null) {
                return found;
            }
        }

        return null;
    }

    static string PathStem(string path) {
        int slash = path.LastIndexOf('/');
        string file = slash >= 0 ? path[(slash + 1)..] : path;
        int dot = file.LastIndexOf('.');
        string stem = dot > 0 ? file[..dot] : file;
        // Godot node names must not contain these characters.
        return stem.Replace('.', '_').Replace(':', '_').Replace('@', '_').Replace('%', '_');
    }

    static void WarnOnce(string key, string message) {
        if (Warned.Add(key)) {
            GD.PushWarning(message);
        }
    }
}
