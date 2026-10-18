using System;
using System.Collections.Generic;
using BusDriver.Core;

namespace BusDriver.Core.fs;

/// <summary>Rendering family of a shipped effect, as far as the Godot material converter cares.</summary>
public enum MaterialFamily {
    /// <summary>Unknown/legacy effect — converter falls back to a neutral PBR material.</summary>
    Unknown,
    /// <summary>Opaque lit material with specular (<c>bus.dif_spec*</c>, <c>bus.building.day</c>).</summary>
    Surface,
    /// <summary>Opaque lit material with alpha cutout (<c>*.a</c>, <c>asmooth</c>).</summary>
    SurfaceCutout,
    /// <summary>Opaque lit material without specular (<c>bus.dif*</c>).</summary>
    SurfaceDiffuse,
    /// <summary>Transparent lit decal using over blending (<c>*.decal.over</c>).</summary>
    DecalOver,
    /// <summary>Opaque lit material with environment reflection (<c>*.add.env*</c>).</summary>
    SurfaceEnv,
    /// <summary>Self-illuminated material; texture alpha is a luminance mask (<c>bus.dif_lum*</c>).</summary>
    Emissive,
    /// <summary>Unlit sign using <c>tex × vertex color</c> with alpha cutout (<c>bus.sign</c>/<c>dry.sign</c>).</summary>
    UnlitSign,
    /// <summary>Unlit additive sprite/decal (<c>bus.flare</c>, <c>dry.*.add</c>).</summary>
    UnlitAdd,
    /// <summary>Unlit subtractive shadow decal (<c>dry.*.sub</c>).</summary>
    UnlitShadowSub,
    /// <summary>Water surface (<c>bus.water</c>).</summary>
    Water,
    /// <summary>Tinted glass (<c>bus.none_spec.add.env.tintadd</c>).</summary>
    Glass,
}

/// <summary>Fixed-function blend mode shipped in the effect's <c>.rs</c> state file.</summary>
public enum MaterialBlend {
    Opaque,
    Over,
    Add,
    Multiply,
    Subtract,
    TintAdd,
}

/// <summary>Classification result for one effect name.</summary>
public sealed class MaterialClassification {
    public MaterialFamily Family = MaterialFamily.Unknown;
    public MaterialBlend Blend = MaterialBlend.Opaque;
    public bool AlphaTest;
    public bool Decal;
    public bool PlanarUv;
    public bool Paint;
    public bool UsesSpecular;
    public bool UsesEnv;
    public bool UsesLuminanceMask;
}

/// <summary>
/// Maps a shipped <c>.mat</c> effect name (e.g. <c>bus.dif_spec.add.env.fx</c>) to a rendering family.
/// Rules are derived from the 93 effect names actually referenced by shipped materials
/// (see docs/material-port-research.md §4.2 / docs/material-research/01-effect-format.md).
/// </summary>
public static class MaterialClassifier {
    static readonly HashSet<string> BlendTokens = ["over", "add", "mult", "mult2", "sub", "tintadd"];

    /// <summary>Lower-cased effect name with the legacy <c>.fx</c> suffix removed.</summary>
    public static string NormalizeEffectName(string shaderName) {
        string name = (shaderName ?? "").Trim();
        if (name.EndsWith(".fx", StringComparison.OrdinalIgnoreCase)) {
            name = name[..^3];
        }
        return name.ToLowerInvariant();
    }

    public static MaterialClassification Classify(string shaderName) {
        var result = new MaterialClassification();
        string n = NormalizeEffectName(shaderName);
        if (n.Length == 0) {
            return result;
        }
        string[] tokens = n.Split('.');
        string last = tokens.Length > 0 ? tokens[^1] : n;
        bool has = tokens.Contains("decal");
        bool isDryOrUi = n.StartsWith("dry.", StringComparison.Ordinal) || n == "ui";
        bool isSign = n.Contains("sign");
        bool isFlare = n.Contains("flare");
        bool isLum = n.Contains("dif_lum");
        bool isEnv = n.Contains("add.env");
        bool isWater = n.Contains("water");
        bool isGlass = n.Contains("none_spec") && n.Contains("tintadd");

        result.Decal = has;
        result.PlanarUv = tokens.Contains("tg0") || tokens.Contains("tg1");
        result.Paint = tokens.Contains("paint");
        result.AlphaTest = tokens.Contains("a") || tokens.Contains("asmooth") || isSign || isGlass;

        // Blend mode is the final effect-name token (add.env is a lighting term, not a blend mode).
        result.Blend = last switch {
            "over" => MaterialBlend.Over,
            "add" => MaterialBlend.Add,
            "mult" or "mult2" => MaterialBlend.Multiply,
            "sub" => MaterialBlend.Subtract,
            "tintadd" => MaterialBlend.TintAdd,
            _ => MaterialBlend.Opaque,
        };

        if (isWater) {
            result.Family = MaterialFamily.Water;
            result.AlphaTest = false;
            return result;
        }
        if (isGlass) {
            result.Family = MaterialFamily.Glass;
            result.Blend = MaterialBlend.Over;
            return result;
        }
        if (isLum || n.Contains("building.night") || n.Contains("building.add.env.night")) {
            result.Family = MaterialFamily.Emissive;
            result.UsesLuminanceMask = true;
            return result;
        }
        if (isDryOrUi || isSign || isFlare) {
            if (isFlare || result.Blend == MaterialBlend.Add) {
                result.Family = MaterialFamily.UnlitAdd;
                result.Blend = MaterialBlend.Add;
            } else if (result.Blend == MaterialBlend.Subtract) {
                result.Family = MaterialFamily.UnlitShadowSub;
            } else {
                result.Family = MaterialFamily.UnlitSign;
            }
            return result;
        }
        // Buildings: day variants run the dif_spec program; night variants already matched dif_lum above.
        if (n.Contains("building.day")) {
            result.Family = MaterialFamily.Surface;
            result.UsesSpecular = true;
            return result;
        }
        if (isEnv) {
            result.Family = MaterialFamily.SurfaceEnv;
            result.UsesEnv = true;
            return result;
        }
        // Skybox meshes are unlit textured surfaces in this pipeline (P0 fallback; a dedicated sky
        // shader samples the original sky textures in P1).
        if (n.Contains("sky")) {
            result.Family = MaterialFamily.UnlitSign;
            return result;
        }
        // Projected light pools / light cones: additive (sub variants darken like shadows).
        if (n.Contains("projection") || n.Contains("bus.light")) {
            result.Family = last == "sub" ? MaterialFamily.UnlitShadowSub : MaterialFamily.UnlitAdd;
            return result;
        }
        // Engine-internal material classes with no .rfx: map to the closest lit fallback.
        if (n == "road") {
            result.Family = MaterialFamily.SurfaceDiffuse;
            return result;
        }
        if (n == "vegetation") {
            result.Family = MaterialFamily.SurfaceCutout;
            result.AlphaTest = true;
            return result;
        }
        bool isDifSpec = n.Contains("dif_spec");
        bool isDif = n.Contains("dif_opac") || n.Contains("dif_over") || n.Contains("dif_mask")
            || n.Contains("dif_weight") || n.Contains("flat.dif") || tokens.Contains("dif")
            || n.StartsWith("dif", StringComparison.Ordinal);
        if (!isDifSpec && !isDif) {
            return result;
        }
        result.UsesSpecular = isDifSpec;
        if (has && result.Blend == MaterialBlend.Over) {
            result.Family = MaterialFamily.DecalOver;
            return result;
        }
        if (result.AlphaTest) {
            result.Family = MaterialFamily.SurfaceCutout;
            return result;
        }
        result.Family = isDifSpec ? MaterialFamily.Surface : MaterialFamily.SurfaceDiffuse;
        return result;
    }
}

/// <summary>
/// Engine-independent description of one material instance: family/blend/alpha state, texture slots
/// resolved to semantics (base/gloss/reflection/normal), and the numeric parameters needed by the
/// Godot material converter.
/// </summary>
public sealed class MaterialSpec {
    public MatFile Source { get; }
    public string MatPath { get; }
    public string ShaderName { get; }
    /// <summary>Lower-cased effect name without <c>.fx</c>.</summary>
    public string EffectName { get; }

    public MaterialFamily Family { get; private set; }
    public MaterialBlend Blend { get; private set; }
    public bool AlphaTest { get; private set; }
    public float AlphaRef { get; private set; }
    public bool Decal { get; private set; }
    public bool PlanarUv { get; private set; }
    public bool Paint { get; private set; }
    public int QueueBias { get; private set; }

    public float Shininess { get; private set; }
    public float TintOpacity { get; private set; }
    public float[]? Ambient { get; private set; }
    public float[]? Diffuse { get; private set; }
    public float[]? Specular { get; private set; }
    public float[]? Tint { get; private set; }
    public float[]? EnvFactor { get; private set; }
    public float[]? Aux0 { get; private set; }
    public float[]? Aux1 { get; private set; }
    public float[]? Aux2 { get; private set; }
    public float[]? Aux3 { get; private set; }

    public string[] TexturePaths { get; }
    public TobjFile[] Tobjs { get; }
    public string? BaseTexturePath { get; private set; }
    public TobjFile? BaseTobj { get; private set; }
    public string? OverTexturePath { get; private set; }
    public TobjFile? OverTobj { get; private set; }
    public string? GlossTexturePath { get; private set; }
    public TobjFile? GlossTobj { get; private set; }
    public string? ReflectionTexturePath { get; private set; }
    public TobjFile? ReflectionTobj { get; private set; }
    public string? NormalTexturePath { get; private set; }
    public TobjFile? NormalTobj { get; private set; }

    /// <summary>
    /// Original shading multiplies the vertex colour into the light sum and then doubles the diffuse
    /// term (<c>2·COLOR·light·texture</c>). To keep neutral mid-grey meshes (0x7F) at 1.0 in a PBR
    /// pipeline, the vertex colour is normalized with gain 2 for lit families and left at 1 for the
    /// baked/unlit <c>dry*</c> families.
    /// </summary>
    public float VertexColorGain => Family is MaterialFamily.UnlitSign or MaterialFamily.UnlitAdd or MaterialFamily.UnlitShadowSub
        ? 1f
        : 2f;

    /// <summary>Blinn-Phong exponent → GGX roughness approximation.</summary>
    public float Roughness {
        get {
            float n = MathF.Max(Shininess, 0.001f);
            float r = MathF.Sqrt(2f / (n + 2f));
            return Math.Clamp(r, 0.15f, 0.95f);
        }
    }

    /// <summary>Material specular colour → Godot SPECULAR (dielectric F0 scale). Neutral 0 means no highlight.</summary>
    public float SpecularAmount {
        get {
            if (Specular is not { Length: >= 3 }) {
                return 0f;
            }
            float luminance = (Specular[0] + Specular[1] + Specular[2]) / 3f;
            return luminance < 0.02f ? 0f : Math.Clamp(luminance, 0f, 1f);
        }
    }

    MaterialSpec(MatFile source) {
        Source = source;
        MatPath = source.matPath;
        ShaderName = source.shader;
        EffectName = MaterialClassifier.NormalizeEffectName(source.shader);
        TexturePaths = source.texturePaths;
        Tobjs = source.tobjs;

        var classification = MaterialClassifier.Classify(source.shader);
        Family = classification.Family;
        Blend = classification.Blend;
        AlphaTest = classification.AlphaTest;
        Decal = classification.Decal;
        PlanarUv = classification.PlanarUv;
        Paint = classification.Paint;
        QueueBias = source.queue_bias ?? 0;
        AlphaRef = source.alpha_ref ?? (AlphaTest ? 0.05f : 0f);

        Shininess = source.shininess;
        TintOpacity = source.tint_opacity;
        Ambient = source.ambient;
        Diffuse = source.diffuse;
        Specular = source.specular;
        Tint = source.tint;
        EnvFactor = source.env_factor;
        Aux0 = source.aux[0];
        Aux1 = source.aux[1];
        Aux2 = source.aux[2];
        Aux3 = source.aux[3];

        ResolveTextureSlots(classification);
    }

    void ResolveTextureSlots(MaterialClassification classification) {
        if (Tobjs.Length > 0) {
            BaseTexturePath = TexturePaths[0];
            BaseTobj = Tobjs[0];
        }

        // texture_name[i] explicitly overrides the semantic slot (23 materials in the dataset).
        for (int i = 0; i < Source.textureNames.Length && i < Tobjs.Length; i++) {
            AssignNamedSlot(Source.textureNames[i], TexturePaths[i], Tobjs[i]);
        }

        if (Family == MaterialFamily.Water) {
            // water.ts: texture_normal = material.texture[1], texture_reflection = material.texture[2].
            if (Tobjs.Length > 1) {
                NormalTexturePath = TexturePaths[1];
                NormalTobj = Tobjs[1];
            }
            if (Tobjs.Length > 2) {
                ReflectionTexturePath = TexturePaths[2];
                ReflectionTobj = Tobjs[2];
            }
            return;
        }
        if (Family == MaterialFamily.SurfaceEnv || Family == MaterialFamily.Glass) {
            // double_textured_env.ts: base + reflection; triple_textured_env.ts: base + gloss/spec + reflection.
            if (Tobjs.Length >= 3) {
                GlossTexturePath = TexturePaths[1];
                GlossTobj = Tobjs[1];
                ReflectionTexturePath = TexturePaths[2];
                ReflectionTobj = Tobjs[2];
            } else if (Tobjs.Length == 2) {
                ReflectionTexturePath = TexturePaths[1];
                ReflectionTobj = Tobjs[1];
            }
        }
        if (Source.normalMapPaths.Length > 0 && Source.normalMapTobjs.Length > 0) {
            NormalTexturePath = Source.normalMapPaths[0];
            NormalTobj = Source.normalMapTobjs[0];
        }
        _ = classification;
    }

    void AssignNamedSlot(string semanticName, string path, TobjFile tobj) {
        switch (semanticName.ToLowerInvariant()) {
            case "texture_base":
                BaseTexturePath = path;
                BaseTobj = tobj;
                break;
            case "texture_over":
                OverTexturePath = path;
                OverTobj = tobj;
                break;
            case "texture_spec":
            case "texture_mask":
                GlossTexturePath = path;
                GlossTobj = tobj;
                break;
            case "texture_reflection":
                ReflectionTexturePath = path;
                ReflectionTobj = tobj;
                break;
            case "texture_normal":
                NormalTexturePath = path;
                NormalTobj = tobj;
                break;
        }
    }

    public static MaterialSpec FromMat(MatFile mat) {
        return new MaterialSpec(mat);
    }
}
